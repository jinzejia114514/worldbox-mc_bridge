"""Run the pinned NeoForge server processors with a verified local library cache."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
from download import Downloader
import zipfile

VERSION = "21.1.265"
INSTALLER = "a547ccc30a80a675d1c61d04b55d10c45c39a86971e09731482c50a24399d1a2"
MAPS = "03f8985492bda0afc0898465341eb0acef35f570"
BASE = "https://maven.neoforged.net/releases/"
BMCL = "https://bmclapi2.bangbang93.com/"
root = Path(__file__).resolve().parents[1]
rt = root / "runtime"
home = rt / "neo"
libs = home / "libraries"
installer = rt / "neo-installer.jar"
parser = argparse.ArgumentParser()
parser.add_argument("--jdk", required=True, type=Path)
parser.add_argument("--cache", type=Path)
parser.add_argument("--mirror", action="store_true")
args = parser.parse_args()
java = args.jdk / "bin/java.exe"


fetch = Downloader(args.mirror).fetch


def artifact(coord):
    name, _, ext = coord.partition("@")
    group, module, version, *extra = name.split(":")
    return libs / group.replace(".", "/") / module / version / (
        "-".join([module, version, *extra]) + "." + (ext or "jar"))


rel = f"net/neoforged/neoforge/{VERSION}/neoforge-{VERSION}-installer.jar"
fetch(installer, INSTALLER, BASE + rel, BMCL + "maven/" + rel)
for name, digest in (("server.jar", "59353fb40c36d304f2035d51e7d6e6baa98dc05c"), ("server.txt", MAPS)):
    path = f"v1/objects/{digest}/{name}"
    fetch(rt / name, digest, "https://piston-data.mojang.com/" + path, BMCL + path)
home.mkdir(exist_ok=True)
with zipfile.ZipFile(installer) as archive:
    profile = json.loads(archive.read("install_profile.json"))
    for spec in (profile, json.loads(archive.read("version.json"))):
        for entry in spec["libraries"]:
            info = entry["downloads"]["artifact"]
            path = info["path"]
            fetch(libs / path, info["sha1"], info["url"], BMCL + "maven/" + path,
                  args.cache / path if args.cache else None,
                  extra="https://maven.aliyun.com/repository/central/" + path)
    (home / "server.lzma").write_bytes(archive.read("data/server.lzma"))
    (home / "win_args.txt").write_bytes(archive.read("data/win_args.txt"))

data = {k: v["server"] for k, v in profile["data"].items()}
data.update(ROOT=home, INSTALLER=installer, MINECRAFT_JAR=rt / "server.jar",
            BINPATCH=home / "server.lzma", SIDE="server")


def resolve(s):
    s = re.sub(r"\{(\w+)\}", lambda m: str(data[m[1]]), s)
    return str(artifact(s[1:-1])) if s.startswith("[") else s


print("WBMC:4", flush=True)
with (home / "processors.log").open("w") as log:
    for proc in profile["processors"]:
        if "server" not in proc.get("sides", ["server"]):
            continue
        argv = [resolve(a) for a in proc["args"]]
        if "EXTRACT_FILES" in argv:
            continue
        if "DOWNLOAD_MOJMAPS" in argv:
            maps = Path(resolve("{MOJMAPS}"))
            maps.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(rt / "server.txt", maps)
            continue
        with zipfile.ZipFile(artifact(proc["jar"])) as tool:
            main = re.search(r"Main-Class: (\S+)", tool.read("META-INF/MANIFEST.MF").decode().replace("\r\n ", ""))[1]
        cp = os.pathsep.join(str(artifact(x)) for x in [proc["jar"], *proc["classpath"]])
        print(main, argv[:2], flush=True)
        subprocess.run([java, "-cp", cp, main, *argv], cwd=home, stdout=log,
                       stderr=subprocess.STDOUT, check=True)

shutil.copyfile(resolve("{PATCHED}"), home / "server-base.jar")
