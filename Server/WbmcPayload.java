import java.nio.charset.StandardCharsets;
import java.util.*;

/** Only the fallback codec changes. Vanilla still selects known payloads and writes the identifier. */
record WbmcPayload(akr channel, byte[] bytes) implements aaj {
    private static final Set<String> channels = Set.copyOf(Arrays.asList(
        new String(Host.registration, StandardCharsets.UTF_8).split("\0")));

    public aaj.b<WbmcPayload> a() { return new aaj.b<>(channel); }

    static yx<vw, ? extends aaj> codec(akr id, int maximum) {
        String name = id.toString();
        if (!name.equals("minecraft:register") && !channels.contains(name)) return aak.a(id, maximum);
        return aaj.a((WbmcPayload packet, vw buf) -> {
            if (packet.bytes.length > maximum) throw new IllegalArgumentException("Oversized " + name);
            buf.writeBytes(packet.bytes);
        }, buf -> {
            int n = buf.readableBytes();
            if (n > maximum) throw new IllegalArgumentException("Oversized " + name);
            byte[] data = new byte[n];
            buf.readBytes(data);
            return new WbmcPayload(id, data);
        });
    }
}
