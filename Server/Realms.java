package net.minecraft.server.network;

import net.minecraft.core.BlockPos;
import net.minecraft.core.Holder;
import net.minecraft.core.registries.Registries;
import net.minecraft.resources.ResourceKey;
import net.minecraft.server.level.ServerLevel;
import net.minecraft.world.Difficulty;
import net.minecraft.world.entity.Entity;
import net.minecraft.world.entity.EntityType;
import net.minecraft.world.entity.Mob;
import net.minecraft.world.entity.boss.enderdragon.EndCrystal;
import net.minecraft.world.level.Level;
import net.minecraft.world.level.biome.Biome;
import net.minecraft.world.level.biome.Biomes;
import net.minecraft.world.level.biome.Climate;
import net.minecraft.world.level.block.Blocks;
import net.minecraft.world.level.block.state.BlockState;
import net.minecraft.world.level.chunk.ChunkAccess;
import net.minecraft.world.level.chunk.LevelChunk;
import net.minecraft.world.level.chunk.status.WorldGenContext;
import net.minecraft.world.level.dimension.end.EndDragonFight;
import net.minecraft.world.level.levelgen.Heightmap;
import net.minecraft.world.level.levelgen.feature.SpikeFeature;
import java.io.*;
import java.nio.file.*;
import java.util.*;
import java.util.concurrent.ConcurrentHashMap;
import net.minecraft.server.MinecraftServer;

/** Two 128x128 WorldBox height fields, north first. Zero denotes a lava lake
 * or the void. No access to Unity, even from parallel vanilla worldgen jobs. */
public final class Realms {
    static final int N=128, AREA=N*N, LAVA=42;
    private static final int side=Math.max(BridgeHost.width,BridgeHost.depth);
    private static final Map<Key,byte[]> columns=new ConcurrentHashMap<>();
    private record Key(boolean end,int x,int z) {}
    // read() runs before vanilla bootstraps its registries on a saved world.
    private static EntityType<?> mobType(int roll) {
        return switch(roll%4) {
            case 0 -> EntityType.BLAZE;  // blaze
            case 1 -> EntityType.PIGLIN; // piglin
            case 2 -> EntityType.HOGLIN;  // hoglin
            default -> EntityType.ENDERMAN; // enderman
        };
    }

    public static boolean custom(WorldGenContext context) {
        var dim=context.level().dimension();
        return dim==Level.NETHER || dim==Level.END;
    }
    // The Nether scales the overworld centre by 1/8 on the client itself.
    public static ServerLevel border(MinecraftServer server,ServerLevel target) {
        return target.dimension()==Level.END ? target : server.overworld();
    }

    private static double axis(int block,int length) {
        return N*.5+(block+.5-length/16.0)*N/side;
    }
    private static int clamp(int i) { return Math.max(0,Math.min(N-1,i)); }
    static int cell(boolean end,int x,int z) {
        if(!end) return clamp((int)Math.floor(axis(z,BridgeHost.depth)))*N+clamp((int)Math.floor(axis(x,BridgeHost.width)));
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
            double u=axis(x,BridgeHost.width),v=axis(z,BridgeHost.depth);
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

    static BlockState block(boolean end,int top,int y) {
        if(end) {
            if(top==0 || y>top || y<top-12) return Blocks.AIR.defaultBlockState();
            return y>=top-2 ? Blocks.SAND.defaultBlockState() : Blocks.SANDSTONE.defaultBlockState(); // supported sand over sandstone
        }
        if(y==0) return Blocks.BEDROCK.defaultBlockState();
        if(top==0 && y>LAVA-7 && y<=LAVA) return Blocks.LAVA.defaultBlockState();
        return y<=(top==0 ? LAVA-7 : top) ? Blocks.NETHERRACK.defaultBlockState() : Blocks.AIR.defaultBlockState();
    }

    public static void generate(WorldGenContext context,ChunkAccess chunk) {
        var level=context.level();
        boolean end=level.dimension()==Level.END;
        int cx=chunk.getPos().x,cz=chunk.getPos().z,bx=cx*16,bz=cz*16;
        var biome=level.registryAccess().registryOrThrow(Registries.BIOME).getHolderOrThrow(end ? Biomes.THE_END : Biomes.NETHER_WASTES);
        for(int i=0;i<chunk.getSections().length;i++)
            chunk.getSection(i).fillBiomesFromNoise((x,y,z,sampler)->biome,null,bx>>2,i<<2,bz>>2);
        Surface grid=current;
        byte[] heights=new byte[256];
        for(int i=0;i<256;i++) {
            int x=i&15,z=i>>4;
            int h=top(grid,end,bx+x,bz+z);
            heights[i]=(byte)h;
            if(end && h==0) continue;
            for(int y=end ? h-12 : 0;y<=(h==0 ? LAVA : h);y++)
                chunk.getSection(y>>4).setBlockState(x,y&15,z,block(end,h,y),false);
        }
        if(end) spikes(level,chunk,bx,bz);
        else scatter(level,chunk,heights,bx,bz);
        Heightmap.primeHeightmaps(chunk,EnumSet.of(Heightmap.Types.WORLD_SURFACE,Heightmap.Types.OCEAN_FLOOR,Heightmap.Types.MOTION_BLOCKING,Heightmap.Types.MOTION_BLOCKING_NO_LEAVES));
        chunk.setUnsaved(true);
        if(end ? bx>=-128 && bx<128 && bz>=-128 && bz<128 :
                Math.abs(bx+8-BridgeHost.width/16)<=side/2+8 && Math.abs(bz+8-BridgeHost.depth/16)<=side/2+8)
            columns.put(new Key(end,cx,cz),heights);
    }

    private static void spikes(ServerLevel level,ChunkAccess chunk,int bx,int bz) {
        // Use the fight's seeded positions and heights so healing, crystal counts
        // and the vanilla respawn ritual all agree. Clip every write to this chunk.
        for(var spike:SpikeFeature.getSpikesForLevel(level)) {
            int x=spike.getCenterX(),z=spike.getCenterZ(),r=spike.getRadius(),h=spike.getHeight();
            for(int dx=-r;dx<=r;dx++) for(int dz=-r;dz<=r;dz++) {
                int u=x+dx-bx,v=z+dz-bz;
                if(u<0 || v<0 || u>=16 || v>=16 || dx*dx+dz*dz>r*r+1) continue;
                for(int y=35;y<h;y++) chunk.getSection(y>>4).setBlockState(u,y&15,v,Blocks.OBSIDIAN.defaultBlockState(),false);
            }
            if(x<bx || x>=bx+16 || z<bz || z>=bz+16) continue;
            chunk.getSection(h>>4).setBlockState(x&15,h&15,z&15,Blocks.BEDROCK.defaultBlockState(),false);
            var crystal=EntityType.END_CRYSTAL.create(level);
            if(crystal!=null) {
                crystal.moveTo(x+.5,h+1,z+.5);
                chunk.addEntity(crystal);
            }
        }
    }

    private static void scatter(ServerLevel level,ChunkAccess chunk,byte[] heights,int bx,int bz) {
        var rng=new Random(level.getSeed() ^ bx*341873128712L ^ bz*132897987541L);
        int roll=rng.nextInt(512);
        if(level.getDifficulty()==Difficulty.PEACEFUL) return;
        // One seeded boss in the first ring, with rare additional bosses farther out.
        int dx=bx+8-BridgeHost.width/16,dz=bz+8-BridgeHost.depth/16;
        double angle=new Random(level.getSeed()).nextDouble()*Math.PI*2;
        int radius=Math.min(72,side/2-12);
        int bossX=BridgeHost.width/16+(int)Math.floor(radius*Math.cos(angle));
        int bossZ=BridgeHost.depth/16+(int)Math.floor(radius*Math.sin(angle));
        boolean boss=radius>0 && bx==(bossX&~15) && bz==(bossZ&~15);
        boss|=roll==0 && Math.hypot(dx,dz)>128;
        if(!boss && roll>156) return;
        int x=2+rng.nextInt(12),z=2+rng.nextInt(12);
        int y=heights[x+16*z];
        if(y==0 && !boss) return;
        if(boss) y=Math.max(LAVA,y);
        var type=boss ? EntityType.WITHER : mobType(roll);
        var entity=type.create(level);
        if(entity instanceof Mob mob) {
            mob.moveTo(bx+x+.5,y+(boss ? 6 : 1),bz+z+.5,rng.nextFloat()*360,0);
            mob.setPersistenceRequired();
            chunk.addEntity(mob);
        }
    }

    static int update(MinecraftServer server,byte[] data) {
        if(data.length!=2*AREA) throw new IllegalArgumentException("Invalid dimension grids");
        initialize(data);
        int count=0;
        for(var key:columns.keySet()) {
            var level=server.getLevel(key.end ? Level.END : Level.NETHER);
            if(level==null) continue;
            var chunk=level.getChunkSource().getChunkNow(key.x,key.z);
            if(chunk!=null) count+=refresh(chunk,key);
        }
        return count;
    }

    static void load(LevelChunk chunk) {
        var dim=chunk.getLevel().dimension();
        if(dim!=Level.NETHER && dim!=Level.END) return;
        var key=new Key(dim==Level.END,chunk.getPos().x,chunk.getPos().z);
        if(key.end && (key.x==-1 || key.x==0) && (key.z==-1 || key.z==0))
            repairEarlyExit(chunk,key);
        refresh(chunk,key);
    }

    // Older bridge saves opened the fountain during the first fight. Only remove
    // portal blocks in this chunk's part of the podium, never rebuild the arena.
    private static void repairEarlyExit(LevelChunk chunk,Key key) {
        if(!(chunk.getLevel() instanceof ServerLevel level) || level.getDragonFight()==null) return;
        var fight=level.getDragonFight().saveData();
        if(fight.needsStateScanning() || fight.dragonKilled() || fight.previouslyKilled()) return; // unscanned, dead or previously killed
        var center=fight.exitPortalLocation().orElse(null);
        if(center==null || center.getX()!=0 || center.getZ()!=0) return;
        for(int x=-2;x<=2;x++) for(int z=-2;z<=2;z++) {
            if((x>>4)!=key.x || (z>>4)!=key.z || x*x+z*z>6 || (x==0 && z==0)) continue;
            var pos=new BlockPos(x,center.getY(),z);
            if(chunk.getBlockState(pos).getBlock()==Blocks.END_PORTAL) level.setBlock(pos,Blocks.AIR.defaultBlockState(),2|16|32);
        }
    }

    private static int refresh(LevelChunk chunk,Key key) {
        var before=columns.get(key);
        if(before==null) return 0; // preserve explored vanilla chunks from older saves
        int changed=0;
        for(int i=0;i<256;i++) {
            int x=key.x*16+(i&15),z=key.z*16+(i>>4);
            int from=before[i],to=top(current,key.end,x,z);
            if(from==to) continue;
            for(int y=key.end ? 30 : LAVA-6;y<=Math.max(LAVA,Math.max(from,to));y++) {
                BlockState old=block(key.end,from,y),next=block(key.end,to,y);
                if(old==next) continue;
                var p=new BlockPos(x,y,z);
                if(chunk.getBlockState(p)==old && chunk.getLevel().setBlock(p,next,2|16|32)) changed++;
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
