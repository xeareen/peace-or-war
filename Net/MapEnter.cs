using System;
using System.Collections.Generic;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// The "enter another player's map" chain. Vanilla generates a settlement map locally the
    /// moment a caravan arrives (SettlementUtility.Attack -> AttackNow -> GetOrGenerateMap), which
    /// leaves two players fighting on two different maps. Here that local generation is suppressed
    /// for a settlement owned by another player, and the two halves that already work are wired in:
    ///
    ///   1. requester -> host -> owner : IdMapEnterRequest (tile + intent)
    ///   2. owner -> everyone         : the map at that tile, as Kind=="map" on 45/46/47
    ///   3. requester -> owner        : the caravan, as Kind=="troops", landed on that same tile
    ///
    /// Deliberately NOT done here: the requester never loads or ticks the owner's map as its own
    /// map. It stays a frozen mirror (MapMirror). The tile's owner is the only计算者 for pawns
    /// standing on it — that is the rule the user set.
    /// </summary>
    internal static class MapEnter
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>
        /// One outstanding request per tile. Two reasons, both from the user: the same map must not
        /// be asked for twice (attack then visit asked twice for one map), and a second click while
        /// the first is still in flight must not queue another 16 MB shipment.
        /// </summary>
        private static readonly Dictionary<int, long> Pending = new Dictionary<int, long>();

        /// <summary>
        /// Tiles whose map has already been received and loaded here. Asking again for the same
        /// tile must NOT ship another copy (the 2026-12-02 21:00 run asked three times and ended
        /// up with maps=4 and three 5.7 MB files); it just steps into the map we already hold.
        /// </summary>
        private static readonly Dictionary<int, Map> Held = new Dictionary<int, Map>();

        private const long PendingTtlMs = 120000L;

        /// <summary>
        /// Entry point for both intents. Called from the vanilla-arrival gate (attack) and from the
        /// "访问" gizmo (visit). Anything that is not another player's settlement is left alone.
        /// </summary>
        internal static bool RequestEnter(Settlement settlement, string intent)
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
                int tile = settlement.Tile.tileId;
                // Tile 0 is a legal planet tile (the client did land there on 2026-12-02 20:51),
                // so the sentinel for "no tile" is -1 and validity comes from PlanetTile.Valid.
                if (!settlement.Tile.Valid)
                {
                    RimLog.Error(Prefix + " map enter: settlement tile invalid, request dropped");
                    return true;
                }
                bool atWar = FactionState.IsAtWar(mine, target);
                // 冻结期间不许再发起任何进图/进攻（战斗冻结的输入面补一块）。
                // 地图上的点击已经由 BattleSession 的补丁挡在地图这一层，但世界层那排 gizmo 是另一条路
                // （WorldGizmoUtility.WorldUIOnGUI 不经过 WorldInterface.HandleLowPriorityInput）。
                // 而冻结期间防守方自己那张图被暂时摘在 Current.Game.Maps 之外，
                // 下面任何走 MapTransfer.ColonyAt / PublishLocalTroops 的链路都会拿不到它 ——
                // 与其让这次进图走到半路超时、再弹"进图失败"，不如在门口就拒掉。
                if (BattleSession.FrozenInputBlocked)
                {
                    RimLog.Message(Prefix + " map enter blocked: the local world is frozen by a battle, tile=" +
                                   tile + " intent=" + (intent ?? ""));
                    Note("战斗进行中，你的本地世界被冻结了，打完之后才能再进图。");
                    return true;
                }
                // An undeclared attack is legal (the user asked for the button to stay clickable and
                // the penalty to be paid on confirmation), so only the peaceful entry is gated.
                if (string.Equals(intent, "visit", StringComparison.Ordinal) && atWar)
                {
                    RimLog.Message(Prefix + " map enter blocked: at war mine=" + mine + " target=" + target +
                                   " — use the attack entry");
                    Note("你们已经开战，只能用「进攻」进去。");
                    return true;
                }
                // 进攻改道（用户本轮定的新规矩：战斗一律在服务端的中立副本里打，服务端是唯一裁判）。
                // 这一行之后，进攻完全不经过下面那条"直接向图主索要地图"的老链路；
                // 访问（visit）与殖民地进图那条链路一个字节都没有改动。
                if (string.Equals(intent, "attack", StringComparison.Ordinal))
                {
                    RimLog.Message(Prefix + " map enter: attack handed to BattleSession tile=" + tile +
                                   " mine=" + mine + " target=" + target);
                    return BattleSession.RequestBattle(settlement, intent);
                }
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                // Already have this tile's map: step into it, do not ask for it again.
                Map held;
                if (Held.TryGetValue(tile, out held))
                {
                    if (held != null && Current.Game != null && Current.Game.Maps.Contains(held))
                    {
                        Current.Game.CurrentMap = held;
                        RimLog.Message(Prefix + " map enter: tile=" + tile + " already held as index=" +
                                       held.Index + " - switched, nothing requested");
                        Note("这张图已经在你本机了，直接切过去。");
                        return true;
                    }
                    Held.Remove(tile);
                }
                long since;
                if (Pending.TryGetValue(tile, out since))
                {
                    if (nowMs - since < PendingTtlMs)
                    {
                        RimLog.Message(Prefix + " map enter: already pending tile=" + tile +
                                       " since=" + since + " intent=" + (intent ?? "") + " — ignored");
                        Note("这张图已经请求过了，等对方把地图送过来。");
                        return true;
                    }
                    Pending.Remove(tile);
                }
                Pending[tile] = nowMs;

                MapEnterRequest req = new MapEnterRequest
                {
                    RequesterFactionId = mine,
                    TargetFactionId = target,
                    TileId = tile,
                    Intent = intent ?? "",
                };

                // Troops first, map second. The owner can only put our pawns into the snapshot if it
                // already has them, so asking first forced a second full copy of the map (15.8 MB +
                // 15.9 MB, 28 s end to end on 2026-12-03 00:14). Wait for its receipt, then ask.
                if (MapTransfer.PublishLocalTroops(tile, intent))
                {
                    _awaitingTroopsTile = tile;
                    _awaitingTroopsReq = req;
                    _awaitingTroopsDeadlineMs = nowMs + TroopsWaitMs;
                    RimLog.Message(Prefix + " map enter: troops sent for tile=" + tile +
                                   " - holding the map request until the owner confirms (max " +
                                   (TroopsWaitMs / 1000) + "s)");
                    Note("部队已移交，等对方确认后再取地图（这样只需要传一次整图）。");
                    return true;
                }

                // No caravan of mine on that tile means there is nothing to hand over. Entering
                // anyway produced exactly the report this rule was written for: an empty map with
                // none of the player's own pawns on it. Refuse instead of sending an empty trip.
                RimLog.Error(Prefix + " map enter REFUSED tile=" + tile +
                             " - no caravan of mine is standing on that tile (nothing to hand over)");
                Note("这块地上没有你的远行队，进不去。先把一队人停到那一格再点进去。");
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter request failed: " + e);
                return true;
            }
        }

        /// <summary>
        /// How long we wait for the owner's troop receipt before asking for the map anyway.
        /// 3 s was a guess and it does not survive contact with the real numbers: the same file's
        /// own comment records 15.9 MB taking 28 s end to end, and this window has to cover a chunked
        /// 32 KB-per-chunk transfer, the owner's AcceptTroops, FindEntryCell and the receipt coming
        /// back. Timing out here does not degrade safely — it sends the map request anyway, so the
        /// peer ships a second full copy whose snapshot may or may not contain the troops.
        /// </summary>
        private const long TroopsWaitMs = 60000L;

        /// <summary>
        /// 图主端：这个派系是以什么方式进来的（"visit" / "attack"）。
        /// 材料账要按这个分，不能只看派系敌意 —— 不宣而战是常态，那时候 HostileTo 还是 false，
        /// 光看关系会把一次进攻当成访客，勾了「物资共用」就白拿材料（2026-12-03 复核发现）。
        /// </summary>
        private static readonly Dictionary<int, string> IntentByFaction = new Dictionary<int, string>();

        /// <summary>
        /// (tile, faction) → 这个派系是**在这一格**以什么方式进来的。
        ///
        /// 为什么按格再记一份：IntentByFaction 是按派系记的，一个图主手下有好几块地时，
        /// 同一个玩家"访问 1 号地、之后进攻 2 号地"会把 1 号地那一笔覆盖成 attack。
        /// 这张表只用来回答"你当初是怎么进这一格的"（见 <see cref="IntentForTile"/>），
        /// MaterialLedger 的口径一个字没动 —— 它仍然只看 IntentByFaction / IsAttacking。
        /// </summary>
        private static readonly Dictionary<long, string> IntentByTile = new Dictionary<long, string>();

        private static long IntentKey(int tile, int factionId)
        {
            return ((long)tile << 32) | (uint)factionId;
        }

        /// <summary>
        /// 图主端：这个派系**在这一格**是以什么方式进来的（"visit"/"attack"）。
        ///
        /// 这是缺陷 2（"意图只在发兵那台机器上记"）的答案来源：图主端在
        /// <see cref="HandleRequest"/> 里亲手记过这一笔，所以它本来就知道正确答案，
        /// 不需要谁再猜一次派系关系（不宣而战时 HostileTo 还是 false，猜不出来）。
        /// 按格没记过时退回按派系记的那张老表；两张都没有就返回空串，调用方按"不知道"处理。
        /// </summary>
        internal static string IntentForTile(int tile, int factionId)
        {
            try
            {
                if (tile >= 0 && factionId != 0)
                {
                    string byTile;
                    if (IntentByTile.TryGetValue(IntentKey(tile, factionId), out byTile))
                    {
                        return byTile ?? "";
                    }
                }
                string byFaction;
                return IntentByFaction.TryGetValue(factionId, out byFaction) ? (byFaction ?? "") : "";
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " map enter: intent lookup failed tile=" + tile + ": " + e.Message);
                return "";
            }
        }

        /// <summary>
        /// 换局 / 断线时的清账入口（由 Session.Shutdown 调）。
        /// 不修会怎样：
        /// 1) IntentByFaction 记的是"谁以什么方式进的这张图"，换局后仍然生效 —— 新局里同一个
        ///    faction id 会被当成"还在进攻"，MaterialLedger 按进攻结算，勾了物资共用的访客白挨罚；
        /// 2) "等部队回执"和"等交接"这几个哨兵带着上一局的请求 / 地块 / deadline 留着，
        ///    TickAwaitingTroops / HandoverTick 会在新会话里把上一局那支远行队从世界地图上撤掉
        ///    （RemoveCaravanAt 是销毁 pawn 的）；
        /// 3) Pending（tile -> 请求时间）是"同一张图不重复请求"的闸，跨局留着会让新局里点进去
        ///    两分钟内什么也不发生，只弹一句"已经请求过了"。
        /// 4) IntentByTile（(tile,faction) -> 意图）是"回答请求方我当初是怎么进这一格的"的依据，
        ///    跨局留着会把上一局的答案送给新局的同一格。
        /// Held 故意不清：它自己会校验 Map 是否还在 Current.Game.Maps 里（不在就删），
        /// 留着才能避免重连后为同一张图再传一次 15 MB。
        /// </summary>
        internal static void Reset()
        {
            try
            {
                IntentByFaction.Clear();
                IntentByTile.Clear();
                Pending.Clear();
                _awaitingTroopsTile = -1;
                _awaitingTroopsReq = null;
                _awaitingTroopsDeadlineMs = 0L;
                _handoverTile = -1;
                _handoverFaction = 0;
                _handoverDeadlineMs = 0L;
                _handoverWaitOverrideMs = 0L;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " map enter reset failed: " + e.Message);
            }
        }

        internal static bool IsAttacking(int factionId)
        {
            try
            {
                string intent;
                return IntentByFaction.TryGetValue(factionId, out intent) &&
                       string.Equals(intent, "attack", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 记下"这个派系是以进攻的方式进来的"。战斗会话（BattleSession）里服务端拿到防守方快照、
        /// 把副本建起来之后要补这一笔 —— 那条链路不经过 <see cref="HandleRequest"/>，
        /// 少了它 MaterialLedger 会把进攻当成访客（看 <see cref="IsAttacking"/> 的注释）。
        /// </summary>
        internal static void NoteIntent(int factionId, string intent)
        {
            try
            {
                if (factionId == 0)
                {
                    return;
                }
                IntentByFaction[factionId] = intent ?? "";
                RimLog.Message(Prefix + " map enter: intent noted faction=" + factionId + " intent=" + (intent ?? ""));
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " map enter intent note failed: " + e.Message);
            }
        }

        /// <summary>
        /// 战斗会话专用：把 tile 记成"本机请求过"。
        ///
        /// 为什么需要它：<see cref="OnMirrorLoaded"/> 只给"本机请求过这个 tile"的镜像切镜头 + 完成交接
        /// （撤掉已经交出去的那支远行队）。战斗中那张副本是按 100 号消息要来的，不经过
        /// <see cref="RequestEnter"/>，所以 Pending 里没有这一格 —— 不补这一笔，进攻方会
        /// "人已经交给服务端了、本地远行队还留着"，30 秒后还会被交接超时弹一句"进图失败"。
        /// </summary>
        internal static void NotePendingTile(int tile)
        {
            try
            {
                if (tile < 0)
                {
                    return;
                }
                Pending[tile] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                RimLog.Message(Prefix + " map enter: tile=" + tile + " marked as requested by the battle session");
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " map enter pending note failed: " + e.Message);
            }
        }

        /// <summary>
        /// 这一格的图已经不是"我们手里那张"了（战斗结束、副本拆掉、或者被服务端接管了），
        /// 把 <see cref="Held"/> 里那一行清掉。不清的后果：下次点"进入"会直接切到一张死图上。
        /// </summary>
        internal static void ForgetHeldTile(int tile)
        {
            try
            {
                if (tile < 0)
                {
                    return;
                }
                if (Held.Remove(tile))
                {
                    RimLog.Message(Prefix + " map enter: tile=" + tile + " forgotten from the held table");
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " map enter held forget failed: " + e.Message);
            }
        }

        private static int _awaitingTroopsTile = -1;
        private static MapEnterRequest _awaitingTroopsReq;
        private static long _awaitingTroopsDeadlineMs;

        private static void SendEnterRequest(MapEnterRequest req)
        {
            if (req == null)
            {
                return;
            }
            if (Session.IsServer)
            {
                // Host may be the requester too: go straight into the shared path so the pack
                // is broadcast exactly once.
                HandleRequest(null, req);
            }
            else if (Session.IsClient && Session.HandshakeOk)
            {
                Session.SendToHost(NetCodec.IdMapEnterRequest, req);
            }
            else
            {
                RimLog.Warning(Prefix + " map enter: no host link, request dropped tile=" + req.TileId);
                return;
            }
            RimLog.Message(Prefix + " map enter request sent tile=" + req.TileId + " target=" + req.TargetFactionId +
                           " intent=" + req.Intent + " mine=" + req.RequesterFactionId);
            Note("已向对方请求进入（地块 " + req.TileId + "），等对方把地图送过来。");
        }

        private static void FlushAwaitingTroops()
        {
            MapEnterRequest req = _awaitingTroopsReq;
            _awaitingTroopsTile = -1;
            _awaitingTroopsReq = null;
            _awaitingTroopsDeadlineMs = 0L;
            if (req != null)
            {
                SendEnterRequest(req);
            }
        }

        internal static void TickAwaitingTroops()
        {
            if (_awaitingTroopsTile < 0 || _awaitingTroopsReq == null)
            {
                return;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now < _awaitingTroopsDeadlineMs)
            {
                return;
            }
            RimLog.Warning(Prefix + " map enter: no troop receipt within " + (TroopsWaitMs / 1000) +
                           "s tile=" + _awaitingTroopsTile + " - asking for the map anyway");
            FlushAwaitingTroops();
        }

        /// <summary>
        /// 这个请求方能不能信。两条路：
        ///   甲路（老路）：请求直接从那条连接来，按"连接→派系"的登记核对 —— 只有主机有这张表。
        ///   乙路（新路）：请求是主机转发来的，带主机的章。客户端持图时只能走这条。
        /// 注意：章之所以可信，是因为现在是星形拓扑 —— 客户端只连得上主机，
        /// 能出现在这条连接上的包只能是主机发的。哪天要做客户端直连/多跳，
        /// 这个 bool 就得换成一局一换的令牌，不能只靠派系 id。
        /// </summary>
        private static bool RequesterTrusted(NetPeer peer, MapEnterRequest req)
        {
            try
            {
                if (req.VerifiedByHost)
                {
                    int hostFaction = req.VerifiedHostFaction;
                    if (hostFaction <= 0)
                    {
                        return false;
                    }
                    // 主机不可能收到自己转发出去的东西，收到了就说明有人在冒充主机。
                    if (Session.IsServer)
                    {
                        RimLog.Warning(Prefix + " map enter: stamped request arrived on the host itself, ignoring the stamp");
                        return false;
                    }
                    // 注意：主机自己就是请求方（主机去访问别人的图）是合法场景。
                    // 2026-12-05 23:11 我在这里加过一条"盖章派系不能等于请求方"，正好把这条
                    // 合法场景拒掉了，结果部队进了对面的图、图却没回来，最终被交接超时清掉、
                    // 殖民地一个活人都没有 → 游戏结束。别再加这条。
                    var stampFaction = FactionState.FindFaction(hostFaction);
                    if (stampFaction == null)
                    {
                        // 两台的派系 id 理论上来自同一份世界快照，但重建世界后可能对不上。
                        // 查不到就放行并留痕：宁可让图发出去，也不能让一支队伍白死在对面图上。
                        RimLog.Warning(Prefix + " map enter: stamp hostFaction=" + hostFaction +
                                       " not found in this world, accepting anyway (fail-open) tile=" + req.TileId);
                        return true;
                    }
                    return true;
                }
                return PlayerFactionSync.PeerMayClaim(peer, req.RequesterFactionId);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Host relays the request byte-for-byte; the end that owns the requested tile answers by
        /// shipping that map. Every end runs this, so a host-requester reaches a client target too.
        /// </summary>
        internal static void HandleRequest(NetPeer peer, MapEnterRequest req)
        {
            try
            {
                if (req == null || req.TileId < 0 || req.TargetFactionId == 0)
                {
                    RimLog.Warning(Prefix + " map enter: malformed request ignored");
                    return;
                }
                // 请求方必须就是它自称的那个派系。两条路：
                //   1. 本机自己发的（主机当请求方）→ peer 为 null，直接放行；
                //   2. 主机转发过来的 → 认主机盖的章（见 Messages.MapEnterRequest.VerifiedByHost）。
                // 客户端持图时第 2 条是唯一能走通的路：客户端没有"连接→派系"的表，
                // 硬查 PeerMayClaim 必然 false，会把整次进图拒掉（2026-12-05 22:34 的事）。
                if (!RequesterTrusted(peer, req))
                {
                    string why = "对方没有接受这次进图（身份校验没通过）。";
                    RimLog.Error(Prefix + " map enter REJECTED: peer claims faction=" + req.RequesterFactionId +
                                 " tile=" + req.TileId +
                                 " stamped=" + req.VerifiedByHost +
                                 " hostFaction=" + req.VerifiedHostFaction);
                    // 把"拒了"这件事送回请求方。以前只在自己日志里打一行，请求方什么都看不到，
                    // 只能干等 30 秒，等满还会被交接超时把整支远行队删掉。
                    SendToFaction(req.RequesterFactionId, NetCodec.IdMapEnterRejected, new MapEnterRejected
                    {
                        TileId = req.TileId,
                        RequesterFactionId = req.RequesterFactionId,
                        TargetFactionId = req.TargetFactionId,
                        Reason = why,
                    });
                    return;
                }
                // 图主记下"这个人是以什么方式进来的"。MaterialLedger 结算材料账时要靠它分辨
                // 访客和进攻：不宣而战在原版是常态，那时候 Faction.HostileTo 还是 false，
                // 光看派系关系会把一次进攻当成访客，勾了「物资共用」就白拿材料
                // （2026-12-03 复核发现的代理用错）。
                IntentByFaction[req.RequesterFactionId] = req.Intent ?? "";
                // 同一次握手顺手按格记一份：回答"你是怎么进这一格的"要用（见 IntentForTile）。
                if (req.TileId >= 0)
                {
                    IntentByTile[IntentKey(req.TileId, req.RequesterFactionId)] = req.Intent ?? "";
                }
                if (Session.IsServer)
                {
                    // 只转给这块地的主人，不再广播：一个 15 MB 的请求包不该让每个人都知道。
                    // 顺便记下"谁在看这块地"和"这块地归谁"，后面状态流按这张表单发。
                    MirrorStream.NoteViewer(req.TileId, req.RequesterFactionId);
                    MirrorStream.NoteOwner(req.TileId, req.TargetFactionId);
                    int localFaction = FactionState.LocalFactionId();
                    if (req.TargetFactionId != localFaction)
                    {
                        // 盖乙方案那个章：走到这里说明本方法开头那段校验已经放行，
                        // 主机是唯一能盖章的一端，客户端只认这个章。
                        req.VerifiedByHost = true;
                        req.VerifiedHostFaction = localFaction;
                        NetManager net = Session.Net;
                        NetPeer target;
                        if (net == null || !PlayerFactionSync.TryGetPeerForFaction(req.TargetFactionId, out target))
                        {
                            RimLog.Warning(Prefix + " map enter: no live peer for target faction " +
                                           req.TargetFactionId + " tile=" + req.TileId);
                            return;
                        }
                        net.Send(target, NetCodec.Pack(NetCodec.IdMapEnterRequest, req), DeliveryMethod.ReliableOrdered);
                    }
                }
                int mine = FactionState.LocalFactionId();
                if (req.TargetFactionId != mine)
                {
                    RimLog.Message(Prefix + " map enter request relayed tile=" + req.TileId +
                                   " from=" + req.RequesterFactionId + " target=" + req.TargetFactionId);
                    return;
                }
                RimLog.Message(Prefix + " map enter request recv tile=" + req.TileId +
                               " from=" + req.RequesterFactionId + " intent=" + req.Intent +
                               " - shipping my map at that tile");
                // 缺陷 2：把"他是以什么方式进来的"抄一份送回请求方。
                // 请求方那边要看这个来决定镜像图上的按钮写「回家」还是「撤退」——
                // 以前只有"发兵的那台机器"记着这个答案，重连 / 重载存档 / 队伍不是它交出去的时候
                // 就没了。答案一直在这台机器上（上面刚记的那一笔），走已有的 56 号消息带回去，
                // 不新增消息号、不新增包结构（只多一个可选字段 Intent + 一个 Phase 值）。
                TroopCommand.NoteOwnerIntent(req.TileId, req.RequesterFactionId,
                                             IntentForTile(req.TileId, req.RequesterFactionId));
                // This end owns the tile and someone just asked to see it: from now on it is the one
                // that keeps that viewer's picture alive (60 Hz positions, 0.5 s terrain/buildings).
                MirrorStream.Watch(req.TileId, req.RequesterFactionId);
                MapTransfer.PublishColonyAt(req.TileId, "ENTER" + req.RequesterFactionId + "-" + req.TileId,
                                            req.RequesterFactionId);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter handle failed: " + e);
            }
        }

        /// <summary>
        /// Not at war: the attack button stays clickable and this is the one place that asks the
        /// question. "强行进攻" pays the price and goes; "知道了" closes the dialog and nothing moves.
        /// </summary>
        internal static void AskUndeclaredAttack(Settlement settlement)
        {
            try
            {
                Settlement target = settlement;
                int targetId = settlement.Faction.loadID;
                RimLog.Message(Prefix + " map enter: undeclared attack dialog tile=" +
                               settlement.Tile.tileId + " target=" + targetId);
                Find.WindowStack.Add(new Dialog_MessageBox(
                    "要不宣而战吗？\n\n不宣而战会扣其他派系好感：所有派系 -10。",
                    "强行进攻",
                    delegate
                    {
                        UndeclaredPenalty(targetId);
                        RequestEnter(target, "attack");
                    },
                    "知道了",
                    null,
                    null,
                    true,
                    null,
                    null,
                    WindowLayer.GameUI));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter dialog failed: " + e);
            }
        }

        /// <summary>
        /// The price of attacking without declaring war, per the user's rule:
        ///   - the defender is dragged to -100 both ways (same write as declaring war);
        ///   - every other faction loses 10 goodwill.
        /// The defender write goes through the host (IdWarRequest -> broadcast) so all ends agree;
        /// the -10 to the NPC factions is local, because each end has its own NPC relations.
        /// </summary>
        internal static void UndeclaredPenalty(int targetFactionId)
        {
            try
            {
                int mine = FactionState.LocalFactionId();
                if (mine != 0 && targetFactionId != 0 && targetFactionId != mine)
                {
                    FactionState.ApplyWar(mine, targetFactionId, "undeclared attack");
                    if (Session.IsClient && Session.HandshakeOk)
                    {
                        Session.SendToHost(NetCodec.IdWarRequest, new WarRequest { TargetFactionId = targetFactionId });
                    }
                }
                if (Find.FactionManager == null || Faction.OfPlayer == null)
                {
                    RimLog.Warning(Prefix + " map enter penalty: no faction manager");
                    return;
                }
                int touched = 0;
                foreach (Faction f in Find.FactionManager.AllFactionsListForReading)
                {
                    if (f == null || f == Faction.OfPlayer || f.def == null || f.def.hidden)
                    {
                        continue;
                    }
                    if (f.loadID == targetFactionId)
                    {
                        continue; // already at -100 from the defender write above
                    }
                    if (FactionState.IsPlayerFaction(f))
                    {
                        continue; // other players' goodwill is their own business, not a -10 sweep
                    }
                    if (f.TryAffectGoodwillWith(Faction.OfPlayer, -10, canSendMessage: false, canSendHostilityLetter: false))
                    {
                        touched++;
                    }
                }
                RimLog.Message(Prefix + " map enter: undeclared attack — defender " + targetFactionId +
                               " set to -100 both ways, -10 goodwill to " + touched + " other factions");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter penalty failed: " + e);
            }
        }

        /// <summary>
        /// Receipt handling. The caravan is NOT removed here: the user's rule is "move the ownership
        /// into that map first, then take the caravan away". So we wait for the re-shipped map to
        /// arrive and load (then the portraits regroup under that map), and only then destroy the
        /// caravan. A deadline keeps this from hanging forever if that map never comes — the owner
        /// already confirmed the pawns are alive on its side, so removing them here is safe.
        /// </summary>
        internal static void HandleTroopsLanded(NetPeer peer, TroopsLanded msg)
        {
            try
            {
                if (msg == null || msg.TileId < 0 || msg.FactionId == 0)
                {
                    return;
                }
                if (msg.FactionId != FactionState.LocalFactionId())
                {
                    return; // someone else's troops
                }
                if (msg.Spawned <= 0)
                {
                    RimLog.Warning(Prefix + " troops landed receipt with spawned=0 tile=" + msg.TileId +
                                   " - caravan kept");
                    return;
                }
                _handoverTile = msg.TileId;
                _handoverFaction = msg.FactionId;
                // 记下这块地归谁：超时/被拒时要靠它把"撤人"发回去。
                if (_awaitingTroopsReq != null && _awaitingTroopsReq.TileId == msg.TileId)
                {
                    _handoverTarget = _awaitingTroopsReq.TargetFactionId;
                }
                _handoverDeadlineMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + HandoverWaitActualMs;
                RimLog.Message(Prefix + " troops landed receipt tile=" + msg.TileId + " spawned=" + msg.Spawned +
                               " - the owner has them, asking for the map now");
                if (msg.TileId == _awaitingTroopsTile)
                {
                    FlushAwaitingTroops();
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " troops landed handling failed: " + e);
            }
        }

        private const long HandoverWaitMs = 30000L;

        /// <summary>
        /// 战斗链路专用：把"等对方把图送回来"的窗口撑大。默认 30 秒是按"3 秒猜一下"定的，
        /// 而这张文件自己的注释里记着实测 15.9 MB 要 28 秒 —— 战斗里那张副本还要走完全部链路
        /// （服务端落地部队 → 存图 → 分块 → 对面加载），30 秒必然踩线。
        /// 0 = 用默认值。由 BattleSession 在开战时设、收场时归零。
        /// </summary>
        private static long _handoverWaitOverrideMs;

        internal static void SetHandoverWindow(long ms)
        {
            _handoverWaitOverrideMs = ms < 0 ? 0L : ms;
            RimLog.Message(Prefix + " map enter: handover window = " +
                           (HandoverWaitActualMs / 1000) + "s override=" + _handoverWaitOverrideMs);
        }

        private static long HandoverWaitActualMs
        {
            get { return _handoverWaitOverrideMs > 0 ? _handoverWaitOverrideMs : HandoverWaitMs; }
        }
        private static int _handoverTile = -1;
        private static int _handoverFaction;
        private static int _handoverTarget;
        private static long _handoverDeadlineMs;

        private static void HandoverTick()
        {
            if (_handoverTile < 0)
            {
                return;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now <= _handoverDeadlineMs)
            {
                return;
            }
            RimLog.Message(Prefix + " handover: map did not come back within " + (HandoverWaitActualMs / 1000) +
                           "s tile=" + _handoverTile + " - aborting the entry, the caravan stays where it is");
            // 用户 2026-12-05 定的规矩：图没等到就**不许**让远行队消失。
            // 把队伍留在原地、弹窗说清原因，同时让对面把先交过去的那几个人撤掉。
            // 原来这里直接 RemoveCaravanAt，等于把一次网络故障变成殖民地全灭。
            AbortEntry(_handoverTile, _handoverTarget,
                       "等了 " + (HandoverWaitActualMs / 1000) + " 秒，对方的图没有送到。");
        }

        /// <summary>
        /// 进图失败的统一出口：撤掉对面先落地的那批人、保住本地远行队、弹窗告诉玩家原因。
        /// 三件事必须一起做 —— 只做前两件会留幽灵人，只做后两件会有两份同一个人。
        /// </summary>
        internal static void AbortEntry(int tile, int target, string reason)
        {
            int mine = FactionState.LocalFactionId();
            // 清掉所有"正在等对面"的状态，避免下一 tick 又触发一次。
            _handoverTile = -1;
            _handoverTarget = 0;
            _handoverFaction = 0;
            _handoverDeadlineMs = 0L;
            _awaitingTroopsTile = -1;
            _awaitingTroopsReq = null;
            _awaitingTroopsDeadlineMs = 0L;
            if (tile >= 0 && target > 0)
            {
                SendToFaction(target, NetCodec.IdMapEnterAbort, new MapEnterAbort
                {
                    TileId = tile,
                    RequesterFactionId = mine,
                    TargetFactionId = target,
                    Reason = reason ?? "",
                });
                RimLog.Message(Prefix + " map enter abort sent tile=" + tile + " target=" + target +
                               " reason=" + reason);
            }
            ShowEntryFailed(reason);
        }

        /// <summary>弹一个只有一个「知道了」按钮的窗口。用原版 Dialog_MessageBox，不自己画。</summary>
        private static void ShowEntryFailed(string reason)
        {
            try
            {
                string text = "进图失败\n\n" + (string.IsNullOrEmpty(reason) ? "原因不明。" : reason) +
                              "\n\n你的远行队留在原来的位置，没有动。";
                Find.WindowStack.Add(new Dialog_MessageBox(text, "知道了", null, null, null, "PeaceOrWar"));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter: failed to show the dialog: " + e.Message);
            }
        }

        /// <summary>
        /// 图主回来说"接不了"。请求方在这里决定收工：保住远行队、让对面撤人、弹窗给原因。
        /// </summary>
        internal static void HandleRejected(NetPeer peer, MapEnterRejected msg)
        {
            try
            {
                if (msg == null || msg.TileId < 0)
                {
                    return;
                }
                int mine = FactionState.LocalFactionId();
                // 主机收到不是自己的，就照原样转给请求方。
                if (Session.IsServer && msg.RequesterFactionId != mine)
                {
                    SendToFaction(msg.RequesterFactionId, NetCodec.IdMapEnterRejected, msg);
                    return;
                }
                if (msg.RequesterFactionId != mine)
                {
                    return;
                }
                RimLog.Message(Prefix + " map enter rejected by the owner tile=" + msg.TileId +
                               " reason=" + msg.Reason);
                AbortEntry(msg.TileId, msg.TargetFactionId,
                           string.IsNullOrEmpty(msg.Reason) ? "对方拒绝了这次进图。" : msg.Reason);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter rejected handler failed: " + e);
            }
        }

        /// <summary>
        /// 图主收到"我不进了"：把这次落在我图上的那批人删掉，停掉对他的推流。
        /// </summary>
        internal static void HandleAbort(NetPeer peer, MapEnterAbort msg)
        {
            try
            {
                if (msg == null || msg.TileId < 0)
                {
                    return;
                }
                int mine = FactionState.LocalFactionId();
                if (Session.IsServer && msg.TargetFactionId != mine)
                {
                    SendToFaction(msg.TargetFactionId, NetCodec.IdMapEnterAbort, msg);
                    return;
                }
                if (msg.TargetFactionId != mine)
                {
                    return;
                }
                int removed = MapTransfer.AbortLanded(msg.TileId, msg.RequesterFactionId);
                MirrorStream.Unwatch(msg.TileId, msg.RequesterFactionId);
                RimLog.Message(Prefix + " map enter abort recv tile=" + msg.TileId +
                               " from=" + msg.RequesterFactionId + " removed=" + removed +
                               " reason=" + msg.Reason);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter abort handler failed: " + e);
            }
        }

        /// <summary>
        /// 发给某个派系。主机直接找对应连接；客户端只连得上主机，交给主机转。
        /// </summary>
        private static void SendToFaction(int factionId, byte id, object message)
        {
            if (factionId <= 0 || message == null)
            {
                return;
            }
            try
            {
                if (Session.IsServer)
                {
                    NetManager net = Session.Net;
                    NetPeer target;
                    if (net != null && PlayerFactionSync.TryGetPeerForFaction(factionId, out target) && target != null)
                    {
                        net.Send(target, NetCodec.Pack(id, message), DeliveryMethod.ReliableOrdered);
                        return;
                    }
                    RimLog.Warning(Prefix + " map enter: no live peer for faction " + factionId +
                                   " when sending id=" + id);
                    return;
                }
                Session.SendToHost(id, message);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter: send id=" + id + " to faction " + factionId + " failed: " + e.Message);
            }
        }

        internal static void CompleteHandover(int tileId, string why)
        {
            if (_handoverTile < 0 || _handoverTile != tileId)
            {
                return;
            }
            CompleteHandover(why);
        }

        private static void CompleteHandover(string why)
        {
            int tile = _handoverTile;
            int faction = _handoverFaction;
            _handoverTile = -1;
            _handoverFaction = 0;
            _handoverDeadlineMs = 0L;
            RimLog.Message(Prefix + " handover: proceeds why=" + why + " tile=" + tile);
            RemoveCaravanAt(tile, faction);
        }

        private static void RemoveCaravanAt(int tile, int factionId)
        {
            List<Caravan> caravans = Find.WorldObjects == null ? null : Find.WorldObjects.Caravans;
            if (caravans == null)
            {
                return;
            }
            for (int i = caravans.Count - 1; i >= 0; i--)
            {
                Caravan c = caravans[i];
                if (c == null || c.Destroyed || c.Faction == null || c.Faction.loadID != factionId)
                {
                    continue;
                }
                if (c.Tile.tileId != tile)
                {
                    continue;
                }
                List<Pawn> pawns = new List<Pawn>(c.PawnsListForReading);
                int moved = 0;
                for (int j = 0; j < pawns.Count; j++)
                {
                    Pawn p = pawns[j];
                    if (p == null || p.Destroyed)
                    {
                        continue;
                    }
                    c.RemovePawn(p);
                    try
                    {
                        if (p.Spawned)
                        {
                            p.DeSpawn();
                        }
                        // Ownership moves to the map owner's map — that side already spawned the
                        // real pawn. This side must NOT keep a second copy anywhere: PassToWorld
                        // would leave it in WorldPawns and it would still count in this colony's
                        // population and events. Vanish, no death, no letter.
                        p.Destroy(DestroyMode.Vanish);
                        moved++;
                    }
                    catch (Exception pe)
                    {
                        RimLog.Error(Prefix + " troop handover pawn failed " +
                                     (p.LabelShort ?? "?") + ": " + pe.Message);
                    }
                }
                string label = c.Label;
                c.Destroy();
                // The colonist bar groups portraits by the map a pawn stands on. Destroying the
                // caravan and later loading the mirror map both change that grouping, and neither
                // tells the UI by itself — without this the portraits stay grouped under the old
                // caravan/map until something else happens to refresh the bar.
                try
                {
                    if (Find.ColonistBar != null)
                    {
                        Find.ColonistBar.MarkColonistsDirty();
                    }
                }
                catch (Exception ce)
                {
                    RimLog.Warning(Prefix + " colonist bar refresh failed: " + ce.Message);
                }
                RimLog.Message(Prefix + " handover: caravan removed label=" + label + " tile=" + tile +
                               " pawns=" + moved + " (they live on the map owner's map now)");
                Note("部队已进入对方地图；这支远行队从你的世界地图上撤掉了。");
                return;
            }
            RimLog.Message(Prefix + " handover: no caravan of mine at tile=" + tile + " (already gone)");
        }

        /// <summary>
        /// The caravan merely reached the tile. Log it and stop — the user's rule is that he picks
        /// 访问/进攻 from the caravan's own bar, and an extra popup is noise.
        /// </summary>
        internal static void HintArrived(Settlement settlement)
        {
            RimLog.Message(Prefix + " map enter: arrived tile=" + settlement.Tile.tileId +
                           " - no automatic entry, waiting for the player's choice");
        }

        private static void Note(string text)
        {
            try
            {
                Messages.Message(text, MessageTypeDefOf.NeutralEvent, false);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter note failed: " + e.Message);
            }
        }

        /// <summary>
        /// Called by MapMirror once a received map is fully loaded. Only the end that asked for
        /// this tile switches to it: a map that arrived for any other reason (the pipe is a
        /// broadcast, a third party receives it too) must not steal the camera.
        /// </summary>
        internal static void OnMirrorLoaded(Map loaded, int tileId)
        {
            try
            {
                if (loaded == null || tileId < 0 || Current.Game == null)
                {
                    return;
                }
                bool requestedHere = Pending.Remove(tileId);
                bool wasHeld = Held.ContainsKey(tileId);
                Held[tileId] = loaded;
                if (!requestedHere && !wasHeld)
                {
                    RimLog.Message(Prefix + " map enter: mirror at tile=" + tileId +
                                   " loaded without a local request - camera left alone");
                    return;
                }
                Map previous = Current.Game.CurrentMap;
                Current.Game.CurrentMap = loaded;
                RimLog.Message(Prefix + " map enter: entered mirror tile=" + tileId +
                               " index=" + loaded.Index +
                               " previous=" + (previous == null ? -1 : previous.Index) +
                               " (owner computes this map; this end only draws it)");
                Note("已进入对方的地图。这张图由对方计算，你看到的是对方的画面。");
                if (_reloadArmed && !_reloadDone)
                {
                    _reloadTile = tileId;
                    _reloadAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 6000L;
                    RimLog.Message(Prefix + " reload probe scheduled tile=" + tileId + " in 6s");
                }
                // The map now exists here with the handed-over pawns standing on it: this is the
                // moment the ownership has "moved into that map", so the caravan can go.
                CompleteHandover(tileId, "mirror loaded");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter switch failed: " + e);
            }
        }

        // ---- test hook (-peaceorwar-enterprobe) ------------------------------------------------
        // Driving the real chain needs a caravan that walks to the other player's settlement,
        // which cannot be automated here. This hook picks the first settlement that belongs to
        // another player and fires the same RequestEnter the gizmo fires, so the wire can be
        // observed end to end. It is a probe, not a feature: shipped builds do not arm it.

        // 2026-12-09 19:39:13.749 这一枪打在一个不存在世界上：
        //   at Verse.Find.get_WorldObjects()  <- World 为 null
        //   at PeaceOrWar.Net.MapEnter.Tick()  [0x32]
        // 当时长事件正在装 host 的世界快照（日志同一秒：longEventAny=True），Current.Game 已经有了、
        // Current.Game.World 还没有、Current.CreatingWorld 也早就是 null，于是 Find.World == null。
        // Find.WorldObjects 是 `World.worldObjects`（Verse/Find.cs:194），它先解引用再比较，
        // 所以"缺世界"的表现是抛 NullReferenceException 而不是返回 null。
        // 下面的顺序就是这个原因：先 Current.Game/Find.World，再碰任何走 World 的属性。
        // 另外，一次异常就把 _probeDone 置上的老写法让探针永久哑掉；现在只有真正打出那一枪才置。

        private static bool _probeArmed;
        private static bool _probeDone;
        private static long _probeArmedMs;
        private static long _probeNextTryMs;
        private static string _probeWaitReason = "";
        private static long _probeWaitLogMs;

        /// <summary>刚启动的几秒不去找靶子（世界/派系都在装）。</summary>
        private const long ProbeWarmupMs = 8000L;

        /// <summary>条件没满足时的重试间隔。</summary>
        private const long ProbeRetryMs = 5000L;

        /// <summary>同一跳过原因最多 60 秒打一条。</summary>
        private const long ProbeWaitLogIntervalMs = 60000L;

        internal static void ArmProbe()
        {
            _probeArmed = true;
            _probeArmedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        /// <summary>
        /// 探针的唯一入口。每个"不能打"的理由都对应 RequestEnter 本身的前置条件：
        /// 世界就绪 → 己方派系就绪 → 别的玩家的殖民地存在 → 己方有停在那格上的远行队。
        /// 条件不满足就等下一轮重试并打日志；满足时只打一枪，打完全局不再重复。
        /// </summary>
        private static void ProbeTick()
        {
            if (!_probeArmed || _probeDone)
            {
                return;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now < _probeNextTryMs)
            {
                return;
            }
            _probeNextTryMs = now + ProbeRetryMs;
            try
            {
                Settlement target;
                string why = ProbeBlocker(now, out target);
                if (why != null)
                {
                    ProbeWait(why, now);
                    return;
                }
                int tile = target.Tile.tileId;
                int targetFaction = target.Faction != null ? target.Faction.loadID : 0;
                // 恰好一次：标志先置再调用。后面无论抛不抛，都不会有第二枪、第二份请求。
                _probeDone = true;
                _probeWaitReason = "";
                RimLog.Message(Prefix + " map enter probe firing: visit tile=" + tile +
                               " target=" + targetFaction +
                               " armedFor=" + (now - _probeArmedMs) + "ms (this hook fires once)");
                bool accepted = RequestEnter(target, "visit");
                RimLog.Message(Prefix + " map enter probe done tile=" + tile + " accepted=" + accepted +
                               " - no further firings");
            }
            catch (Exception e)
            {
                // 不吞：堆栈照打，并且保持在 armed 状态等下一轮 —— 一次异常不该让探针从此哑掉
                // （老代码在 catch 里置 _probeDone，19:39:13 那一枪之后就再没触发过）。
                // 重复发请求的风险由 RequestEnter 的 Pending 去重兜底（同 tile 120s 内只收一次）。
                if (_probeWaitReason != "exception" || now - _probeWaitLogMs >= ProbeWaitLogIntervalMs)
                {
                    _probeWaitReason = "exception";
                    _probeWaitLogMs = now;
                    RimLog.Error(Prefix + " map enter probe failed, retrying every " +
                                 (ProbeRetryMs / 1000) + "s: " + e);
                }
            }
        }

        /// <summary>
        /// 返回 null 表示真链路现在能跑；否则返回一句"为什么还不行"。顺序不能调：
        /// Find.WorldObjects / Find.FactionManager 都是 `World.xxx`，World 为 null 时它们抛异常，
        /// 不是返回 null。
        /// </summary>
        private static string ProbeBlocker(long now, out Settlement target)
        {
            target = null;
            if (now - _probeArmedMs < ProbeWarmupMs)
            {
                return "warming up (" + ProbeWarmupMs + "ms after arm)";
            }
            if (!Session.IsActive)
            {
                return "no session (not connected)";
            }
            if (Current.Game == null)
            {
                return "no game yet";
            }
            // Find.World = Current.Game.World，取不到就退 Current.CreatingWorld，都没有就是 null。
            // "有 Game、世界快照还没装上"这一窗就在这里。
            if (Find.World == null)
            {
                return "world not loaded yet (Current.Game.World is null)";
            }
            // 世界对象存在、组件还没建完的窗口：World.ConstructComponents 才把 worldObjects 挂上。
            if (Find.WorldObjects == null)
            {
                return "world objects not built yet";
            }
            if (Find.WorldObjects.Settlements == null)
            {
                return "settlement list not built yet";
            }
            int mine = FactionState.LocalFactionId();
            if (mine == 0)
            {
                return "own player faction not adopted yet";
            }
            // RequestEnter -> MapTransfer.PublishLocalTroops 里有 Faction.OfPlayer.loadID。
            if (Faction.OfPlayerSilentFail == null)
            {
                return "no local player faction object yet";
            }
            Settlement other = null;
            List<Settlement> settlements = Find.WorldObjects.Settlements;
            for (int i = 0; i < settlements.Count; i++)
            {
                Settlement s = settlements[i];
                if (s != null && !s.Destroyed && FactionState.IsOtherPlayerFaction(s.Faction))
                {
                    other = s;
                    break;
                }
            }
            if (other == null)
            {
                return "no settlement of another player in this world yet";
            }
            if (other.Faction == null)
            {
                return "other player's settlement has no faction";
            }
            if (!other.Tile.Valid)
            {
                return "other player's settlement has an invalid tile";
            }
            int tile = other.Tile.tileId;
            // PublishLocalTroops(tile) 只收"停在这一格上"的己方远行队；没有它就等于没有可派的部队，
            // RequestEnter 会直接 REFUSED（MapEnter.cs 的 "no caravan of mine" 那条），枪就白打了。
            if (!HasOwnCaravanOn(tile))
            {
                return "no caravan of mine on tile=" + tile + " to hand over";
            }
            if (FactionState.IsAtWar(mine, other.Faction.loadID))
            {
                return "at war with the owner - the visit entry refuses to run";
            }
            target = other;
            return null;
        }

        /// <summary>和 PublishLocalTroops 选部队时的判据一致：己方派系、站在这一格。</summary>
        private static bool HasOwnCaravanOn(int tile)
        {
            List<Caravan> caravans = Find.WorldObjects.Caravans;
            if (caravans == null)
            {
                return false;
            }
            for (int i = 0; i < caravans.Count; i++)
            {
                Caravan c = caravans[i];
                if (c == null || c.Faction == null || !c.Faction.IsPlayer)
                {
                    continue;
                }
                if (c.Tile.tileId == tile)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>跳过原因一变立刻打一条，同一个原因最多 60 秒一条，不刷屏。</summary>
        private static void ProbeWait(string why, long now)
        {
            if (_probeWaitReason == why && now - _probeWaitLogMs < ProbeWaitLogIntervalMs)
            {
                return;
            }
            _probeWaitReason = why;
            _probeWaitLogMs = now;
            RimLog.Message(Prefix + " map enter probe waiting: " + why +
                           " (retry in " + (ProbeRetryMs / 1000) + "s, armedFor=" +
                           (now - _probeArmedMs) + "ms)");
        }

        // ---- test hook (-peaceorwar-reloadprobe) -----------------------------------------------
        //
        // The user's question: load tile 1 then load tile 1 again — do the ids collide? This fires
        // a second request for a tile that is already loaded, which forces the "same sha / new sha"
        // path in MapMirror instead of the "already held, just switch" shortcut.

        private static bool _reloadArmed;
        private static bool _reloadDone;
        private static long _reloadAtMs;
        private static int _reloadTile = -1;

        internal static void ArmReloadProbe()
        {
            _reloadArmed = true;
        }

        private static Settlement SettlementAt(int tileId)
        {
            if (Find.WorldObjects == null)
            {
                return null;
            }
            foreach (Settlement s in Find.WorldObjects.Settlements)
            {
                if (s != null && !s.Destroyed && s.Tile.tileId == tileId)
                {
                    return s;
                }
            }
            return null;
        }

        private static void ReloadTick()
        {
            if (!_reloadArmed || _reloadDone || _reloadAtMs == 0L)
            {
                return;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now < _reloadAtMs)
            {
                return;
            }
            _reloadDone = true;
            try
            {
                Settlement target = SettlementAt(_reloadTile);
                if (target == null)
                {
                    RimLog.Error(Prefix + " reload probe: no settlement at tile=" + _reloadTile);
                    return;
                }
                Held.Remove(_reloadTile);
                RimLog.Message(Prefix + " reload probe firing: asking again for tile=" + _reloadTile +
                               " (already loaded once)");
                RequestEnter(target, "visit");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " reload probe failed: " + e);
            }
        }

        // ---- test hook (-peaceorwar-penaltyprobe) ----------------------------------------------
        //
        // The confirmation dialog cannot be clicked from a script, but the thing it does can be
        // measured: print the goodwill of the defender and of one NPC faction before and after.

        private static bool _penaltyArmed;
        private static bool _penaltyDone;
        private static long _penaltyStartMs;

        internal static void ArmPenaltyProbe()
        {
            _penaltyArmed = true;
        }

        private static void PenaltyTick()
        {
            if (!_penaltyArmed || _penaltyDone)
            {
                return;
            }
            try
            {
                if (!Session.IsActive || Current.Game == null || Find.FactionManager == null)
                {
                    return;
                }
                Settlement target = null;
                foreach (Settlement s in Find.WorldObjects.Settlements)
                {
                    if (s != null && !s.Destroyed && FactionState.IsOtherPlayerFaction(s.Faction))
                    {
                        target = s;
                        break;
                    }
                }
                if (target == null)
                {
                    return;
                }
                long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                if (_penaltyStartMs == 0L)
                {
                    _penaltyStartMs = now;
                    RimLog.Message(Prefix + " penalty probe armed target=" + target.Faction.loadID + " - firing in 10s");
                    return;
                }
                if (now - _penaltyStartMs < 10000L)
                {
                    return;
                }
                _penaltyDone = true;
                int mine = FactionState.LocalFactionId();
                Faction a = FactionState.FindFaction(mine);
                Faction b = target.Faction;
                Faction npc = null;
                foreach (Faction f in Find.FactionManager.AllFactionsListForReading)
                {
                    if (f != null && !f.IsPlayer && f.def != null && !f.def.hidden && f != b)
                    {
                        npc = f;
                        break;
                    }
                }
                string npcName = npc == null ? "none" : (npc.Name ?? npc.def.defName);
                string before = " mineToTarget=" + (a == null ? -1 : a.GoodwillWith(b)) +
                                " targetToMine=" + (b == null ? -1 : b.GoodwillWith(a)) +
                                " npc=" + npcName + " goodwill=" + (npc == null || Faction.OfPlayer == null ? -1 : npc.GoodwillWith(Faction.OfPlayer));
                RimLog.Message(Prefix + " penalty probe before:" + before);
                UndeclaredPenalty(target.Faction.loadID);
                string after = " mineToTarget=" + (a == null ? -1 : a.GoodwillWith(b)) +
                               " targetToMine=" + (b == null ? -1 : b.GoodwillWith(a)) +
                               " npc=" + npcName + " goodwill=" + (npc == null || Faction.OfPlayer == null ? -1 : npc.GoodwillWith(Faction.OfPlayer));
                RimLog.Message(Prefix + " penalty probe after:" + after);
            }
            catch (Exception e)
            {
                _penaltyDone = true;
                RimLog.Error(Prefix + " penalty probe failed: " + e);
            }
        }

        internal static void Tick()
        {
            PenaltyTick();
            ReloadTick();
            HandoverTick();
            TickAwaitingTroops();
            ProbeTick();
        }
    }

    /// <summary>
    /// The real arrival point. CaravanArrivalAction_AttackSettlement.Arrived calls
    /// SettlementUtility.Attack, which calls AttackNow and generates a map on THIS machine. The
    /// whole "two people, two maps" bug lives there. For another player's settlement the vanilla
    /// call is skipped and the request chain takes over instead.
    /// </summary>
    [HarmonyPatch(typeof(SettlementUtility), nameof(SettlementUtility.Attack))]
    public static class Patch_SettlementUtilityAttackGate
    {
        private static bool Prefix(Caravan caravan, Settlement settlement)
        {
            try
            {
                if (settlement == null || !FactionState.IsOtherPlayerFaction(settlement.Faction))
                {
                    return true;
                }
                RimLog.Message("[PeaceOrWar] map enter: suppressing local map generation tile=" +
                               settlement.Tile.tileId + " caravan=" + (caravan == null ? "?" : caravan.Label));
                if (FactionState.IsAtWar(FactionState.LocalFactionId(), settlement.Faction.loadID))
                {
                    MapEnter.RequestEnter(settlement, "attack");
                    return false;
                }
                MapEnter.AskUndeclaredAttack(settlement);
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] map enter attack gate failed: " + e);
                return true;
            }
        }
    }
}
