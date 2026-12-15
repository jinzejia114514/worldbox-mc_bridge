using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace WbMcBridge
{
    /// <summary>
    /// 脏格子收集器。
    ///
    /// WorldBox 自己每次改一格都会调 <c>MapBox.setTileDirty(WorldTile)</c>
    /// （<c>WorldTile.setTileType</c> / <c>setTopTileType</c> / <c>freeze</c> / <c>removeTrees</c>
    /// 都走这里），所以我们只需要在这个方法上加一个 postfix，
    /// 就能拿到**精确到格子**的改动列表，不用每帧扫全图。
    /// </summary>
    public static class DirtyTiles
    {
        private const string HarmonyId = "yg.worldbox.mcbridge.dirty";

        /// <summary>脏格子太多就直接标记“全脏”，走整图重扫</summary>
        private const int Cap = 200000;

        private static readonly HashSet<int> _set = new HashSet<int>();
        private static readonly object _lock = new object();
        private static bool _all;

        /// <summary>钩子是否装上；装不上就退化成“每帧全图重扫”</summary>
        public static bool Ready { get; private set; }

        public static bool Install()
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(MapBox), "setTileDirty", new[] { typeof(WorldTile) });
                if (target == null)
                {
                    Main.Log("[dirty] MapBox.setTileDirty not found, falling back to full rescan");
                    return false;
                }
                MethodInfo postfix = AccessTools.Method(typeof(DirtyTiles), "Postfix", new[] { typeof(WorldTile) });
                var harmony = new Harmony(HarmonyId);
                harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                Ready = true;
                Main.Log("[dirty] hooked MapBox.setTileDirty -> incremental terrain updates");
                return true;
            }
            catch (Exception e)
            {
                Main.Log("[dirty] hook failed, falling back to full rescan: " + e);
                return false;
            }
        }

        public static void Uninstall()
        {
            try
            {
                new Harmony(HarmonyId).UnpatchSelf();
            }
            catch (Exception e)
            {
                Main.Log("[dirty] unpatch failed: " + e.Message);
            }
            Ready = false;
        }

        /// <summary>Harmony postfix：原方法签名 setTileDirty(WorldTile pTile)</summary>
        public static void Postfix(WorldTile __0)
        {
            if (__0 == null)
            {
                return;
            }
            Mark(__0.x, __0.y);
        }

        public static void Mark(int x, int y)
        {
            if (x < 0 || y < 0 || x > 0xFFFF || y > 0xFFFF)
            {
                return;
            }
            int key = (y << 16) | x;
            lock (_lock)
            {
                if (_all)
                {
                    return;
                }
                if (_set.Add(key) && _set.Count > Cap)
                {
                    _all = true;
                    _set.Clear();
                }
            }
        }

        public static void MarkAll()
        {
            lock (_lock)
            {
                _all = true;
                _set.Clear();
            }
        }

        /// <summary>
        /// 取走当前脏格子（清空）。返回增加的数量。
        /// <paramref name="allDirty"/> 为 true 表示“整图都脏”，此时 items 无意义。
        /// </summary>
        public static int Take(List<int> items, out bool allDirty)
        {
            lock (_lock)
            {
                allDirty = _all;
                _all = false;
                if (allDirty)
                {
                    _set.Clear();
                    return 0;
                }
                if (_set.Count == 0)
                {
                    return 0;
                }
                items.AddRange(_set);
                int n = _set.Count;
                _set.Clear();
                return n;
            }
        }
    }
}
