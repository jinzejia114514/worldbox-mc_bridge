import java.io.*;
import java.nio.file.*;
import java.util.zip.*;
import org.objectweb.asm.*;

// Build-time only, JDK 21. The Mojang download stays untouched; never distribute the local runtime.
class Prepare implements Opcodes {
    static int captures, hooks;
    static byte[] mainClass(byte[] source) {
        ClassReader reader = new ClassReader(source);
        ClassWriter writer = new ClassWriter(reader, ClassWriter.COMPUTE_MAXS);
        reader.accept(new ClassVisitor(ASM9, writer) {
            public MethodVisitor visitMethod(int access, String name, String descriptor, String signature, String[] exceptions) {
                if (!name.equals("main")) return super.visitMethod(access,name,descriptor,signature,exceptions);
                var entry=super.visitMethod(access,name,descriptor,signature,exceptions);
                entry.visitCode();
                entry.visitMethodInsn(INVOKESTATIC,Hooks.NET+"BridgeHost","bind","()V",false);
                entry.visitInsn(RETURN);
                entry.visitMaxs(0,1);
                entry.visitEnd();
                var mv=super.visitMethod(access,"wbmcStart",descriptor,signature,exceptions);
                return new MethodVisitor(ASM9, mv) {
                    public void visitLdcInsn(Object value) {
                        super.visitLdcInsn(value);
                        if ("server.properties".equals(value) || "eula.txt".equals(value))
                            super.visitMethodInsn(INVOKESTATIC,Hooks.NET+"Session","config","(Ljava/lang/String;)Ljava/lang/String;",false);
                    }
                    public void visitMethodInsn(int opcode, String owner, String method, String desc, boolean itf) {
                        // Unity owns shutdown. Don't retain worlds via a JVM shutdown hook on each reload.
                        if (owner.equals("java/lang/Runtime") && method.equals("addShutdownHook")) {
                            super.visitInsn(POP2); hooks++; return;
                        }
                        super.visitMethodInsn(opcode, owner, method, desc, itf);
                        if (owner.equals("net/minecraft/server/MinecraftServer") && desc.equals("(Ljava/util/function/Function;)Lnet/minecraft/server/MinecraftServer;")) {
                            super.visitInsn(DUP);
                            super.visitMethodInsn(INVOKESTATIC,Hooks.NET+"Session","capture","(Lnet/minecraft/server/MinecraftServer;)V",false);
                            captures++;
                        }
                    }
                };
            }
        },0);
        if (captures != 2 || hooks != 1) throw new IllegalStateException("Not Minecraft 1.21.1");
        return writer.toByteArray();
    }
    static byte[] playerList(byte[] source) {
        var reader = new ClassReader(source);
        var writer = new ClassWriter(reader,0);
        reader.accept(new ClassVisitor(ASM9,writer) {
            public MethodVisitor visitMethod(int access, String name, String desc, String signature, String[] exceptions) {
                var mv = super.visitMethod(access,name,desc,signature,exceptions);
                if (!name.equals("<clinit>")) return mv;
                return new MethodVisitor(ASM9,mv) {
                    public void visitLdcInsn(Object value) {
                        super.visitLdcInsn(value);
                        if (value instanceof String path && path.endsWith(".json"))
                            super.visitMethodInsn(INVOKESTATIC,Hooks.NET+"Session","config","(Ljava/lang/String;)Ljava/lang/String;",false);
                    }
                };
            }
        },0);
        return writer.toByteArray();
    }
    public static void main(String[] args) throws Exception {
        Path dest=Path.of(args[2]);
        try (var patched=new ZipFile(args[0]); var mapped=new ZipFile(args[1])) {
            for (String name : Hooks.targets) {
                String file=name+".class";
                ZipFile source=patched.getEntry(file)!=null ? patched : mapped;
                try (var input=source.getInputStream(source.getEntry(file))) {
                    byte[] bytes=input.readAllBytes();
                    if(name.equals("net/minecraft/server/Main")) bytes=mainClass(bytes);
                    else {
                        if(name.equals(Hooks.PLAYERS)) bytes=playerList(bytes);
                        bytes=Hooks.adapt(name,bytes);
                    }
                    Files.createDirectories(dest.resolve(file).getParent());
                    Files.write(dest.resolve(file),bytes);
                }
            }
        }
        Hooks.verify();
    }
}
