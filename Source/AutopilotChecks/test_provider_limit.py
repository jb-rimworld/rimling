"""Offline tests: a provider/plan limit stops a harness run early and never counts as a colony result. No game, no MCP."""
import contextlib
import hashlib
import importlib.util
import io
import json
import os
import pathlib
import tempfile
import types
import unittest
from unittest import mock

HARNESS = pathlib.Path(__file__).parent / "harness"
def load(name, file):
    spec = importlib.util.spec_from_file_location(name, HARNESS / file)
    module = importlib.util.module_from_spec(spec); spec.loader.exec_module(module)
    return module
runner = load("runner_provider_limit", "run_test.py")
analysis = load("analysis_provider_limit", "analyze.py")

CODEX = ("Your plan's limit for Codex is used up for now. Try again later, or pick another AI in the settings. "
         "(try again at Oct 4th, 2026 12:30 PM)")
def turn_end(run, outcome="Error", error=CODEX, kind="Autopilot", second=1):
    return dict(t="2026-09-29T10:00:%02d.000000+00:00" % second, ev="turn_end", runId=run, kind=kind, outcome=outcome, error=error, seconds=1.0)

class ProviderLimitDetection(unittest.TestCase):
    def test_backoff_event_of_the_run_stops(self):
        events = [dict(ev="autopilot_backoff", runId="r1", kind="provider_limit", reason=CODEX, seconds=300)]
        self.assertIn("autopilot_backoff", runner.provider_limit(events, "r1"))
        self.assertIsNone(runner.provider_limit(events, "other-run"))

    def test_spin_backoff_is_not_a_provider_limit(self):
        self.assertIsNone(runner.provider_limit([dict(ev="autopilot_backoff", runId="r1", kind="error_spin", reason="crashed")], "r1"))

    def test_three_limit_errors_in_a_row(self):
        events = [turn_end("r1", second=i) for i in range(3)]
        self.assertIn("3 autopilot turns in a row", runner.provider_limit(events, "r1"))
        self.assertIsNone(runner.provider_limit(events[:2], "r1"))

    def test_a_good_turn_or_other_error_breaks_the_streak(self):
        events = [turn_end("r1"), turn_end("r1"), turn_end("r1", outcome="Done", error=""), turn_end("r1")]
        self.assertIsNone(runner.provider_limit(events, "r1"))
        events = [turn_end("r1"), turn_end("r1", error="Codex stopped unexpectedly."), turn_end("r1"), turn_end("r1")]
        self.assertIsNone(runner.provider_limit(events, "r1"))

    def test_only_autopilot_turns_of_this_run_count(self):
        chat = [turn_end("r1", kind="Chat") for _ in range(3)]
        other = [turn_end("r0") for _ in range(3)]
        self.assertIsNone(runner.provider_limit(chat + other, "r1"))

    def test_limit_wordings(self):
        for text in ("You've hit your usage limit. try again at Oct 4th, 2026 12:30 PM.", "Too many requests right now (429). Please wait a moment.",
                     "Das Limit deines Abos für Codex ist gerade aufgebraucht.", "Your limit at MiniMax is used up for now.", "Quota exceeded for model"):
            self.assertIsNotNone(runner.provider_limit([turn_end("r1", error=text) for _ in range(3)], "r1"), text)
        for text in ("output_limit: repeated continuation made no progress", "Codex reached the turn limit (60 min).", "timeout: the game did not respond"):
            self.assertIsNone(runner.provider_limit([turn_end("r1", error=text) for _ in range(3)], "r1"), text)

class Verdict(unittest.TestCase):
    def test_provider_limit_is_invalid_not_a_colony_result(self):
        rec = dict(status="complete", providerLimit=True, stoppedBy="provider_limit", gameHoursAdvanced=18, raid={"ok": True})
        self.assertEqual(analysis.verdict(rec, {}), ("invalid", ["provider limit reached (not a colony result)"]))
        pawn = dict(id=1, dead=False, downed=False, drafted=False, bleeding=0, weaponId=-1, violent=True, health=1)
        events = [dict(t="2026-09-29T10:00:00.000", ev="state_sample", pawns=[pawn], snapshot={"hostiles": 0}),
                  dict(t="2026-09-29T10:00:01.000", ev="autopilot_backoff", kind="provider_limit", reason=CODEX)]
        result = analysis.analyze(events, rec)
        self.assertEqual((result["verdict"], result["verdictReasons"]), ("invalid", ["provider limit reached (not a colony result)"]))
        self.assertEqual(result["autopilotBackoffs"], {"provider_limit": 1})
        self.assertTrue(result["providerLimit"])
        self.assertNotEqual(analysis.verdict(dict(rec, providerLimit=False), {})[1], ["provider limit reached (not a colony result)"])

class RunnerStopsEarly(unittest.TestCase):
    """main() with the game side replaced by stand-ins: the loop ends at the first trace read that shows the limit."""
    def test_main_loop_stops_with_provider_limit(self):
        with tempfile.TemporaryDirectory() as folder:
            base = pathlib.Path(folder)
            (base / "data").mkdir(); runs = base / "runs"
            worktree = base / "repo"; (worktree / "1.6" / "Assemblies").mkdir(parents=True)
            dll = worktree / "1.6" / "Assemblies" / "Rimling.dll"; dll.write_bytes(b"dll")
            save = base / "fixture.rws"; save.write_text("save")
            state = {"run": None, "raids": 0, "reads": 0}
            clock = {"t": 0.0}
            def monotonic(): clock["t"] += 1.0; return clock["t"]
            def dev(lines, timeout=30):
                for line in [lines] if isinstance(lines, str) else lines:
                    if line.startswith("/autotest reset "): state["run"] = line.split()[-1]
                return [], {}
            def latest(events, ack, name, **match):
                if name == "test_config": return {"settings": {"mode": "OnDemand"}}
                if name == "test_reset":
                    return {"environment": {"modsInLoadOrder": []}, "gameBuild": "1.6", "loadedMvid": "m", "toolCount": 11,
                            "buildHash": hashlib.sha256(b"dll").hexdigest(), "snapshot": {"pawnStates": [{"id": 1, "dead": False}]}}
                return {"t": "2026-09-29T10:00:00+00:00"}
            def mcp(tool, args=None):
                if tool == "fire_raid": state["raids"] += 1
                if tool == "get_screen": return {"ok": True, "data": {"mapLoaded": True}}
                if tool == "get_overview": return {"ok": True, "data": {"food": {"observed_tick": 1000}}}
                return {"ok": True, "data": {}}
            def read_events():
                state["reads"] += 1
                return [turn_end(state["run"], second=i) for i in range(3)] if state["run"] else []
            patches = [mock.patch.object(runner, "RIM", base / "data"), mock.patch.object(runner, "WORKTREE", worktree),
                       mock.patch.object(runner, "dev", dev), mock.patch.object(runner, "latest", latest), mock.patch.object(runner, "mcp", mcp),
                       mock.patch.object(runner, "read_events", read_events),
                       mock.patch.object(runner, "time", types.SimpleNamespace(monotonic=monotonic, sleep=lambda s: None)),
                       mock.patch.object(runner.subprocess, "check_output", lambda *a, **k: "commit\n"),
                       mock.patch.dict(os.environ, {"RIMLING_RC": "stand-in", "RIMLING_RUNS_DIR": str(runs)})]
            with contextlib.ExitStack() as stack:
                for p in patches: stack.enter_context(p)
                stack.enter_context(contextlib.redirect_stdout(io.StringIO())); stack.enter_context(contextlib.redirect_stderr(io.StringIO()))
                runner.main(["T1", "fixture", "60", "59", "--save-file", str(save)])
            rec = json.loads(next(runs.glob("*/run.json")).read_text())
            self.assertEqual((rec["status"], rec["stoppedBy"], rec["providerLimit"]), ("complete", "provider_limit", True))
            self.assertIn("in a row", rec["providerLimitEvidence"])
            self.assertEqual(state["raids"], 0)            # stopped long before the scripted raid
            self.assertLess(clock["t"], 200)               # at the first trace read, not at the real-time cap
            self.assertEqual(analysis.verdict(rec, {})[0], "invalid")

if __name__ == "__main__": unittest.main()
