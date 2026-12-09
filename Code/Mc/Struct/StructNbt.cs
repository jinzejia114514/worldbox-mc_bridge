using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

/// <summary>
/// 一个结构（Minecraft structure nbt）：调色板里的方块都换成了 state id，
/// 方块按列存成并行数组，砌的时候直接按世界坐标投。
/// </summary>
internal sealed class StructDef
{
    public string Id;
    public int W;              // x 尺寸
    public int H;              // y 尺寸
    public int D;              // z 尺寸
    public int Count;
    public int[] Xs;
    public int[] Ys;
    public int[] Zs;
    public int[] State;

    /// <summary>每个方块列从结构底往下最多补几格地基（斜坡上不悬空）</summary>
    public int MaxSkirt;
}

/// <summary>
/// 结构文件读取。格式就是原版 structure nbt：gzip(TAG_Compound)，
/// 只关心 size / palette / blocks 三段，其余（entities、DataVersion）跳过。
/// </summary>
internal static class StructNbt
{
    public static StructDef Read(string id, byte[] raw)
    {
        byte[] data = raw;
        if (raw.Length > 2 && raw[0] == 0x1F && raw[1] == 0x8B)
        {
            using (var input = new MemoryStream(raw))
            using (var gz = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream(raw.Length * 6))
            {
                gz.CopyTo(output);
                data = output.ToArray();
            }
        }

        var r = new Reader(data);
        int rootKind = r.U8();
        if (rootKind != Nbt.Compound)
        {
            throw new InvalidDataException(id + ": root is not a compound");
        }
        r.Utf();

        var def = new StructDef { Id = id };
        var paletteName = new List<string>();
        var paletteProps = new List<Dictionary<string, string>>();

        while (true)
        {
            int kind = r.U8();
            if (kind == Nbt.End)
            {
                break;
            }
            string name = r.Utf();
            if (name == "size")
            {
                int[] size = r.IntList();
                def.W = size[0];
                def.H = size[1];
                def.D = size[2];
            }
            else if (name == "palette")
            {
                r.CompoundList(entry =>
                {
                    string block = "";
                    var props = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (entry.TryGetValue("Name", out Val nameVal) && nameVal is NbtStr nameStr)
                    {
                        block = nameStr.Value;
                    }
                    if (entry.TryGetValue("Properties", out Val propsVal) && propsVal is NbtComp propsComp)
                    {
                        foreach (var kv in propsComp.Fields)
                        {
                            if (kv.Value is NbtStr s)
                            {
                                props[kv.Key] = s.Value;
                            }
                        }
                    }
                    paletteName.Add(block);
                    paletteProps.Add(props);
                });
            }
            else if (name == "blocks")
            {
                var xs = new List<int>();
                var ys = new List<int>();
                var zs = new List<int>();
                var st = new List<int>();
                r.CompoundList(entry =>
                {
                    int[] pos = new[] { 0, 0, 0 };
                    int state = -1;
                    if (entry.TryGetValue("pos", out Val posVal))
                    {
                        if (posVal is NbtIntList posList && posList.Value.Length == 3)
                        {
                            pos = posList.Value;
                        }
                        else if (posVal is NbtIntArr posArr && posArr.Value.Length == 3)
                        {
                            pos = posArr.Value;
                        }
                    }
                    if (entry.TryGetValue("state", out Val stateVal) && stateVal is NbtInt stateInt)
                    {
                        state = stateInt.Value;
                    }
                    if (state < 0 || pos.Length != 3)
                    {
                        return;
                    }
                    xs.Add(pos[0]);
                    ys.Add(pos[1]);
                    zs.Add(pos[2]);
                    st.Add(state);
                });
                def.Xs = xs.ToArray();
                def.Ys = ys.ToArray();
                def.Zs = zs.ToArray();
                def.State = st.ToArray();
            }
            else
            {
                r.Skip(kind);
            }
        }

        // 调色板下标 → 全局 state id
        var resolved = new int[paletteName.Count];
        for (int i = 0; i < paletteName.Count; i++)
        {
            int sid;
            if (!StructBlocks.TryGet(StructBlocks.Key(paletteName[i], paletteProps[i]), out sid))
            {
                sid = 0;    // 表里没有：当成空气（生成表时应该已经覆盖）
            }
            resolved[i] = sid;
        }
        int n = def.State != null ? def.State.Length : 0;
        for (int i = 0; i < n; i++)
        {
            int idx = def.State[i];
            def.State[i] = idx >= 0 && idx < resolved.Length ? resolved[idx] : 0;
        }
        def.Count = n;
        int maxY = 0;
        for (int i = 0; i < n; i++)
        {
            if (def.Ys[i] > maxY)
            {
                maxY = def.Ys[i];
            }
        }
        def.MaxSkirt = maxY;
        return def;
    }

    // ------------------------------------------------------------------
    // 极简 NBT 读取
    // ------------------------------------------------------------------

    private sealed class Nbt
    {
        public const int End = 0;
        public const int Byte = 1;
        public const int Short = 2;
        public const int Int = 3;
        public const int Long = 4;
        public const int Float = 5;
        public const int Double = 6;
        public const int ByteArr = 7;
        public const int Str = 8;
        public const int List = 9;
        public const int Compound = 10;
        public const int IntArr = 11;
        public const int LongArr = 12;
    }

    private abstract class Val
    {
    }

    private sealed class NbtInt : Val
    {
        public int Value;
    }

    private sealed class NbtStr : Val
    {
        public string Value;
    }

    private sealed class NbtIntArr : Val
    {
        public int[] Value;
    }

    /// <summary>TAG_List&lt;TAG_Int&gt;（structure 里 `pos` 就是这个）</summary>
    private sealed class NbtIntList : Val
    {
        public int[] Value;
    }

    private sealed class NbtComp : Val
    {
        public readonly List<KeyValuePair<string, Val>> Fields = new List<KeyValuePair<string, Val>>();
    }

    private sealed class Reader
    {
        private readonly byte[] _d;
        private int _p;

        public Reader(byte[] data)
        {
            _d = data;
        }

        public byte U8()
        {
            return _d[_p++];
        }

        public int I32()
        {
            int v = (_d[_p] << 24) | (_d[_p + 1] << 16) | (_d[_p + 2] << 8) | _d[_p + 3];
            _p += 4;
            return v;
        }

        public long I64()
        {
            long hi = (uint)I32();
            long lo = (uint)I32();
            return (hi << 32) | lo;
        }

        public string Utf()
        {
            int n = (_d[_p] << 8) | _d[_p + 1];
            _p += 2;
            string s = System.Text.Encoding.UTF8.GetString(_d, _p, n);
            _p += n;
            return s;
        }

        public int[] IntList()
        {
            int kind = U8();
            int n = I32();
            var result = new int[n];
            for (int i = 0; i < n; i++)
            {
                switch (kind)
                {
                    case Nbt.Byte: result[i] = (sbyte)U8(); break;
                    case Nbt.Short: result[i] = (short)((U8() << 8) | U8()); break;
                    case Nbt.Int: result[i] = I32(); break;
                    default: Skip(kind); result[i] = 0; break;
                }
            }
            return result;
        }

        /// <summary>读一个 TAG_List&lt;TAG_Compound&gt;，每项交给回调</summary>
        public void CompoundList(Action<Dictionary<string, Val>> each)
        {
            int kind = U8();
            int n = I32();
            if (kind != Nbt.Compound)
            {
                for (int i = 0; i < n; i++)
                {
                    Skip(kind);
                }
                return;
            }
            for (int i = 0; i < n; i++)
            {
                var fields = new Dictionary<string, Val>(StringComparer.Ordinal);
                while (true)
                {
                    int t = U8();
                    if (t == Nbt.End)
                    {
                        break;
                    }
                    string name = Utf();
                    fields[name] = Payload(t);
                }
                each(fields);
            }
        }

        private Val Payload(int kind)
        {
            switch (kind)
            {
                case Nbt.Byte: _p += 1; return null;
                case Nbt.Short: _p += 2; return null;
                case Nbt.Int: { var v = new NbtInt { Value = I32() }; return v; }
                case Nbt.Long: { I64(); return null; }
                case Nbt.Float: _p += 4; return null;
                case Nbt.Double: _p += 8; return null;
                case Nbt.ByteArr:
                {
                    int n = I32();
                    _p += n;
                    return null;
                }
                case Nbt.Str: return new NbtStr { Value = Utf() };
                case Nbt.List:
                {
                    int itemKind = U8();
                    int n = I32();
                    if (itemKind == Nbt.Int)
                    {
                        var ints = new int[n];
                        for (int i = 0; i < n; i++)
                        {
                            ints[i] = I32();
                        }
                        return new NbtIntList { Value = ints };
                    }
                    for (int i = 0; i < n; i++)
                    {
                        Skip(itemKind);
                    }
                    return null;
                }
                case Nbt.Compound:
                {
                    var comp = new NbtComp();
                    while (true)
                    {
                        int t = U8();
                        if (t == Nbt.End)
                        {
                            break;
                        }
                        string name = Utf();
                        comp.Fields.Add(new KeyValuePair<string, Val>(name, Payload(t)));
                    }
                    return comp;
                }
                case Nbt.IntArr:
                {
                    int n = I32();
                    var arr = new int[n];
                    for (int i = 0; i < n; i++)
                    {
                        arr[i] = I32();
                    }
                    return new NbtIntArr { Value = arr };
                }
                case Nbt.LongArr:
                {
                    int n = I32();
                    for (int i = 0; i < n; i++)
                    {
                        I64();
                    }
                    return null;
                }
                default:
                    throw new InvalidDataException("nbt: bad tag " + kind);
            }
        }

        public void Skip(int kind)
        {
            Payload(kind);
        }
    }
}
