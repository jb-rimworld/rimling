namespace Rimling.Core
{
    // Pure lifecycle rules: only an observed native success can produce completed.
    public static class NativeOrderRules
    {
        public static bool Active(string status) => status == "accepted" || status == "in_progress";
        public static string Reconcile(string status, bool current, bool queued)
            => !Active(status) ? status : current ? "in_progress" : queued ? "accepted" : "unknown";
        public static string EndStatus(bool succeeded, bool interrupted)
            => succeeded ? "completed" : interrupted ? "superseded" : "blocked";
        public static bool FollowUpAllowed(bool sameGame, int issuedGeneration, int currentGeneration, bool pawnAvailable)
            => sameGame && issuedGeneration == currentGeneration && pawnAvailable;
    }
}
