"""绝对 Z 观测融合：observe_absolute_z 的逆方差加权、限幅、跳变门控与计数。"""
import math
import unittest

from src.autopilot.terrain_altitude import (
    ABS_Z_MAX_JUMP_M,
    ABS_Z_MAX_SIGMA_M,
    ABS_Z_SIGMA_GROUND_M,
    ABS_Z_SIGMA_RATE_PER_SEC,
    ABS_Z_SIGMA_UNKNOWN_M,
    TerrainAltitudeLoop,
)


class AbsoluteZObserveTests(unittest.TestCase):
    def _loop(self, *, ground: float = 100.0, ceiling: float = 500.0,
              est_z: float | None = None, z_sigma: float | None = None):
        loop = TerrainAltitudeLoop(data_root=None, map_id=None)
        loop.enabled = True
        loop.ceiling_z = ceiling
        loop.ground_z = lambda xy: ground
        loop.est_z = est_z
        loop.z_sigma = z_sigma
        return loop

    @staticmethod
    def _event(loop):
        events = [ev for ev in loop.events if ev.get('event') == 'absolute_z']
        return events[-1]

    def test_no_estimate_accepts_observation_and_sets_sigma(self):
        loop = self._loop()
        self.assertTrue(loop.observe_absolute_z(150.0, xy=(0.0, 0.0), sigma=1.25))
        self.assertAlmostEqual(loop.est_z, 150.0)
        self.assertAlmostEqual(loop.z_sigma, 1.25)
        self.assertEqual(loop.z_corrections, 1)
        ev = self._event(loop)
        self.assertIsNone(ev['est_before'])
        self.assertIsNone(ev['sigma_est_before'])
        self.assertAlmostEqual(ev['z_obs'], 150.0)
        self.assertAlmostEqual(ev['sigma_obs'], 1.25)
        self.assertAlmostEqual(ev['z_after'], 150.0)
        self.assertAlmostEqual(ev['sigma_after'], 1.25)
        self.assertAlmostEqual(ev['weight_obs'], 1.0)

    def test_no_estimate_accepts_and_clamps_to_ground_floor(self):
        loop = self._loop()
        self.assertTrue(loop.observe_absolute_z(50.0, xy=(0.0, 0.0)))
        self.assertAlmostEqual(loop.est_z, 102.0)
        self.assertAlmostEqual(loop.z_sigma, ABS_Z_SIGMA_UNKNOWN_M)
        self.assertEqual(loop.z_corrections, 1)

    def test_no_estimate_accepts_and_clamps_to_ceiling(self):
        loop = self._loop()
        self.assertTrue(loop.observe_absolute_z(10000.0, xy=(0.0, 0.0)))
        self.assertAlmostEqual(loop.est_z, 500.0)

    def test_fusion_moves_estimate_by_inverse_variance_weight(self):
        loop = self._loop()
        loop.reset_at_ground((0.0, 0.0))
        est_before = loop.est_z
        sigma_before = loop.z_sigma
        self.assertAlmostEqual(est_before, 104.03)
        self.assertEqual(sigma_before, ABS_Z_SIGMA_GROUND_M)
        z_obs = est_before + 10.0
        self.assertTrue(loop.observe_absolute_z(
            z_obs, xy=(0.0, 0.0), at=12.5, sigma=6.43, source='tracked_range'))
        # w_e=1/2²=0.25, w_o=1/6.43² → 观测权重约 8.8%
        expected_weight = (1.0 / 6.43 ** 2) / (1.0 / 4.0 + 1.0 / 6.43 ** 2)
        self.assertAlmostEqual(expected_weight, 0.0882, places=3)
        correction_ratio = (loop.est_z - est_before) / 10.0
        self.assertAlmostEqual(correction_ratio, expected_weight, delta=0.01)
        self.assertLess(loop.z_sigma, sigma_before)
        self.assertEqual(loop.z_corrections, 1)
        ev = self._event(loop)
        self.assertAlmostEqual(ev['est_before'], est_before, places=2)
        self.assertAlmostEqual(ev['z_obs'], z_obs, places=2)
        self.assertAlmostEqual(ev['sigma_obs'], 6.43, places=2)
        self.assertAlmostEqual(ev['sigma_est_before'], 2.0, places=2)
        self.assertAlmostEqual(ev['weight_obs'], expected_weight, places=3)
        self.assertAlmostEqual(ev['z_after'], loop.est_z, places=2)
        self.assertAlmostEqual(ev['sigma_after'], loop.z_sigma, places=2)
        self.assertAlmostEqual(ev['z'], z_obs, places=1)
        self.assertAlmostEqual(ev['sigma'], 6.43, places=2)
        self.assertAlmostEqual(ev['at'], 12.5, places=2)

    def test_fusion_after_drift_lets_tight_observation_dominate(self):
        loop = self._loop(est_z=150.0, z_sigma=12.0)
        self.assertTrue(loop.observe_absolute_z(170.0, sigma=1.3))
        ev = self._event(loop)
        self.assertGreater(ev['weight_obs'], 0.95)
        # 权重 >95% 时估计应明显靠近观测（170-150=20m）
        self.assertGreater(loop.est_z, 150.0 + 0.95 * 20.0)
        self.assertLess(loop.est_z, 170.0)
        self.assertLess(loop.z_sigma, 1.3)

    def test_active_vertical_rejects_observation_and_keeps_estimate(self):
        loop = self._loop(est_z=100.0, z_sigma=2.0)
        loop.begin_vertical(1.0, 10.0, 'smooth')
        self.assertGreater(loop.live_est_z(11.0), 100.0)
        self.assertFalse(loop.observe_absolute_z(105.0, xy=(0.0, 0.0), at=11.0, sigma=0.5))
        self.assertAlmostEqual(loop.est_z, 100.0)
        self.assertAlmostEqual(loop.z_sigma, 2.0)
        self.assertEqual(loop.z_corrections, 0)
        self.assertFalse(any(ev.get('event') == 'absolute_z' for ev in loop.events))
        loop.end_vertical()
        self.assertTrue(loop.observe_absolute_z(105.0, xy=(0.0, 0.0), at=11.0, sigma=0.5))

    def test_missing_sigma_uses_conservative_unknown(self):
        loop = self._loop(est_z=100.0, z_sigma=2.0)
        self.assertTrue(loop.observe_absolute_z(110.0))
        expected_weight = (1.0 / ABS_Z_SIGMA_UNKNOWN_M ** 2) / (
            1.0 / 4.0 + 1.0 / ABS_Z_SIGMA_UNKNOWN_M ** 2)
        ev = self._event(loop)
        self.assertAlmostEqual(ev['sigma_obs'], ABS_Z_SIGMA_UNKNOWN_M, places=2)
        self.assertAlmostEqual(ev['weight_obs'], expected_weight, places=3)
        self.assertAlmostEqual(loop.est_z, 100.0 + 10.0 * expected_weight, places=2)
        self.assertAlmostEqual(loop.z_sigma, math.sqrt(1.0 / (0.25 + 0.01)), places=2)

    def test_rejects_sigma_above_limit(self):
        loop = self._loop(est_z=150.0, z_sigma=2.0)
        self.assertFalse(loop.observe_absolute_z(
            151.0, xy=(0.0, 0.0), sigma=ABS_Z_MAX_SIGMA_M + 0.1))
        self.assertAlmostEqual(loop.est_z, 150.0)
        self.assertAlmostEqual(loop.z_sigma, 2.0)
        self.assertEqual(loop.z_corrections, 0)
        self.assertFalse(any(ev.get('event') == 'absolute_z' for ev in loop.events))

    def test_rejects_jump_beyond_limit(self):
        loop = self._loop(est_z=100.0, ceiling=9999.0, z_sigma=2.0)
        self.assertFalse(loop.observe_absolute_z(100.0 + ABS_Z_MAX_JUMP_M + 1.0))
        self.assertAlmostEqual(loop.est_z, 100.0)
        self.assertEqual(loop.z_corrections, 0)
        self.assertFalse(any(ev.get('event') == 'absolute_z' for ev in loop.events))

    def test_rejects_non_finite_inputs(self):
        loop = self._loop(est_z=100.0, z_sigma=2.0)
        self.assertFalse(loop.observe_absolute_z(math.nan))
        self.assertFalse(loop.observe_absolute_z(math.inf))
        self.assertFalse(loop.observe_absolute_z(-math.inf))
        self.assertFalse(loop.observe_absolute_z(101.0, sigma=math.nan))
        self.assertFalse(loop.observe_absolute_z(101.0, sigma=math.inf))
        self.assertFalse(loop.observe_absolute_z(101.0, at=math.nan))
        self.assertAlmostEqual(loop.est_z, 100.0)
        self.assertEqual(loop.z_corrections, 0)

    def test_smooth_vertical_accumulates_sigma(self):
        loop = self._loop()
        loop.reset_at_ground((0.0, 0.0))
        self.assertEqual(loop.z_sigma, ABS_Z_SIGMA_GROUND_M)
        loop.on_smooth_vertical(5.0, (0.0, 0.0))
        self.assertAlmostEqual(loop.z_sigma, ABS_Z_SIGMA_GROUND_M + 5.0 * ABS_Z_SIGMA_RATE_PER_SEC)
        loop.on_smooth_vertical(-2.0, (0.0, 0.0))
        self.assertAlmostEqual(loop.z_sigma, ABS_Z_SIGMA_GROUND_M + 7.0 * ABS_Z_SIGMA_RATE_PER_SEC)

    def test_stationary_vertical_accumulates_sigma(self):
        loop = self._loop()
        loop.reset_at_ground((0.0, 0.0))
        loop.on_stationary_vertical(3.0, (0.0, 0.0))
        self.assertAlmostEqual(loop.z_sigma, ABS_Z_SIGMA_GROUND_M + 3.0 * ABS_Z_SIGMA_RATE_PER_SEC)

    def test_summary_reports_z_corrections_and_sigma(self):
        loop = self._loop(est_z=150.0, z_sigma=2.0)
        self.assertIn('z_corrections', loop.summary())
        self.assertEqual(loop.summary()['z_corrections'], 0)
        self.assertAlmostEqual(loop.summary()['z_sigma'], 2.0)
        self.assertTrue(loop.observe_absolute_z(160.0, xy=(0.0, 0.0), sigma=1.0))
        summary = loop.summary()
        self.assertEqual(summary['z_corrections'], 1)
        self.assertAlmostEqual(summary['z_sigma'], round(loop.z_sigma, 2))


if __name__ == '__main__':
    unittest.main()