package local.wbmc;

import com.mojang.blaze3d.platform.NativeImage;
import com.mojang.blaze3d.vertex.VertexConsumer;
import org.joml.Matrix4f;
import java.util.ArrayList;
import java.util.BitSet;
import java.util.LinkedHashMap;
import java.util.List;

// Recover local volumes from the silhouette. A wide head can meet a narrow neck,
// and a long tail stays thin even when it shares a scanline with the torso.
final class SculptedBody {
    private static final int N=32, P=N+2;
    private static final LinkedHashMap<BitSet,SculptedBody> CACHE=new LinkedHashMap<>(128,.75f,true);
    private final List<Face> faces=new ArrayList<>();
    private record Face(int x,int y,int w,int h,int near,int far,int axis,int sign) {}
    private final int[] depth=new int[P*P];

    static SculptedBody get(NativeImage image,boolean item) {
        BitSet mask=new BitSet(N*N+1);
        for(int y=0;y<N;y++) for(int x=0;x<N;x++)
            if((image.getPixelRGBA(x,y)>>>24)>=110) mask.set(y*N+x);
        mask.set(N*N,item);
        var result=CACHE.get(mask);
        if(result==null) {
            result=new SculptedBody(mask,item);
            if(CACHE.size()>=128) CACHE.pollFirstEntry();
            CACHE.put(mask,result);
        }
        return result;
    }

    static void clear(){ CACHE.clear(); }

    private SculptedBody(BitSet mask,boolean item) {
        int[] dist=new int[P*P];
        for(int y=1;y<=N;y++) for(int x=1;x<=N;x++) {
            int i=y*P+x;
            if(!mask.get((y-1)*N+x-1)) continue;
            dist[i]=Math.min(3+Math.min(dist[i-1],dist[i-P]),4+Math.min(dist[i-P-1],dist[i-P+1]));
            depth[i]=1;
        }
        if(!item) {
            // Chamfer distance to transparent pixels, then union the inscribed balls.
            for(int y=N;y>0;y--) for(int x=N;x>0;x--) {
                int i=y*P+x;
                if(dist[i]==0) continue;
                dist[i]=Math.min(dist[i],Math.min(3+Math.min(dist[i+1],dist[i+P]),
                                                  4+Math.min(dist[i+P-1],dist[i+P+1])));
                int r=Math.min(8,(dist[i]+1)/3);
                for(int v=1-r;v<r;v++) for(int u=1-r;u<r;u++) {
                    int j=i+u+v*P;
                    if(depth[j]!=0) depth[j]=Math.max(depth[j],r*r-u*u-v*v);
                }
            }
            for(int i=0;i<depth.length;i++) depth[i]=Math.round((float)Math.sqrt(depth[i]));
        }
        // Merge exposed caps and steps. Shared faces inside a volume are never submitted.
        boolean[] used=new boolean[P*P];
        for(int y=0;y<N;y++) for(int x=0;x<N;x++) {
            int i=(y+1)*P+x+1,d=depth[i];
            if(d==0) continue;
            if(!used[i]) {
                int w=1,h=1;
                while(depth[i+w]==d && !used[i+w]) w++;
                outer: while(y+h<N) {
                    for(int k=0;k<w;k++) if(depth[i+h*P+k]!=d || used[i+h*P+k]) break outer;
                    h++;
                }
                for(int v=0;v<h;v++) for(int u=0;u<w;u++) used[i+v*P+u]=true;
                faces.add(new Face(x,y,w,h,d,d,2,1));
            }
            for(int dir=-1;dir<=1;dir+=2) {
                step(x,y,i,P,dir,0);
                step(x,y,i,1,dir*P,1);
            }
        }
    }

    private void step(int x,int y,int i,int along,int across,int axis) {
        int outer=depth[i],inner=depth[i+across];
        if(inner>=outer || (depth[i-along]==outer && depth[i-along+across]==inner))return;
        int n=1;
        while(depth[i+n*along]==outer && depth[i+n*along+across]==inner)n++;
        faces.add(new Face(x,y,axis==0?1:n,axis==1?1:n,inner,outer,axis,Integer.signum(across)));
    }

    float gripDepth(float x,float y) {
        int i=Math.clamp((int)(x*N),0,N-1)+1+P*(Math.clamp((int)(y*N),0,N-1)+1);
        return Math.max(2,depth[i])/16f;
    }

    void draw(VertexConsumer out,Matrix4f m,int color) {
        for(Face f:faces) {
            float x=f.x/16f-1,y=f.y/16f-1,r=x+f.w/16f,t=y+f.h/16f;
            float u=f.x/32f+.001f,v=f.y/32f+.001f,b=(f.x+f.w)/32f-.001f,h=(f.y+f.h)/32f-.001f;
            float near=f.near/16f,far=f.far/16f;
            for(int s=-1;s<=1;s+=2) {
                float z=s*far,k=f.near==0?far:s*near;
                if(f.axis==2) {
                    VoxelBody.point(out,m,x,y,z,u,v,color,0,0,s);
                    VoxelBody.point(out,m,r,y,z,b,v,color,0,0,s);
                    VoxelBody.point(out,m,r,t,z,b,h,color,0,0,s);
                    VoxelBody.point(out,m,x,t,z,u,h,color,0,0,s);
                } else if(f.axis==0) {
                    float a=f.sign<0?x:r,c=(u+b)*.5f;
                    VoxelBody.point(out,m,a,y,k,c,v,color,f.sign,0,0);
                    VoxelBody.point(out,m,a,y,z,c,v,color,f.sign,0,0);
                    VoxelBody.point(out,m,a,t,z,c,h,color,f.sign,0,0);
                    VoxelBody.point(out,m,a,t,k,c,h,color,f.sign,0,0);
                } else {
                    float a=f.sign<0?y:t,c=(v+h)*.5f;
                    VoxelBody.point(out,m,x,a,k,u,c,color,0,f.sign,0);
                    VoxelBody.point(out,m,x,a,z,u,c,color,0,f.sign,0);
                    VoxelBody.point(out,m,r,a,z,b,c,color,0,f.sign,0);
                    VoxelBody.point(out,m,r,a,k,b,c,color,0,f.sign,0);
                }
                if(f.near==0)break;
            }
        }
    }
}
