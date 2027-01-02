using System;
using System.Collections.Generic;
using System.Reflection;
using System.IO;

namespace WbMcBridge
{
    public static partial class McPlayerActor
    {
        private static BorderAtlas atlas = new BorderAtlas();
        internal static void ResetAtlas() { atlas = new BorderAtlas(); }

        // Cursors share immutable packets. Slow readers complete a revision before
        // moving on to the newest one, without a growing queue of stale updates.
        internal sealed class BorderCursor
        {
            List<byte[]> current;
            int offset;
            long refresh;
            internal byte[] Next(MapBox world,long now)
            {
                var packets=atlas.Tick(world,now);
                if(packets==null) return null;
                if(current==null || offset==current.Count)
                {
                    if(current==packets && now<refresh) return null;
                    current=packets; offset=0;
                }
                var result=current[offset++];
                if(offset==current.Count) refresh=now+60000;
                return result;
            }
        }

        // Sample on the Unity thread in small batches. The optional geometry implementation
        // also owns scratch arrays and cannot safely run on a connection thread.
        private sealed class BorderAtlas
        {
            private static Func<int,int,int[],int,int,int> smooth;
            private static readonly FieldInfo ZoneCalculator=typeof(MapBox).GetField("zone_calculator",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic);
            private static FieldInfo enabled, rendered, slots, active, calculator;
            private static bool checkedMods;
            private int w,h,zonesX,zonesY,scale,index,nextPacket,sequence;
            private int[] vote, pixels, published;
            private readonly List<Kingdom> kingdoms=new List<Kingdom>();
            private readonly List<int> colors=new List<int>();
            private readonly Dictionary<City,int> cities=new Dictionary<City,int>();
            private long nextScan,nextBatch;
            private List<byte[]> complete,building;
            private bool curved;
            private static void Bind()
            {
                if(checkedMods) return;
                checkedMods=true;
                foreach(var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var type=asm.GetType("DiplomacyOverhaul.Borders.BorderGeometry");
                    if(type==null) continue;
                    var method=type.GetMethod("Owner",new[]{typeof(int),typeof(int),typeof(int[]),typeof(int),typeof(int)});
                    if(method==null) continue;
                    smooth=(Func<int,int,int[],int,int,int>)Delegate.CreateDelegate(typeof(Func<int,int,int[],int,int,int>),method);
                    var map=asm.GetType("DiplomacyOverhaul.Borders.BorderMap");
                    const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Static;
                    enabled=map?.GetField("Enabled");
                    rendered=map?.GetField("_tile",flags);
                    slots=map?.GetField("_slots",flags);
                    active=map?.GetField("_owned",flags);
                    calculator=map?.GetField("_calc",flags);
                    return;
                }
            }
            private int Slot(City city)
            {
                if(city==null) return 0;
                if(cities.TryGetValue(city,out int slot)) return slot;
                var k=WbAccess.Owner(city);
                if(!Civil(k)) return 0;
                slot=kingdoms.Count;
                cities.Add(city,slot); kingdoms.Add(k);
                var c=k.getColor().getColorMain32();
                colors.Add(0x1000000|(c.r<<16)|(c.g<<8)|c.b);
                return slot;
            }
            private void Begin(MapBox world)
            {
                Bind();
                curved=smooth!=null && !Equals(enabled?.GetValue(null),false);
                cities.Clear(); kingdoms.Clear(); kingdoms.Add(null); colors.Clear(); colors.Add(0);
                zonesX=(w+7)/8;zonesY=(h+7)/8;
                if(vote==null || vote.Length!=zonesX*zonesY) vote=new int[zonesX*zonesY];
                for(int y=0;y<zonesY;y++) for(int x=0;x<zonesX;x++)
                {
                    var t=world.GetTile(8*x,8*y);
                    vote[y*zonesX+x]=Slot(t?.zone==null?null:t.zone_city);
                }
                index=0;
            }
            private int Lookup(int x,int y)
            {
                if(curved)
                {
                    try {
                        int slot=smooth(x,y,vote,zonesX,zonesY);
                        if(slot>=0 && slot<colors.Count) return slot;
                    }
                    catch(Exception ex) { Main.Log("[atlas] "+ex.Message); curved=false; smooth=null; }
                }
                return vote[(y/8)*zonesX+x/8];
            }
            internal Kingdom At(int x,int y,WorldTile t)
            {
                if(vote==null || w!=MapBox.width || h!=MapBox.height) return t.zone==null?null:WbAccess.Owner(t.zone_city);
                return t.is_liquid?null:kingdoms[Lookup(x,y)];
            }
            internal List<byte[]> Tick(MapBox world,long now)
            {
                if(world==null) return null;
                if(now>=nextBatch) { nextBatch=now+30; Advance(world,now); }
                return complete;
            }
            private void Advance(MapBox world,long now)
            {
                int size=MapBox.width*MapBox.height;
                if(size<=0 || size>4194304 || MapBox.width>4096 || MapBox.height>4096) return;
                if(w!=MapBox.width || h!=MapBox.height || scale!=McServer.BlocksPerTile)
                {
                    w=MapBox.width; h=MapBox.height; scale=McServer.BlocksPerTile;
                    complete=building=null;pixels=new int[size];published=null;nextScan=0;index=size;
                }
                if(published!=null && nextPacket<size)
                {
                    Encode(); return;
                }
                if(index==size)
                {
                    if(now<nextScan) return;
                    Begin(world);
                }
                int end=Math.Min(size,index+8192);
                // When Diplomacy is actively painting, use its final ownership including
                // coast and enclave corrections. Otherwise use the same spline on city zones.
                var tiles=curved && Equals(active?.GetValue(null),true) && calculator!=null && ZoneCalculator!=null && ReferenceEquals(calculator.GetValue(null),ZoneCalculator.GetValue(world))
                    ? rendered?.GetValue(null) as ushort[] : null;
                var list=tiles!=null?slots?.GetValue(null) as List<City>:null;
                for(;index<end;index++)
                {
                    int x=index%w,y=h-1-index/w;
                    var t=world.GetTile(x,y);
                    if(t==null || t.is_liquid) { pixels[index]=0; continue; }
                    if(list!=null && tiles.Length==size && t.data.tile_id>=0 && t.data.tile_id<size)
                    {
                        int city=tiles[t.data.tile_id];
                        pixels[index]=city<list.Count?colors[Slot(list[city])]:0;
                    }
                    else pixels[index]=colors[Lookup(x,y)];
                }
                if(index<size) return;
                nextScan=now+3000;
                if(published!=null && System.Linq.Enumerable.SequenceEqual(published,pixels)) return;
                var old=published;published=pixels; pixels=old??new int[size];nextPacket=0;sequence++;
                Encode();
            }
            private void Encode()
            {
                if(nextPacket==0) building=new List<byte[]>();
                // Little endian, at most 674 runs per fragment, no partial texture on screen.
                using(var stream=new MemoryStream())
                using(var b=new BinaryWriter(stream)) {
                    b.Write((byte)10);b.Write(sequence);b.Write((ushort)w);b.Write((ushort)h);
                    b.Write((byte)scale);b.Write(nextPacket);
                    for(int i=0;i<674 && nextPacket<published.Length;i++)
                    {
                        int start=nextPacket,color=published[nextPacket++];
                        while(nextPacket<published.Length && nextPacket-start<65535 && published[nextPacket]==color) nextPacket++;
                        b.Write((ushort)(nextPacket-start)); b.Write(color);
                    }
                    building.Add(stream.ToArray());
                    if(nextPacket==published.Length) { complete=building; building=null; }
                }
            }
        }
    }
}
