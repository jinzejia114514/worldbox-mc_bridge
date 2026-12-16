using System;
using System.Collections.Generic;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// 可持久化的背包堆叠。空堆叠用 null 表示，不构造 Count 为 0 的对象。
    /// 该类型只描述一个 key 和数量，不携带物品属性或显示信息。
    /// </summary>
    public sealed class RpgStack
    {
        public string Key { get; set; }
        public int Count { get; set; }

        public RpgStack()
        {
        }

        public RpgStack(string key, int count)
        {
            Key = key;
            Count = count;
        }
    }

    /// <summary>
    /// 纯 36 格背包规则：0–26 为主包，27–35 为快捷栏，另有一个光标堆叠。
    /// 不处理 Java 包号、窗口状态或 Unity 对象。
    ///
    /// 所有槽位与光标都满足：非空时 Key 非空白，1 &lt;= Count &lt;= 该 Key 的最大堆叠数。
    /// 光标为空时 LastSource 必为 NoSlot；光标非空时 LastSource 为 NoSlot 或有效槽位。
    /// </summary>
    internal sealed class RpgInventory
    {
        public const int SlotCount = 36;
        public const int MainSlotCount = 27;
        public const int HotbarSlotCount = SlotCount - MainSlotCount;
        public const int NoSlot = -1;
        public const int DefaultMaxStack = 64;

        private readonly RpgStack[] _slots = new RpgStack[SlotCount];
        private readonly Func<string, int> _maxStackOf;
        private RpgStack _cursor;
        private int _lastSource = NoSlot;

        public RpgInventory()
        {
            _maxStackOf = null;
        }

        /// <summary>
        /// maxStackOf 按 Key 返回最大堆叠数；结果会夹到 1..64。传 null 时全部按 64 处理。
        /// </summary>
        public RpgInventory(Func<string, int> maxStackOf)
        {
            _maxStackOf = maxStackOf;
        }

        private RpgInventory(RpgInventory other)
        {
            _maxStackOf = other._maxStackOf;
            for (int i = 0; i < SlotCount; i++)
                _slots[i] = CloneStack(other._slots[i]);
            _cursor = CloneStack(other._cursor);
            _lastSource = other._lastSource;
        }

        /// <summary>光标最后一个来源槽位；没有来源或光标为空时为 NoSlot。</summary>
        public int LastSource
        {
            get { return _lastSource; }
        }

        /// <summary>光标堆叠的副本；光标为空时为 null。</summary>
        public RpgStack Cursor
        {
            get { return CloneStack(_cursor); }
        }

        /// <summary>返回指定槽位的副本；越界或空槽返回 null。</summary>
        public RpgStack GetSlot(int slot)
        {
            if (slot < 0 || slot >= SlotCount) return null;
            return CloneStack(_slots[slot]);
        }

        /// <summary>返回 36 个槽位的深拷贝，空槽为 null。</summary>
        public RpgStack[] SnapshotSlots()
        {
            RpgStack[] copy = new RpgStack[SlotCount];
            for (int i = 0; i < SlotCount; i++)
                copy[i] = CloneStack(_slots[i]);
            return copy;
        }

        /// <summary>深拷贝背包、光标与来源；交易可先修改副本，全部成功后再替换原对象。</summary>
        public RpgInventory Clone()
        {
            return new RpgInventory(this);
        }

        /// <summary>
        /// 权威 PICKUP。button=0 为左键，button=1 为右键；其它按钮、越界槽位或无效果操作返回 false。
        /// 光标为空：拿起整堆（左）或上半堆（右，数量向上取整）。
        /// 槽位为空：放入整堆/上限内尽可能多（左）或 1 个（右）。
        /// 同 Key：合并整堆/上限内尽可能多（左）或 1 个（右）。
        /// 异 Key：光标数量不超过其最大堆叠时互换，否则不变。
        /// </summary>
        public bool Pickup(int slot, int button)
        {
            if (slot < 0 || slot >= SlotCount || (button != 0 && button != 1))
                return false;

            bool rightClick = button == 1;
            RpgStack slotStack = _slots[slot];
            RpgStack cursor = _cursor;

            if (cursor == null)
            {
                if (slotStack == null)
                    return false;

                if (!rightClick)
                {
                    _cursor = slotStack;
                    _slots[slot] = null;
                }
                else
                {
                    int take = (slotStack.Count + 1) / 2;
                    _cursor = new RpgStack(slotStack.Key, take);
                    if (take == slotStack.Count)
                        _slots[slot] = null;
                    else
                        slotStack.Count -= take;
                }
                _lastSource = slot;
                return true;
            }

            int cursorLimit = StackLimit(cursor.Key);

            if (slotStack == null)
            {
                int place = rightClick ? 1 : cursor.Count;
                if (place > cursorLimit) place = cursorLimit;
                if (place <= 0) return false;

                _slots[slot] = new RpgStack(cursor.Key, place);
                if (cursor.Count == place)
                {
                    _cursor = null;
                    _lastSource = NoSlot;
                }
                else
                {
                    cursor.Count -= place;
                }
                return true;
            }

            if (SameKey(slotStack, cursor.Key))
            {
                int room = cursorLimit - slotStack.Count;
                if (room <= 0) return false;

                int place = rightClick ? 1 : cursor.Count;
                if (place > room) place = room;
                slotStack.Count += place;
                if (cursor.Count == place)
                {
                    _cursor = null;
                    _lastSource = NoSlot;
                }
                else
                {
                    cursor.Count -= place;
                }
                return true;
            }

            // 原版只在光标本身不超过单个槽位的堆叠上限时交换；有效状态始终满足该条件。
            if (cursor.Count > cursorLimit)
                return false;

            _slots[slot] = cursor;
            _cursor = slotStack;
            _lastSource = slot;
            return true;
        }

        /// <summary>
        /// 权威 QUICK_MOVE，只在主包与快捷栏之间移动。
        /// 主包槽位移到 27–35，快捷栏槽位移到 0–26。
        /// 与原版一致：先按目标区顺序合并同类堆，再按顺序填空槽；空间不足时只移动放得下的部分，
        /// 余量留在源槽。空槽、越界或目标区完全无空间时返回 false 且不改动。
        /// 光标与 LastSource 不受影响。
        /// </summary>
        public bool ShiftMove(int slot)
        {
            if (slot < 0 || slot >= SlotCount || _slots[slot] == null)
                return false;

            RpgStack moving = _slots[slot];
            int destStart;
            int destEnd;
            if (slot < MainSlotCount)
            {
                destStart = MainSlotCount;
                destEnd = SlotCount;
            }
            else
            {
                destStart = 0;
                destEnd = MainSlotCount;
            }

            int limit = StackLimit(moving.Key);
            bool moved = false;

            for (int i = destStart; i < destEnd && moving.Count > 0; i++)
            {
                RpgStack dest = _slots[i];
                if (!SameKey(dest, moving.Key)) continue;

                int room = limit - dest.Count;
                if (room <= 0) continue;

                int take = Math.Min(room, moving.Count);
                dest.Count += take;
                moving.Count -= take;
                moved = true;
            }

            for (int i = destStart; i < destEnd && moving.Count > 0; i++)
            {
                if (_slots[i] != null) continue;

                int take = Math.Min(limit, moving.Count);
                _slots[i] = new RpgStack(moving.Key, take);
                moving.Count -= take;
                moved = true;
            }

            if (moving.Count == 0)
                _slots[slot] = null;

            return moved;
        }

        /// <summary>按 Key 全量加入；空间不足、非法 Key 或 count 非正时返回 false 且不做任何改动。</summary>
        public bool TryAdd(RpgStack stack)
        {
            return stack != null && TryAdd(stack.Key, stack.Count);
        }

        /// <summary>
        /// 按 Key 全量加入。先合并 0–35 中已有的同类堆，再按顺序使用空槽。
        /// 先核对总容量，空间不足时返回 false 且槽位完全不变。
        /// </summary>
        public bool TryAdd(string key, int count)
        {
            if (!IsUsableKey(key) || count <= 0)
                return false;

            int limit = StackLimit(key);
            long room = 0;
            for (int i = 0; i < SlotCount; i++)
            {
                RpgStack stack = _slots[i];
                if (stack == null)
                    room += limit;
                else if (SameKey(stack, key))
                {
                    int free = limit - stack.Count;
                    if (free > 0) room += free;
                }
                if (room >= count) break;
            }
            if (room < count)
                return false;

            int remaining = count;
            for (int i = 0; i < SlotCount && remaining > 0; i++)
            {
                RpgStack stack = _slots[i];
                if (!SameKey(stack, key)) continue;

                int free = limit - stack.Count;
                if (free <= 0) continue;

                int take = Math.Min(free, remaining);
                stack.Count += take;
                remaining -= take;
            }

            for (int i = 0; i < SlotCount && remaining > 0; i++)
            {
                if (_slots[i] != null) continue;

                int take = Math.Min(limit, remaining);
                _slots[i] = new RpgStack(key, take);
                remaining -= take;
            }

            return remaining == 0;
        }

        /// <summary>
        /// 按 Key 全量扣除。按 0–35 顺序扣，空间不足时返回 false 且任何槽位都不改动。
        /// </summary>
        public bool TryRemove(string key, int count)
        {
            if (!IsUsableKey(key) || count <= 0)
                return false;

            long total = 0;
            for (int i = 0; i < SlotCount; i++)
            {
                if (SameKey(_slots[i], key))
                    total += _slots[i].Count;
            }
            if (total < count)
                return false;

            int remaining = count;
            for (int i = 0; i < SlotCount && remaining > 0; i++)
            {
                RpgStack stack = _slots[i];
                if (!SameKey(stack, key)) continue;

                int take = Math.Min(stack.Count, remaining);
                stack.Count -= take;
                remaining -= take;
                if (stack.Count == 0)
                    _slots[i] = null;
            }

            return true;
        }

        /// <summary>只统计 36 个槽位，不含光标；非法 Key 返回 0。</summary>
        public int Count(string key)
        {
            return Count(key, false);
        }

        /// <summary>按 Key 统计数量，可选择是否把光标堆叠也计入。</summary>
        public int Count(string key, bool includeCursor)
        {
            if (!IsUsableKey(key)) return 0;

            int total = 0;
            for (int i = 0; i < SlotCount; i++)
            {
                if (SameKey(_slots[i], key))
                    total += _slots[i].Count;
            }
            if (includeCursor && SameKey(_cursor, key))
                total += _cursor.Count;
            return total;
        }

        /// <summary>
        /// 把整个光标放回背包，全成或全不成。
        /// 顺序：优先 LastSource（空槽放入或同类合并；异类跳过），再合并其它同类堆，
        /// 最后按 0–35 顺序使用空槽。成功后光标为空、LastSource=NoSlot。
        /// 光标原本为空时返回 true。容量不足时返回 false，光标和所有槽位保持原样。
        /// </summary>
        public bool TryReturnCursor()
        {
            if (_cursor == null)
            {
                _lastSource = NoSlot;
                return true;
            }

            RpgStack cursor = _cursor;
            int limit = StackLimit(cursor.Key);
            long room = 0;
            for (int i = 0; i < SlotCount; i++)
            {
                RpgStack stack = _slots[i];
                if (stack == null)
                    room += limit;
                else if (SameKey(stack, cursor.Key))
                {
                    int free = limit - stack.Count;
                    if (free > 0) room += free;
                }
                if (room >= cursor.Count) break;
            }
            if (room < cursor.Count)
                return false;

            int remaining = cursor.Count;
            int preferred = _lastSource;

            if (preferred >= 0 && preferred < SlotCount)
                remaining = FillSlot(preferred, cursor.Key, remaining, limit);

            for (int i = 0; i < SlotCount && remaining > 0; i++)
            {
                if (i == preferred || !SameKey(_slots[i], cursor.Key)) continue;
                remaining = FillSlot(i, cursor.Key, remaining, limit);
            }

            for (int i = 0; i < SlotCount && remaining > 0; i++)
            {
                if (i == preferred || _slots[i] != null) continue;
                remaining = FillSlot(i, cursor.Key, remaining, limit);
            }

            // 上面的容量预检已按同一个 limit 统计所有可写槽位，remaining 必为 0。
            _cursor = null;
            _lastSource = NoSlot;
            return true;
        }

        /// <summary>
        /// 从指定槽位原子扣除 count 个物品：仅当槽位有效、count 为正且槽内堆叠足够时执行。
        /// 扣到 0 时置为 null；任何条件不满足均返回 false 且不做改动。不触碰光标与 LastSource。
        /// </summary>
        public bool TryRemoveFromSlot(int slot, int count)
        {
            if (slot < 0 || slot >= SlotCount || count <= 0)
                return false;

            RpgStack stack = _slots[slot];
            if (stack == null || stack.Count < count)
                return false;

            if (stack.Count == count)
                _slots[slot] = null;
            else
                stack.Count -= count;
            return true;
        }

        /// <summary>
        /// 取出整个光标并清空内部光标与 LastSource，不修改任何槽位，供满包时转入待领列表。
        /// 光标为空时返回 false、cursor 为 null，且不改 LastSource；非空时返回 true 和独立深拷贝。
        /// 重复调用返回 false，不会重复取得物品。
        /// </summary>
        public bool TryTakeCursor(out RpgStack cursor)
        {
            if (_cursor == null)
            {
                cursor = null;
                return false;
            }

            cursor = new RpgStack(_cursor.Key, _cursor.Count);
            _cursor = null;
            _lastSource = NoSlot;
            return true;
        }

        /// <summary>
        /// 从持久化快照恢复。slots 必须恰有 36 项，null 表示空槽；非空堆叠须有非空白 Key 且
        /// 1 &lt;= Count &lt;= 最大堆叠。校验失败返回 false，inventory 为 null。
        /// 输入对象只被读取，保存进背包的是深拷贝；恢复后的 LastSource 为 NoSlot。
        /// </summary>
        public static bool TryRestore(
            IList<RpgStack> slots,
            RpgStack cursor,
            Func<string, int> maxStackOf,
            out RpgInventory inventory)
        {
            inventory = null;
            if (slots == null || slots.Count != SlotCount)
                return false;

            RpgInventory result = new RpgInventory(maxStackOf);
            for (int i = 0; i < SlotCount; i++)
            {
                RpgStack source = slots[i];
                if (source == null) continue;
                if (!IsUsableKey(source.Key)) return false;

                int limit = result.StackLimit(source.Key);
                if (source.Count <= 0 || source.Count > limit) return false;
                result._slots[i] = new RpgStack(source.Key, source.Count);
            }

            if (cursor != null)
            {
                if (!IsUsableKey(cursor.Key)) return false;

                int limit = result.StackLimit(cursor.Key);
                if (cursor.Count <= 0 || cursor.Count > limit) return false;
                result._cursor = new RpgStack(cursor.Key, cursor.Count);
                result._lastSource = NoSlot;
            }

            inventory = result;
            return true;
        }

        /// <summary>把 remaining 个物品尽量填入一个槽位：空槽新建，同类堆合并，异类或已满则跳过。</summary>
        private int FillSlot(int slot, string key, int remaining, int limit)
        {
            RpgStack stack = _slots[slot];
            if (stack == null)
            {
                int take = Math.Min(limit, remaining);
                _slots[slot] = new RpgStack(key, take);
                return remaining - take;
            }

            if (!SameKey(stack, key))
                return remaining;

            int room = limit - stack.Count;
            if (room <= 0)
                return remaining;

            int put = Math.Min(room, remaining);
            stack.Count += put;
            return remaining - put;
        }

        private int StackLimit(string key)
        {
            int limit = _maxStackOf == null ? DefaultMaxStack : _maxStackOf(key);
            if (limit < 1) return 1;
            if (limit > DefaultMaxStack) return DefaultMaxStack;
            return limit;
        }

        private static bool IsUsableKey(string key)
        {
            return !string.IsNullOrWhiteSpace(key);
        }

        private static bool SameKey(RpgStack stack, string key)
        {
            return stack != null && string.Equals(stack.Key, key, StringComparison.Ordinal);
        }

        private static RpgStack CloneStack(RpgStack stack)
        {
            return stack == null ? null : new RpgStack(stack.Key, stack.Count);
        }
    }
}
