using System;
using System.Collections.Generic;
using System.Reflection;
using LiteNetLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 伤病同步的"取数"和"对齐"两半。传输在 Net\PawnStatePacket.cs（90 号大包，10 Hz，一条全量）。
    ///
    /// 铁律没变：B 是 B 图的唯一计算者。图主这边只**读**原版 HediffSet；观看方拿到的是
    /// 一份**只用于显示**的副本，不回传、不参与任何计算、不改血量/倒地的原版状态机
    /// （那些走 MirrorStream 的 60 Hz 位置+旗标流）。
    ///
    /// ---- 2026-12-07 重写：按全量清单对齐，绝不再重建对象 ------------------------------
    ///
    /// 症状（用户报）：身上的伤口凭空多一条；同一处伤越滚越重；镜像人永远"流血中"。
    /// 根因不在同步频率，在**前提错了**：
    ///   · 进图时整张 Map 走 Scribe_Deep 打包（MapTransfer.cs:485-489），hediff 一起过来，
    ///     镜像人身上本来就已经有一份和图主一样的伤势；
    ///   · 旧实现每轮把镜像人身上"我们挂上去的"全撤掉再全挂一遍（Rebuild），
    ///     那群"转移过来、账本里没记"的伤于是被新造的对象顶上；
    ///   · HediffSet.AddDirect 会先拿新对象去和列表里每一条 TryMergeWith（Verse.HediffSet.cs:325-331）：
    ///       - Hediff_Injury.TryMergeWith：对方或自己 IsTended()/IsPermanent() → return false
    ///         （Verse.Hediff_Injury.cs:214-221）→ 不合并 → 真的多挂一条；
    ///       - 都没治过也没永久 → 走 Hediff.TryMergeWith：Severity += other.Severity
    ///         而且 ageTicks = 0（Verse.Hediff.cs:654-663）→ 每轮翻倍；
    ///   · AddDirect 第一件事就是 `hediff.ageTicks = 0`（Verse.HediffSet.cs:322）。
    ///
    /// 现在改成**清单对齐**（不重建、不收编基线）：
    ///   清单有、身上没有              → 补一条（直接塞进 hediffSet.hediffs，不过 AddDirect，见下）
    ///   身上有、清单没有（且可上线）  → 删那一条
    ///   两边都有（def + 部位 + 同组序号）→ 只改数值：severity / ageTicks / 治疗 / 永久，对象不动
    ///
    /// ---- 两个刻意的"绕过原版"（都写清楚跳过了什么，别当成手滑）------------------------
    ///
    /// 1) 改 severity 不走 `Hediff.Severity` 的 setter，直接写它背后的 `severityInt` 字段。
    ///    setter 在"阶段变了 / 致死阈值 / 受伤值跨过整数"时会 Notify_HediffChanged
    ///    （Verse.Hediff.cs:239-268），而 Notify_HediffChanged 就是
    ///    DirtyCache + CheckForStateChange（Verse.Pawn_HealthTracker.cs:290-294），
    ///    后者里有 `else if (ShouldBeDead()) { ... pawn.Kill(dinfo, hediff); }`
    ///    （Verse.Pawn_HealthTracker.cs:507-515）和 `pawn.jobs.EndCurrentJob(...)`（:505）。
    ///    也就是说：只要镜像人身上的伤势加起来够死，原版会当场把他 kill 掉 —— 屏幕上弹一个
    ///    假死讯，人也不回来。10 Hz 每 100 ms 写一次，这个风险不能赌。
    ///    所以数值照写、状态机不跑：**该不该死由 B 端算，A 端不判**。
    ///    跳过的是：Notify_HediffChanged → DirtyCache + CheckForStateChange（判死/倒地/中断 job）、
    ///    心情 thoughts dirty。显示要用到的量（SummaryHealthPercent、BleedRateTotal、部位效率）
    ///    都是每次现算的，不依赖那份 cache，所以血条/流血不会因此变假。
    ///
    /// 2) 补一条伤不走 `health.AddHediff`，也不走 `hediffSet.AddDirect`，而是
    ///    MakeHediff → 写数值 → 直接 `hediffSet.hediffs.Add` → `hediffSet.DirtyCache()`。
    ///    为什么必须绕开：
    ///      · AddDirect 会先做合并，而合并只看 def + 部位、不看序号（Verse.Hediff.cs:656）。
    ///        "同部位本来有一条、清单说要两条"这种最普通的情况，第二条会被并进第一条，
    ///        severity 当场翻倍 —— 就是上面那个"越滚越重"的症状本身；
    ///      · AddDirect 在部位血量 0 时会 `pawn.health.AddHediff(MissingBodyPart, ...)`
    ///        （Verse.HediffSet.cs:341-362）。health.AddHediff 的实现是
    ///        AddDirect → CheckForStateChange → hediffGiver → infectionVectors
    ///        （Verse.Pawn_HealthTracker.cs:226-266），CheckForStateChange 里就是上面那条判死路径。
    ///        所以"AddDirect 不跑死亡判定"是**错的** —— 这条注释以前写着，2026-12-07 改正。
    ///      · 顺手也不再跑 PostAdd（:569+）：它会按 def.removeWithTags 去删别的 hediff，
    ///        而图主端早就删过了，包里那份清单是删完之后的结果，这里再删一遍就是双重作用。
    ///    仍然照做的：PreRemoved/PostRemoved（删除时）、DirtyCache（清缓存、重画伤口覆盖、刷新头像）。
    ///
    /// 反编译核对（ilspycmd 11.2.0.10050，C:\steam\steamapps\common\RimWorld\Assembly-CSharp.dll，1.7.5028）：
    ///   Verse.Hediff
    ///     public HediffDef def;                                  // 字段
    ///     public int ageTicks;                                   // 字段（:14）
    ///     public Pawn pawn;                                      // 字段（:51）
    ///     protected float severityInt;                           // 字段（:32）← 反射写这个
    ///     public virtual float Severity { get; set; }             // :239-268
    ///     public virtual bool TryMergeWith(Hediff other)          // :654-663
    ///     public virtual void PostAdd(DamageInfo? dinfo)          // :569
    ///   Verse.Hediff_Injury
    ///     public override bool TryMergeWith(Hediff other)         // :214-221
    ///     private bool BleedingStoppedDueToAge => ageTicks >= AgeTicksToStopBleeding;   // :188
    ///     private int AgeTicksToStopBleeding                      // :179-186 —— 90000~180000 tick
    ///     public override float BleedRate                          // :142-177 —— 读 Severity/ageTicks/IsTended/IsPermanent
    ///   Verse.HediffSet
    ///     public List<Hediff> hediffs;                            // 字段（:13）
    ///     public void AddDirect(...)                              // :310-381
    ///     public void DirtyCache()                                // :383
    ///   Verse.Pawn_HealthTracker
    ///     public void AddHediff(Hediff, BodyPartRecord, DamageInfo?, DamageResult)   // :226
    ///     public void RemoveHediff(Hediff)                        // :268-280
    ///     public void Notify_HediffChanged(Hediff)                // :290-294
    ///     public void CheckForStateChange(DamageInfo?, Hediff)    // :485-...
    ///   Verse.HediffComp_TendDuration
    ///     public int tendTicksLeft;                               // 字段，-1 = 从没治过
    ///     public float tendQuality;                               // 字段
    ///     public bool IsTended => Current.ProgramState == Playing && tendTicksLeft > 0;   // :44-54
    ///   Verse.HediffComp_GetsPermanent
    ///     public bool isPermanentInt;                             // 字段
    ///     public bool IsPermanent { get; set; }                   // set 里会随机抽一个疼痛等级
    ///     public void SetPainCategory(PainCategory)               // 公开方法 ← 用它写准，不抽随机
    /// </summary>
    internal static class HealthSync
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>
        /// 100 ms。这是**真实时间**的闸，不是 tick 闸 —— 位置流那条 60 Hz 是实时的，
        /// 而观看端的血条/进度条 Mote 只有 400 ms 保鲜期（MirrorStream.VitalMoteKeepMs /
        /// BarMoteKeepMs）。用 tick 闸的话，图主一暂停游戏 tick 就不再前进，10 Hz 大包停发，
        /// 400 ms 后观看端整屏血条和进度条自己消失 —— 那是旧实现（60 Hz 实时流）没有的回归。
        /// 暂停时照发，内容当然一模一样，多花的是 2~4 KB/s，比"暂停一下血条就没了"划算。
        /// </summary>
        private const long IntervalMs = 100L;

        /// <summary>
        /// 2026-12-08：**这里原来的 MaxHediffsPerPawn = 40 已经删掉**（方案 §1 P5：两处真截断之一）。
        /// 一条伤编码后 18 字节，40 条 = 720 字节，单人记录确实装不进一条 1000 字节的 body ——
        /// 但正确做法是**分片发完**（PawnStatePacket.PackPawn，一人最多 8 片 ≈ 330 条），不是切掉。
        /// 切掉的那部分在镜像端等于"图主没有"，会被清单对齐删掉，这正是"伤凭空消失"的根。
        ///
        /// 线上唯一剩下的硬上限是**组内序号**：同一个 def + 同一个部位的第几条，编码时占 1 字节。
        /// 一个人同一部位同一种伤超过 255 条时序号会撞，线上无法一一对上 —— 那种情况把 truncated 置真
        /// （这一轮只补不删）并打日志点名，绝不静默。
        /// </summary>
        private const int MaxOrdinal = 255;

        private static readonly Dictionary<string, long> LoggedAt = new Dictionary<string, long>(StringComparer.Ordinal);

        private static int _lastTick = -1;
        private static long _lastSendMs;

        /// <summary>tile → (图主原始 thingIDNumber → 我们**补上去**的那几条)。只用来记账和写日志。</summary>
        private static readonly Dictionary<int, Dictionary<int, List<Hediff>>> Book =
            new Dictionary<int, Dictionary<int, List<Hediff>>>();

        private static readonly HashSet<int> FirstApplyByTile = new HashSet<int>();
        private static readonly List<int> StaleTiles = new List<int>();
        private static readonly List<int> StalePawns = new List<int>();
        private static readonly Dictionary<string, int> UsedParts = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> Ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, BodyPartDef> PartDefCache = new Dictionary<string, BodyPartDef>(StringComparer.Ordinal);
        private static readonly Dictionary<DefPair, List<Hediff>> Grouped = new Dictionary<DefPair, List<Hediff>>();
        private static readonly List<DefPair> StaleGroups = new List<DefPair>();

        // ---- 节拍 + 会话结束的清空 -------------------------------------------------------

        /// <summary>
        /// 由图主端每帧调（Bootstrap.Patch_RootPlayUpdate，Bootstrap.cs:258）。自己按 6 tick 节流，
        /// 到点了把整份人物状态交给 PawnStateService 去分包发。
        /// </summary>
        internal static void Tick()
        {
            try
            {
                if (!Session.IsServer && !Session.IsClient)
                {
                    return;
                }
                if (Current.Game == null || Current.Game.Maps == null || Find.TickManager == null)
                {
                    return;
                }
                int now = Find.TickManager.TicksGame;
                if (now < _lastTick)
                {
                    // 读档 / 新局：tick 会归零。这里只用来判"世界重开过一次"，把时间闸一起对齐，
                    // 不然读档后的第一条要等满 100 ms 才发（无所谓，但清零更干净）。
                    _lastTick = now;
                    _lastSendMs = 0L;
                }
                _lastTick = now;
                long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (_lastSendMs != 0L && ms - _lastSendMs < IntervalMs)
                {
                    return;
                }
                _lastSendMs = ms;
                PawnStateService.SendAll();
            }
            catch (Exception e)
            {
                WarnThrottled("tick", Prefix + " health: tick failed: " + e.Message);
            }
        }

        /// <summary>
        /// 会话结束时把账本收干净。由 `MirrorStream.ResetAll` 调（Session.cs 不动）。
        ///
        /// 为什么需要：Book / FirstApplyByTile 都是按 tile 的静态字典，换局或重连之后
        /// 旧记录还在 —— 下一局同一个 tile 上的人会被当成"已经处理过"，
        /// 日志不再说话，而"我们补上去的那几条"会变成谁也认领不了的死引用。
        /// </summary>
        public static void Reset()
        {
            try
            {
                Book.Clear();
                FirstApplyByTile.Clear();
                LoggedAt.Clear();
                UsedParts.Clear();
                Grouped.Clear();
                Ordinals.Clear();
                _lastTick = -1;
                _lastSendMs = 0L;
                _splitPawns = 0;
                _splitFragments = 0;
                RimLog.Message(Prefix + " health: reset (session closed)");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " health: reset failed: " + e);
            }
        }

        // ---- 图主端：把一个人身上的伤取成一份清单 -----------------------------------------

        /// <summary>
        /// 读一个人身上的伤，填进 <paramref name="into"/>（调用方负责每次清空）。
        /// total = 进清单的条数；truncated = 清单**真的不完整**（现在只有一种：同一 def+部位 超过 255 条，
        /// 组内序号是 1 字节装不下）。2026-12-08 起这里**不再按条数截断** —— 装不下的部分由
        /// PawnStatePacket 拆成多片发完。只读原版，不写 pawn 的任何字段。
        /// </summary>
        internal static void Collect(Pawn p, List<HediffRec> into, out int total, out bool truncated)
        {
            total = 0;
            truncated = false;
            if (p == null || p.health == null || p.health.hediffSet == null)
            {
                return;
            }
            List<Hediff> hediffs = p.health.hediffSet.hediffs;
            if (hediffs == null)
            {
                return;
            }
            // 同一 def + 部位 的第几条：原版允许同一个部位叠好几条同类伤，靠这个序号在镜像端一一对上。
            // 这个字典每人清一次（10 Hz 下每秒 400 个字典的分配没必要）。
            Ordinals.Clear();
            bool ordinalOverflow = false;
            for (int i = 0; i < hediffs.Count; i++)
            {
                Hediff h = hediffs[i];
                if (!Wireable(h))
                {
                    continue;
                }
                string partName = h.Part != null && h.Part.def != null ? h.Part.def.defName : "";
                string groupKey = h.def.defName + "|" + partName;
                int ordinal;
                Ordinals.TryGetValue(groupKey, out ordinal);
                Ordinals[groupKey] = ordinal + 1;
                if (ordinal > MaxOrdinal)
                {
                    // 同 def 同部位 255 条以上：序号装不进 1 字节。保留前 255 条并把这一轮标成"不完整"，
                    // 于是镜像端只补不删（删了就是永久缺口）。这种情况会打日志，不是静默。
                    ordinalOverflow = true;
                    continue;
                }

                HediffComp_TendDuration td = h.TryGetComp<HediffComp_TendDuration>();
                HediffComp_GetsPermanent gp = h.TryGetComp<HediffComp_GetsPermanent>();
                HediffRec rec;
                rec.Def = h.def.defName;
                rec.Part = partName;
                rec.Severity = h.Severity;
                rec.AgeTicks = h.ageTicks;
                rec.TendTicksLeft = td != null ? td.tendTicksLeft : -1;
                rec.TendQuality = td != null ? td.tendQuality : 0f;
                rec.Permanent = gp != null && gp.IsPermanent;
                rec.PainCategory = (byte)(gp != null ? (int)gp.PainCategory : 0);
                rec.Ordinal = ordinal;
                into.Add(rec);
            }
            total = into.Count;
            if (ordinalOverflow)
            {
                truncated = true;
                WarnThrottled("ordinal:" + p.thingIDNumber,
                              Prefix + " health: pawn=" + p.thingIDNumber + " has more than " + MaxOrdinal +
                              " hediffs of the same def+part; ordinal field (1 byte) cannot address them, " +
                              "this round will not delete anything (list marked incomplete)");
            }
        }

        /// <summary>
        /// 这条能不能上线。Hediff_MissingPart 不传：缺肢是"部位没了"的记录，
        /// 镜像人身上本来就带着转移过来的那一份，而且它不能当普通 hediff 塞（AddDirect 直接拒绝）。
        /// :288 那个假告警也是这条口径 —— 分母只数真正能发的条目。
        /// </summary>
        private static bool Wireable(Hediff h)
        {
            if (h == null || h.def == null)
            {
                return false;
            }
            return !(h is Hediff_MissingPart);
        }

        // ---- 观看端：按清单对齐 -----------------------------------------------------------

        /// <summary>
        /// 把镜像人身上的伤和清单对齐。三件事：补、删、只改数值。
        /// <paramref name="allowDelete"/> 为 false 时只补和改（图主那边清单被截断时不能删，
        /// 否则会把"没发出来的条目"当成"图主没有"）。
        /// </summary>
        internal static void ApplyAligned(Pawn pawn, int tile, List<HediffRec> wanted, bool allowDelete)
        {
            if (pawn == null || pawn.health == null || pawn.health.hediffSet == null)
            {
                return;
            }
            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            if (hediffs == null)
            {
                return;
            }
            Dictionary<int, List<Hediff>> table = BookOf(tile);
            List<Hediff> ours;
            if (!table.TryGetValue(pawn.thingIDNumber, out ours))
            {
                ours = new List<Hediff>(2);
                table[pawn.thingIDNumber] = ours;
            }
            int wantedCount = wanted != null ? wanted.Count : 0;

            // 1) 把身上现有的、可上线的，按 def + 部位 分组；组内顺序 = hediffs 里的顺序 = 序号。
            //    不可上线的（MissingPart）压根不进来，所以永远不会被删。
            Grouped.Clear();
            for (int i = 0; i < hediffs.Count; i++)
            {
                Hediff h = hediffs[i];
                if (!Wireable(h))
                {
                    continue;
                }
                DefPair key;
                key.Def = h.def;
                key.Part = h.Part != null ? h.Part.def : null;
                List<Hediff> list;
                if (!Grouped.TryGetValue(key, out list))
                {
                    list = new List<Hediff>(2);
                    Grouped[key] = list;
                }
                list.Add(h);
            }

            int added = 0;
            int updated = 0;
            int removed = 0;
            List<BodyPartRecord> parts = null;
            Dictionary<string, List<BodyPartRecord>> partCache = null;
            UsedParts.Clear();
            try
            {
                // 2) 清单在前：有就改数值，没有就补。
                for (int i = 0; i < wantedCount; i++)
                {
                    HediffRec rec = wanted[i];
                    if (string.IsNullOrEmpty(rec.Def))
                    {
                        continue;
                    }
                    HediffDef def = DefDatabase<HediffDef>.GetNamedSilentFail(rec.Def);
                    if (def == null)
                    {
                        WarnThrottled("def:" + rec.Def,
                                      Prefix + " health: unknown hediff def '" + rec.Def + "' (tile=" + tile + ")");
                        continue;
                    }
                    DefPair key;
                    key.Def = def;
                    if (string.IsNullOrEmpty(rec.Part))
                    {
                        key.Part = null;
                    }
                    else
                    {
                        if (parts == null)
                        {
                            parts = new List<BodyPartRecord>(pawn.health.hediffSet.GetNotMissingParts());
                            partCache = new Dictionary<string, List<BodyPartRecord>>(StringComparer.Ordinal);
                        }
                        key.Part = FindPartDef(rec.Part);
                        if (key.Part == null)
                        {
                            WarnThrottled("part:" + pawn.def.defName + ":" + rec.Part,
                                          Prefix + " health: no body part '" + rec.Part + "' on " + pawn.def.defName +
                                          " (tile=" + tile + ")");
                            continue;
                        }
                    }
                    List<Hediff> group;
                    if (Grouped.TryGetValue(key, out group) && rec.Ordinal < group.Count)
                    {
                        Hediff live = group[rec.Ordinal];
                        if (live != null && hediffs.Contains(live))
                        {
                            if (UpdateInPlace(live, rec))
                            {
                                updated++;
                            }
                            continue;
                        }
                    }
                    // 清单有、身上没有 → 补一条。直接进 hediffs，不过 AddDirect（理由见文件头注释 2）。
                    if (AddOne(pawn, def, rec, parts, partCache, tile, ours))
                    {
                        added++;
                    }
                }

                // 3) 身上有、清单没有 → 删。只在 allowDelete 时才做。
                //    注意这里遍历的是 hediffs 的**当前**内容，会把第 2 步补进去的也算上，
                //    所以用 ours 之外的口径：补进去的 rec.Ordinal 一定在清单里，理论上不会被判"多余"；
                //    为了不误删，额外要求"这一条不在 ours 里"或"ours 里但没有对应清单条目"。
                if (allowDelete)
                {
                    StaleGroups.Clear();
                    foreach (KeyValuePair<DefPair, List<Hediff>> pair in Grouped)
                    {
                        List<Hediff> group = pair.Value;
                        int keep = CountWanted(wanted, pair.Key);
                        for (int i = keep; i < group.Count; i++)
                        {
                            Hediff h = group[i];
                            if (h == null || !Wireable(h) || !hediffs.Contains(h))
                            {
                                continue;
                            }
                            RemoveNoStateChange(pawn, h);
                            ours.Remove(h);
                            removed++;
                        }
                        if (keep == 0)
                        {
                            StaleGroups.Add(pair.Key);
                        }
                    }
                    for (int i = 0; i < StaleGroups.Count; i++)
                    {
                        Grouped.Remove(StaleGroups[i]);
                    }
                }
            }
            finally
            {
                Grouped.Clear();
                if (ours.Count == 0)
                {
                    table.Remove(pawn.thingIDNumber);
                }
            }
            if (added + updated + removed > 0)
            {
                LogApplied(tile, pawn.thingIDNumber, added, updated, removed, wantedCount);
            }
        }

        /// <summary>清单里 def+部位 这一组要几条。删除时用来算"第几条往后是多余的"。</summary>
        private static int CountWanted(List<HediffRec> wanted, DefPair key)
        {
            if (wanted == null || wanted.Count == 0)
            {
                return 0;
            }
            int n = 0;
            string partName = key.Part != null ? key.Part.defName : "";
            string defName = key.Def != null ? key.Def.defName : "";
            for (int i = 0; i < wanted.Count; i++)
            {
                HediffRec rec = wanted[i];
                if (string.Equals(rec.Def, defName, StringComparison.Ordinal) &&
                    string.Equals(rec.Part ?? "", partName, StringComparison.Ordinal))
                {
                    n++;
                }
            }
            return n;
        }

        private static BodyPartDef FindPartDef(string partName)
        {
            BodyPartDef cached;
            if (PartDefCache.TryGetValue(partName, out cached))
            {
                return cached;
            }
            BodyPartDef found = null;
            List<BodyPartDef> all = DefDatabase<BodyPartDef>.AllDefsListForReading;
            for (int i = 0; i < all.Count; i++)
            {
                BodyPartDef d = all[i];
                if (d != null && string.Equals(d.defName, partName, StringComparison.Ordinal))
                {
                    found = d;
                    break;
                }
            }
            // 10 Hz × 每人每条伤都要查一次，不缓存就是每秒几万次字符串比较（DefDatabase 里几十个 BodyPartDef）。
            PartDefCache[partName] = found;
            return found;
        }

        /// <summary>
        /// 只改数值，绝不重建对象。返回 true = 真的改出了差别。
        /// severity 走反射写字段（跳过 Notify_HediffChanged → CheckForStateChange → 判死，见文件头）。
        /// </summary>
        private static bool UpdateInPlace(Hediff h, HediffRec rec)
        {
            bool changed = false;
            if (!Mathf.Approximately(h.Severity, rec.Severity))
            {
                WriteSeverity(h, rec.Severity);
                changed = true;
            }
            if (h.ageTicks != rec.AgeTicks)
            {
                // 镜像图不 tick，ageTicks 自己不涨。而 BleedRate 里有一条
                // `BleedingStoppedDueToAge => ageTicks >= AgeTicksToStopBleeding`
                // （Hediff_Injury.cs:188，阈值 90000~180000 tick），
                // 不跟着图主走的话这条伤在镜像上会永远"流血中"。所以 ageTicks 必须传、必须写。
                h.ageTicks = rec.AgeTicks;
                changed = true;
            }
            HediffComp_TendDuration td = h.TryGetComp<HediffComp_TendDuration>();
            if (td != null)
            {
                if (td.tendTicksLeft != rec.TendTicksLeft)
                {
                    td.tendTicksLeft = rec.TendTicksLeft;
                    changed = true;
                }
                if (!Mathf.Approximately(td.tendQuality, rec.TendQuality))
                {
                    td.tendQuality = rec.TendQuality;
                    changed = true;
                }
            }
            HediffComp_GetsPermanent gp = h.TryGetComp<HediffComp_GetsPermanent>();
            if (gp != null)
            {
                if (gp.isPermanentInt != rec.Permanent)
                {
                    // 直接写字段，不用 IsPermanent 的 setter：那个 setter 会随机抽一个疼痛等级
                    // （HediffComp_GetsPermanent.cs 里 IsPermanent set → SetPainCategory(RandomElementByWeight)），
                    // 于是每次同步都换一个疼痛等级，图上的人会莫名其妙地疼/不疼。
                    // 疼痛等级下面单独按图主的值写。
                    gp.isPermanentInt = rec.Permanent;
                    changed = true;
                }
                if (rec.Permanent && (byte)(int)gp.PainCategory != rec.PainCategory)
                {
                    gp.SetPainCategory((PainCategory)rec.PainCategory);
                    changed = true;
                }
            }
            return changed;
        }

        /// <summary>补一条：MakeHediff → 写数值 → 直接进 hediffs → DirtyCache。不跑合并、不跑状态机。</summary>
        private static bool AddOne(Pawn pawn, HediffDef def, HediffRec rec, List<BodyPartRecord> parts,
                                   Dictionary<string, List<BodyPartRecord>> partCache, int tile, List<Hediff> ours)
        {
            BodyPartRecord part = null;
            if (!string.IsNullOrEmpty(rec.Part))
            {
                if (parts == null)
                {
                    return false;
                }
                part = PickPart(parts, partCache, rec.Part);
                if (part == null)
                {
                    WarnThrottled("part:" + pawn.def.defName + ":" + rec.Part,
                                  Prefix + " health: no body part '" + rec.Part + "' on " + pawn.def.defName +
                                  " (tile=" + tile + ")");
                    return false;
                }
            }
            Hediff h = HediffMaker.MakeHediff(def, pawn, part);
            if (h == null)
            {
                return false;
            }
            WriteSeverity(h, rec.Severity);
            h.ageTicks = rec.AgeTicks;
            HediffComp_TendDuration td = h.TryGetComp<HediffComp_TendDuration>();
            if (td != null)
            {
                td.tendTicksLeft = rec.TendTicksLeft;
                td.tendQuality = rec.TendQuality;
            }
            HediffComp_GetsPermanent gp = h.TryGetComp<HediffComp_GetsPermanent>();
            if (gp != null && rec.Permanent)
            {
                gp.isPermanentInt = true;
                gp.SetPainCategory((PainCategory)rec.PainCategory);
            }
            try
            {
                if (Find.TickManager != null)
                {
                    h.tickAdded = Find.TickManager.TicksGame;
                }
            }
            catch
            {
            }
            pawn.health.hediffSet.hediffs.Add(h);
            ours.Add(h);
            pawn.health.hediffSet.DirtyCache();
            return true;
        }

        /// <summary>删一条：走 PreRemoved/Remove/PostRemoved/DirtyCache，但**不跑** CheckForStateChange。</summary>
        private static void RemoveNoStateChange(Pawn pawn, Hediff h)
        {
            try
            {
                h.PreRemoved();
                pawn.health.hediffSet.hediffs.Remove(h);
                pawn.health.hediffSet.DirtyCache();
                h.PostRemoved();
                if (h.def != null && (h.def.HasDefinedGraphicProperties || h.def.forceRenderTreeRecache))
                {
                    pawn.Drawer.renderer.SetAllGraphicsDirty();
                }
            }
            catch (Exception e)
            {
                WarnThrottled("rm:" + pawn.thingIDNumber, Prefix + " health: remove failed: " + e.Message);
            }
        }

        // ---- severityInt：只解析一次，写不进去就大声报 --------------------------------------

        private static FieldInfo _severityField;
        private static bool _severityTried;
        private static bool _severityWarned;

        /// <summary>
        /// 写 severity 但**不触发** Notify_HediffChanged。
        /// `severityInt` 是 protected 字段（Verse.Hediff.cs:32），Harmony 的 FieldRefAccess 对
        /// protected 会拒绝（MapMirror.cs:157-176 踩过同一个坑），所以照那边的做法用普通反射取一次、缓存。
        /// 万一取不到（换版本改了字段名）：退回原版 setter，并把风险写在日志里 ——
        /// 那条 setter 可能会让原版当场判死，这是"宁可有血条也要能跑"的取舍，不是正常路径。
        /// </summary>
        private static void WriteSeverity(Hediff h, float value)
        {
            if (h == null || h.def == null)
            {
                return;
            }
            float clamped = Mathf.Clamp(value, h.def.minSeverity, h.def.maxSeverity);
            if (!_severityTried)
            {
                _severityTried = true;
                for (Type t = typeof(Hediff); t != null && _severityField == null; t = t.BaseType)
                {
                    _severityField = t.GetField("severityInt",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                }
                RimLog.Message(Prefix + " health: Hediff.severityInt field " +
                               (_severityField == null ? "NOT FOUND" : "ok on " + _severityField.DeclaringType.Name));
            }
            if (_severityField != null)
            {
                try
                {
                    _severityField.SetValue(h, clamped);
                    return;
                }
                catch (Exception e)
                {
                    if (!_severityWarned)
                    {
                        _severityWarned = true;
                        RimLog.Error(Prefix + " health: severityInt write failed, falling back to the setter " +
                                     "(that path can run the death check): " + e.Message);
                    }
                }
            }
            else if (!_severityWarned)
            {
                _severityWarned = true;
                RimLog.Error(Prefix + " health: severityInt not found, falling back to the setter " +
                             "(that path can run the death check)");
            }
            h.Severity = clamped;
        }

        // ---- 分片计数（2026-12-08：伤病不再截断，改成跨包分片）------------------------------

        private static int _splitPawns;
        private static int _splitFragments;

        /// <summary>
        /// 分包器每把一个 pawn 拆成多片就喊一次（同一个人 10 秒最多一条，防刷屏）。
        /// 这就是方案 §1 P5 要的 `health split=N`。
        /// </summary>
        internal static void NoteSplit(int tile, int pawnId, int fragments, int hediffs)
        {
            if (fragments <= 1)
            {
                return;
            }
            _splitPawns++;
            _splitFragments += fragments;
            WarnThrottled("split:" + pawnId,
                          Prefix + " health split=" + fragments + " pawn=" + pawnId + " tile=" + tile +
                          " hediffs=" + hediffs + "（超过一包容量，拆成多片发完，不丢）");
        }

        /// <summary>
        /// 10 秒汇总里的那一段：这一段时间里有几个人分了片、一共几片。取完清零。
        /// 和 NoteSplit 的单人日志互补：那条答"谁"，这条答"量"。
        /// </summary>
        internal static string TakeSplitSummary()
        {
            if (_splitPawns == 0)
            {
                return "";
            }
            string text = " split-set=" + _splitPawns + " split-frags=" + _splitFragments;
            _splitPawns = 0;
            _splitFragments = 0;
            return text;
        }

        // ---- 旧的 74 号包 -----------------------------------------------------------------

        /// <summary>
        /// **DEPRECATED（2026-12-08 复核确认：74 是死号）**：全库没有任何地方发 74 ——
        /// `NetCodec.IdPawnHealth` 只在 Session.cs:1446 的接收分支里出现过，发送点为零。
        /// 内容早已并进 90 号大包（PawnStatePacket.cs，10 Hz 全量，带 ageTicks/永久/疼痛等级/序号）。
        ///
        /// 这条 Handle 还留着，只因为 Session.cs 的 if/else 链里还挂着一个 74 分支调它
        /// （Session.cs:1446-1458），而本次改动不许碰 Session.cs。行为：**只记一次日志，什么都不写**。
        /// 谁以后去删 Session.cs 那一分支，可以连这个方法一起删。
        ///
        /// 为什么不做成"兼容旧包"：PawnHealthSync/HediffWire（Messages.cs）里**没有 ageTicks**。
        /// 拿它去对齐，写进镜像的就是 ageTicks = 0，而 BleedRate 的
        /// `BleedingStoppedDueToAge` 判据永远不成立 —— 那正是"永远流血中"这个 bug。
        /// 与其静悄悄写一份错数据，不如什么都不写并说清楚。
        ///
        /// 唯一写入方（见 PawnStatePacket 文件头的表）：伤病、需求、体征三条只归 90 号。
        /// </summary>
        internal static void Handle(NetPeer peer, PawnHealthSync msg)
        {
            if (msg == null)
            {
                return;
            }
            // 唯一写入方闸的一个**真实调用点**（74 在白名单内，所以这里就能接上）：
            // 90 号写过这块地之后，老通道一律不许再写。这条分支本来什么都不写，接上闸只是为了
            // 把"跨通道新覆盖旧"的接线方式在代码里留一个可照抄的样板（75/76/77 的接法完全一样，
            // 见 PawnStatePacket 文件头的表和那三行）。
            if (!PawnStateService.LegacyMayWrite(msg.TileId, 0, 74))
            {
                return;
            }
            WarnThrottled("legacy74", Prefix + " health: DEPRECATED 74 号旧包被忽略（tile=" + msg.TileId +
                                        "）：伤病/需求/体征只由 90 号全量大包写，这条通道没有发送点");
        }

        // ---- 部位挑选 + 账本 ---------------------------------------------------------------

        /// <summary>
        /// 按 defName 找部位记录。同一个 def 可能对应多条记录（左耳/右耳这类 mod 常见），
        /// 用"第几次用到这个名字"轮流分配，保证同一份包每次落到同一个部位上。
        /// </summary>
        private static BodyPartRecord PickPart(List<BodyPartRecord> parts,
                                              Dictionary<string, List<BodyPartRecord>> cache,
                                              string partName)
        {
            List<BodyPartRecord> list;
            if (!cache.TryGetValue(partName, out list))
            {
                list = new List<BodyPartRecord>();
                for (int i = 0; i < parts.Count; i++)
                {
                    BodyPartRecord bp = parts[i];
                    if (bp != null && bp.def != null && string.Equals(bp.def.defName, partName, StringComparison.Ordinal))
                    {
                        list.Add(bp);
                    }
                }
                cache[partName] = list;
            }
            if (list.Count == 0)
            {
                return null;
            }
            int n;
            UsedParts.TryGetValue(partName, out n);
            UsedParts[partName] = n + 1;
            return list[n % list.Count];
        }

        private static Dictionary<int, List<Hediff>> BookOf(int tile)
        {
            Dictionary<int, List<Hediff>> table;
            if (!Book.TryGetValue(tile, out table))
            {
                table = new Dictionary<int, List<Hediff>>();
                Book[tile] = table;
            }
            return table;
        }

        /// <summary>这块地的镜像图没了 / 人被销毁了：把账本收干净，别攒着死引用。</summary>
        internal static void PruneBook(int tile)
        {
            if (Book.Count == 0)
            {
                return;
            }
            StaleTiles.Clear();
            foreach (KeyValuePair<int, Dictionary<int, List<Hediff>>> kv in Book)
            {
                int key = kv.Key;
                if (key == tile)
                {
                    continue;
                }
                if (MirrorStream.MirrorMapOf(key) == null)
                {
                    StaleTiles.Add(key);
                }
            }
            for (int i = 0; i < StaleTiles.Count; i++)
            {
                Book.Remove(StaleTiles[i]);
            }
            Dictionary<int, List<Hediff>> table;
            if (!Book.TryGetValue(tile, out table) || table.Count == 0)
            {
                return;
            }
            StalePawns.Clear();
            foreach (KeyValuePair<int, List<Hediff>> kv in table)
            {
                if (MirrorStream.PawnOfOriginalId(tile, kv.Key) == null)
                {
                    StalePawns.Add(kv.Key);
                }
            }
            for (int i = 0; i < StalePawns.Count; i++)
            {
                table.Remove(StalePawns[i]);
            }
        }

        /// <summary>def + 部位 的一对键。用在"同一个 def+部位 的第几条"分组上。</summary>
        private struct DefPair : IEquatable<DefPair>
        {
            public HediffDef Def;
            public BodyPartDef Part;

            public bool Equals(DefPair other)
            {
                return ReferenceEquals(Def, other.Def) && ReferenceEquals(Part, other.Part);
            }

            public override bool Equals(object obj)
            {
                return obj is DefPair && Equals((DefPair)obj);
            }

            public override int GetHashCode()
            {
                int a = Def != null ? Def.shortHash : 0;
                int b = Part != null ? Part.shortHash : 0;
                return (a * 397) ^ b;
            }
        }

        // ---- 日志 ----------------------------------------------------------------------

        private static void LogApplied(int tile, int pawnId, int added, int updated, int removed, int wanted)
        {
            bool first = FirstApplyByTile.Add(tile);
            if (!first && !RimLog.DiagOn)
            {
                return;
            }
            RimLog.Message(Prefix + " health: pawn=" + pawnId + " tile=" + tile + " wanted=" + wanted +
                           " added=" + added + " updated=" + updated + " removed=" + removed);
        }

        /// <summary>同一个 key 最多每 10 秒一条。key 用短字符串（tile / defName 这种），不会长成漏。</summary>
        internal static void WarnThrottled(string key, string text)
        {
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long last;
                if (LoggedAt.TryGetValue(key, out last) && now - last < 10000L)
                {
                    return;
                }
                if (LoggedAt.Count > 400)
                {
                    LoggedAt.Clear();
                }
                LoggedAt[key] = now;
                RimLog.Warning(text);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 一条伤势的逻辑副本（还没编码）。和 Messages.cs 里的 HediffWire 不同：这里带着
    /// ageTicks / 是否永久 / 疼痛等级 —— 少了 ageTicks，镜像上的伤会永远"流血中"（见 HealthSync 文件头）。
    /// </summary>
    internal struct HediffRec
    {
        public string Def;
        public string Part;
        public float Severity;
        public int AgeTicks;
        public int TendTicksLeft;
        public float TendQuality;
        public bool Permanent;
        public byte PainCategory;
        public int Ordinal;
    }
}
