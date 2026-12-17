using System;

namespace WbMcBridge.Rpg
{
    /// <summary>巡街只计本人本次生命里连续的水平位移。换单、重生、断线或位置跳变都不接上一段。</summary>
    internal struct RpgWalkMeter
    {
        private string _instance;
        private long _life, _time;
        private double _x, _z, _fraction;

        internal int Sample(string instance, long life, long now, double x, double z)
        {
            long elapsed = now - _time;
            double dx = x - _x, dz = z - _z;
            _time = now;
            _x = x;
            _z = z;
            if (instance != _instance || life != _life)
            {
                _instance = instance;
                _life = life;
                _fraction = 0;
                return 0;
            }
            if (elapsed <= 0 || elapsed > 1500) return 0;

            // 给疾跑、跳跃和网络合包留余量，跳过明显的传送。保留小数，否则每帧走不到一格。
            double distance = Math.Sqrt(dx * dx + dz * dz);
            if (!(distance > 0) || distance > Math.Min(8.0, 0.8 + elapsed * 0.010)) return 0;
            _fraction += distance;
            int blocks = (int)_fraction;
            _fraction -= blocks;
            return blocks;
        }
    }
}
