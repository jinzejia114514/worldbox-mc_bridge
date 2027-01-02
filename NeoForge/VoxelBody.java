package local.wbmc;

import com.mojang.blaze3d.platform.NativeImage;
import com.mojang.blaze3d.vertex.VertexConsumer;
import org.joml.Matrix4f;
import java.util.List;

// Build once per sprite update. Each opaque run keeps its own width and depth so limbs,
// ears, antlers and held objects retain holes and separate from the torso.
final class VoxelBody {
    record Strip(float u,float v,float end,float depth) {}
    // Left half is the unmodified front. WorldBox supplies no rear animation.
    // Extend the edge materials through each separate run on the back, removing
    // front-only features such as eyes, beaks and buckles. Preserve alpha holes.
    static void back(NativeImage image,boolean item) {
        for(int y=0;y<32;y++) {
            for(int x=0;x<32;x++) image.setPixelRGBA(32+x,y,image.getPixelRGBA(x,y));
            if(item)continue;
            int x=0;
            while(x<32) {
                while(x<32 && (image.getPixelRGBA(x,y)>>>24)<110)x++;
                int left=x;
                while(x<32 && (image.getPixelRGBA(x,y)>>>24)>=110)x++;
                int width=x-left;
                if(width<4)continue;
                int inset=Math.max(1,width/5);
                int a=image.getPixelRGBA(left+inset,y), b=image.getPixelRGBA(x-1-inset,y);
                // Give the rear a central panel and two narrow rims, never two eyes.
                int fill=brightness(a)<brightness(b)?a:b;
                for(int j=left+inset;j<x-inset;j++)image.setPixelRGBA(32+j,y,fill);
            }
        }
    }

    private static int brightness(int c){ return (c&255)+2*((c>>>8)&255)+((c>>>16)&255); }

    static void build(NativeImage image,List<Strip> strips) {
        strips.clear();
        for(int y=0;y<32;y++) {
            int x=0;
            while(x<32) {
                while(x<32 && (image.getPixelRGBA(x,y)>>>24)<110)x++;
                int start=x;
                while(x<32 && (image.getPixelRGBA(x,y)>>>24)>=110)x++;
                if(start==x)break;
                float depth=Math.max(.06f,Math.min(.45f,(x-start)*.032f));
                strips.add(new Strip(start/32f,y/32f,x/32f,depth));
            }
        }
    }
    static void draw(List<Strip> strips,VertexConsumer out,Matrix4f m,int color) {
        for(Strip s:strips) {
            float a=2*s.u-1,b=2*s.end-1,y=2*s.v-1,t=y+1f/16,z=s.depth;
            float u=s.u+.001f,r=s.end-.001f,v=s.v+.001f,h=s.v+1f/32-.001f;
            for(int i=-1;i<=1;i+=2) {
                point(out,m,a,y,i*z,u,v,color,0,0,i); point(out,m,b,y,i*z,r,v,color,0,0,i);
                point(out,m,b,t,i*z,r,h,color,0,0,i); point(out,m,a,t,i*z,u,h,color,0,0,i);
                float x=i<0?a:b,k=i<0?u:r;
                point(out,m,x,y,-z,k,v,color,i,0,0); point(out,m,x,y,z,k,v,color,i,0,0);
                point(out,m,x,t,z,k,h,color,i,0,0); point(out,m,x,t,-z,k,h,color,i,0,0);
                float w=i<0?y:t,q=i<0?v:h;
                point(out,m,a,w,-z,u,q,color,0,i,0); point(out,m,b,w,-z,r,q,color,0,i,0);
                point(out,m,b,w,z,r,q,color,0,i,0); point(out,m,a,w,z,u,q,color,0,i,0);
            }
        }
    }
    static void point(VertexConsumer out,Matrix4f m,float x,float y,float z,float u,float v,
                              int color,float nx,float ny,float nz) {
        out.addVertex(m,x,y,z).setColor(color).setUv((u+(nz>0?0:1))*.5f,v).setOverlay(655360).setLight(15728880).setNormal(nx,ny,nz);
    }
}
