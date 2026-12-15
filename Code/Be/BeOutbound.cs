using System.Collections.Generic;
using WbMcBridge.Be.RakNet;

namespace WbMcBridge.Be
{
    /// <summary>
    /// 基岩版出站发送层：批次封装、压缩开关、日志过滤和队列投递。
    /// 会话状态机（<see cref="BeServer"/>）与单位同步（<see cref="BeEntities"/>）都通过这里发包，
    /// 不再各自持有监听器引用。
    /// </summary>
    internal static class BeOutbound
    {
        private static RakNetListener _listener;

        internal static void Attach(RakNetListener listener)
        {
            _listener = listener;
        }

        internal static void Detach(RakNetListener listener)
        {
            if (ReferenceEquals(_listener, listener))
            {
                _listener = null;
            }
        }

        /// <summary>不压缩、不带前缀地发一个包（只用于 NetworkSettings 本身）。</summary>
        internal static void SendPlain(RakNetSession s, byte[] packet)
        {
            RakNetListener l = _listener;
            if (l == null || s == null || packet == null)
            {
                return;
            }
            l.Send(s, BeBatch.Encode(new List<byte[]> { packet }, BeBatch.AlgoNone, true, false));
        }

        internal static void Send(RakNetSession s, byte[] packet)
        {
            RakNetListener l = _listener;
            if (l == null || s == null || packet == null || packet.Length == 0)
            {
                return;
            }
            byte[] batch = BePackets.Batch(s.PrefixedCompression, packet);
            int id = (int)BeBatch.UnpackId(new BeReader(packet).VarUInt());
            if (!IsQuiet(id))
            {
                BeLog.Info("[be] >> 0x" + id.ToString("x2")
                    + " body=" + packet.Length + "B batch=" + batch.Length + "B");
            }
            l.Send(s, batch);
        }

        /// <summary>
        /// 多个包合成一个批次发。方块更新一次几百条，逐包压缩光是 deflate 的包头开销就比数据大，
        /// 合成批次后带宽和 CPU 都省，客户端也会在同一帧里应用。
        /// </summary>
        internal static void SendMany(RakNetSession s, List<byte[]> packets)
        {
            RakNetListener l = _listener;
            if (l == null || s == null || packets == null || packets.Count == 0)
            {
                return;
            }
            const int perBatch = 64;
            for (int i = 0; i < packets.Count; i += perBatch)
            {
                int n = packets.Count - i;
                if (n > perBatch)
                {
                    n = perBatch;
                }
                var group = new byte[n][];
                for (int k = 0; k < n; k++)
                {
                    group[k] = packets[i + k];
                }
                l.Send(s, BePackets.Batch(s.PrefixedCompression, group));
            }
        }

        /// <summary>高频包不进日志：区块、单位增删和移动、实体事件。</summary>
        private static bool IsQuiet(int id)
        {
            return id == BePackets.LevelChunk
                || id == BePackets.AddActor
                || id == BePackets.MoveActorAbsolute
                || id == BePackets.RemoveActor
                || id == BePackets.ActorEvent;
        }
    }
}
