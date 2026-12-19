"""停车复检与导航时限共存。使用真实控制循环和 AA 状态机，时钟、画面和输入均为替身。"""
from types import SimpleNamespace as NS
import unittest
from unittest.mock import Mock, patch

from src.autopilot.aa_brain import AABrain
from src.autopilot.brain import ALIGN, CRUISE, DONE, FAILED, PIVOT, BrainConfig, Waypoint
from src.autopilot.estimator import NavState
from src.autopilot.guidance import GuidanceConfig
from src.autopilot.runner import AutopilotPatrolRunner
from src.tasks.onetime.special_kibo_scan_task import SpecialKiboScanTask


class ReviewNavigationTests(unittest.TestCase):
    def setUp(self):
        r = self.runner = object.__new__(AutopilotPatrolRunner)
        self.now = 100.
        r.clock = NS(perf_counter=lambda: self.now)
        r.route = [{}]
        r.scheme_label = 'AA'
        r.brain = AABrain([Waypoint(500., 0., 12.)], BrainConfig(), GuidanceConfig(),
                          departure=(0., 0.), now=self.now)
        self.store = NS(review_requested=True, defer_first_review=Mock(return_value=False), records=[], units=1.)
        r.task = NS(_discoveries=NS(sightings=self.store), _review_first_sightings=Mock(side_effect=self.review))
        r._tick_index = 0
        r.auto_report = dict(timing={})
        r._budget_cap = Mock(return_value=None)
        r._capture = Mock(return_value=(None, None))
        r.est = Mock(recent_fixes=[])
        r.est.state.side_effect = self.state
        r.act = NS(holding=False)
        for name in ('_check', '_drain', '_sync_hold', '_collect', '_guard_check', '_actuate',
                     '_sync_brain', '_publish', '_record', '_event', '_halt', '_resume'):
            setattr(r, name, Mock())
        r._safety = lambda now, state, cmd: cmd
        r._request = Mock(wraps=r._request)
        brake = patch('src.map.first_sighting_review.cancel_auto_move', return_value='W')
        self.brake = brake.start()
        self.addCleanup(brake.stop)

    def state(self, t):
        return NavState(t, (0., 0.), (0., 0.), 1., 31., 0., 1., 0., 1., 90., 1., 15., True,
                        t, False, hold_seconds=1.5, arrow_heading=0., arrow_captured_at=t, arrow_sigma=2.)

    def review(self, **kwargs):
        self.store.review_requested = False
        self.now += 7.

    def test_pivot_finishes_before_long_review_and_request_is_consumed_once(self):
        r = self.runner
        r.brain.phase = PIVOT
        r.brain.tick(self.now, self.state(self.now), [])
        deadline = r.brain._alignment_deadline
        for _ in range(2):
            self.now += .15
            r._tick_control(self.now)
        self.assertFalse(r.brain._retry_used)
        self.assertEqual(r.brain.phase, CRUISE)
        self.assertIsNone(r.brain._alignment_deadline)
        self.assertTrue(self.store.review_requested)
        self.brake.assert_not_called()
        r._tick_control(self.now)
        self.assertGreater(self.now, deadline)
        self.assertFalse(self.store.review_requested)
        r._tick_control(self.now)
        self.assertFalse(r.brain._retry_used)
        self.assertIsNone(r.brain._recovery_deadline)
        self.brake.assert_called_once()
        r.task._review_first_sightings.assert_called_once()

    def test_pending_review_does_not_exhaust_last_turn_attempt(self):
        r = self.runner
        r.brain.phase = PIVOT
        r.brain._retry_used = True
        r.brain.tick(self.now, self.state(self.now), [])
        deadline = r.brain._alignment_deadline
        self.now = deadline - .5
        r._tick_control(self.now)
        self.now += .1
        r._request = Mock()
        r._tick_control(self.now)
        self.assertEqual(r.brain.phase, PIVOT)
        self.assertEqual(r.brain._alignment_deadline, deadline)
        self.assertTrue(r.brain._retry_used)
        self.assertTrue(self.store.review_requested)
        self.brake.assert_not_called()
        self.now = deadline
        r._tick_control(self.now)
        self.assertEqual(r.brain.phase, FAILED)
        self.assertEqual(r._request.call_args.args[0].request, 'fail')

    def test_alignment_continues_and_buoy_pairing_can_cancel_pending_review(self):
        r = self.runner
        self.assertEqual(r.brain.phase, ALIGN)
        r._tick_control(self.now)
        self.now += .2
        r._tick_control(self.now)
        self.assertEqual(r.brain.phase, CRUISE)
        self.store.defer_first_review.return_value = True
        r._tick_control(self.now)
        self.store.defer_first_review.assert_called_once()
        self.store.review_requested = False
        self.store.defer_first_review.return_value = False
        r._tick_control(self.now)
        self.brake.assert_not_called()

    def test_rejoin_or_altitude_resume_precedes_review_even_in_cruise(self):
        r = self.runner
        r.brain.phase = CRUISE
        for name, state in (('_rejoin_ready', {'until': 101.}), ('_altitude_resume', 0),
                            ('_blind', {'until': 101.}), ('_pending_brake_tap', True)):
            with self.subTest(name=name), patch.object(r, name, state, create=True):
                self.store.review_requested = True
                r.brain.phase = CRUISE
                self.brake.reset_mock()
                r._tick_control(self.now)
                self.brake.assert_not_called()
                self.assertTrue(self.store.review_requested)
        r._tick_control(self.now)
        self.brake.assert_called_once()

    def test_recovery_hard_deadline_still_fails_with_a_pending_review(self):
        r = self.runner
        r.brain.phase = PIVOT
        r.brain.tick(self.now, self.state(self.now), [])
        self.now = r.brain._alignment_deadline
        r._tick_control(self.now)
        self.assertTrue(r.brain._retry_used)
        self.assertIsNotNone(r.brain._reconfirm)
        self.now = r.brain._recovery_deadline
        r._request = Mock()
        r._tick_control(self.now)
        self.assertEqual(r.brain.phase, FAILED)
        self.assertEqual(r._request.call_args.args[0].request, 'fail')
        self.assertEqual(r.brain._recovery_deadline, self.now)
        self.assertTrue(self.store.review_requested)
        self.brake.assert_not_called()

    def test_anchor_with_turn_budget_keeps_evidence_without_nested_review(self):
        r = self.runner
        r.brain.phase = PIVOT
        r.brain.tick(self.now, self.state(self.now), [])
        r.brain._request_anchor(self.now, 'lost')
        r._reanchors = 0
        r.strategy = '大地图+小地图'
        task = r.task
        task._patrol_observe_with_retry = SpecialKiboScanTask._patrol_observe_with_retry.__get__(task)
        task._patrol_observe = SpecialKiboScanTask._patrol_observe.__get__(task)
        task._first_fresh_frame = Mock(return_value=(object(), self.now))
        task._diagnostic_screen = Mock(return_value='world')
        task._flight = Mock()
        task._first_stage = task._patrol_budget = task.log_info = Mock()
        task._special_capture, task._special_flush = Mock(), Mock()
        task._first_transition = Mock(side_effect=StopIteration)
        with self.assertRaises(StopIteration):
            r._anchor('lost')
        task._special_capture.assert_called_once()
        task._special_flush.assert_called_once()
        task._review_first_sightings.assert_not_called()
        self.assertTrue(self.store.review_requested)
        with self.assertRaises(StopIteration):
            task._patrol_observe_with_retry('ground_origin')
        task._review_first_sightings.assert_called_once_with(brake=True)

    def test_ground_handoff_and_end_rescan_keep_priority(self):
        r = self.runner
        r.brain.phase = CRUISE
        r.route[0]['ground_arrival'] = True
        r._ground_handoff = Mock()
        r._tick_control(self.now)
        r._ground_handoff.assert_called_once()
        self.brake.assert_not_called()
        r.brain.phase = DONE
        r.brain.cursor = 1
        target = r.task._patrol_rescan = dict(status='en_route')
        r._result = Mock()
        with patch('src.map.patrol_rescan.confirmed_near', return_value=False):
            r._tick_control(self.now)
        self.assertIs(r.task._review_first_sightings.call_args.kwargs['rescan'], target)
        r._result.assert_called_once_with('complete')
