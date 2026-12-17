using System;
using System.Collections.Generic;
using System.IO;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// 1.21.1（协议 767）Slot 的纯网络值。只保留物品注册表 id 与数量；
    /// 组件补丁仅在校验时解析，不进入主 RPG 规则层。
    /// </summary>
    internal struct McRpgStack
    {
        public int ItemId;
        public int Count;
        // 仅 RPG 指南针使用；其他物品保持默认值，线格式仍是不带组件补丁的普通物品。
        public bool IsRpgCompass;
        public bool IsGuideBook;
        public bool CompassHasTarget;
        public int CompassTargetX;
        public int CompassTargetY;
        public int CompassTargetZ;
        public string CompassModeLabel;
        public string CompassTargetLabel;

        public McRpgStack(int itemId, int count)
        {
            ItemId = itemId;
            Count = count;
            IsRpgCompass = false;
            CompassHasTarget = false;
            CompassTargetX = 0;
            CompassTargetY = 0;
            CompassTargetZ = 0;
            CompassModeLabel = null;
            CompassTargetLabel = null;
        }

        /// <summary>default(McRpgStack) 或 Count=0 均为空栈。</summary>
        public bool IsEmpty { get { return Count <= 0; } }

        public static McRpgStack Empty { get { return default(McRpgStack); } }
    }

    /// <summary>
    /// serverbound container_click 的已校验网络字段。客户端随包携带的 changedSlots
    /// 与光标栈会被完整读取以定位包尾，但在本层直接丢弃，绝不作为库存真值。
    /// </summary>
    internal struct McRpgClick
    {
        public int ContainerId;
        public int StateId;
        public int Slot;
        public int Button;
        public int Mode;
    }

    /// <summary>
    /// Java 1.21.1（协议 767）RPG 库存线格式。这里的读取/写入方法只处理
    /// “去掉帧长度和包 id 后的包体”，不连接会话、不修改世界：
    ///
    ///   clientbound container_set_content (play id 19)
    ///   clientbound container_set_slot    (play id 21)
    ///   serverbound container_click       (play id 14)
    ///
    /// 出站调用方式：
    ///   McWire.Send(s, McWire.Frame(McRpgInventoryWire.PlayContainerSetContent,
    ///       b => McRpgInventoryWire.WriteContent(b, ...)));
    ///
    /// 入站由上层读帧并核对包 id=14 后调用 TryReadClick(body, out click)。
    /// 若返回 false，上层应忽略该预测并发送权威 container_set_content 纠正。
    ///
    /// 物品组件口径：写路径一期只写空组件补丁（added=0, removed=0）。
    /// 读路径完整校验所有 vanilla 组件类型编号（0..56）；added 补丁中明确实现
    /// 常见显示/战斗/容器组件的完整线格式，未知或未实现的组件直接失败，绝不猜测跳过。
    /// </summary>
    internal static class McRpgInventoryWire
    {
        // play 包 id，按 1.21.1 原版包表核对（也见 ../_projects/ferrumc/assets/data/packets.json）。
        public const int ServerboundContainerClick = 14;
        public const int PlayContainerSetContent = 19;
        public const int PlayContainerSetSlot = 21;

        /// <summary>Vanilla 1.21.1 item 注册表共 1333 项，id 0 是 minecraft:air。</summary>
        public const int VanillaItemCount = 1333;
        /// <summary>Vanilla 1.21.1 data_component_type 注册表共 57 项，id 0..56。</summary>
        public const int VanillaComponentTypeCount = 57;
        /// <summary>1.21.1 ItemStack codec 允许的最大数量（max_stack_size 最大 99）。</summary>
        public const int MaxItemCount = 99;
        /// <summary>minecraft:compass 的 1.21.1 物品注册表 id。</summary>
        public const int CompassItemId = 928;
        private const int ComponentCustomName = 5;
        private const int ComponentLore = 7;
        private const int ComponentLodestoneTracker = 44;
        /// <summary>ServerboundContainerClickPacket.SLOTS_STREAM_CODEC 的上限。</summary>
        public const int MaxChangedSlots = 128;

        private const int MaxPatchComponentsPerSide = 128;
        private const int MaxNestedStacks = 1024;
        private const int MaxStackNestingDepth = 16;
        private const int MaxNbtBytes = 2097152; // 原版 NbtAccounter.create(2097152L)
        private const int MaxNbtDepth = 128;
        private const int MaxNbtNodes = 65536;
        private const int MaxNbtListLength = 65536;

        /// <summary>
        /// 读取 serverbound container_click 包体并校验其完整消费。失败时 click 为 default。
        /// 预测 changedSlots/carriedItem 只做有界解析，不写入返回值，不可作为服务端库存依据。
        /// </summary>
        public static bool TryReadClick(Stream stream, out McRpgClick click)
        {
            string error;
            return TryReadClick(stream, out click, out error);
        }

        /// <summary>同 TryReadClick，另返回失败原因，便于主适配层记录并触发全量纠正。</summary>
        public static bool TryReadClick(Stream stream, out McRpgClick click, out string error)
        {
            click = default(McRpgClick);
            error = null;
            if (stream == null)
            {
                error = "stream is null";
                return false;
            }

            try
            {
                var r = new Reader(stream);
                int containerId = r.ReadI8();
                int stateId = r.ReadVarInt();
                int slot = r.ReadI16();
                int button = r.ReadI8();
                int mode = r.ReadVarInt();
                if (mode < 0 || mode > 6)
                {
                    throw new InvalidDataException("invalid ClickType mode " + mode);
                }

                int changedCount = r.ReadCount(MaxChangedSlots, "changedSlots");
                for (int i = 0; i < changedCount; i++)
                {
                    r.ReadI16(); // changed slot index: signed short on the wire
                    r.SkipStack(true, 0); // client prediction: parsed to the end, never trusted
                }
                r.SkipStack(true, 0); // carriedItem (cursor prediction)

                if (stream.CanSeek && stream.Position != stream.Length)
                {
                    throw new InvalidDataException(
                        "trailing bytes after container_click: " + (stream.Length - stream.Position));
                }

                click = new McRpgClick
                {
                    ContainerId = containerId,
                    StateId = stateId,
                    Slot = slot,
                    Button = button,
                    Mode = mode
                };
                return true;
            }
            catch (InvalidDataException ex)
            {
                error = ex.Message;
                return false;
            }
            catch (EndOfStreamException ex)
            {
                error = ex.Message;
                return false;
            }
            catch (IOException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 写 clientbound container_set_content 包体（play id 19）。
        /// containerId 在 1.21.1 用无符号字节（writeByte / readUnsignedByte），
        /// 因而这里只接受 0..255；-1/-2 等负容器号只属于 container_set_slot。
        /// 所有物品按 OPTIONAL_STREAM_CODEC 写：空栈写一个 VarInt 0；非空写
        /// VarInt count + VarInt itemId + VarInt added=0 + VarInt removed=0。
        /// </summary>
        public static void WriteContent(
            Stream stream,
            int containerId,
            int stateId,
            IReadOnlyList<McRpgStack> items,
            McRpgStack carried)
        {
            if (stream == null)
            {
                throw new ArgumentNullException("stream");
            }
            if (containerId < 0 || containerId > 255)
            {
                throw new ArgumentOutOfRangeException("containerId", "container_set_content containerId is an unsigned byte (0..255)");
            }
            if (items == null)
            {
                throw new ArgumentNullException("items");
            }

            stream.WriteByte((byte)containerId);
            McWire.WriteVarInt(stream, stateId);
            McWire.WriteVarInt(stream, items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                WriteStack(stream, items[i]);
            }
            WriteStack(stream, carried);
        }

        /// <summary>
        /// 写 clientbound container_set_slot 包体（play id 21）。
        /// 1.21.1 该包的 containerId 是有符号 byte，可写 -1（CARRIED_ITEM）或
        /// -2（PLAYER_INVENTORY）；slot 是有符号 i16。
        /// </summary>
        public static void WriteSlot(
            Stream stream,
            int containerId,
            int stateId,
            int slot,
            McRpgStack stack)
        {
            if (stream == null)
            {
                throw new ArgumentNullException("stream");
            }
            if (containerId < sbyte.MinValue || containerId > sbyte.MaxValue)
            {
                throw new ArgumentOutOfRangeException("containerId", "container_set_slot containerId is a signed byte (-128..127)");
            }
            if (slot < short.MinValue || slot > short.MaxValue)
            {
                throw new ArgumentOutOfRangeException("slot", "slot is a signed short");
            }

            stream.WriteByte(unchecked((byte)(sbyte)containerId));
            McWire.WriteVarInt(stream, stateId);
            WriteInt16(stream, slot);
            WriteStack(stream, stack);
        }

        /// <summary>
        /// 写一个 OPTIONAL_STREAM_CODEC Slot。一期不主动写任何数据组件：
        /// 非空物品固定写 addedComponentCount=0、removedComponentCount=0。
        /// </summary>
        public static void WriteStack(Stream stream, McRpgStack stack)
        {
            if (stream == null)
            {
                throw new ArgumentNullException("stream");
            }
            if (stack.Count < 0 || stack.Count > MaxItemCount)
            {
                throw new ArgumentOutOfRangeException("stack", "item count must be 0..99");
            }
            if (stack.Count == 0)
            {
                McWire.WriteVarInt(stream, 0);
                return;
            }
            if (stack.ItemId <= 0 || stack.ItemId >= VanillaItemCount)
            {
                throw new ArgumentOutOfRangeException("stack", "item id must be a non-air vanilla 1.21.1 registry id (1..1332)");
            }

            McWire.WriteVarInt(stream, stack.Count);
            McWire.WriteVarInt(stream, stack.ItemId);
            bool compass = stack.IsRpgCompass && stack.ItemId == CompassItemId;
            bool guide = stack.IsGuideBook && stack.ItemId == 1092;
            McWire.WriteVarInt(stream, compass ? 3 : (guide ? 1 : 0)); // added component count
            McWire.WriteVarInt(stream, 0); // removed component count
            if (compass) WriteCompassComponents(stream, stack);
            else if (guide) WriteGuideComponents(stream);
        }

        /// <summary>
        /// RPG 指南针的展示组件：自定义名字、两行 lore、以及用真实客户端指南针渲染逻辑指向目标的
        /// lodestone_tracker。这个补丁只由 RPG 背包快照写入，正常模式物品栈不经过这里。
        /// </summary>
        /// <summary>成书内容组件 written_book_content(id=34)。</summary>
        private static void WriteGuideComponents(Stream stream)
        {
            McWire.WriteVarInt(stream, 34);
            McWire.WriteString(stream, "WorldBox 冒险指南");
            stream.WriteByte(0); // Filterable filtered absent
            McWire.WriteString(stream, "WorldBox");
            McWire.WriteVarInt(stream, 0); // generation
            string[] pages =
            {
                "欢迎来到 WorldBox！\n右键成年居民打开对话：接委托、交任务、打开交易框。\n左键可攻击居民和怪物。",
                "采集：左键砍树得木材，挖石头得石料，挖矿物得矿石；左键小麦可直接收割并进背包。\n按 E 查看背包，指南针可切换营地和任务方向。",
                "交易：右键居民点“买卖”，打开原版交易框。\n6 小麦换 1 面包；木材可换木斧、木锹、木镐；木材加石料换石质工具；木材加矿石换铁质工具。",
                "任务：居民处可接巡街、盗匪、哨塔、采集任务。接到后按提示完成，回本城任意居民交付领取金币和经验。\n血量、饥饿、金币会在 TAB 和动作栏显示。"
            };
            McWire.WriteVarInt(stream, pages.Length);
            for (int i = 0; i < pages.Length; i++)
            {
                McRpgTextWire.WriteRichComponent(stream, new[] { new RpgChatPart(pages[i], "black") });
                stream.WriteByte(0); // Filterable filtered absent
            }
            stream.WriteByte(1); // resolved
        }

        private static void WriteCompassComponents(Stream stream, McRpgStack stack)
        {
            McWire.WriteVarInt(stream, ComponentCustomName);
            McRpgTextWire.WriteRichComponent(stream, new[]
            {
                new RpgChatPart("冒险指南针", "aqua", true)
            });

            McWire.WriteVarInt(stream, ComponentLore);
            string mode = string.IsNullOrEmpty(stack.CompassModeLabel) ? "营地" : stack.CompassModeLabel;
            string targetLabel = string.IsNullOrEmpty(stack.CompassTargetLabel) ? "未找到目标" : stack.CompassTargetLabel;
            string target = stack.CompassHasTarget
                ? targetLabel + " (" + stack.CompassTargetX + "," + stack.CompassTargetZ + ")"
                : targetLabel;
            McWire.WriteVarInt(stream, 2);
            McRpgTextWire.WriteRichComponent(stream, new[]
            {
                new RpgChatPart("模式：" + mode, "yellow")
            });
            McRpgTextWire.WriteRichComponent(stream, new[]
            {
                new RpgChatPart("目标：" + target, stack.CompassHasTarget ? "aqua" : "gray")
            });

            McWire.WriteVarInt(stream, ComponentLodestoneTracker);
            if (stack.CompassHasTarget)
            {
                stream.WriteByte(1);
                McWire.WriteString(stream, "minecraft:overworld");
                McWire.WriteLong(stream, PackBlockPos(stack.CompassTargetX, stack.CompassTargetY, stack.CompassTargetZ));
            }
            else
            {
                stream.WriteByte(0);
            }
            stream.WriteByte(0); // tracked=false；针仍按目标 GlobalPos 渲染，由服务端权威更新
        }

        private static long PackBlockPos(int x, int y, int z)
        {
            return ((long)(x & 0x3FFFFFF) << 38) | ((long)(z & 0x3FFFFFF) << 12) | (long)(y & 0xFFF);
        }

        private static void WriteInt16(Stream s, int value)
        {
            s.WriteByte((byte)(value >> 8));
            s.WriteByte((byte)value);
        }

        /// <summary>单次包体读取器；包含嵌套 Slot/NBT/集合预算，避免客户端长度字段放大。</summary>
        private sealed class Reader
        {
            private readonly Stream _s;
            private readonly byte[] _scratch = new byte[256];
            private int _nestedStacks;

            public Reader(Stream s)
            {
                _s = s;
            }

            public int ReadU8()
            {
                int b = _s.ReadByte();
                if (b < 0)
                {
                    throw new EndOfStreamException("unexpected end of inventory packet");
                }
                return b;
            }

            public int ReadI8()
            {
                return unchecked((sbyte)ReadU8());
            }

            public int ReadU16()
            {
                int hi = ReadU8();
                int lo = ReadU8();
                return (hi << 8) | lo;
            }

            public int ReadI16()
            {
                return unchecked((short)ReadU16());
            }

            public int ReadI32()
            {
                int b0 = ReadU8();
                int b1 = ReadU8();
                int b2 = ReadU8();
                int b3 = ReadU8();
                return (b0 << 24) | (b1 << 16) | (b2 << 8) | b3;
            }

            public int ReadVarInt()
            {
                int result = 0;
                for (int i = 0; i < 5; i++)
                {
                    int b = ReadU8();
                    result |= (b & 0x7F) << (i * 7);
                    if ((b & 0x80) == 0)
                    {
                        return result;
                    }
                }
                throw new InvalidDataException("VarInt too big");
            }

            public int ReadCount(int max, string field)
            {
                int count = ReadVarInt();
                if (count < 0 || count > max)
                {
                    throw new InvalidDataException(field + " count " + count + " out of range 0.." + max);
                }
                return count;
            }

            public bool ReadBool()
            {
                return ReadU8() != 0;
            }

            public void SkipBytes(int count)
            {
                if (count < 0)
                {
                    throw new InvalidDataException("negative byte count");
                }
                while (count > 0)
                {
                    int want = count < _scratch.Length ? count : _scratch.Length;
                    int got = _s.Read(_scratch, 0, want);
                    if (got <= 0)
                    {
                        throw new EndOfStreamException("unexpected end of inventory packet");
                    }
                    count -= got;
                }
            }

            /// <summary>跳过 ByteBufCodecs.stringUtf8(maxChars)：VarInt 字节长，上限 maxChars*3。</summary>
            public void SkipString(int maxChars)
            {
                int len = ReadVarInt();
                long limit = (long)maxChars * 3L;
                if (len < 0 || (long)len > limit)
                {
                    throw new InvalidDataException("string byte length " + len + " out of range (max " + limit + ")");
                }
                SkipBytes(len);
            }

            public void SkipOptionalString(int maxChars)
            {
                if (ReadBool())
                {
                    SkipString(maxChars);
                }
            }

            public void SkipStack(bool allowEmpty, int depth)
            {
                if (depth > MaxStackNestingDepth)
                {
                    throw new InvalidDataException("nested item stack depth exceeded");
                }
                _nestedStacks++;
                if (_nestedStacks > MaxNestedStacks)
                {
                    throw new InvalidDataException("nested item stack budget exceeded");
                }

                int count = ReadVarInt();
                if (count == 0)
                {
                    if (!allowEmpty)
                    {
                        throw new InvalidDataException("empty stack in non-optional item stack list");
                    }
                    return;
                }
                if (count < 0 || count > MaxItemCount)
                {
                    throw new InvalidDataException("item count " + count + " out of range");
                }

                int itemId = ReadVarInt();
                if (itemId <= 0 || itemId >= VanillaItemCount)
                {
                    throw new InvalidDataException("item id " + itemId + " is not a vanilla 1.21.1 item");
                }

                int added = ReadCount(MaxPatchComponentsPerSide, "added components");
                int removed = ReadCount(MaxPatchComponentsPerSide, "removed components");
                if (added + removed > MaxPatchComponentsPerSide * 2)
                {
                    throw new InvalidDataException("component patch too large");
                }

                for (int i = 0; i < added; i++)
                {
                    int componentId = ReadVarInt();
                    if (componentId < 0 || componentId >= VanillaComponentTypeCount)
                    {
                        throw new InvalidDataException("unknown data component type id " + componentId);
                    }
                    SkipComponentPayload(componentId, depth);
                }

                for (int i = 0; i < removed; i++)
                {
                    int componentId = ReadVarInt();
                    if (componentId < 0 || componentId >= VanillaComponentTypeCount)
                    {
                        throw new InvalidDataException("unknown removed data component type id " + componentId);
                    }
                    // 删除项没有数据载荷，只需消费其类型编号。
                }
            }

            private void SkipComponentPayload(int componentId, int stackDepth)
            {
                switch (componentId)
                {
                    case 0: // custom_data (NBT compound)
                        ReadNbt(true, false);
                        break;
                    case 1: // max_stack_size
                    case 2: // max_damage
                    case 3: // damage
                    case 13: // custom_model_data
                    case 16: // repair_cost
                    case 26: // map_id
                    case 28: // map_post_processing
                    case 41: // ominous_bottle_amplifier
                        ReadVarInt();
                        break;
                    case 4: // unbreakable (showInTooltip bool)
                    case 18: // enchantment_glint_override
                        ReadBool();
                        break;
                    case 5: // custom_name (Component as unnamed NBT)
                    case 6: // item_name
                    case 19: // intangible_projectile (codec fallback NBT)
                    case 27: // map_decorations (codec fallback NBT)
                    case 36: // debug_stick_state (codec fallback NBT)
                    case 43: // recipes (codec fallback NBT)
                    case 55: // lock (codec fallback NBT)
                    case 56: // container_loot (codec fallback NBT)
                        ReadNbt(false, false);
                        break;
                    case 7: // lore: list(256) of Component NBT
                        {
                            int lines = ReadCount(256, "lore");
                            for (int i = 0; i < lines; i++)
                            {
                                ReadNbt(false, false);
                            }
                            break;
                        }
                    case 8: // rarity
                        CheckRange(ReadVarInt(), 0, 3, "rarity");
                        break;
                    case 9: // enchantments
                    case 23: // stored_enchantments
                        SkipEnchantments();
                        ReadBool(); // showInTooltip / showInTooltip
                        break;
                    case 12: // attribute_modifiers
                        {
                            int entries = ReadCount(256, "attribute_modifiers");
                            for (int i = 0; i < entries; i++)
                            {
                                RequireNonNegative(ReadVarInt(), "attribute id");
                                SkipString(32767); // AttributeModifier id (ResourceLocation)
                                SkipBytes(8);      // double amount
                                CheckRange(ReadVarInt(), 0, 2, "attribute operation");
                                CheckRange(ReadVarInt(), 0, 9, "equipment slot group");
                            }
                            ReadBool(); // showInTooltip
                            break;
                        }
                    case 14: // hide_additional_tooltip (unit, no payload)
                    case 15: // hide_tooltip
                    case 17: // creative_slot_lock
                    case 21: // fire_resistant
                        break;
                    case 24: // dyed_color
                        SkipBytes(4); // int rgb
                        ReadBool();   // showInTooltip
                        break;
                    case 25: // map_color
                        SkipBytes(4); // int rgb
                        break;
                    case 29: // charged_projectiles: list of non-optional ItemStack
                    case 30: // bundle_contents: list of non-optional ItemStack
                        {
                            int n = ReadCount(256, "component stack list");
                            for (int i = 0; i < n; i++)
                            {
                                SkipStack(false, stackDepth + 1);
                            }
                            break;
                        }
                    case 32: // suspicious_stew_effects
                        {
                            int n = ReadCount(256, "suspicious_stew_effects");
                            for (int i = 0; i < n; i++)
                            {
                                RequireNonNegative(ReadVarInt(), "mob effect id");
                                ReadVarInt(); // duration
                            }
                            break;
                        }
                    case 33: // writable_book_content
                        {
                            int pages = ReadCount(100, "writable_book pages");
                            for (int i = 0; i < pages; i++)
                            {
                                SkipString(1024);
                                if (ReadBool())
                                {
                                    SkipString(1024);
                                }
                            }
                            break;
                        }
                    case 34: // written_book_content
                        {
                            SkipString(32); // title raw
                            if (ReadBool())
                            {
                                SkipString(32); // title filtered
                            }
                            SkipString(32767); // author
                            CheckRange(ReadVarInt(), 0, 3, "written_book generation");
                            int pages = ReadCount(256, "written_book pages");
                            for (int i = 0; i < pages; i++)
                            {
                                ReadNbt(false, false); // page raw Component
                                if (ReadBool())
                                {
                                    ReadNbt(false, false); // page filtered Component
                                }
                            }
                            ReadBool(); // resolved
                            break;
                        }
                    case 37: // entity_data: CustomData.STREAM_CODEC => compound tag
                    case 38: // bucket_entity_data
                    case 39: // block_entity_data
                        ReadNbt(true, false);
                        break;
                    case 44: // lodestone_tracker
                        if (ReadBool())
                        {
                            SkipString(32767); // dimension ResourceLocation
                            SkipBytes(8);      // packed BlockPos long
                        }
                        ReadBool(); // tracked
                        break;
                    case 45: // firework_explosion
                        SkipFireworkExplosion();
                        break;
                    case 46: // fireworks
                        {
                            ReadVarInt(); // flight_duration
                            int explosions = ReadCount(256, "fireworks explosions");
                            for (int i = 0; i < explosions; i++)
                            {
                                SkipFireworkExplosion();
                            }
                            break;
                        }
                    case 47: // profile (ResolvableProfile.STREAM_CODEC)
                        SkipProfile();
                        break;
                    case 48: // note_block_sound (ResourceLocation string)
                        SkipString(32767);
                        break;
                    case 49: // banner_patterns
                        {
                            int layers = ReadCount(256, "banner_patterns");
                            for (int i = 0; i < layers; i++)
                            {
                                int holder = ReadVarInt();
                                if (holder < 0)
                                {
                                    throw new InvalidDataException("invalid banner pattern holder id");
                                }
                                if (holder == 0)
                                {
                                    // ByteBufCodecs.holder direct branch: BannerPattern.DIRECT_STREAM_CODEC
                                    SkipString(32767); // asset id
                                    SkipString(32767); // translation key
                                }
                                CheckRange(ReadVarInt(), 0, 15, "banner color");
                            }
                            break;
                        }
                    case 50: // base_color
                        CheckRange(ReadVarInt(), 0, 15, "base_color");
                        break;
                    case 51: // pot_decorations
                        {
                            int n = ReadCount(4, "pot_decorations");
                            for (int i = 0; i < n; i++)
                            {
                                int itemId = ReadVarInt();
                                if (itemId < 0 || itemId >= VanillaItemCount)
                                {
                                    throw new InvalidDataException("pot decoration item id " + itemId + " out of range");
                                }
                            }
                            break;
                        }
                    case 52: // container
                        {
                            int n = ReadCount(256, "container");
                            for (int i = 0; i < n; i++)
                            {
                                SkipStack(true, stackDepth + 1);
                            }
                            break;
                        }
                    case 53: // block_state
                        {
                            int n = ReadCount(256, "block_state");
                            for (int i = 0; i < n; i++)
                            {
                                SkipString(32767);
                                SkipString(32767);
                            }
                            break;
                        }
                    case 54: // bees
                        {
                            int n = ReadCount(256, "bees");
                            for (int i = 0; i < n; i++)
                            {
                                ReadNbt(true, false); // Occupant entity data compound
                                ReadVarInt(); // ticksInHive
                                ReadVarInt(); // minTicksInHive
                            }
                            break;
                        }
                    case 10: // can_place_on (AdventureModePredicate / holder-set)
                    case 11: // can_break
                    case 20: // food (recursive MobEffectInstance details)
                    case 22: // tool (HolderSet<Block> rules)
                    case 31: // potion_contents (MobEffectInstance details)
                    case 35: // trim (Holder<TrimMaterial>/<TrimPattern> direct or registry)
                    case 40: // instrument (Holder<Instrument> direct or registry)
                    case 42: // jukebox_playable (EitherHolder<JukeboxSong>)
                        throw new InvalidDataException(
                            "unsupported data component id " + componentId + " (explicit failure; authoritative resync required)");
                    default:
                        throw new InvalidDataException("unknown data component type id " + componentId);
                }
            }

            private void SkipEnchantments()
            {
                int entries = ReadCount(256, "enchantments");
                for (int i = 0; i < entries; i++)
                {
                    RequireNonNegative(ReadVarInt(), "enchantment id");
                    ReadVarInt(); // level
                }
            }

            private void SkipFireworkExplosion()
            {
                CheckRange(ReadVarInt(), 0, 4, "firework shape");
                int colors = ReadCount(256, "firework colors");
                SkipBytes(checked(colors * 4));
                int fadeColors = ReadCount(256, "firework fade colors");
                SkipBytes(checked(fadeColors * 4));
                ReadBool(); // has_trail
                ReadBool(); // has_twinkle
            }

            private void SkipProfile()
            {
                SkipOptionalString(16); // name
                if (ReadBool())
                {
                    SkipBytes(16); // UUID: two big-endian longs
                }
                int props = ReadCount(16, "profile properties");
                for (int i = 0; i < props; i++)
                {
                    SkipString(64);    // property name
                    SkipString(32767); // property value
                    if (ReadBool())
                    {
                        SkipString(1024); // signature
                    }
                }
            }

            private static void RequireNonNegative(int value, string field)
            {
                if (value < 0)
                {
                    throw new InvalidDataException(field + " is negative: " + value);
                }
            }

            private static void CheckRange(int value, int min, int max, string field)
            {
                if (value < min || value > max)
                {
                    throw new InvalidDataException(field + " " + value + " out of range " + min + ".." + max);
                }
            }

            // ------------------------------------------------------------------
            // unnamed network NBT (FriendlyByteBuf.writeAnyTag / readAnyTag)
            // ------------------------------------------------------------------

            /// <summary>
            /// 读一个 anonymousNbt 根标签并完整校验/跳过其载荷。
            /// requireCompound 对应 ByteBufCodecs.COMPOUND_TAG；allowEnd 对应可空 NBT。
            /// </summary>
            public int ReadNbt(bool requireCompound, bool allowEnd)
            {
                int budget = MaxNbtBytes;
                int nodes = 0;
                int rootType = ReadNbtU8(ref budget);
                if (rootType == 0)
                {
                    if (!allowEnd)
                    {
                        throw new InvalidDataException("unexpected NBT End tag");
                    }
                    return 0;
                }
                if (rootType < 1 || rootType > 12)
                {
                    throw new InvalidDataException("invalid NBT root tag type " + rootType);
                }
                if (requireCompound && rootType != 10)
                {
                    throw new InvalidDataException("NBT root must be a compound tag, got type " + rootType);
                }
                SkipNbtPayload(rootType, 0, ref budget, ref nodes);
                return rootType;
            }

            private int ReadNbtU8(ref int budget)
            {
                ConsumeNbt(ref budget, 1);
                return ReadU8();
            }

            private int ReadNbtU16(ref int budget)
            {
                ConsumeNbt(ref budget, 2);
                return ReadU16();
            }

            private int ReadNbtI32(ref int budget)
            {
                ConsumeNbt(ref budget, 4);
                return ReadI32();
            }

            private void SkipNbtBytes(int count, ref int budget)
            {
                if (count < 0)
                {
                    throw new InvalidDataException("negative NBT length");
                }
                ConsumeNbt(ref budget, count);
                SkipBytes(count);
            }

            private static void ConsumeNbt(ref int budget, long bytes)
            {
                if (bytes < 0 || bytes > budget)
                {
                    throw new InvalidDataException("NBT payload exceeds " + MaxNbtBytes + " byte budget");
                }
                budget -= (int)bytes;
            }

            private void SkipNbtPayload(int type, int depth, ref int budget, ref int nodes)
            {
                if (depth > MaxNbtDepth)
                {
                    throw new InvalidDataException("NBT nesting depth exceeded");
                }

                switch (type)
                {
                    case 1: // byte
                        SkipNbtBytes(1, ref budget);
                        return;
                    case 2: // short
                        SkipNbtBytes(2, ref budget);
                        return;
                    case 3: // int
                    case 5: // float
                        SkipNbtBytes(4, ref budget);
                        return;
                    case 4: // long
                    case 6: // double
                        SkipNbtBytes(8, ref budget);
                        return;
                    case 7: // byte array
                        {
                            int len = ReadNbtI32(ref budget);
                            if (len < 0)
                            {
                                throw new InvalidDataException("negative NBT byte array length");
                            }
                            SkipNbtBytes(len, ref budget);
                            return;
                        }
                    case 8: // string (unsigned short byte length + modified UTF-8 bytes)
                        {
                            int len = ReadNbtU16(ref budget);
                            SkipNbtBytes(len, ref budget);
                            return;
                        }
                    case 9: // list
                        {
                            int elemType = ReadNbtU8(ref budget);
                            int len = ReadNbtI32(ref budget);
                            if (elemType < 0 || elemType > 12)
                            {
                                throw new InvalidDataException("invalid NBT list element type " + elemType);
                            }
                            if (len < 0 || len > MaxNbtListLength)
                            {
                                throw new InvalidDataException("NBT list length " + len + " out of range");
                            }
                            if (elemType == 0)
                            {
                                if (len != 0)
                                {
                                    throw new InvalidDataException("non-empty NBT list of End tags");
                                }
                                return;
                            }
                            if (len == 0)
                            {
                                return;
                            }

                            int fixedSize = NbtFixedElementSize(elemType);
                            if (fixedSize > 0)
                            {
                                long bytes = (long)len * fixedSize;
                                if (bytes > int.MaxValue)
                                {
                                    throw new InvalidDataException("NBT list too large");
                                }
                                SkipNbtBytes((int)bytes, ref budget);
                                return;
                            }

                            for (int i = 0; i < len; i++)
                            {
                                nodes++;
                                if (nodes > MaxNbtNodes)
                                {
                                    throw new InvalidDataException("NBT node budget exceeded");
                                }
                                SkipNbtPayload(elemType, depth + 1, ref budget, ref nodes);
                            }
                            return;
                        }
                    case 10: // compound (root has no name; entries have names)
                        {
                            while (true)
                            {
                                int childType = ReadNbtU8(ref budget);
                                if (childType == 0)
                                {
                                    return;
                                }
                                if (childType < 0 || childType > 12)
                                {
                                    throw new InvalidDataException("invalid NBT tag type " + childType);
                                }
                                nodes++;
                                if (nodes > MaxNbtNodes)
                                {
                                    throw new InvalidDataException("NBT node budget exceeded");
                                }
                                int nameLen = ReadNbtU16(ref budget);
                                SkipNbtBytes(nameLen, ref budget);
                                SkipNbtPayload(childType, depth + 1, ref budget, ref nodes);
                            }
                        }
                    case 11: // int array
                        {
                            int len = ReadNbtI32(ref budget);
                            if (len < 0)
                            {
                                throw new InvalidDataException("negative NBT int array length");
                            }
                            long bytes = (long)len * 4L;
                            if (bytes > int.MaxValue)
                            {
                                throw new InvalidDataException("NBT int array too large");
                            }
                            SkipNbtBytes((int)bytes, ref budget);
                            return;
                        }
                    case 12: // long array
                        {
                            int len = ReadNbtI32(ref budget);
                            if (len < 0)
                            {
                                throw new InvalidDataException("negative NBT long array length");
                            }
                            long bytes = (long)len * 8L;
                            if (bytes > int.MaxValue)
                            {
                                throw new InvalidDataException("NBT long array too large");
                            }
                            SkipNbtBytes((int)bytes, ref budget);
                            return;
                        }
                    default:
                        throw new InvalidDataException("invalid NBT tag type " + type);
                }
            }

            private static int NbtFixedElementSize(int type)
            {
                switch (type)
                {
                    case 1: return 1;
                    case 2: return 2;
                    case 3: return 4;
                    case 4: return 8;
                    case 5: return 4;
                    case 6: return 8;
                    default: return 0;
                }
            }
        }
    }
}
