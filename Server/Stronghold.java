package net.minecraft.server.network;

import net.minecraft.core.BlockPos;
import net.minecraft.core.Direction;
import net.minecraft.world.level.block.Blocks;
import net.minecraft.world.level.block.EndPortalFrameBlock;
import net.minecraft.world.level.block.state.BlockState;
import net.minecraft.world.level.chunk.ChunkAccess;
import java.util.BitSet;

/** Coordinates relative to the original WorldBox centre. The entire interior,
 * including air, stays outside live overworld rewrites and residue cleanup. */
final class Stronghold {
    static final int FLOOR=-24, HEIGHT=8, X=21, Z=14;
    private static int cx() { return BridgeHost.width/2; }
    private static int cz() { return BridgeHost.depth/2; }

    static boolean intersects(int x,int z) {
        return x<=cx()+X && x+15>=cx()-X && z<=cz()+Z && z+15>=cz()-Z;
    }

    static boolean protects(int x,int y,int z) {
        return y>=FLOOR && y<=FLOOR+HEIGHT && Math.abs(x-cx())<=X && Math.abs(z-cz())<=Z;
    }

    static BlockState state(int x,int y,int z) {
        int a=Math.abs(x), b=Math.abs(z);
        int pat=Math.floorMod(47*x+37*z+13*y,17);
        BlockState stone=(pat<2 ? Blocks.MOSSY_STONE_BRICKS : pat==2 ? Blocks.CRACKED_STONE_BRICKS : Blocks.STONE_BRICKS).defaultBlockState();
        if(y==0 || y==HEIGHT) {
            if(y==HEIGHT && a%6==3 && b%6==3) return Blocks.SEA_LANTERN.defaultBlockState();
            return stone;
        }
        if(a==X || b==Z) return stone;
        // Portal hall, two libraries, outer galleries and corner guard rooms.
        if(a==8 && b>1 && Math.abs(b-11)>1 || b==8 && a>1 && Math.abs(a-14)>1)
            return y==4 && (a+b)%4==0 ? Blocks.IRON_BARS.defaultBlockState() : stone;
        if((a==6 && b==6) || (a==19 && b==12)) return y==5 ? Blocks.SEA_LANTERN.defaultBlockState() : stone;
        if(a>=10 && a<=19 && (b==7 || b==4) && a!=14 && y<=4) return Blocks.BOOKSHELF.defaultBlockState();
        if(a==20 && b<=6 && y<=5) return Blocks.BOOKSHELF.defaultBlockState();
        if(b==12 && a>=9 && a<=18 && y<=3) return Blocks.IRON_BARS.defaultBlockState();
        if(y==1 && (a==2 && b<=1 || b==2 && a<=1)) {
            Direction inward=a==2 ? (x<0 ? Direction.EAST : Direction.WEST) : (z<0 ? Direction.SOUTH : Direction.NORTH);
            return Blocks.END_PORTAL_FRAME.defaultBlockState().setValue(EndPortalFrameBlock.FACING,inward);
        }
        return Blocks.AIR.defaultBlockState();
    }

    static void build(ChunkAccess chunk,BitSet edits) {
        int bx=chunk.getPos().x*16,bz=chunk.getPos().z*16;
        for(int z=Math.max(bz,cz()-Z);z<=Math.min(bz+15,cz()+Z);z++)
            for(int x=Math.max(bx,cx()-X);x<=Math.min(bx+15,cx()+X);x++)
                for(int y=FLOOR;y<=FLOOR+HEIGHT;y++) {
                    var wanted=state(x-cx(),y-FLOOR,z-cz());
                    if(edits==null) chunk.getSection((y+64)>>4).setBlockState(x&15,y&15,z&15,wanted,false);
                    else if(!edits.get(((y+64)<<8)|((z&15)<<4)|(x&15))) {
                        // Old full-map saves receive the rooms once, never on every load.
                        var p=new BlockPos(x,y,z);
                        if(chunk.getBlockState(p)!=wanted) chunk.setBlockState(p,wanted,false);
                    }
                }
    }
}
