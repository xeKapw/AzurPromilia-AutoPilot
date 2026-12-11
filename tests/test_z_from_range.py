"""ZFromRange 反解：正反例、符号连续性与误差传播；不依赖游戏画面。"""
import math
import unittest

from src.autopilot.z_from_range import ZObservation, solve_player_z


class ZFromRangeTests(unittest.TestCase):
    def test_overhead_distance_gives_positive_vertical_offset(self):
        obs = solve_player_z((0., 0., 50.), (0., 0.), 30., anchor_key='beacon-a')
        self.assertIsInstance(obs, ZObservation)
        self.assertAlmostEqual(obs.z, 80.)
        self.assertAlmostEqual(obs.sigma, math.sqrt(.5))
        self.assertEqual(obs.anchor_key, 'beacon-a')

    def test_slanted_target_uses_horizontal_radius(self):
        obs = solve_player_z((0., 0., 0.), (30., 0.), 50.)
        self.assertAlmostEqual(obs.z, 40.)
        self.assertEqual(obs.anchor_key, '')

    def test_prev_z_selects_lower_branch(self):
        self.assertAlmostEqual(solve_player_z((0., 0., 0.), (30., 0.), 50.).z, 40.)
        obs = solve_player_z((0., 0., 0.), (30., 0.), 50., prev_z=-39.)
        self.assertAlmostEqual(obs.z, -40.)

    def test_degenerate_near_overhead_is_rejected(self):
        self.assertIsNone(solve_player_z((0., 0., 50.), (0., 0.), 2.))
        self.assertIsNone(solve_player_z((0., 0., 0.), (0., 0.), 10., min_vertical_m=15.))

    def test_radius_close_to_distance_is_rejected(self):
        self.assertIsNone(solve_player_z((0., 0., 0.), (100., 0.), 100.))
        self.assertIsNone(solve_player_z((0., 0., 0.), (99.6, 0.), 100., max_r_over_d=.995))

    def test_distance_out_of_range_is_rejected(self):
        self.assertIsNone(solve_player_z((0., 0., 0.), (0., 0.), 0.))
        self.assertIsNone(solve_player_z((0., 0., 0.), (0., 0.), 300.))

    def test_jump_gate_rejects_discontinuous_branch(self):
        self.assertIsNone(solve_player_z((0., 0., 0.), (0., 0.), 100., prev_z=10.))

    def test_prev_sigma_gate_rejects_ambiguous_branch(self):
        # A=20m：先验 σ=12m（> A/2）时 ±A 两个分支都在先验误差内，符号不可判定。
        self.assertIsNone(solve_player_z((0., 0., 0.), (0., 0.), 20., prev_sigma=12.))
        # 先验 σ=2m 时分支明确，正常通过。
        obs = solve_player_z((0., 0., 0.), (0., 0.), 20., prev_sigma=2.)
        self.assertIsNotNone(obs)
        self.assertAlmostEqual(obs.z, 20.)
        # None / 非有限 σ 视为未知先验，不做门控。
        self.assertIsNotNone(solve_player_z((0., 0., 0.), (0., 0.), 20., prev_sigma=math.inf))
        self.assertIsNotNone(solve_player_z((0., 0., 0.), (0., 0.), 20., prev_sigma=math.nan))

    def test_meters_per_unit_scale_is_applied_to_radius(self):
        # 0.5 米/单位：60 地图单位 = 30 米水平距离。
        obs = solve_player_z((0., 0., 0.), (60., 0.), 50., meters_per_unit=.5)
        self.assertAlmostEqual(obs.z, 40.)
        # felis：units_per_meter=3.2768，meters_per_unit=1/3.2768 → 65.536 单位 = 20 米。
        obs = solve_player_z((0., 0., 0.), (65.536, 0.), 50., meters_per_unit=1. / 3.2768)
        self.assertAlmostEqual(obs.z, math.sqrt(50. ** 2 - 20. ** 2))

    def test_sigma_grows_with_distance_over_vertical(self):
        points = []
        for radius in (0., 40., 70., 90.):
            obs = solve_player_z((0., 0., 0.), (radius, 0.), 100.)
            self.assertIsNotNone(obs)
            vertical = math.sqrt(100. ** 2 - radius ** 2)
            points.append((100. / vertical, obs.sigma))
        ratios = [ratio for ratio, _ in points]
        sigmas = [sigma for _, sigma in points]
        self.assertEqual(ratios, sorted(ratios))
        self.assertTrue(all(later > earlier for earlier, later in zip(sigmas, sigmas[1:])))

    def test_non_finite_inputs_are_rejected(self):
        self.assertIsNone(solve_player_z((math.nan, 0., 0.), (0., 0.), 50.))
        self.assertIsNone(solve_player_z((0., 0., 0.), (0., 0.), math.inf))
        self.assertIsNone(solve_player_z((0., 0., 0.), (0., 0.), 50., prev_z=math.nan))


if __name__ == '__main__':
    unittest.main()