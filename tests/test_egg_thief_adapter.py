"""真实偷蛋适配器的离线合同测试；仅临时目录，设备与推理入口均为 Mock。"""
from __future__ import annotations

from copy import deepcopy
from dataclasses import replace
import inspect
import json
import math
from pathlib import Path
from tempfile import TemporaryDirectory
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, create_autospec, patch

import numpy as np

from src.autopilot import (HUD_CONFIG_KEY, RECOVERY_CONFIG_KEY, SCHEME_AA,
                           SCHEME_CONFIG_KEY, TWO_STAGE_CONFIG_KEY)
from src.autopilot.aa_runner import AAPatrolRunner
from src.autopilot.localizer import Fix, SiftCorridorLocalizer
from src.autopilot.terrain_altitude import (TAKEOFF_BASE_AGL, TerrainAltitudeLoop,
                                             vertical_delta_m)
from src.core.capture import FrameMetadata, FrameRegistry
from src.core.geometry import Box
from src.image.flight_pixel_detector import FlightPixelResult
from src.interaction.flight import HoldReceipt
from src.map.daily_patrol import DailyPatrolStore, PatrolCatalog, map_identity
from src.map.map_data import MapRegistry, WorldMap
from src.map.patrol_motion import MotionLearning
from src.map.patrol_routes import DepartureRef
from src.map.wasd_navigation import Context, CruiseTestController, Measurement, NavigationError, Point
from src.tasks.egg_thief import EggExecutionError, Observation, PatrolEggAdapter, credible
from src.tasks.onetime.special_kibo_scan_task import SpecialKiboScanTask


MID = 'sprout_valley'
UNITS = 3.900952


def bind(task, name):
    method = inspect.getattr_static(SpecialKiboScanTask, name).__get__(task, SpecialKiboScanTask)
    setattr(task, name, method)
    return method


def mock_method(task, name, **kwargs):
    """Keep production signatures; never let an unknown task method materialize."""
    original = inspect.getattr_static(SpecialKiboScanTask, name).__get__(task, SpecialKiboScanTask)
    method = create_autospec(original, **kwargs)
    setattr(task, name, method)
    return method


class PatrolEggAdapterTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(TemporaryDirectory(prefix='egg-adapter-')))
        map_dir = self.root / 'assets/map'
        map_dir.mkdir(parents=True)
        definition = dict(name='新芽山谷', boundary=[[-500, -500], [500, -500],
            [500, 500], [-500, 500]], world_size=[1000, 1000],
            teleports=[dict(name='测试星脉', x=-100., y=-80.)],
            bosses=[dict(name='测试首领', x=-60., y=-80.)])
        (map_dir / f'{MID}.json').write_text(json.dumps(definition), encoding='utf-8')
        registry = MapRegistry(map_dir)
        self.world = registry.get('新芽山谷')
        self.target = dict(target_id='egg-target-1', site_id='egg:1', label='测试奇波蛋',
                           position=[80., 0.], z=110.)
        self.catalog = dict(status='ok', map_id=MID, fingerprint='a' * 64,
            eggs=[dict(site_id='egg:1', position=[80., 0.]),
                  dict(site_id='unselected-egg', position=[200., 0.])])
        self.plan = dict(map_id=MID, cycle_start=0., catalog_revision=self.catalog['fingerprint'],
            config={'按键_交互': 'g', '__egg_thief_map_revision': 'preview-map'},
            targets=[self.target])
        self.run = SimpleNamespace(run_id='offline-adapter-run', cancel_event=threading.Event())
        self.original_config = {'地图': '旧地图', '按键_交互': 'f', '按键_坐骑': 't',
            '飞行速度(单位)': 900, '镜头转向灵敏度(像素/度)': 13., '镜头转向反向': True,
            TWO_STAGE_CONFIG_KEY: True, RECOVERY_CONFIG_KEY: True, HUD_CONFIG_KEY: True,
            '小地图图标遮挡掩膜': False, '用户配置': {'keep': 1}}
        self.flight = SimpleNamespace(release_all=Mock(return_value=True),
            reset_cancel=Mock(side_effect=AssertionError('adapter must not reset cancellation')),
            _cancel=threading.Event(), interruption_reason=None, _forward_opt_in=False,
            _held_keys=set(), takeoff_key='space', ascend_key='space', dismount_key='t',
            takeoff=Mock(return_value=True), ascend=Mock(return_value=True),
            hold=Mock(return_value=True), hold_snapshot=Mock())
        # Bypass __init__ (no device/config creation), but keep the real MRO for
        # info_set, live-plan clearing and checkpoint publication.
        self.task = SpecialKiboScanTask.__new__(SpecialKiboScanTask)
        self.task.__dict__.update(config=self.original_config, data_root=self.root,
            _registry=registry, _flight=self.flight, enabled=True, metadata_only=True,
            info={}, _minimap_localizations=0,
            executor=SimpleNamespace(paused=False, exiting=False, exit_event=threading.Event()),
            exit_event=threading.Event())
        for name in ('_patrol_control_config', '_patrol_validate_scheme', '_patrol_strategy_config',
                     '_patrol_wasd_b_selected', '_wasd_context_now', '_patrol_budget', '_speed_gain',
                     '_patrol_start_speed', '_patrol_takeoff', '_patrol_minimap_reset_localization_state',
                     '_patrol_follow_route', '_patrol_close_wasd_b'):
            bind(self.task, name)
        self.task._clamp_float = SpecialKiboScanTask._clamp_float
        for name in ('_cleanup', '_patrol_preflight_resolution', '_patrol_ensure_world_screen',
                     '_patrol_ensure_clean_start', 'validate_detection_assets', '_first_check_input',
                     '_perception_reset', '_super_diag_capture', '_patrol_waypoint_altitude',
                     '_patrol_mount_action', 'log_info', 'sleep'):
            mock_method(self.task, name)
        mock_method(self.task, '_patrol_reference_speed', return_value=None)
        mock_method(self.task, '_patrol_must_reach_radius', return_value=2. * UNITS)
        mock_method(self.task, '_patrol_waypoint_radius', return_value=12. * UNITS)
        mock_method(self.task, '_patrol_world_guard', return_value=True)
        self.base = np.zeros((128, 128, 3), dtype=np.uint8)
        mock_method(self.task, '_patrol_load_base_image', return_value=self.base)
        self.check = Mock()
        self.adapter = PatrolEggAdapter(self.task, self.run, self.check)
        self.background = self.enterContext(patch('src.interaction.background_runtime.install_background', autospec=True))
        self.load_points = self.enterContext(patch('src.map.daily_patrol.load_patrol_points',
                                                  autospec=True, return_value=PatrolCatalog(())))
        self.load_catalog = self.enterContext(patch('src.map.fixed_sites.load_fixed_sites',
                                                   autospec=True, return_value=self.catalog))
        self.units_loader = self.enterContext(patch('src.map.terrain.resolve_map_units_per_meter',
                                                   autospec=True, return_value=UNITS))
        self.radius_loader = self.enterContext(patch('src.map.terrain.resolve_map_minimap_radius_m',
                                                    autospec=True, return_value=60.))
        self.registrar = self.enterContext(patch('src.map.bigmap_registrar.BigMapRegistrar', autospec=True))
        # Keep the real height object; prevent terrain/nav loaders from searching outside the fixture.
        self.height = TerrainAltitudeLoop(None, None)
        self.height_loader = self.enterContext(patch('src.autopilot.terrain_altitude.TerrainAltitudeLoop',
                                                     autospec=True, return_value=self.height))
        self.gather_config = dict(interact_roi=[0, 0, 300, 100], loot_roi=[0, 100, 300, 200])
        self.gather_loader = self.enterContext(patch('src.tasks.gathering.GatherStore.load_config',
            autospec=True, return_value=self.gather_config))
        self.frame_registry = FrameRegistry()
        self.frames = []
        self.frame_results = {}
        self.current_frame = None
        self.task.metadata_for_frame = self.frame_registry.metadata_for_frame
        self.task.timestamp_for_frame = self.frame_registry.timestamp_for_frame
        mock_method(self.task, 'next_frame', side_effect=self.next_frame)
        mock_method(self.task, '_first_capture', side_effect=self.capture_stamp)
        mock_method(self.task, '_diagnostic_screen', return_value='world')
        mock_method(self.task, '_patrol_mount_prompt_state',
                    side_effect=lambda frame: self.frame_results[id(frame)]['mount'])
        mock_method(self.task, '_ocr_boxes', side_effect=self.ocr_boxes)
        self.pixel = self.enterContext(patch('src.image.flight_pixel_detector.detect_flight_pixels',
            autospec=True, side_effect=lambda frame: self.frame_results[id(frame)]['pixel']))
        self.keycap = self.enterContext(patch('src.tasks.gathering._match_interact_f_keycap',
            autospec=True, return_value=(False, 0., None)))
        self.template_loader = self.enterContext(patch('src.tasks.gathering.load_interact_f_template',
            autospec=True, return_value=np.ones((24, 24), dtype=np.uint8)))
        self.localizer = create_autospec(SiftCorridorLocalizer, instance=True)
        self.localizer.locate.side_effect = lambda frame, stamp, **kw: self.frame_results[id(frame)]['fix']
        # Exercise the real task builder and CorridorImage; replace only image inference.
        self.localizer_factory = self.enterContext(patch('src.autopilot.localizer.SiftCorridorLocalizer',
            autospec=True, return_value=self.localizer))
        self.matcher = SimpleNamespace(corridor_crop_affine=Mock(return_value=(.5, -100., 100.)),
            corridor_crop_bgr=self.base, corridor_crop_rect_base_px=(0, 0, 128, 128),
            _base_shape=self.base.shape[:2])
        self.matcher_factory = self.enterContext(patch('src.image.minimap_local.MinimapLocalMatcher',
            autospec=True, return_value=self.matcher))
        real_build_matcher = bind(self.task, '_patrol_build_minimap_matcher')
        mock_method(self.task, '_patrol_build_minimap_matcher', side_effect=real_build_matcher)
        self.initial_files = self.files()

    def files(self):
        return {str(p.relative_to(self.root)): p.read_bytes() for p in self.root.rglob('*') if p.is_file()}

    def capture_stamp(self, frame, previous=0.):
        stamp = self.frame_registry.timestamp_for_frame(frame)
        if stamp is None or stamp <= previous:
            raise NavigationError('fixture frame identity is stale or missing')
        return stamp

    def prepare(self):
        self.adapter.prepare(deepcopy(self.plan))
        return self.adapter

    def next_frame(self):
        self.current_frame = self.frames.pop(0)
        return self.current_frame

    def ocr_boxes(self, crop):
        return self.frame_results[id(self.current_frame)]['ocr'].pop(0)

    def queue_observation(self, *, position=(4., 8.), sigma=1.25, accepted=True,
                          airborne=False, mount='on_foot', interact=(), loot=(), stamp=None):
        frame = np.zeros((1080, 1920, 3), dtype=np.uint8)
        stamp = time.perf_counter() if stamp is None else stamp
        metadata = self.frame_registry.record(frame, stamp)
        self.assertIsInstance(metadata, FrameMetadata)
        self.frames.append(frame)
        status = 'unavailable' if airborne is None else 'airborne' if airborne else 'ground'
        self.frame_results[id(frame)] = dict(
            fix=Fix(position, sigma, stamp, inliers=12, accepted=accepted), mount=mount,
            pixel=FlightPixelResult(status, (), 'fixture'), ocr=[list(interact), list(loot)])
        return frame, metadata

    def leg(self, kind='teleport'):
        tp = (self.world.teleports if kind == 'teleport' else self.world.bosses)[0]
        return dict(target_id=self.target['target_id'], mode='teleport', cruise_z=170.,
            departure=dict(kind='teleport', id=f'{kind}:1', position=[4., 8.], z=100.,
                departure_ref=DepartureRef(MID, kind, tp['x'], tp['y']).to_dict()),
            to=[*self.target['position'], self.target['z']],
            clearance=dict(ceiling_z=300.), **{'from': [4., 8., 100.]})

    def start_leg(self, kind='teleport'):
        leg = self.leg(kind)
        started = 416017.4
        captured = 416017.5062409
        clock = [started]
        measured = []
        self.task._patrol_arrival_heading = 76.94
        def teleport(tp, previous, previous_error):
            self.assertIsInstance(tp, dict)
            self.assertEqual(tp['catalog_kind'], kind)
            self.assertEqual(tp['catalog_map_id'], MID)
            # Construct this measurement only after start_leg has stamped TP start.
            origin = Measurement(Point(-673.6584895492429, -1259.223632885023), captured,
                                 'verified-tp-player-marker', self.task._wasd_context, True)
            measured.append(origin)
            clock[0] = captured + 2.0
            return origin, 16.209112791861664
        leg['departure'].update(position=[-673.62, -1263.81], z=107.156)
        leg['from'] = [-673.62, -1263.81, 107.156]
        mock_method(self.task, '_patrol_teleport', side_effect=teleport)
        with patch.object(self.adapter, 'now', side_effect=lambda: clock[0]):
            self.assertTrue(self.adapter.start_leg(self.target, leg))
        return leg, measured[0]

    def receipt(self, key='space', held=.8):
        now = time.monotonic()
        return HoldReceipt(key, held, now, now + held, True, 'completed', held)

    def test_prepare_uses_name_registry_and_real_values_without_mutating_config(self):
        before = deepcopy(self.original_config)
        adapter = self.prepare()
        self.assertIsInstance(adapter.world, WorldMap)
        self.assertEqual(self.task._registry.names(), ['新芽山谷'])
        self.assertEqual(map_identity(adapter.world), MID)
        self.assertIsInstance(self.task._wasd_context, Context)
        self.assertEqual(self.task._wasd_context.map_id, '新芽山谷')
        self.assertEqual(self.task.config[SCHEME_CONFIG_KEY], SCHEME_AA)
        for key in (TWO_STAGE_CONFIG_KEY, RECOVERY_CONFIG_KEY, HUD_CONFIG_KEY):
            self.assertIs(self.task.config[key], False)
        self.assertNotIn('__egg_thief_map_revision', self.task.config)
        self.assertEqual(adapter.interact_key, 'g')
        self.assertEqual(adapter.camera_settings['pixels_per_degree'], 13.)
        self.assertTrue(adapter.camera_settings['invert'])
        self.assertEqual(before, self.original_config)
        self.assertIsNot(self.task.config, self.original_config)
        self.assertIsInstance(self.task._patrol_store, DailyPatrolStore)
        self.assertTrue(self.task._first_out.is_relative_to(self.root / 'checkpoints/egg_thief'))
        self.assertEqual(self.task._first_report['egg_thief_run_id'], self.run.run_id)
        self.assertEqual(self.task._patrol_units, UNITS)
        self.assertEqual(self.task._patrol_map_id, MID)
        self.assertEqual(self.task._patrol_run_pulses, 0)
        self.task._patrol_budget()  # Real consumer checks all required preparation attributes.
        self.background.assert_called_once_with(self.task)
        self.height_loader.assert_called_once_with(self.root, MID, boosts_enabled=True)
        self.load_catalog.assert_called_once_with(self.root, MID)
        self.registrar.assert_called_once_with(self.base)
        self.assertEqual(self.files(), self.initial_files)
        self.flight.reset_cancel.assert_not_called()
        adapter.close()
        self.assertIs(self.task.config, self.original_config)

    def test_prepare_rejects_catalog_change_and_close_restores_original_config(self):
        self.plan['catalog_revision'] = 'b' * 64
        with self.assertRaises(EggExecutionError) as caught:
            self.prepare()
        self.assertEqual(caught.exception.code, 'catalog_changed')
        self.assertTrue(caught.exception.fatal)
        self.assertFalse(self.adapter.prepared)
        self.gather_loader.assert_not_called()
        self.adapter.close()
        self.assertIs(self.task.config, self.original_config)
        self.assertEqual(self.files(), self.initial_files)

    def test_prepare_partial_failure_and_failed_cleanup_still_restore_config(self):
        self.task._patrol_load_base_image.return_value = None
        with self.assertRaises(EggExecutionError) as caught:
            self.prepare()
        self.assertEqual(caught.exception.code, 'map_unavailable')
        self.task._cleanup.side_effect = RuntimeError('mock cleanup failure')
        with self.assertRaisesRegex(RuntimeError, 'cleanup failure'):
            self.adapter.close()
        self.assertIs(self.task.config, self.original_config)
        self.flight.release_all.assert_called_once()

    def test_finalize_report_checkpoints_after_cleanup_and_restores_config(self):
        self.prepare()
        events = []
        self.task._cleanup.side_effect = lambda: events.append('cleanup')
        checkpoint = self.task._patrol_checkpoint
        def save(status, *, force=False):
            events.append(('checkpoint', status, force, self.task.config is self.original_config))
            return checkpoint(status, force=force)
        self.task._patrol_checkpoint = Mock(side_effect=save)
        self.adapter.close()
        self.adapter.finalize_report('completed', 'done')
        self.assertIs(self.task.config, self.original_config)
        self.assertEqual(events, ['cleanup', ('checkpoint', 'complete', True, True)])
        report = json.loads((self.task._first_out / 'summary.json').read_text(encoding='utf-8'))
        self.assertEqual(report['egg_thief_run_id'], self.run.run_id)
        self.assertTrue(report['finalized'])
        self.assertEqual(report['egg_thief_status'], 'completed')
        self.assertTrue(report['finished_at'])
        self.assertEqual(self.files(), self.files())

    def test_finalize_report_records_cleanup_failure_without_claiming_finalized(self):
        self.prepare()
        self.task._cleanup.side_effect = NavigationError('fixture cleanup incomplete')
        with self.assertRaisesRegex(NavigationError, 'cleanup incomplete'):
            self.adapter.close()
        self.assertIs(self.task.config, self.original_config)
        self.adapter.finalize_report('failed', 'cleanup_unconfirmed: fixture cleanup incomplete')
        report = json.loads((self.task._first_out / 'summary.json').read_text(encoding='utf-8'))
        self.assertFalse(report['finalized'])
        self.assertEqual(report['egg_thief_status'], 'failed')
        self.assertIn('cleanup_unconfirmed', report['egg_thief_reason'])
        self.assertTrue(report['finished_at'])

    def test_finalize_report_does_not_checkpoint_a_different_run_id(self):
        self.prepare()
        (self.task._first_out / 'summary.json').write_text('{"sentinel":true}', encoding='utf-8')
        self.task._first_report['egg_thief_run_id'] = 'another-run'
        checkpoint = self.task._patrol_checkpoint
        self.task._patrol_checkpoint = Mock(wraps=checkpoint)
        self.adapter.finalize_report('failed', 'stale adapter')
        self.task._patrol_checkpoint.assert_not_called()
        self.assertEqual(json.loads((self.task._first_out / 'summary.json').read_text(encoding='utf-8')),
                         {'sentinel': True})

    def test_start_leg_unpacks_real_tp_plan_and_constructs_controller(self):
        self.prepare()
        for kind in ('teleport', 'boss'):
            with self.subTest(kind=kind):
                leg, measurement = self.start_leg(kind)
                self.assertIsInstance(self.adapter.controller, CruiseTestController)
                self.assertAlmostEqual(self.adapter.controller.heading, 76.94)
                self.assertEqual(self.adapter.height.est_z, 107.156)
                self.assertEqual(self.adapter.height.ceiling_z, 300.)
                self.assertEqual(self.task._patrol_last_fix, (measurement, 16.209112791861664))
                self.assertEqual(self.adapter.route[0]['x'], -673.62)
                self.assertTrue(self.adapter.route[1]['must_reach'])
                self.assertIsNone(self.adapter.anchor)
                departure = self.task._first_report['egg_departures'][-1]
                self.assertTrue(departure['accepted'])
                self.assertAlmostEqual(departure['distance_world'] / UNITS +
                    departure['uncertainty_world'] / UNITS, 5.330914, places=5)
                self.assertEqual(departure['corridor_m'], 6.)
                self.task._patrol_build_minimap_matcher.assert_called_with(
                    self.world, self.adapter.route, timeline_only=True)
                self.assertEqual(self.localizer_factory.call_args.kwargs, {'icon_mask_enabled': False})
        self.flight.reset_cancel.assert_not_called()

    def test_start_leg_rejects_bad_destination_before_teleport(self):
        self.prepare()
        leg = self.leg()
        leg['to'][0] += 1.
        mock_method(self.task, '_patrol_teleport')
        with self.assertRaises(EggExecutionError) as caught:
            self.adapter.start_leg(self.target, leg)
        self.assertEqual(caught.exception.code, 'invalid_plan')
        self.task._patrol_teleport.assert_not_called()

    def test_start_leg_teleport_failure_leaves_controller_unset(self):
        self.prepare()
        mock_method(self.task, '_patrol_teleport', side_effect=NavigationError('mock TP failed'))
        with self.assertRaisesRegex(NavigationError, 'TP failed'):
            self.adapter.start_leg(self.target, self.leg())
        self.assertIsNone(self.adapter.controller)

    def test_start_leg_continuation_uses_anchor_and_retained_heading_without_tp(self):
        self.prepare()
        self.start_leg()
        self.task._patrol_teleport.reset_mock()
        self.adapter.anchor = dict(site_id='previous', position=(4., 8.), z=100.)
        self.adapter.camera_heading = 72.
        self.queue_observation()
        leg = dict(self.leg(), mode='continue')
        self.assertFalse(self.adapter.start_leg(self.target, leg))
        self.assertEqual(self.adapter.controller.heading, 72.)
        self.task._patrol_teleport.assert_not_called()

    def test_start_leg_reuses_only_current_verified_marker_inside_corridor(self):
        self.prepare()
        self.task._patrol_arrival_heading = 76.94
        self.adapter.observe = Mock(side_effect=AssertionError('TP arrival must not run a second SIFT/OCR pass'))
        landing = (-673.62, -1263.81)
        cases = (
            (Point(-673.6584895492429, -1259.223632885023), 16.209112791861664,
             'bigmap_player_marker', True, .1062409),
            (Point(*landing), 0., 'tp_observation_cache', False, .1062409),
            (Point(*landing), 0., 'bigmap_player_marker', True, -.01),
            (Point(landing[0] + 26. * UNITS + .1, landing[1]), 0.,
             'bigmap_player_marker', True, .1062409),
            (Point(*landing), 0., 'minimap_tp_arrival', False, .1062409),
        )
        for position, error, source, verified, capture_offset in cases:
            with self.subTest(source=source, capture_offset=capture_offset, position=position):
                self.adapter.controller = None
                leg = self.leg()
                leg['departure'].update(position=list(landing), z=107.156)
                leg['from'] = [*landing, 107.156]
                started = 416017.4
                captured = started + capture_offset
                clock = [started]
                def teleport(tp, previous, previous_error):
                    # Construct the current result only after the caller stamps TP start.
                    origin = Measurement(position, captured, 'tp-marker', self.task._wasd_context,
                                         verified, source=source)
                    clock[0] = captured + 2.
                    return origin, error
                mock_method(self.task, '_patrol_teleport', side_effect=teleport)
                with patch.object(self.adapter, 'now', side_effect=lambda: clock[0]):
                    if error == 16.209112791861664 and source == 'bigmap_player_marker':
                        self.assertTrue(self.adapter.start_leg(self.target, leg))
                        self.adapter.height.est_z = 168.4199981689453
                        mock_method(self.task, '_patrol_flight_state', side_effect=[False, True])
                        self.flight.hold_snapshot.return_value = self.receipt()
                        self.adapter.takeoff(departure=True)
                        self.assertTrue(self.task._first_report['takeoff_attempts'][-1]['after_airborne'])
                    else:
                        with self.assertRaises(EggExecutionError) as caught:
                            self.adapter.start_leg(self.target, leg)
                        self.assertEqual(caught.exception.code, 'tp_unverified')
                        self.assertIsNone(self.adapter.controller)
        self.adapter.observe.assert_not_called()
        self.task._patrol_teleport.assert_called()
        self.flight.reset_cancel.assert_not_called()


    def test_observe_uses_actual_metadata_fix_sigma_and_ocr_boxes(self):
        self.prepare()
        self.adapter.localizer, self.adapter.prior = self.localizer, (0., 0.)
        frame, meta = self.queue_observation(position=(10., 20.), sigma=2.5,
            interact=[Box(20, 10, 15, 20, .99, 'G'), Box(100, 10, 120, 20, .99, '奇波蛋'),
                      Box(100, 65, 120, 20, .99, '另一颗蛋')],
            loot=[Box(1, 1, 150, 20, .99, '奇波蛋 x2')])
        observed = self.adapter.observe()
        self.assertIsInstance(observed, Observation)
        self.assertEqual(observed.frame_id, meta.sequence)
        self.assertEqual(observed.stamp, meta.timestamp)
        self.assertEqual(observed.position, (10., 20.))
        self.assertEqual(observed.error, 2.5)
        self.assertEqual(observed.active_egg, '奇波蛋')
        self.assertEqual(observed.loot, (('奇波蛋', 2),))
        self.assertFalse(observed.airborne)
        self.assertEqual(self.adapter.prior, observed.position)
        self.localizer.locate.assert_called_once_with(frame, meta.timestamp, prior=(0., 0.),
                                                      search_radius=30. * UNITS)
        self.keycap.assert_not_called()
        measurement = self.adapter._measurement(observed)
        self.assertIsInstance(measurement, Measurement)
        self.assertEqual(measurement.source, 'minimap_sift')
        self.assertEqual(measurement.context, self.task._wasd_context)
        self.assertEqual(measurement.captured_at, meta.timestamp)
        self.assertFalse(measurement.verified)

    def test_observe_f_template_matches_only_the_actual_keycap_row(self):
        self.prepare()
        self.adapter.localizer, self.adapter.prior = self.localizer, (0., 0.)
        self.adapter.interact_key = 'f'
        self.keycap.return_value = (True, .99, 70.)
        self.queue_observation(interact=[Box(100, 5, 100, 20, .99, '宝箱'),
                                        Box(100, 60, 100, 20, .99, '奇波蛋')],
                               loot=[Box(0, 0, 100, 20, .99, '获得：奇波蛋')])
        observed = self.adapter.observe()
        self.assertEqual(observed.active_egg, '奇波蛋')
        self.assertEqual(observed.loot, (('奇波蛋', 1),))
        self.keycap.assert_called_once()

    def test_observe_rejects_missing_or_mismatched_frame_metadata_before_localizing(self):
        self.prepare()
        self.adapter.localizer, self.adapter.prior = self.localizer, (0., 0.)
        for missing in (True, False):
            frame, meta = self.queue_observation()
            self.task.metadata_for_frame = Mock(return_value=None if missing else replace(meta, timestamp=meta.timestamp - 1.))
            with self.subTest(missing=missing), self.assertRaises(EggExecutionError) as caught:
                self.adapter.observe()
            self.assertEqual(caught.exception.code, 'capture_unknown')
        self.localizer.locate.assert_not_called()

    def test_observe_unaccepted_or_large_sigma_fix_cannot_move_prior(self):
        self.prepare()
        self.adapter.localizer, self.adapter.prior = self.localizer, (0., 0.)
        for position, sigma, accepted in (((10., 20.), 9., True), ((10., 20.), 1., False),
                                          (None, float('inf'), False)):
            with self.subTest(position=position, sigma=sigma, accepted=accepted):
                self.queue_observation(position=position, sigma=sigma, accepted=accepted)
                observed = self.adapter.observe()
                self.assertFalse(credible(observed, self.adapter.now(), UNITS))
                self.assertEqual(self.adapter.prior, (0., 0.))

    def test_takeoff_consumes_real_patrol_attempt_and_hold_receipt(self):
        self.prepare()
        self.adapter.height.est_z = 100.
        self.adapter.anchor = dict(site_id='old')
        mock_method(self.task, '_patrol_flight_state', side_effect=[False, True])
        self.flight.hold_snapshot.return_value = self.receipt()
        self.adapter.takeoff(departure=True)
        self.assertAlmostEqual(self.adapter.height.est_z, 100. + TAKEOFF_BASE_AGL)
        self.assertIsNone(self.adapter.anchor)
        self.flight.takeoff.assert_called_once_with(screen_guard=self.task._patrol_world_guard)
        self.assertTrue(self.task._first_report['takeoff_attempts'][-1]['after_airborne'])
        self.assertTrue(self.task._first_report['takeoff_input'][0]['hold']['release_confirmed'])
        self.flight.reset_cancel.assert_not_called()

    def test_takeoff_airborne_tp_integrates_actual_compensation_receipt(self):
        self.prepare()
        self.adapter.height.est_z = 100.
        mock_method(self.task, '_patrol_flight_state', side_effect=[True, True])
        self.flight.hold_snapshot.return_value = self.receipt(held=.52)
        self.adapter.takeoff(departure=True)
        self.flight.takeoff.assert_not_called()
        self.flight.ascend.assert_called_once()
        self.assertAlmostEqual(self.adapter.height.est_z, 100. + vertical_delta_m(.52, 'stop'))
        self.assertNotEqual(self.flight.ascend.call_args.args[0], .52)

    def test_takeoff_continuation_checks_mount_receipt_and_adds_only_new_takeoff(self):
        self.prepare()
        self.adapter.height.est_z = 110.
        on_foot = Observation(time.perf_counter(), 1, (80., 0.), 1., True, False, 'on_foot')
        with patch.object(self.adapter, 'observe', side_effect=[on_foot, replace(on_foot, mount_state='mounted_ground')]), \
                patch.object(self.adapter, 'wait'):
            self.flight.hold_snapshot.side_effect = [self.receipt('t'), self.receipt('space')]
            # Receipt timestamps must be after the actual mount request.
            self.task._patrol_mount_action.side_effect = lambda label: setattr(
                self.flight.hold_snapshot, 'side_effect', [self.receipt('t'), self.receipt('space')])
            mock_method(self.task, '_patrol_flight_state', side_effect=[False, True])
            self.adapter.takeoff(departure=False)
        self.task._patrol_mount_action.assert_called_once_with('egg_continue')
        self.assertAlmostEqual(self.adapter.height.est_z, 110. + TAKEOFF_BASE_AGL)
        self.flight.ascend.assert_not_called()

    def test_takeoff_rejects_unconfirmed_release_without_crediting_height(self):
        self.prepare()
        self.adapter.height.est_z = 100.
        mock_method(self.task, '_patrol_flight_state', side_effect=[False, True])
        self.flight.hold_snapshot.return_value = replace(self.receipt(), release_confirmed=False)
        with self.assertRaises(EggExecutionError) as caught:
            self.adapter.takeoff(departure=True)
        self.assertEqual(caught.exception.code, 'input_unknown')
        self.assertEqual(self.adapter.height.est_z, 100.)

    def test_fly_constructs_real_aa_runner_and_consumes_prepared_departure(self):
        self.prepare()
        leg, tp_origin = self.start_leg()
        self.adapter.height.est_z = leg['cruise_z']
        self.queue_observation(position=tuple(leg['from'][:2]), sigma=15.81,
            airborne=True, mount='mounted_air', stamp=tp_origin.captured_at + 2.05)
        runners = []
        def run_offline(runner):
            runners.append(runner)
            self.assertIsInstance(runner, AAPatrolRunner)
            self.assertTrue(runner.prepared_departure)
            self.assertFalse(runner.allow_in_place_recovery)
            self.assertEqual(runner.fixed_altitude_z, leg['cruise_z'])
            self.assertEqual(runner.arrival_radius_m, 2.)
            self.assertIs(runner._provided_terrain_altitude, self.adapter.height)
            self.assertEqual(runner.origin.source, 'bigmap_player_marker')
            self.assertTrue(runner.origin.verified)
            self.assertEqual(runner.origin.position, Point(-673.6584895492429, -1259.223632885023))
            self.assertAlmostEqual(runner.origin_error / UNITS, 4.155, places=3)
            clock = tp_origin.captured_at + 2.1
            runner.clock = SimpleNamespace(perf_counter=lambda: clock, monotonic=lambda: clock)
            self.adapter.now = lambda: clock
            position, sigma, departure = runner._depart()
            self.assertEqual(runner.origin.source, 'minimap_sift')
            self.assertFalse(runner.origin.verified)
            self.assertEqual(runner.origin.position, Point(*leg['from'][:2]))
            self.assertEqual(runner.origin_error, 15.81)
            self.assertGreater(runner.origin.captured_at, tp_origin.captured_at + 2.)
            self.assertEqual(position, tuple(leg['from'][:2]))
            self.assertEqual(departure, position)
            self.assertEqual(runner.cursor, 1)
            self.assertEqual(runner.passed, [dict(point_id='departure', kind='prepared_departure')])
            self.assertIs(runner._terrain_alt, self.adapter.height)
            self.task._patrol_waypoint_altitude.assert_not_called()
            return dict(status='complete')
        with patch('src.autopilot.runner.create_localizer', autospec=True, return_value=self.localizer), \
                patch('src.autopilot.runner.ArrowReader', autospec=True), \
                patch.object(AAPatrolRunner, 'run', autospec=True, side_effect=run_offline):
            self.adapter.fly(self.target, leg)
        self.assertEqual(len(runners), 1)
        self.assertEqual(self.adapter.camera_heading, 76.94)
        self.assertEqual(self.adapter.prior, tuple(self.target['position']))
        self.assertEqual(self.adapter.route[0]['x'], leg['from'][0])
        self.assertEqual(self.adapter.height.est_z, 170.)
        self.flight.takeoff.assert_not_called()
        self.flight.ascend.assert_not_called()
        self.flight.reset_cancel.assert_not_called()
        self.assertEqual(self.files(), self.initial_files)

    def test_fly_passes_real_motion_learning_and_rejects_incomplete_result(self):
        self.prepare()
        leg, tp_origin = self.start_leg()
        self.adapter.height.est_z = leg['cruise_z']
        self.queue_observation(position=tuple(leg['from'][:2]), sigma=15.81,
            airborne=True, mount='mounted_air', stamp=tp_origin.captured_at + 2.05)
        clock = [tp_origin.captured_at + 2.1]
        self.adapter.now = lambda: clock[0]
        follow = mock_method(self.task, '_patrol_follow_route', return_value=dict(status='blocked'))
        with self.assertRaises(EggExecutionError) as caught:
            self.adapter.fly(self.target, leg)
        self.assertEqual(caught.exception.code, 'flight_incomplete')
        args, kwargs = follow.call_args
        self.assertIsInstance(args[1], MotionLearning)
        self.assertIsInstance(args[3], Measurement)
        self.assertEqual(args[3].source, 'bigmap_player_marker')
        self.assertAlmostEqual(args[4] / UNITS, 4.155, places=3)
        self.assertEqual(kwargs['start_counter'], 0)
        self.assertAlmostEqual(kwargs['execution_options']['fixed_altitude_z'], 170.)
        self.assertIs(kwargs['execution_options']['terrain_altitude'], self.adapter.height)
        callback = kwargs['execution_options']['prepared_departure_observer']
        self.assertTrue(callable(callback))
        observed, error = callback()
        self.assertEqual(observed.source, 'minimap_sift')
        self.assertFalse(observed.verified)
        self.assertAlmostEqual(error, 15.81)
        self.assertGreater(observed.captured_at, tp_origin.captured_at + 2.)
        self.assertEqual(len(self.task._first_report['egg_observations']), 1)
        self.assertEqual(self.task._first_report['egg_observations'][0]['purpose'], 'navigation')
        self.task._ocr_boxes.assert_not_called()
        self.keycap.assert_not_called()

    def test_departure_fix_reuses_navigation_only_frames_inside_six_meter_corridor(self):
        self.prepare()
        leg, _ = self.start_leg()
        position = tuple(leg['from'][:2])
        distance = math.hypot(position[0] - (-673.62), position[1] - (-1263.81))
        sigma = 16.209112791861664
        self.assertLessEqual((distance + sigma) / UNITS, 6.)
        frame, metadata = self.queue_observation(position=position, sigma=sigma, airborne=True,
                                                  mount='mounted_air')
        observed, error = self.adapter._departure_fix(leg)
        self.assertIsInstance(observed, Measurement)
        self.assertEqual(observed.source, 'minimap_sift')
        self.assertFalse(observed.verified)
        self.assertEqual(observed.context, self.task._wasd_context)
        self.assertEqual(observed.captured_at, metadata.timestamp)
        self.assertEqual(error, sigma)
        self.assertEqual(self.adapter.route[0], dict(point_id='departure', x=position[0], y=position[1]))
        row = self.task._first_report['egg_observations'][-1]
        self.assertEqual(row['purpose'], 'navigation')
        self.assertEqual(row['frame_id'], metadata.sequence)
        self.assertIsInstance(row['localization'], dict)
        self.assertEqual(row['localization']['position'], list(position))
        self.assertEqual(row['localization']['sigma'], round(sigma, 2))
        self.assertTrue(math.isfinite(row['age_seconds']))
        self.task._ocr_boxes.assert_not_called()
        self.keycap.assert_not_called()
        self.pixel.assert_called_once_with(frame)

    def test_departure_fix_retries_four_frames_then_rejects_drift_without_ocr(self):
        self.prepare()
        leg, _ = self.start_leg()
        self.adapter.wait = Mock()
        follow = mock_method(self.task, '_patrol_follow_route')
        for _ in range(4):
            self.queue_observation(position=(leg['from'][0] + 6. * UNITS + 1., leg['from'][1]),
                                   sigma=1., airborne=True, mount='mounted_air')
        with self.assertRaises(EggExecutionError) as caught:
            self.adapter._departure_fix(leg)
        self.assertEqual(caught.exception.code, 'departure_unverified')
        self.assertEqual(self.localizer.locate.call_count, 4)
        self.assertEqual(self.adapter.wait.call_args_list, [unittest.mock.call(.2)] * 3)
        rows = self.task._first_report['egg_observations']
        self.assertEqual(len(rows), 4)
        self.assertTrue(all(row['purpose'] == 'navigation' for row in rows))
        self.assertIsInstance(self.task._first_report['egg_departure_rejected']['error'], float)
        self.task._ocr_boxes.assert_not_called()
        self.keycap.assert_not_called()
        follow.assert_not_called()

    def test_departure_fix_rejects_large_sigma_and_nonairborne_frame(self):
        self.prepare()
        leg, _ = self.start_leg()
        self.adapter.wait = Mock()
        for _ in range(4):
            self.queue_observation(position=tuple(leg['from'][:2]), sigma=7. * UNITS,
                                   airborne=False, mount='mounted_air')
        with self.assertRaises(EggExecutionError) as caught:
            self.adapter._departure_fix(leg)
        self.assertEqual(caught.exception.code, 'departure_unverified')
        self.assertEqual(self.localizer.locate.call_count, 4)
        self.assertTrue(all(row['position'] == [float(v) for v in leg['from'][:2]]
                            for row in self.task._first_report['egg_observations']))
        self.task._ocr_boxes.assert_not_called()

    def test_fly_ground_observation_does_not_dispatch_navigation(self):
        self.prepare()
        leg, _ = self.start_leg()
        self.adapter.wait = Mock()
        for _ in range(4):
            self.queue_observation(position=tuple(leg['from'][:2]), airborne=False)
        follow = mock_method(self.task, '_patrol_follow_route')
        with self.assertRaises(EggExecutionError) as caught:
            self.adapter._departure_fix(leg)
        self.assertEqual(caught.exception.code, 'departure_unverified')
        follow.assert_not_called()
        self.task._ocr_boxes.assert_not_called()


if __name__ == '__main__':
    unittest.main()
