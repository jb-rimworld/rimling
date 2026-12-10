namespace Rimling.Core
{
    // "The model answers but never acts" (own-provider path): local models whose chat template has no tool support answer
    // nicely but never call a tool, so Rimling can only talk. After Threshold turns in a row in which tools were offered
    // (a chat request or an autopilot cycle) and the model made no tool call at all, not even a written one, the player
    // gets ONE notice for this model. A tool call resets the count; another model or address starts over. Pure.
    public sealed class ToolUseWatch
    {
        public const int Threshold = 3;
        string model;
        int streak;
        bool shown, everCalled;

        public int Streak => streak;
        public bool Shown => shown;

        // applies: own-provider path, tools were offered, a chat request with full tools or an autopilot cycle that ended
        // normally. modelKey: address + model. Returns true exactly when the notice should be shown now.
        public bool NoteTurn(bool applies, string modelKey, int toolCalls)
        {
            if (!applies) return false;
            modelKey = modelKey ?? "";
            if (modelKey != model) { model = modelKey; streak = 0; shown = false; everCalled = false; }
            if (toolCalls > 0) { streak = 0; everCalled = true; return false; }
            if (everCalled || shown) return false;   // a model that has acted before is not "never acts"; never nag twice
            streak++;
            if (streak < Threshold) return false;
            shown = true;
            return true;
        }
    }
}
