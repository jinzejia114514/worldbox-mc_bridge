using System.IO;
using WbMcBridge;

public sealed partial class McEntitySync
{
    internal sealed class ActorDetails
    {
        private ActorCard last;
        private int hp, maxHp;
        private byte[] held;
        private float x, y, width, height, gripX, gripY;

        private static void Start(Stream b, int op, int id)
        {
            McWire.WriteString(b, LiveView.Channel);
            b.WriteByte((byte)op);
            McWire.WriteInt(b, id);
        }

        internal void Sync(Stream output, int id, WbActor a)
        {
            if (a.card != null && (last != a.card || hp != a.hp || maxHp != a.max_hp))
            {
                McWire.Send(output, McWire.Frame(LiveCustomPayloadPacket, b =>
                {
                    Start(b, 12, id);
                    McWire.WriteInt(b, a.hp);
                    McWire.WriteInt(b, a.max_hp);
                    McWire.WriteInt(b, a.card.Age);
                    foreach (string value in a.card.Fields)
                    {
                        string text = value ?? "";
                        if (text.Length > 64) text = text.Substring(0, char.IsHighSurrogate(text[63]) ? 63 : 64);
                        McWire.WriteString(b, text);
                    }
                }));
                last = a.card;
                hp = a.hp;
                maxHp = a.max_hp;
            }

            // A readback budget miss must not unequip an actor for one frame.
            if (a.view == null || (a.held == null && a.heldWidth > 0)) return;
            bool changed = held != a.held;
            if (changed)
            {
                McWire.Send(output, McWire.Frame(LiveCustomPayloadPacket, b =>
                {
                    Start(b, 13, id);
                    if (a.held != null) b.Write(a.held, 0, a.held.Length);
                }));
                held = a.held;
            }
            if (held == null || (!changed && x == a.heldX && y == a.heldY &&
                width == a.heldWidth && height == a.heldHeight && gripX == a.gripX && gripY == a.gripY)) return;
            x = a.heldX;
            y = a.heldY;
            width = a.heldWidth;
            height = a.heldHeight;
            gripX = a.gripX;
            gripY = a.gripY;
            McWire.Send(output, McWire.Frame(LiveCustomPayloadPacket, b =>
            {
                Start(b, 14, id);
                McWire.WriteFloat(b, x);
                McWire.WriteFloat(b, y);
                McWire.WriteFloat(b, width);
                McWire.WriteFloat(b, height);
                McWire.WriteFloat(b, gripX);
                McWire.WriteFloat(b, gripY);
            }));
        }
    }
}
