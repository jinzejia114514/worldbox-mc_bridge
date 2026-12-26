import java.util.BitSet;

/** Coordinates relative to the original WorldBox centre. The entire interior,
 * including air, stays outside live overworld rewrites and residue cleanup. */
final class Stronghold {
    static final int FLOOR=-24, HEIGHT=8, X=21, Z=14;
    private static int cx() { return Host.width/2; }
    private static int cz() { return Host.depth/2; }

    static boolean intersects(int x,int z) {
        return x<=cx()+X && x+15>=cx()-X && z<=cz()+Z && z+15>=cz()-Z;
    }

    static boolean protects(int x,int y,int z) {
        return y>=FLOOR && y<=FLOOR+HEIGHT && Math.abs(x-cx())<=X && Math.abs(z-cz())<=Z;
    }

    static dtc state(int x,int y,int z) {
        int a=Math.abs(x), b=Math.abs(z);
        int pat=Math.floorMod(47*x+37*z+13*y,17);
        dtc stone=(pat<2 ? dga.eI : pat==2 ? dga.eJ : dga.eH).o();
        if(y==0 || y==HEIGHT) {
            if(y==HEIGHT && a%6==3 && b%6==3) return dga.ii.o();
            return stone;
        }
        if(a==X || b==Z) return stone;
        // Portal hall, two libraries, outer galleries and corner guard rooms.
        if(a==8 && b>1 && Math.abs(b-11)>1 || b==8 && a>1 && Math.abs(a-14)>1)
            return y==4 && (a+b)%4==0 ? dga.eW.o() : stone;
        if((a==6 && b==6) || (a==19 && b==12)) return y==5 ? dga.ii.o() : stone;
        if(a>=10 && a<=19 && (b==7 || b==4) && a!=14 && y<=4) return dga.cl.o();
        if(a==20 && b<=6 && y<=5) return dga.cl.o();
        if(b==12 && a>=9 && a<=18 && y<=3) return dga.eW.o();
        if(y==1 && (a==2 && b<=1 || b==2 && a<=1)) {
            ji inward=a==2 ? (x<0 ? ji.f : ji.e) : (z<0 ? ji.d : ji.c);
            return dga.fy.o().a(din.b,inward);
        }
        return dga.a.o();
    }

    static void build(duy chunk,BitSet edits) {
        int bx=chunk.f().e*16,bz=chunk.f().f*16;
        for(int z=Math.max(bz,cz()-Z);z<=Math.min(bz+15,cz()+Z);z++)
            for(int x=Math.max(bx,cx()-X);x<=Math.min(bx+15,cx()+X);x++)
                for(int y=FLOOR;y<=FLOOR+HEIGHT;y++) {
                    var wanted=state(x-cx(),y-FLOOR,z-cz());
                    if(edits==null) chunk.b((y+64)>>4).a(x&15,y&15,z&15,wanted,false);
                    else if(!edits.get(((y+64)<<8)|((z&15)<<4)|(x&15))) {
                        // Old full-map saves receive the rooms once, never on every load.
                        var p=new jd(x,y,z);
                        if(chunk.a_(p)!=wanted) chunk.a(p,wanted,false);
                    }
                }
    }
}
