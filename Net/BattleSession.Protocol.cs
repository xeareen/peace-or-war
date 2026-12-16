using System;
using System.Collections.Generic;
using LiteNetLib;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 100..119 号段。**只在这个文件里定义**（Messages.cs 不在本轮可改范围内）。
    ///
    /// 2026-12-11 改判（总纲 B′7）：**线格式一个字段都不动**，只换「谁产生 / 谁收」。
    /// 下面每条注释里的箭头就是换完之后的走向（主机 = 中转 + 检查点硬盘，不再当裁判）。
    /// 客户端/服务端各自只处理自己该收的那几个，其余一律记一行日志后丢掉。
    /// </summary>
    internal static class BattleNet
    {
        internal const byte First = Ids.CombatFirst;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。
        internal const byte Last = Ids.CombatLast;     // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>100. 进攻方 → 主机：我要打地块 tile 的 targetFaction。</summary>
        internal const byte IdRequest = Ids.CombatRequest;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>101. 主机 → 进攻方：不收这次进攻，理由给人看（含"对方不在线"）。</summary>
        internal const byte IdRejected = Ids.CombatRejected;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>102. 主机 → 双方：受理了，battleId 已分配。</summary>
        internal const byte IdAccepted = Ids.CombatAccepted;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>
        /// 103. 主机 → 防守方：**把开打前这一刻的整图快照存一份到主机硬盘（检查点）**。
        /// 旧含义是"发给我当副本素材"；报文一个字没变，只是收下来的东西不再拿去开副本。
        /// </summary>
        internal const byte IdSnapshotAsk = Ids.CombatSnapshotAsk;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>104. 防守方 → 主机：检查点快照已经存到你硬盘上了（或存不出去，带理由）。</summary>
        internal const byte IdSnapshotSent = Ids.CombatSnapshotSent;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>
        /// 105. 防守方 → 进攻方（主机中转）：**开打前的检查点已经存到主机硬盘了，把你的部队交过来。**
        /// 语义与旧版一致（"现在把你的部队交过来"），只是发的人从服务端换成了图主。
        /// </summary>
        internal const byte IdCopyReady = Ids.CombatCopyReady;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>106. 防守方 → 进攻方（主机中转）：攻方的部队已经落在我的真图上了，开打。</summary>
        internal const byte IdDeployed = Ids.CombatDeployed;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>107. 防守方 → 进攻方（主机中转）：打完了（结论 + 一句话摘要）。主机看到这一条就删检查点。</summary>
        internal const byte IdEnded = Ids.CombatEnded;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>
        /// 108. 冻结 / 解冻。**2026-12-11 改判后这条不再驱动任何逻辑**：
        /// 防守方是在自己的真图上打，不再摘图、不再冻结本地世界（旧的冻结闸整套已删）。
        /// 号保留、报文保留（B′7 不动线格式），收到只记日志。
        /// </summary>
        internal const byte IdFreeze = Ids.CombatFreeze;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>109. 持有战报的一端（= 防守方）→ 另一端的当事人（主机中转）：你有 N 份没领的战报。</summary>
        internal const byte IdReportOffer = Ids.CombatReportOffer;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>110. 当事人 → 持有战报的一端（主机中转）：我要第 battleId 份战报。</summary>
        internal const byte IdReportFetch = Ids.CombatReportFetch;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>111. 持有战报的一端 → 当事人（主机中转）：战报 JSON 的一个切片。</summary>
        internal const byte IdReportChunk = Ids.CombatReportChunk;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>112. 持有战报的一端 → 当事人（主机中转）：这一份发完了。</summary>
        internal const byte IdReportDone = Ids.CombatReportDone;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>113. 当事人 → 持有战报的一端（主机中转）：这份我收到了（回执，只用于"别再重发"）。</summary>
        internal const byte IdReportClaim = Ids.CombatReportClaim;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>114. 任一端 → 防守方（主机中转）：请求撤退/收场。防守方是权威，由它收场。</summary>
        internal const byte IdRetreat = Ids.CombatRetreat;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>115. 端 → 另一端：阶段同步（只给日志/UI 用，不驱动逻辑）。</summary>
        internal const byte IdPhase = Ids.CombatPhase;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>116. 任一端 → 另一端（主机中转）：异常收尾（图没到、对方没回包、守方掉线…），资产原样保留。</summary>
        internal const byte IdAbort = Ids.CombatAbort;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。
    }

    // ---- 线上消息（JSON，同 NetCodec 的既有口径）----------------------------------------
    //
    // B′7：下面这些类就是 100–116 的线格式。**一个字段都不许加减改名**（要改就是换协议，不是本轮）。

    internal sealed class BattleRequestMsg
    {
        public int RequesterFactionId { get; set; }
        public int TargetFactionId { get; set; }
        public int TileId { get; set; } = -1;
        public string Intent { get; set; } = "attack";
    }

    internal sealed class BattleRejectedMsg
    {
        public int BattleId { get; set; }
        public int TileId { get; set; } = -1;
        public int RequesterFactionId { get; set; }
        public int TargetFactionId { get; set; }
        public string Reason { get; set; } = "";
    }

    internal sealed class BattleAcceptedMsg
    {
        public int BattleId { get; set; }
        public int TileId { get; set; } = -1;
        public int AttackerFactionId { get; set; }
        public int DefenderFactionId { get; set; }
        public string AttackerName { get; set; } = "";
        public string DefenderName { get; set; } = "";
    }

    internal sealed class BattleSnapshotAskMsg
    {
        public int BattleId { get; set; }
        public int TileId { get; set; } = -1;
        public int AttackerFactionId { get; set; }
    }

    internal sealed class BattleSnapshotSentMsg
    {
        public int BattleId { get; set; }
        public int TileId { get; set; } = -1;
        public string Label { get; set; } = "";
        public bool Ok { get; set; }
        public string Reason { get; set; } = "";
    }

    internal sealed class BattleCopyReadyMsg
    {
        public int BattleId { get; set; }
        public int TileId { get; set; } = -1;
    }

    internal sealed class BattleDeployedMsg
    {
        public int BattleId { get; set; }
        public int TileId { get; set; } = -1;
        public int AttackerPawns { get; set; }
        public int DefenderPawns { get; set; }
    }

    internal sealed class BattleEndedMsg
    {
        public int BattleId { get; set; }
        public int TileId { get; set; } = -1;
        public string Outcome { get; set; } = "";
        public string Summary { get; set; } = "";
    }

    internal sealed class BattleFreezeMsg
    {
        public int BattleId { get; set; }
        public int TileId { get; set; } = -1;
        public bool On { get; set; }
        public string Reason { get; set; } = "";
    }

    internal sealed class BattleReportOfferMsg
    {
        public List<int> BattleIds { get; set; } = new List<int>();
        public string Note { get; set; } = "";
    }

    internal sealed class BattleReportFetchMsg
    {
        public int BattleId { get; set; }
        /// <summary>仅当认不出这条连接属于哪个派系时的兜底（正常情况下以连接为准）。</summary>
        public int FactionId { get; set; }
    }

    internal sealed class BattleReportChunkMsg
    {
        public int BattleId { get; set; }
        public int Seq { get; set; }
        public int Total { get; set; }
        public string Data { get; set; } = "";
    }

    internal sealed class BattleReportDoneMsg
    {
        public int BattleId { get; set; }
        public bool Ok { get; set; }
        public string Reason { get; set; } = "";
    }

    internal sealed class BattleReportClaimMsg
    {
        public int BattleId { get; set; }
        public int FactionId { get; set; }
        public int Applied { get; set; }
        public int Skipped { get; set; }
    }

    internal sealed class BattleRetreatMsg
    {
        public int BattleId { get; set; }
        public int FactionId { get; set; }
    }

    internal sealed class BattlePhaseMsg
    {
        public int BattleId { get; set; }
        public string Phase { get; set; } = "";
        public string Note { get; set; } = "";
    }

    internal sealed class BattleAbortMsg
    {
        public int BattleId { get; set; }
        public int TileId { get; set; } = -1;
        public string Reason { get; set; } = "";
    }

    internal static partial class BattleSession
    {
        // ================= 收包 =================

        /// <summary>
        /// Session.OnPacket 的最前面调一次：100..119 全归这里。
        /// 返回 true 表示这条 id 是本模块的（Session 不该再往下分发）。
        /// </summary>
        internal static bool TryHandlePacket(NetPeer peer, byte id, byte[] body)
        {
            if (id < BattleNet.First || id > BattleNet.Last)
            {
                return false;
            }
            try
            {
                switch (id)
                {
                    case BattleNet.IdRequest:
                        HandleRequest(peer, Read<BattleRequestMsg>(body, id));
                        break;
                    case BattleNet.IdRejected:
                        HandleRejected(Read<BattleRejectedMsg>(body, id));
                        break;
                    case BattleNet.IdAccepted:
                        HandleAccepted(Read<BattleAcceptedMsg>(body, id));
                        break;
                    case BattleNet.IdSnapshotAsk:
                        HandleSnapshotAsk(Read<BattleSnapshotAskMsg>(body, id));
                        break;
                    case BattleNet.IdSnapshotSent:
                        HandleSnapshotSent(SenderFaction(peer, 0), Read<BattleSnapshotSentMsg>(body, id));
                        break;
                    case BattleNet.IdCopyReady:
                        HandleCopyReady(SenderFaction(peer, 0), Read<BattleCopyReadyMsg>(body, id));
                        break;
                    case BattleNet.IdDeployed:
                        HandleDeployed(SenderFaction(peer, 0), Read<BattleDeployedMsg>(body, id));
                        break;
                    case BattleNet.IdEnded:
                        HandleEnded(SenderFaction(peer, 0), Read<BattleEndedMsg>(body, id));
                        break;
                    case BattleNet.IdFreeze:
                        HandleFreeze(Read<BattleFreezeMsg>(body, id));
                        break;
                    case BattleNet.IdReportOffer:
                        HandleReportOffer(SenderFaction(peer, 0), Read<BattleReportOfferMsg>(body, id));
                        break;
                    case BattleNet.IdReportFetch:
                        HandleReportFetch(SenderFaction(peer, 0), Read<BattleReportFetchMsg>(body, id));
                        break;
                    case BattleNet.IdReportChunk:
                        HandleReportChunk(SenderFaction(peer, 0), Read<BattleReportChunkMsg>(body, id));
                        break;
                    case BattleNet.IdReportDone:
                        HandleReportDone(SenderFaction(peer, 0), Read<BattleReportDoneMsg>(body, id));
                        break;
                    case BattleNet.IdReportClaim:
                        HandleReportClaim(SenderFaction(peer, 0), Read<BattleReportClaimMsg>(body, id));
                        break;
                    case BattleNet.IdRetreat:
                        HandleRetreat(SenderFaction(peer, 0), Read<BattleRetreatMsg>(body, id));
                        break;
                    case BattleNet.IdPhase:
                        HandlePhaseNote(Read<BattlePhaseMsg>(body, id));
                        break;
                    case BattleNet.IdAbort:
                        HandleAbort(SenderFaction(peer, 0), Read<BattleAbortMsg>(body, id));
                        break;
                    default:
                        RimLog.Warning(Prefix + " battle: unhandled message id=" + id + " ignored");
                        break;
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: handling id=" + id + " failed: " + e);
            }
            return true;
        }

        private static T Read<T>(byte[] body, byte id) where T : class
        {
            try
            {
                return NetCodec.Read<T>(body);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: bad body for id=" + id + ": " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// 这条包是谁发的。服务端上唯一可信的来源是连接（星形拓扑：客户端只连得上主机）；
        /// peer == null 表示"主机自己"这条本地路径。返回 0 = 认不出来（调用方应当丢弃）。
        /// </summary>
        private static int SenderFaction(NetPeer peer, int claimed)
        {
            try
            {
                if (!Session.IsServer)
                {
                    // 客户端只会收到主机转来的包，"发送者"要按主机记下的派系算（中转场景下见 RelayToOtherParty）。
                    return ServerFactionId();
                }
                if (peer == null)
                {
                    return FactionState.LocalFactionId();
                }
                int assigned;
                if (PlayerFactionSync.TryGetAssignedFactionId(peer, out assigned) && assigned > 0)
                {
                    if (claimed > 0 && claimed != assigned)
                    {
                        RimLog.Warning(Prefix + " battle: sender claims faction=" + claimed +
                                       " but the connection is faction=" + assigned + " - using the connection");
                    }
                    return assigned;
                }
                RimLog.Warning(Prefix + " battle: cannot resolve the sender faction (claimed=" + claimed + ")");
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: sender resolution failed: " + e.Message);
            }
            return 0;
        }

        private static void SendPhase(Battle b, string phase, string note)
        {
            if (b == null)
            {
                return;
            }
            BattlePhaseMsg msg = new BattlePhaseMsg { BattleId = b.Id, Phase = phase ?? "", Note = note ?? "" };
            SendToFaction(b.Attacker, BattleNet.IdPhase, msg);
            SendToFaction(b.Defender, BattleNet.IdPhase, msg);
        }

        /// <summary>
        /// 发给某个派系。主机：找连接单发；收件人就是本机就直接走本地处理。
        /// 客户端：只连得上主机，交给主机转（星形拓扑，见 MapEnter.SendToFaction）。
        /// </summary>
        private static void SendToFaction(int factionId, byte id, object message)
        {
            if (message == null)
            {
                return;
            }
            try
            {
                if (Session.IsServer)
                {
                    if (factionId <= 0)
                    {
                        RimLog.Warning(Prefix + " battle: message id=" + id + " has no target faction");
                        return;
                    }
                    if (factionId == FactionState.LocalFactionId())
                    {
                        HandleLocal(id, message);
                        return;
                    }
                    NetManager net = Session.Net;
                    NetPeer peer;
                    if (net == null || !PlayerFactionSync.TryGetPeerForFaction(factionId, out peer) || peer == null)
                    {
                        RimLog.Warning(Prefix + " battle: no live peer for faction " + factionId +
                                       " (message id " + id + " dropped)");
                        return;
                    }
                    net.Send(peer, NetCodec.Pack(id, message), DeliveryMethod.ReliableOrdered);
                    return;
                }
                // 客户端只连得上主机：收到端靠连接认人，所以这里不需要（也可能拿不到）服务端派系号。
                Session.SendToHost(id, message);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: send id=" + id + " to faction " + factionId + " failed: " + e.Message);
            }
        }

        // ================= 主机：点对点中转 =================
        //
        // 改判之后端点之间要说话（防守方 → 进攻方：105/106/107、109–113；进攻方 → 防守方：114/116），
        // 而星形拓扑下客户端只能发主机。所以主机把它们**原样**转给这场战斗的另一方 ——
        // 不解析、不改字段（B′7），只按 battleId 查 Parties 决定转给谁。

        /// <summary>主机记下这场战斗的两方（号是主机派的，只有主机需要这张表）。</summary>
        private static void RecordParties(int battleId, int attacker, int defender)
        {
            if (!Session.IsServer || battleId <= 0 || attacker <= 0 || defender <= 0)
            {
                return;
            }
            try
            {
                Parties[battleId] = new[] { attacker, defender };
                if (Parties.Count > 64)
                {
                    // 只留最近 64 场：这张表只给中转用，旧到没人再提的号不需要留着。
                    List<int> keys = new List<int>(Parties.Keys);
                    keys.Sort();
                    int drop = keys.Count - 64;
                    for (int i = 0; i < drop; i++)
                    {
                        Parties.Remove(keys[i]);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: record parties failed: " + e.Message);
            }
        }

        /// <summary>这场战斗里"不是 senderFaction 的那一方"。认不出来返回 0。</summary>
        private static int OtherParty(int battleId, int senderFaction)
        {
            if (battleId <= 0 || senderFaction <= 0)
            {
                return 0;
            }
            try
            {
                int[] pair;
                if (Parties.TryGetValue(battleId, out pair) && pair != null)
                {
                    if (pair[0] == senderFaction)
                    {
                        return pair[1];
                    }
                    if (pair[1] == senderFaction)
                    {
                        return pair[0];
                    }
                }
                // 表里没有（比如主机重启过）就退回"当前这一场"。
                Battle b = _battle;
                if (b != null && b.Id == battleId)
                {
                    if (b.Attacker == senderFaction)
                    {
                        return b.Defender;
                    }
                    if (b.Defender == senderFaction)
                    {
                        return b.Attacker;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: other party lookup failed: " + e.Message);
            }
            return 0;
        }

        /// <summary>
        /// 主机收到"一端发给另一端"的战斗消息时调它：转给对面那一方。
        /// 返回 true = 已经转走（本机不要再处理）；false = 本机自己就是收件人（或者认不出来），照常处理。
        /// </summary>
        private static bool RelayToOtherParty(byte id, int senderFaction, int battleId, object message)
        {
            try
            {
                if (!Session.IsServer || message == null || senderFaction <= 0)
                {
                    return false;
                }
                int other = OtherParty(battleId, senderFaction);
                if (other <= 0)
                {
                    return false;
                }
                if (other == FactionState.LocalFactionId())
                {
                    return false; // 主机就是收件人 → 本机处理
                }
                RimLog.Message(Prefix + " battle relay id=" + id + " battle=" + battleId +
                               " from=" + senderFaction + " to=" + other + " (line format untouched)");
                SendToFaction(other, id, message);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle relay failed id=" + id + ": " + e.Message);
                return false;
            }
        }

        /// <summary>主机自己既是中转又是当事人时，本地就地把消息"投递"给自己。</summary>
        private static void HandleLocal(byte id, object message)
        {
            switch (id)
            {
                case BattleNet.IdRequest:
                    HandleRequest(null, message as BattleRequestMsg);
                    return;
                case BattleNet.IdRejected:
                    HandleRejected(message as BattleRejectedMsg);
                    return;
                case BattleNet.IdAccepted:
                    HandleAccepted(message as BattleAcceptedMsg);
                    return;
                case BattleNet.IdSnapshotAsk:
                    HandleSnapshotAsk(message as BattleSnapshotAskMsg);
                    return;
                case BattleNet.IdSnapshotSent:
                    HandleSnapshotSent(FactionState.LocalFactionId(), message as BattleSnapshotSentMsg);
                    return;
                case BattleNet.IdCopyReady:
                    HandleCopyReady(FactionState.LocalFactionId(), message as BattleCopyReadyMsg);
                    return;
                case BattleNet.IdDeployed:
                    HandleDeployed(FactionState.LocalFactionId(), message as BattleDeployedMsg);
                    return;
                case BattleNet.IdEnded:
                    HandleEnded(FactionState.LocalFactionId(), message as BattleEndedMsg);
                    return;
                case BattleNet.IdFreeze:
                    HandleFreeze(message as BattleFreezeMsg);
                    return;
                case BattleNet.IdReportOffer:
                    HandleReportOffer(FactionState.LocalFactionId(), message as BattleReportOfferMsg);
                    return;
                case BattleNet.IdReportFetch:
                    HandleReportFetch(FactionState.LocalFactionId(), message as BattleReportFetchMsg);
                    return;
                case BattleNet.IdReportChunk:
                    HandleReportChunk(FactionState.LocalFactionId(), message as BattleReportChunkMsg);
                    return;
                case BattleNet.IdReportDone:
                    HandleReportDone(FactionState.LocalFactionId(), message as BattleReportDoneMsg);
                    return;
                case BattleNet.IdReportClaim:
                    HandleReportClaim(FactionState.LocalFactionId(), message as BattleReportClaimMsg);
                    return;
                case BattleNet.IdRetreat:
                    HandleRetreat(FactionState.LocalFactionId(), message as BattleRetreatMsg);
                    return;
                case BattleNet.IdAbort:
                    HandleAbort(FactionState.LocalFactionId(), message as BattleAbortMsg);
                    return;
                case BattleNet.IdPhase:
                    HandlePhaseNote(message as BattlePhaseMsg);
                    return;
                default:
                    RimLog.Warning(Prefix + " battle: no local route for id=" + id);
                    return;
            }
        }
    }
}
