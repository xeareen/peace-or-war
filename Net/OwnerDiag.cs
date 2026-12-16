using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace PeaceOrWar
{
    /// <summary>
    /// Read-only. 图主端（原版地图那一端）的诊断，MirrorStream.DiagnoseForeignPawns 的对称件。
    ///
    /// 为什么需要它：此前所有诊断都长在镜像端（遍历 MirrorByTile / 用 MapMirror.IsMirror 挡门），
    /// 而图主端跑的是原版地图、不是镜像图，所以图主端一行日志都没有过。图主端的症状是
    /// 「在绘制列表里、已 spawn、没雾、就是不显示」，引擎在这条路上全程静默：
    ///   1) DynamicDrawManager.ComputeCulledThings 算出 shouldDraw（用 DrawPos.ToIntVec3 和 OccupiedDrawRect）
    ///   2) PawnRenderer.RenderPawnAt 在 results.draw == false 时直接 return，不记日志
    ///   3) PawnRenderTree.TrySetupGraphIfNeeded 有两个出口不建 rootNode 且不记日志
    ///
    /// 它只打印这三个判断的输入，不改任何状态、不碰渲染管线。
    /// 绝不能在这里调 EnsureGraphicsInitialized 或任何会把渲染器推起来的东西——
    /// 2026-12-03 01:27 那次 native heap 损坏就是这么来的。
    /// </summary>
    internal static class OwnerDiag
    {
        private const string Prefix = "[PeaceOrWar]";
        private const long EveryMs = 5000L;
        private const int MaxBroken = 6;
        private const int MaxHealthy = 2;

        private static long _lastMs;
        private static long _frameCalls;
        private static FieldInfo _resultsField;
        private static FieldInfo _validField;
        private static FieldInfo _drawField;
        private static bool _reflectionProbed;

        /// <summary>
        /// 每帧由 Patch_RootPlay.Update 的 Postfix 调用。默认**关着**：这一段每 5 秒把地图上
        /// 所有 pawn 的渲染状态逐行打出来（一局几十行），2026-12-04 那两局日志里它一个人就占了
        /// 几百行，真正要紧的错误被埋在中间。
        /// 需要时用命令行 `-peaceorwar-ownerdiag` 打开，或用 OwnerDiag.Enable()。
        /// 关掉的只是这个定时快照；下面那几处"落地部队删踪锁"的钩子照旧生效 ——
        /// 它们只在命中登记过的 id 时才写一行，平时一声不响。
        /// </summary>
        internal static bool Enabled;

        internal static void Enable()
        {
            Enabled = true;
            RimLog.Message(Prefix + " owner diag enabled (per-pawn snapshot every 5s)");
        }

        internal static void Tick()
        {
            if (!Enabled)
            {
                return;
            }
            _frameCalls++;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastMs < EveryMs)
            {
                return;
            }
            _lastMs = now;
            try
            {
                Run();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " owner diag failed: " + e.Message);
            }
        }

        private static void Probe()
        {
            if (_reflectionProbed)
            {
                return;
            }
            _reflectionProbed = true;
            // PawnRenderer.results 是 private 字段，类型是 private struct PreRenderResults，
            // 里面有 public 的 valid / draw。读它才知道 RenderPawnAt 是从哪一句早退的。
            _resultsField = typeof(PawnRenderer).GetField("results", BindingFlags.Instance | BindingFlags.NonPublic);
            if (_resultsField == null)
            {
                return;
            }
            _validField = _resultsField.FieldType.GetField("valid");
            _drawField = _resultsField.FieldType.GetField("draw");
        }

        // ---- 落地部队的删踪锁 ------------------------------------------------------------
        // 2026-12-03 12:51 那局实测：三个人 12:51:43.226 spawn 成功（mapPawns 14→17），
        // 12:51:45.061 采样就回到 14，而 B 的存档里他们躺在 <worldPawns> 里 —— 没死、没销毁，
        // 是被退回世界层了。整段过程没有一条日志说明是谁干的，PassToWorld 那句自带的
        // "Tried to call PassToWorld with spawned pawn" 也没出现，说明是「先 despawn 再进世界」。
        // 所以三处钩子只对着落地时登记过的那几个 id 生效，命中就打一行带调用栈的记录。
        // 纯观测，不改返回值、不拦任何调用。

        private static readonly HashSet<int> Tracked = new HashSet<int>();
        private static readonly Dictionary<int, string> TrackedNames = new Dictionary<int, string>();

        /// <summary>MapTransfer 在 troop placed 那一句调用；只登记 id，不持有引用。</summary>
        internal static void Track(Pawn p)
        {
            try
            {
                if (p == null || Tracked.Count > 200)
                {
                    return;
                }
                Tracked.Add(p.thingIDNumber);
                TrackedNames[p.thingIDNumber] = (p.LabelShort ?? "?") + "/" + (p.def != null ? p.def.defName : "?");
            }
            catch
            {
            }
        }

        private static void Report(string what, Thing t, string extra)
        {
            try
            {
                if (t == null || !Tracked.Contains(t.thingIDNumber))
                {
                    return;
                }
                string name;
                if (!TrackedNames.TryGetValue(t.thingIDNumber, out name))
                {
                    name = "?";
                }
                RimLog.Message(Prefix + " owner trace " + what +
                               " id=" + t.thingIDNumber +
                               " who=" + name +
                               " def=" + (t.def != null ? t.def.defName : "?") +
                               " spawned=" + t.Spawned +
                               " destroyed=" + t.Destroyed +
                               " map=" + (t.Map != null ? t.Map.Index : -1) +
                               (extra != null ? " " + extra : string.Empty) +
                               " stack=" + Stack(6));
            }
            catch
            {
            }
        }

        /// <summary>调用栈，跳过本文件自己的几个帧，免得起头和目的地都是 OwnerDiag。</summary>
        private static string Stack(int max)
        {
            try
            {
                System.Diagnostics.StackTrace st = new System.Diagnostics.StackTrace(1, false);
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                int n = 0;
                for (int i = 0; i < st.FrameCount && n < max; i++)
                {
                    System.Diagnostics.StackFrame fr = st.GetFrame(i);
                    MethodBase m = fr == null ? null : fr.GetMethod();
                    if (m == null)
                    {
                        continue;
                    }
                    Type owner = m.DeclaringType;
                    if (owner != null && owner.Name == "OwnerDiag")
                    {
                        continue;
                    }
                    if (n > 0)
                    {
                        sb.Append(" <- ");
                    }
                    sb.Append(owner != null ? owner.Name : "?");
                    sb.Append('.');
                    sb.Append(m.Name);
                    n++;
                }
                return sb.Length == 0 ? "?" : sb.ToString();
            }
            catch
            {
                return "?";
            }
        }

        public static void Prefix_DeSpawn(Thing __instance, DestroyMode mode)
        {
            Report("despawn", __instance, "mode=" + mode);
        }

        public static void Prefix_PawnDeSpawn(Pawn __instance, DestroyMode mode)
        {
            Report("pawn-despawn", __instance, "mode=" + mode);
        }

        public static void Prefix_ThingDestroy(Thing __instance, DestroyMode mode)
        {
            Report("destroy", __instance, "mode=" + mode);
        }

        /// <summary>
        /// 图主端：我们放进来的人死了，记下原版的伤害类型（DamageDef）。
        /// 这个类型会随"死亡点名"发给对面，对面用原版 Pawn.Kill 重放一遍，
        /// 原版死亡信里就写出了跟单机一样的死因。不改任何返回值，不拦任何调用。
        /// </summary>
        public static void Postfix_PawnKill(Pawn __instance, DamageInfo? dinfo, Hediff exactCulprit)
        {
            PeaceOrWar.Net.MirrorStream.NoteDeathCause(__instance, dinfo);
        }

        public static void Prefix_PassToWorld(Pawn pawn, PawnDiscardDecideMode discardMode)        {
            // 回程记账：这个人是不是"该回家"的那几个之一（不在册子里就是空转，很便宜）。
            PeaceOrWar.Net.TroopReturn.OnPawnLeft(pawn);
            // 跑出去的记账：落地登记过的人自己走出地图（越狱 / 走到边缘），要单独发一份回他老板那边。
            PeaceOrWar.Net.EscapeReturn.OnPawnLeft(pawn);
            Report("pass-to-world", pawn, "discard=" + discardMode);
        }

        /// <summary>
        /// 谁在给落地部队派活。2026-12-03 14:10 实测：落地 30 秒后他们又拿了一份
        /// exitMapOnArrival=true 的 Goto，然后 Pawn.ExitMap 把人送进世界层 —— 我们自己
        /// StopAll 过，所以是"又被派了一次"，但栈只指到 JobDriver，指不到派活的人。
        /// 原版能造这种 job 的只有 JobGiver_ExitMap / GenGuest / JobGiver_PrisonerEscape /
        /// 右键征召移动四处，这一行就是用来确定到底是谁。
        /// Pawn_JobTracker.pawn 是 protected，所以用 FieldRef 读。
        /// </summary>
        public static void Prefix_StartJob(Pawn_JobTracker __instance, Job newJob)
        {
            try
            {
                if (__instance == null || newJob == null || Tracked.Count == 0)
                {
                    return;
                }
                Pawn p = TrackerPawn == null ? null : TrackerPawn(__instance);
                if (p == null || !Tracked.Contains(p.thingIDNumber))
                {
                    return;
                }
                Report("start-job", p,
                       "job=" + (newJob.def != null ? newJob.def.defName : "?") +
                       " exitMapOnArrival=" + newJob.exitMapOnArrival +
                       " targetA=" + newJob.targetA);
            }
            catch
            {
            }
        }

        private static readonly AccessTools.FieldRef<Pawn_JobTracker, Pawn> TrackerPawn =
            AccessTools.FieldRefAccess<Pawn_JobTracker, Pawn>("pawn");

        /// <summary>
        /// 只读：有人在选"从哪条边走出这张图"时，把出生点、四条边的可站/可达情况、最终选中的格子
        /// 打一行。用来回答用户报的那个现象：派远行队时先往左边墙走，走不通又绕回右边，像绕一圈。
        ///
        /// 挂的是 RimWorld.RCellFinder.TryFindBestExitSpot —— 原版所有"选离图口"的地方最后都走它
        /// （JobGiver_ExitMapBest、GenGuest、JobGiver_WanderMapEdge、Kidnap、Steal、PrisonerEscape、
        /// TakeWoundedGuest、CarryPawnToExit，共 7 处）。所以这一行能同时解释离图 job 和绕路。
        ///
        /// 算法本身（反编译原文）：以 pawn 为中心一圈圈外扩找候选格，num += 4，最多试 30 次，
        /// 每次算它离四条边哪条最近 —— 所以"先试一边、不通再换一边"本来就是原版行为。
        /// 这里把四条边的可达性摊开，才能判断是地图边缘被封了，还是别的。
        /// </summary>
        public static void Postfix_FindBestExitSpot(Pawn pawn, ref IntVec3 spot, bool __result)
        {
            try
            {
                if (pawn == null || pawn.Map == null)
                {
                    return;
                }
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                int id = pawn.thingIDNumber;
                long last;
                if (_lastExitSpot.TryGetValue(id, out last) && now - last < 3000L)
                {
                    return;
                }
                if (_lastExitSpot.Count > 300)
                {
                    _lastExitSpot.Clear();
                }
                _lastExitSpot[id] = now;

                Map m = pawn.Map;
                IntVec3 size = m.Size;
                RimLog.Message(Prefix + " exit spot pawn=" + (pawn.LabelShort ?? "?") +
                               "/" + (pawn.def != null ? pawn.def.defName : "?") +
                               " id=" + id +
                               " faction=" + (pawn.Faction != null ? pawn.Faction.loadID : -9999) +
                               " from=" + pawn.Position +
                               " map=" + m.Index + " size=" + size.x + "x" + size.z +
                               " result=" + __result +
                               " spot=" + spot +
                               " sides=" + Side(pawn, m, 0) + " | " + Side(pawn, m, 1) +
                               " | " + Side(pawn, m, 2) + " | " + Side(pawn, m, 3));
            }
            catch
            {
            }
        }

        private static readonly Dictionary<int, long> _lastExitSpot = new Dictionary<int, long>();

        /// <summary>一条边：可站格数 / 离 pawn 最近的可站格 / 那个格子能不能走到。0=西 1=东 2=南 3=北</summary>
        private static string Side(Pawn pawn, Map m, int side)
        {
            try
            {
                IntVec3 size = m.Size;
                int standable = 0;
                IntVec3 nearest = IntVec3.Invalid;
                int best = int.MaxValue;
                for (int i = 0; i < size.z; i++)
                {
                    IntVec3 c = side == 0 ? new IntVec3(0, 0, i)
                              : side == 1 ? new IntVec3(size.x - 1, 0, i)
                              : new IntVec3(i, 0, side == 2 ? 0 : size.z - 1);
                    if (!c.InBounds(m) || !c.Standable(m))
                    {
                        continue;
                    }
                    standable++;
                    int d = (c - pawn.Position).LengthManhattan;
                    if (d < best)
                    {
                        best = d;
                        nearest = c;
                    }
                }
                bool reach = nearest.IsValid && pawn.CanReach(nearest, PathEndMode.OnCell, Danger.Deadly);
                return (side == 0 ? "W" : side == 1 ? "E" : side == 2 ? "S" : "N") +
                       ":stand=" + standable +
                       "/nearest=" + (nearest.IsValid ? nearest.ToString() : "-") +
                       "/reach=" + reach;
            }
            catch (Exception e)
            {
                return "err:" + e.GetType().Name;
            }
        }


        private static void Run()
        {
            Probe();
            Map map = Find.CurrentMap;
            if (map == null || map.mapPawns == null)
            {
                return;
            }
            // 镜像端有它自己的诊断，这里只管图主端的原版地图。
            if (MapMirror.IsMirror(map))
            {
                return;
            }

            CellRect view = Find.CameraDriver != null ? Find.CameraDriver.CurrentViewRect : CellRect.Empty;
            IReadOnlyList<Pawn> all = map.mapPawns.AllPawns;

            int own = 0;
            int foreign = 0;
            int broken = 0;
            for (int i = 0; i < all.Count; i++)
            {
                Pawn p = all[i];
                if (p == null)
                {
                    continue;
                }
                if (p.Faction == Faction.OfPlayer)
                {
                    own++;
                }
                else
                {
                    foreign++;
                }
                if (!TreeResolved(p))
                {
                    broken++;
                }
            }

            // 既没有外来 pawn，也没有建不起来的渲染树 —— 没什么可说的，保持安静。
            if (foreign == 0 && broken == 0)
            {
                return;
            }

            RimLog.Message(Prefix + " owner diag map=" + map.uniqueID +
                           " tile=" + TileOf(map) +
                           " pawns=" + all.Count +
                           " own=" + own +
                           " foreign=" + foreign +
                           " treeUnresolved=" + broken +
                           " frames=" + _frameCalls);

            // 先打建不起树的（就是"看不见"的那批），再打两个正常做对照。
            int shown = 0;
            shown = Dump(all, map, view, wantResolved: false, MaxBroken, shown);
            Dump(all, map, view, wantResolved: true, MaxHealthy, shown);
        }

        private static int Dump(IReadOnlyList<Pawn> all, Map map, CellRect view, bool wantResolved, int cap, int shown)
        {
            int printed = 0;
            for (int i = 0; i < all.Count && printed < cap; i++)
            {
                Pawn p = all[i];
                if (p == null)
                {
                    continue;
                }
                bool resolved = TreeResolved(p);
                if (resolved != wantResolved)
                {
                    continue;
                }
                RimLog.Message(Describe(p, map, view, resolved));
                printed++;
                shown++;
            }
            return shown;
        }

        private static string Describe(Pawn p, Map map, CellRect view, bool resolved)
        {
            IntVec3 at = p.Position;
            try
            {
                at = p.DrawPos.ToIntVec3();
            }
            catch
            {
            }

            Vector2 size = Vector2.one;
            try
            {
                size = p.DrawSize;
            }
            catch
            {
            }

            CellRect used = new CellRect(at.x, at.z,
                                         Math.Max(1, Mathf.CeilToInt(size.x)),
                                         Math.Max(1, Mathf.CeilToInt(size.y)));
            CellRect occ = used;
            try
            {
                occ = GenAdj.OccupiedDrawRect(p);
            }
            catch
            {
            }

            bool overlaps = view.Width > 0 && view.Height > 0 && view.Overlaps(used);

            bool inDrawList = false;
            if (map.dynamicDrawManager != null)
            {
                IReadOnlyList<Thing> drawThings = map.dynamicDrawManager.DrawThings;
                for (int d = 0; d < drawThings.Count; d++)
                {
                    if (drawThings[d] == p)
                    {
                        inDrawList = true;
                        break;
                    }
                }
            }

            PawnRenderTree tree = null;
            try
            {
                if (p.Drawer != null && p.Drawer.renderer != null)
                {
                    tree = p.Drawer.renderer.renderTree;
                }
            }
            catch
            {
            }

            bool rtNull = true;
            bool rtRootNull = true;
            bool nodeClassNull = true;
            try
            {
                PawnRenderTreeDef rt = p.RaceProps != null ? p.RaceProps.renderTree : null;
                rtNull = rt == null;
                rtRootNull = rt == null || rt.root == null;
                nodeClassNull = rtRootNull || rt.root.nodeClass == null;
            }
            catch
            {
            }

            string resValid = "?";
            string resDraw = "?";
            if (_resultsField != null && _validField != null && _drawField != null
                && p.Drawer != null && p.Drawer.renderer != null)
            {
                try
                {
                    object boxed = _resultsField.GetValue(p.Drawer.renderer);
                    if (boxed != null)
                    {
                        resValid = _validField.GetValue(boxed).ToString();
                        resDraw = _drawField.GetValue(boxed).ToString();
                    }
                }
                catch
                {
                }
            }

            bool fogged = false;
            try
            {
                fogged = map.fogGrid != null && map.fogGrid.IsFogged(at);
            }
            catch
            {
            }

            bool hidden = false;
            try
            {
                hidden = p.IsHiddenFromPlayer();
            }
            catch
            {
            }

            return Prefix + " owner pawn id=" + p.thingIDNumber +
                   " def=" + (p.def != null ? p.def.defName : "NULL") +
                   " kind=" + (p.kindDef != null ? p.kindDef.defName : "NULL") +
                   " faction=" + (p.Faction != null ? p.Faction.loadID : -9999) +
                   " own=" + (p.Faction == Faction.OfPlayer) +
                   " spawned=" + p.Spawned +
                   " dead=" + p.Dead +
                   " pos=" + p.Position +
                   " drawAt=" + at +
                   " drawSize=" + size.x.ToString("F2") + "," + size.y.ToString("F2") +
                   " rect=" + used.minX + "," + used.minZ + ".." + used.maxX + "," + used.maxZ +
                   " occRect=" + occ.minX + "," + occ.minZ + ".." + occ.maxX + "," + occ.maxZ +
                   " view=" + view.minX + "," + view.minZ + ".." + view.maxX + "," + view.maxZ +
                   " overlaps=" + overlaps +
                   " inDrawList=" + inDrawList +
                   " fogged=" + fogged +
                   " hiddenFromPlayer=" + hidden +
                   " treeNull=" + (tree == null) +
                   " rootNull=" + (tree == null || tree.rootNode == null) +
                   " resolved=" + resolved +
                   " raceTreeNull=" + rtNull +
                   " raceRootNull=" + rtRootNull +
                   " nodeClassNull=" + nodeClassNull +
                   " resValid=" + resValid +
                   " resDraw=" + resDraw;
        }

        private static bool TreeResolved(Pawn p)
        {
            try
            {
                return p.Drawer != null && p.Drawer.renderer != null
                       && p.Drawer.renderer.renderTree != null
                       && p.Drawer.renderer.renderTree.Resolved;
            }
            catch
            {
                return false;
            }
        }

        private static int TileOf(Map map)
        {
            WorldObject parent = map != null && map.info != null ? map.info.parent : null;
            return parent != null && parent.Tile.Valid ? parent.Tile.tileId : -1;
        }
    }
}
