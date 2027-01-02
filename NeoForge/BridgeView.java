package local.wbmc;

import com.mojang.blaze3d.pipeline.TextureTarget;
import com.mojang.blaze3d.platform.NativeImage;
import com.mojang.blaze3d.vertex.VertexConsumer;
import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.GuiGraphics;
import net.minecraft.client.gui.Font;
import net.minecraft.network.chat.Component;
import net.neoforged.neoforge.client.ClientHooks;
import net.neoforged.neoforge.common.util.TriState;
import net.minecraft.client.gui.screens.inventory.InventoryScreen;
import net.minecraft.client.renderer.RenderType;
import net.minecraft.client.renderer.texture.DynamicTexture;
import net.minecraft.network.FriendlyByteBuf;
import net.minecraft.network.codec.StreamCodec;
import net.minecraft.network.protocol.common.custom.CustomPacketPayload;
import net.minecraft.resources.ResourceLocation;
import net.minecraft.world.entity.Interaction;
import net.minecraft.world.entity.LivingEntity;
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

import net.neoforged.api.distmarker.Dist;
import net.neoforged.bus.api.IEventBus;
import net.neoforged.fml.common.Mod;
import net.neoforged.neoforge.common.NeoForge;
import net.neoforged.neoforge.client.event.*;
import net.neoforged.neoforge.network.PacketDistributor;
import net.neoforged.neoforge.network.event.RegisterPayloadHandlersEvent;

@Mod(value="wbmc_view", dist=Dist.CLIENT)
public final class BridgeView {
    private static final Logger LOG=LoggerFactory.getLogger("wbmc_view");
    private static final int SIDE=32, BYTES=SIDE*SIDE*4;
    private record View(byte[] data) implements CustomPacketPayload {
        static final CustomPacketPayload.Type<View> ID = new CustomPacketPayload.Type<>(ResourceLocation.fromNamespaceAndPath("wbmc","view"));
        static final StreamCodec<FriendlyByteBuf,View> CODEC = new StreamCodec<>() {
            public View decode(FriendlyByteBuf in) {
                int size=in.readableBytes();
                if (size>BYTES+6) { in.skipBytes(size); return new View(new byte[0]); }
                byte[] p=new byte[size]; in.readBytes(p); return new View(p);
            }
            public void encode(FriendlyByteBuf out,View msg) { out.writeBytes(msg.data); }
        };
        public CustomPacketPayload.Type<View> type() { return ID; }
    }
    private record Snd(byte[] data) implements CustomPacketPayload {
        static final CustomPacketPayload.Type<Snd> ID = new CustomPacketPayload.Type<>(ResourceLocation.fromNamespaceAndPath("wbmc","sound"));
        static final StreamCodec<FriendlyByteBuf,Snd> CODEC = new StreamCodec<>() {
            public Snd decode(FriendlyByteBuf in) {
                int size=in.readableBytes();
                if (size>32760) { in.skipBytes(size); return new Snd(new byte[0]); }
                byte[] p=new byte[size]; in.readBytes(p); return new Snd(p);
            }
            public void encode(FriendlyByteBuf out,Snd msg) { out.writeBytes(msg.data); }
        };
        public CustomPacketPayload.Type<Snd> type() { return ID; }
    }

    private static final class Frame {
        final ResourceLocation id;
        final NativeImage pixels=new NativeImage(SIDE*2,SIDE,false);
        final DynamicTexture texture=new DynamicTexture(pixels);
        boolean flip;
        final boolean item;
        SculptedBody shape;
        ActorInfo info;
        Frame hand;
        float handX, handY, handW, handH, gripX, gripY;
        final List<VoxelBody.Strip> strips=new ArrayList<>();
        long hurtUntil;
        long deathStart;
        Frame(int eid) { this(eid,"view/"); }
        Frame(int eid,String path) {
            id=ResourceLocation.fromNamespaceAndPath("wbmc",path+eid);
            item=path.equals("held/");
            client().getTextureManager().register(id,texture);
        }
        void close() { if(hand!=null)hand.close(); client().getTextureManager().release(id); }
        void update(ByteBuffer b) {
            flip=b.get()!=0;
            load(b);
        }
        void load(ByteBuffer b) {
            shape=null;
            for(int y=0;y<SIDE;y++)for(int x=0;x<SIDE;x++)
                pixels.setPixelRGBA(x,y,Integer.reverseBytes(b.getInt()));
            VoxelBody.back(pixels,item);
            if(!item)VoxelBody.build(pixels,strips);
            texture.upload();
        }
    }

    record Request(int eid,short item){}
    final BorderLayer borders=new BorderLayer();
    private final MushroomClouds clouds=new MushroomClouds();
    final Map<Integer,Frame> frames=new HashMap<>();
    final Queue<Request> pending=new ArrayDeque<>();
    final Map<Integer,PcmPlayer> sounds=new HashMap<>();
    volatile boolean active, rendered;
    private int models;
    private static BridgeView instance;
    static ActorInfo info(Interaction actor) {
        if(instance==null || !instance.active || actor.level()!=client().level) return null;
        Frame frame=instance.frames.get(actor.getId());
        return frame==null || frame.deathStart!=0 ? null : frame.info;
    }
    boolean audioLogged;
    int playerFrame;
    TextureTarget target;
    private static Minecraft client(){ return Minecraft.getInstance(); }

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
        var net=client().getConnection();
        return net!=null && net.getConnection().getRemoteAddress() instanceof InetSocketAddress a
            && a.getAddress()!=null && a.getAddress().isLoopbackAddress();
    }
    private final KingdomAtlas atlas=new KingdomAtlas();
    public BridgeView(IEventBus bus) {
        instance=this;
        if(!Boolean.getBoolean("wbmc.keepDhCache")) {
            try {
                int removed=DhCache.clean(net.neoforged.fml.loading.FMLPaths.GAMEDIR.get());
                LOG.info("[WBMC] Removed {} files from Distant_Horizons_server_data",removed);
            } catch(Exception e) { LOG.warn("[WBMC] Skipped DH cleanup",e); }
        }
        bus.addListener(this::register);
        bus.addListener(atlas::keys);
        var game=NeoForge.EVENT_BUS;
        game.addListener(atlas::tick);
        game.addListener(this::logout);
        game.addListener(this::drawWorld);
        game.addListener(net.neoforged.bus.api.EventPriority.LOWEST,this::nameTag);
        game.addListener(clouds::render);
        game.addListener(borders::screen);
        game.addListener(this::hud);
    }
    private void register(RegisterPayloadHandlersEvent event) {
        var channels=event.registrar("1.0").optional();
        channels.commonBidirectional(Snd.ID,Snd.CODEC,(msg,ctx)->{
            if(!ctx.flow().isClientbound())return;
            if(!local() || !active || msg.data.length<2)return;
            try { playWorldSound(msg.data); }
            catch(RuntimeException ex){LOG.error("[WBMC] Sound unavailable", ex);}
        });
        channels.commonBidirectional(View.ID,View.CODEC,(msg,ctx)->{
            if(!ctx.flow().isClientbound())return;
            if(!local())return;
            if(!active && msg.data.length==2 && msg.data[0]==4 && msg.data[1]==6) {
                active=true;
                playerFrame=0;
                PacketDistributor.sendToServer(new View(new byte[]{0}));
                PacketDistributor.sendToServer(new View(new byte[]{11}));
                PacketDistributor.sendToServer(new View(new byte[]{12}));
                LOG.info("[WBMC] Local view connected");
            }
            if(!active || msg.data.length<5) return;
            ByteBuffer b=ByteBuffer.wrap(msg.data);
            int op=b.get();
            if(op==9 && b.remaining()==4){models=Math.clamp(b.getInt(),0,2);return;}
            if(op==10){borders.receive(b);return;}
            if(op==11){clouds.receive(b);return;}
            if(op==7) { atlas.receive(b); return; }
            if(op==8) { atlas.receiveBoard(b); return; }
            int eid=b.getInt();
            if(op>=12 && op<=14) {
                Frame f=frames.get(eid);
                if(f==null)return;
                if(op==12) {
                    ActorInfo info=ActorInfo.read(b);
                    if(info!=null)f.info=info;
                } else if(op==13 && b.remaining()==0) {
                    if(f.hand!=null)f.hand.close();
                    f.hand=null;
                } else if(op==13 && b.remaining()==BYTES) {
                    if(f.hand==null) f.hand=new Frame(eid,"held/");
                    f.hand.load(b);
                } else if(op==14 && b.remaining()==24 && f.hand!=null) {
                    float x=b.getFloat(),y=b.getFloat(),w=b.getFloat(),h=b.getFloat();
                    float gx=b.getFloat(),gy=b.getFloat();
                    if(Math.abs(x)<=4 && Math.abs(y)<=4 && w>0 && w<=4 && h>0 && h<=4 &&
                       Math.abs(gx)<=4 && Math.abs(gy)<=4) {
                        f.gripX=gx; f.gripY=gy;
                        f.handX=x; f.handY=y; f.handW=w; f.handH=h;
                    }
                }
                return;
            }
            if(op==1 && b.remaining()==2 && pending.size()<96)
                pending.add(new Request(eid,b.getShort()));
            if(op==3 && b.remaining()==BYTES+1 && (frames.size()<1024 || frames.containsKey(eid)))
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
    }
    private void logout(ClientPlayerNetworkEvent.LoggingOut event) {
            active=false; models=0; SculptedBody.clear(); clouds.clear(); borders.clear(); atlas.clear(); pending.clear(); rendered=false;
            closeSounds();
            frames.values().forEach(Frame::close); frames.clear();
            if(target!=null){target.destroyBuffers();target=null;}
    }
    private void hud(RenderGuiEvent.Post event) {
            var context=event.getGuiGraphics();
            if(!active || client().level==null || !local())return;
            borders.hud(context);
            ActorInfo.hud(context,client());
            if(client().level.dimension()==net.minecraft.world.level.Level.OVERWORLD) atlas.hud(context);
            if(client().player!=null && (playerFrame++==0 || playerFrame==90 || playerFrame==360)){
                try { sendView(context,new Request(0,(short)0),client().player); }
                catch(RuntimeException ex){LOG.error("[WBMC] Player view unavailable", ex);}
                return;
            }
            if(pending.isEmpty())return;
            Request req=pending.remove();
            if(client().level.getEntity(req.eid()) instanceof LivingEntity living){
                try { sendView(context,req,living); }
                catch(RuntimeException ex){LOG.error("[WBMC] Entity view unavailable", ex);}
            }
    }

    // Request a view from the running client's inventory renderer, using a separate framebuffer.
    void sendView(GuiGraphics context,Request req,LivingEntity entity) {
        var mc=client();
        var window=mc.getWindow();
        int width=window.getWidth(),height=window.getHeight();
        float scale=(float)window.getGuiScale();
        ByteBuffer data=BufferUtils.createByteBuffer(BYTES);
        try {
            if(target==null)target=new TextureTarget(SIDE,SIDE,true,false);
            target.setClearColor(0,0,0,0);
            target.clear(false);
            target.bindWrite(false);
            RenderSystem.viewport(0,0,width,height);
            float factor=25f/scale/Math.max(.25f,Math.max(entity.getBbWidth(),entity.getBbHeight()));
            var rotation=new Quaternionf().rotationZ((float)Math.PI).rotateY(.38f);
            InventoryScreen.renderEntityInInventory(context,16f/scale,(height-2f)/scale,factor,new Vector3f(),rotation,null,entity);
            target.bindWrite(false);
            GL11.glReadPixels(0,0,SIDE,SIDE,GL11.GL_RGBA,GL11.GL_UNSIGNED_BYTE,data);
        } finally { mc.getMainRenderTarget().bindWrite(true); }
        byte[] reply=ByteBuffer.allocate(BYTES+3).put((byte)2).putShort(req.item).put(data).array();
        PacketDistributor.sendToServer(new View(reply));
    }

    // Interaction's NAME_TAG attachment is based on its zero-size entity type.
    // Its live dimensions, shared with all three model renderers, start at the feet.
    private void nameTag(RenderNameTagEvent event) {
        if(!active || event.canRender()==TriState.FALSE ||
           !(event.getEntity() instanceof Interaction actor) || !actor.hasCustomName())return;
        Frame frame=frames.get(actor.getId());
        var mc=client();
        if(frame==null || actor.level()!=mc.level)return;
        event.setCanRender(TriState.FALSE);
        var dispatcher=mc.getEntityRenderDispatcher();
        if(frame.deathStart!=0 || mc.options.hideGui || !actor.isCustomNameVisible() ||
           actor.isInvisible() || !ClientHooks.isNameplateInRenderDistance(actor,dispatcher.distanceToSqr(actor)))return;

        Component name=event.getContent();
        if(frame.info!=null && !frame.info.fields()[0].isEmpty() && name.equals(event.getOriginalContent()))
            name=Component.literal(frame.info.fields()[0]).withStyle(name.getStyle());
        var pose=event.getPoseStack();
        pose.pushPose();
        try {
            pose.translate(0,modelHeight(actor)+.3f,0);
            pose.mulPose(dispatcher.cameraOrientation());
            pose.scale(.025f,-.025f,.025f);
            float x=-mc.font.width(name)*.5f;
            int bg=(int)(mc.options.getBackgroundOpacity(.25f)*255)<<24;
            var buffers=event.getMultiBufferSource();
            var matrix=pose.last().pose();
            mc.font.drawInBatch(name,x,0,0x20ffffff,false,matrix,buffers,Font.DisplayMode.SEE_THROUGH,bg,event.getPackedLight());
            mc.font.drawInBatch(name,x,0,-1,false,matrix,buffers,Font.DisplayMode.NORMAL,0,event.getPackedLight());
        } finally { pose.popPose(); }
    }

    private static float modelHeight(Interaction actor) {
        return Math.max(.4f,actor.getDimensions(actor.getPose()).height());
    }

    // WorldBox owns the animation. Fall back to strips and billboards at distance.
    void drawWorld(RenderLevelStageEvent ctx) {
        if(!active || frames.isEmpty() || ctx.getStage()!=RenderLevelStageEvent.Stage.AFTER_ENTITIES || client().level==null)return;
        var matrices=ctx.getPoseStack();
        var origin=ctx.getCamera().getPosition();
        var iter=frames.entrySet().iterator();
        while(iter.hasNext()){
            var pair=iter.next();
            Frame f=pair.getValue();
            var e=client().level.getEntity(pair.getKey());
            if(!(e instanceof Interaction actor)){ f.close();iter.remove();continue; }
            var at=e.getPosition(ctx.getPartialTick().getGameTimeDeltaPartialTick(false));
            matrices.pushPose();
            try {
                // InteractionEntity keeps zero base dimensions. Read the synchronized
                // pose dimensions used for its actual hit box instead.
                var dims=e.getDimensions(e.getPose());
                float x=Math.max(.35f,dims.width())/(2*.68f);
                float y=modelHeight(actor)*.5f;
                matrices.translate(at.x-origin.x,at.y-origin.y+y,at.z-origin.z);
                double distance=at.distanceToSqr(origin);
                boolean solid=models>0 && distance<48*48 && !f.strips.isEmpty();
                boolean fine=solid && models==2 && distance<24*24 && f.info!=null;
                if(solid) matrices.mulPose(new Quaternionf().rotateY((float)Math.toRadians(-e.getYRot())));
                else matrices.mulPose(ctx.getCamera().rotation());
                var mat=matrices.last().pose();
                var out=client().renderBuffers().bufferSource().getBuffer(RenderType.entityCutoutNoCull(f.id));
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
                matrices.translate(0,-sink,0);
                matrices.mulPose(new Quaternionf().rotateZ(angle));
                matrices.scale(f.flip?-x:x,y,Math.min(x,y));
                if(fine) {
                    if(f.shape==null) f.shape=SculptedBody.get(f.pixels,false);
                    f.shape.draw(out,mat,color);
                } else if(solid) VoxelBody.draw(f.strips,out,mat,color);
                else plane(out,mat,color);
                if(f.hand!=null && f.handW>0 && distance<48*48) {
                    float cx=f.handX+.5f*f.handW,cy=f.handY+.5f*f.handH;
                    float depth=fine?f.shape.gripDepth(f.gripX,f.gripY):solid?.32f:0;
                    matrices.translate(2*cx-1,2*cy-1,depth+.025f);
                    matrices.scale(f.handW,f.handH,.6f);
                    var held=client().renderBuffers().bufferSource().getBuffer(RenderType.entityCutoutNoCull(f.hand.id));
                    if(solid) {
                        if(f.hand.shape==null)f.hand.shape=SculptedBody.get(f.hand.pixels,true);
                        f.hand.shape.draw(held,mat,color);
                    } else plane(held,mat,color);
                }
                if(!rendered){rendered=true;LOG.info("[WBMC] Drawing WorldBox entity {} size={}x{}",pair.getKey(),2*x,2*y);}
            } finally { matrices.popPose(); }
        }
    }
    private static void plane(VertexConsumer out,Matrix4f m,int color) {
        vertex(out,m,-1,-1,0,0,color); vertex(out,m,1,-1,.5f,0,color);
        vertex(out,m,1,1,.5f,1,color); vertex(out,m,-1,1,0,1,color);
    }
    static void vertex(VertexConsumer out,Matrix4f m,float x,float y,float u,float v,int color) {
        out.addVertex(m,x,y,0).setColor(color).setUv(u,v)
            .setOverlay(655360).setLight(15728880).setNormal(0,0,1);
    }
}
