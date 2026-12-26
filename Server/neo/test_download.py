"""Offline regression tests. Run python -B neo/test_download.py from Server."""
import hashlib
from http.client import IncompleteRead
from io import BytesIO
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from download import Downloader

MAIN = "https://official.invalid/a"
MIRROR = "https://mirror.invalid/a"
DIGEST = hashlib.sha256(b"valid").hexdigest()


def response(data):
    stream = BytesIO(data)
    stream.geturl = lambda: MIRROR
    return stream


class Downloads(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.dest = Path(folder.name) / "artifact"

    @patch("download.urlopen")
    def test_fallback(self, get):
        for failure in [TimeoutError(), IncompleteRead(b""), response(b"invalid")]:
            get.reset_mock()
            get.side_effect = [failure, response(b"valid")]
            Downloader().fetch(self.dest, DIGEST, MAIN, MIRROR)
            self.assertEqual([c.args[0] for c in get.call_args_list], [MAIN, MIRROR])
            self.assertEqual(self.dest.read_bytes(), b"valid")
            self.dest.unlink()

    @patch("download.urlopen")
    def test_preference_and_cache(self, get):
        get.side_effect = [TimeoutError(), response(b"valid")]
        download = Downloader(True)
        download.fetch(self.dest, DIGEST, MAIN, MIRROR)
        download.fetch(self.dest, DIGEST, MAIN, MIRROR)
        self.assertEqual([c.args[0] for c in get.call_args_list], [MIRROR, MAIN])

    @patch("download.urlopen")
    def test_invalid_files_never_installed(self, get):
        get.side_effect = [response(b"corrupt"), response(b"corrupt")]
        with self.assertRaises(RuntimeError):
            Downloader().fetch(self.dest, DIGEST, MAIN, MIRROR)
        self.assertEqual(list(self.dest.parent.iterdir()), [])


if __name__ == "__main__":
    unittest.main()
