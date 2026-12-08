/// <summary>
/// 地物编号。WorldBox 侧 WbSnapshot.PropCode 按 building.asset.id 打标，这里给服务端用。
/// 新增地物：加一个常量 + 在 PropRegistry 里注册一个 builder。
/// </summary>
public static class PropIds
{
    public const byte None = 0;

    /// <summary>普通阔叶树（tree_green_* / jungle_tree / birch_tree …）</summary>
    public const byte Oak = 1;

    /// <summary>火山（volcano）</summary>
    public const byte Volcano = 2;

    /// <summary>针叶树（pine_tree）—— 暂与阔叶共用骨架</summary>
    public const byte Pine = 3;

    /// <summary>棕榈（palm_tree）—— 暂与阔叶共用骨架</summary>
    public const byte Palm = 4;

    /// <summary>异化树（crystal_tree / infernal_tree / corrupted_tree / wasteland_tree）</summary>
    public const byte Exotic = 5;
}