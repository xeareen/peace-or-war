using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace PeaceOrWar.Net
{
    internal static partial class MirrorStream
    {
        // ---- wiring -------------------------------------------------------------------

        /// <summary>Registered by hand from Bootstrap: attribute patch classes silently did not run here before.</summary>
        internal static void RegisterPatches(Harmony harmony)
        {
            if (_patched)
            {
                return;
            }
            _patched = true;

            TryPatch(harmony, typeof(TerrainGrid), "SetTerrain", nameof(Postfix_SetTerrain));
            TryPatch(harmony, typeof(Thing), "SpawnSetup", nameof(Postfix_SpawnSetup));
            TryPatch(harmony, typeof(Thing), "Destroy", nameof(Prefix_Destroy));

            // 落地部队删踪（方法体在 OwnerDiag）：纯观测，命中登记过的 id 才写一行带栈的记录。
            // 2026-12-03 12:51 那局，三个人 spawn 后 1.8 秒内从 mapPawns 里消失、躺进 <worldPawns>，
            // 全程零日志；下面四处就是为了回答"谁动的手"。
            RegisterTrace(harmony, typeof(Thing), "DeSpawn", nameof(OwnerDiag.Prefix_DeSpawn));
            RegisterTrace(harmony, typeof(Pawn), "DeSpawn", nameof(OwnerDiag.Prefix_PawnDeSpawn));
            RegisterTrace(harmony, typeof(Thing), "Destroy", nameof(OwnerDiag.Prefix_ThingDestroy));
            RegisterTrace(harmony, typeof(RimWorld.Planet.WorldPawns), "PassToWorld", nameof(OwnerDiag.Prefix_PassToWorld));
            // 死因：图主端我们放进来的人被谁打死时，记下原版的伤害类型，好让对面重放出同样的死因。
            RegisterTrace(harmony, typeof(Pawn), "Kill", nameof(OwnerDiag.Postfix_PawnKill),
                          true, typeof(OwnerDiag));
            // 谁在给落地部队派活：只用来看 exitMapOnArrival 的 Goto 是谁造的。
            RegisterTrace(harmony, typeof(Verse.AI.Pawn_JobTracker), "StartJob", nameof(OwnerDiag.Prefix_StartJob));
            // 远行队绕路：原版所有"选离图口"的地方最后都走这一个方法，postfix 只读打一行。
            RegisterTrace(harmony, typeof(RimWorld.RCellFinder), "TryFindBestExitSpot",
                          nameof(OwnerDiag.Postfix_FindBestExitSpot), true);
            // A 端：镜像图上选中自己派系的人时，多一个「回家」/「撤退」格子。
            RegisterTrace(harmony, typeof(Pawn), "GetGizmos", nameof(TroopCommand.Postfix_PawnGizmos),
                          true, typeof(TroopCommand));

            // ★ 2026-12-08：这里原来还挂了一个 `Pawn.DrawPos` 的 postfix（Postfix_DrawPos），
            //   把 `__result` 的 x/z 整个换成流位置、只保留 y。**那个补丁已经删掉**，原因：
            //
            //   `Pawn.DrawPos`（Verse/Pawn.cs:361）= `Drawer.DrawPos`，而后者是
            //   （Verse/Pawn_DrawTracker.cs:28-35）：
            //       (tweener.TweenedPos + jitterer.CurrentOffset + leaner.LeanOffset
            //        + OffsetForcedByJob() + FlyingOffset()).WithY(...)
            //   五个分量里，**只有 tweener 那一项**是我们该接管的（镜像端的格子才是真值），
            //   而它已经由下面的 `Prefix_TweenedPosRoot` 接管了。于是 postfix 里再写一遍 x/z
            //   不但冗余，还把另外四项**全部抹成 0**：
            //     · jitterer      —— 受击抖动 / 近战挥拳前冲（Notify_MeleeAttackOn 加 0.35 格）
            //     · leaner        —— 远程预热时的侧身
            //     · OffsetForcedByJob —— 跳舞 / 躺床清醒 / 抱娃玩的躯干位移
            //     · FlyingOffset  —— 飞行中的水平位移
            //   这就是用户 2026-12-08 报的「挥拳没有攻击动作」：`Notify_MeleeAttackOn` 我们
            //   一直在 91 号上收发（VisualHooks 5e → VisualRebuild.BuildNotify），
            //   `jitterer.curOffset` 也确实被加上了，然后**在画之前被这一行擦掉**。
            //   y 不需要它兜：`Drawer.DrawPos` 自己就以 `.WithY(pawn.def.Altitude + FlightYOffset()
            //   + SeededYOffset)` 收尾，x/z 的 y=0 进不到绘制层级里（这一条 2026-12-08 已核实，
            //   「人物被草树污渍盖住」的根因是**当时那段代码把整个 Vector3 抄进了 __result**，
            //   而不是 y 需要长期照看）。
            //   删掉之后 drawPosCalls 的计数挪进 Prefix_TweenedPosRoot，那行诊断照样是活的。

            // The one that actually matters. PawnTweener.TweenedPosRoot() mixes pawn.Position with
            // pawn.pather.MovePercentage; a mirror pawn still carries the path it had in the save,
            // pather.Moving stays true, MovePercentage stays 1.00, and the renderer therefore paints
            // at a fixed point forever (measured 2026-12-02: pos walked 213,56 -> 224,52 while
            // tweened stayed 216.5,54.5). On a mirror the cell is the only truth.
            try
            {
                if (TweenerPawn == null)
                {
                    RimLog.Error(Prefix + " mirror stream: PawnTweener.pawn field not found — the picture will NOT follow positions");
                }
                else
                {
                    MethodInfo root = AccessTools.Method(typeof(PawnTweener), "TweenedPosRoot");
                    if (root == null)
                    {
                        RimLog.Error(Prefix + " mirror stream: PawnTweener.TweenedPosRoot not found — the picture will NOT follow positions");
                    }
                    else
                    {
                        harmony.Patch(root, prefix: new HarmonyMethod(typeof(MirrorStream), nameof(Prefix_TweenedPosRoot)));
                        RimLog.Message(Prefix + " mirror stream: patched PawnTweener.TweenedPosRoot (render position follows the cell)");
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror stream: TweenedPosRoot patch failed: " + e.Message);
            }

            // ---- 门开关状态（2026-12-04）--------------------------------------------
            // 先把 protected 字段摸清楚（openInt / ticksSinceOpen）。摸不到就只报一次错，
            // 不能每 0.5 秒去摸一遍 —— 那会让每一轮 delta 都卡在反射异常上。
            EnsureDoorFields();

            // ---- 工作进度条（2026-12-04）--------------------------------------------
            // 拦原版"算这个 toil 进度"的那次调用，把算出来的百分比顺手记下来。
            // 补丁只读：把 progressGetter 包一层再原样返回，图主自己那一局的行为一个字节都不变。
            try
            {
                MethodInfo bar = AccessTools.Method(typeof(ToilEffects), "WithProgressBar",
                    new[]
                    {
                        typeof(Toil), typeof(TargetIndex), typeof(Func<float>), typeof(bool), typeof(float),
                        typeof(bool)
                    });
                if (bar == null)
                {
                    RimLog.Error(Prefix + " 进度条同步关闭：Verse.AI.ToilEffects.WithProgressBar 找不到 —— " +
                                 "观看端的工作进度条不会出现。");
                }
                else
                {
                    harmony.Patch(bar, prefix: new HarmonyMethod(typeof(MirrorStream), nameof(Prefix_ToilProgressBar)));
                    RimLog.Message(Prefix + " mirror stream: patched Verse.AI.ToilEffects.WithProgressBar (progress bar sync)");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " 进度条同步关闭：补丁 ToilEffects.WithProgressBar 失败：" + e);
            }

            // ---- 生命体征那句摘要画在哪儿（2026-12-05）--------------------------------
            // 原版 MoteText 走的是 Mote 的 GUI 图层（DrawGUIOverlay），而镜像图的 Map.Update 被整个
            // prefix 掉了（MapMirror.Prefix_MapUpdate），那条路在镜像图上永远不跑 —— 造出来的字
            // 一个像素都不会出现。所以挂 UIRootOnGUI（每帧都跑的界面入口，PawnDetailPanel 用的就是它，
            // 反编译确认签名 public virtual void UIRoot.UIRootOnGUI()）。补丁本身只读、只画。
            TryPatch(harmony, typeof(UIRoot), "UIRootOnGUI", nameof(Postfix_DrawVitalNotes));

            // 结论先写进日志（用户 2026-12-04 要求：先查清原版怎么画的，再决定怎么实现）。
            // 反编译依据：ilspycmd -p 反编译 1.7.5028 rev893 的 Assembly-CSharp.dll。
            RimLog.Message(Prefix + " 进度条原版事实：不是 PawnRenderer/PawnRenderTree 画的，也不是 GenUI 画的，" +
                           "是 Toil 自己挂的一颗渲染 Mote —— Verse.AI.ToilEffects.WithProgressBar" +
                           "（Verse.AI/ToilEffects.cs:125）spawn EffecterDefOf.ProgressBar，它的 " +
                           "SubEffecter_ProgressBar（Verse/SubEffecter_ProgressBar.cs:18-25）造一颗 MoteProgressBar，" +
                           "每个 toil 间隔把 mote.progress 设成闭包算出来的 0..1 再 GenDraw.DrawFillableBar" +
                           "（RimWorld/MoteProgressBar.cs:20-45）。宽度来源不唯一：" +
                           "WithProgressBarToilDelay = 1 - jobs.curDriver.ticksLeftThisToil/toil.defaultDuration" +
                           "（ToilEffects.cs:175）；挖矿 = 1 - MineTarget.HitPoints/MaxHitPoints（RimWorld/JobDriver_Mine.cs:97）；" +
                           "割植物 = workDone/plant.def.plant.harvestWork（RimWorld/JobDriver_PlantWork.cs:121，workDone 是 driver 私有字段）。" +
                           "所以同步的是**画出来的那个百分比**，不是某个 tick 字段；镜像端也不跑 job，" +
                           "只把这颗 Mote 造出来喂数值。");

            // ---- 缺陷 2（用户 2026-12-08 实测）：征召小人"移动"时没有原版那个提示圆圈 ------
            // 补的是原版 FleckDefOf.FeedbackGoto。圈是什么、为什么镜像图上没有、为什么补在这里，
            // 全写在 Postfix_MirrorGotoFleck 的注释里。
            //
            // 缺陷 3（朝向闸）的补丁体在同目录 MirrorVisualTick 里，但**不在这里挂** ——
            // 2026-12-08 验收后统一挪到 Bootstrap.cs（`MirrorStream.RegisterPatches` 这一行的下一行），
            // 免得它跟着本方法前面任何一步失败一起被吞掉。这里只留这句话做指引，别再在末尾加回来：
            // 挂载入口有且只有一个，出问题才查得到。
            try
            {
                MethodInfo take = AccessTools.Method(typeof(Verse.AI.Pawn_JobTracker), "TryTakeOrderedJob");
                if (take == null)
                {
                    RimLog.Error(Prefix + " 绘制补丁：Verse.AI.Pawn_JobTracker.TryTakeOrderedJob 找不到 —— " +
                                 "镜像图上给征召小人下移动命令时不会有原版那个绿圈。");
                }
                else
                {
                    harmony.Patch(take,
                        postfix: new HarmonyMethod(typeof(MirrorStream), nameof(Postfix_MirrorGotoFleck)));
                    RimLog.Message(Prefix + " 绘制补丁：挂在 Verse.AI.Pawn_JobTracker.TryTakeOrderedJob 上（postfix）" +
                                   " —— 镜像图上征召小人接到\"移动\"命令时，补原版 FleckDefOf.FeedbackGoto 绿圈" +
                                   "（只画，不建 job、不动 pather）");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " 绘制补丁挂载失败（镜像图上移动时不会有绿圈）：" + e);
            }
        }

        // ---- 缺陷 2：镜像图上"移动"命令的绿色提示圈 --------------------------------------
        //
        // **那个圈是什么**（反编译原文，ilspycmd 1.7.5028 rev893 的 Assembly-CSharp.dll）：
        //
        //   RimWorld/FloatMenuOptionProvider_DraftedMove.cs:89-122  `PawnGotoAction(IntVec3 clickCell, Pawn pawn, IntVec3 gotoLoc)`：
        //       :115    flag = pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc);
        //       :117-120 if (flag)
        //                {
        //                    FleckMaker.Static(gotoLoc, pawn.Map, FleckDefOf.FeedbackGoto);
        //                }
        //
        //   FleckDefOf.FeedbackGoto 的 Def（Data/Core/Defs/Effects/Fleck_Meta.xml:5-19）：
        //       ParentName="FleckFeedbackBase"  altitudeLayer=MetaOverlays  realTime=true
        //       solidTime=0.25  fadeOutTime=0.15  growthRate=-0.3  drawSize=1.25
        //       贴图 Things/Mote/FeedbackGoto
        //     —— 就是那个在目标格子上冒出来、一边缩一边淡掉的绿圈。
        //
        // **候选清单（都查过，逐条排除，留给"我判错了"时用）**——"选中一个征召的、正在走路的人"
        // 时屏幕上的圈/线总共只有这几条，全在 `RimWorld.MapInterface.MapInterfaceUpdate` 这条链上
        // （RimWorld/MapInterface.cs:112-190）：`SelectionDrawer.DrawSelectionOverlays()` 和
        // `selector.gotoController.Draw()`，别的都不在每帧绘制里。
        //   1) 选择框：`SelectionDrawer.DrawSelectionBracketFor`（RimWorld/SelectionDrawer.cs:57-119），
        //      四角括号，不判派系 ⇒ 镜像图上本来就在画，不是缺的。
        //   2) 基础 overlay：`Thing.DrawExtraSelectionOverlays`（Verse/Thing.cs:1369-1383）=
        //      `GenDraw.DrawRadiusRing(Position, def.specialDisplayRadius)` + `DrawInteractionCells`。
        //      人形 pawn 的 def 上 specialDisplayRadius=0、hasInteractionCell=false ⇒ 这条恒不画。
        //   3) 路径线：`Pawn.DrawExtraSelectionOverlays`（Verse/Pawn.cs:1522-1530）→
        //      `pather.curPath?.DrawPath(this)`（Verse.AI/PawnPath.cs:130-160，画的是线段，不是圈）。
        //      门是 `IsPlayerControlled`，而且镜像端根本没有 curPath（命令被拦走了）。
        //   4) 目标连线：同上一句里的 `jobs.DrawLinesBetweenTargets()`（Verse.AI/Pawn_JobTracker.cs:1011-1050），
        //      也是线段，也判 `IsPlayerControlled`，镜像端 curJob 为 null ⇒ 不画。
        //   5) 拖拽编队圈：`MultiPawnGotoController.Draw`（RimWorld/MultiPawnGotoController.cs:169-194），
        //      贴图 `UI/Overlays/Circle75Solid`，是**真圆**，但只在"选中 ≥2 个征召 pawn 按住鼠标拖"的那几帧
        //      亮（`active` 由 AddPawn 打开、FinalizeInteraction 关掉），一次移动命令只闪一瞬，
        //      而且走的是本地选择/输入，不是"走路时"的画面。
        //   6) 射程圈：`VerbProperties.DrawRadiusRing`（Verse/VerbProperties.cs:681-702），只在瞄准/攻击
        //      目标模式下（`Targeter`/`Command_Target.onUpdate`）画，跟"移动"无关。
        //   7) 目标格方块高亮：`GenDraw.DrawTargetHighlight`（Verse/GenDraw.cs:355-398），是方块不是圈，
        //      且只在瞄准时画。
        //   8) 目的地圆盘（调试）：`PawnDestinationReservationManager.DebugDrawDestinations`
        //      （Verse/PawnDestinationReservationManager.cs:315-336），只有 `DebugViewSettings.drawPawnDebug`
        //      打开才跑，默认 false。
        //   ⇒ 唯一"跟给征召小人下移动命令绑定 + 真的是圆的"就是 3 号里那个 fleck：FleckDefOf.FeedbackGoto。
        //
        // **为什么镜像图上没有**：这条命令在镜像端被 `PawnOrder.Patch_MirrorOrderedJob`（前缀）
        //   拦下来发走了 —— 它 `PawnOrderService.Send(order); __result = false; return false;`，
        //   所以 PawnGotoAction 里那句 flag 恒为 false，一次都不生成；
        //   图主端执行走的是 `PawnOrderService.Give` → `Pawn.JobTracker.StartJob`，
        //   根本不经过 PawnGotoAction ⇒ 也不会生成。两头都不亮。
        //   （PawnOrder.cs 正在被另一个代理改，行号会漂，所以这里只写方法名。）
        //
        // **补法**：只在这一条命令真的被本地拦下来（= 已经作为 PawnOrder 发给图主）、且 job 是 Goto 时，
        //   按原版同样的调用在本地镜像图上补一个同样的 fleck。**只画**：
        //   FleckMaker.Static → map.flecks.CreateFleck，不建 job、不动 pather/jobs/stance、不改任何世界状态。
        //   镜像图的 MapUpdate 没被掐（MapMirror 掐的是 MapPostTick，见 MapMirror.cs:843-864），
        //   Verse/Map.cs:1196 的 flecks.FleckManagerUpdate() 照跑，FeedbackGoto 又是 realTime=true
        //   ⇒ 这个圈按原版实时速度演完。
        //
        // **和原版的差别（写清楚，免得被当成补错）**：原版只有"命令被接受"才亮圈；这边拿不到图主回执，
        //   所以判据是"命令发出去了就亮"。图主拒绝（人没了 / 走不过去）时这个圈会白亮一次。
        //   上面候选 3（走路时的路径线）镜像端**没有**补：本地没有 PawnPath 对象，画一条"从人到目标格"
        //   的直线是自己编的，不属于"按原版逻辑"。
        private static int _gotoFlecks;

        public static void Postfix_MirrorGotoFleck(Pawn ___pawn, Job job, bool __result)
        {
            try
            {
                // __result == true 说明本地真的收下了这个 job（原版路径），原版自己已经亮过圈了。
                if (__result || job == null || ___pawn == null)
                {
                    return;
                }
                if (job.def != JobDefOf.Goto)
                {
                    return;
                }
                Pawn p = ___pawn;
                if (!PawnOrderService.IsMirrorPawn(p))
                {
                    return;
                }
                IntVec3 cell = job.targetA.Cell;
                if (!cell.IsValid || p.Map == null || !cell.InBounds(p.Map))
                {
                    return;
                }
                if (FleckDefOf.FeedbackGoto == null)
                {
                    return;
                }
                FleckMaker.Static(cell, p.Map, FleckDefOf.FeedbackGoto);
                _gotoFlecks++;
                if (_gotoFlecks <= 5 || _gotoFlecks % 50 == 0)
                {
                    RimLog.Message(Prefix + " mirror goto hint: id=" + p.thingIDNumber +
                                   " cell=" + cell + " flecks=" + _gotoFlecks +
                                   "（原版 FleckDefOf.FeedbackGoto，只画）");
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror goto hint failed: " + e.Message);
            }
        }

        private static readonly AccessTools.FieldRef<PawnTweener, Pawn> TweenerPawn =
            AccessTools.FieldRefAccess<PawnTweener, Pawn>("pawn");

        /// <summary>
        /// A mirror's only truth is its cells. Skip the vanilla blend of Position + a path that
        /// never advances; the spring in PreDrawPosCalculation still smooths the result.
        /// </summary>
        public static bool Prefix_TweenedPosRoot(PawnTweener __instance, ref Vector3 __result)
        {
            try
            {
                Pawn p = TweenerPawn == null ? null : TweenerPawn(__instance);
                if (p == null || !MapMirror.IsMirror(p.Map))
                {
                    return true;
                }
                // 被人抱着的人不归这里管：原版按"在谁的搬运容器里"算他的画位置和姿态，
                // 我这边强行按格子摆的话，他就会画在原地，而不是躺在抱他的人怀里。
                if (p.CarriedBy != null)
                {
                    return true;
                }
                // The blend has to live HERE, not in Pawn.DrawPos: the renderer reads this value, so
                // overriding DrawPos only produced a smooth value nobody drew.
                Vector3 pos;
                TryGetDisplayPos(p, out pos);
                __result = pos;
                _drawPosHits++;
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        /// <summary>Drops samples for pawns that stopped reporting, so the dictionary cannot grow forever.</summary>
        private static void PruneStaleSamples(long now)
        {
            if (Motions.Count == 0)
            {
                return;
            }
            List<int> dead = null;
            foreach (KeyValuePair<int, Motion> pair in Motions)
            {
                if (now - pair.Value.CurMs > SampleStaleMs)
                {
                    if (dead == null)
                    {
                        dead = new List<int>();
                    }
                    dead.Add(pair.Key);
                }
            }
            if (dead == null)
            {
                return;
            }
            for (int i = 0; i < dead.Count; i++)
            {
                Motions.Remove(dead[i]);
            }
        }

        /// <summary>
        /// Two-sample interpolation, the way networked games do it: keep the previous and the latest
        /// sample and slide between them over their real time gap. The earlier version restarted a
        /// 150 ms tween on every packet (packets arrive every 16 ms), so it was permanently cut off
        /// and stepped — which is exactly the "one cell at a time" the user saw.
        /// </summary>
        private static bool TryGetDisplayPos(Pawn p, out Vector3 pos)
        {
            Motion m;
            if (!Motions.TryGetValue(p.thingIDNumber, out m))
            {
                pos = p.Position.ToVector3Shifted();
                return false;
            }
            long span = m.CurMs - m.PrevMs;
            if (span <= 0L)
            {
                // 两个样本时间戳撞在一起（同一毫秒内连发两包）时的兜底窗口：
                // 用**当前**档位下的真实间隔，不是写死的 16 ms。
                span = _stateEveryMs;
            }
            float t = (NowMs() - m.CurMs) / (float)span;
            if (t <= 0f)
            {
                pos = m.Prev;
                return true;
            }
            if (t >= 1f)
            {
                // Park on the newest sample. Do NOT drop it: falling back to Position here is what
                // made the pawn snap.
                pos = m.Cur;
                return true;
            }
            pos = Vector3.Lerp(m.Prev, m.Cur, t);
            return true;
        }

        private static void TryPatch(Harmony harmony, Type type, string method, string postfixOrPrefix)        {
            try
            {
                MethodInfo target = AccessTools.Method(type, method);
                if (target == null)
                {
                    RimLog.Error(Prefix + " mirror stream: " + type.Name + "." + method + " not found — that change will not sync");
                    return;
                }
                bool isPrefix = postfixOrPrefix.StartsWith("Prefix_", StringComparison.Ordinal);
                harmony.Patch(target, prefix: isPrefix ? new HarmonyMethod(typeof(MirrorStream), postfixOrPrefix) : null,
                               postfix: isPrefix ? null : new HarmonyMethod(typeof(MirrorStream), postfixOrPrefix));
                RimLog.Message(Prefix + " mirror stream: patched " + type.Name + "." + method);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror stream: patch " + type.Name + "." + method + " failed: " + e.Message);
            }
        }

        /// <summary>TryPatch 只认本类里的方法；跟踪补丁的方法体在 OwnerDiag / TroopCommand，所以单开一个。</summary>
        private static void RegisterTrace(Harmony harmony, Type type, string method, string trace, bool postfix = false, Type patchClass = null)
        {
            try
            {
                MethodInfo target = AccessTools.Method(type, method);
                if (target == null)
                {
                    RimLog.Error(Prefix + " owner trace: " + type.Name + "." + method + " not found — that trace will be missing");
                    return;
                }
                HarmonyMethod hm = new HarmonyMethod(patchClass ?? typeof(OwnerDiag), trace);
                harmony.Patch(target, prefix: postfix ? null : hm, postfix: postfix ? hm : null);
                RimLog.Message(Prefix + " owner trace: patched " + type.Name + "." + method +
                               (postfix ? " (postfix)" : " (prefix)"));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " owner trace: patch " + type.Name + "." + method + " failed: " + e.Message);
            }
        }

        // ---- owner side API -----------------------------------------------------------

        /// <summary>Called when someone asks to enter a tile this end owns.</summary>
        internal static void Watch(int tile, int viewerFactionId)
        {
            if (tile < 0)
            {
                return;
            }
            if (viewerFactionId <= 0)
            {
                // 不知道发给谁就等于发不出去。这里必须留痕，否则症状是"对面那张图冻住"，
                // 而日志里什么都看不到。
                RimLog.Warning(Prefix + " mirror stream: tile=" + tile +
                               " has no viewer faction id, nothing will be sent for it");
                return;
            }
            bool fresh = WatchedTiles.Add(tile);
            ViewerSet(tile).Add(viewerFactionId);
            if (fresh)
            {
                RimLog.Message(Prefix + " mirror stream: watching tile=" + tile +
                               " viewer=" + viewerFactionId +
                               " (viewer asked for it, 按速度按钮档位的 state 流 + 0.5 s delta)");
                // 立刻按当前档位定一次间隔，让上面这行"watching"日志之后紧跟着可核对的实际间隔。
                RefreshStateInterval();
            }
            else
            {
                RimLog.Message(Prefix + " mirror stream: tile=" + tile + " now has " +
                               Viewers(tile) + " viewer(s), added=" + viewerFactionId);
            }
        }

        /// <summary>主机端：有人请求进这块地，记下观看者（自己不拥有它，只是转发）。</summary>
        internal static void NoteViewer(int tile, int viewerFactionId)
        {
            if (tile < 0 || viewerFactionId <= 0)
            {
                return;
            }
            ViewerSet(tile).Add(viewerFactionId);
        }

        /// <summary>主机端：记下这块地归谁（转"我不看了"用它）。</summary>
        internal static void NoteOwner(int tile, int ownerFactionId)
        {
            if (tile < 0 || ownerFactionId <= 0)
            {
                return;
            }
            OwnerByTile[tile] = ownerFactionId;
        }

        internal static int OwnerOf(int tile)
        {
            int owner;
            return OwnerByTile.TryGetValue(tile, out owner) ? owner : 0;
        }

        private static HashSet<int> ViewerSet(int tile)
        {
            HashSet<int> set;
            if (!ViewersByTile.TryGetValue(tile, out set) || set == null)
            {
                set = new HashSet<int>();
                ViewersByTile[tile] = set;
            }
            return set;
        }

        private static int Viewers(int tile)
        {
            HashSet<int> set;
            return ViewersByTile.TryGetValue(tile, out set) && set != null ? set.Count : 0;
        }

        /// <summary>
        /// 某个观看者不再看这块地了：把它从名单里划掉，名单空了就整块停发。
        /// 断线也走这里（FactionOfPeer 在断开映射被删之前取到 id）。
        /// </summary>
        internal static void Unwatch(int tile, int viewerFactionId)
        {
            if (tile < 0 || viewerFactionId <= 0)
            {
                return;
            }
            HashSet<int> set;
            if (!ViewersByTile.TryGetValue(tile, out set) || set == null || !set.Remove(viewerFactionId))
            {
                return;
            }
            if (set.Count > 0)
            {
                RimLog.Message(Prefix + " mirror stream: tile=" + tile + " stops for viewer=" +
                               viewerFactionId + ", " + set.Count + " still watching");
                return;
            }
            ViewersByTile.Remove(tile);
            WatchedTiles.Remove(tile);
            LastSentIds.Remove(tile);
            RimLog.Message(Prefix + " mirror stream: tile=" + tile +
                           " has no viewers left - stream stopped");
        }

        /// <summary>观看方撤图时通知图主别再发（图主可能是主机，也可能是别的客户端）。</summary>
        internal static void SendUnwatch(int tile)
        {
            if (tile < 0)
            {
                return;
            }
            try
            {
                MirrorUnwatch msg = new MirrorUnwatch
                {
                    TileId = tile,
                    ViewerFactionId = FactionState.LocalFactionId(),
                };
                if (Session.IsClient)
                {
                    Session.SendToHost(NetCodec.IdMirrorUnwatch, msg);
                    return;
                }
                HandleUnwatch(null, msg);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror unwatch failed tile=" + tile + ": " + e.Message);
            }
        }

        /// <summary>主机把它转给这块地的主人；主人自己划名单。</summary>
        internal static void HandleUnwatch(NetPeer peer, MirrorUnwatch msg)
        {
            if (msg == null || msg.TileId < 0)
            {
                return;
            }
            int viewer = msg.ViewerFactionId > 0 ? msg.ViewerFactionId : PlayerFactionSync.FactionOfPeer(peer);
            if (viewer <= 0)
            {
                RimLog.Warning(Prefix + " mirror unwatch without a viewer id tile=" + msg.TileId);
                return;
            }
            if (Session.IsServer)
            {
                Unwatch(msg.TileId, viewer);
                NotifyOwner(msg.TileId, viewer);
                return;
            }
            Unwatch(msg.TileId, viewer);
            RimLog.Message(Prefix + " mirror unwatch recv tile=" + msg.TileId + " viewer=" + viewer);
        }

        /// <summary>
        /// 主机转一手"某人不再看这块地"给图主。不转的话，图主那边永远以为还有人看，
        /// 位置流会一直沿 B→主机 这条链路发下去（观看方是客户端时，图主根本察觉不到他走了）。
        /// </summary>
        private static void NotifyOwner(int tile, int viewer)
        {
            if (!Session.IsServer || tile < 0 || viewer <= 0)
            {
                return;
            }
            int owner = OwnerOf(tile);
            int local = FactionState.LocalFactionId();
            if (owner <= 0 || owner == local)
            {
                return;
            }
            NetManager net = Session.Net;
            NetPeer target;
            if (net == null || !PlayerFactionSync.TryGetPeerForFaction(owner, out target))
            {
                RimLog.Warning(Prefix + " mirror unwatch tile=" + tile +
                               " - owner faction " + owner + " has no live peer");
                return;
            }
            net.Send(target, NetCodec.Pack(NetCodec.IdMirrorUnwatch, new MirrorUnwatch
            {
                TileId = tile,
                ViewerFactionId = viewer,
            }), DeliveryMethod.ReliableOrdered);
            RimLog.Message(Prefix + " mirror unwatch relayed tile=" + tile +
                           " viewer=" + viewer + " owner=" + owner);
        }

        /// <summary>断线：把这个人的观看登记全部划掉（不划掉就一直在给死人发包）。</summary>
        internal static void OnPeerLeft(NetPeer peer)
        {
            int factionId = PlayerFactionSync.FactionOfPeer(peer);
            if (factionId <= 0)
            {
                return;
            }
            List<int> tiles = new List<int>();
            foreach (KeyValuePair<int, HashSet<int>> pair in ViewersByTile)
            {
                if (pair.Value != null && pair.Value.Contains(factionId))
                {
                    tiles.Add(pair.Key);
                }
            }
            for (int i = 0; i < tiles.Count; i++)
            {
                Unwatch(tiles[i], factionId);
                // 断线也要让图主知道，不然图主一直往这台机器发一个没人要的流。
                NotifyOwner(tiles[i], factionId);
            }
            if (tiles.Count > 0)
            {
                RimLog.Message(Prefix + " mirror stream: peer faction " + factionId +
                               " left, dropped from " + tiles.Count + " tile(s)");
            }
        }

        /// <summary>
        /// 把某块地的镜像图整个撤掉（用户 2026-12-03 定：我的人回来了、世界地图上生成远行队的
        /// 那一刻，就把这张图从我的地图列表里去掉，不该还挂着别人的地图信息）。
        /// 走原版撤图流程，图上的人/物一并销毁 —— 所以假人问题在这条路上也一并没了。
        /// 只在自己这一端有意义：图主那一端没有这块地的镜像图，直接空转。
        /// </summary>
        internal static void DropMirrorAt(int tile)
        {
            try
            {
                if (tile < 0)
                {
                    return;
                }
                Map map;
                if (!MirrorByTile.TryGetValue(tile, out map) || map == null)
                {
                    RimLog.Message(Prefix + " mirror drop: no mirror at tile=" + tile + " (nothing to do)");
                    return;
                }
                // 曾经在这里加过"图上还有我的人就不撤"的闸 —— 那是错的，已经删掉。
                // 错在哪：撤图删的是**我这一端的那张地图副本**，真人一直在图主那台机器上。
                // 撤我这边的图碰不到对面的人，所以不存在"把自己人删了"。
                // 更关键的是：镜像图上那几个人本来就是照片，跟世界地图上已经生成的远行队是同一批人，
                // 拿照片上的人数去决定撤不撤，等于让假的去证明真的，方向反了（用户 2026-12-03 指出）。
                // 现在的口径：回程远行队在世界地图上生成 = 撤图，无条件。
                MirrorByTile.Remove(tile);
                // 我这边不看了 —— 告诉图主停发，否则位置流会一直往一个已经撤图的进程里灌。
                SendUnwatch(tile);
                Dictionary<int, Pawn> table;
                if (PawnsByTile.TryGetValue(tile, out table) && table != null)
                {
                    foreach (KeyValuePair<int, Pawn> pair in table)
                    {
                        Motions.Remove(pair.Key);
                    }
                }
                PawnsByTile.Remove(tile);
                // 这张图上我们自己造的进度条 Mote 要一并收掉，否则撤图时它们还挂在
                // 一个已经要被销毁的地图上（原版销毁地图会顺手清，但那之前一帧就够炸一次）。
                DropBarMotesAtTile(tile);
                DropVitalAtTile(tile);
                MapMirror.Unregister(map, tile);
                // 撤图时把这张图上的循环音与状态 effecter 租约一起收掉，否则它们会一直响/挂到租约过期。
                VisualRebuild.DropMap(map);
                try
                {
                    if (Find.ColonistBar != null)
                    {
                        Find.ColonistBar.MarkColonistsDirty();
                    }
                }
                catch
                {
                }
                int index = map.Index;
                if (Current.Game != null && Current.Game.Maps.Contains(map))
                {
                    // 原版撤图：销毁图上所有东西、从地图列表里去掉，顺便处理"人正看着这张图"的情况。
                    Current.Game.DeinitAndRemoveMap(map, false);
                }
                RimLog.Message(Prefix + " mirror drop: tile=" + tile + " map index=" + index +
                               " removed from the map list");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror drop failed tile=" + tile + ": " + e);
            }
        }

        internal static bool IsWatched(Map map)        {
            if (map == null || WatchedTiles.Count == 0)
            {
                return false;
            }
            int tile = TileOf(map);
            return tile >= 0 && WatchedTiles.Contains(tile);
        }

        private static int TileOf(Map map)
        {
            WorldObject parent = map != null && map.info != null ? map.info.parent : null;
            return parent != null && parent.Tile.Valid ? parent.Tile.tileId : -1;
        }

        /// <summary>Every frame from Patch_RootPlayUpdate; the tick counter does the throttling.</summary>
        /// <summary>
        /// Read-only. Answers one question: a mirrored pawn that exists, is registered and is
        /// unfogged still never reaches the screen — which of DynamicDrawManager.CullJob's four
        /// conditions is dropping it?
        ///
        /// Two are already known not to fire for our pawns: the cell is in bounds (they were
        /// spawned onto it) and ThingDef.hideAtSnowOrSandDepth defaults to 99999f while the job
        /// only applies it when it is below 1f. What is left is
        ///     !drawOffscreen &amp;&amp; !viewRect.Overlaps(coarseBounds)
        /// so this prints the camera rect, the pawn's own bounds, whether they overlap, and the
        /// draw-list membership — the four inputs that decision is made from.
        ///
        /// It must never call EnsureGraphicsInitialized or otherwise push the renderer: doing that
        /// from outside the draw loop is what corrupted the native heap on 2026-12-03 01:27.
        /// </summary>
        private static void DiagnoseForeignPawns(long nowMs)
        {
            if (!RimLog.DiagOn)
            {
                return; // 默认不打：这几行一局能刷一千多行，把错误埋了（-peaceorwar-diag 打开）
            }
            if (nowMs - _lastDiagMs < 5000L)
            {
                return;
            }
            _lastDiagMs = nowMs;
            try
            {
                foreach (KeyValuePair<int, Map> pair in MirrorByTile)
                {
                    Map map = pair.Value;
                    if (map == null || map.mapPawns == null)
                    {
                        continue;
                    }
                    CellRect view = Find.CameraDriver != null ? Find.CameraDriver.CurrentViewRect : CellRect.Empty;
                    IReadOnlyList<Pawn> all = map.mapPawns.AllPawns;
                    int shown = 0;
                    for (int i = 0; i < all.Count && shown < 8; i++)
                    {
                        Pawn p = all[i];
                        if (p == null || p.Faction == null || p.Faction == Faction.OfPlayer)
                        {
                            continue;
                        }
                        bool inDrawList = false;
                        IReadOnlyList<Thing> drawThings = map.dynamicDrawManager != null
                                                          ? map.dynamicDrawManager.DrawThings
                                                          : null;
                        if (drawThings != null)
                        {
                            for (int d = 0; d < drawThings.Count; d++)
                            {
                                if (drawThings[d] == p)
                                {
                                    inDrawList = true;
                                    break;
                                }
                            }
                        }
                        IntVec3 at;
                        try
                        {
                            at = p.DrawPos.ToIntVec3();
                        }
                        catch
                        {
                            at = p.Position;
                        }
                        IntVec2 size = p.def != null ? p.def.size : IntVec2.One;
                        CellRect bounds = new CellRect(at.x, at.z,
                                                       Math.Max(1, size.x), Math.Max(1, size.z));
                        bool overlaps = view.Width > 0 && view.Height > 0
                                        && bounds.maxX >= view.minX && bounds.minX <= view.maxX
                                        && bounds.maxZ >= view.minZ && bounds.minZ <= view.maxZ;
                        bool treeResolved;
                        try
                        {
                            treeResolved = p.Drawer != null && p.Drawer.renderer != null
                                           && p.Drawer.renderer.renderTree != null
                                           && p.Drawer.renderer.renderTree.Resolved;
                        }
                        catch
                        {
                            treeResolved = false;
                        }
                        RimLog.Message(Prefix + " mirror diag tile=" + pair.Key +
                                       " id=" + p.thingIDNumber +
                                       " faction=" + p.Faction.loadID +
                                       " pos=" + p.Position +
                                       " drawAt=" + at +
                                       " spawned=" + p.Spawned +
                                       " inDrawList=" + inDrawList +
                                       " treeResolved=" + treeResolved +
                                       " view=" + view.minX + "," + view.minZ + ".." + view.maxX + "," + view.maxZ +
                                       " bounds=" + bounds.minX + "," + bounds.minZ + ".." + bounds.maxX + "," + bounds.maxZ +
                                       " overlapsView=" + overlaps +
                                       " fogged=" + (map.fogGrid != null && map.fogGrid.IsFogged(at)));
                        shown++;
                    }
                    RimLog.Message(Prefix + " mirror diag tile=" + pair.Key + " totalPawns=" + all.Count +
                                   " foreignShown=" + shown + " view=" + view.minX + "," + view.minZ +
                                   ".." + view.maxX + "," + view.maxZ);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror diag failed: " + e.Message);
            }
        }

        private static long _lastDiagMs;
    }
}
