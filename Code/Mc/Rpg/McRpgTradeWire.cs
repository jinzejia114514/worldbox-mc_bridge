using System;
using System.Collections.Generic;
using System.IO;

namespace WbMcBridge.Rpg
{
    /// <summary>原版村民交易界面的最小协议编码：open_window / trade_list / window_items。</summary>
    internal static class McRpgTradeWire
    {
        public const int MerchantMenuType = 19;
        public const int PlayOpenWindow = 51;
        public const int PlayTradeList = 45;

        public static void WriteOpenWindow(Stream s, int windowId, string title)
        {
            McWire.WriteVarInt(s, windowId);
            McWire.WriteVarInt(s, MerchantMenuType);
            McRpgTextWire.WriteRichComponent(s, new[]
            {
                new RpgChatPart(string.IsNullOrEmpty(title) ? "村民交易" : title, "gold", true)
            });
        }

        public static void WriteTradeList(Stream s, int windowId)
        {
            McWire.WriteVarInt(s, windowId);
            McWire.WriteVarInt(s, RpgTownRules.BarterOffers.Count);
            for (int i = 0; i < RpgTownRules.BarterOffers.Count; i++)
            {
                RpgTownRules.BarterOffer offer = RpgTownRules.BarterOffers[i];
                WriteCost(s, RpgRuntime.ItemIdFor(offer.InputAKey), offer.InputACount);
                int outId = RpgRuntime.ItemIdFor(offer.OutputKey);
                McRpgInventoryWire.WriteStack(s, new McRpgStack(outId, offer.OutputCount));
                bool hasB = !string.IsNullOrEmpty(offer.InputBKey) && offer.InputBCount > 0;
                McWire.WriteVarInt(s, hasB ? 1 : 0);
                if (hasB) WriteCost(s, RpgRuntime.ItemIdFor(offer.InputBKey), offer.InputBCount);
                s.WriteByte(0); // outOfStock
                McWire.WriteInt(s, 0); // uses
                McWire.WriteInt(s, 9999); // maxUses
                McWire.WriteInt(s, 0); // xp
                McWire.WriteInt(s, 0); // specialPrice
                McWire.WriteFloat(s, 0f);
                McWire.WriteInt(s, 0); // demand
            }
            McWire.WriteVarInt(s, 1); // villagerLevel
            McWire.WriteVarInt(s, 0); // experience
            McWire.WriteVarInt(s, 0); // showProgress
            McWire.WriteVarInt(s, 0); // canRestock
        }

        private static void WriteCost(Stream s, int itemId, int count)
        {
            McWire.WriteVarInt(s, itemId);
            McWire.WriteVarInt(s, count);
            McWire.WriteVarInt(s, 0); // DataComponentPredicate empty
        }

        /// <summary>merchant 菜单 39 槽：0/1 输入、2 输出、3..38 玩家背包。</summary>
        public static List<McRpgStack> BuildWindowItems(RpgLease lease)
        {
            var result = new List<McRpgStack>(39);
            for (int i = 0; i < 39; i++) result.Add(McRpgStack.Empty);
            int stateId;
            long revision;
            List<McRpgStack> inv;
            McRpgStack carried;
            int selected;
            if (!RpgRuntime.TryGetInventorySnapshot(lease, out stateId, out revision, out inv, out carried, out selected) ||
                inv == null) return result;
            for (int i = 0; i < 36 && 9 + i < inv.Count; i++) result[3 + i] = inv[9 + i];
            return result;
        }
    }
}
