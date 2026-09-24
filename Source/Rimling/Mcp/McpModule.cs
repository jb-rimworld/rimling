using System;
using Rimling.Core;

namespace Rimling.Mcp
{
    // Owns the in-game MCP server: registers it as RimlingServices.Mcp, starts it when settings.mcpEnabled,
    // and follows later setting changes (on/off immediately, a new port after it stayed unchanged for 2 s,
    // so typing "47855" digit by digit does not restart the listener five times; the optional connection
    // file for external agents is written/removed when settings.mcpWriteConnectionFile changes).
    [RimlingStartup(60)]
    public static class McpModule
    {
        const float PortDebounceSeconds = 2f;

        static McpServer server;
        static bool subscribed;
        static bool lastEnabled;
        static int lastPort;
        static float portChangedAt = -1f;
        static bool lastWriteFile;

        public static McpServer Server => server;

        public static void Init()
        {
            try
            {
                if (server == null) server = new McpServer();
                RimlingServices.Mcp = server;
                McpConnectionFile.ResolvePath();
                McpConnectionFile.Remove();   // never leave a stale token from a previous session behind
                var s = RimlingMod.Settings;
                lastEnabled = s?.mcpEnabled ?? true;
                lastPort = s?.mcpPort ?? 0;
                lastWriteFile = s?.mcpWriteConnectionFile ?? false;
                if (lastEnabled) server.Start();
                else RLog.Debug("MCP server disabled in settings.");
                if (!subscribed) { RimlingRuntime.OnSlowUpdate += SlowUpdate; subscribed = true; }
            }
            catch (Exception e) { RLog.Exception("mcp init", e); }
        }

        public static void Shutdown()
        {
            if (subscribed) { RimlingRuntime.OnSlowUpdate -= SlowUpdate; subscribed = false; }
            try { server?.Stop(); } catch (Exception e) { RLog.Exception("mcp shutdown", e); }
        }

        // MAIN THREAD, ~every 0.5 s.
        static void SlowUpdate()
        {
            try
            {
                var s = RimlingMod.Settings;
                if (s == null || server == null) return;
                if (s.mcpWriteConnectionFile != lastWriteFile)
                {
                    lastWriteFile = s.mcpWriteConnectionFile;
                    McpConnectionFile.Sync(server);
                }
                if (s.mcpEnabled != lastEnabled)
                {
                    lastEnabled = s.mcpEnabled;
                    lastPort = s.mcpPort;
                    portChangedAt = -1f;
                    if (lastEnabled) server.Start(); else server.Stop();
                    return;
                }
                float now = UnityEngine.Time.realtimeSinceStartup;
                if (s.mcpPort != lastPort)
                {
                    lastPort = s.mcpPort;
                    portChangedAt = now;
                    return;
                }
                if (portChangedAt >= 0f && now - portChangedAt >= PortDebounceSeconds)
                {
                    portChangedAt = -1f;
                    bool validFixedPort = s.mcpPort >= 1024 && s.mcpPort <= 65535;
                    if (s.mcpEnabled && server.Running && validFixedPort && s.mcpPort != server.Port)
                    {
                        RLog.Msg("MCP port changed in settings; restarting the server.");
                        server.Stop();
                        server.Start();
                    }
                }
            }
            catch (Exception e) { RLog.Exception("mcp settings watch", e); }
        }
    }
}
