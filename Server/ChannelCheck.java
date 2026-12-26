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
        Host.width = Host.depth = 1024;
        // A saved world reads dimension grids before vanilla registers entity types.
        Class.forName("Realms");
        checkSlopes();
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
        var players = List.of(new Mirrors.Player(first, new byte[]{65}, 1,0,1,2),
                              new Mirrors.Player(second, new byte[]{66}, 2,3,4,5));
        int size = Mirrors.collect(bytes, players);
        var b = ByteBuffer.wrap(bytes, 0, size).order(ByteOrder.LITTLE_ENDIAN);
        check(b.getInt() == 2 && b.getInt() == first.id && b.getInt()==1);
        check(b.getInt(41)==second.id && b.getInt(45)==2);
        b.position(78);
        check(b.getInt() == 0 && b.getInt() == 2);
        body(b, "distant_horizons:msg", sample);
        body(b, "wbmc:view", new byte[]{0});
        check(b.getInt() == 1 && b.getInt() == 1 && b.getInt() == 1000001);
        body(b, "wbmc:view", new byte[4099]);
        check(!b.hasRemaining() && Mirrors.collect(bytes, players) == 94);
        first.messages.add(decode("wbmc:view", new byte[4099]));
        second.messages.add(decode("wbmc:view", new byte[]{0}));
        Mirrors.collect(new byte[200], players);
        check(first.messages.size() == 1 && second.messages.isEmpty());
        Mirrors.collect(bytes, players);
        check(first.messages.isEmpty());
        checkDimensions();
        checkTerrainSave();
    }

    private static void checkSlopes() {
        byte[] raw=new byte[Realms.AREA*2];
        for(int z=0;z<128;z++) for(int x=0;x<128;x++)
            raw[z*128+x]=(byte)(x<48 ? 0 : x<64 ? 120 : 240);
        var surface=new Realms.Surface(raw);
        check(Realms.cell(false,64,64)==64*128+64 && Realms.cell(false,-1,-1)==55*128+55);
        check(Realms.cell(true,0,0)==63*128+64 && Realms.cell(true,100,0)==63*128+115);
        int last=Realms.LAVA;
        for(int x=-448;x<576;x++) {
            int h=surface.nether(x,64);
            if(x< -64) { check(h==0); continue; }
            check(h>Realms.LAVA && h>=last && h-last<=1);
            last=h;
        }
        check(last>85 && surface.nether(64,64)!=surface.nether(71,64));
    }
    private static void checkDimensions() {
        byte[] raw=new byte[2*Realms.AREA];
        var grids=new Realms.Surface(raw);
        check(Realms.top(grids,true,42,0)==44 && Realms.top(grids,true,100,0)==48);
        check(Realms.top(grids,true,20,0)==0);
        Arrays.fill(raw,Realms.AREA,raw.length,(byte)135);
        grids=new Realms.Surface(raw);
        check(Realms.top(grids,false,4,4)==0);
        check(Realms.block(false,0,42).b()==dga.H);
        check(Realms.block(false,0,0).b()==dga.F);
        check(Realms.top(grids,true,0,0)==60);
        check(Realms.top(grids,true,126,0)==0);
        int top=Realms.top(grids,true,42,0);
        check(Realms.block(true,top,top).b()==dga.I);
        check(Realms.block(true,top,top-3).b()==dga.aV);
        check(Realms.block(true,top,0).b()==dga.a);
        for(int y=0;y<256;y++) check(Realms.block(true,0,y).b()==dga.a);
        int frames=0;
        for(int x=-21;x<=21;x++) for(int z=-14;z<=14;z++) {
            check(Stronghold.protects(x+512,Stronghold.FLOOR+1,z+512));
            var block=Stronghold.state(x,1,z);
            if(block.b()==dga.fy) {
                frames++;
                check(block.c(din.b)==(x==2 ? ji.e : x==-2 ? ji.f : z==2 ? ji.c : ji.d));
            }
        }
        check(frames==12 && !Stronghold.protects(512,64,512));
    }

    // Exercise unversioned and dry-river saves without opening a world.
    private static void checkTerrainSave() throws Exception {
        var compressed = new ByteArrayOutputStream();
        try (var zip = new DeflaterOutputStream(compressed)) { zip.write(new byte[384*256*2]); }
        int key = (16384 << 15) | 16384;
        var bytes = new ByteArrayOutputStream();
        var out = new DataOutputStream(bytes);
        out.writeInt(0x57420202); out.writeInt(Host.width); out.writeInt(Host.depth); out.writeInt(1);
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
