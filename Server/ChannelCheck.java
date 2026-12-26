import io.netty.buffer.Unpooled;
import java.io.*;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.TimeUnit;
import java.util.zip.DeflaterOutputStream;
import java.nio.*;
import java.nio.charset.StandardCharsets;
import java.util.*;

public final class ChannelCheck {
    private static void check(boolean ok) { if (!ok) throw new AssertionError(); }

    private static WbmcPayload decode(String name, byte[] data) {
        var buf = new vw(Unpooled.buffer());
        try {
            buf.a(akr.a(name));
            buf.writeBytes(data);
            var payload = aab.a.decode(buf).b();
            check(!buf.isReadable());
            if (name.equals("test:ignored")) {
                check(payload instanceof aak);
                return null;
            }
            var captured = (WbmcPayload)payload;
            check(captured.channel().toString().equals(name) && Arrays.equals(data, captured.bytes()));
            zn.b.encode(buf, new zn(captured));
            check(buf.q().equals(captured.channel()) && buf.readableBytes() == data.length);
            byte[] result = new byte[data.length];
            buf.readBytes(result);
            check(Arrays.equals(result, data));
            return captured;
        } finally { buf.release(); }
    }

    public static void run() throws Exception {
        Host.width = Host.depth = 64;
        ab.a();  // SharedConstants.tryDetectVersion
        akt.a(); // Bootstrap.bootStrap, needed by ClientboundCustomPayloadPacket
        for (int id = 264; id <= 460; id += 28) {
            dtc leaf = dfy.a(id);
            check(Terrain.naturalLeaf(leaf) && leaf.c(dki.d) == 7);
            dtc placed = leaf.a(dki.e, true);
            check(!Terrain.naturalLeaf(placed) && Terrain.preserveLeaf(placed, leaf));
            check(!Terrain.preserveLeaf(leaf, dfy.a(0)));
        }
        var first = new WbmcChannels.Peer(UUID.randomUUID());
        var second = new WbmcChannels.Peer(UUID.randomUUID());
        byte[] sample = {0,17,0,4,0,-1,0,1};
        decode("test:ignored", sample);
        decode("minecraft:register", Host.registration);
        decode("wbmc:sound", sample);
        first.messages.add(decode("distant_horizons:msg", sample));
        first.messages.add(decode("wbmc:view", new byte[]{0}));
        second.messages.add(decode("wbmc:view", new byte[4099]));
        second.hits.add(1000001);
        byte[] bytes = new byte[16384];
        check(Mirrors.collect(bytes) == 4 && ByteBuffer.wrap(bytes).getInt() == 0);
        var players = List.of(new Mirrors.Player(first, new byte[]{65}, 0,1,2),
                              new Mirrors.Player(second, new byte[]{66}, 3,4,5));
        int size = Mirrors.collect(bytes, players);
        var b = ByteBuffer.wrap(bytes, 0, size).order(ByteOrder.LITTLE_ENDIAN);
        check(b.getInt() == 2 && b.getInt() == first.id && b.getInt(37) == second.id);
        b.position(70);
        check(b.getInt() == 0 && b.getInt() == 2);
        body(b, "distant_horizons:msg", sample);
        body(b, "wbmc:view", new byte[]{0});
        check(b.getInt() == 1 && b.getInt() == 1 && b.getInt() == 1000001);
        body(b, "wbmc:view", new byte[4099]);
        check(!b.hasRemaining() && Mirrors.collect(bytes, players) == 86);
        first.messages.add(decode("wbmc:view", new byte[4099]));
        second.messages.add(decode("wbmc:view", new byte[]{0}));
        Mirrors.collect(new byte[200], players);
        check(first.messages.size() == 1 && second.messages.isEmpty());
        Mirrors.collect(bytes, players);
        check(first.messages.isEmpty());
        checkTerrainSave();
    }

    // Exercise unversioned and dry-river saves without opening a world.
    private static void checkTerrainSave() throws Exception {
        var compressed = new ByteArrayOutputStream();
        try (var zip = new DeflaterOutputStream(compressed)) { zip.write(new byte[384*256*2]); }
        int key = (16384 << 15) | 16384;
        var bytes = new ByteArrayOutputStream();
        var out = new DataOutputStream(bytes);
        out.writeInt(0x57420202); out.writeInt(64); out.writeInt(64); out.writeInt(1);
        out.writeInt(key); out.writeInt(compressed.size()); compressed.writeTo(out);
        out.writeInt(0); out.writeInt(0);
        int dirtyOffset = bytes.size();
        out.writeBoolean(false); out.writeBoolean(false);
        out.writeInt(1); out.writeByte(8); // player edit
        byte[] legacy = bytes.toByteArray();
        out.writeByte(4);
        byte[] current = bytes.toByteArray();
        byte[] dryRivers = current.clone();
        dryRivers[dryRivers.length-1] = 2;
        byte[] squareBanks = current.clone();
        squareBanks[squareBanks.length-1] = 3;
        for (byte[] input : new byte[][]{current, squareBanks, dryRivers, legacy}) {
            var watch = CompletableFuture.runAsync(() -> {
                int request = 0;
                for (int i=0; i<50 && request==0; i++) request = Host.call(5, new byte[0]);
                check(request == (key | (1 << 30)));
                check(Host.call(5, new byte[]{1}) == 0);
            });
            Terrain.read(new DataInputStream(new ByteArrayInputStream(input)));
            watch.get(6, TimeUnit.SECONDS);
            bytes.reset();
            Terrain.save(out);
            byte[] expected = current.clone();
            if (input != current) expected[dirtyOffset] = 1;
            check(Arrays.equals(expected, bytes.toByteArray()));
        }
    }

    private static void body(ByteBuffer b, String channel, byte[] data) {
        check(b.getInt() == 1 + channel.length() + data.length);
        byte[] name = new byte[b.get()];
        b.get(name);
        byte[] actual = new byte[data.length];
        b.get(actual);
        check(channel.equals(new String(name, StandardCharsets.UTF_8)) && Arrays.equals(data, actual));
    }
}
