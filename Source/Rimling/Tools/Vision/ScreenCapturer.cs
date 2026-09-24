using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Rimling.Core;
using Rimling.Core.Compat;

namespace Rimling.Tools.Vision
{
    // One capture of the game screen, filled on the main thread at the end of a frame.
    public sealed class CaptureRequest
    {
        public bool HideRimling;                 // hide Rimling's own windows (creature, bubble, chat) for that frame
        public bool NotifyPlayer;                // short in-game message after the capture ("Rimling looked at your screen")
        public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        public volatile bool Abandoned;          // the waiting worker gave up (timeout/cancel): skip the work

        // Results (read by the worker after Done).
        public Color32[] Pixels;                 // bottom-up rows, as Texture2D.GetPixels32 returns them
        public int Width, Height;
        public string Error;                     // null = ok
        public string ScreenText;                // English, for the model: what is on screen
        public JsonValue ScreenData;
        public string SaveDataFolder;            // GenFilePaths.SaveDataFolderPath (read on the main thread)
    }

    // In-app screenshots: ScreenCapture.CaptureScreenshotAsTexture at the END of a frame (after the camera and IMGUI
    // are drawn) from a coroutine. The main thread only captures and copies the pixels; scaling and encoding happen
    // on the calling worker (ImageScaler).
    public static class ScreenCapturer
    {
        public sealed class Runner : MonoBehaviour { }

        static Runner runner;
        static readonly SemaphoreSlim one = new SemaphoreSlim(1, 1);
        static int hideUntilFrame = -1;          // MAIN THREAD: Rimling windows are not drawn up to this frame
        static readonly Dictionary<Type, bool> rimlingTypes = new Dictionary<Type, bool>();

        // MAIN THREAD (Harmony patches). True while a capture wants Rimling's windows hidden; expires on its own.
        public static bool HidingNow
        {
            get
            {
                if (hideUntilFrame < 0) return false;
                if (Time.frameCount > hideUntilFrame) { hideUntilFrame = -1; return false; }
                return true;
            }
        }

        public static bool IsRimlingWindow(Window w)
        {
            if (w == null) return false;
            var t = w.GetType();
            if (!rimlingTypes.TryGetValue(t, out bool yes))
            {
                string ns = t.Namespace ?? "";
                yes = ns == "Rimling" || ns.StartsWith("Rimling.", StringComparison.Ordinal);
                rimlingTypes[t] = yes;
            }
            return yes;
        }

        public static bool ShouldHide(Window w) => HidingNow && IsRimlingWindow(w);

        // WORKER THREAD, blocking (the main thread keeps running; it answers at the end of the next frame or two).
        // Never returns null; check Error. Error "cancelled" / "timeout" / "main_thread" / other text.
        public static CaptureRequest Capture(bool hideRimling, bool notifyPlayer, int timeoutMs, CancellationToken cancel)
        {
            var req = new CaptureRequest { HideRimling = hideRimling, NotifyPlayer = notifyPlayer };
            if (RimlingMainThread.IsMainThread) { req.Error = "main_thread"; return req; }
            bool entered = false;
            try
            {
                try { entered = one.Wait(timeoutMs, cancel); }
                catch (OperationCanceledException) { req.Error = "cancelled"; return req; }
                if (!entered) { req.Error = "timeout"; return req; }
                RimlingMainThread.Enqueue(() => Start(req));
                bool done;
                try { done = req.Done.Wait(timeoutMs, cancel); }
                catch (OperationCanceledException) { req.Abandoned = true; req.Error = "cancelled"; return req; }
                if (!done) { req.Abandoned = true; req.Error = "timeout"; return req; }
                return req;
            }
            finally { if (entered) one.Release(); }
        }

        // MAIN THREAD (queued by Capture; runs inside RimlingRuntime.Update, i.e. before this frame's OnGUI).
        static void Start(CaptureRequest req)
        {
            if (req.Abandoned) return;
            try
            {
                if (runner == null)
                {
                    var go = new GameObject("RimlingVision");
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    runner = go.AddComponent<Runner>();
                }
                runner.StartCoroutine(Run(req));
            }
            catch (Exception e)
            {
                req.Error = "could not start the capture: " + e.Message;
                req.Done.Set();
            }
        }

        static IEnumerator Run(CaptureRequest req)
        {
            if (req.HideRimling)
            {
                // Hidden from this frame's GUI on; captured at the end of the NEXT frame, so the whole frame is drawn
                // without them even if this ran after this frame's OnGUI.
                hideUntilFrame = Time.frameCount + 2;
                yield return null;
            }
            yield return new WaitForEndOfFrame();
            CaptureNow(req);
            if (req.HideRimling)
            {
                hideUntilFrame = -1;
                RestoreWindowOrder();
            }
            try { req.Done.Set(); } catch { }
            if (req.NotifyPlayer && req.Error == null && !req.Abandoned) NotifyPlayer();
        }

        static void CaptureNow(CaptureRequest req)
        {
            if (req.Abandoned) { req.Error = "timeout"; return; }
            Texture2D tex = null;
            try
            {
                try { req.SaveDataFolder = GenFilePaths.SaveDataFolderPath; } catch { }
                try { Describe(req); }
                catch (Exception e) { req.ScreenText = "Screen: (could not describe it: " + e.Message + ")"; }
                tex = ScreenCapture.CaptureScreenshotAsTexture();
                if (tex == null || tex.width <= 0 || tex.height <= 0) { req.Error = "the game returned an empty screenshot"; return; }
                req.Width = tex.width;
                req.Height = tex.height;
                req.Pixels = tex.GetPixels32();
            }
            catch (Exception e)
            {
                req.Error = e.Message;
                RLog.Debug("screen capture failed: " + e.Message);
            }
            finally
            {
                if (tex != null) UnityEngine.Object.Destroy(tex);
            }
        }

        static AccessTools.FieldRef<WindowStack, bool> reorderLater;

        // Unity drops a GUI.Window that was not drawn for a frame and re-creates it in front when it comes back. Ask the
        // WindowStack to re-apply its own window order at the end of the next GUI pass (as after a click).
        static void RestoreWindowOrder()
        {
            try
            {
                if (reorderLater == null) reorderLater = AccessTools.FieldRefAccess<WindowStack, bool>("updateInternalWindowsOrderLater");
                var ws = Find.WindowStack;
                if (ws != null) reorderLater(ws) = true;
            }
            catch (Exception e) { RLog.Debug("could not restore the window order after a screenshot: " + e.Message); }
        }

        static void NotifyPlayer()
        {
            try
            {
                if (Current.ProgramState != ProgramState.Playing) return;
                Messages.Message("Rimling.Vision.LookedAtScreen".Translate(), MessageTypeDefOf.SilentInput, historical: false);
            }
            catch { }
        }

        // What the model needs to relate the picture to the game: screen, camera area in map cells, open windows.
        static void Describe(CaptureRequest req)
        {
            var sb = new StringBuilder("Screen: ");
            var data = JsonValue.NewObject();
            var scope = ToolRegistry.CurrentScope();
            data.Set("screen_px", Screen.width + "x" + Screen.height).Set("ui_scale", Prefs.UIScale);
            if (Current.ProgramState == ProgramState.Playing && Current.Game != null)
            {
                bool world = false;
                try { world = GameCompat.WorldSelected; } catch { }
                var map = Find.CurrentMap;
                var tm = Find.TickManager;
                string time = tm == null ? "" : tm.Paused ? "paused" : "speed " + tm.CurTimeSpeed;
                if (world)
                {
                    data.Set("view", "world");
                    sb.Append("in a game, looking at the world map");
                }
                else if (map != null)
                {
                    data.Set("view", "map").Set("map_index", map.Index).Set("map_size", map.Size.x + "x" + map.Size.z);
                    sb.Append("in a game, looking at map ").Append(map.Index).Append(" (").Append(map.Size.x).Append('x').Append(map.Size.z).Append(" cells)");
                    var cam = Find.CameraDriver;
                    if (cam != null)
                    {
                        var r = cam.CurrentViewRect;
                        int minX = Math.Max(0, r.minX), minZ = Math.Max(0, r.minZ);
                        int maxX = Math.Min(map.Size.x - 1, r.maxX), maxZ = Math.Min(map.Size.z - 1, r.maxZ);
                        data.Set("view_cells", minX + "," + minZ + " to " + maxX + "," + maxZ).Set("zoom", cam.CurrentZoom.ToString());
                        sb.Append("; the camera shows about cells x ").Append(r.minX).Append("..").Append(r.maxX)
                          .Append(", z ").Append(r.minZ).Append("..").Append(r.maxZ)
                          .Append(" (left edge = low x, bottom edge = low z, north is up; zoom ").Append(cam.CurrentZoom).Append(')');
                    }
                }
                else sb.Append("in a game (no map shown)");
                if (time.Length > 0) { sb.Append(", ").Append(time); data.Set("time", time); }
            }
            else
            {
                string where = scope == ToolScope.PreGame ? "new-game setup" : "main menu";
                if (Current.ProgramState != ProgramState.Entry && Current.ProgramState != ProgramState.Playing) where = "loading";
                data.Set("view", where);
                sb.Append(where);
            }
            var names = new List<string>();
            try
            {
                var ws = Find.WindowStack;
                if (ws != null)
                    foreach (var w in ws.Windows)
                    {
                        if (w == null || w is ImmediateWindow || IsRimlingWindow(w)) continue;
                        string n = w.GetType().Name;
                        if (!string.IsNullOrEmpty(w.optionalTitle)) n += " '" + Trunc(w.optionalTitle, 40) + "'";
                        names.Add(n);
                        if (names.Count >= 8) break;
                    }
            }
            catch { }
            if (names.Count > 0) sb.Append(". Open windows: ").Append(string.Join(", ", names));
            data["windows"] = JsonValue.ArrayOf(names);
            sb.Append('.');
            req.ScreenText = sb.ToString();
            req.ScreenData = data;
        }

        static string Trunc(string s, int n) => string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n) + "…";
    }
}
