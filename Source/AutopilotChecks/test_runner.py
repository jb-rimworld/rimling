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
