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
    /// <summary>
    /// Keeps a mirror map alive on the viewing end.
    ///
    /// A mirror is never ticked (MapMirror skips MapUpdate and TickList.Tick), so without this file
    /// it is a photograph: the clock advances and nothing on the map moves. Only the map's owner
    /// sends, and it sends two things:
    ///
    ///   52 state — 按 UI 速度按钮的档位发（见 StateIntervalMs）：第1档 Paused 60 Hz / 第2档 Normal
    ///              60 Hz / 第3档 Fast 90 Hz / 第4档 Superfast 120 Hz / 第5档 Ultrafast 180 Hz：
    ///              each spawned pawn's id, cell, rotation, flags. Raw binary, 11 bytes a pawn.
    ///              Unreliable: a lost position is replaced one interval later.
    ///   53 delta — every 30 ticks (0.5 s) and only when something actually changed: terrain
    ///              rewrites, buildings that appeared or went away.
    ///
    /// The viewer writes positions into its own mirror pawns and interpolates two samples so a
    /// packet rate does not look like a packet rate. It never runs AI: one map, one computer.
    ///
    /// Thing ids do not match across ends — MapMirror renumbers every mirror thing by a per-tile
    /// offset. The wire therefore always carries the OWNER's original id, and the viewer adds
    /// MapMirror's offset for that tile before touching anything.
    /// </summary>
    internal static partial class MirrorStream
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>
        /// Real time, not game ticks: the clock stops when the game is paused (which it always is
        /// while nobody is touching anything), and a stream throttled by TicksGame simply stops.
        ///
        /// ---- 位置流频率（2026-12-09 第二轮：按 UI 速度按钮的档位，不再按倍率数值）-------------
        ///
        /// 用户口径（2026-12-09 第二轮原话）：「按按钮序号算：第1档60、第2档90、第3档120、第4档180。」
        ///
        /// **2026-12-09 新口径（现行，覆盖上面那四个数）**：
        ///   暂停 60 / Normal(1x) 60 / Fast(3x) 90 / Superfast(6x) 120 / Ultrafast(15x) 180。
        ///   编号规则没变（"第 N 档" = `(int)TimeSpeed + 1`），变的是 Hz，而且多出第 5 档：
        ///   Ultrafast 不再并进第 4 档 —— 并进去它就只有 120 Hz，比 Superfast 还慢。
        ///
        /// 自变量是 `Find.TickManager.CurTimeSpeed`（`Verse.TimeSpeed : byte`），不是
        /// `TickRateMultiplier`。反编译原文（本机 1.7.5028 的 Assembly-CSharp.dll，
        /// `ilspycmd -t Verse.TickManager / -t Verse.TimeSpeed / -t RimWorld.TimeControls`）：
        ///
        ///   Verse/TimeSpeed.cs
        ///       public enum TimeSpeed : byte { Paused, Normal, Fast, Superfast, Ultrafast }
        ///
        ///   Verse/TickManager.cs:21       private TimeSpeed curTimeSpeed = TimeSpeed.Normal;
        ///   Verse/TickManager.cs:191-195  public TimeSpeed CurTimeSpeed { get { return curTimeSpeed; } set { ... } }
        ///
        ///   RimWorld/TimeControls.cs:13   private static readonly TimeSpeed[] CachedTimeSpeedValues =
        ///                                     (TimeSpeed[])Enum.GetValues(typeof(TimeSpeed));
        ///   RimWorld/TimeControls.cs:58-64
        ///       for (int i = 0; i < CachedTimeSpeedValues.Length; i++)
        ///       {
        ///           TimeSpeed timeSpeed = CachedTimeSpeedValues[i];
        ///           if (timeSpeed == TimeSpeed.Ultrafast) { continue; }
        ///   RimWorld/TimeControls.cs:67   if (Widgets.ButtonImage(rect, TexButton.SpeedButtonTextures[(uint)timeSpeed], ...))
        ///   RimWorld/TimeControls.cs:85   rect.x += rect.width;      // 按钮从左到右 = 枚举顺序
        ///
        /// ⇒ UI 上**一共四个**速度按钮，从左到右就是枚举顺序，`Ultrafast` 被 continue 掉不画：
        ///     按钮 1 = Paused（⏸，最左）   按钮 2 = Normal（▶，1x）
        ///     按钮 3 = Fast（▶▶，3x）       按钮 4 = Superfast（▶▶▶，6x）
        ///   所以"第 N 档"就是 `(int)CurTimeSpeed + 1`；`Ultrafast` 是玩家看不见的第 5 档，
        ///   只有 DevMode 下按 `KeyBindingDefOf.TimeSpeed_Ultrafast` 才进得来（TimeControls.cs:147-154）。
        ///   倍率数值（1/3/6/15，Superfast 无事可做时 12f、Ultrafast 20000f）**完全不再参与计算** ——
        ///   用户要的是按钮序号，不是乘数。
        ///
        /// 档位表（Hz 就是用户 2026-12-09 新口径给的五个数，不插值、不套曲线）：
        ///     第1档 Paused    →  60 Hz → 1000/60  = 16 ms（向下取整）→ 实际  62.5 Hz
        ///     第2档 Normal    →  60 Hz → 1000/60  = 16 ms             → 实际  62.5 Hz
        ///     第3档 Fast      →  90 Hz → 1000/90  = 11 ms             → 实际  90.9 Hz
        ///     第4档 Superfast → 120 Hz → 1000/120 =  8 ms             → 实际 125.0 Hz
        ///     第5档 Ultrafast → 180 Hz → 1000/180 =  5 ms             → 实际 200.0 Hz
        ///
        /// **毫秒一律向下取整**（16.67→16、11.11→11、8.33→8、5.55→5）：发送闸是整数毫秒的
        /// `now - 上次 >= ms`（见 Tick），间隔取整的方向决定了实际频率只会**高于**名义值，
        /// 不会低于。反过来四舍五入会把第 5 档变成 6 ms = 166.7 Hz，比用户要的 180 Hz 还慢 ——
        /// 「宁可快，不可慢」：慢了是看得出来的手感损失，快了只是带宽多几个百分点
        /// （200/180 = +11%）。这就是取整策略的全部理由，没有别的考量。
        ///
        /// **暂停（Paused）照发，就是第 1 档 60 Hz，不写特判。** 依据三条：
        ///   ① 用户口径的第 1 档就是暂停按钮本身（TimeControls.cs:58-86 的绘制顺序，按钮 1 = Paused），
        ///      「第1档60」没有第二种读法；
        ///   ② 发送闸走的是墙钟 + 渲染帧：本文件的 Tick() 由 Bootstrap.Patch_RootPlayUpdate 挂在
        ///      `Verse.Root_Play.Update` 的 postfix 上（Bootstrap.cs:249/264），暂停不影响它。
        ///      原版 `Game.UpdatePlay()` 里 `maps[i].MapUpdate()` 是**无条件**每帧调用的
        ///      （反编译原文：`tickManager.TickManagerUpdate(); ... for (...) { maps[i].MapUpdate(); }`），
        ///      暂停停的只是 tick 循环，不是 Update。想让暂停"不发"得在这里新加一道闸 ——
        ///      那是新逻辑，用户没要。
        ///   ③ 暂停不等于画面静止：`realTime=true` 的那批 fleck/Mote 照样按实时演
        ///      （下面的 FleckDefOf.FeedbackGoto 就是 realTime），位置流停了，它们背后的状态就不再刷新；
        ///      而且 90 号覆盖层那条流本来就墙钟 10 Hz、暂停照发（见 BarMoteKeepMs 的注释），
        ///      两条流口径一致更好解释。
        ///   顺带：60 Hz 已经是五档里最慢的（第 1、2 档都用它），暂停时的开销本来就在最低值，不值得再加一条分支。
        ///
        /// **第 5 档 Ultrafast（开发用，倍率 15f / UltraSpeedBoost 下 20000f）= 180 Hz，单独一档。**
        /// 这个按钮玩家永远看不到（TimeControls.cs:61-64 直接 continue），但它是"比 Superfast 更快的
        /// 调试档"，用户 2026-12-09 的新口径把它单独定在 180 Hz —— 早先那句"按第 4 档处理"已经被这条
        /// 覆盖：按第 4 档就等于 120 Hz，比 Superfast 还慢，正是这次要修掉的东西。
        /// 20000f 那种倍率仍然不参与计算（按按钮序号，不按倍率），所以不会算出荒唐的间隔。
        ///
        /// 已知偏差（写清，不装看不见）：`slower.ForcedNormalSpeed`（TickManager.cs:78-85，原版某些
        /// 状态下强制 1x tick）期间按钮仍停在用户按的那一档，我们按**按钮**发，不会因为实际 tick
        /// 变慢就把频率降下来 —— 用户要的就是"按按钮序号"，而这个方向是多发一点，不会漏帧。
        ///
        /// **上限是帧率**：本文件的 Tick() 由 Bootstrap.Patch_RootPlayUpdate（Root_Play.Update 的
        /// postfix）每**渲染帧**调一次，所以实际发送频率 = min(上表的 Hz, FPS)。60 fps 时第 3 档
        /// （90 Hz）及以上也只能发到 60 Hz —— 这一条不是本文件能修的（要修得让采样挂在 tick 循环里，那在 Bootstrap.cs，
        /// 不在本轮白名单）。日志会同时打"名义"和"实际"，别拿名义 Hz 当验收集。
        /// </summary>
        private const int StateHzLevel1 = 60;     // 第1档 Paused（用户 2026-12-09 新口径）
        private const int StateHzLevel2 = 60;     // 第2档 Normal（1x）
        private const int StateHzLevel3 = 90;     // 第3档 Fast（3x）
        private const int StateHzLevel4 = 120;    // 第4档 Superfast（6x）
        private const int StateHzLevel5 = 180;    // 第5档 Ultrafast（15x，只有 DevMode 进得来，单独一档）

        /// <summary>
        /// 速度档位 → 名义 Hz，同时回传"第几档"给日志用。
        /// 档位编号 = "按钮序号" = `(int)TimeSpeed + 1`：Paused=1 / Normal=2 / Fast=3 /
        /// Superfast=4 / Ultrafast=5。这个 out 参数只进 <see cref="RefreshStateInterval"/> 的日志行，
        /// 不上线、不被反查成 Hz，也没有任何地方拿它当数组下标。
        /// 未知值（有 mod 绕过校验往 set_CurTimeSpeed 里塞别的 byte）
        /// 落 Normal —— 那也正是 `curTimeSpeed` 字段自己的初值（TickManager.cs:21）。
        /// </summary>
        private static int HzForSpeed(TimeSpeed speed, out int level)
        {
            switch (speed)
            {
                case TimeSpeed.Paused:
                    level = 1;
                    return StateHzLevel1;
                case TimeSpeed.Normal:
                    level = 2;
                    return StateHzLevel2;
                case TimeSpeed.Fast:
                    level = 3;
                    return StateHzLevel3;
                case TimeSpeed.Superfast:
                    level = 4;
                    return StateHzLevel4;
                case TimeSpeed.Ultrafast:
                    level = 5;      // 第 5 档（只有 DevMode 进得来）：单独一档 180 Hz，不再并到第 4 档
                    return StateHzLevel5;
                default:
                    level = 2;
                    return StateHzLevel2;
            }
        }

        /// <summary>当前速度档位。取不到（TickManager 还没建好 / 属性抛异常）时按 Normal。</summary>
        private static TimeSpeed CurrentTimeSpeed()
        {
            try
            {
                TickManager tm = Find.TickManager;
                if (tm != null)
                {
                    return tm.CurTimeSpeed;
                }
            }
            catch
            {
            }
            return TimeSpeed.Normal;
        }

        /// <summary>当前档位下的位置流间隔（毫秒）。由 RefreshStateInterval 每帧按 CurTimeSpeed 重算。</summary>
        private static int _stateEveryMs = 1000 / StateHzLevel1;   // 第1档 60 Hz 的取整值；第一帧就会被覆盖

        /// <summary>给 TryGetDisplayPos 的兜底窗口用：两个样本时间戳相同时按当前间隔插值。</summary>
        internal static int StateIntervalMs { get { return _stateEveryMs; } }

        // 换档日志的"上一次"：档位或间隔真的变了才打一行（同值不重复）。
        // 旧的 3 秒节流去掉了：它会**吞掉**换档（改了值但还在 3 秒窗口里，那行就永远不打），
        // 验收时要的恰恰是"每次换档都有一行"。
        private static TimeSpeed _stateSpeedLogged;
        private static int _stateMsLogged;
        private static bool _stateSpeedLoggedOnce;

        /// <summary>
        /// 按当前速度档位重算 _stateEveryMs。只写一个 int，每帧一次，代价可以忽略。
        /// 换档时打一行日志（同值不重复），这行就是"按钮档位 → 实际发送间隔"的验收口子。
        /// </summary>
        private static void RefreshStateInterval()
        {
            TimeSpeed speed = CurrentTimeSpeed();
            int level;
            int hz = HzForSpeed(speed, out level);
            int ms = 1000 / hz;      // 向下取整：宁可快，不可慢（对照表在上面那段长注释里）
            if (ms < 4)
            {
                ms = 4;              // 五个档位落在 5..16 ms，这两条夹子按当前档位表永远不会命中：
            }                        // 留着只是防以后有人改表时算出 0 ms（那会让 Tick 每帧都发）。
            if (ms > 100)
            {
                ms = 100;
            }
            _stateEveryMs = ms;
            if (!_stateSpeedLoggedOnce || speed != _stateSpeedLogged || ms != _stateMsLogged)
            {
                _stateSpeedLoggedOnce = true;
                _stateSpeedLogged = speed;
                _stateMsLogged = ms;
                RimLog.Message(Prefix + " 位置流：速度档位=" + speed + "（第" + level + "档）→ 名义 " + hz +
                               " Hz，实际 " + (1000f / ms).ToString("0.#") + " Hz" +
                               "（间隔 " + ms + " ms；上限是 FPS）");
            }
        }

        /// <summary>Terrain/buildings do not need the position stream's rate; half a second is under a frame of notice.</summary>
        private const int DeltaEveryMs = 500;

        /// <summary>How long a stale sample is kept before it is dropped (pawn left, no more packets).</summary>
        private const long SampleStaleMs = 5000L;

        private const byte FlagDowned = 1;
        private const byte FlagCarried = 2;

        /// <summary>
        /// Bit 2: the pawn is actually standing on the map (Spawned), not riding inside something.
        /// Without this, a colonist still inside a drop pod was never sent at all — which is exactly
        /// what the user saw: animals walking, colonists frozen (2026-12-02).
        /// </summary>
        private const byte FlagSpawned = 4;

        /// <summary>
        /// Bit 3: 这个人现在是囚犯（原版 GuestStatus.Prisoner）。看图那端据此把他设成
        /// "别人家的囚犯"，这样点开他就能看到囚犯身份，而不是看上去还好好的。
        /// </summary>
        private const byte FlagPrisoner = 8;

        /// <summary>
        /// 生命体征那一位 flags（跟上面四个 Flag* 不是同一个字节，别混：上面那个是"人在不在图上"，
        /// 这个是血条上要显示的三件事）。全部落在状态包**包尾**的新段里，老字段一个都没动。
        /// </summary>
        private const byte VitalDowned = 1;        // bit0：原版 Pawn_HealthTracker.Downed（healthState == Down）
        private const byte VitalBleeding = 2;      // bit1：HediffSet.BleedRateTotal >= 0.1（原版自己掉血滴的阈值）
        private const byte VitalAnesthetized = 4;  // bit2：hediffSet.HasHediff(HediffDefOf.Anesthetic)

        private static bool _patched;

        // ---- owner side ---------------------------------------------------------------
        /// <summary>Source tiles someone has asked to see. Empty means this end sends nothing.</summary>
        private static readonly HashSet<int> WatchedTiles = new HashSet<int>();

        /// <summary>
        /// tile -> 正在看这块地的派系。图主端"发给谁"，主机端"转给谁"，都用这一张表。
        /// 之前是全局一份 HashSet&lt;int&gt;（只管"有没有人要"），发包走 Broadcast —— 于是
        /// 一个人看某张图，所有连上来的人都收那 60~180 Hz 位置流和另外那张 15 MB 的地图。
        /// </summary>
        private static readonly Dictionary<int, HashSet<int>> ViewersByTile =
            new Dictionary<int, HashSet<int>>();

        /// <summary>tile -> 这块地的主人。只有主机端填，用来把"我不看了"转给对的人。</summary>
        private static readonly Dictionary<int, int> OwnerByTile = new Dictionary<int, int>();

        // 按地块分桶。原来是三个全局集合，只存 cellIndex 和 thingID，没有 tile 维度：
        // 同时挂两张镜像图时，A 图的地形改动会被当成 B 图的发出去，对端画到错误的图上
        // （2026-12-03 复核发现）。单图时行为和以前完全一样。
        private static readonly Dictionary<int, HashSet<int>> TerrainCells = new Dictionary<int, HashSet<int>>();
        private static readonly Dictionary<int, HashSet<int>> BuildingSpawnIds = new Dictionary<int, HashSet<int>>();

        /// <summary>缺材质、用默认材质造出来的件数（只用于日志：不能让"铀墙变木墙"静默发生）。</summary>
        private static int _deltaDefaultStuff;
        private static readonly Dictionary<int, List<int>> BuildingDeathIds = new Dictionary<int, List<int>>();

        // ---- 门开关状态 / 工作进度条（2026-12-04 加）----------------------------------
        //
        // 两件从来没同步过的东西，症状都是"镜像图显示和真图对不上"：
        //
        // 门：全文件 door/Door 命中 0 次，镜像门上 openInt 永远停在开局那一刻。图主的门
        // 开了、关了，观看端一点都不知道 —— 而原版 BlocksPawn 读的就是 openInt，
        // 观感就是"小人穿过一扇关着的门"，或者干脆卡在门里。
        //
        // 进度条：挖矿/割草那种黄条，以前完全没有。原版它不是 pawn 上某个字段画出来的，
        // 而是一颗渲染用 Mote（见 RegisterPatches 里那行结论），所以观看端只能把同一颗
        // Mote 自己造出来 —— 只喂数值，不开 AI、不开 job 驱动。
        private static bool _doorFieldsTried;
        private static FieldInfo _doorOpenField;
        private static FieldInfo _doorTicksSinceOpenField;
        private static int _doorReflectErrors;
        private static int _doorsApplied;
        private static long _lastDoorApplyLogMs;
        private static long _lastDeltaLogMs;
        private static int _lastDeltaLogDoors = -1;
        private static long _lastDeltaApplyLogMs;

        /// <summary>
        /// 一次 delta 里带上的一扇门：图主端原始编号 + 那一刻的开关 + 滑门进度。
        /// ticksSinceOpen 必须一起发：原版画门读的是 OpenPct = ticksSinceOpen / TicksToOpenNow
        /// （Building_Door.OpenPct，DrawAt 里 0.45f * OpenPct 决定两扇门板滑开多远）。
        /// 只发 Open 的话，门会"开着但看起来还是关的"——用户报的就是这个。
        /// </summary>
        private struct DoorWire
        {
            public int Id;
            public bool Open;
            public int TicksSinceOpen;
        }

        /// <summary>图主端"原版这一帧画出来的那个百分比"的采样（key = 图主端 pawn 编号）。</summary>
        private struct BarSample
        {
            public Pawn Pawn;
            public float Pct;
            public int AnchorOwnerId;   // 0 = 条挂在本人身上
            public byte Flags;
            public float OffsetZ;
            public long Ms;
        }

        /// <summary>线上一格进度条（4+1+4+1+1 = 11 字节）。90 号大包也用这一份结构。</summary>
        internal struct BarWire
        {
            public int PawnId;
            public byte Pct;
            public int AnchorId;
            public byte Flags;
            public sbyte OffsetZ100;
        }

        private const byte BarShown = 1;    // bit0：这个人现在该有进度条
        private const byte BarDual = 2;     // bit1：原版是"目标 ↔ 人"中点（interpolateBetweenActorAndTarget）
        private const byte BarAlways = 4;   // bit2：alwaysShow（任何缩放级别都画）

        /// <summary>图主端：超过这么久没刷新的采样不进包（这条活已经不在画了）。</summary>
        private const long BarSampleKeepMs = 500L;

        /// <summary>图主端：超过这么久直接丢（人死了/离图，别让 CollectBars 每 16 ms 白扫）。</summary>
        private const long BarSampleDropMs = 30000L;

        /// <summary>
        /// 观看端：超过这么久没收到更新，就把那颗 Mote 收掉。
        ///
        /// **400 这条推断的核实结论（缺陷 1+2 第 3 问）：400 ms 不是"涨一点归零"的根因。**
        /// 进度条挂在 90 号大包的 kind=1（覆盖层）上，那条流是**墙钟 10 Hz**：
        /// HealthSync.Tick 每帧调一次、按 `IntervalMs = 100L` 毫秒闸（HealthSync.cs:111/171-176），
        /// 暂停时照发（Root_Play.Update 一直在跑）。100 ms 的刷新间隔离 400 ms 有 4 倍余量，
        /// 清理闸本身是 250 ms 一次，所以正常跑起来这条 keep 根本不会到期。
        /// 真正让条"涨一点、归零、再涨"的是**同一个人身上有两颗 Mote**：
        ///   ① 本文件造的那颗（progress 每 100 ms 更新，值是对的）；
        ///   ② 91 号视觉事件流把图主真图上那颗原版 MoteProgressBar 原样搬过来的那颗
        ///      （VisualHooks.NoteMote → VisualEvent.WriteMote flags.b7 → VisualRebuild.BuildMote
        ///       在 :480-486 只写一次 progress，之后**永远不再更新**，一直是出生时那个 ≈0 的值）。
        /// 两颗都在同一个格子上、同一高度层，各画一遍 FillableBar ⇒ 填充部分互相覆盖/打架，
        /// 看上去就是"涨一点、归零、再涨"。②那一颗由 SweepStrayProgressBars 按显示口径清掉。
        ///
        /// 顺手把 400 提到 600：600 = 6 个覆盖层包（10 Hz），连续丢 5 包才收条。
        /// 400 只容忍 3 包，无线局域网抖一下就会闪一次；600 的代价是 job 结束后条最多多留 0.6 s
        /// （原版是立刻消失），比"条会闪"划算。**这不是根因修复**，只是把余量拉开。
        /// </summary>
        private const long BarMoteKeepMs = 600L;

        /// <summary>清理节流：250 ms 一次，别每帧遍历两张表。</summary>
        private const long BarSweepEveryMs = 250L;

        /// <summary>
        /// 一包里最多带几条进度条。一条 11 字节；状态包满编是 60 人 × 10 字节 ≈ 600 字节，
        /// 而 LiteNetLib 对不可靠包的硬上限是 1023 字节（超了整包抛异常，位置流一起死，
        /// 2026-12-03 踩过）。24 条 = 264 字节，加上包头还有余量。
        /// 超出的那几个只是没有条（画面缺个装饰），绝不拿整包去赌。
        /// </summary>
        private const int MaxBarsPerPacket = 24;

        private static int _barSkipped;
        private static long _lastBarSkipLogMs;

        private static readonly Dictionary<int, BarSample> BarByPawn = new Dictionary<int, BarSample>();
        private static readonly Dictionary<int, BarMoteState> BarMotes = new Dictionary<int, BarMoteState>();
        private static readonly List<BarWire> EmptyBars = new List<BarWire>(0);

        /// <summary>
        /// 图主端：这个 pawn 当前那个 toil **自己声明过**要画进度条（它调用过
        /// ToilEffects.WithProgressBar，所以我们手里有原版那个 progressGetter）。
        ///
        /// 为什么要单独存：原版只在 `toil.actor.Faction == Faction.OfPlayer` 时才去算、去画
        /// （ToilEffects.cs:127-130）。别人落在我图上的部队不是玩家派系，原版一次都不算，
        /// 于是要看他们干到几成，唯一不猜的办法就是**我们自己调那个原版委托**——
        /// 同一个闭包、同一份公式，只是调用者从原版换成我们。
        ///
        /// key = 图主端 pawn 的 thingIDNumber（一个 pawn 同时只有一个 curToil）。
        /// </summary>
        private sealed class BarGetter
        {
            public Pawn Pawn;
            public Toil Toil;
            public Func<float> Get;
            public TargetIndex Ind;
            public bool Dual;
            public float OffsetZ;
            public bool AlwaysShow;
            public long Ms;
        }

        private static readonly Dictionary<int, BarGetter> BarGetters = new Dictionary<int, BarGetter>();
        private static long _barGetterSweepMs = -99999L;
        private static int _barGetterHits;
        private static long _lastBarGetterLogMs;

        /// <summary>观看端那颗进度条 Mote 的记账（key = 镜像图上那个 pawn 的本地编号）。</summary>
        private sealed class BarMoteState
        {
            public MoteProgressBar Mote;
            public long LastMs;
            public int Tile;
        }

        private static long _barSweepMs = -99999L;
        private static int _barMotesSpawned;
        private static int _barMoteErrors;
        private static int _barForeignSkipped;
        private static bool _barDefMissingLogged;

        // ---- 进度条验收计数（2026-12-09 加）---------------------------------------------
        // 三个问题（对面的人有条 / 自己人没条 / 涨一点归零）都只能靠这几条数分开：
        //   发端  _barSelfSkipped  按显示口径根本不发的"图主自己派系"的条数（应该一直涨）
        //         _barSent         真的写进包里的条数
        //         _barNoGetter     第二遍里"这个 toil 没声明过条"而算不出来的次数
        //   收端  _barApplied      收到并更新成功的条次
        //         _barForeignSkipped 派系解析出来是别人家的，丢掉（应该一直涨）
        //         _barStrayKilled  镜像图上被清掉的"非本文件生成"的 MoteProgressBar（91 号流搬过来的）
        internal static int _barSelfSkipped;
        internal static int _barSent;
        internal static int _barNoGetter;
        internal static int _barApplied;
        internal static int _barStrayKilled;
        internal static int _barNoPawn;
        private static long _lastBarSummaryMs;
        private static long _lastStrayLogMs;
        /// <summary>true 只在 CollectBars 执行期间：ComputeDriverBar 里的计数据此只统计采集轮次。</summary>
        private static bool _inBarCollect;

        // 兜底公式要摸两个私有/受保护成员（只在"这个人不是图主玩家派系、原版根本没起条"时用）：
        //   JobDriver.CurToil   —— protected 属性，用来确认"现在跑的就是那个干活的 toil"
        //   JobDriver_PlantWork.workDone —— private float，割植物的进度就存在这里
        private static bool _barHelperTried;
        private static PropertyInfo _jobDriverCurToil;
        private static FieldInfo _plantWorkDone;
        private static int _barFallbackUsed;

        private static HashSet<int> Bucket(Dictionary<int, HashSet<int>> d, int tile)
        {
            HashSet<int> s;
            if (!d.TryGetValue(tile, out s))
            {
                s = new HashSet<int>();
                d[tile] = s;
            }
            return s;
        }

        private static List<int> BucketList(Dictionary<int, List<int>> d, int tile)
        {
            List<int> s;
            if (!d.TryGetValue(tile, out s))
            {
                s = new List<int>();
                d[tile] = s;
            }
            return s;
        }

        private static long _lastStateMs = -99999;
        private static long _lastDeltaMs = -99999;
        private static int _stateSent;
        /// <summary>诊断用：最近对不上号的那几个编号（每 10 秒汇总里报一次，报完清空）。</summary>
        private static readonly List<int> UnmatchedSample = new List<int>();
        private static int _deltaSent;
        private static long _lastSummaryMs;

        /// <summary>Set true when a collection hook fires with no watcher — must stay 0 for the short-circuit to be honest.</summary>
        private static int _ignoredHookCalls;

        // ---- viewer side --------------------------------------------------------------
        private static readonly Dictionary<int, Map> MirrorByTile = new Dictionary<int, Map>();
        /// <summary>
        /// Owner-id -> pawn, PER TILE. The dictionary must not be shared across mirrored maps:
        /// the key is the id the owner used, and two owners both count from 1, so tile A's 80991
        /// and tile B's 80991 are different pawns. A single shared table meant that readying the
        /// second map cleared the first one's entries, after which every frame for the first map
        /// fell through to _unmatchedIds++ and its pawns froze with nothing but a rising counter.
        /// </summary>
        private static readonly Dictionary<int, Dictionary<int, Pawn>> PawnsByTile =
            new Dictionary<int, Dictionary<int, Pawn>>();

        private static Dictionary<int, Pawn> PawnsOf(int tile)
        {
            Dictionary<int, Pawn> table;
            return PawnsByTile.TryGetValue(tile, out table) ? table : null;
        }

        /// <summary>
        /// 给新通道（伤病/心情/社交/工作）用：按"图主端的原始人物编号"在镜像图上找人。
        /// 键就是发送端用的 p.thingIDNumber，和状态包完全一致。
        /// </summary>
        internal static Pawn PawnOfOriginalId(int tile, int originalId)
        {
            try
            {
                Dictionary<int, Pawn> table = PawnsOf(tile);
                Pawn p;
                if (table != null && table.TryGetValue(originalId, out p))
                {
                    return p != null && !p.Destroyed && !p.Dead ? p : null;
                }
            }
            catch
            {
            }
            return null;
        }

        /// <summary>给新通道用：把"图主端原始编号"的名单一次拿出来（社交要两两配对）。</summary>
        internal static Dictionary<int, Pawn> PawnTableOf(int tile)
        {
            return PawnsOf(tile);
        }

        /// <summary>给新通道用：这块地在本地是不是镜像图（是的话这个端就是观看方）。</summary>
        internal static Map MirrorMapOf(int tile)
        {
            try
            {
                if (Current.Game == null || Current.Game.Maps == null)
                {
                    return null;
                }
                List<Map> maps = Current.Game.Maps;
                for (int i = 0; i < maps.Count; i++)
                {
                    Map m = maps[i];
                    if (m != null && MapMirror.IsMirror(m) && m.Tile.tileId == tile)
                    {
                        return m;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        /// <summary>给新通道用：这块地我是不是主人（本端有一张非镜像的图）。</summary>
        internal static Map OwnedMapOf(int tile)
        {
            try
            {
                if (Current.Game == null || Current.Game.Maps == null)
                {
                    return null;
                }
                List<Map> maps = Current.Game.Maps;
                for (int i = 0; i < maps.Count; i++)
                {
                    Map m = maps[i];
                    if (m != null && !MapMirror.IsMirror(m) && m.Tile.tileId == tile)
                    {
                        return m;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        /// <summary>
        /// 会话结束时把这张表清干净。由 `Session.Shutdown` 调（和 `MapMirror.ResetAll` 一起）。
        ///
        /// 为什么需要：这些表全是按地块 key 的静态字典，以前没有任何整表清空入口。
        /// 换局/重连之后旧 tile 的记录还在，于是"这块地我已经在看"仍然成立 ——
        /// 对方真的把整张图发过来了，这边也只打一行 skip，屏幕上什么都不出现。
        ///
        /// 不清这两个：`Thing.thingIDNumber` 的段号分配（在 MapMirror 里，回退会让新旧图撞号），
        /// 以及本地已重编号的真图数据（那是存档里的东西，清了就是改档）。
        /// </summary>
        internal static void ResetAll()
        {
            try
            {
                WatchedTiles.Clear();
                ViewersByTile.Clear();
                OwnerByTile.Clear();
                TerrainCells.Clear();
                BuildingSpawnIds.Clear();
                BuildingDeathIds.Clear();
                MirrorByTile.Clear();
                PawnsByTile.Clear();
                Motions.Clear();
                StreamedRotation.Clear();
                LastSentIds.Clear();
                PendingRemoved.Clear();
                MirrorCrawling.Clear();
                MirrorIdle.Clear();
                BedJobs.Clear();
                AwayStreak.Clear();
                LandedRefs.Clear();
                PendingDead.Clear();
                VisionLostLeft.Clear();
                PendingVisionDrops.Clear();
                DeathCauseOf.Clear();
                // 进度条：Mote 是我们造的，会话结束要自己收掉；采样表也一并清空。
                ResetBarState();
                // 血条/摘要是我们造的（一半是 Mote、一半是纯数据），同样得自己收。
                ResetVitalState();
                // 伤病账本 + 90 号大包的收发记账。这两个原来没有任何清空入口：
                // 换局/重连后旧 tile 的签名和"我们挂上去的那几条 hediff"还留着，
                // 下一局同一个 tile 上的人就会被判成"没变化"（签名命中）而永远收不到伤情。
                HealthSync.Reset();
                PawnStateService.Reset();
                ResetNeedState();
                _lastDeltaLogMs = 0L;
                _lastDeltaLogDoors = -1;
                _lastDeltaApplyLogMs = 0L;
                _lastDoorApplyLogMs = 0L;
                _doorsApplied = 0;
                _lastStateMs = -99999;
                _lastDeltaMs = -99999;
                _stateSent = 0;
                _deltaSent = 0;
                _unmatchedIds = 0;
                RimLog.Message(Prefix + " mirror stream: state reset (session closed)");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror stream: reset failed: " + e);
            }
        }

        // ---- 假人清理（2026-12-03 用户报：人已经离开对方地图，镜像图上那几个人还站在原地）----
        //
        // 根因：SendState 每包发的都是"对方地图上现有的人"的**全量名单**，人一离开就不再出现在
        // 名单里；而 ApplyState 只有"更新 / 停放"两条路，没有"这个人已经不在了"这条路，
        // 于是镜像图上那几个副本永远留在原地。
        //
        /// <summary>
        /// 图主说这个人死了。这边就让镜像图上那个人按原版死亡流程死掉 —— 会照原版生成尸体，
        /// 位置就在他倒下的那格。不是凭空消失，也不是我画个标记。
        ///
        /// 死亡信不关：原版该弹就弹（Verse\Pawn.cs:2143 flag5 那条路）。
        /// 曾经关过一次，理由是错的：那个人在图主那台机器上属于**别人的派系**，
        /// 图主那边不会给自己弹信，所以这边这封不是重复，而是唯一的一封 ——
        /// 关掉等于把人死了这件事瞒着他的主人（用户 2026-12-03 指正）。
        /// </summary>
        private static void ApplyDeaths(int tile, List<int> deadIds, List<string> causes)
        {
            try
            {
                if (deadIds == null || deadIds.Count == 0)
                {
                    return;
                }
                Dictionary<int, Pawn> table = PawnsOf(tile);
                if (table == null || table.Count == 0)
                {
                    return;
                }
                for (int i = 0; i < deadIds.Count; i++)
                {
                    int originalId = deadIds[i];
                    Pawn p;
                    if (!table.TryGetValue(originalId, out p) || p == null || p.Destroyed || p.Dead)
                    {
                        continue;
                    }
                    try
                    {
                        string name = p.LabelShort ?? "?";
                        IntVec3 at = p.PositionHeld;
                        string cause = causes != null && i < causes.Count ? causes[i] : "";
                        // 诊断（2026-12-06）：用户报"镜像显示死亡、实图还活着"。
                        // 每次真去 Kill 一个人之前，把镜像这一侧的现场记下来：
                        // 编号、名字、当前血量、倒地与否 —— 一眼能看出是不是套错了人。
                        RimLog.Warning(Prefix + " 镜像判死：id=" + originalId + " who=" + name +
                                       " hp=" + p.HitPoints + "/" + p.MaxHitPoints +
                                       " downed=" + p.Downed + " dead=" + p.Dead +
                                       " pos=" + at + " tile=" + tile + " cause=" + cause);
                        // 死因用原版的伤害类型还原成原版的 DamageInfo，
                        // 原版死亡信就会写出跟单机一样的那句死因。
                        DamageInfo? dinfo = null;
                        if (!string.IsNullOrEmpty(cause))
                        {
                            DamageDef def = DefDatabase<DamageDef>.GetNamed(cause, false);
                            if (def != null)
                            {
                                dinfo = new DamageInfo(def, 1f, 0f, -1f, null);
                            }
                        }
                        RimLog.Message(Prefix + " mirror stream: owner says this pawn died, killing the copy tile=" +
                                       tile + " originalId=" + originalId + " who=" + name + " at=" + at +
                                       " cause=" + (string.IsNullOrEmpty(cause) ? "unknown" : cause));
                        table.Remove(originalId);
                        Motions.Remove(p.thingIDNumber);
                        // 人死了，挂在他头上的血条和那句摘要也得跟着收，否则一根红条会留在一具尸体上。
                        DropVitalFor(p.thingIDNumber);
                        p.Kill(dinfo.HasValue ? dinfo : (DamageInfo?)null);
                    }
                    catch (Exception ke)
                    {
                        RimLog.Warning(Prefix + " mirror stream: mirror death failed id=" + originalId +
                                       ": " + ke.Message);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror stream: apply deaths failed tile=" + tile + ": " + e);
            }
        }

        /// <summary>
        /// 被俘的同步：把镜像图上这个人设成"图主那边派系的囚犯"（原版状态），
        /// 这样点开他就能看到囚犯身份，而不是看着还好好的。
        /// 注意宿主管的是**图主派系**，不是本端玩家派系 —— 否则他们会进到我的囚犯列表里，
        /// 变成我自己的囚犯，那是错的。
        /// </summary>
        private static void ApplyPrisoner(Pawn p, Map map)
        {
            try
            {
                if (p == null || p.Destroyed || p.Dead || p.IsPrisoner)
                {
                    return;
                }
                WorldObject parent = map != null && map.info != null ? map.info.parent : null;
                Faction owner = parent != null ? parent.Faction : null;
                if (owner == null || owner == Faction.OfPlayer)
                {
                    return;
                }
                p.guest.SetGuestStatus(owner, GuestStatus.Prisoner);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror stream: prisoner flag failed: " + e.Message);
            }
        }

        // ---- 姿态 / 被抱着（2026-12-03 用户要求：房子和抱着的关系都要传，1:1）----
        //
        // 查过原版：床和"被抱"这两件事都不需要额外登记。
        //   · 床上：Building_Bed.GetCurOccupant 是**推出来的** —— 看那个睡觉格上站着谁、
        //     那个人有没有 job、姿态是不是"躺在床上"（Building_Bed.cs:667-680）。
        //   · 被抱：Pawn.CarriedBy 就是"我在谁的搬运容器里"（ThingOwner 关系）。
        // 所以只要把原版的两个状态原样发过来，这边用原版字段还原就行，不用自己发明任何东西：
        //   · 姿态 = 原版的 PawnPosture（原版画人就是按它画）
        //   · 被抱 = 塞进那个人的搬运容器

        /// <summary>照搬原版姿态。原版画人只用这一个值决定站着/躺地上/躺床上。</summary>
        private static void ApplyPosture(Pawn p, byte posture)
        {
            try
            {
                if (p == null || p.Destroyed || p.jobs == null)
                {
                    return;
                }
                PawnPosture want = (PawnPosture)posture;
                if (p.jobs.posture != want)
                {
                    p.jobs.posture = want;
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// 应用这一包的"谁被谁抱着"。被抱的塞进搬运者的容器（原版关系，原版自己画在怀里）。
        /// 这一包只带了一部分人，所以不能拿"名单里没有"当"没被抱"；
        /// 解除抱着走的是"这个人这一包又出现在图上"那条路（ReleaseFromCarry）。
        /// </summary>
        private static void ApplyCarriedList(int tile, List<int> carriedPawnIds, List<int> carrierIds)
        {
            try
            {
                if (carriedPawnIds == null || carrierIds == null || carriedPawnIds.Count == 0)
                {
                    return;
                }
                Dictionary<int, Pawn> table = PawnsOf(tile);
                if (table == null)
                {
                    return;
                }
                for (int i = 0; i < carriedPawnIds.Count && i < carrierIds.Count; i++)
                {
                    Pawn p;
                    Pawn carrier;
                    if (!table.TryGetValue(carriedPawnIds[i], out p) || !table.TryGetValue(carrierIds[i], out carrier))
                    {
                        continue;
                    }
                    if (p == null || p.Destroyed || carrier == null || carrier.Destroyed)
                    {
                        continue;
                    }
                    if (carrier.carryTracker == null || p.ParentHolder == carrier.carryTracker)
                    {
                        continue;
                    }
                    try
                    {
                        ThingOwner old = p.holdingOwner;
                        if (old != null)
                        {
                            old.Remove(p);
                        }
                        // 关键一步：先把他从地图上摘下来，再塞进怀里的容器。
                        // Thing.Spawned 只看"有没有地图编号"，不看有没有爹（Verse\Thing.cs:194），
                        // 所以直接 TryAdd 会留下一个"既站在地图上、又在别人怀里"的人：
                        // 地图照样按老格子画他（用户看到"旁边一格突然出现"），
                        // 怀里却按容器画、什么都没有，原版还会一直报不一致的错。
                        if (p.Spawned)
                        {
                            p.DeSpawn();
                        }
                        Motions.Remove(p.thingIDNumber);
                        if (carrier.carryTracker.innerContainer.TryAdd(p))
                        {
                            _carriedPawns++;
                            // 原版画"怀里的人"是**搬运者**的渲染节点干的
                            // （PawnRenderNodeWorker_Carried.PostDraw → PawnRenderUtility.DrawCarriedThing，
                            // 该文件 33-44 行）。我们手工 TryAdd 绕过了原版那条路，搬运者的渲染树
                            // 不知道怀里多了个人，于是怀里是空的。这里按原版自己的 API 把它标脏重画。
                            try
                            {
                                if (carrier.Drawer != null && carrier.Drawer.renderer != null)
                                {
                                    carrier.Drawer.renderer.SetAllGraphicsDirty();
                                }
                            }
                            catch
                            {
                            }
                        }
                        else
                        {
                            RimLog.Warning(Prefix + " mirror stream: carried add refused id=" +
                                           carriedPawnIds[i] + " carrier=" + carrierIds[i]);
                        }
                    }
                    catch (Exception ce)
                    {
                        RimLog.Warning(Prefix + " mirror stream: carried apply failed: " + ce.Message);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror stream: carried list failed: " + e);
            }
        }

        /// <summary>上一次被抱着、这一次没有被抱 —— 从搬运容器里取出来（之后由正常的摆人逻辑接手）。</summary>
        private static void ReleaseFromCarry(Pawn p)
        {
            try
            {
                if (p == null || p.Destroyed)
                {
                    return;
                }
                if (!(p.ParentHolder is Pawn_CarryTracker))
                {
                    return;
                }
                ThingOwner owner = p.holdingOwner;
                if (owner != null)
                {
                    owner.Remove(p);
                }
            }
            catch
            {
            }
        }

        // 口径（用户 2026-12-03 定）：**不靠"没出现"去猜**。
        // 图主端在包尾部明说"这几个已经不在这张图上了"，接收端只删这份名单上的人；
        // 没写进来的一个都不动。原因：没出现可能是丢包，也可能是这一包短了，
        // 拿"没出现"当"走了"，一次编号对不上就能把整张图的人删光（2026-12-03 亲身踩过）。
        //
        // 编号口径（同一个坑）：镜像图上的人是**重编号过**的，p.thingIDNumber 是本地号。
        // 包里的名单和 PawnsByTile 的**键**才是图主那边的原始编号，删人必须按原始编号找。
        private static void ApplyRemoved(int tile, List<int> removed)
        {
            try
            {
                if (removed == null || removed.Count == 0)
                {
                    return;
                }
                Dictionary<int, Pawn> table = PawnsOf(tile);
                if (table == null || table.Count == 0)
                {
                    return;
                }
                for (int g = 0; g < removed.Count; g++)
                {
                    int originalId = removed[g];
                    Pawn p;
                    if (!table.TryGetValue(originalId, out p))
                    {
                        continue;
                    }
                    try
                    {
                        string name = p != null ? (p.LabelShort ?? "?") : "?";
                        RimLog.Message(Prefix + " mirror stream: owner says this pawn left, clearing copy tile=" +
                                       tile + " originalId=" + originalId + " who=" + name);
                        table.Remove(originalId);
                        if (p == null || p.Destroyed)
                        {
                            continue;
                        }
                        Motions.Remove(p.thingIDNumber);
                        DropVitalFor(p.thingIDNumber);
                        if (p.Spawned)
                        {
                            p.DeSpawn();
                        }
                        p.Destroy(DestroyMode.Vanish);
                    }
                    catch (Exception ge)
                    {
                        RimLog.Warning(Prefix + " mirror stream: clearing a left pawn failed: " + ge.Message);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror stream: reconcile failed tile=" + tile + ": " + e);
            }
        }

        /// <summary>Total pawns indexed across every mirrored map (the old single-table Count).</summary>
        private static int IndexedPawnCount()
        {
            int n = 0;
            foreach (KeyValuePair<int, Dictionary<int, Pawn>> pair in PawnsByTile)
            {
                if (pair.Value != null)
                {
                    n += pair.Value.Count;
                }
            }
            return n;
        }
        private static readonly Dictionary<int, Motion> Motions = new Dictionary<int, Motion>();

        /// <summary>
        /// 流里最近一次说的朝向（0/1/2/3，= Rot4.AsInt）。判定与用法见 MirrorVisualTick 的朝向闸：
        /// 镜像图上 Pawn_RotationTracker.UpdateRotation 整体跳过，朝向只认这一份。
        /// 键是镜像端自己的 thingIDNumber（不是图主的原始号）；不存就查不到，查不到时门里按"交给原版"处理。
        /// </summary>
        private static readonly Dictionary<int, int> StreamedRotation = new Dictionary<int, int>();

        internal static bool TryGetStreamedRotation(int pawnId, out int rot)
        {
            return StreamedRotation.TryGetValue(pawnId, out rot);
        }

        private static int _stateApplied;        private static int _deltaApplied;
        private static int _movedPawns;
        private static int _releasedPawns;
        private static int _parkedPawns;
        private static int _carriedPawns;
        private static int _unmatchedIds;
        private static long _lastApplyLogMs;

        /// <summary>How often the DrawPos patch actually ran. Zero means the patch is dead weight.</summary>
        private static int _drawPosHits;

        private struct Motion
        {
            public Vector3 Prev;
            public long PrevMs;
            public Vector3 Cur;
            public long CurMs;
        }
    }
}
