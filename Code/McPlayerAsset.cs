using System;
using UnityEngine;

namespace WbMcBridge
{
    /// <summary>
    /// MC 玩家在 WorldBox 里的化身：一个自定义生物（asset id <c>mc_player</c>）。
    ///
    /// <para>做法是在运行时克隆人类资产再改几处，而不是平铺一个新 ActorAsset：</para>
    /// <list type="bullet">
    /// <item><c>AssetLibrary&lt;T&gt;.clone(newId, "human")</c> 会走 <c>add()</c>：
    /// <c>create()</c> → 设 hash/index → 进 <c>list</c> + <c>dict</c>，等于一次合法注册。</item>
    /// <item>贴图路径由 <c>ActorTextureSubAsset</c> 决定，引擎按
    /// <c>actors/species/civs/&lt;texture_id&gt;/main</c> 去 <c>Resources.LoadAll</c>。
    /// 模组的 <c>GameResources/actors/species/civs/mc_player/main/walk_0..3.png</c>
    /// 就是这套帧（NML 把 GameResources 当 Resources 根目录挂进去）。</item>
    /// <item><c>has_advanced_textures = false</c> 时 <c>getUnitTexturePath</c> 一律返回
    /// <c>texture_path_main</c>，所以国王/战士/性别这些分支贴图全被绕开，
    /// 我们只要一套帧。</item>
    /// <item><c>need_colored_sprite = false</c> 表示不做国土配色合成，直接画原图；
    /// 皇冠直接画进帧里，省掉 <c>texture_head_king</c> 那套头图管线。</item>
    /// </list>
    /// </summary>
    internal static class McPlayerAsset
    {
        public const string Id = "mc_player";

        /// <summary>建不出来时用的原版资产</summary>
        public const string FallbackId = "human";

        private const string TextureBase = "actors/species/civs/mc_player/";

        private static bool _failed;

        /// <summary>Unity 主线程调用；返回真正要生成的 asset id</summary>
        public static string Ensure()
        {
            if (_failed)
            {
                return FallbackId;
            }
            ActorAssetLibrary lib = AssetManager.actor_library;
            if (lib == null)
            {
                return FallbackId;
            }
            if (lib.has(Id))
            {
                return Id;
            }
            // 贴图不在（GameResources 没被 NML 挂上）就别造资产：
            // 空帧表会让每帧 calculateMainSprite 抛 KeyNotFound，比退回人类糟得多。
            if (SpriteTextureLoader.getSpriteList(TextureBase + "main").Length == 0)
            {
                _failed = true;
                Main.Log("[player] 找不到化身贴图 " + TextureBase + "main，用原版人类");
                return FallbackId;
            }
            try
            {
                ActorAsset asset = lib.clone(Id, FallbackId);
                if (asset == null)
                {
                    _failed = true;
                    Main.Log("[player] clone('" + FallbackId + "') 返回 null，用原版人类");
                    return FallbackId;
                }
                Apply(asset);
                return Id;
            }
            catch (Exception e)
            {
                _failed = true;
                Main.Log("[player] 自定义生物创建失败，用原版人类: " + e);
                return FallbackId;
            }
        }

        private static void Apply(ActorAsset a)
        {
            // ---- 贴图：一套帧，走 main ----
            ActorTextureSubAsset tex = new ActorTextureSubAsset(TextureBase, false);
            tex.texture_path_main = TextureBase + "main";
            tex.texture_path_king = TextureBase + "main";
            tex.texture_path_leader = TextureBase + "main";
            tex.texture_path_warrior = TextureBase + "main";
            tex.texture_path_base_male = TextureBase + "main";
            tex.texture_path_base_female = TextureBase + "main";
            tex.texture_path_baby = TextureBase + "main";
            tex.texture_heads = string.Empty;
            tex.texture_heads_male = string.Empty;
            tex.texture_heads_female = string.Empty;
            tex.texture_heads_old_male = string.Empty;
            tex.texture_heads_old_female = string.Empty;
            tex.texture_head_king = string.Empty;
            tex.texture_head_warrior = string.Empty;
            // shadow 不走 loadShadow() 就没有 shadow_sprite / shadow_size，
            // 开着会让渲染拿 0 尺寸做除法，直接关掉。
            tex.shadow = false;
            a.texture_asset = tex;

            // ---- 动画：只要 walk_0..3，不进水里就没有游泳帧 ----
            a.animation_walk = new[] { "walk_0", "walk_1", "walk_2", "walk_3" };
            a.animation_idle = new[] { "walk_0" };
            a.animation_swim = null;

            // ---- 渲染 ----
            a.need_colored_sprite = false;
            a.visible_on_minimap = true;           // 缩略图（非 gameplay 渲染）也画出来
            a.show_in_knowledge_window = false;
            a.prevent_unconscious_rotation = true;

            // ---- 别死、别打架、别被外力挪 ----
            a.can_be_killed_by_stuff = false;
            a.immune_to_injuries = true;
            a.skip_fight_logic = true;
            a.can_attack_buildings = false;
            a.can_attack_brains = false;
            a.only_melee_attack = true;
            a.ignore_tile_speed_multiplier = true;
            a.can_be_moved_by_powers = false;
            a.can_be_hurt_by_powers = false;
            a.can_be_cloned = false;
            a.can_level_up = false;
            a.has_soul = false;
            a.use_phenotypes = false;
            a.die_on_blocks = false;
            a.damaged_by_ocean = false;
            a.run_to_water_when_on_fire = false;
            a.die_in_lava = false;
            a.has_baby_form = false;
            a.can_turn_into_zombie = false;
            a.can_turn_into_mush = false;
            a.can_turn_into_tumor = false;
            a.can_turn_into_ice_one = false;
            a.can_evolve_into_new_species = false;
            a.zombie_auto_asset = false;

            // ---- 身份：图鉴/列表里长得像人类，不新增翻译键 ----
            a.icon = "iconHumans";
            a.name_locale = "Human";
        }
    }
}
