using System;
using System.Collections.Generic;

internal static partial class CivDesign
{
    // Local +Z is the entrance. Explicit air keeps doorways and rooms clear on slopes.
    sealed partial class Blueprint
    {
        readonly Style s;
        readonly Dictionary<int,int> voxels=new Dictionary<int,int>();
        readonly int light=B("shroomlight"), stone=B("stone_bricks"), glass=B("glass_pane"), stained=B("yellow_stained_glass_pane"), deck=B("spruce_planks");
        readonly int[] sides={-1,1};
        int w,d,h;

        void Put(int x,int y,int z,int block)
        {
            w=Math.Max(w,Math.Abs(x)); d=Math.Max(d,Math.Abs(z)); h=Math.Max(h,y);
            voxels[(y<<10)+((z+16)<<5)+x+16]=block;
        }
        void Box(int x0,int y0,int z0,int x1,int y1,int z1,int b)
        {
            for(int y=y0;y<=y1;y++)
            for(int z=z0;z<=z1;z++)
            for(int x=x0;x<=x1;x++) Put(x,y,z,b);
        }
        void Post(int x,int z,int y0,int y1,int b) => Box(x,y0,z,x,y1,z,b);
        void Floor(int r,int t,int y,int b) => Box(-r,y,-t,r,y,t,b);
        void Corners(int r,int t,int a,int b,int material)
        {
            foreach(int x in sides) foreach(int z in sides) Post(x*r,z*t,a,b,material);
        }
        void Crest(int y)
        {
            Put(0,y,0,s.Beam);
            if(s.Crest=="ears" || s.Crest=="fin" || s.Crest=="wing" || s.Crest=="fang" || s.Crest=="hat")
                Box(-2,y,0,2,y,0,s.Beam);
            switch(s.Crest)
            {
                case "flag": Post(0,0,y,y+3,s.Beam); Box(1,y+2,0,2,y+3,0,s.Jewel); break;
                case "fang": foreach(int i in sides){Put(i,y,0,s.Beam);Post(2*i,0,y,y+1,s.Jewel);} break;
                case "forge": Box(-1,y,0,1,y,0,s.Jewel); Put(0,y+1,0,light); break;
                case "leaf": Post(0,0,y,y+2,s.Beam); Put(-1,y,0,s.Jewel); Put(1,y+1,0,s.Jewel); Put(0,y+3,0,s.Jewel); break;
                case "horn": Post(0,0,y+1,y+2,s.Jewel); Put(0,y+2,1,s.Jewel);break;
                case "orbit": foreach(int i in sides) Post(i,0,y,y+2,s.Jewel); Put(0,y+2,0,s.Jewel);Put(0,y+1,0,light);break;
                case "ears": foreach(int i in sides){Post(2*i,0,y-1,y+(s.Id=="civ_rabbit"?3:1),s.Tile);Put(i,y,0,s.Jewel);} break;
                case "hat": Box(-2,y,0,2,y,0,s.Beam); Floor(1,1,y+1,s.Jewel);break;
                case "wing": foreach(int i in sides){Put(i,y,0,s.Jewel);Box(2*i,y,-1,2*i,y+1,0,s.Jewel);}break;
                case "fin": Box(0,y,-2,0,y,2,s.Beam); for(int i=-2;i<=2;i++) Post(0,i,y,y+2-Math.Abs(i),s.Jewel); break;
            }
        }
        int Cover(int r,int t,int y)
        {
            Roof shape=s.Shape;
            if(shape==Roof.Keep)
            {
                Floor(r+1,t+1,y,s.Tile);
                Battlements(r+1,t+1,y+1);
                Floor(1,1,y+1,s.Tile);
                return y+2;
            }
            if(shape==Roof.Gable || shape==Roof.Tusks || shape==Roof.Lodge)
            {
                int top=y;
                for(int x=-r-1;x<=r+1;x++)
                {
                    int up=r+1-Math.Abs(x);
                    int at=y+(shape==Roof.Lodge?up/2:up);
                    top=Math.Max(at,top);
                    Facing inward=x<0?Facing.East:Facing.West;
                    bool slope=x!=0 && (shape!=Roof.Lodge || (up&1)==0);
                    int tile=slope?Stair(roofStair,inward):s.Tile;
                    foreach(int i in sides)
                    {
                        Post(x,i*t,y,at-1,x==0?s.Beam:s.Wall);
                        Put(x,at,i*(t+1),slope?Stair(woodStair,inward):s.Beam);
                        if(shape==Roof.Tusks && Math.Abs(x)==r+1) Post(x,i*(t+1),at+1,at+2,s.Jewel);
                    }
                    // Connect each pitched course to the next along the entire ridge.
                    if(up>0 && (shape!=Roof.Lodge || (up&1)==0))
                        Box(x,at-1,-t+1,x,at-1,t-1,s.Tile);
                    Box(x,at,-t,x,at,t,tile);
                    if(x==0) Box(0,at+1,-t-1,0,at+1,t+1,cap);
                }
                return top+1;
            }
            int n=Math.Max(r,t)+1, topY=y;
            for(int i=0;i<=n;i++)
            {
                int a=Math.Max(0,r+1-i),b=Math.Max(0,t+1-i);
                int at=y+i;
                if(shape==Roof.Dome) at=y+(int)Math.Round(Math.Sqrt(n*n-(n-i)*(n-i))*0.72);
                if(shape==Roof.Shell) at=y+(i+1)/2;
                if(shape==Roof.Spire) at+=Math.Max(0,i-2);
                for(int k=topY+1;k<at;k++) Floor(a+1,b+1,k,s.Tile);
                for(int z=-b;z<=b;z++) for(int x=-a;x<=a;x++)
                {
                    bool corner=Math.Abs(x)==a && Math.Abs(z)==b;
                    if(corner && a>1 && b>1 && shape!=Roof.Pagoda) continue;
                    int m=shape==Roof.Hive && (i%2==1)?s.Beam:s.Tile;
                    if(shape==Roof.Shell && (x==0 || z%3==0)) m=s.Beam;
                    // Rise towards the centre. Outer corners expose only the
                    // uphill quarter, with a full block under a pagoda finial.
                    if(a>0 && b>0 && m==s.Tile && (Math.Abs(x)==a || Math.Abs(z)==b))
                    {
                        if(corner && shape==Roof.Pagoda && i%2==0) m=s.Tile;
                        else if(shape==Roof.Shell || shape==Roof.Dome) m=cap;
                        else if(Math.Abs(z)==b)
                        {
                            m=Stair(roofStair,z>0?Facing.North:Facing.South);
                            if(corner)m+=x*z>0?6:8;
                        }
                        else m=Stair(roofStair,x>0?Facing.West:Facing.East);
                    }
                    Put(x,at,z,m);
                    if(shape==Roof.Pagoda && corner && i%2==0) Put(x,at+1,z,s.Jewel);
                }
                topY=at;
            }
            return topY+1;
        }
        // DoorBlock defaults face north (entrance on +Z), left hinge, closed, lower.
        // In 1.21.1 the half property precedes hinge/open/powered (2*2*2 states).
        void Door(int y,int z)
        {
            int lower=B(s.Shape==Roof.Keep?"waxed_copper_door":wood+"_door");
            Put(0,y,z,lower);
            Put(0,y+1,z,lower-8);
        }
        void Room(int r,int t,int y,int high,int wall)
        {
            Floor(r,t,y,deck);
            Box(-r,y+1,-t,r,y+high,t,wall);
            Box(1-r,y+1,1-t,r-1,y+high-1,t-1,0);
            Corners(r,t,y,y+high,s.Beam);
            foreach(int sign in sides)
            {
                for(int x=2-r;x<=r-2;x+=2)
                    Post(x,t*sign,y+2,y+high-2,glass);
                for(int z=2-t;z<=t-2;z+=2)
                    Post(r*sign,z,y+2,y+high-2,glass);
                Box(-r,y+high,t*sign,r,y+high,t*sign,s.Beam);
                Box(r*sign,y+high,-t,r*sign,y+high,t,s.Beam);
            }
            Put(0,y+high,0,light);
            if(y==0) Door(1,t);
        }
        // The first house is also the final tier for many small civilizations.
        // Give it the same architectural language as its public buildings.
        void Facade(int r,int t,int y,int high)
        {
            foreach(int i in sides)
            {
                int x=i*r;
                switch(s.Shape)
                {
                    case Roof.Spire:
                        Post(x+i,t,y,y+high,s.Beam);
                        Post(x+i,t,y+high+1,y+high+2,s.Jewel);
                        Put(x,y+high,t+1,light);
                        break;
                    case Roof.Keep:
                        Box(x-1,y,t,x+1,y+1,t+1,stone);
                        Post(x,t+1,y+2,y+high,s.Beam);
                        Put(x,y+3,t+1,s.Jewel);
                        break;
                    case Roof.Tusks:
                        Post(x,t+1,y,y+2,s.Beam);
                        Post(x+i,t+1,y+2,y+4,s.Jewel);
                        Put(x+i,y+4,t,s.Jewel);
                        break;
                    case Roof.Lodge:
                        Post(x+i,0,y,y+high,s.Beam);
                        Box(x,y+1,1-t,x,y+1,t-1,deck);
                        Put(x+i,y+high,0,light);
                        break;
                    case Roof.Pagoda:
                        Box(x,y+high,-t-1,x,y+high,t+1,s.Beam);
                        Put(x,y+high-1,t+1,B("lantern")-2);
                        Box(x,y+2,-1,x,y+2,1,glass);
                        break;
                    case Roof.Hive:
                    case Roof.Dome:
                    case Roof.Shell:
                        // Cut back the four corners and outline a rounded window.
                        foreach(int j in sides) {
                            Post(x,j*t,y+1,y+high-1,0);
                            Post(x-i,j*t,y+1,y+high-1,s.Beam);
                            Post(x,j*(t-1),y+1,y+high-1,s.Beam);
                        }
                        Box(x,y+2,-1,x,y+2,1,glass);
                        Put(x,y+3,0,s.Shape==Roof.Shell?s.Beam:glass);
                        Put(x,y+1,0,s.Jewel);
                        if(s.Shape==Roof.Shell) Post(x+i,0,y,y+high,s.Beam);
                        if(s.Shape==Roof.Hive) Put(x,y+high,t,s.Jewel);
                        break;
                    default:
                        if(r>=3) Post(i*(r-1),t,y+1,y+high-1,s.Beam);
                        Put(x,y+high,t+1,s.Beam);
                        break;
                }
            }
        }
        void Residence(int l,bool hall)
        {
            int r=hall?4+l:2+(l+1)/2, t=hall?4:2+l/2;
            int floors=hall?l+1:1+(l>=3?1:0)+(l>=5?1:0);
            int high=hall?5:4;
            for(int f=0;f<floors;f++)
            {
                int y=f*high;
                Room(r,t,y,high,f==0 && (hall||l>=3)?stone:s.Wall);
                Facade(r,t,y,high);
                if(f>0)
                {
                    // The ladder faces north against the front wall.
                    int stair=hall?-2:1-r;
                    Post(stair,t,y-high+1,y,s.Beam);
                    Post(stair,t-1,y-high+1,y,B("ladder"));
                    Box(-r-1,y,-t-1,r+1,y,-t-1,s.Beam);
                    foreach(int side in sides) Box(side*(r+1),y,-t,side*(r+1),y,t,s.Beam);
                }
                if(hall)
                {
                    Box(-1,y+1,-2,1,y+1,1,deck);
                    Box(-1,y+1,1-t,1,y+2,1-t,s.Jewel);
                    foreach(int sign in sides)
                    {
                        Box(2*sign,y+1,-1,2*sign,y+1,1,Stair(woodStair,sign>0?Facing.East:Facing.West));
                        Post((r-1)*sign,1-t,y+1,y+high-1,B("bookshelf"));
                        Post((r-1)*sign,t,y+1,y+high-1,s.Jewel);
                    }
                }
                else
                {
                    Put(1-r,y+1,1-t,B("crafting_table"));
                    Put(r-1,y+1,1-t,l==0?B("hay_block"):B("furnace"));
                    if(l>=2) Box(r-1,y+1,0,r-1,y+1,1,s.Jewel);
                    if(l>=4) Box(1-r,y+1,2-t,1-r,y+2,0,B("bookshelf"));
                }
            }
            if(l>=2 || hall)
            {
                int porch=hall?3:2;
                Box(-porch,0,t+1,porch,0,t+2,stone);
                Box(1-porch,1,t+1,porch-1,high-1,t+2,0);
                Box(-1,high-1,t+1,1,high-1,t+1,Stair(woodStair,Facing.North,true));
                Put(0,high-1,t+1,s.Jewel);
                Box(-porch,high,t+1,porch,high,t+2,deck);
                foreach(int i in sides)
                {
                    Post(porch*i,t+2,1,high,s.Beam);
                    Put(porch*i,high+1,t+2,B("lantern"));
                    if(floors>1) {
                        Put(porch*i,high+1,t+2,s.Beam);
                        Put(porch*i,high+1,t+1,rail);
                    }
                }
                if(floors>1)
                {
                    Door(high+1,t);
                    Box(1-porch,high+1,t+2,porch-1,high+1,t+2,rail);
                }
            }
            if(!hall && l>=4)
            {
                // At the last two tiers the porch grows into a covered gallery.
                Box(-r,high,t+1,r,high,t+2,deck);
                Box(-r,high+1,t+2,r,high+1,t+2,rail);
                foreach(int side in sides)
                {
                    Post(side*r,t+2,0,high*2,s.Beam);
                    Post(side*2,t+2,high+1,high*2,s.Beam);
                    Put(side*2,high+1,t+1,0);
                    Put(side*r,high+1,t+1,rail);
                    Put(side*2,high*2-1,t+1,light);
                    if(l==5)
                    {
                        // Projecting upper bays frame the third storey.
                        int x=side*3;
                        Box(x-1,high*2,t+1,x+1,high*3,t+1,s.Beam);
                        Post(x,t+1,high*2+1,high*3-1,glass);
                        Box(x-1,high*3,t+2,x+1,high*3,t+2,Stair(roofStair,Facing.North));
                        Put(x,high*3+1,t+1,s.Jewel);
                    }
                }
                Box(-r,high*2,t+1,r,high*2,t+1,s.Tile);
                Box(-r,high*2,t+2,r,high*2,t+2,Stair(roofStair,Facing.North));
            }
            int top=Cover(r,t,high*floors+1);
            Crest(top);
            if(hall && l>0)
                foreach(int i in sides)
                {
                    int x=i*(r-1);
                    Box(x-1,0,t-1,x+1,top-1,t+1,stone);
                    Post(x,t+1,2,top-2,s.Jewel);
                    Box(x-1,top,t-1,x+1,top,t+1,s.Tile);
                    Post(x,t,top+1,top+2,light);
                }
            else if(!hall && l>=4) Post(2-r,1-t,high*floors,top+1,B("bricks"));
        }
        void Landmark(Plan p,int l)
        {
            if(p==Plan.Tent)
            {
                Floor(3,3,0,deck);
                for(int i=0;i<=3;i++)
                {
                    foreach(int sign in sides) Box(sign*(3-i),i+1,-3,sign*(3-i),i+1,3,
                        i==3?s.Tile:Stair(roofStair,sign<0?Facing.East:Facing.West));
                    Box(i-3,i+1,-3,3-i,i+1,-3,s.Wall);
                }
                Post(0,-2,1,4,s.Beam);
                foreach(int sign in sides) Post(2*sign,3,1,2,s.Beam);
                Box(-1,3,3,1,3,3,s.Beam); Put(0,4,3,s.Jewel); Put(-1,1,-1,s.Jewel); Put(1,1,-2,B("crafting_table"));
                return;
            }
            if(p==Plan.Mill || p==Plan.Watch)
            {
                int r=p==Plan.Watch?2:2+l;
                int high=p==Plan.Watch?9:7+4*l;
                Room(r,r,0,high,s.Wall);
                Post(1-r,r,1,high,s.Beam);
                Post(1-r,r-1,1,high,B("ladder"));
                Floor(r+1,r+1,high,s.Beam);
                Put(1-r,high,r-1,B("ladder"));
                Corners(r,r,high+1,high+3,s.Beam);
                foreach(int i in sides)
                {
                    Box(-r-1,high+1,i*(r+1),r+1,high+1,i*(r+1),rail);
                    Box(i*(r+1),high+1,-r,i*(r+1),high+1,r,rail);
                }
                Crest(Cover(r,r,high+4));
                if(p==Plan.Mill)
                {
                    int z=r+2;
                    Box(0,high,r,0,high,z,s.Jewel);
                    foreach(int sign in sides) for(int i=1;i<=4+2*l;i++)
                    {
                        Put(i*sign,high,z,s.Beam); Put(0,high+i*sign,z,s.Beam);
                        if(i>1)
                        {
                            Put(i*sign,high+sign,z,B("white_wool"));
                            Put(-sign,high+i*sign,z,B("white_wool"));
                        }
                    }
                    Box(-1,1,-1,1,1,-1,B("hay_block"));
                }
                return;
            }
            if(p==Plan.Dock)
            {
                // Only the piles have y=0 and receive a skirt.
                for(int z=-6;z<=6;z+=4) foreach(int i in sides) Post(i*(1+l),z,0,2,s.Beam);
                Floor(1+l,6,1,deck); Box(-3-l,1,-6,3+l,1,-4,deck);
                Put(0,2,-6,s.Jewel);
                foreach(int i in sides)
                {
                    int x=i*(1+l);
                    Box(x,2,-2,x,2,l==0?5:1,rail);
                    Put(x,2,6,s.Beam); Put(x,3,6,B("lantern"));
                    Box(i*(3+l),2,-6,i*(3+l),2,-4,rail);
                }
                Put(-2,2,-5,B("barrel")); Put(2,2,-5,B("barrel"));
                Post(1+l,-3,2,5+3*l,s.Beam); Put(1+l,6+3*l,-3,light);
                if(l>0)
                {
                    Box(-3,8,-3,3,8,-3,s.Beam); Post(-3,-3,5,7,B("chain"));Put(-3,4,-3,s.Jewel);
                    Box(-3,1,2,3,1,4,deck);
                }
                return;
            }
            if(p==Plan.Market || p==Plan.Store)
            {
                Floor(5,4,0,stone);
                int trim=l==1?B("iron_block"):l==2?B("waxed_oxidized_copper"):s.Jewel;
                foreach(int sign in sides)
                {
                    int x=3*sign;
                    foreach(int i in sides) foreach(int j in sides) Post(x+i,j*3,1,4,rail);
                    for(int z=-4;z<=4;z++) for(int i=-2;i<=2;i++)
                        Put(x+i,5-Math.Abs(i)/2,z,Math.Abs(i)==2?Stair(roofStair,i<0?Facing.East:Facing.West):
                            (z&1)==0?trim:s.Tile);
                    if(p==Plan.Market)
                    {
                        Box(x-sign,1,-2,x-sign,1,2,shelf);
                        for(int i=-2;i<=2;i+=2) Put(x-sign,2,i,sign<0?B("melon"):B("pumpkin"));
                        Put(x,1,-2,B("crafting_table"));
                    }
                    else
                    {
                        Box(x-1,1,-2,x+1,1,2,B("barrel"));
                        Box(x,2,-2,x,3,0,l==0?B("hay_block"):trim);
                    }
                    Put(x,4,0,light);
                }
                return;
            }
            if(p==Plan.Library || p==Plan.Temple || p==Plan.Barracks)
            {
                int r=p==Plan.Barracks?5:4;
                Room(r,4,0,6,s.Wall);
                if(p==Plan.Barracks)
                {
                    Floor(r+1,5,7,s.Beam);
                    Battlements(r+1,5,8);
                    foreach(int i in sides)
                    {
                        Box(i*3,4,4,i*3,6,4,s.Jewel);
                    }
                    Crest(8);
                }
                else
                {
                    int apex=Cover(r,4,7);
                    Crest(apex);
                    if(p==Plan.Library)
                    {
                        // Open book relief above the reading room.
                        Box(-3,3,5,3,5,5,s.Beam);
                        foreach(int i in sides)
                        {
                            for(int j=1;j<4;j++) Box(i*j,4,6,i*j,5+j/3,6,B("birch_planks"));
                            Post(i*3,5,0,4,B("bookshelf"));
                            Put(2*i,3,5,light);
                        }
                        Put(0,4,6,s.Jewel);
                    }
                }
                foreach(int i in sides)
                {
                    if(p==Plan.Library)
                    {
                        Box(i*3,1,-3,i*3,5,3,B("bookshelf"));
                        Box(i*2,1,-3,i*2,4,-1,B("bookshelf"));
                        Put(i,1,1,B("lectern")); Put(0,1,-2,B("enchanting_table"));
                    }
                    else if(p==Plan.Barracks)
                    {
                        Box(i*4,1,-3,i*4,1,2,s.Jewel);
                        Put(i*2,1,-3,B("smithing_table")); Put(i*2,1,0,B("anvil"));
                        Post(i*3,5,0,4,s.Beam); Put(i*3,5,5,B("target")); Box(i*3,1,5,i*3,2,5,B("target"));
                    }
                    else
                    {
                        Post(i*2,5,0,5,s.Beam); Post(i*3,5,0,9,s.Wall);Put(i*3,10,5,light); Box(-2,6,5,2,6,5,s.Tile);
                        Post(i*2,-3,1,4,s.Jewel); Box(-1,1,-3,1,1,-2,B("quartz_bricks"));
                        Put(0,2,-2,light); Box(i*2,1,0,i*2,1,2,Stair(woodStair,Facing.South));
                        Post(i*4,0,2,5,stained);
                    }
                }
                return;
            }
            Floor(p==Plan.Dummy?1:2,2,0,stone);
            switch(p)
            {
                case Plan.Well:
                    Floor(1,1,1,s.Wall);Put(0,1,0,B("water"));
                    foreach(int i in sides) {
                        Post(i,0,2,4,rail);
                        Put(0,1,i,wall);
                    }
                    Cover(1,1,5);Put(0,4,0,B("chain"));break;
                case Plan.Mine:
                    Box(-2,1,-2,2,3,0,B("tuff"));Box(-1,1,-1,1,2,0,0);
                    foreach(int i in sides) {Post(2*i,1,1,4,s.Beam);Put(2*i,1,2,B("iron_ore"));}
                    Box(-2,4,-1,2,4,1,s.Beam); Box(0,1,-1,0,1,2,B("rail")); Put(0,3,1,light);break;
                case Plan.Fire:
                    foreach(int i in sides){Box(-1,1,i,1,1,i,cap);Put(i,1,0,cap);Put(2*i,1,2,s.Jewel);}
                    Put(0,1,0,B("campfire"));break;
                case Plan.Statue:
                    Floor(1,1,1,s.Beam);Post(0,0,2,5,s.Wall);Box(-1,4,0,1,4,0,s.Wall);
                    Post(1,1,3,6,s.Jewel);Crest(6);break;
                case Plan.Dummy:
                    Post(0,0,1,3,s.Beam);Box(-1,2,0,1,2,0,B("hay_block"));
                    Put(0,2,1,B("target"));Put(0,3,0,B("carved_pumpkin"));break;
            }
        }
        // A broken arch or roof can leave isolated pieces. Only keep rubble
        // attached to a foundation by a continuous face-to-face path.
        void Collapse()
        {
            var loose=new HashSet<int>();
            var frontier=new Queue<int>();
            foreach(int key in new List<int>(voxels.Keys)) {
                if(voxels[key]==0) continue;
                int x=(key&31)-16,z=((key>>5)&31)-16,y=key>>10;
                if(y==0) { frontier.Enqueue(key); continue; }
                // Never weather one half of a door into a floating, unusable block.
                if(BlockMaterials.Name(voxels[key]).EndsWith("_door",StringComparison.Ordinal))
                {
                    voxels[key]=0;
                    continue;
                }
                // Damage varies across both axes. A stable seed keeps chunk seams aligned.
                int damage=McChunkBody.Hash(x+3*w,z+5*d);
                int limit=(x+w)*h/(2*w+2)/2+damage%4-1;
                if(y>limit) { voxels[key]=0; continue; }
                int weathering=McChunkBody.Hash(x+31*y,z+11*h)%9;
                if(weathering==0) voxels[key]=B("mossy_cobblestone");
                else if(weathering==1) voxels[key]=B("cracked_stone_bricks");
                loose.Add(key);
            }
            int[] offsets={1,-1,32,-32,1024,-1024};
            while(frontier.Count!=0) {
                int key=frontier.Dequeue();
                foreach(int offset in offsets) {
                    int next=key+offset;
                    if(!loose.Remove(next)) continue;
                    frontier.Enqueue(next);
                }
            }
            foreach(int key in loose) voxels[key]=0;
        }
        internal StructDef Make(Plan plan,int stage,bool ruin)
        {
            if(plan==Plan.House || plan==Plan.Hall) Residence(stage,plan==Plan.Hall);
            else Landmark(plan,stage);
            if(ruin) Collapse();
            var def=new StructDef {Id=s.Id+"/"+plan+"/"+stage+(ruin?"/ruin":""),W=w*2+1,H=h+1,D=d*2+1,
                Xs=new int[voxels.Count],Ys=new int[voxels.Count],Zs=new int[voxels.Count],State=new int[voxels.Count]};
            foreach(var pair in voxels)
            {
                int x=(pair.Key&31)-16,z=((pair.Key>>5)&31)-16,y=pair.Key>>10,block=pair.Value;
                int i=def.Count++;
                def.Xs[i]=x+w;def.Ys[i]=y;def.Zs[i]=z+d;def.State[i]=ConnectedState(pair.Key,block);
            }
            return def;
        }
    }
}
