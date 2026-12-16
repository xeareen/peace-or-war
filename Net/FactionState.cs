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
    /// M3c: who is online, and the two gates in front of a vanilla world-map attack.
    ///
    /// Online table: host owns the authoritative copy, every end keeps its own copy (display + instant
    /// feedback only; the decision always comes from the host's reply). Rows are only ever changed,
    /// never removed — the table lives with the session. It is still NOT wired into CaravanSync.Reset /
    /// ConnectionWatch.Reset (those run on peer churn), but Session.Shutdown does clear it now: the rows
    /// feed the attack gate (IsOnlineLocal), and a row left over from a previous game silently marks a
    /// brand-new faction as online.
    ///
    /// "Declared war" is NOT a record: it is simply both directions of goodwill &lt;= -75. The button
    /// writes -100 through the host; the attack gate reads goodwill itself, so goodwill driven to
    /// -75 by vanilla incidents counts exactly the same.
    /// </summary>
    public static class FactionState
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>Both directions at or below this count as "already at war".</summary>
        private const int HostileGoodwill = -75;

        /// <summary>What the war button writes, both directions.</summary>
        private const int WarGoodwill = -100;

        /// <summary>No answer from the host in this window means "blocked", never "allow".</summary>
        private const int QueryTimeoutMs = 5000;

        private static readonly Dictionary<int, bool> Online = new Dictionary<int, bool>();
        private static readonly Dictionary<int, PendingQuery> Pending = new Dictionary<int, PendingQuery>();
        private static int _seq;

        private sealed class PendingQuery
        {
            public int FactionId;
            public long DeadlineMs;
            public Action<bool> Callback;
        }

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        /// <summary>
        /// 换局 / 断线时的清账入口（由 Session.Shutdown 调）。类顶部那段注释原本写的是
        /// "本表故意不接 Reset"：那时 Online 只是界面上"谁在线"的显示。现在它还喂进攻闸门
        /// （IsOnlineLocal / RequestOnline 的主机分支 / HandleReply），残留一行 online=true
        /// 就是让新局里另一个派系（faction loadID 每局重新分配）被当成"有人在线"，
        /// 绕过"问不到主机就默认拦"的那条口径。
        /// 只清 Online；Pending 里是查询回调，Poll 会照 deadline 自己超时并按"离线"回调，
        /// 在这里清掉反而让调用方的回调永远不来。
        /// </summary>
        internal static void Reset()
        {
            try
            {
                int dropped = Online.Count;
                Online.Clear();
                if (dropped > 0)
                {
                    RimLog.Message(Prefix + " faction state reset, dropped " + dropped + " online row(s)");
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " faction state reset failed: " + e.Message);
            }
        }

        // ---- online table ----------------------------------------------------------------

        public static bool IsOnlineLocal(int factionId)
        {
            bool online;
            return factionId != 0 && Online.TryGetValue(factionId, out online) && online;
        }

        /// <summary>Only changes a value, never removes the row. Logs on transitions only.</summary>
        public static void SetOnline(int factionId, bool online, string why)
        {
            if (factionId == 0)
            {
                return;
            }
            bool had;
            bool was = Online.TryGetValue(factionId, out had) && had;
            if (had && was == online)
            {
                return;
            }
            Online[factionId] = online;
            RimLog.Message(Prefix + " faction state fid=" + factionId + " online=" + (online ? "true" : "false") +
                           " why=" + why);
            if (online)
            {
                CaravanSync.OnOwnerBack(factionId);
            }
            else
            {
                CaravanSync.OnOwnerGone(factionId);
            }
        }

        // ---- queries (attack gate step 2) ------------------------------------------------

        /// <summary>
        /// Ask the host whether the faction is online. Host answers from its own table; a client waits
        /// for IdFactionStateReply and blocks if nothing comes back inside <see cref="QueryTimeoutMs"/>.
        /// </summary>
        public static void RequestOnline(int factionId, Action<bool> callback)
        {
            if (callback == null)
            {
                return;
            }
            if (factionId == 0)
            {
                callback(false);
                return;
            }
            if (Session.IsServer)
            {
                bool online = IsOnlineLocal(factionId);
                RimLog.Message(Prefix + " faction query local fid=" + factionId + " online=" + (online ? "true" : "false"));
                callback(online);
                return;
            }
            if (!Session.IsClient || !Session.HandshakeOk)
            {
                RimLog.Warning(Prefix + " faction query skipped: no host link fid=" + factionId);
                callback(false);
                return;
            }
            int seq = ++_seq;
            Pending[seq] = new PendingQuery { FactionId = factionId, DeadlineMs = NowMs() + QueryTimeoutMs, Callback = callback };
            Session.SendToHost(NetCodec.IdFactionStateQuery, new FactionStateQuery { FactionId = factionId, Seq = seq });
            RimLog.Message(Prefix + " faction query sent fid=" + factionId + " seq=" + seq);
        }

        internal static void HandleQuery(NetPeer peer, FactionStateQuery query)
        {
            if (!Session.IsServer || query == null || peer == null)
            {
                return;
            }
            bool online = IsOnlineLocal(query.FactionId);
            NetManager net = Session.Net;
            if (net != null)
            {
                net.Send(peer, NetCodec.Pack(NetCodec.IdFactionStateReply, new FactionStateReply
                {
                    FactionId = query.FactionId,
                    Online = online,
                    Seq = query.Seq,
                }), DeliveryMethod.ReliableOrdered);
            }
            RimLog.Message(Prefix + " faction query reply fid=" + query.FactionId + " online=" +
                           (online ? "true" : "false") + " seq=" + query.Seq);
        }

        internal static void HandleReply(FactionStateReply reply)
        {
            if (reply == null)
            {
                return;
            }
            PendingQuery pending;
            if (Pending.TryGetValue(reply.Seq, out pending) && pending.FactionId == reply.FactionId)
            {
                Pending.Remove(reply.Seq);
                RimLog.Message(Prefix + " faction query answer fid=" + reply.FactionId + " online=" +
                               (reply.Online ? "true" : "false") + " seq=" + reply.Seq);
                SafeInvoke(pending.Callback, reply.Online);
            }
            SetOnline(reply.FactionId, reply.Online, "query reply");
        }

        /// <summary>Drops queries that never got an answer and treats them as offline (blocked).</summary>
        public static void Poll()
        {
            // The host's own faction never goes through CreateFor, so keep its row alive here.
            if (Session.IsServer)
            {
                int self = LocalFactionId();
                if (self != 0)
                {
                    SetOnline(self, true, "host self");
                }
            }
            if (Pending.Count == 0)
            {
                return;
            }
            long now = NowMs();
            List<int> expired = null;
            foreach (KeyValuePair<int, PendingQuery> kv in Pending)
            {
                if (now >= kv.Value.DeadlineMs)
                {
                    if (expired == null)
                    {
                        expired = new List<int>();
                    }
                    expired.Add(kv.Key);
                }
            }
            if (expired == null)
            {
                return;
            }
            for (int i = 0; i < expired.Count; i++)
            {
                PendingQuery p = Pending[expired[i]];
                Pending.Remove(expired[i]);
                RimLog.Warning(Prefix + " faction query timeout fid=" + p.FactionId + " seq=" + expired[i] +
                               " -> blocked (default deny)");
                SafeInvoke(p.Callback, false);
            }
        }

        private static void SafeInvoke(Action<bool> callback, bool online)
        {
            try
            {
                callback(online);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " faction query callback failed: " + e);
            }
        }

        // ---- war -------------------------------------------------------------------------

        public static void RequestWar(int targetFactionId)
        {
            int mine = LocalFactionId();
            if (mine == 0 || targetFactionId == 0 || targetFactionId == mine)
            {
                return;
            }
            Faction a = FindFaction(mine);
            Faction b = FindFaction(targetFactionId);
            if (a == null || b == null)
            {
                RimLog.Warning(Prefix + " war request skipped: faction missing mine=" + mine + " target=" + targetFactionId);
                return;
            }
            if (!CanDeclareWar(a, b))
            {
                RimLog.Message(Prefix + " war ignored: already hostile a=" + mine + " b=" + targetFactionId);
                return;
            }
            if (Session.IsServer)
            {
                HostDeclareWar(mine, targetFactionId, "host local");
                return;
            }
            if (!Session.IsClient || !Session.HandshakeOk)
            {
                RimLog.Warning(Prefix + " war request skipped: no host link");
                return;
            }
            Session.SendToHost(NetCodec.IdWarRequest, new WarRequest { TargetFactionId = targetFactionId });
            RimLog.Message(Prefix + " war request sent target=" + targetFactionId);
        }

        internal static void HandleWarRequest(NetPeer peer, WarRequest request)
        {
            if (!Session.IsServer || request == null)
            {
                return;
            }
            int fid;
            if (!PlayerFactionSync.TryGetAssignedFactionId(peer, out fid))
            {
                RimLog.Warning(Prefix + " war request skipped: peer has no faction id");
                return;
            }
            HostDeclareWar(fid, request.TargetFactionId, "host verified");
        }

        /// <summary>Host: re-check with its own relations, then broadcast. No reply on refusal.</summary>
        private static void HostDeclareWar(int aId, int bId, string why)
        {
            Faction a = FindFaction(aId);
            Faction b = FindFaction(bId);
            if (a == null || b == null)
            {
                RimLog.Warning(Prefix + " war skipped: faction missing a=" + aId + " b=" + bId);
                return;
            }
            if (!CanDeclareWar(a, b))
            {
                RimLog.Message(Prefix + " war refused (already hostile) a=" + aId + " b=" + bId +
                               " aToB=" + SafeGoodwill(a, b) + " bToA=" + SafeGoodwill(b, a));
                return;
            }
            NetManager net = Session.Net;
            if (net != null)
            {
                net.Broadcast(NetCodec.Pack(NetCodec.IdWarDeclared, new WarDeclared { A = aId, B = bId }));
            }
            ApplyWar(aId, bId, why);
            RimLog.Message(Prefix + " war declared a=" + aId + " b=" + bId + " broadcast=1");
        }

        internal static void HandleWarDeclared(WarDeclared msg)
        {
            if (msg == null || msg.A == 0 || msg.B == 0)
            {
                return;
            }
            ApplyWar(msg.A, msg.B, "broadcast");
        }

        private static bool CanDeclareWar(Faction a, Faction b)
        {
            EnsureRelation(a, b);
            return SafeGoodwill(a, b) > HostileGoodwill && SafeGoodwill(b, a) > HostileGoodwill;
        }

        /// <summary>
        /// 两个派系之间没有关系对象时，按原版补一份。
        ///
        /// 为什么要这一步：远程玩家派系是运行中新建的，原版只在开局（FactionManager 初始化）把
        /// 所有派系两两建好关系。新建之后如果没有逐个 TryMakeInitialRelationsWith，关系查询会走到
        /// Faction.RelationWith 的兜底分支 —— 那边先 Log.Error 再返回 dummy；2026-12-08 00:40 的
        /// 问题就是这条路把 Settlement.GetCaravanGizmos 的 Postfix 直接抛成了 NRE，
        /// 屏幕上表现为「访问按钮消失」「点进攻没反应」。
        /// </summary>
        private static void EnsureRelation(Faction a, Faction b)
        {
            if (a == null || b == null || a == b)
            {
                return;
            }
            try
            {
                if (a.RelationWith(b, allowNull: true) == null)
                {
                    a.TryMakeInitialRelationsWith(b);
                    RimLog.Message(Prefix + " faction relations: repaired " + a.loadID + " <-> " + b.loadID);
                }
            }
            catch (Exception e)
            {
                // relations 列表本身是 null（手工 new 出来的派系没初始化）时会走到这里。
                // 不吞：打出来，让下次排查直接看到是哪个派系坏了。
                RimLog.Error(Prefix + " faction relations: cannot repair " + a.loadID + " <-> " + b.loadID + ": " + e);
            }
        }

        /// <summary>读好感，坏关系不抛异常（原版 GoodwillWith 在关系缺失时会抛空引用）。</summary>
        private static int SafeGoodwill(Faction a, Faction b)
        {
            if (a == null || b == null || a == b)
            {
                return 0;
            }
            try
            {
                return a.GoodwillWith(b);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " goodwill read failed (" + a.loadID + " -> " + b.loadID + "): " + e.Message);
                return 0;
            }
        }

        internal static void ApplyWar(int aId, int bId, string why)
        {
            Faction a = FindFaction(aId);
            Faction b = FindFaction(bId);
            if (a == null || b == null)
            {
                RimLog.Warning(Prefix + " war apply skipped: faction missing a=" + aId + " b=" + bId);
                return;
            }
            int aToBBefore = SafeGoodwill(a, b);
            int bToABefore = SafeGoodwill(b, a);
            WriteGoodwill(a, b, WarGoodwill);
            WriteGoodwill(b, a, WarGoodwill);
            RimLog.Message(Prefix + " war applied a=" + aId + " b=" + bId + " goodwill=" + WarGoodwill +
                           " aToB was=" + aToBBefore + " now=" + SafeGoodwill(a, b) +
                           " bToA was=" + bToABefore + " now=" + SafeGoodwill(b, a) + " why=" + why);
        }

        /// <summary>Write one direction to -100 and let vanilla recompute the relation kind.</summary>
        private static void WriteGoodwill(Faction from, Faction to, int value)
        {
            try
            {
                FactionRelation relation = from.RelationWith(to, true);
                if (relation == null)
                {
                    relation = new FactionRelation(to, FactionRelationKind.Hostile);
                    from.SetRelation(relation);
                }
                relation.baseGoodwill = value;
                bool sentLetter = false;
                relation.CheckKindThresholds(from, false, null, default(GlobalTargetInfo), out sentLetter);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " war goodwill write failed from=" + from.loadID + " to=" + to.loadID + ": " + e);
            }
        }

        // ---- attack gate (step 1: war, step 2: online) -----------------------------------

        /// <summary>
        /// Wraps the vanilla attack action. Order is fixed: war first, then the host's online answer.
        /// A refused gate means the vanilla action is never called at all.
        /// </summary>
        internal static void GateAttack(Settlement settlement, Action vanilla)
        {
            if (vanilla == null)
            {
                return;
            }
            Faction target = settlement == null ? null : settlement.Faction;
            if (target == null)
            {
                vanilla();
                return;
            }
            int targetId = target.loadID;
            // War is no longer a precondition here: the "attack without declaring war?" question is
            // asked when the caravan actually arrives (MapEnter), because that is where the cost is
            // decided. Keeping the button clickable was an explicit instruction.
            RequestOnline(targetId, delegate (bool online)
            {
                if (online)
                {
                    RimLog.Message(Prefix + " attack gate pass target=" + targetId);
                    vanilla();
                }
                else
                {
                    RimLog.Message(Prefix + " attack blocked: offline target=" + targetId);
                    Blocked("此玩家派系已掉线，不可进攻");
                }
            });
        }

        /// <summary>War == both directions of goodwill at or below -75. No record table anywhere.</summary>
        public static bool IsAtWar(int aId, int bId)
        {
            if (aId == 0 || bId == 0)
            {
                return false;
            }
            Faction a = FindFaction(aId);
            Faction b = FindFaction(bId);
            if (a == null || b == null)
            {
                return false;
            }
            EnsureRelation(a, b);
            return SafeGoodwill(a, b) <= HostileGoodwill && SafeGoodwill(b, a) <= HostileGoodwill;
        }

        private static void Blocked(string text)
        {
            try
            {
                Find.WindowStack.Add(new Dialog_MessageBox(text, null, null, "知道了", null, null, false, null, null, WindowLayer.GameUI));
                RimLog.Message(Prefix + " attack dialog shown text=" + text);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " attack dialog failed: " + e);
            }
        }

        // ---- faction helpers -------------------------------------------------------------

        public static bool IsPlayerFaction(Faction faction)
        {
            if (faction == null || faction.def == null)
            {
                return false;
            }
            if (faction.def == FactionDefOf.PlayerColony)
            {
                return true;
            }
            FactionDef remote = FactionView.RemoteDef;
            return remote != null && faction.def == remote;
        }

        /// <summary>Another player's colony: a player faction that is not this process's own.</summary>
        public static bool IsOtherPlayerFaction(Faction faction)
        {
            return IsPlayerFaction(faction) && faction.loadID != LocalFactionId();
        }

        public static int LocalFactionId()
        {
            // Nothing is loaded yet at the main menu (and while a world is generating). Find.FactionManager
            // is `World.factionManager`, and Find.World is null with no game, so it must not be evaluated
            // before Current.Game is known to exist. Session.Poll() runs every frame from Root_Entry.Update,
            // so a throw here also kills the rest of that tick.
            if (Current.Game == null || Find.World == null || Find.FactionManager == null)
            {
                return 0;
            }
            if (Session.IsServer)
            {
                Faction f = Faction.OfPlayerSilentFail;
                return f == null ? 0 : f.loadID;
            }
            return PlayerFactionSync.ClientFactionId > 0 ? PlayerFactionSync.ClientFactionId : 0;
        }

        internal static Faction FindFaction(int loadID)
        {
            if (loadID == 0 || Find.FactionManager == null)
            {
                return null;
            }
            foreach (Faction f in Find.FactionManager.AllFactionsListForReading)
            {
                if (f != null && f.loadID == loadID)
                {
                    return f;
                }
            }
            return null;
        }

        /// <summary>Host: the tile of that faction's settlement — the same one SettlementAdded carries.</summary>
        public static int SettlementTileOf(int factionId)
        {
            try
            {
                if (factionId == 0 || Find.WorldObjects == null)
                {
                    return 0;
                }
                List<Settlement> settlements = Find.WorldObjects.Settlements;
                if (settlements == null)
                {
                    return 0;
                }
                for (int i = 0; i < settlements.Count; i++)
                {
                    Settlement s = settlements[i];
                    if (s != null && s.Faction != null && s.Faction.loadID == factionId)
                    {
                        return s.Tile.tileId;
                    }
                }
            }
            catch (Exception)
            {
            }
            return 0;
        }

        // ---- peer back broadcast ---------------------------------------------------------

        /// <summary>Host, on an accepted handshake: write the row itself, then tell everyone.</summary>
        internal static void BroadcastPeerBack(int factionId, string playerName)
        {
            if (!Session.IsServer || factionId == 0)
            {
                return;
            }
            Faction f = FindFaction(factionId);
            string factionName = f == null || string.IsNullOrEmpty(f.Name) ? playerName : f.Name;
            int tileId = SettlementTileOf(factionId);
            CaravanManifestSync.OnPeerBack(factionId);
            NetManager net = Session.Net;
            if (net != null)
            {
                net.Broadcast(NetCodec.Pack(NetCodec.IdPeerBack, new PeerBack
                {
                    FactionId = factionId,
                    TileId = tileId,
                    Name = factionName ?? "",
                }));
            }
            RimLog.Message(Prefix + " peer back broadcast fid=" + factionId + " tile=" + tileId +
                           " name=" + (factionName ?? ""));
        }

        internal static void HandlePeerBack(PeerBack msg)
        {
            if (msg == null || msg.FactionId == 0)
            {
                return;
            }
            SetOnline(msg.FactionId, true, "peer back");
            CaravanManifestSync.OnPeerBack(msg.FactionId);
            // 兜底：这个包里本来就带着对方的殖民地地块，以前只在信里念一遍就完了。
            // 本地缺这栋房子就补上，补的是世界地图上的标记，不含地图内容。
            SettlementSync.EnsureFromPeerBack(msg.FactionId, msg.TileId, msg.Name);
            string who = string.IsNullOrEmpty(msg.Name) ? "一名玩家" : msg.Name;
            string where = msg.TileId == 0 ? "未知地块" : ("地块 " + msg.TileId);
            ConnectionWatch.Letter("已重新连接", who + " 已重新连接到服务器（" + where + "）。");
        }

        internal static void HandlePeerLeftPacket(PeerLeft left)
        {
            if (left == null)
            {
                return;
            }
            if (left.FactionId != 0)
            {
                SetOnline(left.FactionId, false, "peer left");
            }
        }
    }

    // The "宣战" button used to be added here (Settlement.GetGizmos, the row you get when selecting
    // the settlement itself). The user's rule is that it belongs in the SAME row as the vanilla
    // attack button, i.e. the bottom bar of a caravan standing on that settlement
    // (Settlement.GetCaravanGizmos). Moved there — see Patch_CaravanVisitGizmo.

    /// <summary>
    /// Wraps the vanilla world-map attack option. The vanilla action is only called when both gates
    /// pass (war first, then the host's authoritative online answer).
    /// </summary>
    [HarmonyPatch(typeof(CaravanArrivalAction_AttackSettlement), "GetFloatMenuOptions")]
    public static class Patch_AttackSettlementGate
    {
        private static void Postfix(Settlement settlement, ref IEnumerable<FloatMenuOption> __result)
        {
            try
            {
                if (__result == null || settlement == null || !FactionState.IsOtherPlayerFaction(settlement.Faction))
                {
                    return;
                }
                List<FloatMenuOption> list = new List<FloatMenuOption>();
                foreach (FloatMenuOption option in __result)
                {
                    if (option == null)
                    {
                        continue;
                    }
                    Action vanilla = option.action;
                    if (vanilla != null)
                    {
                        Settlement target = settlement;
                        option.action = delegate
                        {
                            FactionState.GateAttack(target, vanilla);
                        };
                    }
                    list.Add(option);
                }
                __result = list;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] attack gate failed: " + e);
            }
        }
    }

    // A gate used to live on Settlement.Attackable and returned false while the two sides were not
    // at war, which removed the attack button entirely. That was wrong and the user rejected it:
    // the button must stay clickable, and the "attack without declaring war?" question is asked
    // when the attack actually starts (see Patch_SettlementUtilityAttackGate in MapEnter.cs).

    /// <summary>
    /// The bottom bar of a caravan standing on another player's settlement. Vanilla yields only
    /// "attack" there (Settlement.GetCaravanGizmos, gated on Attackable). "访问" belongs right next
    /// to it — that is where the user expects it, not on the settlement itself.
    /// </summary>
    [HarmonyPatch(typeof(Settlement), nameof(Settlement.GetCaravanGizmos))]
    public static class Patch_VisitGizmo
    {
        private static void Postfix(Settlement __instance, ref IEnumerable<Gizmo> __result)
        {
            try
            {
                if (__instance == null || !FactionState.IsOtherPlayerFaction(__instance.Faction))
                {
                    return;
                }
                int mine = FactionState.LocalFactionId();
                if (mine == 0)
                {
                    return;
                }
                List<Gizmo> list = new List<Gizmo>();
                if (__result != null)
                {
                    foreach (Gizmo g in __result)
                    {
                        list.Add(g);
                    }
                }
                // War and peace-entry live in the same row as the vanilla attack button. Once at war,
                // "宣战" and "访问" make no sense and only the attack entry stays.
                if (!FactionState.IsAtWar(mine, __instance.Faction.loadID))
                {
                    list.Add(new Command_Action
                    {
                        defaultLabel = "宣战",
                        defaultDesc = "把双方好感度直接写到 -100，从此敌对。每一端都按主机广播的结果写。",
                        action = delegate
                        {
                            FactionState.RequestWar(__instance.Faction.loadID);
                        },
                    });
                    list.Add(new Command_Action
                    {
                        defaultLabel = "访问",
                        defaultDesc = "和平进入对方这块殖民地：向对方请求这张地图，部队交给图主计算。不要求宣战。",
                        action = delegate
                        {
                            MapEnter.RequestEnter(__instance, "visit");
                        },
                    });
                }
                __result = list;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] visit gizmo failed: " + e);
            }
        }
    }

    /// <summary>
    /// Vanilla's visit arrival only prints a letter — it never opens the settlement's map. Left
    /// alone, the right-click "访问" path would therefore do nothing at all while our own button
    /// does the real thing: two entries, two behaviours. Both go through the same chain now.
    /// </summary>
    [HarmonyPatch(typeof(CaravanArrivalAction_VisitSettlement), "Arrived")]
    public static class Patch_VisitSettlementArrived
    {
        private static bool Prefix(Settlement ___settlement)
        {
            try
            {
                if (___settlement == null || !FactionState.IsOtherPlayerFaction(___settlement.Faction))
                {
                    return true;
                }
                // Arriving is NOT entering. The player must pick 进攻 or 访问 from the bottom bar
                // themselves; auto-requesting here meant a caravan that merely walked onto the tile
                // pulled the other player's map without anyone pressing anything.
                RimLog.Message("[PeaceOrWar] map enter: arrived at another player's settlement tile=" +
                               ___settlement.Tile.tileId + " - waiting for the player to choose");
                MapEnter.HintArrived(___settlement);
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] visit arrival gate failed: " + e);
                return true;
            }
        }
    }
}
