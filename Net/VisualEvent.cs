using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 91 号：事件通道（方案 §3 通道 B）。方向 **图主 → 看这张图的人**，走 ReliableOrdered。
    ///
    /// ---- 为什么事件不能进 90 号（状态流）----------------------------------------------------
    /// 状态流是"每 100 ms 重发当下的全部"，丢一包下一包就是补丁；事件是**不可补的**：
    /// 一颗 30 tick 前炸开的火花，重发时早就该消失了。所以两者必须分开：
    ///   · 90 号：Unreliable，全量，可自纠错；
    ///   · 91 号：ReliableOrdered，只发"发生了一次"，不重排、不去重。
    ///
    /// ---- 为什么是"出口拦"而不是"入口接"----------------------------------------------------
    /// 入口（MoteMaker 的 127 个调用点、20+ 处 SetAnimation、EffecterDef 的 10 个 Spawn 重载）
    /// 是覆盖不全的。出口（GenSpawn.Spawn / FleckSystem.CreateFleck / Effecter.Trigger /
    /// SubSoundDef.TryPlay / Pawn_DrawTracker.Notify_*）才是必经之地。审核确认其中三个抓点
    /// 拿不到值（Mote 的字段在 spawn 之后才写、Effecter 上没有 Spawn、声音不是一个出口），
    /// 对应的补偿全在 VisualHooks.cs 里写清，本文件只负责**布局与编解码**。
    ///
    /// ---- 包体布局（本文件的契约，改一个字节都要同步改 VisualRebuild）------------------------
    ///   头 15 字节
    ///     tile        i32  4   地块（**放最前面**：主机转发用 MirrorStream.RelayToViewersOf
    ///                          时按 body 前 4 字节定位收件人，和 52/53 一个口径）
    ///     version     u8   1   布局版本（= `Version` 常量，当前 3）。不等就整包丢，绝不按错的布局往下读
    ///     hostTick    i32  4   图主 TicksGame（捕获时刻）
    ///     dropped     u16  2   本帧被丢掉的条数（饱和到 65535；累计值另有日志）
    ///     tableCount  u16  2   字符串表条数
    ///     eventCount  u16  2   事件条数
    ///   字符串表  tableCount × (BinaryWriter 7bit 长度前缀 + UTF8)
    ///             每包一份，包与包不共享（理由同 90 号：任何一个包都要能单独解开）
    ///   事件      eventCount × (u8 subtype + 载荷)
    ///             subtype 1（mote）的载荷尾部在 v2 追加了 `u8 flags2` + 可选块，字段表写在 WriteMote 上面。
    ///             subtype 10（projectile，射击弹丸）是 v3 新增、v4 加了 `u32 seq`，字段表写在 WriteProjectile 上面；
    ///             subtype 11（projectile.end，弹丸提前消失）是 v4 新增，字段表写在 WriteProjectileEnd 上面。
    ///
    /// ---- 单帧上限（方案 §3 结尾要求"必须设上限 + 丢弃计数"）--------------------------------
    ///   BodyBudget          = 1000 字节
    ///   MaxEventsPerFrame   = 64
    /// 数字来源：
    ///   · LiteNetLib 1.3.5 的 InitialMtu = 1024、MaxPacketSize = 1432（方案 §2 已实测）。
    ///     1000 = 1024 − 1（消息号）− 23（预留：MTU 协商期间可能收紧，以及和 90 号同口径）。
    ///     1000 是**下限口径**，不是"实测能过所以写死"：不许往上顶，不许按 1023 写死。
    ///   · 64 条是 CPU/包数闸：最省的一条事件 6 字节（Notify_Spawned），64 × 6 = 384 &lt; 1000，
    ///     所以 64 只在"事件极多"时才起作用；字节闸才是真正的限流器。两者同时生效。
    ///   · 于是单个观看者的硬上限 = 60 包/s × 1000 B = **60 KB/s/人**（只有满帧才会到）。
    ///     典型战斗帧（20~30 条）≈ 1.5~2 KB/帧。
    ///
    /// ---- 超限时丢谁（方案 §9.1 还没定，这里给暂定口径并集中在一处便于改）------------------
    /// 两条缓冲：High（声音/动作/effecter/状态维持）与 Decor（mote/fleck）。
    /// 超限时**先丢 Decor**，High 只有在 Decor 全丢光之后才开始丢。理由：装饰类丢一颗看不出来，
    /// 而"开枪没声音、挨打没抖"是能立刻被玩家发现的走样。丢了多少**逐帧上报**（头里的 dropped
    /// + 每 60 帧一行日志），不静默。
    ///
    /// ---- 明确做不到的（不是本文件能修的）--------------------------------------------------
    ///   · 原版自己就丢的一批：`GenView.ShouldSpawnMotesAt` 对非当前图直接 false（图主在看别的图时
    ///     这张图压根没生成过粒子，没有东西可转发）、`MoteCounter.Saturated`（>250 拒绝生成）、
    ///     声音的 6 道门。这些在**图主端**就已经丢了，91 号发的东西本来就是"图主真正经历的"。
    ///   · 重连补不回来：一次性事件没有历史，只能记一行 `visual lost=N`（方案 §8.1）。
    /// </summary>
    internal static class VisualEvent
    {
        internal const string Prefix = "[PeaceOrWar]";

        /// <summary>91 号。91–99 是"状态段"里的空号（WireRegistry.StateFirst=90 / StateLast=99），
        /// 本模块占 91 一个号，内部用 subtype 分（方案 §3：一个号 + subtype，不要占多个号）。</summary>
        internal const byte MsgId = Ids.VisualEvent;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>
        /// 包体布局版本。加字段就 +1。
        /// v2：**只在 Mote 载荷的尾巴上追加** `u8 flags2` + 最多四个可选块
        /// （MoteBubble 的图标身份/图标色/箭头、MoteLeaf 的 Initialize 四参）。v1 的字节顺序一个都没动。
        /// v3（S3）：新增 subtype 10（`KindProjectile`，射击弹丸）。**只加 subtype，老 subtype 的
        /// 字节一个都没动**；但版本号照样 +1，因为 v2 的接收端不认识 subtype 10 ——
        /// `VisualRebuild.ReadEvent` 的 default 分支会抛 InvalidDataException，整包的解析就断在那里。
        /// 与其"少画几颗子弹"，不如让旧端在包头就整包丢（口径统一、日志里写明原因）。
        /// v4（S3 补缺口）：**弹丸提前消失**。两处字节变化：
        ///   1) subtype 10 的载荷里加了 `u32 seq`（发射序号，配对用）→ 30 → 34 字节；
        ///   2) 新增 subtype 11（`KindProjectileEnd`，10 字节）。
        /// v3 只存在于上一轮改动里、**没有构建发布过**，所以现实里不存在 v3 对端；但按"载荷字节
        /// 变了就 +1"的既有约定照样 +1。混版本后果与 v1/v2 完全一样（见下一段），没有任何缓解：
        /// 接收端在读出第一条记录之前就整包丢 → 那块地的表现层**全空** + 一行 NoteVersionMismatch。
        ///
        /// ---- 混版本到底会怎样（这条必须写死，别再靠猜）-----------------------------------------
        /// v1 的记录里**没有长度前缀**，所以"多出几个字节"这件事无法被旧端跳过。两个方向都只能
        /// **整包丢**，在读出第一条记录之前就丢（`Handle` 里的 version 判定），因此：
        ///   · 不存在"多出的 flags2 把后续事件读错位、连锁丢包"的风险：旧端根本不会走到记录解析；
        ///   · 代价是**混版本联机时，接收端这条 tile 的表现层是完全空的**（不是少几个粒子，是全空），
        ///     只有一行限流告警（NoteVersionMismatch）说明原因。
        /// 为什么不做"flags2 按记录内 flag 判定是否出现"这种前向兼容：判定位本身也得先有个字节告诉
        /// 旧端"要读它"，鸡生蛋；除非给每条记录加长度前缀，那是重写整个通道，不是本轮该干的事。
        /// **主机转发不受版本影响**：`Handle` 里转发在 version 判定之前，body 原样转出去，
        /// 所以"v1 图主 + v2 主机 + v1 观看者"这条链仍然通（只有 v2 观看者看不到）。
        /// </summary>
        internal const byte Version = 4;

        /// <summary>WireRegistry 里的注册名（启动日志里看不到它就是没装上）。</summary>
        internal const string Label = "visual.events";

        // ---- subtype 表（改号就是改协议）----------------------------------------------------
        /// <summary>Mote 出生（帧末快照）。</summary>
        internal const byte KindMote = 1;

        /// <summary>Fleck 出生（整份 FleckCreationData）。</summary>
        internal const byte KindFleck = 2;

        /// <summary>Effecter 触发（Effecter.Trigger）。</summary>
        internal const byte KindEffecterTrigger = 3;

        /// <summary>Effecter 纳入维持表（EffecterMaintainer.AddEffecterToMaintain 三重载）。</summary>
        internal const byte KindEffecterMaintain = 4;

        /// <summary>one-shot 声音（SubSoundDef.TryPlay）。</summary>
        internal const byte KindSoundOneShot = 5;

        /// <summary>循环音（Sustainer）：alive / end 两种操作，按租约维持。</summary>
        internal const byte KindSoundSustainer = 6;

        /// <summary>人物动画（PawnRenderer.SetAnimation）。</summary>
        internal const byte KindPawnAnimation = 7;

        /// <summary>人物动作（Pawn_DrawTracker 的 6 个 Notify_*）。</summary>
        internal const byte KindPawnNotify = 8;

        /// <summary>人物身上的状态 effecter（PawnRenderer.EffectersTick 这条独立的路）。</summary>
        internal const byte KindPawnStatusEffecters = 9;

        /// <summary>射击弹丸（`Projectile.Launch` 之后的那一发）。镜像端**只画不算**：见
        /// VisualRebuild 第 9 节 —— 绝不调 `Projectile.Tick/TickInterval`（那里面有命中结算/爆炸）。</summary>
        internal const byte KindProjectile = 10;

        /// <summary>射击弹丸**提前消失**（v4 新增）。配对靠 subtype 10 里的 `seq`。
        /// 只有"没飞到 ticksToImpact 就没了"才发；正常到期不发（收端自己算得出）。</summary>
        internal const byte KindProjectileEnd = 11;

        /// <summary>头 15 字节（见类注释的布局表）。</summary>
        internal const int HeaderBytes = 4 + 1 + 4 + 2 + 2 + 2;

        /// <summary>单包 body 硬预算。见类注释的"数字来源"。</summary>
        internal const int BodyBudget = 1000;

        /// <summary>单帧最多几条事件（CPU/包数闸，字节闸在 Encode 里）。</summary>
        internal const int MaxEventsPerFrame = 64;

        /// <summary>字符串表上限。u8 索引，所以 255。</summary>
        internal const int MaxTableEntries = 255;

        /// <summary>丢弃日志的间隔（帧）。60 帧 ≈ 1 秒，够看清趋势又不刷屏。</summary>
        private const int DropLogEveryFrames = 60;

        /// <summary>只剩丢弃计数、没有事件时，最多每这么多帧发一次"空包报账"。</summary>
        private const int DropOnlyPacketEveryFrames = 30;

        /// <summary>字符串表预留：编码时给"事件里新出现的两个名字"留的余量。</summary>
        private const int TableReserve = 48;

        // ---- 事件表（供交付文档与诊断面板读）--------------------------------------------------
        internal static string KindName(byte kind)
        {
            switch (kind)
            {
                case KindMote: return "mote";
                case KindFleck: return "fleck";
                case KindEffecterTrigger: return "effecter.trigger";
                case KindEffecterMaintain: return "effecter.maintain";
                case KindSoundOneShot: return "sound.oneshot";
                case KindSoundSustainer: return "sound.sustainer";
                case KindPawnAnimation: return "pawn.animation";
                case KindPawnNotify: return "pawn.notify";
                case KindPawnStatusEffecters: return "pawn.status-effecters";
                case KindProjectile: return "projectile";
                case KindProjectileEnd: return "projectile.end";
                default: return "kind?" + kind;
            }
        }

        // =====================================================================================
        // 注册 / 生命周期
        // =====================================================================================
        private static bool _registered;

        /// <summary>
        /// 注册 91 号。**幂等**：由 VisualHooks 的每帧入口调，重复调用只做一次。
        /// 走 RegisterBytes（不是 Register）：本模块要把原始 body 原样转给这块地的观看者，
        /// 少一次 MemoryStream 包装。
        /// </summary>
        internal static void EnsureRegistered()
        {
            if (_registered)
            {
                return;
            }
            _registered = true;
            if (!WireRegistry.RegisterBytes(MsgId, Handle, Label))
            {
                // 注册失败 = 这个号永远收不到包。必须喊（WireRegistry 自己也会打一行 Error）。
                RimLog.Error(Prefix + " visual events: register msgId=" + MsgId + " FAILED; the event channel is dead");
            }
        }

        // =====================================================================================
        // 出站：每块地一个缓冲
        // =====================================================================================
        /// <summary>地号 → 本帧还没发出去的事件。只在"我在算这张图、而且真有人看"时才存在。</summary>
        private static readonly Dictionary<int, TileOutbox> Outboxes = new Dictionary<int, TileOutbox>();

        private static int _frame;
        private static int _lastDropLogFrame = -1;
        private static long _droppedTotal;
        private static int _lastDropOnlyFrame = -1000;

        /// <summary>取（必要时建）一块地的出站缓冲。tile &lt; 0 返回 null。</summary>
        internal static TileOutbox OutboxFor(int tile)
        {
            if (tile < 0)
            {
                return null;
            }
            TileOutbox box;
            if (Outboxes.TryGetValue(tile, out box))
            {
                return box;
            }
            box = new TileOutbox(tile);
            Outboxes[tile] = box;
            return box;
        }

        /// <summary>
        /// 帧末：把每块地攒下的东西编码发出去。
        /// 由 VisualHooks.FrameEnd 在"所有捕获钩子都跑完"之后调**一次**。
        /// </summary>
        internal static void FlushAll(int hostTick)
        {
            _frame++;
            if (Outboxes.Count == 0)
            {
                return;
            }
            List<int> dead = null;
            foreach (KeyValuePair<int, TileOutbox> kv in Outboxes)
            {
                TileOutbox box = kv.Value;
                int dropped = box.PendingDropped;
                bool hasEvents = box.PendingCount > 0;
                bool sendDropOnly = !hasEvents && dropped > 0 &&
                                    _frame - _lastDropOnlyFrame >= DropOnlyPacketEveryFrames;
                if (!hasEvents && !sendDropOnly)
                {
                    box.DiscardFrame();
                    continue;
                }
                if (sendDropOnly)
                {
                    _lastDropOnlyFrame = _frame;
                }
                byte[] body;
                int events;
                int droppedNow;
                bool encoded = box.Encode(hostTick, out body, out events, out droppedNow);
                int tile = kv.Key;
                if (encoded)
                {
                    box.NoteSent(events, body.Length);
                    _droppedTotal += droppedNow;
                    try
                    {
                        // 图主是主机：按 ViewersByTile 逐个单发；图主是客户端：整包交给主机转发。
                        // 这两条分支已经封在 MirrorStream.RelayBody 里（90 号同一个入口）。
                        MirrorStream.RelayBody(tile, MsgId, body, DeliveryMethod.ReliableOrdered);
                    }
                    catch (Exception e)
                    {
                        RimLog.Error(Prefix + " visual events: send tile=" + tile + " failed: " + e.Message);
                    }
                }
                else
                {
                    // 连头都放不下（表自己超预算）：整帧不发，下帧重新攒。绝不硬塞。
                    RimLog.Warning(Prefix + " visual events: tile=" + tile +
                                   " frame does not fit in " + BodyBudget + " bytes even with zero events; skipped");
                }
                box.DiscardFrame();
                if (!MapStillHere(tile))
                {
                    if (dead == null)
                    {
                        dead = new List<int>();
                    }
                    dead.Add(tile);
                }
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    Outboxes.Remove(dead[i]);
                }
            }
            MaybeLogDrops(hostTick);
        }

        /// <summary>这块地还在不在本进程里（地图被撤掉之后缓冲要回收，否则 tile→box 只增不减）。</summary>
        private static bool MapStillHere(int tile)
        {
            return MirrorStream.OwnedMapOf(tile) != null || MirrorStream.MirrorMapOf(tile) != null;
        }

        private static void MaybeLogDrops(int hostTick)
        {
            if (_lastDropLogFrame >= 0 && _frame - _lastDropLogFrame < DropLogEveryFrames)
            {
                return;
            }
            _lastDropLogFrame = _frame;
            long frameDrops = 0;
            foreach (KeyValuePair<int, TileOutbox> kv in Outboxes)
            {
                frameDrops += kv.Value.LastFrameDroppedMote + kv.Value.LastFrameDroppedFleck +
                              kv.Value.LastFrameDroppedHigh;
            }
            if (frameDrops == 0)
            {
                return;
            }
            RimLog.Warning(Prefix + " visual events: tick=" + hostTick + " dropped " + frameDrops +
                           " event(s) in the last frame (cumulative " + _droppedTotal + ")" +
                           " — decor is dropped before sound/animation/effecter (see VisualEvent.BodyBudget); " +
                           PerTileDropSummary());
        }

        private static string PerTileDropSummary()
        {
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<int, TileOutbox> kv in Outboxes)
            {
                TileOutbox box = kv.Value;
                int n = box.LastFrameDroppedMote + box.LastFrameDroppedFleck + box.LastFrameDroppedHigh;
                if (n == 0)
                {
                    continue;
                }
                if (sb.Length > 0)
                {
                    sb.Append(", ");
                }
                sb.Append("tile=").Append(kv.Key)
                  .Append(" mote=").Append(box.LastFrameDroppedMote)
                  .Append(" fleck=").Append(box.LastFrameDroppedFleck)
                  .Append(" high=").Append(box.LastFrameDroppedHigh);
            }
            return sb.Length == 0 ? "no breakdown" : sb.ToString();
        }

        /// <summary>会话关掉 / 换局时清干净：缓冲里攒的是上一局的图和上一局的地号。</summary>
        internal static void Reset()
        {
            Outboxes.Clear();
            ClearMoteExtras();
            _iconPathMemo.Clear();
            _iconPathFailed.Clear();
            _frame = 0;
            _lastDropLogFrame = -1;
            _lastDropOnlyFrame = -1000;
            _droppedTotal = 0;
        }

        internal static void LogStats()
        {
            StringBuilder sb = new StringBuilder();
            foreach (KeyValuePair<int, TileOutbox> kv in Outboxes)
            {
                if (sb.Length > 0)
                {
                    sb.Append(", ");
                }
                sb.Append('t').Append(kv.Key).Append(": pkt=").Append(kv.Value.SentPackets)
                  .Append(" ev=").Append(kv.Value.SentEvents).Append(" drop=").Append(kv.Value.DroppedTotal);
            }
            RimLog.Message(Prefix + " visual events: droppedTotal=" + _droppedTotal +
                           " tiles=[" + (sb.Length == 0 ? "<none>" : sb.ToString()) + "]");
        }

        // =====================================================================================
        // 出站缓冲
        // =====================================================================================

        /// <summary>
        /// 一块地、一帧的事件缓冲。
        ///
        /// 两条流：High（声音/动作/effecter/状态维持）与 Decor（mote/fleck）。超限先丢 Decor，
        /// Decor 丢光了才丢 High（暂定口径，见类注释）。Encode 时按 High→Decor 的顺序拼。
        ///
        /// 为什么不用"事件对象列表"：60 Hz × 每条都在战斗里分配对象，GC 会在最需要帧率的时候抖。
        /// 这里直接往 MemoryStream 写字节，失败时回滚到事件起点（_starts 记录每条的偏移）。
        /// </summary>
        internal sealed class TileOutbox
        {
            private readonly MemoryStream _high = new MemoryStream(512);
            private readonly BinaryWriter _highW;
            private readonly MemoryStream _decor = new MemoryStream(1024);
            private readonly BinaryWriter _decorW;

            private readonly int[] _highStarts = new int[MaxEventsPerFrame + 2];
            private readonly int[] _decorStarts = new int[MaxEventsPerFrame + 2];

            private readonly List<string> _table = new List<string>(24);
            private readonly Dictionary<string, int> _lookup = new Dictionary<string, int>(24, StringComparer.Ordinal);

            private int _tableBytes;
            private int _highCount;
            private int _decorCount;
            private int _pendingDroppedMote;
            private int _pendingDroppedFleck;
            private int _pendingDroppedHigh;

            private int _openPos;
            private bool _openHigh;
            private byte _openKind;

            /// <summary>自检剩余次数：只在 -peaceorwar-diag 下跑前 3 个包，之后彻底不碰热路径。</summary>
            private int _framingChecksLeft = 3;

            internal readonly int Tile;

            internal int SentPackets;
            internal int SentEvents;
            internal long SentBytes;
            internal long DroppedTotal;

            /// <summary>最近一帧的丢弃明细（日志用，DiscardFrame 里刷新）。</summary>
            internal int LastFrameDroppedMote;
            internal int LastFrameDroppedFleck;
            internal int LastFrameDroppedHigh;

            internal TileOutbox(int tile)
            {
                Tile = tile;
                _highW = new BinaryWriter(_high);
                _decorW = new BinaryWriter(_decor);
            }

            internal BinaryWriter HighWriter
            {
                get { return _highW; }
            }

            internal BinaryWriter DecorWriter
            {
                get { return _decorW; }
            }

            internal int PendingCount
            {
                get { return _highCount + _decorCount; }
            }

            internal int PendingDropped
            {
                get { return _pendingDroppedMote + _pendingDroppedFleck + _pendingDroppedHigh; }
            }

            /// <summary>
            /// 开一条事件。false = 放不下（已记进丢弃计数），调用方**必须直接返回**，不要写任何字节。
            /// reserve 传这条事件的最坏字节数（宁大勿小：多留只会让极限情况下少塞一条，不会写坏包）。
            /// </summary>
            internal bool Begin(byte kind, bool high, int reserve)
            {
                if (_highCount + _decorCount >= MaxEventsPerFrame)
                {
                    Drop(kind, high);
                    return false;
                }
                MemoryStream stream = high ? _high : _decor;
                if (HeaderBytes + _tableBytes + TableReserve + reserve + (int)stream.Length > BodyBudget)
                {
                    Drop(kind, high);
                    return false;
                }
                _openHigh = high;
                _openKind = kind;
                _openPos = (int)stream.Length;
                return true;
            }

            /// <summary>事件写完：记起点，条数 +1。</summary>
            internal void Commit()
            {
                MemoryStream stream = _openHigh ? _high : _decor;
                if (stream.Position != stream.Length)
                {
                    stream.Position = stream.Length;
                }
                if (_openHigh)
                {
                    _highStarts[_highCount] = _openPos;
                    _highCount++;
                }
                else
                {
                    _decorStarts[_decorCount] = _openPos;
                    _decorCount++;
                }
            }

            /// <summary>事件写了一半发现放不下：回滚到起点，记一次丢弃。</summary>
            internal void Abort()
            {
                MemoryStream stream = _openHigh ? _high : _decor;
                stream.SetLength(_openPos);
                stream.Position = _openPos;
                Drop(_openKind, _openHigh);
            }

            private void Drop(byte kind, bool high)
            {
                if (kind == KindMote)
                {
                    _pendingDroppedMote++;
                }
                else if (kind == KindFleck)
                {
                    _pendingDroppedFleck++;
                }
                else
                {
                    // High 那几条（声音/动作/effecter/状态维持）丢一条都是可见的走样，单独记。
                    _pendingDroppedHigh++;
                }
            }

            /// <summary>把字符串塞进本包的表，返回 u8 索引；表满返回 -1（调用方按丢弃处理）。</summary>
            internal int StringIndex(string s)
            {
                if (string.IsNullOrEmpty(s))
                {
                    return -1;
                }
                int idx;
                if (_lookup.TryGetValue(s, out idx))
                {
                    return idx;
                }
                if (_table.Count >= MaxTableEntries)
                {
                    return -1;
                }
                idx = _table.Count;
                _table.Add(s);
                _lookup[s] = idx;
                int bytes = Encoding.UTF8.GetByteCount(s);
                // BinaryWriter.Write(string) 的长度前缀是 7bit 变长：<=127 字节时正好 1 字节。
                _tableBytes += 1 + bytes + (bytes >= 128 ? 1 : 0);
                return idx;
            }

            /// <summary>
            /// 编码。失败（连头都放不下）返回 false。
            /// 超预算时**从 Decor 尾部**往前砍，砍到放得下为止；Decor 砍光了才砍 High。
            /// </summary>
            internal bool Encode(int hostTick, out byte[] body, out int events, out int droppedNow)
            {
                body = null;
                events = 0;
                droppedNow = PendingDropped;

                int highCount = _highCount;
                int decorCount = _decorCount;
                while (true)
                {
                    int total = HeaderBytes + _tableBytes + (int)_high.Length + (int)_decor.Length;
                    if (total <= BodyBudget)
                    {
                        break;
                    }
                    if (decorCount > 0)
                    {
                        decorCount--;
                        _decor.SetLength(_decorStarts[decorCount]);
                        droppedNow++;
                        _pendingDroppedHigh++;
                        continue;
                    }
                    if (highCount > 0)
                    {
                        highCount--;
                        _high.SetLength(_highStarts[highCount]);
                        droppedNow++;
                        _pendingDroppedHigh++;
                        continue;
                    }
                    // 表自己就超预算：整帧不发（下帧重新攒）。绝不硬塞。
                    return false;
                }

                int count = highCount + decorCount;
                int size = HeaderBytes + _tableBytes + (int)_high.Length + (int)_decor.Length;
                using (MemoryStream ms = new MemoryStream(size))
                {
                    using (BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8))
                    {
                        w.Write(Tile);
                        w.Write(Version);
                        w.Write(hostTick);
                        w.Write((ushort)(droppedNow > 65535 ? 65535 : droppedNow));
                        w.Write((ushort)_table.Count);
                        w.Write((ushort)count);
                        for (int i = 0; i < _table.Count; i++)
                        {
                            w.Write(_table[i]);
                        }
                        if (_high.Length > 0)
                        {
                            w.Write(_high.GetBuffer(), 0, (int)_high.Length);
                        }
                        if (_decor.Length > 0)
                        {
                            w.Write(_decor.GetBuffer(), 0, (int)_decor.Length);
                        }
                        w.Flush();
                    }
                    body = ms.ToArray();
                }
                SelfTestFraming(body, hostTick, droppedNow, count);
                events = count;
                return true;
            }

            /// <summary>
            /// 发送端自检：把自己刚编出来的 body 按**收端那份解析器**（VisualEvent.ReadHeaderRest，
            /// Handle 用的同一个函数）解一遍，再逐字段跟本端的事实（Tile / hostTick / dropped /
            /// eventCount / 整张字符串表 / 头+表的字节长度）对拍。
            ///
            /// 为什么要有这一步：头里 6 个字段只要有一处顺序或宽度跟收端不一致，收端读到的
            /// eventCount 就是随机值、第一条事件的 kind 就是随机字节（线上
            /// `unknown visual event kind 0/31/222/…` 就是这么来的：收端把 eventCount 读在了
            /// 字符串表后面）。有了这条自检，"自己发出去的包"在发出**之前**就被收端的读法验一遍，
            /// 一次就能定位，不必等对端日志。日志开关 `-peaceorwar-diag` 打开才跑，且只跑前 3 个包。
            /// </summary>
            private void SelfTestFraming(byte[] body, int hostTick, int dropped, int count)
            {
                if (!RimLog.DiagOn || _framingChecksLeft <= 0)
                {
                    return;
                }
                _framingChecksLeft--;
                try
                {
                    using (MemoryStream ms = new MemoryStream(body, false))
                    {
                        using (BinaryReader r = new BinaryReader(ms, Encoding.UTF8))
                        {
                            List<string> problems = new List<string>();
                            int tile = r.ReadInt32();
                            byte ver = r.ReadByte();
                            int tick;
                            int drop;
                            int events;
                            string[] table;
                            string bad;
                            if (ReadHeaderRest(r, out tick, out drop, out table, out events, out bad))
                            {
                                if (tile != Tile) { problems.Add("tile " + tile + "≠" + Tile); }
                                if (ver != Version) { problems.Add("version " + ver + "≠" + Version); }
                                if (tick != hostTick) { problems.Add("hostTick " + tick + "≠" + hostTick); }
                                if (drop != (dropped > 65535 ? 65535 : dropped)) { problems.Add("dropped " + drop + "≠" + dropped); }
                                if (events != count) { problems.Add("eventCount " + events + "≠" + count); }
                                if (table.Length != _table.Count)
                                {
                                    problems.Add("tableCount " + table.Length + "≠" + _table.Count);
                                }
                                int n = System.Math.Min(table.Length, _table.Count);
                                for (int i = 0; i < n; i++)
                                {
                                    if (!string.Equals(table[i], _table[i], StringComparison.Ordinal))
                                    {
                                        problems.Add("表项[" + i + "] \"" + table[i] + "\"≠\"" + _table[i] + "\"");
                                    }
                                }
                            }
                            else
                            {
                                problems.Add("头解析失败(" + bad + ")");
                            }
                            int headerEnd = (int)r.BaseStream.Position;
                            int expectEnd = HeaderBytes + _tableBytes;
                            if (headerEnd != expectEnd)
                            {
                                problems.Add("头+表=" + headerEnd + "B≠" + expectEnd + "B（包头与表的边界错位）");
                            }
                            if (problems.Count == 0)
                            {
                                RimLog.Message(Prefix + " visual events selftest: tile=" + Tile + " tick=" + hostTick +
                                               " eventCount=" + count + " table=" + _table.Count +
                                               " 头+表=" + headerEnd + "B → 与收端读法逐字段一致");
                            }
                            else
                            {
                                RimLog.Error(Prefix + " visual events selftest: tile=" + Tile + " tick=" + hostTick +
                                             " 包头与收端读法不一致（对端一定会读成随机 kind）：" +
                                             string.Join("; ", problems.ToArray()));
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    RimLog.Error(Prefix + " visual events selftest threw: " + e);
                }
            }

            internal void NoteSent(int events, int bytes)
            {
                SentPackets++;
                SentEvents += events;
                SentBytes += bytes;
            }

            /// <summary>本帧结束：清缓冲，保留累计计数。丢弃明细在这里落账（只落一次）。</summary>
            internal void DiscardFrame()
            {
                LastFrameDroppedMote = _pendingDroppedMote;
                LastFrameDroppedFleck = _pendingDroppedFleck;
                LastFrameDroppedHigh = _pendingDroppedHigh;
                DroppedTotal += _pendingDroppedMote + _pendingDroppedFleck + _pendingDroppedHigh;

                _high.SetLength(0);
                _decor.SetLength(0);
                _high.Position = 0;
                _decor.Position = 0;
                _table.Clear();
                _lookup.Clear();
                _tableBytes = 0;
                _highCount = 0;
                _decorCount = 0;
                _pendingDroppedMote = 0;
                _pendingDroppedFleck = 0;
                _pendingDroppedHigh = 0;
            }
        }

        // =====================================================================================
        // 出站：反射拿到的那几个非公开成员（失败必须有一次 Warning，不许静默）
        // =====================================================================================
        private static FieldInfo _skidField;
        private static bool _skidTried;

        /// <summary>接收端设置 `skidSpeedMultiplierPerTick` 用的字段句柄（发送/接收共用一份反射）。</summary>
        internal static FieldInfo SkidField
        {
            get
            {
                EnsureSkidReflection();
                return _skidField;
            }
        }

        private static void EnsureSkidReflection()
        {
            if (_skidTried)
            {
                return;
            }
            _skidTried = true;
            try
            {
                _skidField = typeof(Mote).GetField("skidSpeedMultiplierPerTick",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            }
            catch (Exception e)
            {
                _skidField = null;
                RimLog.Warning(Prefix + " visual events: reflect Mote.skidSpeedMultiplierPerTick failed: " + e.Message);
            }
            if (_skidField == null)
            {
                RimLog.Warning(Prefix + " visual events: Mote.skidSpeedMultiplierPerTick NOT FOUND —" +
                               " 打滑的粒子在镜像端会滑得太远（该字段按 0 发/不写回）");
            }
        }

        /// <summary>`Mote.skidSpeedMultiplierPerTick` 是 **protected 字段**，公开 API 里没有。</summary>
        private static float SkidOf(Mote m)
        {
            EnsureSkidReflection();
            if (_skidField == null)
            {
                return 0f;
            }
            try
            {
                return (float)_skidField.GetValue(m);
            }
            catch
            {
                return 0f;
            }
        }

        private static FieldInfo _dualLink2Field;
        private static bool _dualLink2Tried;

        /// <summary>`MoteDualAttached.link2` 是 **protected 字段**（link1 才是 public）。</summary>
        internal static bool TryGetLink2(MoteDualAttached dual, out MoteAttachLink link)
        {
            link = default(MoteAttachLink);
            if (dual == null)
            {
                return false;
            }
            if (!_dualLink2Tried)
            {
                _dualLink2Tried = true;
                try
                {
                    _dualLink2Field = typeof(MoteDualAttached).GetField("link2",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                }
                catch (Exception e)
                {
                    _dualLink2Field = null;
                    RimLog.Warning(Prefix + " visual events: reflect MoteDualAttached.link2 failed: " + e.Message);
                }
                if (_dualLink2Field == null)
                {
                    RimLog.Warning(Prefix + " visual events: MoteDualAttached.link2 NOT FOUND —" +
                                   " 双锚点粒子的第二个锚点不会同步（两端会画在同一个点上）");
                }
            }
            if (_dualLink2Field == null)
            {
                return false;
            }
            try
            {
                link = (MoteAttachLink)_dualLink2Field.GetValue(dual);
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static void SetLink2(MoteDualAttached dual, MoteAttachLink link)
        {
            if (dual == null || _dualLink2Field == null)
            {
                return;
            }
            try
            {
                _dualLink2Field.SetValue(dual, link);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " visual events: set MoteDualAttached.link2 failed: " + e.Message);
            }
        }

        // =====================================================================================
        // 出站：Mote 子类的补充数据（MoteBubble 的图标 / MoteLeaf 的 Initialize 四参）
        // =====================================================================================
        // 为什么这两类要"另抓一份"而不是在 WriteMote 里现读：
        //   · `RimWorld.MoteBubble`：图标**不是 def 上的贴图**。def 的 graphicData.texPath 只是气泡
        //     背景（Mote_Special.xml：Mote_Thought* → "Things/Mote/Thought"，Mote_Speech →
        //     "Things/Mote/Speech"），气泡里那张图是 `SetupMoteBubble(Texture2D icon, Pawn target,
        //     Color? iconColor)` 传进来的**运行时 Texture2D**，而且 iconColor 只塞进
        //     `iconMatPropertyBlock`（MaterialPropertyBlock 没法序列化、读回来分不清"没设"和"黑色"）。
        //     所以颜色必须在 SetupMoteBubble 那一刻抓；贴图则当场拿到手，路径离线反查（IconPathOf）。
        //   · `Verse.MoteLeaf`：startSpatialPosition/spawnDelay/front/treeHeight **全是 private**，
        //     唯一写入口是 `public void Initialize(Vector3, float, bool, float)`，就在它的 postfix 里
        //     原样抓四个参数 —— 比事后反射四个私有字段更硬（那是公开 API 的形参，改名会编译报错）。
        // ---- 为什么键是**对象本身**，而不是 thingIDNumber（这一条差点被写反，证据摆在这里）----------
        // 粒子**永远没有 id**：
        //   · `Verse.Thing.thingIDNumber` 的字段初值是 **-1**（Verse/Thing.cs:19）；
        //   · 唯一的发号点是 `Thing.PostMake() -> ThingIDMaker.GiveIDTo(this)`（Verse/Thing.cs:777-779，
        //     全库仅此一个 `GetNextThingID` 调用点），而它开头就是
        //     `if (t.def.HasThingIDNumber)`；
        //   · `ThingDef.HasThingIDNumber => category != ThingCategory.Mote`（Verse/ThingDef.cs:543），
        //     而 XML 里 `<ThingDef Name="MoteBase">` 写的就是 `<category>Mote</category>`
        //     （Data/Core/Defs/Effects/Mote_Visual.xml）。
        //   => 任何 Mote 的 thingIDNumber 活一辈子都是 **-1**。上一版按它索引，等于所有气泡/所有树叶
        //      共用同一个键（-1）：同一帧里后抓到的会把先抓到的覆盖掉，先那颗就顶着别人的图标/起点出生。
        //
        // 那能不能用默认比较器直接拿 Mote 当 key？**能，但别赌**：
        //   · `Thing.Equals` 对 Mote 直接 `return this == other`（Verse/Thing.cs:1903-1906 的
        //     `if (def.category == ThingCategory.Mote)` 分支）→ 引用相等，正是我们要的；
        //   · 但 `Thing.GetHashCode` 在 thingIDNumber == -1 时退化成 `base.GetHashCode()`（运行时身份哈希），
        //     两个都"能用"却不在同一个地方写的代码里，靠的是巧合。
        //   → 所以这里显式用引用相等比较器（RefKey），把"粒子的身份就是它的对象引用"这条写成代码。
        // 每帧末清空（ClearMoteExtras）：不清就是一直抓着已经销毁的 mote 和它的贴图。
        internal struct BubbleExtras
        {
            internal Texture2D Icon;
            internal bool HasIconColor;
            internal Color IconColor;

            /// <summary>
            /// 图标的**权威身份**（不是反查出来的）：`MoteMaker` 工厂的形参本身就是字符串时直接拿。
            ///   · `MakeThoughtBubble(pawn, iconPath, maintain)` → iconPath（ContentFinder 认的路径）
            ///   · `MakeMoodThoughtBubble(pawn, thought)`     → `thought.def.defName`
            /// 只有 `MakeInteractionBubble` / `MakeSpeechBubble` 两条只有 Texture2D、没有字符串，
            /// 才轮到 `IconPathOf` 反查（那条路现在只负责这两个出口）。
            /// </summary>
            internal string IconId;

            /// <summary>0 = ContentFinder 路径（默认）；1 = ThoughtDef.defName。</summary>
            internal byte IconIdKind;
        }

        internal struct LeafExtras
        {
            internal Vector3 StartSpatialPosition;
            internal float SpawnDelay;
            internal bool Front;
            internal float TreeHeight;
        }

        /// <summary>
        /// 只认对象引用本身：`Mote` 没有可用的 id（见上面），而默认比较器会走
        /// `Thing.GetHashCode/Equals` —— 对 Mote 恰好等价于引用比较，但那是巧合，不是契约。
        /// </summary>
        private sealed class RefKey<T> : IEqualityComparer<T> where T : class
        {
            internal static readonly RefKey<T> Instance = new RefKey<T>();

            public bool Equals(T a, T b)
            {
                return ReferenceEquals(a, b);
            }

            public int GetHashCode(T o)
            {
                return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
            }
        }

        private static readonly Dictionary<MoteBubble, BubbleExtras> _bubbleExtras =
            new Dictionary<MoteBubble, BubbleExtras>(RefKey<MoteBubble>.Instance);

        private static readonly Dictionary<MoteLeaf, LeafExtras> _leafExtras =
            new Dictionary<MoteLeaf, LeafExtras>(RefKey<MoteLeaf>.Instance);

        /// <summary>软上限：正常路径每帧末 ClearMoteExtras()；这只是"万一没清到"的止血闸。</summary>
        private const int MoteExtrasSoftLimit = 256;

        /// <summary>MoteLeaf 没走 Initialize（少见：mod 自己 new 一个）时整条不发的累计计数。</summary>
        private static long _leafWithoutInit;

        internal static void NoteBubbleExtras(MoteBubble bubble, Texture2D icon, Color? iconColor)
        {
            if (bubble == null)
            {
                return;
            }
            if (_bubbleExtras.Count >= MoteExtrasSoftLimit)
            {
                _bubbleExtras.Clear();
            }
            BubbleExtras e = default(BubbleExtras);
            e.Icon = icon;
            e.HasIconColor = iconColor.HasValue;
            e.IconColor = iconColor.HasValue ? iconColor.Value : Color.white;
            _bubbleExtras[bubble] = e;   // 键是对象引用，不是 thingIDNumber（粒子恒为 -1，见上面那段）
        }

        /// <summary>取已有记录（没有就是空记录），只负责软上限止血。写完必须自己 `_bubbleExtras[bubble] = e`。</summary>
        private static BubbleExtras TakeOrAddBubble(MoteBubble bubble)
        {
            if (_bubbleExtras.Count >= MoteExtrasSoftLimit)
            {
                _bubbleExtras.Clear();
            }
            BubbleExtras e;
            if (!_bubbleExtras.TryGetValue(bubble, out e))
            {
                e = default(BubbleExtras);
            }
            return e;
        }

        /// <summary>
        /// `MoteMaker.MakeThoughtBubble(Pawn pawn, string iconPath, bool maintain = false)` 的 postfix。
        /// **iconPath 是这个方法的形参**（反编译原文：`moteBubble.SetupMoteBubble(ContentFinder&lt;Texture2D&gt;.Get(iconPath), null)`），
        /// 所以这里是图标的**权威答案**，一条反查都不用做。
        /// 它一般在 `SetupMoteBubble` 之后跑（工厂内部先 Setup 再 Spawn），所以只补身份、不动颜色。
        /// </summary>
        internal static void NoteBubbleIconPath(MoteBubble bubble, string iconPath)
        {
            if (bubble == null || string.IsNullOrEmpty(iconPath))
            {
                return;
            }
            BubbleExtras e = TakeOrAddBubble(bubble);
            e.IconId = iconPath;
            e.IconIdKind = 0;
            _bubbleExtras[bubble] = e;
        }

        /// <summary>
        /// `MoteMaker.MakeMoodThoughtBubble(Pawn pawn, Thought thought)` 的 postfix。
        /// 反编译原文：`moteBubble2.SetupMoteBubble(thought.Icon, null)` —— 发 `thought.def.defName`，
        /// 接收端 `DefDatabase&lt;ThoughtDef&gt;.GetNamed(name).Icon` 拿同一块图，同样不用反查。
        ///
        /// 有一个例外必须分开处理：`Thought.Icon`（Verse/Thought.cs:97-109）在 `def.Icon == null` 时
        /// 退回两张**通用**符号（`baseMoodEffect >= 0` → DefaultGoodIcon，否则 DefaultBadIcon，来自
        /// `Things/Mote/ThoughtSymbol/GenericGood|GenericBad`），而接收端不知道 `CurStageIndex`，
        /// 光有 defName 还原不出来 —— 这种情况直接发那两条字面路径（走 ContentFinder 那条，kind=0）。
        /// </summary>
        internal static void NoteBubbleThoughtIcon(MoteBubble bubble, Thought thought)
        {
            if (bubble == null || thought == null || thought.def == null)
            {
                return;
            }
            BubbleExtras e = TakeOrAddBubble(bubble);
            Texture2D defIcon = thought.def.Icon;
            if (defIcon != null)
            {
                e.IconId = thought.def.defName;
                e.IconIdKind = 1;
                if (e.Icon == null)
                {
                    e.Icon = defIcon;
                }
            }
            else
            {
                bool good;
                try
                {
                    good = thought.CurStage != null && thought.CurStage.baseMoodEffect >= 0f;
                }
                catch
                {
                    good = true;
                }
                e.IconId = good ? "Things/Mote/ThoughtSymbol/GenericGood"
                                : "Things/Mote/ThoughtSymbol/GenericBad";
                e.IconIdKind = 0;
                if (e.Icon == null)
                {
                    try
                    {
                        e.Icon = ContentFinder<Texture2D>.Get(e.IconId, false);
                    }
                    catch
                    {
                    }
                }
            }
            _bubbleExtras[bubble] = e;
        }

        internal static void NoteLeafExtras(MoteLeaf leaf, Vector3 start, float spawnDelay, bool front, float treeHeight)
        {
            if (leaf == null)
            {
                return;
            }
            if (_leafExtras.Count >= MoteExtrasSoftLimit)
            {
                _leafExtras.Clear();
            }
            LeafExtras e = default(LeafExtras);
            e.StartSpatialPosition = start;
            e.SpawnDelay = spawnDelay;
            e.Front = front;
            e.TreeHeight = treeHeight;
            _leafExtras[leaf] = e;   // 同上：键是对象引用
        }

        /// <summary>本帧的出生快照已经全部写完（VisualHooks.PendingMotesToWire 末尾调）。</summary>
        internal static void ClearMoteExtras()
        {
            _bubbleExtras.Clear();
            _leafExtras.Clear();
        }

        // ---- MoteBubble 的图标身份：Texture2D → ContentFinder 认的路径 ------------------------------
        // 1.7 的 MoteBubble **没有 iconPath 字段**（那是 1.6 之前的老印象）：`SetupMoteBubble` 收的是
        // Texture2D 本身。跨机器唯一能当身份用的字符串，就是 `ContentFinder<Texture2D>` 认的那个路径
        // （接收端 `ContentFinder<Texture2D>.Get(path)` 拿到同一张图）。
        //
        // **这条路只是兜底**：`MakeThoughtBubble` / `MakeMoodThoughtBubble` 的身份由工厂 postfix 直接
        // 拿到字符串（见 NoteBubbleIconPath / NoteBubbleThoughtIcon），一条反查都不做。只有
        // `MakeInteractionBubble` / `MakeSpeechBubble`（形参只有 Texture2D）和"mod 直接叫
        // SetupMoteBubble"这两种情形才走到这里。
        //
        // 反查分四级，**每一级都用引用相等验证**（ContentFinder(candidate) 必须返回同一块贴图，
        // 也就是接收端将来会走的那条路）：
        //   1) 各 mod 的 ModContentHolder<Texture2D>.contentList 反查（磁盘贴图 / 绝大多数 mod 贴图）
        //   2) 引擎侧源路径：本仓库跑的 Waylith 构建里 `Texture2D.CoreTexture.SourcePath` 是落盘全路径，
        //      从中截出 "Things/Mote/xxx"（反射取，取不到就永久关掉这一级 —— 原版 Unity 没有这个属性）
        //   3) 所有 def 里写过的贴图路径字符串按文件名匹配（来源见 EnsureDefIconCandidates：
        //      ThoughtDef.icon / InteractionDef.symbol / FactionDef.factionIconPath /
        //      IdeoIconDef.iconPath / AbilityDef.iconPath / AbilityDef.warmupMoteSocialSymbol
        //      + 几条反编译核实过的字面量）
        //   4) 贴图名本身就能被 ContentFinder 解析的情况
        // 宁可一条都验证不过（接收端只画气泡壳 + 箭头），也绝不发一个"在本机就解析成别的图"的路径。
        private static readonly Dictionary<int, string> _iconPathMemo = new Dictionary<int, string>();
        private static readonly HashSet<int> _iconPathFailed = new HashSet<int>();
        private static List<string> _iconPathCandidates;
        private static FieldInfo _thoughtIconField;
        private static FieldInfo _interactionSymbolField;
        private static bool _defStringReflectTried;
        private static PropertyInfo _coreTextureProp;
        private static PropertyInfo _sourcePathProp;
        private static bool _sourcePathTried;
        private static bool _sourcePathBroken;

        internal static string IconPathOf(Texture2D tex)
        {
            if (tex == null)
            {
                return null;
            }
            int key = 0;
            try
            {
                key = tex.GetInstanceID();
            }
            catch
            {
                key = 0;
            }
            if (key != 0)
            {
                string memo;
                if (_iconPathMemo.TryGetValue(key, out memo))
                {
                    return memo;
                }
                if (_iconPathFailed.Contains(key))
                {
                    return null;
                }
            }
            string path = ResolveIconPath(tex);
            if (key != 0)
            {
                if (path != null)
                {
                    _iconPathMemo[key] = path;
                }
                else
                {
                    _iconPathFailed.Add(key);
                }
            }
            if (path == null)
            {
                string name = null;
                try
                {
                    name = tex.name;
                }
                catch
                {
                }
                WarnThrottled("bubbleiconout", Prefix + " visual events: MoteBubble 图标无法定位到 ContentFinder 路径" +
                    "（tex=\"" + (name ?? "?") + "\"）：接收端只会重建气泡壳 + 箭头。这条路只服务" +
                    " MakeInteractionBubble / MakeSpeechBubble（它们的形参只有 Texture2D）和直接叫" +
                    " SetupMoteBubble 的 mod；MakeThoughtBubble / MakeMoodThoughtBubble 走工厂 postfix，" +
                    "不经过这里");
            }
            return path;
        }

        private static string ResolveIconPath(Texture2D tex)
        {
            string p = PathFromContentHolders(tex);
            if (p != null)
            {
                return p;
            }
            p = PathFromEngineSource(tex);
            if (p != null)
            {
                return p;
            }
            p = PathFromDefStrings(tex);
            if (p != null)
            {
                return p;
            }
            string name = null;
            try
            {
                name = tex.name;
            }
            catch
            {
            }
            return Verified(name, tex);
        }

        /// <summary>候选路径必须**在本机解析回同一块贴图**才算数（否则宁可不发）。</summary>
        private static string Verified(string candidate, Texture2D tex)
        {
            if (string.IsNullOrEmpty(candidate))
            {
                return null;
            }
            try
            {
                Texture2D got = ContentFinder<Texture2D>.Get(candidate, false);
                return ReferenceEquals(got, tex) ? candidate : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>第 1 级：磁盘贴图反查（contentList 的 key 就是 ContentFinder 的路径）。</summary>
        private static string PathFromContentHolders(Texture2D tex)
        {
            try
            {
                List<ModContentPack> mods = LoadedModManager.RunningModsListForReading;
                if (mods == null)
                {
                    return null;
                }
                // 与 ContentFinder 一致：后加载的 mod 覆盖先加载的。
                for (int i = mods.Count - 1; i >= 0; i--)
                {
                    ModContentPack mod = mods[i];
                    if (mod == null)
                    {
                        continue;
                    }
                    ModContentHolder<Texture2D> holder = mod.GetContentHolder<Texture2D>();
                    if (holder == null || holder.contentList == null || holder.contentList.Count == 0)
                    {
                        continue;
                    }
                    foreach (KeyValuePair<string, Texture2D> kv in holder.contentList)
                    {
                        if (!ReferenceEquals(kv.Value, tex))
                        {
                            continue;
                        }
                        // 连第 1 级也验一遍：`ContentFinder` 只在 `ModContentHolder.anyReloaded` 为真时查
                        // 持有表，不验的话存在"本机能查到 key、接收端却查不到"的窗口。
                        // 验证用的就是接收端将来会走的那条路，通不过就不发（两边一致）。
                        string ok = Verified(kv.Key, tex);
                        if (ok != null)
                        {
                            return ok;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                WarnThrottled("iconholder", Prefix + " visual events: 反查贴图路径失败（contentList）: " + e.Message);
            }
            return null;
        }

        /// <summary>
        /// 第 2 级：引擎侧源路径。Waylith 构建的 `Waylith.Rendering.Texture2D.LoadFromFile` 会写
        /// `Name = 文件名` + `SourcePath = 全路径`，而 `UnityEngine.Texture2D` 有 public `CoreTexture`
        /// 指回去。本仓库没有（也不该有）Waylith 的编译期引用，所以纯反射；任何一步不成立就永久关掉。
        /// </summary>
        private static string PathFromEngineSource(Texture2D tex)
        {
            if (_sourcePathBroken)
            {
                return null;
            }
            if (!_sourcePathTried)
            {
                _sourcePathTried = true;
                try
                {
                    _coreTextureProp = typeof(Texture2D).GetProperty("CoreTexture",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                }
                catch
                {
                    _coreTextureProp = null;
                }
                if (_coreTextureProp == null)
                {
                    // 原版 Unity 没有这个属性：这一级直接放弃，不要每帧重试。
                    _sourcePathBroken = true;
                }
            }
            if (_coreTextureProp == null)
            {
                return null;
            }
            try
            {
                object core = _coreTextureProp.GetValue(tex);
                if (core == null)
                {
                    return null;
                }
                if (_sourcePathProp == null)
                {
                    _sourcePathProp = core.GetType().GetProperty("SourcePath",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (_sourcePathProp == null)
                    {
                        _sourcePathBroken = true;
                        return null;
                    }
                }
                string full = _sourcePathProp.GetValue(core) as string;
                if (string.IsNullOrEmpty(full))
                {
                    return null;
                }
                string norm = full.Replace('\\', '/');
                const string marker = "/Textures/";
                int at = norm.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (at < 0)
                {
                    return null;
                }
                string rel = norm.Substring(at + marker.Length);
                // 资产名可能是 *.psd / *.png.dds / *.psd.dds.split 这些多段形式：一层层剥，每层都验。
                for (int k = 0; k < 3; k++)
                {
                    int dot = rel.LastIndexOf('.');
                    if (dot <= 0)
                    {
                        break;
                    }
                    rel = rel.Substring(0, dot);
                    string ok = Verified(rel, tex);
                    if (ok != null)
                    {
                        return ok;
                    }
                }
            }
            catch (Exception e)
            {
                _sourcePathBroken = true;
                WarnThrottled("iconsrc", Prefix + " visual events: 反查贴图源路径失败（这一级永久关掉）: " + e.Message);
            }
            return null;
        }

        /// <summary>
        /// 第 3 级：把所有 def 里写过的贴图路径当候选，按文件名对上再验证。
        /// 这一级服务的是**没有字符串形参**的两个出口（`MakeInteractionBubble` / `MakeSpeechBubble`）
        /// 以及"mod 直接叫 SetupMoteBubble"。候选来源见 EnsureDefIconCandidates。
        /// 只读 def 上的**字符串**，不为了建表去加载贴图（除了最后的 Verified，那本来就是接收端会走的路）。
        /// </summary>
        private static string PathFromDefStrings(Texture2D tex)
        {
            EnsureDefIconCandidates();
            if (_iconPathCandidates == null || _iconPathCandidates.Count == 0)
            {
                return null;
            }
            string name;
            try
            {
                name = tex.name;
            }
            catch
            {
                return null;
            }
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }
            for (int i = 0; i < _iconPathCandidates.Count; i++)
            {
                string cand = _iconPathCandidates[i];
                if (BaseNameOf(cand) != name)
                {
                    continue;
                }
                string ok = Verified(cand, tex);
                if (ok != null)
                {
                    return ok;
                }
            }
            return null;
        }

        private static void EnsureDefIconCandidates()
        {
            if (_iconPathCandidates != null)
            {
                return;
            }
            List<string> list = new List<string>(1024);
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            if (!_defStringReflectTried)
            {
                _defStringReflectTried = true;
                try
                {
                    _thoughtIconField = typeof(ThoughtDef).GetField("icon",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    _interactionSymbolField = typeof(InteractionDef).GetField("symbol",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                }
                catch (Exception e)
                {
                    RimLog.Warning(Prefix + " visual events: reflect ThoughtDef.icon / InteractionDef.symbol failed: " +
                                   e.Message);
                }
                if (_thoughtIconField == null || _interactionSymbolField == null)
                {
                    RimLog.Warning(Prefix + " visual events: def 贴图路径候选表不完整 (ThoughtDef.icon=" +
                                   (_thoughtIconField != null) + " InteractionDef.symbol=" +
                                   (_interactionSymbolField != null) + ")：只靠路径反查时会漏掉这些气泡图标");
                }
            }
            try
            {
                if (_thoughtIconField != null)
                {
                    List<ThoughtDef> thoughts = DefDatabase<ThoughtDef>.AllDefsListForReading;
                    for (int i = 0; i < thoughts.Count; i++)
                    {
                        if (thoughts[i] == null)
                        {
                            continue;
                        }
                        AddCandidate(list, seen, _thoughtIconField.GetValue(thoughts[i]) as string);
                    }
                }
                if (_interactionSymbolField != null)
                {
                    List<InteractionDef> interactions = DefDatabase<InteractionDef>.AllDefsListForReading;
                    for (int i = 0; i < interactions.Count; i++)
                    {
                        if (interactions[i] == null)
                        {
                            continue;
                        }
                        AddCandidate(list, seen, _interactionSymbolField.GetValue(interactions[i]) as string);
                    }
                }

                // ---- 下面全是 1.7 里 **public** 的字符串字段（反编译核实过，不用反射）----------------
                // · FactionDef.factionIconPath（RimWorld/FactionDef.cs:196）
                //   `InteractionDef.symbolSource == InitiatorFaction` 时 `GetSymbol` 返回的是
                //   `initiatorFaction.def.FactionIcon`（InteractionDef.cs:80-81）——
                //   招募/招降囚犯那类交互就是这条（Data/Core/Defs/Interactions/Interactions_Prisoner.xml）。
                // · IdeoIconDef.iconPath（RimWorld/IdeoIconDef.cs:9）
                //   `symbolSource == InitiatorIdeo` 时返回 `ideo.Icon`，而
                //   `Ideo.Icon => ContentFinder.Get(iconDef != null ? iconDef.iconPath : BaseContent.BadTexPath)`
                //   （RimWorld/Ideo.cs:125）。
                // · AbilityDef.iconPath / AbilityDef.warmupMoteSocialSymbol（RimWorld/AbilityDef.cs:121 / :37）
                //   前者被 CompAbilityEffect_ForceJob.cs:22 直接当气泡图标（那条已由工厂 postfix 权威覆盖，
                //   这里列出来是为了别的 mod 复用同一张图时也能反查到）；后者是
                //   Ability.cs:824 传给 MakeInteractionBubble 的 symbol。
                List<FactionDef> factions = DefDatabase<FactionDef>.AllDefsListForReading;
                for (int i = 0; i < factions.Count; i++)
                {
                    if (factions[i] != null)
                    {
                        AddCandidate(list, seen, factions[i].factionIconPath);
                    }
                }
                List<IdeoIconDef> ideoIcons = DefDatabase<IdeoIconDef>.AllDefsListForReading;
                for (int i = 0; i < ideoIcons.Count; i++)
                {
                    if (ideoIcons[i] != null)
                    {
                        AddCandidate(list, seen, ideoIcons[i].iconPath);
                    }
                }
                List<AbilityDef> abilities = DefDatabase<AbilityDef>.AllDefsListForReading;
                for (int i = 0; i < abilities.Count; i++)
                {
                    if (abilities[i] != null)
                    {
                        AddCandidate(list, seen, abilities[i].iconPath);
                        AddCandidate(list, seen, abilities[i].warmupMoteSocialSymbol);
                    }
                }

                // ---- 没有 def 承载的字面路径（反编译核实过，每一条都是一个真实的气泡图标来源）-------
                // · JobDriver_AcceptRole.cs:26 / JobDriver_GiveSpeech.cs:67 —— `MakeSpeechBubble` 的实参
                //   （`moteIcon = ContentFinder.Get("Things/Mote/SpeechSymbols/Speech")`，演讲/授职台词气泡）
                // · Verse/Thought.cs:21/:23 —— 心情气泡 def.Icon 为空时用的两张通用符号
                //   （Normal 分支已由 NoteBubbleThoughtIcon 直接发路径，这里补的是 mod 自己复用的情形）
                // · HediffComp_Disorientation.cs:10 `MoteTexPath` —— 迷失方向气泡
                //   （HediffDef 在 1.7 **没有** icon 字段，这个字面量是写死在 comp 里的）
                AddCandidate(list, seen, "Things/Mote/SpeechSymbols/Speech");
                AddCandidate(list, seen, "Things/Mote/ThoughtSymbol/GenericGood");
                AddCandidate(list, seen, "Things/Mote/ThoughtSymbol/GenericBad");
                AddCandidate(list, seen, "Things/Mote/Disoriented");
            }
            catch (Exception e)
            {
                WarnThrottled("iconcand", Prefix + " visual events: build def icon candidate list failed: " + e.Message);
            }
            _iconPathCandidates = list;
            RimLog.Message(Prefix + " visual events: 气泡图标候选路径表 " + list.Count +
                           " 条（ThoughtDef.icon + InteractionDef.symbol + FactionDef.factionIconPath +" +
                           " IdeoIconDef.iconPath + AbilityDef.iconPath + AbilityDef.warmupMoteSocialSymbol" +
                           " + 4 条字面量），只用于 MakeInteractionBubble/MakeSpeechBubble 这两条没有" +
                           "字符串形参的出口；MakeThoughtBubble/MakeMoodThoughtBubble 走工厂 postfix 的权威值");
        }

        /// <summary>候选表去重后追加：同一个路径在一堆 def 里重复出现时不要重复验证。</summary>
        private static void AddCandidate(List<string> list, HashSet<string> seen, string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return;
            }
            if (seen.Add(path))
            {
                list.Add(path);
            }
        }

        private static string BaseNameOf(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }
            int slash = path.LastIndexOf('/');
            string file = slash >= 0 ? path.Substring(slash + 1) : path;
            int dot = file.LastIndexOf('.');
            return dot > 0 ? file.Substring(0, dot) : file;
        }

        // =====================================================================================
        // 出站：各出口的编码
        // =====================================================================================

        // ---- 1. Mote ------------------------------------------------------------------------
        // 载荷（方案 §3 要求的那 11 项 + 子类附加）：
        //   u8 subtype | u8 defIdx | u8 flags | i32 ownerId | i32 spawnTick | i32 offsetRandom
        //   V3 exactPosition(12) | V3 linearScale(12) | f32 exactRotation | f32 rotationRate
        //   f32 yOffset | f32 skidSpeedMultiplierPerTick | f32 solidTimeOverride
        //   [V3 curvedScale 12]   flags.b0
        //   [C32 instanceColor 4] flags.b1
        //   [V3 velocity 12 + f32 airTimeLeft 4] flags.b2（MoteThrown）
        //   [u8 paused]           flags.b3
        //   [u8 textIdx + C32 textColor] flags.b4（MoteText）
        //   [link1: u8 kind + i32 thingId + i16 x + i16 z + V3 offset + u8 rotateWithTarget] flags.b5
        //   [link2: 同上]         flags.b6（MoteDualAttached）
        //   [f32 progress + f32 offsetZ + u8 alwaysShow] flags.b7（MoteProgressBar）
        // ---- v2 追加（**只追加在尾巴上**，上面的字节顺序一个都没动）---------------------------
        //   u8 flags2                                       必有
        //   [u8 iconPathIdx]                    flags2.b0   MoteBubble 图标身份（字符串表里的索引）
        //   [C32 iconColor]                     flags2.b1   SetupMoteBubble 的 iconColor（没传就不带）
        //   [i32 arrowTargetId]                 flags2.b2   MoteBubble.arrowTarget（图主原始 thingIDNumber）
        //   [V3 startSpatialPosition + f32 spawnDelay + u8 front + f32 treeHeight] flags2.b3
        //                                                   MoteLeaf.Initialize 的四个形参，接收端照调
        //   flags2.b4 = **iconPathIdx 的解释方式**（不占字节）：0 = ContentFinder 路径，
        //               1 = ThoughtDef.defName（接收端 `DefDatabase<ThoughtDef>.GetNamed` → `.Icon`）
        // 典型 MoteThrown = 1+1+1+4+4+4+12+12+4+4+4+4+4 + 12+4 = **75 字节**；
        // 带颜色/文字的飘字 ≈ 88；两个 link 都挂上 ≈ 124；进度条 +9。
        // v1 全挂满实测上限 = 142 字节，所以普通粒子按 148 预留（下面的 MoteReserve）。
        // 带 v2 尾巴的子类 = 142 + 1(flags2) + 1(iconPathIdx) + 4(iconColor) + 4(arrowTargetId)
        //                     + 21(MoteLeaf 四参) = **173**，按 180 预留（MoteSubclassReserve）。
        // **两个常量分开**：普通粒子仍走 148，不要因为子类能带尾巴就把每帧能塞的条数拖小
        // （1000 字节里 148→180 会把一般粒子的单帧条数从 6 条压到 5 条）。
        //
        // **上一轮把 MoteBubble / MoteLeaf 写成"做不到"是错的**，本轮反编译核实后已接上：
        //   · MoteBubble：图标**不是** def 上的贴图，也不是字段，而是 `SetupMoteBubble(Texture2D, Pawn,
        //     Color?)` 的形参。但它**不需要传 Material**，也不需要把贴图倒推成路径才能算数 ——
        //     四条生产者里两条本来就把身份写成了字符串：
        //       · `MakeThoughtBubble(pawn, iconPath, maintain)`  → iconPath 是形参，直接发；
        //       · `MakeMoodThoughtBubble(pawn, thought)`         → 发 `thought.def.defName`；
        //       · `MakeInteractionBubble` / `MakeSpeechBubble`   → 只有 Texture2D，才走 IconPathOf 反查
        //         （候选表见 EnsureDefIconCandidates：ThoughtDef.icon / InteractionDef.symbol /
        //           FactionDef.factionIconPath / IdeoIconDef.iconPath / AbilityDef.iconPath /
        //           AbilityDef.warmupMoteSocialSymbol + 几条反编译核实过的字面量）。
        //     接收端按同一个身份自己加载同一张图（路径 → `ContentFinder.Get`；defName → `def.Icon`），
        //     再调同一个 `SetupMoteBubble`。iconColor 也一起带（它只存在 MaterialPropertyBlock 里，
        //     读回来分不清"没设"和"黑色"，所以必须在 SetupMoteBubble 那一刻抓）。
        //   · MoteLeaf：`Initialize(Vector3, float, bool, float)` 是 **public**，四个参数原样进载荷，
        //     接收端 Spawn + ForceSpawnTick 之后照调（它内部会 TimeInterval(0) 重算位置）。
        private const int MoteReserve = 148;

        /// <summary>MoteBubble / MoteLeaf 用：v1 上限 142 + v2 尾巴上限 31。</summary>
        private const int MoteSubclassReserve = 180;

        internal static void WriteMote(int tile, Mote mote)
        {
            if (mote == null || mote.Destroyed || !mote.Spawned || mote.def == null)
            {
                return;
            }
            TileOutbox box = OutboxFor(tile);
            // 只有这两类会带 v2 尾巴，所以只有它们多预留：别让子类把普通粒子的单帧条数拖小。
            bool wantsExtras = mote is MoteBubble || mote is MoteLeaf;
            if (box == null || !box.Begin(KindMote, false, wantsExtras ? MoteSubclassReserve : MoteReserve))
            {
                return;
            }
            int defIdx = box.StringIndex(mote.def.defName);
            if (defIdx < 0)
            {
                box.Abort();
                return;
            }
            MoteThrown thrown = mote as MoteThrown;
            MoteText text = mote as MoteText;
            MoteDualAttached dual = mote as MoteDualAttached;
            MoteProgressBar progressBar = mote as MoteProgressBar;
            bool hasCurved = mote.curvedScale != Vector3.one;
            bool hasColor = mote.instanceColor != Color.white;

            bool hasLink2 = false;
            MoteAttachLink link2 = default(MoteAttachLink);
            if (dual != null)
            {
                hasLink2 = TryGetLink2(dual, out link2) && link2.Linked;
            }

            byte flags = 0;
            if (hasCurved) { flags |= 1 << 0; }
            if (hasColor) { flags |= 1 << 1; }
            if (thrown != null) { flags |= 1 << 2; }
            if (mote.paused) { flags |= 1 << 3; }
            int textIdx = -1;
            if (text != null)
            {
                if (string.IsNullOrEmpty(text.text))
                {
                    // 没有文字的 MoteText = 画不出来的东西，重建出来只会在 DrawAt 里 NRE。
                    box.Abort();
                    return;
                }
                textIdx = box.StringIndex(text.text);
                if (textIdx < 0)
                {
                    // 表满：宁可整条不发，也不要让接收端拿到一个 text 为 null 的 MoteText。
                    box.Abort();
                    return;
                }
                flags |= 1 << 4;
            }
            bool hasLink1 = mote.link1.Linked;
            if (hasLink1) { flags |= 1 << 5; }
            if (hasLink2) { flags |= 1 << 6; }
            if (progressBar != null) { flags |= 1 << 7; }

            // ---- v2：子类补充数据（必须在 Begin/Abort 之间算完，Abort 也要能回滚）-------------
            MoteBubble bubble = mote as MoteBubble;
            MoteLeaf leaf = mote as MoteLeaf;
            string iconId = null;
            byte iconIdKind = 0;
            bool hasIconColor = false;
            Color iconColor = Color.white;
            int arrowTargetId = 0;
            LeafExtras leafEx = default(LeafExtras);
            bool hasLeaf = false;
            if (bubble != null)
            {
                Texture2D icon = null;
                BubbleExtras be;
                if (_bubbleExtras.TryGetValue(bubble, out be))
                {
                    icon = be.Icon;
                    hasIconColor = be.HasIconColor;
                    iconColor = be.IconColor;
                }
                if (icon == null && bubble.iconMat != null)
                {
                    // 兜底：没经过 SetupMoteBubble 直接写 iconMat 的气泡（少见，但 mod 能干得出来）。
                    // iconMat 与 arrowTarget 都是 public 字段，帧末读到的就是图主真正在用的那份。
                    icon = bubble.iconMat.mainTexture as Texture2D;
                }
                // 身份优先级：工厂形参给的字符串（权威） >>> 贴图反查。
                // 反查只剩 `MakeInteractionBubble` / `MakeSpeechBubble` 两个出口会用到
                // （它们只有 Texture2D，没有字符串形参），mod 只叫 SetupMoteBubble 的情形也走反查。
                if (!string.IsNullOrEmpty(be.IconId))
                {
                    iconId = be.IconId;
                    iconIdKind = be.IconIdKind == 1 ? (byte)1 : (byte)0;
                }
                else
                {
                    iconId = IconPathOf(icon);
                    iconIdKind = 0;
                }
                arrowTargetId = bubble.arrowTarget != null ? bubble.arrowTarget.thingIDNumber : 0;
            }
            else if (leaf != null)
            {
                if (!_leafExtras.TryGetValue(leaf, out leafEx))
                {
                    // 没有 Initialize 记录 = 四参拿不到（不是经 MoteLeaf.Initialize 初始化的）。
                    // 少了它们接收端只能画一片躺在地上的叶子，比不画更误导 —— 整条不发，记账。
                    unchecked { _leafWithoutInit++; }
                    WarnThrottled("leafinit", Prefix + " visual events: MoteLeaf def=" + mote.def.defName +
                        " tick=" + mote.spawnTick + " 没有 Initialize 记录，四参缺失，整条不发（累计 " +
                        _leafWithoutInit + "）");
                    box.Abort();
                    return;
                }
                hasLeaf = true;
            }
            int iconIdx = -1;
            if (iconId != null)
            {
                iconIdx = box.StringIndex(iconId);
                // 表满（-1）就只发气泡壳：宁可少一张图，也不要让接收端读到一个错位的索引。
            }
            byte flags2 = 0;
            if (iconIdx >= 0) { flags2 |= 1 << 0; }
            if (iconIdx >= 0 && hasIconColor) { flags2 |= 1 << 1; }
            if (arrowTargetId != 0) { flags2 |= 1 << 2; }
            if (hasLeaf) { flags2 |= 1 << 3; }
            // b4 是 b0 那个字符串的**解释方式**（不是新字节）：置位 = 它是 ThoughtDef.defName。
            if (iconIdx >= 0 && iconIdKind == 1) { flags2 |= 1 << 4; }

            BinaryWriter w = box.DecorWriter;
            w.Write(KindMote);
            w.Write((byte)defIdx);
            w.Write(flags);
            w.Write(mote.thingIDNumber);
            w.Write(mote.spawnTick);
            w.Write(mote.offsetRandom);
            WriteVector3(w, mote.exactPosition);
            WriteVector3(w, mote.linearScale);
            w.Write(mote.exactRotation);
            w.Write(mote.rotationRate);
            w.Write(mote.yOffset);
            w.Write(SkidOf(mote));
            w.Write(mote.solidTimeOverride);
            if (hasCurved)
            {
                WriteVector3(w, mote.curvedScale);
            }
            if (hasColor)
            {
                WriteColor(w, mote.instanceColor);
            }
            if (thrown != null)
            {
                WriteVector3(w, thrown.Velocity);
                w.Write(thrown.airTimeLeft);
            }
            if (mote.paused)
            {
                w.Write((byte)1);
            }
            if (textIdx >= 0)
            {
                w.Write((byte)textIdx);
                WriteColor(w, text.textColor);
            }
            if (hasLink1)
            {
                WriteMoteLink(w, mote.link1.Target, mote.link1.GetOffset(), mote.link1.rotateWithTarget);
            }
            if (hasLink2)
            {
                WriteMoteLink(w, link2.Target, link2.GetOffset(), link2.rotateWithTarget);
            }
            if (progressBar != null)
            {
                w.Write(progressBar.progress);
                w.Write(progressBar.offsetZ);
                w.Write(progressBar.alwaysShow ? (byte)1 : (byte)0);
            }
            // ---- v2 追加块（顺序固定，接收端 VisualRebuild.BuildMote 严格照这个顺序读）-------
            w.Write(flags2);
            if ((flags2 & (1 << 0)) != 0)
            {
                w.Write((byte)iconIdx);
            }
            if ((flags2 & (1 << 1)) != 0)
            {
                WriteColor(w, iconColor);
            }
            if ((flags2 & (1 << 2)) != 0)
            {
                w.Write(arrowTargetId);
            }
            if ((flags2 & (1 << 3)) != 0)
            {
                WriteVector3(w, leafEx.StartSpatialPosition);
                w.Write(leafEx.SpawnDelay);
                w.Write(leafEx.Front ? (byte)1 : (byte)0);
                w.Write(leafEx.TreeHeight);
            }
            box.Commit();
        }

        // ---- 2. Fleck -----------------------------------------------------------------------
        // 载荷 = 整份 FleckCreationData（1.7 实际是 **17** 个字段，方案写的 15 个少了
        //   targetSize/orbitSpeed/orbitSnapStrength 这三个 1.3+ 新增的轨道参数）：
        //   u8 subtype | u8 defIdx | V3 spawnPosition | f32 rotation | f32 scale | u8 flags
        //   f32 velocityAngle | f32 velocitySpeed | f32 rotationRate
        //   [V3 exactScale 12] b0 | [C32 instanceColor 4] b1 | [V3 velocity 12] b2
        //   [f32 solidTimeOverride 4] b3 | [f32 airTimeLeft 4] b4 | [i32 ageTicksOverride 4] b5
        //   [f32 targetSize + f32 orbitSpeed + f32 orbitSnapStrength 12] b6
        //   [link: u8 kind + i32 thingId + i16 x + i16 z + i32 detachAfterTicks 13] b7
        // 典型 35 字节；全挂满 **100**。方案估的 50–60 落在区间里。
        private const int FleckReserve = 104;

        internal static void WriteFleck(Map map, FleckCreationData data)
        {
            if (map == null || data.def == null)
            {
                return;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(KindFleck, false, FleckReserve))
            {
                return;
            }
            int defIdx = box.StringIndex(data.def.defName);
            if (defIdx < 0)
            {
                box.Abort();
                return;
            }
            byte flags = 0;
            if (data.exactScale.HasValue) { flags |= 1 << 0; }
            if (data.instanceColor.HasValue) { flags |= 1 << 1; }
            if (data.velocity.HasValue) { flags |= 1 << 2; }
            if (data.solidTimeOverride.HasValue) { flags |= 1 << 3; }
            if (data.airTimeLeft.HasValue) { flags |= 1 << 4; }
            if (data.ageTicksOverride != 0) { flags |= 1 << 5; }
            if (data.targetSize != 0f || data.orbitSpeed != 0f || data.orbitSnapStrength != 0f) { flags |= 1 << 6; }
            if (data.link.Linked) { flags |= 1 << 7; }

            BinaryWriter w = box.DecorWriter;
            w.Write(KindFleck);
            w.Write((byte)defIdx);
            WriteVector3(w, data.spawnPosition);
            w.Write(data.rotation);
            w.Write(data.scale);
            w.Write(flags);
            w.Write(data.velocityAngle);
            w.Write(data.velocitySpeed);
            w.Write(data.rotationRate);
            if (data.exactScale.HasValue)
            {
                WriteVector3(w, data.exactScale.Value);
            }
            if (data.instanceColor.HasValue)
            {
                WriteColor(w, data.instanceColor.Value);
            }
            if (data.velocity.HasValue)
            {
                WriteVector3(w, data.velocity.Value);
            }
            if (data.solidTimeOverride.HasValue)
            {
                w.Write(data.solidTimeOverride.Value);
            }
            if (data.airTimeLeft.HasValue)
            {
                w.Write(data.airTimeLeft.Value);
            }
            if (data.ageTicksOverride != 0)
            {
                w.Write(data.ageTicksOverride);
            }
            if ((flags & (1 << 6)) != 0)
            {
                w.Write(data.targetSize);
                w.Write(data.orbitSpeed);
                w.Write(data.orbitSnapStrength);
            }
            if (data.link.Linked)
            {
                WriteFleckLink(w, data.link.Target, data.link.detachAfterTicks);
            }
            box.Commit();
        }

        // ---- 3/4. Effecter ------------------------------------------------------------------
        // 载荷（方案 §3 要求 scale/offset/spawnTick/ticksLeft/A/B）：
        //   u8 subtype | u8 defIdx | f32 scale | V3 offset | i32 spawnTick | i32 ticks
        //   A: u8 kind + i32 thingId + i16 x + i16 z        （9）
        //   B: 同上                                        （9）
        // = **44 字节**。trigger 用 ticks=ticksLeft，maintain 用 ticks=维持时长（同一形状，一个读法）。
        private const int EffecterReserve = 56;

        internal static void WriteEffecterTrigger(Map map, Effecter eff, TargetInfo a, TargetInfo b)
        {
            WriteEffecter(map, eff, a, b, eff != null ? eff.ticksLeft : 0, KindEffecterTrigger);
        }

        internal static void WriteEffecterMaintain(Map map, Effecter eff, TargetInfo a, TargetInfo b, int ticks)
        {
            WriteEffecter(map, eff, a, b, ticks, KindEffecterMaintain);
        }

        private static void WriteEffecter(Map map, Effecter eff, TargetInfo a, TargetInfo b, int ticks, byte kind)
        {
            if (map == null || eff == null || eff.def == null)
            {
                return;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(kind, true, EffecterReserve))
            {
                return;
            }
            int defIdx = box.StringIndex(eff.def.defName);
            if (defIdx < 0)
            {
                box.Abort();
                return;
            }
            BinaryWriter w = box.HighWriter;
            w.Write(kind);
            w.Write((byte)defIdx);
            w.Write(eff.scale);
            WriteVector3(w, eff.offset);
            w.Write(eff.spawnTick);
            w.Write(ticks);
            WriteTarget(w, a);
            WriteTarget(w, b);
            box.Commit();
        }

        // ---- 5. one-shot 声音 ---------------------------------------------------------------
        // 载荷：u8 subtype | u8 defIdx(SoundDef) | u8 subIdx | u8 subNameIdx
        //       | u8 flags(b0 onCamera) | f32 volumeFactor | f32 pitchFactor
        //       | i16 x | i16 z | i32 makerThingId                     = **21 字节**
        // 为什么要 subIdx：SubSoundDef.TryPlay 是**每个 sub-sound 一次**（一个 SoundDef 常常 2–3 条，
        // 也就是 3 层音频）。丢层 = 音量/音色变样，所以接收端要对同一个 sub-sound 走同一道门。
        // 为什么还要 subNameIdx：mod 加载顺序变了索引就会错位，名字能对上就用名字。
        private const int SoundReserve = 32;

        internal static void WriteOneShot(Map map, SoundDef def, SubSoundDef sub, SoundInfo info)
        {
            if (def == null)
            {
                return;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(KindSoundOneShot, true, SoundReserve))
            {
                return;
            }
            int defIdx = box.StringIndex(def.defName);
            if (defIdx < 0)
            {
                box.Abort();
                return;
            }
            int subIdx = -1;
            int nameIdx = -1;
            if (sub != null)
            {
                if (def.subSounds != null)
                {
                    subIdx = def.subSounds.IndexOf(sub);
                }
                nameIdx = box.StringIndex(sub.name);
            }
            bool onCamera = info.IsOnCamera;
            TargetInfo maker = onCamera ? default(TargetInfo) : info.Maker;

            BinaryWriter w = box.HighWriter;
            w.Write(KindSoundOneShot);
            w.Write((byte)defIdx);
            w.Write((byte)(subIdx < 0 || subIdx > 254 ? 255 : subIdx));
            w.Write((byte)(nameIdx < 0 || nameIdx > 254 ? 255 : nameIdx));
            w.Write(onCamera ? (byte)1 : (byte)0);
            w.Write(info.volumeFactor);
            w.Write(info.pitchFactor);
            WriteMakerCell(w, maker);
            w.Write(maker.HasThing && maker.Thing != null ? maker.Thing.thingIDNumber : 0);
            box.Commit();
        }

        // ---- 6. 循环音（Sustainer）----------------------------------------------------------
        // 载荷：u8 subtype | u8 count | count × (u8 op | u8 defIdx | u8 flags | f32 vol | f32 pitch
        //                                        | i16 x | i16 z | i32 makerThingId) = 19 每条
        // op: 0 = alive（续租），1 = end（明确停）
        // 为什么要续租：Sustainer 不会自己结束（PerTick/PerFrame 那两种维护类型要求调用方每 tick
        // 调 Maintain()）。镜像端没有那个调用方，直接重建就会变成一条永不停止的循环音。
        // 所以：图主每 SustainerAnnounceTicks 报一次"我这还响着这些"，接收端把租约续到
        // SustainerLeaseTicks；租约过期或收到 end 就 End()。
        internal const int SustainerAnnounceTicks = 60;

        /// <summary>接收端租约：3 × announce 周期，丢两包也不会误停。</summary>
        internal const int SustainerLeaseTicks = SustainerAnnounceTicks * 3;

        internal const byte SustainerAlive = 0;
        internal const byte SustainerEnd = 1;

        private const int SustainerMaxPerPacket = 8;
        private const int SustainerEntryBytes = 19;

        internal struct SustainerWire
        {
            public SoundDef Def;

            /// <summary>Op == SustainerEnd 时 Def 可能已经查不到了（图主的那个 Sustainer 已经销毁），
            /// 这时用名字；两者都有就用 Def。</summary>
            public string DefName;

            public SoundInfo Info;
            public byte Op;

            internal string Name
            {
                get { return Def != null ? Def.defName : DefName; }
            }
        }

        internal static void WriteSustainerBatch(Map map, List<SustainerWire> items)
        {
            if (map == null || items == null || items.Count == 0)
            {
                return;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            int n = items.Count;
            if (n > SustainerMaxPerPacket)
            {
                n = SustainerMaxPerPacket;
            }
            if (box == null || !box.Begin(KindSoundSustainer, true, 2 + n * SustainerEntryBytes))
            {
                return;
            }
            int[] idx = new int[n];
            for (int i = 0; i < n; i++)
            {
                idx[i] = box.StringIndex(items[i].Name);
                if (idx[i] < 0)
                {
                    box.Abort();
                    return;
                }
            }
            BinaryWriter w = box.HighWriter;
            w.Write(KindSoundSustainer);
            w.Write((byte)n);
            for (int i = 0; i < n; i++)
            {
                SoundInfo info = items[i].Info;
                bool onCamera = info.IsOnCamera;
                TargetInfo maker = onCamera ? default(TargetInfo) : info.Maker;
                w.Write(items[i].Op);
                w.Write((byte)idx[i]);
                w.Write(onCamera ? (byte)1 : (byte)0);
                w.Write(info.volumeFactor);
                w.Write(info.pitchFactor);
                WriteMakerCell(w, maker);
                w.Write(maker.HasThing && maker.Thing != null ? maker.Thing.thingIDNumber : 0);
            }
            box.Commit();
        }

        // ---- 7. 人物动画 --------------------------------------------------------------------
        // 载荷：u8 subtype | i32 pawnId | u8 defIdx(255 = 清掉动画) | i32 startTick  = **10 字节**
        private const int AnimReserve = 16;

        internal static void WriteAnimation(Map map, Pawn pawn, AnimationDef def, int startTick)
        {
            if (map == null || pawn == null)
            {
                return;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(KindPawnAnimation, true, AnimReserve))
            {
                return;
            }
            int defIdx = 255;
            if (def != null)
            {
                defIdx = box.StringIndex(def.defName);
                if (defIdx < 0 || defIdx > 254)
                {
                    box.Abort();
                    return;
                }
            }
            BinaryWriter w = box.HighWriter;
            w.Write(KindPawnAnimation);
            w.Write(pawn.thingIDNumber);
            w.Write((byte)defIdx);
            w.Write(startTick);
            box.Commit();
        }

        // ---- 8. 人物动作（6 个 Notify_*）----------------------------------------------------
        internal const byte NotifySpawned = 1;
        internal const byte NotifyWarmingCastAlongLine = 2;
        internal const byte NotifyDamageApplied = 3;
        internal const byte NotifyDamageDeflected = 4;
        internal const byte NotifyMeleeAttackOn = 5;
        internal const byte NotifyDebugAffected = 6;

        internal static string NotifyName(byte kind)
        {
            switch (kind)
            {
                case NotifySpawned: return "Notify_Spawned";
                case NotifyWarmingCastAlongLine: return "Notify_WarmingCastAlongLine";
                case NotifyDamageApplied: return "Notify_DamageApplied";
                case NotifyDamageDeflected: return "Notify_DamageDeflected";
                case NotifyMeleeAttackOn: return "Notify_MeleeAttackOn";
                case NotifyDebugAffected: return "Notify_DebugAffected";
                default: return "notify?" + kind;
            }
        }

        // 载荷：u8 subtype | u8 notifyKind | i32 pawnId | 变长
        //   WarmingCastAlongLine: i16 sx,i16 sz, i16 dx,i16 dz, i16 px,i16 pz   = 12
        //   DamageApplied/Deflected: u8 defIdx(DamageDef) + f32 amount + f32 armorPen + f32 angle
        //                            + i32 instigatorId                          = 17
        //   MeleeAttackOn: i32 targetId                                        = 4
        //   其余: 0
        private const int NotifyReserve = 36;

        internal static void WriteNotifyDamage(Map map, Pawn pawn, byte kind, DamageInfo dinfo)
        {
            if (map == null || pawn == null || dinfo.Def == null)
            {
                return;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(KindPawnNotify, true, NotifyReserve))
            {
                return;
            }
            int defIdx = box.StringIndex(dinfo.Def.defName);
            if (defIdx < 0)
            {
                box.Abort();
                return;
            }
            BinaryWriter w = box.HighWriter;
            w.Write(KindPawnNotify);
            w.Write(kind);
            w.Write(pawn.thingIDNumber);
            w.Write((byte)defIdx);
            w.Write(dinfo.Amount);
            w.Write(dinfo.ArmorPenetrationInt);
            w.Write(dinfo.Angle);
            w.Write(dinfo.Instigator != null ? dinfo.Instigator.thingIDNumber : 0);
            box.Commit();
        }

        internal static void WriteNotifyWarmingCast(Map map, Pawn pawn, ShootLine line, IntVec3 shootPos)
        {
            if (map == null || pawn == null)
            {
                return;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(KindPawnNotify, true, NotifyReserve))
            {
                return;
            }
            BinaryWriter w = box.HighWriter;
            w.Write(KindPawnNotify);
            w.Write(NotifyWarmingCastAlongLine);
            w.Write(pawn.thingIDNumber);
            WriteCell(w, line.Source);
            WriteCell(w, line.Dest);
            WriteCellInBounds(w, shootPos);
            box.Commit();
        }

        internal static void WriteNotifyThing(Map map, Pawn pawn, byte kind, Thing target)
        {
            if (map == null || pawn == null)
            {
                return;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(KindPawnNotify, true, NotifyReserve))
            {
                return;
            }
            BinaryWriter w = box.HighWriter;
            w.Write(KindPawnNotify);
            w.Write(kind);
            w.Write(pawn.thingIDNumber);
            w.Write(target != null ? target.thingIDNumber : 0);
            box.Commit();
        }

        internal static void WriteNotifyPlain(Map map, Pawn pawn, byte kind)
        {
            if (map == null || pawn == null)
            {
                return;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(KindPawnNotify, true, NotifyReserve))
            {
                return;
            }
            BinaryWriter w = box.HighWriter;
            w.Write(KindPawnNotify);
            w.Write(kind);
            w.Write(pawn.thingIDNumber);
            box.Commit();
        }

        // ---- 9. 人物身上的状态 effecter -----------------------------------------------------
        // PawnRenderer.EffectersTick 是**第三条路**：per-pawn 的 effecter 只在被加进来的那一刻
        // 触发一次，之后由 PawnStatusEffecters 自己维持（它的 pairs 是 private）。
        // 只发"这个 pawn 现在身上挂着哪些 EffecterDef"的**变化**：
        //   u8 subtype | i32 pawnId | u8 count | count × (u8 defIdx + i32 sinceTick)
        // 接收端按 maintainTicks 重新把维持表续上（见 VisualRebuild.PawnStatusEffecters）。
        private const int StatusReserve = 8 + 8 * 5;

        internal static void WriteStatusEffecters(Map map, Pawn pawn, List<EffecterDef> defs, List<int> since)
        {
            if (map == null || pawn == null || defs == null || defs.Count == 0)
            {
                return;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(KindPawnStatusEffecters, true, StatusReserve))
            {
                return;
            }
            int n = defs.Count;
            if (n > 8)
            {
                n = 8;
            }
            int[] idx = new int[n];
            for (int i = 0; i < n; i++)
            {
                idx[i] = box.StringIndex(defs[i] != null ? defs[i].defName : null);
                if (idx[i] < 0)
                {
                    // 表满：整条不发（不能写半截）。
                    box.Abort();
                    return;
                }
            }
            BinaryWriter w = box.HighWriter;
            w.Write(KindPawnStatusEffecters);
            w.Write(pawn.thingIDNumber);
            w.Write((byte)n);
            for (int i = 0; i < n; i++)
            {
                w.Write((byte)idx[i]);
                w.Write(since != null && i < since.Count ? since[i] : 0);
            }
            box.Commit();
        }

        /// <summary>
        /// 收摊：告诉接收端"这个人身上已经没有状态 effecter 了"（count=0）。
        /// 没有这一条的话，接收端只能等租约过期，最多多挂 4×announce 周期。
        /// </summary>
        internal static void WriteStatusRetract(Map map, Pawn pawn)
        {
            if (map == null || pawn == null)
            {
                return;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(KindPawnStatusEffecters, true, 8))
            {
                return;
            }
            BinaryWriter w = box.HighWriter;
            w.Write(KindPawnStatusEffecters);
            w.Write(pawn.thingIDNumber);
            w.Write((byte)0);
            box.Commit();
        }

        // ---- 10. 射击弹丸（Projectile）------------------------------------------------------
        //
        // 载荷（v4，**34 字节**）：
        //   u8  subtype (10)
        //   u8  defIdx                （字符串表里的 ThingDef.defName）
        //   u32 seq                   （**v4 新增**：这一发的身份号，subtype 11 靠它配对）
        //   f32 ox / f32 oy / f32 oz  （`Projectile.origin`，= 射击者 DrawPos 或弹丸自己 Position）
        //   f32 dx / f32 dz           （`Projectile.destination` 只发 x/z，理由见下）
        //   i32 ticks                 （`Projectile.ticksToImpact`，发射那一刻的值 = lifetime）
        //   i32 launchHostTick        （图主 TicksGame，**纯诊断**；收端一律按本地时刻做锚）
        //
        // 为什么**必须**发 origin/destination 而不是自己重算：
        //   `Projectile.Launch`（Verse/Projectile.cs:212）里
        //       destination = usedTarget.Cell.ToVector3Shifted() + Gen.RandomHorizontalVector(0.3f);
        //   `Gen.RandomHorizontalVector`（Verse/Gen.cs:13687-13690）吃两发 `Rand.Range`，是**随机落点**。
        //   收端重算拿不到同一个随机数（也不该去动本端的 Rand 流）。发上去的就是图主真正用的那一个。
        //
        // 为什么 destination 只发 x/z：那一行两项的 y 都是 0（`ToVector3Shifted` 的 y=0、
        //   `RandomHorizontalVector` 的 y 写死 0f），而 `ExactPosition` / `ExactRotation` 也一律只取
        //   `.Yto0()`（Verse/Projectile.cs:103、112）。省 4 字节，且不丢任何信息。
        //
        // 为什么 origin 的 y **要**发：`StartingTicksToImpact`（:88）是
        //       (origin - destination).magnitude / def.projectile.SpeedTilesPerTick
        //   用的是**三维** `magnitude`，而 `origin` 是 `caster.DrawPos`（Verb_LaunchProjectile.cs:110），
        //   悬空/飞行中的射击者 DrawPos.y 不为 0。不发 y 就算不出同一个分母。
        //
        // 为什么 ticks 也要发：`ticksToImpact = Mathf.CeilToInt(StartingTicksToImpact)`（:213-217，
        //   低于 1 抬到 1）—— 收端自己算要做同样的浮点运算 + 同样的 Ceil，多一处可以分歧的地方；
        //   发上去的这一个就是图主真正用的那个整数，`lifetime` 也等于它（:218）。
        //
        // 预算：走 High 流（和 effecter / 声音同一条），Decor（mote/fleck）丢光了才会轮到它。
        //   34 字节/发 + 表里一条 defName（~20 字节，同一包里同一种弹丸只出现一次）。
        private const int ProjectileReserve = 48;

        /// <summary>
        /// 写一条弹丸子事件。**返回 false = 没写进去**（预算/条数闸把它丢了、或表满）——
        /// 调用方**必须**据此不登记"这一发的身份"（否则后面那条 end 事件会指向一发从没发出去过的弹）。
        /// </summary>
        internal static bool WriteProjectile(Map map, string defName, uint seq, Vector3 origin, Vector3 destination,
                                             int ticksToImpact, int launchHostTick)
        {
            if (map == null || string.IsNullOrEmpty(defName))
            {
                return false;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(KindProjectile, true, ProjectileReserve))
            {
                return false;
            }
            int defIdx = box.StringIndex(defName);
            if (defIdx < 0 || defIdx > 254)
            {
                box.Abort();
                return false;
            }
            BinaryWriter w = box.HighWriter;
            w.Write(KindProjectile);
            w.Write((byte)defIdx);
            w.Write(seq);
            w.Write(origin.x);
            w.Write(origin.y);
            w.Write(origin.z);
            w.Write(destination.x);
            w.Write(destination.z);
            w.Write(ticksToImpact);
            w.Write(launchHostTick);
            box.Commit();
            return true;
        }

        // ---- 11. 射击弹丸提前消失（v4）-------------------------------------------------------
        //
        // 载荷（**10 字节**）：
        //   u8  subtype (11)
        //   u32 seq        （= subtype 10 里那一个；同一块地内唯一）
        //   u8  reason     （1 = 被 Destroy 掉；留给以后区分"撞墙/撞人/护盾/出界"）
        //   i32 endHostTick（图主 TicksGame，纯诊断）
        //
        // ---- 为什么需要它 ---------------------------------------------------------------
        // `Projectile.TickInterval`（Verse/Projectile.cs:238-269）里调到的
        // `CheckForFreeInterceptBetween`（:271-331）/ `CheckForFreeIntercept`（:333-414）
        // 命中墙、人、护盾（`CompProjectileInterceptor`）会当场
        // `Impact(thing)` → `Destroy()`；飞出地图边界也会当场 `Destroy()`。这些弹丸**活不到**
        // `ticksToImpact`。收端按"发射时刻 + ticksToImpact"算出来的消失时刻就会**偏晚** ——
        // 表现为"子弹明明打到墙上了还在往墙里飞"。这条事件就是让它立刻收摊。
        //
        // ---- 只发"提前"的，不发正常到期 ---------------------------------------------------
        // 判据在采集端：`Destroy` 那一刻 `Projectile.ticksToImpact` 还 > 0 ⇒ 提前消失。
        //   · 正常命中/落地：TickInterval 先 `ticksToImpact -= delta` 再到 0 → `Impact → Destroy`，
        //     此刻读到的 ticksToImpact ≤ 0 ⇒ **不发**（收端自己算得出，省字节也免歧义）。
        //   · 落地待爆（`Projectile_Explosive` 且 `explosionDelay > 0`）：`landed = true` 后
        //     `ticksToImpact` 冻结在 ≤ 0 → 稍后 `Explode → Destroy` 时仍是 ≤ 0 ⇒ **不发**。
        //   · 中途被拦 / 被 Destroy：> 0 ⇒ **发**。
        //   · 飞出地图边界：TickInterval 里那一段先把 delta **加回去**再 `Destroy()`
        //     （`ticksToImpact += delta;`，:250）⇒ 读到的仍是 > 0 ⇒ **发**（正确）。
        // 收端也做了幂等：配不上号的 end 一律忽略（发射被预算丢掉、或这条 end 重复到达都不会出错）。
        //
        // ---- 顺带说一句"命中特效"为什么不用这条事件 ---------------------------------------
        // 原版 `Impact` 里 `def.projectile.landedEffecter.Spawn(...)` / `GenClamor` 这些东西，
        // 图主那边本来就会走 `Effecter.Trigger` → 91 号 subtype 3/4，镜像端早就有了。
        // 这条事件只负责"把这一发从在飞表里摘掉"。
        internal const byte ProjEndReasonDestroyed = 1;

        private const int ProjEndReserve = 20;

        /// <summary>写一条"提前消失"。false = 预算/条数闸把它丢了（收端那一发会按 ticksToImpact 飞完）。</summary>
        internal static bool WriteProjectileEnd(Map map, uint seq, byte reason, int endHostTick)
        {
            if (map == null)
            {
                return false;
            }
            int tile = TileOf(map);
            TileOutbox box = OutboxFor(tile);
            if (box == null || !box.Begin(KindProjectileEnd, true, ProjEndReserve))
            {
                return false;
            }
            BinaryWriter w = box.HighWriter;
            w.Write(KindProjectileEnd);
            w.Write(seq);
            w.Write(reason);
            w.Write(endHostTick);
            box.Commit();
            return true;
        }

        // ---- 弹丸的 protected 字段（唯一一处反射，读写两侧共用）------------------------------
        //
        // 字段名来自反编译 1.7.5028 的 Verse/Projectile.cs:14-46：
        //     protected Vector3 origin;      protected Vector3 destination;
        //     protected int ticksToImpact;   protected int lifetime;   protected bool landed;
        // 全部声明在 `Verse.Projectile` 自己身上（不是基类），所以用 typeof(Projectile) 就能取到。
        // 取不到 → `_projReflectOk = false`，**整条弹丸通道静默停用**（打一行日志），
        // 不影响 1–9 号 subtype（fail-open：宁可没有子弹，也不能因为版本改名把整包 91 号带崩）。
        private static FieldInfo _projOrigin;
        private static FieldInfo _projDestination;
        private static FieldInfo _projTicksToImpact;
        private static FieldInfo _projLifetime;
        private static FieldInfo _projLanded;
        private static bool _projReflectTried;
        private static bool _projReflectOk;

        private static bool EnsureProjectileFields()
        {
            if (_projReflectTried)
            {
                return _projReflectOk;
            }
            _projReflectTried = true;
            try
            {
                const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                _projOrigin = typeof(Projectile).GetField("origin", F);
                _projDestination = typeof(Projectile).GetField("destination", F);
                _projTicksToImpact = typeof(Projectile).GetField("ticksToImpact", F);
                _projLifetime = typeof(Projectile).GetField("lifetime", F);
                _projLanded = typeof(Projectile).GetField("landed", F);
                _projReflectOk = _projOrigin != null && _projDestination != null &&
                                 _projTicksToImpact != null && _projLifetime != null && _projLanded != null;
                if (!_projReflectOk)
                {
                    RimLog.Warning(Prefix + " visual events: Verse.Projectile 的 origin/destination/" +
                                   "ticksToImpact/lifetime/landed 有一个取不到 —— 弹丸（subtype 10）通道停用，" +
                                   "其它 subtype 不受影响。缺：" +
                                   (_projOrigin == null ? "origin " : "") +
                                   (_projDestination == null ? "destination " : "") +
                                   (_projTicksToImpact == null ? "ticksToImpact " : "") +
                                   (_projLifetime == null ? "lifetime " : "") +
                                   (_projLanded == null ? "landed " : ""));
                }
            }
            catch (Exception e)
            {
                _projReflectOk = false;
                RimLog.Warning(Prefix + " visual events: 反射 Verse.Projectile 字段失败 —— 弹丸通道停用：" +
                               e.Message);
            }
            return _projReflectOk;
        }

        /// <summary>
        /// 采集端：读出 `Launch` 跑完之后的 origin / destination / ticksToImpact。
        /// false = 反射不可用或字段值不可用（调用方直接不发这条事件）。
        /// </summary>
        internal static bool TryReadProjectileLaunch(Projectile p, out Vector3 origin, out Vector3 destination,
                                                    out int ticksToImpact)
        {
            origin = default(Vector3);
            destination = default(Vector3);
            ticksToImpact = 0;
            if (p == null || !EnsureProjectileFields())
            {
                return false;
            }
            try
            {
                origin = (Vector3)_projOrigin.GetValue(p);
                destination = (Vector3)_projDestination.GetValue(p);
                ticksToImpact = (int)_projTicksToImpact.GetValue(p);
                return true;
            }
            catch (Exception e)
            {
                WarnThrottled("projread", Prefix + " visual events: 读弹丸字段失败：" + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 采集端：弹丸**消失的那一刻**读 `ticksToImpact` —— 用来区分"提前消失"和"正常到期"。
        /// 返回 false = 反射不可用（调用方按"不发 end 事件"处理，fail-open）。
        ///
        /// 判据（反编译 Verse/Projectile.cs:238-269）：
        ///   · `> 0` ⇒ 还没飞到目的地就没了（被拦截 / 撞墙撞人 / 出界）⇒ 要发 subtype 11；
        ///   · `<= 0` ⇒ 正常到达（或落地待爆的冻结值）⇒ 不发，收端自己算得出。
        /// 出界那一路原版先把 delta 加回去再 Destroy（:250），所以读到的是加回去之后的正值。
        /// </summary>
        internal static bool TryReadProjectileRemaining(Projectile p, out int ticksToImpact)
        {
            ticksToImpact = 0;
            if (p == null || !EnsureProjectileFields())
            {
                return false;
            }
            try
            {
                ticksToImpact = (int)_projTicksToImpact.GetValue(p);
                return true;
            }
            catch (Exception e)
            {
                WarnThrottled("projremain", Prefix + " visual events: 读弹丸 ticksToImpact 失败：" + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 接收端：把**我们自己的那条纯绘制实例**的状态写成"这一帧该画成什么样"。
        /// 收端没有真弹丸（也绝不允许有：那会 tick、会结算命中、会进存档），
        /// 这些字段只被原版 `ExactPosition / ExactRotation / DrawAt`（Verse/Projectile.cs:99-116、424-447）读。
        /// 每帧每个在飞的弹丸写 5 个字段，代价可忽略（不 new 任何东西）。
        /// </summary>
        internal static bool SetProjectileVisualState(Projectile p, Vector3 origin, Vector3 destination,
                                                     int ticksToImpact, int lifetime, bool landed)
        {
            if (p == null || !EnsureProjectileFields())
            {
                return false;
            }
            try
            {
                _projOrigin.SetValue(p, origin);
                _projDestination.SetValue(p, destination);
                _projTicksToImpact.SetValue(p, ticksToImpact);
                _projLifetime.SetValue(p, lifetime);
                _projLanded.SetValue(p, landed);
                return true;
            }
            catch (Exception e)
            {
                WarnThrottled("projwrite", Prefix + " visual events: 写弹丸视觉字段失败：" + e.Message);
                return false;
            }
        }

        // =====================================================================================
        // 入站
        // =====================================================================================

        private static readonly Dictionary<string, int> _warnHits = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>接收端把"图主这帧丢了多少"记账，限流打印（同一类只喊前 3 次，之后每 200 次一次）。</summary>
        private static void NoteReceiverDropped(int tile, int hostTick, int dropped)
        {
            _receiverDroppedTotal += dropped;
            int hits;
            _warnHits.TryGetValue("hostdrop", out hits);
            hits++;
            _warnHits["hostdrop"] = hits;
            if (hits <= 3 || hits % 200 == 0)
            {
                RimLog.Warning(Prefix + " visual events: tile=" + tile + " tick=" + hostTick +
                               " host dropped " + dropped + " event(s) this frame" +
                               " (receiver seen " + hits + " such frames, " + _receiverDroppedTotal +
                               " events total)");
            }
        }

        private static long _receiverDroppedTotal;

        /// <summary>同一类失败只喊前 3 次，之后每 500 次喊一次（一帧几十条会把日志埋掉）。</summary>
        internal static void WarnThrottled(string key, string text)
        {
            int hits;
            if (!_warnHits.TryGetValue(key, out hits))
            {
                hits = 0;
            }
            hits++;
            _warnHits[key] = hits;
            if (hits <= 3 || hits % 500 == 0)
            {
                RimLog.Warning(text + " (hit " + hits + ")");
            }
        }

        private static long _versionMismatchPackets;

        /// <summary>入站逐条记账的剩余包数（-peaceorwar-diag 打开才跑，最多 3 个包，不在热路径上）。</summary>
        private static int _payloadTraceLeft = 3;

        /// <summary>
        /// 版本不符：整包丢（在第一条记录之前，绝不半途解析）。必须限流 —— 否则混版本联机时
        /// 这条每帧都来一次（60 行/秒），日志比事件还大。
        /// </summary>
        private static void NoteVersionMismatch(int tile, byte version)
        {
            unchecked { _versionMismatchPackets++; }
            WarnThrottled("ver", Prefix + " visual events: 收到 v" + version + " 包，本端是 v" + Version +
                "（tile=" + tile + "）→ 整包丢弃：v1 的记录没有长度前缀，硬解析会连锁错位，所以只能整包丢。" +
                "混版本联机时本端这条 tile 的表现层会是**空的**（不是少几个粒子），请两端统一 PeaceOrWar 版本。" +
                "累计丢 " + _versionMismatchPackets + " 包");
        }

        /// <summary>
        /// 包头在 version **之后**那 10 字节 + 字符串表的**唯一**解析实现：
        /// hostTick | dropped | tableCount | eventCount | 字符串表（见文件顶部布局契约）。
        ///
        /// 为什么必须只有一份：收端曾经把 `eventCount` 读在字符串表**后面**（写端在表前面），
        /// 于是表的第一项把 eventCount 的 u16 当成自己的 7bit 长度前缀，读指针从第一个事件开始
        /// 就已经漂了 —— 线上那些 `unknown visual event kind 0/31/222/...` 就是这么来的。
        /// 现在入站（Handle）和发送端自检（TileOutbox.SelfTestFraming）调同一个函数，
        /// 任何一侧再改顺序都会立刻在自检里报出来。
        /// </summary>
        private static bool ReadHeaderRest(BinaryReader r, out int hostTick, out int dropped,
                                           out string[] table, out int eventCount, out string bad)
        {
            hostTick = r.ReadInt32();
            dropped = r.ReadUInt16();
            int tableCount = r.ReadUInt16();
            // eventCount 在字符串表**之前**（与 Encode 的写序一致）。这一行必须在读表之前。
            eventCount = r.ReadUInt16();
            table = null;
            bad = null;
            if (tableCount > MaxTableEntries)
            {
                bad = "tableCount=" + tableCount;
                return false;
            }
            table = new string[tableCount];
            for (int i = 0; i < tableCount; i++)
            {
                table[i] = r.ReadString();
            }
            if (eventCount > MaxEventsPerFrame)
            {
                bad = "eventCount=" + eventCount;
                return false;
            }
            return true;
        }

        /// <summary>
        /// WireRegistry 交过来的原始 body（已剥掉 1 字节消息号）。
        /// 顺序：读头 → （主机）按观看名单原样转发 → （我在看这块地）逐条重建。
        /// 转发在解析之前：主机自己不看这块地时不该为它解包。
        /// </summary>
        private static void Handle(NetPeer from, byte[] body)
        {
            if (body == null || body.Length < HeaderBytes)
            {
                return;
            }
            try
            {
                using (MemoryStream ms = new MemoryStream(body, false))
                {
                    using (BinaryReader r = new BinaryReader(ms, Encoding.UTF8))
                    {
                        int tile = r.ReadInt32();
                        byte version = r.ReadByte();
                        // 转发在版本判定**之前**：body 是原样转的，主机不需要读懂它，也不该因为
                        // 自己版本新就把别人的包吃掉。这样"v1 图主 + v2 主机 + v1 观看者"仍然通。
                        if (Session.IsServer && MirrorStream.OwnedMapOf(tile) == null)
                        {
                            MirrorStream.RelayBodyToViewersOf(tile, from, MsgId, body, DeliveryMethod.ReliableOrdered);
                        }
                        if (version != Version)
                        {
                            // 整包丢（不是在记录解析里丢）：v1 记录没有长度前缀，硬解析会连锁错位。
                            NoteVersionMismatch(tile, version);
                            return;
                        }
                        Map map = MirrorStream.MirrorMapOf(tile);
                        if (map == null)
                        {
                            // 我没在看这块地：转完就走（和 90 号一个口径）。
                            return;
                        }
                        int hostTick;
                        int dropped;
                        int eventCount;
                        string[] table;
                        string bad;
                        if (!ReadHeaderRest(r, out hostTick, out dropped, out table, out eventCount, out bad))
                        {
                            RimLog.Warning(Prefix + " visual events: bad " + bad + " tile=" + tile);
                            return;
                        }
                        if (dropped > 0)
                        {
                            // 图主重帧时这条会每帧来一次，必须限流（否则日志比事件还大）。
                            NoteReceiverDropped(tile, hostTick, dropped);
                        }
                        VisualRebuild.BeginFrame(map, hostTick);
                        bool trace = RimLog.DiagOn && _payloadTraceLeft > 0;
                        if (trace)
                        {
                            _payloadTraceLeft--;
                            RimLog.Message(Prefix + " visual events trace: tile=" + tile + " tick=" + hostTick +
                                           " table=" + table.Length + " eventCount=" + eventCount +
                                           " headerEnd=" + (int)r.BaseStream.Position + "B body.Length=" + body.Length + "B");
                        }
                        for (int i = 0; i < eventCount; i++)
                        {
                            if (!trace)
                            {
                                VisualRebuild.ReadEvent(map, table, r);
                                continue;
                            }
                            // 逐条记账：读端对这条事件实际吃掉多少字节。写端编出多少、读端就吃多少，
                            // 才算两端布局一致；差一个字节都会让后面所有事件的 kind 变成随机值。
                            int before = (int)r.BaseStream.Position;
                            byte kind = body[before];
                            try
                            {
                                VisualRebuild.ReadEvent(map, table, r);
                            }
                            finally
                            {
                                RimLog.Message(Prefix + " visual events trace: #" + i + " kind=" + kind +
                                               " (" + KindName(kind) + ") bytes=" + ((int)r.BaseStream.Position - before));
                            }
                        }
                        VisualRebuild.EndFrame(map, hostTick);
                        if (trace)
                        {
                            int end = (int)r.BaseStream.Position;
                            if (end == body.Length)
                            {
                                RimLog.Message(Prefix + " visual events trace: 尾对齐 end=" + end +
                                               "B == body.Length → 本包每条载荷的字节数与写端完全一致");
                            }
                            else
                            {
                                RimLog.Error(Prefix + " visual events trace: 尾不对齐 end=" + end +
                                             "B ≠ body.Length=" + body.Length + "B（差 " + (body.Length - end) +
                                             "B）→ 载荷布局与写端不一致，后面的 kind 一定会读成随机值");
                            }
                        }
                    }
                }
            }
            catch (EndOfStreamException)
            {
                // 包被截断：外层 Dispatch 已经兜住，这里保持安静（每帧刷一行没有意义）。
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " visual events: apply failed: " + e);
            }
        }

        // =====================================================================================
        // 小工具（入站/出站共用）
        // =====================================================================================

        internal static int TileOf(Map map)
        {
            if (map == null)
            {
                return -1;
            }
            try
            {
                PlanetTile t = map.Tile;
                return t.Valid ? t.tileId : -1;
            }
            catch
            {
                return -1;
            }
        }

        internal static void WriteCell(BinaryWriter w, IntVec3 c)
        {
            w.Write((short)c.x);
            w.Write((short)c.z);
        }

        /// <summary>越界格子（ShootLine 的 dest 可能是墙外的点）夹到 i16 里，绝不写出溢出的短整型。</summary>
        private static void WriteCellInBounds(BinaryWriter w, IntVec3 c)
        {
            w.Write((short)ClampShort(c.x));
            w.Write((short)ClampShort(c.z));
        }

        private static int ClampShort(int v)
        {
            if (v > 32767) { return 32767; }
            if (v < -32768) { return -32768; }
            return v;
        }

        internal static IntVec3 ReadCell(BinaryReader r)
        {
            short x = r.ReadInt16();
            short z = r.ReadInt16();
            return new IntVec3(x, 0, z);
        }

        private static void WriteMakerCell(BinaryWriter w, TargetInfo maker)
        {
            if (maker.IsValid)
            {
                WriteCell(w, maker.HasThing && maker.Thing != null ? maker.Thing.Position : maker.Cell);
            }
            else
            {
                w.Write((short)0);
                w.Write((short)0);
            }
        }

        internal static void WriteColor(BinaryWriter w, Color c)
        {
            w.Write((byte)(Clamp01(c.r) * 255f));
            w.Write((byte)(Clamp01(c.g) * 255f));
            w.Write((byte)(Clamp01(c.b) * 255f));
            w.Write((byte)(Clamp01(c.a) * 255f));
        }

        private static float Clamp01(float v)
        {
            if (v < 0f) { return 0f; }
            if (v > 1f) { return 1f; }
            return v;
        }

        internal static Color ReadColor(BinaryReader r)
        {
            byte rr = r.ReadByte();
            byte gg = r.ReadByte();
            byte bb = r.ReadByte();
            byte aa = r.ReadByte();
            return new Color(rr / 255f, gg / 255f, bb / 255f, aa / 255f);
        }

        /// <summary>
        /// Mote 的锚点写成 18 字节：TargetInfo(9) + offset(12) + rotateWithTarget(1)。
        /// thing 那条**同时**写格子：接收端可能已经把它销毁了，要能退化到格子（不许抛）。
        /// </summary>
        private static void WriteMoteLink(BinaryWriter w, TargetInfo target, Vector3 offset, bool rotateWithTarget)
        {
            WriteTarget(w, target);
            WriteVector3(w, offset);
            w.Write(rotateWithTarget ? (byte)1 : (byte)0);
        }

        /// <summary>Fleck 的锚点写成 13 字节：TargetInfo(9) + detachAfterTicks(4)（FleckAttachLink 没有 offset）。</summary>
        private static void WriteFleckLink(BinaryWriter w, TargetInfo target, int detachAfterTicks)
        {
            WriteTarget(w, target);
            w.Write(detachAfterTicks);
        }

        /// <summary>TargetInfo 写成 9 字节：kind(0 无 / 1 有 thing / 2 只有格子) + thingId + 格子。</summary>
        private static void WriteTarget(BinaryWriter w, TargetInfo t)
        {
            if (!t.IsValid)
            {
                w.Write((byte)0);
                w.Write(0);
                w.Write((short)0);
                w.Write((short)0);
            }
            else if (t.HasThing && t.Thing != null)
            {
                w.Write((byte)1);
                w.Write(t.Thing.thingIDNumber);
                WriteCell(w, t.Thing.Position);
            }
            else
            {
                w.Write((byte)2);
                w.Write(0);
                WriteCell(w, t.Cell);
            }
        }

        /// <summary>
        /// 读 9 字节的 TargetInfo。thing 解析失败 → **退化成那一格**（方案 §4 硬要求：不许抛）。
        /// </summary>
        internal static TargetInfo ReadTarget(Map map, BinaryReader r)
        {
            byte kind = r.ReadByte();
            int thingId = r.ReadInt32();
            IntVec3 cell = ReadCell(r);
            if (kind == 1)
            {
                Thing t = VisualRebuild.ResolveThing(map, thingId);
                if (t != null && t.Spawned)
                {
                    return new TargetInfo(t);
                }
                if (cell.IsValid)
                {
                    VisualRebuild.NoteDegradedTarget();
                    return new TargetInfo(cell, map, false);
                }
                return TargetInfo.Invalid;
            }
            if (kind == 2)
            {
                return cell.IsValid ? new TargetInfo(cell, map, false) : TargetInfo.Invalid;
            }
            return TargetInfo.Invalid;
        }

        /// <summary>读 Mote 锚点的 18 字节（TargetInfo + offset + rotate）。</summary>
        internal static MoteAttachLink ReadMoteLink(Map map, BinaryReader r)
        {
            TargetInfo target = ReadTarget(map, r);
            Vector3 offset = ReadVector3(r);
            bool rotate = r.ReadByte() != 0;
            if (!target.IsValid)
            {
                return MoteAttachLink.Invalid;
            }
            return new MoteAttachLink(target, offset, rotate);
        }

        /// <summary>BinaryWriter 没有 Vector3 重载（Scribe 才有）。统一三个 float，读写必须对称。</summary>
        internal static void WriteVector3(BinaryWriter w, Vector3 v)
        {
            w.Write(v.x);
            w.Write(v.y);
            w.Write(v.z);
        }

        internal static Vector3 ReadVector3(BinaryReader r)        {
            float x = r.ReadSingle();
            float y = r.ReadSingle();
            float z = r.ReadSingle();
            return new Vector3(x, y, z);
        }

        /// <summary>flag 为真才读一个 Vector3，否则用 fallback（可选字段的读法，必须与写侧严格对称）。</summary>
        internal static Vector3 ReadVector3If(BinaryReader r, bool present, Vector3 fallback)
        {
            return present ? ReadVector3(r) : fallback;
        }

        internal static string TableAt(string[] table, int idx)
        {
            if (table == null || idx < 0 || idx >= table.Length)
            {
                return null;
            }
            return table[idx];
        }
    }
}
