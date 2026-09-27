#!/usr/bin/env python3
"""Isolated autopilot repetition. Does NOT launch RimWorld. RIMLING_RC must name the existing MCP helper.
python3 run_test.py R1 "Rimling Dev A" 10 3.5 billingPath=Cli ...
Raw observations use unique run IDs; previous runs and personal lessons are preserved.
"""
import argparse, datetime as dt, hashlib, json, os, pathlib, re, shutil, subprocess, time, uuid
HERE = pathlib.Path(__file__).resolve().parent
RIM = pathlib.Path(os.environ.get("RIMLING_DATA", os.path.expanduser("~/Library/Application Support/RimWorld/Rimling")))
WORKTREE = pathlib.Path(os.environ.get("RIMLING_WORKTREE", "/Users/julius/Documents/Coding/22_RimWorld/Rimling-wt-astra"))
BASELINE = dict(autopilotSeconds=90, autopilotAllowCheats=False, autopilotWhilePaused=True,
    autopilotPauseOnThreat=False, autopilotSaveMinutes=0, voiceOutput="Off", approvalMode="AlwaysAllow",
    autopilotAdaptiveEffort=True, autopilotFirstActionSeconds=120, autopilotTurnSeconds=300, autopilotPlanningScale=1,
    orConnectSeconds=30, orFirstProgressSeconds=90, orStreamIdleSeconds=45, orResponseSeconds=300, customRequestSeconds=180,
    orTextModel="deepseek/deepseek-v4-pro", orTextFallback="", maxTier="Cheat", allowDestructive=True) # external test-driver raid only; fair autopilot remains capped at Help

_log_offsets = {}
_log_events = []
def read_events():
    """Incremental byte reads retain incomplete final lines and do not reparse growing session logs."""
    for path in sorted((RIM / "logs").glob("*.jsonl")):
        stat = path.stat()
        inode, offset, tail = _log_offsets.get(path, (stat.st_ino, 0, b""))
        if inode != stat.st_ino or stat.st_size < offset: offset, tail = 0, b""
        with path.open("rb") as f:
            f.seek(offset); chunk = f.read(); offset = f.tell()
        lines = (tail + chunk).split(b"\n"); tail = lines.pop()
        for line in lines:
            if line.strip(): _log_events.append(json.loads(line.decode("utf-8")))
        _log_offsets[path] = (stat.st_ino, offset, tail)
    return _log_events

def dev(lines, timeout=30):
    """The unique marker is acknowledged only after all preceding commands ran on the game thread."""
    if isinstance(lines, str): lines = [lines]
    ack = "ACK " + uuid.uuid4().hex
    with (RIM / "dev-inbox.txt").open("a", encoding="utf-8") as f:
        f.write("\n".join(lines + ["/mark " + ack]) + "\n")
    until = time.monotonic() + timeout
    while time.monotonic() < until:
        events = read_events()
        if any(e.get("ev") == "mark" and e.get("text") == ack for e in events): return events
        time.sleep(.25)
    raise RuntimeError("Dev channel did not acknowledge commands; enable devChannelEnabled, debugLog and sessionLog.")

def mcp(tool, args=None):
    helper = os.environ.get("RIMLING_RC")
    if not helper or not pathlib.Path(helper).is_file(): raise RuntimeError("Set RIMLING_RC to the existing rc helper (no game is launched).")
    response = subprocess.run([helper, tool, json.dumps(args or {})], capture_output=True, text=True, timeout=200, check=True)
    data = json.loads(response.stdout)
    # Some helpers expose the MCP envelope; others return its first text result directly.
    if "content" in data:
        data = json.loads(next(x["text"] for x in data["content"] if x.get("type") == "text"))
    if not data.get("ok", False): raise RuntimeError(tool + ": " + str(data.get("result", data)))
    return data

def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("run"); ap.add_argument("save"); ap.add_argument("minutes", type=float); ap.add_argument("raid_minute", type=float)
    ap.add_argument("settings", nargs="*")
    ap.add_argument("--raid-seed", type=int, default=20260927, help="Seed only the injected incident, restore normal RNG afterwards.")
    ap.add_argument("--fixed-effort", action="store_true", help="Honor configured effort instead of adaptive low/medium; use for R1/R3 effort comparison.")
    args = ap.parse_args(argv)
    if not re.fullmatch(r"[A-Za-z0-9_-]+", args.run): ap.error("run must be a simple label")
    if not 0 <= args.raid_minute < args.minutes: ap.error("raid minute must fall inside the run")
    if not os.environ.get("RIMLING_RC"): ap.error("Set RIMLING_RC first")
    run_id = args.run + "-" + dt.datetime.now().strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex[:6]
    folder = HERE / "runs" / run_id; folder.mkdir(parents=True)
    settings = dict(BASELINE)
    if args.fixed_effort: settings["autopilotAdaptiveEffort"] = False
    for item in args.settings:
        k, v = item.split("=", 1)
        if k not in BASELINE and k not in {"billingPath", "cliKind", "cliClaudeModel", "cliClaudeEffort", "cliCodexModel", "cliCodexEffort", "cliAgyModel", "cliAgyEffort"}: ap.error("Unsupported test setting " + k)
        settings[k] = v
    rec = dict(protocol=3, run=args.run, runId=run_id, save=args.save, minutes=args.minutes,
               raidMinute=args.raid_minute, raidSeed=args.raid_seed, requestedSettings=settings, status="preparing")
    rec["commit"] = subprocess.check_output(["git", "-C", str(WORKTREE), "rev-parse", "HEAD"], text=True).strip()
    dll = WORKTREE / "1.6/Assemblies/Rimling.dll"
    rec["worktreeDllHash"] = hashlib.sha256(dll.read_bytes()).hexdigest()
    lesson = RIM / "lessons.md"; backup = folder / "personal-lessons.backup"
    previous = None; isolated = False
    try:
        ev = dev(["/autotest config"])
        previous = next(e["settings"] for e in reversed(ev) if e.get("ev") == "test_config")
        dev(["/mode OnDemand", "/tempauto off", "/newchat"])
        if lesson.exists(): shutil.copy2(lesson, backup); lesson.unlink()
        isolated = True
        dev(["/set " + k + " " + str(v).lower() if isinstance(v, bool) else "/set " + k + " " + str(v) for k, v in settings.items()])
        rec["load"] = mcp("load_game", {"name": args.save})
        until = time.monotonic() + 240
        while True:
            mcp("wait_until_ready", {"max_seconds": 90})
            screen = mcp("get_screen").get("data", {})
            if screen.get("mapLoaded"): break
            if time.monotonic() > until: raise RuntimeError("No loaded map within 240 s")
        mcp("set_time_speed", {"speed": "paused"})
        ev = dev(["/autotest reset " + run_id, "/newchat", "/autotest config"])
        reset = next(e for e in reversed(ev) if e.get("ev") == "test_reset" and e.get("runId") == run_id)
        rec["environment"] = reset.get("environment", {})
        rec["modFingerprint"] = hashlib.sha256(json.dumps(rec["environment"].get("modsInLoadOrder", []), sort_keys=True).encode()).hexdigest()
        rec["modSettingsHashes"] = {p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in sorted((RIM.parent / "Config").glob("Mod_*.xml"))}
        rec["toolCount"] = reset["toolCount"]
        if rec["toolCount"] > 128: raise RuntimeError("Tool schema exceeds 128 tools")
        rec["loadedBuildHash"] = reset["buildHash"]
        if rec["loadedBuildHash"] != rec["worktreeDllHash"]: raise RuntimeError("Loaded DLL differs from worktree DLL. Install/rebuild this worktree first.")
        rec["effectiveSettings"] = next(e["settings"] for e in reversed(ev) if e.get("ev") == "test_config")
        rec["startSnapshot"] = reset["snapshot"]
        rec["originalPawnIds"] = [p["id"] for p in reset["snapshot"].get("pawnStates", []) if not p["dead"]]
        if not rec["originalPawnIds"]: raise RuntimeError("No initial colonists in snapshot")
        rec["start"] = mcp("get_overview")
        ev = dev(["/mark RUN " + run_id + " START", "/mode Autopilot"])
        rec["startAt"] = next(e["t"] for e in reversed(ev) if e.get("ev") == "mark" and e.get("text") == "RUN " + run_id + " START")
        rec["status"] = "running"; t0 = time.monotonic(); raided = False
        while time.monotonic() - t0 < args.minutes * 60:
            if not raided and time.monotonic() - t0 >= args.raid_minute * 60:
                dev("/mark RUN " + run_id + " RAID_REQUEST")
                rec["raid"] = mcp("fire_raid", {"faction": "Pirate", "points": 1.0, "strategy": "ImmediateAttack", "arrival": "EdgeWalkIn", "seed": args.raid_seed})
                dev("/mark RUN " + run_id + " RAID_ACCEPTED"); raided = True
            time.sleep(.5)
        rec["status"] = "complete"
    except BaseException as exc:
        rec["status"] = "failed"; rec["error"] = str(exc)
        raise
    finally:
        try:
            if isolated:
                dev(["/mode OnDemand", "/tempauto off", "/newchat"])
                mcp("set_time_speed", {"speed": "paused"})
                dev(["/autotest snapshot", "/mark RUN " + run_id + " END"])
                for tool, params in [("get_overview", {}), ("get_colonists", {}), ("get_combat_state", {}), ("get_environment", {"brief": True}), ("get_alerts", {})]:
                    rec["end_" + tool] = mcp(tool, params)
        except Exception as exc: rec["cleanupError"] = str(exc)
        finally:
            if isolated:
                if lesson.exists(): shutil.copy2(lesson, folder / "run-lessons.md"); lesson.unlink()
                if backup.exists(): shutil.copy2(backup, lesson)
            events = [e for e in read_events() if e.get("runId") == run_id or (e.get("ev") == "mark" and run_id in e.get("text", ""))]
            (folder / "events.jsonl").write_text("".join(json.dumps(e, ensure_ascii=False) + "\n" for e in events), encoding="utf-8")
            if previous is not None:
                try:
                    # Keep OnDemand on exit so restoring a previous Autopilot mode cannot start an unintended run.
                    restore = ["/set " + k + " " + str(v) for k, v in previous.items() if k not in {"mode", "sessionLog"}]
                    dev(["/autotest stop"] + restore + ["/mode OnDemand"])
                except Exception as exc: rec["restoreError"] = str(exc)
            (folder / "run.json").write_text(json.dumps(rec, ensure_ascii=False, indent=2), encoding="utf-8")
    print(run_id, rec["status"], folder)

if __name__ == "__main__": main()
