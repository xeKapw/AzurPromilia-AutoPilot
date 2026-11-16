"""巡航发现记录：特殊奇波与奇波蛋的感知、去重、通知和落盘。

从 ``SpecialKiboScanTask`` 拆出。本类只管“看到了什么、记在哪”；玩家位姿由调用方
传入（位姿怎么估、是否可作坐标锚点归巡航控制），不读任务内部状态。

落盘时机由调用方决定：``flush`` 只能在没有按住移动键时调用（磁盘 IO 不能挤占
飞行中的控制环，也不能和按键释放清理竞争）。
"""
from __future__ import annotations

import json
import math
import time
import threading
from collections import deque, OrderedDict
from copy import deepcopy
from types import SimpleNamespace

import cv2

from src.image.detection_assets import write_image

#: 两次小地图识别的最短间隔（非 force 调用）。
CAPTURE_INTERVAL_SECONDS = .35
#: 帧时间戳距今不超过该值，位姿才可作坐标锚点。
VERIFIED_FRAME_AGE_SECONDS = .75
#: 世界 3D 浮标复核的最短间隔。
WORLD_MARKER_INTERVAL_SECONDS = 1.
#: OCR 距离复核的最短间隔（单次约 150ms）。
OCR_CONFIRM_INTERVAL_SECONDS = 1.2
#: 奇波蛋通知的最短间隔。
EGG_NOTIFY_INTERVAL_SECONDS = 10.


class DiscoveryJournal:
    """一次巡航运行的发现记录。

    ``sightings``：``SpecialKiboSightings``（特殊奇波，自管落盘）；奇波蛋存在
    ``egg_path``（``eggs.json`` + 证据截图）。``report`` 是本次运行的报告 dict，
    会写入 ``recognition_timing`` / ``world_marker_confirmed`` / ``special_discoveries``。
    """

    def __init__(self, *, detector, sightings, egg_path, map_id, units_per_meter, radius_m,
                 report, log, ocr, show_count, clock=time, snapshot_dir=None, boss_sites=None,
                 fixed_catalog=None):
        from src.map.boss_sites import boss_sites as known_boss_sites
        self.detector = detector
        # 固定 boss 点位黑名单：默认只有用户给的小 boss；任务会把可 TP 的 boss 一起传进来。
        self.boss_sites = list(boss_sites) if boss_sites is not None else known_boss_sites(map_id)
        self.fixed_catalog = fixed_catalog
        self.sightings = sightings
        self.egg_path = egg_path
        self.map_id = map_id
        self.units = units_per_meter
        self.radius_m = radius_m
        self.report = report
        self._log = log
        self._ocr = ocr
        self._show_count = show_count
        self._clock = clock
        self.eggs = []
        self._egg_dirty = False
        self._egg_pending_evidence = []
        self._egg_notify_last = 0.
        self._egg_notified_ids = set()
        self._pending = []           # 仅保留最近一帧，供延迟 OCR 复核
        self._unnotified_ids = []
        self._displayed_count = None
        self._last_capture = 0.
        self._world_marker_seen = 0.
        self._world_marker_logged = False
        self._ocr_confirm_last = 0.
        # 多帧跟踪：occluded 候选需连续命中才进 sightings；按帧尺寸懒建。
        self._tracker = None
        self._tracker_height = None
        self._track_snapshots = {}   # track_id -> 首帧快照文件名
        # 本帧识别阶段落在 boss 屏蔽区、但旁边普通刷新点也说得通的图标：center -> 命中详情。
        self._boss_suspect_hits = {}
        self._plain_spawn_cache = (None, [])
        from src.map.candidate_snapshots import CandidateSnapshots
        if snapshot_dir is None and sightings is not None and getattr(sightings, 'path', None) is not None:
            snapshot_dir = sightings.path.parent / 'candidates'
        self.snapshots = CandidateSnapshots(snapshot_dir)
        self.shared_icon_tracking_enabled = False
        self._shared_runtime = SimpleNamespace(lock=threading.RLock(), source_lock=threading.Lock(), tracker=None, epoch=0,
            after=-math.inf, context=None, seen=deque(maxlen=128), last_stamp=-math.inf,
            bearings={}, next_id=1, binder=None, binding_context=None,
            sources=OrderedDict(), fixes=OrderedDict(), pending=deque(maxlen=8), incoming=deque(maxlen=8))
        self.site_binding_enabled = False

    def configure_site_binding(self, enabled, *, variant='catalog'):
        from src.map.site_binding import SiteBinder, VERSION
        if variant not in ('legacy', 'catalog', 'catalog_site'):
            raise ValueError('未知固定站点绑定变体')
        self.site_binding_enabled = bool(enabled)
        self.site_binding_variant = variant
        if enabled:
            self._shared_runtime.binder = SiteBinder(self.fixed_catalog, self._plain_spawns(),
                map_id=str(self.map_id), units_per_meter=self.units, radius_m=self.radius_m,
                pool_egg_sites=variant == 'catalog_site')
        self.report['fixed_site_binding'] = dict(enabled=bool(enabled), version=VERSION, variant=variant,
            diagnostics={'status': 'ready' if enabled else 'legacy'}, evidence=[])

    def register_icon_source(self, source):
        """复制前冻结的原帧上下文；不给 ndarray 副本生成新身份。"""
        state = self._shared_runtime
        with state.source_lock:
            if source.get('icon_epoch') != state.epoch:
                return
            state.sources[source['captured_at']] = dict(source)
            while len(state.sources) > 8:
                state.sources.popitem(last=False)

    def accept_binding_fix(self, fix, *, report_lock=None):
        """控制线程只投递原始测量；绝不等待识别锁或在这里计算目录。"""
        if self.site_binding_enabled and fix.accepted:
            self._shared_runtime.incoming.append(fix)

    def drain_binding_fixes(self, *, report_lock=None):
        """慢线程或停键刷盘领取；繁忙 owner 保留最多8份原测量。"""
        state = self._shared_runtime
        if not state.lock.acquire(blocking=False):
            return
        try:
            for _ in range(len(state.incoming)):
                try:
                    fix = state.incoming.popleft()
                except IndexError:
                    break
                self._accept_binding_fix(fix)
        finally:
            state.lock.release()

    def _accept_binding_fix(self, fix):
        state = self._shared_runtime
        with state.lock:
            source = state.sources.get(fix.captured_at)
            if source is None or not self._binding_source_valid(source):
                return
            sigma = float(fix.sigma)
            position = list(map(float, fix.position))
            if (not math.isfinite(sigma) or sigma < 0 or len(position) != 2
                    or not all(map(math.isfinite, position))):
                return
            evidence = dict(position=position, captured_at=fix.captured_at, stamp=fix.captured_at,
                frame_id=source['frame_id'], source='minimap_sift', uncertainty_units=3*sigma,
                uncertainty_basis='native_sift_sigma_3x_uncalibrated',
                absolute_verified=False, north_up=True)
            state.fixes[fix.captured_at] = evidence
            while len(state.fixes) > 8:
                state.fixes.popitem(last=False)
            for item in list(state.pending):
                if item['source'] == source:
                    state.pending.remove(item)
                    self._bind_record(**item, pose_evidence=evidence)

    def _binding_source_valid(self, source):
        state = self._shared_runtime
        return (bool(source.get('frame_id')) and source.get('icon_epoch') == state.epoch
                and source['captured_at'] > state.after
                and 0 <= self._clock.perf_counter()-source['captured_at'] <= VERIFIED_FRAME_AGE_SECONDS
                and source.get('map_id') == str(self.map_id))

    def _queue_binding(self, label, record, *, frame_id, captured_at, run_id, route_id,
                       frame_size, center, observation_time, track_id=None):
        if not self.site_binding_enabled:
            return
        state = self._shared_runtime
        with state.lock:
            source = state.sources.get(captured_at)
            if (source is None or source.get('frame_id') != frame_id
                    or source.get('run_id') != run_id or source.get('route_id') != route_id
                    or not self._binding_source_valid(source)):
                self.report['fixed_site_binding']['diagnostics'] = {'status': 'missing_or_stale_source'}
                return
            record.update(source='minimap', run_id=str(run_id), route_id=str(route_id),
                map_id=str(self.map_id), capture_timestamp=captured_at, frame_id=frame_id,
                frame_size=list(frame_size))
            item = dict(label=label, record=record, source=dict(source), frame_size=list(frame_size),
                center=list(center), observation_time=observation_time, track_id=track_id)
            evidence = state.fixes.get(captured_at)
            if evidence is None:
                state.pending.append(item)
                self.report['fixed_site_binding']['diagnostics'] = {'status': 'awaiting_same_frame_fix'}
            else:
                self._bind_record(**item, pose_evidence=evidence)

    def _bind_record(self, *, label, record, source, frame_size, center, observation_time,
                     track_id, pose_evidence):
        state = self._shared_runtime
        if not self._binding_source_valid(source):
            return
        # 记录已经被新帧更新时，不把旧 pose 与新 icon 拼接。旧帧快照只在 binder 内支持同址确认。
        context = (str(source['run_id']), str(source['route_id']), str(self.map_id))
        if context != state.binding_context:
            state.binder.reset()
            state.binding_context = context
        result = state.binder.observe(label, center=center, frame_size=frame_size,
            frame_id=source['frame_id'], captured_at=source['captured_at'],
            observation_time=observation_time, context=context, pose_evidence=pose_evidence,
            now=self._clock.perf_counter(), track_id=track_id)
        if record.get('frame_id') == source['frame_id'] and record.get('capture_timestamp') == source['captured_at']:
            previous = record.get('fixed_site_binding') or {}
            retain = (getattr(self, 'site_binding_variant', 'catalog') == 'catalog_site'
                      and previous.get('status') == 'catalog_associated'
                      and previous.get('context') == list(context)
                      and (result.get('projection') or {}).get('mode') == 'bearing'
                      and any(row.get('site_id') == previous.get('site_id')
                              for row in result.get('candidates', [])))
            if not retain:
                record['fixed_site_binding'] = result
                if result.get('source_evidence'):
                    record['fixed_site_binding_source'] = deepcopy(result['source_evidence'][-1])
            self._egg_dirty = self._egg_dirty or label == 'egg'
        report = self.report['fixed_site_binding']
        report['diagnostics'] = dict(status=result['status'], reason=result.get('reason'))
        report['evidence'].append(dict(label=label, frame_id=source['frame_id'],
            captured_at=source['captured_at'], status=result['status'], site_id=result.get('site_id')))
        del report['evidence'][:-32]

    def configure_shared_icon_tracking(self, enabled, *, variant='tracked'):
        """仅由运行开始时冻结的 AA 模块选择启用；不改变旧 _track。"""
        if variant not in ('legacy', 'tracked', 'multitracked'):
            raise ValueError('未知连续识别变体')
        self.shared_icon_tracking_variant = variant
        self.shared_icon_tracking_enabled = bool(enabled)
        self.report['shared_icon_tracking'] = dict(enabled=bool(enabled),
            version=None, diagnostics={'status': 'ready' if enabled else 'legacy'}, evidence=[])

    def reset_shared_icon_tracking(self, reason='context_changed'):
        state = self._shared_runtime
        with state.lock:
            state.epoch += 1
            state.after = self._clock.perf_counter()
            if state.tracker is not None:
                state.tracker.reset()
            state.context = None
            state.seen.clear()
            state.last_stamp = -math.inf
            state.bearings.clear()
            with state.source_lock:
                state.sources.clear()
            state.fixes.clear()
            state.pending.clear()
            state.incoming.clear()
            state.binding_context = None
            if state.binder is not None:
                state.binder.reset()
            if self.shared_icon_tracking_enabled:
                self.report['shared_icon_tracking'].update(
                    diagnostics=dict(status='reset', reason=str(reason)[:160], epoch=state.epoch), evidence=[])

    @property
    def shared_icon_epoch(self):
        return self._shared_runtime.epoch

    # ── 感知 ────────────────────────────────────────────────

    def capture(self, frame, *, force=False, pose=None, pose_error=0., pose_verified=False,
                frame_stamp=None, run_id=None, route_id=None, frame_id=None,
                trial_sink=None, minimap_eggs_enabled=True):
        if self.shared_icon_tracking_enabled or self.site_binding_enabled:
            with self._shared_runtime.lock:
                return self._capture(frame, force=force, pose=pose, pose_error=pose_error,
                    pose_verified=pose_verified, frame_stamp=frame_stamp, run_id=run_id,
                    route_id=route_id, frame_id=frame_id, trial_sink=trial_sink,
                    minimap_eggs_enabled=minimap_eggs_enabled)
        return self._capture(frame, force=force, pose=pose, pose_error=pose_error,
            pose_verified=pose_verified, frame_stamp=frame_stamp, run_id=run_id,
            route_id=route_id, frame_id=frame_id, trial_sink=trial_sink,
            minimap_eggs_enabled=minimap_eggs_enabled)

    def _capture(self, frame, *, force=False, pose=None, pose_error=0., pose_verified=False,
                 frame_stamp=None, run_id=None, route_id=None, frame_id=None,
                 trial_sink=None, minimap_eggs_enabled=True):
        """识别一帧世界画面里的特殊奇波和奇波蛋，只记内存，不落盘。

        ``pose_verified``：调用方认定该位姿可作坐标锚点；本方法再要求帧足够新鲜。
        """
        now = self._clock.perf_counter()
        if not force and now-self._last_capture < CAPTURE_INTERVAL_SECONDS:
            return
        if frame is None or getattr(frame, 'ndim', 0) != 3:
            return
        if self.shared_icon_tracking_enabled and not self._shared_source(
                frame, frame_id=frame_id, captured_at=frame_stamp, run_id=run_id, route_id=route_id):
            return
        self._last_capture = now
        verified = (pose is not None and pose_verified and frame_stamp is not None
                    and 0 <= now-frame_stamp <= VERIFIED_FRAME_AGE_SECONDS)
        stamp = (self._clock.time() - max(0., now-frame_stamp) if frame_stamp is not None
                 else self._clock.time())
        from src.image.minimap_special_icon import (detect_special_minimap, minimap_icon_rejection,
                                                    detect_egg_minimap, can_exclude_special_minimap,
                                                    minimap_icon_edge_clamped, minimap_icon_geometry)
        from src.map.boss_sites import boss_rejection
        candidates, rejected = [], []
        self._boss_suspect_hits = {}
        scale = frame.shape[0] / 1080.
        map_center, pixel_radius = minimap_icon_geometry(frame.shape[1], frame.shape[0])
        for icon in [*detect_special_minimap(frame, world_visible=True, rejected=rejected),
                     *self.detector.detect(frame, world_visible=True)]:
            reason = minimap_icon_rejection(icon.center, frame.shape)
            if reason is None and can_exclude_special_minimap(frame, icon.center, world_visible=True):
                reason = 'excluded'
            if reason is None and self.boss_sites:
                offset = (icon.center[0] - map_center[0], icon.center[1] - map_center[1])
                # 位姿可以是未验证估计（屏蔽只会少报，不会造坐标），但误差必须 <=15m。
                boss = boss_rejection(offset, pixel_radius=pixel_radius, radius_m=self.radius_m,
                    edge_clamped=minimap_icon_edge_clamped(offset, scale=scale),
                    units_per_meter=self.units, pose=pose, pose_error=pose_error, sites=self.boss_sites,
                    spawns=self._plain_spawns())
                if boss is not None and boss.get('spawns'):
                    # boss 旁边的普通刷新点也说得通：不丢弃，按疑似保留（地图标“疑似”，不弹通知）。
                    self._boss_suspect_hits[tuple(map(float, icon.center))] = boss
                    suspects = self.report.setdefault('boss_site_suspects', {})
                    suspects[boss['name']] = suspects.get(boss['name'], 0) + 1
                elif boss is not None:
                    reason = 'known_boss'
                    blocks = self.report.setdefault('boss_site_blocks', {})
                    blocks[boss['name']] = blocks.get(boss['name'], 0) + 1
            if reason is not None:
                rejected.append((icon.center, getattr(icon, 'mode', None), reason))
                continue
            if any(math.dist(icon.center, previous.center) <= 6*scale for previous in candidates):
                continue
            candidates.append(icon)
        eggs = detect_egg_minimap(frame, world_visible=True)
        strict_eggs = eggs
        shared_tracks = None
        if self.shared_icon_tracking_enabled:
            candidates, eggs, shared_tracks = self._shared_track(candidates, eggs, rejected, frame,
                frame_id=frame_id, captured_at=frame_stamp, pose=pose, pose_error=pose_error,
                verified=verified, stamp=stamp)
        if eggs and minimap_eggs_enabled:
            self.record_eggs(eggs, frame, pose=pose, pose_error=pose_error,
                             pose_verified=verified, timestamp=stamp, capture_timestamp=frame_stamp,
                             run_id=run_id, route_id=route_id)
        confirmed = False
        world_checked = False
        # 大世界浮标识别暂停使用；不为小地图类别背书，也不新增世界来源碎片。
        # 原检测函数与历史记录读取保留，后续开发可独立恢复。
        if self.shared_icon_tracking_enabled:
            icons, tracks = candidates, shared_tracks
        else:
            icons, tracks = self._track(candidates, rejected, frame, pose=pose, pose_error=pose_error,
                                        verified=verified, stamp=stamp, confirmed=confirmed)
        if icons and self.sightings is not None:
            new_ids = self.sightings.observe(icons, frame, pose=pose, pose_error=pose_error,
                                             pose_verified=verified, timestamp=stamp, world_visible=True,
                                             confirmed=confirmed, persist=False)
            self._unnotified_ids.extend(new_ids)
            self._attach_bearing_tracks(icons, tracks, stamp)
            for icon, track in zip(icons, tracks):
                record = next((r for r in reversed(self.sightings.records)
                    if r.get('last_seen') == stamp and tuple((r.get('icon') or {}).get('center', ()))
                    == tuple(icon.center)), None)
                if record is not None:
                    self._queue_binding('special', record, frame_id=frame_id, captured_at=frame_stamp,
                        run_id=run_id, route_id=route_id, frame_size=[frame.shape[1], frame.shape[0]],
                        center=icon.center, observation_time=stamp,
                        track_id=(getattr(icon, 'tracking_evidence', None) or {}).get('track_id'))
            # 延迟 OCR 只需最新一帧；每条记录各自保留锚点。
            self._pending = [(icons, frame.copy(), pose, pose_error, verified, stamp, confirmed)]
        stats = self.report.setdefault('recognition_timing',
            {'frames': 0, 'total_seconds': 0., 'max_seconds': 0.})
        duration = self._clock.perf_counter()-now
        stats['frames'] += 1
        stats['total_seconds'] += duration
        stats['max_seconds'] = max(stats['max_seconds'], duration)
        if trial_sink is not None:
            # 只提交同帧上下文；模型在独立有界工作器计算，不在识别锁内推理。
            trial_sink(frame, frame_id=frame_id, captured_at=frame_stamp,
                       observation_time=stamp, pose=pose, pose_error=pose_error,
                       pose_verified=verified, run_id=run_id, route_id=route_id,
                       legacy_eggs=strict_eggs, world_checked=world_checked)

    def _shared_source(self, frame, *, frame_id, captured_at, run_id, route_id):
        """来源身份由 task/FrameRegistry 校验；本层拒绝缺失、重复和倒序来源。"""
        state = self._shared_runtime
        report = self.report['shared_icon_tracking']
        if (not frame_id or not run_id or type(captured_at) not in (int, float)
                or not math.isfinite(captured_at)):
            report['diagnostics'] = dict(status='missing_source_identity', epoch=state.epoch)
            return False
        if not 0 <= self._clock.perf_counter()-captured_at <= VERIFIED_FRAME_AGE_SECONDS:
            report['diagnostics'] = dict(status='stale_source', epoch=state.epoch)
            return False
        if captured_at <= state.after:
            report['diagnostics'] = dict(status='source_before_reset', epoch=state.epoch)
            return False
        context = (str(run_id), str(self.map_id), route_id, state.epoch, tuple(frame.shape))
        if context != state.context:
            if state.tracker is not None:
                state.tracker.reset()
            state.context = context
            state.bearings.clear()
        if frame_id in state.seen or captured_at <= state.last_stamp:
            report['diagnostics'] = dict(status='duplicate_or_old_source', frame_id=str(frame_id), epoch=state.epoch)
            return False
        state.seen.append(frame_id)
        state.last_stamp = captured_at
        return True

    def _shared_track(self, candidates, eggs, rejected, frame, *, frame_id, captured_at,
                      pose, pose_error, verified, stamp):
        from src.perception import icon_tracking
        from src.map.minimap_icon_tracker import IconTrack, MinimapIconTracker
        from src.image.minimap_special_icon import minimap_icon_geometry
        state = self._shared_runtime
        if state.tracker is None:
            if getattr(self, 'shared_icon_tracking_variant', 'tracked') == 'multitracked':
                from src.perception.icon_multitrack import MultiIconTracker
                state.tracker = MultiIconTracker()
            else:
                state.tracker = icon_tracking.SharedIconTracker()
        result = state.tracker.update(frame, frame_id=frame_id, captured_at=captured_at,
            context=state.context, specials=candidates, eggs=eggs)
        report = self.report['shared_icon_tracking']
        report['version'] = getattr(state.tracker, 'VERSION', icon_tracking.VERSION)
        report['diagnostics'] = result.diagnostics
        rows = [dict(entry, label=label) for label, entries in result.evidence.items()
                for entry in entries]
        report['evidence'] = rows[-32:]
        common = dict(timestamp=stamp, pose=pose, pose_verified=verified)
        for center, mode, reason in rejected:
            self.snapshots.add(frame, center, status='rejected', reason=reason, mode=mode, **common)
        # 即使首帧尚未确认，也排队真实图像裁片；CandidateSnapshots 自带数量和频率上限。
        for label, strict, output in (('special', candidates, result.specials), ('egg', eggs, result.eggs)):
            accepted = {tuple(map(float, self._shared_center(item))) for item in output}
            for item in strict:
                center = self._shared_center(item)
                confirmed = tuple(map(float, center)) in accepted
                self.snapshots.add(frame, center, status='accepted' if confirmed else 'pending',
                    reason='shared_'+label+('_confirmed' if confirmed else '_pending'),
                    mode=getattr(item, 'mode', None),
                    track=dict(frame_id=str(frame_id), captured_at=captured_at, epoch=state.epoch), **common)
        # 仅借用旧轨迹的几何记录，不调用 update（其非occluded单帧捷径不适用）。
        map_center, radius = minimap_icon_geometry(frame.shape[1], frame.shape[0])
        recorder = MinimapIconTracker(map_center=map_center, pixel_radius=radius,
            radius_m=self.radius_m, units_per_meter=self.units)
        recorder._scale = frame.shape[0] / 1080.
        evidence = result.evidence.get('special', result.evidence.get('specials', []))
        for entry in result.diagnostics.get('pending', []):
            self.snapshots.add(frame, entry['center'], status='pending', reason='shared_pending_source',
                track=entry, **common)
            seed_label = entry.get('label')
            if (seed_label in ('egg', 'special') and self.site_binding_enabled
                    and getattr(self, 'site_binding_variant', 'catalog') == 'catalog_site'
                    and (seed_label == 'egg' or entry.get('witness_strength') == 'strong')):
                # 只保存清晰类别首帧的原始内区证据，不创建发现/通知；特殊不跨轨合票。
                source = state.sources.get(captured_at) or {}
                seed = dict(source='minimap', frame_id=frame_id, capture_timestamp=captured_at)
                self._queue_binding(seed_label, seed, frame_id=frame_id, captured_at=captured_at,
                    run_id=source.get('run_id'), route_id=source.get('route_id'),
                    frame_size=[frame.shape[1], frame.shape[0]], center=entry['center'],
                    observation_time=stamp, track_id=entry['track_id'])
            if entry.get('label') != 'special':
                continue
            key = entry['track_id']
            track = state.bearings.get(key)
            if track is None:
                track = IconTrack(state.next_id, stamp, stamp)
                state.next_id += 1
                state.bearings[key] = track
            icon = next((item for item in candidates if tuple(item.center) == tuple(entry['center'])), None)
            if icon is not None:
                recorder._record(track, icon, pose, stamp, pose_error, verified)
        tracks = []
        for index, icon in enumerate(result.specials):
            entry = evidence[index] if index < len(evidence) else {}
            key = entry.get('track_id')
            track = state.bearings.get(key) if key is not None else None
            if track is None:
                track = IconTrack(state.next_id, stamp, stamp, confirmed=True)
                state.next_id += 1
                if key is not None:
                    state.bearings[key] = track
            track.confirmed = True
            recorder._record(track, icon, pose, stamp, pose_error, verified)
            tracks.append(track)
        # 共享模块自己保有限轨迹；适配历史也不能无限累计。
        while len(state.bearings) > 64:
            del state.bearings[next(iter(state.bearings))]
        return list(result.specials), list(result.eggs), tracks

    @staticmethod
    def _shared_center(item):
        return item.center if hasattr(item, 'center') else item[0]

    def _track(self, candidates, rejected, frame, *, pose, pose_error, verified, stamp, confirmed):
        """多帧确认 + 候选快照；返回 (本帧交给 sightings 的图标, 对应轨迹)。"""
        from src.image.minimap_special_icon import minimap_icon_geometry
        from src.map.minimap_icon_tracker import MinimapIconTracker
        height, width = frame.shape[:2]
        if self._tracker is None or self._tracker_height != height:
            map_center, pixel_radius = minimap_icon_geometry(width, height)
            self._tracker = MinimapIconTracker(map_center=map_center, pixel_radius=pixel_radius,
                                               radius_m=self.radius_m,
                                               units_per_meter=self.units)
            self._tracker_height = height
            self._track_snapshots = {}
        update = self._tracker.update(candidates, frame_height=height, pose=pose, timestamp=stamp,
            world_confirmed=confirmed, pose_error=pose_error, pose_verified=verified)
        stats = self.report.setdefault('candidate_tracks', {
            'started': 0, 'confirmed': 0, 'expired_unconfirmed': 0, 'rejected': {}})
        snap = self.snapshots
        common = dict(timestamp=stamp, pose=pose, pose_verified=verified)
        for center, mode, reason in rejected:
            stats['rejected'][reason] = stats['rejected'].get(reason, 0) + 1
            snap.add(frame, center, status='rejected', reason=reason, mode=mode, **common)
        for icon, track in [*update.confirmed, *update.pending]:
            mode = getattr(icon, 'mode', None)
            entry = self._track_snapshots.get(track.track_id)
            if entry is None:
                stats['started'] += 1
                stats['confirmed'] += int(track.confirmed)
                image = snap.add(frame, icon.center, status='accepted' if track.confirmed else 'pending',
                                 reason='new_track', mode=mode, track=track.summary(), **common)
                self._track_snapshots[track.track_id] = {'image': image, 'confirmed': track.confirmed}
            elif track.confirmed and not entry['confirmed']:
                entry['confirmed'] = True
                stats['confirmed'] += 1
                snap.add(frame, icon.center, status='accepted', reason='confirmed', mode=mode,
                         track=track.summary(), **common)
        for track in update.expired:
            stats['expired_unconfirmed'] += 1
            entry = self._track_snapshots.pop(track.track_id, None) or {}
            snap.note({'event': 'track_expired_unconfirmed', 'timestamp': stamp,
                       'image': entry.get('image'), 'track': track.summary(), 'history': track.history})
        live = {track.track_id for track in self._tracker.tracks}
        for track_id in [k for k in self._track_snapshots if k not in live]:
            del self._track_snapshots[track_id]
        return [icon for icon, _ in update.confirmed], [track for _, track in update.confirmed]

    def _attach_bearing_tracks(self, icons, tracks, stamp):
        """把轨迹的方位线历史挂到对应 sightings 记录上，并做多帧交会 + 刷新点吸附。"""
        from src.map.bearing_fix import estimate_bearing_fix
        from src.map.minimap_icon_tracker import HISTORY_LIMIT
        records = getattr(self.sightings, 'records', None) or []
        for icon, track in zip(icons, tracks):
            center = tuple(map(float, icon.center))
            record = next((r for r in reversed(records) if r.get('last_seen') == stamp
                           and isinstance(r.get('icon'), dict)
                           and tuple(map(float, r['icon'].get('center', ()))) == center), None)
            if record is None:
                continue
            merged = {entry['t']: dict(entry) for entry in record.get('bearing_track') or []}
            merged.update({entry['t']: dict(entry) for entry in track.history})
            history = [merged[t] for t in sorted(merged)]
            if len(history) > HISTORY_LIMIT:
                half = HISTORY_LIMIT // 2
                history = history[:half] + history[-half:]
            record['bearing_track'] = history
            record['track_ids'] = sorted({*record.get('track_ids', []), track.track_id})
            spawns = getattr(self.sightings, 'candidates', None) or ()
            fix = estimate_bearing_fix(history, spawns, self.units, bosses=self.boss_sites)
            record['bearing_fix'] = fix
            verdict = self._boss_verdict(fix, record, self._boss_suspect_hits.get(center))
            if verdict is not None:
                # 每次有判断依据就以最新结论为准；没有依据（无方位线、无坐标锚）保留上次结论。
                key, info = verdict
                record.pop('boss_site', None)
                record.pop('boss_suspect', None)
                if key is not None:
                    record[key] = info

    def _plain_spawns(self):
        """特殊奇波候选刷新点 [(id, pos)]，去掉与 boss 同坐标的条目；按候选列表对象缓存。"""
        from src.map.boss_sites import spawns_without_bosses
        source = getattr(self.sightings, 'candidates', None) or []
        if self._plain_spawn_cache[0] is not source:
            self._plain_spawn_cache = (source, spawns_without_bosses(source, self.boss_sites, self.units))
        return self._plain_spawn_cache[1]

    def _boss_verdict(self, fix, record, hit):
        """这条记录和 boss 点位的关系。

        返回 ``('boss_site', 详情)``：确定是 boss；``('boss_suspect', 详情)``：可能是 boss，
        也可能是旁边的普通刷新点（详情里 ``spawns`` 列出这些点）；``(None, None)``：确定不是；
        ``None``：本次没有判断依据。
        """
        from src.map.bearing_fix import SNAP_UNIQUE_MARGIN
        from src.map.boss_sites import near_boss_site

        def spots(items):
            return [{'point_ids': list(c['point_ids']), 'position': list(c['position'])} for c in items]

        snap = fix.get('snap') or {}
        status = snap.get('status')
        if status == 'boss':
            best = snap['best']
            site = {'name': best['name'], 'kind': best['boss_kind'], 'site': best['site'],
                    'how': 'bearing_snap'}
            near = snap.get('near_spawns') or []
            return ('boss_suspect', {**site, 'spawns': spots(near)}) if near else ('boss_site', site)
        if status == 'ambiguous' and snap.get('near_boss') is not None:
            boss, best = snap['near_boss'], snap['best']
            rivals = [c for c in snap.get('alternatives') or [] if c['kind'] == 'spawn'
                      and c['chi2'] - best['chi2'] < SNAP_UNIQUE_MARGIN]
            return 'boss_suspect', {'name': boss['name'], 'kind': boss['boss_kind'], 'site': boss['site'],
                                    'how': 'bearing_snap', 'spawns': spots([best, *rivals])}
        anchor = record.get('coordinate_anchor') or {}
        if anchor.get('position') is not None:
            near = near_boss_site(anchor['position'], self.boss_sites, self.units,
                                  uncertainty_units=anchor.get('uncertainty_units') or 0.,
                                  spawns=self._plain_spawns())
            if near is None:
                return None, None
            return ('boss_suspect', near) if near.get('spawns') else ('boss_site', near)
        if status == 'unique':
            return None, None
        if hit is not None:
            return 'boss_suspect', {**hit, 'stage': 'recognition'}
        return None

    def record_eggs(self, detections, frame, *, world=False, pose=None,
                    pose_error=0., pose_verified=False, timestamp=None, capture_timestamp=None,
                    run_id=None, route_id=None):
        """记录同来源证据，只向本帧命中的蛋发通知。"""
        from src.map.special_kibo_sightings import (observe_egg_sightings, qualified_egg_triangulation,
                                                    egg_category_confirmed)
        now = self._clock.time() if timestamp is None else timestamp
        report = getattr(self, 'report', {})
        egg_path = getattr(self, 'egg_path', None)
        run_id = run_id or report.get('run_id') or (egg_path.parent.name if egg_path is not None else None)
        current_route = report.get('current_route') or {}
        route_id = route_id if route_id is not None else current_route.get('route_id')
        # 蛋没有完整刷新点目录：共用固定Boss核对，但不借特殊奇波点表删蛋。
        boss_checks = {}
        if not world and getattr(self, 'boss_sites', None):
            from src.map.boss_sites import egg_boss_verdict
            from src.image.minimap_special_icon import (classify_minimap_candidate,
                                                        minimap_icon_edge_clamped, minimap_icon_geometry)
            from src.perception.egg_structure import egg_candidate_evidence, has_recent_model_shell
            center, pixel_radius = minimap_icon_geometry(frame.shape[1], frame.shape[0])
            kept = []
            source_fresh = (type(capture_timestamp) in (int, float) and math.isfinite(capture_timestamp)
                            and 0 <= self._clock.perf_counter()-capture_timestamp <= VERIFIED_FRAME_AGE_SECONDS)
            for detection in detections:
                xy = detection[0] if isinstance(detection, (tuple, list)) else detection.center
                offset = (xy[0]-center[0], xy[1]-center[1])
                edge = (getattr(detection, 'edge_clamped', False)
                        or minimap_icon_edge_clamped(offset, scale=frame.shape[0]/1080.))
                options = dict(edge_clamped=edge, pixel_radius=pixel_radius, radius_m=self.radius_m,
                    units_per_meter=self.units, pose=pose, pose_error=pose_error,
                    pose_verified=bool(pose_verified and source_fresh), sites=self.boss_sites)
                verdict = egg_boss_verdict(offset, **options)
                if verdict is not None:
                    kind = classify_minimap_candidate(frame, xy, world_visible=True)
                    shell = egg_candidate_evidence(frame, xy, kind)['shell']
                    shell = shell or has_recent_model_shell(getattr(detection, 'model_evidence', None))
                    if shell:
                        verdict = egg_boss_verdict(offset, shell_evidence=True, **options)
                    stats = report.setdefault('egg_boss_checks', {'excluded': 0, 'suspect': 0, 'recent': []})
                    stats[verdict['status']] += 1
                    stats['recent'].append(dict(center=list(xy), capture_timestamp=capture_timestamp,
                                                route_id=route_id, verdict=verdict))
                    del stats['recent'][:-64]
                    if verdict['status'] == 'excluded':
                        self.snapshots.add(frame, xy, status='rejected', reason='known_boss_egg',
                            timestamp=now, pose=pose, pose_verified=pose_verified)
                        continue
                    boss_checks[tuple(map(float, xy))] = verdict
                kept.append(detection)
            detections = kept
        observed = []
        new_records = observe_egg_sightings(self.eggs, detections, frame,
            units_per_meter=self.units, radius_m=self.radius_m,
            pose=pose, pose_error=pose_error, pose_verified=pose_verified,
            timestamp=now, world=world, observed=observed, capture_timestamp=capture_timestamp,
            run_id=run_id, route_id=route_id, map_id=getattr(self, 'map_id', None))
        for record in new_records:
            self._egg_pending_evidence.append((record['image'], frame.copy()))

        for record in observed:
            if not world and getattr(self, 'site_binding_enabled', False):
                source = self._shared_runtime.sources.get(capture_timestamp) or {}
                self._queue_binding('egg', record, frame_id=source.get('frame_id'),
                    captured_at=capture_timestamp, run_id=run_id, route_id=route_id,
                    frame_size=[frame.shape[1], frame.shape[0]],
                    center=record.get('screen_xy') or (), observation_time=now,
                    track_id=(record.get('shared_icon_tracking') or {}).get('track_id'))
            catalog = getattr(self, 'fixed_catalog', None)
            if catalog is not None:
                from src.map.fixed_sites import associate_egg_site
                fresh = (type(capture_timestamp) in (int, float) and math.isfinite(capture_timestamp)
                         and 0 <= self._clock.perf_counter()-capture_timestamp <= VERIFIED_FRAME_AGE_SECONDS)
                record['fixed_site_association'] = associate_egg_site(record, catalog,
                    units_per_meter=self.units, source_fresh=fresh)
            center = tuple(map(float, record.get('screen_xy') or ()))
            if center in boss_checks:
                record['boss_coordinate_check'] = boss_checks[center]
            else:
                record.pop('boss_coordinate_check', None)
            rid = record.get('id')
            if rid in self._egg_notified_ids:
                continue
            if record.get('boss_coordinate_check'):
                continue  # 固定Boss邻近有歧义：保留证据，不用蛋通知冒充已排除Boss。
            is_confirmed = egg_category_confirmed(record)
            if not is_confirmed or now - self._egg_notify_last < EGG_NOTIFY_INTERVAL_SECONDS:
                continue
            anchor_pos = (record.get('coordinate_anchor') or {}).get('position')
            tri_pos = (qualified_egg_triangulation(record, self.units) or {}).get('position')
            if anchor_pos:
                detail = f"实测坐标 x {anchor_pos[0]:.1f} · y {anchor_pos[1]:.1f}"
            elif tri_pos:
                detail = f"多方位射线交会坐标 x {tri_pos[0]:.1f} · y {tri_pos[1]:.1f}"
            else:
                detail = "附近感知，尚无可靠坐标"
            source = '世界浮标' if record.get('source') == 'world_marker' else '小地图'
            self._log(f"奇波蛋发现（{source}）{detail}", notify=True)
            self._egg_notify_last = now
            self._egg_notified_ids.add(rid)
        self._egg_dirty = self._egg_dirty or bool(observed or new_records)
        return len(observed)

    # ── 落盘 ────────────────────────────────────────────────

    def flush(self):
        """通知新发现、做一次 OCR 距离复核，并把特殊奇波、奇波蛋和候选快照写盘。"""
        self.flush_eggs()
        if not self.snapshots.flush():
            self._log(f"candidate snapshot write deferred: {self.snapshots.write_error}")
        store = self.sightings
        if store is None:
            return
        for identity in self._unnotified_ids:
            record = next((r for r in store.records if r["id"] == identity), None)
            if record is None:
                continue
            boss = record.get('boss_site')
            if boss is not None:
                # 固定 boss 点位（黑名单）：照常记录原始证据，不弹通知。
                self._log(f"特殊奇波候选 [{identity}] 落在已知 boss 点位 {boss['name']} "
                          f"{boss['site']}，不通知")
                continue
            suspect = record.get('boss_suspect')
            if suspect is not None:
                spots = ' / '.join(f"x {s['position'][0]:.1f} · y {s['position'][1]:.1f}"
                                   for s in suspect.get('spawns', [])[:3]) or '未定'
                self._log(f"疑似特殊奇波 [{identity}] 靠近 boss {suspect['name']}，"
                          f"可能是旁边刷新点 {spots}；地图标为疑似，不通知")
                continue

            # 刷新点约束检查：若有候选刷新点列表，且本记录无任何匹配刷新点，判定为误报噪点不通知
            cand_spawns = record.get('candidate_spawns') or []
            snap = (record.get('bearing_fix') or {}).get('snap') or {}
            if getattr(store, 'candidates', None) and not cand_spawns and snap.get('status') not in ('unique', 'ambiguous'):
                self._log(f"忽略无匹配刷新点的特殊奇波候选 [{identity}]，不通知")
                continue

            estimate = (record.get('coordinate_anchor') or {}).get('position')
            coords = (f"x {estimate[0]:.1f} · y {estimate[1]:.1f}" if estimate is not None
                      else "附近感知，尚无可靠坐标")
            if estimate is None and snap.get('status') == 'unique':
                spot = snap['best']['position']
                coords = f"方位交会推测刷新点 x {spot[0]:.1f} · y {spot[1]:.1f}"
            self._log(f"特殊奇波图标发现 [{identity}] {coords}（未确认物种）", notify=True)
        self._unnotified_ids = []
        self._pending.clear()
        # 大世界浮标及其OCR复核暂停；只保存小地图本身的确认与关联证据。
        store.flush()
        self.report["special_discoveries"] = store.records
        self.report["special_sightings_file"] = str(store.path)
        count = len(store.records)
        if count != self._displayed_count:
            self._show_count(count, store.path)
            self._displayed_count = count

    def _confirm_distance(self, record, frame):
        from src.image.minimap_special_icon import find_distance_labels, verify_marker_above
        labels = find_distance_labels(frame, self._ocr(
            x=0.02, y=0.15, to_x=0.98, to_y=0.95, frame=frame, log=False))
        for label_center, distance_m in labels:
            if verify_marker_above(frame, label_center, distance_m) is None:
                continue
            record["ocr_distance_m"] = distance_m
            record['distance_confirmed'] = True
            record['suspected'] = False
            self._log(f"特殊奇波 double-check：3D 浮标 OCR 距离 {distance_m}m（记录 {record['id']}）",
                      notify=True)
            return

    def flush_eggs(self):
        if not self._egg_dirty or self.egg_path is None:
            return
        path = self.egg_path
        try:
            for relative, frame in self._egg_pending_evidence:
                image_path = path.parent / relative
                image_path.parent.mkdir(parents=True, exist_ok=True)
                if not write_image(image_path, frame):
                    raise OSError('彩蛋证据截图写入失败')
            from src.map.special_kibo_sightings import egg_category_confirmed
            for egg in self.eggs:
                egg['unconfirmed'] = not egg_category_confirmed(egg)
            temporary = path.with_suffix('.tmp')
            temporary.write_text(json.dumps({'schema': 1, 'map_id': self.map_id,
                'units_per_meter': self.units, 'eggs': self.eggs},
                ensure_ascii=False, indent=2), encoding='utf-8')
            temporary.replace(path)
        except OSError as exc:
            self._log(f"egg store write deferred: {exc}")
            return
        self._egg_pending_evidence = []
        self._egg_dirty = False
