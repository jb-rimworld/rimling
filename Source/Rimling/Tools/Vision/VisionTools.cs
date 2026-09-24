using System;
using System.IO;
using System.Text;
using Rimling.Core;

namespace Rimling.Tools.Vision
{
    // Image understanding: take_screenshot (the model looks at the game screen; never sent automatically) and the
    // developer helper save_screenshot_file (full-resolution PNG for Workshop pictures).
    // Offered only while enabled: take_screenshot with settings.visionEnabled, save_screenshot_file with
    // settings.debugLog. A switched-off tool keeps its registration with an empty Scope, so ToolRegistry.Available
    // (Brain and MCP tool lists) leaves it out; the flags are re-checked twice a second.
    [RimlingToolProvider]
    public static class VisionToolsProvider
    {
        public const string ScreenshotTool = "take_screenshot";
        public const string SaveFileTool = "save_screenshot_file";
        // Same value as Rimling.Llm.VisionSupport.ToolCategory: chat backends leave these tools out for models
        // without image input.
        public const string VisionCategory = "vision";

        public const int DefaultMaxWidth = 1280;
        public const int MinMaxWidth = 256, MaxMaxWidth = 2048;
        public const int JpgQuality = 80;
        const int CaptureTimeoutMs = 15000;

        static ToolDef shot, save;
        static bool subscribed;

        public static void Register()
        {
            shot = new ToolDef
            {
                Name = ScreenshotTool,
                Category = VisionCategory,
                Tier = ToolTier.Observe,
                Scope = ToolScope.Any,
                Mutates = false,
                Description = "Take a screenshot of the game screen right now and look at it (returned as an image, plus a short text: which screen, " +
                              "which map cells the camera shows, open windows). Use it when seeing helps: the player asks what you see or points at " +
                              "something on screen, a layout or base looks wrong, a window or dialog is unclear. Prefer text tools for facts " +
                              "(numbers, names, positions). Each screenshot costs input tokens, so take one only when it helps. " +
                              "Rimling's own windows are hidden in the picture unless hide_rimling=false.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                    "\"max_width\":{\"type\":\"integer\",\"description\":\"Longest side of the image in pixels (default " + DefaultMaxWidth + ", " + MinMaxWidth + ".." + MaxMaxWidth + "). Smaller = cheaper, larger = more detail.\"}," +
                    "\"hide_rimling\":{\"type\":\"boolean\",\"description\":\"Hide Rimling's own windows (creature, speech bubble, chat) in the picture (default true).\"}" +
                    "}}",
                ExecuteWorker = TakeScreenshot
            };
            save = new ToolDef
            {
                Name = SaveFileTool,
                Category = "dev",
                Tier = ToolTier.Observe,
                Scope = ToolScope.Any,
                Mutates = false,
                Description = "Developer helper (only while Rimling's debug log is on): save a full-resolution PNG screenshot of the game screen to " +
                              "<RimWorld save data>/Rimling/screenshots/<name>.png (an existing file of that name is replaced), e.g. for Steam Workshop pictures. " +
                              "Does not return the image; use take_screenshot to look at the screen.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                    "\"name\":{\"type\":\"string\",\"description\":\"File name without extension: letters, digits, '-', '_' (default: rimling_<date>_<time>).\"}," +
                    "\"hide_rimling\":{\"type\":\"boolean\",\"description\":\"Hide Rimling's own windows in the picture (default false: the creature is part of the shot).\"}" +
                    "}}",
                ExecuteWorker = SaveFile
            };
            ApplyAvailability();
            ToolRegistry.Register(shot);
            ToolRegistry.Register(save);
            if (!subscribed)
            {
                subscribed = true;
                RimlingRuntime.OnSlowUpdate += ApplyAvailability;
            }
        }

        // MAIN THREAD (slow update). Cheap.
        static void ApplyAvailability()
        {
            var s = RimlingMod.Settings;
            if (shot != null) shot.Scope = s != null && s.visionEnabled ? ToolScope.Any : (ToolScope)0;
            if (save != null) save.Scope = s != null && s.debugLog ? ToolScope.Any : (ToolScope)0;
        }

        // ---------- take_screenshot (WORKER THREAD) ----------
        static ToolResult TakeScreenshot(ToolContext ctx, JsonValue a)
        {
            var s = RimlingMod.Settings;
            if (s == null || !s.visionEnabled)
                return ToolResult.Fail("unavailable", "Looking at the screen is turned off in Rimling's settings. The player can turn it on there.");
            int maxSide = Math.Max(MinMaxWidth, Math.Min(MaxMaxWidth, a.GetInt("max_width", DefaultMaxWidth)));
            bool hide = a.GetBool("hide_rimling", true);

            var cap = ScreenCapturer.Capture(hide, true, CaptureTimeoutMs, ctx.Cancel);
            var fail = CaptureFailure(cap);
            if (fail != null) return fail;

            ImageScaler.FitInto(cap.Width, cap.Height, maxSide, out int dw, out int dh);
            byte[] jpg;
            try
            {
                var rgba = ImageScaler.Downscale(cap.Pixels, cap.Width, cap.Height, dw, dh);
                cap.Pixels = null;
                jpg = ImageScaler.EncodeJpg(rgba, dw, dh, JpgQuality);
            }
            catch (Exception e)
            {
                RLog.Debug("screenshot encoding failed: " + e.Message);
                return ToolResult.Fail("failed", "The screenshot could not be converted: " + e.Message);
            }
            if (jpg == null || jpg.Length == 0) return ToolResult.Fail("failed", "The screenshot could not be converted (empty image).");

            var image = LlmImage.FromBytes(jpg, "image/jpeg", dw, dh);
            int kb = (jpg.Length + 1023) / 1024;
            var text = new StringBuilder();
            text.Append("Screenshot of the game screen attached: ").Append(dw).Append('x').Append(dh).Append(" px JPEG (").Append(kb).Append(" KB)");
            if (dw != cap.Width || dh != cap.Height) text.Append(", scaled down from ").Append(cap.Width).Append('x').Append(cap.Height);
            text.Append(". ");
            if (hide) text.Append("Rimling's own windows are hidden in it. ");
            if (!string.IsNullOrEmpty(cap.ScreenText)) text.Append(cap.ScreenText);
            var data = JsonValue.NewObject()
                .Set("width", dw).Set("height", dh)
                .Set("source_width", cap.Width).Set("source_height", cap.Height)
                .Set("bytes", jpg.Length).Set("rimling_hidden", hide);
            if (cap.ScreenData != null) data["screen"] = cap.ScreenData;
            RLog.Debug("screenshot for the model: " + dw + "x" + dh + ", " + kb + " KB (caller " + ctx.Caller + ")");
            return ToolResult.Success(text.ToString().TrimEnd(), data).WithImage(image);
        }

        // ---------- save_screenshot_file (WORKER THREAD) ----------
        static ToolResult SaveFile(ToolContext ctx, JsonValue a)
        {
            var s = RimlingMod.Settings;
            if (s == null || !s.debugLog)
                return ToolResult.Fail("unavailable", "save_screenshot_file only works while Rimling's debug log is on (settings → Advanced).");
            string name = SafeName(a.GetString("name"));
            bool hide = a.GetBool("hide_rimling", false);

            var cap = ScreenCapturer.Capture(hide, false, CaptureTimeoutMs, ctx.Cancel);
            var fail = CaptureFailure(cap);
            if (fail != null) return fail;
            if (string.IsNullOrEmpty(cap.SaveDataFolder)) return ToolResult.Fail("failed", "RimWorld's save data folder is unknown.");

            string path;
            byte[] png;
            try
            {
                var rgba = ImageScaler.ToBytes(cap.Pixels, cap.Width, cap.Height);
                cap.Pixels = null;
                png = ImageScaler.EncodePng(rgba, cap.Width, cap.Height);
                if (png == null || png.Length == 0) return ToolResult.Fail("failed", "The screenshot could not be converted (empty image).");
                string dir = Path.Combine(Path.Combine(cap.SaveDataFolder, "Rimling"), "screenshots");
                Directory.CreateDirectory(dir);
                path = Path.Combine(dir, name + ".png");
                File.WriteAllBytes(path, png);
            }
            catch (Exception e)
            {
                RLog.Debug("saving a screenshot failed: " + e.Message);
                return ToolResult.Fail("failed", "The screenshot could not be saved: " + e.Message);
            }
            int kb = (png.Length + 1023) / 1024;
            RLog.Msg("screenshot saved: " + path + " (" + cap.Width + "x" + cap.Height + ", " + kb + " KB)");
            var data = JsonValue.NewObject().Set("path", path).Set("width", cap.Width).Set("height", cap.Height).Set("bytes", png.Length).Set("rimling_hidden", hide);
            if (cap.ScreenData != null) data["screen"] = cap.ScreenData;
            return ToolResult.Success("Saved a " + cap.Width + "x" + cap.Height + " PNG (" + kb + " KB) to " + path + ". " + (cap.ScreenText ?? ""), data);
        }

        static ToolResult CaptureFailure(CaptureRequest cap)
        {
            if (cap == null) return ToolResult.Fail("failed", "The screenshot failed.");
            if (cap.Error == null && cap.Pixels != null && cap.Width > 0 && cap.Height > 0) return null;
            switch (cap.Error)
            {
                case "cancelled": return ToolResult.Fail("cancelled", "The request was cancelled before the screenshot was taken.");
                case "timeout": return ToolResult.Fail("unavailable", "The game did not draw a frame in time (minimized, frozen or loading?). Try again in a moment.");
                case "main_thread": return ToolResult.Fail("failed", "Screenshots must be requested off the game's main thread.");
                default: return ToolResult.Fail("failed", "The screenshot failed: " + (cap.Error ?? "no picture"));
            }
        }

        static string SafeName(string raw)
        {
            var sb = new StringBuilder();
            foreach (char c in (raw ?? "").Trim())
            {
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_') sb.Append(c);
                else if (c == ' ' || c == '.') sb.Append('_');
                if (sb.Length >= 64) break;
            }
            string name = sb.ToString().Trim('_');
            if (name.EndsWith("_png", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4).TrimEnd('_');
            return name.Length > 0 ? name : "rimling_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
        }
    }
}
