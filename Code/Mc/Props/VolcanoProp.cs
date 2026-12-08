/// <summary>火山：玄武岩锥，中心 2x2 顶上开口放岩浆</summary>
internal sealed class VolcanoPropBuilder : IPropBuilder
{
    public void Build(PropWriter w, PropContext c)
    {
        int scale = c.Scale < 2 ? 2 : c.Scale;
        int baseX = c.TileX * scale;
        int baseZ = c.TileZ * scale;

        for (int ox = 0; ox < scale; ox++)
        {
            int dx = System.Math.Abs(ox * 2 + 1 - scale);
            for (int oz = 0; oz < scale; oz++)
            {
                int dz = System.Math.Abs(oz * 2 + 1 - scale);
                int top = 3 + (3 - System.Math.Max(dx, dz)) * 2;
                int g = c.GroundAt(baseX + ox, baseZ + oz);
                for (int y = g; y <= g + top; y++)
                {
                    w.Add(baseX + ox, y, baseZ + oz, McChunkBody.Blocks.Basalt);
                }
                if (dx <= 1 && dz <= 1)
                {
                    w.Add(baseX + ox, g + top, baseZ + oz, McChunkBody.Blocks.Lava);
                }
            }
        }
    }
}