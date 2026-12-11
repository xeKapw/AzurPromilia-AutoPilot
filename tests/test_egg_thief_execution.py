"""偷蛋状态机及真实适配方法的离线回归；所有输入均为 Mock。"""
from __future__ import annotations

from copy import deepcopy
from dataclasses import replace
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from src.tasks.egg_thief import (EggCancelled, EggExecutionError, EggSkipped, Observation,
    PatrolEggAdapter, _receipt, active_egg_from_boxes, credible, run_egg_thief,
    stationary, strict_collect)
from src.map.wasd_navigation import Context, CruiseTestController, Measurement, NavigationError, Point


def target(number=1):
    return dict(target_id=f'target-{number}', site_id=f'site-{number}',
                position=[number * 20., 0.], z=100., label='奇波蛋')


def plan(count=1):
    targets = [target(i + 1) for i in range(count)]
    legs = []
    for item in targets:
        fallback = dict(target_id=item['target_id'], mode='teleport',
                        cruise_z=170., to=[*item['position'], item['z']],
                        **{'from': [0., 0., 100.]})
        legs.append(dict(fallback, mode='continue' if legs else 'teleport',
                         fallback_leg=deepcopy(fallback)))
    return dict(map_id='sprout_valley', cycle_start=time.time() - 60., targets=targets, legs=legs)


class Run:
    def __init__(self, count=1):
        self.plan = plan(count)
        self.run_id = 'mock-run'
        self.cancel_event = threading.Event()
        self.phases, self.results, self.finished = [], [], []
        self.skip_target = None

    def set_phase(self, phase, target_id=None, attempt_id=None, detail=''):
        self.phases.append((phase, target_id, attempt_id))

    def should_skip(self, target_id):
        return target_id == self.skip_target

    def record_result(self, item, status, reason_code, detail='', evidence=None):
        self.results.append((item['target_id'], status, reason_code, evidence))

    def finish(self, status, reason=''):
        self.finished.append((status, reason))

    def snapshot(self):
        return dict(status=self.finished[-1][0] if self.finished else 'running', results=self.results)


class Adapter:
    units = 4.
    interact_key = 'g'

    def __init__(self, run):
        self.run = run
        self.clock = 100.
        self.actions = []
        self.target = run.plan['targets'][0]
        self.collect = True
        self.new_loot = False
        self.anchor = False
        self.interactions = 0
        self.adjustments = 0
        self.failure = None

    def now(self):
        return self.clock

    def wait(self, seconds):
        self.clock += seconds

    def observation(self, loot=(), active='奇波蛋'):
        return Observation(self.clock, self.clock, tuple(self.target['position']), 1.,
                           True, False, 'on_foot', active, loot)

    def gather_ready(self, item):
        self.clock += .1
        return self.observation()

    def interact(self):
        self.interactions += 1
        self.new_loot = self.collect
        return True, dict(key='g', pressed_at=1., released_at=1.8, held_seconds=.8,
                          release_confirmed=True, reason='completed')

    def observe(self):
        return self.observation((('奇波蛋', 1),) if self.new_loot else ())

    def micro_adjust(self, item, attempt):
        self.adjustments += 1
        return True

    def prepare(self, document):
        self.actions.append('prepare')

    def start_leg(self, item, leg):
        self.target = item
        self.actions.append(leg['mode'])
        return leg['mode'] == 'teleport'

    def takeoff(self, *, departure):
        self.actions.append(('takeoff', departure))

    def climb_to(self, z):
        self.actions.append(('climb', z))

    def fly(self, item, leg):
        self.actions.append('fly')
        if self.failure:
            raise self.failure

    def align(self, item):
        self.actions.append('align')

    def dismount(self, item):
        self.actions.append('dismount')

    def calibrate_nest(self, item, evidence):
        self.anchor = True
        self.actions.append('calibrate')
        self.new_loot = False

    def can_continue(self, leg):
        return self.anchor

    def safe_to_teleport(self):
        return True

    def invalidate_anchor(self):
        self.anchor = False

    def release(self):
        self.actions.append('release')

    def close(self):
        self.actions.append('close')


def task():
    return SimpleNamespace(config={'按键_交互': 'g'}, enabled=True,
        executor=SimpleNamespace(paused=False, exit_event=threading.Event()),
        _cleanup=Mock(), _flight=SimpleNamespace(release_all=Mock(return_value=True),
            _cancel=threading.Event(), interruption_reason=None),
        _wasd_context=Context('sprout_valley', 'fixed', 'speed', 'calibration'))


class ExecutionTests(unittest.TestCase):
    def test_complete_pipeline_and_continue_without_tp_compensation(self):
        run = Run(2)
        adapter = Adapter(run)
        result = run_egg_thief(task(), run, adapter=adapter)
        self.assertEqual(result['status'], 'completed')
        self.assertEqual([r[1] for r in run.results], ['success', 'success'])
        self.assertEqual([a for a in adapter.actions if isinstance(a, tuple) and a[0] == 'takeoff'],
                         [('takeoff', True), ('takeoff', False)])
        self.assertLess(adapter.actions.index('align'), adapter.actions.index('dismount'))
        self.assertLess(adapter.actions.index('dismount'), adapter.actions.index('calibrate'))
        self.assertEqual(adapter.actions[-1], 'close')

    def test_no_loot_stops_after_three_interactions_and_two_adjustments(self):
        run = Run()
        adapter = Adapter(run)
        adapter.collect = False
        with self.assertRaisesRegex(EggExecutionError, '收获证据'):
            strict_collect(adapter, target(), run, lambda: None)
        self.assertEqual(adapter.interactions, 3)
        self.assertEqual(adapter.adjustments, 2)

    def test_old_loot_never_counts_as_success(self):
        run = Run()
        adapter = Adapter(run)
        adapter.gather_ready = lambda item: adapter.observation((('奇波蛋', 1),))
        with self.assertRaises(EggExecutionError):
            strict_collect(adapter, target(), run, lambda: None)
        self.assertEqual(adapter.interactions, 3)

    def test_inactive_egg_or_airborne_frame_never_interacts(self):
        for change in ({'active_egg': ''}, {'airborne': True}, {'mount_state': None}, {'error': 99.}):
            with self.subTest(change=change):
                run = Run()
                adapter = Adapter(run)
                adapter.gather_ready = lambda item: replace(adapter.observation(), **change)
                with self.assertRaises(EggExecutionError):
                    strict_collect(adapter, target(), run, lambda: None)
                self.assertEqual(adapter.interactions, 0)

    def test_same_frame_cannot_supply_loot(self):
        run = Run()
        adapter = Adapter(run)
        adapter.gather_ready = lambda item: replace(adapter.observation(), frame_id='same')
        adapter.observe = lambda: replace(adapter.observation((('奇波蛋', 1),)), frame_id='same')
        with self.assertRaises(EggExecutionError):
            strict_collect(adapter, target(), run, lambda: None)

    def test_failed_gather_invalidates_anchor_and_next_uses_tp(self):
        run = Run(2)
        adapter = Adapter(run)
        adapter.collect = False
        run_egg_thief(task(), run, adapter=adapter)
        self.assertEqual([a for a in adapter.actions if a in ('teleport', 'continue')],
                         ['teleport', 'teleport'])
        self.assertEqual([r[1] for r in run.results], ['failed', 'failed'])
        self.assertNotIn('calibrate', adapter.actions)

    def test_unknown_input_never_falls_back_or_starts_next_target(self):
        for failure in (EggExecutionError('input_unknown', fatal=True), NavigationError('未知回执')):
            with self.subTest(failure=failure):
                run = Run(2)
                adapter = Adapter(run)
                adapter.failure = failure
                run_egg_thief(task(), run, adapter=adapter)
                self.assertEqual(adapter.actions.count('teleport'), 1)
                self.assertEqual(len(run.results), 1)
                self.assertEqual(run.finished[-1][0], 'failed')
                self.assertNotIn('dismount', adapter.actions)

    def test_known_alignment_failure_can_use_one_tp_fallback(self):
        run = Run()
        adapter = Adapter(run)
        adapter.align = Mock(side_effect=[EggExecutionError('alignment_unverified'), None])
        run_egg_thief(task(), run, adapter=adapter)
        self.assertEqual(adapter.actions.count('teleport'), 2)
        self.assertEqual(run.results[0][1], 'success')

    def test_cancel_releases_without_failed_target(self):
        run = Run()
        adapter = Adapter(run)
        adapter.fly = lambda *args: run.cancel_event.set()
        run_egg_thief(task(), run, adapter=adapter)
        self.assertEqual(run.finished[-1][0], 'cancelled')
        self.assertEqual(run.results, [])
        self.assertNotIn('dismount', adapter.actions)
        self.assertEqual(adapter.actions[-1], 'close')

    def test_expired_cycle_cannot_start_input(self):
        run = Run()
        run.plan['cycle_start'] = time.time() - 86401.
        adapter = Adapter(run)
        run_egg_thief(task(), run, adapter=adapter)
        self.assertEqual(run.finished[-1][0], 'cancelled')
        self.assertEqual(adapter.actions, ['close'])
        self.assertEqual(run.results, [])

    def test_skip_records_only_skipped_and_next_cannot_continue(self):
        run = Run(2)
        run.skip_target = 'target-1'
        adapter = Adapter(run)
        run_egg_thief(task(), run, adapter=adapter)
        self.assertEqual([r[1] for r in run.results], ['skipped', 'success'])
        self.assertEqual(adapter.actions.count('teleport'), 1)
        self.assertNotIn('continue', adapter.actions)

    def test_factory_failure_still_cleans_and_finishes(self):
        run = Run()
        owner = task()
        with patch('src.tasks.egg_thief.PatrolEggAdapter', side_effect=RuntimeError('factory')):
            run_egg_thief(owner, run)
        owner._cleanup.assert_called_once()
        self.assertEqual(run.finished[-1][0], 'failed')
        self.assertIsNone(owner._egg_thief_check)

    def test_cleanup_error_cannot_report_completion(self):
        run = Run()
        adapter = Adapter(run)
        adapter.close = Mock(side_effect=RuntimeError('release'))
        run_egg_thief(task(), run, adapter=adapter)
        self.assertEqual(run.finished[-1][0], 'failed')
        self.assertIn('cleanup_unconfirmed', run.finished[-1][1])


class AdapterTests(unittest.TestCase):
    def setUp(self):
        self.owner = task()
        self.run = Run()
        self.adapter = PatrolEggAdapter(self.owner, self.run, lambda: None)
        self.adapter.units = 4.

    def test_real_measurement_preserves_sift_source_timestamp_and_uncertainty(self):
        obs = Observation(time.perf_counter(), 81, (20., 0.), 2., True, True, 'mounted_air')
        measurement = self.adapter._measurement(obs)
        self.assertIsInstance(measurement, Measurement)
        self.assertEqual(measurement.source, 'minimap_sift')
        self.assertEqual(measurement.captured_at, obs.stamp)
        self.assertFalse(measurement.verified)
        with self.assertRaises(NavigationError):
            replace(measurement, verified=True)

    def test_real_close_restores_config_even_on_cleanup_error(self):
        original = self.owner.config
        self.owner.config = {'temporary': True}
        self.owner._cleanup.side_effect = RuntimeError('cleanup')
        with self.assertRaises(RuntimeError):
            self.adapter.close()
        self.assertIs(self.owner.config, original)
        self.owner._flight.release_all.assert_called_once()

    def test_unknown_action_and_cancel_gate_cannot_be_reset(self):
        from src.interaction.flight import FlightController
        self.owner._egg_thief_check = lambda: None
        flight = FlightController.__new__(FlightController)
        flight.task = self.owner
        flight.release_all = Mock()
        self.assertFalse(flight.reset_cancel())
        flight.release_all.assert_not_called()
        self.owner._patrol_action_unknown = {'action-1'}
        with self.assertRaises(EggExecutionError) as error:
            self.adapter._input_ready()
        self.assertTrue(error.exception.fatal)

    def test_hold_receipt_missing_release_is_fatal(self):
        with self.assertRaises(EggExecutionError) as error:
            _receipt(dict(release_confirmed=False))
        self.assertTrue(error.exception.fatal)

    def test_real_interact_uses_rebound_key_and_actual_receipt(self):
        from src.interaction.flight import HoldReceipt
        self.adapter.interact_key = 'g'
        self.owner._patrol_world_guard = lambda: True
        self.owner._flight.hold = Mock(return_value=True)
        self.owner._flight.hold_snapshot = lambda: HoldReceipt('g', .8, time.monotonic(),
            time.monotonic() + .8, True, 'completed', .8)
        accepted, receipt = self.adapter.interact()
        self.assertTrue(accepted)
        self.assertEqual(receipt['key'], 'g')
        self.owner._flight.hold.assert_called_once_with('g', .8, screen_guard=self.owner._patrol_world_guard)

    def test_active_egg_requires_actual_keycap_row(self):
        rows = [dict(name='G', x=20, y=20, height=20, confidence=.99),
                dict(name='奇波蛋', x=100, y=20, height=20, confidence=.99),
                dict(name='另一颗蛋', x=100, y=75, height=20, confidence=.99)]
        self.assertEqual(active_egg_from_boxes(rows, 'g'), '奇波蛋')
        self.assertEqual(active_egg_from_boxes(rows, 'f'), '')
        self.assertEqual(active_egg_from_boxes(rows[1:], 'g'), '')
        self.assertEqual(active_egg_from_boxes(['G', '奇波蛋'], 'g'), '')

    def test_stale_or_large_sigma_cannot_allow_drop(self):
        now = time.perf_counter()
        obs = Observation(now, 1, (20., 0.), 2., True, True, 'mounted_air')
        self.assertTrue(credible(obs, now, 4., target=target()))
        self.assertFalse(credible(replace(obs, stamp=now - 2), now, 4., target=target()))
        self.assertFalse(credible(replace(obs, error=9.), now, 4., target=target()))
        self.assertFalse(credible(replace(obs, position=(float('nan'), 0.)), now, 4.))
        self.assertFalse(credible(replace(obs, position=(0.,)), now, 4.))
        self.assertFalse(stationary([obs, obs, obs], 4.))

    def test_alignment_uses_fresh_directed_bounded_pulse(self):
        from src.interaction.flight import CardinalPulse
        self.adapter.controller = CruiseTestController(units=4., boundary=[[-100,-100],[100,-100],[100,100],[-100,100]])
        self.adapter.controller.heading = 0.
        obs = Observation(time.perf_counter(), 1, (8., 0.), 1., True, True, 'mounted_air')
        self.adapter._settle = Mock(side_effect=[None, replace(obs, position=(20., 0.))])
        self.adapter.observe = Mock(return_value=obs)
        self.adapter.wait = Mock()
        self.owner._patrol_world_guard = lambda: True
        self.owner._flight.cardinal_pulse = Mock(side_effect=lambda *args, **kwargs:
            CardinalPulse(.05, time.monotonic()+.05, .08, time.monotonic(), None, 'within_tolerance', True))
        self.adapter.align(target())
        args, kwargs = self.owner._flight.cardinal_pulse.call_args
        self.assertEqual(args[0], 'W')
        self.assertLessEqual(args[1], .16)
        self.assertEqual(kwargs['max_wall_seconds'], .25)

    def test_climb_drift_outside_planned_corridor_cannot_start_flight(self):
        self.owner._first_report = {}
        adapter = PatrolEggAdapter(self.owner, self.run, lambda: None)
        adapter.units = 4.
        adapter.route = [dict(point_id='departure', x=0., y=0.), dict(point_id='target-1', x=20., y=0.)]
        adapter.localizer = Mock()
        adapter.prior = (0., 0.)
        adapter.wait = Mock()
        adapter.observe = Mock(return_value=Observation(time.perf_counter(), 1,
            (24., 0.), 1., True, True, 'mounted_air'))
        adapter._publish_plan = Mock()
        self.owner._patrol_follow_route = Mock()
        leg = dict(self.run.plan['legs'][0], coverage=dict(corridor_m=6.), **{'from': [0., 0., 100.]})
        with self.assertRaises(EggExecutionError) as error:
            adapter._departure_fix(leg)
        self.assertEqual(error.exception.code, 'departure_unverified')
        self.assertEqual(adapter.observe.call_count, 4)
        self.assertEqual(self.owner._first_report['egg_departure_rejected']['error'], 1.)
        self.assertEqual(self.owner._first_report['egg_departure_rejected']['position'], [24., 0.])
        self.assertEqual(self.owner._first_report['egg_departure_rejected']['frame_id'], 1)
        self.owner._patrol_follow_route.assert_not_called()

    def test_nest_anchor_checks_entire_catalog_not_only_selection(self):
        self.adapter.height = SimpleNamespace(est_z=170., end_vertical=Mock(), _record=Mock())
        obs = Observation(time.perf_counter(), 1, (20., 0.), 1., True, False, 'on_foot')
        self.adapter.gather_ready = Mock(return_value=obs)
        self.adapter.catalog = dict(eggs=[target(), dict(target(2), position=[21., 0.])])
        self.adapter.calibrate_nest(target(), dict(items=[dict(item='奇波蛋', count=1)]))
        self.assertIsNone(self.adapter.anchor)
        self.assertIsNone(self.adapter.height.est_z)
        self.adapter.catalog = dict(eggs=[target()])
        self.adapter.calibrate_nest(target(), dict(items=[dict(item='奇波蛋', count=1)]))
        self.assertEqual(self.adapter.height.est_z, 100.)
        self.assertEqual(self.adapter.anchor['site_id'], 'site-1')

    def test_initial_reset_failure_finalizes_one_shot(self):
        from src.tasks.onetime.special_kibo_scan_task import SpecialKiboScanTask
        owner = self.owner
        owner._egg_thief_once = self.run
        owner.info = {}
        owner._clear_patrol_live_plan = Mock()
        owner._apply_game_locale = Mock()
        owner._reset_run = Mock(side_effect=NavigationError('reset failed'))
        owner.log_info = Mock()
        SpecialKiboScanTask.run(owner)
        self.assertIsNone(owner._egg_thief_once)
        self.assertEqual(self.run.finished[-1][0], 'failed')
        self.assertIn('reset failed', self.run.finished[-1][1])
        owner._cleanup.assert_called_once()


if __name__ == '__main__':
    unittest.main()
