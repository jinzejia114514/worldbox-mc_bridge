using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace WbMcBridge.Mc
{
    // Created, called and detached exclusively on one background thread. JNIEnv is thread-local.
    internal sealed class EmbeddedJvm : IDisposable
    {
        [DllImport("kernel32", SetLastError=true, CharSet=CharSet.Unicode)] static extern IntPtr LoadLibrary(string path);
        [DllImport("kernel32", ExactSpelling=true)] static extern IntPtr GetProcAddress(IntPtr module, string name);
        [StructLayout(LayoutKind.Sequential)] struct Init { public int version, count; public IntPtr options; public byte ignore; }
        delegate int Create(out IntPtr vm, out IntPtr env, ref Init options);
        delegate int Detach(IntPtr vm);
        delegate IntPtr Find(IntPtr env, string name);
        delegate IntPtr Method(IntPtr env, IntPtr type, string name, string signature);
        delegate IntPtr Bytes(IntPtr env, int length);
        delegate void Fill(IntPtr env, IntPtr array, int offset, int count, byte[] data);
        delegate void ReadBytes(IntPtr env, IntPtr array, int offset, int count, [Out] byte[] data);
        delegate void Release(IntPtr env, IntPtr obj);
        delegate int Invoke(IntPtr env, IntPtr cls, IntPtr method, long[] args);
        delegate IntPtr Pending(IntPtr env);
        delegate void Clear(IntPtr env);
        IntPtr vm, env, cls, method;

        static T Bind<T>(IntPtr ptr) where T : class
        {
            if (ptr == IntPtr.Zero) throw new InvalidOperationException(typeof(T).Name);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(ptr,typeof(T));
        }
        static T Slot<T>(IntPtr obj,int slot) where T : class
        {
            return Bind<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj),slot*IntPtr.Size));
        }
        void Check(string stage)
        {
            if (Slot<Pending>(env,15)(env)==IntPtr.Zero) return;
            Slot<Clear>(env,16)(env); Slot<Clear>(env,17)(env);
            throw new InvalidOperationException("JNI: " + stage);
        }
        internal void Load(string root)
        {
            string selected = Path.Combine(root, "runtime", "jdk.path");
            string home = File.Exists(selected) ? File.ReadAllText(selected).Trim() : Environment.GetEnvironmentVariable("JAVA_HOME");
            if (string.IsNullOrWhiteSpace(home)) home = @"C:\Program Files\Java\jdk-21";
            string bin = Path.Combine(home,"bin","server","jvm.dll");
            if (IntPtr.Size != 8 || !File.Exists(bin)) throw new FileNotFoundException("Requires x64 Java 21",bin);
            string host = Path.Combine(root,"runtime","host");
            if (!File.Exists(Path.Combine(host,"Host.class"))) throw new InvalidOperationException("Run java Install.java in Server first");
            var lib = LoadLibrary(bin);
            if (lib == IntPtr.Zero) throw new InvalidOperationException("JVM LoadLibrary error " + Marshal.GetLastWin32Error());
            string[] flags = {"-Djava.class.path="+host,"-Duser.dir="+Path.Combine(root,"run"),"-Xms128m","-Xmx2G",
                "-Dlog4j2.configurationFile="+new Uri(Path.Combine(root,"log4j2.xml")).AbsoluteUri,"-Djava.awt.headless=true","-Xrs","-XX:ActiveProcessorCount=4","-Dlog4j.shutdownHookEnabled=false"};
            string neo = Path.Combine(root,"runtime","neoforge.args");
            if (!File.Exists(neo)) throw new InvalidOperationException("Run java Install.java in Server for NeoForge");
            var options = new System.Collections.Generic.List<string>(flags);
            foreach (string option in File.ReadAllLines(neo))
                options.Add(option.Replace("{neo}",Path.Combine(root,"runtime","neo").Replace('\\','/')));
            flags = options.ToArray();
            Main.Log("[embedded] NeoForge enabled, mods in Server/run/mods");
            var pins = new IntPtr[flags.Length];
            var args = new Init { version=0x10008,count=flags.Length,options=Marshal.AllocHGlobal(flags.Length*16) };
            try
            {
                for (int i=0;i<flags.Length;i++)
                {
                    pins[i]=Marshal.StringToHGlobalAnsi(flags[i]);
                    Marshal.WriteIntPtr(args.options,i*16,pins[i]);
                    Marshal.WriteIntPtr(args.options,i*16+8,IntPtr.Zero);
                }
                int result=Bind<Create>(GetProcAddress(lib,"JNI_CreateJavaVM"))(out vm,out env,ref args);
                if (result!=0) throw new InvalidOperationException("JNI_CreateJavaVM: "+result);
            }
            finally
            {
                foreach (var ptr in pins) if (ptr!=IntPtr.Zero) Marshal.FreeHGlobal(ptr);
                Marshal.FreeHGlobal(args.options);
            }
            BindHost();
        }
        delegate int Attach(IntPtr vm,out IntPtr threadEnv,IntPtr args);
        internal EmbeddedJvm AttachTerrainThread()
        {
            var thread=new EmbeddedJvm {vm=vm};
            if (Slot<Attach>(vm,7)(vm,out thread.env,IntPtr.Zero)!=0) throw new InvalidOperationException("Attach terrain thread");
            thread.BindHost();
            return thread;
        }
        void BindHost()
        {
            cls=Slot<Find>(env,6)(env,"Host"); Check("Host");
            method=Slot<Method>(env,113)(env,cls,"call","(I[B)I"); Check("Host.call");
        }
        internal int Call(int op,string path) { return Call(op,Encoding.UTF8.GetBytes(path ?? "")); }
        internal int Call(int op,byte[] data)
        {
            IntPtr bytes=Slot<Bytes>(env,176)(env,data.Length); Check("NewByteArray");
            try
            {
                if (op!=7 && data.Length>0) Slot<Fill>(env,208)(env,bytes,0,data.Length,data);
                Check("SetByteArrayRegion");
                int result=Slot<Invoke>(env,131)(env,cls,method,new long[]{op,bytes.ToInt64()});
                Check("CallStaticIntMethodA");
                if (result<0) throw new InvalidOperationException("Host operation "+op+" failed; see Server/run/host.log");
                if (op==7 && result>0) {
                    if (result>data.Length) throw new InvalidDataException("Player snapshot overflow");
                    Slot<ReadBytes>(env,200)(env,bytes,0,result,data);
                    Check("GetByteArrayRegion");
                }
                return result;
            }
            finally { Slot<Release>(env,23)(env,bytes); }
        }
        public void Dispose() { if (vm!=IntPtr.Zero && env!=IntPtr.Zero) Slot<Detach>(vm,5)(vm); }
    }
}
