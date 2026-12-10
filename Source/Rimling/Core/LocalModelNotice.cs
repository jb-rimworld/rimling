namespace Rimling.Core
{
    // A finished, translated sentence about the model on the player's computer (e.g. "LM Studio runs it with only 4096
    // tokens of context"), posted by the Llm module from any thread and shown once in the chat by the Brain. Modules talk
    // through Core only, so this small mailbox sits here.
    public static class LocalModelNotice
    {
        static readonly object gate = new object();
        static string pending;

        public static void Post(string text) { if (!string.IsNullOrEmpty(text)) lock (gate) pending = text; }

        public static string Take() { lock (gate) { string t = pending; pending = null; return t; } }
    }
}
