"""方块名 / 状态校验 + 全局 state id 计算。

数据源：minecraft-data（本地 node_modules 里就有），1.21.1 的 blocks.json。
state id 公式（已用 6 个已知值反查验证）：

    id = minStateId + sum(idx_i * prod(n_j for j > i))

  * states 数组的顺序就是编码顺序，最后一个属性变化最快
  * bool 属性取值序是 [true, false]（true=0）
  * enum/int 属性按 values 列出的顺序

已知对得上的一组（本仓库早就验证过、游戏里跑通的）：
    oak_log   axis=y            -> 131
    oak_leaves 默认(7,false,false) -> 264
    oak_stairs 默认(north,bottom,straight,false) -> 2885
    wheat     age=0             -> 4278
    farmland  moisture=0        -> 4286
    dirt_path                   -> 12513
"""
import json
import os

HERE = os.path.dirname(os.path.abspath(__file__))
BLOCKS_JSON = os.environ.get(
    "WB_BLOCKS_JSON",
    os.path.abspath(os.path.join(
        HERE, "..", "..", "..", "_projects", "tools", "chunkcheck", "node_modules",
        "minecraft-data", "minecraft-data", "data", "pc", "1.21.1", "blocks.json")))

KNOWN = {
    ("oak_log", "axis=y"): 131,
    ("oak_leaves", "distance=7,persistent=false,waterlogged=false"): 264,
    ("oak_stairs", "facing=north,half=bottom,shape=straight,waterlogged=false"): 2885,
    ("wheat", "age=0"): 4278,
    ("farmland", "moisture=0"): 4286,
    ("dirt_path", ""): 12513,
    ("stone_bricks", ""): 6537,
    ("grass_block", "snowy=false"): 9,
    ("dirt", ""): 10,
    ("sand", ""): 112,
    ("stone", ""): 1,
}


class Blocks(object):
    def __init__(self, path=BLOCKS_JSON):
        with open(path, encoding="utf-8") as f:
            self.raw = json.load(f)
        self.by_name = {}
        for b in self.raw:
            self.by_name[b["name"]] = b

    def exists(self, name):
        return name in self.by_name

    def state_id(self, name, props=None):
        b = self.by_name.get(name)
        if b is None:
            raise KeyError("no such block: %s" % name)
        props = props or {}
        states = b.get("states") or []
        index = 0
        stride = 1
        for st in reversed(states):
            n = st["num_values"]
            val = props.get(st["name"])
            if val is None:
                raise KeyError("%s: missing property %s" % (name, st["name"]))
            if st["type"] == "bool":
                vals = ["true", "false"]
            else:
                vals = [str(v) for v in st["values"]]
            sv = str(val).lower() if st["type"] == "bool" else str(val)
            if sv not in vals:
                raise KeyError("%s: bad value %r for %s (%s)" % (name, val, st["name"], vals))
            index += vals.index(sv) * stride
            stride *= n
        return b["minStateId"] + index

    def default_props(self, name):
        """猜默认属性：bool→false，enum/int→第一个值（仅供渲染/占位）"""
        b = self.by_name[name]
        out = {}
        for st in b.get("states") or []:
            if st["type"] == "bool":
                out[st["name"]] = "false"
            else:
                out[st["name"]] = str(st["values"][0])
        return out

    def verify_known(self):
        bad = []
        for (name, propstr), want in KNOWN.items():
            props = {}
            if propstr:
                for part in propstr.split(","):
                    k, _, v = part.partition("=")
                    props[k] = v
            try:
                got = self.state_id(name, props)
            except KeyError as exc:
                bad.append((name, propstr, str(exc)))
                continue
            if got != want:
                bad.append((name, propstr, "got %d want %d" % (got, want)))
        return bad


_CACHE = {}


def blocks():
    if "b" not in _CACHE:
        _CACHE["b"] = Blocks()
    return _CACHE["b"]


def main():
    b = blocks()
    bad = b.verify_known()
    if bad:
        print("MISMATCH")
        for row in bad:
            print("  ", row)
        return 1
    print("state id formula OK (%d known samples), %d blocks loaded" % (len(KNOWN), len(b.by_name)))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
