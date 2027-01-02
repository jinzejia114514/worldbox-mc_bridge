package local.wbmc;

import com.mojang.blaze3d.vertex.VertexConsumer;
import net.minecraft.client.Minecraft;
import net.minecraft.client.multiplayer.ClientLevel;
import net.minecraft.client.renderer.RenderType;
import net.minecraft.world.level.Level;
import net.minecraft.world.phys.Vec3;
import net.neoforged.neoforge.client.event.RenderLevelStageEvent;
import org.joml.Matrix4f;

import java.nio.ByteBuffer;
import java.util.ArrayDeque;
import java.util.Random;

import static java.lang.Math.*;

/** One local, time-based effect per detonation. No client entities or world edits. */
final class MushroomClouds {
    private static final double TAU = PI * 2;
    private final ArrayDeque<Cloud> clouds = new ArrayDeque<>();
    private ClientLevel owner;

    void clear() {
        clouds.clear();
        owner = null;
    }

    void receive(ByteBuffer b) {
        if (b.remaining() != 29) return;
        int kind = b.get();
        if (kind == 0) { clear(); return; }
        var level = Minecraft.getInstance().level;
        if (level == null || level.dimension() != Level.OVERWORLD || (kind != 1 && kind != 2)) return;
        double x = b.getDouble(), y = b.getDouble(), z = b.getDouble();
        float size = b.getFloat();
        if (!(abs(x) <= 30000000 && abs(y) <= 4096 && abs(z) <= 30000000 && size >= 1 && size <= 160)) return;
        if (owner != level) clear();
        owner = level;
        if (clouds.size() == 3) clouds.removeFirst();
        clouds.addLast(new Cloud(new Vec3(x,y,z), size, kind == 2));
    }

    void render(RenderLevelStageEvent e) {
        if (clouds.isEmpty() || e.getStage() != RenderLevelStageEvent.Stage.AFTER_PARTICLES) return;
        var mc = Minecraft.getInstance();
        if (owner != mc.level) { clear(); return; }
        long now = System.nanoTime();
        var stack = e.getPoseStack();
        var camera = e.getCamera().getPosition();
        var buffers = mc.renderBuffers().bufferSource();
        var type = RenderType.debugQuads();
        VertexConsumer out = null;
        var it = clouds.iterator();
        while (it.hasNext()) {
            var c = it.next();
            double t = (now - c.start) / c.duration;
            if (t >= 1) { it.remove(); continue; }
            if (camera.distanceToSqr(c.center) > 768 * 768) continue;
            if (out == null) out = buffers.getBuffer(type);
            stack.pushPose();
            try {
                Vec3 eye = camera.subtract(c.center);
                stack.translate(-eye.x, -eye.y, -eye.z);
                stack.scale(c.size, c.size, c.size);
                c.draw(new Brush(out, stack.last().pose(), eye.scale(1.0/c.size)), t);
            } finally {
                stack.popPose();
            }
        }
        if (out != null) buffers.endBatch(type);
        if (clouds.isEmpty()) owner = null;
    }

    private static double smooth(double a, double b, double t) {
        double f = max(0, min(1, (t-a)/(b-a)));
        return f*f*(3-2*f);
    }

    private static int mix(int a, int b, double t) {
        t = min(1,max(0,t));
        int r = (int)((a>>16)*(1-t) + (b>>16)*t);
        int g = (int)((a>>8&255)*(1-t) + (b>>8&255)*t);
        int bl = (int)((a&255)*(1-t) + (b&255)*t);
        return (r<<16) | (g<<8) | bl;
    }

    private record Puff(double angle, double u, double v, double w, double phase) {}

    private static final class Cloud {
        final long start = System.nanoTime();
        final double duration;
        final Vec3 center;
        final float size;
        final boolean large;
        final Puff[] puffs = new Puff[540];

        Cloud(Vec3 center, float size, boolean large) {
            this.center = center;
            this.size = size;
            this.large = large;
            duration = large ? 17e9 : 12e9;
            var rand = new Random(Double.doubleToLongBits(center.x) ^ Double.doubleToLongBits(center.z) >>> 16);
            for (int i=0; i<puffs.length; i++) {
                puffs[i] = new Puff(i*2.39996323, rand.nextDouble(), rand.nextDouble(),
                        rand.nextDouble(), rand.nextDouble()*TAU);
            }
        }

        void draw(Brush brush, double t) {
            double rise = 1-pow(1-t, 6);
            double growth = .035 + .965*(1-pow(1-t, 9));
            double height = .035 + .85*rise + .27*t;
            double spread = .08 + .33*growth + .16*t;
            double wind = .19*t*t;
            double hot = 1-smooth(.045, .46, t);
            double fade = 1-smooth(.64, 1, t);

            // The fast pale rim separates from the slower, lingering ground dust.
            double wave = 1-pow(1-min(t/.23,1), 2);
            brush.ring(.035+1.10*wave, .012+.024*wave, .018, .024, 0xffeaca,
                    .94*(1-smooth(.08,.23,t)));
            brush.ring(.022+wave, .013, .035, .011, 0xffba64, .60*(1-smooth(.05,.17,t)));
            double collar = smooth(.12,.27,t)*(1-smooth(.34,.55,t));
            brush.ring(spread*1.22, height*.75, .021, .008, 0xfff7eb, .60*collar);
            if (large) brush.ring(spread*.93, height*.61, .014, .006, 0xffe9da, .52*collar);

            // Low fireball with a golden core and a broken, rising outer shell.
            double fire = 1-smooth(.07,.25,t);
            double core = (.025+.19*(1-pow(1-min(1,t/.12),4)))*fire;
            brush.box(0,core*.80,0,core,core,0xfff7be,fire);
            for (int i=0; i<puffs.length; i++) {
                Puff p = puffs[i];
                double angle = p.angle + t*(.3+p.w);
                double dx = cos(angle), dz = sin(angle);
                double x, y, z, r, extent, alpha;
                int color;
                if (i < 92) {
                    if (t >= .54) continue;
                    double d = (.28+.46*p.u)*(1-pow(1-min(t/.4,1),5));
                    x = dx*d; z = dz*d;
                    r = (.025+.06*p.w)*growth;
                    y = r*(.25+p.v) + t*.08;
                    extent = r*.69;
                    color = mix(mix(0x75675e,0xd2bda3,p.v),0xffbe59,fire*(1-p.u));
                    alpha = .73*(1-smooth(.15,.37+.17*p.v,t));
                } else if (i < 158) {
                    if (fire <= 0) continue;
                    double d = core*(.8+p.v*.55);
                    x = dx*d; z = dz*d;
                    y = core*(.3+1.7*p.u)+t*p.w*.7;
                    r = extent = core*(.13+.40*p.w);
                    color = mix(0xff621c,0xfffbd0,p.u*.8+fire*.32);
                    alpha = fire*.96;
                } else if (i < 300) {
                    // The stem narrows at mid-height and feeds into the underside of the cap.
                    double h = (i-158+p.v)/142;
                    double width = (.057+.073*pow(2*h-1,2)) * growth;
                    double d = width*(.18+p.u*.76);
                    y = height*h + .014*sin(p.phase+t*21) + .18*t*t;
                    x = dx*d + wind*h*h + .015*sin(h*9+t*5);
                    z = dz*d + .012*cos(h*11+t*7);
                    r = width*(.33+.47*p.w);
                    extent = r*1.52;
                    color = mix(mix(0x403b40,0x988579,p.u),0xff872b,hot*(.45+.45*p.w));
                    alpha = .88*(1-smooth(.46+.25*h,.84+.15*h,t));
                } else {
                    // A rolling torus at the edge and overlapping billows across the dome.
                    double roll = p.phase + t*6;
                    boolean rim = i < 440;
                    double d = rim ? .81+.16*cos(roll) : .74*sqrt(p.u);
                    double lift = rim ? .12*sin(roll) : .46-.65*d*d;
                    x = dx*d*spread + wind;
                    z = dz*d*spread;
                    y = height + spread*(lift+.21*(p.v-.5));
                    r = spread*(.095+.125*p.w)*(.9+.10*cos(roll));
                    extent = r*(.75+.37*p.v);
                    double light = lift*.93 + .38*p.v + .15*dx - .08*dz + .11;
                    int smoke = mix(0x38343b,0xe2d7c8,light);
                    int glow = mix(0xef4919,0xfff7b0,.31+p.v*.76-lift);
                    color = mix(smoke,glow,hot*(1.25-.6*p.u));
                    alpha = fade*(.72+.25*p.w);
                }
                brush.box(x,y,z,r,extent,color,alpha);
                if (i >= 300) {
                    // Smaller lit lobes break up the silhouette without a texture atlas.
                    brush.box(x+dx*r*.84,y+extent*.44,z+dz*r*.84,r*.54,extent*.63,
                            mix(color,0xffecd9,.15),alpha*.78);
                }
            }
        }
    }

    private record Brush(VertexConsumer out, Matrix4f matrix, Vec3 eye) {
        void v(double x, double y, double z, int argb) {
            out.addVertex(matrix,(float)x,(float)y,(float)z).setColor(argb);
        }

        // Submit only the three near faces. The render type sorts translucent quads by depth.
        void box(double x, double y, double z, double r, double h, int color, double alpha) {
            if (alpha < .01 || r < .0001) return;
            int a = (int)(255*alpha)<<24;
            double sx = eye.x > x ? r : -r;
            double sy = eye.y > y ? h : -h;
            double sz = eye.z > z ? r : -r;
            int cx = a | mix(color,0x261e26,sx>0?.09:.27);
            int cy = a | (sy>0 ? mix(color,0xffecd6,.19) : mix(color,0x261e26,.37));
            int cz = a | mix(color,0x261e26,sz>0?.22:.12);
            v(x+sx,y-h,z-r,cx); v(x+sx,y+h,z-r,cx); v(x+sx,y+h,z+r,cx); v(x+sx,y-h,z+r,cx);
            v(x-r,y+sy,z-r,cy); v(x+r,y+sy,z-r,cy); v(x+r,y+sy,z+r,cy); v(x-r,y+sy,z+r,cy);
            v(x-r,y-h,z+sz,cz); v(x+r,y-h,z+sz,cz); v(x+r,y+h,z+sz,cz); v(x-r,y+h,z+sz,cz);
        }

        void ring(double r, double y, double w, double h, int color, double alpha) {
            if (alpha < .01) return;
            int c = (int)(255*alpha)<<24 | color;
            double x=1, z=0;
            for (int i=1;i<=96;i++) {
                double u=cos(TAU*i/96), v=sin(TAU*i/96);
                v(x*(r-w),y+h,z*(r-w),c); v(u*(r-w),y+h,v*(r-w),c);
                v(u*r,y,v*r,c); v(x*r,y,z*r,c);
                x=u; z=v;
            }
        }
    }
}
