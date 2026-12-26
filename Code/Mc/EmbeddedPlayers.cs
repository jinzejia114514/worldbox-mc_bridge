using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace WbMcBridge.Mc
{
    internal sealed class EmbeddedPlayers
    {
        // Per-connection state belongs to the JNI worker. Only Position[] crosses to Unity.
        sealed class View
        {
            internal readonly McEntitySync Entities;
            internal readonly DhSession Dh;
            internal readonly MemoryStream Output = new MemoryStream();
            internal long LastHit;
            internal double X, Y, Z;
            internal bool Started, Paused;

            internal View(int id, string name)
            {
                Entities = new McEntitySync { Viewer = id };
                Dh = new DhSession((channel, data) =>
                    McServer.SendCustomPayload(Output, McServer.PlayCustomPayload, channel, data), name);
            }

            internal void Close()
            {
                Entities.CloseAudio();
                LiveView.RemoveViewer(Entities.Viewer);
            }

            internal void Hit(int target)
            {
                long unit = Entities.UnitOf(target);
                long now = WbClock.Ms;
                if (unit <= 0 || now - LastHit < McServer.PlayerAttackIntervalMs) return;
                LastHit = now;
                McPlayerActor.RequestHit(Entities.Viewer, unit, McServer.PlayerAttackDamage);
            }
        }

        internal sealed class Position
        {
            internal int Id, X, Z, Dimension;
            internal string Name;
        }

        readonly Dictionary<int, View> views = new Dictionary<int, View>();
        readonly byte[] bytes = new byte[1048576];
        readonly HashSet<int> avatars = new HashSet<int>(), seen = new HashSet<int>();
        volatile Position[] positions = new Position[0];
        internal bool Online { get { return positions.Length > 0; } }

        internal bool Apply(int dimension)
        {
            var copy = positions;
            if (Array.Exists(copy, p => p.Dimension != dimension))
                copy = Array.FindAll(copy, p => p.Dimension == dimension);
            seen.Clear();
            foreach (var p in copy)
            {
                seen.Add(p.Id);
                McPlayerActor.Set(p.Id, p.Name, p.X, p.Z, true);
                avatars.Add(p.Id);
            }
            avatars.RemoveWhere(id => {
                if (seen.Contains(id)) return false;
                McPlayerActor.Remove(id);
                return true;
            });
            WbSnapshot.JavaFoci = copy;
            return copy.Length > 0;
        }

        internal void RemoveAvatars()
        {
            foreach (int id in avatars) McPlayerActor.Remove(id);
            avatars.Clear();
            WbSnapshot.JavaFoci = null;
            McPlayerActor.FlushRemoved();
        }

        internal void Close()
        {
            positions = new Position[0];
            foreach (var view in views.Values) view.Close();
            views.Clear();
        }

        // Mirrors.collect always writes a count, even with no players. A payload is a
        // bounded slice of the same custom_payload body that the C# protocol server reads.
        internal void Pulse(EmbeddedJvm vm, TerrainSource src, bool away)
        {
            int length = vm.Call(7, bytes);
            var frame = away ? null : Main.LatestFrame;
            using (var input = new MemoryStream(bytes, 0, length, false))
            using (var r = new BinaryReader(input))
            {
                int count = r.ReadInt32();
                if (count < 0 || count > (length - 4) / 45) throw new InvalidDataException("Bad roster size");
                if (count == 0 && views.Count == 0) return;
                var next = new Position[count];
                var ids = new HashSet<int>();
                for (int i = 0; i < count; i++)
                {
                    int id = r.ReadInt32();
                    int dimension = r.ReadInt32();
                    double x = r.ReadDouble(), y = r.ReadDouble(), z = r.ReadDouble();
                    int n = r.ReadInt32();
                    if (!ids.Add(id) || dimension < 0 || dimension > 2 || n < 1 || n > 64 || n > length - input.Position)
                        throw new InvalidDataException("Bad player record");
                    string name = Encoding.UTF8.GetString(r.ReadBytes(n));
                    next[i] = dimension == 0 ? src.Player(id, name, x, z) :
                        new Position { Id=id, Name=name, Dimension=dimension, X=(int)x, Z=(int)z };
                    View view;
                    if (!views.TryGetValue(id, out view))
                    {
                        views.Add(id, view = new View(id, name));
                        Main.Log("[embedded] player joined " + name);
                    }
                    view.X = x;
                    view.Y = y;
                    view.Z = z;
                }
                positions = next;
                foreach (int id in new List<int>(views.Keys))
                {
                    if (ids.Contains(id)) continue;
                    views[id].Close();
                    views.Remove(id);
                    Main.Log("[embedded] player left " + id);
                }
                foreach (var player in next)
                {
                    var view = views[player.Id];
                    var output = view.Output;
                    output.SetLength(0);
                    byte[] id = BitConverter.GetBytes(player.Id);
                    output.Write(id, 0, id.Length);
                    output.WriteByte((byte)player.Dimension);
                    bool main = player.Dimension == 0;
                    bool paused = away || !main;
                    if (paused && !view.Paused) view.Entities.Clear(main ? (Stream)output : Stream.Null);
                    view.Paused = paused;
                    if (!view.Started)
                    {
                        McServer.SendViewHandshake(output);
                        view.Started = true;
                    }
                    if (main) {
                        view.Dh.Refresh(src.Lod);
                        view.Dh.SendHandshake();
                    }

                    int hits = r.ReadInt32(), messages = r.ReadInt32();
                    if (hits < 0 || hits > 32 || messages < 0 || messages > 256)
                        throw new InvalidDataException("Bad player event counts");
                    for (int i = 0; i < hits; i++) {
                        int target = r.ReadInt32();
                        if (!paused) view.Hit(target);
                    }
                    for (int i = 0; i < messages; i++)
                    {
                        int n = r.ReadInt32();
                        if (n <= 0 || n > length - input.Position) throw new InvalidDataException("Bad payload size");
                        using (var body = new MemoryStream(bytes, (int)input.Position, n, false))
                            McServer.HandleCustomPayload(main ? view.Dh : null, body, view.Entities);
                        input.Position += n;
                    }
                    if (main && frame != null)
                        src.Entities(view.Entities, output, frame, view.X, view.Y, view.Z);
                    if (output.Length > id.Length + 1) vm.Call(8, output.ToArray());
                }
                if (input.Position != length) throw new InvalidDataException("Trailing player data");
            }
        }
    }
}
