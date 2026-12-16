using System;
using System.Collections.Generic;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    internal static partial class BattleSession
    {
        // ================= 对外入口（MapEnter 调） =================

        /// <summary>
        /// 进攻方的入口，由 MapEnter.RequestEnter 在 intent=="attack" 时调用（MapEnter.cs:101）。
        /// 这里只做两件事：本地能不能打（有没有部队停在这一格），然后把请求发给主机。
        /// 真正能不能打由主机校验（在线判定只有主机有权威数据）。
        ///
        /// 2026-12-11 改判之后这条路只负责"发起"：打是在**防守方自己的真图**上打的，
        /// 本机接下来做的事是"把部队交出去 + 看对方那张图的镜像 + 用 PawnOrder 下令"。
        /// </summary>
        internal static bool RequestBattle(Settlement settlement, string intent)
        {
            try
            {
                if (settlement == null || settlement.Faction == null)
                {
                    return false;
                }
                int mine = FactionState.LocalFactionId();
                int target = settlement.Faction.loadID;
                if (mine == 0 || target == 0 || target == mine)
                {
                    return false;
                }
                if (!settlement.Tile.Valid)
                {
                    ErrorNote("这一格没有有效的地块编号，没法开战。");
                    return true;
                }
                if (_battle != null && _battle.Phase != Phase.Ended && _battle.Phase != Phase.Aborted)
                {
                    Note("你已经有一场战斗在处理中（#" + _battle.Id + "），等它收场。");
                    return true;
                }
                if (!HasCaravanAt(settlement.Tile.tileId))
                {
                    // 和进图同一条规矩：这一格上没你的队伍就没有"进攻"可言。
                    RimLog.Error(Prefix + " battle refused: no caravan of mine at tile=" + settlement.Tile.tileId);
                    ErrorNote("这块地上没有你的远行队，打不了。先把一队人停到那一格。");
                    return true;
                }
                int host = ServerFactionId();
                BattleRequestMsg req = new BattleRequestMsg
                {
                    RequesterFactionId = mine,
                    TargetFactionId = target,
                    TileId = settlement.Tile.tileId,
                    Intent = string.IsNullOrEmpty(intent) ? "attack" : intent,
                };
                if (Session.IsServer)
                {
                    // 主机自己就是进攻方：不走网络，直接进受理（号与在线校验仍然在主机这一端）。
                    RimLog.Message(Prefix + " battle: host is the attacker, handling the request locally tile=" +
                                   req.TileId + " target=" + target);
                    HandleRequest(null, req);
                    return true;
                }
                if (host <= 0)
                {
                    RimLog.Warning(Prefix + " battle: host faction unknown, request still sent to the host link");
                }
                _battle = new Battle
                {
                    Id = 0,
                    Tile = settlement.Tile.tileId,
                    Attacker = mine,
                    Defender = target,
                    AttackerName = LocalName(),
                    DefenderName = settlement.Faction.Name ?? "对方",
                    Phase = Phase.Requested,
                    StartedMs = NowMs(),
                    DeadlineMs = NowMs() + 15000L,
                };
                RimLog.Message(Prefix + " battle: request made tile=" + _battle.Tile + " mine=" + mine +
                               " target=" + target + " host=" + host);
                SendToFaction(host, BattleNet.IdRequest, req);
                Note("已向主机请求开战（地块 " + _battle.Tile + "），等它校验对方在不在线。");
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle request failed: " + e);
                return true;
            }
        }

        /// <summary>
        /// 本地输入要不要拒。**2026-12-11 改判之后恒为 false**。
        ///
        /// 旧含义："我是防守方且正在被冻结" —— 那时战斗在服务端副本里打，防守方本地要冻住。
        /// 新规（B′1）：防守方就在**自己的真图**上打，不摘图、不停 tick、不挡输入，所以没有冻结这回事，
        /// 旧的冻结闸（Patches.cs 那一整套）整段删掉了。
        /// 这个属性只剩一个调用方：MapEnter.RequestEnter 的门口闸（MapEnter.cs:78，那个文件不在本轮
        /// 可改范围）。口径按 fail-open 恒为 false —— 战斗期间你当然可以照常进别的图。
        /// </summary>
        internal static bool FrozenInputBlocked
        {
            get { return false; }
        }

        // ================= 主机：受理与校验（不裁判，只派号 + 校验 + 记两方） =================

        private static void HandleRequest(NetPeer peer, BattleRequestMsg req)
        {
            try
            {
                if (!Session.IsServer || req == null)
                {
                    return;
                }
                int local = FactionState.LocalFactionId();
                int requester = req.RequesterFactionId;
                // 身份：星形拓扑下客户端只连得上主机，所以"这条连接属于哪个派系"就是权威。
                // peer == null 表示主机自己在请求（合法场景，见 MapEnter.RequesterTrusted 的注释）。
                if (peer != null)
                {
                    int claimed;
                    if (!PlayerFactionSync.TryGetAssignedFactionId(peer, out claimed) || claimed == 0)
                    {
                        Reject(req, requester, "主机还没认出你的派系（握手没完成）。");
                        return;
                    }
                    if (claimed != requester)
                    {
                        Reject(req, requester, "身份校验没通过：这条连接不是你自称的那个派系。");
                        return;
                    }
                }
                else if (requester != local)
                {
                    Reject(req, requester, "身份校验没通过：本机请求里的派系不是自己。");
                    return;
                }
                if (req.TileId < 0 || !new PlanetTile(req.TileId).Valid)
                {
                    Reject(req, requester, "地块编号无效。");
                    return;
                }
                if (req.TargetFactionId == 0 || req.TargetFactionId == requester)
                {
                    Reject(req, requester, "目标派系无效。");
                    return;
                }
                if (!string.IsNullOrEmpty(req.Intent) &&
                    !string.Equals(req.Intent, "attack", StringComparison.Ordinal))
                {
                    // 访问（visit）还是走原来的进图链路，不进这张状态机。
                    Reject(req, requester, "只有进攻要经过战斗会话（访问还是原来的进图流程）。");
                    return;
                }
                // 用户规矩 7（B1/O1）：离线玩家的领地不得被进攻（发起时校验）。
                // 用户规矩 2：不在线直接拒绝并给明确提示，不许静默失败。
                // 主机是唯一知道"谁连着、谁有心跳"的一端，所以这一条只能留在主机。
                if (!FactionState.IsOnlineLocal(req.TargetFactionId))
                {
                    RimLog.Message(Prefix + " battle: target offline, refused target=" + req.TargetFactionId +
                                   " tile=" + req.TileId + " requester=" + requester);
                    Reject(req, requester, FactionName(req.TargetFactionId) +
                           " 现在不在线，不能开战（他的领地在他上线前是受保护的）。");
                    return;
                }
                if (_battle != null && _battle.Id > 0 &&
                    _battle.Phase != Phase.Ended && _battle.Phase != Phase.Aborted)
                {
                    Reject(req, requester, "已经有一场战斗在处理中（#" + _battle.Id + "），等它收场。");
                    return;
                }
                Battle b = new Battle
                {
                    Id = NewBattleId(),
                    Tile = req.TileId,
                    Attacker = requester,
                    Defender = req.TargetFactionId,
                    AttackerName = FactionName(requester),
                    DefenderName = FactionName(req.TargetFactionId),
                    Phase = Phase.Accepted,
                    StartedMs = NowMs(),
                    DeadlineMs = NowMs() + SnapshotWaitMs,
                };
                _battle = b;
                RecordParties(b.Id, b.Attacker, b.Defender);
                RimLog.Message(Prefix + " battle accepted id=" + b.Id + " tile=" + b.Tile +
                               " attacker=" + b.Attacker + "(" + b.AttackerName + ")" +
                               " defender=" + b.Defender + "(" + b.DefenderName + ")" +
                               " - 战斗在图主自己的真图上打，主机只派号 + 中转 + 存检查点");
                // 102 给双方：谁都别猜号，也谁都别猜对面是谁。
                BattleAcceptedMsg accepted = new BattleAcceptedMsg
                {
                    BattleId = b.Id,
                    TileId = b.Tile,
                    AttackerFactionId = b.Attacker,
                    DefenderFactionId = b.Defender,
                    AttackerName = b.AttackerName,
                    DefenderName = b.DefenderName,
                };
                SendToFaction(b.Attacker, BattleNet.IdAccepted, accepted);
                SendToFaction(b.Defender, BattleNet.IdAccepted, accepted);
                // 103 给防守方：开打前一刻把整图快照存一份到主机硬盘当检查点（B′3）。
                SendToFaction(b.Defender, BattleNet.IdSnapshotAsk, new BattleSnapshotAskMsg
                {
                    BattleId = b.Id,
                    TileId = b.Tile,
                    AttackerFactionId = b.Attacker,
                });
                return;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: handle request failed: " + e);
            }
        }

        private static void Reject(BattleRequestMsg req, int requester, string reason)
        {
            try
            {
                RimLog.Message(Prefix + " battle REJECTED tile=" + (req == null ? -1 : req.TileId) +
                               " requester=" + requester + " reason=" + reason);
                if (requester <= 0)
                {
                    return;
                }
                SendToFaction(requester, BattleNet.IdRejected, new BattleRejectedMsg
                {
                    BattleId = 0,
                    TileId = req == null ? -1 : req.TileId,
                    RequesterFactionId = requester,
                    TargetFactionId = req == null ? 0 : req.TargetFactionId,
                    Reason = reason ?? "",
                });
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: reject send failed: " + e.Message);
            }
        }

        // ================= 各端的 100–116 分支 =================

        private static void HandleRejected(BattleRejectedMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            int mine = FactionState.LocalFactionId();
            RimLog.Message(Prefix + " battle rejected tile=" + msg.TileId + " reason=" + msg.Reason);
            if (_battle != null && _battle.Phase == Phase.Requested)
            {
                _battle.Phase = Phase.Aborted;
                _battle.Outcome = "aborted";
                _battle = null; // 没开打，什么资产都没动
            }
            if (msg.RequesterFactionId == mine || msg.RequesterFactionId == 0)
            {
                // 用户规矩 2：明确告诉玩家为什么打不了，不许静默失败。
                FailDialog("开战不了", string.IsNullOrEmpty(msg.Reason) ? "主机没有说明原因。" : msg.Reason);
            }
        }

        /// <summary>
        /// 102 受理。进攻方在这里拿到战斗号；防守方在这里得到"你要被打"的通知
        /// （真正干活的是紧接着的 103：存开打前的检查点）。
        ///
        /// 主机自己既是当事人时这条会走本机回路（HandleLocal）：那时 _battle 已经是主机那份
        /// 带号的状态机现场，**不许**在这里把它退回上一格（旧实现踩过这个坑：
        /// 退回 Phase 之后 Tick 就再也不推进了）。
        /// </summary>
        private static void HandleAccepted(BattleAcceptedMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            int mine = FactionState.LocalFactionId();
            bool attacker = msg.AttackerFactionId == mine;
            bool defender = msg.DefenderFactionId == mine;
            if (!attacker && !defender)
            {
                return;
            }
            Battle b = _battle;
            bool alreadyKnown = b != null && b.Id > 0 && b.Id == msg.BattleId &&
                                b.Phase != Phase.Idle && b.Phase != Phase.Requested;
            if (!alreadyKnown)
            {
                if (b == null || (b.Id != 0 && b.Id != msg.BattleId))
                {
                    b = new Battle();
                    _battle = b;
                }
                b.Id = msg.BattleId;
                b.Tile = msg.TileId;
                b.Attacker = msg.AttackerFactionId;
                b.Defender = msg.DefenderFactionId;
                b.AttackerName = msg.AttackerName ?? "";
                b.DefenderName = msg.DefenderName ?? "";
                b.StartedMs = NowMs();
                b.Phase = Phase.Accepted;
                b.DeadlineMs = NowMs() + SnapshotWaitMs;
            }
            RimLog.Message(Prefix + " battle accepted (local) id=" + b.Id + " tile=" + b.Tile +
                           " role=" + (attacker ? "attacker" : "defender") +
                           " alreadyKnown=" + alreadyKnown);
            if (attacker)
            {
                Note("主机受理了这次进攻（#" + b.Id + "）。等对方把开打前的检查点存好（他会通知你），" +
                     "然后你把部队交出去、看对方那张图的镜像。");
            }
            else
            {
                Note(b.AttackerName + " 正在进攻你的领地（#" + b.Id + "）。战斗在你自己的图上打：" +
                     "先把开打前的检查点存到主机硬盘，然后你就一直在自己的图上指挥。");
            }
        }

        /// <summary>
        /// 103 防守方：**开打前一刻把整图快照存一份到主机硬盘**（B′3），存完回 104。
        /// 存不下来就当场中止这一场（不带着半份快照往下走，也绝不因为存不下来去动任何资产）。
        /// 这一步做完，防守方就一直在**自己的真图**上打，直到收场。
        /// </summary>
        private static void HandleSnapshotAsk(BattleSnapshotAskMsg msg)
        {
            try
            {
                if (msg == null)
                {
                    return;
                }
                int mine = FactionState.LocalFactionId();
                Battle b = _battle;
                if (b == null || b.Id != msg.BattleId)
                {
                    SendToFaction(ServerFactionId(), BattleNet.IdSnapshotSent, new BattleSnapshotSentMsg
                    {
                        BattleId = msg.BattleId,
                        TileId = msg.TileId,
                        Ok = false,
                        Reason = "这一端不知道这场战斗（#" + msg.BattleId + "）。",
                    });
                    return;
                }
                if (b.Defender != mine)
                {
                    // 只有图主存检查点；别的一端收到 103 只记一行。
                    RimLog.Warning(Prefix + " battle checkpoint: 103 arrived but this end is not the defender " +
                                   "of battle #" + b.Id + " (defender=" + b.Defender + " local=" + mine + ")");
                    return;
                }
                Map own = OwnRealMapAt(msg.TileId);
                if (own == null)
                {
                    RimLog.Error(Prefix + " battle checkpoint: no map of mine at tile=" + msg.TileId);
                    SendToFaction(ServerFactionId(), BattleNet.IdSnapshotSent, new BattleSnapshotSentMsg
                    {
                        BattleId = msg.BattleId,
                        TileId = msg.TileId,
                        Ok = false,
                        Reason = "这一格上我这边没有地图（可能还没生成），存不出开打前的检查点。",
                    });
                    return;
                }
                b.OwnMap = own;
                b.AttackerPawnsBefore = CountPawns(own, b.Attacker, false);
                string why;
                if (!TakeCheckpoint(b, own, out why))
                {
                    RimLog.Error(Prefix + " battle checkpoint: 存不下去 id=" + b.Id + " tile=" + msg.TileId +
                                 " why=" + why);
                    SendToFaction(ServerFactionId(), BattleNet.IdSnapshotSent, new BattleSnapshotSentMsg
                    {
                        BattleId = msg.BattleId,
                        TileId = msg.TileId,
                        Ok = false,
                        Reason = "开打前的检查点存不下去：" + why,
                    });
                    Abort(b, "开打前的检查点没能存到主机硬盘（" + why + "）。这一场没有开打，双方的东西都没有动。");
                    return;
                }
                SendToFaction(ServerFactionId(), BattleNet.IdSnapshotSent, new BattleSnapshotSentMsg
                {
                    BattleId = msg.BattleId,
                    TileId = msg.TileId,
                    Label = b.CheckpointLabel,
                    Ok = true,
                    Reason = "",
                });
                b.Phase = Phase.Checkpointed;
                b.DeadlineMs = NowMs() + DeployWaitMs;
                RimLog.Message(Prefix + " battle checkpoint stored id=" + b.Id + " tile=" + msg.TileId +
                               " ownIndex=" + own.Index + " label=" + b.CheckpointLabel +
                               " file=" + b.CheckpointFile + " attackerPawnsAlreadyHere=" + b.AttackerPawnsBefore);
                Note("开打前的检查点已经存好了（#" + b.Id + "）。战斗就在你自己的这张图上打，你这边是唯一计算者；" +
                     "对方看到的是你这张图的镜像。");
                // 检查点存完**才**叫攻方交部队（105）：顺序反了的话，攻方的人可能先落到图上，
                // 那份"开打前一刻"的快照里就会混进进攻方的兵。
                SendViewSignal(b);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: snapshot ask failed: " + e);
            }
        }

        /// <summary>104 主机：防守方说检查点已经发出来了。主机据此把状态推到"检查点已存"。</summary>
        private static void HandleSnapshotSent(int senderFaction, BattleSnapshotSentMsg msg)
        {
            if (msg == null || !Session.IsServer)
            {
                return;
            }
            Battle b = _battle;
            if (b == null || b.Id != msg.BattleId)
            {
                return;
            }
            if (senderFaction != 0 && senderFaction != b.Defender)
            {
                RimLog.Warning(Prefix + " battle checkpoint: reply from faction=" + senderFaction +
                               " but the defender is " + b.Defender + " - ignored");
                return;
            }
            if (!msg.Ok)
            {
                Abort(b, "开打前的检查点没能存到主机硬盘（" + (string.IsNullOrEmpty(msg.Reason) ? "原因不明" : msg.Reason) +
                         "）。这一场没有开打，双方的东西都没有动。");
                return;
            }
            b.CheckpointLabel = msg.Label ?? "";
            b.CheckpointStored = true;
            // 本机就是防守方时 b.CheckpointFile 已经是本机那份的路径；别拿一个空串把它盖掉。
            string found = FindCheckpointFile(b);
            if (!string.IsNullOrEmpty(found))
            {
                b.CheckpointFile = found;
            }
            b.Phase = Phase.Checkpointed;
            b.DeadlineMs = NowMs() + DeployWaitMs;
            RimLog.Message(Prefix + " battle checkpoint confirmed id=" + b.Id + " tile=" + b.Tile +
                           " from=" + senderFaction + " label=" + b.CheckpointLabel +
                           " fileOnThisDisk=" + (string.IsNullOrEmpty(b.CheckpointFile) ? "(还没落盘/就在本机)" : b.CheckpointFile) +
                           " - 分块还在路上时这一步可能先到，删快照时会按 label 再找一次");
        }

        /// <summary>105 进攻方：防守方说"我的真图正在以镜像形式送给你看"。</summary>
        private static void HandleCopyReady(int senderFaction, BattleCopyReadyMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            if (Session.IsServer && RelayToOtherParty(BattleNet.IdCopyReady, senderFaction, msg.BattleId, msg))
            {
                return;
            }
            Battle b = _battle;
            if (b == null || b.Id != msg.BattleId || !IsAttackerHere(b))
            {
                return;
            }
            if (b.Phase == Phase.Checkpointed || b.Phase == Phase.Fighting)
            {
                RimLog.Message(Prefix + " battle: 105 repeated id=" + b.Id + " - ignored");
                return;
            }
            b.Phase = Phase.Checkpointed;
            b.DeadlineMs = NowMs() + DeployWaitMs;
            RimLog.Message(Prefix + " battle view on its way id=" + b.Id + " tile=" + b.Tile);
            Note("对方的检查点存好了（#" + b.Id + "）。现在把部队交过去；你之后看到的会是对方那张图的镜像 —— " +
                 "那张图由他计算，你的人在他图上做事，下令照旧。");
            // 105 = "检查点存完了，把部队交过来"。部队交出去之后，图主才会把真图发过来当镜像。
            if (!b.TroopsPublished)
            {
                PublishAttackTroops(b);
            }
        }

        /// <summary>106 双方进场：进攻方收到通知；主机记账（用来判"防守方卡住没有"）。</summary>
        private static void HandleDeployed(int senderFaction, BattleDeployedMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            if (Session.IsServer && RelayToOtherParty(BattleNet.IdDeployed, senderFaction, msg.BattleId, msg))
            {
                // 主机只是中转：顺手把状态记成"打起来了"，之后判"防守方掉线/卡住"要靠它。
                Battle host = _battle;
                if (host != null && host.Id == msg.BattleId)
                {
                    host.Phase = Phase.Fighting;
                    host.DeadlineMs = NowMs() + FightTimeoutMs + HostStuckSlackMs;
                }
                return;
            }
            Battle b = _battle;
            if (b == null || b.Id != msg.BattleId)
            {
                return;
            }
            b.Phase = Phase.Fighting;
            b.DeadlineMs = NowMs() + FightTimeoutMs;
            RimLog.Message(Prefix + " battle deployed id=" + b.Id + " tile=" + b.Tile +
                           " attackerPawns=" + msg.AttackerPawns + " defenderPawns=" + msg.DefenderPawns);
            if (IsAttackerHere(b))
            {
                Note("双方都进场了，开打（#" + b.Id + "）。你的人由你在他们身上下的命令驱动。");
            }
            else if (IsDefenderHere(b))
            {
                Note("开打（#" + b.Id + "）。这场仗在你自己的图上算，你是唯一计算者。");
            }
        }

        /// <summary>
        /// 107 打完了。**产生这一条的是防守方**（它算的胜负）；主机收到就把检查点删掉（B′4），
        /// 然后把这条转给进攻方。进攻方收到之后把镜像图收掉。
        /// </summary>
        private static void HandleEnded(int senderFaction, BattleEndedMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            // 主机：正常收尾 → 删检查点。就算主机只是中转，这一步也必须做（B′4）。
            if (Session.IsServer)
            {
                HostCheckpointOnEnd(msg.BattleId, senderFaction, true);
            }
            if (Session.IsServer && RelayToOtherParty(BattleNet.IdEnded, senderFaction, msg.BattleId, msg))
            {
                Battle host = _battle;
                if (host != null && host.Id == msg.BattleId)
                {
                    host.Phase = Phase.Ended;
                    host.Outcome = msg.Outcome ?? "";
                }
                return;
            }
            Battle b = _battle;
            if (b == null || b.Id != msg.BattleId)
            {
                return;
            }
            if (b.Phase == Phase.Ended || b.Phase == Phase.Aborted)
            {
                return;
            }
            b.Phase = Phase.Ended;
            b.Outcome = msg.Outcome ?? "";
            RimLog.Message(Prefix + " battle ended id=" + b.Id + " outcome=" + b.Outcome +
                           " summary=" + msg.Summary + " from=" + senderFaction);
            if (!IsDefenderHere(b))
            {
                // 防守方自己就是产战报的那一端，它在 Finish 里已经弹过自己那一份了。
                Note("战斗 #" + b.Id + " 结束：" + (string.IsNullOrEmpty(msg.Summary) ? b.Outcome : msg.Summary));
            }
            MapEnter.SetHandoverWindow(0L);
            // 进攻方：把手里的镜像图收掉（防守方那边的真图一个字都不动）。
            CleanupLocalMirror(b);
        }

        /// <summary>
        /// 108 冻结/解冻。**改判之后这条不驱动任何逻辑**：防守方在自己的真图上打，不摘图、不冻 tick。
        /// 号与线格式保留（B′7 不动线格式，方便反悔），收到只记日志。
        /// </summary>
        private static void HandleFreeze(BattleFreezeMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            RimLog.Message(Prefix + " battle freeze message ignored battle=" + msg.BattleId +
                           " tile=" + msg.TileId + " on=" + msg.On + " reason=" + msg.Reason +
                           " (冻结闸已按 2026-12-11 改判删除：战斗在图主自己的真图上打)");
        }

        private static void HandlePhaseNote(BattlePhaseMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            RimLog.Message(Prefix + " battle phase id=" + msg.BattleId + " phase=" + msg.Phase +
                           " note=" + msg.Note);
        }

        /// <summary>
        /// 116 异常收尾。发起人可能是防守方（它自己那台机器上出事了/超时了）也可能是进攻方
        /// （交不出部队）。主机收到之后：① 按发起人决定检查点删不删；② 原样转给另一方。
        ///
        /// **「用快照还原」还没有机制**（本机没有任何"把我这张真图换成这个文件"的入口，见回执的
        /// 问题清单），所以：防守方那台机器还活着时，它自己知道这一场作废、地图没坏 → 快照没用了，删；
        /// 防守方不在（掉线/崩了）时，那份快照就是开打前唯一的一份 → **留着不删**，并打一行 Error。
        /// </summary>
        private static void HandleAbort(int senderFaction, BattleAbortMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            RimLog.Warning(Prefix + " battle aborted id=" + msg.BattleId + " tile=" + msg.TileId +
                           " from=" + senderFaction + " reason=" + msg.Reason);
            if (Session.IsServer)
            {
                HostCheckpointOnEnd(msg.BattleId, senderFaction, false);
                if (RelayToOtherParty(BattleNet.IdAbort, senderFaction, msg.BattleId, msg))
                {
                    Battle host = _battle;
                    if (host != null && host.Id == msg.BattleId)
                    {
                        host.Phase = Phase.Aborted;
                        host.Outcome = "aborted";
                    }
                    return;
                }
            }
            Battle b = _battle;
            if (b != null && (msg.BattleId == 0 || b.Id == msg.BattleId))
            {
                b.Phase = Phase.Aborted;
                b.Outcome = "aborted";
                CleanupLocalMirror(b);
                b.OwnMap = null;
                b.Mirror = null;
                MapEnter.SetHandoverWindow(0L);
            }
            // 用户规矩 8：失败必须说清原因，而且要说清"你的东西没被动"。
            ErrorNote("战斗取消：" + (string.IsNullOrEmpty(msg.Reason) ? "原因不明" : msg.Reason) +
                      "（你的资产没有被改动）");
        }

        /// <summary>
        /// 114 请求撤退/收场。**收场由防守方（图主）定**，所以这条最终要落在防守方那一端。
        /// </summary>
        private static void HandleRetreat(int senderFaction, BattleRetreatMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            if (Session.IsServer && RelayToOtherParty(BattleNet.IdRetreat, senderFaction, msg.BattleId, msg))
            {
                return;
            }
            Battle b = _battle;
            if (b == null || b.Id != msg.BattleId)
            {
                return;
            }
            int who = senderFaction != 0 ? senderFaction : msg.FactionId;
            RimLog.Message(Prefix + " battle: retreat requested by faction=" + who);
            if (!IsDefenderHere(b))
            {
                // 只有图主是结算的权威；这一端只记日志。
                RimLog.Message(Prefix + " battle: retreat noted on a non-defender end (the map owner settles)");
                return;
            }
            if (who == b.Attacker)
            {
                Finish(b, "defender", b.AttackerName + " 撤了。");
            }
            else if (who == b.Defender)
            {
                Finish(b, "attacker", b.DefenderName + " 撤了。");
            }
        }

        // ================= Tick 驱动 =================

        internal static void Tick()
        {
            try
            {
                if (!InGame())
                {
                    return;
                }
                long now = NowMs();
                Battle b = _battle;
                // 三个角色可以重叠（主机自己也可能就是攻方或守方），重叠时各走各的分支。
                if (Session.IsServer)
                {
                    HostTick(b, now);
                }
                if (b != null)
                {
                    if (IsDefenderHere(b))
                    {
                        DefenderTick(b, now);
                    }
                    else if (IsAttackerHere(b))
                    {
                        AttackerTick(b, now);
                    }
                }
                ReportOfferTick(now);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle tick failed: " + e);
            }
        }

        /// <summary>主机：只做"没有别人能做"的那几件事 —— 等检查点、判防守方掉线/卡住。</summary>
        private static void HostTick(Battle b, long now)
        {
            if (b == null || b.Id <= 0)
            {
                return;
            }
            int local = FactionState.LocalFactionId();
            switch (b.Phase)
            {
                case Phase.Accepted:
                    {
                        if (b.CheckpointStored)
                        {
                            b.Phase = Phase.Checkpointed;
                            b.DeadlineMs = now + DeployWaitMs;
                            break;
                        }
                        if (now >= b.DeadlineMs)
                        {
                            Abort(b, "等开打前的检查点超时（" + (SnapshotWaitMs / 1000) + " 秒）。" +
                                     "那张图没有被改动，进攻方的人也还在他自己的世界地图上。");
                        }
                        break;
                    }
                case Phase.Checkpointed:
                    {
                        // 防守方自己那台机器也在等同一个窗口，它那台会先收场；这里只是主机端的兜底。
                        if (b.Defender != local && now >= b.DeadlineMs)
                        {
                            Abort(b, "防守方没能开打（" + (DeployWaitMs / 1000) + " 秒）。双方的东西都还在原地。");
                        }
                        break;
                    }
                case Phase.Fighting:
                    {
                        // O2 作废：防守方掉线不再由服务端 AI 接管，按 B′5 异常收尾。
                        if (b.Defender != local && !FactionState.IsOnlineLocal(b.Defender))
                        {
                            HostDefenderGone(b, "防守方掉线");
                            break;
                        }
                        if (b.Defender != local && now >= b.DeadlineMs)
                        {
                            HostDefenderGone(b, "防守方一直没给结论（卡住/打了太久）");
                        }
                        break;
                    }
                default:
                    break;
            }
        }

        /// <summary>
        /// 防守方（图主）：在自己的真图上驱动整场仗。
        /// 它等的"攻方部队到了没有"用的就是图上真实的人 —— AcceptTroops 由传输管道自己落地，
        /// 不经过本模块，所以这里只能看图上现在有几个攻方的人。
        /// </summary>
        private static void DefenderTick(Battle b, long now)
        {
            if (b.Phase == Phase.Idle || b.Phase == Phase.Accepted)
            {
                // 103 还没到：这一场还什么都没开始（没存检查点、没开打），等它。不许在这里判"图没了"。
                return;
            }
            if (b.OwnMap == null || !MapAlive(b.OwnMap))
            {
                // 自己的真图不在了（换局/读档）：只能中止。绝不因为图不在了去动任何资产。
                Abort(b, "防守方自己的地图不在了（换局或读档？）。");
                return;
            }
            switch (b.Phase)
            {
                case Phase.Checkpointed:
                    {
                        int here = CountPawns(b.OwnMap, b.Attacker, false);
                        if (here > b.AttackerPawnsBefore)
                        {
                            b.DeployedAttackerPawns = here - b.AttackerPawnsBefore;
                            SnapshotBaseline(b);
                            // 105 已经在 HandleSnapshotAsk 里发过了（"检查点存好了，把部队交过来"）。
                            // 地图要等到攻方的人真的落在图上之后才发 —— 和「访问」那条链路一样：先部队后地图。
                            OpenViewForAttacker(b);
                            b.Phase = Phase.Fighting;
                            b.DeadlineMs = now + FightTimeoutMs;
                            RimLog.Message(Prefix + " battle deployed id=" + b.Id + " attackerPawns=" + here +
                                           " defenderPawns=" + CountPawns(b.OwnMap, b.Defender, false));
                            SendToFaction(b.Attacker, BattleNet.IdDeployed, new BattleDeployedMsg
                            {
                                BattleId = b.Id,
                                TileId = b.Tile,
                                AttackerPawns = here,
                                DefenderPawns = CountPawns(b.OwnMap, b.Defender, false),
                            });
                            SendPhase(b, "fighting", "双方入场完成");
                            Note("开打（#" + b.Id + "）。这场仗在你自己的图上算，你是唯一计算者；" +
                                 "对方看到的是你这张图的镜像。");
                            break;
                        }
                        // 攻方的部队还没落地：这一段什么都不发，只等（和「访问」那条链路一样先部队后地图）。
                        if (now >= b.DeadlineMs)
                        {
                            Abort(b, "进攻方的部队没有落到你的图上（" + (DeployWaitMs / 1000) +
                                     " 秒）。人还在他自己的世界地图上，没有损失。");
                        }
                        break;
                    }
                case Phase.Fighting:
                    {
                        int atk = CountPawns(b.OwnMap, b.Attacker, true);
                        int def = CountPawns(b.OwnMap, b.Defender, true);
                        if (atk == 0 && def == 0)
                        {
                            Finish(b, "timeout", "双方都没有还能继续战斗的人了。");
                            return;
                        }
                        if (atk == 0)
                        {
                            Finish(b, "defender", "进攻方全部倒下。");
                            return;
                        }
                        if (def == 0)
                        {
                            Finish(b, "attacker", "守军全部倒下。");
                            return;
                        }
                        if (now >= b.DeadlineMs)
                        {
                            Finish(b, "timeout", "打了 " + (FightTimeoutMs / 60000L) +
                                                 " 分钟，按超时收场（守军还在）。");
                        }
                        break;
                    }
                default:
                    break;
            }
        }

        /// <summary>进攻方：把部队交出去、把对方的镜像图记下来、等收场。胜负不由它算。</summary>
        private static void AttackerTick(Battle b, long now)
        {
            switch (b.Phase)
            {
                case Phase.Requested:
                    {
                        if (now >= b.DeadlineMs)
                        {
                            RimLog.Warning(Prefix + " battle: no answer from the host yet id=0 tile=" + b.Tile +
                                           " - still waiting for 102/101");
                            b.DeadlineMs = now + 15000L;
                        }
                        break;
                    }
                case Phase.Accepted:
                    {
                        // 等防守方存完检查点并回 105（"把部队交过来"）。这一段不发任何东西。
                        if (now >= b.DeadlineMs)
                        {
                            RimLog.Warning(Prefix + " battle: accepted but no 105 from the owner yet id=" + b.Id +
                                           " tile=" + b.Tile + " - still waiting (nothing sent)");
                            b.DeadlineMs = now + 30000L;
                        }
                        break;
                    }
                case Phase.Checkpointed:
                    {
                        if (now >= b.DeadlineMs)
                        {
                            RimLog.Warning(Prefix + " battle: troops sent but the owner's map mirror is not here yet " +
                                           "id=" + b.Id + " tile=" + b.Tile +
                                           " (the caravan/map state stays as it is until its map arrives)");
                            b.DeadlineMs = now + 30000L;
                        }
                        break;
                    }
                case Phase.Fighting:
                    {
                        if (now >= b.DeadlineMs)
                        {
                            RimLog.Warning(Prefix + " battle: still waiting for the owner end id=" + b.Id +
                                           " phase=" + b.Phase +
                                           " - the caravan/map state is unchanged until its map arrives");
                            b.DeadlineMs = now + 30000L;
                        }
                        break;
                    }
                default:
                    break;
            }
            // 镜像图落到本机就记住它：收场时靠它把图收掉（按引用认，绝不按 tile 认）。
            if (b.Mirror == null && b.Tile >= 0)
            {
                Map m = MirrorAt(b.Tile);
                if (m != null)
                {
                    b.Mirror = m;
                    MirrorStream.NoteViewer(b.Tile, FactionState.LocalFactionId());
                    RimLog.Message(Prefix + " battle: the owner's map mirror arrived index=" + m.Index +
                                   " tile=" + b.Tile + " (this end only draws it; the owner computes it)");
                }
            }
        }

        /// <summary>
        /// 进攻方：把这一格上自己的远行队交给图主（intent="attack"）。
        /// 和「访问」用的是同一个函数、同一条管道：图主 AcceptTroops 落到**他自己的真图**上，
        /// 并按 intent 挂 LordJob_AssaultColony（MapTransfer.AttachArrivalLord）。
        /// </summary>
        private static void PublishAttackTroops(Battle b)
        {
            b.TroopsPublished = true; // 先置位：失败也不许每帧重发一遍 15 MB
            try
            {
                // MapEnter.OnMirrorLoaded 只给"本机请求过的 tile"切镜头 + 撤远行队；
                // 这条路不经过 MapEnter.RequestEnter，所以这里补一笔。
                MapEnter.NotePendingTile(b.Tile);
                // 整图 15 MB 实测 28 秒，默认 30 秒的交接窗口必然踩线（见 MapEnter.SetHandoverWindow）。
                MapEnter.SetHandoverWindow(300000L);
                bool sent = MapTransfer.PublishLocalTroops(b.Tile, "attack");
                if (!sent)
                {
                    RimLog.Error(Prefix + " battle: no troops of mine at tile=" + b.Tile +
                                 " - aborting, caravan kept");
                    SendToFaction(ServerFactionId(), BattleNet.IdRetreat, new BattleRetreatMsg
                    {
                        BattleId = b.Id,
                        FactionId = FactionState.LocalFactionId(),
                    });
                    SendToFaction(ServerFactionId(), BattleNet.IdAbort, new BattleAbortMsg
                    {
                        BattleId = b.Id,
                        TileId = b.Tile,
                        Reason = "进攻方这一格上没有可交出的部队。",
                    });
                    ErrorNote("这一格上没有你的队伍，这次进攻作废（你的东西一件没动）。");
                    return;
                }
                RimLog.Message(Prefix + " battle: troops handed over id=" + b.Id + " tile=" + b.Tile +
                               " - waiting for the owner's map mirror");
                Note("部队已经交给对方了，等他把他那张图的镜像送过来。");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: publishing the attack troops failed: " + e);
            }
        }
    }
}
