using System;
using System.Collections.Generic;
using System.IO;
using WbMcBridge;

public sealed partial class McEntitySync
{
    private bool _cloudRenderer;
    private long _lastCloud;
    private readonly List<Cloud> _clouds = new List<Cloud>(3);

    private sealed class Cloud
    {
        public double X, Y, Z, Size;
        public long Start, Next;
        public int Duration;
    }

    private static void SendCloud(Stream s, BlastKind kind, double x, double y, double z, float size)
    {
        McWire.Send(s, McWire.Frame(LiveCustomPayloadPacket, b =>
        {
            McWire.WriteString(b, LiveView.Channel);
            b.WriteByte(11);
            b.WriteByte((byte)kind);
            McWire.WriteDouble(b, x);
            McWire.WriteDouble(b, y);
            McWire.WriteDouble(b, z);
            McWire.WriteFloat(b, size);
        }));
    }

    private void StartCloud(Stream s, BlastKind kind, double x, double y, double z, double radius)
    {
        // Artistic scale in blocks. Keep the crown visible at high blocks-per-tile settings.
        bool large = kind == BlastKind.Czar;
        float size = (float)Math.Min(large ? 158 : 104, Math.Max(large ? 64 : 36, radius * (large ? .53 : .72)));
        Explosion(s, x, y, z, 8);
        if (_cloudRenderer)
        {
            SendCloud(s, kind, x, y, z, size);
            return;
        }
        if (_clouds.Count == 3) _clouds.RemoveAt(0);
        _clouds.Add(new Cloud {
            X = x, Y = y, Z = z, Size = Math.Min(large ? 65 : 45, size),
            Start = WbClock.Ms, Duration = large ? 9000 : 6500
        });
    }

    // Vanilla particle fallback. One sample per 125 ms, never catch up missed ticks in bursts.
    private void ProcessClouds(Stream s, long now)
    {
        for (int i = _clouds.Count - 1; i >= 0; i--)
        {
            Cloud c = _clouds[i];
            double t = (now - c.Start) / (double)c.Duration;
            if (t >= 1) { _clouds.RemoveAt(i); continue; }
            if (now < c.Next) continue;
            c.Next = now + 125;
            double angle = (now - c.Start) * .0024;
            double rise = 1 - Math.Pow(1 - t, 4);
            double top = c.Y + c.Size * (.07 + .86 * rise + .12 * t);
            double cap = c.Size * (.09 + .32 * rise + .12 * t);
            int count = (int)(6 - 5 * t);
            for (int j = 0; j < 12; j++)
            {
                double a = angle + j * Math.PI / 6;
                double dx = Math.Cos(a), dz = Math.Sin(a);
                if (t < .24)
                {
                    double ring = c.Size * (1 - Math.Pow(1 - t / .24, 2));
                    Particle(s, c.X + dx * ring, c.Y + 1, c.Z + dz * ring, 4, 5, 1.4f, .09f);
                }
                double r = cap * (j % 2 == 0 ? .94 : .55);
                Particle(s, c.X + dx * r, top + (cap - r) * .45, c.Z + dz * r,
                    t < .18 ? 31 : 49, count, (float)(cap * .16), .03f);
                if (t < .78 && j % 2 == 0)
                    Particle(s, c.X + dx, c.Y + (top - c.Y) * (j + 1) / 12, c.Z + dz,
                        49, count, (float)(c.Size * .065), .035f);
            }
            Particle(s, c.X, top, c.Z, t < .30 ? 22 : 4, count, (float)(cap * .32), .02f);
        }
    }
}
