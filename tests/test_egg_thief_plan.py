"""Synthetic CPU terrain/planning tests; all files live in temporary directories."""
import base64
from copy import deepcopy
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from src.map import egg_thief_plan as plan

UNITS = 3.900952


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value), encoding='utf-8')


def fixture(root):
    world = dict(map_id='sprout_valley', name='新芽山谷',
                 boundary=[[-1000, -1000], [1000, -1000], [1000, 1000], [-1000, 1000]], holes=[])
    terrain = dict(x0=-100, z0=-100, cell=4, w=51, h=51, min=100, step=1,
                   d=base64.b64encode(bytes(51 * 51)).decode('ascii'))
    tp = dict(mark_id=1, name='ordinary', icon_map_x=-700, icon_map_y=-700,
              landing_map_x=-40 * UNITS, landing_map_y=0, landing_world_y_alt=100, cross_map=False)
    official = dict(city_id=100, px_per_meter_x=UNITS, map_offset_world=[0, 0], teleports=[tp], boss_teleports=[])
    write_json(root / 'assets/map/official_tables/map_scale_and_tp.json', dict(maps={'sprout_valley': official}))
    write_json(root / 'assets/map/official_tables/terrain_heightmaps.json', dict(maps={'sprout_valley': terrain}))
    return world, official


def target(identity='egg-1', x=20, y=0, z=100):
    return dict(target_id=identity, site_id=identity, label=identity, position=[x * UNITS, y * UNITS],
                z=z, source_refs=['ref:' + identity], confirmed=True, eligible=True)


class Grid:
    def __init__(self, value, size=101):
        self.rows = [[value for _ in range(size)] for _ in range(size)]

    def __getitem__(self, rc):
        r, c = rc
        return self.rows[r][c]

    def __setitem__(self, rc, value):
        r, c = rc
        self.rows[r][c] = value


class FakeNav:
    def __init__(self, ground=100, obstacle=120):
        self.scale, self.ox, self.oz = UNITS, 0, 0
        self.cell, self.xmin, self.zmin, self.gw = 2., -100., -100., 101
        self.ground_h, self.obs_h = Grid(ground), Grid(obstacle)
        self.air_obs_h, self.air_wall_mask, self.tag_grid = self.obs_h, Grid(False), Grid(0)
        self.calls = 0
        self.ground, self.obstacle = ground, obstacle

    def sample_air_obstacle_top(self, x, y, *, corridor_m):
        self.calls += 1
        return self.obstacle, self.ground, False


class PlanTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(TemporaryDirectory()))
        self.world, self.official = fixture(self.root)

    def save_official(self):
        write_json(self.root / 'assets/map/official_tables/map_scale_and_tp.json',
                   dict(maps={'sprout_valley': self.official}))

    def departure(self, x=-40, z=100):
        return dict(kind='continue', id='previous', name='previous', position=[x * UNITS, 0], z=z, departure_ref=None)

    def test_official_boss_and_actual_landing_distance(self):
        boss = dict(mark_id=2, name='boss', icon_map_x=900, icon_map_y=900,
                    landing_map_x=19 * UNITS, landing_map_y=0, landing_world_y_alt=123)
        self.official['boss_teleports'] = [boss]
        self.official['teleports'].append(dict(boss, mark_id=3, cross_map=True, landing_map_x=20 * UNITS))
        self.official['teleports'].append(dict(boss, mark_id=4, landing_world_y_alt=None))
        self.save_official()
        result = plan.build_egg_thief_plan(self.root, self.world, [target()])
        self.assertEqual(result['blocked'], [])
        leg = result['legs'][0]
        self.assertEqual(leg['teleport']['id'], 'boss:2')
        self.assertEqual(leg['departure']['departure_ref']['kind'], 'boss')
        self.assertEqual(leg['departure']['departure_ref']['x'], 900)
        self.assertEqual(leg['from'], [19 * UNITS, 0, 123.])
        self.assertEqual(leg['to'], [20 * UNITS, 0, 100.])
        self.assertAlmostEqual(leg['distance_m'], 1.)
        self.assertEqual(leg['fallback_leg']['mode'], 'teleport')
        self.assertNotIn('fallback_leg', leg['fallback_leg'])

    def test_base_terrain_requires_sixty_meter_clearance_and_real_units(self):
        result = plan.build_egg_thief_plan(self.root, self.world, [target()])
        leg = result['legs'][0]
        self.assertAlmostEqual(leg['distance_m'], 60.)
        self.assertEqual(leg['cruise_z'], 160.)
        self.assertEqual(leg['clearance']['ground_margin_m'], 60.)
        self.assertEqual(leg['time']['climb_mode'], 'stop')
        self.assertTrue(leg['coverage']['complete'])
        self.assertLessEqual(leg['coverage']['spacing_m'], 6.)
        self.assertFalse(leg['coverage']['mesh'])
        self.assertEqual(leg['coverage']['corridor_m'], 6.)

    def test_two_targets_continue_when_faster_and_every_leg_has_tp_recovery(self):
        result = plan.build_egg_thief_plan(self.root, self.world, [target(x=-30), target('egg-2', x=-25)])
        self.assertEqual([leg['mode'] for leg in result['legs']], ['teleport', 'continue'])
        self.assertEqual(len(result['targets']), len(result['legs']))
        second = result['legs'][1]
        self.assertEqual(second['from'], [*result['targets'][0]['position'], result['targets'][0]['z']])
        for leg in result['legs']:
            self.assertEqual(leg['fallback_leg']['mode'], 'teleport')
            self.assertIsNotNone(leg['fallback_leg']['departure']['departure_ref'])
        self.assertNotIn('matrix', result)

    def test_teleport_time_comparison_can_choose_reteleport(self):
        self.official['teleports'].append(dict(self.official['teleports'][0], mark_id=2,
                                             landing_map_x=70 * UNITS))
        self.save_official()
        result = plan.build_egg_thief_plan(self.root, self.world,
            [target(x=-39), target('egg-2', x=69)], config={'teleport_seconds': 1., 'flight_speed_mps': 1.})
        self.assertEqual([leg['mode'] for leg in result['legs']], ['teleport', 'teleport'])

    def test_missing_terrain_blocks_without_falling_back_to_source_tree(self):
        (self.root / 'assets/map/official_tables/terrain_heightmaps.json').unlink()
        result = plan.build_egg_thief_plan(self.root, self.world, [target()])
        self.assertEqual(result['legs'], [])
        self.assertEqual(result['blocked'][0]['reason'], 'terrain_missing')

    def test_base_clipping_is_never_coverage(self):
        terrain = plan.FlightTerrain(self.root, 'sprout_valley')
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'terrain_out_of_coverage'):
            terrain.ground([101 * UNITS, 0])

    def test_sub_sample_hole_and_concave_boundary_are_not_crossed(self):
        self.world['holes'] = [[[0, -1], [1, -1], [1, 1], [0, 1]]]
        result = plan.build_egg_thief_plan(self.root, self.world, [target()])
        self.assertEqual(result['blocked'][0]['reason'], 'hole_crossing')
        self.world['holes'] = []
        self.world['boundary'] = [[-300, -300], [300, -300], [300, 300], [1, 300],
                                  [1, -1], [-1, -1], [-1, 300], [-300, 300]]
        result = plan.build_egg_thief_plan(self.root, self.world, [target()])
        self.assertEqual(result['blocked'][0]['reason'], 'boundary_crossing')

    def test_blocked_nearest_tp_uses_next_shortest_available_line(self):
        self.world['holes'] = [[[-5, -10], [5, -10], [5, 10], [-5, 10]]]
        self.official['teleports'].append(dict(self.official['teleports'][0], mark_id=2,
                                             landing_map_x=80 * UNITS, landing_map_y=20 * UNITS))
        self.save_official()
        result = plan.build_egg_thief_plan(self.root, self.world, [target(x=2)])
        self.assertEqual(result['legs'][0]['teleport']['id'], 'teleport:2')

    def test_explicit_and_legacy_ceiling_are_not_clamped_or_discarded(self):
        result = plan.build_egg_thief_plan(self.root, self.world, [target()], config={'ceiling_z': 155})
        self.assertEqual(result['blocked'][0]['reason'], 'ceiling_exceeded')
        write_json(self.root / 'assets/map/elevation/sprout_valley.json', dict(ceiling_z=331.7, alt_max=424))
        terrain = plan.FlightTerrain(self.root, 'sprout_valley')
        self.assertEqual(terrain.ceiling_z, 331.7)
        self.assertEqual(terrain.warnings, ['ceiling_below_terrain_max'])
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'ceiling_exceeded'):
            plan.build_leg(self.world, target(z=400), self.departure(), terrain)
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'ceiling_exceeded'):
            plan.build_leg(self.world, target(), self.departure(z=400), terrain)

    def test_mesh_ground_and_obstacle_margins_include_endpoint_altitudes(self):
        terrain = plan.FlightTerrain(self.root, 'sprout_valley')
        terrain.nav = FakeNav(obstacle=150)
        terrain.loop._nav = terrain.nav
        leg = plan.build_leg(self.world, target(z=190), self.departure(z=200), terrain)
        self.assertAlmostEqual(leg['cruise_z'], 204.03, places=2)
        self.assertEqual(leg['clearance']['ground_margin_m'], 20.)
        self.assertEqual(leg['clearance']['obstacle_margin_m'], 12.)
        self.assertGreater(terrain.nav.calls, 0)
        self.assertEqual(plan.build_leg(self.world, target(), self.departure(), terrain)['cruise_z'], 162.)

    def test_mesh_holes_airwalls_and_uncovered_corridor_fail_before_100_fallback(self):
        for failure in ('hole', 'nan', 'wall', 'boundary', 'tag'):
            with self.subTest(failure=failure):
                terrain = plan.FlightTerrain(self.root, 'sprout_valley')
                terrain.nav = FakeNav()
                terrain.loop._nav = terrain.nav
                position = [0., 0.]
                if failure == 'hole':
                    terrain.nav.ground_h[50, 50] = -1e9
                elif failure == 'nan':
                    terrain.nav.ground_h[50, 50] = float('nan')
                elif failure == 'wall':
                    terrain.nav.air_wall_mask[50, 50] = True
                elif failure == 'tag':
                    terrain.nav.tag_grid[50, 50] = 255
                else:
                    terrain.nav.gw = 52  # Mesh edge, while base-terrain corridor remains covered.
                if failure == 'wall':
                    with self.assertRaisesRegex(plan.EggThiefPlanError, 'airwall'):
                        terrain.sample(position)
                else:
                    self.assertEqual(terrain.sample(position), (100., 120., False))
                self.assertEqual(terrain.nav.calls, 0)

    def test_partial_mesh_uses_full_leg_sixty_meter_margin_but_known_wall_blocks(self):
        terrain = plan.FlightTerrain(self.root, 'sprout_valley')
        terrain.nav = FakeNav(obstacle=120)
        terrain.loop._nav = terrain.nav
        terrain.nav.ground_h[50, 50] = -1e9
        leg = plan.build_leg(self.world, target(), self.departure(), terrain)
        self.assertEqual(leg['cruise_z'], 160.)
        self.assertEqual(leg['coverage']['mesh'], 'partial')
        self.assertIn('partial_mesh_using_base_terrain_margin', leg['coverage']['warnings'])
        terrain.nav.air_wall_mask[50, 50] = True
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'airwall'):
            plan.build_leg(self.world, target(), self.departure(), terrain)

    def test_partial_mesh_retains_known_tower_and_ground_beside_holes(self):
        terrain = plan.FlightTerrain(self.root, 'sprout_valley')
        terrain.nav = FakeNav(ground=-1e9, obstacle=float('nan'))
        terrain.loop._nav = terrain.nav
        # Independent known bounds must survive missing cells in this same sample.
        terrain.nav.ground_h[50, 50] = 210.
        terrain.nav.obs_h[50, 51] = 300.
        self.assertEqual(terrain.sample([0., 0.]), (210., 300., False))
        leg = plan.build_leg(self.world, target(), self.departure(), terrain)
        self.assertEqual(leg['coverage']['mesh'], 'partial')
        self.assertEqual(leg['coverage']['mesh_samples'], 0)
        self.assertEqual(leg['clearance']['max_ground_z'], 210.)
        self.assertEqual(leg['clearance']['max_obstacle_z'], 300.)
        self.assertEqual(leg['clearance']['ground_margin_m'], 60.)
        self.assertEqual(leg['cruise_z'], 315.)
        self.assertEqual(terrain.nav.calls, 0)
        terrain.ceiling_z = 314.9
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'ceiling_exceeded'):
            plan.build_leg(self.world, target(), self.departure(), terrain)
        terrain.ceiling_z = None
        terrain.nav.ground_h[50, 50] = 270.
        self.assertEqual(plan.build_leg(self.world, target(), self.departure(), terrain)['cruise_z'], 330.)

    def test_partial_mesh_retains_finite_bounds_even_on_unknown_tag(self):
        terrain = plan.FlightTerrain(self.root, 'sprout_valley')
        terrain.nav = FakeNav(ground=100., obstacle=120.)
        terrain.loop._nav = terrain.nav
        terrain.nav.tag_grid[50, 50] = 255
        terrain.nav.ground_h[50, 50] = 240.
        terrain.nav.obs_h[50, 50] = 300.
        self.assertEqual(terrain.sample([0., 0.]), (240., 300., False))
        self.assertEqual(terrain.nav.calls, 0)

    def test_no_mesh_corridor_includes_side_ridge_between_center_and_edges(self):
        path = self.root / 'assets/map/official_tables/terrain_heightmaps.json'
        data = json.loads(path.read_text(encoding='utf-8'))
        raw = bytearray(51 * 51)
        raw[25 * 51 + 26] = 140  # x=0m, y=4m; centerline height is still 100m.
        data['maps']['sprout_valley']['d'] = base64.b64encode(raw).decode('ascii')
        write_json(path, data)
        terrain = plan.FlightTerrain(self.root, 'sprout_valley')
        self.assertEqual(terrain.ground([0., 0.]), 100.)
        self.assertEqual(terrain.sample([0., 0.]), (240., None, False))
        leg = plan.build_leg(self.world, target(), self.departure(), terrain)
        self.assertEqual(leg['clearance']['max_ground_z'], 240.)
        self.assertEqual(leg['cruise_z'], 300.)
        self.assertEqual(leg['coverage']['corridor_m'], 6.)
        terrain.ceiling_z = 299.9
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'ceiling_exceeded'):
            plan.build_leg(self.world, target(), self.departure(), terrain)

    def test_base_corridor_rejects_uncovered_sides_and_side_nodata_without_clipping(self):
        terrain = plan.FlightTerrain(self.root, 'sprout_valley')
        for position in ([97 * UNITS, 0.], [0., -97 * UNITS]):
            with self.subTest(position=position):
                self.assertEqual(terrain.ground(position), 100.)
                with self.assertRaisesRegex(plan.EggThiefPlanError, 'terrain_out_of_coverage'):
                    terrain.sample(position)
        raw = bytearray(terrain.raw)
        raw[25 * 51 + 24] = 255  # y=-4m, outside centerline interpolation cells.
        terrain.raw = bytes(raw)
        terrain.terrain['nodata'] = 255
        self.assertEqual(terrain.ground([0., 0.]), 100.)
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'terrain_hole'):
            terrain.sample([0., 0.])

    def test_partial_mesh_keeps_base_coverage_boundary_holes_and_ceiling_gates(self):
        terrain = plan.FlightTerrain(self.root, 'sprout_valley')
        terrain.nav = FakeNav(ground=-1e9, obstacle=float('nan'))
        terrain.loop._nav = terrain.nav
        leg = plan.build_leg(self.world, target(), self.departure(), terrain)
        self.assertEqual(leg['coverage']['mesh'], 'partial')
        self.assertEqual(leg['coverage']['mesh_samples'], 0)
        self.assertEqual(leg['clearance']['ground_margin_m'], 60.)
        self.assertEqual(leg['cruise_z'], 160.)
        terrain.ceiling_z = 159.9
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'ceiling_exceeded'):
            plan.build_leg(self.world, target(), self.departure(), terrain)
        terrain.ceiling_z = None
        self.world['holes'] = [[[0, -1], [1, -1], [1, 1], [0, 1]]]
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'hole_crossing'):
            plan.build_leg(self.world, target(), self.departure(), terrain)
        self.world['holes'] = []
        self.world['boundary'] = [[-300, -300], [300, -300], [300, 300], [1, 300],
                                  [1, -1], [-1, -1], [-1, 300], [-300, 300]]
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'boundary_crossing'):
            plan.build_leg(self.world, target(), self.departure(), terrain)
        self.world, _ = fixture(self.root)
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'terrain_out_of_coverage'):
            plan.build_leg(self.world, target(x=101), self.departure(), terrain)
        terrain.raw = bytes([255]) * len(terrain.raw)
        terrain.terrain['nodata'] = 255
        with self.assertRaisesRegex(plan.EggThiefPlanError, 'terrain_hole'):
            plan.build_leg(self.world, target(), self.departure(), terrain)
        self.assertEqual(terrain.nav.calls, 0)

    def test_plan_storage_scales_with_targets_not_all_target_pairs(self):
        sizes = []
        for count in (8, 32):
            result = plan.build_egg_thief_plan(self.root, self.world,
                [target(f'egg-{i}', x=-30 + i) for i in range(count)])
            self.assertEqual(len(result['legs']), count)
            self.assertEqual(len(result['targets']), count)
            self.assertEqual(result['blocked'], [])
            sizes.append(len(json.dumps(result)))
        self.assertLess(sizes[1], sizes[0] * 5)

    def test_nonfinite_or_unknown_start_height_is_blocked(self):
        terrain = plan.FlightTerrain(self.root, 'sprout_valley')
        for altitude in (None, float('nan'), float('inf')):
            with self.assertRaisesRegex(plan.EggThiefPlanError, 'unreliable_endpoint'):
                plan.build_leg(self.world, target(), self.departure(z=altitude), terrain)

    def test_read_only_and_input_objects_unchanged(self):
        before = {str(p.relative_to(self.root)): p.read_bytes() for p in self.root.rglob('*') if p.is_file()}
        targets = [target()]
        original = deepcopy(targets)
        plan.build_egg_thief_plan(self.root, self.world, targets)
        self.assertEqual(targets, original)
        after = {str(p.relative_to(self.root)): p.read_bytes() for p in self.root.rglob('*') if p.is_file()}
        self.assertEqual(before, after)


if __name__ == '__main__':
    unittest.main()
