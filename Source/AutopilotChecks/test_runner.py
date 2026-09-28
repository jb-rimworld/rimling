"""Offline tests of incremental JSONL reading; no MCP connection or game launch."""
import importlib.util
import json
import os
import pathlib
import tempfile
import unittest
from unittest import mock
source = pathlib.Path(__file__).parent / "harness" / "run_test.py"
spec = importlib.util.spec_from_file_location("runner", source)
runner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runner)

class ReaderTests(unittest.TestCase):
    def test_fixture_content_hash_detects_xml_changes_and_missing_mods(self):
        with tempfile.TemporaryDirectory() as folder:
            root = pathlib.Path(folder); (root / "Defs").mkdir()
            definition = root / "Defs" / "storage.xml"; definition.write_text("<capacity>4</capacity>")
            old = runner.fixture_content(["mod.storage=" + folder], ["mod.storage", "juliusberger00.rimling"])
            self.assertEqual(old["status"], "complete")
            self.assertNotIn(folder, str(old))
            definition.write_text("<capacity>8</capacity>")
            new = runner.fixture_content(["mod.storage=" + folder], ["mod.storage"])
            self.assertNotEqual(old["fingerprint"], new["fingerprint"])
            missing = runner.fixture_content(["mod.storage=" + folder], ["mod.storage", "another.mod"])
            self.assertEqual(missing["status"], "unknown")
            self.assertIsNone(missing["fingerprint"])
            self.assertEqual(runner.fixture_content([], ["mod.storage"])["status"], "unknown")

    def test_fixture_content_rejects_symlink_and_duplicate_labels(self):
        with tempfile.TemporaryDirectory() as folder:
            root = pathlib.Path(folder); (root / "real.xml").write_text("data")
            (root / "linked.xml").symlink_to(root / "real.xml")
            self.assertEqual(runner.fixture_content(["mod=" + folder], ["mod"])["status"], "unknown")
            with self.assertRaises(ValueError): runner.fixture_content(["mod=" + folder, "MOD=" + folder], ["mod"])

    def test_partial_line_rotation_and_no_double_count(self):
        with tempfile.TemporaryDirectory() as folder:
            runner.RIM = pathlib.Path(folder)
            logs = runner.RIM / "logs"
            logs.mkdir()
            runner.reset_reader()
            a = logs / "session-a.jsonl"
            a.write_bytes(b'{"ev":"first"}\n{"ev":')
            self.assertEqual(len(runner.read_events()), 1)
            self.assertEqual(len(runner.read_events()), 1)
            with a.open("ab") as f: f.write(b'"second"}\n')
            self.assertEqual(len(runner.read_events()), 2)
            (logs / "session-b.jsonl").write_bytes(b'{"ev":"third"}\n')
            self.assertEqual([e["ev"] for e in runner.read_events()], ["first", "second", "third"])

def line(**kw): return json.dumps(kw) + "\n"
def ev(second, name, session="a" * 32, seq=None, run="", **kw):
    e = dict(t="2026-09-29T10:00:%02d.000000Z" % second, ev=name, sessionId=session, runId=run, **kw)
    if seq is not None: e["seq"] = seq
    return e

class TraceLossTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory(); self.addCleanup(self.tmp.cleanup)
        base = pathlib.Path(self.tmp.name)
        runner.RIM = base / "data"; runner.RIM.mkdir()
        runner.WORKTREE = base / "repo"; self.root = runner.WORKTREE / "Debug" / "Saves"; self.root.mkdir(parents=True)
        runner.reset_reader()
        self.addCleanup(runner.reset_reader)
        self.env = mock.patch.dict(os.environ); self.env.start(); self.addCleanup(self.env.stop)
        os.environ.pop("RIMLING_TRACE_ROOT", None)

    def session(self, sid="a" * 32, lineage="l" * 32, live=True):
        folder = self.root / lineage / "sessions" / sid; folder.mkdir(parents=True, exist_ok=True)
        if live: (folder / ".active").write_text("events-000001.jsonl")
        return folder

    def gaps(self): return [e for e in runner.read_events() if e.get("ev") == "trace_gap"]

    def test_malformed_line_is_a_gap_not_a_crash(self):
        folder = self.session()
        (folder / "events-000001.jsonl").write_bytes(line(**ev(1, "mark", seq=1, run="r1", text="x")).encode() + b"{not json}\n" + b"[1,2]\n" + b"\xff\xfe\n" + line(**ev(2, "mark", seq=2, run="r1", text="y")).encode())
        events = runner.read_events()
        self.assertEqual([e["text"] for e in events if e["ev"] == "mark"], ["x", "y"])
        gaps = [e for e in events if e["ev"] == "trace_gap"]
        self.assertEqual(len(gaps), 3)
        self.assertTrue(all(g["synthetic"] and g["runId"] == "r1" for g in gaps))
        self.assertEqual(len(runner.read_events()), len(events))  # nothing is reported twice

    def test_seq_hole_becomes_a_gap_owned_by_the_run(self):
        folder = self.session()
        (folder / "events-000001.jsonl").write_text(line(**ev(1, "mark", seq=1)) + line(**ev(2, "tool", seq=2, run="r1")) + line(**ev(5, "tool", seq=5, run="r1")))
        gaps = self.gaps()
        self.assertEqual(len(gaps), 1)
        self.assertEqual((gaps[0]["runId"], gaps[0]["droppedEvents"], gaps[0]["sessionId"]), ("r1", 2, "a" * 32))
        self.assertEqual(self.gaps(), gaps)
        with (folder / "events-000001.jsonl").open("a") as f: f.write(line(**ev(6, "tool", seq=6, run="r1")) + line(**ev(9, "tool", seq=8, run="r1")))
        self.assertEqual([g["droppedEvents"] for g in self.gaps()], [2, 1])

    def test_holes_the_writer_already_reported_are_not_reported_twice(self):
        folder = self.session()
        (folder / "events-000001.jsonl").write_text(line(**ev(1, "mark", seq=1)) + line(**ev(2, "trace_gap", droppedEvents=3, run="r1")) + line(**ev(3, "tool", seq=5, run="r1")))
        self.assertEqual([g for g in self.gaps() if g.get("synthetic")], [])

    def test_session_without_its_first_event_is_not_checked(self):
        folder = self.session()
        (folder / "events-000003.jsonl").write_text(line(**ev(1, "tool", seq=40)) + line(**ev(2, "tool", seq=90)))
        self.assertEqual(self.gaps(), [])

    def test_seq_of_two_sessions_of_one_process_do_not_cross_talk(self):
        one, two = self.session("a" * 32), self.session("b" * 32)
        (one / "events-000001.jsonl").write_text(line(**ev(1, "mark", seq=1)) + line(**ev(3, "mark", seq=2)))
        (two / "events-000001.jsonl").write_text(line(**ev(2, "mark", session="b" * 32, seq=1)) + line(**ev(4, "mark", session="b" * 32, seq=2)))
        self.assertEqual(self.gaps(), [])

    def test_segment_removed_before_it_was_fully_read(self):
        folder = self.session()
        first = folder / "events-000001.jsonl"
        first.write_text(line(**ev(1, "mark", seq=1, run="r1")))
        self.assertEqual(self.gaps(), [])
        first.unlink()
        gaps = self.gaps()
        self.assertEqual([(g["reason"], g["runId"]) for g in gaps], [("segment removed before it was fully read", "r1")])

    def test_finished_segment_removed_by_retention_is_not_a_gap(self):
        folder = self.session()
        first, second = folder / "events-000001.jsonl", folder / "events-000002.jsonl"
        first.write_text(line(**ev(1, "mark", seq=1))); second.write_text(line(**ev(2, "mark", seq=2)))
        self.assertEqual(self.gaps(), [])
        first.unlink()
        self.assertEqual(self.gaps(), [])
        (folder / ".active").unlink()  # the session ended: its last segment is final once it was read again
        self.assertEqual(self.gaps(), [])
        second.unlink()
        self.assertEqual(self.gaps(), [])

    def test_bytes_written_before_rotation_are_read_before_the_hole_check(self):
        folder = self.session()
        first, second = folder / "events-000001.jsonl", folder / "events-000002.jsonl"
        first.write_text(line(**ev(1, "mark", seq=1)))
        runner.read_events()
        with first.open("a") as f: f.write(line(**ev(2, "mark", seq=2)))
        second.write_text(line(**ev(3, "mark", seq=3)))
        self.assertEqual([e for e in runner.read_events() if e.get("ev") == "trace_gap"], [])
        self.assertEqual(len([e for e in runner.read_events() if e.get("ev") == "mark"]), 3)

    def test_partial_line_at_the_end_of_a_finished_segment(self):
        folder = self.session()
        (folder / "events-000001.jsonl").write_bytes(line(**ev(1, "mark", seq=1, run="r1")).encode() + b'{"ev":"to')
        self.assertEqual(self.gaps(), [])  # the newest segment of a live session may still be growing
        (folder / "events-000002.jsonl").write_text(line(**ev(2, "mark", seq=2, run="r1")))
        gaps = self.gaps()
        self.assertEqual([(g["reason"], g["runId"]) for g in gaps], [("partial trace line at the end of a finished segment", "r1")])
        self.assertEqual(self.gaps(), gaps)

    def test_only_the_environment_root_is_read_when_it_is_set(self):
        mine, other = self.root.parent / "mine", self.root
        os.environ["RIMLING_TRACE_ROOT"] = str(mine)
        (other / "l" / "sessions" / ("b" * 32)).mkdir(parents=True); (other / "l" / "sessions" / ("b" * 32) / "events-000001.jsonl").write_text(line(**ev(1, "mark", session="b" * 32, seq=1, text="other instance")))
        (mine / "l" / "sessions" / ("a" * 32)).mkdir(parents=True); (mine / "l" / "sessions" / ("a" * 32) / "events-000001.jsonl").write_text(line(**ev(1, "mark", seq=1, text="mine")))
        self.assertEqual([e["text"] for e in runner.read_events()], ["mine"])
        del os.environ["RIMLING_TRACE_ROOT"]; runner.reset_reader()
        self.assertEqual([e["text"] for e in runner.read_events()], ["other instance"])

    def test_dev_results_come_from_the_acknowledging_session_only(self):
        mine, other = "a" * 32, "b" * 32
        events = [ev(1, "test_config", session=mine, seq=3, settings={"who": "mine-old"}),
                  ev(2, "test_config", session=other, seq=9, settings={"who": "other"}),
                  ev(3, "test_config", session=mine, seq=4, settings={"who": "mine"}),
                  ev(4, "test_reset", session=other, seq=10, run="r1"),
                  ev(4, "test_reset", session=mine, seq=5, run="r1"),
                  ev(5, "mark", session=mine, seq=6, text="ACK 1"),
                  ev(6, "test_config", session=mine, seq=7, settings={"who": "later"})]
        ack = events[5]
        self.assertEqual(runner.latest(events, ack, "test_config")["settings"], {"who": "mine"})
        self.assertIs(runner.latest(events, ack, "test_reset", runId="r1")["sessionId"], mine)
        with self.assertRaises(RuntimeError): runner.latest([events[1]], ack, "test_config")

    def test_dev_returns_the_ack_and_ignores_the_other_instances_newer_config(self):
        import threading, time
        mine, other = self.session("a" * 32), self.session("b" * 32)
        theirs = other / "events-000001.jsonl"; ours = mine / "events-000001.jsonl"
        ours.write_text(line(**ev(1, "session_started", seq=1)))
        theirs.write_text(line(**ev(1, "session_started", session="b" * 32, seq=1)))
        def game():
            inbox = runner.RIM / "dev-inbox.txt"
            while not inbox.exists() or "/mark ACK" not in inbox.read_text(): time.sleep(.05)
            ack = [l for l in inbox.read_text().splitlines() if l.startswith("/mark ACK")][0][len("/mark "):]
            with theirs.open("a") as f: f.write(line(**ev(4, "test_config", session="b" * 32, seq=2, settings={"who": "other"})))
            with ours.open("a") as f: f.write(line(**ev(2, "test_config", seq=2, settings={"who": "mine"})) + line(**ev(3, "mark", seq=3, text=ack)))
        thread = threading.Thread(target=game); thread.start()
        events, ack = runner.dev(["/autotest config"], timeout=10)
        thread.join()
        self.assertEqual(ack["sessionId"], "a" * 32)
        self.assertEqual(events[-1]["settings"], {"who": "other"})  # newest in time, but from the other instance
        self.assertEqual(runner.latest(events, ack, "test_config")["settings"], {"who": "mine"})

    def test_dev_results_fall_back_when_session_ids_are_missing(self):
        legacy = [dict(t="2026-09-29T10:00:01.000000Z", ev="test_config", settings={"who": "old"}), dict(t="2026-09-29T10:00:02.000000Z", ev="mark", text="ACK 1")]
        self.assertEqual(runner.latest(legacy, legacy[1], "test_config")["settings"], {"who": "old"})
        modern_ack = ev(3, "mark", seq=2, text="ACK 2")
        self.assertEqual(runner.latest(legacy[:1] + [modern_ack], modern_ack, "test_config")["settings"], {"who": "old"})
        mixed = [ev(1, "test_config", session="b" * 32, seq=1, settings={"who": "other"})]
        with self.assertRaises(RuntimeError): runner.latest(mixed, modern_ack, "test_config")

if __name__ == "__main__": unittest.main()
