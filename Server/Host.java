import java.io.*;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.lang.reflect.*;
import java.net.*;
import java.nio.file.*;
import java.util.*;

/** One VM for WorldBox, a fresh vanilla class loader for each loaded world. */
public final class Host {
    private static final Path run = Path.of(System.getProperty("user.dir"));
    private static final PrintStream out = System.out, err = System.err;
    private static URLClassLoader loader;
    private static Method exchange;
    public static volatile byte[] registration, dimensions;
    private record Request(int key, java.util.concurrent.CompletableFuture<byte[]> result) {}
    private static final java.util.concurrent.BlockingQueue<Request> requests = new java.util.concurrent.LinkedBlockingQueue<>();
    public static volatile int width,depth,spawnX,spawnY,spawnZ;
    private static Request serving; // owned by the attached terrain thread
    public static void watch(int key) { request(key | (1<<30)); }
    public static byte[] terrain(int x,int z) {
        if (Math.abs(x)>=16384 || Math.abs(z)>=16384) throw new IllegalArgumentException("Outside supported map");
        return request(((x+16384)<<15)|(z+16384));
    }
    private static byte[] request(int key) {
        var request = new Request(key,new java.util.concurrent.CompletableFuture<>());
        requests.add(request);
        try { return request.result.get(30,java.util.concurrent.TimeUnit.SECONDS); }
        catch (Exception e) { throw new IllegalStateException("WorldBox chunk key "+key,e); }
    }
    static URLClassLoader gameLoader(Path rt) throws IOException {
        var urls = new ArrayList<URL>();
        urls.add(rt.resolve("game").toUri().toURL());
        urls.add(rt.resolve("local-1.21.1.jar").toUri().toURL());
        try (var paths = Files.walk(rt.resolve("libraries"))) {
            for (var p : paths.filter(f -> f.toString().endsWith(".jar")).sorted().toList()) urls.add(p.toUri().toURL());
        }
        return new URLClassLoader(urls.toArray(URL[]::new), Host.class.getClassLoader());
    }
    public static int call(int op, byte[] data) {
        var thread = Thread.currentThread();
        var original = thread.getContextClassLoader();
        try {
            if (op == 9 && loader == null) {
                if (data.length != 2*128*128) throw new IOException("Missing WorldBox dimension grids");
                dimensions=data;
                return 0;
            }
            if (op == 6) {
                var b=ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN);
                width=b.getInt(); depth=b.getInt(); spawnX=b.getInt(); spawnY=b.getInt(); spawnZ=b.getInt();
                if (!b.hasRemaining()) throw new IOException("Missing C# channel registration");
                registration=Arrays.copyOfRange(data,b.position(),data.length);
                return 0;
            }
            if (op == 5) {
                if (serving != null) {
                    if (data.length==0) serving.result.completeExceptionally(new IOException("Chunk build failed"));
                    else serving.result.complete(data);
                }
                serving=requests.poll(100,java.util.concurrent.TimeUnit.MILLISECONDS);
                return serving==null ? 0 : serving.key;
            }
            if (op == 1) {
                if (loader != null) throw new IllegalStateException("Previous world still active");
                System.setIn(InputStream.nullInputStream());
                System.setProperty("log4j.configurationFile",run.resolveSibling("log4j2.xml").toUri().toString());
                loader = gameLoader(run.resolveSibling("runtime"));
                exchange = loader.loadClass("Session").getMethod("exchange",int.class,byte[].class);
            }
            if (exchange == null && op == 4) return 0;
            thread.setContextClassLoader(loader);
            int result = (int)exchange.invoke(null,op,data);
            if (op == 4) {
                System.setOut(out); System.setErr(err);
                exchange = null;
                loader.close(); loader = null;
            }
            return result;
        } catch (Throwable t) {
            try (var log = new PrintStream(Files.newOutputStream(run.resolve("host.log"), StandardOpenOption.APPEND, StandardOpenOption.CREATE))) {
                t.printStackTrace(log);
            } catch (IOException failure) { t.printStackTrace(err); }
            return -1;
        } finally { thread.setContextClassLoader(original); }
    }
}
