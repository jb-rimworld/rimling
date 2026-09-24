using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Rimling.Core;

namespace Rimling.Bridge
{
    // Shrinks RimBridgeServer's verbose UI payloads into compact, token-cheap JSON for the model and
    // remembers target labels so plan cards / the action log can say "Click 'Accept' in Options".
    // Pure data processing: safe on any thread (the label cache is locked).
    internal static class UiCompactor
    {
        public const int DefaultMaxTargets = 80;
        public const int HardMaxTargets = 300;
        const int MaxLabelChars = 70;
        const int MaxWindows = 30;
        const int MaxDataChars = 10500;   // stays below ToolResult.ToModelString's 12000-char cap

        public sealed class TargetInfo { public string Label; public string Near; public string Window; public string Title; public string SurfaceKind; }

        static readonly Dictionary<string, TargetInfo> targets = new Dictionary<string, TargetInfo>();
        static readonly Regex Tags = new Regex("<[^>]*>", RegexOptions.Compiled);
        static readonly Regex Spaces = new Regex("\\s+", RegexOptions.Compiled);

        public static TargetInfo Lookup(string targetId)
        {
            if (string.IsNullOrEmpty(targetId)) return null;
            lock (targets) return targets.TryGetValue(targetId, out var t) ? t : null;
        }

        static void Remember(string id, TargetInfo info)
        {
            if (string.IsNullOrEmpty(id)) return;
            lock (targets)
            {
                if (targets.Count > 4000) targets.Clear();
                targets[id] = info;
            }
        }

        public static string Clean(string s, int max = MaxLabelChars)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = Spaces.Replace(Tags.Replace(s, ""), " ").Trim();
            return s.Length > max ? s.Substring(0, max - 1) + "…" : s;
        }

        public static string ShortType(string fullType)
        {
            if (string.IsNullOrEmpty(fullType)) return "";
            int i = fullType.LastIndexOf('.');
            return i >= 0 && i < fullType.Length - 1 ? fullType.Substring(i + 1) : fullType;
        }

        // rimworld/get_ui_state → { programState, windowCount, windows[{id,type,title,layer}], top, focused, mainTab, floatMenuOpen }
        public static JsonValue CompactState(JsonValue p, out string summary)
        {
            var o = JsonValue.NewObject();
            summary = "UI state unavailable.";
            if (p == null || !p.IsObject) return o;
            o.Set("programState", p.GetString("programState", ""));
            o.Set("hasGame", p.GetBool("hasCurrentGame"));
            var wins = JsonValue.NewArray();
            int shown = 0, immediate = 0;
            var list = p["windows"];
            if (list != null && list.IsArray)
            {
                foreach (var w in list.Arr)
                {
                    if (w == null || !w.IsObject) continue;
                    string type = w.GetString("type", "");
                    if (type == "Verse.ImmediateWindow") { immediate++; continue; }
                    if (shown >= MaxWindows) continue;
                    shown++;
                    var e = JsonValue.NewObject()
                        .Set("id", "window:" + w.GetInt("id") + ":" + type)
                        .Set("type", ShortType(type));
                    string title = Clean(w.GetString("title"));
                    if (title.Length > 0) e.Set("title", title);
                    string layer = w.GetString("layer", "");
                    if (layer.Length > 0 && layer != "Dialog") e.Set("layer", layer);
                    if (w.GetBool("forcePause")) e.Set("pauses", true);
                    wins.Add(e);
                }
            }
            o.Set("windowCount", shown);
            o["windows"] = wins;
            if (immediate > 0) o.Set("transientPopups", immediate);
            string top = ShortType(p.GetString("topWindowType"));
            if (top.Length > 0) o.Set("topWindow", top);
            string focused = ShortType(p.GetString("focusedWindowType"));
            if (focused.Length > 0) o.Set("focusedWindow", focused);
            if (p.GetBool("mainTabOpen"))
            {
                var tab = JsonValue.NewObject().Set("id", p.GetString("openMainTabId", "")).Set("label", Clean(p.GetString("openMainTabLabel")));
                o["mainTab"] = tab;
            }
            if (p.GetBool("floatMenuOpen")) o.Set("floatMenuOpen", true);
            if (p.GetBool("nonImmediateDialogWindowOpen")) o.Set("dialogOpen", true);

            summary = shown == 0
                ? "No windows are open (" + o.GetString("programState") + ")."
                : shown + " window(s) open; top: " + (top.Length > 0 ? top : "?") + (o.Has("mainTab") ? "; main tab: " + o["mainTab"].GetString("label") : "") + ".";
            return o;
        }

        // rimworld/get_ui_layout → { captureId, surfaces[{id,kind,window,type,actionable}], targets[{id,kind,label,window,...}], truncated? }
        public static JsonValue CompactLayout(JsonValue p, bool includeText, int maxTargets, out string summary)
        {
            maxTargets = Math.Max(5, Math.Min(HardMaxTargets, maxTargets <= 0 ? DefaultMaxTargets : maxTargets));
            var o = JsonValue.NewObject();
            var surfOut = JsonValue.NewArray();
            var targetsOut = JsonValue.NewArray();
            int total = 0;
            bool truncated = false;
            var candidates = new List<KeyValuePair<int, JsonValue>>();
            o.Set("captureId", p?.GetInt("captureId") ?? 0);
            var surfaces = p?["surfaces"];
            if (surfaces != null && surfaces.IsArray)
            {
                foreach (var s in surfaces.Arr)
                {
                    if (s == null || !s.IsObject) continue;
                    string kind = s.GetString("surfaceKind", "");
                    string title = SurfaceTitle(s);
                    string window = title.Length > 0 ? title : SurfaceFallbackName(s);
                    surfOut.Add(JsonValue.NewObject()
                        .Set("id", s.GetString("surfaceTargetId", ""))
                        .Set("kind", kind)
                        .Set("window", window)
                        .Set("type", ShortType(s.GetString("type")))
                        .Set("actionable", s.GetInt("actionableElementCount")));
                    var elements = s["elements"];
                    if (elements == null || !elements.IsArray) continue;
                    string stype = ShortType(s.GetString("type")) ?? "";
                    if (stype.StartsWith("Window_Rimling")) continue;          // never offer Rimling's own UI to the model
                    int surfaceRank = stype == "EditWindow_Log" ? 2 : 1;      // the debug log is noise
                    string lastLabel = null;
                    foreach (var e in elements.Arr)
                    {
                        if (e == null || !e.IsObject) continue;
                        var t = CompactElement(e, kind, window, title, includeText, ref lastLabel);
                        if (t == null) continue;
                        total++;
                        candidates.Add(new KeyValuePair<int, JsonValue>(IsNavLabel(t.GetString("label")) ? 0 : surfaceRank, t));
                    }
                }
            }
            // Keep the important controls when the list must be shortened: navigation/confirm buttons first,
            // then regular windows, the debug log last. Stable order within a rank.
            int idx = 0;
            var ordered = new List<KeyValuePair<int, KeyValuePair<int, JsonValue>>>();
            foreach (var c in candidates) ordered.Add(new KeyValuePair<int, KeyValuePair<int, JsonValue>>(idx++, c));
            ordered.Sort((a, b) => a.Value.Key != b.Value.Key ? a.Value.Key.CompareTo(b.Value.Key) : a.Key.CompareTo(b.Key));
            foreach (var c in ordered)
            {
                if (targetsOut.Count >= maxTargets) { truncated = true; break; }
                targetsOut.Add(c.Value.Value);
            }
            o["surfaces"] = surfOut;
            o["targets"] = targetsOut;
            // Keep the payload below the model-string cap so the JSON is never cut in half.
            while (targetsOut.Count > 5 && o.ToJson().Length > MaxDataChars) { targetsOut.Arr.RemoveAt(targetsOut.Count - 1); truncated = true; }
            if (truncated)
            {
                o.Set("truncated", true);
                o.Set("hint", "Only " + targetsOut.Count + " of " + total + " targets shown. Pass surface=<id> to focus on one window, or scroll it.");
            }
            summary = "Captured " + total + " target(s) in " + surfOut.Count + " surface(s)" + (truncated ? " (list shortened)" : "") + ".";
            return o;
        }

        static readonly HashSet<string> NavLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Next", "Back", "Accept", "OK", "Yes", "No", "Close", "Cancel", "Confirm", "Start", "Done", "Generate", "Continue",
            "Weiter", "Zurück", "Akzeptieren", "Ja", "Nein", "Schließen", "Abbrechen", "Bestätigen", "Starten", "Fertig", "Generieren", "Fortfahren"
        };
        static bool IsNavLabel(string label) => !string.IsNullOrEmpty(label) && NavLabels.Contains(label.Trim());

        static JsonValue CompactElement(JsonValue e, string surfaceKind, string window, string title, bool includeText, ref string lastLabel)
        {
            string id = e.GetString("targetId", "");
            string kind = e.GetString("kind", "");
            string label = Clean(e.GetString("label"));
            bool actionable = e.GetBool("actionable");

            if (kind == "label")
            {
                if (label.Length > 0) lastLabel = label;
                if (!includeText || label.Length == 0) return null;
                return JsonValue.NewObject().Set("id", id).Set("kind", "text").Set("label", Clean(e.GetString("label"), 160)).Set("window", window);
            }
            if (kind == "text_field" || kind == "slider")
            {
                if (!includeText) return null;
                var tf = JsonValue.NewObject().Set("id", id).Set("kind", kind).Set("label", label).Set("window", window).Set("readOnly", true);
                string val = Clean(e.GetString("valueText"), 120);
                if (val.Length > 0) tf.Set("value", val);
                return tf;
            }
            if (kind == "scroll_view")
            {
                var sc = e["scroll"];
                if (sc == null || !sc.IsObject || !(sc.GetBool("canScrollY") || sc.GetBool("canScrollX"))) return null;
                Remember(id, new TargetInfo { Label = label, Window = window, Title = title, SurfaceKind = surfaceKind });
                var so = JsonValue.NewObject().Set("id", id).Set("kind", "scroll_view").Set("window", window)
                    .Set("offsetY", Math.Round(sc.GetDouble("offsetY"))).Set("maxY", Math.Round(sc.GetDouble("maxOffsetY")));
                if (sc.GetBool("atTop")) so.Set("atTop", true);
                if (sc.GetBool("atBottom")) so.Set("atBottom", true);
                return so;
            }
            if (!actionable) return null;

            var t = JsonValue.NewObject().Set("id", id).Set("kind", kind).Set("label", label).Set("window", window);
            string near = null;
            if (label.Length == 0 && !string.IsNullOrEmpty(lastLabel)) { near = lastLabel; t.Set("near", near); }
            if (e.GetBool("disabled")) t.Set("disabled", true);
            var chk = e["isChecked"];
            if (chk != null && chk.IsBool) t.Set("checked", chk.Bool);
            string value = Clean(e.GetString("valueText"), 60);
            if (value.Length > 0 && value != label) t.Set("value", value);
            Remember(id, new TargetInfo { Label = label, Near = near, Window = window, Title = title, SurfaceKind = surfaceKind });
            return t;
        }

        // Title or label as shown in the game (player language), or "" when the surface has none.
        static string SurfaceTitle(JsonValue s)
        {
            string title = Clean(s.GetString("title"));
            return title.Length > 0 ? title : Clean(s.GetString("label"));
        }

        static string SurfaceFallbackName(JsonValue s)
        {
            string kind = s.GetString("surfaceKind", "");
            if (kind == "selection_gizmos") return "selection commands";
            if (kind == "inspect_tabs") return "inspect tabs";
            string type = ShortType(s.GetString("type"));
            return type.Length > 0 ? type : kind;
        }
    }
}
