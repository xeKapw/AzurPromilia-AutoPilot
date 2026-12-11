"""基准点位表加载 + 追踪锚点选择。只测本次改动（不依赖真实路线文件）。"""
import json
import math
import os
import sys
import tempfile
import time
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from src.map.official_tables import (OfficialPoint, load_map_points,  # noqa: E402
                                     select_track_anchor)

TABLES_SUBDIR = Path('assets') / 'map' / 'official_tables'
REAL_FELIS_TABLE = ROOT / TABLES_SUBDIR / 'collectibles_felis.json'


def point(pid, x, y, category='collectible', name=None, alt=0.0):
    return OfficialPoint(pid, name or f'p{pid}', category, float(x), float(y), float(alt))


def write_tables(base: Path, *, include_collectibles=True, include_exploration=True,
                 include_eggs=True) -> Path:
    """在 tmp 根目录下造三张结构同真实表的迷你 JSON。"""
    table_dir = base / TABLES_SUBDIR
    table_dir.mkdir(parents=True, exist_ok=True)
    if include_collectibles:
        doc = {
            'source': 'synthetic', 'city_id': 1, 'map_id': 'test_map', 'name': '测试地图',
            'total': 2,
            'items': [
                {'id': 1, 'name': '矿石A', 'category': '矿石/岩石',
                 'map_x': 10.0, 'map_y': 20.0, 'world_y_alt': 100.5},
                {'id': 2, 'name': '花B', 'category': '花卉',
                 'map_x': -30.0, 'map_y': 40.0, 'world_y_alt': 95.0},
            ],
        }
        (table_dir / 'collectibles_test_map.json').write_text(
            json.dumps(doc, ensure_ascii=False, indent=2), encoding='utf-8')
    if include_exploration:
        doc = {'source': 'synthetic', 'maps': {'test_map': {
            'chest': [{'id': -101, 'label': '金质宝箱',
                       'map_x': 1.0, 'map_y': 2.0, 'world_y_alt': 50.0}],
            'dailyChest': [{'id': -102, 'name': '每日随机宝箱', 'label': '每日随机宝箱',
                            'map_x': 3.0, 'map_y': 4.0, 'world_y_alt': 51.0}],
            'collection': [{'id': 7, 'name': '伐木场', 'label': '伐木场',
                            'map_x': 5.0, 'map_y': 6.0, 'world_y_alt': 52.0}],
            'kiboPuzzle': [{'id': 8, 'name': '喷泉', 'label': '喷泉',
                            'map_x': 7.0, 'map_y': 8.0, 'world_y_alt': 53.0}],
            'exploreChallenge': [{'id': 9, 'name': '坐骑挑战', 'label': '坐骑挑战',
                                  'map_x': 9.0, 'map_y': 10.0, 'world_y_alt': 54.0}],
        }}}
        (table_dir / 'exploration_points.json').write_text(
            json.dumps(doc, ensure_ascii=False, indent=2), encoding='utf-8')
    if include_eggs:
        doc = {'source': 'synthetic', 'maps': {'test_map': {
            'city_id': 1, 'name': '测试地图',
            'counts': {'fixed_kibo_eggs': 1, 'wild_egg_nests': 0},
            'fixed_kibo_eggs': [{'id': 2100014, 'name': '普通的恩赞奇波蛋',
                                 'map_x': 11.0, 'map_y': 12.0, 'world_y_alt': 55.5}],
            'wild_egg_nests': [],
        }}}
        (table_dir / 'kibo_eggs.json').write_text(
            json.dumps(doc, ensure_ascii=False, indent=2), encoding='utf-8')
    return table_dir


class LoadMapPointsTests(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.base = Path(self._tmp.name)
        self.table_dir = write_tables(self.base)

    def tearDown(self):
        self._tmp.cleanup()

    def test_merges_three_tables_and_maps_fields(self):
        points = load_map_points('test_map', self.base)
        self.assertEqual(len(points), 8)
        self.assertEqual(
            [p.category for p in points],
            ['collectible', 'collectible', 'chest', 'dailyChest', 'collection',
             'kiboPuzzle', 'exploreChallenge', 'egg'],
        )
        self.assertEqual(
            (points[0].id, points[0].name, points[0].category,
             points[0].map_x, points[0].map_y, points[0].world_y_alt),
            (1, '矿石A', 'collectible', 10.0, 20.0, 100.5),
        )
        egg = points[-1]
        self.assertEqual((egg.id, egg.name, egg.category, egg.world_y_alt),
                         (2100014, '普通的恩赞奇波蛋', 'egg', 55.5))

    def test_exploration_name_falls_back_to_label(self):
        points = load_map_points('test_map', self.base)
        chest = next(p for p in points if p.category == 'chest')
        self.assertEqual((chest.id, chest.name), (-101, '金质宝箱'))
        self.assertEqual((chest.map_x, chest.map_y, chest.world_y_alt), (1.0, 2.0, 50.0))

    def test_cache_hits_until_mtime_changes(self):
        collectibles_path = self.table_dir / 'collectibles_test_map.json'
        self.assertEqual(len(load_map_points('test_map', self.base)), 8)
        stat = collectibles_path.stat()
        doc = json.loads(collectibles_path.read_text(encoding='utf-8'))
        doc['items'].append({'id': 3, 'name': '新矿石', 'category': '矿石/岩石',
                             'map_x': 50.0, 'map_y': 60.0, 'world_y_alt': 99.0})
        collectibles_path.write_text(json.dumps(doc, ensure_ascii=False), encoding='utf-8')
        os.utime(collectibles_path, ns=(stat.st_atime_ns, stat.st_mtime_ns))
        # mtime 未变：仍返回缓存里的 8 个点，证明没有重新读盘
        self.assertEqual(len(load_map_points('test_map', self.base)), 8)
        # mtime 前移：缓存失效，重载出新增的第 9 个点
        os.utime(collectibles_path, ns=(stat.st_atime_ns, stat.st_mtime_ns + 5_000_000_000))
        reloaded = load_map_points('test_map', self.base)
        self.assertEqual(len(reloaded), 9)
        self.assertIn(3, {p.id for p in reloaded})

    def test_returned_list_is_a_copy_of_the_cache(self):
        first = load_map_points('test_map', self.base)
        first.clear()
        self.assertEqual(len(load_map_points('test_map', self.base)), 8)

    def test_damaged_json_is_skipped(self):
        path = self.table_dir / 'collectibles_test_map.json'
        stat = path.stat()
        path.write_text('{not valid json', encoding='utf-8')
        os.utime(path, ns=(stat.st_atime_ns, stat.st_mtime_ns + 5_000_000_000))
        points = load_map_points('test_map', self.base)  # 不抛错，只丢该表
        self.assertEqual(len(points), 6)
        self.assertNotIn('collectible', {p.category for p in points})


class MissingTableTests(unittest.TestCase):
    def test_one_missing_table_is_skipped(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            write_tables(base, include_collectibles=False)
            points = load_map_points('test_map', base)
            self.assertEqual(len(points), 6)
            self.assertEqual([p.category for p in points],
                             ['chest', 'dailyChest', 'collection', 'kiboPuzzle',
                              'exploreChallenge', 'egg'])

    def test_no_tables_at_all_returns_empty(self):
        with tempfile.TemporaryDirectory() as tmp:
            self.assertEqual(load_map_points('test_map', Path(tmp)), [])

    def test_unknown_map_and_blank_mid_return_empty(self):
        with tempfile.TemporaryDirectory() as tmp:
            base = Path(tmp)
            write_tables(base)
            self.assertEqual(load_map_points('no_such_map', base), [])
            self.assertEqual(load_map_points('', base), [])


class SelectTrackAnchorTests(unittest.TestCase):
    def test_picks_max_coverage(self):
        points = [point(1, 0, 0), point(2, 500, 0), point(3, 1000, 0)]
        route = [(0.0, 0.0), (50.0, 0.0), (200.0, 0.0)]
        choice = select_track_anchor(points, route, units_per_meter=1.0, max_range_m=100.0)
        self.assertIsNotNone(choice)
        self.assertEqual(choice.point.id, 1)
        self.assertAlmostEqual(choice.coverage_ratio, 2.0 / 3.0)
        self.assertAlmostEqual(choice.max_distance_m, 200.0)
        self.assertAlmostEqual(choice.mean_distance_m, 250.0 / 3.0)

    def test_equal_coverage_prefers_smaller_mean(self):
        route = [(0.0, 0.0), (100.0, 0.0), (1000.0, 0.0)]
        # 两点覆盖率都是 1/3；点 2 平均距离更小，与列表顺序无关
        for points in ([point(1, 10, 0), point(2, 100, 0)],
                       [point(2, 100, 0), point(1, 10, 0)]):
            choice = select_track_anchor(points, route, units_per_meter=1.0, max_range_m=20.0)
            self.assertEqual(choice.point.id, 2)
            self.assertAlmostEqual(choice.coverage_ratio, 1.0 / 3.0)
            self.assertAlmostEqual(choice.mean_distance_m, (100.0 + 0.0 + 900.0) / 3.0)

    def test_distance_uses_units_per_meter(self):
        points = [point(1, 0, 0)]
        route = [(0.0, 100.0)]
        at_upm2 = select_track_anchor(points, route, units_per_meter=2.0, max_range_m=75.0)
        at_upm1 = select_track_anchor(points, route, units_per_meter=1.0, max_range_m=75.0)
        self.assertAlmostEqual(at_upm2.max_distance_m, 50.0)
        self.assertAlmostEqual(at_upm2.mean_distance_m, 50.0)
        self.assertEqual(at_upm2.coverage_ratio, 1.0)
        self.assertAlmostEqual(at_upm1.max_distance_m, 100.0)
        self.assertAlmostEqual(at_upm1.mean_distance_m, 100.0)
        self.assertEqual(at_upm1.coverage_ratio, 0.0)

    def test_empty_inputs_return_none(self):
        p = point(1, 0, 0)
        self.assertIsNone(select_track_anchor([], [(0.0, 0.0)], units_per_meter=1.0))
        self.assertIsNone(select_track_anchor([p], [], units_per_meter=1.0))
        self.assertIsNone(select_track_anchor([], [], units_per_meter=1.0))
        self.assertIsNone(select_track_anchor(None, None, units_per_meter=1.0))

    def test_rejects_bad_units_per_meter(self):
        p = point(1, 0, 0)
        for bad in (0.0, -1.0, float('nan'), float('inf')):
            with self.assertRaises(ValueError):
                select_track_anchor([p], [(0.0, 0.0)], units_per_meter=bad)


class RealTableSmokeTests(unittest.TestCase):
    def test_felis_real_table(self):
        if not REAL_FELIS_TABLE.is_file():
            self.skipTest(f'本地基准表不存在：{REAL_FELIS_TABLE}')
        points = load_map_points('felis')
        self.assertGreater(len(points), 4000)
        self.assertTrue(all(math.isfinite(p.world_y_alt) for p in points))
        self.assertEqual({p.category for p in points},
                         {'collectible', 'chest', 'dailyChest', 'collection',
                          'kiboPuzzle', 'exploreChallenge', 'egg'})
        collectible = next(p for p in points if p.category == 'collectible')
        self.assertTrue(math.isfinite(collectible.map_x))
        self.assertTrue(math.isfinite(collectible.map_y))


class SyntheticCoverageReportTests(unittest.TestCase):
    def test_large_synthetic_coverage_report(self):
        """4500 候选 + 400 线路点：只打印合成场景覆盖率与耗时（真实路线文件不在仓库内）。"""
        points = [point(i, (i % 90) * 45.0, (i // 90) * 45.0) for i in range(4500)]
        route = [(i * 10.0, 10.0 + i * 5.0) for i in range(400)]
        started = time.perf_counter()
        choice = select_track_anchor(points, route, units_per_meter=3.2768, max_range_m=250.0)
        elapsed = time.perf_counter() - started
        self.assertIsNotNone(choice)
        print(f'\n[合成场景] 候选={len(points)} 线路点={len(route)} '
              f'最佳锚点={choice.point.id} 覆盖={choice.coverage_ratio:.3f} '
              f'mean={choice.mean_distance_m:.1f}m max={choice.max_distance_m:.1f}m '
              f'耗时={elapsed * 1000.0:.1f}ms')
        self.assertLess(elapsed, 2.0)


if __name__ == '__main__':
    unittest.main()