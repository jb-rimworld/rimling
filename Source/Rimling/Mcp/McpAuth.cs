#pragma warning disable SYSLIB0023 // RNGCryptoServiceProvider is what the net472 builds share
using System;
using System.Security.Cryptography;
using System.Text;

namespace Rimling.Mcp
{
    // Who sent an MCP request.
    internal enum McpIdentity
    {
        None,       // no or wrong token → 401
        External,   // the normal token (shown to the player, connection file): external MCP clients
        Agent       // the agent token: only Rimling's own CLI brain sessions
    }

    // Bearer-token authentication for the local MCP endpoint.
    // Both tokens are 32 random bytes (hex), created once per game session (process), so restarting the
    // listener (port change, off/on) keeps already configured CLI clients working until RimWorld restarts.
    // Token is for external clients (the UI shows it; the optional connection file holds it). AgentToken is only
    // handed to the CLI processes Rimling starts itself; only its calls are bound to the Brain's running turn.
    // Tokens are NEVER logged.
    internal static class McpAuth
    {
        public static readonly string Token = NewHex(32);
        public static readonly string AgentToken = NewHex(32);

        public static string NewSessionId() => NewHex(16);

        static string NewHex(int byteCount)
        {
            var bytes = new byte[byteCount];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);
            var sb = new StringBuilder(byteCount * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        // Expects "Authorization: Bearer <token>". Constant-time comparison over the expected token length.
        public static bool IsAuthorized(string authorizationHeader) => Identify(authorizationHeader) != McpIdentity.None;

        public static McpIdentity Identify(string authorizationHeader)
        {
            if (string.IsNullOrEmpty(authorizationHeader)) return McpIdentity.None;
            string h = authorizationHeader.Trim();
            const string prefix = "Bearer ";
            if (h.Length <= prefix.Length || !h.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return McpIdentity.None;
            string presented = h.Substring(prefix.Length).Trim();
            // Both comparisons always run, so the timing does not tell which token matched.
            bool agent = ConstantTimeEquals(presented, AgentToken);
            bool external = ConstantTimeEquals(presented, Token);
            if (agent) return McpIdentity.Agent;
            return external ? McpIdentity.External : McpIdentity.None;
        }

        static bool ConstantTimeEquals(string presented, string expected)
        {
            if (presented == null || expected == null) return false;
            int diff = presented.Length ^ expected.Length;
            for (int i = 0; i < expected.Length; i++)
            {
                char p = i < presented.Length ? presented[i] : '\0';
                diff |= p ^ expected[i];
            }
            return diff == 0;
        }
    }
}
