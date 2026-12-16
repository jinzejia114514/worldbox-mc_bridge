using System;
using System.Collections.Generic;
using System.Reflection;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// WorldBox 719 城镇读取适配。只在 Unity 主线程调用；每次调用都读当前 MapBox/City/Actor/Building，
    /// 不持有实体引用、菜单、队列、档案或任何可写状态，也不写盘、不启动进程。
    ///
    /// 运行时 Assembly-CSharp 未必是 publicized 版本（见 WbAccess 说明），所以这里直接访问的成员
    /// 都使用真实程序集公开的 API；仅 Building.asset / Building.tiles 这两个 internal 字段走反射缓存。
    /// 所有方法在世界为 null、异步加载中或对象已失效时返回 false + 稳定错误码，不向外抛异常。
    /// 城市/居民/建筑是否仍适合交互、距离和背包容量由集成层在调用前按自己的交互状态再校验。
    /// </summary>
    internal static class RpgTownWorld
    {
        /// <summary>FindNearbyBandit 默认最多扫描的世界单位数（按世界单位列表顺序，防止大地图全量扫描）。</summary>
        public const int BanditCandidateBudget = 4096;

        /// <summary>FindGiver / FindMerchant 默认最多扫描的本城居民条目数。</summary>
        public const int ResidentCandidateBudget = 1024;

        private static readonly BindingFlags InstanceAny = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Random CityPicker = new Random();

        // 两者在 WorldBox 719 Building 中都是 internal，运行时代码不能直接点；反射只读安全字段。
        private static readonly FieldInfo BuildingAssetField = typeof(Building).GetField("asset", InstanceAny);
        private static readonly FieldInfo BuildingTilesField = typeof(Building).GetField("tiles", InstanceAny);

        /// <summary>
        /// 按稳定城市 ID 取当前加载世界中的真实城市。错误码：world_unavailable / world_loading /
        /// world_adapter_error / city_id_invalid / city_not_found / city_dead / city_empty / city_invalid。
        /// </summary>
        public static bool TryGetCity(long cityId, out City city, out string error)
        {
            city = null;
            error = "";
            MapBox world;
            if (!TryGetReadyWorld(out world, out error))
            {
                return false;
            }

            if (cityId <= 0)
            {
                error = "city_id_invalid";
                return false;
            }

            try
            {
                City found = world.cities.get(cityId);
                if (found == null)
                {
                    error = "city_not_found";
                    return false;
                }

                if (!found.isAlive())
                {
                    error = "city_dead";
                    return false;
                }

                if (found.data == null || found.data.id != cityId)
                {
                    error = "city_invalid";
                    return false;
                }

                if (!found.hasZones())
                {
                    error = "city_empty";
                    return false;
                }

                if (!found.hasKingdom())
                {
                    error = "city_invalid";
                    return false;
                }

                city = found;
                return true;
            }
            catch (Exception)
            {
                error = "world_adapter_error";
                city = null;
                return false;
            }
        }

        /// <summary>
        /// 未配置 CityId 时，从当前加载世界的有效城市里随机选一座。
        /// 有效城市与 TryGetCity 同标准（存活、有辖区/王国、数据 ID 有效）；只读主线程对象。
        /// </summary>
        public static bool TryPickRandomCity(out City city, out long cityId, out string error)
        {
            city = null;
            cityId = 0;
            error = "";
            MapBox world;
            if (!TryGetReadyWorld(out world, out error))
            {
                return false;
            }

            try
            {
                List<City> eligible = null;
                foreach (City candidate in world.cities)
                {
                    if (candidate == null || candidate.data == null || candidate.data.id <= 0)
                    {
                        continue;
                    }

                    City verified;
                    string ignored;
                    if (!TryGetCity(candidate.data.id, out verified, out ignored) || verified == null)
                    {
                        continue;
                    }

                    if (eligible == null) eligible = new List<City>();
                    eligible.Add(verified);
                }

                if (eligible == null || eligible.Count == 0)
                {
                    error = "当前世界还没有可用城市";
                    return false;
                }

                city = eligible[CityPicker.Next(eligible.Count)];
                cityId = city.data.id;
                return true;
            }
            catch (Exception)
            {
                city = null;
                cityId = 0;
                error = "world_adapter_error";
                return false;
            }
        }

        /// <summary>
        /// 取城市本体锚格：优先存活的 type_bonfire 主格，否则 City.getTile(true) 按原版优先级选出的建筑格。
        /// 这是 WorldBox 格坐标（不是 MC 方块坐标）。失败时 tx/ty 为 -1。
        /// </summary>
        public static bool TryGetCityTile(City city, out int tileX, out int tileY)
        {
            string error;
            return TryGetCityTile(city, out tileX, out tileY, out error);
        }

        /// <summary>带错误码版本的 TryGetCityTile。</summary>
        public static bool TryGetCityTile(City city, out int tileX, out int tileY, out string error)
        {
            tileX = -1;
            tileY = -1;
            error = "";
            if (!TryValidateCity(city, out error))
            {
                return false;
            }

            try
            {
                WorldTile anchor = city.getTile(true);
                if (anchor == null)
                {
                    error = "city_tile_missing";
                    return false;
                }

                if (anchor.x < 0 || anchor.y < 0 || anchor.x >= MapBox.width || anchor.y >= MapBox.height)
                {
                    error = "city_tile_out_of_bounds";
                    return false;
                }

                tileX = anchor.x;
                tileY = anchor.y;
                return true;
            }
            catch (Exception)
            {
                error = "world_adapter_error";
                tileX = -1;
                tileY = -1;
                return false;
            }
        }

        /// <summary>
        /// 为任务模板找一名当前可用的委托人候选：成年、存活、成年非婴儿、当前世界本城居民（actor.city == city）、
        /// 资产 civ 标志为真、物种满足 RpgTownRules 模板的 AllowedGiverSpecies；优先离城市锚格最近者，再按 actor.id 稳定排序。
        /// 不固定居民，也不写角色绑定；原绑定居民失效后运行时重新调用即可。excluded 可用于避开商人/其他角色。
        /// </summary>
        public static bool FindGiver(City city, string templateId, out Actor actor, out string error)
        {
            return FindGiver(city, templateId, null, out actor, out error);
        }

        /// <summary>FindGiver 的带排除版本；结果与排除对象不同。</summary>
        public static bool FindGiver(City city, string templateId, Actor excluded, out Actor actor, out string error)
        {
            actor = null;
            error = "";
            if (!TryValidateCity(city, out error))
            {
                return false;
            }

            RpgTownRules.QuestDefinition template;
            if (!RpgTownRules.TryGetQuestTemplate(templateId, out template))
            {
                error = "template_unknown";
                return false;
            }

            return FindResident(city, templateId, true, excluded, out actor, out error);
        }

        /// <summary>
        /// 为商人找一名当前可用的成年本城居民。只接受 RpgTownRules.TownSpecies 四个经典文明；
        /// 不固定居民，角色键与当前绑定由运行时保存。这里不要求特定职业，WorldBox 没有商人职业。
        /// </summary>
        public static bool FindMerchant(City city, out Actor actor, out string error)
        {
            return FindMerchant(city, null, out actor, out error);
        }

        /// <summary>FindMerchant 的带排除版本，可传入当前委托人避免同一居民兼任。</summary>
        public static bool FindMerchant(City city, Actor excluded, out Actor actor, out string error)
        {
            actor = null;
            error = "";
            if (!TryValidateCity(city, out error))
            {
                return false;
            }

            return FindResident(city, "", false, excluded, out actor, out error);
        }

        /// <summary>
        /// 在本城已登记建筑中找一个存活的真实哨塔：City.buildings 内、建筑存活且 isUsable、
        /// 未在施工、current_tile 仍是当前世界同一格、current_tile.zone.city == city，
        /// asset.id 属于 RpgTownRules.WatchTowerAssetIds 且 asset.type == "type_watch_tower"。
        /// 返回哨塔建筑主格（current_tile.x/y，WorldBox 格坐标）。多座时取离城市锚格最近者，再按建筑 id。
        /// </summary>
        public static bool TryFindWatchTower(City city, out int tileX, out int tileY, out string error)
        {
            tileX = -1;
            tileY = -1;
            error = "";
            if (!TryValidateCity(city, out error))
            {
                return false;
            }

            try
            {
                int anchorX;
                int anchorY;
                string anchorError;
                bool hasAnchor = TryGetCityTile(city, out anchorX, out anchorY, out anchorError);
                List<Building> buildings = city.buildings;
                if (buildings == null)
                {
                    error = "city_buildings_unavailable";
                    return false;
                }

                MapBox world = MapBox.instance;
                if (world == null)
                {
                    error = "world_unavailable";
                    return false;
                }

                Building best = null;
                long bestDistance = long.MaxValue;
                long bestId = long.MaxValue;
                for (int i = 0; i < buildings.Count; i++)
                {
                    Building building = buildings[i];
                    if (building == null || !building.isAlive() || !building.isUsable() || building.isUnderConstruction())
                    {
                        continue;
                    }

                    WorldTile tile = building.current_tile;
                    if (tile == null || tile.zone == null)
                    {
                        continue;
                    }

                    if (!object.ReferenceEquals(tile.zone.city, city))
                    {
                        continue;
                    }

                    if (tile.x < 0 || tile.y < 0 || tile.x >= MapBox.width || tile.y >= MapBox.height)
                    {
                        continue;
                    }

                    WorldTile liveTile = world.GetTile(tile.x, tile.y);
                    if (!object.ReferenceEquals(liveTile, tile))
                    {
                        continue;
                    }

                    BuildingAsset asset = GetBuildingAsset(building);
                    if (asset == null || string.IsNullOrEmpty(asset.id))
                    {
                        continue;
                    }

                    if (!RpgTownRules.IsWatchTowerAsset(asset.id))
                    {
                        continue;
                    }

                    if (!string.Equals(asset.type, RpgTownRules.WatchTowerBuildingType, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    long distance = 0L;
                    if (hasAnchor)
                    {
                        long dx = (long)tile.x - anchorX;
                        long dy = (long)tile.y - anchorY;
                        distance = dx * dx + dy * dy;
                    }

                    long id = building.id;
                    if (best == null || distance < bestDistance || (distance == bestDistance && id < bestId))
                    {
                        best = building;
                        bestDistance = distance;
                        bestId = id;
                    }
                }

                if (best == null)
                {
                    error = "watch_tower_not_found";
                    return false;
                }

                tileX = best.current_tile.x;
                tileY = best.current_tile.y;
                return true;
            }
            catch (Exception)
            {
                error = "world_adapter_error";
                tileX = -1;
                tileY = -1;
                return false;
            }
        }

        /// <summary>
        /// 在指定 WorldBox 格中心、欧氏半径 radiusTiles（WorldBox 格，不是 MC 方块）内找最近的存活真实 bandit。
        /// 只认 actor.asset.id 精确等于 "bandit" 的单位；其他物种、尸体、无格单位跳过。
        /// 默认最多扫描 BanditCandidateBudget 个世界单位；另提供 candidateBudget 重载供调用方限制预算。
        /// 距离按 current_tile 整数格坐标平方和计算；同距离按 actor.id 取小。
        /// </summary>
        public static bool FindNearbyBandit(int tileX, int tileY, float radiusTiles, out Actor actor, out string error)
        {
            return FindNearbyBandit(tileX, tileY, radiusTiles, BanditCandidateBudget, out actor, out error);
        }

        /// <summary>带候选扫描预算的 FindNearbyBandit。</summary>
        public static bool FindNearbyBandit(
            int tileX,
            int tileY,
            float radiusTiles,
            int candidateBudget,
            out Actor actor,
            out string error)
        {
            actor = null;
            error = "";
            if (float.IsNaN(radiusTiles) || float.IsInfinity(radiusTiles) || radiusTiles <= 0f)
            {
                error = "radius_invalid";
                return false;
            }

            if (candidateBudget <= 0)
            {
                error = "budget_invalid";
                return false;
            }

            WorldTile center;
            if (!TryGetTile(tileX, tileY, out center, out error))
            {
                return false;
            }

            MapBox world;
            if (!TryGetReadyWorld(out world, out error))
            {
                return false;
            }

            try
            {
                List<Actor> units = world.units.getSimpleList();
                if (units == null)
                {
                    error = "units_unavailable";
                    return false;
                }

                int limit = units.Count < candidateBudget ? units.Count : candidateBudget;
                double radiusSquared = (double)radiusTiles * (double)radiusTiles;
                Actor best = null;
                long bestDistance = long.MaxValue;
                long bestId = long.MaxValue;
                for (int i = 0; i < limit; i++)
                {
                    Actor candidate = units[i];
                    if (candidate == null || !candidate.isAlive())
                    {
                        continue;
                    }

                    ActorAsset asset = candidate.asset;
                    if (asset == null || !RpgTownRules.IsBanditTargetAsset(asset.id))
                    {
                        continue;
                    }

                    WorldTile at = candidate.current_tile;
                    if (at == null)
                    {
                        continue;
                    }

                    long dx = (long)at.x - tileX;
                    long dy = (long)at.y - tileY;
                    long distance = dx * dx + dy * dy;
                    if ((double)distance > radiusSquared)
                    {
                        continue;
                    }

                    long id = candidate.id;
                    if (best == null || distance < bestDistance || (distance == bestDistance && id < bestId))
                    {
                        best = candidate;
                        bestDistance = distance;
                        bestId = id;
                    }
                }

                if (best == null)
                {
                    error = "bandit_not_found";
                    return false;
                }

                actor = best;
                return true;
            }
            catch (Exception)
            {
                error = "world_adapter_error";
                actor = null;
                return false;
            }
        }

        /// <summary>
        /// 核对指定 WorldBox 格上是否有可采集的真实地物/资源建筑：读 tile.building（本体占格索引字段），
        /// 再以反射读取的 building.tiles.Contains(tile) 确认该格确属这栋建筑（不按渲染材质或 z/4 猜归属），
        /// 并要求建筑存活、isUsable、未施工、asset 可读。
        /// 返回真实 building 与 asset.id；哪些 assetId 允许采集/对应什么产物由调用方的采集点配置表决定。
        /// 错误码：tile_* / no_building / building_dead / building_unusable / building_tiles_unavailable /
        /// building_tile_mismatch / building_asset_unavailable / world_adapter_error。
        /// </summary>
        public static bool TryGetResourceBuildingAt(
            int tileX,
            int tileY,
            out Building building,
            out string assetId,
            out string error)
        {
            building = null;
            assetId = "";
            error = "";
            WorldTile tile;
            if (!TryGetTile(tileX, tileY, out tile, out error))
            {
                return false;
            }

            try
            {
                Building found = tile.building;
                if (found == null)
                {
                    error = "no_building";
                    return false;
                }

                if (!found.isAlive())
                {
                    error = "building_dead";
                    return false;
                }

                if (!found.isUsable() || found.isUnderConstruction())
                {
                    error = "building_unusable";
                    return false;
                }

                if (BuildingTilesField == null)
                {
                    error = "building_tiles_unavailable";
                    return false;
                }

                List<WorldTile> tiles = BuildingTilesField.GetValue(found) as List<WorldTile>;
                if (tiles == null)
                {
                    error = "building_tiles_unavailable";
                    return false;
                }

                if (!tiles.Contains(tile))
                {
                    error = "building_tile_mismatch";
                    return false;
                }

                BuildingAsset asset = GetBuildingAsset(found);
                if (asset == null || string.IsNullOrEmpty(asset.id))
                {
                    error = "building_asset_unavailable";
                    return false;
                }

                building = found;
                assetId = asset.id;
                return true;
            }
            catch (Exception)
            {
                error = "world_adapter_error";
                building = null;
                assetId = "";
                return false;
            }
        }

        /// <summary>
        /// 以 WorldBox 当前世界读取任意合法格（只读，带边界和加载状态检查）。
        /// 错误码：world_* / tile_out_of_bounds / tile_missing / tile_mismatch。
        /// </summary>
        public static bool TryGetTile(int tileX, int tileY, out WorldTile tile, out string error)
        {
            tile = null;
            error = "";
            MapBox world;
            if (!TryGetReadyWorld(out world, out error))
            {
                return false;
            }

            try
            {
                if (tileX < 0 || tileY < 0 || tileX >= MapBox.width || tileY >= MapBox.height)
                {
                    error = "tile_out_of_bounds";
                    return false;
                }

                WorldTile found = world.GetTile(tileX, tileY);
                if (found == null)
                {
                    error = "tile_missing";
                    return false;
                }

                if (found.x != tileX || found.y != tileY)
                {
                    error = "tile_mismatch";
                    return false;
                }

                tile = found;
                return true;
            }
            catch (Exception)
            {
                error = "world_adapter_error";
                tile = null;
                return false;
            }
        }

        /// <summary>
        /// 粗查配置营地锚格是否为陆地空位：格存在、TileType 非液体/海洋/岩浆/block/mountains、
        /// 是 ground 地形且 tile.building 为空。它只核对 WorldBox 本体信息，不替代 MC 投影的脚下支撑/
        /// 头顶空间/遮挡检查；若要使用城市篝火锚点，请用 TryGetCityTile 并在周围另选安全格。
        /// 错误码：tile_* / tile_type_missing / camp_tile_unsafe / camp_tile_occupied / world_adapter_error。
        /// </summary>
        public static bool TryValidateCampTile(int tileX, int tileY, out string error)
        {
            error = "";
            WorldTile tile;
            if (!TryGetTile(tileX, tileY, out tile, out error))
            {
                return false;
            }

            try
            {
                TileTypeBase type = tile.Type;
                if (type == null)
                {
                    error = "tile_type_missing";
                    return false;
                }

                if (type.liquid || type.ocean || type.lava || type.block || type.mountains || !type.ground)
                {
                    error = "camp_tile_unsafe";
                    return false;
                }

                if (tile.building != null)
                {
                    error = "camp_tile_occupied";
                    return false;
                }

                return true;
            }
            catch (Exception)
            {
                error = "world_adapter_error";
                return false;
            }
        }

        /// <summary>
        /// 通用的存活成年城市居民判断：成年非婴儿、civ 资产、有格、属于存活城市；不限制四经典物种。
        /// 不访问世界管理器，不抛异常；只用于运行时快速复核 Actor 自身状态。
        /// </summary>
        public static bool IsAliveCitizen(Actor actor)
        {
            try
            {
                if (actor == null || !actor.isAlive() || !actor.isAdult() || actor.isBaby())
                {
                    return false;
                }

                ActorAsset asset = actor.asset;
                if (asset == null || !asset.civ)
                {
                    return false;
                }

                if (actor.current_tile == null)
                {
                    return false;
                }

                City city = actor.city;
                if (city == null || !city.isAlive() || city.data == null)
                {
                    return false;
                }

                return object.ReferenceEquals(actor.getCity(), city);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 复核指定城市居民：在 IsAliveCitizen 基础上要求 actor.city == city，且 city 仍是当前世界管理器里
        /// 同一 id 的同一存活对象、属于当前加载世界。城市切换/重载后的旧引用返回 false。
        /// </summary>
        public static bool IsAliveCitizen(Actor actor, City city)
        {
            if (city == null || !IsAliveCitizen(actor))
            {
                return false;
            }

            try
            {
                if (!object.ReferenceEquals(actor.city, city) || !city.isAlive())
                {
                    return false;
                }

                if (city.data == null || city.data.id <= 0)
                {
                    return false;
                }

                MapBox world;
                string error;
                if (!TryGetReadyWorld(out world, out error))
                {
                    return false;
                }

                City current = world.cities.get(city.data.id);
                return object.ReferenceEquals(current, city);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>复核任务委托人：成年存活本城居民且仍满足该模板的物种条件。</summary>
        public static bool IsAliveGiver(Actor actor, City city, string templateId)
        {
            if (!IsAliveCitizen(actor, city))
            {
                return false;
            }

            try
            {
                RpgTownRules.QuestDefinition template;
                if (!RpgTownRules.TryGetQuestTemplate(templateId, out template))
                {
                    return false;
                }

                ActorAsset asset = actor.asset;
                return asset != null && RpgTownRules.IsGiverSpeciesAllowed(templateId, asset.id);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>复核商人：成年存活本城居民且属于 RpgTownRules.TownSpecies 四经典文明。</summary>
        public static bool IsAliveMerchant(Actor actor, City city)
        {
            if (!IsAliveCitizen(actor, city))
            {
                return false;
            }

            try
            {
                ActorAsset asset = actor.asset;
                return asset != null && RpgTownRules.IsTownSpecies(asset.id);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool TryValidateCity(City city, out string error)
        {
            error = "";
            MapBox world;
            if (!TryGetReadyWorld(out world, out error))
            {
                return false;
            }

            if (city == null)
            {
                error = "city_missing";
                return false;
            }

            try
            {
                if (!city.isAlive())
                {
                    error = "city_dead";
                    return false;
                }

                if (city.data == null || city.data.id <= 0)
                {
                    error = "city_invalid";
                    return false;
                }

                City current = world.cities.get(city.data.id);
                if (!object.ReferenceEquals(current, city))
                {
                    error = "city_stale";
                    return false;
                }

                if (!city.hasZones() || !city.hasKingdom())
                {
                    error = "city_invalid";
                    return false;
                }

                return true;
            }
            catch (Exception)
            {
                error = "world_adapter_error";
                return false;
            }
        }

        private static bool TryGetReadyWorld(out MapBox world, out string error)
        {
            world = null;
            error = "";
            try
            {
                if (SmoothLoader.isLoading())
                {
                    error = "world_loading";
                    return false;
                }

                MapBox instance = MapBox.instance;
                if (instance == null)
                {
                    error = "world_unavailable";
                    return false;
                }

                if (MapBox.width <= 0 || MapBox.height <= 0)
                {
                    error = "world_loading";
                    return false;
                }

                if (instance.cities == null || instance.units == null || instance.buildings == null)
                {
                    error = "world_loading";
                    return false;
                }

                world = instance;
                return true;
            }
            catch (Exception)
            {
                error = "world_adapter_error";
                world = null;
                return false;
            }
        }

        private static bool FindResident(
            City city,
            string templateId,
            bool useTemplateSpecies,
            Actor excluded,
            out Actor actor,
            out string error)
        {
            actor = null;
            error = "";
            try
            {
                int anchorX;
                int anchorY;
                string anchorError;
                bool hasAnchor = TryGetCityTile(city, out anchorX, out anchorY, out anchorError);
                List<Actor> units = city.units;
                if (units == null)
                {
                    error = "city_units_unavailable";
                    return false;
                }

                int limit = units.Count < ResidentCandidateBudget ? units.Count : ResidentCandidateBudget;
                Actor best = null;
                long bestDistance = long.MaxValue;
                long bestId = long.MaxValue;
                for (int i = 0; i < limit; i++)
                {
                    Actor candidate = units[i];
                    if (!IsEligibleResident(candidate, city))
                    {
                        continue;
                    }

                    if (excluded != null && object.ReferenceEquals(candidate, excluded))
                    {
                        continue;
                    }

                    if (useTemplateSpecies)
                    {
                        if (!RpgTownRules.IsGiverSpeciesAllowed(templateId, candidate.asset.id))
                        {
                            continue;
                        }
                    }
                    else
                    {
                        if (!RpgTownRules.IsTownSpecies(candidate.asset.id))
                        {
                            continue;
                        }
                    }

                    long distance = 0L;
                    if (hasAnchor)
                    {
                        long dx = (long)candidate.current_tile.x - anchorX;
                        long dy = (long)candidate.current_tile.y - anchorY;
                        distance = dx * dx + dy * dy;
                    }

                    long id = candidate.id;
                    if (best == null || distance < bestDistance || (distance == bestDistance && id < bestId))
                    {
                        best = candidate;
                        bestDistance = distance;
                        bestId = id;
                    }
                }

                if (best == null)
                {
                    error = useTemplateSpecies ? "giver_not_found" : "merchant_not_found";
                    return false;
                }

                actor = best;
                return true;
            }
            catch (Exception)
            {
                actor = null;
                error = "world_adapter_error";
                return false;
            }
        }

        private static bool IsEligibleResident(Actor candidate, City city)
        {
            if (candidate == null || !candidate.isAlive() || !candidate.isAdult() || candidate.isBaby())
            {
                return false;
            }

            ActorAsset asset = candidate.asset;
            if (asset == null || !asset.civ)
            {
                return false;
            }

            if (!object.ReferenceEquals(candidate.city, city))
            {
                return false;
            }

            if (candidate.current_tile == null)
            {
                return false;
            }

            return object.ReferenceEquals(candidate.getCity(), city);
        }

        private static BuildingAsset GetBuildingAsset(Building building)
        {
            if (building == null || BuildingAssetField == null)
            {
                return null;
            }

            try
            {
                return BuildingAssetField.GetValue(building) as BuildingAsset;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
