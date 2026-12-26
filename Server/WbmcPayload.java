package net.minecraft.server.network;

import net.minecraft.network.FriendlyByteBuf;
import net.minecraft.network.codec.StreamCodec;
import net.minecraft.network.protocol.common.custom.CustomPacketPayload;
import net.minecraft.resources.ResourceLocation;

record WbmcPayload(ResourceLocation channel, byte[] bytes) implements CustomPacketPayload {
    public CustomPacketPayload.Type<WbmcPayload> type() { return new CustomPacketPayload.Type<>(channel); }

    static StreamCodec<FriendlyByteBuf, WbmcPayload> codec(ResourceLocation id) {
        return CustomPacketPayload.codec((WbmcPayload packet, FriendlyByteBuf buf) -> {
            if (packet.bytes.length > 1048576) throw new IllegalArgumentException("Oversized " + id);
            buf.writeBytes(packet.bytes);
        }, buf -> {
            int n = buf.readableBytes();
            if (n > 1048576) throw new IllegalArgumentException("Oversized " + id);
            byte[] data = new byte[n];
            buf.readBytes(data);
            return new WbmcPayload(id, data);
        });
    }
}
