# Rimling architecture and verification

This is its own Git repository. Build with `Source/build-all.sh` for RimWorld 1.7,
1.6, 1.5 and 1.4 (1.7 targets net10.0 and has no microphone: `VoiceService.MicSupported` is false there). The normal checkout is Steam-symlinked: updating its versioned DLLs
affects the next game start, not the assembly already loaded by a running game.
Never overwrite a running user's save or launch RimWorld outside Steam to test.

## Start-up, status and setup help (24.11.2026)

- `RimlingMod.PatchClassByClass` patches every `[HarmonyPatch]` class on its own on all versions; results, module
  starts and failed core steps go to `Core/StartupReport.cs` (Advanced tab → Status, support report). The
  `RimlingBootstrap` type initializer must never throw: wrap new start-up steps in `Step(...)`.
- `Core/SupportReport.cs` builds the redacted report (no keys, no paths with the user name, no chat text). When
  adding fields to it, report yes/no or an enum, never a value that can hold a secret or a path.
- `Core/CliHealth.cs` holds the last known state of the subscription program; `HasChatBackendConfigured()` and the
  status line read it. Detection spawns the program, so it only runs while a window that shows it is drawn.
- `UI/ConnectionTest.cs`: the "Test connection" button. It must never run by itself (it can cost a fraction of a
  cent); the CLI variant never asks the AI. `Llm/LocalAiProbe.cs` only talks to 127.0.0.1 and only while the settings
  or the setup assistant are on screen.
- `UI/SettingsReset.cs` lists the fields per tab; a new setting must be added to one tab group (or to `Kept`), the
  check `SettingsReset.SettingsResetCheck()` / `Unassigned()` shows what is missing.

## In-game probe (24.11.2026)

`Source/InGameProbe/` holds `tools/run_probe.sh` (runs the game through `JBFramework/tools/jbmod`, isolated, offscreen) and
`tools/fake_ai_server.py` (127.0.0.1 only). The driver `Core/InGameProbe.cs` and `Core/ProbePatches.cs` compile only with
`-p:RimlingProbe=true` (`#if RIMLING_PROBE`), never in `build-all.sh`. No AI provider is ever contacted. Results and what is proven:
`_Planung_Upgrade_2026-11-24/handoff/Rimling.md` section 6. Rimling builds must stay at 0 warnings on all four versions.

## Agent runtime

- `Core/EffortProfile.cs` is the shared operating profile. User-selected CLI effort
  takes precedence when present. API provider context/output limits are real limits,
  not values to guess from a model's display name.
- `Brain/AgentLoop.cs` owns iterative API calls; CLI adapters own native sessions.
  Healthy Autopilot turns have no fixed total action/round quota. Cancellation,
  financial caps (metered CLIs re-check them mid-turn), provider ceilings, inactivity of the
  turn itself (never global MCP traffic) and observed repetition still stop work; every CLI
  turn has a generous backstop (`EffortProfile.TurnBackstopSeconds`) and Defence turns keep
  a short deadline, so a danger hold cannot outlive `DangerHoldTurnLimitSeconds`.
- `Core/AutopilotBackoff.cs` (pure) + `BrainModes`: a provider limit (after any fallback failed; provider
  "try again at/in" hints honoured, else 5/10/20/60 min) or 3 autopilot turns failing within 3 s (30 s/2 min/5 min)
  start a backoff: no autopilot turn of any kind, no danger hold or urgent trigger, one notice per episode; chat
  still runs, a good turn resets the ladders. Events `autopilot_backoff` / `autopilot_backoff_end`.
- `ContextBudget` keeps the original task and complete open call/result pairs; large
  old public results are archived through `ToolResultPages`. Never silently truncate JSON.
- `GameComponent_Rimling` persists save lineage, operation/event ledgers and native
  order receipts. `ColonyOperations` only completes tasks from observed predicates.
  Disappearance of a job/blueprint after reload is not completion evidence.

## Tools and mods

- `ToolCatalog` exports at most 11 entry points to API and MCP. The full registry is
  discoverable. `invoke_tool` and nested batches resolve before policy/approval checks.
  Never classify the facade's Observe tier as the concrete action's permission.
- `ToolArguments` validates supplied argument types and known schemas. Registry logs
  original/resolved calls, rejects stale generations and normalizes read results to
  `changed=false`. Keep per-call `ReadActions` accurate.
- `MapContext` scopes supported map operations without changing the camera. UI and
  native targeting workflows may require the visible map; reject an unsupported scope.
- `CapabilityRegistry` advertises individual supported/blocked/unsupported operations.
  Mod authors can register typed tools, capabilities and `WorkforceCatalog` adapters.
  Native storage interfaces cover many storage mods but do not prove dynamic limits
  or custom refrigeration behavior. Avoid inventing capacity or bypassing mod rules.
- Learned abilities, Royalty permits, mech modes and rituals use native checks and
  actions. Ritual execution currently supports normal native dialogs on 1.6. Custom
  dialogs, world abilities, specialized Anomaly rituals and gravship flights need adapters.
- `ModKnowledgeLinter` supplies live validation and provenance; curated notes are
  guidance, not an authority over actual loaded defs/recipes/capabilities.

## Audit and evaluation

- `SessionLog` is the sole normalized public-event boundary. Use `BeginContext` to
  bind async work to the originating save/session/run/turn/round/request. Never log
  raw provider envelopes, private reasoning/thinking/signatures or secret values.
- Add new event names and fields to `TracePrivacy`; unknown fields are explicitly
  omitted. Tagged/structured private content is excluded recursively, including
  serialized JSON strings. Do not relabel internal thinking as public assistant text.
- `AuditTraceWriter` uses bounded async I/O and marked directories under mod
  `Debug/Saves`, falling back to SaveData `Rimling/Debug/Saves`. Defaults: 10 save
  lineages, 25 MiB segments, 250 MiB per lineage, 2.5 GiB globally. Active writer leases
  protect every segment of a live session; retention removes finished sessions first and
  trims only the writer's own session when that alone exceeds a quota, after a
  `trace_retention` event in its stream. Overflow/failure/retention emits gaps instead of
  pretending full coverage. `seq` counts a session's events; readers report holes as gaps.
  `RIMLING_TRACE_ROOT` (absolute path) gives one game process its own trace root, needed
  when parallel instances share a checkout; harness readers must use the same variable.
- Schema-4 large events use `trace_part`; use the versioned harness `trace_io.py` to
  reconstruct them. SaveAs/autosaves share a lineage; each load has a new session.
- Evaluation needs identical saves, exact model IDs, config/content fingerprints and
  actual raid composition. Missing evidence is unknown; mismatches/gaps invalidate
  comparisons. `--fixture-root package.id=/path` hashes full mod files outside Unity.

## Focused checks

Run these from the repository root with the installed .NET SDK:

```sh
dotnet run --project Source/PlanningChecks -c Release
dotnet run --project Source/RuntimeChecks -c Release
dotnet run --project Source/ToolChecks -c Release
dotnet run --project Source/TraceChecks -c Release
dotnet run --project Source/AutopilotChecks -c Release
python3 -m unittest discover -s Source/AutopilotChecks -p 'test_*.py'
python3 Source/AutopilotChecks/check_source.py
Source/build-all.sh
git diff --check
```

These exercise production pure logic and selected services with test stand-ins;
they are not a Unity/Mono save-load or gameplay simulation. All three DLL builds
are required. Live acceptance separately covers a reload mid-order, two-map routing,
storage filters/groups, ability costs, permit warnings, ritual roles, pause ownership
and trace rotation. Report whether those in-game checks actually ran.

## CLI program path override (0.2.1, 06.12.2026)

`CliLocator.OverrideState(kind, out resolved)` classifies the "Program path" field (None/Ok/Missing/Stale; pure rules in
`Cli/CliOverrideRules.cs`, checked in `RuntimeChecks`). Missing still falls back to discovery; `CliService.Detect` and
`UI/CliSection.DrawOverrideWarning` (settings and wizard) say so and offer "Clear path", never clearing by themselves.
The support report carries only the state word. Windows Store candidates for Codex (`WindowsApps\OpenAI.Codex_*`, alias) are
UNVERIFIED on a real Windows machine.

## Models on the player's computer (0.3.0, 10.12.2026)

- `Llm/TextToolCalls.cs` (pure): turns tool calls a model WROTE into its text (Hermes `<tool_call>`, Qwen XML, LM Studio
  `[TOOL_REQUEST]`, Mistral `[TOOL_CALLS]`, Llama `<|python_tag|>`, ```` ```tool_code ```` Python, bare/fenced JSON) into
  real `LlmToolCall`s (`FromText`, `RawText`), only for names that were offered. `OpenAiCompatBackend.ToolCallsFromText`
  applies it to own-provider (Custom flavor) replies without structured calls, never on OpenRouter. `ChatWire.BuildMessages` sends such calls back as
  assistant text plus ONE user message with `<tool_response>` blocks (no role `tool`), because templates of these
  models often cannot render tool messages. Permissions/approval are unchanged (normal `ToolRunner` path).
- `Core/ToolUseWatch.cs` (pure) + `BrainService.LocalModelNotices`: custom path, 3 turns in a row in which an action was
  clearly expected (`ActionExpected`: unrunnable written call / offered tool name in the reply, accepted offer, autopilot
  Orientation/Defence cycle) and no call → one "never acts" notice per model and session (`Rimling.Brain.NeverActs`).
  Small talk and quiet cycles neither count nor break the streak; any tool call resets it.
- `Llm/LocalModelFacts.cs` (pure parsers for LM Studio `/api/v0/models` and Ollama `/api/show` + `/api/ps`) and
  `Llm/LocalServerCheck.cs` (loopback only, 1.2 s timeout, cached): the custom backend clamps its context budget to the
  context of a LOADED model only (LM Studio `loaded_context_length`, Ollama `/api/ps`; an unloaded model or a Modelfile
  `num_ctx` is unknown/soft, `LocalModelInfo.Effective`, so a request is always sent) and maps overflow errors to `Rimling.Llm.Err.LocalContext*` (BrainText kind `ContextTooSmall`; the
  autopilot backoff shows that sentence instead of the generic retry notice). Need = largest measured base (instructions +
  tools) + min(output, 8192) + 12000, rounded up to 1024. Measured base: chat 5737, autopilot 10822 tokens (bytes/3).
- `UI/ConnectionTest.cs`: on the custom path the single test request also offers the dummy tool `rimling_ping`
  (`ToolProbe` Structured/Text/NotCalled) and, for a local server, reads its facts (`Extras()` lines).
- In-game probe step `localtools` (`Core/LocalToolsProbe.cs`) with the fake server's tool modes
  (`tools-structured|tools-hermes|tools-gemma|tools-never|ctx-overflow|ctx-small|notools|ollama-cold`; `ollama-cold` is
  only known to the fake `/api/show`, `/api/ps` lists nothing). Do not combine it with
  `gallery`/`clip` (those patch turn launching out). It runs after `cli` and before `wizardpersist` (which leaves the game);
  `localai` and `conn` rely on the earlier steps of the list. Full run 10.12.2026 after the review fixes: 209 checks, 0 failures.
