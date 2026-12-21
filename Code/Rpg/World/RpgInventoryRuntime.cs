using System;
using System.Collections.Generic;

namespace WbMcBridge.Rpg
{
    internal sealed partial class RpgProfile
    {
        partial void ValidateContents(ref bool valid)
        {
            if (!valid) return;
            if (Inventory != null)
            {
                if (Inventory.Count != RpgInventory.SlotCount) { valid = false; return; }
                for (int i = 0; i < Inventory.Count; i++)
                {
                    RpgStack s = Inventory[i];
                    if (s != null && !RpgRuntime.IsValidStack(s.Key, s.Count))
                    {
                        valid = false;
                        return;
                    }
                }
            }
            if (Cursor != null && !RpgRuntime.IsValidStack(Cursor.Key, Cursor.Count))
            {
                valid = false;
                return;
            }
            if (PendingRewards != null)
            {
                if (PendingRewards.Count > RpgRuntime.MaxPendingStacks)
                {
                    valid = false;
                    return;
                }
                for (int i = 0; i < PendingRewards.Count; i++)
                {
                    RpgStack s = PendingRewards[i];
                    if (s == null || !RpgRuntime.IsValidStack(s.Key, s.Count))
                    {
                        valid = false;
                        return;
                    }
                }
            }
            if (SelectedHotbar < 0 || SelectedHotbar > 8) valid = false;
            RpgRuntime.ValidateTownProfile(Quests, ref valid);
        }
    }

    /// <summary>
    /// P2 权威背包/光标/待领物适配。库存规则本身在 RpgInventory；这里只做
    /// Java 槽位映射、物品解析、协议快照和主线程事务协调。
    /// </summary>
    internal static partial class RpgRuntime
    {
        internal const int MaxPendingStacks = 36;
        internal const int InventoryMenuSlots = 46;
        private const long ItemUseCooldownMs = 750L;

        internal static bool IsValidStack(string key, int count)
        {
            RpgTownRules.ItemDefinition def;
            return count > 0 && count <= RpgInventory.DefaultMaxStack &&
                RpgTownRules.TryGetItem(key, out def) && count <= def.MaxStack;
        }

        private static int MaxStackOf(string key)
        {
            RpgTownRules.ItemDefinition def;
            return RpgTownRules.TryGetItem(key, out def) ? def.MaxStack : RpgInventory.DefaultMaxStack;
        }

        /// <summary>1.21.1 item registry ids, cross-checked with protocol-1.21.1 data; air=0.</summary>
        internal static int ItemIdFor(string key)
        {
            switch (key)
            {
                case RpgTownRules.ItemSwordWood: return 818;
                case RpgTownRules.ItemSwordStone: return 823;
                case RpgTownRules.ItemSwordIron: return 833;
                case RpgTownRules.ItemBread: return 855;
                case RpgTownRules.ItemBandage: return 924;
                case RpgTownRules.ItemHerb: return 195;
                case RpgTownRules.ItemCloth: return 202;
                case RpgTownRules.ItemWood: return 36;
                case RpgTownRules.ItemStone: return 35;
                case RpgTownRules.ItemOre: return 810;
                case RpgTownRules.ItemBone: return 961;
                case RpgTownRules.ItemRedstone: return 657;
                case RpgTownRules.ItemLapis: return 807;
                case RpgTownRules.ItemQuartz: return 808;
                case RpgTownRules.ItemEmerald: return 806;
                case RpgTownRules.ItemDiamond: return 805;
                case RpgTownRules.ItemAmethyst: return 809;
                case RpgTownRules.ItemRawGold: return 814;
                case RpgTownRules.ItemMeat: return 989;
                case RpgTownRules.ItemWheat: return 854;
                case RpgTownRules.ItemPickWood: return 820;
                case RpgTownRules.ItemPickStone: return 825;
                case RpgTownRules.ItemPickIron: return 835;
                case RpgTownRules.ItemPickDiamond: return 840;
                case RpgTownRules.ItemAxeWood: return 821;
                case RpgTownRules.ItemAxeStone: return 826;
                case RpgTownRules.ItemAxeIron: return 836;
                case RpgTownRules.ItemShovelWood: return 819;
                case RpgTownRules.ItemShovelStone: return 824;
                case RpgTownRules.ItemShovelIron: return 834;
                case RpgTownRules.ItemGuide: return 1092;
                case RpgTownRules.ItemCompass: return 928;
                default: return 0;
            }
        }

        private static bool InventoryEmpty(RpgInventory inventory)
        {
            if (inventory == null || inventory.Cursor != null) return false;
            for (int i = 0; i < RpgInventory.SlotCount; i++)
            {
                if (inventory.GetSlot(i) != null) return false;
            }
            return true;
        }

        private static bool InventoryContainsKey(RpgInventory inventory, string key)
        {
            if (inventory == null || string.IsNullOrEmpty(key)) return false;
            for (int i = 0; i < RpgInventory.SlotCount; i++)
            {
                RpgStack slot = inventory.GetSlot(i);
                if (slot != null && string.Equals(slot.Key, key, StringComparison.Ordinal)) return true;
            }
            RpgStack cursor = inventory.Cursor;
            return cursor != null && string.Equals(cursor.Key, key, StringComparison.Ordinal);
        }

        /// <summary>只改变展示层（如指南针目标/名字），不改库存内容，但让连接线程重发一次内容包。</summary>
        internal static void MarkInventoryPresentationChangedLocked(RpgLease lease)
        {
            if (lease == null) return;
            lease.InventoryStateId = lease.InventoryStateId == int.MaxValue ? 0 : lease.InventoryStateId + 1;
            lease.InventoryRevision++;
        }

        private static List<RpgStack> EmptyInventorySlots()
        {
            var slots = new List<RpgStack>(RpgInventory.SlotCount);
            for (int i = 0; i < RpgInventory.SlotCount; i++) slots.Add(null);
            return slots;
        }

        private static void InitializeInventoryLocked(RpgLease lease)
        {
            if (lease.Profile.Inventory == null)
                lease.Profile.Inventory = EmptyInventorySlots();
            else if (lease.Profile.Inventory.Count != RpgInventory.SlotCount)
                lease.Profile.Inventory = EmptyInventorySlots();

            RpgInventory inventory;
            if (!RpgInventory.TryRestore(lease.Profile.Inventory, lease.Profile.Cursor, MaxStackOf, out inventory))
                inventory = new RpgInventory(MaxStackOf);
            lease.Inventory = inventory;
            lease.PendingRewards = lease.Profile.PendingRewards ?? new List<RpgStack>();
            lease.SelectedHotbar = Math.Max(0, Math.Min(8, lease.Profile.SelectedHotbar));
            lease.InventoryStateId = 0;
            lease.InventoryRevision = 1L;
            lease.PendingUseItemIntents = 0;
            lease.LastItemUseMs = 0L;
            if (!lease.Profile.StarterKitGranted && InventoryEmpty(lease.Inventory))
            {
                lease.Inventory.TryAdd(RpgTownRules.ItemSwordWood, 1);
                lease.Inventory.TryAdd(RpgTownRules.ItemBread, 2);
                lease.Profile.StarterKitGranted = true;
                lease.Dirty = true;
            }
            // RPG 会话专属指南针：新档和旧档都保证至少有一枚，空格不足时下次登录再补。
            if (!InventoryContainsKey(lease.Inventory, RpgTownRules.ItemCompass))
            {
                if (lease.Inventory.TryAdd(RpgTownRules.ItemCompass, 1))
                    lease.Dirty = true;
            }
            if (!InventoryContainsKey(lease.Inventory, RpgTownRules.ItemGuide))
            {
                if (lease.Inventory.TryAdd(RpgTownRules.ItemGuide, 1))
                    lease.Dirty = true;
            }
            SyncProfileInventoryLocked(lease);
        }

        private static void SyncProfileInventoryLocked(RpgLease lease)
        {
            if (lease.Inventory == null || lease.Profile == null) return;
            lease.Profile.Inventory = new List<RpgStack>(lease.Inventory.SnapshotSlots());
            lease.Profile.Cursor = lease.Inventory.Cursor;
            lease.Profile.PendingRewards = ClonePending(lease.PendingRewards);
            lease.Profile.SelectedHotbar = lease.SelectedHotbar;
        }

        private static List<RpgStack> ClonePending(List<RpgStack> source)
        {
            var copy = new List<RpgStack>();
            if (source == null) return copy;
            for (int i = 0; i < source.Count; i++)
            {
                RpgStack s = source[i];
                if (s != null) copy.Add(new RpgStack(s.Key, s.Count));
            }
            return copy;
        }

        private static void AdvanceInventoryLocked(RpgLease lease)
        {
            lease.InventoryStateId = lease.InventoryStateId == int.MaxValue ? 0 : lease.InventoryStateId + 1;
            lease.InventoryRevision++;
            SyncProfileInventoryLocked(lease);
            lease.Dirty = true;
        }

        private static int JavaSlotToInventory(int slot)
        {
            // InventoryMenu slots 9..35 = main inventory 0..26; 36..44 = hotbar 27..35.
            if (slot < 9 || slot > 44) return RpgInventory.NoSlot;
            return slot - 9;
        }

        /// <summary>处理一次 PICKUP/QUICK_MOVE 点击。客户端预测值从未传入这里。</summary>
        internal static bool HandleInventoryClick(RpgLease lease, McRpgClick click)
        {
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease) || !lease.Started || lease.Inventory == null ||
                    lease.LifeState != RpgLifeState.Alive || lease.TownBusy || lease.TownBlocked)
                    return false;
                if (click.ContainerId != 0 || click.StateId != lease.InventoryStateId)
                    return false;
                int invSlot = JavaSlotToInventory(click.Slot);
                if (invSlot == RpgInventory.NoSlot) return false;

                bool changed;
                if (click.Mode == 0)
                {
                    changed = lease.Inventory.Pickup(invSlot, click.Button);
                }
                else if (click.Mode == 1 && click.Button == 0)
                {
                    changed = lease.Inventory.ShiftMove(invSlot);
                }
                else
                {
                    changed = false;
                }
                if (changed) AdvanceInventoryLocked(lease);
                return changed;
            }
        }

        internal static bool HandleContainerClose(RpgLease lease)
        {
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease) || lease.Inventory == null || lease.TownBusy || lease.TownBlocked)
                    return false;
                bool changed = ReturnCursorToInventoryOrPendingLocked(lease);
                return changed;
            }
        }

        private static bool ReturnCursorToInventoryOrPendingLocked(RpgLease lease)
        {
            if (lease == null || lease.Inventory == null) return false;
            if (lease.Inventory.Cursor == null) return false;
            if (lease.Inventory.TryReturnCursor())
            {
                AdvanceInventoryLocked(lease);
                return true;
            }
            if (lease.PendingRewards == null) lease.PendingRewards = new List<RpgStack>();
            if (lease.PendingRewards.Count >= MaxPendingStacks)
            {
                Main.Log("[rpg] pending reward queue full; cursor kept for player=" + lease.PlayerKey);
                return false;
            }
            RpgStack stack;
            if (!lease.Inventory.TryTakeCursor(out stack) || stack == null) return false;
            lease.PendingRewards.Add(new RpgStack(stack.Key, stack.Count));
            AdvanceInventoryLocked(lease);
            return true;
        }

        /// <summary>死亡/断线/换图时把光标收回背包，装不下则转入有上限的待领列表。</summary>
        internal static void ReturnCursorOnLifecycleLocked(RpgLease lease)
        {
            ReturnCursorToInventoryOrPendingLocked(lease);
        }

        internal static bool SetSelectedHotbar(RpgLease lease, int slot)
        {
            if (slot < 0 || slot > 8) return false;
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease) || !lease.Started || lease.LifeState != RpgLifeState.Alive)
                    return false;
                if (lease.SelectedHotbar != slot)
                {
                    lease.SelectedHotbar = slot;
                    if (lease.Profile != null) lease.Profile.SelectedHotbar = slot;
                    lease.Dirty = true;
                }
                return true;
            }
        }

        /// <summary>当前主手是否拿着 RPG 指南成书；只读，不消费用物队列。</summary>
        internal static bool IsHeldGuideBook(RpgLease lease)
        {
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease) || !lease.Started ||
                    lease.LifeState != RpgLifeState.Alive || lease.Inventory == null)
                {
                    return false;
                }
                RpgStack held = lease.Inventory.GetSlot(RpgInventory.MainSlotCount + lease.SelectedHotbar);
                return held != null && held.Key == RpgTownRules.ItemGuide;
            }
        }

        internal static void RequestUseItem(RpgLease lease, int hand)
        {
            if (hand != 0) return;       // P2 只接主手；副手 45 不参与玩法
            lock (Gate)
            {
                if (!IsCurrentLeaseLocked(lease) || !lease.Started || lease.LifeState != RpgLifeState.Alive ||
                    lease.TownBusy || lease.TownBlocked)
                    return;
                if (lease.PendingUseItemIntents < 4) lease.PendingUseItemIntents++;
            }
        }

        private static void TickInventoryUseLocked(RpgLease lease)
        {
            if (lease.TownBusy || lease.TownBlocked)
            {
                // 候选写盘/保存失败暂停期间，丢弃此前已排队的用物意图，避免饥饿/血量/物品越过事务。
                lease.PendingUseItemIntents = 0;
                return;
            }
            if (lease.PendingUseItemIntents <= 0) return;
            lease.PendingUseItemIntents = 0;
            if (lease.Inventory == null || lease.Avatar == null || lease.Avatar.Actor == null) return;
            long now = WbClock.Ms;
            if (now - lease.LastItemUseMs < ItemUseCooldownMs) return;
            lease.LastItemUseMs = now;

            int invSlot = RpgInventory.MainSlotCount + lease.SelectedHotbar;   // hotbar 27..35
            RpgStack held = lease.Inventory.GetSlot(invSlot);
            if (held == null) return;
            RpgTownRules.ItemDefinition def;
            if (!RpgTownRules.TryGetItem(held.Key, out def)) return;

            if (def.Category == RpgTownRules.ItemCategory.Medical)
            {
                if (def.HealBasisPoints <= 0 || lease.Avatar.Hp >= lease.Avatar.MaxHp) return;
                if (!lease.Inventory.TryRemoveFromSlot(invSlot, 1)) return;
                lease.Avatar.Actor.restoreHealthPercent(def.HealBasisPoints / 10000f);
                lease.Hp = lease.Avatar.Hp;
                lease.Profile.HealthRatio = lease.Avatar.HealthRatio;
                AdvanceInventoryLocked(lease);
            }
            else if (def.Category == RpgTownRules.ItemCategory.Food)
            {
                if (lease.Profile.Food >= 20 || def.FoodPoints <= 0) return;
                if (!lease.Inventory.TryRemoveFromSlot(invSlot, 1)) return;
                lease.Profile.Food = Math.Min(20, lease.Profile.Food + def.FoodPoints);
                AdvanceInventoryLocked(lease);
            }
        }

        private static float HeldWeaponDamageLocked(RpgLease lease)
        {
            if (lease == null || lease.Inventory == null) return 12f;
            RpgStack held = lease.Inventory.GetSlot(RpgInventory.MainSlotCount + lease.SelectedHotbar);
            RpgTownRules.ItemDefinition def;
            if (held != null && RpgTownRules.TryGetItem(held.Key, out def) &&
                def.Category == RpgTownRules.ItemCategory.Weapon && def.WeaponDamage > 0)
                return def.WeaponDamage;
            return 12f;
        }

        private static bool BuildInventorySnapshotLocked(RpgLease lease, out int stateId, out long revision,
            out List<McRpgStack> items, out McRpgStack carried, out int selectedHotbar)
        {
            stateId = lease != null ? lease.InventoryStateId : 0;
            revision = lease != null ? lease.InventoryRevision : 0L;
            selectedHotbar = lease != null ? lease.SelectedHotbar : 0;
            items = new List<McRpgStack>(InventoryMenuSlots);
            for (int i = 0; i < InventoryMenuSlots; i++) items.Add(McRpgStack.Empty);
            carried = McRpgStack.Empty;
            if (lease == null || lease.Inventory == null) return false;

            for (int i = 0; i < RpgInventory.SlotCount; i++)
            {
                RpgStack s = lease.Inventory.GetSlot(i);
                if (s == null) continue;
                McRpgStack wire = ToWireStack(lease, s);
                if (!wire.IsEmpty) items[i + 9] = wire;
            }
            RpgStack cursor = lease.Inventory.Cursor;
            if (cursor != null)
            {
                McRpgStack wire = ToWireStack(lease, cursor);
                if (!wire.IsEmpty) carried = wire;
            }
            return true;
        }

        private static McRpgStack ToWireStack(RpgLease lease, RpgStack s)
        {
            if (s == null) return McRpgStack.Empty;
            int id = ItemIdFor(s.Key);
            if (id <= 0) return McRpgStack.Empty;
            var wire = new McRpgStack(id, s.Count);
            wire.IsGuideBook = s.Key == RpgTownRules.ItemGuide;
            if (s.Key == RpgTownRules.ItemCompass)
            {
                wire.IsRpgCompass = true;
                wire.CompassHasTarget = lease != null && lease.CompassHasTarget;
                wire.CompassTargetX = lease != null ? lease.CompassTargetBlockX : 0;
                wire.CompassTargetY = lease != null ? lease.CompassTargetBlockY : 64;
                wire.CompassTargetZ = lease != null ? lease.CompassTargetBlockZ : 0;
                wire.CompassModeLabel = lease != null ? lease.CompassModeLabel : null;
                wire.CompassTargetLabel = lease != null ? lease.CompassTargetLabel : null;
            }
            return wire;
        }

        internal static bool TryGetInventorySnapshot(RpgLease lease, out int stateId, out long revision,
            out List<McRpgStack> items, out McRpgStack carried, out int selectedHotbar)
        {
            lock (Gate)
            {
                RpgLease current;
                if (lease == null || lease.Closed || !Leases.TryGetValue(lease.PlayerKey, out current) ||
                    !ReferenceEquals(current, lease) || current.Inventory == null)
                {
                    stateId = 0;
                    revision = 0L;
                    items = null;
                    carried = McRpgStack.Empty;
                    selectedHotbar = 0;
                    return false;
                }
                return BuildInventorySnapshotLocked(lease, out stateId, out revision, out items, out carried,
                    out selectedHotbar);
            }
        }

        internal static int PendingRewardCount(RpgLease lease)
        {
            lock (Gate) return lease != null && lease.PendingRewards != null ? lease.PendingRewards.Count : 0;
        }
    }
}
