package local.wbmc;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;
import net.minecraft.client.KeyMapping;
import net.minecraft.client.Minecraft;
import net.minecraft.client.gui.GuiGraphics;
import net.minecraft.client.gui.screens.Screen;
import net.minecraft.network.chat.Component;
import net.minecraft.resources.ResourceLocation;
import net.minecraft.world.level.Level;
import org.lwjgl.glfw.GLFW;
import net.neoforged.neoforge.client.event.*;

/** Client-only realm atlas. No commands or selectors are sent back to the server. */
final class KingdomAtlas {
    private static final int SIZE=37, GOLD=0xffffd986, IVORY=0xfffff4cf, MINT=0xff79ebcf, RED=0xffff8b78;
    private static final ResourceLocation BOOK=texture("atlas"), MINI=texture("minimap"), SHIELD=texture("shield");
    private static ResourceLocation texture(String file) {
        return ResourceLocation.fromNamespaceAndPath("wbmc_view","textures/gui/"+file+".png");
    }
    private record Realm(long id,int rgb,int rep,int state,int population,int cities,String name,String king,String capital) {
        int relation() { return state&3; }
        int accent() { return switch(relation()){ case 1 -> MINT; case 2,3 -> RED; default -> GOLD; }; }
        String standing() {
            return switch(relation()){ case 1 -> "友好"; case 2 -> "敌对"; case 3 -> "交战"; default -> "中立"; };
        }
        String terms() {
            return switch(relation()){
                case 1 -> "每件少付 1 绿宝石";
                case 2 -> "赔款 8 绿宝石  +25";
                case 3 -> "交战期间停止贸易";
                default -> "贸易声望  每单 +2";
            };
        }
    }
    private record Strip(int x,int y,int length,int cell,boolean vertical,boolean border) {}
    private record Chart(byte[] cells,Realm[] realms,List<Strip> strips,long received) {
        int cell(int x,int y) { return cells[y*SIZE+x]&255; }
        Realm realm(int id) { return id>0 && id<=realms.length ? realms[id-1] : null; }
        int home() { return cell(SIZE/2,SIZE/2); }
        static String label(ByteBuffer b) {
            int n=b.get()&255;
            if(n>54 || n>b.remaining())throw new IllegalArgumentException();
            byte[] value=new byte[n];
            b.get(value);
            return new String(value,StandardCharsets.UTF_8).replace("§","");
        }
        static Chart read(ByteBuffer b) {
            b.order(ByteOrder.LITTLE_ENDIAN);
            int count=b.get()&255;
            if(count>12 || b.remaining()<SIZE*SIZE)return null;
            var cells=new byte[SIZE*SIZE];
            b.get(cells);
            for(byte v:cells)if((v&255)>count && (v&255)<253)return null;
            var realms=new Realm[count];
            for(int i=0;i<count;i++) {
                var r=new Realm(b.getLong(),b.getInt()&0xffffff,b.get(),b.get()&255,
                        b.getInt(),b.getInt(),label(b),label(b),label(b));
                if(r.state>7 || r.rep < -100 || r.rep>100)return null;
                realms[i]=r;
            }
            if(b.hasRemaining())return null;
            // Merge each flat row into runs once per update. Draw borders after all land.
            List<Strip> fills=new ArrayList<>(), edges=new ArrayList<>();
            for(int y=0;y<SIZE;y++) {
                for(int x=0;x<SIZE;) {
                    int i=y*SIZE+x, cell=cells[i]&255, end=x+1;
                    while(end<SIZE && cells[y*SIZE+end]==cells[i])end++;
                    fills.add(new Strip(x,y,end-x,cell,false,false));
                    if(x>0)edges.add(new Strip(x,y,1,cell,true,true));
                    x=end;
                }
                if(y>0)for(int x=0;x<SIZE;) {
                    int start=x;
                    while(x<SIZE && cells[y*SIZE+x]!=cells[(y-1)*SIZE+x])x++;
                    if(x>start)edges.add(new Strip(start,y,x-start,0,false,true));
                    else x++;
                }
            }
            fills.addAll(edges);
            return new Chart(cells,realms,fills,System.nanoTime());
        }
    }

    private record Board(boolean eligible,int cargo,int stock,int goal,int x,int z,String city,String prey,String sponsor,long received) {
        static Board read(ByteBuffer b) {
            b.order(ByteOrder.LITTLE_ENDIAN);
            int state=b.get()&255, kind=b.get()&255, stock=b.getShort()&65535, goal=b.getShort()&65535;
            int x=b.get(), z=b.get();
            String city=Chart.label(b), prey=Chart.label(b), sponsor=Chart.label(b);
            if(state>1 || kind>3 || (kind!=0 && stock>=goal) || (state==0 && kind!=0) || Math.abs(x)>18 || Math.abs(z)>18 ||
                    b.hasRemaining()) return null;
            return new Board(state==1,kind,stock,goal,x,z,city,prey,sponsor,System.nanoTime());
        }
        String cargoName() {
            return switch(cargo) {
                case 1 -> "面包 ×16";
                case 2 -> "橡木原木 ×12";
                case 3 -> "圆石 ×32";
                default -> eligible ? "暂无缺货" : city.isEmpty() ? "请进入城镇" : "暂不接受补给";
            };
        }
        String heading() {
            if(x==0 && z==0)return "就在脚下";
            return (x==0?"":(x>0?"东":"西")+Math.abs(x))+
                   (z==0?"":(z>0?"南":"北")+Math.abs(z))+" 格";
        }
    }
    private Board board;
    void receiveBoard(ByteBuffer b) {
        try { board=Board.read(b); }
        catch(java.nio.BufferUnderflowException | IllegalArgumentException ignored) { board=null; }
    }

    private Chart chart;
    private boolean mini=true;
    private final KeyMapping key=new KeyMapping("WorldBox 王国图鉴",GLFW.GLFW_KEY_K,"key.categories.misc");

    void keys(RegisterKeyMappingsEvent event) { event.register(key); }
    void tick(ClientTickEvent.Post event) {
            var mc=client();
            if(mc.level==null || mc.level.dimension()!=Level.OVERWORLD ||
               mc.player==null || !mc.player.isAlive() ||
               (chart!=null && System.nanoTime()-chart.received>3000000000L)) chart=null;
            if(chart==null || (board!=null && System.nanoTime()-board.received>3000000000L)) board=null;
            if(chart==null && mc.screen instanceof AtlasScreen) mc.setScreen(null);
            while(key.consumeClick()) if(chart!=null && mc.screen==null) mc.setScreen(new AtlasScreen());
    }
    void clear() { chart=null; board=null; }
    void receive(ByteBuffer b) {
        try { chart=Chart.read(b); }
        catch(java.nio.BufferUnderflowException | IllegalArgumentException ignored) { chart=null; }
    }
    private static Minecraft client(){ return Minecraft.getInstance(); }
    private static void sprite(GuiGraphics g,ResourceLocation tex,int x,int y,int w,int h) {
        g.blit(tex,x,y,0f,0f,w,h,w,h);
    }
    private static void rect(GuiGraphics g,int x,int y,int w,int h,int c) {
        if(w>0 && h>0)g.fill(x,y,x+w,y+h,c);
    }
    private static void center(GuiGraphics g,String s,int x,int y,int maxWidth,int color) {
        var font=client().font;
        while(!s.isEmpty() && font.width(s)>maxWidth)
            s=s.substring(0,s.offsetByCodePoints(s.length(),-1));
        g.drawString(font,s,x-font.width(s)/2,y,color,true);
    }
    private static String name(int cell,Realm r) {
        if(r!=null)return r.name;
        return switch(cell){case 255 -> "水域"; case 254 -> "世界边缘"; case 253 -> "其他王国"; default -> "无主之地";};
    }
    private static String number(int n) { return n>0 ? "+"+n : ""+n; }
    private static int blend(int a,int b,int percent) {
        int p=100-percent;
        return 0xff000000 | (((a>>16&255)*p+(b>>16&255)*percent)/100)<<16 |
                (((a>>8&255)*p+(b>>8&255)*percent)/100)<<8 | ((a&255)*p+(b&255)*percent)/100;
    }
    @SuppressWarnings("deprecation")
    private void map(GuiGraphics g,int x,int y,int step,int selection) {
        // DrawContext otherwise flushes the vertex buffer after every individual fill.
        g.drawManaged(() -> drawCells(g,x,y,step,selection));
    }
    private void drawCells(GuiGraphics g,int x,int y,int step,int selection) {
        for(var s:chart.strips) {
            int px=x+s.x*step,py=y+s.y*step;
            if(s.border) {
                rect(g,px,py,s.vertical?1:s.length*step,s.vertical?step:1,0xb8ffe2a1);
                continue;
            }
            var r=chart.realm(s.cell);
            int c=switch(s.cell) {
                case 0 -> 0xff425149;
                case 255 -> 0xff20415e;
                case 254 -> 0xff131827;
                case 253 -> 0xff796f6c;
                default -> blend(r.rgb,0x18304b,23);
            };
            if(selection==s.cell && r!=null)c=blend(c,0xffdd98,22);
            rect(g,px,py,s.length*step,step,c);
        }
        if(step==4) {
            for(int i=0;i<SIZE;i+=4) {
                rect(g,x+i*step,y,1,SIZE*step,0x14131c2c);
                rect(g,x,y+i*step,SIZE*step,1,0x14131c2c);
            }
            // Compass rose and a dark north label.
            rect(g,x+4,y+4,15,24,0xad0c1424);
            center(g,"N",x+11,y+6,12,GOLD);
            for(int i=-5;i<=5;i++) {
                int w=(5-Math.abs(i))/2;
                rect(g,x+11-w,y+20+i,1+w*2,1,i<=0?IVORY:0xffc58242);
            }
        }
        int cx=x+SIZE*step/2,cy=y+SIZE*step/2;
        if(board!=null && !board.prey.isEmpty()) {
            int tx=cx+board.x*step, ty=cy+board.z*step;
            int radius=Math.abs(tx-cx)<=6 && Math.abs(ty-cy)<=6 ? 7 : 3;
            for(int i=-radius;i<=radius;i++) {
                int half=radius-Math.abs(i);
                rect(g,tx-half-1,ty+i,half*2+3,1,0xff431326);
                if(half>0) rect(g,tx-half,ty+i,half*2+1,1,0xffff534a);
                if(half>1) rect(g,tx-half+1,ty+i,half*2-1,1,0xff461829);
            }
            rect(g,tx-1,ty-1,3,3,IVORY);
        }
        double angle=Math.toRadians(client().player.getYRot());
        int dx=(int)Math.round(-5*Math.sin(angle)),dy=(int)Math.round(5*Math.cos(angle));
        int pulse=(int)(2+2*Math.sin(System.nanoTime()/260000000.0));
        rect(g,cx-4-pulse,cy-4-pulse,9+2*pulse,9+2*pulse,0x49ffeb9a);
        rect(g,cx-3,cy-3,7,7,0xff152132);
        rect(g,cx-2,cy-2,5,5,IVORY);
        rect(g,cx+dx-2,cy+dy-2,5,5,0xff562d15);
        rect(g,cx+dx-1,cy+dy-1,3,3,0xffffc643);
    }

    void hud(GuiGraphics g) {
        var mc=client();
        if(!mini || chart==null || mc.screen!=null || mc.options.hideGui ||
           g.guiWidth()<265 || g.guiHeight()<195)return;
        int cell=chart.home();
        var r=chart.realm(cell);
        sprite(g,MINI,5,5,94,119);
        center(g,name(cell,r),52,14,72,IVORY);
        map(g,15,28,2,-1);
        String state=r==null ? "王国图鉴" : r.standing()+" "+number(r.rep);
        center(g,state+"  ["+key.getTranslatedKeyMessage().getString()+"]",52,107,80,r==null?GOLD:r.accent());
    }

    private final class AtlasScreen extends Screen {
        private long pinned;
        private boolean town;
        AtlasScreen(){ super(Component.literal("王国图鉴")); }
        @Override public boolean isPauseScreen(){ return false; }
        private float scale(){ return Math.min(2f,Math.min((width-4)/312f,(height-4)/216f)); }
        private int localX(double x){ return (int)Math.floor((x-width/2f)/scale()+156); }
        private int localY(double y){ return (int)Math.floor((y-height/2f)/scale()+108); }
        private boolean inMap(int x,int y){ return x>=14 && x<162 && y>=40 && y<188; }
        private boolean tab(int x,int y){ return x>=208 && x<294 && y>=10 && y<29; }
        private void button(GuiGraphics g,int x,int y,int width,String title,boolean hover) {
            rect(g,x,y,width,15,hover?0xff825331:0xff29374a);
            rect(g,x,y,width,1,hover?IVORY:0xff947143);
            rect(g,x,y+14,width,1,0xff0f1723);
            center(g,title,x+width/2,y+3,width-4,hover?IVORY:GOLD);
        }
        private void orders(GuiGraphics g) {
            rect(g,175,40,123,148,0xff101827);
            center(g,board.city.isEmpty()?"野外":board.city,236,45,112,GOLD);
            rect(g,181,58,111,1,0xff88613d);
            rect(g,180,63,113,53,0xff1a2e33);
            rect(g,180,63,2,53,MINT);
            String reserve=switch(board.cargo) {case 1 -> "粮食"; case 2 -> "木材"; default -> "石料";};
            center(g,board.cargo==0?"城 镇 补 给":reserve+"  "+board.stock+" / "+board.goal,237,65,106,MINT);
            if(board.cargo!=0) {
                rect(g,188,76,96,2,0xff060f19);
                rect(g,188,76,96*board.stock/board.goal,2,MINT);
            }
            center(g,board.cargoName(),237,80,106,IVORY);
            if(board.cargo>0) {
                center(g,"右键本城成年居民",237,92,109,IVORY);
                center(g,"绿宝石 ×2   声望 +5",237,104,109,GOLD);
            } else if(board.eligible) center(g,"粮食 · 木材 · 石料",237,97,109,GOLD);
            rect(g,180,121,113,63,0xff32212c);
            rect(g,180,121,2,63,RED);
            center(g,"区 域 悬 赏",237,125,106,RED);
            if(board.prey.isEmpty()) {
                center(g,"附近暂无悬赏",237,146,106,IVORY);
            } else {
                center(g,board.prey,237,137,105,IVORY);
                center(g,board.sponsor,237,149,105,GOLD);
                center(g,board.heading(),237,160,105,IVORY);
                center(g,"绿宝石 ×3   声望 +4",237,172,109,GOLD);
            }
        }
        private boolean toggle(int x,int y){ return x>=207 && x<298 && y>=193 && y<=208; }
        @Override public boolean keyPressed(int code,int scan,int mods) {
            if(key.matches(code,scan)){ onClose(); return true; }
            return super.keyPressed(code,scan,mods);
        }
        @Override public boolean mouseClicked(double mx,double my,int button) {
            int x=localX(mx),y=localY(my);
            if(button==0 && board!=null && tab(x,y)) { town=!town; return true; }
            if(button==0 && toggle(x,y)){ mini=!mini; return true; }
            if(button==0 && chart!=null && inMap(x,y)) {
                town=false;
                var r=chart.realm(chart.cell((x-14)/4,(y-40)/4));
                pinned=r==null || pinned==r.id ? 0 : r.id;
                return true;
            }
            if(button==1){ pinned=0; return true; }
            return super.mouseClicked(mx,my,button);
        }
        @Override public void render(GuiGraphics g,int mx,int my,float delta) {
            if(chart==null || client().player==null)return;
            int x=localX(mx),y=localY(my);
            if(board==null) town=false;
            int selected=chart.home();
            boolean fixed=false;
            if(pinned!=0)for(int i=0;i<chart.realms.length;i++)
                if(chart.realms[i].id==pinned){ selected=i+1; fixed=true; break; }
            if(!fixed && inMap(x,y))selected=chart.cell((x-14)/4,(y-40)/4);
            var r=chart.realm(selected);
            int accent=r==null?GOLD:r.accent();
            rect(g,0,0,width,height,0xab080d17);
            var pose=g.pose();
            pose.pushPose();
            try {
                float scale=scale();
                pose.translate(width/2f-156*scale,height/2f-108*scale,0);
                pose.scale(scale,scale,1);
                sprite(g,BOOK,0,0,312,216);
                center(g,"王  国  图  鉴",156,15,100,GOLD);
                if(board!=null) button(g,207,12,88,town?"返回王国":"城镇告示",tab(x,y));
                map(g,14,40,4,town?chart.home():selected);
                if(town) {
                    orders(g);
                    center(g,board.prey.isEmpty()?"点击领地查看王国":"红菱标记 · 亲手击杀领奖",88,197,152,IVORY);
                    button(g,207,194,91,mini?"隐藏小地图":"显示小地图",toggle(x,y));
                    return;
                }
                shield(g,r);
                center(g,name(selected,r),237,78,117,IVORY);
                String status=r==null ? (selected==253?"详情未加载":"未归属王国") : r.standing()+((r.state&4)!=0 ? "  /  战时":"  /  和平");
                center(g,status,237,91,116,accent);
                row(g,111,"君主",r==null?"":r.king);
                row(g,124,"首都",r==null?"":r.capital);
                row(g,137,"人口",r==null?"":r.population+" · "+r.cities+" 城");
                center(g,r==null?"暂无外交关系":"王国声望  "+number(r.rep),237,155,114,accent);
                if(r!=null) {
                    int width=(r.rep+100)*109/200;
                    rect(g,183,170,width,3,accent);
                    rect(g,183,170,width,1,0x8effffde);
                    rect(g,237,169,1,5,IVORY);
                }
                center(g,r==null?"选择有颜色的领地":r.terms(),237,178,116,IVORY);
                center(g,fixed?"已锁定领地  ·  右键取消":"移入查看  ·  点击锁定领地",88,197,152,IVORY);
                button(g,207,194,91,mini?"隐藏小地图":"显示小地图",toggle(x,y));
            } finally { pose.popPose(); }
        }
        private void row(GuiGraphics g,int y,String label,String value) {
            center(g,label,201,y,20,GOLD);
            center(g,value.isBlank()?"—":value,254,y,81,IVORY);
        }
        private void shield(GuiGraphics g,Realm r) {
            sprite(g,SHIELD,226,49,22,24);
            int color=r==null?0x485869:r.rgb;
            for(int i=0;i<15;i++) {
                int w=7-Math.max(0,i-8);
                rect(g,237-w,54+i,w,1,blend(color,0xfff9cf,16));
                rect(g,237,54+i,w,1,blend(color,0x192639,32));
            }
            if(r==null)return;
            // Stable heraldic charges. Identical kingdom colors still have distinct boundaries.
            int style=(int)(r.id&3);
            for(int i=-4;i<=4;i++) {
                int width=switch(style){ case 0 -> i==0?4:1; case 1 -> 4-Math.abs(i); default -> 0; };
                int offset=style==2?Math.abs(i)-2:style==3?i:0;
                rect(g,237+offset-width,60+i,width*2+1,1,IVORY);
            }
        }
    }
}
