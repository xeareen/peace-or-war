using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using Verse;
using Verse.AI;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 77：图主 -> 观看方，"这个人现在在干什么 + 干到几成"。
    ///
    /// 500 ms 一次，ReliableOrdered，**只发变化过的人**（换活 / 换目标 / 进度跨过 4/255）。
    ///
    /// 铁律：B 是 B 图的唯一计算者。所以这里只有两个方向：
    ///   · 图主端（Tick）只**读**自己真图上的 pawn.jobs，一个字段都不写；
    ///   · 观看端（Handle）只把结果**存进字典**给 UI / 悬停显示用，绝不 StartJob、绝不 curJob=、
    ///     绝不碰 jobDriver。镜像图上跑一个 job 就等于第二个人在算同一件事。
    ///
    /// 反编译核对（ilspycmd -t，1.7.5028 rev893，C:\steam\steamapps\common\RimWorld\Assembly-CSharp.dll）：
    ///   · Verse.Pawn.CurJob      => jobs?.curJob            （Verse.Pawn.cs，public 属性）
    ///   · Verse.Pawn.CurJobDef   => CurJob?.def             （同上）
    ///   · Verse.AI.Pawn_JobTracker.curJob   —— public Job 字段     （Pawn_JobTracker.cs:14）
    ///   · Verse.AI.Pawn_JobTracker.curDriver —— public JobDriver 字段（Pawn_JobTracker.cs:16）
    ///   · Verse.AI.Job.targetA   —— public LocalTargetInfo **字段**（Job.cs:targetA = LocalTargetInfo.Invalid）
    ///   · Verse.LocalTargetInfo.Thing / .Cell / .IsValid / .HasThing（LocalTargetInfo.cs:13-79）
    ///     Cell 在"目标是东西"时返回 thing.PositionHeld（LocalTargetInfo.cs:69-79），正是要显示的位置。
    ///   · Verse.AI.JobDriver.ticksLeftThisToil —— public int **字段在 JobDriver 上**，不在 Toil 上
    ///     （JobDriver.cs:28；本版本 Toil 里已经没有这个字段，Toil.cs 只有 defaultDuration）。
    ///   · Verse.AI.JobDriver.CurToil —— protected 属性（JobDriver.cs:52），只能反射。
    ///   · Verse.AI.Toil.defaultDuration / defaultCompleteMode —— public 字段（Toil.cs:33-35）。
    ///
    /// 进度取数：**直接复用 MirrorStream 已经建好的那套**，不另算一套：
    ///   · 首选 MirrorStream.BarByPawn —— 它是 Verse.AI.ToilEffects.WithProgressBar 传进来的
    ///     progressGetter 包一层后记下的"原版当场喂给 MoteProgressBar.progress 的那个值"
    ///     （见 MirrorStream.Prefix_ToilProgressBar / RecordBar，MirrorStream.cs:4014-4091）。
    ///     私有字段，所以这里用 AccessTools 只读反射，取一次表引用后长期复用。
    ///   · 次选 MirrorStream.ComputeDriverBar —— 它自己的兜底公式（挖矿读目标耐久、割植物读
    ///     JobDriver_PlantWork.workDone，且只在 defaultCompleteMode==Never 的干活 toil 上算，
    ///     MirrorStream.cs:4163-4218）。同样反射调用，宁可多一次反射也不抄一份会走样的公式。
    ///   · 两个都取不到 → 发 0（不是发垃圾值：观看端也就画个空条）。
    /// </summary>
    internal static class JobSync
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>按真实时间算（游戏暂停时 TicksGame 不走，按 tick 节流会直接停住）。</summary>
        private const int SendEveryMs = 500;

        /// <summary>进度 0..255 上跨了多少才算"变了"。4/255 ≈ 1.6%，肉眼刚好能看出条在动。</summary>
        private const int PctStep = 4;

        /// <summary>一包最多带几个人。正常图几十人，超了下一轮接着发（不改基线，所以不会丢）。</summary>
        private const int MaxEntriesPerPacket = 300;

        /// <summary>
        /// "没有格子目标"的哨兵。short.MinValue 不可能是合法格子（地图最大 400，格子恒 &gt;= 0），
        /// 0 却是合法坐标，所以不能用 0 表示"没有目标"。
        /// </summary>
        private const short NoCell = short.MinValue;

        /// <summary>观看端字典的保鲜期：超过这么久没收到更新的人，条目丢掉（防止换图/换局后无限长）。</summary>
        private const long ViewKeepMs = 600000L;

        /// <summary>BarByPawn 的采样保鲜期，和 MirrorStream.BarSampleKeepMs 同口径（那边是 500）。</summary>
        private const long BarSampleFreshMs = 700L;

        // ---- 图主端 -------------------------------------------------------------------
        /// <summary>tile -> (图主端原始 thingID -> 上次发出去的那一份)。</summary>
        private static readonly Dictionary<int, Dictionary<int, SentState>> LastSent =
            new Dictionary<int, Dictionary<int, SentState>>();

        private static long _lastTickErrMs;
        private static long _lastSendErrMs;
        private static int _sentPackets;
        private static int _sentEntries;

        private struct SentState
        {
            public string Job;
            public int TargetId;
            public short X;
            public short Z;
            public byte Pct;

            public bool SameJobAs(PawnJobEntry e)
            {
                return TargetId == e.TargetId && X == e.CellX && Z == e.CellZ &&
                       string.Equals(Job, e.Job, StringComparison.Ordinal);
            }
        }

        // ---- 观看端 -------------------------------------------------------------------
        /// <summary>tile -> (图主端原始 thingID -> 存下来的那一份)。只给 UI 读，谁也不许拿它去 StartJob。</summary>
        private static readonly Dictionary<int, Dictionary<int, JobView>> Views =
            new Dictionary<int, Dictionary<int, JobView>>();

        /// <summary>一条"别人正在干什么"。PawnId 是**图主端**的原始编号（= MirrorStream.PawnTableOf 的键）。</summary>
        internal struct JobView
        {
            public string Job;
            public int TargetId;
            public short CellX;
            public short CellZ;
            public byte Pct;
            public long Ms;
        }

        // ---- 反射缓存（只读 MirrorStream 的既有实现）-----------------------------------
        private static bool _barTableTried;
        private static IDictionary _barTable;
        private static FieldInfo _barPctField;
        private static FieldInfo _barMsField;
        private static bool _driverBarTried;
        private static MethodInfo _computeDriverBar;
        private static bool _reflectionLogged;

        // ---- 发送端 -------------------------------------------------------------------

        /// <summary>
        /// 每帧由 Patch_RootPlayUpdate 调（见 Bootstrap.cs:244）。内部按 500 ms 节流。
        /// 只对本端**真图**（非镜像）且有人看的 tile 走一遍人。
        /// </summary>
        internal static void Tick()
        {
            // 2026-12-07：当前工作的**内容**已经搬进 90 号大包（Net\PawnStatePacket.cs，10 Hz 一条全量）。
            // 这里不再发 77 号包 —— 空壳留着只因为 Bootstrap.cs:261 每帧还在调它（Bootstrap 不在本次改动范围）。
            // 下面 SendOwnedMap / SentState / LastSent 那一整套发送半段现在是**死代码**，
            // 只作为"这条链原来怎么算的"的参照留着；下次动这个文件时整段删掉，别在这里加新东西。
            //
            // 唯一还在干的事：收掉过期的观看端条目（换图/换局后 Views 会一直涨）。
            // 原来这一步挂在发送前，停发之后必须单独留着，否则这条表就是一整局只增不减。
            try
            {
                PruneViews(NowMs());
            }
            catch (Exception e)
            {
                LogThrottled(ref _lastTickErrMs, Prefix + " job sync: prune 失败：" +
                                                  e.GetType().Name + ": " + e.Message);
            }
        }

        private static void SendOwnedMap(int tile, Map map, long now, bool paused)
        {
            IReadOnlyList<Pawn> all = map.mapPawns.AllPawns;
            if (all == null || all.Count == 0)
            {
                return;
            }
            Dictionary<int, SentState> last = Bucket(LastSent, tile);
            PawnJobSync msg = null;
            int sent = 0;

            for (int i = 0; i < all.Count; i++)
            {
                Pawn p = all[i];
                if (p == null || p.Destroyed || p.Dead || !p.Spawned)
                {
                    continue;
                }
                PawnJobEntry entry;
                try
                {
                    entry = BuildEntry(p, now, paused);
                }
                catch (Exception e)
                {
                    // 单个人算不出来只影响他自己这一条，不许打断整张图。
                    LogThrottled(ref _lastSendErrMs, Prefix + " job sync: 读不出这个人的工作 pawn=" +
                                                      (p.thingIDNumber) + "：" + e.Message);
                    continue;
                }

                SentState prev;
                bool had = last.TryGetValue(entry.PawnId, out prev);
                if (had && prev.SameJobAs(entry) && Delta(prev.Pct, entry.Pct) < PctStep)
                {
                    continue;
                }
                if (sent >= MaxEntriesPerPacket)
                {
                    // 不改基线：这一轮没发出去，下一轮还是"变了"，不会丢。
                    continue;
                }
                if (msg == null)
                {
                    msg = new PawnJobSync { TileId = tile };
                }
                msg.Pawns.Add(entry);

                SentState s;
                s.Job = entry.Job;
                s.TargetId = entry.TargetId;
                s.X = entry.CellX;
                s.Z = entry.CellZ;
                s.Pct = entry.Pct;
                last[entry.PawnId] = s;
                sent++;
            }

            if (msg == null || msg.Pawns.Count == 0)
            {
                return;
            }
            MirrorStream.RelayPayload(tile, NetCodec.IdPawnJob, msg, DeliveryMethod.ReliableOrdered);
            _sentPackets++;
            _sentEntries += msg.Pawns.Count;
            if (_sentPackets == 1 || _sentPackets % 200 == 0)
            {
                RimLog.Message(Prefix + " job sync: 已发 " + _sentPackets + " 包 / " + _sentEntries +
                               " 条（tile=" + tile + "，本包 " + msg.Pawns.Count + " 条）");
            }
        }

        /// <summary>把一个人这一刻的"在干什么"压成一条线上数据。只读，不写 pawn 的任何字段。</summary>
        internal static PawnJobEntry BuildEntry(Pawn p, long now, bool paused)
        {
            PawnJobEntry e = new PawnJobEntry
            {
                PawnId = p.thingIDNumber,
                Job = "",
                TargetId = 0,
                CellX = NoCell,
                CellZ = NoCell,
                Pct = 0,
            };

            Job job = null;
            try
            {
                job = p.jobs != null ? p.jobs.curJob : null;
            }
            catch
            {
                job = null;
            }
            if (job == null || job.def == null)
            {
                // 闲着：没有 job 名、没有目标、没有进度。
                return e;
            }
            e.Job = job.def.defName ?? "";

            try
            {
                LocalTargetInfo t = job.targetA;
                if (t.IsValid)
                {
                    if (t.HasThing)
                    {
                        Thing thing = t.Thing;
                        if (thing != null && !thing.Destroyed)
                        {
                            e.TargetId = thing.thingIDNumber;
                        }
                    }
                    IntVec3 cell = t.Cell;
                    if (cell.IsValid)
                    {
                        e.CellX = (short)cell.x;
                        e.CellZ = (short)cell.z;
                    }
                }
            }
            catch
            {
                // GetTarget 之类会抛的话，就当"这条活没有目标"，别把整条链带崩。
                e.TargetId = 0;
                e.CellX = NoCell;
                e.CellZ = NoCell;
            }

            float pct;
            if (TryBarSample(p, now, paused, out pct) || TryDriverBar(p, out pct))
            {
                e.Pct = ToByte(pct);
            }
            return e;
        }

        /// <summary>
        /// 首选：MirrorStream 记下的"原版当场画出来的百分比"。
        /// 表是 MirrorStream.BarByPawn（私有静态字段），这里只取一次引用（它是 static readonly，
        /// 从不重新赋值，只有 Clear/Remove），之后按人号查。
        /// </summary>
        private static bool TryBarSample(Pawn p, long now, bool paused, out float pct)
        {
            pct = 0f;
            if (!EnsureBarTable())
            {
                return false;
            }
            try
            {
                if (!_barTable.Contains(p.thingIDNumber))
                {
                    return false;
                }
                object sample = _barTable[p.thingIDNumber];
                if (sample == null)
                {
                    return false;
                }
                if (_barMsField != null)
                {
                    long ms = (long)_barMsField.GetValue(sample);
                    // 和 MirrorStream.CollectBars 同口径：暂停时样本不会刷新，按时间判新鲜度会把条判掉。
                    if (!paused && now - ms > BarSampleFreshMs)
                    {
                        return false;
                    }
                }
                if (_barPctField == null)
                {
                    return false;
                }
                pct = (float)_barPctField.GetValue(sample);
                if (pct < 0f)
                {
                    pct = 0f;
                }
                else if (pct > 1f)
                {
                    pct = 1f;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>次选：MirrorStream 自己的兜底公式（同一个方法，不是抄一份）。</summary>
        private static bool TryDriverBar(Pawn p, out float pct)
        {
            pct = 0f;
            if (!EnsureDriverBar())
            {
                return false;
            }
            try
            {
                object[] args = new object[] { p, 0f, null, false };
                bool ok = (bool)_computeDriverBar.Invoke(null, args);
                if (!ok)
                {
                    return false;
                }
                pct = (float)args[1];
                if (pct < 0f)
                {
                    pct = 0f;
                }
                else if (pct > 1f)
                {
                    pct = 1f;
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool EnsureBarTable()
        {
            if (_barTableTried)
            {
                return _barTable != null;
            }
            _barTableTried = true;
            try
            {
                FieldInfo f = AccessTools.Field(typeof(MirrorStream), "BarByPawn");
                if (f == null)
                {
                    LogReflectionOnce("进度条采样表 MirrorStream.BarByPawn 反射不到，进度只能靠兜底公式");
                    return false;
                }
                Type[] args = f.FieldType.GetGenericArguments();
                _barPctField = args.Length == 2 ? AccessTools.Field(args[1], "Pct") : null;
                _barMsField = args.Length == 2 ? AccessTools.Field(args[1], "Ms") : null;
                _barTable = f.GetValue(null) as IDictionary;
                if (_barTable == null || _barPctField == null)
                {
                    _barTable = null;
                    LogReflectionOnce("进度条采样表取不到（Pct 字段缺失或表不是 IDictionary），进度只能靠兜底公式");
                    return false;
                }
                RimLog.Message(Prefix + " job sync: 进度直接复用 MirrorStream.BarByPawn（原版喂给 MoteProgressBar 的那个值）");
                return true;
            }
            catch (Exception e)
            {
                _barTable = null;
                LogReflectionOnce("job sync: 反射 BarByPawn 失败（进度退化为兜底公式）：" + e.Message);
                return false;
            }
        }

        private static bool EnsureDriverBar()
        {
            if (_driverBarTried)
            {
                return _computeDriverBar != null;
            }
            _driverBarTried = true;
            try
            {
                _computeDriverBar = AccessTools.Method(typeof(MirrorStream), "ComputeDriverBar",
                    new[]
                    {
                        typeof(Pawn), typeof(float).MakeByRefType(), typeof(Thing).MakeByRefType(),
                        typeof(bool).MakeByRefType()
                    });
                if (_computeDriverBar == null)
                {
                    LogReflectionOnce("job sync: MirrorStream.ComputeDriverBar 反射不到，取不到进度的人一律发 0");
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                LogReflectionOnce("job sync: 反射 ComputeDriverBar 失败（取不到进度的人一律发 0）：" + e.Message);
                return false;
            }
        }

        // ---- 接收端 -------------------------------------------------------------------

        /// <summary>
        /// 观看端：把"谁在干什么"存进字典给 UI / 悬停用。
        /// **绝不 StartJob、绝不写 curJob / curDriver / toil** —— 镜像图上跑 job 就是第二个人在算。
        /// 主机顺带转发：图主是客户端时包先到主机（RelayPayload 在客户端只发给主机），
        /// 主机得按观看名单转给真正在看这张图的人，否则第三个人永远看不到。
        /// </summary>
        internal static void Handle(NetPeer peer, PawnJobSync msg)
        {
            try
            {
                if (msg == null || msg.TileId < 0 || msg.Pawns == null || msg.Pawns.Count == 0)
                {
                    return;
                }
                // 90 号已经写过这块图上的人之后，这条旧通道让位。
                if (!PawnStateService.LegacyMayWrite(msg.TileId, 0, 77))
                {
                    return;
                }
                int tile = msg.TileId;

                if (Session.IsServer && MirrorStream.OwnedMapOf(tile) == null)
                {
                    // 本机不是这块地的主人 => 这是别人家图主的包，转给在看的人。
                    MirrorStream.RelayPayload(tile, NetCodec.IdPawnJob, msg, DeliveryMethod.ReliableOrdered);
                }

                // 本机不看这张图（没有镜像图）就什么也不存：发过来的东西对我们没有落点。
                if (MirrorStream.MirrorMapOf(tile) == null)
                {
                    return;
                }

                long now = NowMs();
                Dictionary<int, JobView> views = ViewBucket(tile);
                int stored = 0;
                for (int i = 0; i < msg.Pawns.Count; i++)
                {
                    PawnJobEntry e = msg.Pawns[i];
                    if (e == null || e.PawnId <= 0)
                    {
                        continue;
                    }
                    JobView v;
                    v.Job = string.IsNullOrEmpty(e.Job) ? "" : e.Job;
                    v.TargetId = e.TargetId;
                    v.CellX = e.CellX;
                    v.CellZ = e.CellZ;
                    v.Pct = e.Pct;
                    v.Ms = now;
                    views[e.PawnId] = v;
                    stored++;
                }
                if (stored > 0 && RimLog.DiagOn)
                {
                    RimLog.Message(Prefix + " job sync: 存下 " + stored + " 条 tile=" + tile +
                                   "（只给界面显示用，没有人被 StartJob）");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " job sync: handle 失败：" + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>
        /// 90 号大包用：把一条"在干什么"落进观看端那张表（只给界面读，谁也不许拿它去 StartJob）。
        /// 和 77 号时代存的东西一模一样，只是入口换了。
        /// </summary>
        internal static void ApplyView(int tile, int pawnId, JobView v)
        {
            if (pawnId <= 0)
            {
                return;
            }
            v.Job = string.IsNullOrEmpty(v.Job) ? "" : v.Job;
            v.Ms = NowMs();
            ViewBucket(tile)[pawnId] = v;
        }

        /// <summary>
        /// 给 UI / 悬停显示用：这个人（图主端原始编号）现在在干什么。
        /// 返回 false = 还没有这个人的数据（不是"他在闲着"）。闲着返回 true 且 job == ""。
        /// </summary>
        internal static bool TryGetJob(int tile, int pawnId, out string job, out int targetId,
                                      out int cellX, out int cellZ, out byte pct)
        {
            job = "";
            targetId = 0;
            cellX = -1;
            cellZ = -1;
            pct = 0;
            try
            {
                Dictionary<int, JobView> views;
                if (!Views.TryGetValue(tile, out views) || views == null)
                {
                    return false;
                }
                JobView v;
                if (!views.TryGetValue(pawnId, out v))
                {
                    return false;
                }
                job = v.Job ?? "";
                targetId = v.TargetId;
                // 哨兵换回 -1：调用方不用知道 short.MinValue 这个约定。
                cellX = v.CellX == NoCell ? -1 : v.CellX;
                cellZ = v.CellZ == NoCell ? -1 : v.CellZ;
                pct = v.Pct;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void PruneViews(long now)
        {
            if (Views.Count == 0)
            {
                return;
            }
            List<int> deadTiles = null;
            foreach (KeyValuePair<int, Dictionary<int, JobView>> pair in Views)
            {
                // 镜像图不在了（换图 / 被收掉）：整块地的条目一起丢。
                if (MirrorStream.MirrorMapOf(pair.Key) == null)
                {
                    if (deadTiles == null)
                    {
                        deadTiles = new List<int>();
                    }
                    deadTiles.Add(pair.Key);
                    continue;
                }
                Dictionary<int, JobView> views = pair.Value;
                if (views == null || views.Count == 0)
                {
                    continue;
                }
                List<int> dead = null;
                foreach (KeyValuePair<int, JobView> v in views)
                {
                    if (now - v.Value.Ms > ViewKeepMs)
                    {
                        if (dead == null)
                        {
                            dead = new List<int>();
                        }
                        dead.Add(v.Key);
                    }
                }
                if (dead != null)
                {
                    for (int i = 0; i < dead.Count; i++)
                    {
                        views.Remove(dead[i]);
                    }
                }
            }
            if (deadTiles != null)
            {
                for (int i = 0; i < deadTiles.Count; i++)
                {
                    Views.Remove(deadTiles[i]);
                    LastSent.Remove(deadTiles[i]);
                }
            }
        }

        // ---- 小工具 -------------------------------------------------------------------

        private static Dictionary<int, SentState> Bucket(Dictionary<int, Dictionary<int, SentState>> d, int tile)
        {
            Dictionary<int, SentState> inner;
            if (!d.TryGetValue(tile, out inner))
            {
                inner = new Dictionary<int, SentState>();
                d[tile] = inner;
            }
            return inner;
        }

        private static Dictionary<int, JobView> ViewBucket(int tile)
        {
            Dictionary<int, JobView> inner;
            if (!Views.TryGetValue(tile, out inner))
            {
                inner = new Dictionary<int, JobView>();
                Views[tile] = inner;
            }
            return inner;
        }

        private static int TileOf(Map map)
        {
            try
            {
                if (map == null)
                {
                    return -1;
                }
                // 核过：Verse.Map.Tile => info.Tile，类型是 RimWorld.Planet.PlanetTile（readonly struct，
                // 有 public readonly int tileId 与 public bool Valid => tileId >= 0）。
                return map.Tile.Valid ? map.Tile.tileId : -1;
            }
            catch
            {
                return -1;
            }
        }

        private static int Delta(byte a, byte b)
        {
            return a > b ? a - b : b - a;
        }

        private static byte ToByte(float pct)
        {
            if (pct <= 0f)
            {
                return 0;
            }
            if (pct >= 1f)
            {
                return 255;
            }
            int v = (int)Math.Round(pct * 255f);
            if (v < 0)
            {
                v = 0;
            }
            if (v > 255)
            {
                v = 255;
            }
            return (byte)v;
        }

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private static void LogThrottled(ref long slot, string text)
        {
            long now = NowMs();
            if (now - slot < 10000L)
            {
                return;
            }
            slot = now;
            RimLog.Warning(text);
        }

        private static void LogReflectionOnce(string text)
        {
            if (_reflectionLogged)
            {
                return;
            }
            _reflectionLogged = true;
            RimLog.Warning(Prefix + " " + text);
        }
    }
}
