using System;
using System.Security.Cryptography;
using System.Text;

namespace Rimling.Mcp
{
    // Bearer-token authentication for the local MCP endpoint.
    // The token is 32 random bytes (hex), created once per game session (process), so restarting the
    // listener (port change, off/on) keeps already configured CLI clients working until RimWorld restarts.
    // The token is NEVER logged; the UI shows it to the player.
    internal static class McpAuth
    {
        public static readonly string Token = NewHex(32);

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
        public static bool IsAuthorized(string authorizationHeader)
        {
            if (string.IsNullOrEmpty(authorizationHeader)) return false;
            string h = authorizationHeader.Trim();
            const string prefix = "Bearer ";
            if (h.Length <= prefix.Length || !h.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            return ConstantTimeEquals(h.Substring(prefix.Length).Trim(), Token);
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
