package local.wbmc;

import net.fabricmc.api.ClientModInitializer;
import net.fabricmc.fabric.api.networking.v1.PayloadTypeRegistry;
import net.fabricmc.fabric.api.client.networking.v1.ClientPlayNetworking;
import net.fabricmc.fabric.api.client.networking.v1.ClientPlayConnectionEvents;
import net.fabricmc.fabric.api.client.rendering.v1.HudRenderCallback;
import net.fabricmc.fabric.api.client.rendering.v1.WorldRenderEvents;
import net.fabricmc.fabric.api.client.rendering.v1.WorldRenderContext;
import net.minecraft.*;
import javax.sound.sampled.*;
import java.util.*;
import java.net.InetSocketAddress;
import java.nio.ByteBuffer;
import org.lwjgl.BufferUtils;
import org.lwjgl.opengl.GL11;
import org.joml.Quaternionf;
import org.joml.Vector3f;
import org.joml.Matrix4f;
import com.mojang.blaze3d.systems.RenderSystem;
import org.slf4j.Logger;
import org.slf4j.LoggerFactory;

// 1.21.1 intermediary symbols. No game resources in this jar.
public final class BridgeView implements ClientModInitializer {
    private static final Logger LOG=LoggerFactory.getLogger("wbmc_view");
    private static final int SIDE=32, BYTES=SIDE*SIDE*4;
    private record View(byte[] data) implements class_8710 {
        static final class_8710.class_9154<View> ID = new class_8710.class_9154<>(class_2960.method_60655("wbmc","view"));
        static final class_9139<class_9129,View> CODEC = new class_9139<>() {
            public View decode(class_9129 in) {
                int size=in.readableBytes();
                if (size>BYTES+6) { in.skipBytes(size); return new View(new byte[0]); }
                byte[] p=new byte[size]; in.readBytes(p); return new View(p);
            }
            public void encode(class_9129 out,View msg) { out.writeBytes(msg.data); }
        };
        public class_8710.class_9154<View> method_56479() { return ID; }
    }
    private record Snd(byte[] data) implements class_8710 {
        static final class_8710.class_9154<Snd> ID = new class_8710.class_9154<>(class_2960.method_60655("wbmc","sound"));
        static final class_9139<class_9129,Snd> CODEC = new class_9139<>() {
            public Snd decode(class_9129 in) {
                int size=in.readableBytes();
                if (size>32760) { in.skipBytes(size); return new Snd(new byte[0]); }
                byte[] p=new byte[size]; in.readBytes(p); return new Snd(p);
            }
            public void encode(class_9129 out,Snd msg) { out.writeBytes(msg.data); }
        };
        public class_8710.class_9154<Snd> method_56479() { return ID; }
    }

    private static final class Frame {
        final class_2960 id;
        final class_1011 pixels=new class_1011(SIDE,SIDE,false);
        final class_1043 texture=new class_1043(pixels);
        boolean flip;
        long hurtUntil;
        long deathStart;
        Frame(int eid) {
            id=class_2960.method_60655("wbmc","view/"+eid);
            client().method_1531().method_4616(id,texture);
        }
        void close() { client().method_1531().method_4615(id); }
        void update(ByteBuffer b) {
            flip=b.get()!=0;
            for(int y=0;y<SIDE;y++)for(int x=0;x<SIDE;x++)
                pixels.method_4305(x,y,Integer.reverseBytes(b.getInt()));
            texture.method_4524();
        }
    }

    record Request(int eid,short item){}
    final Map<Integer,Frame> frames=new HashMap<>();
    final Queue<Request> pending=new ArrayDeque<>();
    final Map<Integer,PcmPlayer> sounds=new HashMap<>();
    volatile boolean active, rendered;
    boolean audioLogged;
    int playerFrame;
    class_6367 target;
    private static class_310 client(){ return class_310.method_1551(); }

    /// 一条 wbmc:sound PCM 流：Netty 线程只入队，独立守护线程把 s16le 写进 Java Sound。
    private final class PcmPlayer {
        final int id, rate;
        final ArrayDeque<byte[]> queue=new ArrayDeque<>();
        final Object lock=new Object();
        boolean ended, closed, wrote;
        SourceDataLine line;
        final Thread thread;
        PcmPlayer(int id,int rate) {
            this.id=id; this.rate=rate;
            thread=new Thread(this::run,"wbmc-sound-"+id);
            thread.setDaemon(true);
            thread.start();
        }
        void push(byte[] pcm) {
            synchronized(lock) {
                if(closed)return;
                if(queue.size()>=512) { closed=true; queue.clear(); lock.notifyAll(); return; }
                queue.addLast(pcm); lock.notifyAll();
            }
        }
        void end() { synchronized(lock) { ended=true; lock.notifyAll(); } }
        void close() {
            synchronized(lock) { closed=true; queue.clear(); lock.notifyAll(); }
            SourceDataLine l=line;
            if(l!=null) { try { l.stop(); l.flush(); l.close(); } catch(Exception ignored){} }
        }
        void run() {
            SourceDataLine l=null;
            try {
                AudioFormat fmt=new AudioFormat(AudioFormat.Encoding.PCM_SIGNED,rate,16,1,2,rate,false);
                l=AudioSystem.getSourceDataLine(fmt);
                l.open(fmt,4096);
                line=l;
                l.start();
                LOG.info("[WBMC] PCM audio line opened rate={} line={}",rate,l.getLineInfo());
                while(true) {
                    byte[] chunk; boolean finish=false;
                    synchronized(lock) {
                        while(!closed && queue.isEmpty() && !ended) lock.wait();
                        if(closed)break;
                        chunk=queue.pollFirst();
                        if(chunk==null)finish=ended;
                    }
                    if(chunk!=null) {
                        l.write(chunk,0,chunk.length);
                        if(!wrote) {
                            wrote=true;
                            int peak=0;
                            for(int i=0;i+1<chunk.length;i+=2) {
                                int v=(short)((chunk[i]&0xff)|(chunk[i+1]<<8));
                                int a=v<0?-v:v;
                                if(a>peak)peak=a;
                            }
                            LOG.info("[WBMC] PCM audio first chunk {} bytes peak={}",chunk.length,peak);
                        }
                        continue;
                    }
                    if(finish) { l.drain(); break; }
                }
            } catch(Exception ex) {
                LOG.error("[WBMC] PCM audio unavailable", ex);
            } finally {
                if(l!=null) { try { l.stop(); l.flush(); l.close(); } catch(Exception ignored){} }
                synchronized(sounds) { if(sounds.get(id)==this) sounds.remove(id); }
            }
        }
    }

    void startSound(int id,int rate) {
        if(id<=0 || rate<8000 || rate>192000)return;
        synchronized(sounds) {
            PcmPlayer old=sounds.remove(id);
            if(old!=null)old.close();
            if(sounds.size()>=32)return;
            sounds.put(id,new PcmPlayer(id,rate));
            if(!audioLogged) {
                audioLogged=true;
                LOG.info("[WBMC] PCM audio stream started rate={}",rate);
            }
        }
    }

    void chunkSound(int id,byte[] pcm) {
        PcmPlayer p;
        synchronized(sounds) { p=sounds.get(id); }
        if(p!=null)p.push(pcm);
    }

    void endSound(int id) {
        PcmPlayer p;
        synchronized(sounds) { p=sounds.get(id); }
        if(p!=null)p.end();
    }

    void closeSounds() {
        List<PcmPlayer> list;
        synchronized(sounds) { list=new ArrayList<>(sounds.values()); sounds.clear(); }
        for(PcmPlayer p:list)p.close();
    }

    private void playWorldSound(byte[] data) {
        ByteBuffer b=ByteBuffer.wrap(data);
        if(b.remaining()<1)return;
        int kind=b.get();
        if(kind==1) {
            if(b.remaining()!=8)return;
            startSound(b.getInt(),b.getInt());
        } else if(kind==2) {
            if(b.remaining()<8)return;
            int id=b.getInt(), len=b.getInt();
            if(len<=0 || len>16384 || b.remaining()!=len)return;
            byte[] pcm=new byte[len]; b.get(pcm);
            chunkSound(id,pcm);
        } else if(kind==3) {
            if(b.remaining()!=4)return;
            endSound(b.getInt());
        }
    }
    private static boolean local(){
        var net=client().method_1562();
        return net!=null && net.method_48296().method_10755() instanceof InetSocketAddress a
            && a.getAddress()!=null && a.getAddress().isLoopbackAddress();
    }
    private KingdomAtlas atlas;
    @Override public void onInitializeClient() {
        atlas=new KingdomAtlas();
        PayloadTypeRegistry.playS2C().register(View.ID,View.CODEC);
        PayloadTypeRegistry.playC2S().register(View.ID,View.CODEC);
        PayloadTypeRegistry.playS2C().register(Snd.ID,Snd.CODEC);
        ClientPlayNetworking.registerGlobalReceiver(Snd.ID,(msg,ctx)->{
            if(!local() || !active || msg.data.length<2)return;
            try { playWorldSound(msg.data); }
            catch(RuntimeException ex){LOG.error("[WBMC] Sound unavailable", ex);}
        });
        ClientPlayNetworking.registerGlobalReceiver(View.ID,(msg,ctx)->{
            if(!local())return;
            if(!active && msg.data.length==2 && msg.data[0]==4 && msg.data[1]==6) {
                active=true;
                playerFrame=0;
                ClientPlayNetworking.send(new View(new byte[]{0}));
                LOG.info("[WBMC] Local view connected");
            }
            if(!active || msg.data.length<5) return;
            ByteBuffer b=ByteBuffer.wrap(msg.data);
            int op=b.get();
            if(op==7) { atlas.receive(b); return; }
            if(op==8) { atlas.receiveBoard(b); return; }
            int eid=b.getInt();
            if(op==1 && b.remaining()==2 && pending.size()<96)
                pending.add(new Request(eid,b.getShort()));
            if(op==3 && b.remaining()==BYTES+1 && frames.size()<1024)
                frames.computeIfAbsent(eid,Frame::new).update(b);
            if(op==5 && b.remaining()==0) {
                Frame f=frames.get(eid);
                if(f!=null)f.hurtUntil=System.currentTimeMillis()+250L;
            }
            if(op==6 && b.remaining()==0) {
                Frame f=frames.get(eid);
                if(f!=null && f.deathStart==0) f.deathStart=System.currentTimeMillis();
            }
        });
        ClientPlayConnectionEvents.DISCONNECT.register((handler,mc)->{
            active=false; atlas.clear(); pending.clear(); rendered=false;
            closeSounds();
            frames.values().forEach(Frame::close); frames.clear();
            if(target!=null){target.method_1238();target=null;}
        });
        WorldRenderEvents.AFTER_ENTITIES.register(this::drawWorld);
        HudRenderCallback.EVENT.register((context,time)->{
            if(!active || client().field_1687==null || !local())return;
            atlas.hud(context);
            if(client().field_1724!=null && (playerFrame++==0 || playerFrame==90 || playerFrame==360)){
                try { sendView(context,new Request(0,(short)0),client().field_1724); }
                catch(RuntimeException ex){LOG.error("[WBMC] Player view unavailable", ex);}
                return;
            }
            if(pending.isEmpty())return;
            Request req=pending.remove();
            if(client().field_1687.method_8469(req.eid()) instanceof class_1309 living){
                try { sendView(context,req,living); }
                catch(RuntimeException ex){LOG.error("[WBMC] Entity view unavailable", ex);}
            }
        });
    }

    // Request a view from the running client's inventory renderer, using a separate framebuffer.
    void sendView(class_332 context,Request req,class_1309 entity) {
        var mc=client();
        var window=mc.method_22683();
        int width=window.method_4489(),height=window.method_4506();
        float scale=(float)window.method_4495();
        ByteBuffer data=BufferUtils.createByteBuffer(BYTES);
        try {
            if(target==null)target=new class_6367(SIDE,SIDE,true,false);
            target.method_1236(0,0,0,0);
            target.method_1230(false);
            target.method_1235(false);
            RenderSystem.viewport(0,0,width,height);
            float factor=25f/scale/Math.max(.25f,Math.max(entity.method_17681(),entity.method_17682()));
            var rotation=new Quaternionf().rotationZ((float)Math.PI).rotateY(.38f);
            class_490.method_48472(context,16f/scale,(height-2f)/scale,factor,new Vector3f(),rotation,null,entity);
            target.method_1235(false);
            GL11.glReadPixels(0,0,SIDE,SIDE,GL11.GL_RGBA,GL11.GL_UNSIGNED_BYTE,data);
        } finally { mc.method_1522().method_1235(true); }
        byte[] reply=ByteBuffer.allocate(BYTES+3).put((byte)2).putShort(req.item).put(data).array();
        ClientPlayNetworking.send(new View(reply));
    }

    // WorldBox keeps simulating the actor. Only its live sprite is billboarded in world space.
    void drawWorld(WorldRenderContext ctx) {
        if(!active || frames.isEmpty() || ctx.matrixStack()==null || ctx.consumers()==null)return;
        var matrices=ctx.matrixStack();
        var origin=ctx.camera().method_19326();
        var iter=frames.entrySet().iterator();
        while(iter.hasNext()){
            var pair=iter.next();
            Frame f=pair.getValue();
            var e=ctx.world().method_8469(pair.getKey());
            if(!(e instanceof class_8150)){ f.close();iter.remove();continue; }
            var at=e.method_30950(ctx.tickCounter().method_60637(false));
            matrices.method_22903();
            try {
                // InteractionEntity keeps zero base dimensions. Read the synchronized
                // pose dimensions used for its actual hit box instead.
                var dims=e.method_18377(e.method_18376());
                float x=Math.max(.35f,dims.comp_2185())/(2*.68f);
                float y=Math.max(.4f,dims.comp_2186())*.5f;
                matrices.method_22904(at.field_1352-origin.field_1352,at.field_1351-origin.field_1351+y,at.field_1350-origin.field_1350);
                matrices.method_22907(ctx.camera().method_23767());
                var mat=matrices.method_23760().method_23761();
                var out=ctx.consumers().getBuffer(class_1921.method_23578(f.id));
                float l=f.flip?1:0,r=1-l;
                long now=System.currentTimeMillis();
                int color=-1;
                float angle=0f, sink=0f;
                if(f.deathStart>0) {
                    long elapsed=Math.max(0L,now-f.deathStart);
                    float fall=Math.min(1f,elapsed/1000f);
                    angle=(float)(Math.PI*0.5f*fall);
                    sink=y*0.25f*Math.min(1f,elapsed/1500f);
                    int alpha=elapsed<=900L?255:Math.max(0,255-(int)((elapsed-900L)*255L/600L));
                    color=(alpha<<24)|0xFFFFFF;
                } else if(now<f.hurtUntil) {
                    color=0xFFFF6060;
                }
                vertexRot(out,mat,-x,-y,l,0,color,angle,sink);vertexRot(out,mat,x,-y,r,0,color,angle,sink);
                vertexRot(out,mat,x,y,r,1,color,angle,sink);vertexRot(out,mat,-x,y,l,1,color,angle,sink);
                if(!rendered){rendered=true;LOG.info("[WBMC] Drawing WorldBox entity {} size={}x{}",pair.getKey(),2*x,2*y);}
            } finally { matrices.method_22909(); }
        }
    }
    static void vertexRot(class_4588 out,Matrix4f m,float x,float y,float u,float v,int color,float angle,float sink) {
        float c=(float)Math.cos(angle),s=(float)Math.sin(angle);
        vertex(out,m,x*c-y*s,x*s+y*c-sink,u,v,color);
    }
    static void vertex(class_4588 out,Matrix4f m,float x,float y,float u,float v,int color) {
        out.method_22918(m,x,y,0).method_39415(color).method_22913(u,v)
            .method_22922(655360).method_60803(15728880).method_22914(0,0,1);
    }
}
