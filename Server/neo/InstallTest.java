import java.io.IOException;
import java.net.URI;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.*;

// Offline regression checks. Compile together with Install.java into a temporary directory.
public class InstallTest extends Install {
    final List<String> calls = new ArrayList<>();
    static final String OFFICIAL = "https://official.invalid/a", MIRROR = "https://mirror.invalid/a";
    static final byte[] VALID = {1, 2, 3};

    @Override void download(URI url, Path part) throws IOException {
        calls.add(url.toString());
        if (url.toString().equals(OFFICIAL)) throw new IOException("Simulated timeout");
        Files.write(part, VALID);
    }

    static void check(boolean value) {
        if (!value) throw new AssertionError();
    }

    void test(Path folder) throws Exception {
        var dest = folder.resolve("lib.jar");
        var hash = HexFormat.of().formatHex(MessageDigest.getInstance("SHA-1").digest(VALID));
        fetch(dest, hash, null, OFFICIAL, MIRROR);
        fetch(dest, hash, null, OFFICIAL, MIRROR);
        check(calls.equals(List.of(OFFICIAL, MIRROR)));
        Files.delete(dest);
        calls.clear();
        unavailable.clear();
        mirror = true;
        fetch(dest, hash, null, OFFICIAL, MIRROR);
        check(calls.equals(List.of(MIRROR)));
        calls.clear();
        try {
            fetch(dest, "0".repeat(40), null, OFFICIAL, MIRROR);
            throw new AssertionError("Bad digest accepted");
        } catch (IOException expected) {
            check(valid(dest, hash) && calls.equals(List.of(MIRROR, OFFICIAL)));
        }
        calls.clear();
        var local = Files.move(dest, folder.resolve("cache.jar"));
        offline = true;
        try {
            fetch(dest, hash, null, OFFICIAL, MIRROR);
            throw new AssertionError("Missing offline file accepted");
        } catch (IOException expected) { check(!Files.exists(dest)); }
        fetch(dest, hash, local, OFFICIAL, MIRROR);
        check(valid(dest, hash) && calls.isEmpty());
        Files.delete(local);
        Files.delete(dest);
    }

    public static void main(String[] args) throws Exception {
        var folder = Files.createTempDirectory("wbmc-test-");
        try { new InstallTest().test(folder); }
        finally { Files.delete(folder); }
        System.out.println("PASS fallback, mirror, checksums, offline cache and temporary file cleanup");
    }
}
