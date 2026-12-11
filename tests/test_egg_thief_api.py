"""偷蛋一次性交接、取消及API门控；只用假引擎、临时目录和内存请求。"""
from __future__ import annotations

from contextlib import nullcontext
import copy
from pathlib import Path
from tempfile import TemporaryDirectory
import threading
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from skibo.engine import EngineRuntime
from skibo.server.api import Api


class FakeEggRun:
    def __init__(self):
        self.plan = {'map_id': 'sprout_valley', 'cycle_start': 0, 'targets': []}
        self.run_id = 'run-1'
        self.cancel_event = threading.Event()
        self.state = 'preparing'
        self.finished = []

    def snapshot(self):
        return {'run_id': self.run_id, 'status': self.state, 'phase': self.state}

    def finish(self, status, reason=''):
        if self.state not in ('completed', 'cancelled', 'failed'):
            self.state = status
            self.finished.append((status, reason))
        return self.snapshot()


class EggRuntimeTests(unittest.TestCase):
    def setUp(self):
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.runtime = EngineRuntime(Path(temporary.name))
        self.task = SimpleNamespace(enabled=False, paused=False, metadata_only=False,
                                    config={}, default_config={}, exit_event=threading.Event(), info={})
        self.runtime.task = self.task
        self.runner = SimpleNamespace(_lock=threading.RLock(), stopping=False, current_task=None,
                                      cleanup_error=None, thread=None, exit_event=threading.Event(),
                                      start=Mock(return_value=True), resume=Mock(return_value=True),
                                      stop=Mock(return_value=True))
        self.runtime.runner = self.runner
        self.queue = []
        self.runtime._run_action = lambda name, action: self.queue.append((name, action)) or True
        self.enterContext(patch.object(self.runtime, '_observation_handoff', side_effect=lambda: nullcontext()))
        self.enterContext(patch('subprocess.Popen', side_effect=AssertionError('No real process')))

    def test_queued_handoff_is_not_exposed_before_runner_admission(self):
        run = FakeEggRun()
        self.assertTrue(self.runtime.start(guard=lambda: True, egg_thief=run))
        self.assertFalse(hasattr(self.task, '_egg_thief_once'))
        self.assertEqual(self.runtime.snapshot()['task_kind'], 'egg_thief')
        self.queue.pop(0)[1]()
        self.assertIs(self.task._egg_thief_once, run)
        self.runner.start.assert_called_once_with()
        self.assertEqual(run.finished, [])
        self.assertFalse(self.runtime._pending_starts)

    def test_stop_before_queue_dispatch_cannot_start_stale_plan(self):
        run = FakeEggRun()
        self.runtime.start(guard=lambda: True, egg_thief=run)
        self.runtime.stop()
        self.assertTrue(run.cancel_event.is_set())
        self.queue[0][1]()
        self.queue[1][1]()
        self.runner.start.assert_not_called()
        self.assertEqual(run.state, 'cancelled')
        self.assertFalse(self.runtime._pending_starts)

    def test_start_failure_clears_one_shot_and_finalizes_run(self):
        run = FakeEggRun()
        self.runner.start.return_value = False
        self.runtime.start(guard=lambda: True, egg_thief=run)
        with self.assertRaisesRegex(RuntimeError, '启动任务失败'):
            self.queue.pop(0)[1]()
        self.assertIsNone(self.task._egg_thief_once)
        self.assertEqual(run.state, 'failed')
        self.assertFalse(self.runtime._pending_starts)

    def test_double_start_and_regular_start_cannot_steal_active_egg_run(self):
        run = FakeEggRun()
        self.runtime.start(guard=lambda: True, egg_thief=run)
        with self.assertRaises(RuntimeError):
            self.runtime.start(guard=lambda: True, egg_thief=FakeEggRun())
        self.queue.pop(0)[1]()
        with self.assertRaisesRegex(ValueError, '偷蛋任务尚未结束'):
            self.runtime.start(guard=lambda: True)
        self.assertIs(self.runtime._egg_thief_run, run)

    def test_stop_sets_cancel_before_cleanup_and_preserves_cleanup_failure(self):
        run = FakeEggRun()
        self.runtime._egg_thief_run = run
        self.runner.stop.return_value = False
        self.runtime.stop()
        self.assertTrue(run.cancel_event.is_set())
        with self.assertRaisesRegex(RuntimeError, '清理|释放未确认'):
            self.queue.pop(0)[1]()
        self.assertEqual(run.state, 'preparing')
        self.assertEqual(self.runtime.snapshot()['egg_thief']['status'], 'cancelling')

    def test_egg_cannot_resume_paused_normal_patrol(self):
        self.task.enabled = self.task.paused = True
        with self.assertRaisesRegex(ValueError, '先停止当前任务'):
            self.runtime.start(guard=lambda: True, egg_thief=FakeEggRun())
        self.runner.start.assert_not_called()

    def test_queued_egg_cannot_resume_a_normal_patrol_paused_after_admission(self):
        run = FakeEggRun()
        self.runtime.start(guard=lambda: True, egg_thief=run)
        self.task.enabled = self.task.paused = True
        with self.assertRaisesRegex(ValueError, '先停止当前任务'):
            self.queue.pop(0)[1]()
        self.runner.resume.assert_not_called()
        self.runner.start.assert_not_called()
        self.assertFalse(hasattr(self.task, '_egg_thief_once'))
        self.assertEqual(run.state, 'failed')
        self.assertFalse(self.runtime._pending_starts)

    def test_config_guard_is_checked_only_before_handoff_and_cancel_guard_stays_live(self):
        run = FakeEggRun()
        self.task.config = {'地图': '弗利斯城邦'}
        before = dict(self.task.config)
        config_guard = Mock(side_effect=lambda: self.task.config == before)
        self.runtime.start(guard=config_guard, egg_thief=run)

        def consume():
            self.assertIs(self.task._egg_thief_once, run)
            self.task._egg_thief_once = None
            self.task.config = {'地图': '新芽山谷', 'temporary': True}
            checks = config_guard.call_count
            self.assertTrue(self.task._patrol_recovery_guard())
            self.assertEqual(config_guard.call_count, checks)
            return True

        self.runner.start.side_effect = consume
        self.queue.pop(0)[1]()
        self.assertEqual(run.finished, [])
        self.runtime.stop()
        self.assertTrue(run.cancel_event.is_set())
        self.assertFalse(self.task._patrol_recovery_guard())

    def test_configuration_change_while_queued_rejects_handoff(self):
        run = FakeEggRun()
        permitted = True
        self.runtime.start(guard=lambda: permitted, egg_thief=run)
        permitted = False
        self.queue.pop(0)[1]()
        self.runner.start.assert_not_called()
        self.assertFalse(hasattr(self.task, '_egg_thief_once'))
        self.assertEqual(run.state, 'failed')
        self.assertFalse(self.runtime._pending_starts)

    def test_finish_write_failure_does_not_mask_runner_start_error_or_leave_once(self):
        run = FakeEggRun()
        run.finish = Mock(side_effect=OSError('disk full'))
        self.runner.start.side_effect = RuntimeError('runner rejected')
        self.runtime.start(guard=lambda: True, egg_thief=run)
        with self.assertLogs('skibo.engine', 'ERROR'), self.assertRaisesRegex(RuntimeError, 'runner rejected'):
            self.queue.pop(0)[1]()
        self.assertIsNone(self.task._egg_thief_once)
        self.assertIsNone(self.task._patrol_recovery_guard)
        self.assertFalse(self.runtime._pending_starts)

    def test_queue_rejection_finishes_run_without_leaking_pending_start(self):
        run = FakeEggRun()
        self.runtime._run_action = Mock(return_value=False)
        self.assertFalse(self.runtime.start(guard=lambda: True, egg_thief=run))
        self.runner.start.assert_not_called()
        self.assertEqual(run.state, 'failed')
        self.assertFalse(self.runtime._pending_starts)
        self.assertFalse(hasattr(self.task, '_egg_thief_once'))

    def test_stop_releases_before_finish_even_when_manifest_write_fails(self):
        run = FakeEggRun()
        self.runtime._egg_thief_run = self.task._egg_thief_once = run
        events = []

        def release():
            self.assertTrue(run.cancel_event.is_set())
            events.append('release')
            return True

        def finish(*args):
            self.assertTrue(run.cancel_event.is_set())
            self.assertIsNone(self.task._egg_thief_once)
            events.append('finish')
            raise OSError('disk full')

        self.runner.stop.side_effect = release
        run.finish = finish
        self.runtime.stop()
        with self.assertLogs('skibo.engine', 'ERROR'):
            self.queue.pop(0)[1]()
        self.assertEqual(events, ['release', 'finish'])

    def test_panic_cancels_queued_run_before_release_and_manifest(self):
        run = FakeEggRun()
        self.runtime.start(guard=lambda: True, egg_thief=run)
        events = []
        original_finish = run.finish

        def release():
            self.assertTrue(run.cancel_event.is_set())
            events.append('release')
            return True

        def finish(*args):
            self.assertTrue(run.cancel_event.is_set())
            events.append('finish')
            return original_finish(*args)

        self.runner.stop.side_effect = release
        run.finish = finish
        self.assertTrue(self.runtime.panic_stop())
        self.assertEqual(events, ['release'])
        for _, callback in self.queue:
            callback()
        self.runner.start.assert_not_called()
        self.assertEqual(run.state, 'cancelled')
        self.assertFalse(self.runtime._pending_starts)

    def test_panic_retries_release_when_disabled_task_still_has_egg_cleanup(self):
        run = FakeEggRun()
        self.runtime._egg_thief_run = run
        self.runner.cleanup_error = 'release unconfirmed'
        self.assertTrue(self.runtime.panic_stop())
        self.runner.stop.assert_called_once()
        self.assertTrue(run.cancel_event.is_set())
        self.queue.pop(0)[1]()
        self.assertEqual(run.state, 'cancelled')

    def test_shutdown_finishes_queued_run_even_without_task_once(self):
        run = FakeEggRun()
        self.runtime.start(guard=lambda: True, egg_thief=run)
        self.runtime.shutdown()
        self.assertTrue(run.cancel_event.is_set())
        self.assertTrue(self.task.exit_event.is_set())
        self.assertTrue(self.runner.exit_event.is_set())
        self.assertEqual(run.state, 'cancelled')
        self.assertFalse(self.runtime._pending_starts)
        self.queue.pop(0)[1]()
        self.runner.start.assert_not_called()

    def test_shutdown_releases_before_failing_manifest_and_attempts_every_resource(self):
        run = FakeEggRun()
        self.runtime._egg_thief_run = self.task._egg_thief_once = run
        events = []
        original_generation = self.runtime._start_generation
        event_set = run.cancel_event.set

        def cancel():
            self.assertEqual(self.runtime._start_generation, original_generation)
            events.append('cancel')
            event_set()

        run.cancel_event.set = cancel

        def release():
            self.assertTrue(run.cancel_event.is_set())
            self.assertTrue(self.task.exit_event.is_set())
            self.assertTrue(self.runner.exit_event.is_set())
            events.append('release')
            return True

        def close(name, fail=False):
            self.assertTrue(run.cancel_event.is_set())
            events.append(name)
            if fail:
                raise OSError(name)

        self.runner.stop.side_effect = release
        self.runtime._manual_lease = (object(), lambda: close('manual', True))
        self.runtime._recording_lease = (object(), lambda: close('recording'))
        self.runtime._panic = SimpleNamespace(stop=lambda: close('hotkey'))
        self.runtime._start_hotkey = SimpleNamespace(stop=lambda: close('start_hotkey'))
        run.finish = lambda *args: close('finish', True)
        with self.assertLogs('skibo.engine', 'ERROR'):
            self.runtime.shutdown()
        self.assertEqual(events, ['cancel', 'release', 'manual', 'recording', 'hotkey', 'start_hotkey', 'finish'])
        self.assertIsNone(self.task._egg_thief_once)

    def test_shutdown_unconfirmed_release_keeps_run_cancelling(self):
        run = FakeEggRun()
        self.runtime._egg_thief_run = self.task._egg_thief_once = run
        self.runner.stop.return_value = False
        with self.assertLogs('skibo.engine', 'ERROR'):
            self.runtime.shutdown()
        self.assertTrue(run.cancel_event.is_set())
        self.assertEqual(run.finished, [])
        self.assertEqual(self.runtime.snapshot()['egg_thief']['status'], 'cancelling')

    def test_shutdown_attempts_release_before_waiting_for_stuck_action(self):
        run = FakeEggRun()
        self.runtime._egg_thief_run = run
        self.runtime._action_thread = Mock(is_alive=Mock(return_value=True))
        self.runtime._action_thread.join.side_effect = lambda **kw: self.runner.stop.assert_called_once()
        with self.assertLogs('skibo.engine', 'ERROR'):
            self.runtime.shutdown()
        self.assertTrue(run.cancel_event.is_set())
        self.assertEqual(run.state, 'cancelled')


class EggApiTests(unittest.TestCase):
    def setUp(self):
        self.api = Api.__new__(Api)
        self.api.readonly = False
        self.api._lock = threading.RLock()
        self.api.map_revision = 11
        self.api._override = {}
        self.api._resource_setup = None
        self.task = SimpleNamespace(config={'地图': '弗利斯城邦', '按键_交互': 'g'}, default_config={})
        self.runtime = SimpleNamespace(simulate=False, task=self.task, start_guard=lambda: lambda: True,
                                       snapshot=lambda: {})
        self.api.runtime = self.runtime
        self.world = SimpleNamespace(id='sprout_valley', name='新芽山谷')
        self.viewer = SimpleNamespace(maps={'sprout_valley': self.world},
                                      all_eggs=Mock(return_value={'map_id': 'sprout_valley', 'records': []}))
        self.api._vd = lambda: self.viewer
        self.service = Mock()
        self.api._egg_service = lambda: self.service
        self.api.command = Mock(return_value={'ok': True})

    def command_fixture(self):
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.runtime = EngineRuntime(Path(temporary.name))
        self.runtime.task = self.task
        self.api.runtime = self.runtime
        self.task.enabled = self.task.paused = False
        self.task.info = {}
        self.task.validate_detection_assets = Mock()
        self.task.validate_patrol_resolution = Mock()
        self.task._patrol_validate_scheme = Mock()
        self.runner = SimpleNamespace(_lock=threading.RLock(), start=Mock(return_value=True),
                                      thread=None, current_task=None, stopping=False, cleanup_error=None)
        self.runtime.runner = self.runner
        self.actions = []
        self.runtime._run_action = lambda name, callback: self.actions.append(callback) or True
        self.viewer.maps['felis'] = SimpleNamespace(id='felis', name='弗利斯城邦')
        self.viewer._map_names = {mid: (world.name,) for mid, world in self.viewer.maps.items()}
        self.api.gates = Mock(return_value={'rows': [{'ok': True, 'text': 'mock gate'}]})
        self.preferences = {'persistent_scan': True, 'persistent_auto_refresh': True,
                            'persistent_coverage': '60m', 'last_map_id': 'felis'}
        self.api._preferences = SimpleNamespace(read=Mock(side_effect=lambda: copy.deepcopy(self.preferences)),
                                               patch=Mock(side_effect=self.preferences.update))
        self.api._manual = Mock()
        self.api._manual_preference_generation = 7
        self.api.command = Api.command.__get__(self.api, Api)
        self.enterContext(patch('skibo.live_setup.navigation_image_shape', return_value=(24, 24)))
        self.enterContext(patch('subprocess.Popen', side_effect=AssertionError('No real process')))

    def test_real_egg_command_preserves_preferences_and_skips_ordinary_scheme_validator(self):
        self.command_fixture()
        before_config, before_preferences = copy.deepcopy(self.task.config), copy.deepcopy(self.preferences)
        self.task._patrol_validate_scheme.side_effect = ValueError('普通巡航方案不适用于本次偷蛋')
        run = FakeEggRun()
        result = self.api.command('start', egg_thief=run)
        self.assertEqual(result, {'ok': True, 'action': 'start'})
        self.assertEqual(len(self.actions), 1)
        self.actions.pop(0)()
        self.runner.start.assert_called_once_with()
        self.assertIs(self.task._egg_thief_once, run)
        self.task._patrol_validate_scheme.assert_not_called()
        self.task.validate_detection_assets.assert_called()
        self.task.validate_patrol_resolution.assert_called()
        self.api.gates.assert_called_once_with()
        self.api._preferences.patch.assert_not_called()
        self.assertEqual(self.preferences, before_preferences)
        self.assertEqual(self.task.config, before_config)
        self.assertEqual(self.api._manual_preference_generation, 7)
        self.api._manual.set_scan_enabled.assert_not_called()
        self.api._manual.set_auto_refresh.assert_not_called()

    def test_real_normal_command_validates_scheme_and_disables_persistent_preferences(self):
        self.command_fixture()
        before_config = copy.deepcopy(self.task.config)
        result = self.api.command('start')
        self.assertEqual(result, {'ok': True, 'action': 'start'})
        self.assertEqual(len(self.actions), 1)
        self.actions.pop(0)()
        self.runner.start.assert_called_once_with()
        self.assertIsNone(self.task._egg_thief_once)
        self.task._patrol_validate_scheme.assert_called_once_with()
        self.task.validate_detection_assets.assert_called()
        self.task.validate_patrol_resolution.assert_called()
        self.api.gates.assert_called_once_with()
        self.api._preferences.patch.assert_called_once_with(
            {'persistent_scan': False, 'persistent_auto_refresh': False})
        self.assertEqual(self.preferences, {'persistent_scan': False, 'persistent_auto_refresh': False,
                                           'persistent_coverage': '60m', 'last_map_id': 'felis'})
        self.assertEqual(self.task.config, before_config)
        self.assertEqual(self.api._manual_preference_generation, 8)
        self.api._manual.set_scan_enabled.assert_called_once_with(False)
        self.api._manual.set_auto_refresh.assert_called_once_with(False)

    def test_preview_does_not_start_or_change_saved_config(self):
        before = copy.deepcopy(self.task.config)
        self.service.preview.return_value = {'plan_id': 'p'}
        result = self.api.egg_thief_preview('sprout_valley', ['target'], True)
        self.assertEqual(result, {'plan_id': 'p'})
        call = self.service.preview.call_args
        self.assertEqual(call.kwargs['config']['__egg_thief_map_revision'], '11')
        self.assertTrue(call.kwargs['include_suspected'])
        self.assertEqual(before, self.task.config)
        self.api.command.assert_not_called()

    def test_readonly_start_never_claims_plan(self):
        self.api.readonly = True
        self.assertFalse(self.api.egg_thief_start('sprout_valley', 'p')['ok'])
        self.service.claim.assert_not_called()
        self.api.command.assert_not_called()

    def test_busy_start_never_claims_plan(self):
        self.runtime.snapshot = lambda: {'preparing': True}
        self.assertFalse(self.api.egg_thief_start('sprout_valley', 'p')['ok'])
        self.service.claim.assert_not_called()

    def test_claim_dispatch_failure_is_terminal(self):
        run = FakeEggRun()
        self.service.claim.return_value = run
        self.api.command.return_value = {'ok': False, 'error': 'busy'}
        result = self.api.egg_thief_start('sprout_valley', 'p')
        self.assertFalse(result['ok'])
        self.assertEqual(run.state, 'failed')
        self.assertIs(self.api.command.call_args.kwargs['egg_thief'], run)

    def test_wrong_map_and_readonly_skip_are_rejected(self):
        with self.assertRaisesRegex(ValueError, '新芽山谷'):
            self.api.egg_thief_candidates('felis')
        self.api.readonly = True
        self.assertFalse(self.api.egg_thief_skip('sprout_valley', 'r', 't', 'a')['ok'])
        self.service.skip.assert_not_called()

    def test_dispatch_failure_stays_structured_when_finish_cannot_write(self):
        run = FakeEggRun()
        run.finish = Mock(side_effect=OSError('disk full'))
        self.service.claim.return_value = run
        self.api.command.return_value = {'ok': False, 'error': 'busy'}
        with self.assertLogs('skibo.engine', 'ERROR'):
            result = self.api.egg_thief_start('sprout_valley', 'p')
        self.assertFalse(result['ok'])
        self.assertEqual(result['error'], 'busy')
        run.finish.assert_called_once_with('failed', 'busy')

    def test_stop_during_claim_sets_cancel_before_finalization(self):
        run = FakeEggRun()
        permitted = True
        self.runtime.start_guard = lambda: lambda: permitted

        def claim(*args, **kwargs):
            nonlocal permitted
            permitted = False
            return run

        def finish(status, reason):
            self.assertTrue(run.cancel_event.is_set())
            self.assertEqual(status, 'cancelled')
            raise OSError('disk full')

        self.service.claim.side_effect = claim
        run.finish = Mock(side_effect=finish)
        self.api.command.side_effect = lambda *a, **kw: {'ok': kw['allowed'](), 'error': '操作已取消'}
        with self.assertLogs('skibo.engine', 'ERROR'):
            result = self.api.egg_thief_start('sprout_valley', 'p')
        self.assertFalse(result['ok'])
        run.finish.assert_called_once_with('cancelled', '操作已取消')

    def test_failed_command_exception_is_not_hidden_by_finish_failure(self):
        run = FakeEggRun()
        self.service.claim.return_value = run
        run.finish = Mock(side_effect=OSError('disk full'))
        self.api.command.side_effect = RuntimeError('dispatch failed')
        with self.assertLogs('skibo.engine', 'ERROR'):
            result = self.api.egg_thief_start('sprout_valley', 'p')
        self.assertEqual(result, {'ok': False, 'error': 'dispatch failed'})
        run.finish.assert_called_once_with('failed', 'dispatch failed')


if __name__ == '__main__':
    unittest.main()
