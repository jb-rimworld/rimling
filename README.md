# Rimling: AI Companion for RimWorld 1.7, 1.6, 1.5 and 1.4

Source: https://github.com/jb-rimworld/rimling (MIT, see `LICENSE`).

Rimling is a small animated creature that lives on your screen from the main menu to the end game. It wanders along the screen edges and stays clear of buttons and windows. It also naps, runs from a fast mouse and reacts to raids, deaths and finished research. None of this needs an AI.

When you talk to it, a language model answers. A compact catalogue of at most 11 exposed tools gives it access to the complete typed game-action registry through discovery, exact schemas and invocation. It can take an in-game screenshot when seeing helps (on by default, can be switched off). It can explain your colony, do the busywork you ask for, and build a whole new game from one sentence: scenario, storyteller, world, landing site, ideoligion, xenotype and starting colonists.

Status: **v0.3.0**, on the Steam Workshop (id 3810387608). Builds for RimWorld 1.7 (the new engine), 1.6, 1.5 and 1.4; 1.6 is the most tested, macOS-first. **On 1.7 there is no microphone support** (the new engine has no `Microphone` class), so you type there; everything else works.

Detailed German change report: [Rimling 0.2.0](UPDATE_0.2.0.md). Short notes for later versions: [CHANGELOG](CHANGELOG.md).

## Features

- **Agent update (28.09.2026)**: API and CLI turns can keep observing, acting and checking results without a fixed round/action quota; only a generous safety backstop for turns that never finish (and a short deadline for defence turns, which keep the game paused) ends healthy work. Low/medium/high/max effort controls context, output, inactivity detection and the default 60/30/20/20-second wake cadence (never below 20 s, 60 s while paused; older settings files without the cadence key keep their own autopilot seconds). Cancellation, permissions, financial caps and real provider limits remain enforced. OpenRouter uses Rimling's own tool loop; no additional coding agent or paid service is required.
- **Durable colony work**: `colony_tasks` stores goals, dependencies, resource reservations, next checks and observable success conditions in the save. A persistent event inbox carries changes across long turns and reloads. Native pawn orders retain their IDs and observed status; a missing job after reload is unknown, never assumed complete.
- **More native control**: `manage_storage` configures real stockpiles and modded native storage, `pawn_abilities` issues validated native ability jobs, `manage_mechs` controls existing owned mech groups, and `royal_permits` uses native targeting/costs/cooldowns. `manage_rituals` supports normal native ritual dialogs on RimWorld 1.6. `get_gameplay_context` supplies ideology, roles, eligibility, genes, abilities and explicit supported/unsupported capabilities. Custom workflows and unsupported DLC actions remain visible as limitations.
- **Structured local audit**: public inputs, outputs, tool calls, errors and observed game outcomes are written asynchronously as JSONL under `Debug/Saves` in the mod folder, with a save-data fallback. Retention keeps at most 10 save lineages, 250 MB per lineage and 2.5 GB overall. Model reasoning, thinking blocks and opaque reasoning signatures are excluded. See [the architecture notes](CLAUDE.md) and [trace checks](Source/TraceChecks/README.md).

- **Creature**: six skins (Pip the archotech fragment, Muffy the muffalo calf, Scuttle the scrap crab, Boomy, Blip and Thrumble), each with a 4-frame walk cycle. Size stays the same at any map zoom. It keeps out of the way of HUD areas and open windows, and when nothing is free it peeks in from the screen edge. It has moods, emotes, a speech bubble and free "babble" sounds. Left click opens the chat, right click opens a menu, and dragging it sets a favourite spot. Key `9` toggles the chat, also while a page or dialog is open. A waiting plan shows as a bubble with buttons right at the creature (always on top), and help offers appear there too.
- **Chat and plan cards**: The chat stays usable above pages and dialogs. Approval is separate from the behaviour mode: *Always ask*, *Rimling decides* (default: the model itself marks changes the player did not clearly ask for with `confirm`, and only those wait for a card) or *Always allow*. Cards and the creature bubble offer "Do it / Not now / Allow all for X min" (X = 5 by default, changeable). The chat header shows which brain answers (e.g. "via Claude Code · sonnet · high"). The action log offers **Undo** for reversible changes (priorities, bills, zones, research, editor drafts, pawn edits, weather …).
- **Modes**: *Only when I ask* (default, zero calls unless asked), *Curious* (wakes on important game signals, read-only, capped per day), *Random* (occasional action in the style of the chosen personality), *Autopilot* (plans every N seconds within your permissions, with a STOP chip, an hourly cost cap and a pause when a threat arrives). A **temporary autopilot** ("take over for a while", 1–240 min) runs on top of any mode and responds to threats instead of pausing.
- **Help offers**: when a trade window opens, a caravan is being formed, a quest arrives or enemies attack, the creature can offer help (each switchable). Trade prefills the trade window (you still press accept), quests get an assessment, combat starts the temporary autopilot.
- **Personalities**: friendly, good, evil, sneaky, chaotic, caring, sarcastic, royal. They change the tone and what Random mode does (gifts and warnings, visible harmless pranks, random events, mood care …). *Sneaky* can, if you allow it, play one secret harmless prank at a time and confesses it 1–3 in-game days later with an undo button.
- **Permissions, enforced in code** (never only in the prompt): *Watch* → *Help* (anything a player could do) → *Cheat* (god powers) → *Destructive* (raids, injuries, which must be unlocked separately).
- **Voice**: The creature can answer in free babble, in the free system voice (`say` on macOS, SAPI through PowerShell on Windows, `espeak-ng` on Linux) or in an OpenRouter or custom TTS voice, streamed sentence by sentence. On *Auto* it uses OpenRouter whenever a key is set (on any billing path), your own server when text also runs there, and otherwise the system voice; the settings show which voice is active. Push-to-talk (key `0`) sends speech to STT on Windows and Linux with RimWorld 1.6 and older. **On macOS and on RimWorld 1.7 the microphone is not offered at all** (macOS gives RimWorld no microphone permission; the 1.7 engine has no microphone API); you type.
- **Game setup by chat**: edit the scenario, choose storyteller and difficulty, generate the world, choose the landing site, build an ideoligion from memes, create or apply a xenotype, edit, reroll or swap starting pawns, and start the game.
- **Colony tools**: work priorities and schedules, bills, research, zones and home area, designations and forbidding, blueprints, `plan_rooms` (several rooms as one compact building with shared walls, a corridor, doors and fitting furniture, placed on suitable ground near the colony), `build_room` and `build_pen`, drafting and moving pawns, policies and allowed areas, camera and highlight, time speed, save and load. Combat Extended ammo is handled through reflection.
- **Adventure tools**: trade (`get_trade`, `propose_trade`, `reset_trade`), quests (`list_quests`, `accept_quest`, `decline_quest`), caravans (`get_caravan_options`, `form_caravan`, `list_caravans`, `send_caravan_to`), operations (`list_operations`, `add_operation`, `remove_operation`) and combat (`get_combat_state`, `draft_all`, `undraft_all`, `move_to`, `attack`, `take_cover`, `retreat_to`, `set_fire_at_will`).
- **Screenshots** (`take_screenshot`): the model can look at the game screen when it helps. Images go to OpenRouter models that accept images and to CLIs as MCP image content; Rimling's own windows are hidden in the picture.
- **Knows your mods** (100–1000 of them): `list_mods` ("152 mods active, Rimling has notes on 145 …"), `get_mod_info` (curated notes with a play guide for big mods, plus live facts read from the running game: what the mod adds, new tabs, settings, code features), `list_defs mod=…` (everything a mod adds, incl. `building`/`recipe` categories), `list_gizmos`/`use_gizmo` (press action/toggle buttons of modded buildings and pawns), `get_mod_settings`/`set_mod_setting` (other mods' settings, undoable; Rimling's own settings and secret-looking fields are off-limits). The notes live in `ModKnowledge/<packageId>.json` (one file per mod, 975 mods: 93 deep play guides for the big overhauls, short entries for the rest; every entry carries a compatibility status from load tests with 544 mods, 0 Rimling errors). Each note says when it was written and for which mod version; if Steam reports a newer version, Rimling says its notes may be outdated and falls back to the live facts. The offline pipeline that builds them (download, scan, write, load-test) is in the planning folder `modcompat/`.
- **Zoning and play settings**: `list_areas`, `manage_area` (allowed areas like "Work", "Inside", "Raid", the home area, roof/snow-clear areas; shapes by rectangle, around the colony, structures, mining sites, a point or thing) and `set_play_settings` (auto home area, auto rebuild, manual priorities, overlays). The tool texts carry experienced players' conventions as suggestions; the model decides.
- **Autopilot that plays on its own**: defends the colony when danger comes (drafts fighters, takes cover or attacks, rescues the downed, undrafts afterwards; a calm cycle is interrupted for it), keeps waking while the game is paused and resumes it, sets the game speed, and saves to its own two alternating slots every N minutes (default 20). "Pause and hand over on danger" is still available as an option.
- **Autopilot that plays like a player (round 4)**: takes stock when it starts (orientation) and keeps a hidden per-colony notebook plus a shared `lessons.md` it learns from across games; schedules its own wake-ups by time or condition (mood, construction done, idle colonists, research done, food, items, hour, temperature); reviews and cancels its own plans every ~1.5 game days; pauses the game itself on danger (whatever other mods do), fights, resumes, and cleans up after the fight; knows the map, season and growing days left (`get_environment`: mod-aware crop fit, storage options, trapped pawns/animals); manages animals, prisoners, assign-tab options, reading policies and CE loadouts; never shows approval cards or asks questions; plays fair unless you allow cheats.
- **Autopilot polish (28.09.2026)**: sets the game speed itself (fast while calm, normal in fights or while someone bleeds; the model's own choice wins for 3 minutes, setting "Autopilot controls the game speed"), releases idle drafted colonists after a fight and asks for wound care, dismisses letters it has handled (`dismiss_letters`), builds animal pens in one step (`build_pen`), and can look things up in an offline copy of the RimWorld wiki (`get_info_wiki`).
- **Newest model by default (29.09.2026)**: the coding CLIs (Claude Code, Codex, Antigravity) start the newest model the installed program offers when you choose nothing or a family alias (`opus` / `sonnet` / `fable`): the highest version in the program's own live model list (Codex: its top-priority model; Antigravity: the newest Flash family). An exact model id stays as chosen, so an older model is always one deliberate pick away. If the installed Claude Code is older than the models Rimling knows, the log advises `claude update`.
- **Long-run hardening (29.09.2026)**: provider-limit aware autopilot (backoff without pausing the game), silent regular turns stretch the cadence up to 5x, per-turn CLI watchdog with an absolute backstop, exact one-line signatures of the everyday actions in the autopilot context (fewer discover/describe round trips), a GROWTH section in the autopilot handbook (idle colonists, one growth lever at a time) and a ritual hint for mood.
- **Research comfort (always on, also without the autopilot; Behaviour → Research)**: the pausing "research finished" window becomes a letter; a research queue of up to 5 projects (Shift + click in the Research tab, shown bottom right; `set_research` with `queue`); when nothing is queued, the cheapest available project starts automatically and blocked queued projects pull their prerequisites forward. Replaces the mods Auto Close Research Pop-Up, Research Anything and Vanilla Research Panel – Queue.
- **Setup help (no AI needed to read it)**: a **Test connection** button per path names the exact failure (key rejected, no credit, model missing, not reachable, program missing, not signed in). It only runs when you press it; on OpenRouter or another paid service it sends one tiny message (a fraction of a cent, said next to the button), on a model on your own computer it is free, and for a subscription it only checks the program and its sign-in and asks the AI nothing. After "Connect with OpenRouter" the model list loads by itself and a suggestion is applied. The subscription path no longer counts as "connected" while the program is missing or not signed in. **Run it on my computer (free)**: while the settings or the setup assistant are open, Rimling looks at `127.0.0.1:11434` (Ollama) and `127.0.0.1:1234` (LM Studio) for a model list and offers to use what it finds; the Custom tab has presets for Ollama, LM Studio, OpenAI, DeepSeek, Groq and Mistral. The setup assistant has "Do not ask again". Every settings tab has "Reset this tab" (keys and the chosen connection stay). **Advanced → Status** shows how many Harmony patch classes and modules started and **Copy support report** puts versions, what started and what is set up (yes/no) on the clipboard: no keys, no chat text, no personal file paths.
- **In-game MCP server** so external agents (Claude Code, Codex …) can use the same tools under the same permissions and plan cards.
- **Optional [RimBridgeServer](https://github.com/pardeike/RimBridgeServer) fallback** (`ui_state`, `ui_layout`, `ui_click`, `ui_scroll`, `ui_hover`) for modded windows that have no dedicated tool.
- **Localisation**: English and German (hand-written), plus machine translations (Gemini via agy, checked for placeholders and XML) into French, Spanish, Russian, Chinese Simplified and Traditional, Japanese, Korean, Polish, Portuguese (Brazil), Italian, Turkish and Ukrainian. Missing keys fall back to English. The model replies in the game language, or in a language you override.

## Three ways to pay for the brain

| Path | What it is | Notes |
|---|---|---|
| **OpenRouter** (recommended) | One prepaid key covers thinking, listening and speaking | "Connect with OpenRouter" button (OAuth PKCE, localhost callback on 47880–47899), or paste a key. The model finder loads the catalogue, filters it (tools, context of at least 64k, no `:batch`/stealth/aliases, `:free` only on request), probes the best candidates live and suggests a main and a fallback model from different vendors in three tiers. Real cost comes from `usage.cost`, the balance from `/api/v1/key`. Caps per hour and per day, and an optional ZDR-only switch. |
| **Existing subscription (CLI)** | Claude Code, Codex (ChatGPT), Antigravity (`agy`), Qwen Code, or Claude Code with another provider (MiniMax, Z.ai GLM, Moonshot Kimi, DeepSeek or any Anthropic-compatible address and key) | A persistent child process. Rimling's MCP server is passed per session and nothing is written to global CLI config. Built-in CLI tools are disabled (`--tools ""`, read-only sandbox), and the working directory is `<SaveData>/Rimling/cli-work/`. Model and effort are chosen per program from lists the installed program reports (a built-in list otherwise). Antigravity is experimental and needs explicit consent (a private HOME linked to the user's Google login); Qwen Code is experimental and untested. "Claude Code with another provider" uses its own Claude Code config folder inside Rimling's data and needs no Claude account. Such keys (and Qwen Code with an API key) usually bill per use: they count against the spending caps with a deliberately high estimate (1 $ / 0.10 $ cached / 4 $ per million input/output tokens) unless you untick "Charged per use" for a flat coding plan. With an OpenRouter key, voice (and listening on Windows/Linux) uses OpenRouter; otherwise the system voice. The OpenRouter thinking-model choice is locked on this path. |
| **Custom providers** | Any OpenAI-compatible endpoint, set separately for text, STT and TTS | For example OpenAI, DeepSeek, Mistral, Groq, LM Studio or Ollama (`http://localhost:11434/v1`). |

Without any of these, Rimling is a pet: it still animates and reacts, but it cannot talk.

## Using a model on your own computer (LM Studio / Ollama)

Free and private, but the model has to fit Rimling's job: it must support tools, and it needs enough context.

1. **Install and load a tool-capable model.** In LM Studio, pick a model with the hammer icon (tool use) and load it; start the server under Developer (default address `http://localhost:1234/v1`). In Ollama, pull a model tagged `tools` (default address `http://localhost:11434/v1`). Good starting points: Qwen 3, Llama 3.1 / 3.3, Mistral Small, Gemma 3 / 4 with a tool-capable chat template. Small models (under ~8B) chat fine but act unreliably.
2. **Give it enough context: at least 32768 tokens (32k), more is better.** Rimling's instructions and tool list alone take about 6,000 tokens in chat and about 11,000 on autopilot (measured: 17 KB and 32 KB, 11 tools). With room for the answer, the conversation and tool results, Rimling asks for about 28,000 to 32,000. With 25k, chat may still work, but the autopilot runs out of room. A model with less context forgets its instructions: it writes `[Name]` instead of names, gets counts wrong and its actions keep failing. LM Studio: raise "Context Length" in the model's load settings and load it again. Ollama: raise "Context length" in its settings or set `OLLAMA_CONTEXT_LENGTH`, then load the model again (its default is only 4096).
3. **Connect Rimling.** Settings → Custom (or the setup assistant): Rimling finds LM Studio and Ollama on this computer by itself. Otherwise enter the address and the exact model name; no key is needed.
4. **Press "Test connection".** On this path the one test request also offers a dummy tool, so you see three things: whether the server answers, whether the model calls tools ("Tools: OK", "wrote the call as text, Rimling understands it", or "did not call the test tool: Rimling will chat but not act"), and what LM Studio or Ollama report about the loaded model (its context, and whether they list tool support). It is free on your own computer and never runs by itself.
5. **Read the warnings.** The Custom page shows a red line when the server runs the loaded model with less context than Rimling needs (an Ollama model that is not loaded yet only gets a yellow hint, because its context is not known until it loads), and a yellow one when the server lists no tool support. If a model keeps failing to use a tool when an action was clearly expected (three times in a row: a call it wrote in a form Rimling cannot run, an accepted help offer, an autopilot start or defence), Rimling says so once in the chat; small talk never counts. When the server rejects a request as too long, the chat says that in plain words instead of a general error.
6. **Start small.** The defaults stay in force on this path: permission "Help", approval "Rimling decides". Try a few requests by chat before you switch on the autopilot; the autopilot sends long requests all the time and is the first thing to suffer from a small model or a small context.

Some models write their tool calls into the answer text instead of using the tool interface (Hermes `<tool_call>`, LM Studio `[TOOL_REQUEST]`, Mistral `[TOOL_CALLS]`, Llama `<|python_tag|>`, Gemma `tool_code` blocks, plain JSON). On this path (not on OpenRouter), Rimling recognises these when they name one of the tools it offered and runs them as real calls, under the same permissions and approval cards. Anything else stays text.

## Requirements

- RimWorld 1.7 (`1.7/`, built for the new engine), 1.6 and older (all DLCs optional). All four builds are compile- and API-checked against their versions; 1.6 has had the most play time, 1.5 and 1.4 the least. On 1.7 there is no microphone support.
- **Harmony** (`brrainz.harmony`), a hard dependency.
- **RimBridgeServer** (`brrainz.rimbridgeserver`) is optional and soft-loaded through reflection. It adds five `ui_*` fallback operations to discovery (some operations require additional settings, e.g. screenshots or the debug-only `save_screenshot_file`). Opaque UI clicks remain unavailable to fair Autopilot without a validated adapter. RBS turns on a TPS counter and opens port 5174 for every player. Rimling hides the counter by default (Advanced → "Hide the RimBridge speed counter").

## Build

```sh
export PATH="$HOME/.dotnet:$PATH"
dotnet build Source/Rimling/Rimling.csproj -c Release     # → 1.6/Assemblies/Rimling.dll (default version)
dotnet build Source/Rimling/Rimling.csproj -c Release -p:RimVersion=1.7   # → 1.7/Assemblies/Rimling.dll (net10.0)
Source/build-all.sh                                       # 1.7, 1.6, 1.5 and 1.4 → <version>/Assemblies/Rimling.dll
```

The project targets `net472`, C# 9, with no NuGet runtime dependencies. `-p:RimVersion=1.5` (or `1.4`) builds against that version's reference assemblies (`~/Library/Caches/RimlingModCompat/refs/`, property `RimRefs`) with the define `RW15` (`RW14`); 1.6 defines `RW16`; 1.7 (`net10.0`, the new engine) defines `RW17` plus `RW16`, and `RW15_OR_NEWER`/`RW16_OR_NEWER`/`RW17_OR_NEWER` cover ranges. The 1.7 build references `UnityStubs` and `Waylith.UnityCompat` from the game folder instead of the Unity assemblies. If the 1.6 game install is gone, the project falls back to the NuGet reference pack `krafs.rimworld.ref` 1.6.4871 and to the Harmony build of the version being compiled. `LoadFolders.xml` makes each game version load the shared root folders plus only its own `<version>/Assemblies`. Version differences live behind `#if` next to their feature; shared helpers are in `Core/Compat/GameCompat.cs`. Reference paths point at the macOS Steam install (`RimManaged`, `HarmonyDll` in the `.csproj`; the 1.7 paths use `RimWorld.app/Contents/MacOS`). On other systems, override them, for example `-p:RimManaged=".../RimWorldWin64_Data/Managed"`.

**Per-module check projects** (local only; `Source/Check/` is git-ignored) compile Core plus a single module in isolation. That catches accidental cross-module references:

```sh
dotnet build Source/Check/Brain/CheckBrain.csproj      # also: BridgeMcp, Cli, Creature, Llm, ToolsAdventure,
                                                       # ToolsCheats, ToolsColony, ToolsEditors, ToolsVision, UI, Voice
```

There is no automated in-game test suite. "Passing" means a clean compile, valid XML and static checks. Real verification happens in the game.

## Architecture

| Module (folder = namespace) | Responsibility |
|---|---|
| `Core` | Mod class and settings, `RimlingRuntime` update loop (menu and game), main-thread queue, JSON, HTTP, logging, event bus (`GameSignal`), per-save `GameComponent_Rimling`, **contracts** (`Core/Contracts/`), `ToolRegistry`, `PlanBroker`, `ActionLog`, `DevChannel` |
| `Creature` | Skin assets, state machine, motion, UI-occupancy map and spot finder, rendering, speech bubble, input, context menu |
| `UI` | Chat window, plan cards, action log, setup wizard, settings tabs, model picker, key bindings |
| `Brain` | Conversation store, prompt builder (stable prefix first, for caching), effort-driven agent loop, durable tasks/events, modes scheduler, temporary autopilot, personalities and secret pranks, help offers, budget, memory (`remember`/`get_memory`), Harmony signal patches |
| `Llm` | `OpenAiCompatBackend` (OpenRouter and custom), model catalogue, ranker and live prober, spend ledger, OpenRouter PKCE auth |
| `Cli` | Claude Code (stream-json), Codex (`app-server` JSON-RPC), Antigravity, Qwen Code and Claude-Code-with-another-provider backends, model/effort lists per program, binary locator (known paths plus login shell), login helpers |
| `Voice` | TTS and STT engines (OpenRouter, custom, system), mic recorder, push-to-talk, audio player and speech queue, babble synth |
| `Tools/Colony`, `Tools/Editors`, `Tools/Cheats`, `Tools/Adventure`, `Tools/Vision` | Tool providers: colony actions and the room planner, pre-game editors and save/load, god powers ported from Majestas (incl. `offer_pact`, CE compatibility), trade/quest/caravan/operation/combat tools, screenshots |
| `Bridge` | RimBridgeServer adapter (reflection only, optional) |
| `Mcp` | In-game MCP server, auth, JSON-RPC, tool calls with approval holds, connection file |

**Harmony patches** are applied class by class on every game version (`RimlingMod.PatchClassByClass`), so a method that changed in one game version cannot stop the other patches; skipped classes are listed under Advanced → Status and in the support report. The start-up code never lets an exception escape the `RimlingBootstrap` type initializer, and a settings window that throws draws a failure page with the report button instead.

**Contracts and startup.** Modules talk to each other only through the interfaces in `Core/Contracts/` (`RimlingServices.Brain/Creature/Voice/Chat/Llm/Mcp/Catalog/Cli`, `ILlmBackend`, `ITtsEngine` …). A module that fails to load therefore degrades a feature without taking down the rest. `RimlingBootstrap` (a `[StaticConstructorOnStartup]`) calls `Init()` on every static class marked **`[RimlingStartup(order)]`** in ascending order, and `Shutdown()` in reverse on quit. The order is GameWatcher 1 → AgentTurnContext 2 → Tools 10 → Bridge 20 → Llm 30 → Cli 35 → Voice 40 → Brain 50 → Mcp 60 → Creature 70 → UI 80 → DevChannel 95. `ToolsModule` then calls `Register()` on every class marked **`[RimlingToolProvider]`**. LLM backends register through `LlmBackends.Register(id, factory)` (`openrouter`, `custom`, `claude_code`, `codex`, `agy`, `qwen_code`, `claude_compat`).

**Threading.** All Verse and Unity access happens on the main thread. Network, process I/O and audio encoding run on workers. They cross over through `RimlingMainThread.Enqueue/Run` and `ToolRegistry.InvokeFromWorker`.

**ToolRegistry.** A `ToolDef` has `Name` (snake_case), an English `Description` for the model, a JSON-Schema string, `Tier`, `Scope`, `Mutates`, `Execute` (main thread) or `ExecuteWorker`, and an optional `Preview`.
- `ToolTier`: `Observe < Help < Cheat < Destructive`. `Invoke` checks `Settings.maxTier`, and Destructive also needs `allowDestructive`. Denied calls return `forbidden`.
- `ToolScope` is a flags enum: `MainMenu | PreGame | InGame` (`Any`). A call on the wrong screen returns `wrong_scope`. The compact catalogue exposes discovery; the concrete action is resolved before policy, approval and execution checks. `map_id` addresses supported map-scoped operations without moving the player's camera; native UI targeting may still require the visible map.
- Results carry `{ok, changed, status, error, errorClass, result, data, changes}` plus an optional `Undo` action that is recorded in the session-only `ActionLog`. Accepted jobs are not proof of completion. Large results remain valid JSON and include a paged result reference. The meta tool `apply_actions` batches calls, and each inner call is checked on its own.

**PlanBroker (approvals).** `approvalMode` decides which mutating calls from the Brain or MCP become a `PendingPlan` with preview lines, shown as a plan card and as a bubble at the creature: *AlwaysAsk* every change, *Auto* only calls the model marks with the reserved argument `confirm: true` (added to every mutating tool's schema and stripped before the tool runs), *AlwaysAllow* none. Autopilot and direct user actions skip the card. MCP calls block their request thread (up to 180 s). Calls arriving within 1.5 s join one card, and a decline returns `declined_by_user`. "Allow all for X min" approves the card, the rest of the current request, and trusts Rimling's own brain for X minutes (never external MCP clients or offers such as pacts); an approved card sets `ToolContext.Confirmed` for its calls. For CLI backends, the `AgentTurn` binds every MCP call to the running Brain turn. That turn carries a policy (full, reads only for Curious wakes, reads plus `offer_pact` for Random wakes), an action budget and a cancellation.

**MCP server.** Streamable HTTP with JSON responses only (no SSE) on `http://127.0.0.1:<port>/mcp/`. The port is set in Advanced, or picked automatically as the first free one in 47850–47870. Every request needs `Authorization: Bearer <token>`, and the token is 32 random bytes that change with each game session. The server speaks JSON-RPC 2.0: `initialize`, `ping`, `tools/list`, `tools/call`. It enforces a 1 MB body limit, JSON depth 64 and 8 concurrent requests. Settings → Advanced shows the URL and token and has a **"Copy setup command for Claude Code"** button (`claude mcp add --transport http rimling <url> --header "Authorization: Bearer <token>"`). **Connection file option:** with `mcpWriteConnectionFile` set to true in `Config/Mod_Rimling_RimlingMod.xml` (there is no UI toggle yet), Rimling writes `<SaveData>/Rimling/mcp-connection.json` (URL and token, mode `0600`, never written if the chmod fails). Local agents can read it to connect without copy and paste; it is removed when the server stops or the option is turned off. The compact entry-point list is filtered by scope. After a screen change, refresh `tools/list`; discover/describe actions for their current availability. Direct named calls remain supported for existing clients.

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

Provide **7 textures**, all 256×256 on the same canvas and pivot, facing right in the side views: `front`, `front_glow`, `front_blink`, `front_talk`, `side`, `side_glow`, `side_blink` (`.png` in `Textures/<texPath>/`). The glow layer is tinted with `glowColor` and drawn behind the body as a soft, pulsing outline. `front_talk` is overlaid while talking. Optional walk frames `side_walk_0` … `side_walk_N` (2–8, each with a matching `_glow`) play while walking. See `Defs/Rimling_Creature.xml` and `Defs/Rimling_Skins_Extra.xml` for the six built-in skins.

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

Active **only while the hidden `devChannelEnabled` switch (settings file only) and "Write extra details to the log" (`debugLog`) are both on**. Each new line appended to `<SaveData>/Rimling/dev-inbox.txt` is sent to Rimling as a chat message. New transcript entries and plan cards are appended to `dev-outbox.txt`. Everything stays in local files and nothing goes over the network. Commands:

`/plan yes|all|no|trust <min>` · `/approval ask|auto|allow` · `/trust <min>|off` · `/tempauto <min> [goal]|off` · `/personality <id>` · `/mode OnDemand|Curious|Random|Autopilot` · `/tier Observe|Help|Cheat|destructive` · `/billing openrouter|custom|cli claude|codex|agy|qwen|compat` · `/voice Off|Babble|Speech` · `/speak <text>` · `/shot <name> [hide]` (PNG to `<SaveData>/Rimling/screenshots/`) · `/offer <text>` · `/undo` · `/signal <Kind> <severity> <text>` · `/wizard` · `/settings [Connection|Subscription|Custom|Voice|Behaviour|Creature|Advanced]` · `/chat` · `/closeall`

## Privacy and security

- Colony data (pawn names, stats, alerts, letters, chat text and, for STT, your recorded audio) goes to **the AI service you choose**. The ZDR switch limits OpenRouter to providers that retain no data. Rimling never records in the background; it records only while push-to-talk is held (Windows and Linux only). Screenshots are taken only when the model calls the tool, and a short message tells you each time.
- API keys are stored in plain text in RimWorld's config folder (`Config/Mod_Rimling_RimlingMod.xml`), and the spend ledger is stored in `Config/Rimling/spend.json`. The structured local audit is independent of extra console debug logging. It records public prompt/tool/reply content through an allowlist and secret redaction; model thinking, reasoning, signatures and raw provider envelopes are not retained. Advanced settings show the active audit path and any writer error. Audit files contain colony and chat data and stay on this computer unless you share them.
- The MCP server binds to loopback only, requires a per-session bearer token and enforces the same permission tiers and plan cards as the built-in brain. CLI backends run with their shell and file tools disabled, because pawn names and mod texts could carry prompt injections.
- OpenRouter requests are tagged `HTTP-Referer: https://github.com/juliusberger00/rimling` and `X-Title: Rimling`.
- Rimling can be added to existing saves. Removing it leaves two orphaned game components in the save (history, memory, pending pacts). RimWorld should skip them with a one-time log error about the missing classes; this is still to be verified in-game.

<!-- github-only:start · shown on GitHub only; the release tools strip this block from the Workshop package -->
## Support

[![Like the mods? Feed the modder.](https://mods.jberger.de/kofi.png)](https://ko-fi.com/jbmods)

The mods are free and stay free. The tip jar is optional: [ko-fi.com/jbmods](https://ko-fi.com/jbmods). Missing a feature or a whole mod? [Commissions are open](https://ko-fi.com/jbmods/commissions), and whatever gets built is released for everyone.
<!-- github-only:end -->

## License

MIT (see `LICENSE`), (c) 2026 juliusberger00. Parts of the cheat tool layer are ported from the author's own mod *Majestas*. Third-party material: `THIRD_PARTY_NOTICES.txt`.

The offline wiki file `Wiki/wiki.json.gz` contains text from the RimWorld Wiki (https://rimworldwiki.com), licensed under CC BY-SA 3.0; it is used for reference lookups only and keeps that license.
