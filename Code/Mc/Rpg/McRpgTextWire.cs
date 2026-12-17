using System;
using System.Collections.Generic;
using System.IO;

namespace WbMcBridge.Rpg
{
    /// <summary>一个带样式、点击和悬停提示的聊天/界面文本片段。只由服务端构造。</summary>
    public sealed class RpgChatPart
    {
        internal string Text;
        internal string Color;
        internal bool Bold;
        internal bool Underlined;
        internal string ClickCommand;
        internal string HoverText;

        internal RpgChatPart(string text, string color = null, bool bold = false,
            bool underlined = false, string clickCommand = null, string hoverText = null)
        {
            Text = text ?? string.Empty;
            Color = color;
            Bold = bold;
            Underlined = underlined;
            ClickCommand = clickCommand;
            HoverText = hoverText;
        }
    }

    /// <summary>
    /// Java 1.21.1（协议 767）RPG 文本与命令树的包体编码。
    /// 这里只写包体字段；帧长度、包 id、发送与路由由调用方负责。
    /// 本文件只被 RPG 会话路径使用，正常创造模式/基岩版不经过这些富文本发送入口。
    /// </summary>
    public static class McRpgTextWire
    {
        private const int NodeTypeRoot = 0;
        private const int NodeTypeLiteral = 1;
        private const int NodeTypeArgument = 2;
        private const int FlagExecutable = 4;
        private const int BrigadierStringParserId = 5;
        private const int StringTypeSingleWord = 0;

        private const byte TagByte = 1;
        private const byte TagEnd = 0;
        private const byte TagString = 8;
        private const byte TagList = 9;
        private const byte TagCompound = 10;

        /// <summary>
        /// 写 declare_commands(17) 的包体：节点列表 + 根索引 0。
        /// 树为 /wbrpg、/wbrpg journal、/wbrpg choose &lt;token&gt;、/wbrpg claim、
        /// /wbrpg compass 及 compass &lt;camp|giver|merchant|tower|node&gt;；
        /// token 是 brigadier:string 的 SINGLE_WORD，非签名参数。
        /// </summary>
        public static void WriteCommands(Stream s)
        {
            if (s == null) throw new ArgumentNullException("s");

            // 节点按编号：
            // 0 root
            // 1 wbrpg            子节点 2,3,4,6
            // 2 journal
            // 3 choose           子节点 5
            // 4 claim
            // 5 token（choose 的唯一子节点）
            // 6 compass          子节点 7,8,9,10,11
            // 7 camp
            // 8 giver
            // 9 merchant
            // 10 tower
            // 11 node
            McWire.WriteVarInt(s, 14);

            WriteNode(s, NodeTypeRoot, 1);
            WriteNode(s, NodeTypeLiteral | FlagExecutable, 2, 3, 4, 6, 12, 13);
            McWire.WriteString(s, "wbrpg");
            WriteNode(s, NodeTypeLiteral | FlagExecutable);
            McWire.WriteString(s, "journal");
            WriteNode(s, NodeTypeLiteral, 5);
            McWire.WriteString(s, "choose");
            WriteNode(s, NodeTypeLiteral | FlagExecutable);
            McWire.WriteString(s, "claim");
            WriteNode(s, NodeTypeArgument | FlagExecutable);
            McWire.WriteString(s, "token");
            McWire.WriteVarInt(s, BrigadierStringParserId);
            McWire.WriteVarInt(s, StringTypeSingleWord);
            WriteNode(s, NodeTypeLiteral | FlagExecutable, 7, 8, 9, 10, 11);
            McWire.WriteString(s, "compass");
            WriteNode(s, NodeTypeLiteral | FlagExecutable);
            McWire.WriteString(s, "camp");
            WriteNode(s, NodeTypeLiteral | FlagExecutable);
            McWire.WriteString(s, "giver");
            WriteNode(s, NodeTypeLiteral | FlagExecutable);
            McWire.WriteString(s, "merchant");
            WriteNode(s, NodeTypeLiteral | FlagExecutable);
            McWire.WriteString(s, "tower");
            WriteNode(s, NodeTypeLiteral | FlagExecutable);
            McWire.WriteString(s, "node");
            WriteNode(s, NodeTypeLiteral | FlagExecutable);
            McWire.WriteString(s, "trade");
            WriteNode(s, NodeTypeLiteral | FlagExecutable);
            McWire.WriteString(s, "quests");

            McWire.WriteVarInt(s, 0); // rootIndex
        }

        /// <summary>
        /// 写 system_chat(108) 的包体：文本组件 + isActionBar=false。
        /// command 非空时把整行设为 run_command 点击；command 由服务端构造，
        /// 调用此方法不会从 message 推导命令。command 可带或不带开头的 '/'。
        /// </summary>
        public static void WriteSystemChat(Stream s, string message, string command = null)
        {
            if (s == null) throw new ArgumentNullException("s");

            WriteComponentBody(s, message, command);
            s.WriteByte(0); // ClientboundSystemChatPacket.overlay = false
        }

        /// <summary>写单段带颜色/粗体/下划线/点击/悬停的 RPG 聊天行。</summary>
        public static void WriteRichSystemChat(Stream s, RpgChatPart part)
        {
            if (s == null) throw new ArgumentNullException("s");
            WriteRichComponent(s, part == null ? null : new[] { part });
            s.WriteByte(0);
        }

        /// <summary>写多段带样式的 RPG 聊天行（同一行内不同颜色/点击区域）。</summary>
        public static void WriteRichSystemChat(Stream s, IReadOnlyList<RpgChatPart> parts)
        {
            if (s == null) throw new ArgumentNullException("s");
            WriteRichComponent(s, parts);
            s.WriteByte(0);
        }

        /// <summary>
        /// 写 clientbound tab_list(109) 包体：两个文本组件（header、footer）。
        /// 只由 RPG 会话调用；正常创造模式不会发这个包。
        /// </summary>
        public static void WriteTabList(Stream s, IReadOnlyList<RpgChatPart> header, IReadOnlyList<RpgChatPart> footer)
        {
            if (s == null) throw new ArgumentNullException("s");
            WriteRichComponent(s, header);
            WriteRichComponent(s, footer);
        }

        /// <summary>
        /// 写单个网络文本组件（anonymousNbt），供 kick_disconnect、死亡界面和
        /// action_bar 等只接 Component 的字段使用。不写包 id 或帧。
        /// </summary>
        public static void WriteComponent(Stream s, string message)
        {
            if (s == null) throw new ArgumentNullException("s");
            WriteNbtStringRoot(s, message ?? string.Empty);
        }

        /// <summary>
        /// 写一个匿名 NBT 文本组件值（不带名字、不带外层长度），供物品组件 custom_name/lore 使用。
        /// </summary>
        public static void WriteRichComponent(Stream s, IReadOnlyList<RpgChatPart> parts)
        {
            if (s == null) throw new ArgumentNullException("s");
            if (parts == null || parts.Count == 0)
            {
                WriteNbtStringRoot(s, string.Empty);
                return;
            }

            if (parts.Count == 1 && IsPlain(parts[0]))
            {
                WriteNbtStringRoot(s, parts[0] != null ? parts[0].Text : string.Empty);
                return;
            }

            s.WriteByte(TagCompound);
            RpgChatPart first = parts[0] ?? new RpgChatPart(string.Empty);
            WritePartFields(s, first);
            if (parts.Count > 1)
            {
                WriteNamedTagHeader(s, TagList, "extra");
                s.WriteByte(TagCompound); // list element type
                WriteNbtInt(s, parts.Count - 1);
                for (int i = 1; i < parts.Count; i++)
                {
                    WriteComponentListElement(s, parts[i] ?? new RpgChatPart(string.Empty));
                }
            }
            s.WriteByte(TagEnd);
        }

        private static bool IsPlain(RpgChatPart part)
        {
            return part == null || (string.IsNullOrEmpty(part.Color) && !part.Bold && !part.Underlined &&
                string.IsNullOrEmpty(part.ClickCommand) && string.IsNullOrEmpty(part.HoverText));
        }

        // NBT 的 TAG_List 元素只写元素负载：compound 元素不重复写类型字节，
        // 列表类型已在 TAG_List 头里声明为 TAG_Compound。
        private static void WriteComponentListElement(Stream s, RpgChatPart part)
        {
            part = part ?? new RpgChatPart(string.Empty);
            WritePartFields(s, part);
            s.WriteByte(TagEnd);
        }

        private static void WritePartFields(Stream s, RpgChatPart part)
        {
            WriteNamedNbtString(s, "text", part.Text ?? string.Empty);
            if (!string.IsNullOrEmpty(part.Color))
                WriteNamedNbtString(s, "color", part.Color);
            if (part.Bold)
                WriteNamedNbtBool(s, "bold", true);
            if (part.Underlined)
                WriteNamedNbtBool(s, "underlined", true);
            if (!string.IsNullOrEmpty(part.ClickCommand))
            {
                string clickValue = part.ClickCommand[0] == '/' ? part.ClickCommand : "/" + part.ClickCommand;
                WriteNamedTagHeader(s, TagCompound, "clickEvent");
                WriteNamedNbtString(s, "action", "run_command");
                WriteNamedNbtString(s, "value", clickValue);
                s.WriteByte(TagEnd);
            }
            if (!string.IsNullOrEmpty(part.HoverText))
            {
                WriteNamedTagHeader(s, TagCompound, "hoverEvent");
                WriteNamedNbtString(s, "action", "show_text");
                WriteNamedNbtString(s, "contents", part.HoverText);
                s.WriteByte(TagEnd);
            }
        }

        private static void WriteNode(Stream s, int flags, params int[] children)
        {
            s.WriteByte((byte)(flags & 0xFF));
            McWire.WriteVarInt(s, children.Length);
            for (int i = 0; i < children.Length; i++)
            {
                McWire.WriteVarInt(s, children[i]);
            }
        }

        private static void WriteComponentBody(Stream s, string message, string command)
        {
            string text = message ?? string.Empty;
            if (string.IsNullOrEmpty(command))
            {
                WriteNbtStringRoot(s, text);
                return;
            }

            string clickValue = command[0] == '/' ? command : "/" + command;

            // 1.21.1 ComponentSerialization.CODEC：
            // 纯文本可以编码成根 TAG_String；带样式则必须是根 compound，
            // 样式字段 clickEvent 是 { action: "run_command", value: "/..." }。
            s.WriteByte(TagCompound);
            WriteNamedNbtString(s, "text", text);

            WriteNamedTagHeader(s, TagCompound, "clickEvent");
            WriteNamedNbtString(s, "action", "run_command");
            WriteNamedNbtString(s, "value", clickValue);
            s.WriteByte(TagEnd); // clickEvent compound end

            s.WriteByte(TagEnd); // root compound end
        }

        private static void WriteNbtStringRoot(Stream s, string value)
        {
            s.WriteByte(TagString);
            WriteNbtString(s, value);
        }

        private static void WriteNamedNbtString(Stream s, string name, string value)
        {
            WriteNamedTagHeader(s, TagString, name);
            WriteNbtString(s, value);
        }

        private static void WriteNamedNbtBool(Stream s, string name, bool value)
        {
            WriteNamedTagHeader(s, TagByte, name);
            s.WriteByte(value ? (byte)1 : (byte)0);
        }

        private static void WriteNamedTagHeader(Stream s, byte tagType, string name)
        {
            s.WriteByte(tagType);
            WriteNbtString(s, name);
        }

        private static void WriteNbtInt(Stream s, int value)
        {
            s.WriteByte((byte)((value >> 24) & 0xFF));
            s.WriteByte((byte)((value >> 16) & 0xFF));
            s.WriteByte((byte)((value >> 8) & 0xFF));
            s.WriteByte((byte)(value & 0xFF));
        }

        /// <summary>
        /// NBT 的字符串按 Java DataOutput.writeUTF（modified UTF-8、两字节大端长度）
        /// 编码；它不是网络字段的 VarInt UTF-8 格式。
        /// </summary>
        private static void WriteNbtString(Stream s, string value)
        {
            if (value == null) value = string.Empty;

            int byteLength = 0;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c >= 0x0001 && c <= 0x007F)
                {
                    byteLength += 1;
                }
                else if (c <= 0x07FF)
                {
                    byteLength += 2;
                }
                else
                {
                    byteLength += 3;
                }
            }

            if (byteLength > 65535)
            {
                throw new InvalidDataException("NBT string exceeds 65535 modified UTF-8 bytes");
            }

            s.WriteByte((byte)(byteLength >> 8));
            s.WriteByte((byte)byteLength);

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c >= 0x0001 && c <= 0x007F)
                {
                    s.WriteByte((byte)c);
                }
                else if (c <= 0x07FF)
                {
                    s.WriteByte((byte)(0xC0 | ((c >> 6) & 0x1F)));
                    s.WriteByte((byte)(0x80 | (c & 0x3F)));
                }
                else
                {
                    s.WriteByte((byte)(0xE0 | ((c >> 12) & 0x0F)));
                    s.WriteByte((byte)(0x80 | ((c >> 6) & 0x3F)));
                    s.WriteByte((byte)(0x80 | (c & 0x3F)));
                }
            }
        }
    }
}
