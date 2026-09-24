using System;
using System.Collections.Generic;

namespace Rimling.Llm
{
    // Endpoints and attribution headers for openrouter.ai.
    public static class OpenRouterApi
    {
        public const string Base = "https://openrouter.ai/api/v1";
        public const string ChatUrl = Base + "/chat/completions";
        public const string ModelsUrl = Base + "/models";
        public const string SpeechUrl = Base + "/audio/speech";
        public const string TranscriptionUrl = Base + "/audio/transcriptions";
        public const string KeyUrl = Base + "/key";
        public const string GenerationUrl = Base + "/generation";   // ?id=<x-generation-id>: billed cost of one call
        public const string AuthKeysUrl = Base + "/auth/keys";
        public const string AuthorizeUrl = "https://openrouter.ai/auth";
        public const string Referer = "https://github.com/juliusberger00/rimling";
        public const string Title = "Rimling";

        // Authorization only when a key is given (model lists work without one).
        public static Dictionary<string, string> Headers(string key)
        {
            var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["HTTP-Referer"] = Referer,
                ["X-Title"] = Title,
            };
            if (!string.IsNullOrEmpty(key)) h["Authorization"] = "Bearer " + key.Trim();
            return h;
        }
    }
}
