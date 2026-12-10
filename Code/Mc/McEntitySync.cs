using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;

/// <summary>
/// 把 WorldBox 的单位同步成玩家附近的 MC 生物（当前统一用兔子 + 头顶命名牌）。
///
/// 每个连接一个实例。只同步玩家附近一定范围内、活着的单位，
/// 数量有上限；单位死亡或走远就 remove_entities，走回来会重新生成。
/// </summary>
public sealed class McEntitySync
{
    private sealed class Spawned
    {
        public int EntityId;
        public double X;
        public double Y;
        public double Z;
    }

    private readonly Dictionary<long, Spawned> _byUnit = new Dictionary<long, Spawned>();
    private readonly Dictionary<int, long> _byEntity = new Dictionary<int, long>();

    private int _nextId = 1_000_000;

    /// <summary>
    /// 世界盒子 tile y → MC 方块 z。
    /// 世界盒子的 tile y 越大越靠屏幕上方（北，`WorldTile.posV` 用的是 Unity 朝上的 y），
    /// MC 的 +z 是南，所以这里要翻一次：y=0（最南一行的格子）落在 MC 最后一行。
    /// </summary>
    private static double BlockZFromTileY(double tileY, int mapH, int blocksPerTile)
    {
        return (mapH - tileY) * blocksPerTile;
    }

    public int Count { get { return _byUnit.Count; } }

    /// <summary>清空（换图/退出时把已生成的生物都去掉）</summary>
    public void Clear(NetworkStream s)
    {
        if (_byEntity.Count > 0)
        {
            var ids = new List<int>(_byEntity.Keys);
            McWire.Send(s, McWire.Frame(McEntityBody.PlayRemoveEntities,
                b => { byte[] d = McEntityBody.RemoveEntities(ids); b.Write(d, 0, d.Length); }));
        }
        _byUnit.Clear();
        _byEntity.Clear();
    }

    /// <summary>
    /// 按当前帧同步。返回 "spawn/move/remove" 计数，供日志用。
    /// <para><paramref name="selfUnitId"/> 是发起同步那个玩家自己的化身单位 id：
    /// 那是玩家本人，不能再变成一只兔子出现在他自己眼前。</para>
    /// </summary>
    public void Update(
        NetworkStream s, WbFrame frame,
        double px, double py, double pz,
        float[] yGrid, int mapW, int mapH, int blocksPerTile,
        double radiusBlocks, int maxEntities, long selfUnitId)
    {
        if (frame == null || frame.actors == null || yGrid == null)
        {
            return;
        }

        double r2 = radiusBlocks * radiusBlocks;
        var alive = new HashSet<long>();
        var toSpawn = new List<WbActor>();
        var toMove = new List<WbActor>();

        for (int i = 0; i < frame.actors.Count; i++)
        {
            WbActor a = frame.actors[i];
            if (a == null || !a.alive)
            {
                continue;
            }
            if (selfUnitId >= 0L && a.id == selfUnitId)
            {
                continue;       // 自己的化身：不同步成生物
            }

            double bx = a.x * blocksPerTile;
            double bz = BlockZFromTileY(a.y, mapH, blocksPerTile);
            double dx = bx - px;
            double dz = bz - pz;
            if (dx * dx + dz * dz > r2)
            {
                continue;
            }

            alive.Add(a.id);
            Spawned sp;
            if (!_byUnit.TryGetValue(a.id, out sp))
            {
                toSpawn.Add(a);
            }
            else
            {
                double mdx = bx - sp.X;
                double mdz = bz - sp.Z;
                if (mdx * mdx + mdz * mdz > 0.04)      // 移动超过 0.2 格才发
                {
                    toMove.Add(a);
                }
            }
        }

        // 消失的：死亡 / 走远 / 从帧里掉了
        List<int> removed = null;
        foreach (var kv in _byUnit)
        {
            if (!alive.Contains(kv.Key))
            {
                if (removed == null) removed = new List<int>();
                removed.Add(kv.Value.EntityId);
            }
        }
        if (removed != null)
        {
            McWire.Send(s, McWire.Frame(McEntityBody.PlayRemoveEntities,
                b => { byte[] d = McEntityBody.RemoveEntities(removed); b.Write(d, 0, d.Length); }));
            for (int i = 0; i < removed.Count; i++)
            {
                long unit;
                if (_byEntity.TryGetValue(removed[i], out unit))
                {
                    _byEntity.Remove(removed[i]);
                    _byUnit.Remove(unit);
                }
            }
        }

        // 新出现的：先 add_entity 再 set_entity_data
        for (int i = 0; i < toSpawn.Count; i++)
        {
            if (_byUnit.Count >= maxEntities)
            {
                break;
            }
            WbActor a = toSpawn[i];
            int eid = _nextId++;
            double bx = a.x * blocksPerTile + 0.0;
            double bz = BlockZFromTileY(a.y, mapH, blocksPerTile);
            double by = GroundY(yGrid, mapW, mapH, bx, bz, blocksPerTile);

            byte[] add = McEntityBody.AddEntity(eid, GuidFor(a.id), McEntityBody.EntityTypeRabbit,
                bx, by, bz, 0f, 0f, 0f, 0);
            McWire.Send(s, McWire.Frame(McEntityBody.PlayAddEntity, b => b.Write(add, 0, add.Length)));

            byte[] name = McEntityBody.SetName(eid, DisplayName(a));
            McWire.Send(s, McWire.Frame(McEntityBody.PlaySetEntityData, b => b.Write(name, 0, name.Length)));

            _byUnit[a.id] = new Spawned { EntityId = eid, X = bx, Y = by, Z = bz };
            _byEntity[eid] = a.id;
        }

        // 移动的
        for (int i = 0; i < toMove.Count; i++)
        {
            WbActor a = toMove[i];
            Spawned sp;
            if (!_byUnit.TryGetValue(a.id, out sp))
            {
                continue;
            }
            double bx = a.x * blocksPerTile;
            double bz = BlockZFromTileY(a.y, mapH, blocksPerTile);
            double by = GroundY(yGrid, mapW, mapH, bx, bz, blocksPerTile);
            byte[] tp = McEntityBody.Teleport(sp.EntityId, bx, by, bz, 0f, 0f);
            McWire.Send(s, McWire.Frame(McEntityBody.PlayTeleportEntity, b => b.Write(tp, 0, tp.Length)));
            sp.X = bx;
            sp.Y = by;
            sp.Z = bz;
        }
    }

    /// <summary>单位脚下的地面 y（兔子脚底 = 地表方块顶面）</summary>
    private static double GroundY(float[] yGrid, int mapW, int mapH, double bx, double bz, int scale)
    {
        int wx = (int)Math.Floor(bx);
        int wz = (int)Math.Floor(bz);
        int y = McChunkBody.SurfaceAt(yGrid, mapW, mapH, wx, wz, scale);
        return y + 1.0;
    }

    /// <summary>单位名字；没有名字就用种族</summary>
    private static string DisplayName(WbActor a)
    {
        if (a == null)
        {
            return "?";
        }
        string n = a.name;
        if (string.IsNullOrEmpty(n))
        {
            n = string.IsNullOrEmpty(a.race) ? "unit" : a.race;
        }
        if (n.Length > 64)
        {
            n = n.Substring(0, 64);
        }
        return n;
    }

    /// <summary>由单位 id 派生稳定的 UUID（同一单位重连后 UUID 不变）</summary>
    private static Guid GuidFor(long unitId)
    {
        var bytes = new byte[16];
        for (int i = 0; i < 8; i++)
        {
            bytes[i] = (byte)(unitId >> (i * 8));
            bytes[8 + i] = (byte)(unitId >> (i * 8) ^ 0xA5);
        }
        return new Guid(bytes);
    }
}
