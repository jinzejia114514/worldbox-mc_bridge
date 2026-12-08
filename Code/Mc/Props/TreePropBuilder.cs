using System;

/// <summary>
/// 树：树干位置 + 交给 <see cref="TreeShapes"/> 按 profile 长出来。
///
/// builder 本身不带任何树种信息，全部从 <see cref="PropContext.Tree"/> 里取，
/// 所以「加一种树」永远只是往 <see cref="PropCatalog"/> 加一行。
/// </summary>
internal sealed class TreePropBuilder : IPropBuilder
{
    public void Build(PropWriter w, PropContext c)
    {
        int scale = Math.Max(2, c.Scale);

        // 树干在格子内随机挑一列（树干始终 1 格宽）
        int ox = (int)(c.Seed % (uint)scale);
        int oz = (int)((c.Seed / (uint)scale) % (uint)scale);
        int trunkX = c.TileX * scale + ox;
        int trunkZ = c.TileZ * scale + oz;

        // 按**树干那一列**取地表：斜坡上跟格子中心能差好几格，用中心值会浮空或埋土
        int groundY = c.GroundAt(trunkX, trunkZ);

        TreeShapes.Build(w, c, trunkX, trunkZ, groundY);
    }
}
