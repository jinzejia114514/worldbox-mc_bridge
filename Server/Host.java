import java.io.*;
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
    private static URL url(Path p) throws IOException { return p.toUri().toURL(); }
    public static int call(int op, byte[] data) {
        var thread = Thread.currentThread();
        var original = thread.getContextClassLoader();
        try {
            if (op == 1) {
                if (loader != null) throw new IllegalStateException("Previous world still active");
                System.setIn(InputStream.nullInputStream());
                System.setProperty("log4j.configurationFile",run.resolveSibling("log4j2.xml").toUri().toString());
                var rt = run.resolveSibling("runtime");
                var urls = new ArrayList<URL>();
                urls.add(url(rt.resolve("game")));
                urls.add(url(rt.resolve("local-1.21.1.jar")));
                try (var paths = Files.walk(rt.resolve("libraries"))) {
                    for (var p : paths.filter(f -> f.toString().endsWith(".jar")).sorted().toList()) urls.add(url(p));
                }
                loader = new URLClassLoader(urls.toArray(URL[]::new),ClassLoader.getPlatformClassLoader());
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
