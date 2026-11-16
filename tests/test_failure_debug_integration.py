"""失败原帧接线：仅内存帧、模拟飞行与临时目录，不连接游戏。"""
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, patch

import cv2
import numpy as np

from src.core.base_game_task import BaseGameTask
from src.image.character_heading import CharacterHeading
from src.image.heading_manager import CharacterHeadingFacade
from src.map.geometry import Point
from src.map.patrol_failure_evidence import PatrolFailureEvidence
from src.map.patrol_routes import PatrolRoute, RouteWaypoint
from src.map.wasd_navigation import Context, Measurement, NavigationError
from src.tasks.onetime.special_kibo_scan_task import SpecialKiboScanTask, migrate_scan_mode_value, _NO_MIGRATION
from tools.camera_navigation_sim import fixture, short_route


class FailureDebugIntegrationTests(unittest.TestCase):
    def setUp(self):
        self.temp=TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root=Path(self.temp.name)
        self.task=SpecialKiboScanTask(metadata_only=True)
        self.task.data_root=self.root
        self.task.config={'地图':'test','运行模式':'全地图巡航','失败截图调试':True}
        self.task.log_info=MagicMock()
        self.task._flight=MagicMock()
        self.task._flight._held_keys=set()
        self.task._first_out=self.root/'run'
        self.task._first_report={'map_id':'test','stage':'navigation','route_cursor':3}
        self.task._patrol_active_route_id='206'
        self.now=100.
        self.task._patrol_failure_evidence=PatrolFailureEvidence(clock=lambda:self.now)
        self.task.metadata_for_frame=MagicMock(return_value=None)

    def frame(self,value=23):
        return np.full((40,60,3),value,np.uint8)

    def saved(self):
        records=self.task._first_report['failure_debug']
        self.assertEqual(len(records),1)
        record=records[0]
        return record,Path(record['output_dir'])

    def test_default_off_does_not_inspect_or_copy_capture(self):
        self.assertIs(self.task.default_config['失败截图调试'],False)
        self.task._patrol_failure_evidence=None
        frame=self.frame()
        with patch.object(BaseGameTask,'next_frame',return_value=frame), \
                patch('src.map.patrol_failure_evidence.PatrolFailureEvidence',side_effect=AssertionError('off')):
            self.assertIs(self.task.next_frame(),frame)
            self.task._patrol_remember_heading_failure(frame,captured_at=99.,frame_id=1,details={})
            self.task._patrol_freeze_failure('test')
            self.task._patrol_write_failure()
        self.task.metadata_for_frame.assert_not_called()
        self.assertFalse(list(self.root.iterdir()))

    def test_capture_is_paired_before_validation_and_frozen_before_cleanup(self):
        raw=self.frame(37)
        self.task.metadata_for_frame.return_value=SimpleNamespace(timestamp=98.,sequence=7)
        with patch.object(BaseGameTask,'next_frame',return_value=raw):
            self.task.next_frame()
        self.task._patrol_freeze_failure('navigation failed')
        raw[:]=200
        self.task.metadata_for_frame.return_value=SimpleNamespace(timestamp=101.,sequence=8)
        with patch.object(BaseGameTask,'next_frame',return_value=self.frame(99)):
            self.task.next_frame()
        self.task._patrol_write_failure()
        self.task._patrol_write_failure()
        result,directory=self.saved()
        frame=result['frames']['latest_capture']
        self.assertEqual((frame['captured_at'],frame['frame_id'],frame['age_at_failure']),(98.,7,2.))
        self.assertEqual(result['context']['route_id'],'206')
        self.assertTrue(np.all(cv2.imread(str(directory/frame['image']))==37))

    def test_writer_waits_for_release_and_error_does_not_replace_failure(self):
        self.task._patrol_remember_failure_frame(self.frame(),kind='latest_capture',captured_at=99.)
        self.task._patrol_freeze_failure('original failure')
        self.task._flight._held_keys={'w'}
        self.task._patrol_write_failure()
        self.assertFalse(list(self.root.iterdir()))
        self.task._flight._held_keys.clear()
        with patch('cv2.imencode',side_effect=OSError('disk simulation')):
            self.task._patrol_write_failure()
        result,_=self.saved()
        self.assertFalse(result['ok'])
        self.assertEqual(result['failure']['status'],'original failure')

    def test_final_heading_rejection_bypasses_queue_cap_and_survives_reanchor(self):
        collector=self.task._patrol_failure_evidence
        facade=CharacterHeadingFacade(self.root,failure_capture=self.task._patrol_remember_heading_failure)
        self.addCleanup(facade.close)
        facade._legacy_reader=MagicMock()
        facade._legacy_reader.read.return_value=CharacterHeading(reason='synthetic rejection')
        with patch.object(facade,'_submit',return_value=False):
            for index in range(20):
                stamp=80.+index
                facade.set_context(run_id='run',route_id='206',captured_at=stamp,frame_id=str(index))
                facade.read(self.frame(index),source='minimap_arrow')
        facade.reset('bigmap_reanchor')
        facade._legacy_reader.read.return_value=CharacterHeading(heading=90.)
        facade.set_context(captured_at=99.5,frame_id='bigmap')
        facade.read(self.frame(150),source='bigmap_arrow')
        self.task._patrol_freeze_failure('after recovery')
        self.task._patrol_write_failure()
        result,directory=self.saved()
        rejection=result['frames']['latest_heading_rejection']
        self.assertEqual(rejection['captured_at'],99.)
        self.assertEqual(rejection['details']['sequence'],20)
        self.assertTrue(np.all(cv2.imread(str(directory/rejection['image']))==19))
        collector.reset()
        self.task._patrol_active_route_id='207'
        self.now=102.
        self.task._patrol_freeze_failure('next route setup')
        self.task._patrol_write_failure()
        second=self.task._first_report['failure_debug'][-1]
        self.assertFalse(second['frames']['latest_heading_rejection']['available'])
        self.assertEqual(second['context']['route_id'],'207')

    def test_fallback_success_is_not_a_failure_and_callback_error_is_diagnostic(self):
        callback=MagicMock(side_effect=OSError('cache failure'))
        facade=CharacterHeadingFacade(self.root,mode='experimental',failure_capture=callback)
        self.addCleanup(facade.close)
        facade._exp_reader=MagicMock()
        facade._exp_reader.read.return_value=CharacterHeading(reason='exp rejection')
        facade._legacy_reader=MagicMock()
        facade._legacy_reader.read.return_value=CharacterHeading(heading=90.)
        frame=self.frame()
        self.assertEqual(facade.read(frame,source='minimap_arrow').heading,90.)
        callback.assert_not_called()
        facade._legacy_reader.read.return_value=CharacterHeading(reason='both rejected')
        self.assertIsNone(facade.read(frame,source='minimap_arrow').heading)
        self.assertIn('cache failure',facade.diagnostics['failure_capture_error'])

    def test_setup_failure_is_written_before_cleanup_failure(self):
        self.task._patrol_control_config=MagicMock(return_value={'mode':'固定镜头 WASD'})
        self.task._wasd_context_now=MagicMock(return_value='synthetic')
        raw=self.frame(41)
        def fail():
            self.task._patrol_remember_failure_frame(raw,kind='latest_capture',captured_at=99.)
            raise NavigationError('original setup failure')
        self.task.validate_detection_assets=MagicMock(side_effect=fail)
        self.task._special_flush=MagicMock(side_effect=OSError('cleanup failure'))
        with self.assertRaises(OSError):
            self.task._run_short_patrol(full_map=True)
        report=json.loads((self.task._first_out/'summary.json').read_text(encoding='utf-8'))
        self.assertIn('original setup failure',report['status'])
        self.assertIn('cleanup failure',report['cleanup_error'])
        self.assertEqual(len(report['failure_debug']),1)
        self.assertIn('original setup failure',report['failure_debug'][0]['failure']['status'])
        self.assertTrue(report['finalized'])
        self.assertIsNone(self.task._patrol_failure_evidence)

    def test_camera_exception_and_bounded_exit_freeze_before_brake(self):
        for bounded in (False,True):
            with self.subTest(bounded=bounded):
                runner,task,_,clock=fixture(short_route((500.,0.)))
                self.addCleanup(task._flight.release_all)
                runner.cursor=1
                runner._forward(Point(500.,0.))
                clock.sleep(1.1)
                events=[]
                task._patrol_freeze_failure=lambda status,**kwargs: events.append(('freeze',status))
                stop=runner._stop
                def stopped(*args,**kwargs):
                    events.append(('stop',None))
                    return stop(*args,**kwargs)
                with patch.object(runner,'_stop',side_effect=stopped):
                    if bounded:
                        runner.route_cap=0
                        self.assertIn('bounded',runner.run()['status'])
                    else:
                        with patch.object(runner,'_sense',side_effect=NavigationError('original camera failure')):
                            with self.assertRaisesRegex(NavigationError,'original camera failure'):
                                runner.run()
                self.assertEqual(events[0][0],'freeze')
                self.assertTrue(any(kind=='stop' for kind,_ in events))
                self.assertFalse(task._flight._held_keys)

    def test_multiroute_failure_is_saved_before_next_route_without_contaminating_success(self):
        task=self.task
        task.config.update({'扫描方式':'航点位巡航','米↔单位换算':1.})
        task._patrol_control_config=MagicMock(return_value={'mode':'固定镜头 WASD'})
        task._wasd_context_now=MagicMock(return_value='synthetic')
        routes=[PatrolRoute(rid,rid,(RouteWaypoint(rid+'-0',0.,0.),RouteWaypoint(rid+'-1',100.,0.)))
                for rid in ('206','207')]
        world=SimpleNamespace(boundary=[],holes=[],teleports=[{'x':0.,'y':0.,'name':'TP'}],
                              bosses=[],minimap=SimpleNamespace(radius_m=45.))
        task._registry=MagicMock()
        task._registry.get.return_value=world
        context=Context('test','fixed','speed','session')
        task._wasd_context_now=MagicMock(return_value=context)
        origin=Measurement(Point(0.,0.),100.,'frame',context,False,source='tp_observation_cache')
        task._patrol_start_origin=MagicMock(return_value=(origin,2.))
        task._patrol_selected_routes=MagicMock(return_value=routes)
        task._patrol_load_base_image=MagicMock(return_value=self.frame())
        task._patrol_reference_speed=MagicMock(return_value=None)
        task._speed_gain=MagicMock(return_value=1.)
        task._patrol_arrival_heading=0.
        task._patrol_wasd_brake=MagicMock()
        for name in ('validate_detection_assets','sleep','_patrol_budget','_patrol_ensure_world_screen',
                     '_patrol_preflight_resolution',
                     '_patrol_ensure_clean_start','info_set','_first_stage','_patrol_takeoff','_patrol_record',
                     '_patrol_minimap_reset','_patrol_minimap_reset_localization_state',
                     '_patrol_ensure_route_corridor','_patrol_build_minimap_matcher','_special_flush',
                     '_patrol_save_stop_frame','_first_failure_close_map','_patrol_flush_heading_reader'):
            setattr(task,name,MagicMock())
        def teleport(*args):
            if task._patrol_active_route_id=='207':
                self.assertEqual(len(task._first_report['failure_debug']),1)
                task._first_report['route_cursor']=13
                self.assertFalse(task._patrol_failure_following)
            return origin,2.
        task._patrol_teleport=MagicMock(side_effect=teleport)
        def follow(*args,**kwargs):
            rid=task._patrol_active_route_id
            task._patrol_remember_failure_frame(self.frame(40 if rid=='206' else 90),
                kind='latest_capture',captured_at=99.,frame_id=rid)
            return {'status':'bounded test' if rid=='206' else 'complete','pulses':1,'waypoints':2,'passed':[]}
        task._patrol_follow_route=MagicMock(side_effect=follow)
        store=MagicMock()
        store.pending.return_value=['synthetic']
        store.snapshot.return_value={}
        controller=SimpleNamespace(speed=12.,heading=0.)
        prefix='src.tasks.onetime.special_kibo_scan_task.'
        with patch(prefix+'load_patrol_points',return_value=SimpleNamespace(points=[])), \
                patch(prefix+'map_identity',return_value='test'), \
                patch(prefix+'DailyPatrolStore',return_value=store), \
                patch(prefix+'BigMapRegistrar'),patch(prefix+'CruiseTestController',return_value=controller), \
                patch(prefix+'MotionLearning'),patch(prefix+'segment_allowed',return_value=True), \
                patch(prefix+'threading.Thread'), \
                patch('src.image.actual_special_kibo.ActualSpecialKiboDetector'), \
                patch('src.map.discovery_journal.DiscoveryJournal'), \
                patch('src.map.special_kibo_sightings.SpecialKiboSightings',return_value=SimpleNamespace(path='synthetic')), \
                patch('src.map.boss_sites.boss_sites',return_value=[]), \
                patch('src.map.boss_sites.spawns_without_bosses',return_value=[]):
            task._run_short_patrol(full_map=True)
        report=json.loads((task._first_out/'summary.json').read_text(encoding='utf-8'))
        self.assertEqual(len(report['failure_debug']),1)
        failed=report['failure_debug'][0]
        self.assertEqual(failed['context']['route_id'],'206')
        self.assertEqual(failed['failure']['status'],'bounded test')
        self.assertEqual([row['status'] for row in report['routes_completed']],['bounded test','complete'])
        image=Path(failed['output_dir'])/failed['frames']['latest_capture']['image']
        self.assertTrue(np.all(cv2.imread(str(image))==40))
        self.assertIsNone(task._patrol_failure_evidence)

    def test_next_route_setup_has_no_previous_route_cursor(self):
        self.task._patrol_failure_following=False
        self.task._first_report['route_cursor']=13
        self.task._patrol_active_route_id='207'
        self.task._patrol_freeze_failure('teleport failed')
        self.task._patrol_write_failure()
        result,_=self.saved()
        self.assertEqual(result['context']['route_id'],'207')
        self.assertIsNone(result['context']['cursor'])

    def test_checkpoint_failure_still_clears_buffer(self):
        self.task._patrol_control_config=MagicMock(return_value={'mode':'固定镜头 WASD'})
        self.task._wasd_context_now=MagicMock(return_value='synthetic')
        self.task.validate_detection_assets=MagicMock(side_effect=NavigationError('original failure'))
        for method in ('_special_flush','_patrol_save_stop_frame','_first_failure_close_map',
                       '_patrol_ensure_world_screen','_patrol_flush_heading_reader'):
            setattr(self.task,method,MagicMock())
        self.task._patrol_checkpoint=MagicMock(side_effect=OSError('summary write failed'))
        with self.assertRaisesRegex(OSError,'summary write failed'):
            self.task._run_short_patrol(full_map=True)
        self.assertIsNone(self.task._patrol_failure_evidence)
        self.assertEqual(len(self.task._first_report['failure_debug']),1)
        self.assertIn('original failure',self.task._first_report['failure_debug'][0]['failure']['status'])

    def test_run_reset_recreates_hud_and_preserves_legacy_scan_value(self):
        self.task._hud_monitor=object()
        with patch.object(self.task,'_cleanup'),patch.object(self.task,'_patrol_minimap_reset'), \
                patch('src.tasks.onetime.special_kibo_scan_task.FlightController'):
            self.task._reset_run()
        self.assertIsNone(self.task._hud_monitor)
        self.assertIsNone(self.task._patrol_failure_evidence)
        for mode in ('航点位巡航','奇波点位巡航'):
            self.assertIs(migrate_scan_mode_value({'扫描方式':mode},'扫描方式'),_NO_MIGRATION)
        self.assertEqual(migrate_scan_mode_value({'扫描方式':'蛇形'},'扫描方式'),'航点位巡航')


if __name__=='__main__':
    unittest.main()
