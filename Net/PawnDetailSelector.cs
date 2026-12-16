using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 访问方在镜像图上点中一个人时，向图主要这个人的详情。
    ///
    /// 为什么要在选中这一刻才要：伤势、装备、背包、当前在干什么这几样每帧推一次太贵
    /// （状态流 60 Hz 只装得下位置和几个布尔）。玩家真正需要它们的时刻就是他点开这个人的时刻。
    ///
    /// 注意 id：镜像图上的 clone 已经被 MapMirror 按地块重编过号，线上和图主那边认的都是
    /// **原始 id**，所以这里要减掉这段偏移再加回去 —— 不然图主按 id 找不到人，面板永远是空的。
    ///
    /// 目标签名以游戏本体为准（1.7.5028 反编译）：
    ///   `public void Select(object obj, bool playSound = true, bool forceDesignatorDeselect = true)`
    /// 原来写的是 `Select(Thing)`，那是我按直觉猜的签名 —— 游戏里根本没有这个重载，
    /// Harmony 解析不到目标，这个补丁从加上那天起就没生效过（2026-12-04 03:00 日志：
    /// patch class FAILED: Patch_SelectMirrorPawn）。第一个参数是 object，所以 Postfix
    /// 也要收 object 再自己筛成 Pawn。
    /// </summary>
    [HarmonyPatch(typeof(Selector), nameof(Selector.Select))]
    public static class Patch_SelectMirrorPawn
    {
        static void Postfix(object obj)
        {
            try
            {
                Pawn p = obj as Pawn;
                if (p == null || p.Map == null || !MapMirror.IsMirror(p.Map))
                {
                    return;
                }
                int tile = p.Map.Tile.tileId;
                int offset = MapMirror.OffsetOf(p.Map);
                int originalId = offset > 0 && p.thingIDNumber >= offset
                                 ? p.thingIDNumber - offset
                                 : p.thingIDNumber;
                RimLog.Message("[PeaceOrWar] pawn detail: asking owner for tile=" + tile +
                               " localId=" + p.thingIDNumber + " originalId=" + originalId);
                PawnDetailService.Request(originalId, tile);
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] pawn detail: select hook failed: " + e.Message);
            }
        }
    }
}
