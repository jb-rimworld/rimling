# Autopilot 3 regression checks

Run from the worktree, without launching RimWorld or calling a paid model:

```sh
sh Source/build-all.sh
DOTNET_ROOT="$HOME/.dotnet" "$HOME/.dotnet/dotnet" run --project Source/AutopilotChecks/AutopilotChecks.csproj
python3 -m unittest discover -s Source/AutopilotChecks -p 'test_*.py'
python3 Source/AutopilotChecks/check_source.py
```

The C# executable links production contract, JSON, pause-state and streaming code. Its HTTP tests use a loopback server; small game/logging stubs let it run outside Unity. These checks do **not** execute native RimWorld jobs, Harmony patches or Combat Extended. Build checks cover 1.6, 1.5 and 1.4; those gameplay paths still require in-game acceptance.

`harness/run_test.py` and `harness/analyze.py` are versioned copies of the operational scripts in `_Planung_KI-Companion_2026-09-24/autopilot-tests/`. Keep both copies identical. Execute the operational copy to preserve the established artifact location. The runner requires an already-running game and the existing MCP helper in `RIMLING_RC`; it never launches the game. It archives unique `runs/<runId>/` directories and restores whitelisted settings and personal lessons, leaving the companion OnDemand.

`--fixed-effort` preserves the configured high/medium/low comparison; omit it to test adaptive effort. `--raid-seed` defaults to 20260927 and only isolates the injected raid's random generator. Different colony wealth or subsequent simulation can still produce different opponents/outcomes: compare recorded composition and points, not just seed. The external test driver temporarily enables destructive tools to inject the requested raid; `autopilotAllowCheats=false` continues to cap the autonomous agent at Help. The real hourly spending cap is preserved.

The evaluator counts original pawn IDs, actual observed equipment/readiness, outcomes of native jobs, tactical responses and cleanup. Internal reads, batching wrappers, dry runs and driver calls are excluded from model read share. Sampling is about 2 real seconds; absent evidence stays unknown. Coverage records accepted commands, not completed structures. `suitable_crop` intentionally requires manual review. Existing historical logs/results are not overwritten.

The implementation and deferred-scope reports are `ASTRA_UMSETZUNG.md` and `ZURUECKGESTELLT.md` in the operational planning directory. Before committing, restore all three tracked DLL directories as requested; rebuild/install the worktree before in-game testing.
