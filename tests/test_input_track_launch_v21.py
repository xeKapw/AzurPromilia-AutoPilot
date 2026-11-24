"""v21 专用回归。坐标由 Mock W 的物理持有时长产生；不读窗口、截图或输入设备。"""
import time
import unittest
from types import SimpleNamespace as NS
from unittest.mock import Mock, patch

from skibo.recording_trace import Trace
from src.map.input_timeline import ReplayDenied, compile_timeline
from src.tasks import input_track_replay as rt


class Keys:
    def __init__(self):
        self.events=[]; self.held={}; self.distance=0.

    def down(self,k,permit):
        if not permit() or k in self.held: return False
        self.events.append(('down',k)); self.held[k]=time.perf_counter(); return True

    def up(self,k):
        assert k in self.held
        if k=='W': self.distance=self.x()
        self.events.append(('up',k)); del self.held[k]; return True

    def x(self):
        since=self.held.get('W'); return self.distance+(0. if since is None else (time.perf_counter()-since)*8.)

    def turn(self,dx,dy,permit):
        if not permit(): return False
        self.events.append(('turn',(dx,dy))); return True


def recorded(w=.12, space=.20, *, long=False):
    span=3.2 if long else 1.0
    times=[i/50 for i in range(round((span+.1)*50)+1)]
    def key(k,a,b): return dict(key=k,start=a,end=b,phase='air',segment=1,id=k)
    samples=[dict(t=t,x=8*max(0.,min(t,span)-w),y=0.,phase='air',heading=9.,segment=1) for t in times]
    keys=sorted([key('Space',space,span-.10),key('W',w,span)],key=lambda k:k['start'])
    raw=dict(version=1,reference_speed=907,origin_policy='stable_v1',turn_source='raw_relative',issues=[],
             duration=times[-1],samples=samples,intervals=keys,turns=[dict(t=.38,dx=3,dy=-2,segment=1)])
    return compile_timeline(raw,[],air_speed=907)


class LaunchTests(unittest.TestCase):
    def physical(self, plan, *, air_at, mode='ok'):
        io=Keys(); report={}; self.last_io,self.report=io,report
        start=time.perf_counter()
        def read(**kw):
            time.sleep(.012); now=time.perf_counter(); elapsed=now-start
            if mode=='nonworld' and elapsed>.48: raise ReplayDenied('非世界')
            if mode=='stale' and elapsed>.48: return None
            x=io.x()
            if mode=='stalled': x=0.
            if mode=='stall_again': x=min(x,5.)
            if mode=='reverse': x=-x
            return rt.Observation(now,(x,0.),.03,'ground' if elapsed<air_at else 'air',9.)
        owner=rt.Owner(io,lambda:mode!='focus' or time.perf_counter()-start<.48,start+8.)
        observer=NS(observe=read,publish=lambda *a:None)
        return rt.play(plan,owner,observer,rt.Observation(start,(0.,0.),.03,'ground',9.),units=1.,report=report)

    def test_single_recorded_sift_backjump_cannot_define_or_reverse_source_direction(self):
        # 参考 test104 的 W 起始后先跳前、单帧跳回、随后才出现连续位移。
        p=NS(times=tuple(.1*i for i in range(10)),samples=tuple(dict(x=x,y=0.) for x in (0,0,0,0,1,13,-10,12,15,20)))
        self.assertIsNone(rt.source_progress_vector(p,.3,.61,1.))
        self.assertIsNone(rt.source_progress_vector(p,.3,.81,1.))
        self.assertEqual(rt.source_progress_vector(p,.3,.91,1.),(15.,0.,15.))

    def test_source_order_simultaneous_before_and_after_space_no_confirmation(self):
        for w in (.12,.20,.28):
            with self.subTest(w=w):
                p=recorded(w=w); self.assertFalse(p.ground_space_confirmed)
                self.assertIsNotNone(rt.launch_envelope(p,1.))
                self.assertEqual(self.physical(p,air_at=.66)['status'],'complete')
                self.assertEqual(self.last_io.events,[(e.kind,e.value) for e in p.edges])
                self.assertTrue(self.report['launch_progress']['confirmed']); self.assertFalse(self.last_io.held)

    def test_phase_lags_more_than_two_seconds_but_independent_repeated_progress(self):
        p=recorded(long=True)
        self.physical(p,air_at=2.85)
        self.assertGreater(self.report['confirmed_air_at'],2.2)
        self.assertGreater(self.report['launch_progress']['windows'],2)
        for mode in ('stalled','stall_again'):
            with self.subTest(mode=mode), self.assertRaises(ReplayDenied):self.physical(p,air_at=9.,mode=mode)
            self.assertEqual(self.report['launch_progress']['confirmed'],mode=='stall_again')
            self.assertFalse(self.last_io.held)
            self.assertEqual(self.last_io.events.count(('down','Space')),1)

    def test_focus_wrong_direction_nonworld_missing_fix_stop_without_resend(self):
        for mode in ('focus','reverse','nonworld','stale'):
            with self.subTest(mode=mode), self.assertRaises(ReplayDenied): self.physical(recorded(long=True),air_at=4.,mode=mode)
            self.assertFalse(self.last_io.held)
            for key in ('W','Space'):
                self.assertEqual(self.last_io.events.count(('down',key)),1)
                self.assertEqual(self.last_io.events.count(('up',key)),1)

    def test_real_recording_keeps_ground_w_and_airborne_w_one_physical_interval(self):
        world=NS(boundary=[(-100,-100),(100,-100),(100,100),(-100,100)],holes=[],teleports=[],bosses=[])
        for wi in (6,7):
            tr=Trace('m','长按空格',1.,reference_speed=907,ground_reference_speed=450)
            for i in range(22):
                stamp=1.+i*.1
                tr.frame(stamp,(max(0,min(i,19)-wi)*1.6,0.),9.,'ground' if i<12 else 'airborne')
                tr.turns([]); tr.keys(stamp,({'W'} if wi<=i<19 else set())|({'Space'} if 7<=i<17 else set()))
            tr.finish(3.2); r=tr.full_draft(world)['route']; self.assertEqual(r['input_track']['issues'],[])
            p=compile_timeline(r['input_track'],r['waypoints'],air_speed=907,ground_speed=450)
            self.assertIsNotNone(rt.launch_envelope(p,1.))
            for key,a,b in [('Space',.7,1.7),('W',wi/10,1.9)]:
                es=[e for e in p.edges if e.value==key]
                self.assertEqual([e.kind for e in es],['down','up'])
                self.assertAlmostEqual(es[0].at+p.source_start,a);self.assertAlmostEqual(es[1].at+p.source_start,b)

    def test_warmup_stamp_does_not_count_or_become_fresh_on_retry(self):
        p=recorded(); now=time.perf_counter(); io=NS(idle=lambda:True)
        obs=NS(observe=lambda **_:rt.Observation(now,(0.,0.),1.,'air',9.))
        diag={}
        with self.assertRaisesRegex(ReplayDenied,'预热前'):
            rt.origin_frame(obs,io,now+5,plan=p,units=1.,diagnostics=diag,after=now)
        self.assertEqual(diag['stable'],0)

    def test_follow_origin_waits_for_a_live_seed_lease_without_changing_macro(self):
        from src.tasks.input_track_policy import RECORDED_V34
        for follow in (False, True):
            clock = [0.]
            def observe(**_):
                clock[0] = round(clock[0]+.10,2)
                world = -.25 if clock[0] <= .30 else clock[0]
                return rt.Observation(clock[0],(0.,0.),.1,'air',9.,world)
            diagnostics = {}
            with patch.object(rt,'CLOCK',side_effect=lambda:clock[0]):
                fix = rt.origin_frame(NS(observe=observe,policy=RECORDED_V34),NS(idle=lambda:True),3.,
                                      plan=recorded(),units=1.,diagnostics=diagnostics,seed_lease=follow)
            self.assertAlmostEqual(fix.stamp,.40 if follow else .30)
            self.assertEqual(diagnostics['stage'],'accepted')

    def test_periodic_world_ocr_uses_capture_age_not_last_fix_or_warmup(self):
        import numpy as np
        frame=np.zeros((1080,1920,3),np.uint8); clock=[10.]
        task=Mock(); task._first_fresh_frames.side_effect=lambda **_:iter([(frame,clock[0])]); task.ocr_engine.status={'last_call':'ok'}
        task._classify_screen.return_value=NS(kind='world',source='ocr')
        ob=object.__new__(rt.TaskObserver); ob.task=task; ob.prior=(0.,0.); ob.world_stamp=-float('inf');ob.stamp=0.
        ob.hud=ob.bbox=None; ob.arrow=Mock();ob.arrow.read_frame.return_value=NS(accepted=True,heading=9.,reason='',raw_heading=9.);ob.matcher=Mock();ob.diagnostics={'max_ms':{},'samples':0}
        ob.frame_seq=0; ob.display=NS(latest=None); ob.display_fix=None
        ob.matcher.locate.side_effect=lambda f,t,**_:NS(captured_at=t,accepted=True,backend='sift',position=(0.,0.),sigma=.1,to_dict=lambda:{})
        with patch.object(rt,'CLOCK',side_effect=lambda:clock[0]), patch('src.image.world_frame_guard.check_world_hud',return_value=NS(accepted=True,reason='',to_dict=lambda:{})):
            ob.warmup(); self.assertEqual(ob.world_stamp,-float('inf'))
            clock[0]+=.03; first=ob.observe(); self.assertEqual(first.world_stamp,clock[0])
            clock[0]+=.05; next_fix=ob.observe(); self.assertEqual(first.expires,next_fix.expires)
            self.assertEqual(task._classify_screen.call_count,2)
            with self.assertRaisesRegex(ReplayDenied,'OCR 正判过期'):
                rt.check_pose(recorded(),next_fix,0.,units=1.,now=first.expires+.01,check_phase=False)
            clock[0]+=rt.WORLD_RECHECK; task._classify_screen.return_value=NS(kind='bigmap',source='ocr')
            with self.assertRaisesRegex(ReplayDenied,'世界界面'):ob.observe()

    def test_follow_world_evidence_requires_fresh_ocr_hud_and_airborne_in_same_context(self):
        import numpy as np
        from src.tasks.input_track_policy import RECORDED_DEFAULT
        frame = np.zeros((1080, 1920, 3), np.uint8)
        for expected, screen, hud_ok, phase, context, cached in (
            (True, 'world', True, 'airborne', True, False),
            (False, 'world', False, 'airborne', True, False),
            (False, 'world', True, 'unknown', True, False),
            (False, 'world', True, 'ground', True, False),
            (False, 'world', True, 'airborne', False, False),
            (False, 'world', True, 'airborne', True, True),
            (False, 'unknown', True, 'airborne', True, False),
        ):
            with self.subTest(hud=hud_ok, screen=screen, phase=phase, context=context, cached=cached):
                ob = object.__new__(rt.TaskObserver)
                ob.task, ob.display, ob.diagnostics = Mock(), NS(latest=None), {'max_ms': {}, 'samples': 0}
                ob.prior, ob.world_stamp, ob.stamp = (0., 0.), 9.95 if cached else 9.70, 9.96
                ob.frame_seq, ob.hud, ob.bbox, ob.policy = 0, None, None, RECORDED_DEFAULT
                ob.task._first_fresh_frames.return_value = iter([(frame, 10.)])
                ob.task.ocr_engine.status = {'last_call': 'ok'}
                ob.task._classify_screen.return_value = NS(kind=screen, source='ocr')
                ob.valid_context = Mock(return_value=context)
                order = []
                ob.matcher = NS(locate=lambda *_a, **_k: order.append('sift') or NS(
                    accepted=False, position=None, to_dict=lambda: {}))
                with (patch.object(rt, 'CLOCK', return_value=10.01),
                      patch('src.image.world_frame_guard.check_world_hud', return_value=NS(
                          accepted=hud_ok, reason='', to_dict=lambda: {})),
                      patch('src.image.flight_pixel_detector.detect_flight_pixels', return_value=NS(status=phase))):
                    if not context:
                        with self.assertRaisesRegex(ReplayDenied, '暂停代已改变'):
                            ob.observe_follow(lambda *row: order.append(row))
                    else:
                        self.assertIsNone(ob.observe_follow(lambda *row: order.append(row)))
                self.assertEqual([row for row in order if isinstance(row, tuple)], [(10., 1)] if expected else [])
                if expected:
                    self.assertEqual(order, [(10., 1), 'sift'])
                else:
                    self.assertEqual(ob.world_stamp, 9.95 if cached else 10. if phase == 'ground' else 9.70)
                self.assertEqual(ob.task._classify_screen.call_count, int(not cached))

    def test_idle_diagnostics_distinguish_existing_keys_and_focus(self):
        io=object.__new__(rt.ForegroundIO);io.window=(1,2);io.source=Mock();io.io=NS(_pressed_keys=set());io.allowed=lambda:True
        io.source.foreground.return_value=None
        with self.assertRaisesRegex(ReplayDenied,'失焦'):io.idle()
        io.source.foreground.return_value=io.window;io.source.keys.return_value={'W'}
        with self.assertRaisesRegex(ReplayDenied,'已有按键.*W'):io.idle()

    def test_deadline_not_reported_as_loss_of_focus_and_reading_retained(self):
        p=recorded(); start=time.perf_counter(); gate={}
        def slow(**_):
            time.sleep(.04); return rt.Observation(start,(0.,0.),1.,'air',9.)
        with self.assertRaisesRegex(ReplayDenied,'证据超时'):
            rt.origin_frame(NS(observe=slow),NS(idle=lambda:True),start+.02,plan=p,units=1.,diagnostics=gate)
        self.assertEqual(gate['last_reading']['xy'],[0.,0.]);self.assertGreater(gate['sample_ms'],20.)
