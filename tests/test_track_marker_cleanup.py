"""追踪距离Z校正：自建追踪标记收尾删除的回归测试。

只删自己用「创建并追踪」建的标记；删除按钮点击成功即清记账（关图失败
不再重试已删标记），连续删除失败 2 次放弃记账以恢复后续线路创建。
"""

from __future__ import annotations

import os
import re
import unittest
from types import SimpleNamespace
from unittest.mock import Mock, patch

from src.core import ocr_text
from src.data.lang import LangAccessor
from src.tasks.onetime.special_kibo_scan_task import (
    DELETE_MARKER_FALLBACK_TERMS,
    DELETE_MARKER_PATTERN,
    DELETE_MARKER_TW_PATTERN,
    TRACK_BUTTON_FALLBACK_TERMS,
    TRACK_BUTTON_ROI_1080P,
    SpecialKiboScanTask,
)


def _box(x=1500, y=400, width=100, height=40, name='删除标记'):
    return SimpleNamespace(x=x, y=y, width=width, height=height, name=name)


def _task(**overrides):
    """构造可跑 _patrol_remove_track_marker / _patrol_track_anchor 的替身任务。"""
    task = object.__new__(SpecialKiboScanTask)
    task.config = {'追踪距离Z校正': True}
    task._track_marker_created = True
    task._track_marker_xy = (1000.0, 2000.0)
    task._track_marker_remove_failures = 0
    task._tracked_anchor = None
    task._tracked_anchor_key = ''
    task._patrol_map_id = 'map-1'
    task._flight = Mock()
    task._special_motion = None
    task._first_transition = Mock()
    task._patrol_map_frame = Mock(return_value=('frame', 1.0))
    task._patrol_ensure_target_adventure_map = Mock(return_value=True)
    task._patrol_tp_affine = Mock(return_value='matrix')
    task._first_report = {}
    task._bigmap_registrar = Mock()
    task._bigmap_registrar.world_to_px = Mock(return_value=(500.0, 500.0))
    task._patrol_map_input = Mock()
    task._patrol_delete_button_box = Mock(return_value=None)
    task._patrol_track_button_box = Mock(return_value=_box(name='创建并追踪'))
    task._patrol_close_track_map = Mock(return_value=True)
    task._patrol_budget = Mock()
    task.sleep = Mock()
    task.ocr = Mock(return_value=[])
    task.log_info = Mock()
    task.log_warning = Mock()
    task.log_debug = Mock()
    task.lang = SimpleNamespace(patrol=SimpleNamespace(
        delete_marker_button=None, track_button=None))
    for key, value in overrides.items():
        setattr(task, key, value)
    return task


class TrackMarkerRemovalTests(unittest.TestCase):
    def test_no_marker_is_noop_true_without_any_ui(self):
        task = _task(_track_marker_created=False, _track_marker_xy=None)
        self.assertTrue(task._patrol_remove_track_marker('route_done'))
        task._flight.release_all.assert_not_called()
        task._first_transition.assert_not_called()
        task._patrol_map_frame.assert_not_called()
        task._patrol_map_input.assert_not_called()
        task._patrol_close_track_map.assert_not_called()
        task.log_warning.assert_not_called()
        self.assertEqual(task._track_marker_remove_failures, 0)

    def test_removes_own_marker_and_clears_bookkeeping(self):
        task = _task(_patrol_delete_button_box=Mock(return_value=_box()),
                     _track_marker_remove_failures=1)
        self.assertTrue(task._patrol_remove_track_marker('route_done'))
        task._flight.release_all.assert_called_once()
        task._first_transition.assert_called_once_with('bigmap', fatal=False)
        task._bigmap_registrar.world_to_px.assert_called_once_with(1000.0, 2000.0, 'matrix')
        # 先点自己的标记坐标，再点删除按钮中心。
        task._patrol_map_input.assert_any_call(500, 500)
        task._patrol_map_input.assert_any_call(1550, 420, allow_panel=True)
        self.assertEqual(task._patrol_map_input.call_count, 2)
        task._patrol_close_track_map.assert_called_once()
        self.assertFalse(task._track_marker_created)
        self.assertIsNone(task._track_marker_xy)
        # 删除成功归零连续失败计数。
        self.assertEqual(task._track_marker_remove_failures, 0)
        task.log_warning.assert_not_called()

    def test_pre_delete_panel_audit_logs_raw_ocr_without_gating(self):
        task = _task(_patrol_delete_button_box=Mock(return_value=_box()))
        task.ocr = Mock(return_value=[_box(name='锚点'), _box(name='删除标记')])
        self.assertTrue(task._patrol_remove_track_marker('route_done'))

        task.ocr.assert_called_once()
        kwargs = task.ocr.call_args.kwargs
        self.assertIsNone(kwargs.get('match'))
        self.assertEqual((kwargs['x'], kwargs['y'], kwargs['to_x'], kwargs['to_y']),
                         TRACK_BUTTON_ROI_1080P)
        messages = [str(call.args[0]) for call in task.log_debug.call_args_list]
        self.assertTrue(any('锚点' in message and '删除标记' in message
                            for message in messages))

    def test_panel_audit_failure_never_blocks_deletion(self):
        task = _task(_patrol_delete_button_box=Mock(return_value=_box()))
        task.ocr = Mock(side_effect=RuntimeError('ocr boom'))
        self.assertTrue(task._patrol_remove_track_marker('route_done'))
        self.assertFalse(task._track_marker_created)
        messages = [str(call.args[0]) for call in task.log_debug.call_args_list]
        self.assertTrue(any('审计异常' in message for message in messages))

    def test_missing_delete_button_keeps_flag_and_closes_map(self):
        task = _task()
        self.assertFalse(task._patrol_remove_track_marker('route_done'))
        self.assertTrue(task._track_marker_created)
        self.assertEqual(task._track_marker_xy, (1000.0, 2000.0))
        self.assertEqual(task._track_marker_remove_failures, 1)
        # 只点过自己的标记坐标；没识别到删除按钮，不再点击。
        task._patrol_map_input.assert_called_once_with(500, 500)
        # 失败路径仍须把地图关回世界。
        task._patrol_close_track_map.assert_called_once()
        task.log_warning.assert_called()

    def test_unclickable_projection_keeps_flag_without_click(self):
        task = _task()
        task._bigmap_registrar.world_to_px = Mock(return_value=(5.0, 5.0))
        self.assertFalse(task._patrol_remove_track_marker('route_done'))
        self.assertTrue(task._track_marker_created)
        self.assertEqual(task._track_marker_xy, (1000.0, 2000.0))
        self.assertEqual(task._track_marker_remove_failures, 1)
        task._patrol_map_input.assert_not_called()
        task._patrol_close_track_map.assert_called_once()
        task.log_warning.assert_called()

    def test_internal_exception_is_swallowed_and_keeps_flag(self):
        task = _task(_patrol_delete_button_box=Mock(return_value=_box()))
        task._first_transition = Mock(side_effect=RuntimeError('boom'))
        self.assertFalse(task._patrol_remove_track_marker('route_done'))
        self.assertTrue(task._track_marker_created)
        self.assertEqual(task._track_marker_xy, (1000.0, 2000.0))
        self.assertEqual(task._track_marker_remove_failures, 1)
        task._patrol_close_track_map.assert_called_once()
        messages = [str(call.args[0]) for call in task.log_warning.call_args_list]
        self.assertTrue(any('boom' in message for message in messages))

    def test_consecutive_failures_abandon_bookkeeping_and_recover(self):
        task = _task()
        # 第 1 次失败：保留记账本线跳过，等待下次重试。
        self.assertFalse(task._patrol_remove_track_marker('pre_new'))
        self.assertTrue(task._track_marker_created)
        self.assertEqual(task._track_marker_remove_failures, 1)
        # 第 2 次失败：放弃记账并归零，后续线路可恢复创建新标记。
        self.assertFalse(task._patrol_remove_track_marker('pre_new'))
        self.assertFalse(task._track_marker_created)
        self.assertIsNone(task._track_marker_xy)
        self.assertEqual(task._track_marker_remove_failures, 0)
        messages = [str(call.args[0]) for call in task.log_warning.call_args_list]
        self.assertTrue(any('连续清理失败' in message and '手动删除' in message
                            for message in messages))
        # 第 3 次调用已无可删标记：直接 True，不再打开地图/重试。
        clicks = task._patrol_map_input.call_count
        self.assertTrue(task._patrol_remove_track_marker('pre_new'))
        self.assertEqual(task._patrol_map_input.call_count, clicks)
        self.assertEqual(task._track_marker_remove_failures, 0)

    def test_delete_click_success_clears_bookkeeping_even_if_close_fails(self):
        task = _task(_patrol_delete_button_box=Mock(return_value=_box()),
                     _patrol_close_track_map=Mock(return_value=False))
        self.assertFalse(task._patrol_remove_track_marker('route_done'))
        # 删除按钮已点成功：标记已删，记账必须清除，避免下次重试不存在的标记。
        self.assertFalse(task._track_marker_created)
        self.assertIsNone(task._track_marker_xy)
        self.assertEqual(task._track_marker_remove_failures, 0)
        # 首轮 close 未确认后，finally 还会再尝试一次关图。
        self.assertEqual(task._patrol_close_track_map.call_count, 2)
        messages = [str(call.args[0]) for call in task.log_warning.call_args_list]
        self.assertTrue(any('不再重试' in message for message in messages))
        # 再次调用是 no-op True，不再点开地图重试已删标记。
        clicks = task._patrol_map_input.call_count
        self.assertTrue(task._patrol_remove_track_marker('route_done'))
        self.assertEqual(task._patrol_map_input.call_count, clicks)


class TrackAnchorPreNewGuardTests(unittest.TestCase):
    def test_track_anchor_skips_new_marker_when_legacy_cleanup_fails(self):
        task = _task()
        task._tracked_anchor = ('stale',)
        task._tracked_anchor_key = 'stale'
        task._patrol_remove_track_marker = Mock(return_value=False)

        self.assertFalse(task._patrol_track_anchor([{'x': 10.0, 'y': 20.0}]))
        task._patrol_remove_track_marker.assert_called_once_with('pre_new')
        task._first_transition.assert_not_called()
        task._patrol_map_input.assert_not_called()
        self.assertIsNone(task._tracked_anchor)
        self.assertEqual(task._tracked_anchor_key, '')
        task.log_warning.assert_called()

    def test_successful_track_anchor_records_own_marker(self):
        task = _task(_track_marker_created=False, _track_marker_xy=None)

        point = SimpleNamespace(id='p1', map_x=123.5, map_y=456.5, world_y_alt=78.0,
                                name='锚点')
        choice = SimpleNamespace(point=point, coverage_ratio=0.9, max_distance_m=100.0)
        with patch('src.map.official_tables.load_map_points', return_value=[point]), \
             patch('src.map.official_tables.select_track_anchor', return_value=choice), \
             patch('src.map.terrain.resolve_map_units_per_meter', return_value=3.0):
            self.assertTrue(task._patrol_track_anchor([{'x': 1.0, 'y': 2.0}]))

        self.assertTrue(task._track_marker_created)
        self.assertEqual(task._track_marker_xy, (123.5, 456.5))
        self.assertEqual(task._tracked_anchor, (123.5, 456.5, 78.0))
        self.assertEqual(task._tracked_anchor_key, 'map-1:p1')

    def test_pre_new_failure_counter_recovers_creation_on_later_line(self):
        task = _task()
        route = [{'x': 1.0, 'y': 2.0}]
        # 第 1 线：pre_new 第 1 次失败 -> 本线不创建新标记。
        self.assertFalse(task._patrol_track_anchor(route))
        self.assertTrue(task._track_marker_created)
        self.assertEqual(task._track_marker_remove_failures, 1)
        task._patrol_track_button_box.assert_not_called()
        # 第 2 线：pre_new 第 2 次失败 -> 放弃记账，本线仍跳过。
        self.assertFalse(task._patrol_track_anchor(route))
        self.assertFalse(task._track_marker_created)
        self.assertIsNone(task._track_marker_xy)
        self.assertEqual(task._track_marker_remove_failures, 0)
        task._patrol_track_button_box.assert_not_called()
        # 第 3 线：记账已清，恢复创建新标记。
        point = SimpleNamespace(id='p1', map_x=123.5, map_y=456.5, world_y_alt=78.0,
                                name='锚点')
        choice = SimpleNamespace(point=point, coverage_ratio=0.9, max_distance_m=100.0)
        with patch('src.map.official_tables.load_map_points', return_value=[point]), \
             patch('src.map.official_tables.select_track_anchor', return_value=choice), \
             patch('src.map.terrain.resolve_map_units_per_meter', return_value=3.0):
            self.assertTrue(task._patrol_track_anchor(route))
        self.assertTrue(task._track_marker_created)
        self.assertEqual(task._track_marker_xy, (123.5, 456.5))
        task._patrol_track_button_box.assert_called_once()


class DeleteButtonBoxTests(unittest.TestCase):
    def _task(self, lang_pattern=None):
        task = object.__new__(SpecialKiboScanTask)
        task.lang = SimpleNamespace(patrol=SimpleNamespace(delete_marker_button=lang_pattern))
        task._patrol_map_frame = Mock(return_value=('frame', 0.0))
        return task

    def test_optional_lang_pattern_has_priority(self):
        custom = re.compile(r'^\s*删除$')
        task = self._task(lang_pattern=custom)
        box = _box(name='删除')
        task.ocr = Mock(return_value=[box])
        self.assertIs(task._patrol_delete_button_box(), box)
        first = task.ocr.call_args
        self.assertIs(first.kwargs['match'], custom)
        # 复用追踪按钮的窄 ROI。
        self.assertEqual(first.kwargs['x'], TRACK_BUTTON_ROI_1080P[0])

    def test_falls_back_to_strict_simplified_and_traditional_patterns(self):
        task = self._task(lang_pattern=None)
        box = _box(name='刪除標記')
        patterns = []

        def fake_ocr(**kwargs):
            pattern = kwargs.get('match')
            if pattern is None:
                return []
            patterns.append(pattern.pattern)
            return [box] if pattern.pattern == DELETE_MARKER_TW_PATTERN else []

        task.ocr = fake_ocr
        self.assertIs(task._patrol_delete_button_box(), box)
        self.assertIn(DELETE_MARKER_PATTERN, patterns)
        self.assertIn(DELETE_MARKER_TW_PATTERN, patterns)

    def test_whitespace_fallback_matches_complete_term_only(self):
        task = self._task(lang_pattern=None)
        box = _box(name='删 除 标 记')
        other = _box(x=10, y=10, name='删除')

        def fake_ocr(**kwargs):
            if kwargs.get('match') is not None:
                return []
            return [other, box]

        task.ocr = fake_ocr
        self.assertIs(task._patrol_delete_button_box(), box)


class ZhTwLangKeyTests(unittest.TestCase):
    """zh_TW OCR 先 canonicalize 为简体，语言键必须能命中简体文本。"""

    def setUp(self):
        os.environ.pop(ocr_text.GAME_LOCALE_ENV, None)
        ocr_text.reset_game_locale_cache()
        self.addCleanup(self._cleanup)

    @staticmethod
    def _cleanup():
        os.environ.pop(ocr_text.GAME_LOCALE_ENV, None)
        ocr_text.reset_game_locale_cache()

    def test_zh_tw_patterns_match_canonicalized_simplified_text(self):
        ocr_text.set_game_locale('zh_TW')
        lang = LangAccessor('zh_TW')
        cases = (
            (lang.patrol.track_button, '建立並追蹤', '建立并追踪'),
            (lang.patrol.track_button, '創建並追蹤', '创建并追踪'),
            (lang.patrol.delete_marker_button, '刪除標記', '删除标记'),
        )
        for pattern, traditional, simplified in cases:
            with self.subTest(traditional=traditional):
                canonical = ocr_text.canonicalize_ocr_text(traditional)
                self.assertEqual(canonical, simplified)
                self.assertIsNotNone(pattern)
                self.assertTrue(pattern.search(canonical))

    def test_zh_cn_patterns_unchanged(self):
        lang = LangAccessor('zh_CN')
        self.assertTrue(lang.patrol.track_button.search('创建并追踪'))
        self.assertFalse(lang.patrol.track_button.search('建立并追踪'))
        self.assertTrue(lang.patrol.delete_marker_button.search('删除标记'))

    def test_button_locators_hit_canonicalized_zh_tw_ocr(self):
        ocr_text.set_game_locale('zh_TW')
        lang = LangAccessor('zh_TW')

        track_box = _box(name=ocr_text.canonicalize_ocr_text('建立並追蹤'))
        track_task = object.__new__(SpecialKiboScanTask)
        track_task.lang = lang
        track_task._patrol_map_frame = Mock(return_value=('frame', 0.0))
        track_task.ocr = Mock(return_value=[track_box])
        self.assertIs(track_task._patrol_track_button_box(), track_box)

        delete_box = _box(name=ocr_text.canonicalize_ocr_text('刪除標記'))
        delete_task = object.__new__(SpecialKiboScanTask)
        delete_task.lang = lang
        delete_task._patrol_map_frame = Mock(return_value=('frame', 0.0))
        delete_task.ocr = Mock(return_value=[delete_box])
        self.assertIs(delete_task._patrol_delete_button_box(), delete_box)

    def test_fallback_terms_keep_simplified_and_traditional(self):
        self.assertEqual(TRACK_BUTTON_FALLBACK_TERMS,
                         ('创建并追踪', '建立並追蹤', '建立并追踪'))
        self.assertEqual(DELETE_MARKER_FALLBACK_TERMS, ('删除标记', '刪除標記'))


if __name__ == '__main__':
    unittest.main()