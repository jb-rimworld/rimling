using System;
using UnityEngine;
using Verse;

namespace Rimling.Core
{
    // A persistent MonoBehaviour (survives scene changes) that gives us an Update loop in the
    // main menu, during loading and in-game (also while paused). Modules subscribe to OnUpdate.
    public class RimlingRuntime : MonoBehaviour
    {
        public static RimlingRuntime Instance;
        public static event Action OnUpdate;        // every frame, main thread
        public static event Action OnSlowUpdate;    // ~every 0.5 s real time, main thread
        public static event Action OnQuit;
        float nextSlow;

        public static void Ensure()
        {
            if (Instance != null) return;
            var go = new GameObject("RimlingRuntime");
            UnityEngine.Object.DontDestroyOnLoad(go);
            Instance = go.AddComponent<RimlingRuntime>();
        }

        void Awake() { RimlingMainThread.CaptureMainThread(); }

        void Update()
        {
            RimlingMainThread.Drain();
            try { OnUpdate?.Invoke(); } catch (Exception e) { RLog.Exception("OnUpdate", e); }
            if (Time.realtimeSinceStartup >= nextSlow)
            {
                nextSlow = Time.realtimeSinceStartup + 0.5f;
                try { RimlingMod.FlushPendingSave(); } catch (Exception e) { RLog.Exception("deferred settings save", e); }
                try { OnSlowUpdate?.Invoke(); } catch (Exception e) { RLog.Exception("OnSlowUpdate", e); }
            }
        }

        void OnApplicationQuit()
        {
            try { OnQuit?.Invoke(); } catch (Exception e) { RLog.Exception("OnQuit", e); }
            try { RimlingMod.FlushPendingSave(); } catch (Exception e) { RLog.Exception("settings save on quit", e); }
        }
    }
}
