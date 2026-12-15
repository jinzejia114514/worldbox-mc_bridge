using System.Diagnostics;

namespace WbMcBridge
{
    /// <summary>
    /// 单调毫秒时钟。Environment.TickCount 约 24.9 天回绕，TickCount64 在 netstandard2.1 里没有，
    /// 统一用 Stopwatch 起算一次进程内的时间差。
    /// </summary>
    public static class WbClock
    {
        private static readonly Stopwatch _sw = Stopwatch.StartNew();

        public static long Ms { get { return _sw.ElapsedMilliseconds; } }
    }
}
