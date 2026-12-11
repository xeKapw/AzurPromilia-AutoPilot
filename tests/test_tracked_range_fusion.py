"""追踪距离 Z 校正：异步探针节流/单次消费 + 控制线程融合门控。

融合逻辑不依赖真实 runner 构造（截图/定位/键鼠），用最小 stub 直接调用
``AutopilotPatrolRunner._fuse_tracked_range``；探针用 InlineWorker 同步跑
后台函数，验证 slot 写入与取走语义。
"""
import math
import unittest
from types import SimpleNamespace
from unittest.mock import Mock, patch

from src.autopilot.pipeline import InlineWorker
from src.autopilot.runner import (
    MAX_POSITION_SIGMA_UNITS,
    TRACKED_RANGE_INTERVAL,
    TRACKED_RANGE_MAX_AGE,
    AutopilotPatrolRunner,
    _TrackedRangeProbe,
)
from src.autopilot.z_from_range import solve_player_z
from src.perception.tracked_distance import TrackedDistance


class _Clock:
    def __init__(self, now=1000.0):
        self.t = now

    def perf_counter(self):
        return self.t

    def monotonic(self):
        return self.t

    def sleep(self, seconds):
        self.t += seconds


class _PosStub:
    """定位滤波器 stub：state_at 可返回采集时刻位姿，也可模拟历史不可用。"""

    def __init__(self, xy=(0.0, 0.0), sigma_units=0.0, *, history_seconds=4.0, error=None):
        self.xy = xy
        self.sigma_units = sigma_units
        self.error = error
        self.calls = []
        self.cfg = SimpleNamespace(history_seconds=history_seconds)

    def state_at(self, t):
        self.calls.append(t)
        if self.error is not None:
            raise self.error
        var = self.sigma_units ** 2
        return ([self.xy[0], self.xy[1], 0.0, 0.0],
                ((var, 0.0, 0.0, 0.0), (0.0, var, 0.0, 0.0),
                 (0.0, 0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 0.0)))


class _RunnerStub:
    def __init__(self, *, config=None, anchor=(0.0, 0.0, 50.0), probe=None,
                 terrain=None, bridge=None, meters_per_unit=1.0, key='felis:7',
                 pos=None, guard=None):
        self.task = SimpleNamespace(config=dict(config or {'追踪距离Z校正': True}))
        self._tracked_anchor = anchor
        self._tracked_anchor_key = key
        self._meters_per_unit = meters_per_unit
        self._tracked_range_probe = probe
        self._terrain_alt = terrain
        self.est = SimpleNamespace(
            bridge_quality=bridge or (lambda now=None: {'within_original_age_limit': True}),
            pos=pos if pos is not None else _PosStub())
        self.guard = guard

    def _tracked_range_requested(self):
        return bool(self.task.config.get('追踪距离Z校正', False))


def _terrain(est_z=78.0, accepted=True):
    terrain = Mock()
    terrain.live_est_z.return_value = est_z
    terrain.observe_absolute_z.return_value = accepted
    return terrain


def _state(now, *, position=(0.0, 0.0), sigma=1.0, speed=0.0):
    return SimpleNamespace(position=position, position_sigma=sigma, t=now, speed=speed)


def _probe(reading):
    probe = Mock()
    probe.take.return_value = reading
    return probe


class TrackedRangeFusionTests(unittest.TestCase):
    def test_fresh_reading_solves_and_observes(self):
        now = 1000.0
        terrain = _terrain()
        probe = _probe((30, 0.88, now - 1.0))
        stub = _RunnerStub(terrain=terrain, probe=probe)
        AutopilotPatrolRunner._fuse_tracked_range(stub, now, _state(now))
        probe.take.assert_called_once_with(now)
        args, kwargs = terrain.observe_absolute_z.call_args
        self.assertAlmostEqual(args[0], 80.0)
        self.assertEqual(kwargs['xy'], (0.0, 0.0))
        self.assertEqual(kwargs['at'], now)
        self.assertEqual(kwargs['source'], 'tracked_range')
        self.assertAlmostEqual(kwargs['sigma'], math.sqrt(0.5), places=6)
        terrain.live_est_z.assert_any_call(now)

    def test_accepted_log_reports_fusion_inputs(self):
        now = 1000.0
        terrain = _terrain()
        terrain.z_sigma = 2.0
        probe = _probe((30, 0.88, now - 1.0))
        stub = _RunnerStub(terrain=terrain, probe=probe)
        with self.assertLogs('src.autopilot.runner', level='INFO') as captured:
            AutopilotPatrolRunner._fuse_tracked_range(stub, now, _state(now))
        line = [record for record in captured.output if 'tracked_range' in record][-1]
        for token in ('z_obs=', 'est_before=', 'est_after=', 'sigma_obs=',
                      'sigma_est=', 'weight=', 'distance=', 'age=', 'conf=', 'anchor='):
            self.assertIn(token, line)
        self.assertIn('est_before=78.0', line)
        self.assertIn('anchor=felis:7', line)

    def test_reading_is_consumed_only_once(self):
        now = 1000.0
        terrain = _terrain()
        probe = Mock()
        probe.take.side_effect = [(30, 0.88, now - 0.5), None]
        stub = _RunnerStub(terrain=terrain, probe=probe)
        AutopilotPatrolRunner._fuse_tracked_range(stub, now, _state(now))
        AutopilotPatrolRunner._fuse_tracked_range(stub, now, _state(now))
        self.assertEqual(terrain.observe_absolute_z.call_count, 1)

    def test_stale_reading_does_not_observe(self):
        now = 1000.0
        terrain = _terrain()
        probe = _probe((30, 0.88, now - TRACKED_RANGE_MAX_AGE - 0.1))
        stub = _RunnerStub(terrain=terrain, probe=probe)
        AutopilotPatrolRunner._fuse_tracked_range(stub, now, _state(now))
        terrain.observe_absolute_z.assert_not_called()

    def test_position_sigma_gate_blocks(self):
        now = 1000.0
        terrain = _terrain()
        probe = _probe((30, 0.88, now - 0.5))
        stub = _RunnerStub(terrain=terrain, probe=probe)
        AutopilotPatrolRunner._fuse_tracked_range(
            stub, now, _state(now, sigma=MAX_POSITION_SIGMA_UNITS + 0.1))
        terrain.observe_absolute_z.assert_not_called()
        self.assertEqual(probe.take.call_count, 1)  # 门控前已取走，不重复使用

    def test_disabled_config_does_nothing(self):
        now = 1000.0
        terrain = _terrain()
        probe = _probe((30, 0.88, now - 0.5))
        stub = _RunnerStub(config={'追踪距离Z校正': False}, terrain=terrain, probe=probe)
        AutopilotPatrolRunner._fuse_tracked_range(stub, now, _state(now))
        probe.take.assert_not_called()
        terrain.observe_absolute_z.assert_not_called()

    def test_missing_anchor_does_nothing(self):
        now = 1000.0
        terrain = _terrain()
        probe = _probe((30, 0.88, now - 0.5))
        stub = _RunnerStub(anchor=None, terrain=terrain, probe=probe)
        AutopilotPatrolRunner._fuse_tracked_range(stub, now, _state(now))
        probe.take.assert_not_called()
        terrain.observe_absolute_z.assert_not_called()

    def test_bridge_quality_gate_blocks(self):
        now = 1000.0
        terrain = _terrain()
        probe = _probe((30, 0.88, now - 0.5))
        stub = _RunnerStub(
            terrain=terrain, probe=probe,
            bridge=lambda now=None: {'within_original_age_limit': False})
        AutopilotPatrolRunner._fuse_tracked_range(stub, now, _state(now))
        terrain.observe_absolute_z.assert_not_called()

    def test_degenerate_geometry_is_rejected(self):
        now = 1000.0
        terrain = _terrain()
        probe = _probe((2, 0.90, now - 0.5))  # 正上方 2m：A < min_vertical_m
        stub = _RunnerStub(terrain=terrain, probe=probe)
        AutopilotPatrolRunner._fuse_tracked_range(stub, now, _state(now))
        terrain.observe_absolute_z.assert_not_called()

    def test_observe_rejection_is_not_fatal(self):
        now = 1000.0
        terrain = _terrain(accepted=False)
        probe = _probe((30, 0.88, now - 0.5))
        stub = _RunnerStub(terrain=terrain, probe=probe)
        AutopilotPatrolRunner._fuse_tracked_range(stub, now, _state(now))
        terrain.observe_absolute_z.assert_called_once()

    def test_moving_uses_capture_time_position(self):
        # 读数采集时 est=(0,0)，控制时刻已到 (9,0)；反解必须用采集时刻 XY。
        now = 1000.0
        terrain = _terrain()
        probe = _probe((30, 0.88, now - 1.0))
        pos = _PosStub(xy=(0.0, 0.0))
        stub = _RunnerStub(terrain=terrain, probe=probe, pos=pos)
        AutopilotPatrolRunner._fuse_tracked_range(
            stub, now, _state(now, position=(9.0, 0.0)))
        self.assertEqual(pos.calls, [now - 1.0])
        args, kwargs = terrain.observe_absolute_z.call_args
        self.assertEqual(kwargs['xy'], (0.0, 0.0))
        self.assertAlmostEqual(args[0], 80.0)  # r=0 → A=30；用当前 XY 会得到 ~78.6

    def test_capture_position_sigma_is_folded_into_range_sigma(self):
        # capture σ=6 地图单位、upm=1 → σ_r=max(0.5, 6m)，不许仍按 0.5m 处理。
        now = 1000.0
        terrain = _terrain()
        probe = _probe((30, 0.88, now - 1.0))
        pos = _PosStub(sigma_units=6.0)
        stub = _RunnerStub(terrain=terrain, probe=probe, pos=pos)
        with patch('src.autopilot.runner.solve_player_z', wraps=solve_player_z) as solver:
            AutopilotPatrolRunner._fuse_tracked_range(stub, now, _state(now))
        self.assertAlmostEqual(solver.call_args.kwargs['sigma_r_m'], 6.0)

    def test_capture_position_unavailable_falls_back_and_expands_sigma_r(self):
        # 历史不可用：退化当前 XY，σ_r = speed*age + 2m = 9*1 + 2 = 11m。
        now = 1000.0
        terrain = _terrain()
        probe = _probe((30, 0.88, now - 1.0))
        pos = _PosStub(error=RuntimeError('history evicted'))
        stub = _RunnerStub(terrain=terrain, probe=probe, pos=pos)
        with patch('src.autopilot.runner.solve_player_z', wraps=solve_player_z) as solver:
            AutopilotPatrolRunner._fuse_tracked_range(
                stub, now, _state(now, position=(9.0, 0.0), speed=9.0))
        args, kwargs = solver.call_args
        self.assertEqual(args[1], (9.0, 0.0))
        self.assertAlmostEqual(kwargs['sigma_r_m'], 11.0)
        _, obs_kwargs = terrain.observe_absolute_z.call_args
        self.assertEqual(obs_kwargs['xy'], (9.0, 0.0))

    def test_capture_age_beyond_filter_history_falls_back(self):
        # 超出滤波器历史窗口（0.5s）时 state_at 结果不可信，退化当前 XY。
        now = 1000.0
        terrain = _terrain()
        probe = _probe((30, 0.88, now - 1.0))
        pos = _PosStub(xy=(0.0, 0.0), history_seconds=0.5)
        stub = _RunnerStub(terrain=terrain, probe=probe, pos=pos)
        AutopilotPatrolRunner._fuse_tracked_range(
            stub, now, _state(now, position=(9.0, 0.0)))
        _, kwargs = terrain.observe_absolute_z.call_args
        self.assertEqual(kwargs['xy'], (9.0, 0.0))


class TrackedRangeSubmitTests(unittest.TestCase):
    @staticmethod
    def _stub(verdict, *, probe=None):
        guard = SimpleNamespace(verdict=lambda: verdict)
        stub = _RunnerStub(terrain=Mock(), probe=probe or Mock(), guard=guard)
        stub.task.storage_root = None
        return stub

    def test_fresh_guard_with_matching_stamp_submits(self):
        stamp = 1000.0
        probe = Mock()
        probe.submit.return_value = True
        stub = self._stub(SimpleNamespace(screen='world', fresh=True, stamp=stamp), probe=probe)
        AutopilotPatrolRunner._submit_tracked_range(stub, object(), stamp)
        probe.submit.assert_called_once()

    def test_guard_not_fresh_does_not_submit(self):
        stamp = 1000.0
        probe = Mock()
        stub = self._stub(SimpleNamespace(screen='world', fresh=False, stamp=stamp), probe=probe)
        AutopilotPatrolRunner._submit_tracked_range(stub, object(), stamp)
        probe.submit.assert_not_called()

    def test_guard_stamp_mismatch_does_not_submit(self):
        stamp = 1000.0
        probe = Mock()
        stub = self._stub(
            SimpleNamespace(screen='world', fresh=True, stamp=stamp - 0.25), probe=probe)
        AutopilotPatrolRunner._submit_tracked_range(stub, object(), stamp)
        probe.submit.assert_not_called()

    def test_guard_stamp_within_tolerance_submits(self):
        stamp = 1000.0
        probe = Mock()
        probe.submit.return_value = True
        stub = self._stub(
            SimpleNamespace(screen='world', fresh=True, stamp=stamp - 0.15), probe=probe)
        AutopilotPatrolRunner._submit_tracked_range(stub, object(), stamp)
        probe.submit.assert_called_once()


class TrackedRangeProbeTests(unittest.TestCase):
    def test_submit_reads_slot_once_and_throttles(self):
        clock = _Clock()
        probe = _TrackedRangeProbe(object(), clock=clock, worker_factory=InlineWorker)
        reading = TrackedDistance(42, 0.91, (10, 20, 30, 40))
        try:
            with patch('src.perception.tracked_distance.read_tracked_distance',
                       return_value=reading):
                self.assertTrue(probe.submit(object(), clock.t))
                self.assertFalse(probe.submit(object(), clock.t))  # 间隔内跳过
                self.assertEqual(probe.take(clock.t), (42, 0.91, clock.t))
                self.assertIsNone(probe.take(clock.t))  # 已消费
                clock.t += TRACKED_RANGE_INTERVAL
                self.assertTrue(probe.submit(object(), clock.t))
                self.assertEqual(probe.take(clock.t)[0], 42)
        finally:
            probe.close()

    def test_stale_slot_is_dropped_on_take(self):
        clock = _Clock()
        probe = _TrackedRangeProbe(object(), clock=clock, worker_factory=InlineWorker)
        try:
            with patch('src.perception.tracked_distance.read_tracked_distance',
                       return_value=TrackedDistance(55, 0.88, (0, 0, 1, 1))):
                self.assertTrue(probe.submit(object(), clock.t))
            clock.t += TRACKED_RANGE_MAX_AGE + 0.01
            self.assertIsNone(probe.take(clock.t))
            self.assertIsNone(probe.take(clock.t))
            self.assertGreaterEqual(probe.stats['stale'], 1)
        finally:
            probe.close()

    def test_expired_frame_is_not_submitted(self):
        clock = _Clock()
        probe = _TrackedRangeProbe(object(), clock=clock, worker_factory=InlineWorker)
        try:
            self.assertFalse(probe.submit(object(), clock.t - TRACKED_RANGE_MAX_AGE - 1.0))
            self.assertEqual(probe.stats['submitted'], 0)
        finally:
            probe.close()

    def test_reader_exception_is_isolated(self):
        clock = _Clock()
        probe = _TrackedRangeProbe(object(), clock=clock, worker_factory=InlineWorker)
        try:
            with patch('src.perception.tracked_distance.read_tracked_distance',
                       side_effect=RuntimeError('ocr')):
                self.assertTrue(probe.submit(object(), clock.t))
            self.assertIsNone(probe.take(clock.t))
            self.assertEqual(probe.stats['failed'], 1)
        finally:
            probe.close()

    def test_none_reading_counts_as_empty(self):
        clock = _Clock()
        probe = _TrackedRangeProbe(object(), clock=clock, worker_factory=InlineWorker)
        try:
            with patch('src.perception.tracked_distance.read_tracked_distance',
                       return_value=None):
                self.assertTrue(probe.submit(object(), clock.t))
            self.assertIsNone(probe.take(clock.t))
            self.assertEqual(probe.stats['empty'], 1)
        finally:
            probe.close()


if __name__ == '__main__':
    unittest.main()