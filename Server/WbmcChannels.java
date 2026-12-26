import java.util.UUID;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicInteger;

/** The configuration and play listeners share one Connection, including across respawns. */
final class WbmcChannels {
    static final class Peer {
        final UUID uuid;
        final int id = next.incrementAndGet();
        final ArrayBlockingQueue<WbmcPayload> messages = new ArrayBlockingQueue<>(256);
        final ArrayBlockingQueue<Integer> hits = new ArrayBlockingQueue<>(32);
        Peer(UUID uuid) { this.uuid = uuid; }
    }
    private static final AtomicInteger next = new AtomicInteger();
    private static final ConcurrentMap<vt, Peer> peers = new ConcurrentHashMap<>();

    static void configure(arr listener) {
        peers.put(listener.e, new Peer(listener.i().getId()));
        // C# supplies the registration before the JVM opens the world. Never wait for a poll here.
        listener.b(new zn(new WbmcPayload(akr.a("minecraft:register"), Host.registration)));
    }

    static void disconnect(arr listener) { peers.remove(listener.e); }

    static Peer peer(aqv player) {
        Peer peer = peers.get(player.c.e);
        return peer != null && peer.uuid.equals(player.fX().getId()) ? peer : null;
    }

    static void incoming(arr listener, aab packet) {
        if (!(packet.b() instanceof WbmcPayload payload)) return;
        Peer peer = peers.get(listener.e);
        if (peer != null && !peer.messages.offer(payload))
            System.err.println("[WBMC] channel queue full for " + peer.uuid);
    }
}
