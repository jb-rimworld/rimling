# Autopilot 3 regression checks

Run from the worktree, without launching RimWorld or calling a paid model:

```sh
sh Source/build-all.sh
DOTNET_ROOT="$HOME/.dotnet" "$HOME/.dotnet/dotnet" run --project Source/AutopilotChecks/AutopilotChecks.csproj
python3 -m unittest discover -s Source/AutopilotChecks -p 'test_*.py'
python3 Source/AutopilotChecks/check_source.py
"$HOME/.dotnet/dotnet" run --project Source/TraceChecks/TraceChecks.csproj
```

The C# executable links production contract, JSON, pause-state and streaming code. Its HTTP tests use a loopback server; small game/logging stubs let it run outside Unity. These checks do **not** execute native RimWorld jobs, Harmony patches or Combat Extended. Build checks cover 1.6, 1.5 and 1.4; those gameplay paths still require in-game acceptance.

`harness/run_test.py` and `harness/analyze.py` are the versioned schema-4 runner/evaluator. Historical operational scripts and artifacts in `_Planung_KI-Companion_2026-09-24/autopilot-tests/` are preserved; they are not overwritten or assumed identical. The runner requires an already-running test game and the existing MCP helper in `RIMLING_RC`; it never launches a game. Use `RIMLING_WORKTREE` and `RIMLING_DATA` for the isolated test installation. It archives unique `harness/runs/<runId>/` directories and restores whitelisted settings and personal lessons, leaving the companion OnDemand. Running the harness can invoke whichever model the existing test game has configured; the unit checks above never do so.

The reader accepts legacy SaveData `logs/`, the mod's `Debug/Saves/`, SaveData fallback `Debug/Saves/`, and an explicit `RIMLING_TRACE_ROOT`. It handles partial physical lines, rotated segments and reassembles schema-4 `trace_part` records. Private model events/fields are excluded when loading historical files. Incomplete multipart records produce a trace gap rather than a partial success.

Use `--save-file exact-fixture.rws` to pin the actual save bytes and `--reference baseline/run.json` to fail closed on changes to save hash, game assembly identity, mod assembly fingerprint, gameplay-settings hashes, initial colony snapshot and injected raid composition/points. `--game-hours` defaults to 18 and `--raid-game-hour` to 6; a real-time cap remains. `gameBuild` is the running Game assembly version plus MVID, not a guessed display version. The initial fixture includes wealth, preventing the previously observed 9,720-versus-62,919 starting-state comparison. Runtime manifests record package ids, assembly versions/MVIDs, optional declared mod versions and SHA256 hashes of game-instance Mod_*.xml settings, without copying config contents. For full fixture comparisons supply `--fixture-root package.id=/mod/root` once for every loaded package except Rimling (whose DLL identity is recorded separately). The harness hashes all files under those explicit roots outside Unity and writes relative filenames/hashes to `fixture-content.json`. Missing roots, empty directories, symlinks or missing runtime evidence leave content coverage `unknown`; no content hash is synthesized from an absent inventory. Without this optional inventory, individual outcome measurements still run, but full comparisons remain unverified. A reference gate requires complete matching inventories and an actual raid composition/points hash on both runs. Model comparisons permit different requested models, but each actual CLI model must exactly match its own requested ID; use exact IDs, not ambiguous aliases. Existing runs without the new fixture evidence remain unverified comparisons.

The evaluator reports survival/technical verdict separately from colony-quality alerts. Missing outcome samples stay `unknown`; a trace gap or fixture mismatch is `invalid`. Native orders without an observed end remain open/unknown. Animals are excluded from both original and new-colonist counts. `--reference` on `analyze.py` applies the same comparison gate to archived runs.

`--fixed-effort` preserves the configured high/medium/low comparison; omit it to test adaptive effort. `--raid-seed` defaults to 20260927 and only isolates the injected raid's random generator. Different colony wealth or subsequent simulation can still produce different opponents/outcomes: compare recorded composition and points, not just seed. The external test driver temporarily enables destructive tools to inject the requested raid; `autopilotAllowCheats=false` continues to cap the autonomous agent at Help. The real hourly spending cap is preserved.

The evaluator counts original pawn IDs, actual observed equipment/readiness, outcomes of native jobs, tactical responses and cleanup. Internal reads, batching wrappers, dry runs and driver calls are excluded from model read share. Sampling is about 2 real seconds; absent evidence stays unknown. Coverage records accepted commands, not completed structures. `suitable_crop` intentionally requires manual review. Existing historical logs/results are not overwritten.

The implementation and deferred-scope reports are `ASTRA_UMSETZUNG.md` and `ZURUECKGESTELLT.md` in the operational planning directory. Before committing, restore all three tracked DLL directories as requested; rebuild/install the worktree before in-game testing.
