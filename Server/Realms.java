import java.io.*;
import java.nio.file.*;
import java.util.*;
import java.util.concurrent.ConcurrentHashMap;
import net.minecraft.server.MinecraftServer;

/** Two 128x128 WorldBox height fields, north first. Zero denotes a lava lake
 * or the void. No access to Unity, even from parallel vanilla worldgen jobs. */
public final class Realms {
    static final int N=128, AREA=N*N, LAVA=42;
    private static final int side=Math.max(Host.width,Host.depth);
    private static final Map<Key,byte[]> columns=new ConcurrentHashMap<>();
    private record Key(boolean end,int x,int z) {}
    // read() runs before vanilla bootstraps its registries on a saved world.
    private static bsx<?> mobType(int roll) {
        return switch(roll%4) {
            case 0 -> bsx.i;  // blaze
            case 1 -> bsx.aA; // piglin
            case 2 -> bsx.Z;  // hoglin
            default -> bsx.H; // enderman
        };
    }

    public static boolean custom(dwe context) {
        var dim=context.a().af();
        return dim==dcw.i || dim==dcw.j;
    }
    // The Nether scales the overworld centre by 1/8 on the client itself.
    public static aqu border(MinecraftServer server,aqu target) {
        return target.af()==dcw.j ? target : server.I();
    }

    private static double axis(int block,int length) {
        return N*.5+(block+.5-length/16.0)*N/side;
    }
    private static int clamp(int i) { return Math.max(0,Math.min(N-1,i)); }
    static int cell(boolean end,int x,int z) {
        if(!end) return clamp((int)Math.floor(axis(z,Host.depth)))*N+clamp((int)Math.floor(axis(x,Host.width)));
        // Fit the donut to the vanilla spike circle (42) and arrival platform (100).
        double r=Math.hypot(x,z);
        if(r==0) return 63*N+64;
        double t=r<42 ? r*.62/42 : r<100 ? .62+(r-42)*.18/58 : Math.min(1,.8+(r-100)*.2/25);
        return clamp((int)Math.round(63+64*z*t/r))*N+clamp((int)Math.round(64+64*x*t/r));
    }

    // Build once per published map, never per chunk. Keep the original lava mask
    // and cap the slope toward it so a one-cell lake cannot grow a vertical rim.
    static final class Surface {
        final byte[] grid;
        final double[] land=new double[AREA];
        Surface(byte[] grid) {
            this.grid=grid;
            double[] tmp=new double[AREA];
            for(int i=0;i<AREA;i++)
                land[i]=grid[i]==0 ? LAVA : LAVA+1+Math.max(0,Byte.toUnsignedInt(grid[i])-98)/3.0;
            for(int pass=0;pass<3;pass++) {
                for(int i=0;i<AREA;i++) {
                    int x=i%N;
                    tmp[i]=(land[x==0?i:i-1]+2*land[i]+land[x==N-1?i:i+1])*.25;
                }
                for(int i=0;i<AREA;i++)
                    land[i]=grid[i]==0 ? LAVA : (tmp[i<N?i:i-N]+2*tmp[i]+tmp[i>=AREA-N?i:i+N])*.25;
            }
            // Two directional sweeps enforce a four-block limit on shared edges.
            for(int i=0;i<AREA;i++) {
                if(i%N!=0) land[i]=Math.min(land[i],land[i-1]+4);
                if(i>=N) land[i]=Math.min(land[i],land[i-N]+4);
            }
            for(int i=AREA-1;i>=0;i--) {
                if(i%N!=N-1) land[i]=Math.min(land[i],land[i+1]+4);
                if(i<AREA-N) land[i]=Math.min(land[i],land[i+N]+4);
            }
            // The shore is halfway between centres. Interpolate toward a submerged
            // bed there, while the actual lake stays flat at LAVA.
            for(int i=0;i<AREA;i++) if(grid[i]==0) land[i]=LAVA-3;
        }
        int nether(int x,int z) {
            double u=axis(x,Host.width),v=axis(z,Host.depth);
            if(u<0 || v<0 || u>=N || v>=N) return 88;
            if(grid[(int)v*N+(int)u]==0) return 0;
            // MC columns sample between tile centres, even across chunk edges.
            u-=.5; v-=.5;
            int a=(int)Math.floor(u),b=(int)Math.floor(v);
            double fx=u-a,fz=v-b;
            int left=clamp(a),right=clamp(a+1),north=clamp(b)*N,south=clamp(b+1)*N;
            double hi=land[north+left]*(1-fx)+land[north+right]*fx;
            double lo=land[south+left]*(1-fx)+land[south+right]*fx;
            return Math.max(LAVA+1,(int)Math.round(hi*(1-fz)+lo*fz));
        }
    }
    private static volatile Surface current;
    static void initialize(byte[] data) { current=new Surface(data); }

    static int top(Surface surface,boolean end,int x,int z) {
        if(!end) return surface.nether(x,z);
        double r=Math.hypot(x,z);
        if(r<=6) return 60;
        if(r>=125) return 0;
        if(Math.abs(x-100)<=5 && Math.abs(z)<=5) return 48;
        int h=Byte.toUnsignedInt(surface.grid[AREA+cell(true,x,z)]);
        if(h==0) {
            // Give the ten vanilla spike footings a shore even on a broken ring.
            if(x>=88 && x<=100 && Math.abs(z)<=3) return 48;
            if(Math.abs(Math.hypot(x,z)-42)<=8) {
                double step=Math.PI/5, a=Math.rint(Math.atan2(z,x)/step)*step;
                if(Math.hypot(x-42*Math.cos(a),z-42*Math.sin(a))<=7) return 44;
            }
        }
        if(h==0) return 0;
        return 44+Math.min(12,Math.max(0,h-98)/7);
    }

    static dtc block(boolean end,int top,int y) {
        if(end) {
            if(top==0 || y>top || y<top-12) return dga.a.o();
            return y>=top-2 ? dga.I.o() : dga.aV.o(); // supported sand over sandstone
        }
        if(y==0) return dga.F.o();
        if(top==0 && y>LAVA-7 && y<=LAVA) return dga.H.o();
        return y<=(top==0 ? LAVA-7 : top) ? dga.dV.o() : dga.a.o();
    }

    public static void generate(dwe context,duy chunk) {
        var level=context.a();
        boolean end=level.af()==dcw.j;
        int cx=chunk.f().e,cz=chunk.f().f,bx=cx*16,bz=cz*16;
        var biome=level.H_().d(lu.aF).g(end ? ded.ah : ded.ac);
        for(int i=0;i<chunk.d().length;i++)
            chunk.b(i).a((x,y,z,sampler)->biome,null,bx>>2,i<<2,bz>>2);
        Surface grid=current;
        byte[] heights=new byte[256];
        for(int i=0;i<256;i++) {
            int x=i&15,z=i>>4;
            int h=top(grid,end,bx+x,bz+z);
            heights[i]=(byte)h;
            if(end && h==0) continue;
            for(int y=end ? h-12 : 0;y<=(h==0 ? LAVA : h);y++)
                chunk.b(y>>4).a(x,y&15,z,block(end,h,y),false);
        }
        if(end) spikes(level,chunk,bx,bz);
        else scatter(level,chunk,heights,bx,bz);
        dyy.a(chunk,EnumSet.of(dyy.a.b,dyy.a.d,dyy.a.e,dyy.a.f));
        chunk.a(true);
        if(end ? bx>=-128 && bx<128 && bz>=-128 && bz<128 :
                Math.abs(bx+8-Host.width/16)<=side/2+8 && Math.abs(bz+8-Host.depth/16)<=side/2+8)
            columns.put(new Key(end,cx,cz),heights);
    }

    private static void spikes(aqu level,duy chunk,int bx,int bz) {
        // Use the fight's seeded positions and heights so healing, crystal counts
        // and the vanilla respawn ritual all agree. Clip every write to this chunk.
        for(var spike:edo.a(level)) {
            int x=spike.a(),z=spike.b(),r=spike.c(),h=spike.d();
            for(int dx=-r;dx<=r;dx++) for(int dz=-r;dz<=r;dz++) {
                int u=x+dx-bx,v=z+dz-bz;
                if(u<0 || v<0 || u>=16 || v>=16 || dx*dx+dz*dz>r*r+1) continue;
                for(int y=35;y<h;y++) chunk.b(y>>4).a(u,y&15,v,dga.co.o(),false);
            }
            if(x<bx || x>=bx+16 || z<bz || z>=bz+16) continue;
            chunk.b(h>>4).a(x&15,h&15,z&15,dga.F.o(),false);
            var crystal=bsx.E.a(level);
            if(crystal!=null) {
                crystal.e(x+.5,h+1,z+.5);
                chunk.a(crystal);
            }
        }
    }

    private static void scatter(aqu level,duy chunk,byte[] heights,int bx,int bz) {
        var rng=new Random(level.C() ^ bx*341873128712L ^ bz*132897987541L);
        int roll=rng.nextInt(512);
        if(level.al()==bqo.a) return;
        // One seeded boss in the first ring, with rare additional bosses farther out.
        int dx=bx+8-Host.width/16,dz=bz+8-Host.depth/16;
        double angle=new Random(level.C()).nextDouble()*Math.PI*2;
        int radius=Math.min(72,side/2-12);
        int bossX=Host.width/16+(int)Math.floor(radius*Math.cos(angle));
        int bossZ=Host.depth/16+(int)Math.floor(radius*Math.sin(angle));
        boolean boss=radius>0 && bx==(bossX&~15) && bz==(bossZ&~15);
        boss|=roll==0 && Math.hypot(dx,dz)>128;
        if(!boss && roll>156) return;
        int x=2+rng.nextInt(12),z=2+rng.nextInt(12);
        int y=heights[x+16*z];
        if(y==0 && !boss) return;
        if(boss) y=Math.max(LAVA,y);
        var type=boss ? bsx.bp : mobType(roll);
        var entity=type.a(level);
        if(entity instanceof btp mob) {
            mob.b(bx+x+.5,y+(boss ? 6 : 1),bz+z+.5,rng.nextFloat()*360,0);
            mob.fR();
            chunk.a(mob);
        }
    }

    static int update(MinecraftServer server,byte[] data) {
        if(data.length!=2*AREA) throw new IllegalArgumentException("Invalid dimension grids");
        initialize(data);
        int count=0;
        for(var key:columns.keySet()) {
            var level=server.a(key.end ? dcw.j : dcw.i);
            if(level==null) continue;
            var chunk=level.l().a(key.x,key.z);
            if(chunk!=null) count+=refresh(chunk,key);
        }
        return count;
    }

    static void load(dvi chunk) {
        var dim=chunk.F().af();
        if(dim!=dcw.i && dim!=dcw.j) return;
        var key=new Key(dim==dcw.j,chunk.f().e,chunk.f().f);
        if(key.end && (key.x==-1 || key.x==0) && (key.z==-1 || key.z==0))
            repairEarlyExit(chunk,key);
        refresh(chunk,key);
    }

    // Older bridge saves opened the fountain during the first fight. Only remove
    // portal blocks in this chunk's part of the podium, never rebuild the arena.
    private static void repairEarlyExit(dvi chunk,Key key) {
        if(!(chunk.F() instanceof aqu level) || level.D()==null) return;
        var fight=level.D().b();
        if(fight.a() || fight.b() || fight.c()) return; // unscanned, dead or previously killed
        var center=fight.f().orElse(null);
        if(center==null || center.u()!=0 || center.w()!=0) return;
        for(int x=-2;x<=2;x++) for(int z=-2;z<=2;z++) {
            if((x>>4)!=key.x || (z>>4)!=key.z || x*x+z*z>6 || (x==0 && z==0)) continue;
            var pos=new jd(x,center.v(),z);
            if(chunk.a_(pos).b()==dga.fx) level.a(pos,dga.a.o(),2|16|32);
        }
    }

    private static int refresh(dvi chunk,Key key) {
        var before=columns.get(key);
        if(before==null) return 0; // preserve explored vanilla chunks from older saves
        int changed=0;
        for(int i=0;i<256;i++) {
            int x=key.x*16+(i&15),z=key.z*16+(i>>4);
            int from=before[i],to=top(current,key.end,x,z);
            if(from==to) continue;
            for(int y=key.end ? 30 : LAVA-6;y<=Math.max(LAVA,Math.max(from,to));y++) {
                dtc old=block(key.end,from,y),next=block(key.end,to,y);
                if(old==next) continue;
                var p=new jd(x,y,z);
                if(chunk.a_(p)==old && chunk.F().a(p,next,2|16|32)) changed++;
            }
            before[i]=(byte)to;
        }
        return changed;
    }

    static void save(Path world) throws IOException {
        try(var out=new DataOutputStream(new BufferedOutputStream(Files.newOutputStream(world.resolve("wb-realms.dat"))))) {
            var snapshot=new HashMap<>(columns);
            out.writeInt(snapshot.size());
            for(var entry:snapshot.entrySet()) {
                var k=entry.getKey();
                out.writeBoolean(k.end); out.writeInt(k.x); out.writeInt(k.z);
                out.write(entry.getValue());
            }
        }
    }
    static void read(Path world) throws IOException {
        Path file=world.resolve("wb-realms.dat");
        if(!Files.exists(file)) return;
        try(var in=new DataInputStream(new BufferedInputStream(Files.newInputStream(file)))) {
            int n=in.readInt();
            if(n<0 || n>256L+(long)(side/16+3)*(side/16+3)) throw new IOException("Bad dimension count");
            for(int i=0;i<n;i++) {
                var key=new Key(in.readBoolean(),in.readInt(),in.readInt());
                byte[] grid=new byte[256]; in.readFully(grid);
                columns.put(key,grid);
            }
        }
    }
}
