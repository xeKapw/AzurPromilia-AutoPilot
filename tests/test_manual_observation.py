"""常驻观察、清理交接、源时钟撤点；所有窗口和图像均用替身。"""
from copy import deepcopy
from pathlib import Path
from tempfile import TemporaryDirectory
import threading
import time
from types import SimpleNamespace as NS
import unittest
from unittest.mock import Mock, patch

from skibo.engine import EngineRuntime
from skibo.hud_host import HudHost
from skibo.hud_model import CONFIG_KEY, HudGeometry, project_snapshot
from skibo.manual_observation import ManualObservationService
from skibo.recording import RecordingService, _Session
from skibo.recording_observer import Observation, POSITION_TTL
from skibo.server.api import Api


def runtime():
    result = EngineRuntime(Path('.'))
    result.task = NS(enabled=False, paused=False, config={}, info={})
    result.runner = NS(stop=Mock(return_value=True), start=Mock(return_value=True))
    return result


class ImageSource:
    def __init__(self):
        self.focus = (11, 22)
        self.close = Mock()
        self.keys = Mock(side_effect=AssertionError('常驻观察不能读键'))
        self.relative = Mock(side_effect=AssertionError('常驻观察不能注册相对鼠标'))
        self.pause_relative = Mock(side_effect=AssertionError('常驻观察不接相对输入'))
    def foreground(self):
        return self.focus
    def frame(self, window):
        return object(), time.perf_counter()


class ManualObservationTests(unittest.TestCase):
    def wait(self, test, timeout=2):
        deadline = time.monotonic()+timeout
        while time.monotonic() < deadline:
            if test():
                return
            time.sleep(.01)
        self.fail('替身状态未按期到达')

    def test_image_only_focus_loss_withdraws_and_recording_handoff_waits_for_close(self):
        engine, source = runtime(), ImageSource()
        observer = NS(reset=Mock(), observe=Mock(return_value=Observation(position=(4, 9), heading=30)))
        service = ManualObservationService(engine)
        self.addCleanup(service.close)
        self.assertTrue(service.start('sprout_valley', lambda: source, lambda check: observer))
        self.wait(lambda: service.status()['current'] is not None)
        self.assertEqual(service.window(), (11,22))
        before = deepcopy(service.status()['current'])
        self.assertEqual(project_snapshot({'manual_observation':service.status()}).position, (4,9))
        source.focus = None
        self.wait(lambda: service.window() is None)
        self.assertIsNone(service.status()['current'])
        source.focus = (11,22)
        self.wait(lambda: service.status()['current'] is not None)
        self.assertGreater(service.status()['current']['captured_at'], before['captured_at'])
        lease = engine.acquire_recording(Mock())
        source.close.assert_called_once()
        self.assertFalse(engine.manual_observation_active)
        self.assertFalse(service.worker)
        self.assertTrue(engine.recording_active)
        source.keys.assert_not_called(); source.relative.assert_not_called(); source.pause_relative.assert_not_called()
        self.assertTrue(engine.release_recording(lease))

    def test_blocked_old_worker_keeps_lease_and_never_publishes_after_cancel(self):
        engine, source = runtime(), ImageSource()
        entered, release = threading.Event(), threading.Event()
        def observe(*args):
            entered.set(); release.wait(3)
            return Observation(position=(99,99))
        service = ManualObservationService(engine)
        observer = NS(reset=Mock(), observe=observe)
        try:
            service.start('sprout_valley', lambda: source, lambda check: observer)
            self.assertTrue(entered.wait(1))
            with self.assertRaisesRegex(RuntimeError, '清理'):
                engine.acquire_recording(Mock())
            self.assertTrue(engine.manual_observation_active)
            self.assertFalse(engine.recording_active)
            self.assertIsNone(service.status()['current']); self.assertIsNone(service.window())
            source.close.assert_not_called()
        finally:
            release.set(); self.assertTrue(service.close())
        self.assertFalse(engine.manual_observation_active)
        self.assertIsNone(service.status()['current']); source.close.assert_called_once()

    def test_source_ttl_is_not_renewed_by_repoll_or_texture_gap(self):
        service = ManualObservationService(runtime())
        service.worker = NS(is_alive=lambda:True)
        service.done.clear(); service.map_id='sprout_valley'; service.observation_id='manual'; service._wall_offset=1000
        with patch('skibo.manual_observation.time.perf_counter', return_value=10.) as clock:
            service._publish(9.9, Observation(position=(1,2)))
            first = service.status()['current']
            self.assertEqual(first['captured_at'], 9.9)
            self.assertEqual(first['expires'], 9.9+POSITION_TTL)
            clock.return_value=10.2
            service._publish(10.2, Observation(world_verified=True))
            self.assertEqual(service.status()['current'], first)
            clock.return_value=10.36
            self.assertIsNone(service.status()['current'])
            service._publish(10.36, Observation(waiting=True))
            self.assertIsNone(service.status()['current'])
            service._publish(9.9, Observation(position=(8,8)))
            self.assertIsNone(service.status()['current'])

    def test_manual_lease_cannot_start_while_real_owner_or_preparing_and_stop_revokes(self):
        engine = runtime()
        cancel = Mock()
        first = engine.acquire_manual_observation(cancel)
        self.assertFalse(engine.release_manual_observation(object()))
        with self.assertRaises(RuntimeError): engine.acquire_manual_observation(Mock())
        self.assertTrue(engine.panic_stop()); cancel.assert_called_once()
        self.assertTrue(engine.manual_observation_active)
        self.assertTrue(engine.release_manual_observation(first))
        engine.task.enabled=True
        with self.assertRaises(RuntimeError): engine.acquire_manual_observation(Mock())
        engine.task.enabled=False
        engine._pending_starts.add(object())
        with self.assertRaises(RuntimeError): engine.acquire_manual_observation(Mock())

    def test_patrol_start_closes_manual_before_runner_start_and_handoff_cannot_reacquire(self):
        engine = runtime()
        calls=[]
        lease = None
        def cancel():
            calls.append('manual-close')
            engine.release_manual_observation(lease)
            with self.assertRaises(RuntimeError): engine.acquire_manual_observation(Mock())
        lease = engine.acquire_manual_observation(cancel)
        engine.runner.start.side_effect=lambda: calls.append('task-start') or True
        self.assertTrue(engine.start())
        self.wait(lambda: 'task-start' in calls)
        self.assertEqual(calls[:2], ['manual-close','task-start'])
        self.assertFalse(engine.manual_observation_active)

    def test_cancel_during_handoff_cannot_revive_delayed_patrol_or_recording(self):
        for action in ('start','record'):
            engine=runtime()
            entered, release=threading.Event(),threading.Event()
            lease=None
            def cancel():
                entered.set();release.wait(2);engine.release_manual_observation(lease)
            lease=engine.acquire_manual_observation(cancel)
            answers=[]
            def request():
                try:
                    answers.append(engine.start() if action=='start' else engine.acquire_recording(Mock()))
                except RuntimeError as exc:
                    answers.append(str(exc))
            worker=threading.Thread(target=request)
            worker.start();self.assertTrue(entered.wait(1))
            # 急停改变取消代次；避免在本测试线程等待替身清理。
            with engine._lock: engine._start_generation+=1
            release.set();worker.join(2)
            self.assertFalse(worker.is_alive());engine.runner.start.assert_not_called()
            self.assertFalse(engine.recording_active)
            self.assertEqual(answers,[False] if action=='start' else ['录制启动已取消'])

    def test_unconfirmed_cleanup_keeps_lease_and_prevents_next_owner(self):
        engine, source=runtime(),ImageSource()
        source.close.side_effect=OSError('fixture cleanup')
        service=ManualObservationService(engine)
        service.start('sprout_valley',lambda:source,lambda check:NS(reset=Mock(),observe=Mock(return_value=Observation())))
        self.wait(lambda:service.window() is not None)
        service.close()
        self.assertTrue(engine.manual_observation_active)
        with self.assertRaisesRegex(RuntimeError,'清理'):engine.acquire_recording(Mock())
        self.assertFalse(engine.recording_active)
        self.assertIn('未完成清理',service.status()['stage'])

    def test_api_only_reconciles_explicit_preference_and_mock_never_opens_source(self):
        with TemporaryDirectory() as temp:
            engine = runtime()
            api = Api(engine, Path(temp), readonly=False)
            self.addCleanup(api.close_manual_observation)
            world = NS()
            api._viewer = NS(maps={'sprout_valley':world}, _map_names={'sprout_valley':('新芽山谷',)})
            with patch('skibo.recording_observer.ForegroundSource') as native, \
                 patch('skibo.recording_observer.production_observer') as observer, \
                 patch.object(api._manual, 'start', return_value=True) as start:
                api.reconcile_manual_observation(); start.assert_not_called()
                api.set_ui_preferences({'persistent_coordinates':True})
                api.reconcile_manual_observation(); start.assert_called_once()
                self.assertEqual(start.call_args.args[0], 'sprout_valley')
                native.assert_not_called(); observer.assert_not_called()
                engine.simulate=True; start.reset_mock()
                api.reconcile_manual_observation(); start.assert_not_called()
                self.assertEqual(list((Path(temp)/'config').iterdir()), [Path(temp)/'config/ui_preferences.json'])


class HudLifecycleTests(unittest.TestCase):
    def test_idle_and_nonpatrol_hidden_default_on_and_explicit_false_retained(self):
        engine = runtime()
        api = NS(readonly=False)
        host = HudHost(engine, api)
        self.addCleanup(host.close)
        self.assertTrue(host.config()[CONFIG_KEY])
        self.assertFalse(host.snapshot()['hud_visible'])
        engine.task.config[CONFIG_KEY]=False
        self.assertFalse(host.config()[CONFIG_KEY])
        engine.task.config={CONFIG_KEY:True, '运行模式':'录制模式'}
        engine.task.enabled=True; engine.runner.current_task=engine.task
        self.assertFalse(host.snapshot()['hud_visible'])
        engine.task.config['运行模式']='全地图巡航'
        self.assertTrue(host.snapshot()['hud_visible'])

    def test_manual_only_hud_has_no_start_stop_action_or_history_position(self):
        engine = runtime()
        engine.task.config={CONFIG_KEY:False}
        stamp=time.perf_counter()
        current=dict(x=1,y=2,heading=30,captured_at=stamp,expires=stamp+.4,expires_at_ms=int(time.time()*1000+400))
        observation=dict(status='observing',current=current,stage='只读观察')
        api = NS(readonly=False, manual_observation_status=lambda:observation,
                 manual_observation_window=lambda:(11,22))
        host=HudHost(engine,api)
        self.addCleanup(host.close)
        lease=engine.acquire_manual_observation(Mock())
        state=project_snapshot(host.snapshot())
        self.assertTrue(state.coordinates_only); self.assertEqual(state.action,'')
        self.assertEqual(state.position,(1,2)); self.assertEqual(state.points,())
        with patch('skibo.hud_model.time.perf_counter',return_value=stamp+.5):
            self.assertIsNone(project_snapshot(host.snapshot()).position)
        engine.release_manual_observation(lease)

    def test_recording_current_is_revoked_at_original_ttl_not_replaced_by_last_trace_point(self):
        service=RecordingService(object())
        session=_Session('sprout_valley','长按空格',object())
        service.session=session
        stamp=time.perf_counter()
        session.trace.points=[dict(x=999,y=999,t=0.,segment=1,heading=4)]
        session.current=dict(x=1,y=2,heading=30,captured_at=stamp,expires=stamp+.4,
                             expires_at_ms=int(time.time()*1000+400))
        with patch('skibo.recording.time.perf_counter',return_value=stamp+.1):
            state=project_snapshot(service.status())
            self.assertEqual(state.position,(1,2))
        with patch('skibo.recording.time.perf_counter',return_value=stamp+.5):
            self.assertIsNone(service.status()['recording']['current'])
            self.assertIsNone(project_snapshot(service.status()).position)
        self.assertEqual(session.trace.points[0]['x'],999)
