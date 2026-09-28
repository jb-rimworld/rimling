import base64
import importlib.util
import json
import pathlib
import re
import tempfile
import unittest

source = pathlib.Path(__file__).parent / 'harness' / 'trace_io.py'
spec = importlib.util.spec_from_file_location('trace_decoder_checks', source)
trace = importlib.util.module_from_spec(spec)
spec.loader.exec_module(trace)

class TraceTests(unittest.TestCase):
    def test_all_registered_production_events_have_privacy_schema(self):
        root = pathlib.Path(__file__).parent.parent / 'Rimling'
        privacy = (root / 'Core' / 'TracePrivacy.cs').read_text()
        allowed = set(re.search(r'Events = Words\("([^"]+)"', privacy).group(1).split())
        observed = {name for file in root.rglob('*.cs') for name in re.findall(r'SessionLog.Write\("([^"]+)"', file.read_text())}
        self.assertFalse(observed - allowed, f'Unregistered trace events: {observed - allowed}')

    def test_private_events_and_nested_fields_do_not_escape(self):
        decoder = trace.TraceDecoder()
        self.assertEqual(decoder.feed({'ev': 'cli_thinking', 'text': 'HIDDEN'}), [])
        out = decoder.feed({'ev': 'model_input', 'messages': [{'type': 'thinking', 'text': 'HIDDEN'}, {'role': 'analysis', 'content': 'HIDDEN'}, {'role': 'assistant', 'content': 'Visible'}], 'reasoning_content': 'HIDDEN', 'data': {'encrypted_content': 'HIDDEN'}})
        self.assertNotIn('HIDDEN', json.dumps(out))
        self.assertIn('Visible', json.dumps(out))

    def test_parts_reassemble_across_utf8_boundaries(self):
        record = {'ev': 'tool', 'text': '漢字' * 1000}
        wire = json.dumps(record, ensure_ascii=False).encode()
        chunks = [wire[i:i + 101] for i in range(0, len(wire), 101)]
        decoder = trace.TraceDecoder(); results = []
        for i in reversed(range(len(chunks))):
            results += decoder.feed({'ev': 'trace_part', 'recordId': 'one', 'part': i, 'parts': len(chunks), 'contentB64': base64.b64encode(chunks[i]).decode()})
        self.assertEqual(results, [record])
        self.assertIsNone(decoder.incomplete())

    def test_missing_or_conflicting_parts_are_explicit(self):
        decoder = trace.TraceDecoder()
        part = {'ev': 'trace_part', 'recordId': 'one', 'part': 0, 'parts': 2, 'contentB64': base64.b64encode(b'{').decode()}
        self.assertEqual(decoder.feed(part), [])
        self.assertEqual(decoder.incomplete()['droppedEvents'], 1)
        with self.assertRaises(ValueError): decoder.feed(dict(part, contentB64=base64.b64encode(b'[').decode()))

class LossTests(unittest.TestCase):
    def test_undecodable_lines_are_gaps_owned_by_the_last_known_run(self):
        decoder = trace.TraceDecoder()
        for raw in (b'{"ev":', b'[1]', b'\xff', b'{"ev":"trace_part","recordId":"x","part":5,"parts":2,"contentB64":""}'):
            events, bad = trace.decode_line(decoder, raw, 'run-7', 'session/events-000001.jsonl')
            self.assertEqual(events, [])
            self.assertTrue(bad['synthetic'] and bad['ev'] == 'trace_gap' and bad['runId'] == 'run-7' and bad['file'] == 'session/events-000001.jsonl')
        events, bad = trace.decode_line(decoder, b'{"ev":"mark","text":"ok"}')
        self.assertEqual((events, bad), ([{'ev': 'mark', 'text': 'ok'}], None))

    def test_seq_audit_reports_only_unexplained_interior_holes(self):
        audit = trace.SeqAudit()
        event = lambda sid, seq, run='': {'ev': 'tool', 'sessionId': sid, 'seq': seq, 'runId': run}
        for seq in (1, 2, 3, 6, 7): audit.add(event('a', seq, 'run-1'))
        for seq in (10, 12): audit.add(event('no-start', seq))           # start of the session unknown
        for seq in (1, 2, 5): audit.add(event('explained', seq))
        audit.add({'ev': 'trace_gap', 'sessionId': 'explained', 'droppedEvents': 2})
        audit.add({'ev': 'tool'}); audit.add({'ev': 'tool', 'sessionId': 'a', 'seq': True})   # legacy lines / junk are ignored
        gaps = audit.gaps()
        self.assertEqual([(g['sessionId'], g['droppedEvents'], g['runId']) for g in gaps], [('a', 2, 'run-1')])
        self.assertEqual(audit.gaps(), [])
        audit.add(event('a', 9, 'run-1'))
        self.assertEqual([g['droppedEvents'] for g in audit.gaps()], [1])

if __name__ == '__main__': unittest.main()
