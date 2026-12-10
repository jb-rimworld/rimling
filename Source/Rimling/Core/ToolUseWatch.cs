using System;
using System.Collections.Generic;

namespace Rimling.Core
{
    // "The model answers but never acts" (own-provider path): local models whose chat template has no tool support answer
    // nicely but never call a tool, so Rimling can only talk. Only turns in which an action was clearly expected count
    // (see ActionExpected): after Threshold such turns in a row without any tool call, not even a written one, the player
    // gets ONE notice for this model. Greetings, questions and quiet autopilot cycles never count. A tool call in any turn
    // resets the count and marks the model as able to act; another model or address starts over. Pure.
    public sealed class ToolUseWatch
    {
        public const int Threshold = 3;
        string model;
        int streak;
        bool shown, everCalled;

        public int Streak => streak;
        public bool Shown => shown;

        // eligible: own-provider path, tools were offered, the turn ended normally (chat with full tools or an autopilot
        // cycle). actionExpected: ActionExpected(...) for this turn. modelKey: address + model.
        // Returns true exactly when the notice should be shown now.
        public bool NoteTurn(bool eligible, bool actionExpected, string modelKey, int toolCalls)
        {
            if (!eligible) return false;
            modelKey = modelKey ?? "";
            if (modelKey != model) { model = modelKey; streak = 0; shown = false; everCalled = false; }
            if (toolCalls > 0) { streak = 0; everCalled = true; return false; }
            if (!actionExpected) return false;          // small talk / a quiet cycle: neither counts nor breaks the streak
            if (everCalled || shown) return false;      // a model that has acted before is not "never acts"; never nag twice
            streak++;
            if (streak < Threshold) return false;
            shown = true;
            return true;
        }

        // Written-call markers of the common formats; text that carries one tried to call a tool (Rimling could not run it).
        static readonly string[] Markers =
        {
            "<tool_call", "</tool_call", "[tool_calls]", "[tool_request]", "<|python_tag|>", "tool_code", "<function=",
            "\"arguments\"", "\"parameters\"", "default_api.", "\"tool_calls\""
        };

        // Was an action clearly expected in this turn? Language-independent signals only (the reply can be in any of 14
        // languages): the model's visible answer still holds an attempted tool call (a written call in a format Rimling
        // could not run, or the name of an offered tool), the player said yes to a help offer, or an autopilot cycle that
        // must act (orientation of a new run, defence against a threat). Ordinary chat and quiet autopilot cycles are not.
        public static bool ActionExpected(bool chat, bool autopilot, bool acceptedOffer, bool autopilotMustAct, string reply, ICollection<string> offered)
        {
            if (chat && acceptedOffer) return true;
            if (autopilot && autopilotMustAct) return true;
            if (!chat && !autopilot) return false;
            return LooksLikeToolAttempt(reply, offered);
        }

        public static bool LooksLikeToolAttempt(string reply, ICollection<string> offered)
        {
            if (string.IsNullOrEmpty(reply)) return false;
            string low = reply.ToLowerInvariant();
            foreach (var m in Markers) if (low.Contains(m)) return true;
            if (offered != null)
                foreach (var name in offered)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    // snake_case names are never ordinary words; one-word names ("notebook") only count as name(…)
                    if (name.IndexOf('_') >= 0 ? ContainsWord(reply, name) : reply.IndexOf(name + "(", StringComparison.Ordinal) >= 0) return true;
                }
            return false;
        }

        static bool ContainsWord(string text, string word)
        {
            int i = 0;
            while ((i = text.IndexOf(word, i, StringComparison.Ordinal)) >= 0)
            {
                bool left = i == 0 || !IsWordChar(text[i - 1]);
                int end = i + word.Length;
                bool right = end >= text.Length || !IsWordChar(text[end]);
                if (left && right) return true;
                i = end;
            }
            return false;
        }

        static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
    }
}
