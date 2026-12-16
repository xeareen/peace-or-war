using System;
using System.Collections.Generic;
using System.Text;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 战斗会话 —— 2026-12-11 用户改判后的规则（总纲 B′ 段、需求冻结.txt G 组）。逐条落在这里：
    ///
    ///   B′1 战斗归**地图拥有者（防守方）**算。主机不再是中立裁判、不再跑战斗副本；
    ///       「主机当防守方」不再是特例 —— 主机就是普通的地图拥有者。
    ///   B′3 开打前一刻，防守方把自己那张**整图快照存一份到主机硬盘**当检查点。
    ///   B′4 正常收尾：打完 → 双方弹「计算完毕」→ 按老流程结算（战报照旧）→ 主机删掉这份快照。
    ///   B′5 异常收尾：防守方掉线/卡住/崩溃 → 进攻部队立刻弹回它进攻该地块之前那一刻 →
    ///       用这份快照还原 → 用完清掉。
    ///   B′6 全有或全无：打到一半崩了就是整场作废、回到开打前。用户已确认接受。
    ///   B′7 100–116 那套消息**线格式不动**，这次只换「谁产生 / 谁收」。
    ///   O2 作废：防守方掉线**不再**由服务端 AI 接管（见 Freeze/Abort 那一支的注释）。
    ///
    /// 「访问」和「战斗」是同一条链路（客人进你的图 → 镜像 → 图主算）：
    ///
    ///   进攻方（客户端）：100 请求 → 102 受理 → 105（对方说"检查点存好了，把部队交过来"）→
    ///       交出自己的部队（MapTransfer.PublishLocalTroops，intent="attack"，落地后由图主挂
    ///       LordJob_AssaultColony）→ 收到图主的真图**镜像**（只显示、不 tick）→ 用 PawnOrder(66)
    ///       给自家小人下令 → 107 结算。胜负不由它算。
    ///   防守方（图主）：收到 102/103 → 存开打前检查点并发到主机硬盘（104）→ 回 105 叫攻方交部队 →
    ///       攻方部队落到自己的真图上 → 把自己的真图发给攻方当镜像 → 开打（106）→ 自己算胜负、
    ///       自己写战报、自己把攻方活着的人送回去（107）。
    ///   主机（中转 + 硬盘）：只做三件事 —— 派战斗号 + 校验对方在线、中转点对点消息（105/106/107/
    ///       109–113/114/116）、存/删检查点快照。它不裁判、不造副本、不摘真图。
    ///
    /// 三个角色可以重叠（主机自己也可能就是攻方或守方），重叠时各走各的分支：
    ///   · IsAttackerHere(b) / IsDefenderHere(b) 回答「本机是攻方还是守方」，
    ///     Session.IsServer 回答「本机是不是主机」；
    ///   · 没有哪一条分支是"因为它是主机所以换个做法"（旧 HostDefender* 那套特例已删）。
    ///
    /// 还没定、代码里只留了落点和日志的地方（见回执的问题清单）：
    ///   · 快照文件格式（现在用的是 MapTransfer.SaveMapToFile 那一份 "peaceorwarMapFragment"）；
    ///   · 「用快照还原」还没有机制（本机没有任何"把我这张真图换成这个文件"的入口）——
    ///     所以异常收尾时快照**留着不删**（它是开打前唯一的一份），并打一行 Error 说明；
    ///   · 「计算完毕」弹窗的文案/时机（现在走既有的 BattleReports.Show：一封信 + 一行屏幕消息）。
    /// </summary>
    internal static partial class BattleSession
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>等防守方把检查点快照发到主机硬盘的上限。整图 15.9 MB 实测 28 秒（MapEnter.cs 里记着），留够余量。</summary>
        private const long SnapshotWaitMs = 180000L;

        /// <summary>防守方等进攻方部队落到自己真图上的上限。</summary>
        private const long DeployWaitMs = 180000L;

        /// <summary>一场仗最长打多久（墙钟）。超时按 "timeout" 收场，不作弊判谁赢。</summary>
        private const long FightTimeoutMs = 45L * 60L * 1000L;

        /// <summary>
        /// 主机判「防守方卡住了」之前多等多久。
        /// 判据是"过了 FightTimeoutMs + 这个余量还没有 107 回来"，属于兜底，不是正常路径。
        /// </summary>
        private const long HostStuckSlackMs = 120000L;

        /// <summary>
        /// 战报分块：一条消息最多带多少字符（JSON 切片）。
        ///
        /// 6000 这个数是按最坏情况倒推的，不是拍的：NetProtocol.MaxPacketBytes 是 64 KB，
        /// 而 NetCodec 的 JsonSerializerOptions 没开 UnsafeRelaxedJsonEscaping，
        /// 非 ASCII 会被转成 \uXXXX —— 一个汉字 6 字节。6000 字符全汉字 = 36 KB，
        /// 加上 JSON 外层字段仍低于 64 KB（24000 字符时最坏 144 KB，那个包会被直接丢掉）。
        /// </summary>
        private const int ReportChunkChars = 6000;

        /// <summary>多久给"还没领战报的那一端"发一次清单（毫秒）。</summary>
        private const long OfferIntervalMs = 5000L;

        /// <summary>已经请过的战报 id 多久可以再请一次（网络抖动时不能把玩家永久挡在战报外面）。</summary>
        private const long FetchRetryMs = 60000L;

        internal enum Phase
        {
            Idle,
            /// <summary>进攻方：100 已经发出，等主机受理。</summary>
            Requested,
            /// <summary>主机：已受理、号已分配，等防守方把开打前检查点存到主机硬盘。</summary>
            Accepted,
            /// <summary>
            /// 主机：检查点已经在主机硬盘上；
            /// 防守方：等进攻方的部队落到自己的真图上；
            /// 进攻方：等对方把真图镜像送过来。
            /// </summary>
            Checkpointed,
            /// <summary>双方都进场了，开打（防守方在自己的真图上算）。</summary>
            Fighting,
            /// <summary>正在结算：算战报、送人回家、删检查点。</summary>
            Settling,
            Ended,
            Aborted
        }

        /// <summary>一场战斗的全部现场。同一时刻只允许一场（用户没要求多场并行，先按串行做）。</summary>
        private sealed class Battle
        {
            public int Id;
            public int Tile = -1;
            public int Attacker;
            public int Defender;
            public string AttackerName = "";
            public string DefenderName = "";
            public Phase Phase = Phase.Idle;
            public long StartedMs;
            public long DeadlineMs;
            public string Note = "";

            /// <summary>
            /// 防守方：**自己那张真图**（按引用认，绝不按 tile 认）。战斗就在这张图上打，
            /// 这张图的拥有者是唯一计算者。进攻方/主机上这个字段为 null。
            /// </summary>
            public Map OwnMap;

            /// <summary>进攻方：这一格上的镜像图（只显示、不 tick、不存）。</summary>
            public Map Mirror;

            /// <summary>
            /// 检查点快照的 label（防守方发给主机、主机按它找文件）。
            /// 两端的值来自 104 号消息的 Label 字段，线格式没动。
            /// </summary>
            public string CheckpointLabel = "";

            /// <summary>
            /// 本机磁盘上那份检查点文件的路径。
            /// 防守方 = 自己存的那份（OutboxDir 里）；主机 = 收到的那份（InboxDir 里）。
            /// </summary>
            public string CheckpointFile = "";

            /// <summary>主机：已经在自己的硬盘上确认过这份快照（收到 104）。</summary>
            public bool CheckpointStored;

            /// <summary>进攻方：部队已经交给图主（PublishLocalTroops 成功）。</summary>
            public bool TroopsPublished;

            /// <summary>防守方：105（"我的真图正在以镜像形式送给你看"）已经发过，别每帧重发。</summary>
            public bool ViewSignaled;

            /// <summary>防守方：开打那一刻图上进攻方的兵有几个（用来在战报里报"投入/活下来"）。</summary>
            public int DeployedAttackerPawns;

            /// <summary>
            /// 防守方：**开打之前**图上本来就有几个进攻方的人（客人、俘虏都可能刚好站在对方地盘上）。
            /// "这次进攻投进来的人"要按"比这个数多"来算，否则开局就被当成已经部署完成。
            /// </summary>
            public int AttackerPawnsBefore;

            /// <summary>防守方基线：开打那一刻自己真图上有什么（差异只用于写战报，不再回写）。</summary>
            public HashSet<int> BaseBuildings;
            public Dictionary<int, int> BaseItems;
            public Dictionary<int, string> BasePawns;

            public string Outcome = "";
        }

        private static Battle _battle;
        private static int _nextBattleId;

        /// <summary>
        /// 主机：battleId → [进攻方派系, 防守方派系]。
        /// 唯一的用途是**中转**：主机收到"一端发给另一端"的战斗消息时，照这张表找到对面那一方。
        /// 号是主机派出去的（NewBattleId），所以这张表在主机上是全的。
        /// </summary>
        private static readonly Dictionary<int, int[]> Parties = new Dictionary<int, int[]>();

        /// <summary>战报分块拼装。key = battleId。</summary>
        private sealed class IncomingReport
        {
            public int Total;
            public int Received;
            public StringBuilder Text = new StringBuilder();
            public long StartedMs;
        }

        private static readonly Dictionary<int, IncomingReport> Incoming = new Dictionary<int, IncomingReport>();

        /// <summary>已发过清单的派系 → 上次发的时间。避免每帧问一次。</summary>
        private static readonly Dictionary<int, long> OfferedMs = new Dictionary<int, long>();

        /// <summary>
        /// 已经请过的战报 id → 请求时间。不是"永远不再要"：60 秒还没落地就重请一次
        /// （清单是按 5 秒一轮重发的，网络抖动时不能把玩家永久挡在战报外面）。
        /// </summary>
        private static readonly Dictionary<int, long> FetchRequestedMs = new Dictionary<int, long>();

        private static long _lastOfferMs;

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private static bool InGame()
        {
            return Current.Game != null && Current.ProgramState == ProgramState.Playing;
        }

        /// <summary>本机是不是这场战斗的进攻方。</summary>
        private static bool IsAttackerHere(Battle b)
        {
            return b != null && b.Attacker != 0 && b.Attacker == FactionState.LocalFactionId();
        }

        /// <summary>本机是不是这场战斗的防守方（= 这张图的拥有者 = 唯一的计算者）。</summary>
        private static bool IsDefenderHere(Battle b)
        {
            return b != null && b.Defender != 0 && b.Defender == FactionState.LocalFactionId();
        }
    }
}
