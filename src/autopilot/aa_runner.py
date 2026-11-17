"""AA复用A的运动顺序；独立领取发现结果与发布报告，不修改任务配置。"""
from __future__ import annotations

from collections import OrderedDict
from dataclasses import dataclass
import re
import sys
import threading
import time
from types import MappingProxyType

from src import experiment_registry
from src.perception.selection import MODE_KEY as PERCEPTION_MODE_KEY, EXISTING as PERCEPTION_EXISTING
from src.map.geometry import Point
from src.map.wasd_navigation import NavigationError
from .aa_report import AAReportWriter, IOContext, ReportFreezer, FreezeBudgetExceeded
from .aa_brain import AABrain
from .recorder import AARecorder
from . import (SCHEME_AA, SCHEME_CONFIG_KEY, BACKGROUND_CONFIG_KEY, TWO_STAGE_CONFIG_KEY,
               RECOVERY_CONFIG_KEY)
from .runner import AutopilotPatrolRunner, PHASES, _DiscoveryFixResult


@dataclass(frozen=True)
class _AAReconfirmFix:
    fix: object
    cursor: int
    started: float
    deadline: float
    released_since: float


class _AAPipeline:
    def __init__(self, base, trial):
        self.base, self.trial = base, trial
        self.slow, self.fix, self.report_lock = base.slow, base.fix, base.report_lock
        if trial is not None:
            try:
                if not trial.quiesce(timeout=.5):
                    raise NavigationError('推荐导航发现线程未停稳，不能切换本航线报告锁')
                trial.bind_report_lock(self.report_lock)
            except Exception:
                base.stop(timeout=.5)
                raise

    def quiesce(self, timeout=8.):
        started = time.monotonic()
        owned = self.trial is None or self.trial.quiesce(timeout=min(.5, timeout))
        stopped = self.base.quiesce(timeout=max(0., timeout-(time.monotonic()-started)))
        return owned and stopped

    def resume(self):
        if self.trial is not None and self.trial.resume() is False:
            raise NavigationError('推荐导航发现线程尚未恢复，未恢复巡航')
        self.base.resume()

    def stop(self, timeout=3.):
        started = time.monotonic()
        owned = self.trial is None or self.trial.quiesce(timeout=min(.5, timeout))
        stopped = self.base.stop(timeout=max(0., timeout-(time.monotonic()-started)))
        return owned and stopped


class AAPatrolRunner(AutopilotPatrolRunner):
    SUPPORTED_SCHEMES = (SCHEME_AA,)
    SCHEME_BACKENDS = {SCHEME_AA: 'sift'}
    CONTROL_SCHEMES = (SCHEME_AA,)
    # 无构造的离线执行器替身保持既有AA默认合同；真实实例总由冻结选择覆盖。
    _async_report = _before_yaw = _continuous_turn = _timely_intake = True

    def __init__(self, task, *args, **kwargs):
        if task.config.get(SCHEME_CONFIG_KEY) != SCHEME_AA:
            raise NavigationError('推荐导航入口需要明确选择推荐导航')
        if task.config.get(BACKGROUND_CONFIG_KEY, False) is not False:
            raise NavigationError('推荐导航首版仅支持前台镜头＋W')
        if any(task.config.get(key, False) is not False for key in (TWO_STAGE_CONFIG_KEY, RECOVERY_CONFIG_KEY)):
            raise NavigationError('推荐导航本轮不混用两阶段转向或预测恢复，请关闭原实验选项')
        try:
            selected = experiment_registry.selection(task.config)
        except ValueError as exc:
            raise NavigationError(str(exc)) from exc
        self.experiment_selection = MappingProxyType(selected)
        self._async_report = selected['report'] == 'async'
        self._before_yaw = selected['hold'] == 'before_yaw'
        self._continuous_turn = selected['turn'] == 'continuous'
        self._timely_intake = selected['intake'] == 'timely'
        self._perception_mode = task.config.get(PERCEPTION_MODE_KEY, PERCEPTION_EXISTING)
        super().__init__(task, *args, **kwargs)
        trial = getattr(task, '_perception_trial', None)
        if self._timely_intake and trial is not None:
            from src.perception.aa_session import AATrialSession
            if not isinstance(trial, AATrialSession):
                raise NavigationError('推荐导航的发现处理未就绪，无法启动')
            factory = self._pipeline_factory
            self._pipeline_factory = lambda: _AAPipeline(factory(), trial)
        frozen = experiment_registry.snapshot(task.config, scheme_id=self.auto_report['scheme_id'],
                                               perception_mode=self._perception_mode)
        self.report['experiments'] = self.auto_report['experiments'] = frozen
        actual = {item['id']: selected[item['id']] for item in experiment_registry.MODULES
                  if item['mode'] == 'live'}
        if trial is None:
            actual['intake'] = 'not_applicable'
        implementation = 'autopilot-aa-modular-v1:' + ','.join(f'{key}={value}' for key, value in actual.items())
        self.report['implementation'] = self.auto_report['implementation'] = implementation
        self.auto_report['live_modules'] = actual
        self.auto_report['aa_result_owner'] = self._timely_intake and trial is not None
        self.auto_report['aa_scope'] = 'AA逐模块选择；legacy复用A完整生命周期；影子结果不进入控制或发现；实机待验'
        self.writer = None
        self._freezer = ReportFreezer()
        self._checkpoint_at = float('-inf')
        self._aa_quiesced = True
        self._aa_final_published = False
        self._aa_closed = False
        self._aa_io_failure = None
        self._aa_retry_used = False
        self._shadow = None
        self._shadow_enabled = any(selected[key] != 'off' for key in (
            'localization_shadow', 'icon_mask_shadow', 'recovery_shadow', 'shell_shadow'))
        if self._shadow_enabled:
            self._shadow_sources = OrderedDict()
            self._shadow_lock = threading.RLock()
            self._shadow_generation = 0
            self._shadow_current = None
            self._shadow_accepting = False
            self._shadow_epoch = len(self.report['autopilot_routes'])
            self._shadow_source_invalid = 0
            self._shadow_pending = None
            self._shadow_requires_fix = any(selected[key] != 'off' for key in (
                'localization_shadow', 'icon_mask_shadow', 'recovery_shadow'))

    def _check_experiments(self):
        try:
            current = experiment_registry.selection(self.task.config)
        except ValueError as exc:
            raise NavigationError(f'推荐导航模块选项无效：{exc}') from exc
        if current != self.experiment_selection:
            raise NavigationError('推荐导航模块选项已变更；请停止后重新开始')
        if self.task.config.get(PERCEPTION_MODE_KEY, PERCEPTION_EXISTING) != self._perception_mode:
            raise NavigationError('发现识别方式已变更；请停止后重新开始')

    def _check_mask_config(self):
        self._check_experiments()
        return super()._check_mask_config()

    def _check(self, now):
        self._check_experiments()
        return super()._check(now)

    def _start(self, position, sigma, departure):
        self._check_experiments()
        super()._start(position, sigma, departure)
        if self._continuous_turn:
            self.brain = AABrain(self.waypoints, self.bcfg, self.gcfg, start_cursor=self.cursor,
                                departure=departure, now=self.clock.perf_counter())
            self.auto_report['aa_navigation'] = dict(version='bounded-reconfirm-feedback-v3',
                pivot_distance_m=AABrain.PIVOT_DISTANCE_M, pivot_max_s=self.bcfg.pivot_max_s,
                reconfirm_max_s=AABrain.RECONFIRM_MAX_S, recovery_max_s=AABrain.RECOVERY_MAX_S,
                retry_limit_per_cursor=1, camera_evidence='independent_sift_and_arrow',
                reconfirm_prior='frozen_stop_origin_local_only', reconfirm_frame_max_age_s=.3,
                reconfirm_fix_admission='released_epoch_not_kf_speed',
                reconfirm_diagnostics='separate_timeout_drift_and_evidence_gates')
        if self._shadow_enabled:
            from .aa_shadow import AAShadowWorker
            self._shadow = AAShadowWorker(getattr(self.localizer, 'corridor', None),
                self.experiment_selection, data_root=self.task.storage_root,
                epoch=self._shadow_epoch, clock=self.clock, units_per_meter=self.units)
            self.task._aa_shadow_runner = self

    def _perceive(self, frame, stamp):
        if self._shadow is not None and self._shadow_accepting:
            from src.inference.contracts import FrameContext
            from src.map.wasd_navigation import Context
            getter = getattr(self.task, 'metadata_for_frame', None)
            metadata = getter(frame) if callable(getter) else None
            out = getattr(self.task, '_first_out', None)
            route = getattr(self.task, '_patrol_active_route_id', None)
            if (metadata is not None and metadata.timestamp == stamp and out is not None
                    and route and isinstance(self._context, Context)):
                source = FrameContext(f'{out.name}:{metadata.sequence}', stamp,
                    sequence=metadata.sequence, run_id=out.name, route_id=str(route),
                    original_size=(frame.shape[1], frame.shape[0]))
                state = self.est.state(stamp)
                fix = self._tick_fix
                if fix is None or fix.captured_at != stamp:
                    fix = None
                with self._shadow_lock:
                    self._shadow_current = source
                    self._shadow_sources[stamp] = (source, tuple(state.position), fix, self._shadow_generation)
                    while len(self._shadow_sources) > 8:
                        self._shadow_sources.popitem(last=False)
            else:
                self._shadow_source_invalid += 1
                self.auto_report['aa_shadow_source_invalid'] = self._shadow_source_invalid
        return super()._perceive(frame, stamp)

    def _slow_job(self, frame, stamp, pose, pose_error, source_context=None):
        result = super()._slow_job(frame, stamp, pose, pose_error, source_context)
        if self._shadow is not None:
            with self._shadow_lock:
                frozen = self._shadow_sources.get(stamp)
                if (frozen is not None and self._shadow_accepting and self._shadow_pending is None
                        and frozen[3] == self._shadow_generation):
                    # 只保留一个原slow共享帧引用；不复制/堆积整帧，主线程同stamp配对。
                    self._shadow_pending = (frame, stamp, frozen,
                        result['screen'] == 'world' and result['flight'] == 'airborne')
        return result

    def _aa_reconfirm(self):
        brain = getattr(self, 'brain', None)
        if self._continuous_turn and isinstance(brain, AABrain):
            return brain._reconfirm
        return None

    def _fix_prior(self, stamp):
        recovery = self._aa_reconfirm()
        if recovery is None:
            return super()._fix_prior(stamp)
        # 冻结的是停键前最后位置与原搜索半径，不沿仍带移动速度的KF外推找错地。
        radius = min(60.*self.units, max(10.*self.units,
                     3.*recovery['origin_sigma']+6.*self.units))
        return recovery['origin'], radius

    def _submit_fix(self, frame, stamp, prior, radius, now):
        recovery = self._aa_reconfirm()
        if recovery is None:
            return super()._submit_fix(frame, stamp, prior, radius, now)
        ready = self.pipeline.fix.take()
        if ready is not None:
            self._on_fix(ready)
        since = recovery['released_since']
        if (self.brain.phase == 'failed' or since is None
                or self.act.holding or self.est.heading.holding
                or not since <= stamp <= now or now-stamp > .3
                or now >= min(recovery['deadline'], self.brain._recovery_deadline)):
            return False
        # 取证不以前一次KF的低速/quiet为前提；否则残余速度只能等新SIFT却永远不提交。
        # 仍只占原fix线程/原节拍；每个新鲜原帧一次local，无全局补搜或额外重试额度。
        prior, radius = self._fix_prior(stamp)
        submitted = self.pipeline.fix.submit(self._aa_reconfirm_fix_job, frame, stamp, prior, radius,
            self.brain.cursor, recovery['started'], recovery['deadline'], since)
        if submitted:
            self._last_fix_submit = now
        return submitted

    def _aa_reconfirm_fix_job(self, frame, stamp, prior, radius, cursor, started, deadline, since):
        return _AAReconfirmFix(self._fix_job(frame, stamp, prior, radius),
                               cursor, started, deadline, since)

    def _on_fix(self, fix):
        if isinstance(fix, _AAReconfirmFix):
            recovery = self._aa_reconfirm()
            now = self.clock.perf_counter()
            raw = fix.fix
            valid = (recovery is not None and self.brain.phase != 'failed'
                and self.brain.cursor == fix.cursor and recovery['started'] == fix.started
                and recovery['released_since'] == fix.released_since
                and now < min(fix.deadline, self.brain._recovery_deadline)
                and fix.released_since <= raw.captured_at <= now and now-raw.captured_at <= .6
                and not self.act.holding and not self.est.heading.holding)
            self._event(dict(event='aa_pivot_reconfirm_fix', at=now, cursor=fix.cursor,
                captured_at=raw.captured_at, accepted=raw.accepted, keypoints=raw.keypoints,
                reason=(raw.reason or ('accepted' if raw.accepted else 'rejected'))
                       if valid else 'stale_reconfirm_context',
                prior_policy='frozen_stop_origin_local_only'))
            if not valid:
                return False  # 迟到/暂停/旧松键代次结果不得买回预算或进入导航融合。
            fix = raw
        result = super()._on_fix(fix)
        if isinstance(fix, _DiscoveryFixResult):
            return result  # 发现旁路不得进入导航影子、融合定位或终点证据。
        if self._shadow is not None:
            from .localizer import Fix
            raw = fix if isinstance(fix, Fix) else getattr(fix, 'fix', None)
            if isinstance(raw, Fix):
                with self._shadow_lock:
                    source = self._shadow_sources.get(raw.captured_at)
                    if source is not None:
                        self._shadow_sources[raw.captured_at] = (source[0], source[1], raw, source[3])
                    pending = self._shadow_pending
                    if pending is not None and pending[1] == raw.captured_at:
                        frame, stamp, source, visible = pending
                        self._shadow_pending = (frame, stamp, (source[0], source[1], raw, source[3]), visible)
        return result

    def _collect(self):
        super()._collect()
        if self._shadow is not None and self._shadow_current is not None:
            with self._shadow_lock:
                pending = self._shadow_pending
                if pending is not None:
                    frame, stamp, frozen, visible = pending
                    source = self._shadow_sources.get(stamp, frozen)
                    if (source[2] is not None or not self._shadow_requires_fix
                            or self.clock.perf_counter() - stamp >= .5):
                        self._shadow_pending = None
                        self._shadow_sources.pop(stamp, None)
                        if self._shadow_accepting and source[3] == self._shadow_generation:
                            self._shadow.submit(frame, captured_at=stamp, frame_context=source[0],
                                context=self._context, epoch=self._shadow_epoch,
                                predicted=source[1], predicted_at=stamp, original_fix=source[2],
                                visible_world=visible)
            report = self._shadow.poll(frame_context=self._shadow_current,
                                       context=self._context, epoch=self._shadow_epoch)
            if report is not None:
                self.auto_report['aa_shadow'] = report

    def _pause_shadow(self):
        if self._shadow is None:
            return
        with self._shadow_lock:
            self._shadow_accepting = False
            self._shadow_generation += 1
            self._shadow_sources.clear()
            self._shadow_pending = None
            self._shadow_current = None
        if not self._shadow.pause(timeout=.5):
            raise NavigationError('推荐导航影子线程暂停未确认，不能进入下一场景')

    def finish_shadow(self, timeout=1.):
        if self._shadow is None:
            return True
        with self._shadow_lock:
            self._shadow_accepting = False
            self._shadow_generation += 1
            self._shadow_sources.clear()
            self._shadow_pending = None
        if self._shadow_current is not None:
            report = self._shadow.poll(frame_context=self._shadow_current,
                                       context=self._context, epoch=self._shadow_epoch)
            if report is not None:
                self.auto_report['aa_shadow'] = report
        self.auto_report['aa_shadow_close_note'] = '关闭只保留已领取样本；未领取/处理中样本撤销，不宣称全部记录'
        if not self._shadow.close(timeout=timeout):
            self.auto_report['aa_shadow_close_error'] = '影子线程关闭未确认；保留资源，禁止下一轮'
            return False
        self._shadow = None
        if getattr(self.task, '_aa_shadow_runner', None) is self:
            self.task._aa_shadow_runner = None
        return True

    def _event(self, row):
        if (self._continuous_turn and row.get('event') == 'yaw_dispatched'
                and isinstance(self.brain, AABrain)):
            self.brain.note_yaw(row['pixels'], self.est.state(row['at']).pixels_per_degree)
        return super()._event(row)

    def _actuate(self, now, st, cmd):
        # 仅续期已经持有且本tick仍决定持有的W；新起步仍先转镜头再按W。
        if self._before_yaw and cmd.hold and not cmd.brake and self.act.holding:
            before = self.act.stats['refreshes']
            self.act.hold(self.clock.perf_counter())
            if self.act.stats['refreshes'] != before:
                self._event(dict(event='aa_renew_before_yaw', at=self.clock.perf_counter(),
                                 cursor=self.brain.cursor, input=self.act.heartbeat_snapshot()))
        return super()._actuate(now, st, cmd)

    def _guard_check(self, now):
        super()._guard_check(now)
        if (self._continuous_turn and isinstance(self.brain, AABrain) and self.brain.phase in ('align', 'pivot')
                and self.brain._reconfirm is None
                and self.act.holding and self.guard.fresh_positive()):
            # 使用同一段连续W的原箭头/SIFT证据，保持既有校正资格与冷却不变。
            self.est.sync_camera_course(self.clock.perf_counter())
        if not self._before_yaw or not self.act.holding or self.guard.fresh_positive():
            return
        # 慢线程短暂正判不能延后真实输入截止。沿用原0.9s软释放间隔。
        heartbeat = self.act.heartbeat_snapshot()
        age = heartbeat.get('heartbeat_age')
        if age is not None and age >= self.GUARD_STALE_RELEASE:
            self._release(self.clock.perf_counter(), 'aa_renewal_stale')

    def _make_recorder(self):
        if not self._async_report:
            return super()._make_recorder()
        out = getattr(self.task, '_first_out', None)
        if out is None and self._recorder_factory is None and not hasattr(self.task, '_patrol_store'):
            return None  # 无存储的纯内存 Mock；绝不回退 task 的同步写盘。
        if out is None:
            raise NavigationError('推荐导航报告输出目录未就绪')
        route = re.sub(r'[^0-9A-Za-z_-]+', '_', self.auto_report['route_id'])[:40] or 'route'
        recorder = (self._recorder_factory() if self._recorder_factory is not None else
                    AARecorder(out / 'autopilot' / f'route_{route}_{len(self.report["autopilot_routes"])}'))
        if not isinstance(recorder, AARecorder):
            raise NavigationError('推荐导航需要可靠报告 Recorder，未启动巡航')
        try:
            self.writer = AAReportWriter(recorder, IOContext.capture(self.task, self.auto_report['route_id']))
        except Exception:
            recorder.close()
            raise
        self.task._aa_report_runner = self
        self.auto_report['aa_report_identity'] = self.writer.context.identity(0)
        return recorder

    def _resume(self, *, grace=AutopilotPatrolRunner.STARTUP_GRACE):
        self._check_experiments()
        if self._shadow is not None:
            if not self._shadow.resume():
                self.auto_report['aa_shadow'] = dict(status='owner_unavailable',
                    reason='worker_resume_unconfirmed', selections=dict(self.experiment_selection))
                raise NavigationError('推荐导航影子线程尚未恢复，未恢复巡航')
            with self._shadow_lock:
                self._shadow_accepting = True
        if not self._async_report:
            return super()._resume(grace=grace)
        self._receive_io()
        if self._aa_io_failure:
            raise NavigationError(f'推荐导航报告写入未确认：{self._aa_io_failure}')
        if self.writer is not None:
            self.writer.resume()
            self.auto_report['aa_report_identity'] = self.writer.context.identity(self.writer.epoch)
        self._freezer = ReportFreezer()
        self._visit_path = []
        self._visit_uncertainty, self._visit_flushed_at = 0., None
        self._aa_quiesced = False
        super()._resume(grace=grace)

    def _receive_io(self):
        if self.writer is None:
            return
        for row in self.writer.take_events():
            # 即使旧线程迟到也不能污染下一轮或下一 epoch 的报告。
            identity = row['identity']
            if (self.task._first_report is not self.report or
                    identity != self.writer.context.identity(self.writer.epoch)):
                self.auto_report['aa_stale_results'] = self.auto_report.get('aa_stale_results', 0) + 1
                continue
            if not row['ok']:
                self._aa_io_failure = row['error']
                self.auto_report['aa_io_error'] = row['error']
            if row.get('visited'):
                self.report['confirmed_visits'] = sorted(set(self.report.get('confirmed_visits', ())) |
                                                        set(row['visited']))
            self._event(row)
        self.auto_report['aa_summary_coalesced'] = self.writer.coalesced

    def _publish(self, now, st, *, force=False):
        if not self._async_report:
            return super()._publish(now, st, force=force)
        task = self.task
        task._special_pose, task._special_pose_error = st.position, st.position_sigma
        task._special_pose_verified = False
        self.controller.heading = st.camera_yaw
        self._receive_io()
        if not force and self._aa_io_failure:
            raise NavigationError(f'推荐导航报告写入失败：{self._aa_io_failure}')
        if not force and now - self._last_publish_at < self.PUBLISH_INTERVAL:
            return
        gate = self.writer.gate if self.writer is not None else None
        if gate is not None and not gate.acquire(blocking=False):
            if force:
                raise NavigationError('推荐导航最终发布准入锁未释放，尾段未确认')
            return
        lock = self.pipeline.report_lock if self.pipeline is not None else None
        locked = False
        try:
            if self.writer is not None and self.writer.sealed and not force:
                return
            if lock is not None:
                locked = lock.acquire(blocking=False)
                if not locked:
                    if force:
                        raise NavigationError('推荐导航最终报告锁未释放，未确认尾段')
                    return
            self._last_publish_at = now
            wp = self.brain.target
            self.report.update(route_cursor=self.cursor, pulse_count=self.counter,
                current_target=self.route[self.cursor] if self.cursor < len(self.route) else None)
            stage = PHASES.get(self.brain.phase, self.brain.phase)
            if stage != self._stage:
                self._stage = stage
                # 不调用带日志磁盘 handler 的 _first_stage；保留内存及轻 UI。
                text = f'{self.scheme_label}：{stage}（航点 {min(self.cursor + 1, len(self.route))}/{len(self.route)}）'
                self.report['stage'] = text
                task.info_set('WASD', text)
            position = Point(*st.position)
            self.report.setdefault('trajectory', []).append(dict(kind='estimated', x=position.x, y=position.y,
                timestamp=time.time(), capture_timestamp=now, uncertainty_world=st.position_sigma,
                segment_id=getattr(task, '_patrol_segment_id', 0), label=f'autopilot:{self.cursor}'))
            self._visit_path.append(position)
            self._visit_uncertainty = max(self._visit_uncertainty, st.position_sigma)
            if self._visit_flushed_at is None:
                self._visit_flushed_at = now
            if force or now - self._visit_flushed_at >= self.VISIT_FLUSH_SECONDS:
                self._flush_visits(now, break_line=force)
            self._sync_report(st)
            if force or now - self._checkpoint_at >= .75:
                self.report['status'] = f'patrol running: autopilot:{self.cursor}'
                self.report['elapsed_seconds'] = now - getattr(task, '_patrol_started', self._started_at)
                self._checkpoint_at = now
                self._queue_checkpoint(now, stopped=force)
            if force:
                self._aa_final_published = True
        finally:
            if locked:
                lock.release()
            if gate is not None:
                gate.release()
        fresh = st.last_fix_at is not None and now - st.last_fix_at <= 1.5
        task.info_set('当前坐标', f'{st.position[0]:.1f}, {st.position[1]:.1f}')
        task.info_set('当前朝向', '未确认' if st.character_heading is None else f'{st.character_heading:.1f}°')
        task.info_set('镜头先验', f'{st.camera_yaw:.1f}°（{self.scheme_label} 估计）')
        task.info_set('当前航点', f'{min(self.cursor + 1, len(self.route)):02d}/{len(self.route):02d}'
                      + ('' if wp is None else f'（半径 {wp.radius / self.units:.0f}m）'))
        task.info_set('扫描进度', f'{min(self.cursor, len(self.route))}/{len(self.route)}')
        task.info_set('配准状态', '观测' if fresh else '推算')

    def _queue_checkpoint(self, now, *, stopped=False):
        if self.writer is None:
            return
        started = time.perf_counter()
        try:
            frozen = self._freezer.freeze(self.report, stopped=stopped)
        except FreezeBudgetExceeded as exc:
            self.auto_report['aa_freeze_deferred'] = self.auto_report.get('aa_freeze_deferred', 0) + 1
            self.auto_report['aa_freeze_last_error'] = str(exc)
            return
        finally:
            self._timing('aa_report_freeze', time.perf_counter() - started)
        self.writer.checkpoint(now, frozen, final=stopped)
        self.auto_report['aa_snapshot_at'] = now

    def _flush_visits(self, now=None, *, break_line=False):
        if not self._async_report:
            return super()._flush_visits(now, break_line=break_line)
        path = self._visit_path
        if len(path) >= 2 and self.writer is not None:
            ctx = self.writer.context
            row = dict(path=tuple(p.as_tuple() for p in path), uncertainty=self._visit_uncertainty,
                at=now, segment_id=getattr(self.task, '_patrol_segment_id', 0),
                evidence_id=f'{ctx.session}:aa:{ctx.route}:{self.writer.epoch}:autopilot_path:{self.cursor}')
            if not self.writer.path(row, final=break_line):
                self._aa_io_failure = '覆盖队列已满，尾段保留；未静默丢弃'
                self.auto_report['aa_io_error'] = self._aa_io_failure
                raise NavigationError(f'推荐导航{self._aa_io_failure}')
        self._visit_path = [] if break_line or not path else [path[-1]]
        self._visit_uncertainty = 0. if not self._visit_path else self._visit_uncertainty
        self._visit_flushed_at = now

    def _halt(self):
        if self._shadow is not None:
            self.act.release()
            self._pause_shadow()
        if not self._async_report:
            return super()._halt()
        # 与 A 相同的松键/quiesce/领取顺序，IO 屏障放在所有报告锁之外。
        self._endpoint_suspended = True
        self._invalidate_endpoint()
        self.act.release()
        now = self.clock.perf_counter()
        if self.est.heading.holding:
            self.est.on_hold(False, now)
        if not self.pipeline.quiesce():
            raise NavigationError('推荐导航后台识别线程未能及时暂停')
        self._collect()
        self._drain()
        with self.flight._lock:
            if self.flight._held_keys:
                raise NavigationError('推荐导航按键释放未确认')
        self._aa_quiesced = True
        self._flush_visits(now, break_line=True)
        if not self._report_barrier():
            raise NavigationError('推荐导航报告写入屏障未确认，未进入阻塞动作')
        if self._aa_io_failure:
            raise NavigationError(f'推荐导航报告写入失败：{self._aa_io_failure}')

    def _report_barrier(self, timeout=3.):
        if self.writer is None:
            return True
        drained = self.writer.drain(timeout)
        self._receive_io()
        self.auto_report['aa_io_pending'] = dict(paths=len(self.writer.paths),
            inflight=self.writer.inflight, failed=self.writer.failed_batch is not None,
            summary=self.writer.summary is not None)
        if drained:
            self._aa_io_failure = None
        if not drained:
            self.auto_report['aa_io_timeout'] = '报告写入屏障超时；保留 writer，禁止同步写入/下一轮'
        return drained

    def interrupt_reports(self, payload, timeout=3.):
        """watcher 只封住发布并排入中断；不取 report_lock，不读取当前 store。"""
        if self.writer is None:
            return True
        with self.writer.gate:
            if self._aa_closed:
                return True
            self.writer.sealed = True
            self.writer.interruption = dict(payload, tail_pending=True)
            self.writer._pump()
        # watcher 仅等候/缓存回执，不能从这里改 task confirmed_visits。
        return self.writer.drain(timeout)

    def assert_sync_reports(self):
        if self.writer is not None and (not self._aa_quiesced or not self.writer.idle or
                                        self.writer.failure or self.writer.failed_batch is not None):
            raise NavigationError('推荐导航报告单写屏障未确认，禁止同步 checkpoint/store 写入')
        self._receive_io()

    def finish_reports(self, timeout=3.):
        """超时保句柄，task 下一轮入口可重试清理；最终 summary 之前必须成功。"""
        if self._aa_closed:
            return True
        if not self._aa_quiesced:
            return False
        if self.writer is not None:
            if not self._report_barrier(timeout):
                if self._aa_retry_used or not self.writer.retry_failed():
                    return False
                self._aa_retry_used = True
                if not self._report_barrier(timeout):
                    return False
            if not self._aa_final_published and self.est is not None:
                self._publish(self.clock.perf_counter(), self.est.state(self.clock.perf_counter()), force=True)
                if not self._report_barrier(timeout):
                    return False
            with self.writer.gate:
                if not self.writer.idle or self.writer.failure:
                    return False
                if self.recorder.close(timeout) is False:
                    return False
                self._receive_io()
                self.auto_report['recorder'] = self.recorder.summary()
                self._aa_closed = True
        self._aa_closed = True
        if getattr(self.task, '_aa_report_runner', None) is self:
            self.task._aa_report_runner = None
        return True

    def _shutdown(self):
        original = sys.exc_info()[0] is not None
        try:
            return self._shutdown_reports()
        finally:
            if not self.finish_shadow() and not original and sys.exc_info()[0] is None:
                raise NavigationError('推荐导航影子线程关闭未确认；禁止下一轮')

    def _shutdown_reports(self):
        """先遵守 A 的退出刹车/松键顺序；IO 错误不覆盖原导航异常。"""
        if not self._async_report:
            return super()._shutdown()
        original = sys.exc_info()[0] is not None
        rep = self.auto_report
        self._endpoint_suspended = True
        self._invalidate_endpoint()
        try:
            try:
                self._exit_brake()
            except Exception as exc:
                rep['exit_brake_error'] = f'{type(exc).__name__}: {exc}'[:300]
            try:
                self.flight.release_all()
            except Exception as exc:
                rep['exit_release_error'] = f'{type(exc).__name__}: {exc}'[:300]
            try:
                interrupted = self._drain(strict=False)
                if interrupted:
                    rep['exit_interruption'] = interrupted[:300]
            except Exception as exc:
                rep['exit_drain_error'] = f'{type(exc).__name__}: {exc}'[:300]
            self._aa_quiesced = self.pipeline is None or self.pipeline.stop()
            rep['pipeline_stopped'] = self._aa_quiesced
            if not self._aa_quiesced:
                raise NavigationError('推荐导航后台线程未停止；不冻结最终报告')
            if None not in (self.pipeline, self.act, self.est, self.brain):
                now = self.clock.perf_counter()
                if self.est.heading.holding:
                    self.est.on_hold(False, now)
                self._sync_brain(now)
                self.est.advance(now)
                self._publish(now, self.est.state(now), force=True)
            if not self.finish_reports():
                raise NavigationError('推荐导航报告关闭未确认；保留句柄，禁止下一轮')
        except Exception as exc:
            rep['aa_cleanup_error'] = f'{type(exc).__name__}: {exc}'[:300]
            if not original:
                raise
        finally:
            rep.update(elapsed_seconds=self.clock.perf_counter() - self._started_at,
                passed=len(self.passed), reanchors=self._reanchors,
                pulses=self.counter - self.initial_counter, held_seconds=self._held_total)
            self.task._camera_navigation_active = False
            self.task._special_motion = None
        if self._aa_io_failure and not original:
            raise NavigationError(f'推荐导航报告写入失败：{self._aa_io_failure}')


def follow_aa_route(task, controller, learning, route, origin, error, *, start_counter):
    learning.reset()
    return AAPatrolRunner(task, controller, route, origin, error, start_counter=start_counter).run()
