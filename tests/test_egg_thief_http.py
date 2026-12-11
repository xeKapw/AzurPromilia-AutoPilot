"""偷蛋六接口 HTTP 契约；TestClient 不启动 lifespan、桌面、游戏或浏览器。"""
from __future__ import annotations

from copy import deepcopy
from pathlib import Path
from tempfile import TemporaryDirectory
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

from fastapi.testclient import TestClient

from skibo.egg_thief import EggThiefRun, MAX_TARGETS
from skibo.engine import EngineRuntime
from skibo.server.app import create_app
from viewer.data import kibo_cycle_start


BASE = '/api/maps/sprout_valley/egg-thief'
TOKEN = 'egg-http-test-token'
HEADERS = {'X-Kibo-Token': TOKEN}
REQUESTS = (
    ('GET', 'candidates', None),
    ('POST', 'preview', {'target_ids': ['target'], 'include_suspected': False}),
    ('POST', 'start', {'plan_id': 'plan'}),
    ('GET', 'status', None),
    ('GET', 'results', None),
    ('POST', 'skip', {'run_id': 'run', 'target_id': 'target', 'attempt_id': 'attempt'}),
)


class EggHttpTests(unittest.TestCase):
    def setUp(self):
        temporary = TemporaryDirectory(prefix='egg-thief-http-')
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.enterContext(patch('subprocess.Popen', side_effect=AssertionError('No real process')))
        self.enterContext(patch('skibo.server.api.Api.warmup_async', side_effect=AssertionError('No warmup')))
        self.enterContext(patch('skibo.server.events.EventHub.start', side_effect=AssertionError('No background hub')))
        self.runtime = EngineRuntime(self.root)
        self.task = SimpleNamespace(config={'地图': '弗利斯城邦', '按键_交互': 'g'}, default_config={},
                                    enabled=False, paused=False, metadata_only=False, info={},
                                    exit_event=threading.Event(), validate_detection_assets=Mock(),
                                    validate_patrol_resolution=Mock(), _patrol_validate_scheme=Mock())
        self.runtime.task = self.task
        self.runner = SimpleNamespace(_lock=threading.RLock(), thread=None, current_task=None,
                                      stopping=False, cleanup_error=None, exit_event=threading.Event(),
                                      start=Mock(return_value=True), resume=Mock(), stop=Mock(return_value=True))
        self.runtime.runner = self.runner
        self.actions = []
        self.runtime._run_action = lambda name, callback: self.actions.append(callback) or True
        self.app = create_app(self.runtime, self.root, token=TOKEN, readonly=False)
        self.api = self.app.state.api
        self.api.gates = Mock(return_value={'rows': []})
        self.world = SimpleNamespace(name='新芽山谷', id='sprout_valley')
        self.task._registry = SimpleNamespace(get=Mock(side_effect=lambda name: self.world if name == '新芽山谷' else None))
        self.api._viewer = SimpleNamespace(maps={'sprout_valley': self.world},
                                          all_eggs=Mock(return_value={'records': []}))
        self.service = Mock(_lock=threading.RLock(), _output=self.root / 'egg-results')
        plan = dict(map_id='sprout_valley', cycle_start=kibo_cycle_start(time.time()),
                    targets=[], legs=[], config=deepcopy(self.task.config))
        self.run = EggThiefRun(self.service, plan, time.time(), 0)
        self.service.candidates.return_value = {'map_id': 'sprout_valley', 'items': []}
        self.service.preview.return_value = {'plan_id': 'plan', **plan}
        self.service.claim.return_value = self.run
        self.service.status.side_effect = self.run.snapshot
        self.service.results.return_value = {'map_id': 'sprout_valley', 'items': [], 'revision': 0}
        self.api._egg_thief_service = self.service
        self.image = self.enterContext(patch('skibo.live_setup.navigation_image_shape', return_value=(24, 24)))
        # 不进入 context：避免 lifespan 预热和调度器；每个请求仍走真实 ASGI middleware/router。
        self.client = TestClient(self.app, base_url='http://127.0.0.1')
        self.addCleanup(self.client.close)

    def request(self, method, endpoint, body=None, *, headers=HEADERS, base=BASE):
        kwargs = {'headers': headers}
        if body is not None:
            kwargs['json'] = body
        return self.client.request(method, f'{base}/{endpoint}', **kwargs)

    def assert_response(self, response, status):
        self.assertEqual(response.status_code, status, response.text)
        self.assertEqual(response.headers.get('Cache-Control'), 'no-store')

    def test_all_six_routes_require_header_token_before_dispatch_or_validation(self):
        for method, endpoint, body in REQUESTS:
            for headers in ({}, {'X-Kibo-Token': 'wrong'}, {'Authorization': f'Bearer {TOKEN}'}):
                with self.subTest(endpoint=endpoint, headers=headers):
                    self.assert_response(self.request(method, endpoint, body, headers=headers), 401)
            response = self.client.request(method, f'{BASE}/{endpoint}?t={TOKEN}', json=body)
            self.assert_response(response, 401)
        self.service.assert_not_called()
        self.assertEqual(self.service.method_calls, [])
        self.runner.start.assert_not_called()
        self.assertEqual(list(self.root.rglob('*')), [])

    def test_all_six_routes_reject_foreign_host_before_dispatch(self):
        for method, endpoint, body in REQUESTS:
            with self.subTest(endpoint=endpoint):
                response = self.request(method, endpoint, body, headers={**HEADERS, 'Host': 'evil.example'})
                self.assert_response(response, 403)
        self.assertEqual(self.service.method_calls, [])

    def test_success_routes_forward_fields_and_do_not_start_during_preview(self):
        before = deepcopy(self.task.config)
        for method, endpoint, body in REQUESTS:
            with self.subTest(endpoint=endpoint):
                self.assert_response(self.request(method, endpoint, body), 200)
                if endpoint in ('candidates', 'preview'):
                    self.assertFalse(self.actions)
                    self.assertEqual(list(self.root.rglob('*')), [])
        self.service.candidates.assert_called_once_with(self.world, {'records': []}, include_suspected=False)
        self.service.preview.assert_called_once_with(self.world, {'records': []}, ['target'],
            include_suspected=False, config={**before, '__egg_thief_map_revision': str(self.api.map_revision)})
        self.service.claim.assert_called_once()
        self.service.skip.assert_called_once_with('run', 'target', 'attempt')
        self.assertEqual(self.task.config, before)
        self.assertEqual(len(self.actions), 1)
        self.runner.start.assert_not_called()

    def test_readonly_allows_reads_and_preview_but_never_claims_or_skips(self):
        self.api.readonly = True
        for method, endpoint, body in REQUESTS:
            with self.subTest(endpoint=endpoint):
                response = self.request(method, endpoint, body)
                self.assert_response(response, 400 if endpoint in ('start', 'skip') else 200)
        self.service.claim.assert_not_called()
        self.service.skip.assert_not_called()
        self.runner.start.assert_not_called()
        self.assertEqual(list(self.root.rglob('*')), [])

    def test_simulation_never_claims_or_skips(self):
        self.runtime.simulate = True
        for method, endpoint, body in REQUESTS:
            if endpoint in ('start', 'skip'):
                self.assert_response(self.request(method, endpoint, body), 400)
        self.service.claim.assert_not_called()
        self.service.skip.assert_not_called()

    def test_schema_rejects_missing_wrong_types_extra_fields_and_over_limit(self):
        invalid = (
            ('preview', {}), ('preview', {'target_ids': []}),
            ('preview', {'target_ids': [1]}), ('preview', {'target_ids': [True]}),
            ('preview', {'target_ids': 'target'}),
            ('preview', {'target_ids': ['target'], 'include_suspected': 'true'}),
            ('preview', {'target_ids': ['target'], 'coordinates': [0, 0]}),
            ('preview', {'target_ids': [str(i) for i in range(MAX_TARGETS + 1)]}),
            ('start', {}), ('start', {'plan_id': 123}), ('start', {'plan_id': ''}),
            ('start', {'plan_id': 'x' * 129}), ('start', {'plan_id': 'plan', 'map_id': 'felis'}),
            ('skip', {'run_id': 'run', 'target_id': 'target'}),
            ('skip', {'run_id': False, 'target_id': 'target', 'attempt_id': 'attempt'}),
            ('skip', {'run_id': 'run', 'target_id': '', 'attempt_id': 'attempt'}),
            ('skip', {'run_id': 'run', 'target_id': 'target', 'attempt_id': 'x' * 129}),
            ('skip', {'run_id': 'run', 'target_id': 'target', 'attempt_id': 'attempt', 'force': True}),
        )
        for endpoint, body in invalid:
            with self.subTest(endpoint=endpoint, body=body):
                self.assert_response(self.request('POST', endpoint, body), 422)
        self.assert_response(self.client.post(f'{BASE}/start', headers=HEADERS, content='{'), 422)
        self.assert_response(self.client.get(f'{BASE}/candidates?include_suspected=unknown', headers=HEADERS), 422)
        self.assertEqual(self.service.method_calls, [])

    def test_preview_boundary_matches_service_constant_and_openapi(self):
        self.assertEqual(MAX_TARGETS, 128)
        target_ids = [str(i) for i in range(MAX_TARGETS)]
        self.assert_response(self.request('POST', 'preview', {'target_ids': target_ids}), 200)
        self.assertEqual(self.service.preview.call_args.args[2], target_ids)
        schema = self.client.get('/openapi.json').json()
        preview = schema['components']['schemas']['EggThiefPreviewBody']
        self.assertEqual(preview['properties']['target_ids']['maxItems'], MAX_TARGETS)
        self.assertFalse(preview['additionalProperties'])
        for method, endpoint, _ in REQUESTS:
            operation = schema['paths'][f'/api/maps/{{mid}}/egg-thief/{endpoint}'][method.lower()]
            self.assertEqual(operation['security'], [{'KiboToken': []}])

    def test_wrong_map_and_service_failures_are_no_store(self):
        for method, endpoint, body in REQUESTS:
            with self.subTest(endpoint=endpoint):
                response = self.request(method, endpoint, body, base='/api/maps/felis/egg-thief')
                self.assert_response(response, 400)
                self.assertIn('新芽山谷', response.json()['error'])
        self.assertEqual(self.service.method_calls, [])
        self.service.preview.side_effect = ValueError('unknown_or_stale_target')
        self.assert_response(self.request('POST', 'preview', {'target_ids': ['target']}), 400)
        self.service.results.side_effect = OSError('private path should not leak')
        response = self.request('GET', 'results')
        self.assert_response(response, 500)
        self.assertNotIn('private path', response.text)
        self.assert_response(self.request('GET', 'unknown'), 404)
        self.assert_response(self.request('DELETE', 'status'), 405)

    def test_start_checks_sprout_registry_name_and_hands_off_exact_claimed_run(self):
        before = deepcopy(self.task.config)
        self.assert_response(self.request('POST', 'start', {'plan_id': 'plan'}), 200)
        self.task._registry.get.assert_called_once_with('新芽山谷')
        self.image.assert_called_once_with(self.world, load=None)
        self.assertFalse(hasattr(self.task, '_egg_thief_once'))
        self.actions.pop(0)()
        self.runner.start.assert_called_once_with()
        self.assertIs(self.task._egg_thief_once, self.run)
        self.assertEqual(self.task.config, before)
        self.assert_response(self.request('POST', 'start', {'plan_id': 'plan'}), 400)
        self.service.claim.assert_called_once()

    def test_queued_config_change_prevents_start_and_runtime_config_change_does_not_cancel(self):
        for changed_before_start in (True, False):
            with self.subTest(changed_before_start=changed_before_start):
                if changed_before_start:
                    self.assert_response(self.request('POST', 'start', {'plan_id': 'plan'}), 200)
                    self.task.config['地图'] = 'changed'
                    self.actions.pop(0)()
                    self.runner.start.assert_not_called()
                    self.assertEqual(self.run.snapshot()['status'], 'failed')
                    self.task.config['地图'] = '弗利斯城邦'
                    self.run = EggThiefRun(self.service, self.run.plan, time.time(), 0)
                    self.service.claim.return_value = self.run
                else:
                    def consume():
                        self.task._egg_thief_once = None
                        self.task.config = {'地图': '新芽山谷', 'temporary': True}
                        self.assertTrue(self.task._patrol_recovery_guard())
                        return True
                    self.runner.start.side_effect = consume
                    self.assert_response(self.request('POST', 'start', {'plan_id': 'plan'}), 200)
                    self.actions.pop(0)()
                    self.assertFalse(self.run.cancel_event.is_set())
                    self.assertEqual(self.run.snapshot()['status'], 'preparing')
                    self.runtime.stop()
                    self.assertTrue(self.run.cancel_event.is_set())
                    self.assertFalse(self.task._patrol_recovery_guard())

    def test_paused_normal_task_rejects_before_claim(self):
        self.task.enabled = self.task.paused = True
        self.assert_response(self.request('POST', 'start', {'plan_id': 'plan'}), 400)
        self.service.claim.assert_not_called()
        self.runner.resume.assert_not_called()


if __name__ == '__main__':
    unittest.main()
