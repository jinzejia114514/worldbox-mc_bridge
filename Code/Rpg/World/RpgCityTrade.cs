using System;

namespace WbMcBridge.Rpg
{
    // 这是一次报价，不是仓库副本。所有交易在 Unity 主线程排队，档案保存期间城市照常运转。
    // 落盘后才复核库存并同步交换，失败时由调用方保留原档案并排入补偿快照。
    internal sealed class RpgCityTrade
    {
        private readonly long _epoch, _cityId;
        private readonly WeakReference _city;
        private readonly string _give, _receive;
        private readonly int _giveCount, _receiveCount;

        private RpgCityTrade(City city, RpgTownRules.ShopOffer offer, string resource)
        {
            _epoch = RpgRuntime.CurrentWorldEpoch;
            _cityId = city.data.id;
            _city = new WeakReference(city);
            _give = offer.MerchantSells ? resource : "gold";
            _giveCount = offer.MerchantSells ? 1 : offer.UnitPrice;
            _receive = offer.MerchantSells ? "gold" : resource;
            _receiveCount = offer.MerchantSells ? offer.UnitPrice : 1;
        }

        private static string ResourceFor(string key)
        {
            switch (key)
            {
                case RpgTownRules.ItemBread: return "bread";
                case RpgTownRules.ItemWood: return "wood";
                case RpgTownRules.ItemStone: return "stone";
                case RpgTownRules.ItemOre: return "common_metals";
                case RpgTownRules.ItemBone: return "bones";
                case RpgTownRules.ItemRedstone: return "adamantine";
                case RpgTownRules.ItemLapis: return "mythril";
                case RpgTownRules.ItemQuartz: return "silver";
                case RpgTownRules.ItemEmerald:
                case RpgTownRules.ItemDiamond:
                case RpgTownRules.ItemAmethyst: return "gems";
                case RpgTownRules.ItemRawGold: return "gold";
                case RpgTownRules.ItemMeat: return "meat";
                case RpgTownRules.ItemHerb: return "herbs";
                default: return null; // 布、绷带和武器由居民自营。
            }
        }

        private bool Available(City city, out string error)
        {
            error = null;
            ResourceAsset into = AssetManager.resources.get(_receive);
            if (into == null || AssetManager.resources.get(_give) == null ||
                DebugConfig.isOn(DebugOption.CityInfiniteResources))
                error = "城仓当前暂停交易。";
            else if (city.getResourcesAmount(_give) < _giveCount)
                error = _give == "gold" ? "本城金币不足，暂时没有收购预算。" : "这件货已经卖完了。";
            else if (!city.hasSpaceForResourceInStockpile(into))
                error = "城仓已满或还没建好。";
            return error == null;
        }

        // 两次调用共用同一套映射和库存检查。无仓或断粮时仍可向居民购买面包。
        internal static bool Quote(City city, RpgTownRules.ShopOffer offer, out RpgCityTrade trade,
            out string hint)
        {
            trade = null;
            hint = "居民自营";
            string resource = ResourceFor(offer.ItemKey);
            if (resource == null) return true;
            try
            {
                var stock = new RpgCityTrade(city, offer, resource);
                string error;
                if (stock.Available(city, out error))
                {
                    hint = (offer.MerchantSells ? "城仓余量 " : "城仓金币 ") + city.getResourcesAmount(stock._give);
                    trade = stock;
                    return true;
                }
                if (offer.ItemKey == RpgTownRules.ItemBread && offer.MerchantSells) return true;
                hint = error;
            }
            catch (Exception ex)
            {
                Main.Log("[rpg] city quote failed: " + ex.Message);
                hint = "城仓暂时关闭。";
            }
            return false;
        }

        internal bool TrySettle(out string error)
        {
            error = "城市已变化，本次交易取消。";
            if (_epoch != RpgRuntime.CurrentWorldEpoch || RpgRuntime.WorldLoading ||
                !RpgTownWorld.TryGetCity(_cityId, out City city, out _) || !ReferenceEquals(city, _city.Target))
                return false;
            int beforeIn = -1, beforeOut = -1;
            bool applied = false;
            try
            {
                if (!Available(city, out error)) return false;
                beforeIn = city.getResourcesAmount(_receive);
                beforeOut = city.getResourcesAmount(_give);
                // 本体 addResources 返回仓内总数，并非本次新增数。按全城差额复核。
                city.addResourcesToRandomStockpile(_receive, _receiveCount);
                if (city.getResourcesAmount(_receive) - beforeIn == _receiveCount)
                {
                    city.takeResource(_give, _giveCount);
                    applied = beforeOut - city.getResourcesAmount(_give) == _giveCount;
                }
                if (!applied) error = "城仓余量有变，请重新交谈。";
                return applied;
            }
            catch (Exception ex)
            {
                Main.Log("[rpg] city settlement failed: " + ex.Message);
                error = "城仓结算失败，交易取消。";
                return false;
            }
            finally
            {
                if (!applied && beforeIn >= 0 && beforeOut >= 0 && _epoch == RpgRuntime.CurrentWorldEpoch)
                {
                    try
                    {
                        int added = city.getResourcesAmount(_receive) - beforeIn;
                        int taken = beforeOut - city.getResourcesAmount(_give);
                        if (added > 0) city.takeResource(_receive, Math.Min(added, _receiveCount));
                        if (taken > 0) city.addResourcesToRandomStockpile(_give, Math.Min(taken, _giveCount));
                    }
                    catch (Exception ex) { Main.Log("[rpg] city rollback failed: " + ex.Message); }
                }
            }
        }
    }
}
