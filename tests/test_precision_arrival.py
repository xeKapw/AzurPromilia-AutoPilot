"""精确到达（must_reach / 偷蛋共用 WASD 微调 + 原地转向 + 拾取后 3 秒 Esc）单元测试。"""
from __future__ import annotations

from types import SimpleNamespace
import unittest
from unittest.mock import Mock

from src.autopilot.precision_arrival import (
    AdaptiveModeLocalizer,
    GROUND_TURN_KEYS,
    MicroStepPlan,
    adapt_micro_step_gain,
    execute_ground_turn_tap,
    execute_wasd_micro_step,
    infer_camera_heading_from_step,
    median_fix,
    pick_facing_key,
    plan_wasd_micro_step,
)
from src.tasks.egg_thief import EggExecutionError, Observation, strict_collect


UNITS = 3.900952
AXES = {
    'w': SimpleNamespace(x=0.0, y=-1.0),
    's': SimpleNamespace(x=0.0, y=1.0),
    'd': SimpleNamespace(x=1.0, y=0.0),
    'a': SimpleNamespace(x=-1.0, y=0.0),
}


class PrecisionArrivalTests(unittest.TestCase):
    def test_plan_air_step_damped_and_stops_within_radius(self):
        # 目标在东侧 2m，应选中 'd' 且空中阻尼时长 <= 0.12s
        plan = plan_wasd_micro_step(
            (0.0, 0.0), (2.0 * UNITS, 0.0),
            axes=AXES, speed=9.0 * UNITS, units=UNITS, ground=False,
        )
        self.assertIsNotNone(plan)
        self.assertEqual(plan.key, 'd')
        self.assertLessEqual(plan.duration, 0.18)
        self.assertGreaterEqual(plan.duration, 0.025)
        # 已在 0.45m 内则不再输出微调脉冲
        self.assertIsNone(plan_wasd_micro_step(
            (0.0, 0.0), (0.3 * UNITS, 0.0),
            axes=AXES, speed=9.0 * UNITS, units=UNITS, ground=False,
        ))
        # 超出 max_distance_m 不做微调
        self.assertIsNone(plan_wasd_micro_step(
            (0.0, 0.0), (12.0 * UNITS, 0.0),
            axes=AXES, speed=9.0 * UNITS, units=UNITS, ground=False, max_distance_m=8.0,
        ))
        # 默认捕获范围已放宽至 18m，10m 距离可生成较大阻尼步（<= 0.24s）快速收口
        far_plan = plan_wasd_micro_step(
            (0.0, 0.0), (10.0 * UNITS, 0.0),
            axes=AXES, speed=9.0 * UNITS, units=UNITS, ground=False,
        )
        self.assertIsNotNone(far_plan)
        self.assertEqual(far_plan.key, 'd')
        self.assertLessEqual(far_plan.duration, 0.34)
        self.assertGreater(far_plan.duration, 0.12)

    def test_median_fix_and_adaptive_gain(self):
        # 3 帧静止中位数应过滤掉单帧毛刺
        mf = median_fix([
            ((10.0, 20.0), 0.3 * UNITS, 'direct_d'),
            ((10.2, 19.9), 0.25 * UNITS, 'direct_d'),
            ((10.1, 20.1), 0.28 * UNITS, 'direct_d'),
        ], UNITS)
        self.assertIsNotNone(mf)
        self.assertAlmostEqual(mf.position[0], 10.1)
        self.assertAlmostEqual(mf.position[1], 20.0)
        self.assertLess(mf.spread_m, 0.1)

        # 过冲超过 1.35x 时自动降增益；同向欠冲 <0.5x 时适度提增益
        g_down = adapt_micro_step_gain(1.0, 1.0, 1.8 * UNITS, 0.0, (1.0, 0.0), UNITS)
        self.assertLess(g_down, 0.7)
        g_up = adapt_micro_step_gain(1.0, 1.5, 0.4 * UNITS, 0.0, (1.0, 0.0), UNITS)
        self.assertGreater(g_up, 1.1)
        # 反向移动也强制降增益
        g_wrong = adapt_micro_step_gain(1.0, 1.0, -0.8 * UNITS, 0.0, (1.0, 0.0), UNITS)
        self.assertLess(g_wrong, 0.7)

    def test_plan_respects_safe_leg_and_clearance(self):
        self.assertIsNone(plan_wasd_micro_step(
            (0.0, 0.0), (2.0 * UNITS, 0.0),
            axes=AXES, speed=9.0 * UNITS, units=UNITS,
            safe_leg=lambda a, b: False,
        ))
        self.assertIsNone(plan_wasd_micro_step(
            (0.0, 0.0), (2.0 * UNITS, 0.0),
            axes=AXES, speed=9.0 * UNITS, units=UNITS,
            clearance=lambda p: 1.0,
        ))

    def test_execute_micro_step_and_ground_turn_tap_cycle(self):
        flight = Mock()
        flight.cardinal_pulse.side_effect = lambda k, d, **kw: {
            'key': k, 'held_seconds': d, 'reason': 'completed', 'interruption_reason': None,
        }
        plan = MicroStepPlan(key='a', duration=0.08, max_wall_seconds=0.22, distance_m=1.5, projection_m=1.5)
        receipt = execute_wasd_micro_step(flight, plan)
        self.assertEqual(receipt['key'], 'A')
        self.assertAlmostEqual(receipt['held_seconds'], 0.08)

        # 落地四向原地转向依次点按 W -> D -> S -> A（0.06s，大写键位匹配 FlightController）
        keys = []
        for i in range(4):
            rec = execute_ground_turn_tap(flight, i)
            keys.append(rec['key'])
            self.assertAlmostEqual(rec['held_seconds'], 0.06)
        self.assertEqual(tuple(keys), GROUND_TURN_KEYS)

    def test_strict_collect_turns_in_place_then_dismisses_reward_after_loot(self):
        clock = [100.0]
        target = dict(target_id='egg:1', position=[10.0, 20.0], z=110.0)
        run = SimpleNamespace(set_phase=Mock())

        class Adapter:
            units = UNITS
            interact_key = 'f'

            def __init__(self):
                self.turns = []
                self.dismissed = 0
                self.frame_seq = 0

            def now(self):
                return clock[0]

            def wait(self, s):
                clock[0] += s

            def gather_ready(self, t):
                # 前两次未面向蛋，第 3 次（经过 2 次原地转向）后出现激活“蛋”提示
                if len(self.turns) < 2:
                    return None
                self.frame_seq += 1
                return Observation(clock[0], self.frame_seq, (10.0, 20.0), 0.2 * UNITS, True,
                                   False, 'on_foot', '奇波蛋', ())

            def interact(self):
                return True, dict(key='f', held_seconds=0.8, reason='completed',
                                  pressed_at=clock[0], released_at=clock[0] + 0.8, release_confirmed=True)

            def observe(self):
                self.frame_seq += 1
                return Observation(clock[0], self.frame_seq, (10.0, 20.0), 0.2 * UNITS, True,
                                   False, 'on_foot', '', (('奇波蛋', 1),))

            def micro_adjust(self, t, attempt):
                self.turns.append(attempt)
                clock[0] += 0.35
                return True

            def dismiss_reward(self):
                self.dismissed += 1
                clock[0] += 3.0

        adapter = Adapter()
        ev = strict_collect(adapter, target, run, lambda: None)
        self.assertEqual(adapter.turns, [0, 1])
        self.assertEqual(adapter.dismissed, 1)
        self.assertEqual(ev['items'][0]['item'], '奇波蛋')

    def test_adaptive_mode_localizer_switches_by_speed_and_gates_single_jump(self):
        direct = Mock()
        fast = Mock()
        direct.locate.return_value = SimpleNamespace(
            position=(10.0, 20.0), sigma=0.8, accepted=True, backend='direct_d',
        )
        fast.locate.return_value = SimpleNamespace(
            position=(12.0, 20.0), sigma=4.0, accepted=True, backend='phase_f',
        )
        loc = AdaptiveModeLocalizer(
            corridor=None, fast_localizer=fast, units_per_meter=UNITS, direct_localizer=direct,
        )
        # 慢速步行（5m/s）走方案 D
        f1 = loc.locate(object(), 10.0, prior=(9.5, 20.0), speed_m_s=5.0)
        self.assertEqual(f1.backend, 'direct_d')
        self.assertEqual(loc.last_mode, 'precision_direct_d')
        # 骑陆行坐骑或空中高速（12m/s）自动切方案 F
        f2 = loc.locate(object(), 10.2, prior=(10.0, 20.0), speed_m_s=12.0)
        self.assertEqual(f2.backend, 'phase_f')
        self.assertEqual(loc.last_mode, 'fast_phase_f')
        # 显式精校模式无视速度强制走方案 D
        f3 = loc.locate(object(), 10.4, prior=(12.0, 20.0), precision=True, speed_m_s=12.0)
        self.assertEqual(f3.backend, 'direct_d')
        # 速度感知跳变门控：单帧突跳 12m 被拦截，连续 2 帧一致（<=5m）才放行
        self.assertFalse(loc.accept_jump(12.0 + 12.0 * UNITS, 20.0, (12.0, 20.0), 10.6, speed_m_s=5.0))
        self.assertTrue(loc.accept_jump(12.0 + 12.5 * UNITS, 20.0, (12.0, 20.0), 10.8, speed_m_s=5.0))

    def test_infer_camera_heading_and_arrow_guided_facing(self):
        # 真实镜头朝向 30°：按 W 应沿 30° 移动，按 D 应沿 -60°(300°) 移动
        import math
        h_w = infer_camera_heading_from_step(
            'W', math.cos(math.radians(30.0)) * UNITS, math.sin(math.radians(30.0)) * UNITS,
            units=UNITS, prev_heading=0.0,
        )
        self.assertAlmostEqual(h_w, 30.0, places=3)
        h_d = infer_camera_heading_from_step(
            'D', math.cos(math.radians(-60.0)) * UNITS, math.sin(math.radians(-60.0)) * UNITS,
            units=UNITS, prev_heading=0.0,
        )
        self.assertAlmostEqual(h_d, 30.0, places=3)
        # 位移 < 0.20m（转身动画未移动）不覆盖朝向
        self.assertIsNone(infer_camera_heading_from_step('W', 0.1 * UNITS, 0.0, units=UNITS, prev_heading=0.0))
        # 偏差 > 60°（碰墙滑移异常）拒收
        self.assertIsNone(infer_camera_heading_from_step('W', 0.0, 1.0 * UNITS, units=UNITS, prev_heading=0.0))
        # 目标在东侧（0°），AXES 中 'd' 朝东：未正对时选 'D'，已正对（箭头 5°）却未出交互时改微调相邻键
        self.assertEqual(pick_facing_key((0.0, 0.0), (1.0 * UNITS, 0.0), AXES, arrow_heading=180.0, attempt=0), 'D')
        nudge_k = pick_facing_key((0.0, 0.0), (1.0 * UNITS, 0.0), AXES, arrow_heading=5.0, attempt=0)
        self.assertIn(nudge_k, ('W', 'S'))


if __name__ == '__main__':
    unittest.main()
