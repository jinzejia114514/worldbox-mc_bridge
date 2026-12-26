import java.nio.file.Path;
import java.nio.charset.StandardCharsets;

/** Load without starting a world or opening a port. Use Host's actual parent delegation. */
public final class Verify {
    public static void main(String[] args) throws Exception {
        Host.registration = "distant_horizons:msg\0wbmc:view\0wbmc:sound\0".getBytes(StandardCharsets.UTF_8);
        try (var loader = Host.gameLoader(Path.of(System.getProperty("user.dir")).getParent())) {
            Thread.currentThread().setContextClassLoader(loader);
            if (loader.loadClass("Host") != Host.class) throw new AssertionError("Detached Host");
            for (String name : new String[]{"net.minecraft.server.Main","net.minecraft.server.MinecraftServer",
                    "aur","ars","aru","arr","dwb","dvi","ahd","aab","zn","Session","Terrain",
                    "WbmcChannels","WbmcPayload","Mirrors","Mirrors$1","Realms","Stronghold","dxb"}) {
                Class<?> type = Class.forName(name, false, loader);
                if (type.getClassLoader() != loader) throw new AssertionError(name);
                type.getDeclaredMethods();
            }
            var out = System.out;
            loader.loadClass("ChannelCheck").getMethod("run").invoke(null);
            out.println("PASS class verification, payload codecs, player batches, leaves, terrain saves, dimensions and stronghold");
        }
    }
}
