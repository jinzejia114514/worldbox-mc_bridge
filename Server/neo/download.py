"""Verified HTTPS downloads shared by the NeoForge installer and Minecraft inputs."""
import hashlib
from http.client import HTTPException
from pathlib import Path
import shutil
import tempfile
from urllib.parse import urlsplit
from urllib.request import urlopen


class Downloader:
    def __init__(self, mirror_first=False):
        self.mirror_first = mirror_first
        self.unavailable = set()

    def fetch(self, dest, digest, official, mirror, local=None, extra=None):
        def valid(path):
            if not path or not path.is_file():
                return False
            h = hashlib.new("sha1" if len(digest) == 40 else "sha256")
            with path.open("rb") as stream:
                for chunk in iter(lambda: stream.read(1024 * 1024), b""):
                    h.update(chunk)
            return h.hexdigest() == digest

        if valid(dest):
            return
        dest.parent.mkdir(exist_ok=True, parents=True)
        urls = [mirror, official] if self.mirror_first else [official, mirror]
        if extra:
            urls.append(extra)
        # Deprioritize unreachable hosts for this build, retaining them as a last resort.
        urls.sort(key=lambda url: urlsplit(url).netloc in self.unavailable)
        with tempfile.TemporaryDirectory(dir=dest.parent) as folder:
            part = Path(folder) / "download.part"
            if valid(local):
                shutil.copyfile(local, part)
                if valid(part):
                    part.replace(dest)
                    return
            for url in urls:
                host = urlsplit(url).netloc
                if not url.startswith("https://"):
                    continue
                print("Downloading", url, flush=True)
                try:
                    with urlopen(url, timeout=15) as response, part.open("wb") as stream:
                        if not response.geturl().startswith("https://"):
                            raise ValueError("Insecure redirect")
                        shutil.copyfileobj(response, stream)
                except (OSError, HTTPException, ValueError) as err:
                    if getattr(err, "code", None) not in (403, 404):
                        self.unavailable.add(host)
                    print("Download failed:", err, flush=True)
                    continue
                if valid(part):
                    part.replace(dest)
                    self.unavailable.discard(host)
                    return
                print("Digest mismatch:", url, flush=True)
        raise RuntimeError(f"No verified download for {dest} (expected {digest}). "
                           "Retry prepare.ps1 or specify -LibraryCache for Maven dependencies.")
