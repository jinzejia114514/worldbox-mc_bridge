using System;
using System.IO;
using System.Text;

/// <summary>桥接参数与自定义通道编解码。Java 登录、世界和连接由内嵌 NeoForge 管理。</summary>
public sealed class McServer
{
    public const int Port = 25565;
    public const int ProtocolVersion = 767;

    /// <summary>1 个 WorldBox 格子 = N×N 个 MC 方块（像素不是 1:1）</summary>
    public static int BlocksPerTile { get { return McProjection.Current.Scale; } }

    /// <summary>只同步玩家这个范围内的单位（方块）</summary>
    public const double EntityRadiusBlocks = 96.0;

    /// <summary>同一时刻最多同步多少个单位</summary>
    public const int EntityMaxCount = 64;

    /// <summary>在线时采集玩家和单位的间隔（毫秒）。</summary>
    public const int EntityTickMs = 45;

    /// <summary>玩家左键一次的伤害。WorldBox 里普通人类血量约 100，这里一下 15，六七下打死。</summary>
    public const float PlayerAttackDamage = 15f;

    /// <summary>两次攻击请求的最短间隔（毫秒），客户端刷攻击包也不会超过这个频率。</summary>
    public const long PlayerAttackIntervalMs = 200;

    private McServer() { }
    public bool HasClients { get { return WbMcBridge.Mc.EmbeddedMinecraftServer.HasPlayers; } }
    internal const int PlayCustomPayload = 25;

    internal static void HandleCustomPayload(WbMcBridge.DhSession dh, MemoryStream body,
        McEntitySync entities = null)
    {
        string channel;
        byte[] payload;
        if (!TryReadCustomPayload(body, out channel, out payload))
        {
            return;
        }

        if (channel == WbMcBridge.DhWire.Channel)
        {
            dh?.TryHandle(payload);
        }
        else if (channel == WbMcBridge.LiveView.Channel && entities != null)
        {
            entities.Accept(payload);
        }
    }

    /// <summary>
    /// 从 `custom_payload` 的 body 拆出（通道名 → 剩余载荷）。
    /// 通道名是 VarInt 长度 + UTF-8，长度必须落在剩余字节内 —— 相邻包（例如
    /// debug_sample_subscription，载荷只有一个 long）喂进来的垃圾字节不能当成长度去分配。
    /// </summary>
    private static bool TryReadCustomPayload(MemoryStream body, out string channel, out byte[] payload)
    {
        channel = null;
        payload = null;

        try
        {
            int nameLen = McWire.ReadVarInt(body);
            if (nameLen <= 0 || nameLen > 256)
            {
                return false;
            }

            if (body.Length - body.Position < nameLen)
            {
                return false;
            }

            byte[] name = new byte[nameLen];
            int read = 0;
            while (read < name.Length)
            {
                int n = body.Read(name, read, name.Length - read);
                if (n <= 0)
                {
                    return false;
                }

                read += n;
            }

            channel = Encoding.UTF8.GetString(name);

            int left = (int)(body.Length - body.Position);
            if (left <= 0)
            {
                return false;
            }

            payload = new byte[left];
            read = 0;
            while (read < payload.Length)
            {
                int n = body.Read(payload, read, payload.Length - read);
                if (n <= 0)
                {
                    return false;
                }

                read += n;
            }

            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
    }

    /// <summary>
    /// 把一条插件载荷封成 `custom_payload` 发出去：Identifier 通道名 + 载荷字节。
    /// 走的是该连接自己的流和现有的发送路径（McWire.Send），单包 ≤1 MiB 由 DhWire.Split 保证。
    /// 通道名不一定是 DH：`minecraft:register` 也走这里（见 DhSession.SendRegister）。
    /// </summary>
    internal static void SendCustomPayload(Stream s, int packetId, string channel, byte[] payload)
    {
        McWire.Send(s, McWire.Frame(packetId, b =>
        {
            McWire.WriteString(b, channel);
            b.Write(payload, 0, payload.Length);
        }));
    }

    internal static byte[] ChannelRegistration()
    {
        return WbMcBridge.DhWire.RegisterPayload(WbMcBridge.DhWire.Channel + "\0" +
            WbMcBridge.LiveView.Channel + "\0" + WbCreatureSounds.Channel);
    }

    internal static void SendViewHandshake(Stream s)
    {
        SendCustomPayload(s, PlayCustomPayload, "minecraft:register",
            WbMcBridge.DhWire.RegisterPayload(WbMcBridge.LiveView.Channel + "\0" + WbCreatureSounds.Channel));
        SendCustomPayload(s, PlayCustomPayload, WbMcBridge.LiveView.Channel, new byte[] { 4, 6 });
    }
}
