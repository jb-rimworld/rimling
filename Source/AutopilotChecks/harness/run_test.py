#!/usr/bin/env python3
"""Isolated autopilot repetition. Does NOT launch RimWorld. RIMLING_RC must name the existing MCP helper.
python3 run_test.py R1 "Rimling Dev A" 10 3.5 billingPath=Cli ...
Raw observations use unique run IDs; previous runs and personal lessons are preserved.
"""
import argparse, datetime as dt, hashlib, json, os, pathlib, re, shutil, subprocess, sys, time, uuid
HERE = pathlib.Path(__file__).resolve().parent
if str(HERE) not in sys.path: sys.path.insert(0, str(HERE))
from trace_io import SeqAudit, TraceDecoder, decode_line, gap
from analyze import fingerprint, fixture_issues
RIM = pathlib.Path(os.environ.get("RIMLING_DATA", os.path.expanduser("~/Library/Application Support/RimWorld/Rimling")))
WORKTREE = pathlib.Path(os.environ.get("RIMLING_WORKTREE", str(HERE.parents[2])))
BASELINE = dict(autopilotSeconds=90, autopilotAllowCheats=False, autopilotWhilePaused=True,
    autopilotPauseOnThreat=False, autopilotSaveMinutes=0, voiceOutput="Off", approvalMode="AlwaysAllow",
    autopilotAdaptiveEffort=True, autopilotFirstActionSeconds=120, autopilotTurnSeconds=300, autopilotPlanningScale=1,
    orConnectSeconds=30, orFirstProgressSeconds=90, orStreamIdleSeconds=45, orResponseSeconds=300, customRequestSeconds=180,
    orTextModel="deepseek/deepseek-v4-pro", orTextFallback="", maxTier="Cheat", allowDestructive=True) # external test-driver raid only; fair autopilot remains capped at Help

_log_offsets = {}
_log_events = []
_log_meta = {}      # per segment: run = last runId read from it, done = nothing more will be appended to it
_decoder = TraceDecoder()
_audit = SeqAudit()
def reset_reader():
    for state in (_log_offsets, _log_events, _log_meta): state.clear()
    global _decoder, _audit
    _decoder, _audit = TraceDecoder(), SeqAudit()

def trace_roots():
    """RIMLING_TRACE_ROOT names this instance's own trace folder (the game process needs the same variable); without it the
    mod folder's Debug/Saves and the SaveData fallback are scanned, which parallel instances on one checkout share."""
    custom = os.environ.get("RIMLING_TRACE_ROOT")
    return [pathlib.Path(custom)] if custom else [WORKTREE / "Debug" / "Saves", RIM / "Debug" / "Saves"]

def _event_key(e):
    stamp = e.get("t", e.get("utc"))
    return (dt.datetime.fromisoformat(stamp).timestamp() if stamp else 0, e.get("seq", 0))

def _meta(path): return _log_meta.setdefault(path, {"run": "", "done": False})

def _read_segment(path, fresh):
    """Reads what was appended to one segment. Returns False when the file is gone. Incomplete final lines are kept for the next call."""
    try:
        stat = path.stat()
        inode, offset, tail = _log_offsets.get(path, (stat.st_ino, 0, b""))
        if inode != stat.st_ino or stat.st_size < offset: offset, tail = 0, b""
        with path.open("rb") as f:
            f.seek(offset); chunk = f.read(); offset = f.tell()
    except FileNotFoundError: return False
    except OSError as exc: print("[harness] trace segment unreadable for now: " + type(exc).__name__, file=sys.stderr); return True
    meta = _meta(path)
    lines = (tail + chunk).split(b"\n"); tail = lines.pop()
    for line in lines:
        if not line.strip(): continue
        events, bad = decode_line(_decoder, line, meta["run"], path.parent.name + "/" + path.name)
        if bad: fresh.append(bad)
        for e in events:
            meta["run"] = e.get("runId") or meta["run"]
            _audit.add(e); fresh.append(e)
    _log_offsets[path] = (stat.st_ino, offset, tail)
    return True

def read_events():
    """Incremental byte reads retain incomplete final lines and do not reparse growing session logs.
    Data that cannot be read is reported as a synthetic trace_gap event instead of being skipped silently: a malformed line,
    a partial line at the end of a finished segment, a segment removed (retention) before it was fully read, or a hole in a
    session's seq numbers. Call this regularly during a run so retention cannot remove a segment nobody has read yet."""
    fresh = []
    paths = set((RIM / "logs").glob("*.jsonl"))
    for root in trace_roots(): paths.update(root.rglob("events-*.jsonl"))
    for path in sorted(paths):
        if not _read_segment(path, fresh) and path not in _log_offsets:
            fresh.append(gap("segment removed before it was read", file=path.parent.name + "/" + path.name))
    # A segment is final once a later one exists next to it or its session lease is gone. Read those once more: bytes written
    # between the first read and the rotation must not be mistaken for a hole in the seq numbers.
    newest = {}
    for path in paths: newest[path.parent] = max(newest.get(path.parent, ""), path.name)
    for path in sorted(paths):
        if not path.name.startswith("events-") or (path.name == newest[path.parent] and (path.parent / ".active").exists()): continue
        if _read_segment(path, fresh) and path in _log_offsets and not _meta(path)["done"]:
            _meta(path)["done"] = True
            inode, offset, tail = _log_offsets[path]
            if tail.strip():
                fresh.append(gap("partial trace line at the end of a finished segment", _meta(path)["run"], file=path.parent.name + "/" + path.name))
                _log_offsets[path] = (inode, offset, b"")
    for path in [p for p in _log_offsets if p not in paths and not p.exists()]:
        meta = _log_meta.pop(path, {"run": "", "done": False}); del _log_offsets[path]
        if not meta["done"]: fresh.append(gap("segment removed before it was fully read", meta["run"], file=path.parent.name + "/" + path.name))
    fresh.extend(_audit.gaps())
    if fresh:
        for e in fresh:
            if e.get("synthetic"): print("[harness] trace gap: " + str(e.get("reason")) + " " + str(e.get("file", e.get("sessionId", ""))), file=sys.stderr)
        _log_events.extend(fresh)
        _log_events.sort(key=_event_key)
    return _log_events

def latest(events, ack, name, **match):
    """The newest `name` event the acknowledging game session wrote up to the ACK mark. Parallel instances share a trace root,
    so an event counts only when its sessionId equals the ACK's (no sessionId on the ACK: legacy trace, no filtering)."""
    session, upto = ack.get("sessionId"), ack.get("seq")
    found = [e for e in events if e.get("ev") == name and all(e.get(k) == v for k, v in match.items())
             and not (isinstance(upto, int) and isinstance(e.get("seq"), int) and e["seq"] > upto)]
    mine = [e for e in found if not session or e.get("sessionId") == session]
    # Lines without any sessionId predate the field and cannot belong to another instance's session.
    mine = mine or [e for e in found if "sessionId" not in e]
    if not mine: raise RuntimeError("No " + name + " event from the game session that acknowledged the command")
    return mine[-1]

def dev(lines, timeout=30):
    """The unique marker is acknowledged only after all preceding commands ran on the game thread.
    Returns (events, ack): the ACK mark identifies the game session (ack["sessionId"]) whose output belongs to this call."""
    if isinstance(lines, str): lines = [lines]
    ack = "ACK " + uuid.uuid4().hex
    with (RIM / "dev-inbox.txt").open("a", encoding="utf-8") as f:
        f.write("\n".join(lines + ["/mark " + ack]) + "\n")
    until = time.monotonic() + timeout
    while time.monotonic() < until:
        events = read_events()
        mark = next((e for e in events if e.get("ev") == "mark" and e.get("text") == ack), None)
        if mark: return events, mark
        time.sleep(.25)
    raise RuntimeError("Dev channel did not acknowledge commands; enable devChannelEnabled, debugLog and sessionLog"
                       + " (trace folders read: " + ", ".join(str(r) for r in trace_roots()) + ").")

# Provider/plan limit wording in turn errors: raw provider text and Rimling's EN/DE limit messages.
LIMIT_TEXT = re.compile(r"usage limit|rate.?limit|quota|\b429\b|too many requests|limit (?:reached|exceeded)|"
                        r"limit (?:for|at) .{1,60}? (?:is )?used up|nutzungslimit|limit deines|kontingent", re.I)

def provider_limit(events, run_id):
    """Evidence that this run's brain cannot answer because of a provider limit: an autopilot_backoff of kind provider_limit,
    or 3 autopilot turns in a row that ended with an Error mentioning a limit/quota. Returns a short reason or None.
    A spin backoff (turns failing fast for other reasons) is not a provider limit and does not stop the run."""
    streak = 0
    for e in events or []:
        if e.get("runId") != run_id: continue
        if e.get("ev") == "autopilot_backoff" and e.get("kind", "provider_limit") == "provider_limit":
            return "autopilot_backoff: " + str(e.get("reason", ""))[:200]
        if e.get("ev") == "turn_end" and e.get("kind") == "Autopilot":
            if e.get("outcome") == "Error" and LIMIT_TEXT.search(str(e.get("error", ""))):
                streak += 1
                if streak >= 3: return str(streak) + " autopilot turns in a row failed with a provider limit: " + str(e.get("error", ""))[:200]
            else: streak = 0
    return None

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

def fixture_content(roots, package_ids):
    """Explicit offline file inventory, outside Unity. Every loaded non-Rimling package needs a root.

    No file contents or absolute paths are archived, only relative names and SHA256. Symlinks are
    not followed: their target would make the declared fixture boundary ambiguous.
    """
    configured, issues = {}, []
    for item in roots:
        name, sep, path = item.partition("=")
        key = name.lower()
        if not sep or not re.fullmatch(r"[a-z0-9_.-]+", key) or key in configured:
            raise ValueError("--fixture-root must be a unique package.id=/path")
        configured[key] = pathlib.Path(path)
    expected = {p.lower() for p in package_ids if p.lower() != "juliusberger00.rimling"}
    if not expected: issues.append("loaded package inventory unavailable")
    for key in sorted(expected - configured.keys()): issues.append("missing root: " + key)
    for key in sorted(configured.keys() - expected): issues.append("root not in loaded package inventory: " + key)
    packages = {}
    for key, root in sorted(configured.items()):
        files = []
        try:
            if not root.is_dir() or root.is_symlink(): raise ValueError("root must be a real directory")
            for path in sorted(root.rglob("*")):
                if path.is_symlink(): raise ValueError("symlink in declared fixture root")
                if not path.is_file(): continue
                before = path.stat(); sha = hashlib.sha256()
                with path.open("rb") as stream:
                    for chunk in iter(lambda: stream.read(1024 * 1024), b""): sha.update(chunk)
                after = path.stat()
                if (before.st_size, before.st_mtime_ns) != (after.st_size, after.st_mtime_ns):
                    raise ValueError("file changed during inventory")
                files.append(dict(path=path.relative_to(root).as_posix(), bytes=after.st_size, sha256=sha.hexdigest()))
            if not files: raise ValueError("empty fixture root")
            packages[key] = files
        except (OSError, ValueError) as exc:
            # Errors report the type and package, never a path/secret copied from an OS exception.
            issues.append("unreadable/incomplete root: " + key + " (" + type(exc).__name__ + ")")
    complete = not issues and bool(packages)
    return dict(status="complete" if complete else "unknown", packages=packages, issues=issues,
                fingerprint=fingerprint(packages) if complete else None,
                scope="all files under explicitly supplied loaded-mod roots; Rimling build recorded separately")

def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("run"); ap.add_argument("save"); ap.add_argument("minutes", type=float); ap.add_argument("raid_minute", type=float)
    ap.add_argument("settings", nargs="*")
    ap.add_argument("--raid-seed", type=int, default=20260927, help="Seed only the injected incident, restore normal RNG afterwards.")
    ap.add_argument("--save-file", type=pathlib.Path, help="Exact .rws fixture file; defaults to the data folder Saves path.")
    ap.add_argument("--reference", type=pathlib.Path, help="Frozen baseline run.json; fail before starting on missing or mismatched fixture evidence.")
    ap.add_argument("--fixture-root", action="append", default=[], help="Optional package.id=/mod/root, repeat for each loaded package except Rimling; required for verified full-content comparison.")
    ap.add_argument("--game-hours", type=float, default=18, help="Simulation-time target (0 disables).")
    ap.add_argument("--raid-game-hour", type=float, default=6, help="Simulation-time raid point, real-time fallback retained.")
    ap.add_argument("--extra-raid-game-hours", default="", help="Comma list of further scripted raids (game hours after start) for long runs; same seed offset per raid.")
    ap.add_argument("--timeline-every", type=float, default=0, help="Game hours between overview/alert timeline samples stored in run.json (long runs).")
    ap.add_argument("--fixed-effort", action="store_true", help="Honor configured effort instead of adaptive low/medium; use for R1/R3 effort comparison.")
    args = ap.parse_args(argv)
    if not re.fullmatch(r"[A-Za-z0-9_-]+", args.run): ap.error("run must be a simple label")
    if not 0 <= args.raid_minute < args.minutes: ap.error("raid minute must fall inside the run")
    if not os.environ.get("RIMLING_RC"): ap.error("Set RIMLING_RC first")
    run_id = args.run + "-" + dt.datetime.now().strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex[:6]
    folder = pathlib.Path(os.environ.get("RIMLING_RUNS_DIR", str(HERE / "runs"))) / run_id; folder.mkdir(parents=True)
    settings = dict(BASELINE)
    if args.fixed_effort: settings["autopilotAdaptiveEffort"] = False
    for item in args.settings:
        k, v = item.split("=", 1)
        if k not in BASELINE and k not in {"billingPath", "cliKind", "cliClaudeModel", "cliClaudeEffort", "cliCodexModel", "cliCodexEffort", "cliAgyModel", "cliAgyEffort", "agentEffort", "autopilotEffortCadence"}: ap.error("Unsupported test setting " + k)
        settings[k] = v
    rec = dict(protocol=4, targetGameHours=args.game_hours, run=args.run, runId=run_id, save=args.save, minutes=args.minutes,
               raidMinute=args.raid_minute, raidSeed=args.raid_seed, requestedSettings=settings, status="preparing")
    save_file = args.save_file or (RIM.parent / "Saves" / (args.save + ".rws"))
    if not save_file.is_file(): raise RuntimeError("Exact save fixture missing; provide --save-file")
    rec["saveHash"] = hashlib.sha256(save_file.read_bytes()).hexdigest()
    reference = json.loads(args.reference.read_text()) if args.reference else None
    rec["commit"] = subprocess.check_output(["git", "-C", str(WORKTREE), "rev-parse", "HEAD"], text=True).strip()
    dll = WORKTREE / "1.6/Assemblies/Rimling.dll"
    rec["worktreeDllHash"] = hashlib.sha256(dll.read_bytes()).hexdigest()
    lesson = RIM / "lessons.md"; backup = folder / "personal-lessons.backup"
    previous = None; isolated = False
    try:
        ev, ack = dev(["/autotest config"])
        previous = latest(ev, ack, "test_config")["settings"]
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
        ev, ack = dev(["/autotest reset " + run_id, "/newchat", "/autotest config"])
        reset = latest(ev, ack, "test_reset", runId=run_id)
        rec["environment"] = reset.get("environment", {})
        mod_inventory = rec["environment"].get("modsInLoadOrder")
        rec["modFingerprint"] = fingerprint([m for m in mod_inventory if m.get("packageId", "").lower() != "juliusberger00.rimling"]) if mod_inventory else None
        contents = fixture_content(args.fixture_root, [m["packageId"] for m in (mod_inventory or []) if m.get("packageId")])
        (folder / "fixture-content.json").write_text(json.dumps(contents, ensure_ascii=False, indent=2), encoding="utf-8")
        rec["fixtureContentStatus"] = contents["status"]
        rec["fixtureContentFingerprint"] = contents["fingerprint"]
        rec["fixtureContentIssues"] = contents["issues"]
        rec["gameBuild"] = reset.get("gameBuild")
        rec["loadedMvid"] = reset.get("loadedMvid")
        rec["modSettingsHashes"] = rec["environment"].get("modSettingsHashes")
        rec["gameplaySettingsFingerprint"] = fingerprint({k: v for k, v in rec["modSettingsHashes"].items() if "rimling" not in k.lower()}) if rec["environment"].get("configStatus") == "complete" and isinstance(rec["modSettingsHashes"], dict) else None
        rec["toolCount"] = reset["toolCount"]
        # Native capability count may exceed provider tool schema limits; discovery controls the exposed surface.
        rec["loadedBuildHash"] = reset["buildHash"]
        if rec["loadedBuildHash"] != rec["worktreeDllHash"]: raise RuntimeError("Loaded DLL differs from worktree DLL. Install/rebuild this worktree first.")
        rec["effectiveSettings"] = latest(ev, ack, "test_config")["settings"]
        rec["startSnapshot"] = reset["snapshot"]
        rec["originalPawnIds"] = [p["id"] for p in reset["snapshot"].get("pawnStates", []) if not p["dead"] and p.get("kind", "colonist") == "colonist"]
        fixture_keys = ("colonists", "wealth", "foodDays", "moodAvg", "pawnStates", "blueprints", "frames", "hostiles")
        rec["initialFixtureHash"] = fingerprint({k: rec["startSnapshot"].get(k) for k in fixture_keys})
        if reference is not None:
            rec["comparisonIssues"] = fixture_issues(rec, reference, require_raid=False)
            if rec["comparisonIssues"]: raise RuntimeError("; ".join(rec["comparisonIssues"]))
        if not rec["originalPawnIds"]: raise RuntimeError("No initial colonists in snapshot")
        rec["start"] = mcp("get_overview")
        ev, ack = dev(["/mark RUN " + run_id + " START", "/mode Autopilot"])
        rec["startAt"] = latest(ev, ack, "mark", text="RUN " + run_id + " START")["t"]
        rec["status"] = "running"; t0 = time.monotonic(); raided = False
        def game_hours():
            tick = mcp("get_overview").get("data", {}).get("food", {}).get("observed_tick")
            if tick is None: raise RuntimeError("No exact simulation tick in overview")
            return float(tick) / 2500
        start_hours = game_hours(); advanced = 0; last_check = 0
        extra = sorted(float(x) for x in args.extra_raid_game_hours.split(",") if x.strip()); rec["extraRaids"] = []
        rec["timeline"] = []; next_sample = 0.0; last_tick_wall = (start_hours, time.monotonic()); rec["maxStallSec"] = 0
        last_read = time.monotonic()
        while time.monotonic() - t0 < args.minutes * 60:
            if time.monotonic() - last_read >= 30:
                # Consume every segment long before retention can prune it, and surface trace gaps while the run is still going.
                last_read = time.monotonic(); fresh = None
                try: fresh = read_events()
                except Exception as exc: rec["traceReadErrors"] = rec.get("traceReadErrors", 0) + 1; print("[harness] trace read failed: " + repr(exc)[:200], file=sys.stderr)
                # A provider/plan limit leaves the colony without a brain: stop early, the run says nothing about play quality.
                limit = provider_limit(fresh, run_id)
                if limit:
                    rec["stoppedBy"] = "provider_limit"; rec["providerLimit"] = True; rec["providerLimitEvidence"] = limit
                    print("[harness] provider limit reached, stopping early: " + limit, file=sys.stderr)
                    break
            if time.monotonic() - last_check >= 10:
                advanced = game_hours() - start_hours; last_check = time.monotonic()
                if args.game_hours and advanced >= args.game_hours: rec["stoppedBy"] = "game_hours"; break
            if extra and raided and advanced >= extra[0]:
                due = extra.pop(0)
                try:
                    dev("/mark RUN " + run_id + " RAID_REQUEST_EXTRA")
                    r2 = mcp("fire_raid", {"faction": "Pirate", "points": 1.0, "strategy": "ImmediateAttack", "arrival": "EdgeWalkIn", "seed": args.raid_seed + len(rec["extraRaids"]) + 1})
                    rec["extraRaids"].append(dict(atGameHours=round(advanced, 2), ok=r2.get("ok", False), points=r2.get("data", {}).get("points")))
                except Exception as exc: rec["extraRaids"].append(dict(atGameHours=round(advanced, 2), ok=False, error=str(exc)[:200]))
            if args.timeline_every and advanced >= next_sample:
                next_sample = advanced + args.timeline_every
                try:
                    rec["timeline"].append(dict(gameHours=round(advanced, 2), realSec=round(time.monotonic() - t0), overview=mcp("get_overview").get("data"), alerts=mcp("get_alerts").get("data")))
                except Exception as exc: rec["timeline"].append(dict(gameHours=round(advanced, 2), error=str(exc)[:200]))
            if advanced > last_tick_wall[0] + 0.05: last_tick_wall = (advanced, time.monotonic())
            rec["maxStallSec"] = max(rec["maxStallSec"], round(time.monotonic() - last_tick_wall[1]))
            if not raided and ((args.raid_game_hour and advanced >= args.raid_game_hour) or time.monotonic() - t0 >= args.raid_minute * 60):
                dev("/mark RUN " + run_id + " RAID_REQUEST")
                rec["raid"] = mcp("fire_raid", {"faction": "Pirate", "points": 1.0, "strategy": "ImmediateAttack", "arrival": "EdgeWalkIn", "seed": args.raid_seed})
                raid_data = rec["raid"].get("data", {})
                rec["raidCompositionHash"] = fingerprint({"points": round(raid_data["points"], 1),
                    "spawned": [{k: p.get(k) for k in ("kind", "weapon", "x", "z")} for p in raid_data["spawned"]]}) if isinstance(raid_data.get("points"), (int, float)) and raid_data.get("spawned") else None
                if reference is not None:
                    rec["comparisonIssues"] = fixture_issues(rec, reference)
                    if rec["comparisonIssues"]: raise RuntimeError("; ".join(rec["comparisonIssues"]))
                dev("/mark RUN " + run_id + " RAID_ACCEPTED"); raided = True
            time.sleep(.5)
        rec["gameHoursAdvanced"] = round(game_hours() - start_hours, 4)
        rec.setdefault("stoppedBy", "real_time_cap")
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
            if _decoder.incomplete(): events.append(_decoder.incomplete())
            started = _event_key({"t": rec["startAt"]})[0] if rec.get("startAt") else 0  # gaps found in older history are not this run's
            rec["unattributedTraceGaps"] = sum(1 for e in _log_events if e.get("synthetic") and not e.get("runId") and _event_key(e)[0] >= started)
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
