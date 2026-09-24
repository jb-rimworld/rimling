using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Llm
{
    // Which chat models can look at images (e.g. the take_screenshot tool). Any thread.
    // The Brain cannot reference this module: it reads ModelInfo.SupportsImages via RimlingServices.Catalog.Find(id);
    // this class is for Llm itself and for modules that do reference Llm (UI).
    public static class VisionSupport
    {
        // ToolDef.Category of tools whose result is mainly an image. Such tools are only offered to models that
        // take image input (see OpenAiCompatBackend.BuildBody).
        public const string ToolCategory = "vision";

        // Models (by "provider key|model id") that rejected a request with images during this session.
        static readonly HashSet<string> rejected = new HashSet<string>(StringComparer.Ordinal);

        // true/false when known, null when unknown (model not in the catalog, custom provider, catalog not loaded).
        public static bool? ForModel(string modelId, string providerKey = "openrouter")
        {
            if (string.IsNullOrWhiteSpace(modelId)) return null;
            if (WasRejected(providerKey, modelId)) return false;
            return providerKey == "openrouter" ? ModelCatalog.SupportsImages(modelId) : null;
        }

        // The model that answers chat right now. null = unknown; CLI backends get images as MCP "image" content
        // and whether the model sees them depends on the CLI.
        public static bool? CurrentModelSupportsImages()
        {
            try
            {
                var s = RimlingMod.Settings;
                if (s == null) return null;
                switch (s.billingPath)
                {
                    case BillingPath.OpenRouter:
                        return ForModel(OpenAiCompatBackend.ResolveModels(s, null, out _));
                    case BillingPath.Custom:
                        string model = (s.customTextModel ?? "").Trim();
                        return ForModel(model, OpenAiCompatBackend.CustomProviderKey(s));
                    default:
                        return null;
                }
            }
            catch { return null; }
        }

        internal static bool WasRejected(string providerKey, string modelId)
        {
            if (string.IsNullOrEmpty(modelId)) return false;
            lock (rejected) return rejected.Contains((providerKey ?? "") + "|" + modelId.Trim());
        }

        internal static void MarkRejected(string providerKey, string modelId)
        {
            if (string.IsNullOrEmpty(modelId)) return;
            bool added;
            lock (rejected) added = rejected.Add((providerKey ?? "") + "|" + modelId.Trim());
            if (added) RLog.Msg("the model " + modelId.Trim() + " does not take images; screenshots are left out for it from now on.");
        }

        // Every image of every message (for the "does this request carry images" check).
        public static bool AnyImages(List<LlmMessage> messages)
        {
            if (messages == null) return false;
            foreach (var m in messages) if (m != null && m.HasImages) return true;
            return false;
        }
    }
}
