using System;
using System.IO;
using System.Text;

/// <summary>
/// Minecraft 1.21.1（协议 767）的线格式基础类型。全部按 wiki.vg 的写法实现。
/// 不启用压缩，所以帧 = VarInt 长度 + 包体（VarInt 包 id + 字段）。
/// </summary>
public static class McWire
{
    public static void WriteVarInt(Stream s, int value)
    {
        uint v = (uint)value;
        while (true)
        {
            if ((v & ~0x7Fu) == 0)
            {
                s.WriteByte((byte)v);
                return;
            }
            s.WriteByte((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
    }

    public static int ReadVarInt(Stream s)
    {
        int result = 0;
        int shift = 0;
        while (true)
        {
            int b = s.ReadByte();
            if (b < 0)
            {
                throw new EndOfStreamException("stream closed while reading VarInt");
            }
            result |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
            shift += 7;
            if (shift > 35)
            {
                throw new InvalidDataException("VarInt too long");
            }
        }
    }

    public static void WriteString(Stream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        WriteVarInt(s, bytes.Length);
        s.Write(bytes, 0, bytes.Length);
    }

    public static string ReadString(Stream s, int maxBytes)
    {
        int len = ReadVarInt(s);
        if (len < 0 || len > maxBytes)
        {
            throw new InvalidDataException("string length " + len + " out of range (max " + maxBytes + ")");
        }
        if (s.CanSeek && s.Length - s.Position < len)
        {
            throw new EndOfStreamException("string length " + len + " exceeds remaining bytes");
        }
        byte[] buf = new byte[len];
        int read = 0;
        while (read < len)
        {
            int n = s.Read(buf, read, len - read);
            if (n <= 0)
            {
                throw new EndOfStreamException();
            }
            read += n;
        }
        return Encoding.UTF8.GetString(buf);
    }

    /// <summary>定长 32 位大端（有些字段不是 VarInt，例如 login 的 player_id）</summary>
    public static void WriteInt(Stream s, int v)
    {
        s.WriteByte((byte)(v >> 24));
        s.WriteByte((byte)(v >> 16));
        s.WriteByte((byte)(v >> 8));
        s.WriteByte((byte)v);
    }

    public static void WriteLong(Stream s, long v)
    {
        for (int i = 7; i >= 0; i--)
        {
            s.WriteByte((byte)(v >> (i * 8)));
        }
    }

    public static void WriteDouble(Stream s, double v)
    {
        WriteLong(s, BitConverter.DoubleToInt64Bits(v));
    }

    public static void WriteFloat(Stream s, float v)
    {
        int bits = BitConverter.ToInt32(BitConverter.GetBytes(v), 0);
        s.WriteByte((byte)(bits >> 24));
        s.WriteByte((byte)(bits >> 16));
        s.WriteByte((byte)(bits >> 8));
        s.WriteByte((byte)bits);
    }

    public static void WriteUuid(Stream s, Guid id)
    {
        // MC 的 UUID 是大端 two longs
        byte[] b = id.ToByteArray();
        for (int i = 15; i >= 8; i--)
        {
            s.WriteByte(b[i]);
        }
        for (int i = 7; i >= 0; i--)
        {
            s.WriteByte(b[i]);
        }
    }

    /// <summary>构造一帧：VarInt 长度 + (VarInt 包 id + body)</summary>
    public static byte[] Frame(int packetId, Action<MemoryStream> body)
    {
        var payload = new MemoryStream();
        WriteVarInt(payload, packetId);
        if (body != null)
        {
            body(payload);
        }

        byte[] bodyBytes = payload.ToArray();
        var frame = new MemoryStream(bodyBytes.Length + 5);
        WriteVarInt(frame, bodyBytes.Length);
        frame.Write(bodyBytes, 0, bodyBytes.Length);
        return frame.ToArray();
    }

    public static void Send(Stream s, byte[] frame)
    {
        s.Write(frame, 0, frame.Length);
        s.Flush();
    }
}
