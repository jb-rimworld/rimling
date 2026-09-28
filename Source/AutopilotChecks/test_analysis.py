"""Offline regression tests for the actual archived-run evaluator; no game/tool calls."""
import importlib.util
import json
import pathlib
import tempfile
import unittest

source = pathlib.Path(__file__).parent / 'harness' / 'analyze.py'
spec = importlib.util.spec_from_file_location('analysis', source)
analysis = importlib.util.module_from_spec(spec)
spec.loader.exec_module(analysis)

def event(second, ev, **kw):
    return dict(t=f'2026-09-27T20:00:{second:02d}.000', ev=ev, **kw)
def pawn(pid, dead=False, weapon=-1, ready=False, **kw):
    return dict(id=pid, dead=dead, weaponId=weapon, weaponReady=ready, violent=True, health=0 if dead else 1, **kw)

class LoadTests(unittest.TestCase):
    def line(self, seq, ev='tool', **kw): return json.dumps(dict(t=f'2026-09-27T20:00:{seq:02d}.000', ev=ev, sessionId='s' * 32, seq=seq, runId='run-1', **kw)) + '\n'
    def test_undecodable_lines_and_seq_holes_make_the_trace_incomplete_instead_of_raising(self):
        with tempfile.TemporaryDirectory() as folder:
            segments = pathlib.Path(folder) / 'lineage' / 'sessions' / ('s' * 32); segments.mkdir(parents=True)
            (segments / 'events-000001.jsonl').write_bytes((self.line(1) + self.line(2)).encode() + b'{"ev":"cut\n\xff\n')
            (segments / 'events-000002.jsonl').write_text(self.line(5))
            events = analysis.load_jsonl(pathlib.Path(folder))
            gaps = [e for e in events if e['ev'] == 'trace_gap']
            self.assertEqual(sorted(g['reason'].split(' (')[0] for g in gaps), ['malformed trace line', 'malformed trace line', 'seq numbers missing in the session'])
            self.assertEqual({g['runId'] for g in gaps}, {'run-1'})
            self.assertFalse(analysis.analyze(events, {})['traceComplete'])

    def test_a_filtered_archive_is_not_checked_for_seq_holes(self):
        with tempfile.TemporaryDirectory() as folder:
            archive = pathlib.Path(folder) / 'events.jsonl'
            archive.write_text(self.line(1) + self.line(5))
            self.assertEqual([e for e in analysis.load_jsonl(archive) if e['ev'] == 'trace_gap'], [])
            archive.write_bytes(archive.read_bytes() + b'garbage')
            self.assertEqual(len([e for e in analysis.load_jsonl(archive) if e['ev'] == 'trace_gap']), 1)

class AnalysisTests(unittest.TestCase):
    def test_original_survivors_and_real_equipping(self):
        events = [event(0, 'mark', text='RUN unique START'),
                  event(0, 'state_sample', pawns=[pawn(1), pawn(2), pawn(3)], snapshot={'blueprints': 0}),
                  event(1, 'tool', tool='order_pawn', caller='Mcp', turnCaller='Autopilot', mutation=True, changed=True, ok=True, args='{"action":"equip","pawn":1}'),
                  event(4, 'state_sample', pawns=[pawn(1, weapon=100, ready=True), pawn(2), pawn(3)], snapshot={'blueprints': 15}),
                  event(9, 'state_sample', pawns=[pawn(1, weapon=100, ready=True), pawn(2, dead=True), pawn(3, dead=True), pawn(99)], snapshot={'blueprints': 20}),
                  event(10, 'mark', text='RUN unique END')]
        result = analysis.analyze(events, {'originalPawnIds': [1, 2, 3]})
        self.assertEqual(result['originalSurvivors'], 1)
        self.assertEqual(result['originalDeaths'], 2)
        self.assertEqual(result['newColonists'], [99])
        self.assertEqual(result['equippedSecByPawn']['1'], 4)
        self.assertIsNone(result['equippedSecByPawn']['2'])
        self.assertIsNone(result['allOriginalFightersReadySec'])
        self.assertEqual(result['endSnapshot']['blueprints'], 20)
    def test_internal_queries_noops_policy_list_and_metadata(self):
        base = dict(caller='Mcp', turnCaller='Autopilot', ok=True)
        events = [event(0, 'mark', text='RUN unique START'),
            event(1, 'tool', tool='get_environment', internal=True, mutation=False, **base),
            event(2, 'tool', tool='get_combat_state', mutation=False, **base),
            event(3, 'tool', tool='draft_all', mutation=True, changed=False, **base),
            event(4, 'tool', tool='set_policy', mutation=False, args='{"kind":"food"}', **base),
            event(5, 'tool', tool='apply_actions', mutation=True, changed=True, **base),
            event(6, 'tool', tool='notebook', mutation=False, args='{"action":"write"}', **base),
            event(7, 'tool', tool='fire_raid', caller='Mcp', ok=True, mutation=True, changed=True)]
        result = analysis.analyze(events, {})
        self.assertEqual(result['toolCalls'], 4)
        self.assertEqual(result['readShare'], .5)
        self.assertEqual(result['changesOk'], 0)
        self.assertEqual(result['noops'], 1)
        self.assertEqual(result['memoryWrites'], 1)
        self.assertIsNone(result['originalDeaths'])
    def test_cleanup_must_follow_recovery_and_raid_clock_is_actual_tool(self):
        base = dict(caller='Autopilot', ok=True, mutation=True, changed=True)
        events = [event(0, 'mark', text='RUN unique START'),
            event(1, 'tool', tool='undraft_all', **base),
            event(2, 'mark', text='RUN unique RAID_REQUEST'),
            event(3, 'tool', tool='fire_raid', caller='Mcp', ok=True),
            event(4, 'tool', tool='attack', **base),
            event(7, 'incident', phase='recovery')]
        result = analysis.analyze(events, {})
        self.assertEqual(result['raidReactionSec'], 1)
        self.assertFalse(result['cleanupAfterRecovery'])
        events.append(event(8, 'tool', tool='undraft_all', **base))
        self.assertTrue(analysis.analyze(events, {})['cleanupAfterRecovery'])
    def test_missing_original_is_unknown_not_dead(self):
        result = analysis.analyze([event(1, 'state_sample', pawns=[pawn(1)], snapshot={})], {'originalPawnIds': [1, 2]})
        self.assertIsNone(result['originalSurvivors'])
        self.assertIsNone(result['originalDeaths'])
    def test_prestart_equipment_and_postend_death_do_not_distort_run(self):
        events = [event(0, 'test_reset', snapshot={'pawnStates': [pawn(1, weapon=100, ready=True)]}),
                  event(2, 'mark', text='RUN unique START'),
                  event(4, 'state_sample', pawns=[pawn(1, weapon=100, ready=True)], snapshot={}),
                  event(5, 'mark', text='RUN unique END'),
                  event(9, 'state_sample', pawns=[pawn(1, dead=True)], snapshot={})]
        result = analysis.analyze(events, {'originalPawnIds': [1]})
        self.assertEqual(result['equippedSecByPawn']['1'], 0)
        self.assertEqual(result['allOriginalFightersReadySec'], 0)
        self.assertEqual(result['originalSurvivors'], 1)

    def test_coverage_has_original_eighteen_categories(self):
        result = analysis.analyze([], {})
        self.assertEqual(len(result['coverageDetail']), 18)
        self.assertIsNone(result['coverageDetail']['suitable_crop'])
        self.assertNotIn('cleanup_after_fight', result['coverageDetail'])

    def test_animals_never_become_new_colonists(self):
        events = [event(0, 'state_sample', pawns=[pawn(1), pawn(2, kind='animal')], snapshot={}),
                  event(1, 'state_sample', pawns=[pawn(1), pawn(2, kind='animal'), pawn(3, kind='animal'), pawn(4, kind='colonist')], snapshot={})]
        result = analysis.analyze(events, {'originalPawnIds': [1, 2]})
        self.assertEqual(result['originalPawnIds'], [1])
        self.assertEqual(result['newColonists'], [4])

    def test_missing_outcome_never_passes(self):
        result = analysis.analyze([], {'status': 'complete', 'gameHoursAdvanced': 18, 'raid': {'ok': True}})
        self.assertEqual(result['verdict'], 'unknown')
        self.assertTrue(any('missing outcome' in r for r in result['verdictReasons']))

    def test_trace_gap_invalidates_even_complete_survival(self):
        events = [event(0, 'state_sample', pawns=[pawn(1, downed=False, drafted=False, bleeding=0)], snapshot={'hostiles': 0}), event(1, 'trace_gap', droppedEvents=1)]
        result = analysis.analyze(events, {'status': 'complete', 'gameHoursAdvanced': 18, 'raid': {'ok': True}})
        self.assertEqual(result['verdict'], 'invalid')

    def test_comparison_requires_identical_fixture_and_raid(self):
        baseline = {k: 'same' for k in ('saveHash', 'gameBuild', 'modFingerprint', 'gameplaySettingsFingerprint', 'initialFixtureHash', 'raidSeed', 'raidCompositionHash', 'fixtureContentFingerprint')}
        baseline['fixtureContentStatus'] = 'complete'
        self.assertEqual(analysis.fixture_issues(baseline, baseline), [])
        other = dict(baseline, initialFixtureHash='different_wealth', raidCompositionHash='different_guns')
        self.assertIn('fixture mismatch: initialFixtureHash', analysis.fixture_issues(other, baseline))
        self.assertIn('fixture mismatch: raid composition/points', analysis.fixture_issues(other, baseline))
        self.assertTrue(analysis.fixture_issues({}))
        absent = dict(baseline, fixtureContentFingerprint=None, fixtureContentStatus='unknown')
        self.assertTrue(any('missing fixture' in i for i in analysis.fixture_issues(absent, absent)))
        no_raid = {k: v for k, v in baseline.items() if k != 'raidCompositionHash'}
        self.assertTrue(analysis.fixture_issues(no_raid, no_raid))
        self.assertEqual(analysis.fixture_issues(no_raid, no_raid, require_raid=False), [])

    def test_requested_model_must_match_all_observed_models(self):
        rec = dict(status='complete', gameHoursAdvanced=18, raid={'ok': True}, requestedSettings={'cliKind': 'Codex', 'cliCodexModel': 'expected'})
        events = [event(0, 'state_sample', pawns=[pawn(1, downed=False, drafted=False, bleeding=0)], snapshot={'hostiles': 0}),
                  event(1, 'cli_turn', model='other')]
        self.assertEqual(analysis.analyze(events, rec)['verdict'], 'invalid')

    def test_native_order_without_end_is_unknown_not_failure(self):
        events = [event(0, 'pawn_order', data={'order_id': 1, 'status': 'accepted'}),
                  event(1, 'pawn_order', data={'order_id': 2, 'status': 'accepted'}),
                  event(2, 'pawn_order_end', data={'order_id': 1, 'status': 'completed'})]
        r = analysis.analyze(events, {})
        self.assertEqual(r['nativeOrdersWithoutEnd'], 1)
        self.assertEqual(r['nativeOrderOutcomes'], {'completed': 1})

if __name__ == '__main__': unittest.main()
