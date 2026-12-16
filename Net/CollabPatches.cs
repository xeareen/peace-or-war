using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 访问方的人站在别人的图上时，不许自己去接别人的活。
    ///
    /// 用户 2026-12-03 的原话：不能这个小人突然跑过去帮敌人建东西然后被打死。
    ///
    /// 为什么不能靠"把工作优先级全关"：那是 A 在家设好的资产，去 B 那边被清空，回来就全乱。
    /// 用户明确否掉了这条路。所以只能在不动人本身的前提下，在"找活"这一层拦。
    ///
    /// 拦两层：
    ///   ① ShouldSkip —— 访问者跳过所有普通工作（收割、搬运、清洁、采矿……）
    ///   ② 建造类单独放行，交给原版的派系判断（蓝图挂着谁的派系，只有那一派的人会去建）
    /// 敌对状态（进攻模式）下这两层都不看开关，一律拦。
    /// </summary>
    internal static class CollabRules
    {
        /// <summary>这个人在别人的图上、且两个派系都是玩家派系 —— 那就是个访问者。</summary>
        internal static bool IsVisitorOnSomeoneElsesMap(Pawn pawn)
        {
            if (pawn == null || pawn.Map == null || pawn.Faction == null)
            {
                return false;
            }
            Faction owner = pawn.Map.ParentFaction;
            if (owner == null || owner == pawn.Faction)
            {
                return false;
            }
            return FactionState.IsPlayerFaction(pawn.Faction) && FactionState.IsPlayerFaction(owner);
        }

        /// <summary>
        /// 这个人现在能不能接"没有登记归属的活"（= 图主派系的闲活）。
        ///
        /// 语义已经换了两轮，现在**不再自己判**：成对规则（自己下的自己干 / 敌对一票否决 /
        /// 双方各自同意才互换）只有一份，在 <see cref="CollabWorkGate.MayWorkOrder"/> 里。
        /// 这里传 0 = "按图主派系算"，只为了不再存在第二份判据。
        ///
        /// 搬材料/建框架那些钩子不该用这个入口：它们要传的是**蓝图/框架自己挂的那个派系**
        /// （那才是这条指令的归属），见下面三个补丁里的 MayWorkOrder(pawn, t.Faction.loadID)。
        /// </summary>
        internal static bool MayWorkForOwner(Pawn pawn)
        {
            return CollabWorkGate.MayWorkOrder(pawn, 0);
        }
    }

    // 这里原来有一个 Patch_WorkGiverShouldSkip：访问者在别人图上，**所有**工作一律跳过。
    // 2026-12-04 用户报"标了砍伐、真图出现了标记，但人不去砍"——根因就是这一刀切：
    // 它连访问方**自己下的标记**也拦掉了。
    // 现在改成按"这条标记是谁下的"逐条判，整套搬到 `CollabWorkGate` 里
    // （用户口径：自己下的自己干；对方下的要开跨指令协作且不敌对）。
    // 这个类删掉不是"砍功能"，覆盖面反而从"全拦"变成"按条判"，而且连 mod 加的工作类型都覆盖到。

    /// <summary>
    /// ② 搬材料去工地：蓝图/框架挂谁的派系，只有那一派的人会去搬。
    ///
    /// 原版本来就比派系，这里再显式判一次不是重复劳动 —— 用户要的是"敌对状态下一律不跨"，
    /// 而原版只在蓝图自己有派系时才挡得住；A 的蓝图要是不小心挂成了地图派系，原版会放行，
    /// B 的人就会跑来把 A 的单做了、材料还算 B 出的。多这一道，两个方向都关死。
    /// </summary>
    // 目标必须是 `WorkGiver_Scanner`：`WorkGiver_ConstructDeliverResources` 和
    // `WorkGiver_ConstructFinishFrames` 自己**都没有声明** HasJobOnThing（方法在基类 Scanner 上），
    // 原来分别挂在这两个子类上，Harmony 解析不到目标，两个类都没生效
    // （2026-12-04 03:00 日志：patch class FAILED 两条）。
    // 挂到 Scanner 上之后，凡是没 override 的 work giver 都被这一道管住；
    // 真 override 的那两个子类由下面 ③ 的专用补丁兜（override 不经过基类）。
    [HarmonyPatch(typeof(WorkGiver_Scanner), "HasJobOnThing")]
    public static class Patch_DeliverResourcesFactionGate
    {
        static void Postfix(Thing t, Pawn pawn, ref bool __result)
        {
            try
            {
                if (!__result || t == null || pawn == null)
                {
                    return;
                }
                if (t.Faction == null || pawn.Faction == null || t.Faction == pawn.Faction)
                {
                    return;
                }
                // 派系不同：只有"两边各自都同意互换指令、且不敌对"这一种例外。
                // 指令归属 = 这个蓝图/框架自己挂的派系（t.Faction），不是图主派系。
                if (CollabWorkGate.MayWorkOrder(pawn, t.Faction.loadID))
                {
                    return;
                }
                __result = false;
            }
            catch
            {
            }
        }
    }

    // 这里原来还有一个 Patch_FinishFramesFactionGate，同样挂在子类上、同样没生效。
    // 它想覆盖的"建框架/完工"由 ③ 的 Patch_FinishFramesGate（挂 ToFrames 子类，确实 override 了）管，
    // 其余 work giver 由上面的 Scanner 那道管 —— 留着它就是同一个方法挂两遍，故删掉。
    // 删的是"从未生效过的重复件"，覆盖范围没有缩：Scanner（全部）+ ToBlueprints + ToFrames（两个 override）。

    // ---- 上面那一补丁**不够**，这两个子类必须单独挂 -------------------------------
    //
    // 2026-12-03 复核发现的硬伤：`WorkGiver_ConstructDeliverResourcesToBlueprints` 和
    // `...ToFrames` 都 override 了 HasJobOnThing（ilspycmd 对 1.7.5011 确认）。Harmony 挂在
    // 基类上，子类 override 之后根本不会走基类实现 —— 也就是说上面那道派系闸对这两个子类是
    // 完全失效的。而这两个恰好就是"搬材料到工地"和"把框架建完"的主力，漏掉它们，
    // 敌对状态下 A 的小人照样会跑去搬 B 的料、建 B 的墙，正是用户要拦的送死场景。

    [HarmonyPatch(typeof(WorkGiver_ConstructDeliverResourcesToBlueprints), "HasJobOnThing")]
    public static class Patch_DeliverToBlueprintsGate
    {
        static void Postfix(Thing t, Pawn pawn, ref bool __result)
        {
            Gate(t, pawn, ref __result);
        }

        internal static void Gate(Thing t, Pawn pawn, ref bool __result)
        {
            try
            {
                if (!__result || t == null || pawn == null)
                {
                    return;
                }
                if (t.Faction == null || pawn.Faction == null || t.Faction == pawn.Faction)
                {
                    return;
                }
                // 归属 = 蓝图自己挂的那个派系（= 下这张单的人），成对判在 MayWorkOrder 里。
                if (CollabWorkGate.MayWorkOrder(pawn, t.Faction.loadID))
                {
                    return;
                }
                __result = false;
            }
            catch
            {
            }
        }
    }

    [HarmonyPatch(typeof(WorkGiver_ConstructDeliverResourcesToFrames), "HasJobOnThing")]
    public static class Patch_DeliverToFramesGate
    {
        static void Postfix(Thing t, Pawn pawn, ref bool __result)
        {
            Patch_DeliverToBlueprintsGate.Gate(t, pawn, ref __result);
        }
    }
}
