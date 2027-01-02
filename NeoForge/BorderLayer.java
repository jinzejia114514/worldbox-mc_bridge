package local.wbmc;

import com.mojang.blaze3d.platform.NativeImage;
import com.mojang.blaze3d.systems.RenderSystem;
import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.GuiGraphics;
import net.minecraft.client.renderer.texture.DynamicTexture;
import net.minecraft.core.BlockPos;
import net.minecraft.resources.ResourceKey;
import net.minecraft.resources.ResourceLocation;
import net.minecraft.world.level.Level;
import net.neoforged.neoforge.client.event.ScreenEvent;
import org.slf4j.LoggerFactory;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.util.HashMap;

final class BorderLayer {
    private static final ResourceLocation ID=ResourceLocation.fromNamespaceAndPath("wbmc_view","kingdoms");
    private final HashMap<String,Field> fields=new HashMap<>();
    private int revision,received,width,height,scale,w,h,step;
    private int[] staging;
    private boolean loaded,noMini,noWorld,noJourney;
    private Object jm,overlay;

    void receive(ByteBuffer b) {
        b.order(ByteOrder.LITTLE_ENDIAN);
        if(b.remaining()<19 || (b.remaining()-13)%6!=0)return;
        int rev=b.getInt(),x=b.getShort()&65535,z=b.getShort()&65535,s=b.get()&255,offset=b.getInt();
        if(x<1 || z<1 || x>4096 || z>4096 || x*z>4194304 || s<4 || s>32)return;
        if(offset==0) {
            revision=rev; received=0; w=x; h=z; step=s; staging=new int[x*z];
        }
        if(staging==null || rev!=revision || received!=offset || w!=x || h!=z || step!=s)return;
        while(b.hasRemaining()) {
            int count=b.getShort()&65535,color=b.getInt();
            if(count==0 || count>staging.length-received){staging=null;return;}
            java.util.Arrays.fill(staging,received,received+count,color);
            received+=count;
        }
        if(received!=staging.length)return;
        NativeImage image=new NativeImage(w,h,false);
        for(int i=0;i<staging.length;i++){
            int c=staging[i],a=i%w,d=i/w;
            boolean edge=a==0 || a==w-1 || d==0 || d==h-1 || staging[i-1]!=c ||
                staging[i+1]!=c || staging[i-w]!=c || staging[i+w]!=c;
            int abgr=(c&255)<<16 | (c&65280) | ((c>>16)&255);
            image.setPixelRGBA(a,d,c==0?0:abgr|(edge?0xd0000000:0x28000000));
        }
        staging=null;
        clearTexture();
        width=w; height=h; scale=s;
        Minecraft.getInstance().getTextureManager().register(ID,new DynamicTexture(image));
        loaded=true;
        if(!noJourney) try {journey();} catch(ReflectiveOperationException|RuntimeException|LinkageError ex){
            noJourney=true; report("JourneyMap",ex);
        }
    }
    private static void report(String name,Throwable ex){
        if(!(ex instanceof ClassNotFoundException))LoggerFactory.getLogger("wbmc_view").warn("[WBMC] {} layer disabled",name,ex);
    }
    private void journey() throws ReflectiveOperationException {
        String api="journeymap.api.v2.client.";
        jm=Class.forName("journeymap.api.client.impl.ClientAPI").getField("INSTANCE").get(null);
        var type=Class.forName(api+"model.MapImage");
        var image=type.getConstructor(ResourceLocation.class,int.class,int.class).newInstance(ID,width,height);
        var layer=Class.forName(api+"display.ImageOverlay");
        overlay=layer.getConstructor(String.class,BlockPos.class,BlockPos.class,type).newInstance("wbmc_view",
            BlockPos.ZERO,new BlockPos(width*scale-1,0,height*scale-1),image);
        layer.getMethod("setDimension",ResourceKey.class).invoke(overlay,Level.OVERWORLD);
        jm.getClass().getMethod("show",Class.forName(api+"display.Displayable")).invoke(jm,overlay);
    }
    void clear(){
        staging=null;
        clearTexture();
    }
    private void clearTexture(){
        if(overlay!=null) try {
            jm.getClass().getMethod("remove",Class.forName("journeymap.api.v2.client.display.Displayable")).invoke(jm,overlay);
        } catch(ReflectiveOperationException|LinkageError|RuntimeException ex){ report("JourneyMap",ex); }
        overlay=null; jm=null;
        if(loaded)Minecraft.getInstance().getTextureManager().release(ID);
        loaded=false;
    }
    private Object field(Object o,String name) throws ReflectiveOperationException {
        var f=fields.get(name);
        if(f==null){f=o.getClass().getDeclaredField(name); f.setAccessible(true);fields.put(name,f);}
        return f.get(o);
    }
    private boolean visible() {
        var level=Minecraft.getInstance().level;
        return loaded && level!=null && level.dimension()==Level.OVERWORLD;
    }
    void screen(ScreenEvent.Render.Post e) {
        var screen=e.getScreen();
        if(noWorld || !visible() || !screen.getClass().getName().equals("xaero.map.gui.GuiMap"))return;
        try {
            if(field(screen,"lastViewedDimensionId")!=Level.OVERWORLD)return;
            double zoom=(double)field(screen,"scale")/(double)field(screen,"screenScale");
            render(e.getGuiGraphics(),screen.width*.5,screen.height*.5,(double)field(screen,"cameraX"),
                    (double)field(screen,"cameraZ"),zoom,0);
        } catch(ReflectiveOperationException|RuntimeException|LinkageError ex){noWorld=true; report("Xaero World Map",ex);}
    }
    private static Object call(Object o,String method) throws ReflectiveOperationException {
        return o.getClass().getMethod(method).invoke(o);
    }
    // Xaero 25 exposes fields on ModSettings. In 26 the active profile and
    // server overrides determine the shape and the effective north lock.
    // Cache the accessors only, so changing a profile takes effect immediately.
    private record MiniOptions(Field shape,Method effective,Method north) {
        static MiniOptions resolve(Class<?> settings) throws ReflectiveOperationException {
            try {
                return new MiniOptions(settings.getField("minimapShape"),null,
                    settings.getMethod("getLockNorth",int.class,int.class));
            } catch(NoSuchFieldException | NoSuchMethodException newer) {
                var profile=Class.forName("xaero.hud.minimap.common.config.option.MinimapProfiledConfigOptions");
                var manager=Class.forName("xaero.lib.client.config.ClientConfigManager");
                var option=Class.forName("xaero.lib.common.config.option.ConfigOption");
                var utils=Class.forName("xaero.hud.minimap.config.util.MinimapConfigClientUtils");
                return new MiniOptions(profile.getField("SHAPE"),manager.getMethod("getEffective",option),
                    utils.getMethod("getEffectiveNorthLocked",int.class,int.class));
            }
        }
        int shape(Object main,Object settings) throws ReflectiveOperationException {
            if(effective==null)return shape.getInt(settings);
            Object manager=call(call(main,"getHudConfigs"),"getClientConfigManager");
            return (int)effective.invoke(manager,shape.get(null));
        }
        boolean locked(Object settings,int diameter,int shape) throws ReflectiveOperationException {
            return (boolean)north.invoke(effective==null?settings:null,diameter,shape);
        }
    }
    private MiniOptions options;

    void hud(GuiGraphics g) {
        var mc=Minecraft.getInstance();
        if(noMini || !visible() || mc.screen!=null || mc.options.hideGui)return;
        try {
            Object session=Class.forName("xaero.common.XaeroMinimapSession").getMethod("getCurrentSession").invoke(null);
            if(session==null)return;
            Object proc=call(session,"getMinimapProcessor"),module=call(proc,"getSession");
            if(!(boolean)call(module,"isActive") || (boolean)call(proc,"getNoMinimapMessageReceived")
                    || (mc.getDebugOverlay().showDebugScreen() && (boolean)call(module,"getHideMinimapUnderF3")))return;
            Object dim=call(proc,"getLastMapDimension");
            if(dim!=null && dim!=Level.OVERWORLD)return;
            Object main=call(session,"getModMain"),settings=call(main,"getSettings");
            if(options==null)options=MiniOptions.resolve(settings.getClass());
            double gui=mc.getWindow().getGuiScale(), factor=(float)call(settings,"getMinimapScale")/gui;
            int size=(int)call(proc,"getMinimapSize"), shape=options.shape(main,settings);
            boolean lock=options.locked(settings,size/2,shape);
            // The processor's texture is twice the displayed diameter. Xaero
            // includes nine pixels of frame on each side of its HUD module.
            int half=(int)(size*factor/4);
            int center=(int)((size/4.0+9)*factor);
            int x=center+(int)module.getClass().getMethod("getEffectiveX",int.class,double.class).invoke(module,g.guiWidth(),gui);
            int y=center+(int)module.getClass().getMethod("getEffectiveY",int.class,double.class).invoke(module,g.guiHeight(),gui);
            double zoom=(double)call(proc,"getMinimapZoom")*factor/2;
            var camera=mc.gameRenderer.getMainCamera();
            var pos=camera.getPosition();
            // Inscribe the overlay in the circular mask instead of spilling into the HUD.
            int clip=shape==1?(int)(half*.707):half-1;
            if(clip<1)return;
            g.enableScissor(x-clip,y-clip,x+clip,y+clip);
            try {render(g,x,y,pos.x,pos.z,zoom,lock?0:Math.toRadians(180-camera.getYRot()));}
            finally {g.disableScissor();}
        } catch(ReflectiveOperationException|RuntimeException|LinkageError ex){noMini=true;report("Xaero Minimap",ex);}
    }
    private void render(GuiGraphics g,double cx,double cy,double x,double z,double zoom,double angle){
        if(!Double.isFinite(zoom) || zoom<=0)return;
        var pose=g.pose();
        pose.pushPose();
        try {
            pose.translate(cx,cy,200);
            pose.mulPose(new org.joml.Quaternionf().rotateZ((float)angle));
            pose.translate(-x*zoom,-z*zoom,0);
            pose.scale((float)(scale*zoom),(float)(scale*zoom),1);
            RenderSystem.enableBlend(); RenderSystem.defaultBlendFunc();
            g.blit(ID,0,0,0,0,width,height,width,height);
        } finally {RenderSystem.disableBlend();pose.popPose();}
    }
}
