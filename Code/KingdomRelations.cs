using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Position = WbMcBridge.Mc.EmbeddedPlayers.Position;
using Command = WbMcBridge.Mc.EmbeddedPlayers.Command;

namespace WbMcBridge
{
    // Runs on Unity's thread. Never send Actor/Kingdom objects to the Java worker.
    public static partial class McPlayerActor
    {
        internal static void SetJava(Position p)
        {
            lock (_lock)
            {
                Entry old;
                if (_entries.TryGetValue(p.Id, out old) && old.Player != null &&
                    (old.Player.Life != p.Life || old.Player.Dimension != p.Dimension))
                    Remove(p.Id);
                Set(p.Id, p.Name, p.X, p.Z, true);
                _entries[p.Id].Player = p;
            }
        }

        private static void MirrorVitals(Entry e)
        {
            var p = e.Player;
            var a = e.Unit;
            int hp = Math.Max(1, (int)Math.Round(a.getMaxHealth() * Math.Min(1f, p.Health)));
            if (a.getHealth() != hp) a.setHealth(hp);
            var data = WbAccess.Data(a);
            if (data != null && data.kills != p.Kills) data.kills = p.Kills;
            var stats = WbAccess.Stats(a);
            if (stats == null) return;
            float armor = Math.Min(80f, p.Armor * 4f);
            if (stats["damage"] != p.Damage) stats["damage"] = p.Damage;
            if (stats["armor"] != armor) stats["armor"] = armor;
        }

        private static Entry Current(Position p)
        {
            lock (_lock)
            {
                Entry e;
                if (!_entries.TryGetValue(p.Id, out e) || !e.Present || e.Player == null) return null;
                Position now = e.Player;
                return now.Owner == p.Owner && now.Life == p.Life && now.Alive &&
                    now.Dimension == 0 && now.Mode != 2 ? e : null;
            }
        }

        private static bool Civil(Kingdom k)
        {
            return k != null && !k.isRekt() && k.isCiv();
        }

        private static int Standing(Kingdom k, Position p)
        {
            int value;
            k.data.get("wbmc.rep." + p.Name, out value, 0);
            return value;
        }

        private static bool War(Kingdom k, Entry e)
        {
            return e.Realm != null && k != e.Realm && k.isInWarWith(e.Realm);
        }

        private const int HostileThreshold = -20;
        private const int CompensationGain = 25;

        private static void ChangeStanding(Kingdom k, Position p, int delta, string prefix = "", bool compensation = false)
        {
            int before = Standing(k, p);
            int after = Math.Max(-100, Math.Min(100, before + delta));
            if (after == before && prefix.Length == 0) return;
            k.data.set("wbmc.rep." + p.Name, after);
            if (compensation)
            {
                // The threshold itself is still hostile.
                string status = after > HostileThreshold ? "已解除敌对" :
                    "还需 " + ((HostileThreshold - after) / CompensationGain + 1) + " 笔赔款";
                p.Owner.Send(p, Command.Notice, 0, k.name + " · 赔款到账 · 声望 " + before + " → " + after + " · " + status);
                return;
            }
            p.Owner.Send(p, Command.Notice, 0, prefix + k.name + " · 声望 " + after + " (" +
                (after > before ? "+" : "") + (after - before) + ")");
        }

        internal static void Paid(Position p, long kingdom, bool compensation)
        {
            bool eligible = p.Mode == 0 || (p.Mode == 1 && compensation);
            if (!eligible) return;
            var e = Current(p);
            if (e == null) return;
            var k = MapBox.instance.kingdoms.get(kingdom);
            if (!Civil(k)) return;
            ChangeStanding(k, p, compensation ? CompensationGain : 2, compensation: compensation);
            if (compensation) e.NextHud = 0;
        }

        private static Actor Nearby(MapBox world, Entry e, long id)
        {
            var a = world.units.get(id);
            return a != null && !a.isRekt() && a.hasHealth() &&
                !IsAvatar(id) && WithinReach(e.ConnId, a) ? a : null;
        }

        internal static void Interact(Position p, long id, bool use)
        {
            var e = Current(p);
            if (e == null || e.Unit == null || e.Unit.isRekt()) return;
            var target = Nearby(MapBox.instance, e, id);
            if (target == null) return;
            if (use) { Trade(e, target, id, true); return; }
            var k = target.kingdom;
            bool soldier = target.isWarrior();
            var sponsor = Issuer(e, id, target);
            int hp = target.getHealth();
            if (!WbAccess.GetHit(target, p.Damage, e.Unit) || target.getHealth() >= hp) return;
            bool dead = !target.hasHealth() || !target.isAlive();
            if (dead)
            {
                if (sponsor != null)
                {
                    e.Board.Target = 0;
                    ChangeStanding(sponsor, p, 4);
                }
                p.Owner.Send(p, Command.Kill, 0, sponsor == null ? null :
                    sponsor.name + " · 悬赏完成  +3 绿宝石  +4 声望");
            }
            if (!Civil(k) || k == e.Realm) return;
            ChangeStanding(k, p, dead ? (soldier ? -10 : -25) : -5);
            if (!dead || !soldier || !k.hasEnemies()) return;
            using (var foes = k.getEnemiesKingdoms())
                foreach (var foe in foes)
                    if (Civil(foe) && foe != e.Realm) ChangeStanding(foe, p, 8);
        }

        private static void Trade(Entry e, Actor a, long id, bool open)
        {
            if (a == null || a.isBaby() || a.asset == null || !EntityMap.IsHuman(a.asset.id)) return;
            var p = e.Player;
            var k = a.kingdom;
            if (!Civil(k) || k == e.Realm) return;
            if (War(k, e))
            {
                if (open) p.Owner.Send(p, Command.Notice, 0, k.name + " · 交战期间拒绝交易");
                return;
            }
            int rep = Standing(k, p);
            int tier = rep <= HostileThreshold ? -1 : rep >= 20 ? 1 : 0;
            int role = EntityMap.VillagerProfessionFor(id, a.citizen_job?.id);
            int order = Quote(e, a, k, open);
            string title = open ? (order > 0 ? a.city.name + " · 征集" + CargoNames[order] :
                k.name + " · " + (tier < 0 ? "赔款" : a.getName()) + " (" + rep + ")") : null;
            var command = order > 0 ? (open ? Command.Supply : Command.RenewSupply)
                                    : (open ? Command.Trade : Command.Renew);
            p.Owner.Send(p, command, id, title, w => {
                w.Write(id);
                w.Write((long)k.id);
                w.Write(role);
                w.Write(tier);
                if (order > 0)
                {
                    w.Write((byte)order);
                    w.Write(e.Board.Ticket);
                }
            });
        }

        private static void UpdateKingdom(MapBox world, Entry e, WorldTile tile)
        {
            var p = e.Player;
            long now = WbClock.Ms;
            if (p.Merchant > 0 && now >= e.NextShop)
            {
                e.NextShop = now + 350;
                Trade(e, Nearby(world, e, p.Merchant), p.Merchant, false);
            }
            if (now >= e.NextHud)
            {
                e.NextHud = now + 500;
                TerritoryMap(world, e, tile);
            }
            if (p.Mode != 0 || now < e.NextGuard) return;
            e.NextGuard = now + 1000;
            var actors = WbSnapshot.LastActors;
            if (actors == null || WbAccess.IsPaused(world)) return;
            float range = 10f / McServer.BlocksPerTile + 1f;
            float best = range * range;
            Actor guard = null;
            foreach (var unit in actors)
            {
                float dx = unit.x - (e.TileX + 0.5f), dy = unit.y - (e.TileZ + 0.5f);
                float distance = dx * dx + dy * dy;
                if (!unit.alive || distance > best) continue;
                var a = world.units.get(unit.id);
                if (a == null || a.isRekt() || !a.hasHealth() || !Civil(a.kingdom) || !a.isWarrior()) continue;
                if (a.kingdom == e.Realm || !(Standing(a.kingdom, p) <= HostileThreshold || War(a.kingdom, e))) continue;
                guard = a;
                best = distance;
            }
            if (guard == null) return;
            float damage = Math.Max(2f, Math.Min(8f, (WbAccess.Stats(guard)?["damage"] ?? 10f) / 5f));
            p.Owner.Send(p, Command.Guard, WbAccess.Data(guard).id, guard.kingdom.name + " · " +
                guard.getName() + " 发动攻击", w => w.Write(damage));
        }

        private static int Relation(Kingdom k, Entry e, int rep)
        {
            return War(k, e) ? 3 : rep <= HostileThreshold ? 2 : rep >= 20 ? 1 : 0;
        }

        private static void Label(BinaryWriter w, string text)
        {
            text = text ?? "";
            int length = Math.Min(18, text.Length);
            if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
            byte[] encoded = Encoding.UTF8.GetBytes(text.Substring(0, length));
            w.Write((byte)encoded.Length);
            w.Write(encoded);
        }

        // wbmc:view 7. North is +Y in WorldBox. Even 12 full records fit in the 4102 byte view channel.
        private static void TerritoryMap(MapBox world, Entry e, WorldTile tile)
        {
            var p = e.Player;
            var home = tile.zone == null ? null : WbAccess.Owner(tile.zone_city);
            if (!Civil(home)) home = null;
            long id = home == null ? 0 : home.id;
            if (e.Territory != id)
            {
                e.Territory = id;
                string title = "无主之地";
                if (home != null)
                {
                    int rep = Standing(home, p);
                    int state = Relation(home, e, rep);
                    title = home.name + " · 声望 " + rep + (state == 3 ? " · 交战" : state == 2 ? " · 敌对" : state == 1 ? " · 友好" : "");
                }
                p.Owner.Send(p, Command.Notice, 0, title);
            }
            PostBoard(world, e, tile.zone == null ? null : tile.zone_city, home);
            if (!p.LiveView) return;

            const int size = 37;
            var cells = new byte[size * size];
            var realms = new List<Kingdom>(12);
            var owners = new Dictionary<City, Kingdom>();
            if (home != null) realms.Add(home);
            int index = 0;
            for (int y = e.TileZ + size / 2; y >= e.TileZ - size / 2; y--)
                for (int x = e.TileX - size / 2; x <= e.TileX + size / 2; x++, index++)
                {
                    if (x < 0 || y < 0 || x >= MapBox.width || y >= MapBox.height) { cells[index] = 254; continue; }
                    var t = world.GetTile(x, y);
                    if (t == null) continue;
                    var city = t.zone == null ? null : t.zone_city;
                    if (city == null) { cells[index] = t.is_liquid ? (byte)255 : (byte)0; continue; }
                    Kingdom k;
                    if (!owners.TryGetValue(city, out k))
                    {
                        k = WbAccess.Owner(city);
                        if (!Civil(k)) k = null;
                        owners.Add(city, k);
                    }
                    if (k == null) continue;
                    int slot = realms.IndexOf(k);
                    if (slot < 0 && realms.Count < 12) { slot = realms.Count; realms.Add(k); }
                    cells[index] = (byte)(slot < 0 ? 253 : slot + 1);
                }
            p.Owner.Send(p, Command.Map, 0, null, w => {
                w.Write((byte)7);
                w.Write((byte)realms.Count);
                w.Write(cells);
                foreach (var k in realms)
                {
                    var c = k.getColor().getColorMain32();
                    int rep = Standing(k, p);
                    w.Write((long)k.id);
                    w.Write((c.r << 16) | (c.g << 8) | c.b);
                    w.Write((sbyte)rep);
                    w.Write((byte)(Relation(k, e, rep) | (k.hasEnemies() ? 4 : 0)));
                    w.Write(k.countUnits());
                    w.Write(k.countCities());
                    Label(w, k.name);
                    Label(w, k.king.isRekt() ? null : k.king.getName());
                    Label(w, k.capital.isRekt() ? null : k.capital.name);
                }
            });
        }
    }
}
