import java.util.*;
import jdk.internal.org.objectweb.asm.*;

/** Version-locked 1.21.1 hooks. Fail the build if a target disappears. */
final class Hooks implements Opcodes {
    static final Set<String> targets=Set.of("aru.class","ars.class","arr.class","ahd.class",
        "aab.class","zn.class","dwb.class","dvi.class","dxb.class","net/minecraft/server/MinecraftServer.class");
    static final Set<String> found=new HashSet<>();
    static int inbound, outbound;
    static void verify() {
        var missing=new TreeSet<>(Set.of("spawn","light","join","load","place","target","tick","id",
            "configure","disconnect","incoming:arr.class","incoming:aru.class","border","exit",
            "gen:b","gen:d","gen:e","gen:f","gen:g","gen:h","gen:i","gen:l"));
        missing.removeAll(found);
        if (!missing.isEmpty() || inbound!=1 || outbound!=2)
            throw new IllegalStateException("Missing hooks "+missing+", payload codec sites "+inbound+"/"+outbound);
    }
    static byte[] adapt(String path,byte[] bytes) {
        var reader=new ClassReader(bytes);
        var writer=new ClassWriter(reader,ClassWriter.COMPUTE_MAXS);
        reader.accept(new ClassVisitor(ASM8,writer) {
            public void visitEnd() {
                if (path.equals("ahd.class")) {
                    var getter=super.visitMethod(ACC_PUBLIC,"wbmcId","()I",null,null);
                    getter.visitCode(); getter.visitVarInsn(ALOAD,0); getter.visitFieldInsn(GETFIELD,"ahd","b","I");
                    getter.visitInsn(IRETURN); getter.visitMaxs(1,1); getter.visitEnd(); found.add("id");
                }
                super.visitEnd();
            }
            public MethodVisitor visitMethod(int access,String name,String desc,String signature,String[] exceptions) {
                var mv=super.visitMethod(access,name,desc,signature,exceptions);
                boolean join=path.equals("aur.class") && name.equals("a") && desc.equals("(Lvt;Laqv;Larj;)V");
                boolean configuration=path.equals("ars.class") && name.equals("l") && desc.equals("()V");
                boolean light=path.equals("dwb.class") && name.equals("j") && desc.startsWith("(Ldwe;Ldwc;Lazi;Lduy;");
                boolean generate=path.equals("dwb.class") && "bdefghil".contains(name) &&
                    desc.equals("(Ldwe;Ldwc;Lazi;Lduy;)Ljava/util/concurrent/CompletableFuture;");
                boolean load=path.equals("dvi.class") && name.equals("H") && desc.equals("()V");
                boolean block=path.equals("dvi.class") && name.equals("a") && desc.equals("(Ljd;Ldtc;Z)Ldtc;");
                // Configuration inherits arr's handler. The play listener overrides it without calling super.
                boolean incoming=(path.equals("arr.class") || path.equals("aru.class"))
                    && name.equals("a") && desc.equals("(Laab;)V");
                boolean disconnected=path.equals("arr.class") && name.equals("a") && desc.equals("(Lvv;)V");
                return new MethodVisitor(ASM8,mv) {
                    void hook(String method,String type) {
                        found.add(method);
                        super.visitMethodInsn(INVOKESTATIC,"Terrain",method,type,false);
                    }
                    public void visitCode() {
                        super.visitCode();
                        // Skip vanilla structures, terrain, decorations and initial mobs in
                        // our two dimensions. Keep vanilla chunk status, lighting and IO.
                        if (generate) {
                            Label vanilla=new Label();
                            visitVarInsn(ALOAD,0);
                            super.visitMethodInsn(INVOKESTATIC,"Realms","custom","(Ldwe;)Z",false);
                            visitJumpInsn(IFEQ,vanilla);
                            if (name.equals("i")) {
                                visitVarInsn(ALOAD,0); visitVarInsn(ALOAD,3);
                                super.visitMethodInsn(INVOKESTATIC,"Realms","generate","(Ldwe;Lduy;)V",false);
                            }
                            visitVarInsn(ALOAD,3);
                            super.visitMethodInsn(INVOKESTATIC,"java/util/concurrent/CompletableFuture","completedFuture",
                                "(Ljava/lang/Object;)Ljava/util/concurrent/CompletableFuture;",false);
                            visitInsn(ARETURN);
                            visitLabel(vanilla); visitFrame(F_SAME,0,null,0,null);
                            found.add("gen:"+name);
                        }
                        if (configuration || incoming || disconnected) {
                            String method=configuration ? "configure" : incoming ? "incoming" : "disconnect";
                            visitVarInsn(ALOAD,0);
                            if (incoming) visitVarInsn(ALOAD,1);
                            super.visitMethodInsn(INVOKESTATIC,"WbmcChannels",method,incoming ? "(Larr;Laab;)V" : "(Larr;)V",false);
                            found.add(incoming ? method + ":" + path : method);
                        }
                        if (path.equals("net/minecraft/server/MinecraftServer.class") && name.equals("a") && desc.equals("(Ljava/util/function/BooleanSupplier;)V")) {
                            visitVarInsn(ALOAD,0);
                            super.visitMethodInsn(INVOKESTATIC,"Mirrors","tick","(Lnet/minecraft/server/MinecraftServer;)V",false);
                            found.add("tick");
                        }
                        if (light) { visitVarInsn(ALOAD,0); visitVarInsn(ALOAD,3); hook("light","(Ldwe;Lduy;)V"); }
                        if (load) { visitVarInsn(ALOAD,0); hook("load","(Ldvi;)V"); }
                        if (join) {
                            visitVarInsn(ALOAD,0); visitVarInsn(ALOAD,1); visitVarInsn(ALOAD,2);
                            hook("join","(Laur;Lvt;Laqv;)V");
                        }
                    }
                    public void visitMethodInsn(int opcode,String owner,String method,String type,boolean itf) {
                        // Only activate the initial fountain AFTER vanilla has checked for
                        // a completed fight. Leave respawn rituals and dragon deaths alone.
                        if (path.equals("dxb.class") && name.equals("j") && desc.equals("()V") &&
                                owner.equals("dxb") && method.equals("a") && type.equals("(Z)V")) {
                            visitInsn(POP); visitInsn(ICONST_1); found.add("exit");
                        }
                        if (path.equals("aur.class") && desc.equals("(Laqv;Laqu;)V") &&
                                owner.equals("net/minecraft/server/MinecraftServer") && method.equals("I") && type.equals("()Laqu;")) {
                            visitVarInsn(ALOAD,2);
                            super.visitMethodInsn(INVOKESTATIC,"Realms","border","(Lnet/minecraft/server/MinecraftServer;Laqu;)Laqu;",false);
                            found.add("border"); return;
                        }
                        if ((path.equals("aab.class") || path.equals("zn.class")) && opcode==INVOKESTATIC &&
                                owner.equals("aak") && method.equals("a") && type.equals("(Lakr;I)Lyx;")) {
                            if (path.equals("aab.class")) inbound++; else outbound++;
                            super.visitMethodInsn(INVOKESTATIC,"WbmcPayload","codec",type,false);
                            return;
                        }
                        if (owner.equals("net/minecraft/server/MinecraftServer") && opcode==INVOKESTATIC && type.equals("(Laqu;Lerk;ZZ)V")) {
                            hook("spawn",type); return;
                        }
                        if (path.equals("aru.class") && owner.equals("ahd") && method.equals("a") && type.equals("(Laqu;)Lbsr;")) {
                            visitVarInsn(ALOAD,0); visitFieldInsn(GETFIELD,"aru","f","Laqv;");
                            super.visitMethodInsn(INVOKESTATIC,"Mirrors","target","(Lahd;Laqu;Laqv;)Lbsr;",false);
                            found.add("target"); return;
                        }
                        if (block && owner.equals("dtc") && method.equals("a") && type.equals("(Ldcw;Ljd;Ldtc;Z)V")) {
                            visitVarInsn(ALOAD,0); hook("place","(Ldtc;Ldcw;Ljd;Ldtc;ZLdvi;)V"); return;
                        }
                        super.visitMethodInsn(opcode,owner,method,type,itf);
                    }
                };
            }
        },0);
        return writer.toByteArray();
    }
}
