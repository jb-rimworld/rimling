"""Offline tests of incremental JSONL reading; no MCP connection or game launch."""
import importlib.util
import pathlib
import tempfile
import unittest
source = pathlib.Path(__file__).parent / "harness" / "run_test.py"
spec = importlib.util.spec_from_file_location("runner", source)
runner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runner)

class ReaderTests(unittest.TestCase):
    def test_partial_line_rotation_and_no_double_count(self):
        with tempfile.TemporaryDirectory() as folder:
            runner.RIM = pathlib.Path(folder)
            logs = runner.RIM / "logs"
            logs.mkdir()
            runner._log_events.clear()
            runner._log_offsets.clear()
            a = logs / "session-a.jsonl"
            a.write_bytes(b'{"ev":"first"}\n{"ev":')
            self.assertEqual(len(runner.read_events()), 1)
            self.assertEqual(len(runner.read_events()), 1)
            with a.open("ab") as f: f.write(b'"second"}\n')
            self.assertEqual(len(runner.read_events()), 2)
            (logs / "session-b.jsonl").write_bytes(b'{"ev":"third"}\n')
            self.assertEqual([e["ev"] for e in runner.read_events()], ["first", "second", "third"])

if __name__ == "__main__": unittest.main()
