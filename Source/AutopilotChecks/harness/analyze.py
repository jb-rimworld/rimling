#!/usr/bin/env python3
"""Analyze archived v3 runs without contacting the game. Historical v1 logs require --legacy-log.
New results never overwrite the original results.json. Missing evidence stays null, not zero.
"""
import argparse, collections, datetime as dt, json, pathlib, statistics
HERE = pathlib.Path(__file__).resolve().parent
COMBAT = {"draft", "draft_all", "attack", "take_cover", "move_to", "retreat_to", "set_fire_at_will"}

def stamp(e): return dt.datetime.fromisoformat(e["t"]).timestamp()
def payload(value):
    if isinstance(value, dict): return value
    try: return json.loads(value or "{}")
    except (ValueError, TypeError): return {}
def args(e): return payload(e.get("args"))
def delta(t, origin): return None if t is None or origin is None else round(t - origin, 3)
def classify(e):
    name, a = e.get("tool", ""), args(e)
    if name in {"apply_actions", "camera_focus", "highlight", "wait_until_ready"}: return "infrastructure"
    if name in {"notebook", "schedule_wakeup"}:
        return "read" if a.get("action") in {"read", "list"} else "memory_write"
    if "mutation" in e: return "mutation" if e["mutation"] else "read"
    if name == "set_policy" and a.get("policy") in {None, "", "?"} and not a.get("create_from"): return "read"
    if name == "order_pawn" and a.get("action") == "status": return "read"
    return "read" if name.startswith(("get_", "list_", "find_", "ui_")) or a.get("action") == "list" else "mutation"

def analyze(events, rec):
    marks = [e for e in events if e.get("ev") == "mark"]
    begin = next((stamp(e) for e in marks if e.get("text", "").endswith(" START")), None)
    if begin is None and rec.get("startAt"): begin = dt.datetime.fromisoformat(rec["startAt"]).timestamp()
    if begin is None: begin = min((stamp(e) for e in events), default=None)
    end = next((stamp(e) for e in reversed(marks) if e.get("text", "").endswith(" END")), None)
    # The last baseline sample is known at t=0; pre-start gear never yields a negative equipment time.
    baseline_event = next((e for e in reversed(events) if begin is not None and stamp(e) <= begin and
        (e.get("ev") == "state_sample" or e.get("snapshot", {}).get("pawnStates"))), None)
    events = [e for e in events if (begin is None or stamp(e) >= begin) and (end is None or stamp(e) <= end)]
    starts = [e for e in events if e.get("ev") == "turn_start" and e.get("kind") == "Autopilot"]
    ends = [e for e in events if e.get("ev") == "turn_end" and e.get("kind") == "Autopilot"]
    # Tool events stamped with turnCaller are CLI tools; caller=Mcp alone is the external test driver.
    tools = [e for e in events if e.get("ev") == "tool" and (e.get("turnCaller") == "Autopilot" or e.get("caller") == "Autopilot")
             and not e.get("internal") and not e.get("dryRun") and classify(e) != "infrastructure"]
    mutations = [e for e in tools if classify(e) == "mutation"]
    changed = [e for e in mutations if e.get("ok") and e.get("changed", True)]
    errors = [e for e in tools if not e.get("ok")]
    first = lambda seq: min((stamp(e) for e in seq), default=None)
    raid_events = [e for e in events if e.get("ev") == "tool" and e.get("tool") == "fire_raid" and e.get("ok")]
    raid = first([e for e in events if e.get("ev") == "raid_spawn"])
    if raid is None: raid = first(raid_events)
    if raid is None: raid = next((stamp(e) for e in marks if e.get("text", "").endswith((" RAID_ACCEPTED", " RAID"))), None)
    samples = []
    baseline_snapshot = rec.get("startSnapshot", {}) or (baseline_event or {}).get("snapshot", {})
    baseline_pawns = baseline_snapshot.get("pawnStates", []) or (baseline_event or {}).get("pawns", [])
    if begin is not None and baseline_pawns: samples.append((begin, baseline_pawns, baseline_snapshot))
    for e in events:
        if e.get("ev") == "state_sample": samples.append((stamp(e), e.get("pawns", []), e.get("snapshot", {})))
        elif e.get("ev") in {"turn_start", "turn_end", "test_reset"} and e.get("snapshot", {}).get("pawnStates"):
            samples.append((stamp(e), e["snapshot"]["pawnStates"], e["snapshot"]))
    samples.sort(key=lambda s: s[0])
    initial = rec.get("originalPawnIds")
    if initial is None and samples: initial = [p["id"] for p in samples[0][1] if not p.get("dead")]
    initial = set(initial or [])
    baseline = {p["id"]: p for p in baseline_pawns}
    if not baseline and samples: baseline = {p["id"]: p for p in samples[0][1]}
    last = {p["id"]: p for p in samples[-1][1]} if samples else {}
    original_known = bool(initial) and initial.issubset(last)
    arm_times = {}
    ready_times = {}
    for pid in initial:
        arm_times[str(pid)] = delta(next((t for t, ps, _ in samples if any(p["id"] == pid and p.get("weaponId", -1) >= 0 for p in ps)), None), begin)
        ready_times[str(pid)] = delta(next((t for t, ps, _ in samples if any(p["id"] == pid and p.get("weaponReady") for p in ps)), None), begin)
    fighter_ids = {pid for pid in initial if baseline.get(pid, {}).get("violent")}
    all_armed = next((t for t, ps, _ in samples if fighter_ids and all(any(p["id"] == pid and p.get("weaponReady") and not p.get("dead") for p in ps) for pid in fighter_ids)), None)
    orders = [e for e in events if e.get("ev") == "pawn_order_end"]
    durations = [e["seconds"] for e in ends if "seconds" in e]
    days = [e["gameDay"] for e in events if "gameDay" in e]
    combat = [e for e in changed if e.get("tool") in COMBAT and raid is not None and stamp(e) >= raid]
    recovery = [e for e in events if e.get("ev") == "incident" and e.get("phase") == "recovery" and (raid is None or stamp(e) >= raid)]
    recovered_at = first(recovery)
    cleanup = any(e.get("tool") == "undraft_all" and e.get("ok") and recovered_at is not None and stamp(e) >= recovered_at for e in tools)
    # Same 18 checklist labels as PLAN.md. Crop suitability needs agronomic evidence/manual judgment, never infer from any growing zone.
    def has(name, pred=lambda a: True): return any(e.get("tool") == name and e.get("ok") and e.get("changed", True) and pred(args(e)) for e in tools)
    cov = dict(allow_items=has("forbid", lambda a: a.get("forbidden") is False), stockpile=has("create_zone", lambda a: a.get("type") == "stockpile"),
        growing=has("create_zone", lambda a: a.get("type") in {"growing", "grow", "field"}), suitable_crop=None,
        work_priorities=has("set_work_priorities"), schedule=has("set_schedule"), research=has("set_research"), bills=has("add_bill") or has("modify_bill"),
        build=any(has(n) for n in ["place_blueprints", "build_room", "build_pen", "plan_rooms"]),
        bed_room=has("build_room") or has("plan_rooms") or has("place_blueprints", lambda a: "bed" in json.dumps(a).lower()),
        floor=has("place_blueprints", lambda a: any(s in json.dumps(a).lower() for s in ["floor", "tile", "concrete"])),
        mining=has("designate", lambda a: a.get("action") == "mine"), animals=has("manage_animals", lambda a: a.get("action") != "list") or has("designate", lambda a: a.get("action") in {"tame", "hunt"}),
        policies=has("set_policy", lambda a: bool(a.get("policy")) and a.get("policy") != "?") or has("set_pawn_options"),
        notebook=has("notebook", lambda a: a.get("action") in {"write", "append"}), wakeup=has("schedule_wakeup", lambda a: a.get("action", "add") == "add"),
        areas=any(has(n) for n in ["manage_area", "set_allowed_area", "set_home_area", "set_play_settings"]), speed=has("set_time_speed"))
    cli = [e for e in events if e.get("ev") == "cli_turn"]
    hp_loss = 0.0
    for (_, prev, _), (_, cur, _) in zip(samples, samples[1:]):
        previous = {p["id"]: p.get("health", 1) for p in prev}
        hp_loss += sum(max(0, previous.get(p["id"], p.get("health", 1)) - p.get("health", 1)) for p in cur if p["id"] in initial)
    result = dict(run=rec.get("run"), runId=rec.get("runId"), status=rec.get("status"), commit=rec.get("commit"), loadedBuildHash=rec.get("loadedBuildHash"), modFingerprint=rec.get("modFingerprint"), raidSeed=rec.get("raidSeed"),
        raidComposition=[e.get("data") for e in events if e.get("ev") == "raid_spawn"],
        actualModels=dict(collections.Counter(e.get("modelUsed", e.get("model")) for e in ends)),
        settings=rec.get("effectiveSettings", rec.get("requestedSettings")), turns=len(starts), cycles=dict(collections.Counter(e.get("cycle") for e in starts)),
        outcomes=dict(collections.Counter(e.get("outcome") for e in ends)), cancelReasons=dict(collections.Counter(e.get("cancelReason") for e in ends if e.get("cancelReason"))),
        turnSecMedian=round(statistics.median(durations), 2) if durations else None, turnSecMax=max(durations, default=None),
        firstTurnSec=delta(first(starts), begin), firstChangeSec=delta(first(changed), begin),
        firstResumeSec=delta(first([e for e in changed if e.get("tool") == "set_time_speed" and args(e).get("speed") not in {"paused", "pause", "0"}]), begin),
        originalPawnIds=sorted(initial), originalSurvivors=sum(not last[p]["dead"] for p in initial) if original_known else None,
        originalDeaths=sum(last[p]["dead"] for p in initial) if original_known else None,
        originalDowned=sum(last[p].get("downed", False) and not last[p].get("dead") for p in initial) if original_known else None,
        newColonists=sorted(set(last) - initial) if initial else None, equippedSecByPawn=arm_times, combatReadySecByPawn=ready_times,
        allOriginalFightersReadySec=delta(all_armed, begin), actualArmamentObserved=bool(samples),
        toolCalls=len(tools), changesOk=len(changed), noops=sum(e.get("ok") and not e.get("changed", True) for e in mutations),
        readShare=round(sum(classify(e) == "read" for e in tools) / len(tools), 4) if tools else None,
        memoryWrites=sum(classify(e) == "memory_write" for e in tools), errors=len(errors), errorClasses=dict(collections.Counter(e.get("errorClass", e.get("error")) for e in errors)),
        repeatedErrors=sum(n - 1 for n in collections.Counter((e.get("tool"), json.dumps(args(e), sort_keys=True), e.get("error")) for e in errors).values()),
        coverageConfirmed=sum(v is True for v in cov.values()), coverageUnknown=sum(v is None for v in cov.values()), coverageDetail=cov,
        raidReactionSec=delta(first(combat), raid), combatCommands=len(combat), cleanupAfterRecovery=cleanup,
        nativeOrderOutcomes=dict(collections.Counter(e.get("data", {}).get("status") for e in orders)),
        combatAborts=sum(e.get("ev") == "combat_abort" for e in events), observedHealthLoss=round(hp_loss, 3) if samples else None,
        bleedingOriginalsAtEnd=sum(last[p].get("bleeding", 0) > 0 for p in initial) if original_known else None,
        draftedOriginalsAtEnd=sum(last[p].get("drafted", False) for p in initial) if original_known else None,
        endSnapshot=samples[-1][2] if samples else None, gameDaysPlayed=round(max(days) - min(days), 3) if days else None,
        inTokens=sum(e.get("inTokens", 0) for e in cli), outTokens=sum(e.get("outTokens", 0) for e in cli),
        costUsd=round(sum(e.get("costUsd", 0) for e in ends), 5), cliCostEquivUsd=sum(max(0, e.get("costUsd", 0)) for e in cli),
        effortRequested=dict(collections.Counter(e.get("requestedEffort", e.get("effort")) for e in starts)),
        actualCliEffort=dict(collections.Counter(e.get("effort") for e in cli)),
        actualCliModels=dict(collections.Counter(e.get("model") for e in cli)),
        apiEffortSent=dict(collections.Counter(e.get("effortSent") for e in events if e.get("ev") == "model_request" and e.get("purpose") == "autopilot")),
        httpFailures=[{k: e.get(k) for k in ("phase", "ms", "error")} for e in events if e.get("ev") == "http_request" and not e.get("ok")],
        toolHistogram=dict(collections.Counter(e.get("tool") for e in tools)),
        measurementNotes=["Armament/health sampling interval about 2 s; absence is unknown, not death.", "Health loss is sampled summary-health change, not exact combat damage or shooter credit.", "Coverage records accepted work, not completed buildings; suitable_crop requires manual review."])
    return result

def load_jsonl(path):
    events = []
    for i, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        try: events.append(json.loads(line))
        except json.JSONDecodeError as exc: raise ValueError(f"{path}:{i}: malformed archived JSONL") from exc
    return events

def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__); ap.add_argument("paths", nargs="*", type=pathlib.Path)
    ap.add_argument("--output", type=pathlib.Path, default=HERE / "results-v3.json")
    ap.add_argument("--legacy-log", type=pathlib.Path)
    args_ = ap.parse_args(argv); out = {}
    for folder in args_.paths or sorted((HERE / "runs").glob("*/")):
        if not (folder / "run.json").exists(): continue
        rec = json.loads((folder / "run.json").read_text()); events = load_jsonl(folder / "events.jsonl")
        out[rec["runId"]] = analyze(events, rec)
    if args_.legacy_log:
        # Occurrence suffix prevents repeated RUN labels from overwriting one another.
        cur = None; count = collections.Counter(); bucket = []
        for e in load_jsonl(args_.legacy_log):
            words = e.get("text", "").split()
            if e.get("ev") == "mark" and len(words) >= 3 and words[0] == "RUN":
                rid, what = words[1:3]
                if what == "START": count[rid] += 1; cur = rid + "-legacy-" + str(count[rid]); bucket = [e]; continue
                if cur and what == "END":
                    bucket.append(e); out[cur] = analyze(bucket, dict(run=rid, runId=cur, status="legacy-incomplete-measurement")); cur = None; continue
            if cur: bucket.append(e)
    args_.output.write_text(json.dumps(out, ensure_ascii=False, indent=2), encoding="utf-8")
    for rid, result in out.items(): print(rid, "turns", result["turns"], "first action", result["firstChangeSec"], "original survivors", result["originalSurvivors"], "read share", result["readShare"])

if __name__ == "__main__": main()
