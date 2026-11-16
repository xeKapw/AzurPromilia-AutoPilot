"""验证多航点巡航时的航点失败自动跳过机制与 ViewerData 状态结构化标注。"""
import unittest
from unittest import mock

from src.map import camera_patrol
from src.map.geometry import Point
from src.map.wasd_navigation import NavigationError
from tools.camera_navigation_sim import fixture, SimMatcher
from viewer.data import annotate_route_execution


def make_route(*points, must_reach_indices=None):
    must = set(must_reach_indices or [])
    res = [dict(point_id='sim-0', x=0., y=0., kind='waypoint', must_reach=False,
                altitude_seconds=0., ground_arrival=False)]
    for i, (x, y) in enumerate(points):
        res.append(dict(point_id=f'sim-{i+1}', x=x, y=y, kind='waypoint',
                        must_reach=(i+1 in must), altitude_seconds=0., ground_arrival=False))
    return res


class WaypointSkipTests(unittest.TestCase):
    def test_multi_waypoint_wall_stall_skips_intermediate_point(self):
        # 3 个航点：起点(0,0), 点1(0,50), 点2(50,50), 点3(50,100)
        route = make_route((0., 50.), (50., 50.), (50., 100.))
        runner, task, physics, clock = fixture(route, config={'镜头弧线过点': True})
        physics.turn_rate = 90.

        # 模拟在到达点1前撞墙（y >= 30 时速度归零）
        physics.speed_schedule = lambda now: 0. if physics.position.y >= 30. and runner.cursor == 1 else 12.
        task._minimap_matcher = SimMatcher(offset=lambda f: Point(0., 0.))

        # 让离线帧走地形采样分支
        guard = task._patrol_cruise_guard
        def array_guard():
            ok = guard()
            task._frame.ndim = 3
            return ok
        task._patrol_cruise_guard = array_guard

        patches = [
            mock.patch.object(camera_patrol, 'minimap_motion_sample', lambda f: (f.position.x, f.position.y)),
            mock.patch.object(camera_patrol, 'minimap_terrain_unchanged',
                              lambda a, b: abs(a[0]-b[0])+abs(a[1]-b[1]) < .5)
        ]
        for p in patches:
            p.start()
            self.addCleanup(p.stop)

        # 检查点1由于顶墙被跳过，游标推进到点2
        runner.cursor = 1
        runner._stalls[1] = 1  # 已经是第 1 次
        runner._stall_detected = dict(since=clock.perf_counter() - 2.0, at=clock.perf_counter(), expected_world=50.)

        # 触发顶墙处理，因为 count 达到 2 且为中间非必达点，应当触发跳点
        runner._handle_stall()

        # 验证航点 1 被记录为 skipped，游标推进到 2
        self.assertEqual(runner.cursor, 2)
        skipped_passes = [p for p in runner.passed if p.get('kind') == 'skipped']
        self.assertEqual(len(skipped_passes), 1)
        self.assertEqual(skipped_passes[0]['point_id'], 'sim-1')
        self.assertEqual(skipped_passes[0]['reason'], 'repeated_wall_stall')

    def test_must_reach_waypoint_does_not_skip(self):
        # 航点 1 设置为必达点
        route = make_route((0., 50.), (50., 50.), must_reach_indices=[1])
        runner, task, physics, clock = fixture(route)
        runner.cursor = 1
        runner._stalls[1] = 1
        runner._stall_detected = dict(since=clock.perf_counter() - 2.0, at=clock.perf_counter(), expected_world=50.)

        # 必达点即使顶墙超限也坚决拒绝跳点，必须抛出 NavigationError 停止
        with self.assertRaisesRegex(NavigationError, '反复顶墙'):
            runner._handle_stall()

    def test_annotate_route_execution_marks_reached_and_skipped_points(self):
        planned_routes = [
            {
                'route_id': '201',
                'name': '201 · 丰饶谷地',
                'waypoints': [
                    {'point_id': 'w-1', 'x': 0., 'y': 0.},
                    {'point_id': 'w-2', 'x': 10., 'y': 10.},
                    {'point_id': 'w-3', 'x': 20., 'y': 20.},
                    {'point_id': 'w-4', 'x': 30., 'y': 30.},
                ]
            }
        ]
        report = {
            'status': 'stopped: NavigationError',
            'current_route': {'route_id': '201'},
            'route_cursor': 2,
            'run_passed': [
                {'point_id': 'w-1', 'kind': 'tp_departure'},
                {'point_id': 'w-2', 'kind': 'skipped', 'reason': 'repeated_wall_stall'},
            ],
            'routes_completed': []
        }

        stats = annotate_route_execution(planned_routes, report)

        # 验证统计
        self.assertEqual(stats['total_planned_waypoints'], 4)
        self.assertEqual(stats['total_reached_waypoints'], 1)
        self.assertEqual(stats['total_unreached_waypoints'], 3)

        wps = planned_routes[0]['waypoints']
        # w-1 已到达
        self.assertTrue(wps[0]['reached'])
        self.assertEqual(wps[0]['status'], 'reached')

        # w-2 被跳过（属于未到达）
        self.assertFalse(wps[1]['reached'])
        self.assertEqual(wps[1]['status'], 'skipped')
        self.assertEqual(wps[1]['skip_reason'], 'repeated_wall_stall')

        # w-3 是中断目标点
        self.assertFalse(wps[2]['reached'])
        self.assertEqual(wps[2]['status'], 'target')

        # w-4 是未执行的未到达点
        self.assertFalse(wps[3]['reached'])
        self.assertEqual(wps[3]['status'], 'unreached')


if __name__ == '__main__':
    unittest.main()
