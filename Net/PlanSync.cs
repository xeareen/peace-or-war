using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 计划（画蓝图 / Plan）同步：新建 / 扩格 / 删格 / 删整个计划 / 改颜色。
    ///
    /// 原版入口（已核实）：
    ///   · 新建 + 扩格：RimWorld\Designator_Plan_Add.cs:216-309 PlanCells ——
    ///     `SelectedPlan = CreateNewPlan(); SelectedPlan.AddCell(unsetCells[0]);`，
    ///     CreateNewPlan 就是 `new Plan(colorDef, Find.CurrentMap.planManager)`（:96-99），
    ///     而 Plan 的构造函数自己会 RegisterPlan（Verse\Plan.cs:143-151）。
    ///   · 删格 / 删整个计划：Plan.RemoveCell（Verse\Plan.cs:179-194），删到空自己 Deregister
    ///     → PlanManager.DeregisterPlan（:57-64）。所以"删整个计划"同样是"删到空"，不用单独一条。
    ///   · 改颜色：Plan.Color 的 setter（Verse\Plan.cs:70-85，**private set**），
    ///     唯一的调用点是 Plan.GetGizmos 里那个换色菜单（:272-293）。
    ///
    /// **1.7 的坑（用户 2026-12-09 明确点过）**：DesignationDefOf.Plan 只是一个存档兼容壳，
    /// 新建计划根本不经过 DesignationManager.AddDesignation（迁移逻辑在
    /// DesignationManager.cs:96-109 的 PostLoadInit 里）。所以钩子必须挂在 PlanManager / Plan 上，
    /// 挂在标记系统上一条计划都收不到。
    ///
    /// **为什么不用 Plan.ID 当键**：Plan.ID 是 `Find.UniqueIDsManager.GetNextPlanID()`
    /// （Verse\Plan.cs:148）在各自存档里自增的号，跨端没有意义。定位用「锚点格 + 颜色 + 标签」：
    /// 原版按颜色合并计划（Designator_Plan_Add.cs:226-240、273-277），所以颜色本身是身份的一部分；
    /// 标签由 PlanManager.NewPlanName 保证同图唯一（Verse\PlanManager.cs:87-99）。
    /// 两者都失效时这一批丢掉 —— 这是会漂的那一档，写清楚而不是假装不会发生。
    /// </summary>
    internal static class PlanSync
    {
        private const string Prefix = MapStateSync.Prefix;

        private const int FlushEveryMs = 120;
        private const int MaxCellsPerBucket = 1500;

        private sealed class Bucket
        {
            public int TileId;
            public bool Add;
            public string ColorDef;
            public string Label;
            public int Anchor;
            public int Seq;

            /// <summary>true = 图主发给观看方的回显；false = 观看方发给图主的请求。两个方向共用一套攒批。</summary>
            public bool Echo;

            public readonly List<int> Cells = new List<int>();
        }

        private static readonly Dictionary<string, Bucket> Buckets = new Dictionary<string, Bucket>();
        private static readonly List<string> FlushKeys = new List<string>();
        private static long _lastFlushMs;
        private static int _bucketSeq;
        private static int _batchSeq;
        private static int _sentCells;
        private static int _appliedCells;
        private static int _missingCells;
        private static int _created;

        private static PropertyInfo _colorProperty;
        private static bool _colorPropertyTried;

        // ---- 发送侧 -------------------------------------------------------------

        private static void Queue(Plan plan, Map map, bool add, int anchor, IntVec3 cell, bool echo)
        {
            try
            {
                if (plan == null || map == null || map.Tile.tileId < 0)
                {
                    return;
                }
                string colorName;
                if (!plan.ColorDefName(out colorName))
                {
                    colorName = "";
                }
                string label = plan.label ?? "";
                string key = map.Tile.tileId + "|" + (add ? "A" : "R") + "|" + (echo ? "E" : "Q") + "|" +
                             colorName + "|" + label + "|" + anchor;
                Bucket b;
                if (!Buckets.TryGetValue(key, out b))
                {
                    _bucketSeq++;
                    if (_bucketSeq <= 0)
                    {
                        _bucketSeq = 1;
                    }
                    b = new Bucket
                    {
                        TileId = map.Tile.tileId,
                        Add = add,
                        ColorDef = colorName,
                        Label = label,
                        Anchor = anchor,
                        Seq = _bucketSeq,
                        Echo = echo,
                    };
                    Buckets[key] = b;
                }
                if (!map.cellIndices.Contains(cell))
                {
                    return;
                }
                b.Cells.Add(map.cellIndices.CellToIndex(cell));
                if (b.Cells.Count >= MaxCellsPerBucket)
                {
                    FlushAll("full");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " plan: queue failed: " + e);
            }
        }

        internal static void FlushIfDue()
        {
            try
            {
                if (Buckets.Count == 0)
                {
                    return;
                }
                long now = MapStateSync.NowMs();
                if (now - _lastFlushMs < FlushEveryMs)
                {
                    return;
                }
                _lastFlushMs = now;
                FlushAll("interval");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " plan: flush failed: " + e);
            }
        }

        private static void FlushAll(string why)
        {
            if (Buckets.Count == 0)
            {
                return;
            }
            FlushKeys.Clear();
            FlushKeys.AddRange(Buckets.Keys);
            FlushKeys.Sort(CompareSeq);
            _lastFlushMs = MapStateSync.NowMs();
            for (int i = 0; i < FlushKeys.Count; i++)
            {
                Bucket b;
                if (!Buckets.TryGetValue(FlushKeys[i], out b))
                {
                    continue;
                }
                Buckets.Remove(FlushKeys[i]);
                SendBucket(b, why);
            }
            FlushKeys.Clear();
        }

        private static int CompareSeq(string a, string b)
        {
            Bucket ba;
            Bucket bb;
            int sa = Buckets.TryGetValue(a, out ba) ? ba.Seq : int.MaxValue;
            int sb = Buckets.TryGetValue(b, out bb) ? bb.Seq : int.MaxValue;
            return sa.CompareTo(sb);
        }

        private static void SendBucket(Bucket b, string why)
        {
            try
            {
                if (b == null || b.Cells.Count == 0)
                {
                    return;
                }
                PlanSyncMessage m = new PlanSyncMessage
                {
                    Kind = b.Add ? "add" : "remove",
                    TileId = b.TileId,
                    Label = b.Label,
                    ColorDef = b.ColorDef,
                    Anchor = b.Anchor,
                    Cells = b.Cells.ToArray(),
                    SenderFactionId = FactionState.LocalFactionId(),
                    BatchId = NextBatchId(),
                };
                if (Session.IsServer)
                {
                    if (b.Echo)
                    {
                        MapStateSync.SendEcho(NetCodec.IdPlanSync, m);
                    }
                    else
                    {
                        Handle(null, m);
                    }
                }
                else if (b.Echo)
                {
                    MapStateSync.SendEcho(NetCodec.IdPlanSync, m);
                }
                else if (Session.IsClient && Session.HandshakeOk)
                {
                    Session.SendToHost(NetCodec.IdPlanSync, m);
                }
                else
                {
                    RimLog.Warning(Prefix + " plan: no link, batch dropped tile=" + b.TileId +
                                   " kind=" + m.Kind + " cells=" + b.Cells.Count);
                    return;
                }
                _sentCells += b.Cells.Count;
                RimLog.Message(Prefix + " plan batch sent id=" + m.BatchId + " tile=" + b.TileId +
                               " kind=" + m.Kind + " dir=" + (b.Echo ? "echo" : "request") +
                               " color=" + b.ColorDef + " label=" + b.Label +
                               " anchor=" + b.Anchor + " cells=" + b.Cells.Count +
                               " why=" + why + " (running cells=" + _sentCells + ")");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " plan: send failed: " + e);
            }
        }

        private static int NextBatchId()
        {
            _batchSeq++;
            if (_batchSeq <= 0)
            {
                _batchSeq = 1;
            }
            return _batchSeq;
        }

        // ---- 钩子入口 -----------------------------------------------------------

        internal static void OnCellAdded(Plan plan, IntVec3 cell, int anchor, Map map)
        {
            try
            {
                if (plan == null || map == null || map.Tile.tileId < 0)
                {
                    return;
                }
                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return;
                }
                if (MapMirror.IsMirror(map))
                {
                    Queue(plan, map, true, anchor, cell, false);
                    return;
                }
                if (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId))
                {
                    return;
                }
                Queue(plan, map, true, anchor, cell, true);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " plan: add cell hook failed: " + e);
            }
        }

        internal static void OnCellRemoved(Plan plan, IntVec3 cell, int anchor, Map map)
        {
            try
            {
                if (plan == null || map == null || map.Tile.tileId < 0)
                {
                    return;
                }
                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return;
                }
                if (MapMirror.IsMirror(map))
                {
                    Queue(plan, map, false, anchor, cell, false);
                    return;
                }
                if (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId))
                {
                    return;
                }
                Queue(plan, map, false, anchor, cell, true);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " plan: remove cell hook failed: " + e);
            }
        }

        /// <summary>换色。Plan.Color 的 setter 是 private（Verse\Plan.cs:76），这里是唯一能收到的地方。</summary>
        internal static void OnColorChanged(Plan plan)
        {
            try
            {
                if (plan == null || plan.planManager == null)
                {
                    return;
                }
                Map map = plan.planManager.map;
                if (map == null || map.Tile.tileId < 0)
                {
                    return;
                }
                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return;
                }
                bool mirror = MapMirror.IsMirror(map);
                if (!mirror && (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId)))
                {
                    return;
                }
                string colorName;
                if (!plan.ColorDefName(out colorName))
                {
                    colorName = "";
                }
                PlanSyncMessage m = new PlanSyncMessage
                {
                    Kind = "color",
                    TileId = map.Tile.tileId,
                    Label = plan.label ?? "",
                    ColorDef = colorName,
                    Anchor = AnchorOf(plan, map),
                    SenderFactionId = FactionState.LocalFactionId(),
                };
                if (mirror)
                {
                    if (Session.IsServer)
                    {
                        Handle(null, m);
                    }
                    else if (Session.IsClient && Session.HandshakeOk)
                    {
                        Session.SendToHost(NetCodec.IdPlanSync, m);
                    }
                    else
                    {
                        RimLog.Warning(Prefix + " plan color: no link, dropped tile=" + m.TileId +
                                       " label=" + m.Label);
                        return;
                    }
                    RimLog.Message(Prefix + " plan color sent tile=" + m.TileId + " label=" + m.Label +
                                   " color=" + colorName);
                    return;
                }
                MapStateSync.SendEcho(NetCodec.IdPlanSync, m);
                RimLog.Message(Prefix + " plan color echo tile=" + m.TileId + " label=" + m.Label +
                               " color=" + colorName);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " plan: color hook failed: " + e);
            }
        }

        private static int AnchorOf(Plan plan, Map map)
        {
            try
            {
                if (plan.CellCount > 0)
                {
                    List<IntVec3> cells = plan.Cells;
                    if (cells.Count > 0)
                    {
                        return map.cellIndices.CellToIndex(cells[0]);
                    }
                }
            }
            catch
            {
            }
            return -1;
        }

        // ---- 落地 ---------------------------------------------------------------

        internal static void Handle(NetPeer peer, PlanSyncMessage m)
        {
            MapStateSync.Route(peer, NetCodec.IdPlanSync, m,
                               x => MapStateSync.OwnedMap(x.TileId),
                               ApplyOnOwner, ApplyOnMirror);
        }

        /// <summary>"这一次真的改了真图吗"。图主端回显的门槛，见 ApplyOnOwner。</summary>
        [ThreadStatic] private static bool _lastChanged;

        private static void ApplyOnOwner(PlanSyncMessage m)
        {
            Map map = MapStateSync.OwnedMap(m.TileId);
            if (map == null)
            {
                return;
            }
            _lastChanged = false;
            MapStateSync.RunApplyingRemote(delegate { ApplyToMap(map, m); });
            if (_lastChanged)
            {
                MapStateSync.SendEcho(NetCodec.IdPlanSync, Clone(m));
                return;
            }
            RimLog.Message(Prefix + " plan: nothing changed on the real map, no echo tile=" + m.TileId +
                           " kind=" + m.Kind + " batch=" + m.BatchId);
        }

        private static void ApplyOnMirror(PlanSyncMessage m)
        {
            Map mirror = MapStateSync.MirrorMap(m.TileId);
            if (mirror == null || MapStateSync.OwnedMap(m.TileId) != null)
            {
                return;
            }
            MapStateSync.RunApplyingEcho(delegate { ApplyToMap(mirror, m); });
        }

        private static void ApplyToMap(Map map, PlanSyncMessage m)
        {
            int applied = 0;
            int missing = 0;
            int created = 0;
            try
            {
                PlanManager pm = map.planManager;
                if (pm == null)
                {
                    RimLog.Warning(Prefix + " plan: no plan manager on tile=" + m.TileId);
                    return;
                }
                Plan plan = ResolvePlan(pm, map, m);

                if (m.Kind == "add")
                {
                    if (m.Cells == null || m.Cells.Length == 0)
                    {
                        return;
                    }
                    if (plan == null)
                    {
                        // 同 ZoneSync：镜像端没有拦本地的 AddCell，发起方拖框时本地已经把这个计划
                        // 建出来了；回显再"新建一个"就会变成两个。用第一格上颜色对得上的计划认领。
                        plan = PlanAtFirstCell(pm, map, m);
                    }
                    if (plan == null)
                    {
                        plan = CreatePlan(map, m.ColorDef);
                        if (plan == null)
                        {
                            missing += m.Cells.Length;
                            return;
                        }
                        if (!string.IsNullOrEmpty(m.Label))
                        {
                            // Plan 的构造函数自己会 NewPlanName，两端重名情况不一样；
                            // 覆盖成图主那个，之后"按标签找"才找得到。
                            plan.RenamableLabel = m.Label;
                        }
                        created++;
                        _created++;
                    }
                    for (int i = 0; i < m.Cells.Length; i++)
                    {
                        int ind = m.Cells[i];
                        if (!map.cellIndices.Contains(ind))
                        {
                            missing++;
                            continue;
                        }
                        IntVec3 cell = map.cellIndices.IndexToCell(ind);
                        if (!cell.InBounds(map))
                        {
                            missing++;
                            continue;
                        }
                        if (plan.ContainsCell(cell))
                        {
                            continue; // 幂等
                        }
                        try
                        {
                            plan.AddCell(cell);
                            if (plan.ContainsCell(cell))
                            {
                                applied++;
                            }
                            else
                            {
                                missing++;
                            }
                        }
                        catch (Exception e)
                        {
                            missing++;
                            RimLog.Warning(Prefix + " plan: AddCell failed cell=" + cell + " tile=" +
                                           m.TileId + ": " + e.Message);
                        }
                    }
                    _appliedCells += applied;
                    _missingCells += missing;
                    if (applied > 0 || created > 0)
                    {
                        _lastChanged = true;
                    }
                    RimLog.Message(Prefix + " plan applied tile=" + m.TileId + " color=" + m.ColorDef +
                                   " label=" + m.Label + " kind=" + m.Kind + " applied=" + applied +
                                   " missing=" + missing + " created=" + created +
                                   " batch=" + m.BatchId + " (running applied=" + _appliedCells +
                                   " missing=" + _missingCells + " plansCreated=" + _created + ")");
                    return;
                }

                if (m.Kind == "remove")
                {
                    if (plan == null || m.Cells == null)
                    {
                        missing += m.Cells != null ? m.Cells.Length : 0;
                        RimLog.Warning(Prefix + " plan: nothing to remove tile=" + m.TileId +
                                       " label=" + m.Label + " anchor=" + m.Anchor);
                        return;
                    }
                    for (int i = 0; i < m.Cells.Length; i++)
                    {
                        int ind = m.Cells[i];
                        if (!map.cellIndices.Contains(ind))
                        {
                            missing++;
                            continue;
                        }
                        IntVec3 cell = map.cellIndices.IndexToCell(ind);
                        if (!plan.ContainsCell(cell))
                        {
                            missing++;
                            continue;
                        }
                        try
                        {
                            // 删到空时 Plan.RemoveCell 自己 Deregister（Verse\Plan.cs:190-193）
                            plan.RemoveCell(cell);
                            applied++;
                        }
                        catch (Exception e)
                        {
                            missing++;
                            RimLog.Warning(Prefix + " plan: RemoveCell failed cell=" + cell + " tile=" +
                                           m.TileId + ": " + e.Message);
                            break;
                        }
                    }
                    _appliedCells += applied;
                    _missingCells += missing;
                    if (applied > 0)
                    {
                        _lastChanged = true;
                    }
                    RimLog.Message(Prefix + " plan removed tile=" + m.TileId + " color=" + m.ColorDef +
                                   " label=" + m.Label + " applied=" + applied + " missing=" + missing +
                                   " batch=" + m.BatchId);
                    return;
                }

                if (m.Kind == "color")
                {
                    if (plan == null)
                    {
                        RimLog.Warning(Prefix + " plan color: no such plan tile=" + m.TileId +
                                       " label=" + m.Label + " anchor=" + m.Anchor);
                        return;
                    }
                    ColorDef color = DefDatabase<ColorDef>.GetNamedSilentFail(m.ColorDef);
                    if (color == null)
                    {
                        RimLog.Warning(Prefix + " plan color: unknown color def " + m.ColorDef +
                                       " (mod lists differ)");
                        return;
                    }
                    SetColor(plan, color);
                    _lastChanged = true;
                    RimLog.Message(Prefix + " plan color applied tile=" + m.TileId + " label=" + m.Label +
                                   " color=" + m.ColorDef);
                    return;
                }

                RimLog.Warning(Prefix + " plan: refusing kind " + m.Kind + " tile=" + m.TileId);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " plan: apply failed tile=" + m.TileId + " kind=" + m.Kind + ": " + e);
            }
        }

        /// <summary>
        /// 找本地那个对应的计划。锚点格优先（PlanManager.PlanAt），标签兜底。
        /// 颜色参与匹配：原版按颜色合并计划，颜色不同的两个计划不可能是"同一个"。
        /// </summary>
        private static Plan ResolvePlan(PlanManager pm, Map map, PlanSyncMessage m)
        {
            try
            {
                if (m.Anchor >= 0 && map.cellIndices.Contains(m.Anchor))
                {
                    IntVec3 anchor = map.cellIndices.IndexToCell(m.Anchor);
                    if (anchor.InBounds(map))
                    {
                        Plan byAnchor = pm.PlanAt(anchor);
                        if (byAnchor != null && ColorMatches(byAnchor, m.ColorDef))
                        {
                            return byAnchor;
                        }
                    }
                }
                if (!string.IsNullOrEmpty(m.Label))
                {
                    List<Plan> all = pm.AllPlans;
                    for (int i = 0; i < all.Count; i++)
                    {
                        Plan p = all[i];
                        if (p != null && string.Equals(p.label, m.Label, StringComparison.Ordinal) &&
                            ColorMatches(p, m.ColorDef))
                        {
                            return p;
                        }
                    }
                    // 颜色对不上也认标签：只剩这一个计划时，标签唯一就是更强的身份。
                    for (int i = 0; i < all.Count; i++)
                    {
                        Plan p = all[i];
                        if (p != null && string.Equals(p.label, m.Label, StringComparison.Ordinal))
                        {
                            return p;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " plan: resolve failed tile=" + m.TileId + ": " + e.Message);
            }
            return null;
        }

        /// <summary>这批格子的第一格上已经有的、颜色对得上的那个计划。回显认领用。</summary>
        private static Plan PlanAtFirstCell(PlanManager pm, Map map, PlanSyncMessage m)
        {
            try
            {
                if (m.Cells == null || m.Cells.Length == 0)
                {
                    return null;
                }
                int ind = m.Cells[0];
                if (!map.cellIndices.Contains(ind))
                {
                    return null;
                }
                IntVec3 cell = map.cellIndices.IndexToCell(ind);
                if (!cell.InBounds(map))
                {
                    return null;
                }
                Plan plan = pm.PlanAt(cell);
                return plan != null && ColorMatches(plan, m.ColorDef) ? plan : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool ColorMatches(Plan plan, string colorDefName)        {
            if (string.IsNullOrEmpty(colorDefName) || plan == null)
            {
                return true;
            }
            ColorDef color = plan.Color;
            return color != null && string.Equals(color.defName, colorDefName, StringComparison.Ordinal);
        }

        /// <summary>
        /// 造一个同色的计划。构造函数自己会 RegisterPlan（Verse\Plan.cs:149），所以这里**不能**
        /// 再调一次 PlanManager.RegisterPlan —— 那会让同一个计划在 AllPlans 里出现两次。
        /// </summary>
        private static Plan CreatePlan(Map map, string colorDefName)
        {
            try
            {
                ColorDef color = !string.IsNullOrEmpty(colorDefName)
                                 ? DefDatabase<ColorDef>.GetNamedSilentFail(colorDefName)
                                 : null;
                if (color == null)
                {
                    color = FirstPlanningColor();
                }
                if (color == null)
                {
                    RimLog.Warning(Prefix + " plan: no planning color def at all — cannot create a plan");
                    return null;
                }
                return new Plan(color, map.planManager);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " plan: create failed: " + e.Message);
                return null;
            }
        }

        private static ColorDef FirstPlanningColor()
        {
            try
            {
                foreach (ColorDef def in DefDatabase<ColorDef>.AllDefs)
                {
                    if (def != null && def.colorType == ColorType.Planning)
                    {
                        return def;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        /// <summary>
        /// 改颜色。Plan.Color 是 `private set`（Verse\Plan.cs:76），外部只能走反射。
        /// 走 setter 而不是直接写字段，是为了让 materialInt 重建 + Dirty() 一起发生
        /// （setter 里就这两件事），否则地图上的颜色不会刷新。
        /// </summary>
        private static void SetColor(Plan plan, ColorDef color)
        {
            try
            {
                if (plan == null || color == null)
                {
                    return;
                }
                if (!_colorPropertyTried)
                {
                    _colorPropertyTried = true;
                    _colorProperty = AccessTools.Property(typeof(Plan), "Color");
                    if (_colorProperty == null)
                    {
                        RimLog.Error(Prefix + " plan: Plan.Color property not found — color sync degraded");
                    }
                }
                MethodInfo setter = _colorProperty != null ? _colorProperty.GetSetMethod(true) : null;
                if (setter == null)
                {
                    return;
                }
                setter.Invoke(plan, new object[] { color });
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " plan: set color failed: " + e.Message);
            }
        }

        private static PlanSyncMessage Clone(PlanSyncMessage m)
        {
            return new PlanSyncMessage
            {
                Kind = m.Kind,
                TileId = m.TileId,
                Label = m.Label,
                ColorDef = m.ColorDef,
                Anchor = m.Anchor,
                Cells = m.Cells,
                SenderFactionId = m.SenderFactionId,
                BatchId = m.BatchId,
            };
        }
    }

    /// <summary>小工具：把 Plan.Color 折成 defName。Color 为 null（老存档/异常）时返回空串。</summary>
    internal static class PlanColorExt
    {
        internal static bool ColorDefName(this Plan plan, out string name)
        {
            name = "";
            try
            {
                if (plan == null || plan.Color == null)
                {
                    return false;
                }
                name = plan.Color.defName ?? "";
                return !string.IsNullOrEmpty(name);
            }
            catch
            {
                return false;
            }
        }
    }

    // ---- 拦截点 ---------------------------------------------------------------------
    //
    // 挂 Plan.AddCell / RemoveCell（基类，Plan 不是抽象的也没有子类 override 这两个）：
    // 新建、扩格、删格、删整个计划（删到空自动 Deregister）全部经过这两条。
    // 只有"真的改了格子集合"才发：AddCell 在格子已存在时会 Log.Error 并跳过
    // （Verse\Plan.cs:166-169），RemoveCell 在格子不存在时也一样（:181-185）。

    [HarmonyPatch(typeof(Plan), nameof(Plan.AddCell))]
    public static class Patch_MirrorPlanAddCell
    {
        [ThreadStatic] private static bool _hadCell;
        [ThreadStatic] private static int _anchor;

        static void Prefix(Plan __instance, IntVec3 c)
        {
            try
            {
                _hadCell = __instance != null && __instance.ContainsCell(c);
                _anchor = -1;
                if (__instance != null && __instance.CellCount > 0 && __instance.planManager != null &&
                    __instance.planManager.map != null)
                {
                    List<IntVec3> cells = __instance.Cells;
                    if (cells.Count > 0)
                    {
                        _anchor = __instance.planManager.map.cellIndices.CellToIndex(cells[0]);
                    }
                }
            }
            catch
            {
                _hadCell = true;
            }
        }

        static void Postfix(Plan __instance, IntVec3 c)
        {
            try
            {
                if (__instance == null || __instance.planManager == null)
                {
                    return;
                }
                if (_hadCell || !__instance.ContainsCell(c))
                {
                    return;
                }
                Map map = __instance.planManager.map;
                PlanSync.OnCellAdded(__instance, c, _anchor, map);
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror plan add cell hook failed: " + e);
            }
        }
    }

    [HarmonyPatch(typeof(Plan), nameof(Plan.RemoveCell))]
    public static class Patch_MirrorPlanRemoveCell
    {
        [ThreadStatic] private static bool _hadCell;

        static void Prefix(Plan __instance, IntVec3 c)
        {
            try
            {
                _hadCell = __instance != null && __instance.ContainsCell(c);
            }
            catch
            {
                _hadCell = false;
            }
        }

        static void Postfix(Plan __instance, IntVec3 c)
        {
            try
            {
                if (__instance == null || __instance.planManager == null)
                {
                    return;
                }
                if (!_hadCell || __instance.ContainsCell(c))
                {
                    return;
                }
                Map map = __instance.planManager.map;
                int anchor;
                if (__instance.CellCount > 0)
                {
                    List<IntVec3> cells = __instance.Cells;
                    anchor = map.cellIndices.CellToIndex(cells[0]);
                }
                else
                {
                    // 最后一格：计划马上就没了，锚点只能用这一格自己 —— 接收端那一刻它还属于这个计划。
                    anchor = map.cellIndices.CellToIndex(c);
                }
                PlanSync.OnCellRemoved(__instance, c, anchor, map);
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror plan remove cell hook failed: " + e);
            }
        }
    }

    /// <summary>
    /// 换色。Plan.Color 的 setter 是 private，所以用 TargetMethod 显式取（不靠属性名拼写解析）；
    /// 这是 1.7 里换色的唯一入口（gizmo 菜单 → `Color = newCol`，Verse\Plan.cs:288）。
    /// </summary>
    [HarmonyPatch]
    public static class Patch_MirrorPlanColor
    {
        static MethodBase TargetMethod()
        {
            MethodInfo setter = AccessTools.PropertySetter(typeof(Plan), "Color");
            if (setter == null)
            {
                RimLog.Error("[PeaceOrWar] plan: Plan.Color setter not found — plan color sync off");
            }
            return setter;
        }

        static void Postfix(Plan __instance)
        {
            try
            {
                PlanSync.OnColorChanged(__instance);
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror plan color hook failed: " + e);
            }
        }
    }
}
