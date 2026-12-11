"""terrain boost 授权门：只有旧开关「3D地形防触底抬升」可派发巡航自动补升。

「追踪距离Z校正」只更新绝对 Z 估计与 HUD，不得顺带启用自动补升；观测与
实时高度估计在 boosts_enabled=False 时仍须照常工作。
"""
from __future__ import annotations

import unittest
from unittest.mock import Mock

from src.autopilot.brain import Command
from src.autopilot.terrain_altitude import TerrainAltitudeLoop
from tests import test_v78_deferred_smooth as _v78

AT_START = _v78.AT_START


class TerrainBoostGateTests(unittest.TestCase):
    def _loop(self, *, boosts_enabled: bool, ground: float = 100.0) -> TerrainAltitudeLoop:
        loop = TerrainAltitudeLoop(data_root=None, map_id=None, boosts_enabled=boosts_enabled)
        loop.enabled = True
        loop.ceiling_z = 500.0
        loop.ground_z = lambda xy: ground
        return loop

    def _rig(self):
        helper = _v78.DeferredSmoothTests(
            'test_expired_deferred_action_is_reported_without_pressing_auxiliary')
        f, r, edges = helper.rig()
        self.addCleanup(helper.doCleanups)
        return helper, f, r, edges

    def test_default_constructor_keeps_boosts_enabled(self):
        loop = TerrainAltitudeLoop(data_root=None, map_id=None)
        self.assertIs(loop.boosts_enabled, True)
        self.assertIs(loop.summary()['boosts_enabled'], True)

    def test_boosts_disabled_returns_none_and_dispatches_nothing(self):
        helper, f, r, edges = self._rig()
        r._deferred_takeoff_climb = None
        loop = self._loop(boosts_enabled=False)
        loop.est_z = 104.0
        loop.z_sigma = 2.0
        loop.check_cruise_clearance = Mock(return_value=(1.5, 8.0, 120.0))
        r._terrain_alt = loop
        r.task._patrol_recorded_path = False
        r.task.log_info = Mock()
        r._sdiag = Mock()
        queue_vertical = Mock(wraps=r._queue_vertical)
        start_vertical = Mock(wraps=r._start_vertical)
        r._queue_vertical = queue_vertical
        r._start_vertical = start_vertical

        st = helper.tick(f, 1.2, AT_START)
        r.clock.t = 1.2
        fired = r._vertical_coord().try_dispatch_terrain_boost(
            1.2, st, Command(hold=True), cruise_aligned=True)

        self.assertIsNone(fired)
        loop.check_cruise_clearance.assert_not_called()
        queue_vertical.assert_not_called()
        start_vertical.assert_not_called()
        self.assertIsNone(r._vertical)
        self.assertFalse(r._vertical_queue)
        self.assertNotIn(('down', 'space'), [(e[0], e[1]) for e in edges])
        self.assertEqual(loop.boosts, 0)

    def test_observation_and_live_estimate_work_when_boosts_disabled(self):
        loop = self._loop(boosts_enabled=False)
        self.assertIs(loop.boosts_enabled, False)
        self.assertIs(loop.summary()['boosts_enabled'], False)

        loop.reset_at_ground((0.0, 0.0))
        ground_est = loop.est_z
        self.assertAlmostEqual(ground_est, 104.03)
        self.assertAlmostEqual(loop.live_est_z(1.0), ground_est)

        loop.begin_vertical(1.0, 10.0, 'smooth')
        self.assertGreater(loop.live_est_z(11.0), ground_est)
        loop.end_vertical()

        before = loop.est_z
        self.assertTrue(loop.observe_absolute_z(before + 5.0, xy=(0.0, 0.0), sigma=1.0))
        self.assertGreater(loop.est_z, before)
        self.assertEqual(loop.z_corrections, 1)
        summary = loop.summary()
        self.assertEqual(summary['z_corrections'], 1)
        self.assertEqual(summary['boosts'], 0)


if __name__ == '__main__':
    unittest.main()