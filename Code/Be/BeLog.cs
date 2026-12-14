using System;

namespace WbMcBridge.Be
{
    /// <summary>
    /// Be 这棵树的日志出口。
    ///
    /// 这里不能直接调 <c>Main.Log</c>：<c>Code/Be/</c> 下的东西要能脱离 Unity 单独编译去跑离线检查，
    /// 所以用注入的回调。<see cref="BeServer"/> 在启动时把它接到 <c>Main.Log</c>（会同时进 Unity 控制台和 mod.log）。
    /// </summary>
    public static class BeLog
    {
        /// <summary>日志落点；为 null 时写 Console</summary>
        public static Action<string> Sink;

        public static void Info(string message)
        {
            Action<string> sink = Sink;
            if (sink != null)
            {
                sink(message);
                return;
            }
            Console.WriteLine(message);
        }
    }
}
