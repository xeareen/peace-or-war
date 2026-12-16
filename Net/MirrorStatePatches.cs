using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 镜像图上那两个"原版推导出来、镜像端推不出来"的状态，改成读图主端发过来的结果。
    ///
    /// 为什么必须这么做（用户 2026-12-03 要"零误差复刻"）：
    ///   · Pawn.Crawling（Verse\Pawn.cs:233）＝ Downed &amp;&amp; health.CanCrawl &amp;&amp;
    ///     CurJobDef.isCrawlingIfDowned &amp;&amp; !InBed()。镜像端不跑 AI、没有真实健康系统，
    ///     这个值永远是 false，画出来就是"站着"或"躺着"，怎么都画不出爬。
    ///   · Pawn_MindState.IsIdle（Verse\Pawn_MindState.cs:220）＝ 一阵子没活干。
    ///     镜像端没有 jobs 循环，永远 false，于是殖民者栏那个感叹号（Idle 图标）永远不出现。
    ///
    /// 所以：不是复制逻辑，是复制结果 —— 图主端把它算出来的布尔值发过来，这里原样返回。
    /// 只对镜像图上的 pawn 生效，真图一个字节都不受影响。
    /// </summary>
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.Crawling), MethodType.Getter)]
    public static class Patch_PawnCrawling
    {
        private static bool _logged;

        static bool Prefix(Pawn __instance, ref bool __result)
        {
            try
            {
                if (__instance == null || !MapMirror.IsMirror(__instance.Map))
                {
                    return true;
                }
                bool value;
                if (!MirrorStream.TryCrawling(__instance, out value))
                {
                    return true;
                }
                if (!_logged)
                {
                    _logged = true;
                    RimLog.Message("[PeaceOrWar] mirror state patch: Crawling override active id=" +
                                   __instance.thingIDNumber + " value=" + value);
                }
                __result = value;
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(Pawn_MindState), nameof(Pawn_MindState.IsIdle), MethodType.Getter)]
    public static class Patch_PawnMindStateIsIdle
    {
        private static bool _logged;

        static bool Prefix(Pawn_MindState __instance, ref bool __result)
        {
            try
            {
                Pawn pawn = __instance != null ? __instance.pawn : null;
                if (pawn == null || !MapMirror.IsMirror(pawn.Map))
                {
                    return true;
                }
                bool value;
                if (!MirrorStream.TryIdle(pawn, out value))
                {
                    return true;
                }
                if (!_logged)
                {
                    _logged = true;
                    RimLog.Message("[PeaceOrWar] mirror state patch: IsIdle override active id=" +
                                   pawn.thingIDNumber + " value=" + value);
                }
                __result = value;
                return false;
            }
            catch
            {
                return true;
            }
        }
    }
}
