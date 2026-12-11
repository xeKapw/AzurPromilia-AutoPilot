"""跳过与输入回执竞态回归；真实 adapter/FlightController，纯内存键盘和时钟。"""
from __future__ import annotations

from dataclasses import replace
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from src.interaction import flight
from src.interaction.flight import CardinalPulse, HoldReceipt
from src.map.wasd_navigation import CruiseTestController
from src.tasks.egg_thief import Observation, PatrolEggAdapter, run_egg_thief
from src.tasks.onetime.special_kibo_scan_task import SpecialKiboScanTask
from tests.test_egg_thief_execution import Adapter, Run, task


class Clock:
    def __init__(self):
        self.now = 100.
        self.wall = 1796850000.

    def sleep(self, seconds):
        advance = max(seconds, 1e-9)
        self.now += advance
        self.wall += advance


class EggThiefSkipTests(unittest.TestCase):
    def setUp(self):
        self.clock = Clock()
        self.enterContext(patch.object(flight.time, 'monotonic', side_effect=lambda: self.clock.now))
        self.enterContext(patch.object(flight.time, 'perf_counter', side_effect=lambda: self.clock.now))
        self.enterContext(patch.object(flight.time, 'time', side_effect=lambda: self.clock.wall))
        self.enterContext(patch.object(flight.time, 'sleep', side_effect=self.clock.sleep))
        self.enterContext(patch('subprocess.Popen', side_effect=AssertionError('No real process')))
        self.enterContext(patch('threading.Thread.start', side_effect=AssertionError('No worker thread')))
        self.owner = task()
        self.owner.sleep = self.clock.sleep
        self.owner.loop = self.loop
        self.owner._wasd_session = 'skip-test'
        self.owner._patrol_run_pulses = 0
        self.events = []
        self.release_failures = 0
        self.request_kind = None
        self.requested_while_held = False
        self.run = Run(2)
        self.pipeline = Adapter(self.run)
        self.pipeline.now = lambda: self.clock.now
        self.pipeline.wait = self.clock.sleep
        self.pipeline.observation = self.observation
        self.pipeline.gather_ready = self.gather_ready
        self.io = SimpleNamespace(send_key_down=Mock(side_effect=self.key_down),
                                  send_key_up=Mock(side_effect=self.key_up))
        self.owner.executor.interaction = self.io
        self.enterContext(patch.object(flight, 'game_input_allowed', side_effect=lambda owner: (
            owner.enabled and not owner.executor.paused and not owner.executor.exit_event.is_set())))
        self.flight = self.owner._flight = flight.FlightController(self.owner)
        self.flight._watcher = Mock()  # 使用真实 hold/guard/回执，禁止后台看门狗线程。
        self.addCleanup(self.flight.close)
        self.actual = PatrolEggAdapter(self.owner, self.run, lambda **kw: self.owner._egg_thief_check(**kw))
        self.actual.units = 4.
        self.actual.interact_key = 'g'
        self.actual.height = SimpleNamespace(est_z=170.)
        self.actual.controller = CruiseTestController(units=4.,
            boundary=[[-100., -100.], [100., -100.], [100., 100.], [-100., 100.]])
        self.actual.controller.heading = 0.
        self.actual.route = [dict(x=0., y=0.), dict(x=20., y=0.)]
        self.actual.camera_settings = {}
        self.owner._patrol_world_guard = SpecialKiboScanTask._patrol_world_guard.__get__(self.owner)
        self.frame = self.enterContext(patch.object(SpecialKiboScanTask, '_patrol_world_guard_frame',
                                                    autospec=True, side_effect=self.world_frame))
        self.pipeline.interact = self.actual.interact
        original_record = self.run.record_result

        def record(item, status, reason_code, detail='', evidence=None):
            self.assertFalse(self.flight._held_keys, '结果提交必须晚于松键确认')
            self.assertFalse(getattr(self.owner, '_egg_thief_input_guard', False))
            self.events.append(('result', item['target_id'], status))
            return original_record(item, status, reason_code, detail, evidence)

        self.run.record_result = record

    def loop(self, *, time_out, yield_frame, raise_if_time_out):
        self.assertFalse(yield_frame)
        self.assertFalse(raise_if_time_out)
        deadline = self.clock.now + time_out
        for _ in range(1000):
            if self.clock.now >= deadline:
                return
            yield None
        self.fail('虚拟持键未按截止结束')

    def observation(self, loot=(), active='奇波蛋'):
        return Observation(self.clock.now, self.clock.now, tuple(self.pipeline.target['position']),
                           1., True, False, 'on_foot', active, loot)

    def gather_ready(self, item):
        self.clock.sleep(.1)
        return self.observation()

    def key_down(self, key, **kwargs):
        self.assertEqual(kwargs, {'activate': False})
        self.events.append(('down', key, self.clock.now))
        return True

    def key_up(self, key):
        self.events.append(('up', key, self.clock.now))
        if self.release_failures:
            self.release_failures -= 1
            return False
        self.pipeline.new_loot = True
        return True

    def world_frame(self, owner):
        self.assertIs(owner, self.owner)
        self.assertTrue(owner._egg_thief_input_guard)
        if (self.request_kind and not self.requested_while_held and self.flight._held_keys
                and self.pipeline.target['target_id'] == 'target-1'):
            self.requested_while_held = True
            self.run.skip_target = 'target-1'
            if self.request_kind == 'stop':
                self.run.cancel_event.set()
            elif self.request_kind == 'executor_exit':
                self.owner.executor.exit_event.set()
            elif self.request_kind == 'cycle':
                self.clock.wall = self.run.plan['cycle_start'] + 86400.
        owner._egg_thief_check()
        return True

    def execute(self):
        return run_egg_thief(self.owner, self.run, adapter=self.pipeline)

    def assert_hard_stop(self, code='input_unknown'):
        result = self.execute()
        self.assertEqual(result['status'], 'failed', self.run.finished)
        self.assertEqual([(r[0], r[1], r[2]) for r in self.run.results],
                         [('target-1', 'failed', code)])
        self.assertEqual([a for a in self.pipeline.actions if a in ('teleport', 'continue')], ['teleport'])
        self.assertEqual(self.pipeline.actions[-1], 'close')
        self.assertFalse(getattr(self.owner, '_egg_thief_input_guard', False))
        return result

    def request_skip(self):
        self.run.skip_target = 'target-1'

    def test_skip_during_real_hold_waits_for_receipt_without_latching_cancel(self):
        self.request_kind = 'skip'
        result = self.execute()
        self.assertTrue(self.requested_while_held)
        self.assertEqual(result['status'], 'completed', self.run.finished)
        self.assertEqual([(r[0], r[1]) for r in self.run.results],
                         [('target-1', 'skipped'), ('target-2', 'success')])
        self.assertFalse(self.flight._cancel.is_set())
        self.assertIsNone(self.flight.interruption_reason)
        self.assertFalse(self.flight._held_keys)
        self.assertFalse(self.owner._egg_thief_input_guard)
        self.flight._watcher.start.assert_not_called()
        first_up = next(i for i, event in enumerate(self.events) if event[0] == 'up')
        first_result = next(i for i, event in enumerate(self.events) if event[0] == 'result')
        self.assertLess(first_up, first_result)
        downs = [event for event in self.events if event[0] == 'down']
        ups = [event for event in self.events if event[0] == 'up']
        self.assertEqual(len(downs), 2)
        self.assertEqual(len(ups), 2)
        self.assertAlmostEqual(ups[0][2] - downs[0][2], .8)
        self.assertTrue(self.flight.hold_snapshot().release_confirmed)

    def assert_guard_cancellation(self, kind):
        self.request_kind = kind
        result = self.execute()
        self.assertTrue(self.requested_while_held)
        self.assertEqual(result['status'], 'cancelled', self.run.finished)
        self.assertEqual(self.run.results, [])
        self.assertEqual([a for a in self.pipeline.actions if a in ('teleport', 'continue')], ['teleport'])
        self.io.send_key_down.assert_called_once_with('g', activate=False)
        self.io.send_key_up.assert_called_once_with('g')
        self.assertTrue(self.flight._cancel.is_set())
        self.assertFalse(self.flight._held_keys)
        self.assertFalse(self.owner._egg_thief_input_guard)
        self.assertIn('EggCancelled', self.flight.interruption_reason)
        self.assertEqual(self.pipeline.actions[-1], 'close')

    def test_stop_is_not_deferred_by_skip_input_guard(self):
        self.assert_guard_cancellation('stop')
        self.assertTrue(self.run.cancel_event.is_set())

    def test_executor_exit_is_not_deferred_by_skip_input_guard(self):
        self.assert_guard_cancellation('executor_exit')
        self.assertTrue(self.owner.executor.exit_event.is_set())

    def test_cycle_expiry_is_not_deferred_by_skip_input_guard(self):
        self.assert_guard_cancellation('cycle')
        self.assertFalse(self.run.cancel_event.is_set())
        self.assertIn('日周期', self.run.finished[-1][1])

    def test_failed_real_key_release_plus_skip_stops_before_next_target(self):
        self.request_kind = 'skip'
        self.release_failures = 1
        self.assert_hard_stop()
        self.assertTrue(self.requested_while_held)
        self.io.send_key_down.assert_called_once()
        self.assertGreaterEqual(self.io.send_key_up.call_count, 2)
        self.assertTrue(self.flight._cancel.is_set())
        self.assertFalse(self.flight._held_keys)

    def test_false_interact_return_plus_skip_is_fatal(self):
        def hold(*args, **kwargs):
            self.request_skip()
            return False
        with patch.object(self.flight, 'hold', side_effect=hold) as held:
            self.assert_hard_stop()
        held.assert_called_once()

    def test_unconfirmed_interact_receipt_plus_skip_is_fatal(self):
        def hold(*args, **kwargs):
            self.request_skip()
            return True
        receipt = HoldReceipt('g', .8, self.clock.now, self.clock.now + .8, False, 'completed', .8)
        with patch.object(self.flight, 'hold', side_effect=hold) as held, \
                patch.object(self.flight, 'hold_snapshot', return_value=receipt):
            self.assert_hard_stop()
        held.assert_called_once()

    def test_false_dismount_return_plus_skip_is_fatal(self):
        self.pipeline.dismount = self.actual.dismount
        self.actual._settle = Mock(side_effect=lambda item: self.observation())
        def dismount(**kwargs):
            self.request_skip()
            return False
        with patch.object(self.flight, 'dismount', side_effect=dismount) as dismounted:
            self.assert_hard_stop()
        dismounted.assert_called_once()
        self.io.send_key_down.assert_not_called()

    def test_unconfirmed_dismount_receipt_plus_skip_is_fatal(self):
        self.pipeline.dismount = self.actual.dismount
        self.actual._settle = Mock(side_effect=lambda item: self.observation())
        def dismount(**kwargs):
            self.request_skip()
            return True
        receipt = HoldReceipt('t', .1, self.clock.now, self.clock.now + .1, False, 'completed', .1)
        with patch.object(self.flight, 'dismount', side_effect=dismount) as dismounted, \
                patch.object(self.flight, 'hold_snapshot', return_value=receipt):
            self.assert_hard_stop()
        dismounted.assert_called_once()

    def test_unconfirmed_small_step_receipt_plus_skip_is_fatal(self):
        def pulse(*args, **kwargs):
            self.request_skip()
            return CardinalPulse(.05, self.clock.now + .05, .05, self.clock.now,
                                 None, 'within_tolerance', False)
        self.pipeline.align = lambda item: self.actual._small_step(item,
            replace(self.observation(), position=(8., 0.), airborne=True, mount_state='mounted_air'))
        with patch.object(self.flight, 'cardinal_pulse', side_effect=pulse) as pulsed:
            self.assert_hard_stop()
        pulsed.assert_called_once()
        self.io.send_key_down.assert_not_called()

    def configure_real_fly(self, follow):
        self.pipeline.fly = self.actual.fly
        self.actual.observe = lambda: replace(self.observation(), airborne=True, mount_state='mounted_air')
        self.owner._patrol_follow_route = Mock(side_effect=follow)

    def test_incomplete_flight_plus_skip_cannot_become_skipped(self):
        def follow(*args, **kwargs):
            self.request_skip()
            return {'status': 'input_unknown'}
        self.configure_real_fly(follow)
        self.assert_hard_stop('flight_incomplete')
        self.owner._patrol_follow_route.assert_called_once()
        self.assertNotIn('dismount', self.pipeline.actions)

    def test_complete_flight_with_unknown_ledger_plus_skip_still_stops(self):
        def follow(*args, **kwargs):
            self.request_skip()
            self.owner._patrol_action_unknown = {'unconfirmed-action'}
            return {'status': 'complete'}
        self.configure_real_fly(follow)
        self.assert_hard_stop()
        self.owner._patrol_follow_route.assert_called_once()
        self.assertEqual(self.owner._patrol_action_unknown, {'unconfirmed-action'})

    def test_complete_flight_with_cancelled_controller_plus_skip_still_stops(self):
        def follow(*args, **kwargs):
            self.request_skip()
            self.flight._cancel.set()
            return {'status': 'complete'}
        self.configure_real_fly(follow)
        self.assert_hard_stop()
        self.owner._patrol_follow_route.assert_called_once()
        self.assertTrue(self.flight._cancel.is_set())

    def test_guard_finally_restores_previous_flag_on_return_or_exception(self):
        self.owner._egg_thief_check = lambda: None
        for previous in (False, True):
            for fail in (False, True):
                with self.subTest(previous=previous, fail=fail):
                    self.owner._egg_thief_input_guard = previous
                    def frame(owner):
                        self.assertTrue(owner._egg_thief_input_guard)
                        if fail:
                            raise RuntimeError('frame failed')
                        return True
                    self.frame.side_effect = frame
                    if fail:
                        with self.assertRaisesRegex(RuntimeError, 'frame failed'):
                            self.owner._patrol_world_guard()
                    else:
                        self.assertTrue(self.owner._patrol_world_guard())
                    self.assertIs(self.owner._egg_thief_input_guard, previous)

    def test_nested_world_guard_preserves_outer_flag(self):
        self.owner._egg_thief_check = lambda: None
        self.owner._egg_thief_input_guard = False
        calls = []
        def frame(owner):
            calls.append(owner._egg_thief_input_guard)
            if len(calls) == 1:
                self.assertTrue(owner._patrol_world_guard())
                self.assertTrue(owner._egg_thief_input_guard)
            return True
        self.frame.side_effect = frame
        self.assertTrue(self.owner._patrol_world_guard())
        self.assertEqual(calls, [True, True])
        self.assertFalse(self.owner._egg_thief_input_guard)


if __name__ == '__main__':
    unittest.main()
