import java.io.*;
import java.net.*;
import java.nio.channels.FileChannel;
import java.nio.file.*;
import java.security.*;
import java.util.*;
import java.util.jar.JarFile;
import java.util.zip.ZipFile;
import static java.nio.file.StandardCopyOption.REPLACE_EXISTING;
import static java.nio.file.StandardOpenOption.*;

// Run from Server with a JDK 21. No shell, PATH lookup or additional runtime.
public class Install {
    static final Path ROOT = Path.of("").toAbsolutePath(), RT = ROOT.resolve("runtime");
    static final Path NEO = RT.resolve("neo"), LIBS = NEO.resolve("libraries");
    static final Path INSTALLER = RT.resolve("neo-installer.jar");
    static final String VERSION = "21.1.265";
    static final String BMCL = "https://bmclapi2.bangbang93.com/";
    static final String JAVA = Path.of(System.getProperty("java.home"), "bin", "java.exe").toString();
    boolean mirror, offline;
    Path cache;
    final Set<String> unavailable = new HashSet<>();

    public static void main(String[] args) throws Exception {
        if (Runtime.version().feature() != 21 || !"amd64".equals(System.getProperty("os.arch")))
            throw new IllegalStateException("Requires Windows x64 JDK 21: " + JAVA);
        var app = new Install();
        for (int i = 0; i < args.length; i++) {
            switch (args[i]) {
                case "--mirror" -> app.mirror = true;
                case "--offline" -> app.offline = true;
                case "--cache" -> app.cache = Path.of(args[++i]).toRealPath();
                default -> throw new IllegalArgumentException("Unknown argument " + args[i]);
            }
        }
        if (!Files.isRegularFile(ROOT.resolve("neo/Deploy.java")))
            throw new IOException("Run java Install.java in the Server directory");
        Files.createDirectories(NEO);
        try (var channel = FileChannel.open(RT.resolve("setup.lock"), CREATE, WRITE);
             var lock = channel.tryLock()) {
            if (lock == null) throw new IOException("Another server installation is running");
            Path pending = ROOT.resolve("runtime.pending");
            Files.writeString(pending, "Installing");
            System.out.println("Using JDK " + Runtime.version() + " at " + JAVA);
            System.out.println("WBMC:3");
            app.prepare();
            System.out.println("WBMC:5");
            int code = new ProcessBuilder(JAVA, "neo/Deploy.java").inheritIO().start().waitFor();
            if (code != 0) throw new IOException("Bridge deployment failed: " + code);
            Path config = ROOT.resolve("run/embedded.properties");
            if (!Files.exists(config)) Files.copy(ROOT.resolve("embedded.properties"), config);
            Files.writeString(RT.resolve("jdk.path"), System.getProperty("java.home"));
            Files.delete(pending);
            System.out.println("WBMC:6");
        }
    }

    static boolean valid(Path path, String digest) throws IOException {
        if (path == null || !Files.isRegularFile(path)) return false;
        try {
            var hash = MessageDigest.getInstance(digest.length() == 40 ? "SHA-1" : "SHA-256");
            try (var in = new DigestInputStream(Files.newInputStream(path), hash)) {
                in.transferTo(OutputStream.nullOutputStream());
            }
            return digest.equalsIgnoreCase(HexFormat.of().formatHex(hash.digest()));
        } catch (NoSuchAlgorithmException e) { throw new AssertionError(e); }
    }

    void download(URI url, Path part) throws IOException {
        for (int i = 0; i < 6; i++) {
            if (!"https".equals(url.getScheme())) throw new IOException("Insecure download: " + url);
            var connection = (HttpURLConnection) url.toURL().openConnection();
            connection.setInstanceFollowRedirects(false);
            connection.setConnectTimeout(15000);
            connection.setReadTimeout(30000);
            try {
                int status = connection.getResponseCode();
                String redirect = connection.getHeaderField("Location");
                if (status >= 300 && status < 400 && redirect != null) {
                    url = url.resolve(redirect);
                    continue;
                }
                if (status != 200) throw new IOException("HTTP " + status);
                try (var in = connection.getInputStream()) { Files.copy(in, part, REPLACE_EXISTING); }
                return;
            } finally { connection.disconnect(); }
        }
        throw new IOException("Too many redirects");
    }

    void fetch(Path dest, String digest, Path local, String... sources) throws IOException {
        if (valid(dest, digest)) return;
        Files.createDirectories(dest.getParent());
        Path part = Files.createTempFile(dest.getParent(), "wbmc-", ".part");
        try {
            if (valid(local, digest)) {
                Files.copy(local, part, REPLACE_EXISTING);
                if (valid(part, digest)) {
                    Files.move(part, dest, REPLACE_EXISTING);
                    return;
                }
            }
            if (offline) throw new IOException("Offline: missing or corrupt " + dest);
            List<URI> urls = new ArrayList<>();
            for (String url : sources) urls.add(URI.create(url));
            if (mirror) Collections.swap(urls, 0, 1);
            urls.sort(Comparator.comparing(url -> unavailable.contains(url.getHost())));
            for (URI url : urls) {
                System.out.println("Downloading " + url);
                try {
                    download(url, part);
                    if (!valid(part, digest)) throw new IOException("Digest mismatch");
                } catch (IOException e) {
                    if (!Set.of("HTTP 403", "HTTP 404").contains(String.valueOf(e.getMessage())))
                        unavailable.add(url.getHost());
                    System.err.println(url.getHost() + ": " + e);
                    continue;
                }
                unavailable.remove(url.getHost());
                Files.move(part, dest, REPLACE_EXISTING);
                return;
            }
            throw new IOException("No verified download for " + dest);
        } finally { Files.deleteIfExists(part); }
    }

    record Artifact(String path, String sha1, String url) {}
    record Library(Map<String, Artifact> downloads) {}
    record Processor(List<String> sides, String jar, List<String> classpath, List<String> args) {}
    record Profile(List<Library> libraries, List<Processor> processors, Map<String, Map<String,String>> data) {}

    void prepare() throws Exception {
        String name = "net/neoforged/neoforge/" + VERSION + "/neoforge-" + VERSION + "-installer.jar";
        fetch(INSTALLER, "a547ccc30a80a675d1c61d04b55d10c45c39a86971e09731482c50a24399d1a2", null,
              "https://maven.neoforged.net/releases/" + name, BMCL + "maven/" + name);
        for (var input : Map.of("server.jar", "59353fb40c36d304f2035d51e7d6e6baa98dc05c",
                                "server.txt", "03f8985492bda0afc0898465341eb0acef35f570").entrySet()) {
            String rel = "v1/objects/" + input.getValue() + "/" + input.getKey();
            fetch(RT.resolve(input.getKey()), input.getValue(), null,
                  "https://piston-data.mojang.com/" + rel, BMCL + rel);
        }
        // Use only the JSON reader inside the SHA-256 pinned installer, never the user's mods.
        try (var zip = new ZipFile(INSTALLER.toFile());
             var loader = new URLClassLoader(new URL[]{INSTALLER.toUri().toURL()}, ClassLoader.getPlatformClassLoader())) {
            var gson = loader.loadClass("com.google.gson.Gson").getConstructor().newInstance();
            var parse = gson.getClass().getMethod("fromJson", Reader.class, Class.class);
            Profile profile = null;
            var jars = new LinkedHashMap<String, Artifact>();
            for (String entry : List.of("install_profile.json", "version.json")) {
                try (var reader = new InputStreamReader(zip.getInputStream(zip.getEntry(entry)), java.nio.charset.StandardCharsets.UTF_8)) {
                    Profile spec = (Profile) parse.invoke(gson, reader, Profile.class);
                    if (profile == null) profile = spec;
                    for (var lib : spec.libraries) {
                        var a = lib.downloads.get("artifact");
                        jars.put(a.path, a);
                    }
                }
            }
            int done = 0;
            for (var a : jars.values()) {
                fetch(LIBS.resolve(a.path), a.sha1, cache == null ? null : cache.resolve(a.path), a.url,
                      BMCL + "maven/" + a.path, "https://maven.aliyun.com/repository/central/" + a.path);
                System.out.println("WBMC:libs:" + (++done) + "/" + jars.size());
            }
            for (String file : List.of("server.lzma", "win_args.txt")) {
                try (var in = zip.getInputStream(zip.getEntry("data/" + file))) {
                    Files.copy(in, NEO.resolve(file), REPLACE_EXISTING);
                }
            }
            System.out.println("WBMC:4");
            process(profile);
        }
    }

    static Path artifact(String coord) {
        String[] parts = coord.split("@"), id = parts[0].split(":");
        String suffix = id.length > 3 ? "-" + id[3] : "";
        return LIBS.resolve(id[0].replace('.', '/')).resolve(id[1]).resolve(id[2])
            .resolve(id[1] + "-" + id[2] + suffix + "." + (parts.length > 1 ? parts[1] : "jar"));
    }

    static String resolve(String arg, Map<String,String> data) {
        for (var e : data.entrySet()) arg = arg.replace("{" + e.getKey() + "}", e.getValue());
        return arg.startsWith("[") ? artifact(arg.substring(1, arg.length()-1)).toString() : arg;
    }

    static void process(Profile profile) throws Exception {
        var data = new HashMap<String,String>();
        profile.data.forEach((key, value) -> data.put(key, value.get("server")));
        data.put("ROOT", NEO.toString());
        data.put("INSTALLER", INSTALLER.toString());
        data.put("MINECRAFT_JAR", RT.resolve("server.jar").toString());
        data.put("BINPATCH", NEO.resolve("server.lzma").toString());
        data.put("SIDE", "server");
        Path log = NEO.resolve("processors.log");
        Files.writeString(log, "");
        for (var step : profile.processors) {
            if (step.sides != null && !step.sides.contains("server")) continue;
            if (step.args.contains("EXTRACT_FILES")) continue;
            if (step.args.contains("DOWNLOAD_MOJMAPS")) {
                Path maps = Path.of(resolve("{MOJMAPS}", data));
                Files.createDirectories(maps.getParent());
                Files.copy(RT.resolve("server.txt"), maps, REPLACE_EXISTING);
                continue;
            }
            Path jar = artifact(step.jar);
            String main;
            try (var file = new JarFile(jar.toFile())) {
                main = file.getManifest().getMainAttributes().getValue("Main-Class");
            }
            StringJoiner cp = new StringJoiner(File.pathSeparator).add(jar.toString());
            for (String lib : step.classpath) cp.add(artifact(lib).toString());
            var command = new ArrayList<>(List.of(JAVA, "-cp", cp.toString(), main));
            for (String arg : step.args) command.add(resolve(arg, data));
            String task = step.args.getFirst().equals("--task") ? step.args.get(1) : main;
            System.out.println("Running " + task);
            int code = new ProcessBuilder(command).directory(NEO.toFile()).redirectErrorStream(true)
                .redirectOutput(ProcessBuilder.Redirect.appendTo(log.toFile())).start().waitFor();
            if (code != 0) throw new IOException(task + " failed (" + code + "), see " + log);
        }
        Files.copy(Path.of(resolve("{PATCHED}", data)), NEO.resolve("server-base.jar"), REPLACE_EXISTING);
    }
}
