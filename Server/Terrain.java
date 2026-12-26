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
    private static final int width=Host.width, depth=Host.depth, side=Math.max(width,depth);
    private static final Map<Integer,Record> chunks=new ConcurrentHashMap<>();
    private static final Set<Integer> dirty=ConcurrentHashMap.newKeySet();
    private static final Set<Integer> cleanup=ConcurrentHashMap.newKeySet();
    private static final ThreadLocal<Boolean> writing=ThreadLocal.withInitial(()->false);
    private static final StackWalker walker=StackWalker.getInstance();
    private static int key(int x,int z) { return ((x+16384)<<15)|(z+16384); }
    private static int x(int k) { return (k>>15)-16384; }
    private static int z(int k) { return (k&32767)-16384; }
    private static int key(duy chunk) { return key(chunk.f().e,chunk.f().f); }
    private static boolean inside(int x,int z) {
        // One ocean apron beyond the border keeps vanilla cliffs and fluids off the coastline.
        return (x+2)*32>width-side && (x-1)*32<width+side && (z+2)*32>depth-side && (z-1)*32<depth+side;
    }
    public static void spawn(aqu level,erk data,boolean bonus,boolean debug) {
        data.a(new jd(Host.spawnX,Host.spawnY,Host.spawnZ),0f);
    }
    static void configure(MinecraftServer server) {
        var level=server.I();
        level.C_().c(width/2.0,depth/2.0);
        level.C_().a((double)side);
        var end=server.a(dcw.j);
        if(end!=null) {
            end.C_().c(0,0);
            end.C_().a(256.0);
        }
    }
    public static void join(aur players,vt connection,aqv player) {
        if (connection.d() instanceof InetSocketAddress address && address.getAddress().isLoopbackAddress()
                && !players.f(player.fX())) players.a(player.fX());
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
    private static dtc state(ShortBuffer cells,int i) { return dfy.a(Short.toUnsignedInt(cells.get(i))); }
    private static jd pos(int key,int i) { return new jd(x(key)*16+(i&15),(i>>8)-64,z(key)*16+((i>>4)&15)); }

    // Called before vanilla light computation; write raw sections once, not 98,304 world.setBlock calls.
    public static void light(dwe context,duy access) {
        if (context.a().af()!=dcw.h || !inside(access.f().e,access.f().f)) return;
        int key=key(access);
        if (chunks.containsKey(key)) return;
        byte[] raw=Host.terrain(x(key),z(key));
        var cells=states(raw);
        duy chunk=access instanceof dvh wrapped ? wrapped.C() : access;
        for (jd p : new ArrayList<>(chunk.c())) chunk.d(p);
        Arrays.fill(chunk.n(),null);
        int bx=chunk.f().e*16, bz=chunk.f().f*16;
        boolean ocean=bx<0 || bz<0 || bx+16>width || bz+16>depth;
        var deep=context.a().H_().d(lu.aF).g(ded.T);
        for (int s=0;s<24;s++) {
            var section=chunk.b(s);
            if (ocean) {
                var prev=section.i();
                section.a((qx,qy,qz,sampler)-> qx*4<0 || qz*4<0 || qx*4>=width || qz*4>=depth
                    ? deep : prev.a(qx&3,qy&3,qz&3), null,bx>>2,(s-4)<<2,bz>>2);
            }
            for (int i=0;i<4096;i++) {
                int lx=i&15, ly=i>>8, lz=(i>>4)&15;
                dtc wanted=state(cells,s*4096+i);
                if (section.a(lx,ly,lz)!=wanted) section.a(lx,ly,lz,wanted,false);
            }
        }
        Record record=new Record(pack(raw));
        if(Stronghold.intersects(bx,bz)) {
            Stronghold.build(chunk,null);
            record.stronghold=true;
        }
        dyy.a(chunk,EnumSet.of(dyy.a.b,dyy.a.d,dyy.a.e,dyy.a.f));
        chunk.b(false); chunk.a(true);
        chunks.put(key,record);
    }
    // Do not start a new lava-water reaction halfway through a terrain transaction.
    public static void place(dtc block,dcw level,jd pos,dtc old,boolean piston,dvi chunk) {
        block(old,chunk,pos,block);
        if (!writing.get() || !fluid(block)) block.a(level,pos,old,piston);
    }
    private static boolean fluid(dtc s) { return s.b()==dga.G || s.b()==dga.H; }
    static boolean naturalLeaf(dtc s) { return s.b() instanceof dki && !s.c(dki.e); }
    static boolean preserveLeaf(dtc actual,dtc previous) {
        // Also protect hand-placed persistent leaves in snapshots predating edit tracking.
        return actual.b() instanceof dki && actual.c(dki.e) && actual!=previous;
    }
    private static final ji[] neighbors=ji.values();
    private static void updateCanopy(aqu level,jd p,dtc actual,dtc wanted) {
        // Bulk writes skip updateShape. Restore just the leaf ticks around changed supports.
        if (naturalLeaf(wanted)) level.a(p,wanted.b(),1);
        if (!(actual.b() instanceof dki || wanted.b() instanceof dki ||
                actual.a(awe.u) || wanted.a(awe.u))) return;
        for (ji direction:neighbors) {
            jd q=p.a(direction);
            dvi adjacent=level.l().a(q.u()>>4,q.w()>>4);
            if (adjacent==null) continue; // postProcessGeneration checks this on the next load
            dtc leaf=adjacent.a_(q);
            if (naturalLeaf(leaf)) level.a(q,leaf.b(),1);
        }
    }
    private static void scheduleCanopy(dvi chunk,int key,Record record) {
        // Fresh C# leaf states already use distance=7, persistent=false. Raw section
        // replacement bypasses vanilla placement, so seed distance propagation when
        // the chunk and its neighbours are available, before random ticks start.
        ShortBuffer generated=null;
        for (int s=0;s<24;s++) {
            dvj section=chunk.b(s);
            if (!section.a(Terrain::naturalLeaf)) continue;
            if (generated==null) generated=states(unpack(record.last));
            for (int j=0;j<4096;j++) {
                dtc leaf=section.a(j&15,j>>8,(j>>4)&15);
                int i=s*4096+j;
                if (naturalLeaf(leaf) && !record.edits.get(i) && naturalLeaf(state(generated,i)))
                    chunk.F().a(pos(key,i),leaf.b(),1);
            }
        }
    }
    private static boolean reaction(dtc s) {
        return s.b()==dga.co || s.b()==dga.m || s.b()==dga.b || s.b()==dga.dY;
    }
    // Called on successful vanilla changes. Record only flow/solidification, not buckets, builds or commands.
    public static void block(dtc old,dvi chunk,jd pos,dtc now) {
        if (old==null || writing.get() || chunk.F().af()!=dcw.h) return;
        Record r=chunks.get(key(chunk));
        if (r==null) return;
        int i=((pos.v()+64)<<8)|((pos.w()&15)<<4)|(pos.u()&15);
        if (i<0 || i>=VOLUME) return;
        // Nearest cause wins: spreading fluid during a bucket action is not a player placement.
        String cause=walker.walk(frames -> frames.limit(40).map(StackWalker.StackFrame::getClassName)
            .filter(name -> switch(name) {
                case "epc","eph","dko", // FlowingFluid, LavaFluid, LiquidBlock
                     "aqw","cso","csv", // ServerPlayerGameMode, BlockItem, BucketItem
                     "amw","aoh","amg" -> true; // fill, setblock, clone
                default -> false;
            }).findFirst().orElse(""));
        boolean natural=cause.equals("epc") || cause.equals("eph") || cause.equals("dko");
        if (!cause.isEmpty() && !natural) r.edits.set(i);
        r.residue.set(i,natural && (fluid(now) || reaction(now)));
    }
    public static void load(dvi chunk) {
        if (chunk.F().af()!=dcw.h) { Realms.load(chunk); return; }
        int key=key(chunk); Record r=chunks.get(key);
        if (r==null) return;
        if(!r.stronghold && Stronghold.intersects(x(key)*16,z(key)*16)) {
            writing.set(true);
            try { Stronghold.build(chunk,r.edits); r.stronghold=true; }
            finally { writing.set(false); }
        }
        if (dirty.remove(key)) refresh((aqu)chunk.F(),key,r);
        if (cleanup.remove(key)) clean((aqu)chunk.F(),key,r);
        scheduleCanopy(chunk,key,r);
    }
    static int update(aqu level,byte[] data) {
        var keys=ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN).asIntBuffer();
        int changed=0;
        while (keys.hasRemaining()) {
            int k=keys.get(); Record r=chunks.get(k);
            if (r==null) continue;
            if (level.l().a(x(k),z(k))==null) { dirty.add(k); continue; }
            dirty.remove(k);
            changed+=refresh(level,k,r);
        }
        for (int k : new ArrayList<>(cleanup)) {
            if (level.l().a(x(k),z(k))==null) continue;
            cleanup.remove(k); changed+=clean(level,k,chunks.get(k));
        }
        return changed;
    }
    private static int refresh(aqu level,int k,Record r) {
        byte[] next=Host.terrain(x(k),z(k));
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
                    var wanted=state(after,i);
                    if (before.get(i)!=after.get(i) && (fluid(state(before,i)) || fluid(wanted))) waterChanged=true;
                    if (r.edits.get(i)) continue;
                    var p=pos(k,i);
                    if(r.stronghold && Stronghold.protects(p.u(),p.v(),p.w())) continue;
                    var actual=level.a_(p);
                    if (preserveLeaf(actual,state(before,i))) continue;
                    if (actual!=wanted && level.a(p,wanted,2|16|32)) {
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
    private static int clean(aqu level,int k,Record r) {
        if (r==null || r.residue.isEmpty()) return 0;
        var original=states(unpack(r.base)); int count=0;
        writing.set(true);
        try {
            for (int i=r.residue.nextSetBit(0); i>=0; i=r.residue.nextSetBit(i+1)) {
                if (r.edits.get(i)) continue;
                var p=pos(k,i);
                if(r.stronghold && Stronghold.protects(p.u(),p.v(),p.w())) continue;
                var actual=level.a_(p); var wanted=state(original,i);
                if ((fluid(actual)||reaction(actual)) && actual!=wanted && level.a(p,wanted,2|16|32)) count++;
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
            if (!inside(x(k),z(k))) throw new IOException("Chunk outside WorldBox bounds");
            chunks.put(k,r);
            Host.watch(k);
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
