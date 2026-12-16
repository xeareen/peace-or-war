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
        // ================================================================================================
        // 生命体征同步（2026-12-05）
        //
        // 症状（用户报）：图主那边的人在挨打、倒地、流血，观看端的镜像一点都看不出来。
        // 原因：状态流里只有位置/姿态/征召/被抱这些，血量/伤势/流血从来没有持续同步过 ——
        // 唯一一次问到是 PawnDetailService，而且在"玩家点选某个人"那一刻才发一次请求。
        // 于是镜像图上的人是一张永远健康的照片：被打成筛子也站着，倒在地上只是躺姿，
        // 血条更是从来没有。
        //
        // 分工（铁律：谁的地图谁计算）：
        //   · 图主端只**读**原版：SummaryHealthPercent + 三个布尔（倒地/流血/麻醉）压成每人 6 字节。
        //   · 观看端只**显示**：血量绝不写回 HediffSet（伪造伤势会让血条和真实伤势对不上，
        //     而且一存档就把假数据带进存档）；倒地只写原版那个闩 health.forceDowned；
        //     死亡照旧走 ApplyDeaths，不另开一条路。
        //   · 逐条伤势不传（太贵）。只在倒地/流血/麻醉这类**能改变画面**的状态翻转时，
        //     附一句 ≤40 字的摘要，同一个人同一句只发一次（VitalNoteLastSent 去重）。
        //
        // 反编译确认过的签名（ilspycmd 11.2，1.7.5028 Assembly-CSharp.dll）：
        //   Verse.Pawn_HealthTracker
        //     public HediffSet hediffSet;                            // 字段
        //     public SummaryHealthHandler summaryHealth;             // 字段
        //     [LoadAlias("forceIncap")] public bool forceDowned;     // 字段（advice 里说的 ForceIncap 就是它的旧名）
        //     public bool Downed => healthState == PawnHealthState.Down;
        //       —— 注意：healthState 是 **private** 字段（`private PawnHealthState healthState = Mobile`），
        //          只有 MakeDowned/MakeUndowned/SetDead 会改它，所以写 forceDowned **不会**让
        //          Pawn.Downed 变 true。镜像端画"躺着"靠的是姿态那一份流（owner 端
        //          RimWorld.PawnUtility.GetPosture 对倒地的人本来就返回 LayingOnGround*），
        //          我们不去改 healthState —— 改它等于伪造原版状态机。
        //   Verse.PawnHealthState : byte { Dead, Down, Mobile }
        //   RimWorld.PawnUtility.GetPosture(this Pawn) : PawnPosture   // 扩展方法，读 p.Downed + p.jobs.posture
        //   Verse.SummaryHealthHandler.SummaryHealthPercent : float   // 0.05..1 clamp，死了返回 0
        //   Verse.HediffSet.BleedRateTotal : float                    // public float；原版掉血滴用 >= 0.1
        //   Verse.HediffSet.HasHediff(HediffDef, bool mustBeVisible = false) : bool
        //   RimWorld.HediffDefOf.Anesthetic（Data\Core\Defs\HediffDefs\Hediffs_Global_Misc.xml:79）
        //   Verse.Hediff { public HediffDef def; public virtual float Severity; public BodyPartRecord Part; }
        //   Verse.BodyPartRecord.Label : string（读不到自定义标签时退回 def.label）
        //   Verse.Hediff.LabelBaseCap : string
        //   Verse.Hediff_Injury / Verse.Hediff_MissingPart（后者不是前者子类，两个都要认）
        //   RimWorld.MoteProgressBar.DrawAt 是 protected override → 可以继承换颜色（见 MoteHealthBar）
        // ================================================================================================

        /// <summary>原版自己的"这人真的在流血"阈值：Pawn_HealthTracker.HealthTick 里 BleedRateTotal &gt;= 0.1 才掉血。</summary>
        private const float VitalBleedThreshold = 0.1f;

        /// <summary>0..255 里到这儿（≈98%）就算"完好"：完好的人不进包，一张图 40 个健康人白占 240 字节。</summary>
        private const int VitalFullPct = 250;

        /// <summary>一包最多带几条体征。6 字节一条；40 条 = 240 字节。</summary>
        private const int MaxVitalsPerPacket = 40;

        /// <summary>一包最多带几句摘要。一句最多 40 字（中文 3 字节/字）。</summary>
        private const int MaxNotesPerPacket = 3;

        private const int MaxNoteChars = 40;

        /// <summary>整包 body 的软上限。LiteNetLib 不可靠包硬上限 1023 字节（见 MaxPawnsPerPacket）。</summary>
        private const int StateBodyBudget = 1000;

        /// <summary>写体征时先给后面的摘要留出来的字节：宁可少两根血条，也不能让整包超限。</summary>
        private const int NoteBudgetReserve = 240;

        /// <summary>同一个人两条摘要的最小间隔（真实时间）。脏字/反复倒地不会刷屏。</summary>
        private const long NoteMinIntervalMs = 1500L;

        /// <summary>观看端：超过这么久没收到更新就收掉血条（≈连续丢 24 包，跟进度条一个口径）。</summary>
        private const long VitalMoteKeepMs = 400L;

        /// <summary>摘要那句话在屏幕上留多久（真实时间；镜像图不 tick，不能指望 Mote 自己过期）。</summary>
        private const long NoteLifeMs = 4500L;

        /// <summary>同时最多几句话：一场混战里一屏幕字比没有字更难看。</summary>
        private const int MaxNoteOverlays = 8;

        /// <summary>一条生命体征（4+1+1 = 6 字节）。90 号大包把它塞进这个人的记录里。</summary>
        internal struct VitalWire
        {
            public int PawnId;
            public byte Pct;
            public byte Flags;
        }

        internal struct VitalNoteWire
        {
            public int PawnId;
            public string Note;
            /// <summary>写出去那一刻这个人的 flags，用来记账（只在本端用，不上线）。</summary>
            public byte Flags;
        }

        // ---- 图主端（只读原版，什么都不写）-----------------------------------------------------------
        private static readonly Dictionary<int, string> VitalNoteLastSent = new Dictionary<int, string>();
        private static readonly Dictionary<int, byte> VitalFlagsLast = new Dictionary<int, byte>();
        private static readonly Dictionary<int, long> VitalNoteLastMs = new Dictionary<int, long>();
        private static int _vitalSent;
        private static int _noteSent;
        private static int _vitalSkipped;
        private static int _vitalReadErrors;

        // ---- 观看端（只显示）-----------------------------------------------------------------------
        private static readonly Dictionary<int, VitalMoteState> VitalMotes = new Dictionary<int, VitalMoteState>();
        private static readonly Dictionary<int, VitalNoteOverlay> VitalNoteOverlays = new Dictionary<int, VitalNoteOverlay>();
        private static long _vitalSweepMs = -99999L;
        private static int _vitalMotesSpawned;
        private static int _vitalApplyErrors;
        private static int _vitalSpawnErrors;
        private static int _vitalApplied;
        private static bool _vitalDefMissingLogged;

        /// <summary>观看端：某个人头上那根血条的记账（key = 镜像图上那个 pawn 的本地编号）。</summary>
        private sealed class VitalMoteState
        {
            public MoteHealthBar Mote;
            public long LastMs;
            public int Tile;
        }

        /// <summary>观看端：某个人头上那句摘要的记账（纯数据，画在 UIRootOnGUI 里）。</summary>
        private sealed class VitalNoteOverlay
        {
            public Pawn Pawn;
            public string Text;
            public Color Color;
            public long SpawnMs;
            public int Tile;
        }

        /// <summary>
        /// 图主端：读一个人的生命体征。**纯读**，原版那几个字段一个都不写。
        /// 返回 false = 这个人这一包没什么好说的（或者根本没有健康系统）。
        /// </summary>
        internal static bool TryReadVitals(Pawn p, out int pct, out byte flags)
        {
            pct = 255;
            flags = 0;
            try
            {
                // 死人不在这里发：死亡有自己的通道（BuildDeathAndVision → ApplyDeaths），
                // 观看端要按原版流程变成尸体，不是"血条归零"。
                if (p == null || p.Destroyed || p.Dead)
                {
                    return false;
                }
                Pawn_HealthTracker h = p.health;
                if (h == null || h.hediffSet == null || h.summaryHealth == null)
                {
                    return false;
                }
                if (h.Downed)
                {
                    flags |= VitalDowned;
                }
                if (h.hediffSet.BleedRateTotal >= VitalBleedThreshold)
                {
                    flags |= VitalBleeding;
                }
                if (h.hediffSet.HasHediff(HediffDefOf.Anesthetic))
                {
                    flags |= VitalAnesthetized;
                }
                int v = Mathf.RoundToInt(h.summaryHealth.SummaryHealthPercent * 255f);
                if (v < 0)
                {
                    v = 0;
                }
                if (v > 255)
                {
                    v = 255;
                }
                pct = v;
                return true;
            }
            catch (Exception e)
            {
                _vitalReadErrors++;
                if (_vitalReadErrors == 1 || _vitalReadErrors % 500 == 0)
                {
                    RimLog.Warning(Prefix + " 读生命体征失败（累计 " + _vitalReadErrors + " 次）：" + e.Message);
                }
                return false;
            }
        }

        /// <summary>
        /// 图主端：这个人这一刻的血量百分比 + 三个状态位。
        ///
        /// 2026-12-07：原先这里是 WriteVitalList（写 60 Hz 包尾）。体征搬去 90 号大包之后
        /// 改成"按人取一条"，由 PawnStatePacket 塞进这个人的记录里 —— 这样一包能带几个人
        /// 完全由 90 号的 1023 预算决定，不再需要 MaxVitalsPerPacket 这种自己数人头的上限。
        /// 完好无损（pct 满且三个位全 0）返回 false：调用方据此省掉 2 个字节。
        /// </summary>
        internal static bool CollectVital(Pawn p, out VitalWire wire)
        {
            wire = default;
            int pct;
            byte flags;
            if (!TryReadVitals(p, out pct, out flags))
            {
                return false;
            }
            if (pct >= VitalFullPct && flags == 0)
            {
                // 完好：不发。观看端那根条 400 ms 内自己收掉 —— 不需要额外的"结束"消息。
                return false;
            }
            wire.PawnId = p.thingIDNumber;
            wire.Pct = (byte)pct;
            wire.Flags = flags;
            _vitalSent++;
            return true;
        }

        /// <summary>
        /// 一个人最多带几条需求（u8 计数，且一条 2 字节，必须有个上限免得一个人的需求
        /// 把 1000 字节的包吃光）。64 条 × 2 字节 = 128 字节，是原版 7~13 条的 5 倍余量；
        /// 真撞到这个数就不是"漏了一条"，而是那个人身上挂了上百个 mod 需求，值得报一句。
        /// </summary>
        internal const int MaxNeedsPerPawn = 64;

        private static int _needCapWarned;

        /// <summary>
        /// 图主端：这个人这一刻**全部**需求，每条带 defName（不是 DefDatabase 索引 —— 两端的
        /// def 加载顺序不同，索引跨端毫无意义）。
        ///
        /// 2026-12-08：以前这里是 7 个定死的字段（food/rest/mood/joy/beauty/comfort/outdoors）。
        /// 定死清单的问题是**沉默**：哪条没进来，接收端只会看到"少了"，看不出"漏了"。
        /// 现在按 pawn.needs.AllNeeds 全量走 —— 任何 mod（包括以后装的）新增一条需求，
        /// 自动就在传输范围内，代码不用再动。
        /// </summary>
        internal static void CollectNeed(Pawn p, List<NeedWire> into)
        {
            if (into == null)
            {
                return;
            }
            into.Clear();
            if (p == null || p.needs == null)
            {
                // 没有 needs 的人（尸体/机械体之类）：一条不发。接收端收到 0 条就什么都不写，
                // 不会像老协议那样把 7 个 0 当成"全空"写进去。
                return;
            }
            List<Need> all = p.needs.AllNeeds;
            if (all == null || all.Count == 0)
            {
                return;
            }
            for (int i = 0; i < all.Count; i++)
            {
                Need n = all[i];
                if (n == null || n.def == null || string.IsNullOrEmpty(n.def.defName))
                {
                    continue;
                }
                if (into.Count >= MaxNeedsPerPawn)
                {
                    _needCapWarned++;
                    PawnStateService.WarnThrottled("needcap:" + p.thingIDNumber,
                                                   Prefix + " 需求：id=" + p.thingIDNumber + " 有 " + all.Count +
                                                   " 条需求，超过上限 " + MaxNeedsPerPawn + " 条，多出来的这一轮不发" +
                                                   "（累计 " + _needCapWarned + " 次）");
                    break;
                }
                NeedWire nw;
                nw.Def = n.def.defName;
                nw.Pct = PctByte(n);
                into.Add(nw);
            }
        }

        /// <summary>
        /// 图主端：收集"这一轮该说一句摘要"的那些人（2026-12-07 从 WriteNoteList 改出来）。
        /// 只在"倒地/流血/麻醉"这几个标志**翻转**时说话；同一句不重复（VitalNoteLastSent 去重）。
        /// 装不下（byteBudget 不够）的那几句**不记账**，下一轮重试 —— 否则那次翻转就永远丢了。
        /// 记账只在真正装进返回列表时提交，所以调用方必须把整个列表都发出去。
        /// </summary>
        internal static List<VitalNoteWire> CollectNotes(List<Pawn> live, long nowMs, int byteBudget)
        {
            List<VitalNoteWire> pending = null;
            try
            {
                int used = 0;
                for (int i = 0; i < live.Count; i++)
                {
                    Pawn p = live[i];
                    int pct;
                    byte flags;
                    if (!TryReadVitals(p, out pct, out flags))
                    {
                        continue;
                    }
                    int id = p.thingIDNumber;
                    byte lastFlags;
                    bool known = VitalFlagsLast.TryGetValue(id, out lastFlags);
                    if (known && lastFlags == flags)
                    {
                        continue;   // 状态没变：一个字都不发（这就是"每帧每人都带 ≠ 可以乱带"那条）。
                    }
                    if (flags == 0)
                    {
                        // 回到"没事"了：血条自己会消失，不用说话。
                        VitalFlagsLast[id] = flags;
                        continue;
                    }
                    long lastMs;
                    if (VitalNoteLastMs.TryGetValue(id, out lastMs) && nowMs - lastMs < NoteMinIntervalMs)
                    {
                        continue;   // 节流：脏字/反复倒地不至于刷屏。
                    }
                    string note = ComposeVitalNote(p, flags, pct);
                    if (string.IsNullOrEmpty(note))
                    {
                        continue;
                    }
                    string prev;
                    if (VitalNoteLastSent.TryGetValue(id, out prev) && prev == note)
                    {
                        // 同一句：不发。但状态确实变过，记账要跟上，不然下包又判成"变了"。
                        VitalFlagsLast[id] = flags;
                        continue;
                    }
                    if (pending != null && pending.Count >= MaxNotesPerPacket)
                    {
                        break;
                    }
                    // Write(string) 是 7-bit 长度前缀 + UTF8 字节；按 4 字节/字符估上界
                    // （中文 3 字节，生僻字 4 字节）——估大不估小：估小了会真的写超 1023。
                    int size = 8 + note.Length * 4;
                    if (used + size > byteBudget)
                    {
                        break;  // 预算不够：这句不记账，下一轮再来（上面所有 continue 分支都已记账）。
                    }
                    used += size;
                    if (pending == null)
                    {
                        pending = new List<VitalNoteWire>(2);
                    }
                    VitalNoteWire nw;
                    nw.PawnId = id;
                    nw.Note = note;
                    nw.Flags = flags;
                    pending.Add(nw);
                    // 真的装进去了才记账 —— 和上面"装不下不记账"是对偶的。
                    VitalNoteLastSent[id] = note;
                    VitalNoteLastMs[id] = nowMs;
                    VitalFlagsLast[id] = flags;
                    _noteSent++;
                }
                // 记账别无限长：几年下来见过的人都会留在这两张表里。
                if (VitalFlagsLast.Count > 4096)
                {
                    VitalFlagsLast.Clear();
                    VitalNoteLastSent.Clear();
                    VitalNoteLastMs.Clear();
                    RimLog.Message(Prefix + " 生命体征记账超过 4096 人，清空重来（不会影响画面，只是下一次变化会重新说一遍）。");
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " 采集摘要失败（这一轮不带摘要）：" + e.Message);
                return null;
            }
            return pending;
        }

        /// <summary>
        /// 那一句摘要长什么样：先写状态，再写血，最后写最重的两处伤。
        /// 只写看得懂的短句，控制在 MaxNoteChars 以内（屏幕上一行放不下第二行）。
        /// </summary>
        private static string ComposeVitalNote(Pawn p, byte flags, int pct)
        {
            try
            {
                string s = "";
                if ((flags & VitalDowned) != 0)
                {
                    s = "倒地";
                }
                if ((flags & VitalAnesthetized) != 0)
                {
                    s = VitalJoin(s, "麻醉");
                }
                Pawn_HealthTracker h = p.health;
                if ((flags & VitalBleeding) != 0 && h != null && h.hediffSet != null)
                {
                    s = VitalJoin(s, "流血" + h.hediffSet.BleedRateTotal.ToString("F1") + "/s");
                }
                s = VitalJoin(s, "血" + Mathf.RoundToInt(pct * 100f / 255f) + "%");
                if (h != null && h.hediffSet != null && h.hediffSet.hediffs != null)
                {
                    // 最重的两处伤：只报部位 + 名称 + 严重度。
                    // 逐条传一个人被砍成什么样太贵了，一句摘要装不下，也不该每帧发。
                    Hediff worst = null;
                    Hediff second = null;
                    List<Hediff> hs = h.hediffSet.hediffs;
                    for (int i = 0; i < hs.Count; i++)
                    {
                        Hediff hd = hs[i];
                        if (hd == null)
                        {
                            continue;
                        }
                        if (!(hd is Hediff_Injury) && !(hd is Hediff_MissingPart))
                        {
                            continue;
                        }
                        if (worst == null || hd.Severity > worst.Severity)
                        {
                            second = worst;
                            worst = hd;
                        }
                        else if (second == null || hd.Severity > second.Severity)
                        {
                            second = hd;
                        }
                    }
                    s = VitalJoin(s, InjuryText(worst));
                    s = VitalJoin(s, InjuryText(second));
                }
                if (s.Length > MaxNoteChars)
                {
                    s = s.Substring(0, MaxNoteChars);
                }
                return s;
            }
            catch
            {
                return null;
            }
        }

        private static string VitalJoin(string s, string part)
        {
            if (string.IsNullOrEmpty(part))
            {
                return s;
            }
            if (string.IsNullOrEmpty(s))
            {
                return part;
            }
            return s + " · " + part;
        }

        /// <summary>一处伤怎么念："左腿割伤12" / "左眼缺失"。</summary>
        private static string InjuryText(Hediff h)
        {
            try
            {
                if (h == null)
                {
                    return null;
                }
                string part = h.Part != null ? h.Part.Label : null;
                if (h is Hediff_MissingPart)
                {
                    return (part ?? "?") + "缺失";
                }
                string name = h.LabelBaseCap;
                int sev = Mathf.RoundToInt(h.Severity);
                string text = string.IsNullOrEmpty(part) ? name : part + name;
                if (string.IsNullOrEmpty(text))
                {
                    return null;
                }
                return sev >= 1 ? text + sev.ToString() : text;
            }
            catch
            {
                return null;
            }
        }

        // ---- 观看端 -----------------------------------------------------------------------------

        /// <summary>
        /// 一条需求的值：defName + 0..255。
        /// 为什么是 defName 而不是 def 索引：DefDatabase 的顺序由 mod 加载顺序决定，
        /// 两台机器上"第 3 条 NeedDef"根本不是同一条需求；defName 是唯一的跨端键。
        /// </summary>
        internal struct NeedWire
        {
            public string Def;
            public byte Pct;
        }

        /// <summary>接收端：defName → NeedDef 缓存（null 也缓存，免得每 100 ms 对同一个未知名字查一遍）。</summary>
        private static readonly Dictionary<string, NeedDef> NeedDefByName =
            new Dictionary<string, NeedDef>(StringComparer.Ordinal);

        /// <summary>缺对象时补建用的原版入口：Pawn_NeedsTracker.AddNeed(NeedDef)（private）。</summary>
        private static MethodInfo _addNeedMethod;
        private static bool _addNeedLookedUp;

        private static int _needsCreated;
        private static int _needsCreateFailed;
        private static int _needsUnknownDefs;
        private static int _needsApplied;

        private static void ResetNeedState()
        {
            NeedDefByName.Clear();
            _needsCreated = 0;
            _needsCreateFailed = 0;
            _needsUnknownDefs = 0;
            _needsApplied = 0;
        }

        /// <summary>0..1 的 CurLevel 压成一个字节。满了就是 255，不区分"略满"。</summary>
        private static byte PctByte(Need n)
        {
            if (n == null)
            {
                return 0;
            }
            float v = n.CurLevel;
            if (v <= 0f)
            {
                return 0;
            }
            if (v >= 1f)
            {
                return 255;
            }
            return (byte)(v * 255f);
        }

        /// <summary>
        /// 观众端：把需求数值写到镜像人身上，纯粹为了显示（进食条、睡眠条、娱乐条、心情条）。
        /// 不触发任何 job、不推进 tick。
        ///
        /// 三条处理规则（2026-12-08 改成 defName 全量之后）：
        ///   1. 本端有这条 NeedDef、镜像人身上也有 Need 对象 → 直接写 CurLevel；
        ///   2. 本端有这条 NeedDef、镜像人身上**没有** Need 对象 → 补建（见 EnsureNeed）。
        ///      这是娱乐条单独不生效的根：原版 ShouldHaveNeed 里 Joy 是 colonistsOnly，
        ///      而镜像人是"别人的殖民者 / 本地派系的客人"，Faction.IsPlayer 永远为 false，
        ///      原版从来没给镜像人建过 Need_Joy 对象 —— 光传值的话 TryGetNeed 返回 null，
        ///      以前的 SetNeed 就静默 return 了，一个字节都写不进去；
        ///   3. 本端没有这条 NeedDef（对方装了、我没装）→ 跳过并计数。因为每条自带 defName，
        ///      跳过一条不会影响别的条目，也不会把值写到错误的需求上。
        /// </summary>
        internal static void ApplyNeeds(Pawn p, List<NeedWire> needs)
        {
            if (needs == null || needs.Count == 0)
            {
                return;
            }
            if (p == null || p.Destroyed || p.Dead || p.needs == null)
            {
                return;
            }
            try
            {
                for (int i = 0; i < needs.Count; i++)
                {
                    NeedDef def = ResolveNeedDef(needs[i].Def);
                    if (def == null)
                    {
                        continue;   // 规则 3：本端没这个 def，跳过（计数在 ResolveNeedDef 里）
                    }
                    Need n = p.needs.TryGetNeed(def);
                    if (n == null)
                    {
                        n = EnsureNeed(p, def);
                        if (n == null)
                        {
                            continue;
                        }
                    }
                    n.CurLevel = needs[i].Pct / 255f;
                    _needsApplied++;
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " 应用需求条失败 id=" + p.thingIDNumber + "：" + e.Message);
            }
        }

        private static NeedDef ResolveNeedDef(string defName)
        {
            if (string.IsNullOrEmpty(defName))
            {
                return null;
            }
            NeedDef def;
            if (NeedDefByName.TryGetValue(defName, out def))
            {
                return def;   // 命中的可能是 null，语义是"确认过本端没有这条"
            }
            def = DefDatabase<NeedDef>.GetNamedSilentFail(defName);
            NeedDefByName[defName] = def;
            if (def == null)
            {
                _needsUnknownDefs++;
                if (_needsUnknownDefs <= 16 || _needsUnknownDefs % 200 == 0)
                {
                    RimLog.Warning(Prefix + " 需求：本端没有 NeedDef「" + defName + "」（对方装了、我没装），" +
                                   "这条跳过；其它需求不受影响（每条自带 defName）。累计 " + _needsUnknownDefs);
                }
            }
            return def;
        }

        /// <summary>
        /// 需求对象不存在时补建一个。用的是原版自己的 private Pawn_NeedsTracker.AddNeed(NeedDef)
        /// —— 它做的是 Activator.CreateInstance(needClass, pawn) + needs.Add + SetInitialLevel +
        /// BindDirectNeedFields()，比我们自己 new 一个再往私有 list 里塞可靠（UI 读的是
        /// pawn.needs.joy 这种直连字段，不 Bind 就是 null）。
        ///
        /// 为什么补建是安全的：镜像图不 tick —— 这些 pawn 不在 TickList 里，
        /// Pawn_NeedsTracker.NeedsTrackerTickInterval（唯一调用 Need.NeedInterval() 的地方）
        /// 不会被跑到，所以补出来的需求不会自己涨落、不会触发精神崩溃、也不会开 job。
        /// 它只是一根给人看的条。
        /// </summary>
        private static Need EnsureNeed(Pawn p, NeedDef def)
        {
            if (!_addNeedLookedUp)
            {
                _addNeedLookedUp = true;
                try
                {
                    _addNeedMethod = AccessTools.Method(typeof(Pawn_NeedsTracker), "AddNeed", new[] { typeof(NeedDef) });
                    if (_addNeedMethod == null)
                    {
                        RimLog.Error(Prefix + " 需求：找不到 Pawn_NeedsTracker.AddNeed(NeedDef)，" +
                                             "缺对象的需求条（娱乐条等）只能跳过");
                    }
                    else
                    {
                        RimLog.Message(Prefix + " 需求：已接上 Pawn_NeedsTracker.AddNeed(NeedDef)（缺对象时补建，纯显示用）");
                    }
                }
                catch (Exception e)
                {
                    RimLog.Error(Prefix + " 需求：查 AddNeed 失败：" + e.Message);
                }
            }
            if (_addNeedMethod == null)
            {
                return null;
            }
            try
            {
                _addNeedMethod.Invoke(p.needs, new object[] { def });
                _needsCreated++;
                if (_needsCreated <= 32 || _needsCreated % 200 == 0)
                {
                    RimLog.Message(Prefix + " 需求：镜像人 id=" + p.thingIDNumber + " 没有「" + def.defName +
                                   "」的 Need 对象（原版 ShouldHaveNeed 挡掉了），已补建；累计补建 " + _needsCreated);
                }
                return p.needs.TryGetNeed(def);
            }
            catch (Exception e)
            {
                _needsCreateFailed++;
                if (_needsCreateFailed <= 16 || _needsCreateFailed % 200 == 0)
                {
                    RimLog.Warning(Prefix + " 需求：补建「" + def.defName + "」失败 id=" + p.thingIDNumber +
                                   "：" + e.Message + "（累计 " + _needsCreateFailed + "）");
                }
                return null;
            }
        }

        internal static void ApplyVitals(int tile, List<VitalWire> vitals)
        {
            try
            {
                if (vitals == null || vitals.Count == 0)
                {
                    // 这一包没有体征（可能对面是旧版，也可能所有人都好好的）。
                    // 已经画着的条由 TickVitalMotes 按 400 ms 超时收掉。
                    return;
                }
                Dictionary<int, Pawn> table = PawnsOf(tile);
                if (table == null || table.Count == 0)
                {
                    return;
                }
                Map map = MirrorAt(tile);
                if (map == null)
                {
                    return;
                }
                long now = NowMs();
                for (int i = 0; i < vitals.Count; i++)
                {
                    VitalWire vw = vitals[i];
                    Pawn p;
                    if (!table.TryGetValue(vw.PawnId, out p) || p == null || p.Destroyed || p.Dead)
                    {
                        // 死了/还没摆上：这张表里没有这个人，跳过（死亡走 ApplyDeaths）。
                        continue;
                    }
                    _vitalApplied++;
                    // 倒地那个闩不在这里写：它在每个人**每包**都会走的那条路上（ApplyState 里 FlagDowned），
                    // 覆盖面比这里大（这里只有"进了体征名单的人"才有记录）。
                    UpdateVitalMote(tile, map, p, vw, now);
                }
            }
            catch (Exception e)
            {
                _vitalApplyErrors++;
                if (_vitalApplyErrors == 1 || _vitalApplyErrors % 200 == 0)
                {
                    RimLog.Error(Prefix + " 应用生命体征失败（累计 " + _vitalApplyErrors + " 次）：" + e.Message);
                }
            }
        }

        /// <summary>建/更新某个人头上的血条。粘在原版那颗 Mote 上，位置由原版 MoteDualAttached 每帧跟着人算。</summary>
        private static void UpdateVitalMote(int tile, Map map, Pawn p, VitalWire vw, long now)
        {
            try
            {
                int localId = p.thingIDNumber;
                VitalMoteState st;
                if (!VitalMotes.TryGetValue(localId, out st))
                {
                    st = new VitalMoteState();
                    VitalMotes[localId] = st;
                }
                st.LastMs = now;
                st.Tile = tile;
                if (st.Mote == null || st.Mote.Destroyed || st.Mote.Map != map)
                {
                    DestroyVitalMote(st);
                    st.Mote = SpawnVitalMote(map, p);
                    if (st.Mote == null)
                    {
                        return;
                    }
                }
                st.Mote.Attach(new TargetInfo(p), TargetInfo.Invalid);
                st.Mote.progress = vw.Pct / 255f;
                // 高度：原版工作进度条挂在 -0.3 附近（SubEffecter_ProgressBar 那一路），
                // 血条挂在它上面一格，同一个人"在干活又带伤"时两根条不会叠成一根。
                st.Mote.offsetZ = -0.9f;
                st.Mote.alwaysShow = true;   // 缩小到最远也要看得见（否则原版只在最近缩放画）
                st.Mote.downed = (vw.Flags & VitalDowned) != 0;
                st.Mote.bleeding = (vw.Flags & VitalBleeding) != 0;
                // 镜像图不 tick，Mote.Alpha 的"没人维护"判据永远不会被刷新，这里补一下。
                st.Mote.Maintain();
            }
            catch (Exception e)
            {
                _vitalApplyErrors++;
                if (_vitalApplyErrors == 1 || _vitalApplyErrors % 200 == 0)
                {
                    RimLog.Error(Prefix + " 更新血条失败（累计 " + _vitalApplyErrors + " 次）：" + e.Message);
                }
            }
        }

        /// <summary>
        /// 造一根血条。
        ///
        /// 为什么自己 new：ThingMaker.MakeThing 永远按 def.thingClass 造原版那个黄色类
        /// （反编译 Verse.ThingMaker.MakeThing：Activator.CreateInstance(def.thingClass) → def= →
        /// SetStuffDirect → PostMake → PostPostMake）。这里把那五步原样走一遍，只把类换成
        /// MoteHealthBar（红/橙的那根），def 仍是原版 Mote_ProgressBar，所以纹理、图层次序、
        /// 高度层（altitudeLayer）全都跟原版工作进度条一模一样。
        /// </summary>
        private static MoteHealthBar SpawnVitalMote(Map map, Pawn p)
        {
            try
            {
                if (map == null || p == null)
                {
                    return null;
                }
                IntVec3 cell = p.PositionHeld;
                if (!cell.IsValid || !cell.InBounds(map))
                {
                    return null;
                }
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail("Mote_ProgressBar");
                if (def == null)
                {
                    if (!_vitalDefMissingLogged)
                    {
                        _vitalDefMissingLogged = true;
                        RimLog.Error(Prefix + " 血条画不出来：找不到 ThingDef Mote_ProgressBar。" +
                                     "观看端不会有生命体征条（位置流和其它一切照旧）。");
                    }
                    return null;
                }
                MoteHealthBar mote = new MoteHealthBar();
                mote.def = def;
                mote.SetStuffDirect(null);
                mote.PostMake();
                mote.PostPostMake();
                // 尺寸照原版 SubEffecter_ProgressBar：Scale=0.5 之后 linearScale.x/z 是宽/高。
                // 比工作进度条宽一点、薄一点 —— 它是"这人的命"，得一眼看见。
                mote.Scale = 0.5f;
                mote.linearScale.x = 0.92f;
                mote.linearScale.z = 0.10f;
                GenSpawn.Spawn(mote, cell, map);
                _vitalMotesSpawned++;
                if (_vitalMotesSpawned == 1)
                {
                    RimLog.Message(Prefix + " 血条已在镜像图上生成：MoteHealthBar（继承原版 MoteProgressBar，只换填充色）。" +
                                   "只写 progress/offsetZ/alwaysShow，不开 AI、不开 job 驱动、不推进任何 tick。" +
                                   " pawn=" + p.thingIDNumber + " map=" + map.Index);
                }
                return mote;
            }
            catch (Exception e)
            {
                _vitalSpawnErrors++;
                if (_vitalSpawnErrors == 1 || _vitalSpawnErrors % 100 == 0)
                {
                    RimLog.Error(Prefix + " 生成血条 Mote 失败（累计 " + _vitalSpawnErrors + " 次）：" + e.Message);
                }
                return null;
            }
        }

        private static void DestroyVitalMote(VitalMoteState st)
        {
            try
            {
                if (st != null && st.Mote != null && !st.Mote.Destroyed)
                {
                    st.Mote.Destroy(DestroyMode.Vanish);
                }
            }
            catch
            {
            }
            if (st != null)
            {
                st.Mote = null;
            }
        }

        /// <summary>
        /// 观看端：把一句话记下来（真正画在 Postfix_DrawVitalNotes 里）。
        /// 不做 Mote —— 镜像图的 MapUpdate 被 prefix 掉了，原版 Mote 的 GUI 图层根本不跑。
        /// </summary>
        internal static void ApplyVitalNotes(int tile, List<VitalNoteWire> notes)
        {
            try
            {
                if (notes == null || notes.Count == 0)
                {
                    return;
                }
                Dictionary<int, Pawn> table = PawnsOf(tile);
                if (table == null || table.Count == 0)
                {
                    return;
                }
                long now = NowMs();
                for (int i = 0; i < notes.Count; i++)
                {
                    VitalNoteWire nw = notes[i];
                    Pawn p;
                    if (!table.TryGetValue(nw.PawnId, out p) || p == null || p.Destroyed || p.Dead)
                    {
                        continue;
                    }
                    if (string.IsNullOrEmpty(nw.Note))
                    {
                        continue;
                    }
                    if (VitalNoteOverlays.Count >= MaxNoteOverlays && !VitalNoteOverlays.ContainsKey(p.thingIDNumber))
                    {
                        // 已经有一屏幕字了：把最早的那句挤掉（混战里"谁在流血"比"谁先流血"重要）。
                        int oldestId = -1;
                        long oldestMs = long.MaxValue;
                        foreach (KeyValuePair<int, VitalNoteOverlay> pair in VitalNoteOverlays)
                        {
                            if (pair.Value != null && pair.Value.SpawnMs < oldestMs)
                            {
                                oldestMs = pair.Value.SpawnMs;
                                oldestId = pair.Key;
                            }
                        }
                        if (oldestId >= 0)
                        {
                            VitalNoteOverlays.Remove(oldestId);
                        }
                    }
                    VitalNoteOverlay ov = new VitalNoteOverlay();
                    ov.Pawn = p;
                    ov.Text = nw.Note;
                    ov.SpawnMs = now;
                    ov.Tile = tile;
                    ov.Color = new Color(1f, 0.45f, 0.35f);
                    VitalNoteOverlays[p.thingIDNumber] = ov;
                }
            }
            catch (Exception e)
            {
                _vitalApplyErrors++;
                if (_vitalApplyErrors == 1 || _vitalApplyErrors % 200 == 0)
                {
                    RimLog.Error(Prefix + " 应用摘要失败（累计 " + _vitalApplyErrors + " 次）：" + e.Message);
                }
            }
        }

        /// <summary>
        /// 把摘要画在那个人头上（UIRootOnGUI 的 postfix，每帧跑一次）。
        ///
        /// 为什么不用原版 MoteText：它的文字走 Mote 的 GUI 图层（MoteText.DrawGUIOverlay →
        /// GenMapUI.DrawText），而那个图层是 Map.MapUpdate 那条路上调的；镜像图的 MapUpdate 被
        /// MapMirror.Prefix_MapUpdate 整个掐掉了，所以造出来的字一个像素都不会出现。
        /// 这里只读、只画，不推进任何状态。
        /// </summary>
        public static void Postfix_DrawVitalNotes()
        {
            try
            {
                if (VitalNoteOverlays.Count == 0)
                {
                    return;
                }
                // 只有"正在看某张地图"的时候才画：在世界地图上画会把字糊到星球上。
                if (!WorldRendererUtility.DrawingMap)
                {
                    return;
                }
                Map map = Find.CurrentMap;
                if (map == null || !MapMirror.IsMirror(map))
                {
                    return;
                }
                int tile = TileOf(map);
                long now = NowMs();
                foreach (KeyValuePair<int, VitalNoteOverlay> pair in VitalNoteOverlays)
                {
                    VitalNoteOverlay ov = pair.Value;
                    if (ov == null || ov.Pawn == null || ov.Pawn.Destroyed || ov.Tile != tile)
                    {
                        continue;
                    }
                    long age = now - ov.SpawnMs;
                    if (age > NoteLifeMs)
                    {
                        continue;
                    }
                    Vector3 dp = ov.Pawn.DrawPos;
                    Color c = ov.Color;
                    long left = NoteLifeMs - age;
                    c.a = left < 1000L ? Mathf.Clamp01(left / 1000f) : 1f;
                    GenMapUI.DrawText(new Vector2(dp.x, dp.z), ov.Text, c);
                }
            }
            catch
            {
                // 一个绘制钩子绝不能每帧往日志里刷。
            }
        }

        /// <summary>
        /// 每 250 ms 一次的清理（由 Tick 调，必须放在"我一块地都没在看"的早退之前）。
        ///   · 血条：太久没收到更新就收掉 —— 图主那边人治好了就不再发这条记录，不需要额外的"结束"消息；
        ///   · 摘要：按真实时间过期（镜像图不 tick，原版那套 AgeSecs 永远不动）。
        /// </summary>
        private static void TickVitalMotes(long nowMs)
        {
            try
            {
                if (nowMs - _vitalSweepMs < 250L)
                {
                    return;
                }
                _vitalSweepMs = nowMs;
                List<int> gone = null;
                foreach (KeyValuePair<int, VitalMoteState> pair in VitalMotes)
                {
                    if (nowMs - pair.Value.LastMs <= VitalMoteKeepMs)
                    {
                        continue;
                    }
                    if (gone == null)
                    {
                        gone = new List<int>();
                    }
                    gone.Add(pair.Key);
                }
                if (gone != null)
                {
                    for (int i = 0; i < gone.Count; i++)
                    {
                        VitalMoteState st;
                        if (VitalMotes.TryGetValue(gone[i], out st))
                        {
                            DestroyVitalMote(st);
                            VitalMotes.Remove(gone[i]);
                        }
                    }
                }
                List<int> expired = null;
                foreach (KeyValuePair<int, VitalNoteOverlay> pair in VitalNoteOverlays)
                {
                    if (nowMs - pair.Value.SpawnMs <= NoteLifeMs)
                    {
                        continue;
                    }
                    if (expired == null)
                    {
                        expired = new List<int>();
                    }
                    expired.Add(pair.Key);
                }
                if (expired != null)
                {
                    for (int i = 0; i < expired.Count; i++)
                    {
                        VitalNoteOverlays.Remove(expired[i]);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " 血条清理失败：" + e.Message);
            }
        }

        /// <summary>这个人没了（死了/离图）：挂在他身上的条和那句话一起收掉。</summary>
        private static void DropVitalFor(int localId)
        {
            try
            {
                VitalMoteState st;
                if (VitalMotes.TryGetValue(localId, out st))
                {
                    DestroyVitalMote(st);
                    VitalMotes.Remove(localId);
                }
                VitalNoteOverlays.Remove(localId);
            }
            catch
            {
            }
        }

        /// <summary>撤图：把这张镜像图上我们造的血条/摘要全部收掉（跟 DropBarMotesAtTile 一个道理）。</summary>
        private static void DropVitalAtTile(int tile)
        {
            try
            {
                List<int> drop = null;
                foreach (KeyValuePair<int, VitalMoteState> pair in VitalMotes)
                {
                    if (pair.Value.Tile != tile)
                    {
                        continue;
                    }
                    if (drop == null)
                    {
                        drop = new List<int>();
                    }
                    drop.Add(pair.Key);
                }
                if (drop != null)
                {
                    for (int i = 0; i < drop.Count; i++)
                    {
                        VitalMoteState st;
                        if (VitalMotes.TryGetValue(drop[i], out st))
                        {
                            DestroyVitalMote(st);
                            VitalMotes.Remove(drop[i]);
                        }
                    }
                }
                List<int> dropNotes = null;
                foreach (KeyValuePair<int, VitalNoteOverlay> pair in VitalNoteOverlays)
                {
                    if (pair.Value.Tile != tile)
                    {
                        continue;
                    }
                    if (dropNotes == null)
                    {
                        dropNotes = new List<int>();
                    }
                    dropNotes.Add(pair.Key);
                }
                if (dropNotes != null)
                {
                    for (int i = 0; i < dropNotes.Count; i++)
                    {
                        VitalNoteOverlays.Remove(dropNotes[i]);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " 撤图时收血条失败 tile=" + tile + "：" + e.Message);
            }
        }

        private static void ResetVitalState()
        {
            try
            {
                // 这些 Mote 是我们造出来的，会话结束得自己收掉，别留在地图上。
                List<int> keys = new List<int>(VitalMotes.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    VitalMoteState st;
                    if (VitalMotes.TryGetValue(keys[i], out st))
                    {
                        DestroyVitalMote(st);
                    }
                }
                VitalMotes.Clear();
                VitalNoteOverlays.Clear();
                VitalNoteLastSent.Clear();
                VitalFlagsLast.Clear();
                VitalNoteLastMs.Clear();
                _vitalSweepMs = -99999L;
                _vitalApplied = 0;
                _vitalSkipped = 0;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " 重置生命体征状态失败：" + e.Message);
            }
        }

        /// <summary>
        /// 镜像图上那颗血条。
        ///
        /// 为什么自己画：原版 MoteProgressBar 的填充材质是
        /// `private static readonly Material FilledMat`（黄色，反编译 RimWorld/MoteProgressBar.cs:13-17），
        /// 既拿不到也没法按实例换色 —— 动它等于动全游戏所有的进度条。
        /// 所以继承它、只重写 DrawAt：条的形状/位置/尺寸算法照抄原版（center = exactPosition + offsetZ，
        /// size = (linearScale.x, linearScale.z)，margin 0.12，GenDraw.DrawFillableBar），
        /// 只把填充色换成血的颜色：倒地=暗红，流血中=亮红，只是带伤=橙。
        ///
        /// 位置仍然走原版 MoteDualAttached.UpdatePositionAndRotation()（protected，子类可调），
        /// 所以它跟着人走，不需要每帧喂坐标。
        /// 镜像图不 tick，这颗 Mote 不会被原版回收，由 TickVitalMotes 按真实时间收掉。
        /// </summary>
        private sealed class MoteHealthBar : MoteProgressBar
        {
            public bool downed;
            public bool bleeding;

            private static bool _matsTried;
            private static Material _filledNormal;
            private static Material _filledBleeding;
            private static Material _filledDowned;
            private static Material _unfilled;

            private static void EnsureMats()
            {
                if (_matsTried)
                {
                    return;
                }
                _matsTried = true;
                try
                {
                    // 跟原版一样用 MetaOverlay 这个 2D 覆盖层着色器，颜色自己定。
                    // 只在真正第一帧绘制时建材质（那时 ShaderDatabase 早就加载好了）。
                    _filledNormal = SolidColorMaterials.NewSolidColorMaterial(
                        new Color(0.85f, 0.55f, 0.10f, 0.70f), ShaderDatabase.MetaOverlay);
                    _filledBleeding = SolidColorMaterials.NewSolidColorMaterial(
                        new Color(0.95f, 0.20f, 0.15f, 0.75f), ShaderDatabase.MetaOverlay);
                    _filledDowned = SolidColorMaterials.NewSolidColorMaterial(
                        new Color(0.55f, 0.05f, 0.05f, 0.80f), ShaderDatabase.MetaOverlay);
                    _unfilled = SolidColorMaterials.NewSolidColorMaterial(
                        new Color(0.12f, 0.12f, 0.12f, 0.65f), ShaderDatabase.MetaOverlay);
                }
                catch
                {
                    // 材质建不出来就不画（DrawAt 里会判空退出），绝不在绘制里抛。
                }
            }

            protected override void DrawAt(Vector3 drawLoc, bool flip = false)
            {
                try
                {
                    EnsureMats();
                    if (_unfilled == null || _filledNormal == null)
                    {
                        return;
                    }
                    if (Find.ScreenshotModeHandler.Active)
                    {
                        return;
                    }
                    if (Find.UIRoot != null && Find.UIRoot.HideMotes)
                    {
                        return;
                    }
                    UpdatePositionAndRotation();
                    GenDraw.FillableBarRequest r = new GenDraw.FillableBarRequest();
                    r.center = exactPosition;
                    r.center.z += offsetZ;
                    r.size = new Vector2(linearScale.x, linearScale.z);
                    r.fillPercent = progress;
                    r.filledMat = downed ? _filledDowned : (bleeding ? _filledBleeding : _filledNormal);
                    r.unfilledMat = _unfilled;
                    r.margin = 0.12f;
                    GenDraw.DrawFillableBar(r);
                }
                catch
                {
                    // 一个绘制钩子绝不能每帧往日志里刷。
                }
            }
        }

        private static Map MirrorAt(int tile)
        {
            Map map;
            if (!MirrorByTile.TryGetValue(tile, out map) || map == null)
            {
                return null;
            }
            // 这张图可能已经被销毁了（撤图、读档、重拉一张新的），而登记表还留着死引用。
            // 拿着死图往下走，第一句"这个坐标在不在图里"就会去读图的尺寸（map.info.Size），
            // 空引用，每一条状态包炸一次 —— 2026-12-03 就这么刷了快两万条。
            // 所以每次取图都验：数据还在、还在游戏的地图列表里，否则清掉这条引用。
            if (map.info == null || Current.Game == null || Current.Game.Maps == null ||
                !Current.Game.Maps.Contains(map))
            {
                MirrorByTile.Remove(tile);
                // 这张图在我这边已经没了，等于不看了：让图主把这条流停掉，别再往我这儿灌。
                SendUnwatch(tile);
                RimLog.Warning(Prefix + " mirror stream: dropped a dead mirror for tile=" + tile +
                               " (info=" + (map.info == null ? "null" : "ok") + ")");
                return null;
            }
            return map;
        }


        /// <summary>
        /// Diagnostic: one pawn's actual state on the viewer end, so a "nothing moved" report can be
        /// told apart from "positions never arrived" and from "they arrived but nothing is drawn".
        /// </summary>
        private static string DescribeFirstPawn()
        {
            // Humans first: the user reports animals following and colonists frozen, so an animal
            // sample would answer the wrong question.
            Pawn animal = null;
            int animalId = 0;
            foreach (KeyValuePair<int, Dictionary<int, Pawn>> tilePair in PawnsByTile)
            {
                if (tilePair.Value == null)
                {
                    continue;
                }
                foreach (KeyValuePair<int, Pawn> pair in tilePair.Value)
                {
                    Pawn p = pair.Value;
                    if (p == null || p.Destroyed || !p.Spawned)
                    {
                        continue;
                    }
                    if (p.RaceProps != null && p.RaceProps.Animal)
                    {
                        if (animal == null)
                        {
                            animal = p;
                            animalId = pair.Key;
                        }
                        continue;
                    }
                    if (!p.Spawned)
                    {
                        // Still inside a pod: its Position is stale by definition and would only make the
                        // sample look frozen. Keep looking for someone who is actually standing on the map.
                        if (animal == null)
                        {
                            animal = p;
                            animalId = pair.Key;
                        }
                        continue;
                    }
                    return DescribePawn(p, pair.Key);
                }
            }
            return animal != null ? DescribePawn(animal, animalId) : "no live pawn indexed";
        }

        private static string DescribePawn(Pawn p, int ownerId)
        {
            int current = Current.Game != null && Current.Game.CurrentMap != null ? Current.Game.CurrentMap.Index : -1;
            Vector3 draw = p.Position.ToVector3Shifted();
            // 真的读一次 Pawn.DrawPos（会走我们自己的 Postfix_DrawPos），这样 drawAt 里的 y
            // 就是**渲染真正用的绘制层级**，而不是 Position 的 0。
            try
            {
                draw = p.DrawPos;
            }
            catch
            {
            }
            // TweenedPos is what the renderer actually paints at. If this follows pos, the picture
            // is moving — no need to ask anyone to squint at the screen.
            string tween = "?";
            string moving = "?";
            string kind = "?";
            try
            {
                p.Drawer.tweener.PreDrawPosCalculation();
                Vector3 tp = p.Drawer.tweener.TweenedPos;
                tween = tp.x.ToString("F1") + "," + tp.z.ToString("F1");
                moving = (p.pather != null && p.pather.Moving) +
                         "/" + (p.pather != null ? p.pather.MovePercentage.ToString("F2") : "?");
                kind = p.RaceProps != null && p.RaceProps.Animal ? "animal" : "human";
            }
            catch
            {
            }
            bool treeResolved = false;
            try
            {
                treeResolved = p.Drawer.renderer.renderTree != null && p.Drawer.renderer.renderTree.Resolved;
            }
            catch
            {
            }
            return "currentMap=" + current + " sample=" + kind + " ownerId=" + ownerId + " pos=" + p.Position +
                   // drawY 是**绘制层级**（人=8.4146 = AltitudeLayer.Pawn，草=4.0244，树=5.4878，
                   // 污渍=2.9268）。这一个数就能证明"人有没有被按到地面高度"。
                   " drawAt=" + draw.x.ToString("F1") + "," + draw.y.ToString("F2") + "," + draw.z.ToString("F1") +
                   " tweened=" + tween + " moving=" + moving + " treeResolved=" + treeResolved +
                   " rotation=" + p.Rotation.AsInt;
        }

        /// <summary>
        /// 这里原先有一个 `Postfix_DrawPos`（2026-12-08 删除，删的理由写在 RegisterPatches 里那段 ★）。
        /// 一句话：`Pawn.DrawPos` 的 x/z 由 `Prefix_TweenedPosRoot` 负责，y 由 `Drawer.DrawPos`
        /// 自己的 `.WithY(...)` 负责；在这里再覆盖一次 x/z 只会把 jitterer / leaner /
        /// OffsetForcedByJob / FlyingOffset 四项擦成 0（挥拳、受击抖、跳舞全部静默）。
        ///
        /// 验收口径改成这个数（`Prefix_TweenedPosRoot` 里自增）：它现在等于
        /// "真的走了我们那条插值路径的 DrawPos 计算次数"，零 = 位置补丁是死重。
        /// </summary>
        internal static int DrawPosCalls => _drawPosHits;

        internal static void Report()
        {
            RimLog.Message(Prefix + " mirror stream: stateSent=" + _stateSent + " deltaSent=" + _deltaSent +
                           " stateApplied=" + _stateApplied + " deltaApplied=" + _deltaApplied +
                           " moved=" + _movedPawns + " watched=" + WatchedTiles.Count);
        }
    }
}
