package net.minecraft.server.network;

import net.minecraft.SharedConstants;
import net.minecraft.core.Direction;
import net.minecraft.network.ConnectionProtocol;
import net.minecraft.network.FriendlyByteBuf;
import net.minecraft.network.protocol.common.ClientboundCustomPayloadPacket;
import net.minecraft.network.protocol.common.ServerboundCustomPayloadPacket;
import net.minecraft.network.protocol.common.custom.CustomPacketPayload;
import net.minecraft.network.protocol.common.custom.DiscardedPayload;
import net.minecraft.resources.ResourceLocation;
import net.minecraft.server.Bootstrap;
import net.minecraft.world.level.levelgen.feature.Feature;
import net.minecraft.world.level.block.Block;
import net.minecraft.world.level.block.Blocks;
import net.minecraft.world.level.block.EndPortalFrameBlock;
import net.minecraft.world.level.block.LeavesBlock;
import net.minecraft.world.level.block.state.BlockState;
import net.neoforged.neoforge.network.negotiation.NegotiableNetworkComponent;
import net.neoforged.neoforge.network.negotiation.NetworkComponentNegotiator;
import net.neoforged.neoforge.network.registration.NetworkRegistry;
import net.neoforged.neoforge.network.registration.PayloadRegistration;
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

    @SuppressWarnings("unchecked")
    private static void checkNegotiation() throws ReflectiveOperationException {
        // Read the actual server registrations without loading client-only packet listeners.
        var field = NetworkRegistry.class.getDeclaredField("PAYLOAD_REGISTRATIONS");
        field.setAccessible(true);
        var registrations = (Map<ConnectionProtocol, Map<ResourceLocation, PayloadRegistration<?>>>)field.get(null);
        var view = new NegotiableNetworkComponent(ResourceLocation.parse("wbmc:view"), "1.0", Optional.empty(), true);
        var sound = new NegotiableNetworkComponent(ResourceLocation.parse("wbmc:sound"), "1.0", Optional.empty(), true);
        var dh = new NegotiableNetworkComponent(ResourceLocation.parse("distant_horizons:msg"), "1", Optional.empty(), true);
        for (var phase : List.of(ConnectionProtocol.CONFIGURATION, ConnectionProtocol.PLAY)) {
            var server = registrations.get(phase).values().stream()
                .filter(c -> c.id().getNamespace().equals("wbmc") || c.id().equals(dh.id()))
                .map(NegotiableNetworkComponent::new).toList();
            check(server.size() == 3);
            for (var client : List.of(List.<NegotiableNetworkComponent>of(), List.of(dh), List.of(view, sound, dh))) {
                var result = NetworkComponentNegotiator.negotiate(server, client);
                if (!result.success() || result.components().size() != client.size())
                    throw new AssertionError(phase + " channel negotiation failed: " + result.failureReasons());
            }
        }
    }

    private static WbmcPayload decode(String name, byte[] data) {
        var buf = new FriendlyByteBuf(Unpooled.buffer());
        try {
            buf.writeResourceLocation(ResourceLocation.parse(name));
            buf.writeBytes(data);
            var payload = ServerboundCustomPayloadPacket.STREAM_CODEC.decode(buf).payload();
            check(!buf.isReadable());
            if (name.equals("test:ignored")) {
                check(payload instanceof DiscardedPayload);
                return null;
            }
            var captured = (WbmcPayload)payload;
            check(captured.channel().toString().equals(name) && Arrays.equals(data, captured.bytes()));
            ClientboundCustomPayloadPacket.CONFIG_STREAM_CODEC.encode(buf, new ClientboundCustomPayloadPacket(captured));
            check(buf.readResourceLocation().equals(captured.channel()) && buf.readableBytes() == data.length);
            byte[] result = new byte[data.length];
            buf.readBytes(result);
            check(Arrays.equals(result, data));
            return captured;
        } finally { buf.release(); }
    }

    public static void run() throws Exception {
        // A saved world reads dimension grids before vanilla registers entity types.
        Class.forName(Realms.class.getName());
        checkSlopes();
        SharedConstants.tryDetectVersion();  // SharedConstants.tryDetectVersion
        Bootstrap.bootStrap();
        net.neoforged.neoforge.server.loading.ServerModLoader.load();
        checkNegotiation();
        // Only the map and its one-chunk margin acquire per-chunk save records.
        check(Terrain.tracked(32,32) && Terrain.tracked(-1,-1) && Terrain.tracked(64,64));
        check(!Terrain.tracked(-2,0) && !Terrain.tracked(0,65) && !Terrain.tracked(96,-32));
        check(Terrain.underground(Feature.ORE) && Terrain.underground(Feature.SCATTERED_ORE));
        check(!Terrain.underground(Feature.TREE) && !Terrain.underground(Feature.HUGE_RED_MUSHROOM));
        var axis = net.minecraft.world.level.block.RotatedPillarBlock.AXIS;
        check(Block.stateById(145).is(Blocks.CHERRY_LOG) && Block.stateById(145).getValue(axis)==Direction.Axis.X);
        check(Block.stateById(147).is(Blocks.CHERRY_LOG) && Block.stateById(147).getValue(axis)==Direction.Axis.Z);
        check(Block.stateById(146).is(Blocks.CHERRY_LOG) && Block.stateById(404).is(Blocks.CHERRY_LEAVES));
        for (int id = 264; id <= 460; id += 28) {
            BlockState leaf = Block.stateById(id);
            check(Terrain.naturalLeaf(leaf) && leaf.getValue(LeavesBlock.DISTANCE) == 7);
            BlockState placed = leaf.setValue(LeavesBlock.PERSISTENT, true);
            check(!Terrain.naturalLeaf(placed) && Terrain.preserveLeaf(placed, leaf));
            check(!Terrain.preserveLeaf(leaf, Block.stateById(0)));
        }
        var first = new WbmcChannels.Peer(UUID.randomUUID());
        var second = new WbmcChannels.Peer(UUID.randomUUID());
        var level = new ClientboundCustomPayloadPacket(decode("distant_horizons:msg", new byte[]{0,17,0,2}));
        var config = new ClientboundCustomPayloadPacket(decode("distant_horizons:msg", new byte[]{0,17,0,4}));
        var view = new ClientboundCustomPayloadPacket(decode("wbmc:view", new byte[]{4,6}));
        first.defer(level);
        first.defer(view);
        first.defer(config);
        first.defer(level);
        first.defer(new ClientboundCustomPayloadPacket(decode("distant_horizons:msg", new byte[]{0,17,0,10})));
        first.defer(new ClientboundCustomPayloadPacket(decode("wbmc:sound", new byte[]{1})));
        var sent = new ArrayList<ClientboundCustomPayloadPacket>();
        first.drain(id -> id.toString().equals("distant_horizons:msg"), sent::add);
        check(sent.equals(List.of(level, config)));
        first.drain(id -> true, sent::add);
        check(sent.equals(List.of(level, config, view)));
        byte[] sample = {0,17,0,4,0,-1,0,1};
        decode("test:ignored", sample);
        decode("wbmc:sound", sample);
        first.messages.add(decode("distant_horizons:msg", sample));
        first.messages.add(decode("wbmc:view", new byte[]{0}));
        second.messages.add(decode("wbmc:view", new byte[4099]));
        second.actions.add(new Mirrors.Action(1000001,12));
        second.actions.add(new Mirrors.Action(-1000001,12));
        second.actions.add(new Mirrors.Action(0,9876543210L));
        second.actions.add(new Mirrors.Action(2,9876543210L));
        byte[] bytes = new byte[16384];
        check(Mirrors.collect(bytes) == 4 && ByteBuffer.wrap(bytes).getInt() == 0);
        var stats = new Mirrors.Vitals(12,0.75f,7f,17,9,0,99);
        var players = List.of(new Mirrors.Player(first, new byte[]{65}, 1,0,1,2,stats),
                              new Mirrors.Player(second, new byte[]{66}, 2,3,4,5,stats));
        int size = Mirrors.collect(bytes, players);
        var b = ByteBuffer.wrap(bytes, 0, size).order(ByteOrder.LITTLE_ENDIAN);
        check(b.getInt() == 2 && b.getInt() == first.id && b.getInt()==1);
        b.position(41);
        check(b.getInt()==12 && b.getFloat()==0.75f && b.getFloat()==7f && b.getInt()==17 && b.getInt()==9 && b.getInt()==0 && b.getLong()==99);
        check(b.getInt()==second.id && b.getInt()==2);
        b.position(142);
        check(b.getInt() == 0 && b.getInt() == 2);
        body(b, "distant_horizons:msg", sample);
        body(b, "wbmc:view", new byte[]{0});
        check(b.getInt()==4 && b.getInt()==1 && b.getInt()==1000001 && b.getLong()==12);
        check(b.getInt()==-1000001 && b.getLong()==12 && b.getInt()==0 && b.getLong()==9876543210L);
        check(b.getInt()==2 && b.getLong()==9876543210L);
        body(b, "wbmc:view", new byte[4099]);
        check(!b.hasRemaining() && Mirrors.collect(bytes, players) == 158);
        first.messages.add(decode("wbmc:view", new byte[4099]));
        second.messages.add(decode("wbmc:view", new byte[]{0}));
        Mirrors.collect(new byte[300], players);
        check(first.messages.size() == 1 && second.messages.isEmpty());
        Mirrors.collect(bytes, players);
        check(first.messages.isEmpty());
        Diplomacy.checkOffers();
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
        check(Realms.block(false,0,42).getBlock()==Blocks.LAVA);
        check(Realms.block(false,0,0).getBlock()==Blocks.BEDROCK);
        check(Realms.top(grids,true,0,0)==60);
        check(Realms.top(grids,true,126,0)==0);
        int top=Realms.top(grids,true,42,0);
        check(Realms.block(true,top,top).getBlock()==Blocks.SAND);
        check(Realms.block(true,top,top-3).getBlock()==Blocks.SANDSTONE);
        check(Realms.block(true,top,0).getBlock()==Blocks.AIR);
        for(int y=0;y<256;y++) check(Realms.block(true,0,y).getBlock()==Blocks.AIR);
        int frames=0;
        for(int x=-21;x<=21;x++) for(int z=-14;z<=14;z++) {
            check(Stronghold.protects(x+512,Stronghold.FLOOR+1,z+512));
            var block=Stronghold.state(x,1,z);
            if(block.getBlock()==Blocks.END_PORTAL_FRAME) {
                frames++;
                check(block.getValue(EndPortalFrameBlock.FACING)==(x==2 ? Direction.WEST : x==-2 ? Direction.EAST : z==2 ? Direction.NORTH : Direction.SOUTH));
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
        out.writeInt(0x57420202); out.writeInt(BridgeHost.width); out.writeInt(BridgeHost.depth); out.writeInt(1);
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
                for (int i=0; i<50 && request==0; i++) request = BridgeHost.call(5, new byte[0]);
                check(request == (key | (1 << 30)));
                check(BridgeHost.call(5, new byte[]{1}) == 0);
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
