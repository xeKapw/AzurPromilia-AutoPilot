"""Egg checkpoint/view contracts; temporary roots and memory runtime, no game or real data."""
from __future__ import annotations

from copy import deepcopy
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

from tests.test_live_trajectory import fixture, publish
from viewer.data import ViewerData

MID = 'sprout_valley'
RUN = 'checkpoint-2b8e'
SERVICE_RUN = 'egg-service-e602'
ROUTE = 'egg-site-one'


class EggObservationContracts(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.enterContext(patch('skibo.desktop.resource_root', return_value=self.root / 'empty-resources'))
        for mid in (MID, 'other'):
            self.write(f'assets/map/{mid}.json', dict(name=mid, world_size=[4096, 4096],
                boundary=[[-2000, -2000], [2000, -2000], [2000, 2000], [-2000, 2000]]))
        self.viewer = ViewerData(self.root, create_baseline=False)

    def write(self, relative, data):
        path = self.root / relative
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps(data, ensure_ascii=False), encoding='utf-8')
        return path

    def report(self, run=RUN, *, family='egg_thief', **extra):
        data = dict(
            map_id=MID, run_id=run, egg_thief_run_id=SERVICE_RUN, status='setup', finalized=False,
            units_per_meter=3.2768, current_route=dict(route_id=ROUTE, name='Egg target'),
            route_source=dict(kind='egg_thief', route_ids=[ROUTE]),
            trajectory=[dict(kind='estimated', source='fused_estimate', x=10., y=20.,
                             run_id=run, map_id=MID, route_id=ROUTE, label='autopilot:1',
                             capture_timestamp=100., uncertainty_world=2., phase='cruise'),
                        dict(kind='estimated', source='fused_estimate', x=11., y=21.,
                             run_id=run, map_id=MID, route_id=ROUTE, label='autopilot:1',
                             capture_timestamp=100.1, uncertainty_world=2., phase='cruise')])
        data.update(extra)
        return self.write(f'checkpoints/{family}/{run}/summary.json', data)

    def live(self):
        runtime, task = fixture(self.root, native=False)
        task._first_out = self.root / 'checkpoints/egg_thief' / RUN
        task._patrol_active_route_id = ROUTE
        task.info['当前航线'] = ROUTE
        task._first_report.update(egg_thief_run_id=SERVICE_RUN, run_id=RUN,
            current_route=dict(route_id=ROUTE, name='Egg target'),
            route_source=dict(kind='egg_thief', route_ids=[ROUTE]))
        task._patrol_live_plan = dict(run_id=RUN, map_id=MID, route_id=ROUTE, name='Egg target',
            waypoints=({'x': 0., 'y': 0.}, {'x': 40., 'y': 20.}), coverage_radius_units=None)
        return runtime, task

    def test_live_snapshot_and_estimated_observations_share_checkpoint_identity_without_file(self):
        runtime, task = self.live()
        publish(task, 1, native=False, stamp=100.)
        publish(task, 2, native=False, stamp=100.1)
        state, delta = runtime.snapshot(), runtime.observation_delta(MID)
        plan = state['patrol']['active_plan']
        self.assertEqual(plan['run_id'], RUN)
        self.assertNotEqual(plan['run_id'], SERVICE_RUN)
        self.assertEqual(plan['route_id'], state['info']['当前航线'])
        self.assertEqual(delta['run_id'], plan['run_id'])
        for point in delta['points']:
            self.assertEqual((point['run_id'], point['map_id'], point['route_id']), (RUN, MID, ROUTE))
            self.assertEqual((point['kind'], point['source']), ('estimated', 'fused_estimate'))
        self.assertEqual(len(delta['points']), 2)
        self.assertFalse(delta['points'][1].get('break_before', False))
        self.assertFalse(task._first_out.exists())

    def test_plan_is_not_fabricated_from_route_name_or_service_run_id(self):
        runtime, task = self.live()
        plan = task._patrol_live_plan
        for replacement in (None, dict(plan, run_id=SERVICE_RUN), dict(plan, route_id='old-route'),
                            dict(plan, map_id='other')):
            with self.subTest(plan=replacement):
                task._patrol_live_plan = replacement
                self.assertIsNone(runtime.snapshot()['patrol'])
        task._patrol_live_plan = plan
        task.info['当前航线'] = 'Egg target'
        self.assertIsNone(runtime.snapshot()['patrol'])

    def test_route_switch_breaks_observations_and_uses_new_plan_not_old_target(self):
        runtime, task = self.live()
        publish(task, 1, native=False, stamp=100.)
        first = runtime.observation_delta(MID)
        old_plan = task._patrol_live_plan
        next_route = 'egg-site-two'
        task._patrol_live_plan = None
        task._patrol_active_route_id = task.info['当前航线'] = next_route
        task._first_report.update(current_target=None, current_route=dict(route_id=next_route))
        task._patrol_live_plan = dict(old_plan, route_id=next_route,
                                      waypoints=({'x': 40., 'y': 20.}, {'x': 60., 'y': 40.}))
        publish(task, 2, native=False, stamp=100.1)
        delta = runtime.observation_delta(MID, stream_id=first['stream_id'], after=1)
        self.assertEqual(delta['points'][0]['route_id'], next_route)
        self.assertIn('route', delta['points'][0]['break_reasons'])
        state = runtime.snapshot()
        self.assertEqual(state['patrol']['active_plan']['route_id'], next_route)
        self.assertIsNone(state['patrol']['current_target'])
        self.assertEqual(old_plan['route_id'], ROUTE)

    def test_finalized_memory_report_ends_plan_but_keeps_original_observations(self):
        runtime, task = self.live()
        publish(task, 1, native=False)
        task._first_report.update(status='failed', finalized=True, finished_at='2026-12-10T12:00:00+00:00')
        self.assertIsNone(runtime.snapshot()['patrol'])
        delta = runtime.observation_delta(MID)
        self.assertEqual(delta['state'], 'finalized')
        self.assertEqual(delta['run_id'], RUN)
        self.assertEqual(delta['points'][0]['source'], 'fused_estimate')

    def test_archive_discovers_egg_run_and_preserves_source_and_identity_gates(self):
        path = self.report()
        payload = json.loads(path.read_text(encoding='utf-8'))
        payload['trajectory'].insert(1, dict(payload['trajectory'][0], run_id=SERVICE_RUN, x=999.))
        path.write_text(json.dumps(payload), encoding='utf-8')
        before = path.read_bytes()
        state = self.viewer.state(MID, RUN)
        self.assertEqual(state['run_id'], RUN)
        self.assertEqual(state['current_route']['route_id'], ROUTE)
        self.assertEqual([p['x'] for p in state['trajectory']], [10., 11.])
        self.assertTrue(state['trajectory'][-1]['break_before'])
        self.assertTrue(all(p['source'] == 'fused_estimate' for p in state['trajectory']))
        self.assertEqual(path.read_bytes(), before)
        with self.assertRaises(ValueError):
            self.viewer.state(MID, SERVICE_RUN)
        with self.assertRaises(ValueError):
            self.viewer.state('other', RUN)

    def test_both_directories_are_sorted_together_and_final_checkpoint_replaces_setup(self):
        normal = self.report('normal-run', family='short_full_patrol')
        egg = self.report()
        os.utime(normal, ns=(1_000_000_000, 1_000_000_000))
        os.utime(egg, ns=(2_000_000_000, 2_000_000_000))
        self.assertEqual(self.viewer.state(MID)['run_id'], RUN)
        self.assertEqual([r['id'] for r in self.viewer.report_index(MID)['runs']], [RUN, 'normal-run'])
        value = json.loads(egg.read_text(encoding='utf-8'))
        value.update(status='failed', finalized=True, finished_at='2026-12-10T12:00:00+00:00')
        temporary = egg.with_suffix('.tmp')
        temporary.write_text(json.dumps(value), encoding='utf-8')
        temporary.replace(egg)
        self.assertEqual(self.viewer.state(MID, RUN)['status'], 'failed')

    def test_egg_reports_do_not_replace_patrol_results_or_add_discovery_sources(self):
        self.report('ordinary', family='short_full_patrol', status='complete', finalized=True,
                    finished_at='2026-12-09T12:00:00+00:00')
        before = deepcopy(self.viewer.last_result(MID))
        self.report(status='failed', finalized=True, finished_at='2026-12-10T12:00:00+00:00')
        self.write(f'checkpoints/egg_thief/{RUN}/eggs.json', dict(map_id=MID, eggs=[{'id': 'unused'}]))
        self.write(f'checkpoints/egg_thief/{RUN}/special_icons/sightings.json',
                   dict(map_id=MID, sightings=[{'id': 'unused'}]))
        self.assertEqual(self.viewer.last_result(MID), before)
        self.assertEqual([p.parent.name for p, _ in self.viewer._reports(MID)[0]], ['ordinary'])
        self.assertEqual(list(self.viewer._discovery_sources(MID, 'eggs')), [])
        self.assertEqual(list(self.viewer._discovery_sources(MID, 'sightings')), [])

    def test_duplicate_checkpoint_id_is_rejected_instead_of_choosing_by_mtime(self):
        self.report()
        self.report(family='short_full_patrol')
        with self.assertRaises(ValueError):
            self.viewer.state(MID, RUN)
        self.assertEqual(self.viewer.report_index(MID)['runs'], [])

    def test_corrupt_and_linked_egg_reports_are_not_used(self):
        bad = self.root / 'checkpoints/egg_thief/bad/summary.json'
        bad.parent.mkdir(parents=True)
        bad.write_text('{', encoding='utf-8')
        ordinary = self.report('ordinary', family='short_full_patrol')
        self.assertEqual([r['id'] for r in self.viewer.report_index(MID)['runs']], ['ordinary'])
        linked = self.root / 'checkpoints/egg_thief/linked'
        linked.mkdir()
        try:
            (linked / 'summary.json').symlink_to(ordinary)
        except OSError:
            return  # Windows deployments may not grant symlink creation; malformed-read case still ran.
        self.assertEqual([r['id'] for r in self.viewer.report_index(MID)['runs']], ['ordinary'])

    def test_egg_archive_visibility_does_not_move_or_rewrite_checkpoint(self):
        path = self.report()
        before = path.read_bytes()
        result = self.viewer.archive_runs(MID, 'archive', [RUN])
        self.assertEqual(result['changed'], 1)
        self.assertEqual(self.viewer.report_index(MID)['runs'], [])
        self.assertEqual(self.viewer.report_index(MID)['archived_runs'][0]['id'], RUN)
        self.assertTrue(self.viewer.state(MID, RUN)['run_archived'])
        self.viewer.archive_runs(MID, 'restore', [RUN])
        self.assertEqual(self.viewer.report_index(MID)['runs'][0]['id'], RUN)
        self.assertEqual(path.read_bytes(), before)

    def test_report_draft_validation_reads_selected_egg_checkpoint(self):
        self.report(planned_routes=[dict(route_id=ROUTE, name='egg-plan',
            waypoints=[dict(x=0., y=0.), dict(x=10., y=20.)])],
            observations=[dict(measurement=dict(context=dict(map_id='other')))])
        with patch.object(self.viewer, '_fresh_route_draft', side_effect=AssertionError('mixed-map draft')):
            with self.assertRaisesRegex(ValueError, '其他地图上下文'):
                self.viewer.route_draft_from_report(MID, RUN, ROUTE)

    def test_tp_only_report_does_not_invent_estimated_flight(self):
        self.report(trajectory=[], observations=[dict(label='teleport_arrival',
            measurement=dict(verified=True, captured_at=100., position=dict(x=20., y=30.)))])
        state = self.viewer.state(MID, RUN)
        self.assertEqual([p['kind'] for p in state['trajectory']], ['verified'])
        self.assertEqual((state['trajectory'][0]['x'], state['trajectory'][0]['y']), (20., 30.))
        self.assertIsNone(state['trajectory_sweep'])


if __name__ == '__main__':
    unittest.main()
