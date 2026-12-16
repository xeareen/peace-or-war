using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
// LordManager / Lord 在 Verse.AI.Group：FormingLords() 要数「正组建中的远行队 lord」。
using Verse.AI.Group;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 「主机派不出远行队」现场探针。全部只读：
    ///   · 不写 __result，不 return false，不动任何游戏状态字段；
    ///   · 每个补丁体都包 try/catch，异常只落一行日志，绝不冒回原版；
    ///   · 目标方法用 AccessTools 运行时取，取不到就打一行 "method not found" 并放弃该类，不抛。
    ///
    /// 三段日志对应链路的三跳（1.7.5028 反编译核对过的签名见各 Patch 方法上方）：
    ///   1) 世界图 gizmo：按钮有没有被产出、以及没产出的原因（节流：变化才打 / 5 秒补一条）；
    ///   2) Dialog_FormCaravan.TryFormAndSendCaravan 的返回值：玩家点「确认」之后原版到底收没收；
    ///   3) CaravanFormingUtility.StartFormingCaravan 与 FormAndCreateCaravan：
    ///      组建 lord 有没有建、世界对象 Caravan 有没有真的生成（CaravanSync 的
    ///      "caravan route sent" 只在世界里真有一支 Caravan 时才会走 TrackOwned 打出来）。
    ///
    /// 挂载入口是这个类自己的静态构造（[StaticConstructorOnStartup]），不经过 Bootstrap ——
    /// 本文件是纯新增，不改任何已有文件。
    /// </summary>
    [StaticConstructorOnStartup]
    public static class CaravanFormProbe
    {
        /// <summary>日志前缀，和项目里其它诊断行同源（Bootstrap.Prefix = "[PeaceOrWar]"）。</summary>
        private const string Tag = Bootstrap.Prefix + " caravan probe: ";

        /// <summary>
        /// 强制补一条的 tick 间隔。TryGetCaravanGizmo 每帧都被 WorldUIOnGUI 调，
        /// 不节流会把日志刷爆；300 tick ≈ 5 秒游戏时间。
        /// </summary>
        private const int ForceTicks = 300;

        /// <summary>
        /// 强制补一条的墙钟间隔。理由：暂停时 Find.TickManager.TicksGame 不走，
        /// 只靠 tick 间隔的话"玩家开着世界图暂停着看按钮"这个最需要现场的状态会一条都不打。
        /// </summary>
        private const long ForceMs = 5000L;

        /// <summary>上一次打印的 gizmo 关键值拼串；相等就说明这一帧没新信息。</summary>
        private static string _lastGizmoBody;

        /// <summary>上一次打印时的 TicksGame（-1 = 当时没有 tick manager）。</summary>
        private static int _lastGizmoTick = int.MinValue;

        /// <summary>上一次打印时的墙钟毫秒，暂停时靠它补活口。</summary>
        private static long _lastGizmoMs = long.MinValue;

        /// <summary>
        /// TryGetCaravanGizmo 进入次数。它只在世界图 UI 绘制里被调：
        /// 这个数不动 = 原版根本没走到这一步（人在殖民地地图 / 不在世界图），
        /// 而不是"走到了但没产出按钮"。这是 Prefix 存在的唯一目的。
        /// </summary>
        private static long _gizmoCalls;

        /// <summary>
        /// 上一次看到的 Find.WorldSelector.SelectedObjects.Count（int.MinValue = 还没比过）。
        /// "selcount" 那条一次性日志只在它变化时打，专门抓"点击那一瞬间"发生了什么 ——
        /// 这条不跟 gizmo 主行的节流走，因为它要的就是"变化那一下"，而主行拼串相同的帧会被节流吃掉。
        /// </summary>
        private static int _lastSelCount = int.MinValue;

        /// <summary>StartFormingCaravan 进入前 Find.WorldObjects.Caravans.Count（-1 = 没取到）。</summary>
        private static int _caravansBeforeStart = -1;

        /// <summary>StartFormingCaravan 进入前正组建中的远行队 lord 数。</summary>
        private static int _lordsBeforeStart = -1;

        /// <summary>StartFormingCaravan 进入前从参数里数出来的 pawn 数。</summary>
        private static int _pawnsAtStart = -1;

        /// <summary>FormAndCreateCaravan 进入前 Caravans.Count（-1 = 没取到）。</summary>
        private static int _caravansBeforeCreate = -1;

        // ── Dialog_FormCaravan 的私有字段：只在按下确认那一刻读一次，全部只读 ──
        /// <summary>map：这张图是不是玩家老家、uniqueID 多少，决定"从哪儿出发"这条分支走不走得到。</summary>
        private static readonly FieldInfo FDialogMap = AccessTools.Field(typeof(Dialog_FormCaravan), "map");

        /// <summary>reform：true 时原版走 TryReformCaravan，根本不会调 TryFormAndSendCaravan（日志里必须能看出这一点）。</summary>
        private static readonly FieldInfo FDialogReform = AccessTools.Field(typeof(Dialog_FormCaravan), "reform");

        /// <summary>startingTile：CheckForErrors 里 !reform &amp;&amp; !startingTile.Valid 直接拒绝。</summary>
        private static readonly FieldInfo FDialogStartTile = AccessTools.Field(typeof(Dialog_FormCaravan), "startingTile");

        /// <summary>destinationTile：MustChooseRoute 且它无效时也直接拒绝；空目标 = 原版不给发。</summary>
        private static readonly FieldInfo FDialogDestTile = AccessTools.Field(typeof(Dialog_FormCaravan), "destinationTile");

        /// <summary>canChooseRoute：决定"必须选路线"这条前置条件是否生效。</summary>
        private static readonly FieldInfo FDialogCanChooseRoute = AccessTools.Field(typeof(Dialog_FormCaravan), "canChooseRoute");

        /// <summary>
        /// WorldGizmoUtility.settlements：private static 的"玩家老家 MapParent"缓存。
        /// TryGetCaravanGizmo 里 `if (settlements.Count == 0) return false;`，
        /// 所以这个数是 0 就等于"这一帧永远不会有远行队按钮" —— 只读它，不调用它的 RefreshSettlements。
        /// </summary>
        private static readonly FieldInfo FGizmoSettlements = AccessTools.Field(typeof(WorldGizmoUtility), "settlements");

        static CaravanFormProbe()
        {
            try
            {
                // 单独的 Harmony id：和 Bootstrap 的 "xeareen.peaceorwar" 分开，
                // 这样 Bootstrap 里那些 patch probe 统计不会被这组观测钩子污染。
                var harmony = new Harmony("xeareen.peaceorwar.caravanprobe");
                PatchGizmo(harmony);
                PatchDialogConfirm(harmony);
                PatchStartForming(harmony);
                PatchFormAndCreate(harmony);
                // 第 5 组：世界图选中的来源（只记谁调的 Select / ClearSelection，回答
                // 「玩家的这一下点击是走哪条原版路径进来的」）。
                PatchSelectionTrace(harmony);
                RimLog.Message(Tag + "armed");
            }
            catch (Exception e)
            {
                Fail("static ctor", e);
            }
        }

        // ────────────────────────────────────────────────────────────────────
        // 1) 世界图「组建远行队」按钮的产生条件
        //    原版：public static bool RimWorld.Planet.WorldGizmoUtility.TryGetCaravanGizmo(out Gizmo gizmo)
        // ────────────────────────────────────────────────────────────────────
        private static void PatchGizmo(Harmony harmony)
        {
            MethodInfo target = AccessTools.Method(typeof(WorldGizmoUtility), "TryGetCaravanGizmo");
            if (target == null)
            {
                RimLog.Message(Tag + "method not found RimWorld.Planet.WorldGizmoUtility.TryGetCaravanGizmo");
                return;
            }

            MethodInfo pre = AccessTools.Method(typeof(CaravanFormProbe), nameof(GizmoPrefix));
            MethodInfo post = AccessTools.Method(typeof(CaravanFormProbe), nameof(GizmoPostfix));
            if (pre == null || post == null)
            {
                RimLog.Message(Tag + "method not found PeaceOrWar.Net.CaravanFormProbe.GizmoPrefix/GizmoPostfix");
                return;
            }

            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(pre), postfix: new HarmonyMethod(post));
                RimLog.Message(Tag + "hooked WorldGizmoUtility.TryGetCaravanGizmo");
            }
            catch (Exception e)
            {
                Fail("hook gizmo", e);
            }
        }

        /// <summary>进入计数。不打印任何东西 —— 行只有一行，在 Postfix 里出。</summary>
        private static void GizmoPrefix()
        {
            try
            {
                _gizmoCalls++;
            }
            catch (Exception e)
            {
                Fail("gizmo prefix", e);
            }
        }

        /// <summary>
        /// 一行说清"这一帧为什么有/没有按钮"。
        /// __result = 原版方法的 bool 返回值（true = 走完了整个函数，可能 gizmo 仍然是 null）；
        /// gizmo    = out 参数的值（null = 世界里没有可点的按钮）。
        /// 这两个必须分开打：settlement 分支里 `return true` 但不赋值 gizmo 是存在的路径。
        /// </summary>
        private static void GizmoPostfix(bool __result, Gizmo gizmo)
        {
            try
            {
                // 选中数量一变就先留一条（不跟下面的节流走）。放在最前面，
                // 因为数量变化那一帧的拼串可能和上一帧完全一样，会被下面的判等吃掉。
                LogSelCountIfChanged();

                string body = DescribeGizmo(__result, gizmo);
                int tick = NowTick();
                long ms = Environment.TickCount64;

                if (string.Equals(body, _lastGizmoBody, StringComparison.Ordinal))
                {
                    // 关键值没变：只有 tick 走了 300 或墙钟走了 5 秒才补一条，证明探针还活着。
                    bool byTick = tick >= 0 && _lastGizmoTick >= 0 && tick - _lastGizmoTick >= ForceTicks;
                    bool byMs = _lastGizmoMs != long.MinValue && ms - _lastGizmoMs >= ForceMs;
                    if (!byTick && !byMs)
                    {
                        return;
                    }

                    _lastGizmoTick = tick;
                    _lastGizmoMs = ms;
                    RimLog.Message(Tag + "gizmo " + body + " forced=1 calls=" + _gizmoCalls + " tick=" + tick);
                    return;
                }

                _lastGizmoBody = body;
                _lastGizmoTick = tick;
                _lastGizmoMs = ms;
                RimLog.Message(Tag + "gizmo " + body + " forced=0 calls=" + _gizmoCalls + " tick=" + tick);
            }
            catch (Exception e)
            {
                Fail("gizmo postfix", e);
            }
        }

        private static string DescribeGizmo(bool ret, Gizmo gizmo)
        {
            var sb = new StringBuilder(192);

            // TilePicker.Active：WorldUIOnGUI 第一句 `if (!Find.TilePicker.Active)`，
            // 为 true 时整段 gizmo 收集都不跑 —— 这一位是"按钮没出来"的第一嫌疑人。
            sb.Append("picker=").Append(BoolText(SafeTilePickerActive()));

            // ForGravship：TryGetCaravanGizmo 里 `if (settlements.Count == 0 || Find.TilePicker.ForGravship) return false;`
            // 选重力船落点时按钮是被主动压掉的，不算故障。
            sb.Append(" gravship=").Append(BoolText(SafeTilePickerGravship()));

            // WorldRoutePlanner.Active：函数第一句 `if (Find.WorldRoutePlanner.Active) return false;`
            // 规划路线期间没按钮是原版设计。
            sb.Append(" planner=").Append(BoolText(SafeRoutePlannerActive()));

            // SelectedTile：选中 tile 决定 `settlement ?? SettlementAt(tile)` 落到哪个据点。
            sb.Append(" selTile=").Append(TileText(SafeSelectedTile()));

            // SelectedObjects 里 Settlement 的明细：原版据分支看 faction（是不是玩家的）、
            // 看 Map 是否为 null（null 就进不了"从这张图组队"那条），Map 再看 IsPlayerHome/uniqueID/Tile。
            sb.Append(" selObjs=").Append(SafeSelectedCount());
            sb.Append(" settlement=").Append(SafeSettlementText());

            // selObjs 只说"有几个"，这一位说清"那两个分别是谁"：
            // 每个对象打 类型名|label|tile|fid|map，对象之间 ", " 分隔。
            // 一次点击选中两个据点时，原版只取最后一个 Settlement，所以顺序（谁在前谁在后）本身就是证据。
            sb.Append(" selList=").Append(SafeSelListText());

            // PlanetLayer.Selected.Def.canFormCaravans：函数第二句就 return false。
            // 换层（太空/轨道层）时这一位是 0，按钮本来就不该有。
            sb.Append(" layerCanForm=").Append(BoolText(SafeLayerCanForm()));

            // settlements.Count：private static 缓存，为 0 时后面所有分支都到不了，直接 return false。
            sb.Append(" homeMaps=").Append(SafeHomeMapCountText());

            // Faction.OfPlayerSilentFail：原版用它判 `settlement.Faction != Faction.OfPlayer`，
            // 它 null（客户端没拿到派系 / 主机派系没落地）时会走 SendToTileGizmo 而不是组队按钮。
            sb.Append(" ofplayer=").Append(FactionText(Faction.OfPlayerSilentFail));

            sb.Append(" ret=").Append(ret ? "1" : "0");
            sb.Append(" gizmo=").Append(GizmoText(gizmo));
            if (gizmo is Command cmd)
            {
                // disabled：按钮产出了但被置灰时玩家看到的是"点不动"，和"没有按钮"在屏幕上很像。
                sb.Append(" disabled=").Append(cmd.Disabled ? "1" : "0");
                if (!string.IsNullOrEmpty(cmd.disabledReason))
                {
                    sb.Append(" reason=").Append(Clip(cmd.disabledReason, 48));
                }
            }

            return sb.ToString();
        }

        // ────────────────────────────────────────────────────────────────────
        // 2) 玩家点「确认」之后原版到底收没收
        //    原版：private bool RimWorld.Dialog_FormCaravan.TryFormAndSendCaravan()
        //    注意：这个类在 1.7.5028 里是 RimWorld 命名空间，不在 RimWorld.Planet。
        // ────────────────────────────────────────────────────────────────────
        private static void PatchDialogConfirm(Harmony harmony)
        {
            MethodInfo target = AccessTools.Method(typeof(Dialog_FormCaravan), "TryFormAndSendCaravan");
            if (target == null)
            {
                RimLog.Message(Tag + "method not found RimWorld.Dialog_FormCaravan.TryFormAndSendCaravan");
                return;
            }

            MethodInfo post = AccessTools.Method(typeof(CaravanFormProbe), nameof(DialogConfirmPostfix));
            if (post == null)
            {
                RimLog.Message(Tag + "method not found PeaceOrWar.Net.CaravanFormProbe.DialogConfirmPostfix");
                return;
            }

            try
            {
                harmony.Patch(target, postfix: new HarmonyMethod(post));
                RimLog.Message(Tag + "hooked Dialog_FormCaravan.TryFormAndSendCaravan");
            }
            catch (Exception e)
            {
                Fail("hook dialog", e);
            }
        }

        private static void DialogConfirmPostfix(Dialog_FormCaravan __instance, bool __result)
        {
            try
            {
                bool reform = FieldBool(FDialogReform, __instance);
                bool canChooseRoute = FieldBool(FDialogCanChooseRoute, __instance);
                PlanetTile start = FieldTile(FDialogStartTile, __instance);
                PlanetTile dest = FieldTile(FDialogDestTile, __instance);
                Map map = FieldObject<Map>(FDialogMap, __instance);

                int pawns = -1;
                int ownerOk = -1;
                string mass = "?";
                try
                {
                    if (__instance.transferables != null)
                    {
                        // 和原版同一条取人逻辑，避免自己另写一套数出不一样的人头。
                        List<Pawn> chosen = TransferableUtility.GetPawnsFromTransferables(__instance.transferables);
                        pawns = chosen.Count;
                        Faction me = Faction.OfPlayerSilentFail;
                        if (me != null)
                        {
                            // CheckForErrors 要求至少一个 IsOwner 且未倒地的人；这里只数，不改任何东西。
                            int n = 0;
                            for (int i = 0; i < chosen.Count; i++)
                            {
                                Pawn p = chosen[i];
                                if (p != null && !p.Downed && CaravanUtility.IsOwner(p, me))
                                {
                                    n++;
                                }
                            }

                            ownerOk = n;
                        }
                    }
                }
                catch (Exception)
                {
                    // 数人失败不该毁掉整行；下面照打，pawns=-1 就是"没数出来"。
                }

                try
                {
                    // mass：CheckForErrors 里 !reform && MassUsage > MassCapacity 会直接拒绝并弹提示。
                    if (!reform && __instance.transferables != null)
                    {
                        mass = __instance.MassUsage.ToString("0.#") + "/" + __instance.MassCapacity.ToString("0.#");
                    }
                }
                catch (Exception)
                {
                    mass = "?";
                }

                RimLog.Message(Tag + "dialog confirm" +
                               " reform=" + BoolText(reform) +
                               " canChooseRoute=" + BoolText(canChooseRoute) +
                               " pawns=" + pawns +
                               " ownerOk=" + ownerOk +
                               " mass=" + mass +
                               " startTile=" + TileText(start) +
                               " destTile=" + TileText(dest) +
                               " hasDest=" + BoolText(dest.Valid) +
                               " map=" + MapText(map) +
                               " caravans=" + CaravansCount() +
                               " formingLords=" + FormingLords() +
                               " result=" + BoolText(__result));
            }
            catch (Exception e)
            {
                Fail("dialog postfix", e);
            }
        }

        // ────────────────────────────────────────────────────────────────────
        // 3a) 组建 lord 有没有建起来
        //     原版：public static void RimWorld.Planet.CaravanFormingUtility.StartFormingCaravan(
        //             List<Pawn> pawns, List<Pawn> downedPawns, Faction faction,
        //             List<TransferableOneWay> transferables, IntVec3 meetingPoint, IntVec3 exitSpot,
        //             PlanetTile startingTile, PlanetTile destinationTile)
        // ────────────────────────────────────────────────────────────────────
        private static void PatchStartForming(Harmony harmony)
        {
            MethodInfo target = AccessTools.Method(typeof(CaravanFormingUtility), "StartFormingCaravan");
            if (target == null)
            {
                RimLog.Message(Tag + "method not found RimWorld.Planet.CaravanFormingUtility.StartFormingCaravan");
                return;
            }

            MethodInfo pre = AccessTools.Method(typeof(CaravanFormProbe), nameof(StartFormingPrefix));
            MethodInfo post = AccessTools.Method(typeof(CaravanFormProbe), nameof(StartFormingPostfix));
            if (pre == null || post == null)
            {
                RimLog.Message(Tag + "method not found PeaceOrWar.Net.CaravanFormProbe.StartFormingPrefix/StartFormingPostfix");
                return;
            }

            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(pre), postfix: new HarmonyMethod(post));
                RimLog.Message(Tag + "hooked CaravanFormingUtility.StartFormingCaravan");
            }
            catch (Exception e)
            {
                Fail("hook start forming", e);
            }
        }

        private static void StartFormingPrefix(List<Pawn> pawns)
        {
            try
            {
                _caravansBeforeStart = CaravansCount();
                _lordsBeforeStart = FormingLords();
                _pawnsAtStart = pawns == null ? -1 : pawns.Count;
            }
            catch (Exception e)
            {
                Fail("start forming prefix", e);
            }
        }

        private static void StartFormingPostfix(List<Pawn> downedPawns, PlanetTile startingTile, PlanetTile destinationTile)
        {
            try
            {
                RimLog.Message(Tag + "start forming" +
                               " pawns=" + _pawnsAtStart +
                               " downed=" + (downedPawns == null ? -1 : downedPawns.Count) +
                               " startTile=" + TileText(startingTile) +
                               " startValid=" + BoolText(startingTile.Valid) +
                               " destTile=" + TileText(destinationTile) +
                               " caravans=" + _caravansBeforeStart + "->" + CaravansCount() +
                               " formingLords=" + _lordsBeforeStart + "->" + FormingLords());
            }
            catch (Exception e)
            {
                Fail("start forming postfix", e);
            }
        }

        // ────────────────────────────────────────────────────────────────────
        // 3b) 世界对象 Caravan 有没有真的生成（CaravanSync 的 "caravan route sent" 只在这之后才有）
        //     原版：public static void RimWorld.Planet.CaravanFormingUtility.FormAndCreateCaravan(
        //             IEnumerable<Pawn> pawns, Faction faction, PlanetTile exitFromTile,
        //             PlanetTile directionTile, PlanetTile destinationTile)
        //
        //     附加说明：这一条是任务书之外多加的只读 Postfix。没有它，"组建 lord 起来了"
        //     和"Caravan 世界对象生成了"在日志里分不开，而后者才是 CaravanSync 会去发
        //     "caravan route sent ..." 的唯一前提。
        // ────────────────────────────────────────────────────────────────────
        private static void PatchFormAndCreate(Harmony harmony)
        {
            MethodInfo target = AccessTools.Method(typeof(CaravanFormingUtility), "FormAndCreateCaravan");
            if (target == null)
            {
                RimLog.Message(Tag + "method not found RimWorld.Planet.CaravanFormingUtility.FormAndCreateCaravan");
                return;
            }

            MethodInfo pre = AccessTools.Method(typeof(CaravanFormProbe), nameof(FormAndCreatePrefix));
            MethodInfo post = AccessTools.Method(typeof(CaravanFormProbe), nameof(FormAndCreatePostfix));
            if (pre == null || post == null)
            {
                RimLog.Message(Tag + "method not found PeaceOrWar.Net.CaravanFormProbe.FormAndCreatePrefix/FormAndCreatePostfix");
                return;
            }

            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(pre), postfix: new HarmonyMethod(post));
                RimLog.Message(Tag + "hooked CaravanFormingUtility.FormAndCreateCaravan");
            }
            catch (Exception e)
            {
                Fail("hook form and create", e);
            }
        }

        private static void FormAndCreatePrefix()
        {
            try
            {
                _caravansBeforeCreate = CaravansCount();
            }
            catch (Exception e)
            {
                Fail("form and create prefix", e);
            }
        }

        private static void FormAndCreatePostfix(Faction faction, PlanetTile exitFromTile, PlanetTile directionTile,
                                                 PlanetTile destinationTile)
        {
            try
            {
                RimLog.Message(Tag + "caravan created" +
                               " faction=" + FactionText(faction) +
                               " exitTile=" + TileText(exitFromTile) +
                               " dirTile=" + TileText(directionTile) +
                               " destTile=" + TileText(destinationTile) +
                               " caravans=" + _caravansBeforeCreate + "->" + CaravansCount() +
                               " labels=" + RecentCaravanLabels(3));
            }
            catch (Exception e)
            {
                Fail("form and create postfix", e);
            }
        }

        // ────────────────────────────────────────────────────────────────────
        // 5) 世界图选中的来源：这一次点击到底走了哪条原版路径
        //
        //    为什么要这条：现场只知道「选区从 Colony 变成 Colony 2、按钮从 Form caravan 变成
        //    Send caravan」，缺的正是「这次选中是谁调的」。光数 Select 的次数分不清是
        //    SelectUnderMouse（单击）、SelectInsideDragBox（拖框）、
        //    SelectAllMatchingObjectUnderMouseOnScreen（双击），还是
        //    CameraJumper.TrySelectInternal / WorldSearch 那条外部路。这条只记「谁调的
        //    Select / 谁调的 ClearSelection」，不判对错、不拦路径、不写 __result。
        //
        //    反编译核对的真实签名（C:\steam\steamapps\common\RimWorld\Assembly-CSharp.dll，
        //    FileVersion 1.7.9833.26819；编译期引用的 Krafs.Rimworld.Ref 1.7.5028-unstable
        //    里签名一致，见 ref\net10.0\Assembly-CSharp.dll）：
        //      public  void Select(WorldObject obj, bool playSound = true)   WorldSelector.cs:221
        //      public  void ClearSelection()                                 WorldSelector.cs:206
        //      private void SelectUnderMouse(bool canSelectTile = true)      WorldSelector.cs:355
        //      private void SelectInsideDragBox()                            WorldSelector.cs:250
        //    注意 Select 的第一个参数是 WorldObject（不是 object），还多一个 playSound；
        //    照 `Select(object obj)` 写会挂不上。
        //
        //    节流：这四个入口只由鼠标/键盘事件触发（HandleWorldClicks:186-196、
        //    WorldSelectorOnGUI:135-139），不存在每帧调用的入口，所以每条都打、不节流。
        //    唯一会连着出两条的情况是 SelectInsideDragBox 内部在 :302 又调一次
        //    SelectUnderMouse —— 那是真事，不是重复。
        // ────────────────────────────────────────────────────────────────────

        /// <summary>选中来源日志的前缀。和 gizmo 那组（Tag）分开，方便单独 grep "sel trace"。</summary>
        private const string SelTag = Bootstrap.Prefix + " sel trace: ";

        private static void PatchSelectionTrace(Harmony harmony)
        {
            PatchSelMethod(harmony, "Select", nameof(SelectTracePostfix), false);
            PatchSelMethod(harmony, "ClearSelection", nameof(ClearTracePostfix), false);
            PatchSelMethod(harmony, "SelectUnderMouse", nameof(UnderMouseTracePrefix), true);
            PatchSelMethod(harmony, "SelectInsideDragBox", nameof(DragBoxTracePrefix), true);
        }

        /// <summary>
        /// 挂一个只读的观测钩子。格式和上面 1)~3b) 那几段一致：目标取不到就留一行
        /// "method not found" 然后放弃这一条，绝不抛。
        /// isPrefix=true 的那两个必须让补丁体 return true 放行原版（见各自的实现）。
        /// </summary>
        private static void PatchSelMethod(Harmony harmony, string targetName, string patchName, bool isPrefix)
        {
            try
            {
                // AccessTools.Method 带 NonPublic：SelectUnderMouse / SelectInsideDragBox 是 private。
                MethodInfo target = AccessTools.Method(typeof(WorldSelector), targetName);
                if (target == null)
                {
                    RimLog.Message(SelTag + "method not found RimWorld.Planet.WorldSelector." + targetName);
                    return;
                }

                MethodInfo patch = AccessTools.Method(typeof(CaravanFormProbe), patchName);
                if (patch == null)
                {
                    RimLog.Message(SelTag + "method not found PeaceOrWar.Net.CaravanFormProbe." + patchName);
                    return;
                }

                if (isPrefix)
                {
                    harmony.Patch(target, prefix: new HarmonyMethod(patch));
                }
                else
                {
                    harmony.Patch(target, postfix: new HarmonyMethod(patch));
                }

                RimLog.Message(SelTag + "hooked RimWorld.Planet.WorldSelector." + targetName +
                               " as " + (isPrefix ? "prefix" : "postfix"));
            }
            catch (Exception e)
            {
                Fail("hook sel " + targetName, e);
            }
        }

        /// <summary>
        /// public void WorldSelector.Select(WorldObject obj, bool playSound = true) 的 Postfix。
        /// 为什么需要：Select 是「选区被加了一个对象」的唯一入口，记下调用者就等于记下
        /// 「这次选中是哪条路径干的」。参数只取 obj（playSound 与本条无关，不声明它就够了）。
        /// 只读：不改 obj、不改 __result、不 return false。
        /// </summary>
        private static void SelectTracePostfix(WorldObject obj)
        {
            try
            {
                RimLog.Message(SelTag + "Select obj=" + SelObjText(obj) +
                               " tile=" + SelTileText(obj) +
                               " from=" + CallerText("Select"));
            }
            catch (Exception e)
            {
                Fail("sel select postfix", e);
            }
        }

        /// <summary>
        /// public void WorldSelector.ClearSelection() 的 Postfix。
        /// 为什么需要：清空只发生在 ClearSelection（WorldSelector.cs:206-211）和
        /// SelectedLayer 的 setter 里，所以「谁清的空」直接决定「下一步谁重新选的」。
        /// 只读。
        /// </summary>
        private static void ClearTracePostfix()
        {
            try
            {
                RimLog.Message(SelTag + "Clear from=" + CallerText("ClearSelection"));
            }
            catch (Exception e)
            {
                Fail("sel clear postfix", e);
            }
        }

        /// <summary>
        /// private void WorldSelector.SelectUnderMouse(bool canSelectTile = true) 的 Prefix。
        /// 为什么需要：这是「单击选中」那条路的唯一入口（HandleWorldClicks:191），
        /// 打上鼠标像素坐标就能和截图对照，证明这一下点的是哪个图标。
        /// 只打日志：必须 return true 放行原版，一个字节都不拦。
        /// </summary>
        private static bool UnderMouseTracePrefix()
        {
            try
            {
                // tile= 是「进这个方法之前」的选中地块（Prefix 在原版方法体之前跑），
                // mouseTile= 是鼠标底下那个地块，两者对照才看得出这次点击落在哪。
                RimLog.Message(SelTag + "path=UnderMouse " + CursorText() +
                               " tile=" + SafeSelectedTile().tileId +
                               " mouseTile=" + MouseTileText());
            }
            catch (Exception e)
            {
                Fail("sel under mouse prefix", e);
            }

            return true;
        }

        /// <summary>
        /// private void WorldSelector.SelectInsideDragBox() 的 Prefix。
        /// 为什么需要：拖框这条路（HandleWorldClicks:195）会把矩形内所有世界对象逐个
        /// Select（:293-297），据点不过派系过滤 —— 正好是「一次点击选中两个据点」的嫌疑路径。
        /// 只打日志：必须 return true 放行原版。
        /// </summary>
        private static bool DragBoxTracePrefix()
        {
            try
            {
                RimLog.Message(SelTag + "path=DragBox " + CursorText() +
                               " tile=" + SafeSelectedTile().tileId +
                               " mouseTile=" + MouseTileText());
            }
            catch (Exception e)
            {
                Fail("sel drag box prefix", e);
            }

            return true;
        }

        /// <summary>
        /// 鼠标像素坐标。Input.mousePosition 是 Unity 屏幕坐标（原点左下），
        /// 同时给出左上原点的换算值，方便直接和截图 / 客户区对位。
        /// tl 的 y = Screen.height - y；RimWorld 全屏无边框时它就是客户区坐标。
        /// </summary>
        private static string CursorText()
        {
            try
            {
                Vector3 m = Input.mousePosition;
                int x = (int)m.x;
                int y = (int)m.y;
                int h = Screen.height;
                return "cursor=" + x + "," + y +
                       " tl=" + x + "," + (h - y) +
                       " screen=" + Screen.width + "x" + h;
            }
            catch (Exception)
            {
                return "cursor=? tl=? screen=?";
            }
        }

        /// <summary>鼠标底下那个地块。只在世界图点击时被调用，取不到写 "?"。</summary>
        private static string MouseTileText()
        {
            try
            {
                return GenWorld.MouseTile().tileId.ToString();
            }
            catch (Exception)
            {
                return "?";
            }
        }

        /// <summary>obj 的类型名 + label，形如 "Settlement:Colony 2"（label 复用 SelLabelText 的清洗）。</summary>
        private static string SelObjText(WorldObject o)
        {
            if (o == null)
            {
                return "null:-";
            }

            try
            {
                return o.GetType().Name + ":" + SelLabelText(o);
            }
            catch (Exception)
            {
                return "?:?";
            }
        }

        /// <summary>obj 的地块 id；obj 为 null 或读失败写 "-"。</summary>
        private static string SelTileText(WorldObject o)
        {
            try
            {
                return o == null ? "-" : o.Tile.tileId.ToString();
            }
            catch (Exception)
            {
                return "-";
            }
        }

        /// <summary>
        /// 紧邻的上一帧：跳过本文件的补丁方法自己那一帧，也跳过被 patch 的原版方法那一帧
        /// （Harmony 的 Postfix 是被原版方法内部调起的，所以第 1 帧永远是原版方法本身）。
        /// 输出形如 "WorldSelector.SelectUnderMouse@-"，有 pdb 时是 "…@WorldSelector.cs:191"。
        /// 为什么需要：这是唯一能回答「哪条原版路径」的证据；玩家包里通常没有 pdb，
        /// 所以文件/行号可能退化成 "-"，方法名一定有。
        /// </summary>
        private static string CallerText(string patchedMethod)
        {
            try
            {
                var st = new System.Diagnostics.StackTrace(true);
                for (int i = 0; i < st.FrameCount; i++)
                {
                    System.Diagnostics.StackFrame frame = st.GetFrame(i);
                    if (frame == null)
                    {
                        continue;
                    }

                    MethodBase mb = frame.GetMethod();
                    if (mb == null)
                    {
                        continue;
                    }

                    Type owner = mb.DeclaringType;

                    // 第 0 帧一定是本文件的补丁方法本身。
                    if (owner == typeof(CaravanFormProbe))
                    {
                        continue;
                    }

                    // 原版方法自己那一帧没有信息量：要找的是「谁调了它」。
                    if (owner == typeof(WorldSelector) && mb.Name == patchedMethod)
                    {
                        continue;
                    }

                    string file = null;
                    int line = 0;
                    try
                    {
                        file = frame.GetFileName();
                        line = frame.GetFileLineNumber();
                    }
                    catch (Exception)
                    {
                        file = null;
                        line = 0;
                    }

                    string where = string.IsNullOrEmpty(file) || line <= 0 ? "-" : file + ":" + line;
                    return (owner == null ? "?" : owner.Name) + "." + mb.Name + "@" + where;
                }
            }
            catch (Exception)
            {
                // 取栈失败不影响原版：下面统一回 "?"，不额外刷日志（这里可能每点一次都来）。
            }

            return "?";
        }

        // ────────────────────────────────────────────────────────────────────
        // 只读取值的小工具。全部吞异常：探针自己的读取失败绝不许变成游戏异常。
        // ────────────────────────────────────────────────────────────────────
        private static int NowTick()
        {
            try
            {
                TickManager tm = Find.TickManager;
                return tm == null ? -1 : tm.TicksGame;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static bool SafeTilePickerActive()
        {
            try
            {
                TilePicker picker = Find.TilePicker;
                return picker != null && picker.Active;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool SafeTilePickerGravship()
        {
            try
            {
                TilePicker picker = Find.TilePicker;
                return picker != null && picker.ForGravship;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool SafeRoutePlannerActive()
        {
            try
            {
                WorldRoutePlanner planner = Find.WorldRoutePlanner;
                return planner != null && planner.Active;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static PlanetTile SafeSelectedTile()
        {
            try
            {
                WorldSelector selector = Find.WorldSelector;
                return selector == null ? PlanetTile.Invalid : selector.SelectedTile;
            }
            catch (Exception)
            {
                return PlanetTile.Invalid;
            }
        }

        private static int SafeSelectedCount()
        {
            try
            {
                List<WorldObject> objs = Find.WorldSelector == null ? null : Find.WorldSelector.SelectedObjects;
                return objs == null ? -1 : objs.Count;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        private static bool SafeLayerCanForm()
        {
            try
            {
                PlanetLayer layer = PlanetLayer.Selected;
                return layer != null && layer.Def != null && layer.Def.canFormCaravans;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string SafeHomeMapCountText()
        {
            try
            {
                if (FGizmoSettlements == null)
                {
                    return "n/a";
                }

                var list = FGizmoSettlements.GetValue(null) as List<MapParent>;
                return list == null ? "n/a" : list.Count.ToString();
            }
            catch (Exception)
            {
                return "n/a";
            }
        }

        private static string SafeSettlementText()
        {
            try
            {
                WorldSelector selector = Find.WorldSelector;
                List<WorldObject> objs = selector == null ? null : selector.SelectedObjects;
                if (objs == null)
                {
                    return "none";
                }

                Settlement last = null;
                for (int i = 0; i < objs.Count; i++)
                {
                    Settlement s = objs[i] as Settlement;
                    if (s != null)
                    {
                        // 原版也是这个顺序：循环里后找到的覆盖前一个。
                        last = s;
                    }
                }

                if (last == null)
                {
                    return "none";
                }

                Map m = null;
                try
                {
                    m = last.Map;
                }
                catch (Exception)
                {
                    m = null;
                }

                var sb = new StringBuilder(96);
                sb.Append("[name=").Append(Clip(SafeLabel(last), 40));
                sb.Append(";fid=").Append(FactionText(last.Faction));
                if (m == null)
                {
                    // map 为 null：原版 `else if (settlement.Map != null)` 不成立，
                    // settlement.Faction 又是玩家的 -> 这个分支会 return true 但 gizmo 仍是 null。
                    sb.Append(";map=null;home=-;uid=-;tile=-");
                }
                else
                {
                    sb.Append(";map=ok;home=").Append(m.IsPlayerHome ? "1" : "0");
                    sb.Append(";uid=").Append(m.uniqueID);
                    sb.Append(";tile=").Append(m.Tile.tileId);
                }

                sb.Append("]");
                return sb.ToString();
            }
            catch (Exception)
            {
                return "err";
            }
        }

        private static string SafeLabel(WorldObject o)
        {
            try
            {
                return o == null ? "-" : o.Label;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        // ────────────────────────────────────────────────────────────────────
        // 4) 选中列表（本段纯粹是取证，不参与任何判断）
        //
        // 【反编译结论：一次点击为什么会让 SelectedObjects 里出现两个对象】
        // 证据来源：C:\steam\steamapps\common\RimWorld\Assembly-CSharp.dll（FileVersion 1.7.9833.26819，
        // 即本机实际运行的那份），`ilspycmd -t RimWorld.Planet.WorldSelector`。行号指该输出。
        //
        // 0) 先纠一个名字：没有 Verse.WorldSelector。ilspycmd -t Verse.WorldSelector 直接报
        //    "Could not find a type named 'Verse.WorldSelector' ... Did you mean RimWorld.Planet.WorldSelector"。
        //    本文件里 `WorldSelector` 能编过，是靠文件头的 `using RimWorld.Planet;`。
        //
        // 1) SelectedObjects 是**只读属性包着一个可变 List**，没有任何 setter：
        //      private readonly List<WorldObject> selected = new List<WorldObject>();   // :14
        //      public List<WorldObject> SelectedObjects => selected;                     // :77
        //    所以不存在"谁把整个列表替换成两个"这种事。全部写入都是对 selected 的**就地增删**：
        //    Select / Deselect / ClearSelection，外加 SelectedLayer 的 setter（:62-68，换层时
        //    selectedTile = Invalid 且 SelectedObjects.Clear()）。
        //
        // 2) 根因形状：Select() 是**纯追加、永不清空**（:221-238）：
        //      public void Select(WorldObject obj, bool playSound = true)
        //      { ... selectedTile = PlanetTile.Invalid;
        //            if (selected.Count < 80 && !IsSelected(obj)) { ...; selected.Add(obj); ... } }
        //    注意上限常量 MaxNumSelected = 80（:20）。所以"一次点击 -> 2 个对象"只可能是：
        //    某条路径连着调了两次 Select，或者调 Select 之前没 ClearSelection。
        //    清空只发生在 ClearSelection()（:206-211）和 SelectedLayer 的 setter 里。
        //
        // 3) 原版真实存在的三条"一次点击产生多个选中"的路径（都在 WorldSelector 内部）：
        //
        //    (a) 拖框 —— 现场最像这条。HandleWorldClicks（:142-199）里：
        //          mouseDown && button==0 && clickCount==1  ->  dragBox.active = true; dragBox.start = ...   (:148-152)
        //          mouseUp  && button==0 && dragBox.active  ->  if (!dragBox.IsValid) SelectUnderMouse();
        //                                                       else                    SelectInsideDragBox(); (:186-196)
        //        而 WorldDragBox.IsValid => Diagonal > 7f（WorldDragBox.cs:27）—— 阈值只有 **7 像素**：
        //        按下到抬起之间鼠标挪过 8 个像素，这次"点击"就走了拖框分支。
        //        SelectInsideDragBox（:250-304）在 :284 取
        //          WorldObjectSelectionUtility.MultiSelectableWorldObjectsInScreenRectDistinct(dragBox.ScreenRect)
        //        （WorldObjectSelectionUtility.cs:9-30：遍历 Find.WorldObjects.AllWorldObjects，跳过
        //         NeverMultiSelect 与 HiddenBehindTerrainNow()，凡 ScreenPos() 落在矩形内就 yield），
        //        然后在 :293-297 对**整个列表**逐个 Select(list3[num])。
        //        -> 框里有几个世界对象，就选中几个。
        //        据点是可多选的：WorldObject.NeverMultiSelect => def.neverMultiSelect（WorldObject.cs:173），
        //        而 Data/Core/Defs/WorldObjectDefs/WorldObjects.xml 里 Settlement（:37-53）与它继承的
        //        StaticWorldObjectBase（:29-35）都没设 neverMultiSelect -> 默认 false。全程序集也没有任何
        //        类型 override NeverMultiSelect（只有 WorldObject 那一个默认实现）。
        //        关键：:285-292 的派系过滤只在 list3 里**含 Caravan** 时才生效（只留 Faction.OfPlayer 的），
        //        据点不受这个过滤 -> **不同派系的据点会被一起选中**，正好对上现场 fid=16 + fid=17。
        //
        //    (b) Shift 按住 —— SelectUnderMouse（:355-420）的 else 分支（:412-419）：
        //          if (!ShiftIsHeld) ClearSelection();  Select(list[0]);
        //        Shift 按住就跳过清空，Select 追加到旧选中上 -> 1 旧 + 1 新 = 2 个。
        //        ShiftIsHeld（:24-34）读的是 Input.GetKey(LeftShift/RightShift)，是**轮询键盘状态**，
        //        不是事件自带的 shift 位 —— 输入状态被卡住/不同步时会一直"按着 shift"。
        //        注意 SelectUnderMouse 的另外两条出口都会先清：:396-411 走 SelectFirstOrNextFrom，
        //        而 SelectFirstOrNextFrom（:478-519）在 :513 先 ClearSelection() 再 Select -> 只剩 1 个；
        //        :379-395（list.Count==0）也是 ClearSelection 或直接 return。
        //
        //    (c) 双击 —— HandleWorldClicks :153-156：
        //          if (Event.current.clickCount == 2) SelectAllMatchingObjectUnderMouseOnScreen();
        //        -> :427-443 把**同类型**、AllMatchingObjectsOnScreenMatchesWith、
        //        且 VisibleToCameraNow() 的所有世界对象全 Select 一遍。
        //        WorldObject.AllMatchingObjectsOnScreenMatchesWith 默认实现是 `Faction == other.Faction`
        //        （WorldObject.cs:667-670），Settlement 没有 override（Settlement.cs 的 override 列表里没有）。
        //        -> 这条只选**同派系**的。现场 Colony(fid=16) 与 Colony 2(fid=17) 派系不同，
        //        所以双击解释不了这一次；但同派系多据点时它能一次选一片。
        //        另外 clickCount 是 UnityEngine 按"两次 mousedown 间隔"算的，卡顿/排队时
        //        一次物理点击被算成 2 的可能是存在的（见文件末尾 [推测] 那条）。
        //
        // 4) 反向排除（这条很重要，说明 selObjs=2 不是别处塞进来的）：
        //    · SelectFirstOrNextAt / SelectFirstOrNextFrom 都先清空，只留 1 个。
        //    · 全程序集里对 Find.WorldSelector.Select( 的调用点只有三处，且都不是"两次追加"：
        //        CameraJumper.TrySelectInternal          —— ClearSelection 后 Select，1 个（:29078-29086）
        //        WorldSearch 的 ClikedOnElement          —— ClearSelection 后 Select，1 个（:640486-640496）
        //        Verse.Selector.SelectInsideDragBox      —— ColonistBar 上多个**车队**时逐个追加（:669828-669838），
        //                                                  那是地图视图里拖框选车队，且只碰 Caravan。
        //    · PeaceOrWar 自己的代码**完全不写世界选区**：全仓搜 WorldSelector 只有本文件这几处只读读取；
        //      BattleSession.HostDefender.cs:750 那个 ClearSelection 是**地图**的 Find.Selector，两回事。
        //    => 所以 selObjs=2 是原版路径产生的，不是 mod 塞的。
        //       现在缺的只是"哪一条"：这就是 selcount + selList 要钉死的东西。
        //
        // [推测] 用的是本机 1.7.9833.26819 的反编译体；本项目 csproj 编译期引用的是
        //        Krafs.Rimworld.Ref 1.7.5028-unstable（ref 程序集，方法体是 extern 空壳，看不到逻辑），
        //        只能确认 5028 里 SelectInsideDragBox/SelectUnderMouse 存在、SelectedObjects 也是只读属性
        //        （ref 输出 :104/:113/:76）。结论按运行时真跑的那份（9833）写。
        // ────────────────────────────────────────────────────────────────────

        /// <summary>
        /// 选中数量一变就打一条，且只打这一条：
        ///   caravan probe: selcount n=2 objs=[Settlement:Colony, Settlement:Colony 2]
        /// 触发条件：Find.WorldSelector.SelectedObjects.Count != 上一次的值（_lastSelCount）。
        /// 为什么单独走：gizmo 主行的节流判的是"拼串是否相同"，而 1 -> 2 变化那一帧的拼串
        /// 有可能和上一帧仍然一样（例如 selObjs 本来就是 2、只是换成了另外两个对象），会被吃掉。
        /// 局限：Count 相同而成员换了（2 -> 2 换人）这条看不到 —— 那种情况看主行的 selList。
        /// </summary>
        private static void LogSelCountIfChanged()
        {
            try
            {
                WorldSelector selector = Find.WorldSelector;
                List<WorldObject> objs = selector == null ? null : selector.SelectedObjects;
                int n = objs == null ? -1 : objs.Count;
                if (n == _lastSelCount)
                {
                    return;
                }

                _lastSelCount = n;
                RimLog.Message(Tag + "selcount n=" + n + " objs=" + SelCountObjsText(objs) + " tick=" + NowTick());
            }
            catch (Exception e)
            {
                Fail("selcount", e);
            }
        }

        /// <summary>
        /// selcount 那行的对象列表：类型名:label，对象之间 ", " ——
        ///   [Settlement:Colony, Settlement:Colony 2]
        /// 这里 label 保留空格（和现场给的样子一致），只把 ',' 换成空格挡住歧义。
        /// </summary>
        private static string SelCountObjsText(List<WorldObject> objs)
        {
            if (objs == null)
            {
                return "n/a";
            }

            if (objs.Count == 0)
            {
                return "[]";
            }

            var sb = new StringBuilder(96);
            sb.Append('[');
            for (int i = 0; i < objs.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }

                WorldObject o = objs[i];
                if (o == null)
                {
                    sb.Append("null");
                    continue;
                }

                try
                {
                    sb.Append(o.GetType().Name);
                }
                catch (Exception)
                {
                    sb.Append('?');
                }

                sb.Append(':').Append(SelLabelText(o));
            }

            sb.Append(']');
            return sb.ToString();
        }

        /// <summary>
        /// 整个选中列表逐对象展开，给 gizmo 主行用：
        ///   selList=[Type|label|tile|fid|map, Type|label|tile|fid|map]
        /// 例（现场想要的形状）：
        ///   selList=[Settlement|Colony|4037|16|map=null, Settlement|Colony 2|15866|17|map=null]
        /// 里层字段用 '|' 分，对象之间 ", " 分；label 里的 ',' 已被压成空格，
        /// 所以按 ',' 切不会把一个 label 切成两个假对象。
        /// 非 Settlement 的 fid / map 位写 '-'：它们没有 Faction / Map 这两个概念，
        /// 写 0 / null 会和"派系 loadID 真的是 0"、"Map 真的是 null"混掉。
        /// 顺序照 SelectedObjects 原样打（不排序、不去重）：原版只取**最后一个** Settlement，
        /// 所以"谁在后"本身就是这次故障的直接原因，排序会把证据抹掉。
        /// </summary>
        private static string SafeSelListText()
        {
            try
            {
                WorldSelector selector = Find.WorldSelector;
                List<WorldObject> objs = selector == null ? null : selector.SelectedObjects;
                if (objs == null)
                {
                    return "n/a";
                }

                if (objs.Count == 0)
                {
                    return "empty";
                }

                var sb = new StringBuilder(192);
                sb.Append('[');
                for (int i = 0; i < objs.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(", ");
                    }

                    sb.Append(SelOneText(objs[i]));
                }

                sb.Append(']');
                return sb.ToString();
            }
            catch (Exception e)
            {
                // 整段失败要留痕（Warning）而不是悄悄打 "err" 就算完：
                // 这条字段是这次取证的全部意义，读不出来必须能在日志里看到"读失败了"。
                // 单个对象/单个字段的读取失败仍由内层静默降级成 "?"，否则会每帧刷屏。
                Fail("selList", e);
                return "err";
            }
        }

        /// <summary>单个选中对象：Type|label|tile|fid|map。自己吞异常，绝不抛。</summary>
        private static string SelOneText(WorldObject o)
        {
            if (o == null)
            {
                return "null|-|-|-|-";
            }

            var sb = new StringBuilder(64);

            try
            {
                sb.Append(o.GetType().Name);
            }
            catch (Exception)
            {
                sb.Append('?');
            }

            sb.Append('|').Append(SelLabelText(o));

            // tile：WorldObject.Tile 是 PlanetTile，tileId 是它的数字 id。
            try
            {
                sb.Append('|').Append(o.Tile.tileId);
            }
            catch (Exception)
            {
                sb.Append("|?");
            }

            // fid / map 只对 Settlement 有意义：原版 TryGetCaravanGizmo 只认 Settlement。
            Settlement s = o as Settlement;
            if (s == null)
            {
                sb.Append("|-|-");
                return sb.ToString();
            }

            // Faction 可能为 null（客户端还没拿到派系）：FactionText 打 "null"。
            sb.Append('|').Append(FactionText(s.Faction));

            try
            {
                Map m = s.Map;
                // map=null 就是原版 `else if (settlement.Map != null)` 不成立的那条：
                // 按钮照出但 gizmo 是 null / 或者干脆落到别人头上。
                sb.Append('|').Append(m == null ? "null" : "uid=" + m.uniqueID);
            }
            catch (Exception)
            {
                sb.Append("|?");
            }

            return sb.ToString();
        }

        /// <summary>
        /// label：先用 Label（Settlement 把它 override 成了据点名 nameInt，Settlement.cs:42，
        /// 才是 "Colony" / "Colony 2" 这种能区分的东西；LabelShort 在 WorldObject 里就是
        /// `LabelShort => Label`（WorldObject.cs:140），Settlement 没 override），
        /// 空了再退回 LabelShort，都取不到写 "?"。
        /// 出来的串里不许留 ',' —— 外层按 ',' 切列表；换行会把一条日志拆成两行。
        /// </summary>
        private static string SelLabelText(WorldObject o)
        {
            string text = null;
            try
            {
                text = o.Label;
            }
            catch (Exception)
            {
                text = null;
            }

            if (string.IsNullOrEmpty(text))
            {
                try
                {
                    text = o.LabelShort;
                }
                catch (Exception)
                {
                    text = null;
                }
            }

            if (string.IsNullOrEmpty(text))
            {
                return "?";
            }

            string s = text.Replace(',', ' ').Replace('\n', ' ').Replace('\r', ' ');
            return s.Length <= 24 ? s : s.Substring(0, 24);
        }

        private static string GizmoText(Gizmo gizmo)
        {
            if (gizmo == null)
            {
                return "none";
            }

            try
            {
                Command cmd = gizmo as Command;
                if (cmd != null && !string.IsNullOrEmpty(cmd.defaultLabel))
                {
                    return Clip(cmd.defaultLabel, 32);
                }

                return gizmo.GetType().Name;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static int CaravansCount()
        {
            try
            {
                WorldObjectsHolder holder = Find.WorldObjects;
                if (holder == null || holder.Caravans == null)
                {
                    return -1;
                }

                return holder.Caravans.Count;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>正在组建（LordJob_FormAndSendCaravan）的 lord 数：不为 0 说明队伍还在地图里集合、没出图。</summary>
        private static int FormingLords()
        {
            try
            {
                List<Map> maps = Find.Maps;
                if (maps == null)
                {
                    return -1;
                }

                int n = 0;
                for (int i = 0; i < maps.Count; i++)
                {
                    Map map = maps[i];
                    LordManager lm = map == null ? null : map.lordManager;
                    if (lm == null || lm.lords == null)
                    {
                        continue;
                    }

                    for (int j = 0; j < lm.lords.Count; j++)
                    {
                        Lord lord = lm.lords[j];
                        if (lord != null && lord.LordJob is LordJob_FormAndSendCaravan)
                        {
                            n++;
                        }
                    }
                }

                return n;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>
        /// 刚生成的车队标签，按 find.WorldObjects.Caravans 尾部取。
        /// 用来和 CaravanSync 的 "caravan route sent ... label=" 那行直接对上号。
        /// </summary>
        private static string RecentCaravanLabels(int max)
        {
            try
            {
                WorldObjectsHolder holder = Find.WorldObjects;
                List<Caravan> caravans = holder == null ? null : holder.Caravans;
                if (caravans == null)
                {
                    return "n/a";
                }

                var sb = new StringBuilder(96);
                int taken = 0;
                for (int i = caravans.Count - 1; i >= 0 && taken < max; i--)
                {
                    Caravan c = caravans[i];
                    if (c == null)
                    {
                        continue;
                    }

                    if (sb.Length > 0)
                    {
                        sb.Append(";");
                    }

                    sb.Append(Clip(SafeLabel(c), 32)).Append('#').Append(FactionText(c.Faction));
                    taken++;
                }

                return sb.Length == 0 ? "empty" : sb.ToString();
            }
            catch (Exception)
            {
                return "err";
            }
        }

        private static string MapText(Map m)
        {
            if (m == null)
            {
                return "null";
            }

            try
            {
                return "uid=" + m.uniqueID + ",home=" + (m.IsPlayerHome ? "1" : "0") + ",tile=" + m.Tile.tileId +
                       ",idx=" + m.Index;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static string FactionText(Faction f)
        {
            try
            {
                return f == null ? "null" : f.loadID.ToString();
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static string TileText(PlanetTile tile)
        {
            return tile.tileId.ToString();
        }

        private static string BoolText(bool b)
        {
            return b ? "1" : "0";
        }

        private static bool FieldBool(FieldInfo field, object instance)
        {
            try
            {
                object v = field == null ? null : field.GetValue(instance);
                return v is bool b && b;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static PlanetTile FieldTile(FieldInfo field, object instance)
        {
            try
            {
                object v = field == null ? null : field.GetValue(instance);
                return v is PlanetTile t ? t : PlanetTile.Invalid;
            }
            catch (Exception)
            {
                return PlanetTile.Invalid;
            }
        }

        private static T FieldObject<T>(FieldInfo field, object instance) where T : class
        {
            try
            {
                return field == null ? null : field.GetValue(instance) as T;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>日志值里不留空格，方便直接按 "key=value" grep；超长截断。</summary>
        private static string Clip(string text, int max)
        {
            if (string.IsNullOrEmpty(text))
            {
                return "-";
            }

            string s = text.Replace(' ', '_').Replace('\n', '_').Replace('\r', '_');
            return s.Length <= max ? s : s.Substring(0, max);
        }

        /// <summary>
        /// 探针自己的异常出口。格式固定，告警级别（RimLog.Warning 同时写 Log.Warning 和进程日志文件），
        /// 绝不再往外抛。
        /// </summary>
        private static void Fail(string where, Exception e)
        {
            try
            {
                RimLog.Warning(Bootstrap.Prefix + " caravan probe failed: " + e.GetType().Name + " " + e.Message +
                               " @" + where);
            }
            catch (Exception)
            {
                // 连日志都写不出去就算了，绝不许把异常带回原版。
            }
        }
    }
}
