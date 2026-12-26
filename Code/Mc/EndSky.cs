using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace WbMcBridge.Mc
{
    // WorldBox shares one camera and one set of age renderers between all maps.
    // Leave age assets and simulation untouched, including the age's saved timers.
    internal static class EndSky
    {
        struct Layer
        {
            internal SpriteRenderer Sprite;
            internal Color Color;
            internal bool Enabled;
        }
        static readonly List<Layer> layers=new List<Layer>();
        static SpriteRenderer night, magic;
        internal static void Install(Harmony hooks)
        {
            hooks.Patch(AccessTools.Method(typeof(WorldAgeManager),"getNightMod"),
                postfix:new HarmonyMethod(typeof(EndSky),nameof(Night)));
            hooks.Patch(AccessTools.Method(typeof(LibraryMaterials),"updateNight"),
                postfix:new HarmonyMethod(typeof(EndSky),nameof(Background)));
            hooks.Patch(AccessTools.Method(typeof(WorldAgeEffects),"updateEffects"),
                prefix:new HarmonyMethod(typeof(EndSky),nameof(Overlay)));
        }
        static void Night(ref float __result)
        {
            if(EmbeddedMinecraftServer.InEnd)
                __result=.48f*PlayerConfig.getIntValue("age_night_effect")/100f;
        }
        static void Background()
        {
            if(!EmbeddedMinecraftServer.InEnd) return;
            var camera=Camera.main;
            if(camera!=null) camera.backgroundColor=new Color32(23,14,35,255);
        }
        static bool Overlay(Dictionary<string,SpriteRenderer> ___dict_effects)
        {
            if(!EmbeddedMinecraftServer.InEnd) return true;
            if(layers.Count==0) {
                if(!___dict_effects.TryGetValue("night",out night) ||
                   !___dict_effects.TryGetValue("magic",out magic)) return true;
                foreach(var sprite in ___dict_effects.Values) {
                    layers.Add(new Layer {Sprite=sprite,Color=sprite.color,Enabled=sprite.enabled});
                    sprite.enabled=false;
                }
            }
            float strength=PlayerConfig.getIntValue("age_overlay_effect")/100f;
            float glow=.13f+.025f*Mathf.Sin(Time.time*.42f);
            night.enabled=magic.enabled=strength>0;
            night.color=new Color(.45f,.25f,.65f,.32f*strength);
            magic.color=new Color(.84f,.55f,1f,glow*strength);
            return false;
        }
        internal static void Restore()
        {
            foreach(var layer in layers) {
                if(layer.Sprite==null) continue;
                layer.Sprite.color=layer.Color;
                layer.Sprite.enabled=layer.Enabled;
            }
            layers.Clear();
            night=magic=null;
        }
    }
}
