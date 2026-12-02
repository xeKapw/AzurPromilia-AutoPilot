"""动作录制的离线合同：假监听源与假时钟，不安装真实键盘钩子、不发送输入。

覆盖会话生命周期、动作派生、容量上限、文档校验、导入导出与 HTTP 权限。
"""
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest

from fastapi.testclient import TestClient

from skibo.action_recording import (MAX_DURATION, MAX_EVENTS, ActionRecorder, ActionRecordingError,
                                    ActionRecordingMissing, key_name, button_name, parse_document, summary)
from skibo.server.api import Api
from skibo.server.app import create_app

TOKEN = 'test-token'
HEADERS = {'X-Kibo-Token': TOKEN}


class Clock:
    def __init__(self, value=100.0):
        self.value = value

    def __call__(self):
        return self.value

    def advance(self, seconds):
        self.value += seconds
        return self.value


class FakeSource:
    """测试用监听源：只保存回调，测试手动投递按键。"""

    def __init__(self):
        self.callback = None
        self.starts = 0
        self.stops = 0

    def start(self, on_event):
        self.callback = on_event
        self.starts += 1

    def stop(self):
        self.stops += 1

    def press(self, key):
        self.callback('down', key)

    def release(self, key):
        self.callback('up', key)


class StubRuntime:
    """最小运行时：动作录制只读 snapshot，不需要引擎或游戏。"""

    simulate = False

    def __init__(self, snapshot=None):
        self._snapshot = snapshot or {'running': False, 'paused': False, 'enabled': False, 'recording_active': False}

    def snapshot(self):
        return dict(self._snapshot)

    def start(self):
        self._snapshot = {**self._snapshot, 'running': True}


def recorder(root, clock=None, readonly=False):
    source = FakeSource()
    service = ActionRecorder(root, readonly=readonly, clock=clock or Clock(), wall=lambda: 1_700_000_000.0,
                             source_factory=lambda: source)
    return service, source


class DocumentTests(unittest.TestCase):
    def test_key_names_are_stable(self):
        keyboard_key = SimpleNamespace(name='space', char=' ')
        self.assertEqual(key_name(keyboard_key), 'space')
        self.assertEqual(key_name(SimpleNamespace(name=None, char='a')), 'a')
        self.assertEqual(key_name(SimpleNamespace(name=None, char=' ')), 'space')
        self.assertEqual(key_name(SimpleNamespace(name=None, char=None)), 'unknown')
        self.assertEqual(button_name(SimpleNamespace(name='left')), 'mouse_left')

    def test_parse_rejects_invalid_documents(self):
        base = dict(schema=1, duration=1.0, events=[dict(t=0.0, kind='down', key='w')])
        bad = [
            None, [], 'text', {**base, 'schema': 2}, {**base, 'schema': True},
            {**base, 'duration': -1}, {**base, 'duration': float('inf')},
            {**base, 'duration': MAX_DURATION + 1},
            {**base, 'events': None}, {**base, 'events': [None]},
            {**base, 'events': [dict(t=-1.0, kind='down', key='w')]},
            {**base, 'events': [dict(t=2.0, kind='down', key='w')]},
            {**base, 'events': [dict(t=0.0, kind='press', key='w')]},
            {**base, 'events': [dict(t=0.0, kind='down', key='')]},
            {**base, 'events': [dict(t=0.0, kind='down', key='x' * 33)]},
            {**base, 'events': [dict(t=0.0, kind='down', key='a\nb')]},
            {**base, 'name': ''}, {**base, 'name': 'x' * 81},
            {**base, 'created_at': 5}, {**base, 'id': '../etc'},
            {**base, 'events': [dict(t=0.0, kind='down', key='w')] * (MAX_EVENTS + 1)},
        ]
        for document in bad:
            with self.subTest(document=str(document)[:60]), self.assertRaises(ActionRecordingError):
                parse_document(document)

    def test_parse_recomputes_actions_and_ignores_forged_durations(self):
        document = parse_document(dict(
            schema=1, duration=2.0, name='导入', id='ar-test',
            events=[dict(t=0.0, kind='down', key='w'), dict(t=1.5, kind='up', key='w'),
                    dict(t=0.2, kind='down', key='mouse_left'), dict(t=0.3, kind='up', key='mouse_left')],
            actions=[dict(id='k1', key='w', start=0.0, end=2.0, duration=2.0)]))
        self.assertEqual([(a['key'], a['start'], a['duration']) for a in document['actions']],
                         [('w', 0.0, 1.5), ('mouse_left', 0.2, 0.1)])
        self.assertEqual([e['t'] for e in document['events']], [0.0, 0.2, 0.3, 1.5])
        self.assertEqual(document['issues'], [])


class RecorderTests(unittest.TestCase):
    def setUp(self):
        self.temp = TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)

    def test_records_keys_with_timing_and_saves_document(self):
        clock = Clock()
        service, source = recorder(self.root, clock)
        state = service.start()['recording']
        self.assertEqual(state['events'], 0)
        self.assertEqual(source.starts, 1)

        clock.advance(0.5); source.press('w')
        clock.advance(0.25); source.release('w')
        clock.advance(0.1); source.press('mouse_left')
        clock.advance(0.05); source.release('mouse_left')
        clock.advance(0.1)

        result = service.stop()
        self.assertTrue(result['saved'])
        document = result['item']
        self.assertEqual(source.stops, 1)
        self.assertEqual(document['schema'], 1)
        self.assertAlmostEqual(document['duration'], 1.0, places=3)
        self.assertEqual(document['events'], [
            dict(t=0.5, kind='down', key='w'), dict(t=0.75, kind='up', key='w'),
            dict(t=0.85, kind='down', key='mouse_left'), dict(t=0.9, kind='up', key='mouse_left')])
        self.assertEqual([(a['key'], a['start'], a['end'], a['duration']) for a in document['actions']],
                         [('w', 0.5, 0.75, 0.25), ('mouse_left', 0.85, 0.9, 0.05)])
        self.assertEqual(document['issues'], [])
        saved = self.root / 'action-recordings' / f'{document["id"]}.json'
        self.assertTrue(saved.is_file())
        self.assertEqual(json.loads(saved.read_text(encoding='utf-8'))['actions'], document['actions'])

    def test_unclosed_and_orphan_events_are_reported(self):
        clock = Clock()
        service, source = recorder(self.root, clock)
        service.start()
        clock.advance(0.2); source.release('a')      # 只有松开
        clock.advance(0.1); source.press('b')
        clock.advance(0.1); source.press('b')        # 重复按下
        clock.advance(0.1); source.release('b')
        clock.advance(0.1); source.press('space')    # 结束仍按住
        clock.advance(0.1)
        result = service.stop()
        document = result['item']
        self.assertAlmostEqual(document['actions'][0]['duration'], 0.2, places=3)
        self.assertEqual(document['actions'][0]['key'], 'b')
        self.assertEqual(document['actions'][1]['key'], 'space')
        self.assertAlmostEqual(document['actions'][1]['duration'], 0.1, places=3)
        joined = ' '.join(document['issues'])
        self.assertIn('只有松开', joined)
        self.assertIn('重复按下', joined)
        self.assertIn('仍按住', joined)

    def test_event_cap_stops_recording_more_events(self):
        clock = Clock()
        service, source = recorder(self.root, clock)
        service.start()
        for _ in range(MAX_EVENTS + 5):
            source.press('w')
            source.release('w')
        document = service.stop()['item']
        self.assertEqual(len(document['events']), MAX_EVENTS)
        self.assertIn('上限', ' '.join(document['issues']))

    def test_duration_cap_ignores_late_events(self):
        clock = Clock()
        service, source = recorder(self.root, clock)
        service.start()
        clock.advance(MAX_DURATION + 1)
        source.press('w')
        document = service.stop()['item']
        self.assertEqual(document['events'], [])
        self.assertIn('秒上限', ' '.join(document['issues']))

    def test_discard_stops_listener_without_writing(self):
        service, source = recorder(self.root)
        service.start()
        self.assertTrue(service.active)
        self.assertTrue(service.discard()['discarded'])
        self.assertFalse(service.active)
        self.assertEqual(source.stops, 1)
        self.assertFalse((self.root / 'action-recordings').exists())

    def test_readonly_session_never_writes(self):
        clock = Clock()
        service, source = recorder(self.root, clock, readonly=True)
        service.start()
        clock.advance(0.2); source.press('w'); clock.advance(0.1); source.release('w')
        result = service.stop()
        self.assertTrue(result['readonly'])
        self.assertFalse(result['saved'])
        self.assertEqual(len(result['item']['actions']), 1)
        self.assertFalse((self.root / 'action-recordings').exists())

    def test_second_start_is_rejected_while_active(self):
        service, _source = recorder(self.root)
        service.start()
        with self.assertRaises(ActionRecordingError):
            service.start()
        service.close()

    def test_stop_without_session_is_rejected(self):
        service, _source = recorder(self.root)
        with self.assertRaises(ActionRecordingError):
            service.stop()

    def test_items_skip_corrupt_files_without_touching_them(self):
        clock = Clock()
        service, source = recorder(self.root, clock)
        service.start()
        clock.advance(0.1); source.press('w'); clock.advance(0.1); source.release('w')
        service.stop()
        directory = self.root / 'action-recordings'
        broken = directory / 'broken.json'
        broken.write_text('{"schema": 99}', encoding='utf-8')
        items, skipped = service.items()
        self.assertEqual(len(items), 1)
        self.assertEqual(skipped, 1)
        self.assertEqual(broken.read_text(encoding='utf-8'), '{"schema": 99}')
        self.assertEqual(items[0]['actions'], 1)
        self.assertEqual(items[0]['keys'], ['w'])

    def test_import_rejects_foreign_file_and_keeps_existing(self):
        clock = Clock()
        service, source = recorder(self.root, clock)
        service.start()
        clock.advance(0.1); source.press('w'); clock.advance(0.1); source.release('w')
        first = service.stop()['item']
        with self.assertRaises(ActionRecordingError):
            service.import_document({'schema': 1, 'duration': 1, 'events': [{'t': 5, 'kind': 'down', 'key': 'w'}]})
        self.assertEqual(len(service.items()[0]), 1)
        with self.assertRaises(ActionRecordingError):
            service.delete('../escape')
        with self.assertRaises(ActionRecordingMissing):
            service.delete(first['id'] + '-missing')

    def test_import_roundtrip_keeps_id_when_free_and_regenerates_on_collision(self):
        clock = Clock()
        service, source = recorder(self.root, clock)
        service.start()
        clock.advance(0.1); source.press('w'); clock.advance(0.1); source.release('w')
        document = service.stop()['item']

        restored = service.import_document(json.loads(json.dumps(document)))
        self.assertNotEqual(restored['item']['id'], document['id'])  # 同 id 已存在 → 重新分配，不覆盖
        self.assertEqual(len(service.items()[0]), 2)

        fresh = {**document, 'id': None, 'name': '另一份'}
        imported = service.import_document(fresh)
        self.assertTrue(imported['item']['id'].startswith('ar-'))
        self.assertEqual(imported['item']['name'], '另一份')
        self.assertEqual(len(service.items()[0]), 3)

    def test_summary_reports_counts_without_full_timeline(self):
        document = parse_document(dict(schema=1, duration=1.0, id='ar-x', name=None, created_at=None,
                                       events=[dict(t=0.0, kind='down', key='w'), dict(t=0.5, kind='up', key='w')]))
        result = summary(document)
        self.assertEqual(set(result), {'id', 'name', 'created_at', 'duration', 'events', 'actions', 'keys', 'issues'})
        self.assertEqual((result['events'], result['actions'], result['keys']), (2, 1, ['w']))
        self.assertEqual(result['name'], 'ar-x')


class ApiTests(unittest.TestCase):
    def setUp(self):
        self.temp = TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.clock = Clock()
        self.source = FakeSource()
        self.runtime = StubRuntime()
        self.api = Api(self.runtime, self.root, readonly=False)
        self.api._action_recorder = ActionRecorder(
            self.root, clock=self.clock, wall=lambda: 1_700_000_000.0, source_factory=lambda: self.source)

    def test_readonly_session_records_without_writing(self):
        readonly = Api(StubRuntime(), self.root, readonly=True)
        source = FakeSource()
        readonly._action_recorder = ActionRecorder(self.root, readonly=True, clock=self.clock,
                                                   wall=lambda: 1_700_000_000.0, source_factory=lambda: source)
        self.assertTrue(readonly.action_recording_start()['ok'])
        self.clock.advance(0.2); source.press('w')
        self.clock.advance(0.1); source.release('w')
        stopped = readonly.action_recording_stop()
        self.assertTrue(stopped['ok'])
        self.assertFalse(stopped['saved'])
        self.assertEqual(stopped['item']['actions'][0]['key'], 'w')
        self.assertFalse((self.root / 'action-recordings').exists())

    def test_start_is_refused_while_engine_runs(self):
        running = Api(StubRuntime({'running': True}), self.root, readonly=False)
        running._action_recorder = ActionRecorder(self.root, clock=self.clock, source_factory=lambda: self.source)
        result = running.action_recording_start()
        self.assertFalse(result['ok'])
        self.assertIn('停止', result['error'])
        self.assertEqual(self.source.starts, 0)

    def test_engine_start_is_refused_while_recording(self):
        self.assertTrue(self.api.action_recording_start()['ok'])
        result = self.api.command('start')
        self.assertFalse(result['ok'])
        self.assertIn('动作录制', result['error'])
        self.api.action_recording_discard()

    def test_stop_saves_and_list_exposes_summary_only(self):
        self.api.action_recording_start()
        self.clock.advance(0.3); self.source.press('shift')
        self.clock.advance(0.2); self.source.release('shift')
        stopped = self.api.action_recording_stop()
        self.assertTrue(stopped['saved'])
        listing = self.api.action_recordings()
        self.assertIsNone(listing['recording'])
        self.assertEqual(len(listing['items']), 1)
        self.assertIsInstance(listing['items'][0]['events'], int)  # 列表只给计数，不给时间线
        detail = self.api.action_recording(stopped['item']['id'])['item']
        self.assertEqual(detail['events'][0]['key'], 'shift')

    def test_export_returns_existing_path_and_missing_raises(self):
        self.api.action_recording_start()
        self.clock.advance(0.1); self.source.press('w'); self.clock.advance(0.1); self.source.release('w')
        identifier = self.api.action_recording_stop()['item']['id']
        path, name = self.api.action_recording_export(identifier)
        self.assertTrue(path.is_file())
        self.assertEqual(name, f'apap-actions-{identifier}.json')
        with self.assertRaises(ActionRecordingMissing):
            self.api.action_recording_export(identifier + '-missing')


class HttpTests(unittest.TestCase):
    def setUp(self):
        self.temp = TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.clock = Clock()
        self.source = FakeSource()
        self.app = create_app(StubRuntime(), self.root, token=TOKEN, readonly=False)
        self.app.state.api.warmup_async = lambda: None
        self.app.state.api._action_recorder = ActionRecorder(
            self.root, clock=self.clock, wall=lambda: 1_700_000_000.0, source_factory=lambda: self.source)
        self.client = TestClient(self.app, base_url='http://127.0.0.1')

    def test_full_http_contract(self):
        client = self.client
        self.assertEqual(client.get('/api/action-recordings').status_code, 200)
        self.assertEqual(client.post('/api/action-recordings/start').status_code, 401)
        started = client.post('/api/action-recordings/start', headers=HEADERS)
        self.assertEqual(started.status_code, 200)
        self.assertIsNotNone(started.json()['recording'])
        self.clock.advance(0.4); self.source.press('w')
        self.clock.advance(0.2); self.source.release('w')
        live = client.get('/api/action-recordings').json()
        self.assertEqual(live['recording']['events'], 2)
        self.assertEqual(live['recording']['total_actions'], 1)

        stopped = client.post('/api/action-recordings/stop', headers=HEADERS).json()
        identifier = stopped['item']['id']
        listing = client.get('/api/action-recordings').json()
        self.assertEqual(len(listing['items']), 1)

        detail = client.get(f'/api/action-recordings/{identifier}').json()
        self.assertEqual(detail['item']['duration'], 0.6)
        exported = client.get(f'/api/action-recordings/{identifier}/export')
        self.assertEqual(exported.status_code, 200)
        self.assertIn(f'apap-actions-{identifier}.json', exported.headers['content-disposition'])
        self.assertEqual(json.loads(exported.text)['id'], identifier)
        self.assertEqual(client.get(f'/api/action-recordings/{identifier}/export').headers['cache-control'], 'no-store')

        payload = json.loads(exported.text)
        payload['id'] = 'ar-imported'
        imported = client.post('/api/action-recordings/import', headers=HEADERS, json=payload)
        self.assertEqual(imported.status_code, 200, imported.text)
        self.assertEqual(imported.json()['item']['id'], 'ar-imported')
        self.assertEqual(len(imported.json()['items']), 2)

        self.assertEqual(client.delete(f'/api/action-recordings/{identifier}', headers=HEADERS).status_code, 200)
        self.assertEqual(client.get(f'/api/action-recordings/{identifier}').status_code, 404)

        bad_import = client.post('/api/action-recordings/import', headers=HEADERS,
                                 content=b'{"schema": 1, "duration": "x"}')
        self.assertEqual(bad_import.status_code, 400)
        self.assertEqual(client.post('/api/action-recordings/import', headers=HEADERS,
                                     content=b'not json').status_code, 400)
        self.assertEqual(client.get('/api/action-recordings', headers={'Host': 'foreign.invalid'}).status_code, 403)

    def test_readonly_app_records_in_memory_but_refuses_writes(self):
        app = create_app(StubRuntime(), self.root, token=TOKEN, readonly=True)
        app.state.api.warmup_async = lambda: None
        source = FakeSource()
        app.state.api._action_recorder = ActionRecorder(self.root, readonly=True, clock=self.clock,
                                                        wall=lambda: 1_700_000_000.0, source_factory=lambda: source)
        client = TestClient(app, base_url='http://127.0.0.1')
        self.assertEqual(client.get('/api/action-recordings').status_code, 200)
        self.assertTrue(client.post('/api/action-recordings/start', headers=HEADERS).json()['ok'])
        self.assertIsNotNone(client.get('/api/action-recordings').json()['recording'])
        self.clock.advance(0.2); source.press('w'); self.clock.advance(0.1); source.release('w')
        stopped = client.post('/api/action-recordings/stop', headers=HEADERS).json()
        self.assertFalse(stopped['saved'])
        self.assertEqual(len(stopped['item']['actions']), 1)
        imported = client.post('/api/action-recordings/import', headers=HEADERS,
                               json={'schema': 1, 'duration': 0.1, 'events': []}).json()
        self.assertFalse(imported['ok'])
        self.assertFalse((self.root / 'action-recordings').exists())


if __name__ == '__main__':
    unittest.main()
