import java.io.*;
import java.nio.file.*;
import java.util.*;
import java.util.zip.*;
import javax.tools.ToolProvider;
import static java.nio.file.StandardCopyOption.REPLACE_EXISTING;

// Both source checkouts and distribution ZIPs use this deployment path.
// --export emits only freshly compiled project classes, never the patched game.
public final class Deploy {
    static final Path ROOT = Path.of("").toAbsolutePath(), RT = ROOT.resolve("runtime");
    static final Path NEO = RT.resolve("neo"), BASE = NEO.resolve("server-base.jar");
    static final String JAVA = Path.of(System.getProperty("java.home"), "bin", "java.exe").toString();
    static final Path MAPPED = NEO.resolve("libraries/net/minecraft/server/1.21.1-20240808.144430/server-1.21.1-20240808.144430-srg.jar");
    final List<String> flags = new ArrayList<>(), launch = new ArrayList<>();
    final List<Path> libraries = new ArrayList<>();
    final Path server, universal, asm, loader;

    Deploy() throws IOException {
        boolean args = false;
        for (String line : Files.readAllLines(NEO.resolve("win_args.txt"))) {
            if (line.equals("cpw.mods.bootstraplauncher.BootstrapLauncher")) {
                args = true;
            } else if (args) {
                launch.addAll(List.of(line.split("\\s+")));
            } else {
                String opt = line.replace("-p ", "--module-path ").replaceFirst(" ", "=");
                if (opt.startsWith("--module-path=") || opt.startsWith("-DlegacyClassPath="))
                    for (String lib : opt.split("=", 2)[1].split(";")) libraries.add(NEO.resolve(lib));
                flags.add(opt.replace("libraries/", "{neo}/libraries/")
                    .replace("-DlibraryDirectory=libraries", "-DlibraryDirectory={neo}/libraries"));
            }
        }
        if (!launch.contains("--fml.neoForgeVersion")) throw new IOException("Invalid win_args.txt");
        String version = launch.get(launch.indexOf("--fml.neoForgeVersion") + 1);
        Path folder = NEO.resolve("libraries/net/neoforged/neoforge/" + version);
        server = folder.resolve("neoforge-" + version + "-server.jar");
        universal = folder.resolve("neoforge-" + version + "-universal.jar");
        for (Path path : libraries) requireFile(path);
        for (Path path : List.of(BASE, MAPPED, server, universal)) requireFile(path);
        asm = find("org/ow2/asm/asm/");
        loader = find("net/neoforged/fancymodloader/loader/");
    }

    Path find(String path) throws IOException {
        var folder = NEO.resolve("libraries").resolve(path);
        return libraries.stream().filter(p -> p.startsWith(folder)).findFirst()
            .orElseThrow(() -> new IOException("Missing library " + path));
    }

    static void requireFile(Path path) throws IOException {
        if (!Files.isRegularFile(path)) throw new FileNotFoundException(path.toString());
    }

    static void clean(Path dir) throws IOException {
        try (var paths = Files.walk(dir)) {
            for (Path p : paths.sorted(Comparator.reverseOrder()).toList()) Files.delete(p);
        }
    }

    static void compile(Path dest, List<Path> cp, String... sources) throws IOException {
        var entries = new StringJoiner(File.pathSeparator);
        for (Path path : cp) entries.add(path.toString());
        var options = new ArrayList<>(List.of("-proc:none", "-implicit:none", "-encoding", "UTF-8",
                "-d", dest.toString(), "-classpath", cp.isEmpty() ? "." : entries.toString()));
        options.addAll(List.of(sources));
        if (ToolProvider.getSystemJavaCompiler().run(null, null, null, options.toArray(String[]::new)) != 0)
            throw new IOException("Compile failed: " + dest);
    }

    static void copyTree(Path from, Path to) throws IOException {
        try (var paths = Files.walk(from)) {
            for (Path file : paths.toList()) {
                Path target = to.resolve(from.relativize(file));
                if (Files.isDirectory(file)) Files.createDirectories(target);
                else Files.copy(file, target, REPLACE_EXISTING);
            }
        }
    }

    // Copy resources from an optional base archive and replace only specified entries.
    static void jar(Path dest, Path base, Path classes, Map<String,Path> extras) throws IOException {
        var replacements = new TreeMap<>(extras);
        if (classes != null) {
            try (var paths = Files.walk(classes)) {
                for (var file : paths.filter(p -> p.toString().endsWith(".class")).toList())
                    replacements.put(classes.relativize(file).toString().replace('\\', '/'), file);
            }
        }
        try (var out = new ZipOutputStream(Files.newOutputStream(dest))) {
            if (base != null) {
                try (var in = new ZipFile(base.toFile())) {
                    for (var entry : Collections.list(in.entries())) {
                        if (replacements.containsKey(entry.getName())) continue;
                        out.putNextEntry(new ZipEntry(entry.getName()));
                        try (var stream = in.getInputStream(entry)) { stream.transferTo(out); }
                        out.closeEntry();
                    }
                }
            }
            for (var e : replacements.entrySet()) {
                out.putNextEntry(new ZipEntry(e.getKey()));
                Files.copy(e.getValue(), out);
                out.closeEntry();
            }
        }
    }

    static void run(Path dir, List<String> command) throws Exception {
        int code = new ProcessBuilder(command).directory(dir.toFile()).inheritIO().start().waitFor();
        if (code != 0) throw new IOException("Java failed in " + dir + " (exit " + code + ")");
    }

    void deploy(Path work, Path export) throws Exception {
        boolean source = export != null || Files.isRegularFile(ROOT.resolve("Prepare.java"));
        Path bridge = source ? work.resolve("prebuilt") : ROOT.resolve("prebuilt");
        Path game = work.resolve("game"), patch = bridge.resolve("patch");
        if (source) compile(patch, List.of(asm), "Prepare.java", "Hooks.java");
        else {
            System.out.println("Using bundled WBMC bridge and wbmc.jar");
            for (String file : List.of("patch/Prepare.class", "host/Host.class", "wbmc.jar",
                    "bridge/net/minecraft/server/network/Session.class")) requireFile(bridge.resolve(file));
        }
        run(ROOT, List.of(JAVA, "-cp", patch + File.pathSeparator + asm, "Prepare",
                          BASE.toString(), MAPPED.toString(), game.toString()));
        if (source) {
            var cp = new ArrayList<>(List.of(game, BASE, MAPPED, universal));
            cp.addAll(libraries);
            compile(bridge.resolve("bridge"), cp, "Session.java", "Terrain.java", "Realms.java",
                "Stronghold.java", "Mirrors.java", "Diplomacy.java", "BridgeHost.java",
                "WbmcPayload.java", "WbmcChannels.java", "ChannelCheck.java");
            cp.addFirst(bridge.resolve("bridge"));
            compile(work.resolve("mod"), cp, "neo/BridgeMod.java");
            jar(bridge.resolve("wbmc.jar"), null, work.resolve("mod"),
                Map.of("META-INF/neoforge.mods.toml", ROOT.resolve("neo/neoforge.mods.toml")));
            compile(bridge.resolve("host"), List.of(), "Host.java", "Verify.java");
            if (export != null) {
                Files.createDirectory(export);
                copyTree(bridge, export);
                return;
            }
        }

        Path relative = NEO.resolve("libraries").relativize(loader);
        Path embedded = NEO.resolve("embedded").resolve(relative);
        Files.createDirectories(embedded.getParent());
        jar(work.resolve("loader.jar"), loader, null, Map.of("log4j2.xml", ROOT.resolve("log4j2.xml")));
        Files.move(work.resolve("loader.jar"), embedded, REPLACE_EXISTING);
        String rel = relative.toString().replace('\\', '/');
        flags.replaceAll(s -> s.replace("libraries/" + rel, "embedded/" + rel));
        Files.write(NEO.resolve("launch.txt"), launch);
        Files.write(RT.resolve("neoforge.args"), flags);
        copyTree(bridge.resolve("bridge"), game);
        jar(work.resolve("adapter.jar"), BASE, game, Map.of());
        Files.move(work.resolve("adapter.jar"), server, REPLACE_EXISTING);
        copyTree(bridge.resolve("host"), RT.resolve("host"));

        // Verify with only our mod. Do not open user saves, start a server or accept the EULA.
        Path check = Files.createTempDirectory(ROOT, ".verify-");
        try {
            Files.createDirectory(check.resolve("mods"));
            Path mod = Files.copy(bridge.resolve("wbmc.jar"), check.resolve("mods/wbmc.jar"));
            var cmd = new ArrayList<>(List.of(JAVA, "-Xverify:all", "-Xmx2G", "-XX:ActiveProcessorCount=4",
                "-Djava.awt.headless=true", "-Dlog4j2.configurationFile=" + ROOT.resolve("log4j2.xml").toUri().toASCIIString()));
            for (var opt : flags) cmd.add(opt.replace("{neo}", NEO.toString().replace('\\', '/')));
            cmd.addAll(List.of("-cp", RT.resolve("host").toString(), "Verify"));
            run(check, cmd);
            Path mods = Files.createDirectories(ROOT.resolve("run/mods"));
            Files.move(mod, mods.resolve("wbmc.jar"), REPLACE_EXISTING);
        } finally { clean(check); }
    }

    public static void main(String[] args) throws Exception {
        if (args.length != 0 && (args.length != 2 || !args[0].equals("--export")))
            throw new IllegalArgumentException("Expected --export <empty destination>");
        var app = new Deploy();
        Path work = Files.createTempDirectory(RT, "deploy-");
        try { app.deploy(work, args.length == 0 ? null : Path.of(args[1])); }
        finally { clean(work); }
    }
}
