"""原版结构：从客户端 jar 里抽 NBT，读成方块字典。

NBT 读写用现成的 ``nbtlib``，不自己造。
"""
import gzip
import io
import json
import os
import zipfile

import nbtlib

JAR = os.environ.get("MC_JAR", r"D:\.minecraft\versions\1.21.1\1.21.1.jar")
HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.abspath(os.path.join(HERE, "..", "vanilla"))

SKIP_BLOCKS = ("structure_void", "jigsaw", "air", "cave_air", "void_air")

PREFIX = "minecraft:"


def norm_name(name):
    """jar 里 palette 的 Name 带命名空间（minecraft:air），全流程统一成不带前缀。"""
    if name.startswith(PREFIX):
        return name[len(PREFIX):]
    return name


class Struct(object):
    """方块字典 + 尺寸；坐标系和原版 structure 文件一致（y=0 是最底层）"""

    def __init__(self, name, w, h, d):
        self.name = name
        self.w = w
        self.h = h
        self.d = d
        self.cells = {}
        self.marks = {}
        self.cls = "prop"

    def copy(self, name=None):
        s = Struct(name or self.name, self.w, self.h, self.d)
        s.cells = dict(self.cells)
        s.cls = self.cls
        return s

    def bounds(self):
        if not self.cells:
            return (0, 0, 0)
        return (max(x for (x, _y, _z) in self.cells) + 1,
                max(y for (_x, y, _z) in self.cells) + 1,
                max(z for (_x, _y, z) in self.cells) + 1)

    def palette(self):
        return {(name, tuple(sorted(props.items()))) for (name, props) in self.cells.values()}

    def save(self, path, data_version=3955):
        pal = sorted(self.palette())            # [(name, ((k, v), ...)), ...]
        index = {}
        palette = []
        for (name, props) in pal:
            index[(name, props)] = len(palette)
            entry = {"Name": nbtlib.String(name)}
            if props:
                entry["Properties"] = nbtlib.Compound(
                    {k: nbtlib.String(v) for k, v in props})
            palette.append(nbtlib.Compound(entry))

        w, h, d = self.bounds()
        # 文件头的 size 用**声明尺寸**：废墟把屋檐那一层删掉后最外一列可能空，
        # 只按 bounds() 写会缩水一格，贴进游戏时中心会挪半格，墙就对不上了。
        w = max(w, self.w)
        h = max(h, self.h)
        d = max(d, self.d)
        blocks = []
        for pos in sorted(self.cells):
            name, props_dict = self.cells[pos]
            key = (name, tuple(sorted(props_dict.items())))
            blocks.append(nbtlib.Compound({
                "pos": nbtlib.List[nbtlib.Int]([nbtlib.Int(pos[0]), nbtlib.Int(pos[1]), nbtlib.Int(pos[2])]),
                "state": nbtlib.Int(index[key]),
            }))

        root = nbtlib.Compound({
            "DataVersion": nbtlib.Int(data_version),
            "size": nbtlib.List[nbtlib.Int]([nbtlib.Int(w), nbtlib.Int(h), nbtlib.Int(d)]),
            "palette": nbtlib.List[nbtlib.Compound](palette),
            "blocks": nbtlib.List[nbtlib.Compound](blocks),
            "entities": nbtlib.List[nbtlib.Compound]([]),
        })
        os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
        nbtlib.File(root).save(path, gzipped=True)
        # gzip 头里有 mtime：nbtlib 用当前时间，同样的内容每次跑出来字节都不同、
        # 提交进 git 会天天是全量 diff。重压一遍，把 mtime 钉成 0。
        with gzip.open(path, "rb") as f:
            payload = f.read()
        with open(path, "wb") as out:
            with gzip.GzipFile(fileobj=out, mode="wb", mtime=0) as gz:
                gz.write(payload)
        return path

    def __repr__(self):
        return "<Struct %s %dx%dx%d %d blocks>" % (self.name, self.w, self.h, self.d, len(self.cells))


def _read_jar_entry(zf, name):
    raw = zf.read(name)
    if raw[:2] == b"\x1f\x8b":
        raw = gzip.decompress(raw)
    return nbtlib.File.parse(io.BytesIO(raw))


def from_file(nbt_file, name):
    size = [int(v) for v in nbt_file["size"]]
    st = Struct(name, size[0], size[1], size[2])
    palette = nbt_file["palette"]
    pal = []
    for entry in palette:
        n = norm_name(str(entry["Name"]))
        props = {}
        if "Properties" in entry:
            props = {str(k): str(v) for k, v in entry["Properties"].items()}
        pal.append((n, props))
    for b in nbt_file["blocks"]:
        pos = tuple(int(v) for v in b["pos"])
        name_, props = pal[int(b["state"])]
        if name_ in SKIP_BLOCKS:
            continue
        st.cells[pos] = (name_, props)
    return st


def extract(names, out_dir=OUT):
    """从 jar 里把指定结构抽到 out_dir，返回 {名字: 本地路径}"""
    os.makedirs(out_dir, exist_ok=True)
    got = {}
    with zipfile.ZipFile(JAR) as zf:
        entries = set(zf.namelist())
        for want in names:
            entry = "data/minecraft/structure/%s.nbt" % want
            if entry not in entries:
                raise KeyError("jar has no %s" % entry)
            dst = os.path.join(out_dir, want.replace("/", "__") + ".nbt")
            with open(dst, "wb") as f:
                f.write(zf.read(entry))
            got[want] = dst
    return got


def read_file(path, name=None):
    """读一个本地 .nbt（我们自己的产物），不走 jar"""
    with open(path, "rb") as f:
        raw = f.read()
    if raw[:2] == b"\x1f\x8b":
        raw = gzip.decompress(raw)
    return from_file(nbtlib.File.parse(io.BytesIO(raw)), name or os.path.basename(path)[:-4])


def load(want, out_dir=OUT, refresh=False):
    local = os.path.join(out_dir, want.replace("/", "__") + ".nbt")
    if refresh or not os.path.exists(local):
        extract([want], out_dir)
    with open(local, "rb") as f:
        raw = f.read()
    if raw[:2] == b"\x1f\x8b":
        raw = gzip.decompress(raw)
    return from_file(nbtlib.File.parse(io.BytesIO(raw)), want)


def listing(prefix):
    with zipfile.ZipFile(JAR) as zf:
        return sorted(n[len("data/minecraft/structure/"):-4]
                      for n in zf.namelist()
                      if n.startswith("data/minecraft/structure/" + prefix) and n.endswith(".nbt"))


def main():
    import sys
    prefix = sys.argv[1] if len(sys.argv) > 1 else "village/plains/houses"
    for name in listing(prefix):
        st = load(name)
        print("%-52s %2dx%2dx%-2d %5d blocks" % (name, st.w, st.h, st.d, len(st.cells)))


if __name__ == "__main__":
    main()
