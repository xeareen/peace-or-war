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
        // ---- collection hooks (owner side) --------------------------------------------

        private static FieldInfo _terrainGridMapField;
        private static bool _terrainGridMapTried;

        private static Map MapOfTerrainGrid(TerrainGrid grid)
        {
            if (!_terrainGridMapTried)
            {
                _terrainGridMapTried = true;
                for (Type t = typeof(TerrainGrid); t != null && _terrainGridMapField == null; t = t.BaseType)
                {
                    _terrainGridMapField = t.GetField("map", BindingFlags.Instance | BindingFlags.Public |
                                                            BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                }
                RimLog.Message(Prefix + " mirror stream: TerrainGrid.map field " +
                               (_terrainGridMapField == null ? "NOT FOUND" : "ok"));
            }
            return _terrainGridMapField == null ? null : _terrainGridMapField.GetValue(grid) as Map;
        }

        public static void Postfix_SetTerrain(TerrainGrid __instance, IntVec3 c)
        {
            try
            {
                if (WatchedTiles.Count == 0)
                {
                    _ignoredHookCalls++;
                    return;
                }
                Map map = MapOfTerrainGrid(__instance);
                if (!IsWatched(map))
                {
                    _ignoredHookCalls++;
                    return;
                }
                Bucket(TerrainCells, TileOf(map)).Add(map.cellIndices.CellToIndex(c));
            }
            catch
            {
                // A collection hook must never break the owner's own game.
            }
        }

        public static void Postfix_SpawnSetup(Thing __instance, Map map, bool respawningAfterLoad)
        {
            try
            {
                if (respawningAfterLoad || WatchedTiles.Count == 0)
                {
                    _ignoredHookCalls++;
                    return;
                }
                if (!IsWatched(map) || __instance == null || __instance.def == null)
                {
                    _ignoredHookCalls++;
                    return;
                }
                if (__instance.def.category != ThingCategory.Building || __instance is Blueprint)
                {
                    return;
                }
                Bucket(BuildingSpawnIds, TileOf(map)).Add(__instance.thingIDNumber);
            }
            catch
            {
            }
        }

        public static void Prefix_Destroy(Thing __instance, DestroyMode mode)
        {
            try
            {
                if (WatchedTiles.Count == 0)
                {
                    _ignoredHookCalls++;
                    return;
                }
                if (__instance == null || __instance.def == null || __instance.Destroyed)
                {
                    return;
                }
                if (__instance.def.category != ThingCategory.Building || !IsWatched(__instance.Map))
                {
                    return;
                }
                // 这里没有 map 参数，只有 __instance；2629 已经确认过 IsWatched(__instance.Map)，
                // 所以走到这一行时 Map 一定非空。
                BucketList(BuildingDeathIds, TileOf(__instance.Map)).Add(__instance.thingIDNumber);
            }
            catch
            {
            }
        }

        // ---- viewer side --------------------------------------------------------------

        /// <summary>Called by MapMirror right after a received map is registered.</summary>
        internal static void OnMirrorReady(Map map, int tile)
        {
            if (map == null || tile < 0)
            {
                return;
            }
            MirrorByTile[tile] = map;
            // Only this tile's table is replaced. Other mirrored maps keep theirs.
            Dictionary<int, Pawn> table = new Dictionary<int, Pawn>();
            PawnsByTile[tile] = table;
            // 这里原来是无条件 Motions.Clear()。Motions 的键是人的本地编号，全局一张表、
            // 没有地块维度，所以同时看两张镜像图时，加载第二张会把第一张的插值缓存一起清掉，
            // 第一张的人会闪一帧。改成等这张图的人表填好之后，只踢没人认领的条目。
            int offset = MapMirror.OffsetOf(map);
            int count = 0;
            int parked = 0;
            // AllPawns, not AllPawnsSpawned: colonists still inside a drop pod are part of the map
            // and have to be reachable when the owner finally releases them.
            IReadOnlyList<Pawn> pawns = map.mapPawns != null ? map.mapPawns.AllPawns : null;
            if (pawns != null)
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null || p.Destroyed)
                    {
                        continue;
                    }
                    // Undo the renumber so the owner's ids on the wire index straight into this map.
                    // NOT everything gets renumbered: MapMirror walks listerThings, and a pawn still
                    // inside a drop pod is not in that list. Subtracting the offset from those gave
                    // negative keys that could never match (-203965355 in the 2026-12-02 log).
                    int localId = p.thingIDNumber;
                    int key = localId >= offset ? localId - offset : localId;
                    table[key] = p;
                    count++;
                    if (!p.Spawned)
                    {
                        parked++;
                    }
                }
            }
            PruneStaleMotions();
            RimLog.Message(Prefix + " mirror stream: viewer attached tile=" + tile + " offset=" + offset +
                           " pawns=" + count + " (notOnMap=" + parked + ")");
        }

        /// <summary>
        /// 踢掉插值缓存里已经没人认领的条目 —— 也就是这张图重新加载之前留下的、别的图也不要的。
        ///
        /// 注意两套号不通用：PawnsByTile 的**键**是图主那边的原始编号，
        /// 而 Motions 的键是本地人的 thingIDNumber。所以不能拿键比，要把所有镜像图的人
        /// 摊开取 thingIDNumber 来做白名单。
        /// </summary>
        private static void PruneStaleMotions()
        {
            if (Motions.Count == 0)
            {
                return;
            }
            try
            {
                HashSet<int> known = new HashSet<int>();
                foreach (Dictionary<int, Pawn> t in PawnsByTile.Values)
                {
                    if (t == null)
                    {
                        continue;
                    }
                    foreach (Pawn p in t.Values)
                    {
                        if (p != null && !p.Destroyed)
                        {
                            known.Add(p.thingIDNumber);
                        }
                    }
                }
                List<int> stale = null;
                foreach (int id in Motions.Keys)
                {
                    if (!known.Contains(id))
                    {
                        if (stale == null)
                        {
                            stale = new List<int>();
                        }
                        stale.Add(id);
                    }
                }
                if (stale == null)
                {
                    return;
                }
                for (int i = 0; i < stale.Count; i++)
                {
                    Motions.Remove(stale[i]);
                }
            }
            catch (Exception ex)
            {
                RimLog.Warning(Prefix + " motion prune failed: " + ex.Message);
            }
        }

        internal static void ApplyState(byte[] body)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream(body))
                {
                    using (BinaryReader r = new BinaryReader(ms))
                    {
                        int tile = r.ReadInt32();
                        Map map = MirrorAt(tile);
                        if (map == null)
                        {
                            return;
                        }
                        int count = r.ReadInt32();
                        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        List<int> pendingPark = null;
                        for (int i = 0; i < count; i++)
                        {
                            int id = r.ReadInt32();
                            short x = r.ReadInt16();
                            short z = r.ReadInt16();
                            byte rot = r.ReadByte();
                            byte flagsPacked = r.ReadByte();
                            byte extra = r.ReadByte();
                            // 高 3 位是原版姿态，低 4 位是原来那几个开关。
                            byte posture = (byte)((flagsPacked >> 4) & 0x7);
                            byte flags = (byte)(flagsPacked & 0x0F);
                            Dictionary<int, Pawn> table = PawnsOf(tile);
                            Pawn p;
                            if (table == null || !table.TryGetValue(id, out p) || p == null || p.Destroyed)
                            {
                                _unmatchedIds++;
                                // 诊断（2026-12-06）：只在每 10 秒的汇总里报前 10 个，别刷屏。
                                if (UnmatchedSample.Count < 10)
                                {
                                    UnmatchedSample.Add(id);
                                }
                                continue;
                            }
                            // 爬行 / 空闲：直接存图主端算出来的结果，渲染那边按同名读（见 MirrorStatePatches）。
                            MirrorCrawling[p.thingIDNumber] = (extra & ExtraCrawling) != 0;
                            MirrorIdle[p.thingIDNumber] = (extra & ExtraIdle) != 0;
                            // 征召：原版就一个布尔，直接设，殖民者栏的图标和举枪姿势都会自己跟上。
                            try
                            {
                                if (p.drafter != null)
                                {
                                    bool wanted = (extra & ExtraDrafted) != 0;
                                    if (p.drafter.Drafted != wanted)
                                    {
                                        // 诊断（2026-12-06）：用户"点了征召又被打回去"要能查到是谁打回去的。
                                        // 只在"从已征召变回未征召"时打一行，正常情况不刷。
                                        if (p.drafter.Drafted && !wanted)
                                        {
                                            RimLog.Warning(Prefix + " 征召被同步打回：id=" + p.thingIDNumber +
                                                           " who=" + (p.LabelShort ?? "?") +
                                                           " tile=" + tile + "（图主那边现在说他是未征召）");
                                        }
                                        // 这是"同步图主的状态"，不是玩家点的操作。
                                        // 不挂抑制开关的话，PawnOrder 的征召拦截会把它当成玩家操作
                                        // 再发一条命令回图主，两边每包对着打。
                                        PawnOrderService.SuppressLocalIntercepts = true;
                                        try
                                        {
                                            p.drafter.Drafted = wanted;
                                        }
                                        finally
                                        {
                                            PawnOrderService.SuppressLocalIntercepts = false;
                                        }
                                    }
                                }
                            }
                            catch
                            {
                            }
                            // 开火模式（2026-12-09）：原版那个 toggle 的 isActive 直接读这个字段
                            // （RimWorld/Pawn_DraftController.cs:202 `isActive = () => FireAtWill`），
                            // 图主说什么就是什么。和征召同一条纪律：这是"同步图主的状态"，
                            // 不是玩家点的操作，必须挂抑制开关，否则 PawnOrder 那条 setter 拦截
                            // 会把它当成一次点击再发回图主，两边每 16 ms 对着打。
                            try
                            {
                                if (p.drafter != null)
                                {
                                    bool wantFire = (extra & ExtraFireAtWill) != 0;
                                    if (p.drafter.FireAtWill != wantFire)
                                    {
                                        PawnOrderService.SuppressLocalIntercepts = true;
                                        try
                                        {
                                            p.drafter.FireAtWill = wantFire;
                                        }
                                        finally
                                        {
                                            PawnOrderService.SuppressLocalIntercepts = false;
                                        }
                                    }
                                }
                            }
                            catch
                            {
                            }
                            // 手上有没有真装备（ExtraArmed）：这里只登记图主算出来的结果，
                            // 装/摘由 PawnStatePacket 的 MirrorGear 拿它 + 同一包里的 WeaponDef 一起决定。
                            MirrorArmed[p.thingIDNumber] = (extra & ExtraArmed) != 0;
                            bool onMap = (flags & FlagSpawned) != 0;
                            if (!onMap)
                            {
                                // 先别急着收：这一包末尾会告诉"谁被谁抱着"。被抱的人本来就不在图上，
                                // 收起来的话就没法把他放进抱他那个人怀里。所以推迟到名单解析完再决定。
                                if (pendingPark == null)
                                {
                                    pendingPark = new List<int>();
                                }
                                pendingPark.Add(id);
                                continue;
                            }
                            // 这一包说他在图上 —— 那就不可能还在谁怀里，先把搬运容器摘掉。
                            ReleaseFromCarry(p);
                            IntVec3 cell = new IntVec3(x, 0, z);
                            if (!cell.InBounds(map))
                            {
                                continue;
                            }
                            if (!p.Spawned)
                            {
                                // 同理减速：连续几包都说"在图上"才摆回来。
                                int back = BumpStreak(AwayStreak, p.thingIDNumber, false);
                                if (back < SpawnFlipStreak)
                                {
                                    continue;
                                }
                                // The owner released this pawn and a mirror never ticks a drop pod
                                // open, so we take it out of its container ourselves.
                                try
                                {
                                    ThingOwner owner = p.holdingOwner;
                                    if (owner != null)
                                    {
                                        owner.Remove(p);
                                    }
                                    GenSpawn.Spawn(p, cell, map, new Rot4(rot));
                                    // 摆回来时把上一次的走路状态清干净。不清的话原版画位置会用
                                    // TweenedPosRoot = nextCell * MovePercentage + Position * (1-p)，
                                    // 而片段里带来的 MovePercentage 可能是 1.00（日志实测出现过），
                                    // 于是画在对面的格子，看起来又是一次跳。
                                    try
                                    {
                                        if (p.pather != null)
                                        {
                                            p.pather.StopDead();
                                        }
                                        if (p.jobs != null)
                                        {
                                            // 同步写入，必须挂抑制开关（S1 新加的 StopAll 拦截）：
                                            // "把上一次的走路/休眠状态清干净"是镜像流自己的清理，
                                            // 不是玩家点的操作。不包的话每包都会往图主发一条命令
                                            // （同一个开关、同一个理由，见
                                            // PawnOrderService.SuppressLocalIntercepts 的注释）。
                                            bool oldSuppress = PawnOrderService.SuppressLocalIntercepts;
                                            PawnOrderService.SuppressLocalIntercepts = true;
                                            try
                                            {
                                                p.jobs.StopAll();
                                            }
                                            finally
                                            {
                                                PawnOrderService.SuppressLocalIntercepts = oldSuppress;
                                            }
                                        }
                                    }
                                    catch
                                    {
                                    }
                                    Motion reset;
                                    reset.Prev = cell.ToVector3Shifted();
                                    reset.PrevMs = now;
                                    reset.Cur = reset.Prev;
                                    reset.CurMs = now;
                                    Motions[p.thingIDNumber] = reset;
                                    _releasedPawns++;
                                    RimLog.Message(Prefix + " mirror stream: released pawn id=" + id +
                                                   " onto map at " + cell);
                                }
                                catch (Exception re)
                                {
                                    RimLog.Error(Prefix + " mirror stream: could not release pawn id=" + id + ": " + re.Message);
                                }
                                continue;
                            }
                            // 一直在图上：把减速计数清回零，别让老的计数留着影响下次判断。
                            BumpStreak(AwayStreak, p.thingIDNumber, false);
                            if (p.Position != cell)
                            {
                                // NOT TrueCenter(): on a map that never ticks, the vanilla centre
                                // query does not follow Position (measured 2026-12-02: pos moved
                                // 108,90 -> 110,90 while trueCenter stayed 113.5,90.5).
                                Vector3 from = p.Position.ToVector3Shifted();
                                Vector3 to = cell.ToVector3Shifted();
                                p.Position = cell;
                                Motion m;
                                if (Motions.TryGetValue(p.thingIDNumber, out m))
                                {
                                    m.Prev = m.Cur;
                                    m.PrevMs = m.CurMs;
                                    m.Cur = to;
                                    m.CurMs = now;
                                }
                                else
                                {
                                    m.Prev = from;
                                    m.PrevMs = now - _stateEveryMs;
                                    m.Cur = to;
                                    m.CurMs = now;
                                }
                                Motions[p.thingIDNumber] = m;
                                _movedPawns++;
                            }
                            if (p.Rotation.AsInt != rot)
                            {
                                p.Rotation = new Rot4(rot);
                            }
                            // 朝向的**权威值**存一份（缺陷 3，2026-12-08）。镜像图不 tick ⇒ 这个 pawn 的
                            // pather.Moving 恒 false、jobs.curJob 恒 null，于是
                            // Verse.Pawn_RotationTracker.UpdateRotation() 每 tick 都掉到最后那句
                            // `if (pawn.Drafted) pawn.Rotation = Rot4.South;`，把上面这一行刚写好的朝向
                            // 改回"面向镜头"。那一句由 MirrorVisualTick 的前缀整段拦掉（见那里的长注释），
                            // 拦掉之后由那条前缀把这里存的值交回去 —— 所以这里必须每包都记，即使值没变。
                            StreamedRotation[p.thingIDNumber] = rot;
                            if (StreamedRotation.Count > 4096)
                            {
                                // 保险：走掉的人不会被摘掉，长局里这张表只会越长越大。镜像图上的人通常
                                // 几十个，4096 是远远够用的上界；真撞上了清一次，下一包就都补回来。
                                StreamedRotation.Clear();
                            }
                            // 倒地：原版那个闩（Verse.Pawn_HealthTracker.forceDowned，签名见文件里"生命体征"那段）。
                            // 双向写：以前是单向的（只设不清），图主那边的人站起来以后，镜像图上这个闩
                            // 会永远留着 true。只在值不对时写，不做无谓的脏标记。
                            // 它不改 healthState（那是 private，改了就等于伪造一个原版意义上的 Downed），
                            // 也不会碰任何伤势数据；画面上"躺着"本来就是姿态那一份流在管。
                            try
                            {
                                bool wantDown = (flags & FlagDowned) != 0;
                                if (p.health != null && p.health.forceDowned != wantDown)
                                {
                                    p.health.forceDowned = wantDown;
                                }
                            }
                            catch
                            {
                            }
                            if ((flags & FlagPrisoner) != 0)
                            {
                                ApplyPrisoner(p, map);
                            }
                            ApplyPosture(p, posture);
                        }
                        _stateApplied++;
                        // 包尾第一份名单：谁被谁抱着（原版关系）。
                        // 在这包的人摆好之后再处理：把被抱的塞进搬运容器，
                        // 之前抱着、这次没被抱的从容器里取出来。
                        List<int> carriedPawnIds = null;
                        List<int> carrierIds = null;
                        if (ms.Position < ms.Length)
                        {
                            int carriedCount = r.ReadInt32();
                            if (carriedCount > 0 && carriedCount < 4096)
                            {
                                carriedPawnIds = new List<int>(carriedCount);
                                carrierIds = new List<int>(carriedCount);
                                for (int i = 0; i < carriedCount; i++)
                                {
                                    carriedPawnIds.Add(r.ReadInt32());
                                    carrierIds.Add(r.ReadInt32());
                                }
                            }
                        }
                        ApplyCarriedList(tile, carriedPawnIds, carrierIds);
                        // 名单解析完才决定谁该收起来：被抱着的那几个不收（人家在怀里）。
                        // 没在名单里的才收，而且要连续几包都说"不在图上"才收 ——
                        // 一收一摆就是"晃"（用户 2026-12-03 报的囚犯床上乱晃）。
                        if (pendingPark != null)
                        {
                            HashSet<int> carriedNow = carriedPawnIds != null
                                                      ? new HashSet<int>(carriedPawnIds)
                                                      : null;
                            Dictionary<int, Pawn> tableNow = PawnsOf(tile);
                            for (int i = 0; i < pendingPark.Count; i++)
                            {
                                int parkId = pendingPark[i];
                                if (carriedNow != null && carriedNow.Contains(parkId))
                                {
                                    continue;
                                }
                                Pawn pp;
                                if (tableNow == null || !tableNow.TryGetValue(parkId, out pp) ||
                                    pp == null || pp.Destroyed)
                                {
                                    continue;
                                }
                                int away = BumpStreak(AwayStreak, pp.thingIDNumber, true);
                                if (pp.Spawned && away >= SpawnFlipStreak)
                                {
                                    pp.DeSpawn();
                                    _parkedPawns++;
                                }
                            }
                        }
                        // 包尾那份名单是图主明确说的"这几个已经不在我这张图上了"。
                        // 只删这份名单上的人；没写进来的一个都不动（"没出现"不算"走了"）。
                        List<int> removed = null;
                        if (ms.Position < ms.Length)
                        {
                            int removedCount = r.ReadInt32();
                            if (removedCount > 0 && removedCount < 4096)
                            {
                                removed = new List<int>(removedCount);
                                for (int i = 0; i < removedCount; i++)
                                {
                                    removed.Add(r.ReadInt32());
                                }
                            }
                        }
                        ApplyRemoved(tile, removed);
                        // 死掉的那几个：走原版死亡流程，在这张镜像图上留下尸体，而不是人没了。
                        // 每条带一个伤害类型名，用来让原版死亡信写出死因。
                        List<int> deadIds = null;
                        List<string> deadCauses = null;
                        if (ms.Position < ms.Length)
                        {
                            int deadCount = r.ReadInt32();
                            if (deadCount > 0 && deadCount < 4096)
                            {
                                deadIds = new List<int>(deadCount);
                                deadCauses = new List<string>(deadCount);
                                for (int i = 0; i < deadCount; i++)
                                {
                                    deadIds.Add(r.ReadInt32());
                                    deadCauses.Add(r.ReadString());
                                }
                            }
                        }
                        ApplyDeaths(tile, deadIds, deadCauses);
                        // 图主说"你在这张图上已经没有活人也没有自由人了" → 丢视野，走撤图流程。
                        bool visionLost = false;
                        if (ms.Position < ms.Length)
                        {
                            visionLost = r.ReadByte() != 0;
                        }
                        if (visionLost)
                        {
                            // 不立刻撤：等 2 秒、先弹信（见 ScheduleVisionDrop / TickPendingVisionDrops）。
                            ScheduleVisionDrop(tile);
                        }
                        // 包尾第二份名单：谁在哪张床上（观看端据此补原版 LayDown）。
                        // 顺序必须跟发送端一字不差：visionLost 之后才是床和容器 ——
                        // 2026-12-03 18:22 就是因为把这两段读到了 visionLost 前面，
                        // 每一包都 EndOfStreamException，一秒刷六十条。
                        Dictionary<int, int> bedPairs = null;
                        if (ms.Position < ms.Length)
                        {
                            int bedCount = r.ReadInt32();
                            if (bedCount > 0 && bedCount < 4096)
                            {
                                bedPairs = new Dictionary<int, int>(bedCount);
                                for (int i = 0; i < bedCount; i++)
                                {
                                    int pawnId = r.ReadInt32();
                                    int bedId = r.ReadInt32();
                                    bedPairs[pawnId] = bedId;
                                }
                            }
                        }
                        ApplyBedList(tile, bedPairs);
                        // 包尾第三份名单：谁在哪个容器里（运输舱、柜子）。
                        Dictionary<int, int> boxPairs = null;
                        if (ms.Position < ms.Length)
                        {
                            int boxCount = r.ReadInt32();
                            if (boxCount > 0 && boxCount < 4096)
                            {
                                boxPairs = new Dictionary<int, int>(boxCount);
                                for (int i = 0; i < boxCount; i++)
                                {
                                    int pawnId = r.ReadInt32();
                                    int boxId = r.ReadInt32();
                                    boxPairs[pawnId] = boxId;
                                }
                            }
                        }
                        ApplyContainerList(tile, boxPairs);
                        // 包尾第四~七段（进度条 / 生命体征 / 摘要 / 需求条）不在这条流上了：
                        // 它们已经搬到 90 号大包（Net\PawnStatePacket.cs），那边 10 Hz 一条全量。
                        // 这里不再往下读 —— 发送端也不再往下写。老版本的包到这里就结束，
                        // 多出来的字节被忽略；新版本读到 boxPairs 就收工，两端不会错位。
                    }
                }
                long nowLog = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (nowLog - _lastApplyLogMs >= 10000L)
                {
                    _lastApplyLogMs = nowLog;
                    PruneStaleSamples(nowLog);
                    RimLog.Message(Prefix + " mirror stream recv: state=" + _stateApplied +
                                   " movedPawns=" + _movedPawns + " released=" + _releasedPawns +
                                   " parked=" + _parkedPawns + " carried=" + _carriedPawns +
                                   " bedJobs=" + _bedJobs + " boxed=" + _boxedPawns +
                                   " unmatchedIds=" + _unmatchedIds +
                                   " drawPosCalls=" + _drawPosHits + " indexed=" + IndexedPawnCount() +
                                   " needsApplied=" + _needsApplied + " needsMade=" + _needsCreated +
                                   " needsNoDef=" + _needsUnknownDefs + " needsMakeFail=" + _needsCreateFailed +
                                   (UnmatchedSample.Count > 0
                                       ? " unmatchedSample=[" + string.Join(",", UnmatchedSample.ToArray()) + "]"
                                       : "") +
                                   " | " + DescribeFirstPawn());
                    UnmatchedSample.Clear();
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror stream apply state failed: " + e);
            }
        }

        internal static void ApplyDelta(byte[] body)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream(body))
                {
                    using (BinaryReader r = new BinaryReader(ms))
                    {
                        int tile = r.ReadInt32();
                        Map map = MirrorAt(tile);
                        if (map == null)
                        {
                            return;
                        }
                        int offset = MapMirror.OffsetOf(map);
                        int terrainCount = r.ReadInt32();
                        int terrainDone = 0;
                        for (int i = 0; i < terrainCount; i++)
                        {
                            int index = r.ReadInt32();
                            string defName = r.ReadString();
                            TerrainDef def = DefDatabase<TerrainDef>.GetNamedSilentFail(defName);
                            if (def == null || index < 0 || index >= map.cellIndices.NumGridCells)
                            {
                                continue;
                            }
                            IntVec3 cell = map.cellIndices.IndexToCell(index);
                            map.terrainGrid.SetTerrain(cell, def);
                            map.mapDrawer.MapMeshDirty(cell, MapMeshFlagDefOf.Terrain);
                            terrainDone++;
                        }
                        int spawnCount = r.ReadInt32();
                        int spawnDone = 0;
                        for (int i = 0; i < spawnCount; i++)
                        {
                            short x = r.ReadInt16();
                            short z = r.ReadInt16();
                            byte rot = r.ReadByte();
                            string defName = r.ReadString();
                            string stuffName = r.ReadString();
                            int ownerId = r.ReadInt32();
                            ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                            IntVec3 cell = new IntVec3(x, 0, z);
                            if (def == null || !cell.InBounds(map))
                            {
                                continue;
                            }
                            ThingDef stuff = string.IsNullOrEmpty(stuffName)
                                             ? null
                                             : DefDatabase<ThingDef>.GetNamedSilentFail(stuffName);
                            // 用户口径（2026-12-04，"乙"）：缺材质就用默认材质造出来，**不许丢东西**。
                            // 代价是颜色/材质可能不对，所以必须报出来——否则就是静默的"铀墙变木墙"。
                            // ThingMaker 自己对 madeFromStuff && stuff=null 会 Assigning default，
                            // 所以这里给 null 它就按默认造，不会崩。
                            if (def.MadeFromStuff && stuff == null)
                            {
                                _deltaDefaultStuff++;
                                if (_deltaDefaultStuff == 1 || _deltaDefaultStuff % 50 == 0)
                                {
                                    RimLog.Warning(Prefix + " mirror delta: " + def.defName +
                                                   " 没有材质，用默认材质造（累计 " + _deltaDefaultStuff +
                                                   " 件）。对方版本旧或材质名对不上时会出现。");
                                }
                            }
                            Thing thing = ThingMaker.MakeThing(def, stuff);
                            thing.thingIDNumber = ownerId + offset;
                            GenSpawn.Spawn(thing, cell, map, new Rot4(rot));
                            spawnDone++;
                        }
                        int deadCount = r.ReadInt32();
                        int deadDone = 0;
                        for (int i = 0; i < deadCount; i++)
                        {
                            int ownerId = r.ReadInt32();
                            Thing t = FindThingById(map, ownerId + offset);
                            if (t != null && !t.Destroyed)
                            {
                                t.Destroy(DestroyMode.Vanish);
                                deadDone++;
                            }
                        }
                        // 门：全量名单，排在最后读（spawn 已经在上面做完了，这里才找得到东西）。
                        // 老包没有这一段 —— 读到流尾就跳过，绝不能让读指针错位。
                        List<DoorWire> doors = null;
                        if (ms.Position < ms.Length)
                        {
                            int doorCount = r.ReadInt32();
                            if (doorCount > 0 && doorCount < 65536)
                            {
                                doors = new List<DoorWire>(doorCount);
                                for (int i = 0; i < doorCount; i++)
                                {
                                    DoorWire dw;
                                    dw.Id = r.ReadInt32();
                                    dw.Open = r.ReadByte() != 0;
                                    dw.TicksSinceOpen = r.ReadInt16();
                                    doors.Add(dw);
                                }
                            }
                        }
                        int doorsDone = ApplyDoors(map, offset, doors);
                        _deltaApplied++;
                        long nowApplyLog = NowMs();
                        if (nowApplyLog - _lastDeltaApplyLogMs >= 10000L)
                        {
                            _lastDeltaApplyLogMs = nowApplyLog;
                            RimLog.Message(Prefix + " mirror delta applied tile=" + tile + " terrain=" + terrainDone +
                                           "/" + terrainCount + " spawns=" + spawnDone + "/" + spawnCount +
                                           " deaths=" + deadDone + "/" + deadCount +
                                           " doors=" + doorsDone + "/" + (doors != null ? doors.Count : 0) +
                                           (_deltaDefaultStuff > 0 ? " defaultStuff=" + _deltaDefaultStuff : ""));
                        }
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror stream apply delta failed: " + e);
            }
        }

        // ---- 门开关状态 + 工作进度条（2026-12-04）-------------------------------------
        //
        // 这两件事都只碰"画出来的东西"：
        //   · 门：写两个 protected 字段（openInt / ticksSinceOpen），**不调** DoorOpen()/DoorTryClose()。
        //     那两个会放音效、往 Map.events 里塞 Notify_DoorOpened/Closed —— 那是逻辑，
        //     而且观看端会听到别人家的开门声。
        //   · 进度条：在镜像图上造原版同款的那颗渲染 Mote（MoteProgressBar），只写
        //     progress / offsetZ / alwaysShow，**不开 AI、不开 job 驱动、不推进任何 tick**。
        //     铁律不变：谁的地图谁计算，镜像图一个 tick 都不跑。

        private static bool EnsureDoorFields()
        {
            try
            {
                if (_doorFieldsTried)
                {
                    return _doorOpenField != null;
                }
                _doorFieldsTried = true;
                // 反编译依据（ilspycmd -t RimWorld.Building_Door，1.7.5028 rev893）：
                //   public bool Open => openInt;      ← 只读属性，没有 setter，改不了
                //   protected bool openInt;           ← 真正可写的字段
                //   protected int ticksSinceOpen;     ← 门板滑动进度（OpenPct）
                _doorOpenField = AccessTools.Field(typeof(Building_Door), "openInt");
                _doorTicksSinceOpenField = AccessTools.Field(typeof(Building_Door), "ticksSinceOpen");
                if (_doorOpenField == null)
                {
                    RimLog.Error(Prefix + " 门状态同步关闭：Building_Door.openInt 反射不到。" +
                                 "观看端门会永远停在开局那一刻（人走过去像穿过一扇关着的门）。");
                    return false;
                }
                RimLog.Message(Prefix + " 门状态同步就绪：Building_Door.openInt / ticksSinceOpen 反射取得（protected，" +
                               "Open 是只读属性所以只能写字段）");
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " 门状态同步关闭：反射 Building_Door 字段失败：" + e);
                return false;
            }
        }

        /// <summary>
        /// 图主端：把这张图上所有门的开关状态拍一张全量快照。
        /// 为什么全量而不是只发变化：门数量少（一个基地几十扇），全量最省事，
        /// 也不会漏掉"一次 delta 里开了又关"或者"这一包丢了"的情况。
        /// 返回 null 表示"这次什么都别发"（反射不可用 / 这张图没有门）。
        /// </summary>
        private static List<DoorWire> CollectDoors(Map map)
        {
            try
            {
                if (map == null || !EnsureDoorFields())
                {
                    return null;
                }
                // ThingRequestGroup.Door ⇔ ThingDef.IsDoor ⇔ typeof(Building_Door).IsAssignableFrom(thingClass)
                // （Verse\ThingListGroupHelper.cs 的 Includes），所以 mod 的门只要仍继承 Building_Door 都在里面。
                // 用它而不是遍历 AllThings：这是按组索引的表，几十扇门就是几十次访问。
                List<Thing> all = map.listerThings.ThingsInGroup(ThingRequestGroup.Door);
                if (all == null || all.Count == 0)
                {
                    return null;
                }
                List<DoorWire> list = new List<DoorWire>(all.Count);
                for (int i = 0; i < all.Count; i++)
                {
                    Building_Door d = all[i] as Building_Door;
                    if (d == null || d.Destroyed || !d.Spawned)
                    {
                        continue;
                    }
                    DoorWire w;
                    w.Id = d.thingIDNumber;
                    w.Open = (bool)_doorOpenField.GetValue(d);
                    int tso = 0;
                    if (_doorTicksSinceOpenField != null)
                    {
                        tso = (int)_doorTicksSinceOpenField.GetValue(d);
                    }
                    if (tso < 0)
                    {
                        tso = 0;
                    }
                    if (tso > short.MaxValue)
                    {
                        tso = short.MaxValue;
                    }
                    w.TicksSinceOpen = tso;
                    list.Add(w);
                }
                return list;
            }
            catch (Exception e)
            {
                _doorReflectErrors++;
                if (_doorReflectErrors == 1 || _doorReflectErrors % 100 == 0)
                {
                    RimLog.Error(Prefix + " 收集门状态失败（累计 " + _doorReflectErrors + " 次）：" + e.Message);
                }
                return null;
            }
        }

        /// <summary>
        /// 观看端：按 id 把门的状态按上去。返回真的变了的扇数（只用于日志）。
        /// 不逐扇 FindThingById：门 × 全图东西是 O(n·m)，这里改成一次扫表 + 字典命中。
        /// </summary>
        private static int ApplyDoors(Map map, int offset, List<DoorWire> doors)
        {
            try
            {
                if (map == null || doors == null || doors.Count == 0 || !EnsureDoorFields())
                {
                    return 0;
                }
                Dictionary<int, DoorWire> want = new Dictionary<int, DoorWire>(doors.Count);
                for (int i = 0; i < doors.Count; i++)
                {
                    // 线上是图主端原始编号，镜像图上是 ownerId + offset（MapMirror 统一重编号）。
                    want[doors[i].Id + offset] = doors[i];
                }
                int done = 0;
                List<Thing> all = map.listerThings.AllThings;
                for (int i = 0; i < all.Count; i++)
                {
                    Building_Door d = all[i] as Building_Door;
                    if (d == null)
                    {
                        continue;
                    }
                    DoorWire w;
                    if (!want.TryGetValue(d.thingIDNumber, out w))
                    {
                        continue;
                    }
                    if (SetDoorState(d, w.Open, w.TicksSinceOpen))
                    {
                        done++;
                    }
                }
                _doorsApplied += done;
                long now = NowMs();
                if (now - _lastDoorApplyLogMs >= 10000L)
                {
                    _lastDoorApplyLogMs = now;
                    RimLog.Message(Prefix + " mirror doors applied: " + done + "/" + want.Count +
                                   " 扇这一刻真的变了（累计 " + _doorsApplied + "）");
                }
                return done;
            }
            catch (Exception e)
            {
                _doorReflectErrors++;
                if (_doorReflectErrors == 1 || _doorReflectErrors % 100 == 0)
                {
                    RimLog.Error(Prefix + " 应用门状态失败（累计 " + _doorReflectErrors + " 次）：" + e.Message);
                }
                return 0;
            }
        }

        private static bool SetDoorState(Building_Door d, bool open, int ticksSinceOpen)
        {
            try
            {
                bool changed = false;
                bool curOpen = (bool)_doorOpenField.GetValue(d);
                if (curOpen != open)
                {
                    _doorOpenField.SetValue(d, open);
                    changed = true;
                    // 原版 DoorOpen/DoorTryClose 里还会做两件事，这里都不做：
                    //   · CheckClearReachabilityCacheBecauseOpenedOrClosed()：镜像图不跑寻路，无所谓；
                    //   · PlayOneShot + Map.events.Notify_DoorOpened/Closed：放音效/发事件是"逻辑"，
                    //     而且观看端不该听到对面基地的开门声。
                }
                if (_doorTicksSinceOpenField != null)
                {
                    int max = 1;
                    try
                    {
                        max = d.TicksToOpenNow;
                    }
                    catch
                    {
                    }
                    if (max < 1)
                    {
                        max = 1;
                    }
                    int want = ticksSinceOpen;
                    if (want < 0)
                    {
                        want = 0;
                    }
                    if (want > max)
                    {
                        want = max;
                    }
                    int cur = (int)_doorTicksSinceOpenField.GetValue(d);
                    if (cur != want)
                    {
                        _doorTicksSinceOpenField.SetValue(d, want);
                        changed = true;
                    }
                }
                return changed;
            }
            catch (Exception e)
            {
                _doorReflectErrors++;
                if (_doorReflectErrors == 1 || _doorReflectErrors % 100 == 0)
                {
                    RimLog.Error(Prefix + " 设置门状态失败（累计 " + _doorReflectErrors + " 次）：" + e.Message);
                }
                return false;
            }
        }
    }
}
