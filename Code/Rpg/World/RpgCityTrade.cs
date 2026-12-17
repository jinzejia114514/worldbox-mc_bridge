using System;
using System.Threading;

namespace WbMcBridge.Rpg
{
    /// <summary>
    /// 现有 RPG 商店与 WorldBox 本体城市仓储之间的精简适配。只在 Unity 主线程调用。
    ///
    /// 每次报价固定结算 1 件，与当前商店的 ×1 操作一致。有真实本体资源的商品：
    /// - 商人卖给玩家：TryReserve 立即扣城市资源，保存成功后城市收金币；
    /// - 商人收购玩家物品：TryReserve 立即扣城市 gold，保存成功后资源入库。
    /// 保存失败只补回 TryReserve 已扣的负向侧。Finish 幂等，不会重复入账或退款。
    ///
    /// bread 优先使用本体 bread 资源；仓储不足、本机无该资源或无可用仓时，和
    /// 没有本体资源的布料/绷带/武器一样按居民自营处理，不阻断早期城市的基础补给。
    /// 居民自营商品完全不改城市仓储或城市 gold。
    ///
    /// 交易跨越异步存档时只保留世界 epoch、城市数据 ID 和 City 的弱引用，不持有
    /// City/Building 强引用。Finish 先比较 epoch，再从当前世界按 ID 复核同一座城；
    /// 换图、同存档重载、城市消失或对象不再一致时只结束本笔预留，不写任何城市资源。
    /// 城市容量与入仓走 WorldBox 原生的 hasSpaceForResourceInStockpile /
    /// addResourcesToRandomStockpile，不另建容量模型。
    /// </summary>
    internal sealed class RpgCityTrade
    {
        internal const int ReservedQuantity = 1;
        internal const string GoldResource = "gold";

        private readonly WeakReference _cityRef;
        private readonly long _worldEpoch;
        private readonly string _negativeResource;
        private readonly int _negativeAmount;
        private readonly string _positiveResource;
        private readonly int _positiveAmount;
        private int _finished;
        private string _finishError;

        private RpgCityTrade(long worldEpoch, City city, string negativeResource, int negativeAmount,
            string positiveResource, int positiveAmount)
        {
            _worldEpoch = worldEpoch;
            _cityRef = city != null ? new WeakReference(city) : null;
            _negativeResource = negativeResource ?? "";
            _negativeAmount = negativeAmount;
            _positiveResource = positiveResource ?? "";
            _positiveAmount = positiveAmount;
        }

        /// <summary>仅用于集成层记录 Finish 的异常结果；正常成功时为空。</summary>
        internal string FinishError
        {
            get { return _finishError; }
        }

        /// <summary>
        /// 预留一次 ×1 交易。真实资源商品先扣城市负向侧（资源或 gold），兜底商品不做城市结算。
        /// 失败返回稳定错误码，不修改城市。调用前集成层仍需完成菜单/距离/玩家背包和金币校验。
        /// </summary>
        internal static bool TryReserve(City city, RpgTownRules.ShopOffer offer, out RpgCityTrade reservation,
            out string error)
        {
            reservation = null;
            error = "";

            if (offer == null || offer.UnitPrice <= 0 || offer.MaxQuantity < ReservedQuantity)
            {
                error = "invalid_offer";
                return false;
            }

            string resourceId;
            bool residentOnly;
            bool fallbackWhenUnavailable;
            if (!TryMapOffer(offer, out resourceId, out residentOnly, out fallbackWhenUnavailable, out error))
            {
                return false;
            }

            City current;
            if (!TryGetCurrentCity(city, out current, out error))
            {
                return false;
            }

            long epoch = RpgRuntime.CurrentWorldEpoch;
            if (epoch <= 0 || RpgRuntime.WorldLoading)
            {
                error = "world_loading";
                return false;
            }

            if (residentOnly)
            {
                reservation = new RpgCityTrade(epoch, current, "", 0, "", 0);
                return true;
            }

            string negativeResource;
            int negativeAmount;
            string positiveResource;
            int positiveAmount;
            if (!TryPreflightMapped(current, offer, resourceId, out negativeResource, out negativeAmount,
                    out positiveResource, out positiveAmount, out error))
            {
                if (fallbackWhenUnavailable)
                {
                    reservation = new RpgCityTrade(epoch, current, "", 0, "", 0);
                    return true;
                }
                return false;
            }

            string debitError;
            if (!TryDebit(current, negativeResource, negativeAmount, out debitError))
            {
                if (fallbackWhenUnavailable &&
                    (debitError == "stock_empty" || debitError == "city_gold_low" ||
                     debitError == "storage_full"))
                {
                    reservation = new RpgCityTrade(epoch, current, "", 0, "", 0);
                    return true;
                }

                error = debitError;
                return false;
            }

            reservation = new RpgCityTrade(epoch, current, negativeResource, negativeAmount,
                positiveResource, positiveAmount);
            return true;
        }

        /// <summary>
        /// committed=true：保存成功后入账正向侧；入账失败则补回负向侧并写入 FinishError。
        /// committed=false：保存失败，补回 TryReserve 已扣的负向侧。
        /// 重复调用直接忽略。调用时必须仍在 Unity 主线程。
        /// </summary>
        internal void Finish(bool committed)
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0)
            {
                return;
            }

            if (string.IsNullOrEmpty(_negativeResource) && string.IsNullOrEmpty(_positiveResource))
            {
                return;
            }

            City city;
            if (!TryGetSettlingCity(out city))
            {
                return;
            }

            string creditError;
            if (committed)
            {
                if (TryCredit(city, _positiveResource, _positiveAmount, out creditError))
                {
                    return;
                }

                _finishError = "credit:" + creditError;
            }

            string refundError;
            if (!TryCredit(city, _negativeResource, _negativeAmount, out refundError))
            {
                _finishError = string.IsNullOrEmpty(_finishError)
                    ? "refund:" + refundError
                    : _finishError + ";refund:" + refundError;
            }
        }

        /// <summary>
        /// 菜单显示的余量说明。真实资源商品显示城市现有库存；收购报价额外显示城市 gold
        /// 和当前能否收货。无本体资源或 bread 当前只能走居民自营时返回明确说明。
        /// </summary>
        internal static string StockHint(City city, RpgTownRules.ShopOffer offer)
        {
            if (offer == null)
            {
                return "未知商品";
            }

            string resourceId;
            bool residentOnly;
            bool fallbackWhenUnavailable;
            string error;
            if (!TryMapOffer(offer, out resourceId, out residentOnly, out fallbackWhenUnavailable, out error))
            {
                return "未知商品";
            }

            if (residentOnly)
            {
                return "居民自营（不计城市仓储）";
            }

            City current;
            if (!TryGetCurrentCity(city, out current, out error))
            {
                return "城市不可用";
            }

            if (fallbackWhenUnavailable)
            {
                string negativeResource;
                int negativeAmount;
                string positiveResource;
                int positiveAmount;
                string mappedError;
                if (TryPreflightMapped(current, offer, resourceId, out negativeResource, out negativeAmount,
                        out positiveResource, out positiveAmount, out mappedError))
                {
                    return "城市仓储 " + current.getResourcesAmount(resourceId) + "（不足时居民自营）";
                }

                return "居民自营兜底（城市仓储 " + SafeAmount(current, resourceId) + "）";
            }

            string negativeResource;
            int negativeAmount;
            string positiveResource;
            int positiveAmount;
            string preflightError;
            bool canTrade = TryPreflightMapped(current, offer, resourceId, out negativeResource,
                out negativeAmount, out positiveResource, out positiveAmount, out preflightError);
            if (preflightError == "resource_unavailable")
            {
                return "本机无此资源";
            }

            if (offer.MerchantSells)
            {
                return "城市仓储 " + SafeAmount(current, resourceId) +
                    (canTrade || preflightError != "storage_full" ? "" : "（金币仓满）");
            }

            int gold = SafeAmount(current, GoldResource);
            if (!canTrade && preflightError == "city_gold_low")
            {
                return "城市金币 " + gold + "（不足）";
            }

            return "城市金币 " + gold + (canTrade ? " · 可收" : " · 仓满");
        }

        private bool TryGetSettlingCity(out City city)
        {
            city = null;
            if (_cityRef == null)
            {
                _finishError = "city_gone";
                return false;
            }

            // 先比较 epoch；换图/重载后绝不再解引用旧世界的 City。
            if (RpgRuntime.CurrentWorldEpoch != _worldEpoch || RpgRuntime.WorldLoading)
            {
                _finishError = "world_changed";
                return false;
            }

            City weakCity = _cityRef.Target as City;
            if (weakCity == null)
            {
                _finishError = "city_gone";
                return false;
            }

            string error;
            if (!TryGetCurrentCity(weakCity, out city, out error))
            {
                _finishError = error;
                return false;
            }

            return true;
        }

        private static bool TryMapOffer(RpgTownRules.ShopOffer offer, out string resourceId, out bool residentOnly,
            out bool fallbackWhenUnavailable, out string error)
        {
            resourceId = "";
            residentOnly = false;
            fallbackWhenUnavailable = false;
            error = "";

            switch (offer.ItemKey)
            {
                case RpgTownRules.ItemBread:
                    resourceId = "bread";
                    fallbackWhenUnavailable = true;
                    return true;
                case RpgTownRules.ItemHerb:
                    resourceId = "herbs";
                    return true;
                case RpgTownRules.ItemWood:
                    resourceId = "wood";
                    return true;
                case RpgTownRules.ItemStone:
                    resourceId = "stone";
                    return true;
                case RpgTownRules.ItemOre:
                    resourceId = "common_metals";
                    return true;
                case RpgTownRules.ItemMeat:
                    resourceId = "meat";
                    return true;
                case RpgTownRules.ItemCloth:
                case RpgTownRules.ItemBandage:
                case RpgTownRules.ItemCompass:
                    residentOnly = true;
                    return true;
                default:
                    if (offer.ItemKey != null &&
                        offer.ItemKey.StartsWith("sword_", StringComparison.Ordinal))
                    {
                        residentOnly = true;
                        return true;
                    }

                    error = "invalid_offer";
                    return false;
            }
        }

        private static bool TryPreflightMapped(City city, RpgTownRules.ShopOffer offer, string resourceId,
            out string negativeResource, out int negativeAmount, out string positiveResource,
            out int positiveAmount, out string error)
        {
            negativeResource = "";
            negativeAmount = 0;
            positiveResource = "";
            positiveAmount = 0;
            error = "";

            ResourceAsset itemAsset;
            ResourceAsset goldAsset;
            if (!TryGetResourceAsset(resourceId, out itemAsset) ||
                !TryGetResourceAsset(GoldResource, out goldAsset))
            {
                error = "resource_unavailable";
                return false;
            }

            ResourceAsset positiveAsset;
            if (offer.MerchantSells)
            {
                negativeResource = resourceId;
                negativeAmount = ReservedQuantity;
                positiveResource = GoldResource;
                positiveAmount = offer.UnitPrice;
                positiveAsset = goldAsset;
            }
            else
            {
                negativeResource = GoldResource;
                negativeAmount = offer.UnitPrice;
                positiveResource = resourceId;
                positiveAmount = ReservedQuantity;
                positiveAsset = itemAsset;
            }

            int available = city.getResourcesAmount(negativeResource);
            if (available < negativeAmount)
            {
                error = negativeResource == GoldResource ? "city_gold_low" : "stock_empty";
                return false;
            }

            if (!city.hasSpaceForResourceInStockpile(positiveAsset))
            {
                error = "storage_full";
                return false;
            }

            return true;
        }

        private static bool TryDebit(City city, string resourceId, int amount, out string error)
        {
            error = "";
            if (amount <= 0)
            {
                return true;
            }

            int before;
            int after;
            try
            {
                before = city.getResourcesAmount(resourceId);
                if (before < amount)
                {
                    error = resourceId == GoldResource ? "city_gold_low" : "stock_empty";
                    return false;
                }

                city.takeResource(resourceId, amount);
                after = city.getResourcesAmount(resourceId);
            }
            catch (Exception)
            {
                error = "city_adapter_error";
                return false;
            }

            int removed = before - after;
            if (removed == amount)
            {
                return true;
            }

            // 复核变动不是预期数量时撤销已经发生的部分扣减，避免把半笔交易留给后续流程。
            if (removed > 0)
            {
                try
                {
                    string ignored;
                    TryCredit(city, resourceId, removed, out ignored);
                }
                catch (Exception)
                {
                    // 保留原始错误；下一次调用仍以实时库存重新校验。
                }
            }

            error = "debit_mismatch";
            return false;
        }

        private static bool TryCredit(City city, string resourceId, int amount, out string error)
        {
            error = "";
            if (amount <= 0)
            {
                return true;
            }

            ResourceAsset asset;
            if (!TryGetResourceAsset(resourceId, out asset))
            {
                error = "resource_unavailable";
                return false;
            }

            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (!city.hasSpaceForResourceInStockpile(asset))
                    {
                        error = "storage_full";
                        return false;
                    }

                    int before = city.getResourcesAmount(resourceId);
                    city.addResourcesToRandomStockpile(resourceId, amount);
                    int after = city.getResourcesAmount(resourceId);
                    int added = after - before;
                    if (added == amount)
                    {
                        return true;
                    }

                    if (added != 0)
                    {
                        // 游戏原接口可能在达到上限时只入一部分；先还原这部分，保持整笔可回退。
                        city.takeResource(resourceId, added);
                        error = "credit_mismatch";
                        return false;
                    }

                    // 随机仓恰好已满而另一个仓仍有空间时，再做有限次重试。
                    error = "storage_busy";
                }
            }
            catch (Exception)
            {
                error = "city_adapter_error";
                return false;
            }

            return false;
        }

        private static bool TryGetResourceAsset(string resourceId, out ResourceAsset asset)
        {
            asset = null;
            if (string.IsNullOrEmpty(resourceId))
            {
                return false;
            }

            try
            {
                if (AssetManager.resources == null)
                {
                    return false;
                }

                asset = AssetManager.resources.get(resourceId);
                return asset != null;
            }
            catch (Exception)
            {
                asset = null;
                return false;
            }
        }

        private static bool TryGetCurrentCity(City city, out City current, out string error)
        {
            current = null;
            error = "";
            if (city == null)
            {
                error = "city_missing";
                return false;
            }

            try
            {
                if (city.data == null || city.data.id <= 0)
                {
                    error = "city_invalid";
                    return false;
                }

                long cityId = city.data.id;
                if (!RpgTownWorld.TryGetCity(cityId, out current, out error))
                {
                    return false;
                }

                if (!object.ReferenceEquals(city, current))
                {
                    current = null;
                    error = "city_stale";
                    return false;
                }

                return true;
            }
            catch (Exception)
            {
                current = null;
                error = "city_adapter_error";
                return false;
            }
        }

        private static int SafeAmount(City city, string resourceId)
        {
            try
            {
                return city.getResourcesAmount(resourceId);
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }
}
