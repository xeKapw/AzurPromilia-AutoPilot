"""发行航线合同测试；只读基线，删除/重置校验禁止真实存盘。"""
from copy import deepcopy
import json
from pathlib import Path
import unittest
from unittest.mock import patch

from src.map import patrol_routes as routes


BASELINE = Path(__file__).resolve().parents[1] / 'special_kibo_outputs/patrol_routes_baseline.json'
FARM_ROUTE_ID = 'farm-491a45dd-e920-43ac-be55-9432a3aa50fe'
EXPECTED_POINT_COUNTS = {
    'sprout_valley': {
        'qs-sv-001': 6, 'qs-sv-002': 9, 'qs-sv-003': 14,
        'qs-sv-004': 19, 'qs-sv-005': 13, 'qs-sv-006': 7,
        'qs-sv-007': 17, 'qs-sv-008': 24, 'qs-sv-009': 8,
        FARM_ROUTE_ID: 7,
    },
    'felis': {
        'qs-felis-001': 9, 'qs-felis-002': 10, 'qs-felis-003': 10,
        'qs-felis-004': 10, 'qs-felis-005': 16, 'qs-felis-006': 11,
        'qs-felis-007': 13, 'qs-felis-008': 13, 'qs-felis-009': 11,
    },
}


class DefaultBaselineTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.document = json.loads(BASELINE.read_text(encoding='utf-8'))

    def test_exact_release_manifest_without_user_state(self):
        self.assertEqual(set(self.document), {'schema_version', 'maps'})
        self.assertEqual(self.document['schema_version'], 1)
        self.assertEqual(set(self.document['maps']), set(EXPECTED_POINT_COUNTS))
        count = points = 0
        for mid, expected in EXPECTED_POINT_COUNTS.items():
            state = self.document['maps'][mid]
            self.assertEqual(set(state), {'active_route_id', 'routes'})
            self.assertIsNone(state['active_route_id'])
            self.assertEqual(set(state['routes']), set(expected))
            for rid, expected_points in expected.items():
                with self.subTest(map_id=mid, route_id=rid):
                    raw = state['routes'][rid]
                    self.assertEqual(raw['id'], rid)
                    self.assertNotIn('folder', raw)
                    self.assertEqual(len(raw['waypoints']), expected_points)
                    count += 1
                    points += len(raw['waypoints'])
        self.assertEqual(count, 19)
        self.assertEqual(points, 227)

    def test_every_route_validates_without_mutating_saved_metadata(self):
        before = deepcopy(self.document)
        for mid, state in self.document['maps'].items():
            for rid, raw in state['routes'].items():
                with self.subTest(map_id=mid, route_id=rid):
                    parsed = routes.validate_route(raw)
                    self.assertEqual(parsed.route_id, rid)
                    self.assertEqual(parsed.actions_version, raw.get('actions_version'))
                    self.assertEqual(parsed.farm_profile, raw.get('farm_profile'))
                    for point, saved in zip(parsed.waypoints, raw['waypoints']):
                        self.assertEqual([action.to_dict() for action in point.actions], saved.get('actions', []))
                        if point.departure_ref is not None:
                            self.assertEqual(point.departure_ref.map_id, mid)
                            self.assertEqual(point.departure_ref.to_dict(), saved['departure_ref'])
        self.assertEqual(self.document, before)

    def test_all_published_routes_reject_deletion_before_store_io(self):
        with patch.object(routes, '_read', side_effect=AssertionError('unexpected store read')) as read, \
                patch.object(routes, '_write', side_effect=AssertionError('unexpected store write')) as write:
            for state in self.document['maps'].values():
                for rid in state['routes']:
                    with self.subTest(route_id=rid), self.assertRaises(routes.RouteError):
                        routes.delete_route(None, rid, path=BASELINE)
            read.assert_not_called()
            write.assert_not_called()

    def test_legacy_default_ids_remain_protected(self):
        legacy = set(map(str, range(101, 113))) | set(map(str, range(201, 213)))
        legacy |= set(map(str, range(100001, 100013))) | set(map(str, range(101001, 101013)))
        self.assertTrue(legacy <= routes.DEFAULT_ROUTE_IDS)

    def test_new_defaults_reset_to_published_content_without_disk_writes(self):
        store_path = BASELINE.with_name('patrol_routes.json')
        for rid in ('qs-sv-009', FARM_ROUTE_ID):
            with self.subTest(route_id=rid):
                memory_store = deepcopy(self.document)
                memory_store['maps']['sprout_valley']['routes'][rid]['name'] = '用户编辑（仅内存）'
                with patch.object(routes, 'map_identity', return_value='sprout_valley'), \
                        patch.object(routes, '_read', return_value=memory_store), \
                        patch.object(routes, '_write') as write:
                    restored = routes.reset_route(None, rid, path=store_path)
                expected = self.document['maps']['sprout_valley']['routes'][rid]
                self.assertEqual(restored.to_dict(), expected)
                self.assertEqual(memory_store['maps']['sprout_valley']['routes'][rid], expected)
                write.assert_called_once_with(store_path, memory_store)

    def test_latest_altitude_actions_and_shiny_farm_settings(self):
        sprout = self.document['maps']['sprout_valley']['routes']
        route = routes.validate_route(sprout['qs-sv-008'])
        self.assertEqual(route.actions_version, 1)
        points = {point.waypoint_id: point for point in route.waypoints}
        for waypoint_id, seconds in (('qs-sv-008-w10', 6.047), ('qs-sv-008-w11', 4.031)):
            with self.subTest(waypoint_id=waypoint_id):
                self.assertEqual([(action.kind, action.seconds, action.mode)
                                  for action in points[waypoint_id].actions], [('ascend', seconds, 'smooth')])
        shiny = [(rid, raw) for state in self.document['maps'].values()
                 for rid, raw in state['routes'].items() if raw.get('farm_profile') is not None]
        self.assertEqual([rid for rid, _ in shiny], [FARM_ROUTE_ID])
        farm = routes.validate_route(shiny[0][1])
        profile = farm.farm_profile
        self.assertEqual(farm.name, '新建刷闪路线')
        self.assertEqual((profile['purpose'], profile['loop_mode'], profile['loop_value']), ('shiny', 'once', 3))
        self.assertEqual((profile['roam_shape'], profile['fence_radius_m']), ('zone', 30.0))
        self.assertTrue(profile['smart_mash'])
        self.assertEqual((profile['ranged_pull_char'], profile['ranged_pull_next_char']), (2, 1))
        self.assertEqual(profile['smart_mash_combo'], ['lmb_hold', 'lmb', 'lmb', 'lmb', 'wait:0.45', 'lmb', 'lmb_hold'])
        self.assertEqual([(point.farm_seconds, point.farm_mode, point.farm_fence_radius_m, point.farm_idle_leave_s)
                          for point in farm.waypoints if point.farm_seconds > 0], [
                              (45.0, 'orbit', 28.0, 8.0), (45.0, 'orbit', 26.0, 8.0),
                              (45.0, 'orbit', 18.0, 8.0), (45.0, 'orbit', 28.0, 8.0)])


if __name__ == '__main__':
    unittest.main()
