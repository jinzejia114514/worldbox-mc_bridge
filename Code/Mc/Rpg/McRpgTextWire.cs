using System;
using System.IO;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// Java 1.21.1（协议 767）RPG 文本与命令树的包体编码。
    /// 这里只写包体字段；帧长度、包 id、发送与路由由调用方负责。
    /// </summary>
    public static class McRpgTextWire
    {
        private const int NodeTypeRoot = 0;
        private const int NodeTypeLiteral = 1;
        private const int NodeTypeArgument = 2;
        private const int FlagExecutable = 4;
        private const int BrigadierStringParserId = 5;
        private const int StringTypeSingleWord = 0;

        private const byte TagEnd = 0;
        private const byte TagString = 8;
        private const byte TagCompound = 10;

        /// <summary>
        /// 写 declare_commands(17) 的包体：节点列表 + 根索引 0。
        /// 树为 /wbrpg、/wbrpg journal、/wbrpg choose &lt;token&gt;、/wbrpg claim；
        /// token 是 brigadier:string 的 SINGLE_WORD，非签名参数。
        /// </summary>
        public static void WriteCommands(Stream s)
        {
            if (s == null) throw new ArgumentNullException("s");

            // 节点按 BFS 编号：0 root, 1 wbrpg, 2 journal, 3 choose, 4 claim, 5 token。
            McWire.WriteVarInt(s, 6);

            // 0 root：Root 节点没有 stub，不能执行；子节点是 wbrpg。
            WriteNode(s, NodeTypeRoot, 1);
            // 1 wbrpg：可执行作为帮助，子节点 journal/choose/claim。
            WriteNode(s, NodeTypeLiteral | FlagExecutable, 2, 3, 4);
            McWire.WriteString(s, "wbrpg");
            // 2 journal：可执行。
            WriteNode(s, NodeTypeLiteral | FlagExecutable);
            McWire.WriteString(s, "journal");
            // 3 choose：只是分组，不能独自执行；唯一子节点是 token 参数。
            WriteNode(s, NodeTypeLiteral, 5);
            McWire.WriteString(s, "choose");
            // 4 claim：可执行，用于领取待领奖励。
            WriteNode(s, NodeTypeLiteral | FlagExecutable);
            McWire.WriteString(s, "claim");
            // 5 token：可执行参数节点，brigadier:string + SINGLE_WORD（枚举 0）。
            WriteNode(s, NodeTypeArgument | FlagExecutable);
            McWire.WriteString(s, "token");
            McWire.WriteVarInt(s, BrigadierStringParserId);
            McWire.WriteVarInt(s, StringTypeSingleWord);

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

        /// <summary>
        /// 写单个网络文本组件（anonymousNbt），供 kick_disconnect、死亡界面和
        /// action_bar 等只接 Component 的字段使用。不写包 id 或帧。
        /// </summary>
        public static void WriteComponent(Stream s, string message)
        {
            if (s == null) throw new ArgumentNullException("s");
            WriteNbtStringRoot(s, message ?? string.Empty);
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

        private static void WriteNamedTagHeader(Stream s, byte tagType, string name)
        {
            s.WriteByte(tagType);
            WriteNbtString(s, name);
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
