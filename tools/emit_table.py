"""把 mod 里所有 .nbt 用到的方块状态生成 C# 查表。

    python tools/emit_table.py                  # 扫 Resources/structures
    python tools/emit_table.py --dir out        # 扫还没拷进 mod 的产物

方块状态数据来自 minecraft-data 1.21.1 的 blocks.json，路径用环境变量
WB_BLOCKS_JSON 指定，默认指向本机的 ../_projects/tools/chunkcheck 下的副本。

生成 `Code/Mc/Struct/StructBlockTable.cs`：
键 = 方块名（不带 minecraft: 前缀）或 `名字|属性=值,...`（属性按名字排序），
值 = MC 1.21.1 全局 state id（公式在 wbstruct/states.py，已用已知值验证）。
"""
import argparse
import glob
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from wbstruct import states, vanilla  # noqa: E402

HERE = os.path.dirname(os.path.abspath(__file__))
MOD = os.path.abspath(os.path.join(HERE, ".."))
DEFAULT_DIR = os.path.join(MOD, "Resources", "structures")
CS = os.path.join(MOD, "Code", "Mc", "Struct", "StructBlockTable.cs")

TEMPLATE = '''using System;

/// <summary>
/// 由 `tools/emit_table.py` 生成：把 mod 里所有 `.nbt` 用到的
/// 方块状态（名字 + 属性）映射到 MC 1.21.1 的全局 state id。**不要手改。**
///
/// 共 %(count)d 个状态，来自 %(files)d 个结构文件。重新生成：
///     python tools/emit_table.py
/// </summary>
internal static class StructBlockTable
{
    public static readonly string[] Keys =
    {
%(keys)s
    };

    public static readonly int[] Ids =
    {
%(ids)s
    };
}
'''


def key_of(name, props):
    if not props:
        return name
    parts = ",".join("%s=%s" % (k, props[k]) for k in sorted(props))
    return name + "|" + parts


def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument("--dir", default=DEFAULT_DIR)
    ap.add_argument("--out", default=CS)
    args = ap.parse_args(argv)

    files = sorted(glob.glob(os.path.join(args.dir, "*.nbt")))
    if not files:
        raise SystemExit("no .nbt in %s" % args.dir)

    blocks = states.blocks()
    seen = {}
    unknown = set()
    for path in files:
        st = vanilla.read_file(path)
        for (_name, props) in st.cells.values():
            key = key_of(_name, props)
            if key in seen:
                continue
            if not blocks.exists(_name):
                unknown.add(_name)
                seen[key] = 0
                continue
            try:
                seen[key] = blocks.state_id(_name, props)
            except KeyError as exc:
                unknown.add("%s (%s)" % (_name, exc))
                seen[key] = 0

    items = sorted(seen.items())
    keys = ",\n".join('        "%s"' % k.replace('"', '\\"') for k, _v in items)
    ids = ",\n".join("        %d" % v for _k, v in items)
    text = TEMPLATE % dict(count=len(items), files=len(files), keys=keys, ids=ids)

    os.makedirs(os.path.dirname(args.out), exist_ok=True)
    with open(args.out, "w", encoding="utf-8-sig", newline="\n") as f:
        f.write(text)
    print("%d states from %d structures -> %s" % (len(items), len(files), args.out))
    if unknown:
        print("UNKNOWN BLOCKS (%d):" % len(unknown))
        for u in sorted(unknown):
            print("  ", u)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
