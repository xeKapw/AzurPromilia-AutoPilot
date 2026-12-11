"""Service tests use synthetic summaries and isolated temporary data roots only."""
from copy import deepcopy
import io
import json
import os
from pathlib import Path
from tempfile import TemporaryDirectory
import threading
from types import SimpleNamespace
import unittest
from unittest.mock import patch

from skibo import egg_thief as service
from src.map.fixed_sites import COVERAGE, PROJECTION, load_fixed_sites
from tests.test_egg_thief_plan import UNITS, fixture, write_json


class ServiceTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(TemporaryDirectory()))
        self.world, _ = fixture(self.root)
        self.now = 1796850000.
        self.clock = self.enterContext(patch.object(service.time, 'time', return_value=self.now))
        self.cycle = service.kibo_cycle_start(self.now)
        self.catalog_path = self.root / 'assets/map/fixed_sites/sprout_valley.json'
        self.sites = [self.site('site-1', 1, -30), self.site('site-2', 2, 30)]
        self.save_catalog()
        self.backend = service.EggThiefService(self.root)
        self.rows = [self.row('site-1', 0), self.row('site-2', 1)]
        self.summary = dict(map_id='sprout_valley', records=self.rows, groups=[])

    def site(self, identity, source_id, x):
        x *= UNITS
        return dict(site_id=identity, source_id=source_id, kind='egg', name=identity,
                    position=[x, 0.], source_pixel=[x + 4096, 4096],
                    source_world=[x / UNITS, 111.5, 0], icon=None, category=[5, 3])

    def save_catalog(self):
        write_json(self.catalog_path, dict(schema=1, map_id='sprout_valley',
            source=dict(url='https://example.com/catalog', sha256='a' * 64, version='0.3.0', acquired_at='2026-12-10'),
            projection=dict(PROJECTION), coverage=COVERAGE, sites=self.sites))

    def row(self, site_id, index, **changes):
        site = next(s for s in self.sites if s['site_id'] == site_id)
        row = dict(map_id='sprout_valley', ref=f'run:egg:{index}', run_id='run', record_index=index,
            discovery_state='located', last_seen=self.now - 1, position=list(site['position']),
            position_allowed=True, position_source='coordinate_anchor', position_gate={'eligible': True},
            classification='egg', raw_record=dict(id=f'raw-{index}', map_id='sprout_valley',
                source='minimap', classification='egg', last_seen=self.now - 1, first_seen=self.cycle - 100))
        row.update(changes)
        return row

    def candidates(self, **kwargs):
        return self.backend.candidates(self.world, self.summary, now=self.now, **kwargs)

    def preview(self, *, ids=None, config=None, backend=None):
        backend = backend or self.backend
        if ids is None:
            ids = [i['target_id'] for i in backend.candidates(self.world, self.summary, now=self.now)['items'] if i['eligible']]
        return backend.preview(self.world, self.summary, ids, config=config, now=self.now)

    def claim(self, plan, *, config=None, backend=None):
        return (backend or self.backend).claim(plan['plan_id'], self.world, self.summary, config=config, now=self.now)

    def files(self):
        return {str(p.relative_to(self.root)): p.read_bytes() for p in self.root.rglob('*') if p.is_file()}

    def test_refresh_clock_is_project_beijing_four_am(self):
        self.assertEqual(service.kibo_cycle_start(72000 - .01), -14400)
        self.assertEqual(service.kibo_cycle_start(72000), 72000)

    def test_filters_actual_last_seen_before_deduplicating_and_never_uses_groups(self):
        old = deepcopy(self.rows[0])
        old['ref'] = 'old:egg:0'
        old['raw_record']['last_seen'] = self.cycle - 1
        old['last_seen'] = self.now
        self.summary['records'] = [old, self.rows[0], self.row('site-1', 9)]
        self.summary['groups'] = [dict(position=self.sites[1]['position'], last_seen=self.now,
                                      members=[self.rows[1]], fixed_site_id='site-2')]
        result = self.candidates()
        self.assertEqual(len(result['items']), 1)
        item = result['items'][0]
        self.assertEqual(item['site_id'], 'site-1')
        self.assertEqual(item['source_refs'], ['run:egg:0', 'run:egg:9'])
        self.assertEqual(item['z'], 111.5)  # Unity Y is altitude, not source_world[2].
        self.assertTrue(item['eligible'])
        self.assertEqual(item['target_id'], f'sprout_valley:{int(self.cycle)}:site-1')
        self.summary['records'] = [old]
        self.assertEqual(self.candidates()['items'], [])

    def test_default_confirmed_and_opt_in_suspected(self):
        self.rows[1]['discovery_state'] = 'pending'
        self.rows[1]['raw_record']['suspected'] = True
        self.assertEqual(len(self.candidates()['items']), 1)
        items = self.candidates(include_suspected=True)['items']
        self.assertEqual(len(items), 2)
        self.assertFalse(items[1]['confirmed'])
        self.assertTrue(items[1]['eligible'])

    def test_dismissed_classification_vanished_and_foreign_map_are_excluded(self):
        for flag in ('dismissed', 'classification_excluded', 'vanished'):
            with self.subTest(flag=flag):
                self.rows[0][flag] = True
                self.assertEqual(len(self.candidates()['items']), 1)
                del self.rows[0][flag]
        self.rows[0]['raw_record']['map_id'] = 'felis'
        self.assertEqual(len(self.candidates()['items']), 1)
        self.rows[0]['raw_record']['map_id'] = 'sprout_valley'
        self.rows[0]['classification'] = 'puzzle'
        self.assertEqual(len(self.candidates()['items']), 1)

    def test_vanished_sidecar_is_read_and_recent_reappearance_is_allowed(self):
        write_json(self.root / 'special_kibo_outputs/egg_vanished.json', dict(schema_version=1,
            maps={'sprout_valley': [dict(x=self.sites[0]['position'][0], y=0, vanished_at=self.now)]}))
        self.assertEqual(len(self.candidates()['items']), 1)
        self.rows[0]['raw_record']['last_seen'] = self.now
        self.assertEqual(len(self.candidates()['items']), 2)

    def test_region_and_multisite_binding_cannot_promote_highest_score_site(self):
        for binding in (dict(status='region_merged', site_id='site-1', total_candidates=2),
                        dict(status='associated', site_id='site-1', total_candidates=2),
                        dict(status='associated', site_id='site-1', region_site_ids=['site-1', 'site-2'])):
            with self.subTest(binding=binding):
                self.rows[0]['fixed_site_id'] = 'site-1'
                self.rows[0]['raw_record']['fixed_site_binding'] = binding
                item = next(i for i in self.candidates()['items'] if i['source_refs'] == ['run:egg:0'])
                self.assertFalse(item['eligible'])
                self.assertIsNone(item['site_id'])
                self.assertIn(item['reason'], ('region_merged', 'multiple_sites'))

    def test_trusted_xy_requires_single_catalog_site_and_bare_site_id_is_not_proof(self):
        self.rows[0]['position_allowed'] = False
        self.rows[0]['fixed_site_id'] = 'site-1'
        first = next(i for i in self.candidates()['items'] if 'run:egg:0' in i['source_refs'])
        self.assertFalse(first['eligible'])
        self.rows[0]['position_allowed'] = True
        self.sites.append(self.site('nearby', 3, -29))
        self.save_catalog()
        first = next(i for i in self.candidates()['items'] if 'run:egg:0' in i['source_refs'])
        self.assertEqual(first['reason'], 'multiple_sites')
        self.assertFalse(first['eligible'])

    def bind_row(self, *, bearing=False):
        catalog = load_fixed_sites(self.root, 'sprout_valley')
        binder = service.SiteBinder(catalog, map_id='sprout_valley', units_per_meter=UNITS,
                                    max_range_m=110., discover_m=50.)
        for index in range(2):
            captured = 100. + index * .25
            binding = binder.observe('egg', center=[214.5 if bearing else 186.9, 123.],
                frame_size=[1920, 1080], frame_id=index, captured_at=captured,
                observation_time=self.now - 1.25 + index * .25,
                context=['run', 'route', 'sprout_valley'], now=captured + .1, track_id='egg',
                pose_evidence=dict(position=[self.sites[0]['position'][0] - (80 if bearing else 30) * UNITS, 0.],
                    stamp=captured, frame_id=index, source='minimap_sift', uncertainty_units=UNITS,
                    absolute_verified=False, north_up=True))
        self.assertEqual(binding['status'], 'catalog_associated')
        source = binding['source_evidence'][-1]
        self.rows[0].update(position_source='fixed_site_catalog', position_allowed=True)
        self.rows[0]['raw_record'].update(run_id='run', route_id='route', fixed_site_binding=binding,
            last_seen=source['observation_time'], capture_timestamp=source['captured_at'],
            frame_id=source['frame_id'], icon=dict(center=source['center']), frame_size=source['frame_size'])
        self.assertIsNotNone(service.qualified_site_binding(self.rows[0]['raw_record'], UNITS))
        self.assertNotEqual(binding['catalog_fingerprint'], catalog['fingerprint'])
        return binding

    def test_replayed_binding_uses_original_frames_with_derived_fingerprint(self):
        for bearing in (False, True):
            with self.subTest(bearing=bearing):
                binding = self.bind_row(bearing=bearing)
                before = deepcopy(binding)
                item = next(i for i in self.candidates()['items'] if 'run:egg:0' in i['source_refs'])
                self.assertTrue(item['eligible'])
                self.assertEqual(item['site_id'], 'site-1')
                self.assertEqual(item['reason'], 'qualified_site_binding')
                self.assertEqual(binding, before)

    def test_replayed_binding_rechecks_added_competitor_in_current_catalog(self):
        self.bind_row()
        self.sites.append(self.site('nearby', 3, -29))
        self.save_catalog()
        item = next(i for i in self.candidates()['items'] if 'run:egg:0' in i['source_refs'])
        self.assertFalse(item['eligible'])
        self.assertIsNone(item['site_id'])

    def test_replayed_binding_rejects_changed_site_and_tampered_source_frame(self):
        binding = self.bind_row()
        binding['source_evidence'][0]['pose']['frame_id'] = 'other'
        item = next(i for i in self.candidates()['items'] if 'run:egg:0' in i['source_refs'])
        self.assertFalse(item['eligible'])
        self.bind_row()
        self.sites[0] = self.site('site-1', 1, -90)
        self.save_catalog()
        item = next(i for i in self.candidates()['items'] if 'run:egg:0' in i['source_refs'])
        self.assertFalse(item['eligible'])
        self.assertIsNone(item['site_id'])

    def test_candidates_preview_status_and_results_are_read_only(self):
        before = self.files()
        self.assertEqual(self.backend.status()['status'], 'idle')
        self.backend.results('sprout_valley', now=self.now)
        self.candidates()
        self.preview()
        self.assertEqual(before, self.files())
        self.assertFalse((self.root / 'special_kibo_outputs/egg_thief').exists())

    def test_selection_rejects_duplicate_arbitrary_coordinate_foreign_and_old_ids(self):
        identity = self.candidates()['items'][0]['target_id']
        for ids in ([identity, identity], [[1, 2]], ['felis:0:any'], [f'sprout_valley:{int(self.cycle) - 86400}:site-1']):
            with self.subTest(ids=ids), self.assertRaises(ValueError):
                self.preview(ids=ids)

    def test_claim_preparing_with_frozen_config_and_only_chosen_plan_saved(self):
        candidates = self.candidates()
        config = {'__egg_thief_map_revision': 'v1', 'flight_speed_mps': 10.}
        plan = self.preview(ids=[candidates['items'][0]['target_id']], config=config)
        expected = deepcopy(plan)
        plan['targets'][0]['z'] = 9999
        plan['config']['flight_speed_mps'] = 9999
        run = self.claim(plan, config=config)
        self.assertEqual(run.snapshot()['status'], 'preparing')
        self.assertEqual(run.plan, expected)
        self.assertEqual(run.snapshot()['total'], 1)
        manifest = json.loads(next((self.root / 'special_kibo_outputs/egg_thief/runs').glob('*.json')).read_text())
        self.assertEqual(len(manifest['plan']['targets']), 1)
        self.assertEqual(len(manifest['plan']['legs']), 1)
        self.assertFalse((self.root / f'special_kibo_outputs/egg_thief/sprout_valley/{int(self.cycle)}.json').exists())
        before = self.files()
        self.backend.status()
        run.snapshot()
        self.assertEqual(before, self.files())
        run.finish('cancelled', 'launch_rejected')
        self.assertEqual(self.backend.results('sprout_valley', now=self.now)['items'], [])

    def test_claim_revalidates_config_map_catalog_and_targets(self):
        plan = self.preview(config={'__egg_thief_map_revision': 'v1'})
        with self.assertRaisesRegex(ValueError, 'plan_config_changed'):
            self.claim(plan, config={'__egg_thief_map_revision': 'v2'})
        plan = self.preview()
        self.world['holes'] = [[[-10, 100], [10, 100], [10, 110], [-10, 110]]]
        with self.assertRaisesRegex(ValueError, 'plan_map_changed'):
            self.claim(plan)
        self.world['holes'] = []
        plan = self.preview()
        self.sites[0]['source_world'][1] += 1
        self.save_catalog()
        with self.assertRaisesRegex(ValueError, 'plan_catalog_changed'):
            self.claim(plan)
        plan = self.preview()
        self.rows[0]['dismissed'] = True
        with self.assertRaisesRegex(ValueError, 'plan_targets_changed'):
            self.claim(plan)

    def test_claim_rejects_expiry_and_consumed_plan_cache_is_bounded(self):
        plan = self.preview()
        with self.assertRaisesRegex(ValueError, 'expired'):
            self.backend.claim(plan['plan_id'], self.world, self.summary, now=plan['expires_at'])
        old = self.preview()
        for _ in range(service.MAX_CACHED_PLANS + 1):
            self.preview()
        self.assertLessEqual(len(self.backend._plans), service.MAX_CACHED_PLANS)
        with self.assertRaisesRegex(ValueError, 'expired'):
            self.claim(old)
        latest = self.preview()
        run = self.claim(latest)
        run.finish('cancelled')
        with self.assertRaisesRegex(ValueError, 'expired'):
            self.claim(latest)

    def test_concurrent_services_claim_only_one_run_per_root(self):
        other = service.EggThiefService(self.root)
        plans = [self.preview(), self.preview(backend=other)]
        barrier = threading.Barrier(2)
        outputs = []
        def claim(backend, planned):
            barrier.wait()
            try:
                outputs.append(backend.claim(planned['plan_id'], self.world, self.summary, now=self.now))
            except service.EggThiefError as exc:
                outputs.append(exc.reason_code)
        threads = [threading.Thread(target=claim, args=(backend, planned))
                   for backend, planned in zip((self.backend, other), plans)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join(5)
            self.assertFalse(thread.is_alive())
        self.assertEqual(outputs.count('run_active'), 1)
        next(v for v in outputs if not isinstance(v, str)).finish('cancelled')

    def test_skip_is_bound_to_current_run_target_attempt_and_never_next_target(self):
        run = self.claim(self.preview())
        one, two = run.plan['targets']
        run.set_phase('teleporting', one['target_id'], 'attempt-1')
        for args in (('wrong', one['target_id'], 'attempt-1'),
                     (run.run_id, two['target_id'], 'attempt-1'),
                     (run.run_id, one['target_id'], 'old-attempt')):
            with self.assertRaisesRegex(ValueError, 'stale_skip_identity'):
                self.backend.skip(*args)
        self.backend.skip(run.run_id, one['target_id'], 'attempt-1')
        self.assertTrue(run.should_skip(one['target_id']))
        self.assertFalse(run.should_skip(two['target_id']))
        run.record_result(one, 'skipped', 'user_skip')
        run.set_phase('climbing', two['target_id'], 'attempt-2')
        self.assertFalse(run.should_skip(two['target_id']))
        with self.assertRaisesRegex(ValueError, 'stale_skip_identity'):
            self.backend.skip(run.run_id, one['target_id'], 'attempt-1')
        run.cancel()
        run.finish('cancelled')
        results = self.backend.results('sprout_valley', now=self.now)
        self.assertEqual(len(results['items']), 1)
        self.assertEqual(results['items'][0]['status'], 'skipped')
        self.assertEqual(run.snapshot()['failed_count'], 0)

    def test_success_failure_survive_rescan_and_failed_explicit_retry(self):
        run = self.claim(self.preview())
        one, two = run.plan['targets']
        run.set_phase('gathering', one['target_id'], 'one')
        run.record_result(one, 'success', 'evidence_ok', evidence={'gathered': True})
        run.set_phase('flying', two['target_id'], 'two')
        run.record_result(two, 'failed', 'flight_failed')
        run.finish('completed')
        self.assertEqual(run.snapshot()['success_count'], 1)
        self.assertEqual(run.snapshot()['failed_count'], 1)
        self.assertEqual(run.snapshot()['results_revision'], 2)
        for i, row in enumerate(self.rows):
            row['ref'] = f'new:egg:{i}'
        items = self.candidates()['items']
        by_id = {i['target_id']: i for i in items}
        self.assertEqual(by_id[one['target_id']]['result']['status'], 'success')
        self.assertFalse(by_id[one['target_id']]['eligible'])
        self.assertTrue(by_id[two['target_id']]['eligible'])
        self.assertEqual(by_id[two['target_id']]['result']['status'], 'failed')
        retry = self.claim(self.preview(ids=[two['target_id']]))
        chosen = retry.plan['targets'][0]
        retry.set_phase('gathering', chosen['target_id'], 'retry')
        retry.record_result(chosen, 'success', 'retry_ok')
        retry.finish('completed')
        persisted = service.EggThiefService(self.root).results('sprout_valley', now=self.now)
        self.assertEqual(persisted['revision'], 3)
        self.assertEqual({r['status'] for r in persisted['items']}, {'success'})
        updated = next(r for r in persisted['items'] if r['target_id'] == two['target_id'])
        self.assertEqual(len(updated['source_refs']), 2)
        self.assertEqual(self.backend.results('sprout_valley', now=self.now + 86400)['items'], [])

    def test_atomic_failure_keeps_existing_results_and_removes_temp_file(self):
        run = self.claim(self.preview())
        one, two = run.plan['targets']
        run.set_phase('gathering', one['target_id'], 'one')
        run.record_result(one, 'success', 'ok')
        run.set_phase('gathering', two['target_id'], 'two')
        previous = self.backend.results('sprout_valley', now=self.now)
        with patch.object(service.os, 'replace', side_effect=OSError('simulated atomic replace failure')):
            with self.assertRaises(OSError):
                run.record_result(two, 'failed', 'failed')
        self.assertEqual(previous, self.backend.results('sprout_valley', now=self.now))
        self.assertEqual(run.snapshot()['completed'], 1)
        self.assertEqual(list((self.root / 'special_kibo_outputs/egg_thief').rglob('*.tmp')), [])
        run.finish('failed', 'storage_error')

    def test_missing_terrain_has_blocked_targets_and_cannot_be_claimed(self):
        (self.root / 'assets/map/official_tables/terrain_heightmaps.json').unlink()
        plan = self.preview()
        self.assertEqual(len(plan['blocked']), 2)
        self.assertEqual(plan['targets'], [])
        with self.assertRaisesRegex(ValueError, 'no_executable_targets'):
            self.claim(plan)
        self.assertFalse((self.root / 'special_kibo_outputs/egg_thief').exists())

    def test_cancel_signals_before_waiting_on_disk_writer_and_never_writes(self):
        run = self.claim(self.preview())
        entered, release, returned = threading.Event(), threading.Event(), threading.Event()
        failures = []
        def slow_save():
            entered.set()
            if not release.wait(5):
                raise AssertionError('test writer was not released')
        def write_phase():
            try:
                run.set_phase('planning')
            except Exception as exc:
                failures.append(exc)
        def cancel():
            try:
                run.cancel()
                returned.set()
            except Exception as exc:
                failures.append(exc)
        with patch.object(run, '_save_manifest', side_effect=slow_save) as save:
            writer = threading.Thread(target=write_phase)
            stopper = threading.Thread(target=cancel)
            writer.start()
            try:
                self.assertTrue(entered.wait(2))
                stopper.start()
                self.assertTrue(run.cancel_event.wait(2), 'cancellation waited on the disk writer')
            finally:
                release.set()
                writer.join(5)
                if stopper.ident is not None:
                    stopper.join(5)
            self.assertFalse(writer.is_alive())
            self.assertFalse(stopper.is_alive())
            self.assertTrue(returned.is_set())
            self.assertEqual(failures, [])
            self.assertEqual(save.call_count, 1)
        self.assertEqual(run.snapshot()['status'], 'cancelling')
        run.finish('cancelled')
        self.assertEqual(self.backend.results('sprout_valley', now=self.now)['items'], [])

    def test_cancel_leaves_finished_run_unchanged(self):
        run = self.claim(self.preview())
        before = run.finish('failed', 'launch_failed')
        with patch.object(run, '_save_manifest', side_effect=AssertionError('cancel must not write')):
            self.assertEqual(run.cancel(), before)
        self.assertFalse(run.cancel_event.is_set())

    def test_daily_results_rollover_at_exact_refresh_without_carrying_success(self):
        run = self.claim(self.preview())
        one, two = run.plan['targets']
        run.set_phase('gathering', one['target_id'], 'one')
        run.record_result(one, 'success', 'ok')
        run.set_phase('gathering', two['target_id'], 'two')
        next_cycle = self.cycle + 86400
        self.assertEqual(len(self.backend.results('sprout_valley', now=next_cycle - .01)['items']), 1)
        before = self.files()
        self.clock.return_value = next_cycle
        with self.assertRaisesRegex(service.EggThiefError, 'result_cycle_changed'):
            run.record_result(two, 'success', 'late')
        self.assertEqual(before, self.files())
        self.assertEqual(run.snapshot()['completed'], 1)
        self.assertEqual(self.backend.results('sprout_valley')['items'], [])
        self.assertEqual(self.backend.candidates(self.world, self.summary)['items'], [])
        for row in self.rows:
            row['raw_record']['last_seen'] = next_cycle
        current = self.backend.candidates(self.world, self.summary)
        self.assertEqual(len(current['items']), 2)
        self.assertTrue(all(i['eligible'] and i['result'] is None for i in current['items']))
        self.assertTrue(all(f':{int(next_cycle)}:' in i['target_id'] for i in current['items']))
        # A broken historical file cannot poison the current cycle's results.
        old_path = self.backend._daily_path('sprout_valley', self.cycle)
        old_path.write_bytes(b'{broken')
        self.assertEqual(self.backend.results('sprout_valley')['items'], [])
        run.finish('cancelled')

    def test_daily_read_limits_apply_before_open_and_to_growing_files(self):
        path = self.backend._daily_path('sprout_valley', self.cycle)
        path.parent.mkdir(parents=True)
        path.write_bytes(b' ' * 65)
        with patch.object(service, 'MAX_DAILY_BYTES', 64), patch.object(
                Path, 'open', side_effect=AssertionError('oversized file must not be opened')):
            with self.assertRaisesRegex(service.EggThiefError, 'results_corrupt'):
                self.backend.results('sprout_valley')
        path.write_bytes(b'{}')
        info = path.stat()
        reads = []
        class GrowingFile(io.BytesIO):
            def fileno(self):
                return 0
            def read(self, size=-1):
                reads.append(size)
                return super().read(size)
        with patch.object(service, 'MAX_DAILY_BYTES', 64), patch.object(
                Path, 'open', return_value=GrowingFile(b' ' * 100)), patch.object(service.os, 'fstat', return_value=info):
            with self.assertRaisesRegex(service.EggThiefError, 'results_corrupt'):
                self.backend.results('sprout_valley')
        self.assertEqual(reads, [65])

    def test_daily_rejects_oversized_item_count_wrong_cycle_and_deep_json(self):
        path = self.backend._daily_path('sprout_valley', self.cycle)
        items = [dict(site_id=sid, target_id=service._target_id('sprout_valley', self.cycle, sid),
                      status='success') for sid in ('site-1', 'site-2')]
        valid = dict(schema=1, map_id='sprout_valley', cycle_start=self.cycle, revision=1, items=items)
        write_json(path, valid)
        with patch.object(service, 'MAX_DAILY_ITEMS', 1):
            with self.assertRaisesRegex(service.EggThiefError, 'results_corrupt'):
                self.backend.results('sprout_valley')
        for changes in (dict(schema=True), dict(cycle_start=self.cycle - 86400),
                        dict(items=[items[0], items[0]]), dict(revision=True)):
            write_json(path, dict(valid, **changes))
            with self.subTest(changes=changes), self.assertRaisesRegex(service.EggThiefError, 'results_corrupt'):
                self.backend.results('sprout_valley')
        path.write_bytes(b'[' * 2000 + b'0' + b']' * 2000)
        with self.assertRaisesRegex(service.EggThiefError, 'results_corrupt'):
            self.backend.results('sprout_valley')

    def test_daily_reads_reject_file_and_ancestor_links_even_when_dangling(self):
        path = self.backend._daily_path('sprout_valley', self.cycle)
        original_lstat = Path.lstat
        for blocked_path in (path, path.parent, self.backend._output):
            for kind in ('symlink', 'reparse'):
                def lstat(part):
                    if part == blocked_path:
                        return SimpleNamespace(st_mode=service.stat.S_IFLNK if kind == 'symlink' else service.stat.S_IFDIR,
                                               st_file_attributes=0x400 if kind == 'reparse' else 0)
                    return original_lstat(part)
                with self.subTest(path=blocked_path, kind=kind), patch.object(Path, 'lstat', lstat):
                    with self.assertRaisesRegex(service.EggThiefError, 'unsafe_result_path'):
                        self.backend.results('sprout_valley')
        self.assertFalse(self.backend._output.exists())

    def test_daily_reads_reject_hardlinks_and_nonregular_files(self):
        path = self.backend._daily_path('sprout_valley', self.cycle)
        path.parent.mkdir(parents=True)
        source = self.root / 'outside-results.json'
        source.write_bytes(b'{}')
        os.link(source, path)
        with self.assertRaisesRegex(service.EggThiefError, 'unsafe_result_path'):
            self.backend.results('sprout_valley')
        self.assertEqual(source.read_bytes(), b'{}')
        path.unlink()
        path.mkdir()
        with self.assertRaisesRegex(service.EggThiefError, 'results_corrupt'):
            self.backend.results('sprout_valley')

    def test_result_write_cannot_exceed_daily_read_limit(self):
        run = self.claim(self.preview())
        one, two = run.plan['targets']
        run.set_phase('gathering', one['target_id'], 'one')
        run.record_result(one, 'success', 'ok')
        run.set_phase('gathering', two['target_id'], 'two')
        before = self.files()
        size = self.backend._daily_path('sprout_valley', self.cycle).stat().st_size
        with patch.object(service, 'MAX_DAILY_BYTES', size + 1):
            with self.assertRaisesRegex(service.EggThiefError, 'results_too_large'):
                run.record_result(two, 'failed', 'failed')
        self.assertEqual(before, self.files())
        self.assertEqual(run.snapshot()['completed'], 1)
        run.finish('failed', 'storage_limit')

    def test_result_corruption_is_reported_without_resetting_progress(self):
        path = self.root / f'special_kibo_outputs/egg_thief/sprout_valley/{int(self.cycle)}.json'
        path.parent.mkdir(parents=True)
        path.write_text('{broken', encoding='utf-8')
        with self.assertRaisesRegex(ValueError, 'results_corrupt'):
            self.backend.results('sprout_valley', now=self.now)
        self.assertEqual(path.read_text(encoding='utf-8'), '{broken')


if __name__ == '__main__':
    unittest.main()
