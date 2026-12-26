using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WbMcBridge.Mc
{
    internal sealed partial class EmbeddedPlayers
    {
        // Unity and the attached JVM thread exchange values only. A respawn changes Life.
        sealed class Mailbox
        {
            readonly Queue<Action<EmbeddedJvm>> queue = new Queue<Action<EmbeddedJvm>>();
            internal void Add(Action<EmbeddedJvm> job)
            {
                lock (queue) if (queue.Count < 256) queue.Enqueue(job);
            }
            internal void Clear() { lock (queue) queue.Clear(); }
            internal void Drain(EmbeddedJvm context)
            {
                Action<EmbeddedJvm>[] jobs;
                lock (queue)
                {
                    if (queue.Count == 0) return;
                    jobs = queue.ToArray();
                    queue.Clear();
                }
                foreach (var job in jobs) job(context);
            }
        }

        readonly Mailbox commands = new Mailbox();
        readonly object rosterLock = new object();
        readonly Queue<Action> actions = new Queue<Action>();

        // The roster and its input must become visible to Unity together. Current() rechecks
        // the life and dimension again if Unity consumes several worker pulses at once.
        void Publish(Position[] next, List<Action> pending)
        {
            lock (rosterLock)
            {
                positions = next;
                if (pending != null)
                    foreach (var action in pending)
                        if (actions.Count < 256) actions.Enqueue(action);
            }
        }

        Action Receive(View view, Position p, int target, long value)
        {
            if (target == 3) return () => McPlayerActor.Delivered(p, value);
            if (target == 0 || target == 2)
            {
                // Only the Java merchant's completed payment callback can award standing.
                return () => McPlayerActor.Paid(p, value, target == 2);
            }
            if (value != p.Life || target == int.MinValue) return null;
            long unit = view.Entities.UnitOf(Math.Abs(target));
            double x, y, z;
            if (unit <= 0 || !view.Entities.Locate(unit, out x, out y, out z)) return null;
            double dx=x-view.X, dy=y-view.Y, dz=z-view.Z;
            if (dx*dx + dy*dy + dz*dz > 25) return null;
            if (target > 0)
            {
                long now = WbClock.Ms;
                if (now - view.LastHit < McServer.PlayerAttackIntervalMs) return null;
                view.LastHit = now;
            }
            return () => McPlayerActor.Interact(p, unit, target < 0);
        }

        internal enum Command : byte { Notice=1, Trade, Renew, Guard, Kill, Map, Supply, RenewSupply }

        // Serialize on Unity so no closure touching a WorldBox object runs in the worker.
        internal void Send(Position p, Command command, long unit, string text, Action<BinaryWriter> fields = null)
        {
            byte[] data;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(p.Id);
                writer.Write(p.Life);
                writer.Write((byte)command);
                if (unit > 0) writer.Write(new byte[24]);
                if (fields != null) fields(writer);
                if (!string.IsNullOrEmpty(text)) writer.Write(Encoding.UTF8.GetBytes(text));
                data = stream.ToArray();
            }
            commands.Add(vm => {
                var current = Array.Find(positions, v => v.Id == p.Id && v.Life == p.Life && v.Dimension == 0 && v.Alive);
                View view;
                if (current == null || !views.TryGetValue(p.Id, out view) || view.Paused) return;
                if (unit > 0)
                {
                    double x, y, z;
                    if (!view.Entities.Locate(unit, out x, out y, out z)) return;
                    Buffer.BlockCopy(new[] { x, y, z }, 0, data, 9, 24);
                }
                vm.Call(11, data);
            });
        }

        void Dispatch(EmbeddedJvm vm, Position[] next, bool away)
        {
            if (away || next.Length == 0) { commands.Clear(); return; }
            commands.Drain(vm);
        }
    }
}
