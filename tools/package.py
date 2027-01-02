"""Package a local DLL build and freshly compiled WBMC classes. Never archive a game install."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]
DLL = "KANAZAWA_WORLDBOX_MCBRIDGE"
SERVER_FILES = ("prepare.ps1", "setup.ps1", "embedded.properties", "log4j2.xml", "README.md",
                "neo/download.py", "neo/install.py", "neo/build.py")
CLASSES = {
    "patch": {"Prepare", "Hooks"},
    "host": {"Host", "Verify"},
    "bridge/net/minecraft/server/network": {
        "Session", "Terrain", "Realms", "Stronghold", "Mirrors", "Diplomacy", "BridgeHost",
        "WbmcPayload", "WbmcChannels", "ChannelCheck"
    }
}


def check_bridge(folder):
    # A patched vanilla class must never be distributed, even if the compiler layout changes.
    with zipfile.ZipFile(folder / "wbmc.jar") as mod:
        if sorted(mod.namelist()) != ["META-INF/neoforge.mods.toml", "wbmc/BridgeMod.class"]:
            raise ValueError("Unexpected wbmc.jar contents")
    expected = {f"{path}/{name}.class" for path, names in CLASSES.items() for name in names}
    for path in folder.rglob("*"):
        if not path.is_file() or path == folder / "wbmc.jar":
            continue
        rel = path.relative_to(folder)
        names = CLASSES.get(rel.parent.as_posix(), set())
        if path.suffix != ".class" or path.stem.split("$")[0] not in names:
            raise ValueError(f"Unexpected prebuilt file: {rel}")
        expected.discard(rel.as_posix())
    if expected:
        raise ValueError(f"Missing WBMC classes: {sorted(expected)}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--jdk", type=Path, default=os.environ.get("JAVA_HOME") or r"C:\Program Files\Java\jdk-21")
    parser.add_argument("--dll-dir", type=Path, default=ROOT.parent / "_projects/tools/wbmc-dist/bin/Release")
    parser.add_argument("--preview", action="store_true", help="Use a separate filename for local tests")
    parser.add_argument("--workshop", action="store_true",
                        help="Flat Steam payload with the matching NeoForge client in Minecraft/")
    args = parser.parse_args()
    meta = json.loads((ROOT / "mod.json").read_text(encoding="utf-8"))
    meta["modType"] = 1
    suffix = ("-workshop" if args.workshop else "") + ("-preview" if args.preview else "")
    prefix = "" if args.workshop else "WorldBoxMcBridge/"
    output = ROOT / "dist" / f"KANAZAWA_WorldBoxMcBridge_{meta['version']}{suffix}.zip"
    output.parent.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=output.parent) as temp:
        prebuilt = Path(temp) / "prebuilt"
        subprocess.run([sys.executable, "-B", "neo/build.py", args.jdk.resolve(), "--export", prebuilt],
                       cwd=ROOT / "Server", check=True)
        check_bridge(prebuilt)
        files = {name: ROOT / name for name in ("LICENSE", "icon.png", "Resources/registry_blob.bin",
                 "Resources/bedrock/item_registry_844.bin", "Resources/bedrock/terrain_map_844.bin",
                 "Resources/bedrock/Dragonfly-LICENSE.txt", "Resources/bedrock/Geyser-Mappings-LICENSE.txt")}
        structures = sorted((ROOT / "Resources/structures").glob("*.nbt"))
        if not structures:
            raise ValueError("Missing structure resources")
        files.update((p.relative_to(ROOT).as_posix(), p) for p in structures)
        for ext in (".dll", ".pdb"):
            files[DLL + ext] = args.dll_dir / (DLL + ext)
        for name in SERVER_FILES:
            files["Server/" + name] = ROOT / "Server" / name
        for path in prebuilt.rglob("*"):
            if path.is_file():
                files["Server/prebuilt/" + path.relative_to(prebuilt).as_posix()] = path
        files["CHANGELOG.md"] = ROOT / "CHANGELOG.md"
        if args.workshop:
            client = ROOT / "bin" / f"wbmc-view-neoforge-{meta['version']}.jar"
            with zipfile.ZipFile(client) as jar:
                manifest = jar.read("META-INF/MANIFEST.MF").decode().splitlines()
                if f"Implementation-Version: {meta['version']}" not in manifest or jar.testzip():
                    raise ValueError("Invalid or outdated LiveView jar")
                jar.getinfo("META-INF/neoforge.mods.toml")
                jar.getinfo("local/wbmc/JadeCompat.class")
            files["Minecraft/" + client.name] = client
            files["WORKSHOP.md"] = ROOT / "WORKSHOP.md"
        archive = Path(temp) / output.name
        with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as out:
            out.writestr(prefix + "mod.json", json.dumps(meta, ensure_ascii=False, indent=2))
            for name, path in files.items():
                out.write(path, prefix + name)
        with zipfile.ZipFile(archive) as check:
            if check.testzip():
                raise ValueError("Archive failed CRC check")
        archive.replace(output)
        print(f"{output} ({len(structures)} structures, bundled wbmc.jar)")


if __name__ == "__main__":
    main()
