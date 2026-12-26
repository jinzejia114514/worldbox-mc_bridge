import io.netty.buffer.Unpooled;
import java.nio.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import net.minecraft.server.MinecraftServer;

/** Only the game thread sees vanilla players. The attached worker sees immutable positions and queues. */
public final class Mirrors {
    // Overworld positions are continuous MC coordinates for the entity mirror.
    // Side maps use the exact terrain projection, including the End's curved ring.
    record Player(WbmcChannels.Peer peer, byte[] name, int dimension, double x, double y, double z) {}
    private static int dimension(aqv player) {
        var key=player.A().af();
        return key==dcw.h ? 0 : key==dcw.i ? 1 : key==dcw.j ? 2 : -1;
    }
    private static volatile List<Player> online = List.of();
    private static wh<abu> protocol;

    public static void tick(MinecraftServer server) {
        if (server.ah() == null) return;
        var players = new ArrayList<Player>();
        for (aqv p : server.ah().t()) {
            int dim = dimension(p);
            var peer = WbmcChannels.peer(p);
            if (peer == null || dim < 0) continue;
            double x=p.dt(), z=p.dz();
            if (dim != 0) {
                int cell=Realms.cell(dim==2,(int)Math.floor(x),(int)Math.floor(z));
                x=cell%Realms.N;
                z=Realms.N-1-cell/Realms.N;
            }
            players.add(new Player(peer, p.fX().getName().getBytes(StandardCharsets.UTF_8), dim, x, p.dv(), z));
        }
        online = players;
    }

    static int collect(byte[] target) { return collect(target, online); }

    // Little endian: complete roster first, then per-player hits and MC payload bodies.
    // Divide the remaining space fairly. Leave a packet queued if it does not fit.
    static int collect(byte[] target, List<Player> players) {
        var b = ByteBuffer.wrap(target).order(ByteOrder.LITTLE_ENDIAN);
        b.putInt(players.size());
        for (var p : players)
            b.putInt(p.peer.id).putInt(p.dimension).putDouble(p.x).putDouble(p.y).putDouble(p.z).putInt(p.name.length).put(p.name);
        int left = players.size();
        for (var p : players) {
            int limit = b.position() + b.remaining() / left--;
            int start = b.position(), hits = 0, messages = 0;
            b.putInt(0).putInt(0);
            while (b.position() + 4 <= limit) {
                Integer hit = p.peer.hits.poll();
                if (hit == null) break;
                b.putInt(hit);
                hits++;
            }
            for (WbmcPayload message; (message = p.peer.messages.peek()) != null;) {
                byte[] name = message.channel().toString().getBytes(StandardCharsets.UTF_8);
                int n = 1 + name.length + message.bytes().length;
                if (b.position() + 4 + n > limit) break;
                // All bridge identifiers are ASCII and fit in a one-byte MC VarInt.
                if (name.length >= 128) throw new IllegalArgumentException("Long bridge channel");
                b.putInt(n).put((byte)name.length).put(name).put(message.bytes());
                p.peer.messages.remove();
                messages++;
            }
            b.putInt(start, hits).putInt(start + 4, messages);
        }
        return b.position();
    }

    public static bsr target(ahd packet, aqu level, aqv player) {
        bsr real = packet.a(level);
        if (real == null && level.af() == dcw.h && !player.R_() && packet.wbmcId() >= 1_000_000) {
            var peer = WbmcChannels.peer(player);
            if (peer != null) packet.a(new ahd.c() {
                public void a(bqq hand) {}
                public void a(bqq hand, exc point) {}
                public void a() { peer.hits.offer(packet.wbmcId()); }
            });
        }
        return real;
    }

    // C# sends ordinary length-prefixed play frames, including custom payload packets.
    static void deliver(MinecraftServer server, byte[] batch) {
        var b = Unpooled.wrappedBuffer(batch);
        try {
            int id = b.readIntLE();
            int dim = b.readUnsignedByte();
            for (aqv player : server.ah().t()) {
                var peer = WbmcChannels.peer(player);
                if (peer == null || peer.id != id || dimension(player) != dim) continue;
                if (protocol == null) protocol = agh.b.a(wk.a(server.I().H_()));
                while (b.isReadable()) {
                    var frame = b.readSlice(wq.a(b));
                    var packet = protocol.c().decode(frame);
                    if (frame.isReadable()) throw new IllegalArgumentException("Trailing play packet bytes");
                    player.c.b(packet);
                }
                return;
            }
        } catch (RuntimeException e) {
            System.err.println("[WBMC] play packet relay failed");
            e.printStackTrace(System.err);
        } finally { b.release(); }
    }
}
