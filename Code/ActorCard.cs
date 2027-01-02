using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;

namespace WbMcBridge
{
    // Only these values cross to the connection thread. The Unity objects stay in LiveView.
    internal sealed class ActorCard
    {
        internal readonly int Age;
        internal readonly string[] Fields;

        internal ActorCard(int age, string name, string race, string job, string clan, string nation,
            string city, string weapon, string helmet, string armor, string boots, string ring, string amulet)
        {
            Age = age;
            Fields = new[] { name, race, job, clan, nation, city, weapon, helmet, armor, boots, ring, amulet };
        }

        internal bool SameAs(ActorCard other)
        {
            if (other == null || other.Age != Age) return false;
            for (int i=0; i<Fields.Length; i++)
                if (Fields[i] != other.Fields[i]) return false;
            return true;
        }
    }

    internal static partial class LiveView
    {
        private sealed class CardCache
        {
            internal long Id, Refresh;
            internal ActorCard Card;
        }

        private static long _detailsUntil;
        private static bool _detailWarning;
        private static ConditionalWeakTable<Actor, CardCache> Cards = new ConditionalWeakTable<Actor, CardCache>();
        private static readonly FieldInfo ItemOffset = typeof(AnimationFrameData).GetField("pos_item",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        internal static void PingDetails() { Interlocked.Exchange(ref _detailsUntil, WbClock.Ms + ImageLifetimeMs); }
        private static void ResetCards() { Cards = new ConditionalWeakTable<Actor, CardCache>(); }

        private static string Gear(ActorEquipmentSlot slot)
        {
            return slot == null || slot.isEmpty() ? null : slot.getItem()?.getName();
        }

        private static void FillDetails(WbActor dto, Actor actor, Sprite body)
        {
            try
            {
                long now = WbClock.Ms;
                CardCache cache = Cards.GetOrCreateValue(actor);
                if (cache.Id != dto.id || cache.Refresh <= now)
                {
                    var kit = actor.equipment;
                    var card = new ActorCard(actor.getAge(), dto.name, actor.asset?.getTranslatedName() ?? dto.race,
                        dto.job, actor.clan?.name, actor.kingdom != null && actor.kingdom.isCiv() ? actor.kingdom.name : null,
                        actor.city?.name, Gear(kit?.weapon), Gear(kit?.helmet), Gear(kit?.armor),
                        Gear(kit?.boots), Gear(kit?.ring), Gear(kit?.amulet));
                    if (!card.SameAs(cache.Card)) cache.Card = card;
                    cache.Refresh = now + 450 + (dto.id & 127);
                    cache.Id = dto.id;
                }
                dto.card = cache.Card;
                if (!body || !actor.checkHasRenderedItem()) return;
                Sprite item = actor.getRenderedItemSprite();
                if (!item || !item.texture) return;
                var hand = actor.getCachedHandRendererAsset();
                if (hand != null && hand.is_colored && actor.kingdom != null)
                {
                    var key = DynamicSprites.getItemSpriteID(item, actor.kingdom.getColor());
                    item = DynamicSpritesLibrary.items.getSprite(key) ?? item;
                }
                var data = actor.getAnimationFrameData();
                Vector2 grip = data != null && data.show_item && ItemOffset != null
                    ? body.pivot + (Vector2)ItemOffset.GetValue(data)
                    : new Vector2(body.rect.width * .76f, body.rect.height * .4f);
                dto.gripX = grip.x / body.rect.width;
                dto.gripY = grip.y / body.rect.height;
                var pos = grip - item.pivot;
                dto.heldX = pos.x / body.rect.width;
                dto.heldY = pos.y / body.rect.height;
                dto.heldWidth = item.rect.width / body.rect.width;
                dto.heldHeight = item.rect.height / body.rect.height;
                dto.held = ReadFrame(item);
            }
            catch (Exception error)
            {
                if (_detailWarning) return;
                _detailWarning = true;
                Main.Log("[view] actor details: " + error.Message);
            }
        }
    }
}
