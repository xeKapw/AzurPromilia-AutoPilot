"""HUD透明边缘/可读字号与隐藏确认；不操作游戏或真实输入。"""
from dataclasses import replace
from types import SimpleNamespace
import threading
import unittest
from unittest.mock import Mock, patch

from skibo import patrol_hud
from skibo.hud_model import HudState, HUD_WIDTH, HUD_HEIGHT
from skibo.hud_render import render_hud, FONT_SIZES


class HudSmoothingTests(unittest.TestCase):
    def test_alpha_edges_have_partial_coverage_and_text_is_larger(self):
        image = render_hud(HudState())
        self.assertEqual(image.size, (HUD_WIDTH, HUD_HEIGHT))
        alpha = image.getchannel('A')
        self.assertEqual(alpha.getpixel((0, 0)), 0)
        self.assertTrue(any(0 < alpha.getpixel((x, y)) < 240 for y in range(12) for x in range(12)))
        self.assertEqual(alpha.getpixel((140, 70)), 246)
        self.assertGreaterEqual(FONT_SIZES['small'], 12)
        self.assertGreaterEqual(FONT_SIZES['metric'], 17)

    def test_light_dark_error_and_long_name_remain_fixed_size(self):
        for theme in ('light', 'dark'):
            state = replace(HudState(), theme=theme, palette='neutral',
                            route_name='很长的航线名称需要省略而不是撑大窗口', info='起飞被中断：具体原因')
            self.assertEqual(render_hud(state).size, (HUD_WIDTH, HUD_HEIGHT))

    def test_suspend_waits_for_actual_hide_and_nested_scope(self):
        token = object()
        with patrol_hud._rect_lock:
            patrol_hud._active_rects[token] = 123, (0, 0, 280, 140)
        def hide():
            self.assertTrue(patrol_hud._is_suspended(123))
            with patrol_hud._rect_lock:
                patrol_hud._active_rects.pop(token, None)
        with patch.object(patrol_hud.time, 'sleep', side_effect=lambda _: hide()):
            with patrol_hud.suspend_for_input(123):
                self.assertIsNone(patrol_hud.active_client_rect(123))
                with patrol_hud.suspend_for_input(123):
                    self.assertTrue(patrol_hud._is_suspended(123))
                self.assertTrue(patrol_hud._is_suspended(123))
        self.assertFalse(patrol_hud._is_suspended(123))

    def test_failed_hide_keeps_exclusion_and_does_not_enter_input_scope(self):
        token = object()
        with patrol_hud._rect_lock:
            patrol_hud._active_rects[token] = 456, (0, 0, 280, 140)
        try:
            with self.assertRaisesRegex(RuntimeError, '隐藏未确认'):
                with patrol_hud.suspend_for_input(456, timeout=0):
                    self.fail('不得进入输入阶段')
            self.assertIsNotNone(patrol_hud.active_client_rect(456))
            self.assertFalse(patrol_hud._is_suspended(456))
        finally:
            with patrol_hud._rect_lock:
                patrol_hud._active_rects.pop(token, None)

    def test_takeoff_failure_preserves_hold_reason_without_retry(self):
        from src.tasks.onetime.special_kibo_scan_task import SpecialKiboScanTask
        from src.interaction.flight import HoldReceipt
        from src.map.wasd_navigation import NavigationError
        task = SpecialKiboScanTask.__new__(SpecialKiboScanTask)
        task.config = {}
        task._first_report = {}
        task._patrol_flight_state = Mock(return_value=False)
        task._flight = SimpleNamespace(takeoff=Mock(return_value=False),
            interruption_reason='屏幕门控拒绝', hold_snapshot=lambda: HoldReceipt(
                key='space', requested=.05, pressed_at=None, released_at=None,
                release_confirmed=True, reason='屏幕门控拒绝', held_seconds=0.))
        with self.assertRaisesRegex(NavigationError, '起飞被中断：屏幕门控拒绝'):
            task._patrol_takeoff()
        task._flight.takeoff.assert_called_once()
        self.assertEqual(task._first_report['takeoff_input'][0]['hold']['reason'], '屏幕门控拒绝')


if __name__ == '__main__':
    unittest.main()
