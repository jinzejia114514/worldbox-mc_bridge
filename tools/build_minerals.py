"""生成 WorldBox 矿物建筑（mineral_*）对应的 4×4 方块小矿堆结构。

    python tools/build_minerals.py

每个建筑在 WorldBox 里是一格（1×1 fundament），贴图是洒在地上的小矿块；
这里按同样的占地造 4×4 方块、最高 2 层的稀疏矿堆。方块状态全部用 1.21.1 的默认态。
"""
import os

import gzip
import io

import nbtlib
from nbtlib.tag import Compound, Int, List, String

HERE = os.path.dirname(os.path.abspath(__file__))
OUT = os.path.abspath(os.path.join(HERE, "..", "Resources", "structures"))

# 4×4 高度图（y=0 最低）；0 表示空。外圈稀、中心堆高，像洒落的矿块。
PATTERN = [
    0, 1, 1, 0,
    1, 2, 2, 1,
    1, 2, 2, 1,
    0, 1, 1, 0,
]

MINERALS = {
    "mineral_stone": ["stone", "cobblestone", "gravel"],
    "mineral_metals": ["iron_ore", "stone", "cobblestone"],
    "mineral_gold": ["gold_ore", "raw_gold_block", "stone"],
    "mineral_silver": ["quartz_block", "calcite", "diorite"],
    "mineral_mythril": ["deepslate_lapis_ore", "lapis_block", "deepslate"],
    "mineral_adamantine": ["deepslate_redstone_ore", "redstone_block", "deepslate"],
    "mineral_gems": ["emerald_ore", "diamond_ore", "amethyst_block"],
    "mineral_bones": ["bone_block", "calcite", "quartz_block"],
}


PROPS = {
    "bone_block": {"axis": "y"},
    "deepslate_redstone_ore": {"lit": "false"},
}


def make(blocks):
    palette = []
    for name in blocks:
        entry = {"Name": String(name)}
        if name in PROPS:
            entry["Properties"] = Compound({String(k): String(v) for k, v in PROPS[name].items()})
        palette.append(Compound(entry))
    out = []
    for z in range(4):
        for x in range(4):
            h = PATTERN[z * 4 + x]
            for y in range(h):
                # 顶层优先用矿种主方块，底层用伴生石头，混合出杂矿的样子
                which = 0 if (y == h - 1 or (x + z) % 3 == 0) else (1 + (x * 3 + z * 5 + y) % (len(blocks) - 1))
                out.append(Compound({
                    "pos": List[Int]([Int(x), Int(y), Int(z)]),
                    "state": Int(which),
                }))
    root = Compound({
        "DataVersion": Int(3955),
        "size": List[Int]([Int(4), Int(2), Int(4)]),
        "palette": List[Compound](palette),
        "blocks": List[Compound](out),
        "entities": List[Compound]([]),
    })
    return nbtlib.File(root), len(out)


def main():
    os.makedirs(OUT, exist_ok=True)
    for asset, blocks in sorted(MINERALS.items()):
        f, count = make(blocks)
        path = os.path.join(OUT, "prop_%s_norm.nbt" % asset)
        f.save(path, gzipped=True)
        print(asset, "->", os.path.basename(path), count, "blocks")


if __name__ == "__main__":
    main()
