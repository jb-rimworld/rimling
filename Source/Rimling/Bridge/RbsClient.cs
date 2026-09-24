using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Rimling.Core;
using Verse;

namespace Rimling.Bridge
{
    // In-process access to RimBridgeServer (RBS) through its public SDK, purely by reflection:
    // Rimling has NO compile-time reference to any RBS assembly, so it loads and works without RBS.
    //
    // Call path (research/rbs-integration.md §1.3):
    //   RimBridgeServer.Sdk.RimBridge.Tools  (IRimBridgeToolClient)
    //     .CallAsync(string idOrAlias, object args, RimBridgeToolCallOptions options, CancellationToken ct)
    //     -> Task<RimBridgeToolCallResult<object>> { Success, OperationId, Status, Result, Error{Code,Message} }
    //
    // Rules enforced here:
    //   * NEVER wait for an RBS task on the main thread (MainThread-kind tools would deadlock forever,
    //     UI tools would freeze the game until their repaint timeout). Call() refuses on the main thread.
    //   * RBS allows only ONE pending layout capture / click / scroll / hover process-wide, so UI calls are
    //     serialized through uiGate. The gate is released when the RBS task really finishes, not when we
    //     stop waiting, so a timed-out call can never collide with the next one.
    public static class RbsClient
    {
        public const string PackageId = "brrainz.rimbridgeserver";
        const string SdkAssemblyName = "RimBridgeServer.Sdk";
        const string SdkTypeName = "RimBridgeServer.Sdk.RimBridge";
        const string MainAssemblyName = "RimBridgeServer";
        const int UiGateWaitMs = 15000;

        static readonly object gate = new object();
        static readonly SemaphoreSlim uiGate = new SemaphoreSlim(1, 1);
        static readonly List<Type> sdkCandidates = new List<Type>();
        static Type readyType;              // the SDK copy whose host is set (cached once found)
        static bool detected;
        static bool modActive;
        static bool mainAssemblyLoaded;

        // True when RBS is installed+active and its SDK type is loadable. Stable after Detect().
        public static bool Present { get; private set; }

        // MAIN THREAD (startup). Safe to call more than once.
        public static void Detect()
        {
            lock (gate)
            {
                if (detected) return;
                detected = true;
                // Not dead code: when a player has BOTH a local copy and the Workshop copy of RBS, RimWorld renames
                // the Workshop copy's id to "<packageId>_steam" (ModLister.TryAddMod / ModMetaData.SteamModPostfix),
                // and that is the id ModsConfig.IsActive sees if the Workshop copy is the active one.
                try { modActive = ModsConfig.IsActive(PackageId) || ModsConfig.IsActive(PackageId + ModMetaData.SteamModPostfix); }
                catch { modActive = false; }
                Assembly[] asms;
                try { asms = AppDomain.CurrentDomain.GetAssemblies(); }
                catch { asms = new Assembly[0]; }
                foreach (var asm in asms)
                {
                    string name;
                    try { name = asm.GetName().Name; } catch { continue; }
                    if (name == MainAssemblyName) mainAssemblyLoaded = true;
                    if (name != SdkAssemblyName) continue;
                    try
                    {
                        var t = asm.GetType(SdkTypeName, false);
                        if (t != null && t.GetProperty("IsReady", BindingFlags.Public | BindingFlags.Static) != null) sdkCandidates.Add(t);
                    }
                    catch (Exception e) { BridgeLog.Warn("sdk-type", "could not inspect " + SdkAssemblyName + ": " + e.Message); }
                }
                Present = sdkCandidates.Count > 0 && (modActive || mainAssemblyLoaded);
                if (modActive && sdkCandidates.Count == 0)
                    BridgeLog.Warn("sdk-missing", "RimBridgeServer is active but its SDK (" + SdkTypeName + ") was not found; UI fallback tools are disabled.");
            }
        }

        // True once RBS finished its startup (first main-menu frame) and accepts tool calls. Any thread; cheap.
        public static bool Ready
        {
            get
            {
                object tools = GetToolClient(out _, out var exists, out _);
                if (tools == null || exists == null) return false;
                try { return (bool)exists.Invoke(tools, new object[] { "rimbridge/ping" }); }
                catch { return false; }
            }
        }

        static bool IsUiTool(string id) =>
            id == "rimworld/get_ui_layout" || id == "rimworld/click_ui_target" || id == "rimworld/scroll_ui_target"
            || id == "rimworld/set_hover_target" || id == "rimworld/clear_hover_target" || id == "rimworld/take_screenshot";

        // Returns the IRimBridgeToolClient instance (or null + reason). Resolves the ready SDK copy lazily.
        static object GetToolClient(out string whyNot, out MethodInfo exists, out MethodInfo callAsync)
        {
            whyNot = null; exists = null; callAsync = null;
            if (!Present) { whyNot = "RimBridgeServer is not installed or not active."; return null; }
            Type t = readyType;
            if (t == null)
            {
                lock (gate)
                {
                    foreach (var c in sdkCandidates)
                    {
                        try
                        {
                            var ready = c.GetProperty("IsReady", BindingFlags.Public | BindingFlags.Static)?.GetValue(null, null);
                            if (ready is bool b && b) { readyType = c; break; }
                        }
                        catch { }
                    }
                    t = readyType;
                }
            }
            if (t == null) { whyNot = "RimBridgeServer is still starting (it becomes ready once the main menu is shown). Try again in a few seconds."; return null; }
            try
            {
                var toolsProp = t.GetProperty("Tools", BindingFlags.Public | BindingFlags.Static);
                if (toolsProp == null) { whyNot = "This RimBridgeServer version is not compatible (no Tools client)."; return null; }
                object client = toolsProp.GetValue(null, null);   // throws RimBridgeNotReadyException while not ready
                if (client == null) { whyNot = "RimBridgeServer tool client unavailable."; return null; }
                ResolveMethods(toolsProp.PropertyType, out exists, out callAsync);
                if (exists == null || callAsync == null) { whyNot = "This RimBridgeServer version is not compatible (CallAsync not found)."; return null; }
                return client;
            }
            catch (TargetInvocationException tie) { whyNot = DescribeException(tie.InnerException ?? tie); return null; }
            catch (Exception e) { whyNot = DescribeException(e); return null; }
        }

        static Type methodsFor;
        static MethodInfo cachedExists, cachedCall;

        static void ResolveMethods(Type clientInterface, out MethodInfo exists, out MethodInfo callAsync)
        {
            lock (gate)
            {
                if (methodsFor != clientInterface)
                {
                    cachedExists = clientInterface.GetMethod("Exists", new[] { typeof(string) });
                    cachedCall = null;
                    foreach (var m in clientInterface.GetMethods())
                    {
                        if (m.Name != "CallAsync" || m.IsGenericMethodDefinition) continue;
                        var ps = m.GetParameters();
                        if (ps.Length == 4 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(object)
                            && ps[3].ParameterType == typeof(CancellationToken) && typeof(Task).IsAssignableFrom(m.ReturnType))
                        { cachedCall = m; break; }
                    }
                    methodsFor = clientInterface;
                }
                exists = cachedExists;
                callAsync = cachedCall;
            }
        }

        // WORKER THREAD ONLY. Calls an RBS tool and waits (on this worker) up to waitMs for the result.
        // args: plain values only (string, bool, int, long, double, float, null).
        public static RbsResult Call(string toolId, Dictionary<string, object> args, int waitMs)
        {
            if (RimlingMainThread.IsMainThread)
                return RbsResult.Fail("wrong_thread", "RimBridgeServer calls must not run on the game's main thread.");
            object client = GetToolClient(out var whyNot, out _, out var callAsync);
            if (client == null) return RbsResult.Fail(Present ? "not_ready" : "unavailable", whyNot);

            bool ui = IsUiTool(toolId);
            if (ui && !uiGate.Wait(UiGateWaitMs))
                return RbsResult.Fail("busy", "Another UI action is still running in RimBridgeServer; try again in a moment.");

            Task task;
            try
            {
                task = callAsync.Invoke(client, new object[] { toolId, args ?? new Dictionary<string, object>(), null, CancellationToken.None }) as Task;
            }
            catch (Exception e)
            {
                if (ui) uiGate.Release();
                var inner = e is TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : e;
                return RbsResult.Fail(IsNotReady(inner) ? "not_ready" : "failed", DescribeException(inner));
            }
            if (task == null)
            {
                if (ui) uiGate.Release();
                return RbsResult.Fail("failed", "RimBridgeServer returned no task.");
            }
            if (ui) task.ContinueWith(_ => { try { uiGate.Release(); } catch { } }, TaskContinuationOptions.ExecuteSynchronously);

            try
            {
                if (!task.Wait(Math.Max(500, waitMs)))
                    return RbsResult.Fail("timeout", "RimBridgeServer did not answer within " + (waitMs / 1000) + " s (is the game loading or minimized?).");
            }
            catch (AggregateException ae)
            {
                var inner = ae.Flatten().InnerException ?? ae;
                return RbsResult.Fail(IsNotReady(inner) ? "not_ready" : "failed", DescribeException(inner));
            }
            catch (Exception e) { return RbsResult.Fail("failed", DescribeException(e)); }

            return ReadResult(task);
        }

        // Reads RimBridgeToolCallResult<object> { Success, OperationId, Status, Result, Error } by reflection.
        static RbsResult ReadResult(Task task)
        {
            try
            {
                object envelope = GetTaskResult(task);
                if (envelope == null) return RbsResult.Fail("failed", "RimBridgeServer returned an empty result.");
                var et = envelope.GetType();
                bool success = et.GetProperty("Success")?.GetValue(envelope, null) is bool b && b;
                object raw = et.GetProperty("Result")?.GetValue(envelope, null);
                object err = et.GetProperty("Error")?.GetValue(envelope, null);
                var res = new RbsResult
                {
                    OperationId = et.GetProperty("OperationId")?.GetValue(envelope, null) as string,
                    Status = et.GetProperty("Status")?.GetValue(envelope, null) as string,
                    Payload = RbsJson.ToJsonValue(raw)
                };
                // Mirrors the SDK's Succeeded(): envelope success AND payload.success != false.
                bool payloadFailed = res.Payload != null && res.Payload.IsObject && res.Payload["success"] != null
                                     && res.Payload["success"].IsBool && !res.Payload["success"].Bool;
                res.Ok = success && !payloadFailed;
                if (!res.Ok)
                {
                    string msg = null;
                    if (err != null) msg = err.GetType().GetProperty("Message")?.GetValue(err, null) as string;
                    if (string.IsNullOrEmpty(msg) && res.Payload != null && res.Payload.IsObject) msg = res.Payload.GetString("message");
                    res.ErrorCode = "failed";
                    res.Error = string.IsNullOrEmpty(msg) ? "RimBridgeServer reported a failure (" + (res.Status ?? "unknown") + ")." : msg;
                }
                return res;
            }
            catch (Exception e) { return RbsResult.Fail("failed", "Could not read the RimBridgeServer result: " + e.Message); }
        }

        // Task<T>.Result of a completed task, found on the generic base type (robust against subclasses).
        static object GetTaskResult(Task task)
        {
            for (var t = task.GetType(); t != null; t = t.BaseType)
            {
                if (!t.IsGenericType || t.GetGenericTypeDefinition() != typeof(Task<>)) continue;
                var p = t.GetProperty("Result", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                return p?.GetValue(task, null);
            }
            return null;
        }

        static bool IsNotReady(Exception e) => e != null && e.GetType().Name == "RimBridgeNotReadyException";

        static string DescribeException(Exception e)
        {
            if (e == null) return "Unknown error.";
            if (IsNotReady(e)) return "RimBridgeServer is still starting. Try again in a few seconds.";
            if (e is TypeLoadException || e is MissingMethodException || e is MissingFieldException)
                return "This RimBridgeServer version is not compatible with Rimling (" + e.GetType().Name + ").";
            return e.GetType().Name + ": " + e.Message;
        }
    }
}
