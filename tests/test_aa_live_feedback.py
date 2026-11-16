"""本轮实机反例的窄回归：假方向/假时钟/假输入，不启动游戏。"""
from dataclasses import replace
from types import SimpleNamespace
import unittest
from unittest.mock import Mock

from src.autopilot.aa_brain import AABrain
from src.autopilot.aa_runner import AAPatrolRunner
from src.autopilot.brain import ALIGN, CRUISE, FAILED, PIVOT, BrainConfig, Command, Waypoint
from src.autopilot.estimator import NavState
from src.autopilot.guidance import GuidanceConfig
from src.autopilot.pipeline import GuardState
from tests.test_autopilot_runtime import FakeClock


def state(now, *, camera=0., arrow=0., captured=None, holding=False):
    return NavState(now, (0., 0.), (0., 0.), 1., 0., camera, 1., camera, 1.,
                    90., 1., 15., holding, now, False,
                    arrow_heading=arrow, arrow_captured_at=now if captured is None else captured,
                    arrow_sigma=2.)


class AAFeedbackTests(unittest.TestCase):
    def brain(self):
        return AABrain([Waypoint(100., 0., 10.)], BrainConfig(), GuidanceConfig(), now=0.)

    def test_measured_arrow_cannot_be_bypassed_by_predicted_alignment(self):
        brain = self.brain()
        brain.phase = PIVOT
        brain._pivot = dict(started=0., taps=2, tap_until=None, pause_until=0., released_after=0.)
        cmd = Command()
        brain._pivot_tick(.1, state(.1, camera=146.633, arrow=275.319), [], brain.target, 100., .1, cmd)
        self.assertEqual(brain.phase, PIVOT)
        self.assertTrue(cmd.hold)
        self.assertFalse(brain._pivot_done)
        brain.phase, brain._pivot_done = ALIGN, True
        brain._aligned_since = 0.
        cmd = Command()
        brain._align(.3, state(.3, camera=0., arrow=143.225), [], brain.target, 100., .1, cmd)
        self.assertEqual(brain.phase, PIVOT)
        self.assertFalse(brain._pivot_done)

    def test_fresh_arrow_allows_departure_but_stale_budget_never_restarts(self):
        brain = self.brain()
        brain._aligned_since = 0.
        brain.tick(.2, state(.2), [])
        self.assertEqual(brain.phase, CRUISE)
        for captured in (-1., 2.):
            with self.subTest(captured=captured):
                brain = self.brain()
                brain._aligned_since = 0.
                brain.tick(.2, state(.2, captured=captured), [])
                deadline = brain._alignment_deadline
                self.assertEqual(brain.phase, ALIGN)
                brain._set(ALIGN, .5)
                result = brain.tick(deadline + .01, state(deadline+.01, captured=0.), [])
                self.assertEqual(brain.phase, FAILED)
                self.assertEqual(result.request, 'fail')
                self.assertFalse(result.hold)

    def test_continuous_pivot_does_not_brake_and_recomputes_after_observed_alignment(self):
        brain = self.brain()
        brain.phase = PIVOT
        brain._pivot = dict(started=0.)
        for at, arrow in ((.1, 240.), (.4, 257.), (.7, 275.), (1., 300.)):
            st = replace(state(at, camera=328., arrow=arrow, holding=True), hold_seconds=at)
            cmd = brain.tick(at, st, [])
            self.assertTrue(cmd.hold)
            self.assertFalse(cmd.brake)
        for at in (1.2, 1.35, 1.5, 1.65):
            st = replace(state(at, camera=328., arrow=327., holding=True), hold_seconds=at)
            cmd = brain.tick(at, st, [])
        self.assertEqual(brain.phase, CRUISE)
        self.assertTrue(cmd.hold)
        self.assertFalse(cmd.brake)
        self.assertNotEqual(cmd.yaw_pixels, 0)
        self.assertIsNone(brain._alignment_deadline)

    def test_alignment_burst_and_displacement_are_bounded(self):
        brain = self.brain()
        brain.note_yaw(1350, 15.)
        cmd = brain.tick(.1, state(.1, camera=110., arrow=110.), [])
        self.assertEqual(brain.phase, PIVOT)
        self.assertEqual(cmd.yaw_pixels, 0)
        self.assertTrue(cmd.hold)
        far = replace(state(.2, camera=110., arrow=110., holding=True), position=(90., 0.))
        cmd = brain.tick(.2, far, [])
        self.assertEqual(cmd.request, 'fail')
        self.assertTrue(cmd.brake)

    def runner(self, *, held=True):
        clock = FakeClock()
        runner = AAPatrolRunner.__new__(AAPatrolRunner)
        runner.clock = clock
        runner.settled_course_enabled = False
        runner.brain = SimpleNamespace(cursor=1)
        runner.est = SimpleNamespace(heading=SimpleNamespace(holding=held), on_mouse=Mock(), on_hold=Mock())
        runner._event = Mock()
        order = []
        runner.act = SimpleNamespace(holding=held, stats={'refreshes': 0}, heartbeat_snapshot=lambda: {})
        def hold(now):
            order.append('renew' if runner.act.holding else 'start')
            runner.act.stats['refreshes'] += 1
            runner.act.holding = True
            return True
        runner.act.hold = hold
        runner.act.yaw = lambda pixels: order.append('yaw') or True
        return runner, order

    def test_existing_hold_renews_before_yaw_but_new_w_still_starts_after_yaw(self):
        runner, order = self.runner()
        runner._actuate(100., None, Command(hold=True, yaw_pixels=13))
        self.assertEqual(order[:2], ['renew', 'yaw'])
        runner, order = self.runner(held=False)
        runner._actuate(100., None, Command(hold=True, yaw_pixels=13))
        self.assertEqual(order[:2], ['yaw', 'start'])

    def test_short_positive_window_does_not_hide_aging_input_heartbeat(self):
        runner, _ = self.runner()
        runner.guard = GuardState(clock=runner.clock)
        runner._guard_seen = True
        runner._guard_ok_at = runner._resumed_at = 100.
        runner._grace = 4.
        runner.auto_report = {}
        runner._release = Mock()
        runner.clock.t = 101.4
        runner.guard.update(101.3, 'world', 'airborne')
        runner.clock.t = 101.95  # 源已过0.6秒；last_fresh只过0.55秒。
        runner.act.heartbeat_snapshot = lambda: {'heartbeat_age': 1.3}
        runner._guard_check(runner.clock.t)
        runner._release.assert_called_once_with(runner.clock.t, 'aa_renewal_stale')


if __name__ == '__main__':
    unittest.main()
