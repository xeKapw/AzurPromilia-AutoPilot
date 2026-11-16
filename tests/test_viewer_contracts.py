"""Offline viewer contracts. Every ViewerData instance uses a temporary root."""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from datetime import date
import json
import os
from pathlib import Path
from tempfile import TemporaryDirectory
import threading
import unittest
from unittest.mock import patch

from src.core.file_util import atomic_write_json
from viewer.cache import JsonFileCache
from viewer.data import ViewerData, kibo_cycle_start


def route(rid, x=0):
    return {'id': rid, 'name': 'current ' + rid,
            'waypoints': [{'id': 'a', 'x': x, 'y': 0}, {'id': 'b', 'x': x + 10, 'y': 10}]}


class ViewerContracts(unittest.TestCase):
    def setUp(self):
        self.temp = TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        for mid, name in [('felis', '弗利斯城邦'), ('other', 'Other')]:
            self.write(f'assets/map/{mid}.json', {'name': name, 'world_size': [4096, 4096],
                       'boundary': [[-2000, -2000], [2000, -2000], [2000, 2000], [-2000, 2000]]})
        self.write('configs/SpecialKiboScanTask.json', {'米↔单位换算': 1})
        self.viewer = ViewerData(root=self.root)

    def write(self, path, value):
        target = self.root / path
        atomic_write_json(target, value)
        return target

    def store(self, *routes):
        return self.write('special_kibo_outputs/patrol_routes.json', {'schema_version': 1, 'maps': {
            'felis': {'active_route_id': None, 'routes': {r['id']: r for r in routes}}}})

    def report(self, run='run', **extra):
        return self.write(f'checkpoints/short_full_patrol/{run}/summary.json', {
            'map_id': 'felis', 'status': 'stopped', 'trajectory': [{'kind': 'verified', 'x': 0, 'y': 0}],
            **extra})

    def discoveries(self, run='run', mid='felis'):
        self.report(run, map_id=mid)
        self.write(f'checkpoints/short_full_patrol/{run}/special_icons/sightings.json', {
            'map_id': mid, 'sightings': [{'id': 'special', 'first_seen': 1, 'last_seen': 2}]})
        self.write(f'checkpoints/short_full_patrol/{run}/eggs.json', {'eggs': [
            {'id': 'egg', 'first_seen': 1, 'last_seen': 2}]})

    def test_snapshots_survive_store_edit_and_delete(self):
        self.store(route('201'), route('202', 100))
        self.report(planned_routes=[{'route_id': 'generated-101', 'name': 'past',
                                    'waypoints': [{'x': 3, 'y': 4, 'altitude_seconds': .25}, [5, 6]]},
                                   {'id': '202', 'name': 'past two', 'waypoints': [[700, 800], [710, 810]]}],
                    planned_route=[{'route_id': '201', 'waypoints': 2}, {'route_id': '202', 'waypoints': 2}])
        first = self.viewer.state('felis', 'run')
        self.store(route('201', -900))
        second = self.viewer.state('felis', 'run')
        (self.root / 'special_kibo_outputs/patrol_routes.json').unlink()
        third = self.viewer.state('felis', 'run')
        self.assertEqual(first['planned_routes'], second['planned_routes'])
        self.assertEqual(first['planned_routes'], third['planned_routes'])
        self.assertEqual([r['route_id'] for r in third['planned_routes']], ['201', '202'])
        self.assertEqual(third['planned_routes'][0]['waypoints'][0]['altitude_seconds'], .25)
        self.assertEqual(third['planned_route'], [])  # Independent routes, no connecting leg.
        self.assertEqual(third['geometry_source'], 'report_snapshot')
        self.assertEqual(third['run_route_id'], '201')
        self.assertEqual(third['runs'][0]['route_summary'], '航线 201, 202')

    def test_metadata_only_fallback_is_current_not_historical(self):
        self.store(route('201', 700))
        self.report(planned_route=[{'route_id': 'generated-101', 'name': 'old', 'waypoints': 99}])
        state = self.viewer.state('felis')
        self.assertEqual(state['planned_routes'][0]['waypoints'][0]['x'], 700)
        self.assertEqual(state['geometry_source'], 'current_route_store')
        self.assertIn('非当时坐标', state['geometry_source_note'])
        self.store()
        state = self.viewer.state('felis')
        self.assertEqual(state['planned_routes'], [])
        self.assertEqual(state['missing_route_ids'], ['201'])
        self.assertIsNone(state['geometry_source'])

    def test_partial_snapshot_has_per_route_sources(self):
        self.store(route('201'), route('202', 400))
        self.report(planned_routes=[{'id': '201', 'waypoints': [[900, 900], [910, 910]]},
                                   {'route_id': '202', 'waypoints': 2}])
        state = self.viewer.state('felis')
        self.assertEqual([r['geometry_source'] for r in state['planned_routes']],
                         ['report_snapshot', 'current_route_store'])
        self.assertEqual(state['geometry_source'], 'mixed')
        self.assertEqual(state['planned_route'], [])

    def test_direct_mixed_points_win_over_edited_store(self):
        self.store(route('201', -500))
        self.report(route_source={'kind': 'edited', 'route_id': 'generated-101'},
                    planned_route=[{'x': 1, 'y': 2, 'point_id': 'historical'}, [3, 4]])
        state = self.viewer.state('felis')
        self.assertEqual(len(state['planned_routes']), 1)
        self.assertEqual(state['planned_routes'][0]['route_id'], '201')
        self.assertEqual([(p['x'], p['y']) for p in state['planned_route']], [(1, 2), (3, 4)])
        self.assertEqual(state['geometry_source'], 'report_snapshot')

    def test_direct_point_dict_and_array_only_reports(self):
        for plan, expected in [({'x': 7, 'y': 8}, [(7, 8)]),
                               ([[1, 2], {'x': 3, 'y': 4}], [(1, 2), (3, 4)])]:
            with self.subTest(plan=plan):
                self.report(planned_route=plan)
                state = self.viewer.state('felis')
                self.assertEqual([(p['x'], p['y']) for p in state['planned_route']], expected)
                self.assertEqual(state['geometry_source'], 'report_snapshot')

    def test_direct_points_with_route_ids_remain_separate(self):
        self.report(planned_route=[{'route_id': 'generated-101', 'x': 1, 'y': 2},
                                   {'route_id': '201', 'x': 3, 'y': 4},
                                   {'route_id': '202', 'x': 500, 'y': 600}])
        state = self.viewer.state('felis')
        self.assertEqual([len(g['waypoints']) for g in state['planned_routes']], [2, 1])
        self.assertEqual(state['planned_route'], [])

    def test_old_report_spatial_inference_marked_without_invented_snapshot(self):
        self.store(route('201', 0), route('202', 800))
        self.report()
        state = self.viewer.state('felis')
        self.assertEqual([r['route_id'] for r in state['planned_routes']], ['201'])
        self.assertEqual(state['geometry_source'], 'spatial_inference')
        self.assertIn('非当时坐标', state['geometry_source_note'])
        self.store()
        state = self.viewer.state('felis')
        self.assertEqual(state['planned_routes'], [])
        self.assertIsNone(state['geometry_source'])

    def test_snapshot_without_id_is_not_replaced_by_spatial_guess(self):
        self.store(route('201'))
        self.report(planned_routes=[{'name': 'anonymous historical', 'waypoints': [[99, 98], [97, 96]]}])
        state = self.viewer.state('felis')
        self.assertEqual(len(state['planned_routes']), 1)
        self.assertEqual(state['geometry_source'], 'report_snapshot')
        self.assertEqual(state['planned_route'][0]['x'], 99)

    def test_summary_same_path_replacement_and_deleted_history(self):
        path = self.report(planned_route=[[1, 2], [3, 4]])
        self.assertEqual(self.viewer.state('felis')['planned_route'][0]['x'], 1)
        previous = path.stat()
        self.report(planned_route=[[9, 2], [3, 4]])
        os.utime(path, ns=(previous.st_atime_ns, previous.st_mtime_ns + 1_000_000))
        self.assertEqual(self.viewer.state('felis')['planned_route'][0]['x'], 9)
        path.unlink()
        self.assertEqual(self.viewer.state('felis')['runs'], [])
        with self.assertRaisesRegex(ValueError, '没有这个巡航记录 ID'):
            self.viewer.state('felis', 'run')

    def test_map_filters_alias_and_context_fallback_are_not_cached(self):
        self.discoveries('felis_run', '弗利斯')
        self.discoveries('other_run', 'other')
        self.report('context', map_id=None, observations=[
            {'measurement': {'context': {'map_id': 'other'}, 'verified': True, 'position': [1, 2]}}])
        self.assertEqual(len(self.viewer.state('felis')['runs']), 1)
        self.assertEqual(len(self.viewer.state('other')['runs']), 2)
        self.assertEqual(self.viewer.all_sightings('felis')['count'], 1)
        self.assertEqual(self.viewer.all_sightings('other')['count'], 1)
        self.assertEqual(self.viewer.all_eggs('felis')['count'], 1)
        self.assertEqual(self.viewer.all_eggs('other')['count'], 1)
        self.assertEqual(self.viewer.state('felis')['run_id'], 'felis_run')

    def test_sighting_and_egg_replacement_invalidates_views(self):
        self.discoveries()
        self.assertEqual(self.viewer.all_sightings('felis')['count'], 1)
        self.assertEqual(self.viewer.all_eggs('felis')['count'], 1)
        self.write('checkpoints/short_full_patrol/run/special_icons/sightings.json', {'map_id': 'felis', 'sightings': []})
        self.write('checkpoints/short_full_patrol/run/eggs.json', {'eggs': []})
        self.assertEqual(self.viewer.all_sightings('felis')['count'], 0)
        self.assertEqual(self.viewer.all_eggs('felis')['count'], 0)

    def test_dismiss_restore_no_cached_mutable_state_or_cross_map_clear(self):
        self.discoveries()
        self.discoveries('other_run', 'other')
        for kind, getter, key in [('sightings', self.viewer.all_sightings, 'sightings'),
                                  ('eggs', self.viewer.all_eggs, 'records')]:
            with self.subTest(kind=kind):
                before = getter('felis')
                before[key][0]['raw_record']['id'] = 'consumer mutation'
                hidden = self.viewer.dismiss('felis', kind, 'dismiss')
                self.assertEqual(hidden['active_count'], 0)
                self.assertEqual(hidden['dismissed_count'], 1)
                self.assertEqual(getter('other')['active_count'], 1)
                restored = self.viewer.dismiss('felis', kind, 'restore')
                self.assertEqual(restored['active_count'], 1)
                self.assertFalse(restored[key][0]['dismissed'])
                self.assertNotEqual(restored[key][0]['raw_record']['id'], 'consumer mutation')
        reopened = ViewerData(root=self.root)
        self.assertEqual(reopened.all_sightings('felis')['dismissed_count'], 0)
        self.assertEqual(reopened.all_eggs('felis')['dismissed_count'], 0)

    def test_explicit_dismiss_restore_rejects_cross_map_refs(self):
        self.discoveries()
        self.discoveries('other_run', 'other')
        for kind, getter, key in [('sightings', self.viewer.all_sightings, 'sightings'),
                                  ('eggs', self.viewer.all_eggs, 'records')]:
            refs = [record['ref'] for record in getter('other')[key]]
            before = {p.relative_to(self.root): p.read_bytes() for p in self.root.rglob('*') if p.is_file()}
            for action in ('dismiss', 'restore'):
                with self.assertRaisesRegex(ValueError, '当前地图'):
                    self.viewer.dismiss('felis', kind, action, refs)
            self.assertEqual({p.relative_to(self.root): p.read_bytes() for p in self.root.rglob('*') if p.is_file()}, before)

    def test_atomic_dismiss_failure_is_visible_and_memory_rolled_back(self):
        self.discoveries()
        with patch('viewer.data.atomic_write_json', side_effect=OSError('disk full')):
            with self.assertRaisesRegex(OSError, 'disk full'):
                self.viewer.dismiss('felis', 'sightings', 'dismiss')
        self.assertEqual(self.viewer.all_sightings('felis')['active_count'], 1)
        self.viewer.dismiss('felis', 'sightings', 'dismiss')
        with patch('viewer.data.atomic_write_json', side_effect=OSError('disk full')):
            with self.assertRaises(OSError):
                self.viewer.dismiss('felis', 'sightings', 'restore')
        self.assertEqual(self.viewer.all_sightings('felis')['active_count'], 0)
        self.assertEqual(list((self.root / 'special_kibo_outputs').glob('*.tmp')), [])

    def test_classification_sidecar_replacement_is_live(self):
        self.discoveries()
        self.viewer.all_sightings('felis')
        self.write('checkpoints/short_full_patrol/run/special_icons/classifications.json', {
            'schema': 1, 'records': {'special': {'classification': 'egg'}}})
        self.assertEqual(self.viewer.all_sightings('felis')['active_count'], 0)
        self.assertEqual(self.viewer.all_eggs('felis')['count'], 2)
        (self.root / 'checkpoints/short_full_patrol/run/special_icons/classifications.json').unlink()
        self.assertEqual(self.viewer.all_sightings('felis')['active_count'], 1)
        self.assertEqual(self.viewer.all_eggs('felis')['count'], 1)

    def test_history_current_day_and_units_recomputed_after_cache_hits(self):
        days = {'2026-10-08': {'felis': {'daily-scan45-v3-units-1': {'confirmed': {'old': {}}}}},
                '2026-10-09': {'felis': {'daily-scan45-v3-units-1': {'confirmed': {'new': {}}},
                                        'daily-scan45-v3-units-2': {'confirmed': {'scaled': {}}}}}}
        self.write('special_kibo_outputs/daily_patrol.json', {'days': days})
        # 游戏日由 kibo_day（北京时间 04:00 分界）决定，不再是本机 date.today()。
        with patch('viewer.data.kibo_day') as clock:
            clock.return_value = date(2026, 10, 8)
            self.assertEqual(list(self.viewer.state('felis')['visited']), ['old'])
            clock.return_value = date(2026, 10, 9)
            self.assertEqual(list(self.viewer.state('felis')['visited']), ['new'])
            self.write('configs/SpecialKiboScanTask.json', {'米↔单位换算': 2})
            state = self.viewer.state('felis')
            self.assertEqual(list(state['visited']), ['scaled'])
            self.assertEqual(state['coverage']['radius_units'], 90)
            days['2026-10-09']['felis']['daily-scan45-v3-units-2']['confirmed']['added'] = {}
            self.write('special_kibo_outputs/daily_patrol.json', {'days': days})
            state = self.viewer.state('felis')
            self.assertEqual(state['history']['2026-10-09'], 3)
            self.assertEqual(set(state['visited']), {'scaled', 'added'})
        self.assertEqual(kibo_cycle_start(71999), -14400)
        self.assertEqual(kibo_cycle_start(72000), 72000)

    def test_126_report_poll_cache_counts(self):
        for i in range(126):
            self.report(f'run-{i:03}', map_id='felis' if i % 2 == 0 else 'other')
            self.write(f'checkpoints/short_full_patrol/run-{i:03}/eggs.json', {'eggs': [{'id': i}]})
        self.viewer.state('felis')
        self.assertEqual(self.viewer._report_cache.info()['parses'], 126)
        self.assertEqual(self.viewer.json_cache.info()['parses'], 2)  # 所选summary + config。
        self.viewer.all_eggs('felis')
        self.viewer.all_sightings('felis')
        parsed = self.viewer.json_cache.info()['parses']
        self.assertEqual(parsed, 128)  # 126份egg；地图归属复用小索引。
        for mid in ['other', 'felis', 'other']:
            self.assertEqual(len(self.viewer.state(mid)['runs']), 63)
            self.assertEqual(self.viewer.all_eggs(mid)['count'], 63)
            self.viewer.all_sightings(mid)
        self.assertEqual(self.viewer.json_cache.info()['parses'], parsed + 1)  # 首次选中另一地图。
        self.assertEqual(self.viewer._report_cache.info()['parses'], 126)
        self.assertEqual(self.viewer._report_cache.info()['hits'], 7 * 126)

    def test_report_history_larger_than_cache_keeps_live_track_and_result_fresh(self):
        # 历史体积超过完整JSON缓存，不能每秒循环逐出再解析所有报告。
        self.viewer.json_cache.max_bytes = 16 * 1024
        paths = []
        for i in range(8):
            path = self.report(f'history-{i}', map_id='other' if i == 7 else 'felis',
                finalized=True, finished_at=f'2026-11-04T12:0{i}:00+00:00',
                planned_routes=[{'route_id': 'generated-101', 'waypoints': 2}],
                events=['证据' * 4096])
            os.utime(path, (1_800_000_000 + i, 1_800_000_000 + i))
            paths.append(path)
        # 最旧mtime却有最新终态，不能按mtime提前停止；未知终态也必须保留。
        self.report('history-0', finalized=True, status='new unrecognized terminal',
                    finished_at='2026-11-04T13:00:00+00:00', events=['证据' * 4096])
        os.utime(paths[0], (1_800_000_000, 1_800_000_000))
        live = self.report('live', map_id=None, finalized=False, status='running',
            observations=[{'measurement': {'context': {'map_id': '弗利斯'}}}],
            trajectory=[{'kind': 'estimated', 'x': 42, 'y': 3}], events=['证据' * 2048])
        os.utime(live, (1_800_000_006.5, 1_800_000_006.5))
        before = {p: p.read_bytes() for p in [*paths, live]}
        state = self.viewer.state('felis')
        self.assertEqual((state['run_id'], state['trajectory'][0]['x']), ('live', 42))
        result = self.viewer.last_result('felis')['result']
        self.assertEqual((result['run_id'], result['outcome']), ('history-0', 'unknown'))
        state['trajectory'][0]['x'] = -1
        result['route_ids'].append('bad consumer mutation')
        original_read = Path.read_text

        def no_history_parse(path, *args, **kwargs):
            self.assertNotEqual(path.name, 'summary.json', '稳定版本不应重复读取历史summary')
            return original_read(path, *args, **kwargs)

        with patch.object(Path, 'read_text', no_history_parse):
            self.assertEqual(self.viewer.state('felis')['trajectory'][0]['x'], 42)
            self.assertNotIn('bad consumer mutation', self.viewer.last_result('felis')['result']['route_ids'])
            self.assertEqual(len(self.viewer.report_index('felis')['runs']), 8)
        self.assertLess(self.viewer._report_cache.info()['bytes'], self.viewer.json_cache.max_bytes)
        self.assertEqual({p: p.read_bytes() for p in before}, before)
        # 同路径原子替换立即生效，删除不会留下旧列表或终态。
        self.report('live', finalized=True, status='stopped', finished_at='2026-11-04T14:00:00+00:00',
                    trajectory=[{'kind': 'estimated', 'x': 84, 'y': 3}])
        os.utime(live, (1_800_000_008, 1_800_000_008))
        self.assertEqual(self.viewer.state('felis')['trajectory'][0]['x'], 84)
        self.assertEqual(self.viewer.last_result('felis')['result']['run_id'], 'live')
        live.unlink()
        self.assertNotIn('live', [row['id'] for row in self.viewer.report_index('felis')['runs']])
        self.assertEqual(self.viewer.last_result('felis')['result']['run_id'], 'history-0')

    def test_map_image_path_and_same_path_file_version_remain_live(self):
        definition = {'name': '弗利斯城邦', 'world_size': [4096, 4096],
                      'boundary': [[-2000, -2000], [2000, -2000], [2000, 2000], [-2000, 2000]],
                      'base_image': 'synthetic.png'}
        from PIL import Image

        def payload():
            return next(m for m in self.viewer.map_payload()['maps'] if m['id'] == 'felis')

        # Tiny generated PNGs, never game assets or licensed source material.
        image = self.root / 'assets/map/synthetic.png'
        Image.new('RGB', (2, 2), 'red').save(image)
        self.write('assets/map/felis.json', definition)
        self.viewer.reload_maps()
        before = payload()
        self.assertIsNotNone(before['image_version'])
        Image.new('RGB', (3, 4), 'green').save(image)
        after = payload()
        self.assertEqual(before['image_path'], after['image_path'])
        self.assertNotEqual(before['image_version'], after['image_version'])
        replacement = self.root / 'assets/map/alternate.png'
        Image.new('RGB', (2, 3), 'blue').save(replacement)
        self.write('assets/map/felis.json', {**definition, 'base_image': 'alternate.png'})
        self.viewer.reload_maps()
        current = payload()
        self.assertEqual(current['image_path'], str(replacement.resolve()))
        self.assertNotEqual(current['image_version'][0], before['image_version'][0])
        replacement.unlink()
        self.assertIsNone(payload()['image_version'])

    def test_sprout_ids_preserve_native_101_and_normalize_old_221(self):
        self.write('assets/map/sprout_valley.json', {'name': '新芽山谷', 'world_size': [4096, 4096],
                   'boundary': [[-2000, -2000], [2000, -2000], [2000, 2000], [-2000, 2000]]})
        self.viewer.reload_maps()
        self.write('special_kibo_outputs/patrol_routes.json', {'schema_version': 1, 'maps': {
            'sprout_valley': {'active_route_id': None, 'routes': {'101': route('101', 300)}}}})
        for raw_id in ['101', 'generated-101', 'generated-221']:
            with self.subTest(raw_id=raw_id):
                self.report(map_id='sprout_valley', planned_routes=[{'route_id': raw_id, 'waypoints': 2}])
                state = self.viewer.state('sprout_valley')
                self.assertEqual(state['planned_routes'][0]['route_id'], '101')
                self.assertEqual(state['geometry_source'], 'current_route_store')
                self.report(map_id='sprout_valley', planned_routes=[{'route_id': raw_id,
                            'waypoints': [[9, 8], [7, 6]]}])
                state = self.viewer.state('sprout_valley')
                self.assertEqual(state['planned_routes'][0]['route_id'], '101')
                self.assertEqual(state['geometry_source'], 'report_snapshot')
                self.assertEqual(state['planned_route'][0]['x'], 9)

    def test_baseline_uses_shared_atomic_writer_and_never_overwrites_existing(self):
        self.store(route('201'))
        with patch('viewer.data.atomic_write_json', wraps=atomic_write_json) as writer:
            self.viewer._ensure_route_baseline()
        baseline = self.root / 'special_kibo_outputs/patrol_routes_baseline.json'
        writer.assert_called_once()
        self.assertEqual(writer.call_args.args[0], baseline)
        original = baseline.read_bytes()
        self.store(route('201', 900))
        self.viewer._ensure_route_baseline()
        self.assertEqual(baseline.read_bytes(), original)
        self.assertEqual(list(baseline.parent.glob('*.tmp')), [])

    def test_concurrent_viewer_polls_use_one_parse_per_version(self):
        self.discoveries()
        barrier = threading.Barrier(12)

        def poll(_):
            barrier.wait()
            state = self.viewer.state('felis')
            sightings = self.viewer.all_sightings('felis')
            eggs = self.viewer.all_eggs('felis')
            return state['run_id'], sightings['count'], eggs['count']

        with ThreadPoolExecutor(max_workers=12) as pool:
            results = list(pool.map(poll, range(12)))
        self.assertEqual(results, [('run', 1, 1)] * 12)
        self.assertEqual(self.viewer.json_cache.info()['parses'], 4)


class JsonCacheContracts(unittest.TestCase):
    def setUp(self):
        self.temp = TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.cache = JsonFileCache()

    def test_version_path_mtime_size_replacement_deletion_and_copy(self):
        path = self.root / 'same.json'
        atomic_write_json(path, {'items': [1]})
        original = path.stat()
        self.cache.read(path)['items'].append(99)
        self.assertEqual(self.cache.read(path), {'items': [1]})
        self.assertEqual(self.cache.info()['parses'], 1)
        atomic_write_json(path, {'items': [2]})
        os.utime(path, ns=(original.st_atime_ns, original.st_mtime_ns))  # Same-size atomic replacement.
        self.assertEqual(self.cache.read(path), {'items': [2]})
        self.assertEqual(self.cache.info()['parses'], 2)
        path.write_text(json.dumps({'items': [33333]}), encoding='utf-8')
        os.utime(path, ns=(original.st_atime_ns, original.st_mtime_ns))
        self.assertEqual(self.cache.read(path), {'items': [33333]})  # Size invalidates too.
        other = self.root / 'other.json'
        atomic_write_json(other, {'items': [4]})
        self.assertEqual(self.cache.read(other), {'items': [4]})
        path.unlink()
        self.assertEqual(self.cache.read(path, []), [])
        atomic_write_json(path, {'items': [5]})
        self.assertEqual(self.cache.read(path), {'items': [5]})

    def test_cache_bounded_and_bad_json_not_retained(self):
        cache = JsonFileCache(max_entries=1, max_bytes=1024)
        a, b = self.root / 'a.json', self.root / 'b.json'
        atomic_write_json(a, {'a': 1})
        atomic_write_json(b, {'b': 1})
        cache.read(a)
        cache.read(b)
        self.assertEqual(cache.info()['entries'], 1)
        cache.read(a)
        self.assertEqual(cache.info()['parses'], 3)
        a.write_text('{bad', encoding='utf-8')
        with self.assertRaises(ValueError):
            cache.read(a)
        atomic_write_json(a, {'fixed': True})
        self.assertEqual(cache.read(a), {'fixed': True})

    def test_same_file_concurrency_returns_independent_values(self):
        path = self.root / 'parallel.json'
        atomic_write_json(path, {'items': [1]})
        barrier = threading.Barrier(16)

        def read(i):
            barrier.wait()
            data = self.cache.read(path)
            data['items'].append(i)
            return data

        with ThreadPoolExecutor(max_workers=16) as pool:
            results = list(pool.map(read, range(16)))
        self.assertTrue(all(len(v['items']) == 2 for v in results))
        self.assertEqual(self.cache.read(path), {'items': [1]})
        self.assertEqual(self.cache.info()['parses'], 1)


if __name__ == '__main__':
    unittest.main()
