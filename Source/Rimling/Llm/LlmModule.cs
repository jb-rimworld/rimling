using System;
using Rimling.Core;

namespace Rimling.Llm
{
    // Startup: registers the LLM service, model catalog, OpenRouter login and the "openrouter"/"custom"
    // chat backends. CLI backends are registered by the Cli module.
    [RimlingStartup(30)]
    public static class LlmModule
    {
        static bool started;

        public static void Init()
        {
            if (started) return;
            started = true;
            LlmText.Warm();

            var service = new LlmService();
            try { service.Ledger.Load(); } catch (Exception e) { RLog.Exception("spend log", e); }
            RimlingServices.Llm = service;

            var catalog = new ModelCatalog();
            RimlingServices.Catalog = catalog;
            RimlingServices.OpenRouterAuth = new OpenRouterAuth();

            LlmBackends.Register("openrouter", () => new OpenAiCompatBackend(CompatFlavor.OpenRouter));
            LlmBackends.Register("custom", () => new OpenAiCompatBackend(CompatFlavor.Custom));

            bool stale = catalog.LoadCache();
            var s = RimlingMod.Settings;
            // Refresh a stale list in the background (free, no live tests) when OpenRouter is or may be used.
            if (stale && s != null && (s.billingPath == BillingPath.OpenRouter || !string.IsNullOrWhiteSpace(s.openRouterKey)))
                catalog.Refresh(false, null);

            lastLanguage = Verse.LanguageDatabase.activeLanguage;
            RimlingRuntime.OnSlowUpdate += SlowUpdate;
        }

        public static void Shutdown()
        {
            try { RimlingServices.OpenRouterAuth?.Cancel(); } catch { }
            try { LlmService.Instance?.Ledger.FlushIfDirty(true); } catch { }
        }

        static void SlowUpdate()
        {
            try
            {
                var lang = Verse.LanguageDatabase.activeLanguage;
                LlmText.CheckLanguageChanged();
                if (!ReferenceEquals(lang, lastLanguage)) { lastLanguage = lang; ModelCatalog.Instance?.OnLanguageChanged(); }
                LlmService.Instance?.Ledger.FlushIfDirty();
            }
            catch (Exception e)
            {
                if ((DateTime.UtcNow - lastError).TotalSeconds > 60) { lastError = DateTime.UtcNow; RLog.Exception("Llm slow update", e); }
            }
        }

        static object lastLanguage;
        static DateTime lastError = DateTime.MinValue;
    }
}
