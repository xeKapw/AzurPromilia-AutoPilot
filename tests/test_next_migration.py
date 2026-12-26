import hashlib
import io
import tempfile
import threading
import unittest
from pathlib import Path
from unittest.mock import patch

from skibo import next_migration as m


def release(tag='v1.0.0', **extra):
    return dict(tag_name=tag, assets=[dict(name='APAP-NEXT-1.0.0-win-x64-Setup.exe',
                state='uploaded', size=123, digest='sha256:' + 'a'*64)], **extra)


class Response(io.BytesIO):
    status = 200
    headers = {}

    def geturl(self):
        return 'https://github.com/'


class Migration(unittest.TestCase):
    def test_channels(self):
        for r in [release('v0.3.3-93'), release('alpha-v1.0.0'), release(draft=True),
                  release(prerelease=True), release('v1.0.1'), release('v1.0.0/extra')]:
            self.assertEqual(m.select_setup([r]), m.BASE)
        choices = [release('beta-v1.0.0', prerelease=True), release('rc-v1.0.0'), release()]
        self.assertEqual(m.select_setup(choices[:1]).tag, 'beta-v1.0.0')
        self.assertEqual(m.select_setup(choices[:2]).tag, 'rc-v1.0.0')
        self.assertEqual(m.select_setup(reversed(choices)).tag, 'v1.0.0')

    def test_missing_digest(self):
        r = release()
        r['assets'][0]['digest'] = None
        self.assertEqual(m.select_setup([r]), m.BASE)

    @patch.object(m, 'request', side_effect=TimeoutError())
    def test_index_timeout(self, http):
        self.assertEqual(m.latest(), m.BASE)

    def download(self, responses, cancel=False):
        with tempfile.TemporaryDirectory() as directory, patch.object(m, 'request', side_effect=responses) as get:
            root = Path(directory)
            setup = m.BASE._replace(size=3, sha=hashlib.sha256(b'abc').hexdigest())
            event = threading.Event()
            if cancel:
                event.set()
            path = m.fetch(setup, root, lambda *_: None, event)
            self.assertFalse(list(root.glob('*.part')))
            if path:
                self.assertEqual(path.read_bytes(), b'abc')
                path.write_bytes(b'bad')
                with self.assertRaises(ValueError):
                    m.launch(setup, path)
            return bool(path), [c.args[0] for c in get.call_args_list]

    def test_mirror_fallback(self):
        for bad in [TimeoutError(), Response(b'bad'), Response(b'a'), Response(b'abcd')]:
            self.assertEqual(self.download([bad, Response(b'abc')]),
                             (True, [m.BASE.url(m.CNB), m.BASE.url(m.GITHUB)]))

    def test_abort(self):
        self.assertEqual(self.download([], True), (False, []))
        self.assertFalse(self.download([Response(b'bad'), Response(b'bad')])[0])

    @patch.object(m, 'installed', return_value=True)
    def test_already_installed(self, installed):
        self.assertFalse(m.offer(None))


if __name__ == '__main__':
    unittest.main()
