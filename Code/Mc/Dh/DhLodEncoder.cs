using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WbMcBridge
{
    /// <summary>一个 LOD 数据点（一段连续的竖直实体）。</summary>
    internal struct DhPoint
    {
        /// <summary>映射表下标（DhLodEncoder.Encode 传入的 mapping 序号）。</summary>
        public int Id;

        /// <summary>厚度（方块数），不是顶部 y。0 &lt; Height &lt; 6095。</summary>
        public int Height;

        /// <summary>段底 y，相对世界最低 y（MC 1.21：relMinY = y + 64）。</summary>
        public int RelMinY;

        public byte SkyLight;   // 0~15
        public byte BlockLight; // 0~15
    }

    /// <summary>采样某一列。relX/relZ 是 section 内 0~63；返回 false 表示这一列没有数据（空列）。</summary>
    internal delegate bool DhSampler(int relX, int relZ, out DhPoint point);

    /// <summary>
    /// FullDataSourceV2DTO 编码器（dataFormatVersion = 3，UNCOMPRESSED）。
    /// 格式来源见 PROTOCOL-DH.md，逐条对应 DH 的 FullDataSourceV2DTO / FullDataPointUtil / FullDataPointIdMap。
    /// </summary>
    internal static class DhLodEncoder
    {
        public const int Width = 64;
        public const int ColumnCount = Width * Width;

        /// <summary>EDhApiWorldGenerationStep.LIGHT，静态数据源标记成“已完全生成”。</summary>
        public const byte GenStepLight = 9;

        /// <summary>EDhApiWorldCompressionMode.MERGE_SAME_BLOCKS。</summary>
        public const byte WorldCompressionMergeSame = 0;

        /// <summary>世界最低 y（MC 1.21 主世界 = -64），数据点的 RelMinY 相对它算。</summary>
        public const int WorldMinY = -64;

        /// <summary>DhSectionPos：detail 占 bit 0~7，posX 占 bit 8~35，posZ 占 bit 36~63。</summary>
        public static long SectionPos(int detail, int posX, int posZ)
        {
            return (long)(detail & 0xFF)
                   | ((long)(posX & 0x0FFFFFFF) << 8)
                   | ((long)(posZ & 0x0FFFFFFF) << 36);
        }

        public static int Detail(long sectionPos)
        {
            return (int)(sectionPos & 0xFF);
        }

        public static int PosX(long sectionPos)
        {
            return (int)((sectionPos >> 8) & 0x0FFFFFFF);
        }

        public static int PosZ(long sectionPos)
        {
            return (int)((sectionPos >> 36) & 0x0FFFFFFF);
        }

        /// <summary>一列覆盖几个方块（detail 6 = 1 方块）。</summary>
        public static int BlocksPerColumn(int detail)
        {
            return 1 << (detail - 6);
        }

        /// <summary>section 覆盖的方块边长。</summary>
        public static int SideBlocks(int detail)
        {
            return Width * BlocksPerColumn(detail);
        }

        /// <summary>section 西北角（方块坐标，含 x/z 最小值）。</summary>
        public static long OriginBlockX(long sectionPos)
        {
            return (long)PosX(sectionPos) * SideBlocks(Detail(sectionPos));
        }

        public static long OriginBlockZ(long sectionPos)
        {
            return (long)PosZ(sectionPos) * SideBlocks(Detail(sectionPos));
        }

        /// <summary>
        /// 编码一个 section 的 dtoBuffer。
        /// mapping 里每一项是 `<群系>_DH-BSW_<方块状态>`，采样返回的 Id 就是它的下标。
        /// </summary>
        public static byte[] Encode(long sectionPos, DhSampler sampler, IReadOnlyList<string> mapping, long modifiedUnixMs = 0)
        {
            if (sampler == null)
            {
                throw new ArgumentNullException(nameof(sampler));
            }

            if (mapping == null || mapping.Count == 0)
            {
                throw new ArgumentException("mapping 不能为空", nameof(mapping));
            }

            var points = new DhPoint[ColumnCount];
            var hasPoint = new bool[ColumnCount];
            for (int x = 0; x < Width; x++)
            {
                for (int z = 0; z < Width; z++)
                {
                    int idx = (x * Width) + z;
                    if (sampler(x, z, out DhPoint p))
                    {
                        if (p.Id < 0 || p.Id >= mapping.Count)
                        {
                            throw new ArgumentOutOfRangeException(nameof(sampler), "采样返回的 Id 越界: " + p.Id);
                        }

                        if (p.Height <= 0 || p.Height >= 6095 || p.RelMinY < 0 || p.RelMinY >= 6095
                            || p.RelMinY + p.Height > 6095)
                        {
                            throw new ArgumentOutOfRangeException(nameof(sampler),
                                $"数据点越界: relMinY={p.RelMinY} height={p.Height}（relMinY+height 必须 ≤ 6095）");
                        }

                        p.SkyLight = (byte)Math.Min(15, (int)p.SkyLight);
                        p.BlockLight = (byte)Math.Min(15, (int)p.BlockLight);
                        points[idx] = p;
                        hasPoint[idx] = true;
                    }
                }
            }

            byte[] data = WriteBlob(points, hasPoint, 1, Width - 1, 1, Width - 1);   // 内部 62×62
            byte[] north = WriteBlob(points, hasPoint, 0, Width, 0, 1);              // z = 0
            byte[] south = WriteBlob(points, hasPoint, 0, Width, Width - 1, Width);  // z = 63
            byte[] east = WriteBlob(points, hasPoint, Width - 1, Width, 0, Width);   // x = 63
            byte[] west = WriteBlob(points, hasPoint, 0, 1, 0, Width);               // x = 0
            byte[] genSteps = BuildGenSteps();
            byte[] compression = BuildWorldCompression();
            byte[] mappingBlob = BuildMapping(mapping);

            var ms = new MemoryStream(data.Length + north.Length + south.Length + east.Length + west.Length
                                      + genSteps.Length + compression.Length + mappingBlob.Length + 64);
            DhWire.WriteLong(ms, sectionPos);
            DhWire.WriteInt(ms, Checksum(data));
            WriteBlobField(ms, data);
            WriteBlobField(ms, north);
            WriteBlobField(ms, south);
            WriteBlobField(ms, east);
            WriteBlobField(ms, west);
            WriteBlobField(ms, genSteps);
            WriteBlobField(ms, compression);
            WriteBlobField(ms, mappingBlob);
            ms.WriteByte(3);               // dataFormatVersion = V3_LATEST
            ms.WriteByte(0);               // compressionModeValue = UNCOMPRESSED
            DhWire.WriteBool(ms, false);   // applyToParent
            DhWire.WriteBool(ms, false);   // applyToChildren
            DhWire.WriteBool(ms, false);   // regenerate
            DhWire.WriteLong(ms, modifiedUnixMs);
            DhWire.WriteLong(ms, modifiedUnixMs);
            return ms.ToArray();
        }

        private static void WriteBlobField(Stream s, byte[] blob)
        {
            DhWire.WriteInt(s, blob.Length);
            s.Write(blob, 0, blob.Length);
        }

        /// <summary>
        /// 按 DH 的 writeDataSourceDataArrayToBlobV2 写一段：[minX,maxX) × [minZ,maxZ) 的列，
        /// 五趟（列长 / id+标志 / 高度 / bottomY 修正 / 光照）。
        /// </summary>
        private static byte[] WriteBlob(DhPoint[] points, bool[] hasPoint, int minX, int maxX, int minZ, int maxZ)
        {
            var ms = new MemoryStream();

            // 1. 列长度
            for (int x = minX; x < maxX; x++)
            {
                for (int z = minZ; z < maxZ; z++)
                {
                    WriteUnsignedVarInt(ms, hasPoint[(x * Width) + z] ? 1 : 0);
                }
            }

            // 2. id + hasLight + discontinuity
            int prevBottomY = 0;
            for (int x = minX; x < maxX; x++)
            {
                for (int z = minZ; z < maxZ; z++)
                {
                    int idx = (x * Width) + z;
                    if (!hasPoint[idx])
                    {
                        continue;
                    }

                    DhPoint p = points[idx];
                    bool hasLight = (p.BlockLight | p.SkyLight) != 0;
                    int expectedBottomY = prevBottomY - p.Height;
                    bool discontinuity = p.RelMinY != expectedBottomY;
                    prevBottomY = p.RelMinY;

                    int packed = (p.Id << 2) | (hasLight ? 2 : 0) | (discontinuity ? 1 : 0);
                    WriteUnsignedVarInt(ms, packed);
                }
            }

            // 3. 高度
            for (int x = minX; x < maxX; x++)
            {
                for (int z = minZ; z < maxZ; z++)
                {
                    int idx = (x * Width) + z;
                    if (hasPoint[idx])
                    {
                        WriteUnsignedVarInt(ms, points[idx].Height);
                    }
                }
            }

            // 4. bottomY 修正（只写不连续的点）；prevBottomY 跨列连续
            prevBottomY = 0;
            for (int x = minX; x < maxX; x++)
            {
                for (int z = minZ; z < maxZ; z++)
                {
                    int idx = (x * Width) + z;
                    if (!hasPoint[idx])
                    {
                        continue;
                    }

                    DhPoint p = points[idx];
                    int expectedBottomY = prevBottomY - p.Height;
                    if (p.RelMinY != expectedBottomY)
                    {
                        WriteUnsignedVarInt(ms, ZigZagEncode(p.RelMinY - expectedBottomY));
                    }

                    prevBottomY = p.RelMinY;
                }
            }

            // 5. 光照（只写有光的点）
            for (int x = minX; x < maxX; x++)
            {
                for (int z = minZ; z < maxZ; z++)
                {
                    int idx = (x * Width) + z;
                    if (!hasPoint[idx])
                    {
                        continue;
                    }

                    DhPoint p = points[idx];
                    byte packed = (byte)((p.BlockLight << 4) | p.SkyLight);
                    if (packed != 0)
                    {
                        ms.WriteByte(packed);
                    }
                }
            }

            return ms.ToArray();
        }

        private static byte[] BuildGenSteps()
        {
            var buf = new byte[ColumnCount];
            for (int i = 0; i < buf.Length; i++)
            {
                buf[i] = GenStepLight;
            }

            return buf;
        }

        private static byte[] BuildWorldCompression()
        {
            var buf = new byte[ColumnCount];
            for (int i = 0; i < buf.Length; i++)
            {
                buf[i] = WorldCompressionMergeSame;
            }

            return buf;
        }

        /// <summary>mapping：int 数量 + 每项 ushort 长度 + ASCII 字节（Java writeUTF，ASCII 下等价）。</summary>
        private static byte[] BuildMapping(IReadOnlyList<string> mapping)
        {
            var ms = new MemoryStream();
            DhWire.WriteInt(ms, mapping.Count);
            for (int i = 0; i < mapping.Count; i++)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(mapping[i]);
                if (bytes.Length > ushort.MaxValue)
                {
                    throw new ArgumentException("mapping 项过长: " + mapping[i]);
                }

                DhWire.WriteUShort(ms, bytes.Length);
                ms.Write(bytes, 0, bytes.Length);
            }

            return ms.ToArray();
        }

        /// <summary>无符号 LEB128（VarintUtil.writeVarint，只接受非负值）。</summary>
        public static void WriteUnsignedVarInt(Stream s, int value)
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "DH 的 varint 只接受非负值");
            }

            uint v = (uint)value;
            while (v >= 0x80)
            {
                s.WriteByte((byte)(v | 0x80));
                v >>= 7;
            }

            s.WriteByte((byte)v);
        }

        /// <summary>VarintUtil.zigzagEncode。</summary>
        public static int ZigZagEncode(int v)
        {
            return (v << 1) ^ (v >> 31);
        }

        private static int Checksum(byte[] data)
        {
            // 客户端不校验内容，只要同一份数据稳定即可（用于变更检测）
            uint hash = 2166136261u;
            for (int i = 0; i < data.Length; i++)
            {
                hash = (hash ^ data[i]) * 16777619u;
            }

            return (int)hash;
        }
    }
}
