using System;
using System.Collections.Generic;
using System.IO;

namespace WbMcBridge.Be
{
    /// <summary>复用 Java 版的地形生成结果，在边界处转换为 Bedrock 844 区块。</summary>
    public static class BeWorld
    {
        internal static int Scale { get { return McServer.BlocksPerTile; } }
        internal const float EyeHeight = 1.62f;

        /// <summary>一份稳定的地形输入，避免跨区块读取被主线程轮转复用的帧数组。</summary>
        internal sealed class Terrain
        {
            internal readonly long Sequence;
            internal readonly int Width;
            internal readonly int Depth;
            internal readonly McWorldBounds Bounds;
            private readonly byte[] _tiles;
            private readonly byte[] _props;
            private readonly ushort[] _architecture;
            private readonly byte[] _biomes;
            private readonly string[] _kinds;
            private readonly string[] _biomeNames;
            private readonly float[] _heights;
            private readonly short[] _waterTop;

            internal Terrain(WbFrame frame)
            {
                if (frame == null || frame.w <= 0 || frame.h <= 0)
                {
                    throw new InvalidDataException("world frame is not ready");
                }
                Sequence = frame.seq;
                Width = frame.w;
                Depth = frame.h;
                int cells = checked(Width * Depth);
                _tiles = Copy(frame.tilesBytes, cells);
                byte[] heights = Copy(frame.heightsBytes, cells);
                byte[] bases = Copy(frame.basesBytes, cells);
                _props = Copy(frame.propsBytes, cells);
                _architecture = (ushort[])frame.architecture?.Clone();
                _biomes = Copy(frame.biomesBytes, cells);
                _kinds = frame.kinds == null ? Array.Empty<string>() : frame.kinds.ToArray();
                _biomeNames = frame.biomes == null ? Array.Empty<string>() : frame.biomes.ToArray();
                Bounds = new McWorldBounds(Width, Depth, Scale);
                _heights = McChunkBody.BuildTerrainGrid(heights, bases, Width, Depth, null, _tiles, _kinds);
                _waterTop = McChunkBody.BuildWaterTop(_tiles, _kinds, _heights, Width, Depth, null, Scale);
            }

            private static byte[] Copy(byte[] data, int length)
            {
                if (data == null) return null;
                if (data.Length < length) throw new InvalidDataException("world frame array is incomplete");
                var copy = new byte[length];
                Buffer.BlockCopy(data, 0, copy, 0, length);
                return copy;
            }

            internal void FindSpawn(out int x, out int feetY, out int z)
            {
                int centerX = Width / 2;
                int centerZ = Depth / 2;
                int tileX = centerX;
                int tileZ = centerZ;
                long best = long.MaxValue;
                for (int row = 0; row < Depth; row++)
                {
                    for (int column = 0; column < Width; column++)
                    {
                        int index = row * Width + column;
                        if (_heights[index] <= McChunkBody.SeaLevel || _waterTop[index] != McChunkBody.NoWater)
                        {
                            continue;
                        }
                        long dx = column - centerX;
                        long dz = row - centerZ;
                        long distance = dx * dx + dz * dz;
                        if (distance < best)
                        {
                            best = distance;
                            tileX = column;
                            tileZ = row;
                        }
                    }
                }
                x = tileX * Scale + Scale / 2;
                z = tileZ * Scale + Scale / 2;
                feetY = Math.Max(SurfaceAt(x, z), WaterSurfaceAt(x, z)) + 1;
            }

            internal int SurfaceAt(int x, int z)
            {
                return McChunkBody.SurfaceAt(_heights, Width, Depth, x, z, Scale, _waterTop);
            }

            /// <summary>该世界坐标列的水面高度（0 = 没水）。诊断用。</summary>
            internal int WaterSurfaceAt(int x, int z)
            {
                if (!Bounds.InSquare(x, z)) return McChunkBody.NoWater;
                if (!Bounds.InMap(x, z)) return McChunkBody.SeaLevel;
                return McChunkBody.ColumnWaterTop(_waterTop, Width, Depth, x, z, Scale);
            }

            /// <summary>
            /// 区块内容指纹。判定实现和 Java 侧是**同一份**（<see cref="McChunkBody.ChunkContentHash"/>），
            /// 只是这边没有保留原始 bases（它已经并进 <c>_heights</c> 的段位重映射结果）。
            /// </summary>
            internal long ContentHash(int cx, int cz)
            {
                return McChunkBody.ChunkContentHash(
                    cx, cz, Width, Depth,
                    _tiles, null, _props, _biomes, _heights, _waterTop, Scale, 5, _architecture);
            }

            internal byte[] ChunkPacket(int x, int z)
            {
                return ChunkPacket(x, z, Sections(x, z));
            }

            /// <summary>用 Java 的 BuildSections 生成这一块的分块结果（24 个子区块，含群系）。</summary>
            internal McChunkBody.Section[] Sections(int x, int z)
            {
                return McChunkBody.BuildProjectedSections(
                    x, z, Width, Depth, _tiles, _kinds, _heights, _props, _biomes, _biomeNames, Scale, _waterTop, _architecture);
            }

            internal static byte[] ChunkPacket(int x, int z, McChunkBody.Section[] sections)
            {
                byte[] payload = BuildChunkPayload(sections, out int count);
                var writer = new BeWriter(payload.Length + 32);
                writer.VarUInt(BeBatch.PackHeader(BePackets.LevelChunk, 0, 0));
                writer.ZigZag32(x);
                writer.ZigZag32(z);
                writer.ZigZag32(0);                 // dimension = overworld
                writer.VarUInt((uint)count);        // subChunkCount（请求模式才用 0xFFFFFFFF/0xFFFFFFFE）
                writer.Bool(false);                 // cacheEnabled：不开 blob 缓存，后面就没有哈希表
                writer.Bytes(payload);              // data = 子区块 + 群系 + 边框方块
                return writer.ToArray();
            }
        }

        /// <summary>
        /// 比较同一个区块的两次生成结果，把变化的方块写成 UpdateBlock 包（主层 + 需要时液体层）。
        /// 返回变化的方块数；超过 <paramref name="limit"/> 就提前返回，
        /// 让调用方退回整列 LevelChunk 重发（改动太大时逐方块反而更浪费）。
        ///
        /// 地形内容完全来自 Java 的 BuildSections，这里只做"哪几个方块变了"的比较和编码，
        /// 不参与任何地形计算。
        /// </summary>
        internal static int CollectBlockUpdates(
            McChunkBody.Section[] previous, McChunkBody.Section[] current,
            int cx, int cz, List<byte[]> sink, int limit)
        {
            if (previous == null || current == null)
            {
                return int.MaxValue;
            }
            int sections = Math.Min(previous.Length, current.Length);
            int changed = 0;
            for (int s = 0; s < sections; s++)
            {
                ushort[] oldBlocks = previous[s].Blocks;
                ushort[] newBlocks = current[s].Blocks;
                for (int i = 0; i < 4096; i++)
                {
                    if (oldBlocks[i] == newBlocks[i])
                    {
                        continue;
                    }
                    changed++;
                    if (changed > limit)
                    {
                        return changed;
                    }
                }
            }
            for (int s = 0; s < sections; s++)
            {
                ushort[] oldBlocks = previous[s].Blocks;
                ushort[] newBlocks = current[s].Blocks;
                int baseY = (s + BeChunk.MinSectionY) * 16;
                for (int i = 0; i < 4096; i++)
                {
                    if (oldBlocks[i] == newBlocks[i])
                    {
                        continue;
                    }
                    int wx = cx * 16 + (i & 15);
                    int wy = baseY + (i >> 8);
                    int wz = cz * 16 + ((i >> 4) & 15);
                    sink.Add(BePackets.UpdateBlockPacket(
                        wx, wy, wz, BeTerrainMap.Block(newBlocks[i]), 0x03u, 0u));
                    int oldWater = BeTerrainMap.WaterLayer(oldBlocks[i]);
                    int newWater = BeTerrainMap.WaterLayer(newBlocks[i]);
                    if (oldWater != newWater)
                    {
                        sink.Add(BePackets.UpdateBlockPacket(wx, wy, wz, newWater, 0x03u, 1u));
                    }
                }
            }
            return changed;
        }

        private static byte[] BuildChunkPayload(McChunkBody.Section[] sections, out int subChunkCount)
        {
            subChunkCount = sections.Length;
            // 尾部全空气的子区块也照发：整列重发时如果 subChunkCount 比上一次小，
            // 客户端不会去清掉"新的计数之外"的旧子区块，地形被挖低之后上面那几层
            // 就会留着旧方块（能看见、能碰、挖了也不消失）。
            // 一个全空气子区块编码只有几个字节，全发 24 层代价可以忽略。
            var writer = new BeWriter(64 * 1024);
            // 这些缓冲是每个区块几十次的临时数组，提到循环外面复用，
            // 不然 80 区块/秒的 GC 抖动会直接把推送速率吃掉一半以上。
            var blocks = new int[4096];
            var water = new int[4096];
            var biomes = new int[4096];
            var palette = new List<int>(256);
            var indices = new Dictionary<int, int>(256);
            for (int section = 0; section < subChunkCount; section++)
            {
                bool hasWater = false;
                for (int x = 0; x < 16; x++)
                {
                    for (int z = 0; z < 16; z++)
                    {
                        for (int y = 0; y < 16; y++)
                        {
                            int state = sections[section].Blocks[(y << 8) | (z << 4) | x];
                            int index = (x << 8) | (z << 4) | y;
                            blocks[index] = BeTerrainMap.Block(state);
                            water[index] = BeTerrainMap.WaterLayer(state);
                            hasWater |= water[index] != BeTerrainMap.Air;
                        }
                    }
                }
                writer.U8(BeChunk.SubChunkVersion);
                writer.U8((byte)(hasWater ? 2 : 1));
                writer.I8((sbyte)(section + BeChunk.MinSectionY));
                WriteStorage(writer, blocks, palette, indices);
                if (hasWater) WriteStorage(writer, water, palette, indices);
            }
            // Bedrock biome storage has 4096 entries; Java stores one value per 4x4x4 cell.
            for (int section = 0; section < sections.Length; section++)
            {
                for (int x = 0; x < 16; x++)
                {
                    for (int z = 0; z < 16; z++)
                    {
                        for (int y = 0; y < 16; y++)
                        {
                            int source = ((y >> 2) << 4) | ((z >> 2) << 2) | (x >> 2);
                            biomes[(x << 8) | (z << 4) | y] = BeTerrainMap.Biome(sections[section].Biome[source]);
                        }
                    }
                }
                WriteStorage(writer, biomes, palette, indices);
            }
            writer.U8(0);
            return writer.ToArray();
        }

        private static bool IsAir(ushort[] blocks)
        {
            for (int i = 0; i < blocks.Length; i++)
            {
                if (blocks[i] != McChunkBody.Blocks.Air) return false;
            }
            return true;
        }

        private static void WriteStorage(BeWriter writer, int[] values, List<int> palette,
            Dictionary<int, int> indices)
        {
            palette.Clear();
            indices.Clear();
            for (int i = 0; i < values.Length; i++)
            {
                int value = values[i];
                if (!indices.ContainsKey(value))
                {
                    indices.Add(value, palette.Count);
                    palette.Add(value);
                }
            }
            if (palette.Count == 1)
            {
                writer.U8(1);
                writer.ZigZag32(palette[0]);
                return;
            }
            int bits = 1;
            while ((1 << bits) < palette.Count) bits++;
            if (bits == 7) bits = 8;
            if (bits > 8) bits = 16;
            writer.U8((byte)((bits << 1) | 1));
            int perWord = 32 / bits;
            int wordCount = (values.Length + perWord - 1) / perWord;
            for (int word = 0; word < wordCount; word++)
            {
                uint packed = 0;
                int start = word * perWord;
                int end = Math.Min(start + perWord, values.Length);
                for (int i = start; i < end; i++)
                {
                    packed |= (uint)indices[values[i]] << ((i - start) * bits);
                }
                writer.U32(packed);
            }
            writer.ZigZag32(palette.Count);
            for (int i = 0; i < palette.Count; i++) writer.ZigZag32(palette[i]);
        }
    }
}
