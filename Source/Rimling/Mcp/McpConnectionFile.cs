using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Rimling.Core;
using Verse;

namespace Rimling.Mcp
{
    // Optional (settings.mcpWriteConnectionFile, default off): writes <SaveData>/Rimling/mcp-connection.json with the
    // endpoint URL and bearer token so external agents on this computer can connect without copy & paste.
    // On macOS/Linux the file is created with mode 0600 BEFORE the token is written; if that is not possible the
    // file is not written at all. The file is removed when the server stops or the setting is turned off.
    internal static class McpConnectionFile
    {
        const string FileName = "mcp-connection.json";
        static readonly object gate = new object();
        static string path;           // resolved on the main thread (GenFilePaths is a Verse API)
        static bool chmodBroken;

        [DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
        static extern int SysChmod(string pathname, uint mode);

        public static string FilePath => path;

        // MAIN THREAD (module init).
        public static void ResolvePath()
        {
            try { path = Path.Combine(Path.Combine(GenFilePaths.SaveDataFolderPath, "Rimling"), FileName); }
            catch (Exception e) { path = null; RLog.Exception("mcp connection file path", e); }
        }

        // Writes or removes the file according to the setting and the server state. Any thread.
        public static void Sync(IMcpHost host)
        {
            var s = RimlingMod.Settings;
            if (s != null && s.mcpWriteConnectionFile && host != null && host.Running) Write(host.Url, host.Token);
            else Remove();
        }

        public static void Remove()
        {
            lock (gate)
            {
                if (path == null) return;
                try { if (File.Exists(path)) File.Delete(path); }
                catch (Exception e) { McpLog.Warn("conn-file-delete", "could not delete " + FileName + ": " + e.Message); }
            }
        }

        static void Write(string url, string token)
        {
            lock (gate)
            {
                if (path == null || string.IsNullOrEmpty(url) || string.IsNullOrEmpty(token)) return;
                string tmp = path + ".tmp";
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    if (File.Exists(tmp)) File.Delete(tmp);
                    using (File.Create(tmp)) { }                       // empty file first ...
                    if (IsUnix() && !RestrictToOwner(tmp))           // ... locked down before the secret goes in
                    {
                        File.Delete(tmp);
                        McpLog.Warn("conn-file-perm", "could not restrict " + FileName + " to the current user; not writing it.");
                        return;
                    }
                    File.WriteAllText(tmp, BuildJson(url, token), new UTF8Encoding(false));
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                    RLog.Debug("MCP connection file written: " + path);
                }
                catch (Exception e)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    McpLog.Warn("conn-file-write", "could not write " + FileName + ": " + e.Message);
                }
            }
        }

        static string BuildJson(string url, string token)
        {
            int pid = 0;
            try { pid = System.Diagnostics.Process.GetCurrentProcess().Id; } catch { }
            var headers = JsonValue.NewObject().Set("Authorization", "Bearer " + token);
            return JsonValue.NewObject()
                .Set("server", "rimling")
                .Set("version", McpRpc.ServerVersion())
                .Set("transport", "streamable-http")
                .Set("url", url)
                .Set("token", token)
                .Set("headers", headers)
                .Set("pid", pid)
                .Set("writtenAtUtc", DateTime.UtcNow.ToString("o"))
                .Set("note", "Valid only while this RimWorld session runs. Keep this file private.")
                .ToJson();
        }

        static bool IsUnix()
        {
            var p = Environment.OSVersion.Platform;
            return p == PlatformID.Unix || p == PlatformID.MacOSX;
        }

        static bool RestrictToOwner(string file)
        {
            if (chmodBroken) return false;
            try { return SysChmod(file, 0x180 /* 0600 */) == 0; }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException || e is MarshalDirectiveException)
            {
                chmodBroken = true;
                return false;
            }
        }
    }
}
