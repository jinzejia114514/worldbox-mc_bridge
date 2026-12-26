import java.util.*;
import org.objectweb.asm.*;

/** Version-locked 1.21.1 hooks. Fail the build if a target disappears. */
final class Hooks implements Opcodes {
    static final String NET="net/minecraft/server/network/", SERVER="net/minecraft/server/MinecraftServer",
        PLAYERS="net/minecraft/server/players/PlayerList", GAME=NET+"ServerGamePacketListenerImpl",
        CONFIG=NET+"ServerConfigurationPacketListenerImpl", COMMON=NET+"ServerCommonPacketListenerImpl",
        INTERACT="net/minecraft/network/protocol/game/ServerboundInteractPacket",
        GENERATOR="net/minecraft/world/level/chunk/ChunkGenerator",
        CHUNK="net/minecraft/world/level/chunk/LevelChunk", TASKS="net/minecraft/world/level/chunk/status/ChunkStatusTasks";
    static final Set<String> targets=Set.of("net/minecraft/server/Main",SERVER,PLAYERS,GAME,CONFIG,COMMON,INTERACT,CHUNK,TASKS,GENERATOR);
    static final Set<String> generators=Set.of("generateStructureStarts","generateStructureReferences","generateBiomes",
        "generateNoise","generateSurface","generateCarvers","generateFeatures","generateSpawn");
    static final Set<String> found=new HashSet<>();
    static void verify() {
        var missing=new TreeSet<>(Set.of("spawn","project","feature","structures","join","load","place","target","tick","id",
            "configure","disconnect","border"));
        generators.forEach(name -> missing.add("gen:"+name));
        missing.removeAll(found);
        if (!missing.isEmpty()) throw new IllegalStateException("Missing hooks "+missing);
    }
    static byte[] adapt(String path,byte[] bytes) {
        var reader=new ClassReader(bytes);
        var writer=new ClassWriter(reader,ClassWriter.COMPUTE_MAXS);
        reader.accept(new ClassVisitor(ASM9,writer) {
            public void visitEnd() {
                if (path.equals(INTERACT)) {
                    var getter=super.visitMethod(ACC_PUBLIC,"wbmcId","()I",null,null);
                    getter.visitCode(); getter.visitVarInsn(ALOAD,0); getter.visitFieldInsn(GETFIELD,INTERACT,"entityId","I");
                    getter.visitInsn(IRETURN); getter.visitMaxs(1,1); getter.visitEnd(); found.add("id");
                }
                super.visitEnd();
            }
            public MethodVisitor visitMethod(int access,String name,String desc,String signature,String[] exceptions) {
                var mv=super.visitMethod(access,name,desc,signature,exceptions);
                boolean join=path.equals(PLAYERS) && name.equals("placeNewPlayer");
                boolean configuration=path.equals(CONFIG) && name.equals("startConfiguration");
                boolean decorate=path.equals(GENERATOR) && name.equals("applyBiomeDecoration");
                boolean generate=path.equals(TASKS) && generators.contains(name);
                boolean load=path.equals(CHUNK) && name.equals("postProcessGeneration");
                boolean block=path.equals(CHUNK) && name.equals("setBlockState") && desc.equals("(Lnet/minecraft/core/BlockPos;Lnet/minecraft/world/level/block/state/BlockState;Z)Lnet/minecraft/world/level/block/state/BlockState;");
                boolean disconnected=path.equals(COMMON) && name.equals("onDisconnect");
                return new MethodVisitor(ASM9,mv) {
                    void hook(String method,String type) {
                        found.add(method);
                        super.visitMethodInsn(INVOKESTATIC,NET+"Terrain",method,type,false);
                    }
                    public void visitCode() {
                        super.visitCode();
                        // Skip vanilla structures, terrain, decorations and initial mobs in
                        // our two dimensions. Keep vanilla chunk status, lighting and IO.
                        if (generate) {
                            Label vanilla=new Label();
                            visitVarInsn(ALOAD,0);
                            super.visitMethodInsn(INVOKESTATIC,NET+"Realms","custom","(Lnet/minecraft/world/level/chunk/status/WorldGenContext;)Z",false);
                            visitJumpInsn(IFEQ,vanilla);
                            if (name.equals("generateFeatures")) {
                                visitVarInsn(ALOAD,0); visitVarInsn(ALOAD,3);
                                super.visitMethodInsn(INVOKESTATIC,NET+"Realms","generate","(Lnet/minecraft/world/level/chunk/status/WorldGenContext;Lnet/minecraft/world/level/chunk/ChunkAccess;)V",false);
                            }
                            visitVarInsn(ALOAD,3);
                            super.visitMethodInsn(INVOKESTATIC,"java/util/concurrent/CompletableFuture","completedFuture",
                                "(Ljava/lang/Object;)Ljava/util/concurrent/CompletableFuture;",false);
                            visitInsn(ARETURN);
                            visitLabel(vanilla); visitFrame(F_SAME,0,null,0,null);
                            if (name.equals("generateCarvers")) {
                                // All nine chunks must have WB rock before the first ore vein can cross a border.
                                Label carve=new Label();
                                visitVarInsn(ALOAD,0); visitVarInsn(ALOAD,3);
                                hook("project","(Lnet/minecraft/world/level/chunk/status/WorldGenContext;Lnet/minecraft/world/level/chunk/ChunkAccess;)Z");
                                visitJumpInsn(IFEQ,carve);
                                visitVarInsn(ALOAD,3);
                                super.visitMethodInsn(INVOKESTATIC,"java/util/concurrent/CompletableFuture","completedFuture",
                                    "(Ljava/lang/Object;)Ljava/util/concurrent/CompletableFuture;",false);
                                visitInsn(ARETURN);
                                visitLabel(carve); visitFrame(F_SAME,0,null,0,null);
                            }
                            found.add("gen:"+name);
                        }
                        if (configuration || disconnected) {
                            String method=configuration ? "configure" : "disconnect";
                            visitVarInsn(ALOAD,0);
                            super.visitMethodInsn(INVOKESTATIC,NET+"WbmcChannels",method,"(L"+COMMON+";)V",false);
                            found.add(method);
                        }
                        if (path.equals(SERVER) && name.equals("tickServer") && desc.equals("(Ljava/util/function/BooleanSupplier;)V")) {
                            visitVarInsn(ALOAD,0);
                            super.visitMethodInsn(INVOKESTATIC,NET+"Mirrors","tick","(Lnet/minecraft/server/MinecraftServer;)V",false);
                            found.add("tick");
                        }
                        if (load) { visitVarInsn(ALOAD,0); hook("load","(Lnet/minecraft/world/level/chunk/LevelChunk;)V"); }
                        if (join) {
                            visitVarInsn(ALOAD,0); visitVarInsn(ALOAD,1); visitVarInsn(ALOAD,2);
                            hook("join","(Lnet/minecraft/server/players/PlayerList;Lnet/minecraft/network/Connection;Lnet/minecraft/server/level/ServerPlayer;)V");
                        }
                    }
                    public void visitMethodInsn(int opcode,String owner,String method,String type,boolean itf) {
                        if (decorate && opcode==INVOKEVIRTUAL) {
                            if (owner.equals("net/minecraft/world/level/levelgen/placement/PlacedFeature") && method.equals("placeWithBiomeCheck")) {
                                hook("feature","(L"+owner+";"+type.substring(1)); return;
                            }
                            if (owner.equals("net/minecraft/world/level/StructureManager") && method.equals("shouldGenerateStructures")) {
                                visitVarInsn(ALOAD,1); visitVarInsn(ALOAD,2);
                                hook("structures","(L"+owner+";Lnet/minecraft/world/level/WorldGenLevel;Lnet/minecraft/world/level/chunk/ChunkAccess;)Z"); return;
                            }
                        }
                        if (path.equals(PLAYERS) && name.equals("sendLevelInfo") &&
                                owner.equals("net/minecraft/server/MinecraftServer") && method.equals("overworld") && type.equals("()Lnet/minecraft/server/level/ServerLevel;")) {
                            visitVarInsn(ALOAD,2);
                            super.visitMethodInsn(INVOKESTATIC,NET+"Realms","border","(Lnet/minecraft/server/MinecraftServer;Lnet/minecraft/server/level/ServerLevel;)Lnet/minecraft/server/level/ServerLevel;",false);
                            found.add("border"); return;
                        }
                        if (owner.equals(SERVER) && opcode==INVOKESTATIC && method.equals("setInitialSpawn")) {
                            hook("spawn",type); return;
                        }
                        if (path.equals(GAME) && owner.equals(INTERACT) && method.equals("getTarget") && type.equals("(Lnet/minecraft/server/level/ServerLevel;)Lnet/minecraft/world/entity/Entity;")) {
                            visitVarInsn(ALOAD,0); visitFieldInsn(GETFIELD,GAME,"player","Lnet/minecraft/server/level/ServerPlayer;");
                            super.visitMethodInsn(INVOKESTATIC,NET+"Mirrors","target","(Lnet/minecraft/network/protocol/game/ServerboundInteractPacket;Lnet/minecraft/server/level/ServerLevel;Lnet/minecraft/server/level/ServerPlayer;)Lnet/minecraft/world/entity/Entity;",false);
                            found.add("target"); return;
                        }
                        if (block && owner.equals("net/minecraft/world/level/block/state/BlockState") && method.equals("onPlace") && type.equals("(Lnet/minecraft/world/level/Level;Lnet/minecraft/core/BlockPos;Lnet/minecraft/world/level/block/state/BlockState;Z)V")) {
                            visitVarInsn(ALOAD,0); hook("place","(Lnet/minecraft/world/level/block/state/BlockState;Lnet/minecraft/world/level/Level;Lnet/minecraft/core/BlockPos;Lnet/minecraft/world/level/block/state/BlockState;ZLnet/minecraft/world/level/chunk/LevelChunk;)V"); return;
                        }
                        super.visitMethodInsn(opcode,owner,method,type,itf);
                    }
                };
            }
        },0);
        return writer.toByteArray();
    }
}
