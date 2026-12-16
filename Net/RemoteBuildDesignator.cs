using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 访问方在自己那张镜像图上用建造工具时，别在本地放蓝图 —— 转成一条远程请求发给图主。
    ///
    /// 为什么钩在 GenConstruct.PlaceBlueprintForBuild 而不是建造工具本身：
    /// 玩家能触发建造的入口不止一个（建造工具、复制、蓝图拖拽、mod 的快捷建造）。
    /// 它们最后都要走这个函数，钩这里一次就把所有入口都盖住了。
    /// 用户 2026-12-03 的要求：A 在镜像图上建东西，干活的必须是他自己站在 B 图上的那些人。
    ///
    /// 镜像图不 tick、不跑小人，所以本地放下的蓝图永远不会有人建 —— 那就是个假东西。
    /// 真蓝图由 B 端用同一个函数放下，只是那边是实图，有人真的去建。
    /// </summary>
    [HarmonyPatch(typeof(GenConstruct), nameof(GenConstruct.PlaceBlueprintForBuild))]
    public static class Patch_RemoteBuildFromMirror
    {
        static bool Prefix(BuildableDef sourceDef, IntVec3 center, Map map, Rot4 rotation,
                           Faction faction, ThingDef stuff, ref Blueprint_Build __result)
        {
            try
            {
                if (map == null || !MapMirror.IsMirror(map))
                {
                    return true;
                }
                if (!Session.IsClient && !Session.IsServer)
                {
                    return true;
                }
                int tile = map.Tile.tileId;
                RimLog.Message("[PeaceOrWar] remote build: mirror map placement intercepted tile=" + tile +
                               " def=" + (sourceDef != null ? sourceDef.defName : "null") +
                               " at=" + center + " rot=" + rotation.AsInt);
                RemoteBuild.Place(tile,
                                  sourceDef != null ? sourceDef.defName : "",
                                  stuff != null ? stuff.defName : "",
                                  center, rotation);
                __result = null;
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] remote build: intercept failed, falling back to vanilla: " + e);
                return true;
            }
        }
    }
}
