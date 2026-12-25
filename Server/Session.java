import java.io.*;
import java.nio.*;
import java.nio.charset.StandardCharsets;
import java.nio.file.*;
import java.util.*;
import java.util.concurrent.*;
import java.util.zip.*;
import net.minecraft.server.MinecraftServer;

/** Minecraft 1.21.1 official server names. Only the server thread touches level data. */
public final class Session {
    private static final Path run = Path.of(System.getProperty("user.dir"));
    private static final int volume = 16 * 16 * 384;
    // A WorldBox load can reconstruct different raw heights even before a single edit.
    // Keep the saved MC base for conflict checks; only compare successive live frames for changes.
    private static final Map<Long,short[]> base = new HashMap<>(), sampled = new HashMap<>();
    private static volatile MinecraftServer server;
    private static Path work, world;
    private static boolean spawned;
    public static String config(String name) {
        return run.resolve(name.equals("server.properties") ? "embedded.properties" : name).toString();
    }
    public static void capture(MinecraftServer instance) { server = instance; }
    private static void copy(Path from, Path to) throws IOException {
        try (var paths = Files.walk(from)) {
            for (Path path : paths.toList()) {
                if (Files.isSymbolicLink(path)) throw new IOException("Unexpected link " + path);
                Path dest = to.resolve(from.relativize(path));
                if (Files.isDirectory(path)) Files.createDirectories(dest);
                else if (!path.getFileName().toString().equals("session.lock")) Files.copy(path,dest);
            }
        }
    }
    private static void discard(Path dir) throws IOException {
        try (var paths = Files.walk(dir)) {
            for (Path p : paths.sorted(Comparator.reverseOrder()).toList()) Files.delete(p);
        }
    }
    private static void open(String source) throws Exception {
        work = Files.createTempDirectory(run,"session-");
        world = work.resolve("world");
        if (!source.isEmpty()) {
            Path snapshot = Path.of(source).resolve("wbmc");
            if (Files.isRegularFile(snapshot.resolve("wb-base.gz"))) {
                copy(snapshot,world);
                try (var in = new DataInputStream(new GZIPInputStream(Files.newInputStream(world.resolve("wb-base.gz"))))) {
                    if (in.readInt()!=0x57420101) throw new IOException("Bad terrain snapshot");
                    int count = in.readInt();
                    if (count<1 || count>4) throw new IOException("Bad region size");
                    for (int k=0;k<count;k++) {
                        long key = in.readLong();
                        short[] cells = new short[volume];
                        for (int i=0;i<volume;i++) cells[i]=in.readShort();
                        base.put(key,cells);
                    }
                }
                spawned = true;
            }
        }
        net.minecraft.server.Main.main(new String[]{"--nogui","--universe",work.toString(),"--world","world"});
        if (server == null) throw new IOException("Server didn't start; check EULA and log");
        long until = System.nanoTime()+TimeUnit.SECONDS.toNanos(100);
        while (!server.aj()) {
            if (!server.az().isAlive() || System.nanoTime() > until) throw new IOException("Server startup failed");
            Thread.sleep(50);
        }
    }
    private static void save(Path dir) throws Exception {
        if (base.size()!=4 || !spawned) throw new IOException("Terrain not ready");
        server.b(true,true,true); // saveEverything(suppressLog, flush, force), includes players
        Path next = Files.createTempDirectory(dir,".wbmc-");
        Path previous = dir.resolve("wbmc-old-"+UUID.randomUUID());
        Path target = dir.resolve("wbmc");
        copy(world,next);
        try (var out = new DataOutputStream(new GZIPOutputStream(Files.newOutputStream(next.resolve("wb-base.gz"))))) {
            out.writeInt(0x57420101); out.writeInt(base.size());
            for (var entry : base.entrySet()) {
                out.writeLong(entry.getKey());
                for (short cell : entry.getValue()) out.writeShort(cell);
            }
        }
        if (Files.exists(target)) {
            if (!Files.isRegularFile(target.resolve("wb-base.gz"))) throw new IOException("Unrecognized wbmc directory");
            Files.move(target,previous);
        }
        try { Files.move(next,target); }
        catch (IOException e) { if (Files.exists(previous)) Files.move(previous,target); throw e; }
        if (Files.exists(previous)) discard(previous);
    }
    private static int terrain(byte[] data) {
        ByteBuffer b = ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN);
        int cx=b.getInt(), cz=b.getInt(), sx=b.getInt(), sy=b.getInt(), sz=b.getInt();
        long key = ((long)cx<<32) | (cz & 0xffffffffL);
        short[] old = base.get(key), next = new short[volume];
        b.asShortBuffer().get(next);
        short[] previous = sampled.put(key,next);
        if (old!=null && (previous==null || Arrays.equals(previous,next))) return 0;
        aqu level = server.I();
        int changed = 0;
        for (int i=0; i<volume; i++) {
            if (previous!=null && next[i]==previous[i]) continue;
            jd pos = new jd((cx<<4)+(i&15),(i>>8)-64,(cz<<4)+((i>>4)&15));
            int actual = dfy.i(level.a_(pos));
            int wanted = Short.toUnsignedInt(next[i]);
            // Three-way merge: mined air, builds and vanilla simulation take precedence over the old base.
            // Don't advance an edited cell's base: terrain may recede to air then rise again.
            if (old!=null && actual!=Short.toUnsignedInt(old[i])) continue;
            if (actual!=wanted && level.a(pos,dfy.a(wanted),2|16|32)) changed++;
            if (old!=null) old[i]=next[i];
        }
        if (old==null) base.put(key,next.clone());
        if (!spawned && base.size()==4) {
            level.a(new jd(sx,sy,sz),0f);
            spawned=true;
        }
        return changed;
    }
    public static int exchange(int op, byte[] data) throws Exception {
        if (op==1) {
            open(new String(data,StandardCharsets.UTF_8));
            if (base.isEmpty()) return 0;
            long key = Collections.min(base.keySet());
            return 1 + ((int)(key>>>32)<<16) + (int)key;
        }
        if (op==4) {
            if (server!=null) {
                server.a(false); // request vanilla stop, not System.exit
                server.az().join(20000);
                if (server.az().isAlive()) throw new IOException("Server still stopping");
            }
            if (work!=null) discard(work);
            return 0;
        }
        if (!server.x()) throw new IOException("Server stopped");
        var task = new FutureTask<Integer>(() -> {
            if (op==2) return terrain(data);
            if (op==3) { save(Path.of(new String(data,StandardCharsets.UTF_8))); return 0; }
            throw new IllegalArgumentException("Unknown operation");
        });
        server.execute(task);
        return task.get(60,TimeUnit.SECONDS);
    }
}
