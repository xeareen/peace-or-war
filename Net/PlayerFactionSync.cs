using System;
using System.Collections.Generic;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// M2/T5: host gives the joining client a player faction of its own and tells it the id/name.
    /// Single client only for M2 - the faction is created after the world exists, before the
    /// world snapshot is taken, so the client actually loads a world containing it.
    /// </summary>
    public static class PlayerFactionSync
    {
        private const string Prefix = Bootstrap.Prefix;

        // ---- "no world yet" -----------------------------------------------------------
        // Find.FactionManager => World.factionManager (Verse/Find.cs:188) and
        // Find.WorldObjects => World.worldObjects (Verse/Find.cs:194): both dereference a null
        // World, so `Find.<x> == null` throws before the comparison. Find.World itself does not
        // throw (it returns Current.CreatingWorld, possibly null), which is why it must be the
        // short-circuit in front of every FactionManager / WorldObjects read. Same order as
        // SettlementSync.cs:563. Also Faction.OfPlayerSilentFail ends in
        // `return Find.FactionManager.OfPlayer;` (RimWorld/Faction.cs), so it is the same hole
        // reached through a different name.
        private static long _lastNoWorldMs;

        /// <summary>At most one such line every 10 s.</summary>
        private static void LogNoWorld(string text)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastNoWorldMs < 10000L)
            {
                return;
            }
            _lastNoWorldMs = now;
            RimLog.Warning(text);
        }

        public static void CreateFor(NetPeer peer, string playerName)
        {
            try
            {
                if (Find.World == null || Find.FactionManager == null)
                {
                    RimLog.Warning(Prefix + " player faction skipped: host has no world yet");
                    return;
                }

                // Remote players use their own non-player def: two defs with isPlayer=true in one
                // world break vanilla inspect/goodwill code. See FactionView.
                FactionDef def = FactionView.RemoteDef;
                if (def == null)
                {
                    RimLog.Error(Prefix + " remote player def missing; falling back to PlayerColony (expect inspect spam)");
                    Faction player = Faction.OfPlayerSilentFail;
                    def = player != null ? player.def : FactionDefOf.PlayerColony;
                }
                // Reconnect: reuse the faction created for this player in an earlier session,
                // so the world does not accumulate one faction + settlement per reconnect.
                string playerNameTrimmed = string.IsNullOrEmpty(playerName) ? "Player" : playerName.Trim();
                if (playerNameTrimmed.Length > 40)
                {
                    playerNameTrimmed = playerNameTrimmed.Substring(0, 40);
                }
                string wantedName = playerNameTrimmed + " colony";
                List<Faction> known = Find.FactionManager.AllFactionsListForReading;
                if (known != null)
                {
                    for (int i = 0; i < known.Count; i++)
                    {
                        Faction f = known[i];
                        if (f == null || f.def != def || f.Name != wantedName)
                        {
                            continue;
                        }
                        AssignedFactions[peer] = f.loadID;
                        NetManager existingNet = Session.Net;
                        if (existingNet != null)
                        {
                            existingNet.Send(peer, NetCodec.Pack(NetCodec.IdPlayerFaction, new PlayerFaction
                            {
                                FactionId = f.loadID,
                                Name = f.Name,
                                Def = def.defName,
                                Kind = "player",
                                List = true,
                            }), DeliveryMethod.ReliableOrdered);
                        }
                        RimLog.Message(Prefix + " player faction reused id=" + f.loadID + " name=" + f.Name + " for reconnect");
                        return;
                    }
                }

                List<Faction> all = Find.FactionManager.AllFactionsListForReading;
                int before = all == null ? 0 : all.Count;
                // VEF's postfix can throw after the faction was already added, so a throw here
                // is not proof that creation failed: re-check the manager before falling back.
                Exception createError = null;
                try
                {
                    // 原版建派系会在结尾给「非隐藏、非玩家 def」的派系随机发一个据点（NewGeneratedFaction
                    // 末尾那段）。这里先用 hidden=true 走同一个生成器把派系建出来，跳过发据点那一段；
                    // 建完立刻把 hidden 复位成「没有显式值」：可见性回落到派系定义（可见），存档里也不会多写字段。
                    // IdeoGenerationParms 的参数与 CreateFactionAndAddToManager 逐参数一致，唯一差别是
                    // 那个方法把 hidden 写死成 null。
                    IdeoGenerationParms ideoParms = new IdeoGenerationParms(
                        def, false, null, null, def.forcedMemes, false, false, false, def.fixedIdeo,
                        def.ideoName, def.styles, def.deityPresets, def.hiddenIdeo, def.ideoDescription,
                        def.requiredPreceptsOnly);
                    Faction created = FactionGenerator.NewGeneratedFaction(new FactionGeneratorParms(def, ideoParms, true));
                    if (created != null)
                    {
                        created.hidden = null;
                        Find.FactionManager.Add(created);
                    }
                }
                catch (Exception e)
                {
                    createError = e;
                    // Log the original stack: rethrowing would replace it with this line.
                    RimLog.Warning(Prefix + " faction generator threw: " + e);
                }
                all = Find.FactionManager.AllFactionsListForReading;
                if (all == null || all.Count <= before)
                {
                    // Vanilla generator failed (1.7 API expects a PlanetLayer the game has not
                    // initialised yet); build the faction by hand instead of degrading.
                    Faction manual = new Faction();
                    manual.def = def;
                    // A bare Faction has no Ideo tracker; FactionManagerTick's goodwill
                    // recalculation (GoodwillSituationWorker_SameIdeo) dereferences it and NREs.
                    manual.ideos = new FactionIdeosTracker(manual);
                    // FactionManager.Add does not assign an id; the generator normally does.
                    manual.loadID = Find.UniqueIDsManager != null ? Find.UniqueIDsManager.GetNextFactionID() : -1;
                    Find.FactionManager.Add(manual);
                    all = Find.FactionManager.AllFactionsListForReading;
                    if (all == null || all.Count <= before)
                    {
                        if (createError != null)
                        {
                            throw createError;
                        }
                        RimLog.Warning(Prefix + " player faction creation produced no faction def=" + def.defName);
                        return;
                    }
                    RimLog.Message(Prefix + " player faction created manually id=" + manual.loadID);
                    FactionState.SetOnline(manual.loadID, true, "faction created manual");
                }
                if (createError != null)
                {
                    RimLog.Warning(Prefix + " player faction create threw but the faction exists: " + createError.GetType().Name);
                }

                Faction faction = all[all.Count - 1];
                string name = playerNameTrimmed;

                // Faction.Name has no public setter; the generator fills the private field.
                System.Reflection.FieldInfo nameField = typeof(Faction).GetField("name", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (nameField != null)
                {
                    nameField.SetValue(faction, name + " colony");
                }
                RimLog.Message(Prefix + " player faction created id=" + faction.loadID + " name=" + faction.Name + " def=" + def.defName);
                FactionState.SetOnline(faction.loadID, true, "faction created");
                WorldSync.InvalidateSnapshot("faction " + faction.loadID + " created");

                InitializeRelations(faction);
                AssignedFactions[peer] = faction.loadID;

                var packet = new PlayerFaction
                {
                    FactionId = faction.loadID,
                    Name = faction.Name,
                    Def = def.defName,
                    Kind = "player",
                    List = true,
                };
                NetManager net = Session.Net;
                if (net != null)
                {
                    net.Send(peer, NetCodec.Pack(NetCodec.IdPlayerFaction, packet), DeliveryMethod.ReliableOrdered);
                    RimLog.Message(Prefix + " player faction sent to peer id=" + faction.loadID + " name=" + faction.Name);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " player faction failed: " + e);
                FallbackToHostFaction(peer, playerName);
            }
        }

        /// <summary>Documented M2 degradation: if generation fails, the client joins the host faction.</summary>
        private static void FallbackToHostFaction(NetPeer peer, string playerName)
        {
            try
            {
                // 这条兜底是从 CreateFor 的 catch 里进来的，也就是"别的地方刚炸过"的时候；
                // Faction.OfPlayerSilentFail 末尾是 Find.FactionManager.OfPlayer，世界没加载
                // 时它自己就抛 NRE，会把兜底变成第二个抛出点。
                if (Current.Game == null || Find.World == null || Find.FactionManager == null)
                {
                    LogNoWorld(Prefix + " player faction fallback skipped: world not loaded yet");
                    return;
                }
                Faction host = Faction.OfPlayerSilentFail;
                if (host == null)
                {
                    RimLog.Warning(Prefix + " player faction fallback skipped: host has no player faction");
                    return;
                }
                RimLog.Warning(Prefix + " player faction fallback host faction id=" + host.loadID + " name=" + host.Name);
                AssignedFactions[peer] = host.loadID;
                NetManager net = Session.Net;
                if (net != null)
                {
                    net.Send(peer, NetCodec.Pack(NetCodec.IdPlayerFaction, new PlayerFaction
                    {
                        FactionId = host.loadID,
                        Name = host.Name,
                        Def = host.def.defName,
                        Kind = "host",
                        List = true,
                    }), DeliveryMethod.ReliableOrdered);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " player faction fallback failed: " + e);
            }
        }

        /// <summary>
        /// A faction added by hand has no FactionRelation entries, and every RelationWith call
        /// then logs "Faction X has null relation with Y. Returning dummy relation." (seen 1007
        /// times in one 440-mod run). Give it neutral relations with everyone, both directions.
        /// </summary>
        private static void InitializeRelations(Faction faction)
        {
            List<Faction> all = Find.FactionManager.AllFactionsListForReading;
            int count = 0;
            Exception firstError = null;
            for (int i = 0; i < all.Count; i++)
            {
                Faction other = all[i];
                if (other == faction)
                {
                    continue;
                }
                try
                {
                    other.TryMakeInitialRelationsWith(faction);
                    faction.TryMakeInitialRelationsWith(other);
                    count++;
                }
                catch (Exception e)
                {
                    if (firstError == null)
                    {
                        firstError = e;
                    }
                }
            }
            RimLog.Message(Prefix + " player faction relations initialized with " + count + " factions" +
                           (firstError != null ? "; first error: " + firstError.GetType().Name : ""));
        }

        private static readonly System.Collections.Generic.Dictionary<NetPeer, int> AssignedFactions =
            new System.Collections.Generic.Dictionary<NetPeer, int>();

        /// <summary>
        /// 这条包声称的派系，是不是这条连接自己的派系。
        ///
        /// 为什么需要：转发类消息（部队、进图、协作开关、标记、材料）里都带"我是谁"的字段，
        /// 但转发时从来没人核对过这个字段和连接背后的真实身份对不对。任何一端都能填别人的号，
        /// 主机照原样播出去，真正的那一端就照单执行了。
        ///
        /// peer == null 表示本机自己产生的包（本地直调），一律放行；
        /// 从网络来的包必须和握手时登记的派系一致，否则当成伪造丢掉并记一行。
        /// </summary>
        internal static bool PeerMayClaim(NetPeer peer, int factionId)
        {
            try
            {
                if (peer == null)
                {
                    return true;
                }
                int actual;
                if (!TryGetAssignedFactionId(peer, out actual))
                {
                    return false;
                }
                return factionId > 0 && actual == factionId;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Faction id the host assigned to this peer (used to verify ledger ownership).</summary>
        public static bool TryGetAssignedFactionId(NetPeer peer, out int factionId)
        {
            if (peer != null && AssignedFactions.TryGetValue(peer, out factionId))
            {
                return true;
            }
            factionId = -1;
            return false;
        }

        /// <summary>
        /// Reverse of <see cref="TryGetAssignedFactionId"/>: which peer plays this faction, if it is
        /// still connected. Needed to address one player instead of everyone (the 15 MB map and the
        /// 60 Hz position stream were both broadcast, so every additional player paid for them).
        /// </summary>
        public static bool TryGetPeerForFaction(int factionId, out NetPeer peer)
        {
            peer = null;
            if (factionId == 0)
            {
                return false;
            }
            foreach (System.Collections.Generic.KeyValuePair<NetPeer, int> pair in AssignedFactions)
            {
                if (pair.Value != factionId)
                {
                    continue;
                }
                NetPeer candidate = pair.Key;
                if (candidate == null || candidate.ConnectionState != ConnectionState.Connected)
                {
                    continue;
                }
                peer = candidate;
                return true;
            }
            return false;
        }

        /// <summary>Faction id this peer plays (-1 while unknown). Valid until OnDisconnected.</summary>
        public static int FactionOfPeer(NetPeer peer)
        {
            int factionId;
            if (peer != null && AssignedFactions.TryGetValue(peer, out factionId))
            {
                return factionId;
            }
            return -1;
        }

        public static void OnDisconnected(NetPeer peer)
        {
            if (peer != null)
            {
                AssignedFactions.Remove(peer);
            }
        }

        public static void OnFaction(PlayerFaction faction)
        {            if (faction == null)
            {
                return;
            }
            RimLog.Message(Prefix + " my faction " + faction.Name + " id=" + faction.FactionId + " def=" + faction.Def);
            _clientFactionId = faction.FactionId;
            FactionState.SetOnline(_clientFactionId, true, "faction adopted");
            Adopt();
        }

        private static int _clientFactionId = -1;

        /// <summary>Host-assigned faction id for this client; -1 until the host says.</summary>
        public static int ClientFactionId { get { return _clientFactionId; } }

        /// <summary>True once this client's own faction is the game's player faction.</summary>
        public static bool IsAdopted()
        {
            if (Session.IsServer) return true;
            if (_clientFactionId < 0) return false;
            // 客户端在世界下载完之前就会被问到（Landing / RemoteBuild 都拿它当开关）。
            // Faction.OfPlayerSilentFail 结束于 Find.FactionManager.OfPlayer，此刻调用即 NRE。
            if (Current.Game == null || Find.World == null || Find.FactionManager == null)
            {
                LogNoWorld(Prefix + " player faction adopted check skipped: world not loaded yet id=" + _clientFactionId);
                return false;
            }
            Faction p = Faction.OfPlayerSilentFail;
            return p != null && p.loadID == _clientFactionId;
        }

        /// <summary>
        /// Client side: a faction that joined after us is missing from our world; build a stand-in
        /// with the same id so that player's settlement map marker is not dropped.
        /// </summary>
        internal static Faction EnsureOtherPlayerFaction(int factionId, string playerName, bool nameIsExact = false)
        {
            if (factionId <= 0 || Session.IsServer)
            {
                return null;
            }
            // 旧写法 `... || Find.FactionManager == null` 自己就是崩溃点：主菜单下
            // Current.Game 为 null，第二个操作数先求值就炸了，`== null` 永远轮不到
            // （栈顶 Verse.Find.get_FactionManager => World.factionManager）。顺序固定为
            // Current.Game -> Find.World -> 字段，与 SettlementSync.cs:563 一致。
            if (Current.Game == null || Find.World == null || Find.FactionManager == null)
            {
                LogNoWorld(Prefix + " other player faction stand-in skipped: world not loaded yet id=" + factionId);
                return null;
            }
            if (factionId == _clientFactionId)
            {
                // Never mirror ourselves: a stand-in would share our loadID and can win the
                // loadID lookup in Adopt, leaving our own colonists outside the player faction.
                return null;
            }
            try
            {
                foreach (Faction f in Find.FactionManager.AllFactionsListForReading)
                {
                    if (f != null && f.loadID == factionId) return f;
                }
                Faction stand = new Faction();
                stand.def = FactionView.RemoteDef;
                stand.ideos = new FactionIdeosTracker(stand);
                stand.loadID = factionId;
                System.Reflection.FieldInfo nameField = typeof(Faction).GetField("name", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (nameField != null)
                {
                    // nameIsExact：传进来的是"主机记录的派系显示名"，不能再拼 " colony" 后缀，
                    // 否则玩家自己改的名字会被改回去一次。
                    nameField.SetValue(stand, nameIsExact
                        ? (string.IsNullOrEmpty(playerName) ? "player colony" : playerName)
                        : (string.IsNullOrEmpty(playerName) ? "player" : playerName) + " colony");
                }
                Find.FactionManager.Add(stand);
                RimLog.Message(Prefix + " other player faction stand-in created id=" + factionId + " name=" + stand.Name);
                return stand;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " other player faction stand-in failed: " + e.GetType().Name);
                return null;
            }
        }

        /// <summary>Spawned humanlike pawns of a faction across all loaded maps.</summary>
        private static int ColonistCountOf(Faction faction)
        {
            int count = 0;
            try
            {
                List<Map> maps = Find.Maps;
                if (maps == null || faction == null)
                {
                    return 0;
                }
                foreach (Map map in maps)
                {
                    if (map == null || map.mapPawns == null)
                    {
                        continue;
                    }
                    foreach (Pawn pawn in map.mapPawns.AllPawnsSpawned)
                    {
                        if (pawn != null && pawn.RaceProps != null && pawn.RaceProps.Humanlike && pawn.Faction == faction)
                        {
                            count++;
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
            return count;
        }

        /// <summary>
        /// Makes the host-assigned faction this client's player faction. Called when the faction
        /// message arrives and again after the world snapshot loads (the load rebuilds the manager).
        /// </summary>
        public static void Adopt()
        {
            if (_clientFactionId < 0 || Session.IsServer)
            {
                return;
            }
            try
            {
                // At the main menu there is no game yet; FactionManager would throw. The adopt is
                // retried by WorldSync.VerifyLoaded after the snapshot is loaded.
                // Current.Game alone is not enough: World is assigned separately, so during a load
                // Find.World can still be null while Current.Game is already set - and then
                // `Find.FactionManager` throws again. Find.World does not throw, so it goes second.
                if (Current.Game == null || Find.World == null)
                {
                    LogNoWorld(Prefix + " player faction adopt skipped: world not loaded yet id=" + _clientFactionId);
                    return;
                }
                FactionManager manager = Find.FactionManager;
                if (manager == null || manager.AllFactionsListForReading == null)
                {
                    return;
                }
                // Stand-ins share the loadID of the faction they mirror, so a plain "first match"
                // can hand us a stand-in while our real faction (the one holding our colonists)
                // sits right next to it. Pick the candidate that actually owns colonists.
                Faction target = null;
                int bestPawns = -1;
                int matches = 0;
                foreach (Faction f in manager.AllFactionsListForReading)
                {
                    if (f.loadID != _clientFactionId)
                    {
                        continue;
                    }
                    matches++;
                    int pawns = ColonistCountOf(f);
                    if (pawns > bestPawns)
                    {
                        bestPawns = pawns;
                        target = f;
                    }
                }
                if (target == null)
                {
                    RimLog.Error(Prefix + " player faction adopt failed: faction id=" + _clientFactionId + " not in manager after load");
                    return;
                }
                if (Faction.OfPlayerSilentFail == target)
                {
                    RimLog.Message(Prefix + " player faction ok id=" + target.loadID + " candidates=" + matches + " pawns=" + bestPawns);
                    return;
                }
                // FactionManager exposes OfPlayer as a getter over the private ofPlayer field.
                System.Reflection.FieldInfo ofPlayer = typeof(FactionManager).GetField("ofPlayer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                if (ofPlayer == null)
                {
                    RimLog.Error(Prefix + " player faction adopt failed: no ofPlayer field");
                    return;
                }
                ofPlayer.SetValue(manager, target);
                RimLog.Message(Prefix + " player faction adopted id=" + target.loadID + " name=" + target.Name +
                               " isPlayer=" + target.IsPlayer + " candidates=" + matches + " pawns=" + bestPawns);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " player faction adopt failed: " + e);
            }
        }
    }
}
