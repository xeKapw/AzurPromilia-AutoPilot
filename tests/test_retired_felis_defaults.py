import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from src.map.map_data import WorldMap
from src.map.patrol_routes import RouteError, baseline_path, reset_default_routes, reset_route


class RetiredFelisDefaultsTests(unittest.TestCase):
    def test_retired_defaults_stay_retired_with_an_older_baseline(self):
        bundled = Path(__file__).resolve().parents[1] / 'special_kibo_outputs' / 'patrol_routes_baseline.json'
        baseline = json.loads(bundled.read_text(encoding='utf-8'))
        routes = baseline['maps']['felis']['routes']
        retired = {'101004', '101005', '101007', '101009', '101012', '204', '205', '207', '209', '212'}
        self.assertTrue(retired.isdisjoint(routes))
        quick_routes = {'qs-felis-004': '执言者祭坛', 'qs-felis-006': '缤纷巡游团', 'qs-felis-009': '瀑布湖'}
        for route_id, place in quick_routes.items():
            self.assertIn(place, routes[route_id]['name'])

        # 模拟升级后仍带有旧编号的本地基线，使用有效航线排除几何校验失败的干扰。
        expected = set(routes)
        for route_id in retired:
            routes[route_id] = {**routes['qs-felis-004'], 'id': route_id}
        world = WorldMap('felis', [(-8192, -8192), (8192, -8192), (8192, 8192), (-8192, 8192)])
        with TemporaryDirectory() as temp:
            store = Path(temp) / 'patrol_routes.json'
            baseline_path(store).write_text(json.dumps(baseline), encoding='utf-8')
            for route_id in sorted(retired):
                with self.subTest(route_id=route_id), self.assertRaises(RouteError):
                    reset_route(world, route_id, store)
            self.assertEqual(set(reset_default_routes(world, store)), expected)
