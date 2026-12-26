using System;
using Position = WbMcBridge.Mc.EmbeddedPlayers.Position;
using Command = WbMcBridge.Mc.EmbeddedPlayers.Command;

namespace WbMcBridge
{
    public static partial class McPlayerActor
    {
        // A posted price is valid for one merchant window. A receipt carries its ticket,
        // never a city, an amount or a reputation change supplied by a client.
        private sealed class TownBoard
        {
            public long City, Realm, Target, TargetCity, TargetRealm;
            public long Ticket, OrderCity, OrderRealm;
            public int OrderKind;
            public int Serial;
        }

        // Shared with Diplomacy and the atlas. The trade quantity is also the delivery.
        private static readonly string[] Cargo = { "", "bread", "wood", "stone" };
        private static readonly string[] CargoNames = { "", "面包", "橡木原木", "圆石" };
        private static readonly int[] Loads = { 0, 16, 12, 32 };

        private static bool WorksWith(Entry e, Kingdom k)
        {
            return e.Player.Mode == 0 && Civil(k) && k != e.Realm &&
                !War(k, e) && Standing(k, e.Player) > HostileThreshold;
        }

        private static int Demand(City city, out int stock, out int goal)
        {
            stock = goal = 0;
            if (city == null || city.isRekt() || !city.hasStockpiles()) return 0;
            int people = city.getPopulationPeople();
            if (people <= 0) return 0;
            // Choose the lowest fraction of the local reserve, with extra food in wartime.
            int kind = 0;
            for (int i = 1; i <= 3; i++)
            {
                int have = i == 1 ? city.countFood() : city.getResourcesAmount(Cargo[i]);
                int want = i == 1 ? Math.Min(300, Math.Max(16, people * (WbAccess.Owner(city).hasEnemies() ? 3 : 2))) :
                    i == 2 ? Math.Min(180, 12 + people) : Math.Min(160, 16 + people / 2);
                if (have >= want || (kind != 0 && (long)have * goal >= (long)stock * want)) continue;
                kind = i;
                stock = have;
                goal = want;
            }
            return kind;
        }

        private static int Quote(Entry e, Actor seller, Kingdom k, bool open)
        {
            var board = e.Board;
            var city = seller.city;
            if (open) board.Ticket = 0;
            if (!WorksWith(e, k) || city == null || city.isRekt() || WbAccess.Owner(city) != k) return 0;
            int kind = Demand(city, out _, out _);
            if (kind == 0) return 0;
            if (open)
            {
                board.OrderCity = city.id;
                board.OrderRealm = k.id;
                board.OrderKind = kind;
                board.Ticket = ((long)e.Player.Life << 32) | (uint)++board.Serial;
            }
            return board.Ticket != 0 && city.id == board.OrderCity && k.id == board.OrderRealm &&
                kind == board.OrderKind ? kind : 0;
        }

        internal static void Delivered(Position p, long ticket)
        {
            var e = Current(p);
            if (e == null || p.Mode != 0 || ticket == 0 || ticket != e.Board.Ticket) return;
            var b = e.Board;
            b.Ticket = 0;
            var city = MapBox.instance.cities.get(b.OrderCity);
            if (city == null || city.isRekt()) return;
            var k = WbAccess.Owner(city);
            if (!Civil(k) || k.id != b.OrderRealm) return;
            int kind = b.OrderKind;
            string item = Cargo[kind];
            int before = city.getResourcesAmount(item);
            // WorldBox returns the resulting slot balance, not the amount inserted.
            city.addResourcesToRandomStockpile(item, Loads[kind]);
            int added = city.getResourcesAmount(item) - before;
            if (added <= 0)
            {
                p.Owner.Send(p, Command.Notice, 0, city.name + " · 仓库不可用，未增加声望");
                return;
            }
            ChangeStanding(k, p, 5, city.name + " · " + CargoNames[kind] + " " + before + " → " + (before + added) + " · ");
        }

        private static string Threat(Actor a, Kingdom issuer, Entry e)
        {
            if (a == null || a.isRekt() || !a.hasHealth() || !a.isAlive() || a.asset == null ||
                a.kingdom == issuer || (e.Realm != null && a.kingdom == e.Realm)) return null;
            if (Civil(a.kingdom))
                return a.isWarrior() && issuer.isInWarWith(a.kingdom) ? "敌军 · " + a.getName() : null;
            switch (a.asset.id)
            {
                case "bandit": return "强盗";
                case "skeleton": return "骷髅";
                case "zombie": return "僵尸";
                case "bear": return "熊";
                case "wolf": return "狼";
                case "crocodile": return "鳄鱼";
                default: return null;
            }
        }

        private static int RangeTiles { get { return Math.Min(17, 88 / Math.Max(1, McServer.BlocksPerTile)); } }

        private static Kingdom Issuer(Entry e, long id, Actor target)
        {
            var b = e.Board;
            if (id <= 0 || id != b.Target || target == null || IsAvatar(id)) return null;
            var town = MapBox.instance.cities.get(b.TargetCity);
            if (town == null || town.isRekt()) return null;
            var k = WbAccess.Owner(town);
            if (!WorksWith(e, k) || k.id != b.TargetRealm || Threat(target, k, e) == null) return null;
            var pos = target.current_position;
            float dx = pos.x - (e.TileX + .5f), dy = pos.y - (e.TileZ + .5f);
            return dx * dx + dy * dy <= RangeTiles * RangeTiles ? k : null;
        }

        private static Actor SelectThreat(MapBox world, Entry e, Kingdom k)
        {
            var actors = WbSnapshot.LastActors;
            if (actors == null) return null;
            float nearest = RangeTiles * RangeTiles;
            Actor target = null;
            foreach (var unit in actors)
            {
                if (!unit.alive) continue;
                float dx = unit.x - (e.TileX + .5f), dy = unit.y - (e.TileZ + .5f);
                float d = dx * dx + dy * dy;
                if (d > nearest) continue;
                var a = world.units.get(unit.id);
                if (Threat(a, k, e) == null || IsAvatar(unit.id)) continue;
                nearest = d;
                target = a;
                e.Board.Target = unit.id;
            }
            return target;
        }

        private static void PostBoard(MapBox world, Entry e, City city, Kingdom home)
        {
            var p = e.Player;
            var b = e.Board;
            if (home == null || city == null || city.isRekt()) city = null;
            long local = city == null ? 0 : city.id;
            bool eligible = local != 0 && WorksWith(e, home);
            int stock = 0, goal = 0;
            int kind = eligible ? Demand(city, out stock, out goal) : 0;
            bool changed = local != b.City || b.Realm != (home == null ? 0 : home.id);
            b.City = local;
            b.Realm = home == null ? 0 : home.id;

            // Keep the same live target when the player crosses the boundary in pursuit.
            var target = b.Target == 0 ? null : world.units.get(b.Target);
            var issuer = Issuer(e, b.Target, target);
            if (issuer == null)
            {
                b.Target = 0;
                target = eligible ? SelectThreat(world, e, home) : null;
                if (target != null)
                {
                    b.TargetCity = local;
                    b.TargetRealm = home.id;
                    issuer = home;
                    changed = true;
                }
            }
            string label = target == null ? "" : Threat(target, issuer, e);
            int x = target == null ? 0 : (int)Math.Floor(target.current_position.x) - e.TileX;
            int z = target == null ? 0 : e.TileZ - (int)Math.Floor(target.current_position.y);
            if (!p.LiveView)
            {
                if (changed && (kind > 0 || target != null))
                    p.Owner.Send(p, Command.Notice, 0,
                        (kind > 0 ? city.name + " 征集" + CargoNames[kind] + " ×" + Loads[kind] + "  " : "") +
                        (target == null ? "" : issuer.name + " 悬赏 · " + label));
                return;
            }
            p.Owner.Send(p, Command.Map, 0, null, w => {
                w.Write((byte)8);
                w.Write((byte)(eligible ? 1 : 0));
                w.Write((byte)kind);
                w.Write((ushort)stock);
                w.Write((ushort)goal);
                w.Write((sbyte)Math.Max(-18, Math.Min(18, x)));
                w.Write((sbyte)Math.Max(-18, Math.Min(18, z)));
                Label(w, city == null ? "" : city.name);
                Label(w, label);
                Label(w, issuer == null ? "" : issuer.name);
            });
        }
    }
}
