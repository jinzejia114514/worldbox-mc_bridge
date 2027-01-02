package local.wbmc;

import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;
import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.GuiGraphics;
import net.minecraft.network.chat.Component;
import net.minecraft.network.chat.MutableComponent;
import net.minecraft.world.entity.Interaction;
import net.minecraft.world.phys.EntityHitResult;

record ActorInfo(int hp,int maxHp,int age,String[] fields) {
    static boolean jade;
    private static final int GOLD=0xffd77d, TEXT=0xf3efe6, LABEL=0xa0b4c4, MINT=0x73dbc5;
    private static final String[] SLOTS={"武器","头盔","护甲","靴子","戒指","护符"};

    static ActorInfo read(ByteBuffer b) {
        if(b.remaining()<24)return null;
        int hp=b.getInt(),max=b.getInt(),age=b.getInt();
        String[] values=new String[12];
        for(int i=0;i<values.length;i++) {
            if(!b.hasRemaining())return null;
            int n=b.get()&255;
            if(n>=128) {
                if(!b.hasRemaining())return null;
                n=(n&127)|((b.get()&255)<<7);
            }
            if(n>192 || b.remaining()<n)return null;
            byte[] bytes=new byte[n];
            b.get(bytes);
            values[i]=new String(bytes,StandardCharsets.UTF_8).replaceAll("[\\p{Cntrl}§]","").strip();
        }
        return b.hasRemaining()?null:new ActorInfo(hp,max,age,values);
    }

    private static MutableComponent text(String s,int color){return Component.literal(s).withColor(color);}
    private static String job(String id) {
        return switch(id) {
            case "builder" -> "建筑工";
            case "gatherer_bushes" -> "采集者";
            case "gatherer_herbs" -> "采药人";
            case "gatherer_honey" -> "采蜜人";
            case "farmer" -> "农夫";
            case "hunter" -> "猎人";
            case "woodcutter" -> "伐木工";
            case "miner","miner_deposit" -> "矿工";
            case "road_builder" -> "筑路工";
            case "cleaner","manure_cleaner" -> "清洁工";
            case "attacker" -> "战士";
            default -> id;
        };
    }

    private static void pair(List<Component> lines,String label,String value,String second,String other,int color) {
        if(value.isEmpty() && other.isEmpty())return;
        MutableComponent line=Component.empty();
        if(!value.isEmpty()) line.append(text(label+" ",LABEL)).append(text(value,color));
        if(!other.isEmpty()) {
            if(!value.isEmpty() && Minecraft.getInstance().font.width(line)+Minecraft.getInstance().font.width(second+other)>185) {
                lines.add(line);
                line=Component.empty();
            }
            if(!line.getSiblings().isEmpty())line.append("   ");
            line.append(text(second+" ",LABEL)).append(text(other,color));
        }
        lines.add(line);
    }

    List<Component> lines() {
        var lines=new ArrayList<Component>();
        var title=text(fields[0].isEmpty()?"WorldBox":fields[0],GOLD);
        if(!fields[1].isEmpty())title.append(text("  "+fields[1],MINT));
        if(!fields[2].isEmpty())title.append(text(" · "+job(fields[2]),LABEL));
        lines.add(title);
        lines.add(text("♥ ",0xff7079).append(text(hp+" / "+maxHp,hp*3L<=maxHp?0xff8181:TEXT))
            .append(text("   "+age+" 岁",TEXT)));
        pair(lines,"国家",fields[4],"城市",fields[5],TEXT);
        pair(lines,"氏族",fields[3],"","",TEXT);
        for(int i=0;i<6;i+=2)pair(lines,SLOTS[i],fields[6+i],SLOTS[i+1],fields[7+i],MINT);
        return lines;
    }

    static void hud(GuiGraphics context,Minecraft mc) {
        if(jade || mc.options.hideGui || mc.player==null || !mc.player.isShiftKeyDown() ||
           !(mc.hitResult instanceof EntityHitResult hit) || !(hit.getEntity() instanceof Interaction actor))return;
        ActorInfo info=BridgeView.info(actor);
        if(info==null)return;
        var lines=info.lines();
        int width=lines.stream().mapToInt(mc.font::width).max().orElse(0);
        int x=(context.guiWidth()-width)/2, y=12;
        context.fill(x-6,y-5,x+width+6,y+11*lines.size()+3,0xe0111b25);
        context.fill(x-6,y-5,x-4,y+11*lines.size()+3,0xff73dbc5);
        for(var line:lines) {
            context.drawString(mc.font,line,x,y,-1);
            y+=11;
        }
    }
}
