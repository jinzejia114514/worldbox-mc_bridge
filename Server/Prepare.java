import java.io.*;
import java.nio.file.*;
import java.util.zip.*;
import java.security.MessageDigest;
import java.util.HexFormat;
import jdk.internal.org.objectweb.asm.*;

// Build-time only, JDK 21. The Mojang download stays untouched; never distribute the local runtime.
class Prepare implements Opcodes {
    static int captures, hooks;
    static byte[] mainClass(byte[] source) {
        ClassReader reader = new ClassReader(source);
        ClassWriter writer = new ClassWriter(reader, ClassWriter.COMPUTE_MAXS);
        reader.accept(new ClassVisitor(ASM8, writer) {
            public MethodVisitor visitMethod(int access, String name, String descriptor, String signature, String[] exceptions) {
                var mv = super.visitMethod(access, name, descriptor, signature, exceptions);
                if (!name.equals("main")) return mv;
                return new MethodVisitor(ASM8, mv) {
                    public void visitLdcInsn(Object value) {
                        super.visitLdcInsn(value);
                        if ("server.properties".equals(value) || "eula.txt".equals(value))
                            super.visitMethodInsn(INVOKESTATIC,"Session","config","(Ljava/lang/String;)Ljava/lang/String;",false);
                    }
                    public void visitMethodInsn(int opcode, String owner, String method, String desc, boolean itf) {
                        // Unity owns shutdown. Don't retain worlds via a JVM shutdown hook on each reload.
                        if (owner.equals("java/lang/Runtime") && method.equals("addShutdownHook")) {
                            super.visitInsn(POP2); hooks++; return;
                        }
                        super.visitMethodInsn(opcode, owner, method, desc, itf);
                        if (owner.equals("net/minecraft/server/MinecraftServer") && desc.equals("(Ljava/util/function/Function;)Lnet/minecraft/server/MinecraftServer;")) {
                            super.visitInsn(DUP);
                            super.visitMethodInsn(INVOKESTATIC,"Session","capture","(Lnet/minecraft/server/MinecraftServer;)V",false);
                            captures++;
                        }
                    }
                };
            }
        },0);
        if (captures != 1 || hooks != 1) throw new IllegalStateException("Not Minecraft 1.21.1");
        return writer.toByteArray();
    }
    static byte[] playerList(byte[] source) {
        var reader = new ClassReader(source);
        var writer = new ClassWriter(reader,0);
        reader.accept(new ClassVisitor(ASM8,writer) {
            public MethodVisitor visitMethod(int access, String name, String desc, String signature, String[] exceptions) {
                var mv = super.visitMethod(access,name,desc,signature,exceptions);
                if (!name.equals("<clinit>")) return mv;
                return new MethodVisitor(ASM8,mv) {
                    public void visitLdcInsn(Object value) {
                        super.visitLdcInsn(value);
                        if (value instanceof String path && path.endsWith(".json"))
                            super.visitMethodInsn(INVOKESTATIC,"Session","config","(Ljava/lang/String;)Ljava/lang/String;",false);
                    }
                };
            }
        },0);
        return writer.toByteArray();
    }
    public static void main(String[] args) throws Exception {
        Path root = Path.of("runtime");
        Path bundle = root.resolve("server.jar");
        var sha = MessageDigest.getInstance("SHA-1");
        if (!HexFormat.of().formatHex(sha.digest(Files.readAllBytes(bundle))).equals("59353fb40c36d304f2035d51e7d6e6baa98dc05c")) throw new IOException("Wrong Minecraft server jar");
        try (var zip = new ZipFile(bundle.toFile())) {
            for (var entry : zip.stream().filter(e -> e.getName().endsWith(".jar")).toList()) {
                String name = entry.getName();
                try (var data = zip.getInputStream(entry)) {
                    if (name.startsWith("META-INF/libraries/")) {
                        Path dest = root.resolve(name.substring(9));
                        Files.createDirectories(dest.getParent());
                        Files.copy(data,dest,StandardCopyOption.REPLACE_EXISTING);
                    } else if (name.equals("META-INF/versions/1.21.1/server-1.21.1.jar")) {
                        try (var in = new ZipInputStream(data); var out = new ZipOutputStream(Files.newOutputStream(root.resolve("local-1.21.1.jar")))) {
                            for (ZipEntry item; (item=in.getNextEntry())!=null;) {
                                String path = item.getName();
                                if (path.matches("META-INF/(MANIFEST.MF|.*[.](SF|RSA))")) continue;
                                out.putNextEntry(new ZipEntry(path));
                                if (path.equals("net/minecraft/server/Main.class")) out.write(mainClass(in.readAllBytes()));
                                else if (path.equals("aur.class")) out.write(Hooks.adapt(path, playerList(in.readAllBytes())));
                                else if (Hooks.targets.contains(path))
                                    out.write(Hooks.adapt(path,in.readAllBytes()));
                                else in.transferTo(out);
                                out.closeEntry();
                            }
                        }
                    }
                }
            }
        }
        Hooks.verify();
        if (captures != 1) throw new IOException("Missing server entry");
    }
}
