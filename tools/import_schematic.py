"""把 Sponge schematic v3 的 .nbt 转成原版 structure nbt。

    python tools/import_schematic.py SRC.nbt DST.nbt

Sponge v3 的根是 DataVersion / size / palette(列表) / blocks(列表)，方块引用调色板下标；
原版 structure 的 palette 是按方块状态去重后的名字列表，属性放进 compound。
这里按 (Name, 属性) 去重，去掉空气（原版结构里缺省就是空气），保留完整属性。
"""
import gzip
import io
import os
import sys

import nbtlib
from nbtlib.tag import Compound, Int, IntArray, List, String

AIR = {"minecraft:air", "minecraft:cave_air", "minecraft:void_air", "minecraft:structure_void"}


def load(path):
    raw = open(path, "rb").read()
    if raw[:2] == b"\x1f\x8b":
        raw = gzip.decompress(raw)
    return nbtlib.File.parse(io.BytesIO(raw))


def key_of(name, props):
    return name, tuple(sorted((str(k), str(v)) for k, v in props.items()))


def convert(src):
    f = load(src)
    size = [int(v) for v in f["size"]]
    palette = []
    index = {}
    entries = []
    raw_palette = f["palette"]
    for block in f["blocks"]:
        pi = int(block["state"])
        p = raw_palette[pi]
        name = str(p["Name"])
        if name in AIR:
            continue
        props = {}
        if "Properties" in p:
            for k, v in p["Properties"].items():
                props[str(k)] = str(v)
        name = name[len("minecraft:"):] if name.startswith("minecraft:") else name
        k = key_of(name, props)
        if k not in index:
            index[k] = len(palette)
            entry = {"Name": String(name)}
            if props:
                entry["Properties"] = Compound({String(pk): String(pv) for pk, pv in sorted(props.items())})
            palette.append(Compound(entry))
        pos = [int(v) for v in block["pos"]]
        entries.append(Compound({
            "pos": List[Int]([Int(pos[0]), Int(pos[1]), Int(pos[2])]),
            "state": Int(index[k]),
        }))
    root = Compound({
        "DataVersion": Int(int(f.get("DataVersion", 3955))),
        "size": List[Int]([Int(size[0]), Int(size[1]), Int(size[2])]),
        "palette": List[Compound](palette),
        "blocks": List[Compound](entries),
        "entities": List[Compound]([]),
    })
    return nbtlib.File(root), size, len(entries)


def main(argv):
    if len(argv) != 3:
        raise SystemExit("usage: import_schematic.py SRC.nbt DST.nbt")
    src, dst = argv[1], argv[2]
    out, size, count = convert(src)
    out.save(dst, gzipped=True)
    print("%s -> %s  size=%dx%dx%d blocks=%d" % (src, dst, size[0], size[1], size[2], count))


if __name__ == "__main__":
    main(sys.argv)
