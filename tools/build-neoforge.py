"""Compile the client against an installed, mapped Minecraft 1.21.1 NeoForge profile."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile
import zipfile

root = Path(__file__).resolve().parents[1]
src = root / "NeoForge"
out = root / "bin"
version = json.loads((root / "mod.json").read_text(encoding="utf-8-sig"))["version"]
parser = argparse.ArgumentParser()
parser.add_argument("profile", type=Path, help="Path to a 1.21.1 NeoForge version JSON")
parser.add_argument("--libraries", type=Path)
parser.add_argument("--jade", type=Path, help="Optional Jade 15 NeoForge jar for tooltip integration")
parser.add_argument("--jdk", type=Path, default=os.environ.get("JAVA_HOME"))
args = parser.parse_args()
lib = args.libraries or args.profile.resolve().parents[2] / "libraries"
profile = json.loads(args.profile.read_text(encoding="utf-8-sig"))
cp = []
for item in profile["libraries"]:
    group, name, ver, *extra = item["name"].split(":")
    if any("natives-" in value for value in extra):
        continue
    jar = lib / group.replace(".", "/") / name / ver / ("-".join([name, ver, *extra]) + ".jar")
    if jar.is_file():
        cp.append(jar)
game = profile["arguments"]["game"]
neo = lib / "net/neoforged/neoforge" / game[game.index("--fml.neoForgeVersion") + 1]
cp[:0] = [neo / ("neoforge-" + neo.name + "-universal.jar"), neo / ("neoforge-" + neo.name + "-client.jar"),
          lib / "net/minecraft/client/1.21.1-20240808.144430/client-1.21.1-20240808.144430-srg.jar"]
for path in cp[:2]:
    if not path.is_file():
        raise FileNotFoundError(path)
out.mkdir(exist_ok=True)
target = out / f"wbmc-view-neoforge-{version}.jar"
with tempfile.TemporaryDirectory(dir=out) as folder:
    work = Path(folder)
    classes = work / "classes"
    sources = [str(p) for p in src.rglob("*.java")]
    jade = args.jade or next(args.profile.parent.glob("mods/*Jade-1.21.1-NeoForge-15*.jar"), None)
    if jade:
        import shutil
        api = work / "jade.jar"
        shutil.copyfile(jade, api)  # javac on Windows can lose emoji in classpath entries
        cp.append(api)
        print("Building with Jade support")
    else:
        sources = [s for s in sources if Path(s).name != "JadeCompat.java"]
        print("Jade not found, building with the built-in tooltip only")
    flags = work / "compile.args"
    flags.write_text('-classpath "' + os.pathsep.join(p.as_posix() for p in cp) + '"', encoding="utf-8")
    javac = str(args.jdk / "bin/javac") if args.jdk else "javac"
    subprocess.run([javac, "-J-Dfile.encoding=UTF-8", "--release", "21", "-encoding", "UTF-8",
                    "-proc:none", "-d", classes, "@" + str(flags), *sources], check=True)
    with zipfile.ZipFile(work / target.name, "w", zipfile.ZIP_DEFLATED) as jar:
        jar.writestr("META-INF/MANIFEST.MF", "Manifest-Version: 1.0\r\nImplementation-Version: " + version + "\r\n\r\n")
        for base in [classes, src]:
            for p in base.rglob("*"):
                if p.is_file() and p.suffix != ".java":
                    jar.write(p, p.relative_to(base).as_posix())
    (work / target.name).replace(target)
print(target)
