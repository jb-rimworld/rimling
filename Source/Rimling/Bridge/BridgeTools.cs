using System;
using System.Collections.Generic;
using Rimling.Core;
using Verse;

namespace Rimling.Bridge
{
    // UI fallback tools backed by RimBridgeServer. Registered ONLY when RBS is installed and active.
    // All of them use ExecuteWorker: they wait for RBS (which needs real frames) and therefore must never
    // run on the main thread. They are called through ToolRegistry.InvokeFromWorker (Brain / MCP).
    // Note: because they are worker tools they cannot be used inside apply_actions (which runs on the main thread).
    [RimlingToolProvider]
    public static class BridgeTools
    {
        static bool registered;

        const string Fallback =
            " FALLBACK tool (via RimBridgeServer): use it only for windows that no dedicated Rimling tool covers. " +
            "It cannot see or press the main menu buttons, the bottom button bar, the map, alerts/letters, Rimling itself or any mod settings dialog. " +
            "Call it directly, not inside apply_actions.";

        // Idempotent: called by ToolsModule (provider scan) and again by BridgeModule.Init.
        public static void Register()
        {
            if (registered) return;
            RbsClient.Detect();
            if (!RbsClient.Present) return;
            registered = true;

            ToolRegistry.Register(new ToolDef
            {
                Name = "ui_state",
                Category = "ui",
                Description = "Lists the RimWorld windows/dialogs that are open right now (id, type, title), the open main tab and whether a context menu is open." + Fallback,
                ParametersSchema = "{\"type\":\"object\",\"properties\":{}}",
                Tier = ToolTier.Observe,
                Scope = ToolScope.Any,
                Mutates = false,
                ExecuteWorker = (ctx, a) => Guard("ui_state", () => UiState())
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "ui_layout",
                Category = "ui",
                Description = "Captures the controls of the open windows, the open main tab, the inspect-tab strip or the selected gizmo grid and returns compact targets {id, kind, label, window}. " +
                              "Use the ids with ui_click / ui_scroll / ui_hover. Ids expire after a few captures or when the window changes: capture again before clicking. " +
                              "Buttons without a label carry a 'near' text for context. Fails if nothing capturable is open." + Fallback,
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                                   "\"surface\":{\"type\":\"string\",\"description\":\"Optional: only this surface, e.g. a window id from ui_state ('window:<id>:<type>'), 'main-tab:<defName>' or 'selection-gizmos'. Omit for everything open.\"}," +
                                   "\"include_text\":{\"type\":\"boolean\",\"description\":\"Also return read-only texts (labels, text field and slider values) to read a dialog. Default false.\"}," +
                                   "\"max\":{\"type\":\"integer\",\"description\":\"Maximum number of targets (default 80, up to 300).\"}}}",
                Tier = ToolTier.Observe,
                Scope = ToolScope.Any,
                Mutates = false,
                ExecuteWorker = (ctx, a) => Guard("ui_layout", () => UiLayout(a))
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "ui_click",
                Category = "ui",
                Description = "Clicks a button, checkbox, tab or other actionable target returned by ui_layout, exactly like the player would. " +
                              "Returns whether the UI changed and which windows opened or closed. If the id is stale, run ui_layout again." + Fallback,
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"target_id\":{\"type\":\"string\",\"description\":\"Target id from ui_layout (ui-element:...).\"}},\"required\":[\"target_id\"]}",
                Tier = ToolTier.Help,
                Scope = ToolScope.Any,
                Mutates = true,
                ExecuteWorker = (ctx, a) => Guard("ui_click", () => UiClick(a)),
                Preview = (ctx, a) => ClickPreview(a.GetString("target_id"))
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "ui_scroll",
                Category = "ui",
                Description = "Scrolls a scroll_view target returned by ui_layout. delta = logical pixels, positive scrolls down (about 300 is one page); " +
                              "or to='top' / 'bottom'. Run ui_layout afterwards to see the newly visible controls." + Fallback,
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                                   "\"target_id\":{\"type\":\"string\",\"description\":\"scroll_view target id from ui_layout.\"}," +
                                   "\"delta\":{\"type\":\"number\",\"description\":\"Pixels to scroll; positive = down, negative = up.\"}," +
                                   "\"to\":{\"type\":\"string\",\"enum\":[\"top\",\"bottom\"],\"description\":\"Jump to the top or bottom instead of using delta.\"}}," +
                                   "\"required\":[\"target_id\"]}",
                Tier = ToolTier.Help,
                Scope = ToolScope.Any,
                Mutates = false,
                ExecuteWorker = (ctx, a) => Guard("ui_scroll", () => UiScroll(a))
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "ui_hover",
                Category = "ui",
                Description = "Moves a virtual mouse cursor over a target from ui_layout, e.g. to reveal a tooltip or hover highlight. Real mouse movement cancels it. " +
                              "Follow with ui_layout (include_text=true) to read what appeared; tooltips cannot always be captured." + Fallback,
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"target_id\":{\"type\":\"string\",\"description\":\"Target id from ui_layout.\"}},\"required\":[\"target_id\"]}",
                Tier = ToolTier.Help,
                Scope = ToolScope.Any,
                Mutates = false,
                ExecuteWorker = (ctx, a) => Guard("ui_hover", () => UiHover(a))
            });
        }

        static ToolResult Guard(string name, Func<ToolResult> body)
        {
            try { return body() ?? ToolResult.Fail("failed", name + " returned nothing."); }
            catch (Exception e)
            {
                BridgeLog.Warn("tool-" + name, name + " failed: " + e);
                return ToolResult.Fail("failed", name + " failed: " + e.Message);
            }
        }

        // ---------- tool bodies (WORKER THREAD) ----------

        static ToolResult UiState()
        {
            var r = RbsClient.Call("rimworld/get_ui_state", null, 10000);
            if (!r.Ok) return r.ToToolFailure("Could not read the UI state: ");
            var data = UiCompactor.CompactState(r.Payload, out var summary);
            return ToolResult.Success(summary, data);
        }

        static ToolResult UiLayout(JsonValue a)
        {
            string surface = a.GetString("surface");
            var args = new Dictionary<string, object> { { "timeoutMs", 2500 } };
            if (!string.IsNullOrWhiteSpace(surface)) args["surfaceId"] = surface.Trim();
            var r = RbsClient.Call("rimworld/get_ui_layout", args, 2500 + 10000);
            if (!r.Ok)
            {
                if (r.ErrorCode == "failed" && r.Error != null && r.Error.IndexOf("Timed out", StringComparison.OrdinalIgnoreCase) >= 0)
                    return ToolResult.Fail("unavailable", "Nothing capturable is on screen" + (string.IsNullOrWhiteSpace(surface) ? "" : " for surface '" + surface + "'") +
                        ". This tool only sees windows/dialogs, main tabs, inspect tabs and the selected gizmo grid (not the main menu, map or bottom bar). Details: " + r.Error);
                return r.ToToolFailure("Could not capture the UI layout: ");
            }
            var data = UiCompactor.CompactLayout(r.Payload, a.GetBool("include_text"), a.GetInt("max", UiCompactor.DefaultMaxTargets), out var summary, SettingsDialogOpen());
            return ToolResult.Success(summary, data);
        }

        // WORKER THREAD. Is one of the settings-like dialogs (any mod settings page, Rimling's setup, consent or
        // model picker) open right now? Their confirmation boxes and drop-down menus are then off limits too.
        static bool SettingsDialogOpen()
        {
            try
            {
                return RimlingMainThread.Run(() =>
                {
                    var ws = Find.WindowStack;
                    if (ws == null) return false;
                    foreach (var w in ws.Windows)
                        if (w != null && UiCompactor.IsSettingsDialogType(w.GetType().Name)) return true;
                    return false;
                }, 3000);
            }
            catch { return true; }   // unknown: stay on the safe side
        }

        // Only ids from the latest ui_layout captures of windows the UI tools may use. null = go ahead.
        static ToolResult CheckTarget(string id, out UiCompactor.TargetInfo info)
        {
            info = UiCompactor.Lookup(id);
            if (info == null)
                return ToolResult.Fail("invalid_args", "Unknown or outdated target_id '" + id + "'. Only ids from the latest ui_layout captures can be used: run ui_layout again.");
            if (UiCompactor.IsSensitiveType(info.SurfaceType) || (UiCompactor.IsPopupType(info.SurfaceType) && SettingsDialogOpen()))
                return ToolResult.Fail("forbidden", "This window cannot be operated by Rimling's UI tools (settings, setup and consent dialogs are the player's own).");
            return null;
        }

        static ToolResult UiClick(JsonValue a)
        {
            string id = a.GetString("target_id");
            if (string.IsNullOrWhiteSpace(id)) return ToolResult.Fail("invalid_args", "target_id is required (take it from ui_layout).");
            id = id.Trim();
            var refused = CheckTarget(id, out var known);
            if (refused != null) return refused;
            var r = RbsClient.Call("rimworld/click_ui_target", new Dictionary<string, object> { { "targetId", id }, { "timeoutMs", 3000 } }, 3000 + 12000);
            if (!r.Ok) return r.ToToolFailure("Click failed (capture a fresh ui_layout and retry): ");

            var p = r.Payload;
            var info = known;
            string what = info != null ? (info.Label.Length > 0 ? "'" + info.Label + "'" : "the unlabelled control" + (string.IsNullOrEmpty(info.Near) ? "" : " near '" + info.Near + "'")) : id;
            var data = JsonValue.NewObject().Set("changed", p?.GetBool("changed") ?? false);
            var opened = p?.GetStringList("openedWindowTypes") ?? new List<string>();
            var closed = p?.GetStringList("closedWindowTypes") ?? new List<string>();
            if (opened.Count > 0) data["opened"] = JsonValue.ArrayOf(opened.ConvertAll(UiCompactor.ShortType));
            if (closed.Count > 0) data["closed"] = JsonValue.ArrayOf(closed.ConvertAll(UiCompactor.ShortType));
            var after = p?["after"];
            if (after != null && after.IsObject)
            {
                string top = UiCompactor.ShortType(after.GetString("topWindowType"));
                if (top.Length > 0) data.Set("topWindow", top);
            }
            string text = "Clicked " + what + (info != null ? " in " + info.Window : "") + "." + (data.GetBool("changed") ? " The UI changed." : " The UI did not visibly change.");
            var res = ToolResult.Success(text, data);
            string change = ChangeLine(info);
            if (!string.IsNullOrEmpty(change)) res.WithChange(change);
            return res;
        }

        static ToolResult UiScroll(JsonValue a)
        {
            string id = a.GetString("target_id");
            if (string.IsNullOrWhiteSpace(id)) return ToolResult.Fail("invalid_args", "target_id is required (a scroll_view id from ui_layout).");
            var refused = CheckTarget(id.Trim(), out _);
            if (refused != null) return refused;
            var args = new Dictionary<string, object> { { "targetId", id.Trim() }, { "timeoutMs", 3000 } };
            string to = a.GetString("to");
            if (string.Equals(to, "top", StringComparison.OrdinalIgnoreCase)) args["targetY"] = 0f;
            else if (string.Equals(to, "bottom", StringComparison.OrdinalIgnoreCase)) args["targetY"] = 1000000f;   // RBS clamps to the content height
            else
            {
                if (!a.Has("delta")) return ToolResult.Fail("invalid_args", "Give delta (pixels, positive = down) or to='top'/'bottom'.");
                double d = a.GetDouble("delta");
                if (double.IsNaN(d) || double.IsInfinity(d)) return ToolResult.Fail("invalid_args", "delta must be a number.");
                args["deltaY"] = (float)Math.Max(-100000, Math.Min(100000, d));
            }
            var r = RbsClient.Call("rimworld/scroll_ui_target", args, 3000 + 12000);
            if (!r.Ok) return r.ToToolFailure("Scroll failed (capture a fresh ui_layout and retry): ");
            var p = r.Payload;
            var data = JsonValue.NewObject().Set("changed", p?.GetBool("changed") ?? false);
            var after = p?["after"];
            if (after != null && after.IsObject)
            {
                data.Set("offsetY", Math.Round(after.GetDouble("offsetY")));
                data.Set("maxY", Math.Round(after.GetDouble("maxOffsetY")));
                if (after.GetBool("atTop")) data.Set("atTop", true);
                if (after.GetBool("atBottom")) data.Set("atBottom", true);
            }
            return ToolResult.Success(data.GetBool("changed") ? "Scrolled. Run ui_layout to see the new controls." : "The view did not move (already at the end?).", data);
        }

        static ToolResult UiHover(JsonValue a)
        {
            string id = a.GetString("target_id");
            if (string.IsNullOrWhiteSpace(id)) return ToolResult.Fail("invalid_args", "target_id is required (take it from ui_layout).");
            var refused = CheckTarget(id.Trim(), out _);
            if (refused != null) return refused;
            var r = RbsClient.Call("rimworld/set_hover_target", new Dictionary<string, object> { { "targetId", id.Trim() }, { "settleMs", 700 } }, 15000);
            if (!r.Ok) return r.ToToolFailure("Hover failed (capture a fresh ui_layout and retry): ");
            return ToolResult.Success("The virtual cursor now hovers the target. Use ui_layout with include_text=true to read tooltips or highlights.");
        }

        // ---------- player-facing texts (plan card preview: MAIN THREAD; change line: marshalled) ----------

        static string ClickPreview(string targetId)
        {
            var info = UiCompactor.Lookup(targetId?.Trim());
            if (info == null) return "Rimling.Bridge.PreviewClickUnknown".Translate().Resolve();
            string where = PlayerWindowName(info);
            if (info.Label.Length > 0) return "Rimling.Bridge.PreviewClick".Translate(info.Label, where).Resolve();
            if (!string.IsNullOrEmpty(info.Near)) return "Rimling.Bridge.PreviewClickNear".Translate(info.Near, where).Resolve();
            return "Rimling.Bridge.PreviewClickUnlabelled".Translate(where).Resolve();
        }

        // Translated action-log line; built on the main thread (Translate is a Verse API).
        static string ChangeLine(UiCompactor.TargetInfo info)
        {
            try
            {
                return RimlingMainThread.Run(() =>
                {
                    if (info == null) return "Rimling.Bridge.ChangeClickedUnknown".Translate().Resolve();
                    string where = PlayerWindowName(info);
                    if (info.Label.Length > 0) return "Rimling.Bridge.ChangeClicked".Translate(info.Label, where).Resolve();
                    if (!string.IsNullOrEmpty(info.Near)) return "Rimling.Bridge.ChangeClickedNear".Translate(info.Near, where).Resolve();
                    return "Rimling.Bridge.ChangeClickedUnlabelled".Translate(where).Resolve();
                }, 3000);
            }
            catch { return info != null && info.Label.Length > 0 ? "Clicked '" + info.Label + "'" : "Clicked a control"; }
        }

        // Window name as the player knows it: the in-game title, else a friendly translated description.
        static string PlayerWindowName(UiCompactor.TargetInfo info)
        {
            if (info.SurfaceKind == "selection_gizmos") return "Rimling.Bridge.SurfaceGizmos".Translate().Resolve();
            if (info.SurfaceKind == "inspect_tabs") return "Rimling.Bridge.SurfaceInspectTabs".Translate().Resolve();
            if (!string.IsNullOrEmpty(info.Title)) return info.Title;
            return "Rimling.Bridge.SurfaceWindow".Translate().Resolve();
        }
    }
}
