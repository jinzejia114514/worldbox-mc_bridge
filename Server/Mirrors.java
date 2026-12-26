package net.minecraft.server.network;

import net.minecraft.network.ProtocolInfo;
import net.minecraft.network.RegistryFriendlyByteBuf;
import net.minecraft.network.VarInt;
import net.minecraft.network.protocol.common.ClientboundCustomPayloadPacket;
import net.minecraft.network.protocol.game.ClientGamePacketListener;
import net.minecraft.network.protocol.game.GameProtocols;
import net.minecraft.network.protocol.game.ServerboundInteractPacket;
import net.minecraft.resources.ResourceKey;
import net.minecraft.server.level.ServerLevel;
import net.minecraft.server.level.ServerPlayer;
import net.minecraft.world.InteractionHand;
import net.minecraft.world.entity.Entity;
import net.minecraft.world.level.Level;
import net.minecraft.world.phys.Vec3;
import io.netty.buffer.Unpooled;
import java.nio.*;
import java.nio.charset.StandardCharsets;
import java.util.*;
import net.minecraft.server.MinecraftServer;

/** Only the game thread sees vanilla players. The attached worker sees immutable positions and queues. */
public final class Mirrors {
    // Overworld positions are continuous MC coordinates for the entity mirror.
    // Side maps use the exact terrain projection, including the End's curved ring.
    // Mirrors >= 1,000,000: attack, negative: use. 0/2: trade/reparations (value = kingdom). 3: delivery ticket.
    record Action(int target, long value) {}
    record Vitals(int life, float health, float attack, int armor, int kills, int mode, long merchant) {}
    record Player(WbmcChannels.Peer peer, byte[] name, int dimension, double x, double y, double z, Vitals vitals) {}
    private static int dimension(ServerPlayer player) {
        var key=player.serverLevel().dimension();
        return key==Level.OVERWORLD ? 0 : key==Level.NETHER ? 1 : key==Level.END ? 2 : -1;
    }
    private static volatile List<Player> online = List.of();
    private static ProtocolInfo<ClientGamePacketListener> protocol;

    public static void tick(MinecraftServer server) {
        if (server.getPlayerList() == null) return;
        var players = new ArrayList<Player>();
        for (ServerPlayer p : server.getPlayerList().getPlayers()) {
            int dim = dimension(p);
            var peer = WbmcChannels.peer(p);
            if (peer == null || dim < 0) continue;
            peer.flush(p);
            double x=p.getX(), z=p.getZ();
            if (dim != 0) {
                int cell=Realms.cell(dim==2,(int)Math.floor(x),(int)Math.floor(z));
                x=cell%Realms.N;
                z=Realms.N-1-cell/Realms.N;
            }
            players.add(new Player(peer, p.getGameProfile().getName().getBytes(StandardCharsets.UTF_8), dim, x, p.getY(), z, Diplomacy.snapshot(p,peer,dim)));
        }
        online = players;
    }

    static int collect(byte[] target) { return collect(target, online); }

    // Little endian: complete roster first, then per-player actions and MC payload bodies.
    // Divide the remaining space fairly. Leave a packet queued if it does not fit.
    static int collect(byte[] target, List<Player> players) {
        var b = ByteBuffer.wrap(target).order(ByteOrder.LITTLE_ENDIAN);
        b.putInt(players.size());
        for (var p : players) {
            b.putInt(p.peer.id).putInt(p.dimension).putDouble(p.x).putDouble(p.y).putDouble(p.z).putInt(p.name.length).put(p.name);
            var v=p.vitals;
            b.putInt(v.life).putFloat(v.health).putFloat(v.attack).putInt(v.armor).putInt(v.kills).putInt(v.mode).putLong(v.merchant);
        }
        int left = players.size();
        for (var p : players) {
            int limit = b.position() + b.remaining() / left--;
            int start = b.position(), hits = 0, messages = 0;
            b.putInt(0).putInt(0);
            while (hits < 32 && b.position() + 12 <= limit) {
                Action hit = p.peer.actions.poll();
                if (hit == null) break;
                b.putInt(hit.target).putLong(hit.value);
                hits++;
            }
            for (WbmcPayload message; messages < 256 && (message = p.peer.messages.peek()) != null;) {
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

    public static Entity target(ServerboundInteractPacket packet, ServerLevel level, ServerPlayer player) {
        Entity real = packet.getTarget(level);
        if (real == null && level.dimension() == Level.OVERWORLD && player.isAlive() && !player.isSpectator() && packet.wbmcId() >= 1_000_000) {
            var peer = WbmcChannels.peer(player);
            if (peer != null) {
                int life=peer.life(player);
                packet.dispatch(new ServerboundInteractPacket.Handler() {
                    public void onInteraction(InteractionHand hand) {
                        // Vanilla sends INTERACT_AT then INTERACT and can retry with the other hand.
                        if (hand!=InteractionHand.MAIN_HAND || player.tickCount-peer.lastUse<6 || peer.shop!=null) return;
                        peer.lastUse=player.tickCount;
                        peer.actions.offer(new Action(-packet.wbmcId(),life));
                    }
                    public void onInteraction(InteractionHand hand, Vec3 point) { onInteraction(hand); }
                    public void onAttack() { peer.actions.offer(new Action(packet.wbmcId(),life)); }
                });
            }
        }
        return real;
    }

    // C# sends ordinary length-prefixed play frames, including custom payload packets.
    static void deliver(MinecraftServer server, byte[] batch) {
        var b = Unpooled.wrappedBuffer(batch);
        try {
            int id = b.readIntLE();
            int dim = b.readUnsignedByte();
            for (ServerPlayer player : server.getPlayerList().getPlayers()) {
                var peer = WbmcChannels.peer(player);
                if (peer == null || peer.id != id || dimension(player) != dim) continue;
                if (protocol == null) protocol = GameProtocols.CLIENTBOUND_TEMPLATE.bind(RegistryFriendlyByteBuf.decorator(server.overworld().registryAccess(), net.neoforged.neoforge.network.connection.ConnectionType.OTHER));
                while (b.isReadable()) {
                    var frame = b.readSlice(VarInt.read(b));
                    var packet = protocol.codec().decode(frame);
                    if (frame.isReadable()) throw new IllegalArgumentException("Trailing play packet bytes");
                    if (packet instanceof ClientboundCustomPayloadPacket custom && custom.payload() instanceof WbmcPayload payload)
                        peer.send(player, custom, payload);
                    else player.connection.send(packet);
                }
                return;
            }
        } catch (RuntimeException e) {
            System.err.println("[WBMC] play packet relay failed");
            e.printStackTrace(System.err);
        } finally { b.release(); }
    }
}
