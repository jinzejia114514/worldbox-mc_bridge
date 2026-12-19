package local.wbmc;

import net.fabricmc.api.ClientModInitializer;
import net.fabricmc.fabric.api.networking.v1.PayloadTypeRegistry;
import net.fabricmc.fabric.api.client.networking.v1.ClientPlayNetworking;
import net.fabricmc.fabric.api.client.networking.v1.ClientPlayConnectionEvents;
import net.fabricmc.fabric.api.client.rendering.v1.HudRenderCallback;
import net.fabricmc.fabric.api.client.rendering.v1.WorldRenderEvents;
import net.fabricmc.fabric.api.client.rendering.v1.WorldRenderContext;
import net.minecraft.*;
import java.util.*;
import java.net.InetSocketAddress;
import java.nio.ByteBuffer;
import org.lwjgl.BufferUtils;
import org.lwjgl.opengl.GL11;
import org.joml.Quaternionf;
import org.joml.Vector3f;
import org.joml.Matrix4f;
import com.mojang.blaze3d.systems.RenderSystem;

// 1.21.1 intermediary symbols. No game resources in this jar.
public final class BridgeView implements ClientModInitializer {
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
                if (size>512) { in.skipBytes(size); return new Snd(new byte[0]); }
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
    boolean active, rendered;
    int playerFrame;
    class_6367 target;
    private static class_310 client(){ return class_310.method_1551(); }
    private static void playWorldSound(byte[] data) {
        ByteBuffer b=ByteBuffer.wrap(data);
        if(b.remaining()<4)return;
        int n=b.getInt();
        if(n<1||n>128||b.remaining()!=n+32)return;
        byte[] raw=new byte[n]; b.get(raw);
        String id=new String(raw,java.nio.charset.StandardCharsets.UTF_8);
        double x=b.getDouble(),y=b.getDouble(),z=b.getDouble();
        float volume=b.getFloat(),pitch=b.getFloat();
        int split=id.indexOf(':');
        String ns=split<0?"minecraft":id.substring(0,split);
        String path=split<0?id:id.substring(split+1);
        if(path.isEmpty())return;
        class_638 world=client().field_1687;
        if(world==null)return;
        class_3414 sound=class_3414.method_47908(class_2960.method_60655(ns,path));
        world.method_8486(x,y,z,sound,class_3419.field_15248,volume,pitch,false);
    }
    private static boolean local(){
        var net=client().method_1562();
        return net!=null && net.method_48296().method_10755() instanceof InetSocketAddress a
            && a.getAddress()!=null && a.getAddress().isLoopbackAddress();
    }
    @Override public void onInitializeClient() {
        PayloadTypeRegistry.playS2C().register(View.ID,View.CODEC);
        PayloadTypeRegistry.playC2S().register(View.ID,View.CODEC);
        PayloadTypeRegistry.playS2C().register(Snd.ID,Snd.CODEC);
        ClientPlayNetworking.registerGlobalReceiver(Snd.ID,(msg,ctx)->{
            if(!local() || !active || msg.data.length<4)return;
            try { client().execute(() -> playWorldSound(msg.data)); }
            catch(RuntimeException ex){System.err.println("[WBMC] Sound unavailable: "+ex);}
        });
        ClientPlayNetworking.registerGlobalReceiver(View.ID,(msg,ctx)->{
            if(!local())return;
            if(!active && msg.data.length==2 && msg.data[0]==4 && msg.data[1]==6) {
                active=true;
                playerFrame=0;
                ClientPlayNetworking.send(new View(new byte[]{0}));
                System.out.println("[WBMC] Local view connected");
            }
            if(!active || msg.data.length<5) return;
            ByteBuffer b=ByteBuffer.wrap(msg.data);
            int op=b.get(), eid=b.getInt();
            if(op==1 && b.remaining()==2 && pending.size()<96)
                pending.add(new Request(eid,b.getShort()));
            if(op==3 && b.remaining()==BYTES+1 && frames.size()<1024)
                frames.computeIfAbsent(eid,Frame::new).update(b);
            if(op==5 && b.remaining()==0) {
                Frame f=frames.get(eid);
                if(f!=null)f.hurtUntil=System.currentTimeMillis()+250L;
            }
        });
        ClientPlayConnectionEvents.DISCONNECT.register((handler,mc)->{
            active=false; pending.clear(); rendered=false;
            frames.values().forEach(Frame::close); frames.clear();
            if(target!=null){target.method_1238();target=null;}
        });
        WorldRenderEvents.AFTER_ENTITIES.register(this::drawWorld);
        HudRenderCallback.EVENT.register((context,time)->{
            if(!active || client().field_1687==null || !local())return;
            if(client().field_1724!=null && (playerFrame++==0 || playerFrame==90 || playerFrame==360)){
                try { sendView(context,new Request(0,(short)0),client().field_1724); }
                catch(RuntimeException ex){System.err.println("[WBMC] Player view unavailable: "+ex);}
                return;
            }
            if(pending.isEmpty())return;
            Request req=pending.remove();
            if(client().field_1687.method_8469(req.eid()) instanceof class_1309 living){
                try { sendView(context,req,living); }
                catch(RuntimeException ex){System.err.println("[WBMC] Entity view unavailable: "+ex);}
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
                int color=System.currentTimeMillis()<f.hurtUntil?0xFFFF6060:-1;
                vertex(out,mat,-x,-y,l,0,color);vertex(out,mat,x,-y,r,0,color);
                vertex(out,mat,x,y,r,1,color);vertex(out,mat,-x,y,l,1,color);
                if(!rendered){rendered=true;System.out.println("[WBMC] Drawing WorldBox entity "+pair.getKey()+" size="+(2*x)+"x"+(2*y));}
            } finally { matrices.method_22909(); }
        }
    }
    static void vertex(class_4588 out,Matrix4f m,float x,float y,float u,float v,int color) {
        out.method_22918(m,x,y,0).method_39415(color).method_22913(u,v)
            .method_22922(655360).method_60803(15728880).method_22914(0,0,1);
    }
}
