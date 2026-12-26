package net.minecraft.server.network;

import net.minecraft.core.BlockPos;
import net.minecraft.core.Direction;
import net.minecraft.core.Holder;
import net.minecraft.core.registries.Registries;
import net.minecraft.network.Connection;
import net.minecraft.server.level.ServerLevel;
import net.minecraft.server.level.ServerPlayer;
import net.minecraft.server.players.PlayerList;
import net.minecraft.tags.BlockTags;
import net.minecraft.world.level.Level;
import net.minecraft.world.level.StructureManager;
import net.minecraft.world.level.WorldGenLevel;
import net.minecraft.world.level.chunk.ChunkGenerator;
import net.minecraft.world.level.biome.Biome;
import net.minecraft.world.level.biome.Biomes;
import net.minecraft.world.level.biome.FixedBiomeSource;
import net.minecraft.world.level.block.Block;
import net.minecraft.world.level.block.Blocks;
import net.minecraft.world.level.block.LeavesBlock;
import net.minecraft.world.level.block.state.BlockState;
import net.minecraft.world.level.chunk.ChunkAccess;
import net.minecraft.world.level.chunk.ImposterProtoChunk;
import net.minecraft.world.level.chunk.LevelChunk;
import net.minecraft.world.level.chunk.LevelChunkSection;
import net.minecraft.world.level.chunk.status.WorldGenContext;
import net.minecraft.world.level.levelgen.Heightmap;
import net.minecraft.world.level.levelgen.feature.Feature;
import net.minecraft.world.level.levelgen.placement.PlacedFeature;
import net.minecraft.util.RandomSource;
import net.minecraft.world.level.storage.ServerLevelData;
import java.io.*;
import java.net.InetSocketAddress;
import java.nio.*;
import java.util.*;
import java.util.concurrent.*;
import java.util.zip.*;
import net.minecraft.server.MinecraftServer;

/** Official 1.21.1 symbols: duy=ChunkAccess, dvi=LevelChunk, aqu=ServerLevel, jd=BlockPos. */
public final class Terrain {
    private static final int VOLUME=384*256, FORMAT=0x57420202;
    private static final int WATER_REVISION=4;
    private static final int width=BridgeHost.width, depth=BridgeHost.depth, side=Math.max(width,depth);
    private static final Map<Integer,Record> chunks=new ConcurrentHashMap<>();
    private static final Set<Integer> dirty=ConcurrentHashMap.newKeySet();
    private static final Set<Integer> cleanup=ConcurrentHashMap.newKeySet();
    private static final ThreadLocal<Boolean> writing=ThreadLocal.withInitial(()->false);
    private static final StackWalker walker=StackWalker.getInstance();
    private static int key(int x,int z) { return ((x+16384)<<15)|(z+16384); }
    private static int x(int k) { return (k>>15)-16384; }
    private static int z(int k) { return (k&32767)-16384; }
    private static int key(ChunkAccess chunk) { return key(chunk.getPos().x,chunk.getPos().z); }
    static boolean tracked(int x,int z) {
        // Keep the historical one-chunk margin for live updates and saved records only.
        return (x+2)*32>width-side && (x-1)*32<width+side && (z+2)*32>depth-side && (z-1)*32<depth+side;
    }
    public static boolean structures(StructureManager manager,WorldGenLevel region) {
        return region.getLevel().dimension()!=Level.OVERWORLD && manager.shouldGenerateStructures();
    }
    static boolean underground(Feature<?> feature) {
        // Both types replace matching rock, including vanilla stone variants and modded ore deposits.
        return feature==Feature.ORE || feature==Feature.SCATTERED_ORE;
    }
    public static boolean feature(PlacedFeature placed,WorldGenLevel region,ChunkGenerator generator,RandomSource random,BlockPos origin) {
        if (region.getLevel().dimension()==Level.OVERWORLD &&
                (!tracked(origin.getX()>>4,origin.getZ()>>4) || !underground(placed.feature().value().feature()))) return false;
        return placed.placeWithBiomeCheck(region,generator,random,origin);
    }
    public static void spawn(ServerLevel level,ServerLevelData data,boolean bonus,boolean debug) {
        data.setSpawn(new BlockPos(BridgeHost.spawnX,BridgeHost.spawnY,BridgeHost.spawnZ),0f);
    }
    static void configure(MinecraftServer server) {
        var level=server.overworld();
        level.getWorldBorder().setCenter(width/2.0,depth/2.0);
        level.getWorldBorder().setSize((double)side);
        var end=server.getLevel(Level.END);
        if(end!=null) {
            end.getWorldBorder().setCenter(0,0);
            end.getWorldBorder().setSize(256.0);
        }
    }
    public static void join(PlayerList players,Connection connection,ServerPlayer player) {
        if (connection.getRemoteAddress() instanceof InetSocketAddress address && address.getAddress().isLoopbackAddress()
                && !players.isOp(player.getGameProfile())) players.op(player.getGameProfile());
    }
    private static byte[] pack(byte[] raw) {
        var out=new ByteArrayOutputStream();
        var compressor=new Deflater(Deflater.BEST_SPEED);
        try (var stream=new DeflaterOutputStream(out,compressor)) { stream.write(raw); }
        catch (IOException ex) { throw new UncheckedIOException(ex); }
        finally { compressor.end(); }
        return out.toByteArray();
    }
    private static byte[] unpack(byte[] packed) {
        try (var in=new DataInputStream(new InflaterInputStream(new ByteArrayInputStream(packed)))) {
            byte[] raw=new byte[2*VOLUME]; in.readFully(raw); return raw;
        } catch(IOException ex) { throw new UncheckedIOException(ex); }
    }
    private static final class Record {
        byte[] base, last;
        boolean stronghold;
        final BitSet residue=new BitSet(), edits=new BitSet();
        Record(byte[] bytes) { base=last=bytes; }
    }
    private static ShortBuffer states(byte[] raw) { return ByteBuffer.wrap(raw).order(ByteOrder.LITTLE_ENDIAN).asShortBuffer(); }
    private static BlockState state(ShortBuffer cells,int i) { return Block.stateById(Short.toUnsignedInt(cells.get(i))); }
    private static BlockState terrainState(ShortBuffer cells,int i) {
        BlockState block=state(cells,i);
        return i<64*256 && block.is(Blocks.STONE) ? Blocks.DEEPSLATE.defaultBlockState() : block;
    }
    private static BlockPos pos(int key,int i) { return new BlockPos(x(key)*16+(i&15),(i>>8)-64,z(key)*16+((i>>4)&15)); }

    private static Holder<Biome> deepOcean(WorldGenContext context) {
        return context.level().registryAccess().registryOrThrow(Registries.BIOME).getHolderOrThrow(Biomes.DEEP_OCEAN);
    }

    // The border restricts players, not chunk requests. Outside the live map, skip
    // vanilla land generation but retain the FEATURES heightmap and border tick setup.
    public static boolean generate(WorldGenContext context,ChunkAccess chunk,String stage) {
        if (Realms.custom(context)) {
            if (stage.equals("generateFeatures")) Realms.generate(context,chunk);
            return true;
        }
        if (context.level().dimension()!=Level.OVERWORLD) return false;
        // CARVERS supplies all blocks. Keep BIOMES for ore selection and FEATURES
        // for ore placement, but never fill or dress terrain that will be replaced.
        if (stage.equals("generateNoise") || stage.equals("generateSurface")) return true;
        boolean live=tracked(chunk.getPos().x,chunk.getPos().z);
        if (!live && stage.equals("generateBiomes")) {
            // A fixed biome alone still produces hills with overworld noise settings.
            chunk.fillBiomesFromNoise(new FixedBiomeSource(deepOcean(context)),null);
            return true;
        }
        if (stage.equals("generateCarvers")) {
            project(context,chunk,live);
            return true;
        }
        return !live && !stage.equals("generateFeatures");
    }

    // A fully padded chunk has no caves or props. Sample it once per world so the
    // whole ocean follows the configured C# seabed without tracking distant chunks.
    private static final class OpenSea {
        static final byte[] template=BridgeHost.terrain(-2,-2);
    }

    // Project before FEATURES so ores replace rock without filling WB caves.
    private static void project(WorldGenContext context,ChunkAccess access,boolean live) {
        if (live && chunks.containsKey(key(access))) return;
        byte[] raw=live ? BridgeHost.terrain(access.getPos().x,access.getPos().z) : OpenSea.template;
        var cells=states(raw);
        ChunkAccess chunk=access instanceof ImposterProtoChunk wrapped ? wrapped.getWrapped() : access;
        for (BlockPos p : new ArrayList<>(chunk.getBlockEntitiesPos())) chunk.removeBlockEntity(p);
        Arrays.fill(chunk.getPostProcessing(),null);
        int bx=chunk.getPos().x*16, bz=chunk.getPos().z*16;
        // Only tracked chunks can straddle the map edge and need mixed biomes.
        var deep=live && (bx<0 || bz<0 || bx+16>width || bz+16>depth) ? deepOcean(context) : null;
        for (int s=0;s<24;s++) {
            var section=chunk.getSection(s);
            if (deep!=null) {
                var prev=section.getBiomes();
                section.fillBiomesFromNoise((qx,qy,qz,sampler)-> qx*4<0 || qz*4<0 || qx*4>=width || qz*4>=depth
                    ? deep : prev.get(qx&3,qy&3,qz&3), null,bx>>2,(s-4)<<2,bz>>2);
            }
            for (int i=0;i<4096;i++) {
                int lx=i&15, ly=i>>8, lz=(i>>4)&15;
                BlockState wanted=terrainState(cells,s*4096+i);
                if (section.getBlockState(lx,ly,lz)!=wanted) section.setBlockState(lx,ly,lz,wanted,false);
            }
        }
        if (live) {
            Record record=new Record(pack(raw));
            if (Stronghold.intersects(bx,bz)) {
                Stronghold.build(chunk,null);
                record.stronghold=true;
            }
            chunks.put(key(access),record);
        }
        Heightmap.primeHeightmaps(chunk,EnumSet.of(Heightmap.Types.WORLD_SURFACE_WG,Heightmap.Types.OCEAN_FLOOR_WG));
        chunk.setLightCorrect(false); chunk.setUnsaved(true);
    }
    // Do not start a new lava-water reaction halfway through a terrain transaction.
    public static void place(BlockState block,Level level,BlockPos pos,BlockState old,boolean piston,LevelChunk chunk) {
        block(old,chunk,pos,block);
        if (!writing.get() || !fluid(block)) block.onPlace(level,pos,old,piston);
    }
    private static boolean fluid(BlockState s) { return s.getBlock()==Blocks.WATER || s.getBlock()==Blocks.LAVA; }
    static boolean naturalLeaf(BlockState s) { return s.getBlock() instanceof LeavesBlock && !s.getValue(LeavesBlock.PERSISTENT); }
    static boolean preserveLeaf(BlockState actual,BlockState previous) {
        // Also protect hand-placed persistent leaves in snapshots predating edit tracking.
        return actual.getBlock() instanceof LeavesBlock && actual.getValue(LeavesBlock.PERSISTENT) && actual!=previous;
    }
    private static final Direction[] neighbors=Direction.values();
    private static void updateCanopy(ServerLevel level,BlockPos p,BlockState actual,BlockState wanted) {
        // Bulk writes skip updateShape. Restore just the leaf ticks around changed supports.
        if (naturalLeaf(wanted)) level.scheduleTick(p,wanted.getBlock(),1);
        if (!(actual.getBlock() instanceof LeavesBlock || wanted.getBlock() instanceof LeavesBlock ||
                actual.is(BlockTags.LOGS) || wanted.is(BlockTags.LOGS))) return;
        for (Direction direction:neighbors) {
            BlockPos q=p.relative(direction);
            LevelChunk adjacent=level.getChunkSource().getChunkNow(q.getX()>>4,q.getZ()>>4);
            if (adjacent==null) continue; // postProcessGeneration checks this on the next load
            BlockState leaf=adjacent.getBlockState(q);
            if (naturalLeaf(leaf)) level.scheduleTick(q,leaf.getBlock(),1);
        }
    }
    private static void scheduleCanopy(LevelChunk chunk,int key,Record record) {
        // Fresh C# leaf states already use distance=7, persistent=false. Raw section
        // replacement bypasses vanilla placement, so seed distance propagation when
        // the chunk and its neighbours are available, before random ticks start.
        ShortBuffer generated=null;
        for (int s=0;s<24;s++) {
            LevelChunkSection section=chunk.getSection(s);
            if (!section.maybeHas(Terrain::naturalLeaf)) continue;
            if (generated==null) generated=states(unpack(record.last));
            for (int j=0;j<4096;j++) {
                BlockState leaf=section.getBlockState(j&15,j>>8,(j>>4)&15);
                int i=s*4096+j;
                if (naturalLeaf(leaf) && !record.edits.get(i) && naturalLeaf(state(generated,i)))
                    chunk.getLevel().scheduleTick(pos(key,i),leaf.getBlock(),1);
            }
        }
    }
    private static boolean reaction(BlockState s) {
        return s.getBlock()==Blocks.OBSIDIAN || s.getBlock()==Blocks.COBBLESTONE || s.getBlock()==Blocks.STONE || s.getBlock()==Blocks.BASALT;
    }
    // Called on successful vanilla changes. Record only flow/solidification, not buckets, builds or commands.
    public static void block(BlockState old,LevelChunk chunk,BlockPos pos,BlockState now) {
        if (old==null || writing.get() || chunk.getLevel().dimension()!=Level.OVERWORLD) return;
        if (!tracked(chunk.getPos().x,chunk.getPos().z)) return;
        Record r=chunks.get(key(chunk));
        if (r==null) return;
        int i=((pos.getY()+64)<<8)|((pos.getZ()&15)<<4)|(pos.getX()&15);
        if (i<0 || i>=VOLUME) return;
        // Nearest cause wins: spreading fluid during a bucket action is not a player placement.
        String cause=walker.walk(frames -> frames.limit(40).map(StackWalker.StackFrame::getClassName)
            .filter(name -> switch(name) {
                case "net.minecraft.world.level.material.FlowingFluid","net.minecraft.world.level.material.LavaFluid","net.minecraft.world.level.block.LiquidBlock", // FlowingFluid, LavaFluid, LiquidBlock
                     "net.minecraft.server.level.ServerPlayerGameMode","net.minecraft.world.item.BlockItem","net.minecraft.world.item.BucketItem", // ServerPlayerGameMode, BlockItem, BucketItem
                     "net.minecraft.server.commands.FillCommand","net.minecraft.server.commands.SetBlockCommand","net.minecraft.server.commands.CloneCommands" -> true; // fill, setblock, clone
                default -> false;
            }).findFirst().orElse(""));
        boolean natural=cause.equals("net.minecraft.world.level.material.FlowingFluid") || cause.equals("net.minecraft.world.level.material.LavaFluid") || cause.equals("net.minecraft.world.level.block.LiquidBlock");
        if (!cause.isEmpty() && !natural) r.edits.set(i);
        r.residue.set(i,natural && (fluid(now) || reaction(now)));
    }
    public static void load(LevelChunk chunk) {
        if (chunk.getLevel().dimension()!=Level.OVERWORLD) { Realms.load(chunk); return; }
        if (!tracked(chunk.getPos().x,chunk.getPos().z)) return;
        int key=key(chunk); Record r=chunks.get(key);
        if (r==null) return;
        if(!r.stronghold && Stronghold.intersects(x(key)*16,z(key)*16)) {
            writing.set(true);
            try { Stronghold.build(chunk,r.edits); r.stronghold=true; }
            finally { writing.set(false); }
        }
        if (dirty.remove(key)) refresh((ServerLevel)chunk.getLevel(),key,r);
        if (cleanup.remove(key)) clean((ServerLevel)chunk.getLevel(),key,r);
        scheduleCanopy(chunk,key,r);
    }
    static int update(ServerLevel level,byte[] data) {
        var keys=ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN).asIntBuffer();
        int changed=0;
        while (keys.hasRemaining()) {
            int k=keys.get(); Record r=chunks.get(k);
            if (r==null) continue;
            if (level.getChunkSource().getChunkNow(x(k),z(k))==null) { dirty.add(k); continue; }
            dirty.remove(k);
            changed+=refresh(level,k,r);
        }
        for (int k : new ArrayList<>(cleanup)) {
            if (level.getChunkSource().getChunkNow(x(k),z(k))==null) continue;
            cleanup.remove(k); changed+=clean(level,k,chunks.get(k));
        }
        return changed;
    }
    private static int refresh(ServerLevel level,int k,Record r) {
        byte[] next=BridgeHost.terrain(x(k),z(k));
        byte[] previous=unpack(r.last);
        if (Arrays.equals(next,previous)) return 0;
        byte[] original=unpack(r.base);
        var old=states(original); var before=states(previous); var after=states(next);
        int count=0;
        boolean waterChanged=false;
        writing.set(true);
        try {
            // Include untouched cave-air gaps between the old and new surface. Underground
            // simulation, ores, fallen blocks and a changed stone variant aren't player edits.
            int[] low=new int[256],high=new int[256];
            Arrays.fill(low,VOLUME); Arrays.fill(high,-1);
            for (int i=0;i<VOLUME;i++) {
                if (before.get(i)==after.get(i)) continue;
                int col=i&255;
                if (low[col]==VOLUME) low[col]=i;
                high[col]=i;
            }
            for (int col=0;col<256;col++) {
                if (high[col]<0) continue;
                int top=high[col];
                // A receding surface can leave floating debris even where both samples say air.
                if (after.get(top)==0 && before.get(top)!=0) top=VOLUME-256+col;
                for (int i=low[col];i<=top;i+=256) {
                    var wanted=terrainState(after,i);
                    if (before.get(i)!=after.get(i) && (fluid(state(before,i)) || fluid(wanted))) waterChanged=true;
                    if (r.edits.get(i)) continue;
                    var p=pos(k,i);
                    if(r.stronghold && Stronghold.protects(p.getX(),p.getY(),p.getZ())) continue;
                    var actual=level.getBlockState(p);
                    if (preserveLeaf(actual,state(before,i))) continue;
                    if (actual!=wanted && level.setBlock(p,wanted,2|16|32)) {
                        count++;
                        updateCanopy(level,p,actual,wanted);
                    }
                    r.residue.clear(i); old.put(i,after.get(i));
                }
            }
        } finally { writing.set(false); }
        r.last=pack(next); r.base=Arrays.equals(next,original) ? r.last : pack(original);
        if (waterChanged) {
            for (int dx=-1;dx<=1;dx++) for (int dz=-1;dz<=1;dz++) {
                int neighbor=key(x(k)+dx,z(k)+dz); Record n=chunks.get(neighbor);
                if (n!=null && !n.residue.isEmpty()) cleanup.add(neighbor);
            }
        }
        return count;
    }
    private static int clean(ServerLevel level,int k,Record r) {
        if (r==null || r.residue.isEmpty()) return 0;
        var original=states(unpack(r.base)); int count=0;
        writing.set(true);
        try {
            for (int i=r.residue.nextSetBit(0); i>=0; i=r.residue.nextSetBit(i+1)) {
                if (r.edits.get(i)) continue;
                var p=pos(k,i);
                if(r.stronghold && Stronghold.protects(p.getX(),p.getY(),p.getZ())) continue;
                var actual=level.getBlockState(p); var wanted=terrainState(original,i);
                if ((fluid(actual)||reaction(actual)) && actual!=wanted && level.setBlock(p,wanted,2|16|32)) count++;
            }
            r.residue.clear();
        } finally { writing.set(false); }
        return count;
    }
    private static void bytes(DataOutputStream out,byte[] bytes) throws IOException { out.writeInt(bytes.length); out.write(bytes); }
    private static byte[] bytes(DataInputStream in) throws IOException {
        int n=in.readInt(); if (n<0 || n>2*VOLUME+1024) throw new IOException("Invalid record length");
        byte[] b=new byte[n]; in.readFully(b); return b;
    }
    static void save(DataOutputStream out) throws IOException {
        out.writeInt(FORMAT); out.writeInt(width); out.writeInt(depth);
        var snapshot=new HashMap<>(chunks); out.writeInt(snapshot.size());
        for (var entry:snapshot.entrySet()) {
            int k=entry.getKey(); Record r=entry.getValue(); out.writeInt(k);
            bytes(out,r.base); bytes(out,r.base==r.last ? new byte[0] : r.last); bytes(out,r.residue.toByteArray());
            out.writeBoolean(dirty.contains(k)); out.writeBoolean(cleanup.contains(k));
            bytes(out,r.edits.toByteArray());
        }
        // Optional trailer. Older readers stop after the last chunk.
        out.writeByte(WATER_REVISION);
        for(var e:snapshot.entrySet()) if(e.getValue().stronghold) out.writeInt(e.getKey());
    }
    static void read(DataInputStream in) throws IOException {
        if (in.readInt()!=FORMAT || in.readInt()!=width || in.readInt()!=depth) throw new IOException("Requires a matching full-map save");
        int count=in.readInt(); if (count<0 || count>(long)(side/16+5)*(side/16+5)) throw new IOException("Bad chunk count");
        for (int i=0;i<count;i++) {
            int k=in.readInt(); Record r=new Record(bytes(in)); var last=bytes(in);
            if (last.length!=0) r.last=last;
            r.residue.or(BitSet.valueOf(bytes(in)));
            if (in.readBoolean()) dirty.add(k);
            if (in.readBoolean()) cleanup.add(k);
            r.edits.or(BitSet.valueOf(bytes(in)));
            if (!tracked(x(k),z(k))) throw new IOException("Chunk outside WorldBox bounds");
            chunks.put(k,r);
            BridgeHost.watch(k);
        }
        // Recheck old local shore heights on demand, preserving player edits.
        if (in.read()!=WATER_REVISION) dirty.addAll(chunks.keySet());
        for(int b;(b=in.read())>=0;) {
            int key=(b<<24)|(in.readUnsignedByte()<<16)|in.readUnsignedShort();
            Record r=chunks.get(key);
            if(r==null || !Stronghold.intersects(x(key)*16,z(key)*16)) throw new IOException("Bad stronghold chunk");
            r.stronghold=true;
        }
    }
}
