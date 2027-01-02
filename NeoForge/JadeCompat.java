package local.wbmc;

import net.minecraft.resources.ResourceLocation;
import net.minecraft.client.Minecraft;
import net.minecraft.world.phys.EntityHitResult;
import net.minecraft.world.entity.Interaction;
import snownee.jade.api.*;
import snownee.jade.api.config.IPluginConfig;

// Discovered by Jade. Nothing in the normal client entry point links to Jade classes.
@WailaPlugin
public final class JadeCompat implements IWailaPlugin, IEntityComponentProvider {
    private static final ResourceLocation ID=ResourceLocation.fromNamespaceAndPath("wbmc_view","character");

    @Override public void registerClient(IWailaClientRegistration registry) {
        registry.registerEntityComponent(this,Interaction.class);
        // Jade normally hides all vanilla Interaction targets. Only substitute the
        // actual crosshair hit when the local bridge has identified this actor.
        registry.addRayTraceCallback((hit,current,original)->{
            if(Minecraft.getInstance().hitResult instanceof EntityHitResult target
                && target.getEntity() instanceof Interaction actor && BridgeView.info(actor)!=null)
                return registry.entityAccessor().hit(target).entity(actor).build();
            return current;
        });
        ActorInfo.jade=true;
    }
    @Override public ResourceLocation getUid(){return ID;}
    @Override public int getDefaultPriority(){return 10000;}

    @Override public void appendTooltip(ITooltip tooltip,EntityAccessor target,IPluginConfig config) {
        if(!(target.getEntity() instanceof Interaction actor))return;
        ActorInfo info=BridgeView.info(actor);
        if(info==null)return;
        tooltip.remove(JadeIds.CORE_OBJECT_NAME);
        tooltip.remove(JadeIds.CORE_MOD_NAME);
        for(var line:info.lines())tooltip.add(line);
    }
}
