package net.minecraft.server.network;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import net.minecraft.core.registries.Registries;
import net.minecraft.network.chat.Component;
import net.minecraft.network.protocol.common.ClientboundCustomPayloadPacket;
import net.minecraft.resources.ResourceLocation;
import net.minecraft.server.MinecraftServer;
import net.minecraft.server.level.ServerPlayer;
import net.minecraft.world.entity.EntityType;
import net.minecraft.world.entity.npc.Villager;
import net.minecraft.stats.Stats;
import net.minecraft.world.damagesource.DamageSource;
import net.minecraft.world.damagesource.DamageTypes;
import net.minecraft.world.entity.ai.attributes.Attributes;
import net.minecraft.world.inventory.AbstractContainerMenu;
import net.minecraft.world.inventory.MerchantMenu;
import net.minecraft.world.item.Item;
import net.minecraft.world.item.ItemStack;
import net.minecraft.world.item.Items;
import net.minecraft.world.item.trading.*;
import net.minecraft.world.level.ClipContext;
import net.minecraft.world.level.Level;
import net.minecraft.world.phys.HitResult;
import net.minecraft.world.phys.Vec3;

/** One server-owned merchant per open window. Unity renews it while the adult is still eligible. */
// MerchantMenu casts its trader to Entity for shift-click sounds. This proxy is never added to a level.
final class Diplomacy extends Villager {
    private final WbmcChannels.Peer peer;
    private final long actor, kingdom;
    private final int role, tier;
    private final long ticket;
    private final MerchantOffer delivery;
    private AbstractContainerMenu menu;
    private Vec3 origin;
    private int until;

    private Diplomacy(ServerPlayer player,WbmcChannels.Peer peer,long actor,long kingdom,int role,int tier,int cargo,long ticket) {
        super(EntityType.VILLAGER,player.level());
        this.peer=peer;
        this.actor=actor;
        this.kingdom=kingdom;
        this.role=role;
        this.tier=tier;
        this.ticket=ticket;
        MerchantOffers list=offers(role,tier);
        delivery=tier<0 ? null : order(cargo);
        // Put the limited order first, even for a toolsmith who also buys oak logs.
        if(delivery!=null) list.add(0,delivery);
        setOffers(list);
    }

    private static MerchantOffers offers(int role,int tier) {
        MerchantOffers list=new MerchantOffers();
        if (tier<0) {
            // One reparations payment. The button cannot mint emeralds by reselling the result.
            list.add(new MerchantOffer(new ItemCost(Items.EMERALD,8),new ItemStack(Items.PAPER),1,0,0));
            return list;
        }
        record Stock(Item buy,int count,Item sell,int amount,int price) {}
        Stock stock=switch(role) {
            case 1 -> new Stock(Items.RAW_IRON,6,Items.IRON_HELMET,1,6);
            case 2 -> new Stock(Items.BEEF,9,Items.COOKED_BEEF,4,3);
            case 3 -> new Stock(Items.PAPER,24,Items.COMPASS,1,5);
            case 4 -> new Stock(Items.ROTTEN_FLESH,24,Items.REDSTONE,8,3);
            case 5 -> new Stock(Items.WHEAT,18,Items.BREAD,6,2);
            case 6 -> new Stock(Items.COD,12,Items.COOKED_COD,6,2);
            case 7 -> new Stock(Items.FLINT,16,Items.ARROW,16,2);
            case 8 -> new Stock(Items.LEATHER,8,Items.SADDLE,1,7);
            case 9 -> new Stock(Items.BOOK,6,Items.BOOKSHELF,1,4);
            case 10 -> new Stock(Items.STONE,20,Items.BRICKS,12,3);
            case 12 -> new Stock(Items.WHITE_WOOL,12,Items.WHITE_BED,1,3);
            case 13 -> new Stock(Items.OAK_LOG,16,Items.IRON_AXE,1,5);
            case 14 -> new Stock(Items.COAL,16,Items.IRON_SWORD,1,4);
            default -> new Stock(Items.APPLE,10,Items.TORCH,12,2);
        };
        list.add(new MerchantOffer(new ItemCost(stock.buy,stock.count),new ItemStack(Items.EMERALD),8,0,0));
        list.add(new MerchantOffer(new ItemCost(Items.EMERALD,stock.price-tier),new ItemStack(stock.sell,stock.amount),8,0,0));
        return list;
    }

    private static MerchantOffer order(int cargo) {
        ItemCost cost=switch(cargo) {
            case 1 -> new ItemCost(Items.BREAD,16);
            case 2 -> new ItemCost(Items.OAK_LOG,12);
            case 3 -> new ItemCost(Items.COBBLESTONE,32);
            default -> null;
        };
        return cost==null ? null : new MerchantOffer(cost,new ItemStack(Items.EMERALD,2),1,0,0);
    }

    // Creative players can lose standing by attacking residents. Only reparations can earn it back.
    private static boolean sendReceipt(int tier,boolean creative,boolean spectator) {
        return !spectator && (!creative || tier<0);
    }

    static void checkOffers() {
        for(boolean creative:new boolean[]{false,true}) {
            if(!sendReceipt(-1,creative,false) || sendReceipt(-1,creative,true) ||
                    sendReceipt(0,creative,false)==creative || sendReceipt(1,creative,true))
                throw new AssertionError("trade receipt mode");
        }
        for(int cargo=1;cargo<=3;cargo++) {
            var offer=order(cargo);
            if(!offer.getResult().is(Items.EMERALD) || offer.getResult().getCount()!=2 ||
                offer.getCostA().getCount()!=switch(cargo){case 1->16; case 2->12; default->32;})
                throw new AssertionError("supply price "+cargo);
            offer.increaseUses();
            if(!offer.isOutOfStock()) throw new AssertionError("repeated delivery");
        }
        for(int i=0;i<=14;i++) {
            var standard=offers(i,0);
            var trusted=offers(i,1);
            if (standard.size()!=2 || trusted.get(1).getCostA().getCount()<1 ||
                standard.get(1).getCostA().getCount()!=trusted.get(1).getCostA().getCount()+1)
                throw new AssertionError("trade price "+i);
        }
        var payment=offers(5,-1);
        if (!offers(5,0).get(1).getResult().is(Items.BREAD) || payment.size()!=1 ||
                !payment.get(0).getCostA().is(Items.EMERALD) || payment.get(0).getCostA().getCount()!=8)
            throw new AssertionError("farmer/reparations");
        payment.get(0).increaseUses();
        if (!payment.get(0).isOutOfStock()) throw new AssertionError("repeated reparations");
    }

    static Mirrors.Vitals snapshot(ServerPlayer p,WbmcChannels.Peer peer,int dim) {
        var shop=peer.shop;
        // Close spent one-shot offers after the inventory click has finished, even if still hostile.
        if (shop!=null && ((shop.tier<0 && shop.getOffers().get(0).isOutOfStock()) ||
                shop.getTradingPlayer()!=p || p.containerMenu!=shop.menu || dim!=0 || !p.isAlive() ||
                p.isSpectator() || p.tickCount>=shop.until || p.position().distanceToSqr(shop.origin)>36)) {
            peer.shop=null;
            if (p.containerMenu==shop.menu) p.closeContainer();
        }
        return new Mirrors.Vitals(peer.life(p),p.isAlive()?p.getHealth()/Math.max(1,p.getMaxHealth()):0,
            (float)p.getAttributeValue(Attributes.ATTACK_DAMAGE),p.getArmorValue(),
            p.getStats().getValue(Stats.CUSTOM.get(Stats.MOB_KILLS)),p.isSpectator()?2:p.isCreative()?1:0,
            peer.shop==null?0:peer.shop.actor);
    }

    private static String text(ByteBuffer b) {
        return StandardCharsets.UTF_8.decode(b).toString();
    }

    // JNI operation 11. Never accept these commands from a client custom payload.
    static void apply(MinecraftServer server,byte[] data) {
        var b=ByteBuffer.wrap(data).order(ByteOrder.LITTLE_ENDIAN);
        int id=b.getInt(),life=b.getInt(),op=b.get();
        for(var p:server.getPlayerList().getPlayers()) {
            var peer=WbmcChannels.peer(p);
            if(peer==null || peer.id!=id || peer.life(p)!=life || !p.isAlive() || p.level().dimension()!=Level.OVERWORLD) continue;
            if(op==1) p.displayClientMessage(Component.literal(text(b)),true);
            if(op==6) {
                var msg=new WbmcPayload(ResourceLocation.parse("wbmc:view"),java.util.Arrays.copyOfRange(data,b.position(),data.length));
                peer.send(p,new ClientboundCustomPayloadPacket(msg),msg);
            }
            if(p.isSpectator()) return;
            if(op==5) {
                p.awardStat(Stats.MOB_KILLS);
                p.giveExperiencePoints(3);
                if(b.hasRemaining() && !p.isCreative()) {
                    ItemStack reward=new ItemStack(Items.EMERALD,3);
                    if(!p.addItem(reward) && !reward.isEmpty()) p.drop(reward,false);
                    p.displayClientMessage(Component.literal(text(b)),true);
                }
            }
            boolean supply=op==7 || op==8;
            if(op==2 || op==3 || op==4 || supply) {
                Vec3 pos=new Vec3(b.getDouble(),b.getDouble(),b.getDouble());
                if(p.position().distanceToSqr(pos)>(op==4?100:36)) return;
                if(p.level().clip(new ClipContext(p.getEyePosition(),pos.add(0,1,0),ClipContext.Block.COLLIDER,
                        ClipContext.Fluid.NONE,p)).getType()!=HitResult.Type.MISS) return;
                if(op==4) {
                    if(!p.isCreative()) {
                        var type=p.registryAccess().registryOrThrow(Registries.DAMAGE_TYPE).getHolderOrThrow(DamageTypes.MOB_ATTACK);
                        if(p.hurt(new DamageSource(type,pos),b.getFloat())) p.displayClientMessage(Component.literal(text(b)),true);
                    }
                    return;
                }
                long actor=b.getLong(),kingdom=b.getLong();
                int role=b.getInt(),tier=b.getInt();
                int cargo=supply ? b.get() : 0;
                long ticket=supply ? b.getLong() : 0;
                if(supply && (p.isCreative() || tier<0 || cargo<1 || cargo>3 || ticket==0)) return;
                var shop=peer.shop;
                if(op==2 || op==7) {
                    if(shop!=null || p.containerMenu!=p.inventoryMenu) return;
                    shop=new Diplomacy(p,peer,actor,kingdom,role,tier,cargo,ticket);
                    shop.setTradingPlayer(p);
                    shop.openTradingScreen(p,Component.literal(text(b)),1);
                    if(!(p.containerMenu instanceof MerchantMenu)) return;
                    shop.menu=p.containerMenu;
                    peer.shop=shop;
                }
                if(shop==null || shop.actor!=actor || shop.kingdom!=kingdom || shop.role!=role ||
                        (tier<0)!=(shop.tier<0) || shop.ticket!=ticket) return;
                shop.setPos(pos);
                shop.origin=pos;
                shop.until=p.tickCount+24;
            }
            return;
        }
    }
    @Override public boolean showProgressBar() { return false; }
    @Override public void notifyTrade(MerchantOffer offer) {
        offer.increaseUses();
        var customer=getTradingPlayer();
        if (peer.shop!=this || customer==null || !sendReceipt(tier,customer.isCreative(),customer.isSpectator())) return;
        if (offer==delivery) peer.actions.offer(new Mirrors.Action(3,ticket));
        else peer.actions.offer(new Mirrors.Action(tier<0?2:0,kingdom));
    }
}
