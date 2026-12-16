using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 缺陷：世界图上「多选把按钮抢了」。一次点击 / 一次拖框把 fid=16 的 Colony 和 fid=17 的
    /// Colony 2 同时选中时，玩家看到的是「Send caravan」而不是「Form caravan」，点了没反应。
    ///
    /// 根因（现场日志 + 反编译实读，不推翻，只按这个修）：
    ///  1) WorldSelector.Select() 只追加不清空（selected.Add(obj)，上限 80）；
    ///     清空只发生在 SelectUnderMouse 里，且按 Shift 会跳过清空。
    ///  2) HandleWorldClicks：左键按下开拖框，松开时 dragBox.IsValid ? SelectInsideDragBox() : SelectUnderMouse()。
    ///  3) WorldDragBox.IsValid => Diagonal > 7f —— 阈值只有 7 像素，手抖就变成拖框。
    ///  4) SelectInsideDragBox 把矩形内所有世界对象逐个 Select（据点不受派系过滤）。
    ///  5) WorldGizmoUtility.TryGetCaravanGizmo 遍历 SelectedObjects，Settlement 分支是
    ///     `settlement = settlement2;` —— 最后一个赢。轮到别人的据点就出 SendToTileGizmo。
    ///
    /// 修法：Postfix 里只做一件事 —— 当选中列表里同时有「自己的、Map != null 的 Settlement」
    /// 和「别人的 Settlement」时，把 gizmo 换成用原版私有生成器为「自己的那个据点」做出来的
    /// 组建远行队按钮。其余任何情况一个字节都不改，直接 return。
    ///
    /// 用属性式注册（[HarmonyPatch] + [HarmonyPostfix]）：Bootstrap.PatchEveryClass 的扫描口径是
    /// `t.IsDefined(typeof(HarmonyPatch), false)` 然后 harmony.CreateClassProcessor(t).Patch()，
    /// 所以属性式会被 `patches applied classes=` 那行统计到，不需要往 Bootstrap 里加任何一行。
    /// </summary>
    [HarmonyPatch(typeof(WorldGizmoUtility), "TryGetCaravanGizmo")]
    public static class CaravanGizmoOwn
    {
        private const string Tag = "[PeaceOrWar] caravan gizmo own: ";

        /// <summary>原版这一帧给的是组建远行队（已经是对的，不许动）。</summary>
        private const string WasFormCaravan = "Form_caravan";

        /// <summary>原版这一帧给的是「送去某地」（Send caravan），就是要换掉的那种。</summary>
        private const string WasSendCaravan = "Send_caravan";

        /// <summary>
        /// 原版私有生成器（WorldGizmoUtility.decompiled.cs:264）：
        ///     private static Command_Action GetFormCaravanAction(string label, string desc, Action action)
        /// 组建远行队和「送去某地」**共用**它，只是喂进去的 label/desc/action 不同。
        /// </summary>
        private static readonly MethodInfo MFormCaravanAction;

        /// <summary>生成器拿不到时只喊一次，不每帧刷屏。</summary>
        private static bool _generatorMissingLogged;

        /// <summary>异常只留前 3 条：这条 Postfix 每帧都跑，坏掉时不能把日志淹了。</summary>
        private static int _failLogged;

        /// <summary>
        /// 上一次打的「别人的据点」提示拼串（两条日志各一个去重键）。这条 Postfix 每帧都被
        /// WorldUIOnGUI 问一次，不加这层去重会把日志刷爆。
        /// </summary>
        private static string _lastHintDesc;

        /// <summary>hint skip=... 那条的去重键。</summary>
        private static string _lastHintSkip;

        /// <summary>追加到 defaultDesc 的标记。用来判断「这个 gizmo 是不是已经被加过了」。</summary>
        private const string HintMarker = "（PeaceOrWar）";

        /// <summary>
        /// 可达性探针的日志前缀。和 Tag 分开，方便一把 grep `[PeaceOrWar] reach probe:` 看全三行。
        /// </summary>
        private const string ProbeTag = "[PeaceOrWar] reach probe: ";

        /// <summary>
        /// WorldGizmoUtility.settlements：`private static readonly List&lt;MapParent&gt;`（WorldGizmoUtility.cs:21），
        /// 由 RefreshSettlements()（:277-298）重建。**只读**：用来报 settlements=N、以及按原版那份名单重算 possible。
        /// 不调用它的 RefreshSettlements、不增删它的元素。可读性已由同项目 CaravanFormProbe.cs:105/917 证实
        /// （它在读同一个字段）；读不到时下面还有 RecomputedSettlements() 兜底。
        /// </summary>
        private static readonly FieldInfo FSettlements;

        /// <summary>
        /// 第一行探针的去重键：上一次打过日志的 (target 层、target 地块、origin 地块)。
        /// 为什么要去重：这条 Postfix 每帧都被 WorldUIOnGUI 问一次（WorldGizmoUtility.cs:40），
        /// 不去重就是每秒 60 行，日志就没法看了。存 int 而不是拼字符串，是为了比较时零分配
        /// （int.MinValue 当哨兵值：真实 tileId 恒 &gt;= 0）。
        /// </summary>
        private static int _lastProbeTargetTile = int.MinValue;
        private static int _lastProbeTargetLayer = int.MinValue;
        private static int _lastProbeOriginTile = int.MinValue;

        /// <summary>
        /// 第二行探针（settlements=N possible=M）只打一次。
        /// 为什么只打一次：重算 possible 要逐个据点调 CanReach，那会触发 FloodFill（WorldReachability.cs:70），
        /// 每帧重算等于每帧扫一遍行星。这行是"这一次选中形态下缓存对不对"的快照，一次就够。
        /// </summary>
        private static bool _probeCountsLogged;

        /// <summary>
        /// 已经清过 WorldReachability 缓存的 target，键 = (targetLayerId &lt;&lt; 32) | tileId。
        /// 为什么必须记账：ClearCache() 只是把 minValidFieldID 往前推（WorldReachability.cs:83-105），
        /// 下一次 CanReach 会为整层每个地块重新 FloodFillAt。每帧清一次 = 每帧重算整颗行星，
        /// 帧率直接没了。所以同一个 target 只准清一次，清完还不可达就打 still-unreachable 放弃。
        /// </summary>
        private static readonly HashSet<long> ClearedReachTiles = new HashSet<long>();

        static CaravanGizmoOwn()
        {
            try
            {
                MFormCaravanAction = AccessTools.Method(typeof(WorldGizmoUtility), "GetFormCaravanAction");

                // 探针用：只拿句柄不调用。拿不到就留 null，探针会退回自己重算 settlements，
                // 绝不让这件事影响上面那个真正修 bug 的生成器。
                FSettlements = AccessTools.Field(typeof(WorldGizmoUtility), "settlements");
            }
            catch (Exception e)
            {
                // 静态构造里抛出去，整个类型就永久不可用（之后每次访问都是 TypeInitializationException），
                // 连 Bootstrap 的逐类挂载都会跟着报错。所以这里必须自己吞：拿不到就当"没有生成器"，
                // Postfix 会保守地什么都不换（宁可这个 bug 还在，也不许模仿一个按钮出来）。
                RimLog.Warning(Tag + "fail=static-ctor " + e.GetType().Name + " " + e.Message);
            }
        }

        /// <summary>
        /// gizmo 是原版的 out 参数，名字必须是 `gizmo`（Harmony 按参数名匹配，out 在补丁侧写成 ref）。
        /// __result 按值拿、从不写：原版返回 true 就必须还是 true。
        /// </summary>
        [HarmonyPostfix]
        private static void Postfix(bool __result, ref Gizmo gizmo)
        {
            try
            {
                // 独立规则，先跑：选中别人的据点时原版给的是 Send caravan
                // （WorldGizmoUtility.cs:173-175 -> SendToTileGizmo），玩家看到的是「点不动」。
                // 这里往 defaultDesc 追加一句人话（顺带补一句 disabledReason），不动 Disabled、
                // 不动 action、不换 gizmo。放在最前面是为了不被下面「多选时自己的优先」那段的
                // 提前 return 吃掉。
                HintForeignSettlement(__result, gizmo);

                // 只读探针，独立规则：本次 gizmo 是不是 Send caravan、origin 能不能到达 target。
                // 放在这里（而不是放在下面那个「多选时自己的优先」分支里）是因为它的触发条件更宽：
                // 只要玩家看到的是 Send caravan 就该有一条记录，包括「单选一个别人的据点」这种
                // 绝不会进到下面那段的情况 —— 而现场症状恰恰就是那一种。它自己挡掉非 Send 的情形。
                ReachProbe(__result, gizmo);

                // 原版没产出按钮（选中车队 / 规划路线中 / 换到不能组队的层 / 没有玩家老家 / 重力船落点），
                // 或者产出的是 null（自己的据点 Map == null 那条路径 `return true` 但没赋值 gizmo）：
                // 都不是这次要修的形态。
                if (!__result || gizmo == null)
                {
                    return;
                }

                List<WorldObject> objs = Find.WorldSelector == null ? null : Find.WorldSelector.SelectedObjects;
                if (objs == null || objs.Count == 0)
                {
                    return;
                }

                // Faction.OfPlayer 在没有玩家派系时会抛异常；原版方法本身走到这里说明它没抛，
                // 但我们自己在 Postfix 里不该冒这个险，用 SilentFail 版本再自己判空。
                Faction me = Faction.OfPlayerSilentFail;
                if (me == null)
                {
                    return;
                }

                Settlement own = null;
                int ownCount = 0;
                int foreignCount = 0;
                for (int i = 0; i < objs.Count; i++)
                {
                    Settlement s = objs[i] as Settlement;
                    if (s == null)
                    {
                        continue;
                    }

                    if (s.Faction != me)
                    {
                        foreignCount++;
                        continue;
                    }

                    ownCount++;
                    if (s.Map != null)
                    {
                        // 后面赢：和原版 Settlement 分支"最后一个赢"同向，只是把候选范围收窄成
                        // 「我自己的、且有图的」。原版的 bug 正是"最后一个"可能是别人的据点。
                        own = s;
                    }
                }

                // 触发条件只有这一条：既有「自己的、Map != null 的据点」，又有别人的据点。
                // 单选、只有自己的据点、自己的据点没图、选的是车队（上面 __result/own 已经挡掉）都不进来。
                if (own == null || foreignCount == 0)
                {
                    return;
                }

                if (MFormCaravanAction == null)
                {
                    if (!_generatorMissingLogged)
                    {
                        _generatorMissingLogged = true;
                        RimLog.Warning(Tag + "fail=generator-missing WorldGizmoUtility.GetFormCaravanAction");
                    }
                    return;
                }

                Command_Action reference = BuildFormCaravanFor(own);
                if (reference == null)
                {
                    return;
                }

                string was = Classify(gizmo, reference);
                if (was == WasFormCaravan)
                {
                    // 原版本来就给了组建远行队 —— 一个字节都不许改。
                    return;
                }

                if (was != WasSendCaravan)
                {
                    // 认不出来的形态（不是 Command_Action 之类）也不碰。宁可不动，不许乱动。
                    return;
                }

                // 只换 out 参数的值。SelectedObjects 一个元素都不增、不删、不排序（原版 UI 会跟着变）。
                gizmo = reference;
                // __result 不动：原版返回 true，这里还是 true。

                RimLog.Message(Tag +
                               "selected=" + objs.Count +
                               " ownSettlements=" + ownCount +
                               " others=" + foreignCount +
                               " own=" + own.Tile.tileId +
                               " was=" + was +
                               " now=" + WasFormCaravan);
            }
            catch (Exception e)
            {
                // 出任何事都放行原版结果，不把异常带回 WorldUIOnGUI。
                if (_failLogged < 3)
                {
                    _failLogged++;
                    RimLog.Warning(Tag + "fail=postfix " + e.GetType().Name + " " + e.Message);
                }
            }
        }

        /// <summary>
        /// 【只读探针】本次 gizmo 是 Send caravan 时，把「从哪个据点派、去哪个地块、同不同层、
        /// CanReach 说什么」压成一行日志。
        ///
        /// 为什么要打这条：现场症状是「点 Send caravan 之后选人对话框没弹出来」，日志里 planner=1 出现了。
        /// 而原版这条路径在 possible.Count == 0 时会 Disable（WorldGizmoUtility.cs:248-251），
        /// 同时 action 里闭包捕获的 `possible[0]`（:228-230）在点击时越界抛异常，异常被 GUI 层吞掉
        /// → 玩家看到「点了没反应」。到底是「CanReach 把所有据点都判成不可达」（缓存/判定可疑）
        /// 还是「本来就一个据点都到不了」，光看玩家描述分不出来。这一行就是分水岭：
        ///   canReach=0 &amp;&amp; sameLayer=1  → 同层都不可达，缓存可疑（下面会清一次缓存复验）
        ///   canReach=0 &amp;&amp; sameLayer=0  → 跨层，原版本来就返回 false（WorldReachability.cs:54-57），正常
        ///   canReach=1                   → 可达性没问题，毛病在别处
        ///
        /// 严格只读：不碰 gizmo、不碰 __result、不碰 SelectedObjects、不碰 settlements / possible，
        /// 唯一的写操作是下面 ClearReachCacheOnce 里的那一次 ClearCache()。
        /// </summary>
        private static void ReachProbe(bool ret, Gizmo given)
        {
            try
            {
                if (!ret || given == null)
                {
                    return;
                }

                Command command = given as Command;
                if (command == null || !IsSendCaravanLabel(command.defaultLabel))
                {
                    return;
                }

                // ── 1) 还原原版这次实际喂给 SendToTileGizmo 的那个 tile ────────────────────
                // 逐字对齐 TryGetCaravanGizmo:142-175 的取值顺序：先取 SelectedTile，选中列表里
                // 第一个 tile 无效的对象补位（:160-163），最后一个 Settlement 赢（:151-154）；
                // 有 Settlement 就用它的 Tile（:175），否则整格走 :199。
                // 不这么还原的话，多选时报出来的 target 可能和原版判定的不是同一个地块，日志就是误导。
                List<WorldObject> objs = Find.WorldSelector == null ? null : Find.WorldSelector.SelectedObjects;
                PlanetTile target = Find.WorldSelector == null ? PlanetTile.Invalid : Find.WorldSelector.SelectedTile;
                Settlement picked = null;
                if (objs != null)
                {
                    for (int i = 0; i < objs.Count; i++)
                    {
                        WorldObject o = objs[i];
                        if (o == null)
                        {
                            continue;
                        }

                        Settlement s = o as Settlement;
                        if (s != null)
                        {
                            picked = s;
                        }

                        if (!target.Valid)
                        {
                            target = o.Tile;
                        }
                    }
                }

                if (picked == null && target.Valid && Find.WorldObjects != null)
                {
                    // 原版 :170 的 `settlement ?? Find.WorldObjects.SettlementAt(tile)`
                    picked = Find.WorldObjects.SettlementAt(target);
                }

                if (picked != null)
                {
                    target = picked.Tile;
                }

                Settlement origin = OwnPlayerHomeSettlement();
                PlanetTile originTile = origin == null ? PlanetTile.Invalid : origin.Tile;

                // ── 2) 层信息 ─────────────────────────────────────────────────────────
                // PlanetTile.Layer 的 getter 会去 Find.WorldGrid.PlanetLayers[layerId] 索引
                // （PlanetTile.cs:16-26），层被移除或世界还没建好时会抛。单独包一层：报异常名，
                // 不让它把整条探针带走 —— 层都取不到这件事本身就是最有价值的证据。
                string layerName = "-";
                string ownLayerName = "-";
                int targetLayerId = int.MinValue;
                PlanetLayer targetLayer = null;
                try
                {
                    targetLayer = target.Layer;
                    if (targetLayer != null)
                    {
                        targetLayerId = targetLayer.LayerID;
                        if (targetLayer.Def != null)
                        {
                            layerName = targetLayer.Def.defName;
                        }
                    }
                }
                catch (Exception e)
                {
                    layerName = "ex:" + e.GetType().Name;
                }

                // ── 3) sameLayer / CanReach ───────────────────────────────────────────
                bool sameLayer = false;
                bool canReach = false;
                string canReachText = "null";
                string reachEx = "-";
                if (origin != null)
                {
                    PlanetLayer ownLayer = null;
                    try
                    {
                        ownLayer = originTile.Layer;
                        if (ownLayer != null && ownLayer.Def != null)
                        {
                            ownLayerName = ownLayer.Def.defName;
                        }
                    }
                    catch (Exception e)
                    {
                        ownLayerName = "ex:" + e.GetType().Name;
                    }

                    // PlanetLayer 没有重载 ==，这里就是引用比较。
                    sameLayer = ownLayer != null && ownLayer == targetLayer;

                    // CanReach 的原文（WorldReachability.cs:51-76）：第一行就是
                    // `int[] array = layerFields[startTile.Layer];` —— 取字典在层比较**之前**，
                    // 所以 startTile 的层不在 layerFields 里时是直接 KeyNotFoundException，
                    // 不是返回 false。这个异常形态正是「缓存和层对不上」，必须原样报出来，所以包 try/catch。
                    try
                    {
                        canReach = Find.WorldReachability.CanReach(originTile, target);
                        canReachText = canReach ? "1" : "0";
                    }
                    catch (Exception e)
                    {
                        reachEx = e.GetType().Name;
                    }
                }

                // 节流：只有 (target 层, target 地块, origin 地块) 变了才打第一行。
                int originTileId = origin == null ? int.MinValue : originTile.tileId;
                if (_lastProbeTargetTile != target.tileId
                    || _lastProbeTargetLayer != targetLayerId
                    || _lastProbeOriginTile != originTileId)
                {
                    _lastProbeTargetTile = target.tileId;
                    _lastProbeTargetLayer = targetLayerId;
                    _lastProbeOriginTile = originTileId;

                    RimLog.Message(ProbeTag +
                                   "origin=" + (origin == null ? "none" : originTile.tileId.ToString()) +
                                   " target=" + target.tileId +
                                   " canReach=" + canReachText +
                                   " layer=" + layerName +
                                   " ownLayer=" + ownLayerName +
                                   " sameLayer=" + (sameLayer ? "1" : "0") +
                                   " reachEx=" + reachEx);
                }

                // 第二行：settlements / possible 各是多少。只打一次（见 _probeCountsLogged 的注释）。
                // 算不成（原版那个 private 字段读不到、世界刚换）就不钉标记，下一个 target 再试。
                if (!_probeCountsLogged)
                {
                    int settlementCount;
                    int possibleCount;
                    if (CountReachCandidates(target, out settlementCount, out possibleCount))
                    {
                        _probeCountsLogged = true;
                        RimLog.Message(ProbeTag + "settlements=" + settlementCount + " possible=" + possibleCount);
                    }
                }

                // ── 4) 预防性修复：只在「同层却不可达」这一种可疑形态上动一次 ─────────────
                // 判定条件逐字照要求：CanReach 返回 false 或抛异常（canReach 保持 false）+ sameLayer == 1。
                // 不同层不可达是原版明写的正常行为（WorldReachability.cs:54-57），不清；
                // CanReach 为 true 的更不清 —— 不可达不是问题所在，清了只是白付一次 FloodFill。
                if (origin != null && sameLayer && !canReach)
                {
                    ClearReachCacheOnce(originTile, target, targetLayerId);
                }
            }
            catch (Exception e)
            {
                if (_failLogged < 3)
                {
                    _failLogged++;
                    RimLog.Warning(Tag + "fail=reach-probe " + e.GetType().Name + " " + e.Message);
                }
            }
        }

        /// <summary>
        /// 重算 SendToTileGizmo 里的 settlements / possible 两个数（WorldGizmoUtility.cs:212-226）。
        ///
        /// settlements：优先直接读原版那个 private static 缓存 —— 读到的就是原版这一刻用的那一份，
        /// 不存在「我们算的和他用的不是一份」的可能；读不到才用同一个过滤条件
        /// （RefreshSettlements:290-297：map.IsPlayerHome）从 Current.Game.Maps 重建一份只读副本。
        ///
        /// possible：按原版逐字重算（含门槛 `!Impassable || AnySettlementAt`），
        /// **不去读** WorldGizmoUtility.possible 那个 private 字段 —— 它是可变的共享缓存，
        /// 我们读它的时机和原版写它的时机不一定对上，自己算更可信，也不冒碰它的风险。
        ///
        /// 返回 false = 这次没算成，调用方不要钉「只打一次」的标记。
        /// </summary>
        private static bool CountReachCandidates(PlanetTile target, out int settlementCount, out int possibleCount)
        {
            settlementCount = 0;
            possibleCount = 0;
            try
            {
                List<MapParent> settlements = null;
                if (FSettlements != null)
                {
                    settlements = FSettlements.GetValue(null) as List<MapParent>;
                }

                if (settlements == null)
                {
                    settlements = RecomputedSettlements();
                }

                if (settlements == null)
                {
                    return false;
                }

                settlementCount = settlements.Count;

                if (Find.World == null || Find.WorldReachability == null || Find.WorldObjects == null)
                {
                    return false;
                }

                // 原版的门（WorldGizmoUtility.cs:217）：目标格不可通行且上面没据点时，possible 一定是 0，
                // 连循环都不进。照抄这个门，否则我们算出来的数会比原版大。
                if (!Find.World.Impassable(target) || Find.WorldObjects.AnySettlementAt(target))
                {
                    for (int i = 0; i < settlements.Count; i++)
                    {
                        MapParent mp = settlements[i];
                        if (mp == null)
                        {
                            continue;
                        }

                        // 逐个据点单独包 try：一个据点的地块有问题（层被换掉等）不该让整条统计消失，
                        // 那会让「settlements=1 possible=0」这种最关键的证据被一个坏元素吃掉。
                        try
                        {
                            PlanetTile t = mp.Tile;
                            if (t.LayerDef != null
                                && t.LayerDef.canFormCaravans
                                && Find.WorldReachability.CanReach(t, target))
                            {
                                possibleCount++;
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }
                }

                return true;
            }
            catch (Exception e)
            {
                if (_failLogged < 3)
                {
                    _failLogged++;
                    RimLog.Warning(Tag + "fail=probe-counts " + e.GetType().Name + " " + e.Message);
                }
                return false;
            }
        }

        /// <summary>
        /// RefreshSettlements（WorldGizmoUtility.cs:290-297）的只读复刻：只收「玩家老家」那张图的 Parent。
        /// 只在 FSettlements 读不到时才用。返回 null 表示连 Current.Game 都没准备好。
        /// </summary>
        private static List<MapParent> RecomputedSettlements()
        {
            try
            {
                List<Map> maps = Current.Game == null ? null : Current.Game.Maps;
                if (maps == null)
                {
                    return null;
                }

                List<MapParent> list = new List<MapParent>();
                for (int i = 0; i < maps.Count; i++)
                {
                    Map m = maps[i];
                    if (m == null || m.Parent == null)
                    {
                        continue;
                    }

                    if (m.IsPlayerHome && !list.Contains(m.Parent))
                    {
                        list.Add(m.Parent);
                    }
                }

                return list;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 每个 target 只清一次 WorldReachability 缓存，清完重算一次 CanReach 并报结果。
        ///
        /// 为什么只清一次：ClearCache() 的实现只有一句 InvalidateAllFields()（WorldReachability.cs:41-44），
        /// 而 InvalidateAllFields 是把 minValidFieldID 往前推、然后对整层每个地块补 FloodFillAt
        /// （:83-111）。也就是说下一次 CanReach 的代价是"整颗行星重扫一遍"。每帧清 = 每帧重扫，
        /// 直接把帧率打死。所以按 (层, 地块) 记账（ClearedReachTiles），第二次进来立刻 return。
        ///
        /// 为什么清完还 false 就打 still-unreachable 放弃：仍 false 说明不是缓存脏，是这块地真的
        /// 到不了（海、别的连通域、跨层）。再清一百次也是同一个答案，只会在日志里刷屏。
        ///
        /// 边界：这里唯一的写操作就是 reach.ClearCache()。不碰 gizmo、不碰 possible、不碰 settlements、
        /// 不改 SelectedObjects、不改任何原版判定。重算用的 CanReach 也是原版自己的 public 读法。
        /// </summary>
        private static void ClearReachCacheOnce(PlanetTile origin, PlanetTile target, int targetLayerId)
        {
            try
            {
                WorldReachability reach = Find.WorldReachability;
                if (reach == null)
                {
                    return;
                }

                // 键：(target 层 id << 32) | tileId。层 id 取不到时是 int.MinValue，仍然稳定唯一。
                long key = ((long)targetLayerId << 32) ^ (uint)target.tileId;

                // HashSet.Add 返回 false = 这个 target 已经清过一次 —— 立刻退出，绝不清第二次。
                if (!ClearedReachTiles.Add(key))
                {
                    return;
                }

                reach.ClearCache();

                bool now = false;
                string ex = "-";
                try
                {
                    now = reach.CanReach(origin, target);
                }
                catch (Exception e)
                {
                    ex = e.GetType().Name;
                }

                RimLog.Message(ProbeTag + "cleared cache, canReach now=" + (now ? "1" : "0") +
                               (ex == "-" ? string.Empty : " ex=" + ex));

                if (!now)
                {
                    RimLog.Message(ProbeTag + "still-unreachable target=" + target.tileId +
                                   " own=" + origin.tileId +
                                   " layer=" + targetLayerId);
                }
            }
            catch (Exception e)
            {
                if (_failLogged < 3)
                {
                    _failLogged++;
                    RimLog.Warning(Tag + "fail=clear-cache " + e.GetType().Name + " " + e.Message);
                }
            }
        }

        /// <summary>
        /// 探针用的「自己的据点」：Find.WorldObjects.Settlements 里第一个
        /// 「玩家派系 + 有图 + 那张图是玩家老家」的据点；取不到返回 null（日志写 origin=none）。
        ///
        /// 和 OwnSettlementTile 的差别：那个只要求 Map != null（用来拼提示文案的地块号）；
        /// 这里要求 Map.IsPlayerHome（Verse/Map.cs:354，public），和原版 settlements 缓存的口径
        /// （RefreshSettlements:293 的 `map.IsPlayerHome`）一致。口径不一致的话，报出来的 origin
        /// 可能压根不是原版会拿去 SendToTileGizmo 的那个据点，日志就白打了。
        /// </summary>
        private static Settlement OwnPlayerHomeSettlement()
        {
            try
            {
                Faction me = Faction.OfPlayerSilentFail;
                if (me == null)
                {
                    return null;
                }

                List<Settlement> all = Find.WorldObjects == null ? null : Find.WorldObjects.Settlements;
                if (all == null)
                {
                    return null;
                }

                for (int i = 0; i < all.Count; i++)
                {
                    Settlement s = all[i];
                    if (s == null || s.Destroyed || s.Faction != me)
                    {
                        continue;
                    }

                    Map m = s.Map;
                    if (m != null && m.IsPlayerHome)
                    {
                        return s;
                    }
                }

                return null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// 独立规则：选中的是「别的玩家派系的据点、且它 Map == null」时，原版这条一定走
        /// SendToTileGizmo（WorldGizmoUtility.cs:173-175）—— 玩家看到的是 Send caravan，
        /// 点了当场没反应，因为那不是「从这里组队」，是「从自己的某个据点派人过去」。
        /// 这里往两个只读之外的地方各补一句人话（都不碰行为）：
        ///   · Command.defaultDesc（Verse.Command.cs:13，string）：**追加**一句，玩家光看 tooltip
        ///     就能看到 —— Desc => defaultDesc（Command.cs:71），GizmoOnGUIInt:203-211 无条件渲染；
        ///   · Command.disabledReason（Verse.Gizmo.cs:11，string）：只在原本为空时写，留给
        ///     按钮真被 Disable 的那天（Command.cs:206 / :220-226）。
        /// 不碰 Disabled（原版设 true 就不改回来，设 false 也不改）；不碰 action、不换 gizmo、
        /// 不碰 __result。
        /// </summary>
        private static void HintForeignSettlement(bool ret, Gizmo given)
        {
            try
            {
                if (!ret || given == null)
                {
                    return;
                }

                Command command = given as Command;
                if (command == null)
                {
                    return;
                }

                // 「这一帧给的是不是 Send caravan」：只认原版那两个文案键
                // （WorldGizmoUtility.cs:228 CommandSendCaravan / :231 CommandSendCaravanMultiple）。
                // 不走 Classify 那条路，是因为它要求先拿到「自己的据点」，而这里恰恰可能是没有。
                if (!IsSendCaravanLabel(command.defaultLabel))
                {
                    return;
                }

                List<WorldObject> objs = Find.WorldSelector == null ? null : Find.WorldSelector.SelectedObjects;
                if (objs == null || objs.Count == 0)
                {
                    return;
                }

                // 和原版同一个「最后一个 Settlement 赢」的顺序（WorldGizmoUtility.cs:151-154），
                // 所以这里看的正是原版据以走 SendToTileGizmo 的那个据点。
                Settlement target = null;
                for (int i = 0; i < objs.Count; i++)
                {
                    Settlement s = objs[i] as Settlement;
                    if (s != null)
                    {
                        target = s;
                    }
                }

                if (target == null || target.Faction == null || target.Map != null)
                {
                    return;
                }

                // 别人的据点才算：必须是「玩家派系但不是本机的那个」。
                if (!FactionState.IsOtherPlayerFaction(target.Faction))
                {
                    return;
                }

                // 自己那个据点的地块号；取不到就是 -1，这时文案里不带号（绝不写「地块 -1」）。
                int ownTile = OwnSettlementTile();
                string ownText = ownTile < 0 ? "-" : ownTile.ToString();
                string sentence = HintSentence(ownTile);

                // (A) disabledReason 那条照旧保留：它只在按钮真被 Disable 时才有机会露面
                //     （Command.cs:206 的工具提示、:220-226 的红字消息）。原来非空就不覆盖，
                //     更不能把原版 CommandSendCaravanCantReach 顶掉。
                if (string.IsNullOrEmpty(command.disabledReason))
                {
                    command.disabledReason = sentence;
                }
                else
                {
                    LogHintOnce(ref _lastHintSkip,
                                "hint skip=reason-present tile=" + target.Tile.tileId +
                                " fid=" + target.Faction.loadID +
                                " own=" + ownText);
                }

                // (B) 真正给玩家看的那句：追加到 defaultDesc（不替换原句）。
                //     为什么这条能看见：Command.Desc => defaultDesc（Command.cs:71），而
                //     GizmoOnGUIInt 只要鼠标悬停就把 Desc 整段塞进 TipSignal（Command.cs:203-211），
                //     那一段完全不受 disabled 门控 —— disabled 只管额外附加的 "Disabled: 原因"。
                string extra = HintMarker + sentence;
                string desc = command.defaultDesc;
                if (desc != null && desc.IndexOf(HintMarker, StringComparison.Ordinal) >= 0)
                {
                    // 同一个 gizmo 被问第二次（原版每帧新建对象，正常走不到这里）：已经加过，不重复追加。
                    LogHintOnce(ref _lastHintSkip,
                                "hint skip=desc-present tile=" + target.Tile.tileId +
                                " fid=" + target.Faction.loadID +
                                " own=" + ownText);
                    return;
                }

                command.defaultDesc = string.IsNullOrEmpty(desc) ? extra : desc + "\n" + extra;
                LogHintOnce(ref _lastHintDesc,
                            "hint desc tile=" + target.Tile.tileId +
                            " fid=" + target.Faction.loadID +
                            " own=" + ownText);
            }
            catch (Exception e)
            {
                if (_failLogged < 3)
                {
                    _failLogged++;
                    RimLog.Warning(Tag + "fail=hint " + e.GetType().Name + " " + e.Message);
                }
            }
        }

        /// <summary>
        /// 按文案判定「这是 Send caravan」。键名照抄原版（WorldGizmoUtility.cs:228/231），
        /// 换语言、换汉化包都不会失配；键缺失时 Translate 退化成返回键名，两个键仍然不同。
        /// </summary>
        private static bool IsSendCaravanLabel(string label)
        {
            if (string.IsNullOrEmpty(label))
            {
                return false;
            }

            string send = "CommandSendCaravan".Translate();
            string sendMultiple = "CommandSendCaravanMultiple".Translate();
            return string.Equals(label, send, StringComparison.Ordinal)
                   || string.Equals(label, sendMultiple, StringComparison.Ordinal);
        }

        /// <summary>
        /// 玩家自己「有地图」的据点地块。和原版 SendToTileGizmo 里 possible 的来源同一类
        /// （WorldGizmoUtility.settlements 就是玩家的老家 MapParent，TryGetCaravanGizmo:165 刚刷过），
        /// 这里直接读世界对象，不碰任何私有缓存。取不到返回 -1。
        /// </summary>
        private static int OwnSettlementTile()
        {
            try
            {
                Faction me = Faction.OfPlayerSilentFail;
                if (me == null)
                {
                    return -1;
                }

                List<Settlement> all = Find.WorldObjects == null ? null : Find.WorldObjects.Settlements;
                if (all == null)
                {
                    return -1;
                }

                for (int i = 0; i < all.Count; i++)
                {
                    Settlement s = all[i];
                    if (s == null || s.Destroyed || s.Faction != me)
                    {
                        continue;
                    }

                    if (s.Map != null && s.Tile.Valid)
                    {
                        return s.Tile.tileId;
                    }
                }

                return -1;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>
        /// 给玩家看的那句话。地块号取不到就退回不带号的版本（绝不写「地块 -1」）。
        /// 两种写法只差最后一个括号，其余逐字相同，方便日志里按 "这不是你的殖民地" grep。
        /// </summary>
        private static string HintSentence(int ownTile)
        {
            return ownTile < 0
                ? "这不是你的殖民地，从这里组不了远行队；先选中你自己的殖民地。"
                : "这不是你的殖民地，从这里组不了远行队；先选中你自己的殖民地（地块 " + ownTile + "）。";
        }

        /// <summary>
        /// 这条 Postfix 每帧都跑（WorldUIOnGUI 每帧问一次按钮），同一件事只落一次日志：
        /// 键串没变就不打。不加这层会把日志刷爆。两条日志（desc / skip）各用一个去重键。
        /// </summary>
        private static void LogHintOnce(ref string last, string body)
        {
            if (string.Equals(body, last, StringComparison.Ordinal))
            {
                return;
            }

            last = body;
            RimLog.Message(Tag + body);
        }

        /// <summary>
        /// 用原版自己的私有生成器造「为 own 这个据点组建远行队」的按钮。
        /// 逐字对齐 TryGetCaravanGizmo 里「自己据点 + Map != null」那条分支（WorldGizmoUtility.cs:179-182）：
        ///     gizmo = GetFormCaravanAction("CommandFormCaravan".Translate(),
        ///                                 "CommandFormCaravanDesc".Translate(),
        ///                                 () => { Find.WindowStack.Add(new Dialog_FormCaravan(settlement.Map)); });
        /// 唯一差别是闭包捕获的 settlement 换成我们要保住的那个据点。原版那条分支捕获的也是局部变量，
        /// 点击时才读 .Map；这里同样点击时才读，中途地图被拆/被收不会留脏引用。
        /// 不自己 new Command_Action 模仿：文案、图标、hotKey、tutorTag、可用性判断都只能来自原版。
        /// </summary>
        private static Command_Action BuildFormCaravanFor(Settlement own)
        {
            // 显式写 System.Action：参数类型必须和 GetFormCaravanAction(string, string, Action) 逐字一致，
            // 反射调用时才不会因为 "Object of type ... cannot be converted" 被 Invoke 拒掉。
            System.Action action = delegate
            {
                Settlement target = own;
                Map map = target == null ? null : target.Map;
                // 同一条分支的前提就是 Map != null；真到点击时地图没了（被拆/被收），原版那个
                // lambda 里 `new Dialog_FormCaravan(settlement.Map)` 会拿 null 进构造并炸在对话框里，
                // 这里直接不发。
                if (map != null)
                {
                    Find.WindowStack.Add(new Dialog_FormCaravan(map));
                }
            };

            string label = "CommandFormCaravan".Translate();
            string desc = "CommandFormCaravanDesc".Translate();

            object made = MFormCaravanAction.Invoke(null, new object[] { label, desc, action });
            Command_Action command = made as Command_Action;
            if (command == null && !_generatorMissingLogged)
            {
                _generatorMissingLogged = true;
                RimLog.Warning(Tag + "fail=generator-returned " + (made == null ? "null" : made.GetType().Name));
            }

            return command;
        }

        /// <summary>
        /// 「原版给的这个 gizmo 是不是组建远行队」。判定理由是反编译原文读出来的，不是猜的：
        ///
        ///  · icon —— 不行。SendToTileGizmo 和组建远行队那条分支**都**走 GetFormCaravanAction
        ///    （:228 / :231 与 :179 / :190 / :202），而这个方法里 icon = FormCaravanCommand、
        ///    tutorTag = "FormCaravan"、hotKey = KeyBindingDefOf.Misc2（:264-275）—— 图标、tutorTag、
        ///    热键在两个变体里完全相同，三个都没有区分力。
        ///
        ///  · action 的委托目标 —— 能分辨，但不稳。两个变体的 action 都是 lambda，落在 Roslyn 生成的
        ///    闭包类型里，方法名形如 &lt;TryGetCaravanGizmo&gt;b__0 / &lt;SendToTileGizmo&gt;b__0
        ///    （Assembly-CSharp.dll 的 #Strings 堆里这两个名字确实都在）。但那是编译器的产物，
        ///    游戏换一次编译工具链就可能改名，把修复挂在别人的实现细节上不划算。
        ///
        ///  · 重新生成一个再比 —— 选这个。拿同一个私有生成器 GetFormCaravanAction，喂组建远行队那条
        ///    分支用的同一对文案键，做出参照物，再比 defaultLabel + defaultDesc。这两个串都是游戏
        ///    自己 Translate() 出来的：比的是"本作自己的两个键指向同一段文案吗"，不含任何硬编码中文，
        ///    换语言、换汉化包都不会失效。而 SendToTile 那条分支喂的是
        ///    CommandSendCaravan / CommandSendCaravanMultiple + CommandSendCaravanDesc，键不同 →
        ///    文案必然不同（键缺失时 Translate 退化成返回键名，也还是不同）。
        ///    参照物在判定为"要换"时直接当替换品，不重复生成。
        ///
        /// 穷举性：进到这个方法说明原版确实走完了 settlement 分支（选中列表里有 Settlement ⇒
        /// settlement != null ⇒ :171-184 一定 return）。那条分支只可能产出 SendToTileGizmo 或者
        /// 组建远行队按钮两种；而且 gizmo 非 null（上面挡过），所以「不是组建远行队」就等于 Send。
        /// </summary>
        private static string Classify(Gizmo given, Command_Action reference)
        {
            if (given == null)
            {
                return "null";
            }

            Command command = given as Command;
            if (command == null || reference == null)
            {
                return "other";
            }

            if (string.Equals(command.defaultLabel, reference.defaultLabel, StringComparison.Ordinal) &&
                string.Equals(command.defaultDesc, reference.defaultDesc, StringComparison.Ordinal))
            {
                return WasFormCaravan;
            }

            return WasSendCaravan;
        }
    }
}
