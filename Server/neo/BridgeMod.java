package wbmc;

import net.minecraft.server.network.WbmcChannels;
import net.neoforged.bus.api.IEventBus;
import net.neoforged.fml.common.Mod;

@Mod("wbmc")
public final class BridgeMod {
    public BridgeMod(IEventBus bus) {
        bus.addListener(WbmcChannels::register);
    }
}
