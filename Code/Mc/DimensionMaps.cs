using System;
using System.IO;
using HarmonyLib;

namespace WbMcBridge.Mc
{
    // Unity owns the three native maps. Disk snapshots detach object graphs before
    // loadData clears the current one. Never select a private directory as a user slot.
    internal sealed class DimensionMaps : IDisposable
    {
        static readonly string[] Names={"overworld","nether","end"};
        static readonly string[] Files={"map.meta","map_stats.s3db","preview.png","preview_small.png","surface.bin","map.wbox"};
        const string Folder="wbmc-maps";
        readonly string root;
        internal string Parking => Path.Combine(root,"resume");
        readonly byte[][] surfaces={null,new byte[DimensionGenerator.Count],new byte[DimensionGenerator.Count]};
        internal int Current {get; private set;}
        internal bool Internal {get; private set;}
        internal bool Transition {get; private set;}
        internal bool Ready {get; private set;}
        internal bool IsEnd {get { return (Transition ? destination : Current)==2; }}
        int destination;
        string selected;
        int slot;
        string Dir(int index) { return Path.Combine(root,Names[index]); }
        static readonly System.Reflection.FieldInfo Manager=AccessTools.Field(typeof(MapBox),"save_manager");

        internal DimensionMaps(string server)
        {
            root=Path.Combine(server,"run","maps-"+Guid.NewGuid().ToString("N"));
        }

        internal void Open(string source,bool restoreHeights=true)
        {
            string folder=string.IsNullOrEmpty(source) ? null : Path.Combine(source,Folder);
            bool existing=folder!=null && Directory.Exists(folder);
            for(int i=1;i<=2;i++) {
                string dir=Dir(i);
                Directory.CreateDirectory(dir);
                if(existing) {
                    CopyMap(Path.Combine(folder,Names[i]),dir);
                    surfaces[i]=File.ReadAllBytes(Path.Combine(dir,"surface.bin"));
                    if(surfaces[i].Length!=DimensionGenerator.Count) throw new InvalidDataException("Invalid "+Names[i]+" grid");
                } else {
                    var map=DimensionGenerator.Create(i==2,surfaces[i]);
                    map.toZip(Path.Combine(dir,"map.wbox"));
                    File.WriteAllBytes(Path.Combine(dir,"surface.bin"),surfaces[i]);
                }
            }
            if(restoreHeights && existing && File.Exists(Path.Combine(folder,"overworld.bin"))) {
                var heights=File.ReadAllBytes(Path.Combine(folder,"overworld.bin"));
                if(heights.Length==MapBox.width*MapBox.height) Restore(heights);
            }
            Ready=true;
        }

        internal byte[] Snapshot()
        {
            var result=new byte[DimensionGenerator.Count*2];
            for(int i=1;i<=2;i++) Buffer.BlockCopy(surfaces[i],0,result,(i-1)*DimensionGenerator.Count,DimensionGenerator.Count);
            return result;
        }

        // Native saves store tile types, not sub-type heights. Keep those separately,
        // including the original overworld heights during a round trip.
        internal bool Sample()
        {
            int w=MapBox.width,h=MapBox.height;
            if(Current==0) {
                if(surfaces[0]==null || surfaces[0].Length!=w*h) surfaces[0]=new byte[checked(w*h)];
            }
            else if(w!=DimensionGenerator.Size || h!=DimensionGenerator.Size) throw new InvalidDataException("Unexpected map size");
            byte[] grid=surfaces[Current];
            bool changed=false;
            for(int y=0;y<h;y++) for(int x=0;x<w;x++) {
                var t=MapBox.instance.GetTileSimple(x,y);
                int p=(h-1-y)*w+x;
                int value=t.Height;
                if(Current!=0) {
                    var type=t.main_type;
                    if(type.ocean || type.lava || type.can_be_filled_with_ocean) value=0;
                    else if(value<98 || type.rocks) value=Math.Max(98,type.height_min);
                }
                if(grid[p]!=value) { grid[p]=(byte)value; changed=true; }
            }
            return changed;
        }

        void Capture()
        {
            Sample();
            string dir=Dir(Current);
            Directory.CreateDirectory(dir);
            Internal=true;
            try {
                // A failed native save may return normally. Require the final move.
                captured=false;
                SaveManager.saveWorldToDirectory(dir,true,true);
                if(!captured) throw new IOException("WorldBox did not commit "+dir);
                File.WriteAllBytes(Path.Combine(dir,"surface.bin"),surfaces[Current]);
            } finally { Internal=false; }
        }
        bool captured;
        internal void Moved(string dir)
        {
            if(Internal && string.Equals(dir,Dir(Current),StringComparison.OrdinalIgnoreCase)) captured=true;
        }

        internal void Travel(int index)
        {
            if(index==Current || !Ready || Transition || SmoothLoader.isLoading()) return;
            var target=SaveManager.getMapFromPath(Dir(index));
            if(target==null || target.width*64*target.height*64!=surfaces[index].Length)
                throw new InvalidDataException("Missing or mismatched "+Names[index]);
            Capture();
            target.check();
            selected=SaveManager.currentSavePath;
            slot=SaveManager.currentSlot;
            destination=index;
            Transition=true;
            try {
                SmoothLoader.prepare();
                ((SaveManager)Manager.GetValue(MapBox.instance)).loadData(target,Dir(index));
            } catch { Transition=false; throw; }
        }
        internal void Finish()
        {
            if(!Transition) return;
            Current=destination;
            SaveManager.currentSavePath=selected;
            SaveManager.currentSlot=slot;
            Restore(surfaces[Current]);
            Transition=false;
            Main.Log("[maps] active "+Names[Current]);
        }
        static void Restore(byte[] grid)
        {
            int w=MapBox.width,h=MapBox.height;
            for(int y=0;y<h;y++) for(int x=0;x<w;x++)
                MapBox.instance.GetTileSimple(x,y).Height=grid[(h-1-y)*w+x];
        }

        // The root map and its metadata always describe the overworld, even if
        // Save As or autosave was invoked on a different map.
        internal SavedMap SaveAway(string path,bool compressed)
        {
            Capture();
            var main=SaveManager.getMapFromPath(Dir(0));
            if(main==null) throw new IOException("Missing overworld snapshot");
            Directory.CreateDirectory(path);
            foreach(string name in Files) {
                if(name=="map.wbox" || name=="surface.bin") continue;
                CopyFile(Dir(0),path,name);
            }
            string final=Path.Combine(path,compressed ? "map.wbox" : "map.wbax");
            if(compressed) File.Copy(Path.Combine(Dir(0),"map.wbox"),final+".tmp",true);
            else main.toJson(final+".tmp");
            if(!Toolbox.MoveSafely(final+".tmp",final)) throw new IOException("Failed to save overworld");
            return main;
        }

        internal void SaveSides(string path)
        {
            if(Current==0) Sample();
            string target=Path.Combine(path,Folder);
            string stage=target+"-"+Guid.NewGuid().ToString("N");
            string backup=stage+"-old";
            if(Directory.Exists(target)) CheckTree(target,null);
            try {
                for(int i=1;i<=2;i++) CopyMap(Dir(i),Path.Combine(stage,Names[i]));
                File.WriteAllBytes(Path.Combine(stage,"overworld.bin"),surfaces[0]);
                if(Directory.Exists(target)) Directory.Move(target,backup);
                try { Directory.Move(stage,target); }
                catch { if(Directory.Exists(backup)) Directory.Move(backup,target); throw; }
                Clean(backup);
            } finally { Clean(stage); }
        }
        // A paused game layer cannot service op 3. Preserve the snapshot taken just
        // before it released the port, including inventory, regions and both side maps.
        internal void SaveParked(string path)
        {
            string source=Path.Combine(Parking,"wbmc");
            string target=Path.Combine(path,"wbmc");
            string stage=target+"-"+Guid.NewGuid().ToString("N");
            string backup=stage+"-old";
            if(!File.Exists(Path.Combine(source,"wb-base.gz"))) throw new IOException("Missing parked snapshot");
            if(Directory.Exists(target)) CheckTree(target,null);
            try {
                CheckTree(source,stage);
                if(Directory.Exists(target)) Directory.Move(target,backup);
                try {
                    Directory.Move(stage,target);
                    SaveSides(path);
                }
                catch {
                    if(!Directory.Exists(stage) && Directory.Exists(target)) Directory.Move(target,stage);
                    if(Directory.Exists(backup)) Directory.Move(backup,target);
                    throw;
                }
                Clean(backup);
            } finally { Clean(stage); }
        }
        static void CheckTree(string source,string destination)
        {
            var dir=new DirectoryInfo(source);
            if((dir.Attributes & FileAttributes.ReparsePoint)!=0) throw new IOException("Unexpected link in "+source);
            if(destination!=null) Directory.CreateDirectory(destination);
            foreach(var item in dir.EnumerateFileSystemInfos()) {
                if((item.Attributes & FileAttributes.ReparsePoint)!=0) throw new IOException("Unexpected link in "+source);
                var to=destination==null ? null : Path.Combine(destination,item.Name);
                if(item is DirectoryInfo) CheckTree(item.FullName,to);
                else if(to!=null) File.Copy(item.FullName,to);
            }
        }
        static void CopyFile(string from,string to,string name)
        {
            string source=Path.Combine(from,name);
            if(!File.Exists(source)) return;
            string target=Path.Combine(to,name);
            string temp=target+"."+Guid.NewGuid().ToString("N")+".tmp";
            File.Copy(source,temp);
            if(File.Exists(target)) File.Replace(temp,target,null);
            else File.Move(temp,target);
        }
        static void CopyMap(string from,string to)
        {
            if(!File.Exists(Path.Combine(from,"map.wbox")) || !File.Exists(Path.Combine(from,"surface.bin")))
                throw new InvalidDataException("Incomplete dimension snapshot "+from);
            Directory.CreateDirectory(to);
            foreach(string name in Files) CopyFile(from,to,name);
        }
        static void Clean(string path)
        {
            try { if(Directory.Exists(path)) Directory.Delete(path,true); }
            catch(IOException e) { Main.Log("[maps] cleanup: "+e.Message); }
            catch(UnauthorizedAccessException e) { Main.Log("[maps] cleanup: "+e.Message); }
        }
        public void Dispose() { Clean(root); }
    }
}
