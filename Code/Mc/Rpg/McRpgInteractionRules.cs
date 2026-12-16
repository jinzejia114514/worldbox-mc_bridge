namespace WbMcBridge.Rpg
{
    /// <summary>纯判定，供 use_item_on 的城镇节点命中与离线规则测试共用。</summary>
    internal static class McRpgInteractionRules
    {
        private const int AirBlock = 0;
        private const int WaterBlock = 80;
        private const int LavaBlock = 96;

        /// <summary>实际投影方块必须是结构方块（非空气/水/岩浆），且位于地表之上而非地面格。</summary>
        internal static bool IsNodeProjectedBlock(bool inBounds, int projectedBlock, int terrainSurfaceY, int clickY)
        {
            if (!inBounds) return false;
            if (projectedBlock == AirBlock || projectedBlock == WaterBlock || projectedBlock == LavaBlock)
                return false;
            return clickY > terrainSurfaceY;
        }
    }
}
