# Rimling: AI Companion for RimWorld 1.6

Rimling is a small animated creature that lives on your screen from the main menu to the end game. It wanders along the screen edges and stays clear of buttons and windows. It also naps, runs from a fast mouse and reacts to raids, deaths and finished research. None of this needs an AI.

When you talk to it, a language model answers. The model sees the game through about 80 structured tools rather than screenshots. It can explain your colony, do the busywork you ask for, and build a whole new game from one sentence: scenario, storyteller, world, landing site, ideoligion, xenotype and starting colonists.

Status: **v0.1.0, private testing** (RimWorld 1.6, macOS-first). Not on the Workshop yet.

## Features

- **Creature**: three skins (Pip the archotech fragment, Muffy the muffalo calf, Scuttle the scrap crab). Size stays the same at any map zoom. It keeps out of the way of HUD areas and open windows, and when nothing is free it peeks in from the screen edge. It has moods, emotes, a speech bubble and free "babble" sounds. Left click opens the chat, right click opens a menu, and dragging it sets a favourite spot. Key `9` toggles the chat.
- **Chat and plan cards**: Every change is held as a plan card first ("Do it / Do all / Better not"). You can switch to "just do it". The action log offers **Undo** for reversible changes (priorities, bills, zones, research, editor drafts, pawn edits, weather …).
- **Modes**: *On demand* (default, zero calls unless asked), *Curious* (wakes on important game signals, read-only, capped per day), *Random* (occasional tip or a "pact" offer), *Autopilot* (plans every N seconds within your permissions, with a STOP chip, an hourly cost cap and a pause when a threat arrives).
- **Permissions, enforced in code** (never only in the prompt): *Watch* → *Help* (anything a player could do) → *Cheat* (god powers) → *Destructive* (raids, injuries, which must be unlocked separately).
- **Voice**: The creature can answer in free babble, in the free system voice (`say` on macOS, SAPI through PowerShell on Windows, `espeak-ng` on Linux) or in an OpenRouter or custom TTS voice, streamed sentence by sentence. Push-to-talk (key `0`) sends speech to STT. On macOS RimWorld has no microphone permission, so Rimling falls back to typing.
- **Game setup by chat**: edit the scenario, choose storyteller and difficulty, generate the world, choose the landing site, build an ideoligion from memes, create or apply a xenotype, edit, reroll or swap starting pawns, and start the game.
- **Colony tools**: work priorities and schedules, bills, research, zones and home area, designations and forbidding, blueprints and a `build_room` helper, drafting and moving pawns, policies and allowed areas, camera and highlight, time speed, save and load. Combat Extended ammo is handled through reflection.
- **In-game MCP server** so external agents (Claude Code, Codex …) can use the same tools under the same permissions and plan cards.
- **Optional [RimBridgeServer](https://github.com/pardeike/RimBridgeServer) fallback** (`ui_state`, `ui_layout`, `ui_click`, `ui_scroll`, `ui_hover`) for modded windows that have no dedicated tool.
- **Localisation**: English and German, 865 keyed strings each. The model replies in the game language, or in a language you override.

## Three ways to pay for the brain

| Path | What it is | Notes |
|---|---|---|
| **OpenRouter** (recommended) | One prepaid key covers thinking, listening and speaking | "Connect with OpenRouter" button (OAuth PKCE, localhost callback on 47880–47899), or paste a key. The model finder loads the catalogue, filters it (tools, context of at least 64k, no `:batch`/stealth/aliases, `:free` only on request), probes the best candidates live and suggests a main and a fallback model from different vendors in three tiers. Real cost comes from `usage.cost`, the balance from `/api/v1/key`. Caps per hour and per day, and an optional ZDR-only switch. |
| **Existing subscription (CLI)** | Claude Code, Codex (ChatGPT) or Antigravity (`agy`) installed on the PC | A persistent child process. Rimling's MCP server is passed per session and nothing is written to global CLI config. Built-in CLI tools are disabled (`--tools ""`, read-only sandbox), and the working directory is `<SaveData>/Rimling/cli-work/`. Antigravity is experimental and needs explicit consent (a private HOME linked to the user's Google login). Voice still uses the system voice or an OpenRouter key. |
| **Custom providers** | Any OpenAI-compatible endpoint, set separately for text, STT and TTS | For example OpenAI, DeepSeek, Mistral, Groq, LM Studio or Ollama (`http://localhost:11434/v1`). |

Without any of these, Rimling is a pet: it still animates and reacts, but it cannot talk.

## Requirements

- RimWorld 1.6 (all DLCs optional).
- **Harmony** (`brrainz.harmony`), a hard dependency.
- **RimBridgeServer** (`brrainz.rimbridgeserver`) is optional and soft-loaded through reflection. It unlocks the `ui_*` fallback tools: 81 tools with it, 76 without. RBS turns on a TPS counter and opens port 5174 for every player. Rimling hides the counter by default (Advanced → "Hide the RimBridge speed counter").

## Build

```sh
export PATH="$HOME/.dotnet:$PATH"
dotnet build Source/Rimling/Rimling.csproj -c Release     # → Assemblies/Rimling.dll
```

The project targets `net472`, C# 9, with no NuGet runtime dependencies. Reference paths point at the macOS Steam install (`RimManaged`, `HarmonyDll` in the `.csproj`). On other systems, override them, for example `-p:RimManaged=".../RimWorldWin64_Data/Managed"`.

**Per-module check projects** (local only; `Source/Check/` is git-ignored) compile Core plus a single module in isolation. That catches accidental cross-module references:

```sh
dotnet build Source/Check/Brain/CheckBrain.csproj      # also: BridgeMcp, Cli, Creature, Llm, ToolsCheats,
                                                       # ToolsColony, ToolsEditors, UI, Voice
```

There is no automated in-game test suite. "Passing" means a clean compile, valid XML and static checks. Real verification happens in the game.

## Architecture

| Module (folder = namespace) | Responsibility |
|---|---|
| `Core` | Mod class and settings, `RimlingRuntime` update loop (menu and game), main-thread queue, JSON, HTTP, logging, event bus (`GameSignal`), per-save `GameComponent_Rimling`, **contracts** (`Core/Contracts/`), `ToolRegistry`, `PlanBroker`, `ActionLog`, `DevChannel` |
| `Creature` | Skin assets, state machine, motion, UI-occupancy map and spot finder, rendering, speech bubble, input, context menu |
| `UI` | Chat window, plan cards, action log, setup wizard, settings tabs, model picker, key bindings |
| `Brain` | Conversation store, prompt builder (stable prefix first, for caching), agent loop with a round cap, modes scheduler, budget, memory (`remember`/`get_memory`), Harmony signal patches |
| `Llm` | `OpenAiCompatBackend` (OpenRouter and custom), model catalogue, ranker and live prober, spend ledger, OpenRouter PKCE auth |
| `Cli` | Claude Code (stream-json), Codex (`app-server` JSON-RPC), Antigravity backends, binary locator (known paths plus login shell), login helpers |
| `Voice` | TTS and STT engines (OpenRouter, custom, system), mic recorder, push-to-talk, audio player and speech queue, babble synth |
| `Tools/Colony`, `Tools/Editors`, `Tools/Cheats` | Tool providers: colony actions, pre-game editors and save/load, god powers ported from Majestas (incl. `offer_pact`, CE compatibility) |
| `Bridge` | RimBridgeServer adapter (reflection only, optional) |
| `Mcp` | In-game MCP server, auth, JSON-RPC, tool calls with approval holds, connection file |

**Contracts and startup.** Modules talk to each other only through the interfaces in `Core/Contracts/` (`RimlingServices.Brain/Creature/Voice/Chat/Llm/Mcp/Catalog/Cli`, `ILlmBackend`, `ITtsEngine` …). A module that fails to load therefore degrades a feature without taking down the rest. `RimlingBootstrap` (a `[StaticConstructorOnStartup]`) calls `Init()` on every static class marked **`[RimlingStartup(order)]`** in ascending order, and `Shutdown()` in reverse on quit. The order is GameWatcher 1 → AgentTurnContext 2 → Tools 10 → Bridge 20 → Llm 30 → Cli 35 → Voice 40 → Brain 50 → Mcp 60 → Creature 70 → UI 80 → DevChannel 95. `ToolsModule` then calls `Register()` on every class marked **`[RimlingToolProvider]`**. LLM backends register through `LlmBackends.Register(id, factory)` (`openrouter`, `custom`, `claude_code`, `codex`, `agy`).

**Threading.** All Verse and Unity access happens on the main thread. Network, process I/O and audio encoding run on workers. They cross over through `RimlingMainThread.Enqueue/Run` and `ToolRegistry.InvokeFromWorker`.

**ToolRegistry.** A `ToolDef` has `Name` (snake_case), an English `Description` for the model, a JSON-Schema string, `Tier`, `Scope`, `Mutates`, `Execute` (main thread) or `ExecuteWorker`, and an optional `Preview`.
- `ToolTier`: `Observe < Help < Cheat < Destructive`. `Invoke` checks `Settings.maxTier`, and Destructive also needs `allowDestructive`. Denied calls return `forbidden`.
- `ToolScope` is a flags enum: `MainMenu | PreGame | InGame` (`Any`). A call on the wrong screen returns `wrong_scope`. `Available()` shows the model only the tools that are allowed and in scope.
- Results carry `{ok, error, result, data, changes}` plus an optional `Undo` action that is recorded in the session-only `ActionLog`. The meta tool `apply_actions` batches calls, and each inner call is checked on its own.

**PlanBroker (approvals).** With `confirmMode = AskFirst`, every mutating call from the Brain or MCP becomes a `PendingPlan` with preview lines, shown as a plan card. Autopilot and direct user actions skip the card. MCP calls block their request thread (up to 180 s). Calls arriving within 1.5 s join one card, and a decline returns `declined_by_user`. "Do all" trusts the rest of the current request; for MCP that trust lasts 5 minutes. For CLI backends, the `AgentTurn` binds every MCP call to the running Brain turn. That turn carries a policy (full, reads only for Curious wakes, reads plus `offer_pact` for Random wakes), an action budget and a cancellation.

**MCP server.** Streamable HTTP with JSON responses only (no SSE) on `http://127.0.0.1:<port>/mcp/`. The port is set in Advanced, or picked automatically as the first free one in 47850–47870. Every request needs `Authorization: Bearer <token>`, and the token is 32 random bytes that change with each game session. The server speaks JSON-RPC 2.0: `initialize`, `ping`, `tools/list`, `tools/call`. It enforces a 1 MB body limit, JSON depth 64 and 8 concurrent requests. Settings → Advanced shows the URL and token and has a **"Copy setup command for Claude Code"** button (`claude mcp add --transport http rimling <url> --header "Authorization: Bearer <token>"`). **Connection file option:** with `mcpWriteConnectionFile` set to true in `Config/Mod_Rimling_RimlingMod.xml` (there is no UI toggle yet), Rimling writes `<SaveData>/Rimling/mcp-connection.json` (URL and token, mode `0600`, never written if the chmod fails). Local agents can read it to connect without copy and paste; it is removed when the server stops or the option is turned off. The tool list depends on the current screen, so clients should call `tools/list` again after a screen change.

## Adding a creature skin

Any mod can add a `Rimling.Core.CompanionSkinDef` (load after Rimling):

```xml
<Rimling.Core.CompanionSkinDef>
  <defName>MyMod_Boomy</defName>
  <label>Boomy</label>
  <description>A boomalope calf. Do not tickle.</description>
  <texPath>MyMod/Rimling/Boomy</texPath>   <!-- folder under Textures/ -->
  <scale>1.0</scale>                        <!-- relative to the size setting -->
  <glowColor>(1.0, 0.8, 0.5, 0.5)</glowColor>
  <bubbleTint>(0.12, 0.10, 0.08, 0.93)</bubbleTint>
  <babblePitch>0.9</babblePitch>
  <defaultVoiceHint>deep, slow, nervous</defaultVoiceHint>
  <personality>You are Boomy, a nervous boomalope calf ...</personality>  <!-- English persona for the model -->
  <walkSpeed>0.9</walkSpeed> <hopHeight>4</hopHeight> <floats>false</floats>
  <talkStyle>mouth</talkStyle>              <!-- mouth | glow -->
  <emoteAnchor>(0.5, 0.1)</emoteAnchor>     <!-- normalized position for emotes -->
</Rimling.Core.CompanionSkinDef>
```

Provide **7 textures**, all 256×256 on the same canvas and pivot, facing right in the side views: `front`, `front_glow`, `front_blink`, `front_talk`, `side`, `side_glow`, `side_blink` (`.png` in `Textures/<texPath>/`). The glow layer is tinted with `glowColor` and drawn behind the body as a soft, pulsing outline. `front_talk` is overlaid while talking. See `Defs/Rimling_Creature.xml` for the three built-in skins.

## Adding tools from another mod

Reference `Rimling.dll` (with `Private=false`), add `loadAfter` for `juliusberger00.rimling`, and register from your own startup code. `[RimlingToolProvider]` is only discovered inside Rimling's own assembly, so external mods call the registry directly:

```csharp
[StaticConstructorOnStartup]
public static class MyRimlingTools
{
    static MyRimlingTools()
    {
        if (!ModsConfig.IsActive("juliusberger00.rimling")) return;
        Rimling.Core.ToolRegistry.Register(new Rimling.Core.ToolDef {
            Name = "flush_all_toilets",
            Description = "Flush every toilet on the current map.",
            ParametersSchema = "{\"type\":\"object\",\"properties\":{}}",
            Tier = Rimling.Core.ToolTier.Help, Scope = Rimling.Core.ToolScope.InGame, Mutates = true,
            Preview = (ctx, a) => "Flush all toilets",
            Execute = (ctx, a) => { /* main thread */ return Rimling.Core.ToolResult.Success("Flushed 7 toilets."); }
        });
    }
}
```

Guard the reference, for example by moving it into a separate class that only loads when Rimling is active, so your mod still loads without Rimling. Registered tools appear to the built-in brain and to MCP clients automatically, and tiers, scopes and plan cards apply to them.

## Dev channel (testing)

Active **only while "Write extra details to the log" (`debugLog`) is on**. Each new line appended to `<SaveData>/Rimling/dev-inbox.txt` is sent to Rimling as a chat message. New transcript entries and plan cards are appended to `dev-outbox.txt`. Everything stays in local files and nothing goes over the network. Commands:

`/plan yes|all|no` · `/confirm ask|do` · `/mode OnDemand|Curious|Random|Autopilot` · `/tier Observe|Help|Cheat|destructive` · `/billing openrouter|cli claude|codex|custom` · `/voice Off|Babble|Speech` · `/speak <text>` · `/undo` · `/signal <Kind> <severity> <text>` · `/wizard` · `/settings` · `/chat` · `/closeall`

## Privacy and security

- Colony data (pawn names, stats, alerts, letters, chat text and, for STT, your recorded audio) goes to **the AI service you choose**. The ZDR switch limits OpenRouter to providers that retain no data. Rimling never records in the background; it records only while push-to-talk is held.
- API keys are stored in plain text in RimWorld's config folder (`Config/Mod_Rimling_RimlingMod.xml`), and the spend ledger is stored in `Config/Rimling/spend.json`. Keys and tokens are never logged. Full prompts are logged only with `debugLog` on, and then redacted.
- The MCP server binds to loopback only, requires a per-session bearer token and enforces the same permission tiers and plan cards as the built-in brain. CLI backends run with their shell and file tools disabled, because pawn names and mod texts could carry prompt injections.
- OpenRouter requests are tagged `HTTP-Referer: https://github.com/juliusberger00/rimling` and `X-Title: Rimling`.
- Rimling can be added to existing saves. Removing it leaves two orphaned game components in the save (history, memory, pending pacts). RimWorld should skip them with a one-time log error about the missing classes; this is still to be verified in-game.

## License

Not chosen yet; to be decided before the Workshop release. Parts of the cheat tool layer are ported from the author's own mod *Majestas*.
