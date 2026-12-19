from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import cv2
import numpy as np

from src.image import minimap_special_icon as icons


class EggTemplateTests(unittest.TestCase):
    def load(self, root):
        with patch.object(icons, '__file__', str(root / 'src/image/test.py')), \
                patch.dict(icons._EGG_TEMPLATES, clear=True):
            return icons._get_egg_template(1.)

    def test_rgba_template_in_both_asset_locations(self):
        image = np.zeros((32, 32, 4), np.uint8)
        image[1:17, 2:28] = (9, 80, 33, 170)
        with TemporaryDirectory() as folder:
            for name in ('中文 路径', 'ascii'):
                for index, location in enumerate(('map', 'icons/kibo_egg')):
                    with self.subTest(name=name, location=location):
                        root = Path(folder) / name / str(index)
                        path = root / 'assets' / location / 'egg_icon_rgba.png'
                        path.parent.mkdir(parents=True)
                        path.write_bytes(cv2.imencode('.png', image)[1].tobytes())
                        result = self.load(root)
                        self.assertIsNotNone(result)
                        bgr, alpha = result
                        np.testing.assert_array_equal(bgr, image[:, :, :3])
                        np.testing.assert_array_equal(alpha, image[:, :, 3])

    def test_missing_corrupt_and_opaque_rgb_are_rejected(self):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            path = root / 'assets/map/egg_icon_rgba.png'
            self.assertIsNone(self.load(root))
            path.parent.mkdir(parents=True)
            path.write_bytes(b'invalid')
            self.assertIsNone(self.load(root))
            path.write_bytes(cv2.imencode('.png', np.zeros((8, 8, 3), np.uint8))[1].tobytes())
            self.assertIsNone(self.load(root))
