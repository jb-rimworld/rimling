using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Bridge
{
    // Rate-limited warnings for the bridge: the same key is logged at most once per minute,
    // so a missing/broken RimBridgeServer can never spam the player's log. Thread-safe.
    internal static class BridgeLog
    {
        static readonly Dictionary<string, DateTime> lastLogged = new Dictionary<string, DateTime>();

        public static void Warn(string key, string message)
        {
            lock (lastLogged)
            {
                var now = DateTime.UtcNow;
                if (lastLogged.TryGetValue(key, out var t) && (now - t).TotalSeconds < 60) return;
                lastLogged[key] = now;
            }
            RLog.Warn("[Bridge] " + message);
        }
    }
}
