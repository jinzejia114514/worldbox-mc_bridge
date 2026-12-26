package net.minecraft.server.network;

import net.minecraft.network.Connection;
import net.neoforged.neoforge.network.registration.NetworkRegistry;
import java.util.LinkedHashMap;
import java.util.function.Consumer;
import java.util.function.Predicate;
import net.minecraft.network.protocol.common.ClientboundCustomPayloadPacket;
import net.neoforged.neoforge.network.event.RegisterPayloadHandlersEvent;
import net.neoforged.neoforge.network.handling.IPayloadContext;
import net.neoforged.neoforge.network.payload.MinecraftRegisterPayload;
import net.minecraft.network.protocol.common.custom.CustomPacketPayload;
import java.nio.charset.StandardCharsets;
import java.util.Set;
import java.util.Arrays;
import java.util.stream.Collectors;
import net.minecraft.resources.ResourceLocation;
import net.minecraft.server.level.ServerPlayer;
import java.util.UUID;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicInteger;

/** The configuration and play listeners share one Connection, including across respawns. */
public final class WbmcChannels {
    private static final Set<ResourceLocation> channels = Arrays.stream(
        new String(BridgeHost.registration, StandardCharsets.UTF_8).split("\0"))
        .map(ResourceLocation::parse).collect(Collectors.toUnmodifiableSet());

    public static void register(RegisterPayloadHandlersEvent event) {
        // Forgified Fabric API registers Connector payloads as "1.0". NeoForge compares strings.
        var view = event.registrar("1.0").optional();
        var dh = event.registrar("1").optional();
        for (var id : channels) {
            var registrar = id.getNamespace().equals("wbmc") ? view : dh;
            registrar.commonBidirectional(new CustomPacketPayload.Type<WbmcPayload>(id),
                WbmcPayload.codec(id), WbmcChannels::incoming);
        }
    }

    static final class Peer {
        final UUID uuid;
        final int id = next.incrementAndGet();
        final ArrayBlockingQueue<WbmcPayload> messages = new ArrayBlockingQueue<>(256);
        final ArrayBlockingQueue<Mirrors.Action> actions = new ArrayBlockingQueue<>(32);
        Diplomacy shop;
        int lastUse = -100, life;
        private ServerPlayer current;
        private net.minecraft.world.level.Level currentLevel;
        int life(ServerPlayer player) {
            // Vanilla can retain the entity id across respawns.
            if (current!=player || currentLevel!=player.level()) {
                currentLevel=player.level();
                current=player;
                lastUse=-100;
                life++;
            }
            return life;
        }
        // DH needs both LevelInit and SessionConfig, in order. Never queue LOD or audio data.
        private final LinkedHashMap<String,ClientboundCustomPayloadPacket> pending = new LinkedHashMap<>();
        private int ticks;
        Peer(UUID uuid) { this.uuid = uuid; }

        void send(ServerPlayer player, ClientboundCustomPayloadPacket packet, WbmcPayload payload) {
            var id = payload.channel();
            if (NetworkRegistry.hasChannel(player.connection, id)) {
                if (!pending.isEmpty()) drain(id::equals, player.connection::send);
                player.connection.send(packet);
            } else defer(packet);
        }

        void defer(ClientboundCustomPayloadPacket packet) {
            if (ticks >= 200) return;
            var payload = (WbmcPayload)packet.payload();
            byte[] bytes = payload.bytes();
            switch (payload.channel().toString()) {
                case "wbmc:view" -> {
                    if (bytes.length == 2 && bytes[0] == 4 && bytes[1] == 6)
                        pending.putIfAbsent("view", packet);
                }
                case "distant_horizons:msg" -> {
                    if (bytes.length >= 4 && bytes[0] == 0 && bytes[1] == 17 && bytes[2] == 0) {
                        if (bytes[3] == 2) pending.putIfAbsent("level", packet);
                        if (bytes[3] == 4) pending.putIfAbsent("config", packet);
                    }
                }
            }
        }

        void flush(ServerPlayer player) {
            if (ticks++ >= 200) { pending.clear(); return; }
            if (!pending.isEmpty())
                drain(id -> NetworkRegistry.hasChannel(player.connection, id), player.connection::send);
        }

        void drain(Predicate<ResourceLocation> ready, Consumer<ClientboundCustomPayloadPacket> send) {
            pending.values().removeIf(packet -> {
                if (!ready.test(packet.payload().type().id())) return false;
                send.accept(packet);
                return true;
            });
        }
    }
    private static final AtomicInteger next = new AtomicInteger();
    private static final ConcurrentMap<Connection, Peer> peers = new ConcurrentHashMap<>();

    public static void configure(ServerCommonPacketListenerImpl listener) {
        peers.put(listener.connection, new Peer(listener.playerProfile().getId()));
        // C# supplies the registration before the JVM opens the world. Never wait for a poll here.
        listener.send(new ClientboundCustomPayloadPacket(new MinecraftRegisterPayload(channels)));
    }

    public static void disconnect(ServerCommonPacketListenerImpl listener) { peers.remove(listener.connection); }

    static Peer peer(ServerPlayer player) {
        Peer peer = peers.get(player.connection.connection);
        return peer != null && peer.uuid.equals(player.getGameProfile().getId()) ? peer : null;
    }

    private static void incoming(WbmcPayload payload, IPayloadContext context) {
        Peer peer = peers.get(context.connection());
        if (peer != null && !peer.messages.offer(payload))
            System.err.println("[WBMC] channel queue full for " + peer.uuid);
    }
}
