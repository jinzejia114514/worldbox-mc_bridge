"""Build the local Mojmap adapter against the exact NeoForge server class path."""
import argparse
import os
import shutil
from pathlib import Path
import subprocess
import tempfile
import zipfile

root = Path(__file__).resolve().parents[1]
runtime = root / "runtime"
neo = runtime / "neo"
parser = argparse.ArgumentParser()
parser.add_argument("jdk", type=Path)
parser.add_argument("--export", type=Path, help="Export only freshly compiled project code for packaging")
args = parser.parse_args()
java = args.jdk / "bin/java.exe"
javac = java.with_name("javac.exe")
lines = (neo / "win_args.txt").read_text().splitlines()
entry = lines.index("cpw.mods.bootstraplauncher.BootstrapLauncher")
options = []
for line in lines[:entry]:
    line = line.replace("-p ", "--module-path ").replace(" ", "=", 1)
    options.append(line.replace("libraries/", "{neo}/libraries/")
                   .replace("-DlibraryDirectory=libraries", "-DlibraryDirectory={neo}/libraries"))
paths = [neo / f for line in lines if line.startswith(("-p ", "-DlegacyClassPath="))
         for f in line.replace("-p ", "-p=").split("=", 1)[1].split(";")]
launch = [arg for line in lines[entry + 1:] for arg in line.split()]
version = launch[launch.index("--fml.neoForgeVersion") + 1]
server = neo / f"libraries/net/neoforged/neoforge/{version}/neoforge-{version}-server.jar"
universal = server.with_name(server.name.replace("-server.jar", "-universal.jar"))
mapped = neo / "libraries/net/minecraft/server/1.21.1-20240808.144430/server-1.21.1-20240808.144430-srg.jar"
for path in [*paths, server, mapped, universal]:
    if not path.is_file():
        raise FileNotFoundError(path)


def compile_to(folder, sources, classpath=()):
    cp = os.pathsep.join(str(p.relative_to(root)) for p in classpath)
    subprocess.run([javac, "-proc:none", "-implicit:none", "-encoding", "UTF-8", "-d", folder,
                    "-classpath", cp or ".", *sources], check=True)


def add_classes(archive, folder):
    for path in folder.rglob("*.class"):
        archive.write(path, path.relative_to(folder).as_posix())


base = neo / "server-base.jar"
with tempfile.TemporaryDirectory(dir=runtime) as tmp:
    work = Path(tmp)
    asm = [p for p in paths if p.match("org/ow2/asm/asm/*/*.jar")]
    # Keep patched Minecraft classes outside the export tree, even during compilation.
    source = args.export is not None or (root / "Prepare.java").is_file()
    bridge = work / "prebuilt" if source else root / "prebuilt"
    if source:
        compile_to(bridge / "patch", ["Prepare.java", "Hooks.java"], asm)
    else:
        print("Using bundled WBMC bridge and wbmc.jar", flush=True)
        for name in ("patch/Prepare.class", "host/Host.class", "wbmc.jar",
                     "bridge/net/minecraft/server/network/Session.class"):
            if not (bridge / name).is_file():
                raise FileNotFoundError(bridge / name)
    game = work / "game"
    subprocess.run([java, "-cp", os.pathsep.join(map(str, [bridge / "patch", *asm])), "Prepare",
                    base, mapped, game], check=True)
    if source:
        cp = [game, base, mapped, universal, *paths]
        compile_to(bridge / "bridge", ["Session.java", "Terrain.java", "Realms.java", "Stronghold.java",
                   "Mirrors.java", "Diplomacy.java", "BridgeHost.java", "WbmcPayload.java", "WbmcChannels.java", "ChannelCheck.java"], cp)
        compile_to(work / "mod", ["neo/BridgeMod.java"], [bridge / "bridge", *cp])
        with zipfile.ZipFile(bridge / "wbmc.jar", "w", zipfile.ZIP_DEFLATED) as out:
            out.write("neo/neoforge.mods.toml", "META-INF/neoforge.mods.toml")
            add_classes(out, work / "mod")
        compile_to(bridge / "host", ["Host.java", "Verify.java"])
        if args.export:
            shutil.copytree(bridge, args.export)
            raise SystemExit(0)

    # Production FML reloads its log4j2.xml. Redirect logs without editing the Maven cache.
    loader_path, = [p for p in paths if p.match("net/neoforged/fancymodloader/loader/*/*.jar")]
    loader = loader_path.relative_to(neo / "libraries").as_posix()
    embedded = neo / "embedded" / loader
    embedded.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(loader_path) as src, zipfile.ZipFile(embedded, "w") as out:
        for item in src.infolist():
            if item.filename != "log4j2.xml":
                out.writestr(item, src.read(item))
        out.write(root / "log4j2.xml", "log4j2.xml")
    options = [line.replace("libraries/" + loader, "embedded/" + loader) for line in options]
    (neo / "launch.txt").write_text("\n".join(launch))
    (runtime / "neoforge.args").write_text("\n".join(options))
    shutil.copytree(bridge / "bridge", game, dirs_exist_ok=True)
    with zipfile.ZipFile(work / "adapter.jar", "w", zipfile.ZIP_DEFLATED) as out:
        with zipfile.ZipFile(base) as src:
            for item in src.infolist():
                if not (game / item.filename).is_file():
                    out.writestr(item, src.read(item))
        add_classes(out, game)
    (work / "adapter.jar").replace(server)
    shutil.copytree(bridge / "host", runtime / "host", dirs_exist_ok=True)
    shutil.copyfile(bridge / "wbmc.jar", work / "wbmc.jar")
    mods = root / "run/mods"
    mods.mkdir(parents=True, exist_ok=True)
    # Never load user mods, agree to the EULA or open a port during a build.
    with tempfile.TemporaryDirectory(dir=root, prefix=".verify-") as folder:
        check = Path(folder)
        (check / "mods").mkdir()
        shutil.copyfile(work / "wbmc.jar", check / "mods/wbmc.jar")
        flags = [opt.replace("{neo}", neo.as_posix()) for opt in options]
        subprocess.run([java, "-Xverify:all", "-Xmx2G", "-XX:ActiveProcessorCount=4",
                        "-Djava.awt.headless=true", "-Dlog4j2.configurationFile=" + (root / "log4j2.xml").as_uri(),
                        *flags, "-cp", runtime / "host", "Verify"], cwd=check, check=True)
    (work / "wbmc.jar").replace(mods / "wbmc.jar")
