"""Egg execution contracts through the real runners; memory devices, no game or data IO."""
from __future__ import annotations

from dataclasses import replace
import math
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from src.autopilot import SCHEME_AA, SCHEME_B, SCHEME_CONFIG_KEY
from src.autopilot.aa_runner import AAPatrolRunner, follow_aa_route
from src.autopilot.actuator import Actuator, ActuatorError
from src.autopilot.brain import Command, STOPPED, STOPPING, CRUISE
from src.autopilot.runner import AutopilotPatrolRunner
from src.autopilot.terrain_altitude import TerrainAltitudeLoop
from src.map.geometry import Point
from src.map.patrol_motion import MotionLearning
from src.map.wasd_navigation import Context, CruiseTestController, Measurement, NavigationError, SmoothAltitudeInterrupted
from tests import test_autopilot_runtime as fixtures

U = fixtures.U


class MemoryFlight(fixtures.FakeFlight):
    DIRECTIONS = ('W', 'WA', 'A', 'SA', 'S', 'SD', 'D', 'WD')
    forward_key = 'w'
    HEARTBEAT_SECONDS = 1.8

    @property
    def direction_held(self):
        return next((key for key in self.DIRECTIONS if key in self._held_keys), None)

    def start_direction(self, key, *, screen_guard, preserve_vertical=False):
        self._verified_at = self._now()
        return super().start_direction(key, screen_guard=screen_guard)

    def refresh_direction(self, *, screen_guard):
        self._verified_at = self._now()
        return super().refresh_direction(screen_guard=screen_guard)

    def release_all(self):
        super().release_all()
        return True

    def reset_cancel(self):
        self.calls.append(('reset_cancel',))
        self._cancel.clear()
        self.interruption_reason = None

    def cardinal_pulse(self, key, duration, **kwargs):
        # Current actuator taps W to brake. Model that receipt without sending an input.
        if key == 'W':
            self.world.holding = False
            self.world.brake_left = duration
        return super().cardinal_pulse(key, duration, **kwargs)


class EggRunnerTests(unittest.TestCase):
    def rig(self, *, fixed=True, prepared=True, mode=fixtures.CAMERA, radius=2., route=None,
            height=None, recovery=False, runner_type=AAPatrolRunner, config=None, **options):
        route = route or [fixtures.wp('departure', 0, 0), fixtures.wp('egg', 40, 0)]
        if height is None:
            height = TerrainAltitudeLoop(None, None)
            height.enabled, height.est_z, height.ceiling_z = True, 180.25, 400.
        cfg = {SCHEME_CONFIG_KEY: SCHEME_AA if runner_type is AAPatrolRunner else SCHEME_B,
               '巡航控制方式': mode, '镜头灵敏度在线标定': False,
               '快速扫描刷新': False, '直线冲刺加速（实验）': False,
               '3D地形防触底抬升': True}
        cfg.update(config or {})
        controller = CruiseTestController(units=U, speed_input=894., speed_gain=1.15,
            pulse_seconds=.2, boundary=[(-10000., -10000.), (10000., -10000.),
                                      (10000., 10000.), (-10000., 10000.)])
        controller.heading = 0.
        opts = dict(prepared_departure=prepared, arrival_radius_m=radius,
                    allow_in_place_recovery=recovery)
        if runner_type is AAPatrolRunner:
            opts.update(terrain_altitude=height)
            if fixed:
                opts['fixed_altitude_z'] = 180.
        opts.update(options)
        with patch.object(fixtures, 'AutopilotPatrolRunner', runner_type), \
                patch.object(fixtures, 'FakeController', return_value=controller), \
                patch.object(AutopilotPatrolRunner, '_load_learned_ppd', side_effect=lambda value: value):
            runner, task, world, clock = fixtures.make_runner(route, config=cfg, heading_offset=0., **opts)
        task.storage_root = None
        task._flight = runner.flight = MemoryFlight(world, clock)
        task.enabled = True
        task.executor = SimpleNamespace(paused=False, exiting=False, exit_event=SimpleNamespace(is_set=lambda: False))
        task._patrol_action_done, task._patrol_action_unknown = set(), set()
        task._wasd_context = runner._context = Context('sprout_valley', 'fixed', '894', 'egg-test')
        runner.origin = Measurement(Point(*world.position), clock.t, 'frame-1', task._wasd_context,
                                    False, source='minimap_sift')
        runner.origin_error = U
        world.v_max = controller.speed
        task._patrol_takeoff = Mock(side_effect=AssertionError('unexpected takeoff'))
        task._patrol_waypoint_altitude = Mock(side_effect=AssertionError('unexpected altitude action'))
        return runner, task, world, clock, height

    def start(self, runner):
        runner._start(*runner._depart())
        self.addCleanup(runner._shutdown)
        return runner.est.state(runner.clock.perf_counter())

    def test_construct_and_depart_preserves_shared_height_without_terrain_read_or_takeoff(self):
        runner, task, _, _, height = self.rig()
        task._patrol_deferred_takeoff_climb = {'index': 0, 'seconds': -5.}
        height.ground_z = Mock(side_effect=AssertionError('unexpected terrain sample'))
        height.reset_at_ground = Mock(side_effect=AssertionError('unexpected reset'))
        before = height.summary()
        with patch('src.autopilot.aa_runner.TerrainAltitudeLoop', side_effect=AssertionError('unexpected new height')):
            result = runner._depart()
        self.assertEqual(result[0], (0., 0.))
        self.assertIs(runner._terrain_alt, height)
        self.assertEqual(height.summary(), before)
        self.assertEqual(height.est_z, 180.25)
        self.assertIsNone(runner._deferred_takeoff_climb)
        self.assertFalse(runner.allow_in_place_recovery)
        task._patrol_takeoff.assert_not_called()
        task._patrol_waypoint_altitude.assert_not_called()
        self.assertEqual(runner.passed, [{'point_id': 'departure', 'kind': 'prepared_departure'}])

    def test_fixed_height_checks_prepared_height_and_rejects_actions_before_input(self):
        for kwargs in ({'prepared': False}, {'fixed_altitude_z': True}, {'fixed_altitude_z': math.nan},
                       {'terrain_altitude': None}):
            with self.subTest(kwargs=kwargs), self.assertRaises(NavigationError):
                self.rig(**kwargs)
        for est_z, ceiling, active in ((None, 400., None), (179.49, 400., None),
                                       (401., 400., None), (180., 179., None),
                                       (180., 400., (1., 99., 'stop'))):
            h = TerrainAltitudeLoop(None, None)
            h.est_z, h.ceiling_z, h._active_vertical = est_z, ceiling, active
            with self.subTest(est_z=est_z, ceiling=ceiling, active=active), self.assertRaises(NavigationError):
                self.rig(height=h)
        for extra in ({'ground_arrival': True}, {'altitude_seconds': -2.},
                      {'_actions_version': 1, 'actions': [{'id': 'takeoff', 'kind': 'takeoff'}]}):
            with self.subTest(extra=extra), self.assertRaises(NavigationError):
                self.rig(route=[fixtures.wp('departure', 0, 0), fixtures.wp('egg', 40, 0, **extra)])
        h = TerrainAltitudeLoop(None, None)
        h.est_z, h.ceiling_z = 179.5, 400.
        self.rig(height=h)[0]._depart()
        self.assertEqual(h.est_z, 179.5)

    def test_prepared_departure_never_requeues_authored_takeoff_or_descent(self):
        route = [fixtures.wp('departure', 0, 0, _actions_version=1,
                    actions=[{'kind': 'takeoff', 'id': 't'},
                             {'kind': 'descend', 'id': 'd', 'seconds': 2., 'mode': 'smooth'}]),
                 fixtures.wp('egg', 100, 0)]
        runner, task, _, _, height = self.rig(fixed=False, route=route)
        runner._corner_smooth_room = Mock(return_value=True)
        runner._depart()
        runner._corner_smooth_room.assert_not_called()
        self.assertIsNone(runner._deferred_takeoff_climb)
        self.assertIs(runner._terrain_alt, height)
        task._patrol_takeoff.assert_not_called()
        task._patrol_waypoint_altitude.assert_not_called()

    def test_real_controller_speed_and_estimator_are_world_units(self):
        runner, task, _, _, _ = self.rig()
        expected = 12.96 * U * 1.15
        self.assertAlmostEqual(runner.controller.speed, expected)
        self.assertAlmostEqual(runner.speed, expected)
        self.assertAlmostEqual(runner.bcfg.cruise_speed, expected)
        self.assertAlmostEqual(runner.ecfg.speed, expected)
        self.assertNotAlmostEqual(expected, task._camera_speed_prior(907.))
        self.start(runner)
        self.assertAlmostEqual(runner.est.cfg.speed, expected)
        self.assertEqual(runner.est.state(runner.clock.t).position, (0., 0.))
        self.assertFalse(hasattr(runner.controller, 'estimate'))

    def test_prepared_measurement_must_be_fresh_real_source_in_same_context(self):
        for source in ('minimap_sift', 'minimap_tp_arrival', 'bigmap_player_marker'):
            runner, _, _, clock, _ = self.rig()
            runner.origin = replace(runner.origin, source=source, verified=source == 'bigmap_player_marker')
            self.assertEqual(runner._depart()[0], (0., 0.))
        for change in ({'source': 'dead_reckoning'}, {'source': 'tp_observation_cache'},
                       {'captured_at': 97.9}, {'captured_at': 100.1},
                       {'context': Context('other', 'fixed', '894', 'egg-test')},
                       {'source': 'bigmap_player_marker'}):
            runner, task, _, _, _ = self.rig()
            runner.origin = replace(runner.origin, **change)
            with self.subTest(change=change), self.assertRaises(NavigationError):
                runner._depart()
            self.assertEqual(task._flight.calls, [])
        with self.assertRaises(NavigationError):
            replace(runner.origin, source='minimap_sift', verified=True)

    def test_prepared_departure_observer_refreshes_after_constructor_delay(self):
        holder = {}
        calls = []

        def observe():
            calls.append(clock.t)
            return (Measurement(Point(7. * U, 2. * U), clock.t, 'fresh-after-constructor',
                                holder['context'], False, source='minimap_sift'), 1.25 * U)

        runner, _, _, clock, _ = self.rig(prepared_departure_observer=observe)
        holder['context'] = runner._context
        clock.t += 2.1
        position, error, departure = runner._depart()
        self.assertEqual(calls, [clock.t])
        self.assertEqual(position, (7. * U, 2. * U))
        self.assertEqual(departure, position)
        self.assertEqual(runner.origin.position.as_tuple(), position)
        self.assertEqual(runner.origin.captured_at, clock.t)
        self.assertAlmostEqual(runner.origin_error, 1.25 * U)
        self.assertAlmostEqual(error, 2. * U)
        self.assertEqual((runner.route[0]['x'], runner.route[0]['y']), position)
        self.assertEqual(runner.waypoints[0].xy, position)

    def test_prepared_departure_observer_rejects_expired_or_wrong_context_measurement(self):
        for kind in ('expired', 'wrong_context'):
            holder = {}
            calls = []

            def observe(kind=kind, holder=holder, calls=calls):
                calls.append(clock.t)
                context = (Context('other', 'fixed', '894', 'egg-test')
                           if kind == 'wrong_context' else holder['context'])
                stamp = clock.t - 2.1 if kind == 'expired' else clock.t
                return (Measurement(Point(7. * U, 2. * U), stamp, kind, context,
                                    False, source='minimap_sift'), U)

            runner, _, _, clock, _ = self.rig(prepared_departure_observer=observe)
            holder['context'] = runner._context
            clock.t += 2.1
            with self.subTest(kind=kind), self.assertRaisesRegex(NavigationError, 'prepared'):
                runner._depart()
            self.assertEqual(calls, [clock.t])
            self.assertEqual(runner.cursor, 0)
            self.assertEqual((runner.route[0]['x'], runner.route[0]['y']), (0., 0.))

    def test_fixed_safety_and_actuation_never_dispatch_vertical_or_restart_stopping(self):
        runner, task, _, clock, height = self.rig(mode='固定镜头 WASD')
        st = self.start(runner)
        runner._vertical_coord = Mock(side_effect=AssertionError('unexpected vertical coordinator'))
        runner._repress_after_altitude = Mock(return_value=False)
        height.check_cruise_clearance = Mock(side_effect=AssertionError('unexpected terrain boost'))
        runner.brain._set(STOPPED, clock.t)
        cmd = Command()
        runner._actuate(clock.t, st, runner._safety(clock.t, st, cmd))
        self.assertFalse(cmd.hold)
        self.assertFalse(runner.act.holding)
        self.assertEqual(height.est_z, 180.25)
        task._patrol_takeoff.assert_not_called()
        runner._vertical_coord.assert_not_called()

    def test_pending_vertical_is_an_error_not_a_recovery(self):
        runner, _, _, _, height = self.rig()
        runner._vertical_queue.append({'seconds': -2., 'cursor': 1})
        with self.assertRaisesRegex(NavigationError, '待执行升降'):
            runner._check_fixed_altitude()
        self.assertEqual(height.est_z, 180.25)

    def test_cancelled_input_never_resets_during_hold_brake_or_result(self):
        runner, task, _, clock, _ = self.rig()
        self.start(runner)
        task._flight._cancel.set()
        task._flight.interruption_reason = 'user_cancel'
        for action in (lambda: runner.act.hold(clock.t), runner.act.brake,
                       lambda: runner._result('complete'), lambda: runner._check(clock.t)):
            with self.subTest(action=action), self.assertRaises((NavigationError, ActuatorError)):
                action()
        self.assertTrue(task._flight._cancel.is_set())
        self.assertEqual(task._flight.count('reset_cancel'), 0)
        self.assertEqual(task._flight.count('start'), 0)
        self.assertEqual(task._flight.count('pulse'), 0)

    def test_aa_interruption_receipt_is_raised_and_cleanup_does_not_clear_cancel(self):
        runner, task, _, _, _ = self.rig()
        self.start(runner)
        task._flight._samples.append(SimpleNamespace(key='W', held_seconds=.4,
                                                       interruption_reason='watchdog'))
        with self.assertRaisesRegex(NavigationError, 'watchdog'):
            runner._drain()
        self.assertEqual(runner.counter, 1)
        task._flight._samples.append(SimpleNamespace(key='A', held_seconds=.1,
                                                       interruption_reason='user_cancel'))
        self.assertEqual(runner._drain(strict=False), 'user_cancel')
        self.assertEqual(task._flight.count('reset_cancel'), 0)

    def test_disabled_recovery_propagates_navigation_and_smooth_errors_once(self):
        for error in (NavigationError('input unavailable'), SmoothAltitudeInterrupted('vertical unknown')):
            runner, task, _, _, _ = self.rig()
            runner._check_mask_config = Mock()
            runner._start = Mock()
            runner._loop = Mock(side_effect=error)
            runner._shutdown = Mock()
            runner._in_place_recover = Mock(side_effect=AssertionError('unexpected recovery'))
            with self.subTest(error=error), self.assertRaises(type(error)) as raised:
                runner.run()
            self.assertIs(raised.exception, error)
            runner._loop.assert_called_once()
            runner._shutdown.assert_called_once()
            runner._in_place_recover.assert_not_called()
            self.assertEqual(task._flight.count('reset_cancel'), 0)

    def test_unknown_actions_are_returned_as_failure_and_never_recovered(self):
        runner, task, _, _, _ = self.rig()
        task._patrol_action_unknown = {'vertical-2', 'vertical-1'}
        result = runner._result('complete')
        self.assertEqual(result['status'], 'dispatched_or_unknown_actions')
        self.assertEqual(result['unknown_actions'], ['vertical-1', 'vertical-2'])
        self.assertEqual(result['status'], runner.auto_report['status'])
        runner.allow_in_place_recovery = True
        self.assertFalse(runner._can_in_place_recover(NavigationError('unknown'), 0, 3))
        with self.assertRaisesRegex(NavigationError, 'unknown'):
            runner._in_place_recover(NavigationError('unknown'), 1, 3)
        self.assertEqual(task._flight.calls, [])

    def test_aa_entrypoint_forwards_options_and_unknown_result_unchanged(self):
        runner, task, _, _, height = self.rig()
        learning = MotionLearning(speed=runner.controller.speed, context=task._wasd_context, session_id='egg')
        learning.vector = Point(100., 20.)
        options = dict(prepared_departure=True, fixed_altitude_z=180., arrival_radius_m=2.,
                       allow_in_place_recovery=False, terrain_altitude=height,
                       control_settings=task._patrol_control_settings)
        result = dict(status='dispatched_or_unknown_actions', unknown_actions=['v'])
        with patch('src.autopilot.aa_runner.AAPatrolRunner') as ctor:
            ctor.return_value.run.return_value = result
            actual = follow_aa_route(task, runner.controller, learning, runner.route, runner.origin, U,
                                     start_counter=7, execution_options=options)
        ctor.assert_called_once_with(task, runner.controller, runner.route, runner.origin, U,
                                     start_counter=7, **options)
        self.assertIs(actual, result)
        self.assertEqual(learning.vector, Point(0., 0.))

    def test_prepared_execution_does_not_scan_write_coverage_or_save_shared_learning(self):
        runner, task, _, clock, _ = self.rig()
        task._special_capture, task._publish_hud, task._record_path_visits = Mock(), Mock(), Mock()
        runner.writer = Mock()
        runner._visit_path = [Point(0., 0.), Point(1., 0.)]
        self.assertEqual(runner._discovery_job(None, clock.t, 'airborne', (0., 0.), U),
                         {'stamp': clock.t, 'errors': []})
        runner._flush_visits(clock.t)
        runner.estimate_ppd = True
        runner._learned_ppd_path = Mock(side_effect=AssertionError('unexpected shared path'))
        runner._save_learned_ppd()
        task._special_capture.assert_not_called()
        task._publish_hud.assert_not_called()
        task._record_path_visits.assert_not_called()
        runner.writer.path.assert_not_called()
        runner._learned_ppd_path.assert_not_called()
        self.assertEqual(runner._visit_path, [])
        runner.writer = None

    def test_precision_radius_is_two_metres_and_requires_stationary_native_fixes(self):
        runner, _, _, clock, _ = self.rig()
        self.start(runner)
        brain = runner.brain
        self.assertFalse(brain.cfg.allow_skip)
        self.assertEqual(brain.cfg.endpoint_uncertainty_margin_m, 0.)
        self.assertEqual(brain.target.radius, 2. * U)
        self.assertTrue(brain.target.must_reach)
        brain._stopped_at = clock.t
        now = clock.t + .7
        samples = [dict(captured_at=clock.t + dt, position=(brain.target.x - 1.5 * U, 0.),
                        source='sift', sigma=U) for dt in (.1, .3, .5)]
        self.assertEqual(brain._stationary_proof(now, brain.target, samples)[0], 'ok')
        outside = [dict(f, position=(brain.target.x - 2.1 * U, 0.)) for f in samples]
        self.assertNotEqual(brain._stationary_proof(now, brain.target, outside)[0], 'ok')
        self.assertIsNone(brain._stationary_proof(now, brain.target, [dict(f, source='estimated') for f in samples]))
        self.assertIsNone(brain._stationary_proof(now + 3., brain.target, samples))
        for sigma in (None, math.inf, -U, 2.1 * U, 1.6 * U):
            with self.subTest(sigma=sigma):
                self.assertIsNone(brain._stationary_proof(now, brain.target, [dict(f, sigma=sigma) for f in samples]))

    def test_precision_bigmap_allows_one_metre_error_margin_without_widening_centre(self):
        for distance, sigma, accepted in ((1.8, 1., True), (2.01, .1, False),
                                          (1.8, 1.3, False), (0., 2.1, False),
                                          (0., math.nan, False), (0., -1., False)):
            runner, _, _, clock, _ = self.rig()
            self.start(runner)
            target = runner.brain.target
            runner.brain.on_anchor(clock.t, (target.x-distance*U, 0.), sigma*U)
            with self.subTest(distance=distance, sigma=sigma):
                self.assertEqual(bool(runner.brain.passed), accepted)
                if accepted:
                    self.assertAlmostEqual(runner.brain.passed[-1]['uncertainty_world'], sigma*U)
                    self.assertAlmostEqual(runner.brain.passed[-1]['acceptance_radius_world'], 3.*U)

    def test_full_aa_loop_reaches_egg_without_replaying_departure_or_changing_height(self):
        for mode in (fixtures.CAMERA, '固定镜头 WASD'):
            runner, task, world, clock, height = self.rig(mode=mode)
            def budget():
                if clock.t > 160.:
                    raise AssertionError(f'Mock route timed out: {runner.brain.phase}, {world.position}')
            task._patrol_budget = budget
            height.reset_at_ground = Mock(side_effect=AssertionError('unexpected height reset'))
            height.check_cruise_clearance = Mock(side_effect=AssertionError('unexpected auto climb'))
            with self.subTest(mode=mode):
                result = runner.run()
                self.assertEqual(result['status'], 'complete')
                self.assertLessEqual(math.dist(world.position, (40. * U, 0.)), 2. * U)
                self.assertEqual(height.est_z, 180.25)
                self.assertFalse(task._flight._held_keys)
                self.assertEqual(task._flight.count('reset_cancel'), 0)
                self.assertEqual(task.special_captures, 0)
                self.assertEqual(task.visits, [])
                task._patrol_takeoff.assert_not_called()
                task._patrol_waypoint_altitude.assert_not_called()

    def test_skip_and_stop_during_real_loop_release_and_propagate_original_error(self):
        from src.tasks.egg_thief import EggCancelled, EggSkipped
        for error in (EggSkipped('skipped', 'skip target'), EggCancelled('cancelled', 'stop run')):
            runner, task, _, _, _ = self.rig()
            def budget():
                if task._flight.direction_held:
                    raise error
            task._patrol_budget = budget
            with self.subTest(error=error), self.assertRaises(type(error)) as raised:
                runner.run()
            self.assertIs(raised.exception, error)
            self.assertGreater(task._flight.count('start'), 0)
            self.assertFalse(task._flight._held_keys)
            self.assertEqual(task._flight.count('reset_cancel'), 0)
            self.assertTrue(runner.auto_report['pipeline_stopped'])
            self.assertFalse(task._camera_navigation_active)

    def test_ordinary_defaults_retain_camera_prior_result_shape_and_actuator(self):
        runner, task, _, _, _ = self.rig(fixed=False, prepared=False, recovery=True, radius=None,
                                        config={'3D地形防触底抬升': False})
        self.assertAlmostEqual(runner.speed, task._camera_speed_prior(907.))
        self.assertIsNone(runner.fixed_altitude_z)
        self.assertEqual(set(runner._result('complete')), {'status', 'pulses', 'passed', 'waypoints'})
        self.assertTrue(runner.bcfg.allow_skip)
        self.assertEqual(runner.bcfg.endpoint_uncertainty_margin_m, 12.)
        runner._start((0., 0.), U, (0., 0.))
        self.addCleanup(runner._shutdown)
        self.assertIs(type(runner.act), Actuator)
        task._flight._cancel.set()
        self.assertTrue(runner.act._soft_reset_cancel())
        self.assertEqual(task._flight.count('reset_cancel'), 1)


if __name__ == '__main__':
    unittest.main()
