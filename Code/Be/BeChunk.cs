using System;
using System.Collections.Generic;

namespace WbMcBridge.Be
{
    /// <summary>
    /// 基岩版 LevelChunk 编码（协议 844）。
    /// 结构：
    /// <code>
    /// VarInt chunkX, VarInt chunkZ, VarInt dimension
    /// VarUInt subChunkCount
    /// bool cacheEnabled
    ///   blobIds 只在 cacheEnabled 时存在；然后 VarUInt(len) + chunkData
    /// chunkData = 各子区块 + 生物群系 + [0] 边框方块 + 方块实体
    /// </code>
    /// 子区块（版本 9）：<c>[9][存储层数][y 字节]</c>，每层 <c>头字节 = bits&lt;&lt;1|1</c>，
    /// 然后是打包的 u32 字（bits=0 时没有），最后是调色板（单值一个 varint / 间接：数量 + 各 varint）。
    /// 24 层一律照发：少发会让客户端保留"新计数之外"的旧子区块，地形挖低后上面会残留方块。
    /// </summary>
    public static class BeChunk
    {
        /// <summary>子区块版本。1.18 之后一直是 9</summary>
        public const byte SubChunkVersion = 9;

        /// <summary>主世界最低 Y = -64，所以最低子区块的 y 索引是 -4</summary>
        public const int MinSectionY = -4;

        /// <summary>主世界 24 个子区块（384 / 16）</summary>
        public const int SectionCount = 24;

    }
}
