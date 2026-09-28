using System;
using System.Collections.Generic;
using UnityEngine;

namespace Rimling.Core
{
    // Cross-module service interfaces. Modules only talk to each other through these, so each
    // module compiles against Core alone. Implementations register themselves in their
    // <Module>Module.Init() (called by RimlingBootstrap via reflection).

    public enum InputSource { Text, Voice, System }
    public enum CreatureMood { Neutral, Happy, Love, Surprised, Scared, Sad, Curious, Annoyed, Proud }
    public enum CreatureActivity { Idle, Thinking, Talking, Listening, Working, Autopilot, Sleeping }
    public enum WakeReason { Curious, Random, Autopilot, Signal }

    public sealed class ChatEntry
    {
        public string Role;          // user | assistant | system | action | error | plan
        public string Text;
        public float RealTime;
        public double CostUsd;
        public string Detail;        // optional (tool names, model id)
        public int ActionLogId = -1; // link to ActionLog entry (for undo buttons)
    }

    public interface IBrainService
    {
        bool Busy { get; }
        string BusyLabel { get; }                          // e.g. "thinking…", "using 3 tools…"
        void SubmitUserMessage(string text, InputSource source);
        void Wake(WakeReason reason, string detail);        // modes/signals → maybe call the model
        void Cancel();
        PendingPlan CurrentPlan { get; }
        void ResolvePlan(bool accept);
        IReadOnlyList<ChatEntry> Entries { get; }           // chat transcript for UI (current context)
        void ClearConversation();
        double SessionCostUsd { get; }
        event Action Changed;                               // raised on main thread

        // ---- round 2: temporary autopilot + help offers (any thread; marshal to the main thread) ----
        // "Take over for a while": autopilot turns (ToolCaller.Autopilot) for `minutes` real minutes toward `goal`
        // (plain text from the player or an accepted offer; null/"" = look after the colony), independent of the
        // configured behaviour mode. Starting again replaces the running one.
        void StartTemporaryAutopilot(float minutes, string goal);
        void StopTemporaryAutopilot();
        bool TemporaryAutopilotActive { get; }
        float TemporaryAutopilotSecondsLeft { get; }        // 0 when not active
        // A context signal (trade opened, combat, quest…) suggests help: may show a creature offer bubble
        // (ICreatureService.ShowOffer) and on "yes" run a turn with `prompt` (English, for the model).
        // situationId: stable id for rate limiting/dedup, e.g. "trade:<traderId>", "combat:<mapId>", "quest:<questId>".
        void OfferHelp(string situationId, string prompt);
    }

    public interface ICreatureService
    {
        bool Visible { get; set; }
        Rect ScreenRect { get; }                            // UI-space rect of the body
        void React(CreatureMood mood, float seconds = 3f);
        void Emote(string emoteId, float seconds = 2.5f);   // heart exclaim question zzz sweat tear gear note sparkle
        void ShowBubble(string text, float seconds = -1f);  // speech bubble; -1 = auto by length
        void SetActivity(CreatureActivity activity);        // persistent until changed
        void WakeUp();
        void ReloadSkin();

        // ---- round 2 ----
        // Speech bubble with two buttons at the creature (drawn above other windows). Exactly one of onYes/onNo runs
        // (main thread) when the player clicks; after `seconds` without an answer the bubble closes and onNo runs.
        // A new offer replaces an open one (the old one's onNo runs). Any thread.
        void ShowOffer(string text, string yesLabel, string noLabel, Action onYes, Action onNo, float seconds = 20f);
        void HideOffer();                                   // closes an open offer without calling onYes/onNo
        bool OfferVisible { get; }
    }

    public interface IVoiceService
    {
        bool CanListen(out string whyNot);
        bool IsListening { get; }
        void StartListening();
        void StopListeningAndSubmit();                      // → STT → Brain.SubmitUserMessage(..., Voice)
        void CancelListening();
        bool IsSpeaking { get; }
        float SpeakingLevel { get; }                        // 0..1 for mouth animation
        void Speak(string text);                            // according to settings: speech/babble/off
        void StopSpeaking();
        void PlaySfx(string id);                            // click, squeak, pop, yawn, happy, scared, sad, blip
        // Records ~1.5 s from the microphone and reports whether audio arrived. Only after micConsentGiven.
        void ProbeMicrophone(Action<bool, string> onDone);
        void TestSpeech(string text, Action<bool, string> onDone);  // speak a sample with the configured engine

        // ---- round 2 (MAIN THREAD; cheap, safe to call every frame) ----
        string ActiveSpeechEngineLabel { get; }             // translated, e.g. "OpenRouter voice (…)", "computer voice", "babble", "off"
        string ActiveHearingEngineLabel { get; }            // translated, e.g. "OpenRouter (…)", "own server", "off"
        bool MicrophoneSupportedOnThisPlatform { get; }     // false on macOS: microphone UI is hidden there
    }

    public interface IChatUi
    {
        bool IsOpen { get; }
        void Open();
        void Close();
        void Toggle();
        void FocusInput();
    }

    public interface ILlmService
    {
        // Resolves the chat backend according to settings (billing path). fallback may be null.
        ILlmBackend GetChatBackend(out ILlmBackend fallback, out string whyNot);
        void ResetSessions();
        void ShutdownAll();
        // Spend tracking (USD) for caps; recorded by backends/engines via RecordSpend.
        double SpentLastHourUsd { get; }
        double SpentTodayUsd { get; }
        void RecordSpend(double usd, string purpose);
        // False (with a plain-language reason) when a spending cap would be exceeded. Shared by chat, voice, probes.
        bool CheckBudget(string purpose, out string whyNot);
    }

    public enum ModelKind { Text, Stt, Tts }

    public sealed class ModelInfo
    {
        public string Id;                 // openrouter slug
        public string Name;
        public ModelKind Kind;
        public long CreatedUnix;
        public double UnitPriceIn, UnitPriceOut, UnitPriceCacheRead; // raw OpenRouter pricing (per token / char / second)
        public double CostPerUse;         // USD per standard use: text turn / 300-char reply / 8 s utterance
        public string CostUnitLabel;      // e.g. "per reply", human readable
        public int ContextLength;
        public int MaxOutputTokens;          // 0 = provider did not advertise a limit
        public bool SupportsTools;
        public bool SupportsImages;       // text models: accepts image input (OpenRouter input_modalities contains "image")
        public bool IsFree;
        public List<string> Voices = new List<string>();
        public double? ProbeLatencyMs;    // measured by live probe
        public bool? ProbePassed;
        public double Score;
        public string Author => Id != null && Id.Contains("/") ? Id.Substring(0, Id.IndexOf('/')) : Id;
    }

    public sealed class ModelSuggestion
    {
        public ModelKind Kind;
        public ModelInfo Main;
        public ModelInfo Fallback;
        public string Explanation;        // plain-language why (for non-techies)
    }

    public interface IModelCatalog
    {
        bool Loading { get; }
        string Status { get; }            // human readable
        long LoadedAtUnix { get; }
        IReadOnlyList<ModelInfo> Models(ModelKind kind);
        // Worker-backed; onDone on main thread. probe = run live mini tests on the top candidates (costs < $0.01).
        void Refresh(bool probe, Action<bool> onDone);
        ModelSuggestion Suggest(ModelKind kind, ModelTier tier);
        ModelInfo Find(string id);
    }

    public interface IOpenRouterAuth
    {
        bool InProgress { get; }
        string PendingAuthUrl { get; }   // login address while a connect is running (for "open it yourself")
        // Opens the browser for OpenRouter's PKCE login, receives the key on a localhost callback.
        // onDone(success, keyOrError) on main thread. The caller stores the key in settings.
        void StartConnect(Action<bool, string> onDone);
        void Cancel();
        // Balance/usage of the current key (worker-backed): onDone(ok, usageUsd, limitRemainingUsd or -1, message)
        void CheckKey(string key, Action<bool, double, double, string> onDone);
    }

    public sealed class CliStatus
    {
        public CliKind Kind;
        public bool Found;
        public string Path;
        public string Version;
        public bool? LoggedIn;            // null = unknown
        public string Message;            // plain-language status for the UI
    }

    public interface ICliService
    {
        CliStatus Detect(CliKind kind);                  // WORKER THREAD (spawns processes)
        void DetectAsync(CliKind kind, Action<CliStatus> onDone);   // onDone on main thread
        void StartLogin(CliKind kind, Action<bool, string> onDone); // runs the CLI's own login (opens browser)
        string Explain(CliKind kind);                    // plain-language explanation incl. how usage is billed

        // ---- round 2 ----
        CliModelOptions ListModels(CliKind kind);        // WORKER THREAD (may spawn the CLI); never null
        void ListModelsAsync(CliKind kind, Action<CliModelOptions> onDone);   // onDone on main thread, never null
    }

    public interface IMcpHost
    {
        bool Running { get; }
        string Url { get; }
        string Token { get; }                     // for external MCP clients (shown to the player, connection file)
        // Separate token for Rimling's OWN CLI brain sessions only (never shown or written anywhere else). Only
        // calls authenticated with it are bound to the Brain's running AgentTurn (policy, action limit, "do all
        // of it" trust, autopilot approval); calls with Token are always treated as an external client.
        string AgentToken { get; }
        int Port { get; }
        string LastError { get; }                 // English; null when fine
        // Who MCP calls are recorded as (ActionLog, plan cards); default Mcp. Approval, policy and action limits
        // of the Brain's own CLI turns come from AgentTurnContext (for AgentToken calls), not from this property.
        ToolCaller Caller { get; set; }
        void Start();
        void Stop();
    }

    public static class RimlingServices
    {
        public static IBrainService Brain;
        public static ICreatureService Creature;
        public static IVoiceService Voice;
        public static IChatUi Chat;
        public static ILlmService Llm;
        public static IMcpHost Mcp;
        public static IModelCatalog Catalog;
        public static IOpenRouterAuth OpenRouterAuth;
        public static ICliService Cli;
    }

    // Marks a static class whose `public static void Init()` runs at startup (after defs load).
    // Lower Order runs first. Optional `public static void Shutdown()` runs on quit.
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
    public sealed class RimlingStartupAttribute : Attribute
    {
        public int Order;
        public RimlingStartupAttribute(int order = 100) { Order = order; }
    }

    // Chat backends register factories here (OpenRouter/custom by the Llm module, CLIs by the Cli module).
    public static class LlmBackends
    {
        static readonly Dictionary<string, Func<ILlmBackend>> factories = new Dictionary<string, Func<ILlmBackend>>();
        static readonly Dictionary<string, ILlmBackend> instances = new Dictionary<string, ILlmBackend>();
        public static void Register(string id, Func<ILlmBackend> factory) { lock (factories) factories[id] = factory; }
        public static bool Has(string id) { lock (factories) return factories.ContainsKey(id); }
        // Returns a cached instance (one per id).
        public static ILlmBackend Get(string id)
        {
            lock (factories)
            {
                if (instances.TryGetValue(id, out var b)) return b;
                if (!factories.TryGetValue(id, out var f)) return null;
                b = f(); instances[id] = b; return b;
            }
        }
        public static void Invalidate(string id) { lock (factories) { if (instances.TryGetValue(id, out var b)) { try { b.Shutdown(); } catch { } instances.Remove(id); } } }
        public static void ShutdownAll() { lock (factories) { foreach (var b in instances.Values) { try { b.Shutdown(); } catch { } } instances.Clear(); } }
    }
}

namespace Rimling.Core
{
    // Marks a static class with `public static void Register()` that registers ToolDefs (called by ToolsModule).
    [System.AttributeUsage(System.AttributeTargets.Class, AllowMultiple = false)]
    public sealed class RimlingToolProviderAttribute : System.Attribute { }
}
