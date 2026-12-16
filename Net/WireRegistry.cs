using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using LiteNetLib;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 消息号 → 处理函数的注册表。
    ///
    /// 为什么要有这一层：Session.OnPacket 是一条 78 个分支的手写 if/else 链，每加一个模块就要改
    /// Session.cs，而 Session.cs 是所有人共同的编辑热点（并行改一次就是一次冲突 + 一次静态构造函数
    /// 覆盖率事故）。79 以上的号改由各模块自己在这里注册，Session.cs 只需要在最末尾的一句
    /// else 里把没人认领的号转交过来。
    ///
    /// 刻意**不引用 Session**：本类只认 NetPeer 和二进制 body。它既不知道谁是服务端，也不知道
    /// 握手状态，于是可以在任何时序下被调用，也不会制造 Session ↔ 模块的循环依赖。
    ///
    /// ---- 三套派发合并（方案 §1 P3，2026-12-08）------------------------------------------
    /// 合并前同时存在三套派发：
    ///   1. Session.OnPacket 手写 if/else 链（1..78，加 120..122）；
    ///   2. 本类 Dispatch（挂在链尾 else 上，但 Register 全库零调用 → 90 号每包打一条
    ///      "has no registered handler"）；
    ///   3. PawnStatePacket 自己订阅的 NetManager.PacketReceived 裸钩子（PawnStatePacket.cs:181-220），
    ///      绕过前两套。
    /// 合并后一律走"手写链派发 → 链尾 else → 本表"。90 号的交接点在本文件
    /// <see cref="RegisterStateStream"/>（通用入口注册 90 也算）：注册之前 90 由谁处理，取决于
    /// <see cref="StateStreamServedByRawHook"/>（合并后 = false，即"没人处理，真丢，照实喊 dropped"），
    /// 注册之后 90 只走本表、裸钩子必须已经删掉。
    /// 于是"同一个包被两条路各处理一遍"在任何时序下都不会发生。
    /// </summary>
    public static class WireRegistry
    {
        // ---- 号段 ----------------------------------------------------------------
        // 1..78 已被 Session.cs 的手写链占用（最大到 IdPawnConfigSync = 78）。这里从 79 起算，
        // 沿用"每段预留一段连续号"的老规矩，段内自己排号，段与段之间留空，方便以后插队。

        /// <summary>世界层：星球、地图存在性、时间、势力这种"全局且低频"的东西。</summary>
        public const byte WorldFirst = 79;

        public const byte WorldLast = 89;

        /// <summary>状态包：快照/增量/冗余，高频下行状态流。</summary>
        public const byte StateFirst = 90;

        public const byte StateLast = 99;

        /// <summary>战斗：射击、受伤、瞄准目标这类必须低延迟、可以单独降级的东西。</summary>
        public const byte CombatFirst = Ids.CombatFirst;   // 值的唯一来源是 Ids.cs。

        public const byte CombatLast = Ids.CombatLast;     // 值的唯一来源是 Ids.cs。

        /// <summary>
        /// 战斗模块**实际写了 case 的**最后一个号。BattleNet.Last = 119，但 117-119 没有 case，
        /// 所以 117-119 仍然是空号（见 Describe() 的 free=）。
        ///
        /// 2026-12-10：这里原来是字面量 116，跟 Ids.cs 里同值的常量各写一遍。两个"唯一来源"
        /// 迟早会分叉，而号一分叉就是静默丢包（发的人写 116、收的人等 117）。现在改成别名，
        /// 本文件不再产出任何消息号的数值 —— 连同上面两条 CombatFirst/CombatLast 一起归 Ids.cs。
        /// </summary>
        public const byte CombatImplementedLast = Ids.CombatImplementedLast;   // 值的唯一来源是 Ids.cs。

        /// <summary>交接/领地：地图移交、进入地图、归属变更。</summary>
        public const byte HandoverFirst = 120;

        public const byte HandoverLast = 129;

        /// <summary>
        /// Session.cs 手写链的最后一位。注册到这个区间（含）以下的号永远不会被派发 ——
        /// Session 的 if/else 链会先吃掉它，注册表收不到。
        /// </summary>
        public const byte SessionOwnedLast = 78;

        /// <summary>90 号的注册名。日志里要能看到这个字符串才算交接成功。</summary>
        public const string StateStreamLabel = "state.stream";

        /// <summary>
        /// 1..78 里声明过、但既没人发也没人收（唯一一个只有接收分支、无发送点的是手写链里的 74，
        /// 它不是洞，是死号，见方案 §1 P3 与 <see cref="SessionDead"/>）。这两个洞算可用号。
        /// </summary>
        private static readonly byte[] SessionHoles = new byte[] { 21, 50 };

        /// <summary>
        /// 1..78 里**手写链真在收发**的号段（闭区间对）。只给 <see cref="Describe"/> 算"已占"用：
        /// 派发、号段判断、注册校验一个字节都不碰这张表。
        ///
        /// 为什么要它：Describe() 以前是"i &lt;= SessionOwnedLast 就 claimed"整段扫过去的，于是
        /// 死号 74 也被算成"在用"；而且以后号表里多一个洞，日志不会自己跟着变 —— 日志和号表两张皮，
        /// 读日志的人会被骗。逐个列出来以后，session.handwritten= 打出来的就是号表本身。
        ///
        /// 依据：Net/Ids.cs 顶部号表（2026-12-10 逐号核对）+ Session.cs 收包链实测
        /// （1/2 在 OnPacket 头部两个 if，3/4 在 switch，5..49 与 51..78 在链尾 default 分支；
        ///  48 = IdMapEnterRequest 见 Session.cs:1509，49 = IdTroopsLanded 见 Session.cs:1613，
        ///  21 / 50 没有任何分支 = 洞，74 只有接收分支 = 死号）。
        /// 74 落在 51..78 这一段里：它跟着段一起算"已占"（不能出现在 free= 里，会诱导别人去用），
        /// 但另外单独打一段 dead= 说明它其实没人发。
        /// </summary>
        private static readonly byte[][] SessionHandwrittenRuns =
        {
            new byte[] { 1, 20 },
            new byte[] { 22, 49 },
            new byte[] { 51, 78 },
        };

        /// <summary>
        /// 死号：号表里声明过、Session 里有接收分支，但全库没有一个发送点
        /// （74 = NetCodec.IdPawnHealth，证据 HealthSync.cs:733 的核查结论 + Ids.cs 号表第 74 行）。
        /// 它既不是可用号（放进 free= 会诱导别人去用），也不是活号（不该被当成"在用"的样板），
        /// 所以 Describe() 单独打一段 dead=74。这张表同样只给日志看。
        /// </summary>
        private static readonly byte[] SessionDead = new byte[] { 74 };

        /// <summary>
        /// 四个号段右边界：WorldLast / StateLast / CombatLast / HandoverLast（= 89 / 99 / 119 / 129）。
        /// 逐个查过，**没有一个"在用"**：
        ///   · 89 = WorldCmdIds.IdBattleZone，零发送零接收（世界层命令至今借 37 过线）；
        ///   · 99 = StateLast，除本文件的号段比较外零引用；
        ///   · 119 = BattleNet.Last，唯一代码引用是 BattleSession.Protocol.cs:216 的越界上界
        ///     （`id &lt; First || id &gt; Last` 直接 return false），没有任何包以 119 为号发或收；
        ///   · 129 = HandoverLast，除号段比较外零引用。
        /// 所以它们跟普通空号一样算 free= —— 上一版把它们从 free= 里剔掉（而 89/119 留在里面）
        /// 是判据不一致，已经改掉。
        ///
        /// 但"能用的号"不等于"能随便拿去开新功能的号"：占了 119，战斗段就没有右边界可参照了。
        /// 因此 Describe() 在 free= 之后另打一段 edges=89,99,119,129，**开新号优先用段内真正的空位，
        /// 别直接占边界**。这张表只给日志用，派发和号段判断一个字节都不碰它。
        /// </summary>
        private static readonly byte[] SegmentRightEdges =
            new byte[] { WorldLast, StateLast, CombatLast, HandoverLast };

        /// <summary>
        /// 79..83：地图状态包。号在 Messages.cs 里就有定义（79 ZoneSync / 80 BillSync /
        /// 81 ForbidSync / 82 DoorHold / 83 PlanSync），但**派发不在这张表里** ——
        /// Session.cs:1900-1965 的手写 `else if (id == NetCodec.IdXxx)` 链先吃掉了它们，
        /// 注册表永远收不到（同 <see cref="SessionOwnedLast"/> 的道理，只是号更大）。
        ///
        /// 这不影响派发，只影响 <see cref="Describe"/>：它原来只把"注册表 Handlers 里有的号"
        /// 当已占，于是 79-83 会被算进 free=，启动日志写着"这些号还能用" —— 是假的。
        /// 所以在这里显式声明一次，Describe 拿它置 claimed=true 并打一段带标签的号段。
        /// **不要去注册这五个号**：真注册了 Session 的链也先吃，注册表那条 handler 是死代码。
        /// </summary>
        private static readonly byte[] MapStateOwned = new byte[] { 79, 80, 81, 82, 83 };

        /// <summary>描述 79..83 那一段用。只给日志看，不是协议的一部分。</summary>
        private const byte MapStateFirst = 79;

        private const byte MapStateLast = 83;

        private const string MapStateLabel =
            "session.handwritten(map-state:zone/bill/forbid/doorhold/plan)";

        /// <summary>
        /// 方案 §1 P3 要求"必须出现在注册表里"的号。缺一个就会落在 Describe() 的 unregistered= 里。
        /// 90 在交接完成前不算缺口（那时它由裸钩子处理，见 StateStreamHandedOver）。
        /// </summary>
        private static readonly byte[] ExpectedInRegistry = new byte[]
        {
            StateFirst, HandoverFirst, (byte)(HandoverFirst + 1), (byte)(HandoverFirst + 2)
        };

        /// <summary>未注册的包：同一号只喊前几次，之后每 <see cref="UnregisteredEvery"/> 次喊一次。</summary>
        private const int UnregisteredFirstWarnings = 5;

        private const int UnregisteredEvery = 100;

        /// <summary>90 号在交接前由裸钩子消费：只喊 1 次，之后每 1000 次喊一次（10 Hz 下约 100 秒一行）。</summary>
        private const int RawHookFirstWarnings = 1;

        private const int RawHookEvery = 1000;

        private sealed class Entry
        {
            public byte MsgId;

            public string Label;

            /// <summary>BinaryReader 版本：body 已经剥掉 1 字节 msgId，直接可读。</summary>
            public Action<NetPeer, BinaryReader> ReaderHandler;

            /// <summary>原始字节版本：要转发原包、要 NetCodec.Read&lt;T&gt;(body) 的模块用这个，少一次 MemoryStream。</summary>
            public Action<NetPeer, byte[]> BodyHandler;

            /// <summary>只做诊断用，允许竞态丢一两个计数。</summary>
            public int Hits;
        }

        private static readonly Dictionary<byte, Entry> Handlers = new Dictionary<byte, Entry>();

        /// <summary>没人认领的包的累计次数，用来抑制刷屏（一个瞎发的对端能一秒灌几十行日志）。</summary>
        private static readonly Dictionary<byte, int> UnregisteredHits = new Dictionary<byte, int>();

        private static readonly object Gate = new object();

        /// <summary>
        /// 90 号是否已经从 PawnStatePacket.OnRawPacket 裸钩子交接给本表。
        ///
        /// false 时 <see cref="Dispatch"/> 对 90 不派发。它到底有没有被裸钩子接住，取决于
        /// <see cref="StateStreamServedByRawHook"/>。
        ///
        /// 交接 = 注册 90 成功（任何入口都算，见 RegisterCore）。
        /// **清空注册表（<see cref="Clear"/>）不会把这个标记翻回去**：钩子删掉是既成事实，
        /// 翻回去只会让 90 号变成真正的丢弃。
        /// </summary>
        private static bool StateStreamHandedOver;

        /// <summary>
        /// 90 号在注册进本表之前，是否仍由 PawnStatePacket 的裸 NetManager.PacketReceived 钩子消费。
        ///
        /// **2026-12-08 合并后 = false**：PawnStatePacket.cs 已经改成注册制，裸钩子（
        /// `net.PacketReceived += OnRawPacket` / `OnRawPacket`）整段删除。因此"90 还没注册"这段窗口里
        /// 到的包是**真丢**，日志必须照实喊 dropped，不能像合并前那样说"由裸钩子接住了，没丢"。
        ///
        /// 什么时候改回 true：只有当有人把裸钩子原样加回来（回滚 PawnStatePacket 的注册制改造）时。
        /// 代价要清楚 —— 改回 true 会把那段窗口里的真丢包伪装成"没丢"，所以这不该是"日志太吵"时的开关。
        /// </summary>
        public static bool StateStreamServedByRawHook = false;

        /// <summary>已注册的号数量。</summary>
        public static int Count
        {
            get
            {
                lock (Gate)
                {
                    return Handlers.Count;
                }
            }
        }

        /// <summary>90 号是不是已经交接给注册表了（诊断面板/日志用）。</summary>
        public static bool StateStreamRegistered
        {
            get
            {
                lock (Gate)
                {
                    return StateStreamHandedOver;
                }
            }
        }

        /// <summary>
        /// 注册一个 BinaryReader 版处理函数。
        ///
        /// 返回 false 表示**没有注册成功**，调用方应当把这个当启动期错误处理（通常是号段撞车）。
        /// 不静默覆盖、不静默接受：历史上"注册了但永远收不到包"是最难查的一类问题。
        /// </summary>
        /// <param name="msgId">消息号，必须 &gt; 78，见 <see cref="SessionOwnedLast"/>。</param>
        /// <param name="handler">处理函数；body 已经剥掉 1 字节 msgId，直接可读。</param>
        /// <param name="label">日志里显示的名字，留空则用 "msgNN"。</param>
        public static bool Register(byte msgId, Action<NetPeer, BinaryReader> handler, string label = null)
        {
            return RegisterCore(msgId, handler, null, label, false);
        }

        /// <summary>
        /// 注册一个原始字节版处理函数。要转发原包（MirrorStream.RelayBodyToViewersOf）或者用
        /// NetCodec.Read&lt;T&gt;(byte[]) 的模块用这个：本重载不会给 body 再套一层 MemoryStream。
        /// </summary>
        public static bool RegisterBytes(byte msgId, Action<NetPeer, byte[]> handler, string label = null)
        {
            return RegisterCore(msgId, null, handler, label, false);
        }

        /// <summary>
        /// 90 号的专用注册入口，也是**裸钩子的唯一交接点**。
        ///
        /// 调用前提（缺一不可，否则任务失败）：
        ///   1. PawnStatePacket.cs:181-220 的 EnsureHooked / OnRawPacket 整段已删除，
        ///      包括 OnRawPacket 里那句 `net.PacketReceived += OnRawPacket`；
        ///   2. 这个函数在**连上之后一帧内**被调到（主机和纯观看端都要调到）。
        ///      现有调用点是 PawnStateService 自己的每帧注册入口（原 EnsureHooked → EnsureRegistered）。
        ///
        /// 通用入口 <see cref="Register"/>/<see cref="RegisterBytes"/> 注册 90 也**同样算交接**
        /// （只是标签会被规范化成 state.stream 并记一行）：模块把裸钩子删掉、走注册制，这件事
        /// 从本文件看是查不出来的，所以宁可接受注册也不拒绝 —— 拒绝会让 90 变成真正的丢包。
        ///
        /// 注册成功后本表开始认 90，Dispatch 不再退回裸钩子模式；同时会打一行交接日志和一行新派发表。
        /// 换传输方式（Unreliable）**不在这里做**：交接只换派发路径，DeliveryMethod 一个字节都不动。
        /// </summary>
        public static bool RegisterStateStream(Action<NetPeer, byte[]> handler)
        {
            return RegisterCore(StateFirst, null, handler, StateStreamLabel, true);
        }

        private static bool RegisterCore(byte msgId, Action<NetPeer, BinaryReader> readerHandler,
                                         Action<NetPeer, byte[]> bodyHandler, string label,
                                         bool stateStreamHandover)
        {
            if (readerHandler == null && bodyHandler == null)
            {
                RimLog.Error(Bootstrap.Prefix + " wire register refused: msgId=" + msgId + " has a null handler");
                return false;
            }
            if (msgId <= SessionOwnedLast)
            {
                // 硬拦：Session.OnPacket 的 if/else 链在 WireRegistry.Dispatch 之前，1..78 走不到这里。
                RimLog.Error(Bootstrap.Prefix + " wire register refused: msgId=" + msgId +
                             " is inside the hand-written Session range 1.." + SessionOwnedLast +
                             "; that id can never reach the registry, pick one from 79 up");
                return false;
            }
            if (msgId == StateFirst)
            {
                // 90 号：**任何**一条注册路径都算交接（Register / RegisterBytes / RegisterStateStream）。
                //
                // 为什么不硬拦"没删裸钩子就注册"：裸钩子在 PawnStatePacket 里，本类按设计不引用它，
                // 于是"钩子还在不在"在本文件里查不出来。硬拦的代价是：模块已经改对了（删了钩子、
                // 走了注册制），却因为走的不是 RegisterStateStream 而被拒 —— 90 号会变成真正没人处理
                // 的丢包，比双派发更糟。所以改成：注册即交接 + 把不变量写进日志（下面那句 Message）。
                if (!stateStreamHandover)
                {
                    // 走的是通用注册入口：把调用方给的 label 记下来，规范标签统一成 state.stream，
                    // 保证启动日志里 90 这一行永远是 90=state.stream（方案 §1 P3 要求的形状）。
                    if (!string.IsNullOrEmpty(label) && label != StateStreamLabel)
                    {
                        RimLog.Message(Bootstrap.Prefix + " wire msgId=" + StateFirst + " registered by " +
                                       "the module as \"" + label + "\"; canonical route label is \"" +
                                       StateStreamLabel + "\"");
                    }
                    label = StateStreamLabel;
                }
                stateStreamHandover = true;
            }
            else if (msgId > HandoverLast)
            {
                // 号段外的号还能用，但说一声：多半是抄错了号，两个模块会抢。
                RimLog.Warning(Bootstrap.Prefix + " wire register: msgId=" + msgId +
                               " is outside every declared segment (world " + WorldFirst + "-" + WorldLast +
                               ", state " + StateFirst + "-" + StateLast +
                               ", combat " + CombatFirst + "-" + CombatLast +
                               ", handover " + HandoverFirst + "-" + HandoverLast + ")");
            }
            Entry entry = new Entry();
            entry.MsgId = msgId;
            entry.Label = string.IsNullOrEmpty(label) ? ("msg" + msgId) : label;
            entry.ReaderHandler = readerHandler;
            entry.BodyHandler = bodyHandler;
            lock (Gate)
            {
                Entry existing;
                if (Handlers.TryGetValue(msgId, out existing))
                {
                    // 重注册只可能是两个模块抢同一个号，或者热重载。喊出来，然后让后来的接管
                    // （热重载时"后来者赢"是唯一能自愈的语义）。
                    RimLog.Warning(Bootstrap.Prefix + " wire msgId=" + msgId + " re-registered: " +
                                   existing.Label + " -> " + entry.Label);
                }
                Handlers[msgId] = entry;
                if (stateStreamHandover)
                {
                    StateStreamHandedOver = true;
                }
            }
            if (stateStreamHandover)
            {
                RimLog.Message(Bootstrap.Prefix + " state.stream handed over to the registry: " +
                               "msgId=" + StateFirst + " now has exactly one route (the bare" +
                               " PawnStatePacket.PacketReceived hook must be deleted; delivery method" +
                               " stays Unreliable)");
                LogSummary();
            }
            return true;
        }

        /// <summary>注销。模块卸载/地图关闭时用，避免处理函数抓着一张已经不存在的图。</summary>
        public static bool Unregister(byte msgId)
        {
            lock (Gate)
            {
                return Handlers.Remove(msgId);
            }
        }

        public static bool IsRegistered(byte msgId)
        {
            lock (Gate)
            {
                return Handlers.ContainsKey(msgId);
            }
        }

        /// <summary>取注册时的名字，没有则返回 null。只给诊断面板用。</summary>
        public static string LabelOf(byte msgId)
        {
            lock (Gate)
            {
                Entry entry;
                if (!Handlers.TryGetValue(msgId, out entry))
                {
                    return null;
                }
                return entry.Label;
            }
        }

        /// <summary>
        /// 派发。返回 false 表示这个包没人处理（已记 Warning，没有静默丢弃）。
        ///
        /// 异常在这里兜住而不是留给 NetManager：外层 catch 只知道"某个包炸了"，不知道是哪个号，
        /// 这里是唯一能同时报出 msgId 和注册名的地方。
        /// </summary>
        public static bool Dispatch(byte msgId, NetPeer peer, BinaryReader body)
        {
            Entry entry;
            bool rawHookOwned;
            lock (Gate)
            {
                Handlers.TryGetValue(msgId, out entry);
                rawHookOwned = msgId == StateFirst && !StateStreamHandedOver && StateStreamServedByRawHook;
            }
            if (entry == null)
            {
                int bytes = NetFrame.Remaining(body);
                NoteUnrouted(msgId, peer, bytes, rawHookOwned);
                return false;
            }
            entry.Hits++;
            try
            {
                if (entry.ReaderHandler != null)
                {
                    entry.ReaderHandler(peer, body);
                }
                else
                {
                    entry.BodyHandler(peer, ReadRemaining(body));
                }
                return true;
            }
            catch (Exception e)
            {
                return HandlerFailed(msgId, entry, e);
            }
        }

        /// <summary>
        /// 派发（原始字节 body）。Session.OnPacket 走的就是这一条：它拿到的 body 已经剥掉 msgId。
        /// 不复制 body（MemoryStream 直接架在数组上），60 Hz 的状态流不会因此多一次分配。
        /// </summary>
        public static bool Dispatch(byte msgId, NetPeer peer, byte[] body)
        {
            byte[] payload = body ?? Array.Empty<byte>();
            Entry entry;
            bool rawHookOwned;
            lock (Gate)
            {
                Handlers.TryGetValue(msgId, out entry);
                rawHookOwned = msgId == StateFirst && !StateStreamHandedOver && StateStreamServedByRawHook;
            }
            if (entry == null)
            {
                NoteUnrouted(msgId, peer, payload.Length, rawHookOwned);
                return false;
            }
            entry.Hits++;
            try
            {
                if (entry.BodyHandler != null)
                {
                    entry.BodyHandler(peer, payload);
                }
                else
                {
                    using (MemoryStream stream = new MemoryStream(payload, false))
                    {
                        // 显式写 UTF8：BinaryReader 默认也是 UTF8，但将来若有人改默认，字符串字段会静默错位。
                        using (BinaryReader reader = new BinaryReader(stream, Encoding.UTF8))
                        {
                            entry.ReaderHandler(peer, reader);
                        }
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                return HandlerFailed(msgId, entry, e);
            }
        }

        /// <summary>空 body 的包（纯信号，比如"我回来了"）。</summary>
        public static bool Dispatch(byte msgId, NetPeer peer)
        {
            return Dispatch(msgId, peer, Array.Empty<byte>());
        }

        /// <summary>
        /// 把一个 BinaryReader 剩下的字节读成数组。给要"原样转发 / 自己按 NetCodec.Read&lt;T&gt; 解析"
        /// 的处理函数用（90 号就是这样：一边自己解析，一边要把整段 body 转给这块地的观看者）。
        /// </summary>
        public static byte[] ReadRemaining(BinaryReader reader)
        {
            if (reader == null || reader.BaseStream == null)
            {
                return Array.Empty<byte>();
            }
            long left = reader.BaseStream.Length - reader.BaseStream.Position;
            if (left <= 0L)
            {
                return Array.Empty<byte>();
            }
            return reader.ReadBytes((int)left);
        }

        private static bool HandlerFailed(byte msgId, Entry entry, Exception e)
        {
            RimLog.Error(Bootstrap.Prefix + " wire handler failed msgId=" + msgId + " (" + entry.Label + "): " + e);
            return false;
        }

        /// <summary>清空全部注册。只给测试/整局重开用：正常退出路径不该走到这里。</summary>
        public static void Clear()
        {
            lock (Gate)
            {
                Handlers.Clear();
                UnregisteredHits.Clear();
                // 刻意**不**把 StateStreamHandedOver 翻回 false：裸钩子删掉是既成事实，
                // 翻回去只会让 90 号回到"两路都不认"的状态，也就是真丢包。
            }
        }

        /// <summary>
        /// 一整条派发表，启动时打一行（<see cref="LogSummary"/>）。格式：
        /// <code>
        /// [PeaceOrWar] dispatch: 1-20,22-49,51-78=session.handwritten, dead=74,
        ///   79-83=session.handwritten(map-state:zone/bill/forbid/doorhold/plan),
        ///   100-116=combat(BattleSession.TryHandlePacket),
        ///   90=state.stream(raw-hook,unmerged), 91=visual.event(hits=0),
        ///   118=consistency.probe(hits=0),
        ///   120=handover.claim-request(hits=0), 121=..., 122=...,
        ///   free=21,50,84-89,92-99,117,119,123-129,
        ///   edges=89,99,119,129, unregistered=&lt;none&gt;
        /// </code>
        /// 三类状态一眼可分：某号在注册表里 / 某号还活在裸钩子里（raw-hook,unmerged）/
        /// 某号声明过却没人注册（unregistered=）。free= 是真正还能用的号。
        /// 另外三段只有日志才有的标记：
        ///   · <c>dead=74</c> —— 有接收分支但零发送点的死号，既不算 free 也不算在用（见 <see cref="SessionDead"/>）；
        ///   · <c>edges=89,99,119,129</c> —— 四个段右边界（World/State/Combat/Handover 的 Last）。
        ///     它们**同时出现在 free= 里**（确实是空号），这里再点一遍是提醒：能用的号 != 能随便开新功能的号，
        ///     开新号优先用段内空位，别直接占边界（见 <see cref="SegmentRightEdges"/>）。
        /// （91 / 118 也是运行时注册进去的，只是不一定都在；以实际那行为准。）
        /// </summary>
        public static string Describe()
        {
            lock (Gate)
            {
                bool[] claimed = new bool[256];
                StringBuilder sb = new StringBuilder();

                // 1..78：手写链。按 SessionHandwrittenRuns 逐个号登记，不再"整段 claimed" ——
                // 整段扫会把死号 74 也算成在用，而且以后号表多一个洞也不会反映到日志上。
                // 登记之后 claimed 只是"这个词不在 free= 里"的意思，不等于"在用"：74 就是反例，
                // 它在段内所以不 free，但下面 dead= 会明说它没人发。
                for (int r = 0; r < SessionHandwrittenRuns.Length; r++)
                {
                    byte[] run = SessionHandwrittenRuns[r];
                    for (int i = run[0]; i <= run[1]; i++)
                    {
                        claimed[i] = true;
                    }
                }
                // 洞里确实没人占：显式清一遍，免得以后有人把洞顺手写进上面那张段表，
                // 于是这个号从日志的 free= 里无声消失（那才最坑，既没人用也查不到）。
                for (int i = 0; i < SessionHoles.Length; i++)
                {
                    claimed[SessionHoles[i]] = false;
                }
                AppendRuns(sb, claimed, 1, SessionOwnedLast, true);
                sb.Append("=session.handwritten");

                // 死号单独一段：74 现在 claimed=true（不在 free= 里），但"不在 free"不等于"在用"。
                // 少这一行，后人会照着 74 的样子再开一个"只有接收分支"的号，然后对着这条日志发呆。
                sb.Append(", dead=");
                for (int i = 0; i < SessionDead.Length; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }
                    sb.Append(SessionDead[i]);
                }

                // 79..83：地图状态包（Zone/Bill/Forbid/DoorHold/Plan）。号在 Messages.cs 里定义，
                // 派发在 Session.cs:1900-1965 的手写链里，注册表收不到 —— 所以必须在这里显式占位，
                // 否则它们会掉进下面 free= 那一段，日志就会说"这几个号还能用"（假话）。
                for (int i = 0; i < MapStateOwned.Length; i++)
                {
                    claimed[MapStateOwned[i]] = true;
                }
                sb.Append(", ");
                AppendRuns(sb, claimed, MapStateFirst, MapStateLast, true);
                sb.Append('=').Append(MapStateLabel);

                // 100..116：战斗模块自己的派发器（Session.cs default 分支最前面那句
                // BattleSession.TryHandlePacket），注册表收不到，也不该收。
                for (int i = CombatFirst; i <= CombatImplementedLast; i++)
                {
                    claimed[i] = true;
                }
                sb.Append(", ").Append(CombatFirst).Append('-').Append(CombatImplementedLast)
                  .Append("=combat(BattleSession.TryHandlePacket)");

                // 90 还没注册到表里。两种情况分开写，别混：
                //   raw-hook    —— 合并前的老结构：裸钩子接住了，没丢，只是不在表里；
                //   unregistered —— 合并后（钩子已删）：这段窗口里到的包是真丢，必须照实写。
                // 排在注册表条目之前，因为它是"已声明但不在表里"的那一类，先照面。
                if (!StateStreamHandedOver)
                {
                    claimed[StateFirst] = true;
                    sb.Append(", ").Append(StateFirst).Append('=').Append(StateStreamLabel)
                      .Append(StateStreamServedByRawHook ? "(raw-hook,unmerged)" : "(unregistered,merge pending)");
                }

                // 79 以上：注册表里真有的号，逐个列出来带命中数。
                List<byte> ids = new List<byte>(Handlers.Keys);
                ids.Sort();
                for (int i = 0; i < ids.Count; i++)
                {
                    byte id = ids[i];
                    if (id <= SessionOwnedLast)
                    {
                        continue;
                    }
                    Entry entry = Handlers[id];
                    claimed[id] = true;
                    sb.Append(", ").Append(id).Append('=').Append(entry.Label)
                      .Append("(hits=").Append(entry.Hits).Append(')');
                }

                // 99 / 129 曾经在这里被置 claimed 挡在 free= 外面，而 89 / 119 留在 free= 里 ——
                // 四个同类的号段右边界两种待遇，那是判据不一致。现在一律算空号：不置 claimed，
                // 让它们跟着 free= 出来，另见下面 edges= 那一段。

                sb.Append(", free=");
                int before = sb.Length;
                AppendRuns(sb, claimed, 1, HandoverLast, false);
                if (sb.Length == before)
                {
                    sb.Append("<none>");
                }

                // 四个段右边界（89/99/119/129）已经在上面 free= 里了，这里再点一遍名字：
                // 它们确实是空号，但**不是随便能拿去开新功能的号** —— 谁占了 119，战斗段就没右边界了。
                // 开新号优先用段内真正的空位（84-88 / 92-98 / 123-128），别直接占边界。
                sb.Append(", edges=");
                for (int i = 0; i < SegmentRightEdges.Length; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }
                    sb.Append(SegmentRightEdges[i]);
                }

                sb.Append(", unregistered=");
                before = sb.Length;
                for (int i = 0; i < ExpectedInRegistry.Length; i++)
                {
                    byte id = ExpectedInRegistry[i];
                    if (Handlers.ContainsKey(id))
                    {
                        continue;
                    }
                    if (id == StateFirst && !StateStreamHandedOver)
                    {
                        // 还没交接不等于漏注册，那一段由裸钩子顶着。
                        continue;
                    }
                    if (sb.Length != before)
                    {
                        sb.Append(',');
                    }
                    sb.Append(id);
                }
                if (sb.Length == before)
                {
                    sb.Append("<none>");
                }
                return sb.ToString();
            }
        }

        /// <summary>启动时打这一行。Session 在 StartServer / Connect 里调（两处都要，主机和客户端都得看得见）。</summary>
        public static void LogSummary()
        {
            RimLog.Message(Bootstrap.Prefix + " dispatch: " + Describe());
        }

        /// <summary>
        /// 把 1..last 里 claimed[i] == want 的连续段写成 "21", "79-89", "1-20" 这种，返回写了多少段。
        /// 段与段之间用逗号分隔（第一段之前不加逗号，交给调用方）。
        /// </summary>
        private static int AppendRuns(StringBuilder sb, bool[] claimed, int first, int last, bool want)
        {
            int emitted = 0;
            int start = -1;
            for (int i = first; i <= last + 1; i++)
            {
                bool on = i <= last && claimed[i] == want;
                if (on)
                {
                    if (start < 0)
                    {
                        start = i;
                    }
                    continue;
                }
                if (start < 0)
                {
                    continue;
                }
                if (emitted > 0)
                {
                    sb.Append(',');
                }
                sb.Append(start);
                if (i - 1 > start)
                {
                    sb.Append('-').Append(i - 1);
                }
                emitted++;
                start = -1;
            }
            return emitted;
        }

        /// <summary>号段名，给日志和"这个号该归谁"的争论用。</summary>
        public static string SegmentOf(byte msgId)
        {
            if (msgId <= SessionOwnedLast)
            {
                return "session";
            }
            if (msgId >= WorldFirst && msgId <= WorldLast)
            {
                return "world";
            }
            if (msgId >= StateFirst && msgId <= StateLast)
            {
                return "state";
            }
            if (msgId >= CombatFirst && msgId <= CombatLast)
            {
                return "combat";
            }
            if (msgId >= HandoverFirst && msgId <= HandoverLast)
            {
                return "handover";
            }
            return "unassigned";
        }

        /// <summary>
        /// 没有处理函数的包。两种情况必须分开喊，否则日志会骗人：
        ///   · rawHookOwned：90 号还没交接，它由 PawnStatePacket 的裸钩子处理 —— **不丢**
        ///     （只有 <see cref="StateStreamServedByRawHook"/> 为 true 才会走到这里）；
        ///   · 其它：真没人认领 —— **丢**，这才是要查的。
        /// 两种都带"谁发的、多少字节"，并做限流（一个乱发号的对端能一秒灌几十行，把真正的错误埋掉）。
        /// </summary>
        private static void NoteUnrouted(byte msgId, NetPeer peer, int bytes, bool rawHookOwned)
        {
            int hits;
            bool shout;
            lock (Gate)
            {
                UnregisteredHits.TryGetValue(msgId, out hits);
                hits++;
                UnregisteredHits[msgId] = hits;
                shout = rawHookOwned
                    ? (hits <= RawHookFirstWarnings || hits % RawHookEvery == 0)
                    : (hits <= UnregisteredFirstWarnings || hits % UnregisteredEvery == 0);
            }
            if (!shout)
            {
                return;
            }
            string from = "<no peer>";
            if (peer != null)
            {
                from = peer.Address == null ? "<no address>" : peer.Address.ToString();
            }
            string size = bytes < 0 ? "unknown" : bytes.ToString();
            if (rawHookOwned)
            {
                RimLog.Warning(Bootstrap.Prefix + " wire msgId=" + msgId + " (" + SegmentOf(msgId) +
                               ") is handled by the bare PawnStatePacket.OnRawPacket hook, NOT by this registry" +
                               " (not dropped; merge pending) — hit " + hits + ", from " + from +
                               ", body " + size + " bytes");
                return;
            }
            // 90 号丢掉的那几条要额外说一句：它不是"没人认领"，而是"还没注册到"（PawnStateService
            // 在连上后第一帧才注册）。只喊丢包不说这句，后人会当成号段撞车去查。
            string hint = msgId == StateFirst
                ? "; the state stream registers itself on the first frame after connecting —" +
                  " if this repeats, its registration failed (see the wire register error above)"
                : "";
            RimLog.Warning(Bootstrap.Prefix + " wire msgId=" + msgId + " (" + SegmentOf(msgId) +
                           ") has no registered handler; packet dropped (hit " + hits + ", from " + from +
                           ", body " + size + " bytes" + hint + ")");
        }
    }
}
