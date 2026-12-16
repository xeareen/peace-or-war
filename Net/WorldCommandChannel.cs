using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 世界层/行军的号段（79–89）。**本轮一个都没上过线**，原因写在下面，别以为忘了接线。
    ///
    /// 现状：世界层命令目前借 37（IdCaravanNode）的信封过线，靠 <see cref="WorldCommand.MpCmd"/>
    /// 区分，见 TryHandle / Send。原因：Session.cs 的收包是一整条
    /// `if (id == NetCodec.IdXxx) ... else if ...` 链，末尾没有兜底分支，没有对应分支的 id 会被
    /// 静默丢掉；Session.cs 不在本白名单里，自己开号发出去也没人收。37 的收包入口在
    /// CaravanSync.HandleNode，是本白名单里的文件。
    ///
    /// 本类原来还有四个世界命令常量（79 命令 / 80 状态 / 81 回执 / 82 进图起点），全是零调用
    /// 且逐号重复 79 ZoneSync / 80 BillSync / 81 ForbidSync / 82 DoorHold，
    /// 已按"谁在用谁保留、不用且重复就清理"删掉（不是改号）。
    /// **79–83 已被 Messages.cs 的区域/Bill/禁用/门/计划占用，不得再用。**
    ///
    /// 将来要给世界命令开独立号：**从 84 起**，并且必须同时改 Session 的分发链（往那条 if 链加
    /// `id &gt;= 84 &amp;&amp; id &lt;= WorldCmdIds.IdBattleZone` 之类）；只改发送端等于发没人收的包。
    /// </summary>
    internal static class WorldCmdIds
    {
        /// <summary>89：世界层号段的右边界，**目前没人发也没人收，只是号段边界**。
        /// 真正在用进图/战斗的是 100–119（`BattleNet.First/Last`，而这两个常量现在只是
        /// `Ids.CombatFirst/CombatLast` 的别名），不是这里；号表在 Net/Ids.cs 顶部的块注释里。
        /// 将来要给世界命令单独开号，从 84 起（79–83 已归 Messages.cs 的 MapState，不得占用）。</summary>
        public const byte IdBattleZone = 89;
    }

    /// <summary>
    /// 和 <see cref="CaravanRoute"/> 同一份 JSON 形状，多一个 <see cref="SentTick"/>。
    ///
    /// 为什么不是子类：CaravanRoute 是 sealed，而且 Messages.cs 本轮不许改 —— 加不了字段也继承
    /// 不了。所以发送端用这个同名字段的类打包（System.Text.Json 按属性名出行，两边名字逐个对上，
    /// 老解码器读它照样拿到整条路线，多的字段被忽略），接收端在 CaravanSync.HandleRoute 里从原始
    /// payload 再读一次，只为取那个时间戳。
    /// </summary>
    public sealed class StampedRoute
    {
        public int FactionId { get; set; }
        public string Label { get; set; } = "";
        public int[] Path { get; set; } = Array.Empty<int>();
        public long[] NodeTicks { get; set; } = Array.Empty<long>();
        public float HoldPct { get; set; } = -1f;
        public long DepartedTick { get; set; }
        public long ArriveTick { get; set; }
        public int StepTicks { get; set; }

        /// <summary>
        /// 发包那一刻的主机轴 tick（主机的 LocalTicks，客户端的 HostTicksNow，两端同一条轴）。
        /// 接收端拿"收到时刻 − 这个值"就是单程链路延迟，不含钟差，因为两边读的是同一条轴。
        /// 0 表示老对端没带这个字段。
        /// </summary>
        public long SentTick { get; set; }
    }

    /// <summary>世界层输入的种类。客户端只能发这些，发不了"我算出来的位置"。</summary>
    internal static class WorldCmdKind
    {
        public const int Destination = 1;      // TileId = 目的地
        public const int Pause = 2;
        public const int Resume = 3;
        public const int Split = 4;            // 见 ApplyTo 的 TODO(分兵)
        public const int Merge = 5;            // 见 ApplyTo 的 TODO(合并)
        public const int Discard = 6;
        public const int EnterSettlement = 7;  // TileId = 据点所在格
        public const int AttackSettlement = 8; // TileId = 据点所在格

        public static string Name(int kind)
        {
            switch (kind)
            {
                case Destination: return "destination";
                case Pause: return "pause";
                case Resume: return "resume";
                case Split: return "split";
                case Merge: return "merge";
                case Discard: return "discard";
                case EnterSettlement: return "enter";
                case AttackSettlement: return "attack";
                default: return "kind" + kind.ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    /// <summary>
    /// 一条世界层输入。字段少而平，一个类覆盖所有种类：多一种命令不加消息号，也不加类。
    /// </summary>
    public sealed class WorldCommand
    {
        /// <summary>信封标记的 JSON 属性名。接收端按字节找 <c>"mpCmd":"</c>，命中才当命令解析。</summary>
        public const string Marker = "mpCmd";

        /// <summary>信封值，区分版本；换格式时改这个串，老端就会当成节点包继续走老路。</summary>
        public string MpCmd { get; set; } = "wc1";

        public int FactionId { get; set; }
        public string Label { get; set; } = "";
        public int Kind { get; set; }
        public int TileId { get; set; } = -1;

        /// <summary>
        /// 玩家这次点击是否连"暂停状态"一起重置（就是 StartPath 的 resetPauseStatus 参数）。
        ///
        /// 为什么要带上：主机执行 Destination 时给 StartPath 传的是 false（暂停中的队伍换目的地不该
        /// 自己开跑，暂停/继续有单独的命令）。但原版两个玩家入口传的都是 true：
        /// WorldSelector::AutoOrderToTileNow 和 CaravanArrivalActionUtility/&lt;GetFloatMenuOptions&gt;b__0
        /// 的 IL 里都是 ldc.i4.1, ldc.i4.1。不把这个位带过来，玩家对一支暂停中的队伍点"去这里"，
        /// 主机端会保持暂停 —— 玩家看到的就是"点了没反应"。
        /// 老对端不带这个字段时反序列化成 false，等于沿用本模块原来写死的行为。
        /// </summary>
        public bool ResetPause { get; set; }

        /// <summary>发包方的主机轴 tick，只用于日志对账（延迟补偿在路线上量，不在这儿）。</summary>
        public long SentTick { get; set; }
    }

    /// <summary>
    /// 行军的链路延迟测量与平滑。**只给行军用**，不碰 WorldClockSync 的 350ms 常量，也不改
    /// 时钟同步的任何行为。
    ///
    /// 算法（用户定）：
    ///   · 补偿量 = 单程链路延迟，取 RTT 的一半；
    ///   · 星型拓扑下按跳求和，a 是主机、b 是派出行军的一方：
    ///       a 看 b 的队伍 → 半条 a↔b
    ///       c 看 b 的队伍 → 半条 a↔c + 半条 a↔b
    ///       d 看 b 的队伍 → 半条 a↔d + 半条 a↔b
    ///   · 拿不到 a↔b 时（客户端没有别人的 RTT），用包里的绝对时间戳换算：
    ///     收到时刻 − 包内时刻，两端同一条主机轴，所以这个差值里没有钟差，就是单程。
    ///   · 抖动取最近 1.5 秒的移动平均，不用瞬时值。
    ///
    /// 另外还有一段固定差必须补，否则两端永远差 350ms：客户端 CommonNow 恒等于主机本地时间减
    /// InterpBufferMs（WorldClockSync.HostTicksNow 里扣的），主机 CommonNow 就是本地时间。
    /// 这一段用 WorldClockSync.InterpBufferTicks 读出来，常量本身没动。
    /// </summary>
    internal static class LinkDelay
    {
        /// <summary>平滑窗口（毫秒）。用户要求"最近一两秒的移动平均"，取中间值 1.5s。</summary>
        private const long WindowMs = 1500;

        /// <summary>采样环大小。主机 250ms 采一次 → 1.5s 里 6 个，留 48 个够任何抖动。</summary>
        private const int MaxSamples = 48;

        /// <summary>超过这个的单程样本当异常丢掉（丢包重传、卡帧），它不代表链路。</summary>
        private const long MaxOneWayMs = 400;

        /// <summary>速率采样窗口：把"毫秒"换成"tick"用的实测速率。</summary>
        private const long RateWindowMs = 2000;

        private sealed class Samples
        {
            public readonly long[] AtMs = new long[MaxSamples];
            public readonly long[] Value = new long[MaxSamples];
            public int Count;
            public int Head;
            public long Last = -1;

            public void Add(long atMs, long value)
            {
                AtMs[Head] = atMs;
                Value[Head] = value;
                Head = (Head + 1) % MaxSamples;
                if (Count < MaxSamples)
                {
                    Count++;
                }
                Last = value;
            }

            /// <summary>窗口内的平均；窗口里一个样本都没有返回 -1。</summary>
            public long Mean(long nowMs)
            {
                long sum = 0;
                int n = 0;
                for (int i = 0; i < Count; i++)
                {
                    int idx = (Head - 1 - i + MaxSamples * 2) % MaxSamples;
                    if (nowMs - AtMs[idx] > WindowMs)
                    {
                        break;
                    }
                    sum += Value[idx];
                    n++;
                }
                return n == 0 ? -1L : sum / n;
            }
        }

        /// <summary>主机视角：派系 → 到那台机器的 RTT（毫秒）。</summary>
        private static readonly Dictionary<int, Samples> HostRttMs = new Dictionary<int, Samples>();

        /// <summary>客户端视角：owner 派系 → 实测单程（tick）。样本来自路线/节点包内的时间戳。</summary>
        private static readonly Dictionary<int, Samples> ClientOneWayTicks = new Dictionary<int, Samples>();

        private static long _rateAtMs;
        private static long _rateAtTicks;
        private static double _ticksPerMs = 0.06;

        internal static void Reset()
        {
            HostRttMs.Clear();
            ClientOneWayTicks.Clear();
            _rateAtMs = 0;
            _rateAtTicks = 0;
            _ticksPerMs = 0.06;
        }

        private static long NowMs()
        {
            return Environment.TickCount64;
        }

        /// <summary>
        /// 每帧一次：实测"每毫秒多少 tick"。必须实测而不是用 TimeSpeed 枚举：机器跑不满时枚举
        /// 会高估（WorldClockSync 的注释里有 360 vs 725 tick/s 的实测），而这里换算的是一段真实
        /// 墙钟延迟，用高估的速率会把补偿推过头。暂停时主轴不涨，样本自然趋零，反正这时车队也不走。
        /// </summary>
        internal static void Poll(long commonNow)
        {
            long ms = NowMs();
            if (_rateAtMs == 0 || commonNow <= 0)
            {
                _rateAtMs = ms;
                _rateAtTicks = commonNow;
                return;
            }
            long dtMs = ms - _rateAtMs;
            if (dtMs < 250)
            {
                return;
            }
            long dtTicks = commonNow - _rateAtTicks;
            _rateAtMs = ms;
            _rateAtTicks = commonNow;
            if (dtMs <= RateWindowMs && dtTicks > 0)
            {
                double inst = (double)dtTicks / (double)dtMs;
                if (inst > 0.005 && inst < 2.0)
                {
                    _ticksPerMs = _ticksPerMs * 0.6 + inst * 0.4;
                }
            }
        }

        internal static long MsToTicks(long ms)
        {
            if (ms <= 0)
            {
                return 0;
            }
            long t = (long)(ms * _ticksPerMs);
            return t < 0 ? 0 : t;
        }

        /// <summary>主机：采一次到某个客户端派系的 RTT。</summary>
        internal static void SampleHostRtt(int factionId, int rttMs)
        {
            if (factionId <= 0 || rttMs <= 0)
            {
                return;
            }
            Samples s;
            if (!HostRttMs.TryGetValue(factionId, out s))
            {
                s = new Samples();
                HostRttMs[factionId] = s;
            }
            s.Add(NowMs(), rttMs);
        }

        /// <summary>客户端：采一次从 owner 到本机的实测单程（tick）。</summary>
        internal static void SampleClientOneWay(int ownerFactionId, long oneWayTicks)
        {
            if (ownerFactionId <= 0 || oneWayTicks <= 0)
            {
                return;
            }
            long max = MsToTicks(MaxOneWayMs);
            if (max > 0 && oneWayTicks > max)
            {
                // 丢包重传/卡帧算出来的"单程"不是链路延迟，丢掉；保留上一个可用值。
                return;
            }
            Samples s;
            if (!ClientOneWayTicks.TryGetValue(ownerFactionId, out s))
            {
                s = new Samples();
                ClientOneWayTicks[ownerFactionId] = s;
            }
            s.Add(NowMs(), oneWayTicks);
        }

        /// <summary>
        /// 主机看 owner 的队伍要往前推多少 tick：半条 a↔owner。
        /// owner 就是主机自己时是 0（主机的 Caravan 是真实对象，不画 mirror）。
        /// </summary>
        internal static long HostLeadTicks(int ownerFactionId)
        {
            if (!Session.IsServer)
            {
                return 0;
            }
            Samples s;
            if (!HostRttMs.TryGetValue(ownerFactionId, out s))
            {
                return 0;
            }
            long mean = s.Mean(NowMs());
            if (mean < 0)
            {
                mean = s.Last < 0 ? 0 : s.Last;
            }
            return MsToTicks(mean / 2);
        }

        /// <summary>
        /// 客户端看 owner 的队伍要往前推多少 tick：InterpBufferTicks（固定轴差）
        /// + 实测单程（已经含 a↔owner 和 a↔本机两跳，因为包是从 owner 一路中转过来的）。
        /// 还没有任何实测样本时只推轴差那一段，并在日志里标 leadSource=none。
        /// </summary>
        internal static long ClientLeadTicks(int ownerFactionId, out bool measured)
        {
            measured = false;
            if (!Session.IsClient)
            {
                return 0;
            }
            long axis = WorldClockSync.HasHostBeat ? WorldClockSync.InterpBufferTicks : 0;
            Samples s;
            if (!ClientOneWayTicks.TryGetValue(ownerFactionId, out s))
            {
                return axis;
            }
            long mean = s.Mean(NowMs());
            if (mean < 0)
            {
                mean = s.Last < 0 ? 0 : s.Last;
            }
            if (mean > 0)
            {
                measured = true;
            }
            return axis + mean;
        }

        internal static string Describe()
        {
            return "ticksPerMs=" + _ticksPerMs.ToString("0.0000", CultureInfo.InvariantCulture) +
                   " windowMs=" + WindowMs.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// 世界层输入通道：客户端只发"我要干什么"，服务端算完把状态（CaravanRoute 全表）发出去。
    /// 结构上一共三件事：
    ///   1) 客户端发命令（Send）；
    ///   2) 服务端执行命令（TryHandle → Handle → ApplyTo）；
    ///   3) 客户端不再自己跑别人的队伍（Patch_CaravanMirrorDrivesMove）。
    ///
    /// 权限：命令里带 FactionId，服务端用 PlayerFactionSync.PeerMayClaim 核对这条连接握手时
    /// 登记的派系，填别人的号直接丢 —— 否则任何人都能替别人派系下车队指令。
    /// </summary>
    internal static class WorldCommandChannel
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>信封标记的字节序列：<c>"mpCmd":"</c>。够长，撞不上 CaravanNode 的任何字段。</summary>
        private static readonly byte[] MarkerBytes = { 34, 109, 112, 67, 109, 100, 34, 58, 34 };

        /// <summary>
        /// 客户端 → 主机：发一条世界层输入。世界层命令目前借 37（IdCaravanNode）的信封过线，
        /// 靠 <see cref="WorldCommand.MpCmd"/> 区分（37 的收包入口在本白名单内的 CaravanSync.HandleNode）。
        /// **79–83 已被 Messages.cs 的区域/Bill/禁用/门/计划占用，不得再用**；要给世界命令开独立号
        /// 时从 84 起，并同时改 Session 的分发链，否则发出去没人收。
        ///
        /// 返回值就是"这一包有没有真的交给传输层"，调用方（WorldInputPatches）拿它决定要不要压住
        /// 本地执行：没连上主机的时候返回 false，本地照原版跑 —— 否则玩家点了什么都没有。
        /// 注意 SendToHostRaw 在 _hostPeer == null 时是静默返回的，所以这里必须自己判前置条件，
        /// 不能发完就当成功。HandshakeOk 覆盖了 "_hostPeer 存在"：Session 在断线/复位时把
        /// _handshakeOk 清掉（Session.cs:277、791），握手完成才置 true（Session.cs:2173）。
        /// </summary>
        internal static bool Send(int factionId, string label, int kind, int tileId, bool resetPause = false)
        {
            if (!Session.IsClient || !Session.HandshakeOk || factionId <= 0 || string.IsNullOrEmpty(label))
            {
                return false;
            }
            try
            {
                WorldCommand cmd = new WorldCommand
                {
                    FactionId = factionId,
                    Label = label,
                    Kind = kind,
                    TileId = tileId,
                    ResetPause = resetPause,
                    SentTick = CaravanSync.CommonNow(),
                };
                // 借道 37（IdCaravanNode）：Session.cs 的 if 链里这个 id 有分支、且落到本白名单里的
                // CaravanSync.HandleNode，靠 WorldCommand.MpCmd 区分是不是命令。79–83 已归
                // Messages.cs（区域/Bill/禁用/门/计划），不得再用；自己开号从 84 起且必须同时改
                // Session 的分发链，否则发出去没人收。
                byte carrier = NetCodec.IdCaravanNode;
                byte[] packet = NetCodec.Pack(carrier, cmd);
                Session.SendToHostRaw(packet, DeliveryMethod.ReliableOrdered);
                RimLog.Message(Prefix + " world cmd sent kind=" + WorldCmdKind.Name(kind) +
                               " owner=" + factionId + " label=" + label + " tile=" + tileId +
                               " resetPause=" + resetPause + " carrier=" + carrier);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " world cmd send failed: " + e.Message);
                return false;
            }
        }

        /// <summary>把一条路线打包成带发包时刻的字节（CaravanRoute 本体不动）。</summary>
        internal static byte[] PackRoute(CaravanRoute route, long sentTick)
        {
            StampedRoute stamped = new StampedRoute
            {
                FactionId = route.FactionId,
                Label = route.Label,
                Path = route.Path,
                NodeTicks = route.NodeTicks,
                HoldPct = route.HoldPct,
                DepartedTick = route.DepartedTick,
                ArriveTick = route.ArriveTick,
                StepTicks = route.StepTicks,
                SentTick = sentTick,
            };
            return NetCodec.Pack(NetCodec.IdCaravanRoute, stamped);
        }

        /// <summary>从原始 payload 里取发包时刻；老对端没带就返回 0。</summary>
        internal static long SentTickOf(byte[] payload)
        {
            try
            {
                byte id;
                byte[] body;
                if (payload == null || !NetCodec.TryUnpack(payload, out id, out body) || body == null)
                {
                    return 0;
                }
                if (id != NetCodec.IdCaravanRoute)
                {
                    return 0;
                }
                StampedRoute stamped = NetCodec.Read<StampedRoute>(body);
                return stamped == null ? 0 : stamped.SentTick;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>
        /// 收包入口。用信封标记判断这一包到底是命令还是老的本体消息：
        /// 是命令就吃掉返回 true（调用方立刻 return，别再当节点/路线处理，也别 Relay 出去）。
        /// </summary>
        internal static bool TryHandle(byte carrierId, byte[] payload, NetPeer from)
        {
            byte id;
            byte[] body;
            if (payload == null || !NetCodec.TryUnpack(payload, out id, out body) || body == null)
            {
                return false;
            }
            if (carrierId != NetCodec.IdCaravanNode &&
                carrierId != NetCodec.IdCaravanRoute)
            {
                return false;
            }
            if (!HasMarker(body))
            {
                return false;
            }
            WorldCommand cmd = null;
            try
            {
                cmd = NetCodec.Read<WorldCommand>(body);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " bad world cmd: " + e.Message);
                return true;
            }
            Handle(cmd, from);
            return true;
        }

        /// <summary>字节级找信封标记；逐字节比，不分配、不解析。</summary>
        private static bool HasMarker(byte[] body)
        {
            int limit = body.Length - MarkerBytes.Length;
            for (int i = 0; i <= limit; i++)
            {
                if (body[i] != MarkerBytes[0])
                {
                    continue;
                }
                int j = 1;
                while (j < MarkerBytes.Length && body[i + j] == MarkerBytes[j])
                {
                    j++;
                }
                if (j == MarkerBytes.Length)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>命令只由服务端执行。客户端收到命令包一律不动手。</summary>
        private static void Handle(WorldCommand cmd, NetPeer from)
        {
            if (!Session.IsServer)
            {
                return;
            }
            if (cmd == null || string.IsNullOrEmpty(cmd.Label))
            {
                return;
            }
            if (!PlayerFactionSync.PeerMayClaim(from, cmd.FactionId))
            {
                RimLog.Error(Prefix + " world cmd rejected: peer claims owner=" + cmd.FactionId +
                             " kind=" + WorldCmdKind.Name(cmd.Kind));
                return;
            }
            Caravan c = FindAuthoritative(cmd.FactionId, cmd.Label);
            if (c == null)
            {
                // 目标对象在主机这边还不存在。这就是"客户端不许自己写世界层"的最后一公里：
                // 组建队伍/把客户端那支队伍搬到主机，命令本身带不动（要搬 pawn + 装备 + 时间），
                // 不在本轮白名单里。绝不在这里凭空造一支队伍出来 —— 那才是真的两份世界。
                RimLog.Warning(Prefix + " world cmd no-authority-object kind=" + WorldCmdKind.Name(cmd.Kind) +
                               " owner=" + cmd.FactionId + " label=" + cmd.Label +
                               " (host has no such caravan; see TODO(架构))");
                return;
            }
            ApplyTo(c, cmd);
        }

        /// <summary>主机这份世界里，这个派系这支队伍的权威对象。</summary>
        private static Caravan FindAuthoritative(int factionId, string label)
        {
            if (Find.WorldObjects == null)
            {
                return null;
            }
            List<Caravan> caravans = Find.WorldObjects.Caravans;
            if (caravans == null)
            {
                return null;
            }
            string wanted = CaravanSync.TrimLabel(label);
            for (int i = 0; i < caravans.Count; i++)
            {
                Caravan c = caravans[i];
                if (c == null || c.Destroyed || c.Faction == null || c.Faction.loadID != factionId)
                {
                    continue;
                }
                if (CaravanSync.TrimLabel(c.Label) != wanted && CaravanSync.PublishedLabel(c) != wanted)
                {
                    continue;
                }
                return c;
            }
            return null;
        }

        /// <summary>
        /// 在权威对象上执行。用的全是原版入口，没有一处自己算位置：
        ///   StartPath(PlanetTile, CaravanArrivalAction, bool, bool) / Paused / Destroy()。
        /// 每一条都留一行日志，出错时能对上是哪条命令改的世界。
        /// </summary>
        private static void ApplyTo(Caravan c, WorldCommand cmd)
        {
            try
            {
                switch (cmd.Kind)
                {
                    case WorldCmdKind.Destination:
                    {
                        // resetPauseStatus 用命令里带过来的值（原版两个玩家入口都传 true）。老对端没有
                        // 这个字段时它是 false，也就是"换目的地不解除暂停"，行为与加字段前一致。
                        bool ok = c.pather.StartPath(new PlanetTile(cmd.TileId), null, true, cmd.ResetPause);
                        RimLog.Message(Prefix + " world cmd applied kind=destination owner=" + cmd.FactionId +
                                       " label=" + cmd.Label + " tile=" + cmd.TileId +
                                       " resetPause=" + cmd.ResetPause + " started=" + ok);
                        return;
                    }
                    case WorldCmdKind.Pause:
                    {
                        // 原版 set_Paused 在"没在移动"时会 Log.Error（Caravan_PathFollower.set_Paused
                        // 的 IL 里有那条 "Tried to pause caravan movement of ..."），先挡掉。
                        if (!c.pather.Moving)
                        {
                            RimLog.Message(Prefix + " world cmd skipped kind=pause owner=" + cmd.FactionId +
                                           " label=" + cmd.Label + " (not moving)");
                            return;
                        }
                        // set_Paused 内部会调 Caravan.Notify_DestinationOrPauseStatusChanged，不用再补。
                        c.pather.Paused = true;
                        RimLog.Message(Prefix + " world cmd applied kind=pause owner=" + cmd.FactionId +
                                       " label=" + cmd.Label);
                        return;
                    }
                    case WorldCmdKind.Resume:
                    {
                        if (!c.pather.Moving)
                        {
                            RimLog.Message(Prefix + " world cmd skipped kind=resume owner=" + cmd.FactionId +
                                           " label=" + cmd.Label + " (not moving)");
                            return;
                        }
                        c.pather.Paused = false;
                        RimLog.Message(Prefix + " world cmd applied kind=resume owner=" + cmd.FactionId +
                                       " label=" + cmd.Label);
                        return;
                    }
                    case WorldCmdKind.Discard:
                    {
                        // 原版 Disband 的落点就是 WorldObject.Destroy()（全队蒸发）。
                        RimLog.Message(Prefix + " world cmd applied kind=discard owner=" + cmd.FactionId +
                                       " label=" + cmd.Label + " tile=" + c.Tile.tileId);
                        c.Destroy();
                        return;
                    }
                    case WorldCmdKind.EnterSettlement:
                    {
                        Settlement st = SettlementAt(cmd.TileId);
                        if (st == null)
                        {
                            RimLog.Warning(Prefix + " world cmd rejected kind=enter tile=" + cmd.TileId +
                                           " (no settlement there)");
                            return;
                        }
                        bool ok = c.pather.StartPath(st.Tile, new CaravanArrivalAction_Enter(st), true, cmd.ResetPause);
                        RimLog.Message(Prefix + " world cmd applied kind=enter owner=" + cmd.FactionId +
                                       " label=" + cmd.Label + " settlement=" + st.Label + " started=" + ok);
                        return;
                    }
                    case WorldCmdKind.AttackSettlement:
                    {
                        Settlement st = SettlementAt(cmd.TileId);
                        if (st == null)
                        {
                            RimLog.Warning(Prefix + " world cmd rejected kind=attack tile=" + cmd.TileId +
                                           " (no settlement there)");
                            return;
                        }
                        // 注意：这里只挂原版的到达动作。宣战/开战批准那条流程在 FactionState 的
                        // 战争协议里（IdWarRequest / IdWarDeclared），本模块不重复实现，
                        // TODO(战斗): 由 BattleSession 做战斗前检查，再来发这条命令。
                        bool ok = c.pather.StartPath(st.Tile, new CaravanArrivalAction_AttackSettlement(st), true, cmd.ResetPause);
                        RimLog.Message(Prefix + " world cmd applied kind=attack owner=" + cmd.FactionId +
                                       " label=" + cmd.Label + " settlement=" + st.Label + " started=" + ok);
                        return;
                    }
                    case WorldCmdKind.Split:
                    case WorldCmdKind.Merge:
                    {
                        // 分兵/合并都没有能脱离 UI 的原版入口，硬写就是自己实现一遍
                        // SplitCaravanUtility（1.7 里已经没有这个类，只有 Dialog_SplitCaravan 的
                        // TrySplitCaravan，而它要一个已经算好的 Transferable 列表）和
                        // CaravanMergeUtility.TryMergeSelectedCaravans（它读的是全局选择）。
                        // 本轮不做假的：命令收下、记一行、不动世界。
                        // TODO(分兵/合并): 用 Caravan_... 的 pawn/inventory 搬移原语在 BattleSession
                        //   那一侧实现，或者由发起方在本地拆完再把新队伍的归属报过来。
                        RimLog.Warning(Prefix + " world cmd unsupported kind=" + WorldCmdKind.Name(cmd.Kind) +
                                       " owner=" + cmd.FactionId + " label=" + cmd.Label +
                                       " (no headless vanilla entry point; not applied)");
                        return;
                    }
                    default:
                    {
                        RimLog.Warning(Prefix + " world cmd unknown kind=" + cmd.Kind +
                                       " owner=" + cmd.FactionId + " label=" + cmd.Label);
                        return;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " world cmd failed kind=" + WorldCmdKind.Name(cmd.Kind) +
                             " owner=" + cmd.FactionId + " label=" + cmd.Label + ": " + e);
            }
        }

        private static Settlement SettlementAt(int tileId)
        {
            if (tileId < 0 || Find.WorldObjects == null)
            {
                return null;
            }
            try
            {
                return Find.WorldObjects.SettlementAt(new PlanetTile(tileId));
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// 客户端不再自己跑别人的队伍：本机不模拟、但已经有权威路线（mirror）的队伍，位置只从主机来。
    ///
    /// **这一条只挡住本机不模拟的那部分**，也就是 AI、敌对、别的玩家的队伍 —— 它们本来就在主机
    /// 那边算，本地再跑一遍只会跟 mirror 打架（两份位置、两个图标）。本机自己玩家派系的队伍仍然
    /// 自己跑：主机现在还没有这支队伍的对象（组建/搬到主机不在本轮白名单里，见
    /// WorldCommandChannel.Handle 的 no-authority-object 分支），停了就没人再算它，屏幕上直接冻住。
    /// 等主机能接管客户端派系的队伍，把这个判断里 `fid == local` 那一行去掉，就正好切到用户描述
    /// 的"客户端自己的 Caravan 也停止 self-tick、只收位置"。
    ///
    /// 为什么挂 Caravan.TickInterval 而不是 Caravan_PathFollower.PatherTickInterval：
    /// 用户要的是"停止 self-tick"。TickInterval 是原版 Caravan 的整个 tick 入口，IL 里依次调
    /// PatherTickInterval / TweenerTickInterval / ForageTracker / CarryTracker / Beds / Needs /
    /// BabyTracker 等等；只挡 Pather 的话，一支本该由主机算的队伍在本地还会继续消耗食物、刷需求。
    /// 代价是这支本地副本的 pawn 需求也不再推进 —— 那些 pawn 本来就该由主机算。
    ///
    /// 名字用字符串而不是 nameof：Caravan.TickInterval 是 **protected override**
    /// （Cecil: WorldObject.TickInterval 是 protected virtual，Caravan 那一份 family=True、
    /// override=True），从程序集外引用不到。Harmony 按字符串找得到，patching 一个 override 的
    /// 方法体对所有虚调用点都生效。
    ///
    /// **代价（没实机验证，也没在本轮解决）**：冻结之后，客户端那份 vanilla 副本会停在扫描那一刻
    /// 的格子上不动，mirror 继续按主机的表走 —— 同一个车队在画面上会有两个图标，一个停着一个在走。
    /// 之前的状况是"两个几乎重合"（两份 sim 走同一条路、同一个 CostToMove），所以看起来像只有一个。
    /// 要彻底消失只有两条路：把那份副本隐藏/销毁（写世界对象，不在本白名单里，而且本文件的设计
    /// 原则就是 "no tile writes / no teleport"），或者直接把它贴到 mirror 的位置（等于每个 tick
    /// 写一次 Tile，那才是用户否掉的"客户端自己写世界层"）。两条都不本轮做，只在这里写明。
    /// </summary>
    [HarmonyPatch(typeof(Caravan), "TickInterval")]
    internal static class Patch_CaravanMirrorDrivesMove
    {
        private static bool Prefix(Caravan __instance)
        {
            try
            {
                return !CaravanSync.MirrorDrives(__instance);
            }
            catch (Exception)
            {
                // 判断本身出问题时宁可让它照常 tick，也不要凭一次异常冻住全世界。
                return true;
            }
        }
    }
}
