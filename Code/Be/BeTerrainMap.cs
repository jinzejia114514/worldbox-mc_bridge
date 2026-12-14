using System;
using System.IO;
using System.Text;

namespace WbMcBridge.Be
{
    /// <summary>Java 767 方块语义状态到 Bedrock 844 主层、含水层和群系的固定映射。</summary>
    internal static class BeTerrainMap
    {
        private static int[] _blocks;
        private static int[] _waterLayers;
        private static int[] _biomes;

        internal static int Air { get { return _blocks[McChunkBody.Blocks.Air]; } }

        internal static void Load(string modFolder)
        {
            string path = Path.Combine(modFolder, "Resources", "bedrock", "terrain_map_844.bin");
            using (var stream = File.OpenRead(path))
            using (var reader = new BinaryReader(stream, Encoding.UTF8))
            {
                if (Encoding.ASCII.GetString(reader.ReadBytes(8)) != "WB844MAP"
                    || reader.ReadInt32() != 767 || reader.ReadInt32() != 844)
                {
                    throw new InvalidDataException("terrain map protocol mismatch");
                }
                int count = reader.ReadInt32();
                if (count != 26684)
                {
                    throw new InvalidDataException("terrain map block count mismatch");
                }
                var blocks = new int[count];
                var waterLayers = new int[count];
                for (int i = 0; i < count; i++)
                {
                    blocks[i] = reader.ReadInt32();
                    waterLayers[i] = reader.ReadInt32();
                }
                int biomeCount = reader.ReadInt32();
                if (biomeCount != WbBiome.Mc.Count)
                {
                    throw new InvalidDataException("terrain map biome count mismatch");
                }
                var biomes = new int[biomeCount];
                for (int i = 0; i < biomes.Length; i++)
                {
                    biomes[i] = reader.ReadInt32();
                }
                if (stream.Position != stream.Length)
                {
                    throw new InvalidDataException("terrain map has trailing data");
                }
                _blocks = blocks;
                _waterLayers = waterLayers;
                _biomes = biomes;
            }
        }

        internal static int Block(int state)
        {
            if (_blocks == null || state < 0 || state >= _blocks.Length)
            {
                throw new InvalidDataException("unmapped Java block state " + state);
            }
            return _blocks[state];
        }

        internal static int WaterLayer(int state)
        {
            return _waterLayers[state];
        }

        internal static int Biome(int id)
        {
            return id >= 0 && id < _biomes.Length ? _biomes[id] : 1;
        }
    }
}
