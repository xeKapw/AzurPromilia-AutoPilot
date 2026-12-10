"""Offline map-overlay checks. Images, reviews and files are synthetic."""
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch

import cv2
import numpy as np
from fastapi.testclient import TestClient

from skibo.game_map_overlay import MapRegistration
from skibo.game_map_window import hit_rectangles
from skibo.server.app import create_app
from skibo.server.mock_runtime import MockRuntime


class OverlayTests(unittest.TestCase):
    def test_window_clips_to_interactive_pixels_at_display_scale(self):
        rects = list(hit_rectangles([[-.1, .1, .25, .5], [.9, .2, 1.2, .4],
                                    [0, 0, float('nan'), 1], [1, 0, 0, 1]], 1920, 1080))
        self.assertEqual(rects, [(0, 108, 480, 432), (1728, 216, 192, 216)])

    def test_review_persists_by_map_and_notifies_both_views(self):
        with TemporaryDirectory() as d:
            root = Path(d)
            app = create_app(MockRuntime(root), root, token="synthetic", readonly=False)
            app.state.hub.publish = Mock()
            client = TestClient(app, base_url="http://localhost")
            for key, status in [('sightings:a', 'captured'), ('eggs:b', 'false_positive')]:
                path = '/api/maps/forest/discovery-reviews'
                self.assertEqual(client.post(path, json=dict(key=key, status=status)).status_code, 401)
                response = client.post(path, headers={'X-Kibo-Token': 'synthetic'}, json=dict(key=key, status=status))
                self.assertTrue(response.json()['ok'])
                self.assertEqual(client.get(path).json()['reviews'][key]['status'], status)
                self.assertEqual(client.get(path.replace('forest', 'island')).json()['reviews'], {})
            self.assertEqual(app.state.hub.publish.call_count, 2)
            app.state.hub.publish.assert_called_with({'type': 'discovery_review_changed', 'map_id': 'forest'})
            # A separate API instance (desktop restart) sees the same archive.
            ui = create_app(MockRuntime(root), root, token="synthetic", readonly=True)
            self.assertEqual(ui.state.api.discovery_reviews('forest')['reviews']['eggs:b']['status'], 'false_positive')

    def test_map_registration_tracks_pan_zoom_and_rejects_unmatched_frames(self):
        with TemporaryDirectory() as d:
            root = Path(d)
            maps = root / 'assets/map'
            maps.mkdir(parents=True)
            rng = np.random.default_rng(14)
            base = np.full((1920,1920,3), 230, dtype=np.uint8)
            for _ in range(5000):
                xy = tuple(map(int,rng.integers(0,1920,2)))
                color = tuple(map(int,rng.integers(0,200,3)))
                cv2.circle(base, xy, int(rng.integers(2,15)), color, -1)
            cv2.imencode('.png',base)[1].tofile(str(maps/'island.png'))
            (maps/'island.json').write_text(json.dumps(dict(name='island', world_size=[8192,8192],
                boundary=[[-4096,-4096],[4096,-4096],[4096,4096],[-4096,4096]], base_image='island.png')))
            reg = MapRegistration(root)
            with patch.object(reg.ocr, 'try_ocr_with_status', return_value=([], 'unavailable')):
                for left, top, width, height in [(430,520,960,540), (670,610,640,360)]:
                    frame = cv2.resize(base[top:top+height,left:left+width],(1920,1080))
                    mid, (a,b,c,d,e,f) = reg.locate(frame)
                    self.assertEqual(mid, 'island')
                    # World (0,0) is reference pixel (960,960).
                    self.assertAlmostEqual(c, (960-left)/width, delta=.004)
                    self.assertAlmostEqual(f, (960-top)/height, delta=.004)
                    self.assertGreater(a,0)
                    self.assertLess(e,0)
                self.assertIsNone(reg.locate(np.zeros((1080,1920,3),dtype=np.uint8)))
