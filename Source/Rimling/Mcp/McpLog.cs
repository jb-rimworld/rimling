using System;
using System.Collections.Generic;
using Rimling.Core;

namespace Rimling.Mcp
{
    // Rate-limited warnings for the MCP server: each key at most once per minute (thread-safe),
    // so a misbehaving client can never flood the player's log. Never pass tokens or headers here.
    internal static class McpLog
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
            RLog.Warn("[MCP] " + RLog.Redact(message));
        }
    }
}
