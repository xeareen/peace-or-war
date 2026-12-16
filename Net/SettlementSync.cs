using System;
using System.Collections.Generic;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// M3 step 1.5: event-level real-time landing report.
    /// A client that finishes landing tells the host; the host creates the settlement in its own
    /// world (so the host sees the landing site immediately) and broadcasts it to every other
    /// client, which add the same settlement locally.
    /// No per-tick pawn sync, no host-side map generation: the colony itself stays on the client.
    /// </summary>
    public static class SettlementSync
    {
        private const string Prefix = "[PeaceOrWar]";

        // ---- "no world yet" -----------------------------------------------------------
        // Find.World / Find.FactionManager / Find.WorldObjects are property chains that end in
        // a dereference of Current.Game:
        //   Find.World          => Current.Game.World (falls back to Current.CreatingWorld, else null)
        //   Find.FactionManager => World.factionManager   (Verse/Find.cs:188)
        //   Find.WorldObjects   => World.worldObjects     (Verse/Find.cs:194)
        // So `Find.FactionManager == null` / `Find.WorldObjects == null` THROW when there is no
        // world: the getter dereferences a null World before the comparison can happen. That is
        // exactly the 2026-12-08 19:07:27.032 crash - Verse.Find.get_FactionManager sat on top
        // of the stack, reached from FindFaction. Always test Current.Game / Find.World FIRST;
        // the field test stays second because World.ConstructComponents assigns factionManager
        // and worldObjects after the World object itself exists (that is the mid-load window).
        private static long _lastNoWorldMs;

        /// <summary>At most one such line every 10 s; a join only crosses this state once.</summary>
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

        /// <summary>client → host: I landed at this tile with this name.</summary>
        public static void SendLandingReport(LandingReport report)
        {
            if (report == null || !Session.IsClient)
            {
                return;
            }
            Session.SendToHost(NetCodec.IdLandingReport, report);
        }

        /// <summary>host side: create the landed settlement, then tell the other clients.</summary>
        public static void HandleLandingReport(NetPeer peer, LandingReport report)
        {
            if (!Session.IsServer || report == null)
            {
                return;
            }
            // Host side, but the same window is real: a client can report a landing while the
            // host is still loading a world (quit to the menu keeps the server object alive).
            // Without this the Find.WorldObjects lookup below throws instead of skipping.
            if (Current.Game == null || Find.World == null)
            {
                LogNoWorld(Prefix + " landing report: world not loaded yet, packet skipped tile=" +
                           report.TileId + " faction=" + report.FactionId);
                return;
            }
            Faction faction = FindFaction(report.FactionId);
            if (faction == null)
            {
                RimLog.Warning(Prefix + " landing report: unknown faction " + report.FactionId + " (skipped)");
                return;
            }
            PlanetTile tile = new PlanetTile(report.TileId);
            Settlement existing = Find.WorldObjects.SettlementAt(tile);
            if (existing != null)
            {
                RimLog.Message(Prefix + " landing report: settlement already at tile=" + report.TileId +
                               " (idempotent skip)");
                return;
            }
            Settlement created = CreateSettlement(faction, tile, report.Name);
            if (created == null)
            {
                return;
            }
            RimLog.Message(Prefix + " landing report: host settlement created name=" + created.Name +
                           " tile=" + tile.tileId + " faction=" + faction.loadID +
                           " mapSize=" + report.MapSize + " pawns=" + report.PawnCount +
                           " player=" + report.PlayerName);
            WorldSync.InvalidateSnapshot("settlement of faction " + faction.loadID + " created");
            NotifyLanding(report.PlayerName, created.Name, tile.tileId, false);
            BroadcastSettlement(faction, tile, created.Name, report.MapSize, report.PlayerName);
            // A player who lands while already owning a colony has replaced their world (they had to
            // pick a new tile because the game had no save). Caravans we still hold for them are stale.
            CaravanSync.OnSettlementLanded(faction.loadID);
        }

        /// <summary>client side: the host says another player landed; mirror the settlement locally.</summary>
        public static void HandleSettlementAdded(SettlementAdded added)
        {
            if (!Session.IsClient || added == null)
            {
                return;
            }
            // The host broadcasts IdSettlementAdded to everyone, including a client still
            // downloading or loading the world (19:07:27.032: this packet arrived 6 s before
            // "world download start"). Nothing can be mirrored yet and every Find.* below would
            // throw. Skip quietly - RequestAll asks the host again once the world is up, so this
            // is a delay, not a loss.
            if (Current.Game == null || Find.World == null)
            {
                LogNoWorld(Prefix + " settlement added: world not loaded yet, packet skipped tile=" +
                           added.TileId + " faction=" + added.FactionId);
                return;
            }
            Faction faction = FindFaction(added.FactionId);
            if (faction == null)
            {
                // Third-player case: we joined before this player existed, so their faction is not
                // in our world yet. Build a local stand-in so their colony still shows up.
                faction = PlayerFactionSync.EnsureOtherPlayerFaction(added.FactionId, added.PlayerName);
            }
            if (faction == null)
            {
                RimLog.Warning(Prefix + " settlement added: unknown faction " + added.FactionId + " (skipped)");
                return;
            }
            PlanetTile tile = new PlanetTile(added.TileId);
            bool self = PlayerFactionSync.ClientFactionId == added.FactionId;
            NotifyLanding(added.PlayerName, added.Name, added.TileId, self);
            if (Find.WorldObjects.SettlementAt(tile) != null)
            {
                RimLog.Message(Prefix + " settlement added: already present tile=" + added.TileId + " (skip)");
                return;
            }
            Settlement created = CreateSettlement(faction, tile, added.Name);
            if (created == null)
            {
                return;
            }
            RimLog.Message(Prefix + " settlement added: mirrored name=" + created.Name +
                           " tile=" + tile.tileId + " faction=" + faction.loadID +
                           " player=" + added.PlayerName + " self=" + self);
        }

        /// <summary>
        /// Host side, own landing. A client's landing goes through SendLandingReport, but the host
        /// used to tell nobody: anyone already connected never learned that a new player-owned
        /// settlement appeared, which is exactly "one process has no house of the other faction on
        /// its world map". Same packet, same receivers.
        /// </summary>
        public static void HostLanded(int factionId, int tileId, string name, int mapSize)
        {
            if (!Session.IsServer || factionId == 0)
            {
                return;
            }
            Faction faction = FindFaction(factionId);
            if (faction == null)
            {
                RimLog.Warning(Prefix + " host landed: unknown faction " + factionId);
                return;
            }
            BroadcastSettlement(faction, new PlanetTile(tileId), name, mapSize, Session.PlayerName);
            WorldSync.InvalidateSnapshot("host landed at tile " + tileId);
            RimLog.Message(Prefix + " host landed broadcast: faction=" + factionId + " tile=" + tileId +
                           " name=" + name);
        }

        private static string _lastDump = "";
        private static bool _dumpBroken;

        /// <summary>
        /// One line per process: which player-owned settlements this end can see. The user reported
        /// a world map missing the other player's house; this makes "which end is missing it" a
        /// fact in the log. Only prints when the list actually changes — an earlier version printed
        /// every frame and produced a 1 MB log within seconds.
        /// </summary>
        public static void DumpOnce()
        {
            // Find.WorldObjects is `World.worldObjects`; with no world loaded the getter itself
            // throws, so checking it before Find.World threw every frame on the main menu
            // (2026-12-02 21:30: Root_Entry.Postfix -> DumpOnce NRE, once per second).
            if (_dumpBroken || Current.Game == null || Find.World == null)
            {
                return;
            }
            string text = "";
            try
            {
                WorldObjectsHolder objects = Find.WorldObjects;
                if (objects == null)
                {
                    return;
                }
                foreach (Settlement st in objects.Settlements)
                {
                    if (st == null || st.Faction == null || !FactionState.IsPlayerFaction(st.Faction))
                    {
                        continue;
                    }
                    text += "[tile=" + st.Tile.tileId + " fid=" + st.Faction.loadID +
                            " name=" + st.Name + "]";
                }
            }
            catch (Exception e)
            {
                _dumpBroken = true;
                RimLog.Error(Prefix + " settlement dump failed (disabled for this session): " + e);
                return;
            }
            if (text == _lastDump)
            {
                return;
            }
            _lastDump = text;
            RimLog.Message(Prefix + " world settlements (player factions): " + (text.Length == 0 ? "none" : text));
        }

        // ---- host landing watchdog ---------------------------------------------------
        // The host has to announce its own colony too, and it does not always land through
        // Landing.ReportLanding: on 2026-12-03 13:49 the host landed through the vanilla
        // new-colony flow and neither "landing report" nor "host landed broadcast" ever showed up
        // in a 163 KB log. Every client that joined, and every reconnect after that, kept getting
        // the world snapshot taken before the landing (identical sha 6f876f91 three times), so the
        // host's house was never on the client's world map and the cached snapshot was never
        // invalidated.
        //
        // Watch the world, not one entrance: whatever path produced the colony, notice it once,
        // announce it, and drop the snapshot cache.
        private static readonly HashSet<int> AnnouncedTiles = new HashSet<int>();
        private static string _announcedWorld = "";
        private static bool _watchdogBroken;

        /// <summary>
        /// Tile numbers are only unique inside one world; the same process can quit to the menu and
        /// load a different save, where tile 121743 is a different place. Without this the second
        /// world's colony at a re-used tile would be treated as "already announced" and never
        /// broadcast - the original bug, back again.
        /// </summary>
        private static string WorldKey()
        {
            try
            {
                if (Find.World == null || Find.World.info == null)
                {
                    return "";
                }
                return Find.World.info.seedString + "|" + Find.World.info.persistentRandomValue;
            }
            catch
            {
                return "";
            }
        }

        internal static void TickHostLanded()
        {
            if (_watchdogBroken || !Session.IsServer || Current.Game == null || Find.World == null)
            {
                return;
            }
            try
            {
                string worldKey = WorldKey();
                if (worldKey != _announcedWorld)
                {
                    _announcedWorld = worldKey;
                    AnnouncedTiles.Clear();
                }
                Faction mine = Faction.OfPlayer;
                if (mine == null)
                {
                    return;
                }
                WorldObjectsHolder objects = Find.WorldObjects;
                if (objects == null)
                {
                    return;
                }
                foreach (Settlement st in objects.Settlements)
                {
                    if (st == null || st.Faction == null || st.Faction.loadID != mine.loadID || !st.Tile.Valid)
                    {
                        continue;
                    }
                    if (AnnouncedTiles.Contains(st.Tile.tileId))
                    {
                        continue;
                    }
                    AnnouncedTiles.Add(st.Tile.tileId);
                    int mapSize = 0;
                    try
                    {
                        if (st.HasMap && st.Map != null)
                        {
                            mapSize = st.Map.Size.x;
                        }
                    }
                    catch
                    {
                    }
                    RimLog.Message(Prefix + " host landing watchdog: own colony tile=" + st.Tile.tileId +
                                   " name=" + st.Name + " mapSize=" + mapSize +
                                   " - announcing it (the landing flow did not)");
                    HostLanded(mine.loadID, st.Tile.tileId, st.Name, mapSize);
                }
            }
            catch (Exception e)
            {
                _watchdogBroken = true;
                RimLog.Error(Prefix + " host landing watchdog failed (disabled for this session): " + e);
            }
        }

        private static SettlementAdded BuildPacket(Faction faction, PlanetTile tile, string name, int mapSize, string playerName)
        {
            return new SettlementAdded
            {
                FactionId = faction.loadID,
                TileId = tile.tileId,
                Name = name,
                MapSize = mapSize,
                PlayerName = playerName,
            };
        }

        private static void BroadcastSettlement(Faction faction, PlanetTile tile, string name, int mapSize, string playerName)
        {
            NetManager net = Session.Net;
            if (net == null)
            {
                return;
            }
            net.Broadcast(NetCodec.Pack(NetCodec.IdSettlementAdded,
                                       BuildPacket(faction, tile, name, mapSize, playerName)));
        }

        /// <summary>
        /// 客户端：向主机要一份「哪些玩家在哪些地块有殖民地」的全表。
        /// 这个函数存在的唯一理由：主机落地只广播一次，客户端如果正好在世界加载中，那条广播
        /// 会因为 FindFaction / Find.FactionManager 还没准备好被永久丢掉（SettlementSync.cs 的
        /// HandleSettlementAdded 里那行 "unknown faction ... (skipped)"），而世界快照只在加入时
        /// 发一次、不会重发。没有这个请求，那台客户端的世界地图上就永远少一栋房子。
        /// 调用时机照抄 IdeoSync.RequestAll：握手成功后一次，落地后再一次。
        /// </summary>
        internal static void RequestAll()
        {
            try
            {
                if (!Session.IsClient || !Session.HandshakeOk)
                {
                    return;
                }
                if (Current.Game == null || Find.World == null || Find.WorldObjects == null)
                {
                    // 世界还没加载好，收到也建不出来。落地后那次调用会再问一遍，所以这里是推迟不是丢。
                    RimLog.Message(Prefix + " settlement sync: list request postponed (world not loaded yet)");
                    return;
                }
                Session.SendToHost(NetCodec.IdSettlementListRequest, new SettlementListRequest
                {
                    FactionId = FactionState.LocalFactionId(),
                });
                RimLog.Message(Prefix + " settlement sync: asked host for the player settlement table");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " settlement sync request failed: " + e);
            }
        }

        /// <summary>
        /// 主机：把每条玩家殖民地当成一个普通的 IdSettlementAdded 回给询问者。
        /// 故意不新增响应类型——接收端 HandleSettlementAdded 已经幂等（同地块已有就跳过），
        /// 而且它对没见过的派系会先造替身，正好补上「我加入时这个玩家还不存在」。
        /// </summary>
        internal static void HandleListRequest(NetPeer peer)
        {
            try
            {
                if (!Session.IsServer || peer == null)
                {
                    return;
                }
                NetManager net = Session.Net;
                if (net == null || Current.Game == null || Find.World == null || Find.WorldObjects == null)
                {
                    return;
                }
                int sent = 0;
                List<Settlement> all = Find.WorldObjects.Settlements;
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        Settlement s = all[i];
                        if (s == null || s.Destroyed || s.Faction == null || !FactionState.IsPlayerFaction(s.Faction))
                        {
                            continue;
                        }
                        net.Send(peer,
                                 NetCodec.Pack(NetCodec.IdSettlementAdded, BuildPacket(s.Faction, s.Tile, s.Name, 0, "")),
                                 DeliveryMethod.ReliableOrdered);
                        sent++;
                    }
                }
                RimLog.Message(Prefix + " settlement sync: answered list request with " + sent + " player settlements");

                // 名字放在殖民地之后、同一条可靠有序通道上：上面的 IdSettlementAdded 会让接收端
                // 先把替身派系建出来（HandleSettlementAdded -> EnsureOtherPlayerFaction），
                // 后面这份名字才落得下去——FactionRename.Apply 找不到 loadID 时是静默什么都不做的。
                List<FactionNameEntry> names = new List<FactionNameEntry>();
                List<Faction> factions = Find.FactionManager == null ? null : Find.FactionManager.AllFactionsListForReading;
                if (factions != null)
                {
                    for (int i = 0; i < factions.Count; i++)
                    {
                        Faction f = factions[i];
                        if (f == null || !FactionState.IsPlayerFaction(f))
                        {
                            continue;
                        }
                        names.Add(new FactionNameEntry { FactionId = f.loadID, Name = f.Name ?? "" });
                    }
                }
                if (names.Count > 0)
                {
                    net.Send(peer,
                             NetCodec.Pack(NetCodec.IdFactionNameList, new FactionNameList { Entries = names.ToArray() }),
                             DeliveryMethod.ReliableOrdered);
                }
                RimLog.Message(Prefix + " settlement sync: sent " + names.Count + " faction names with the list answer");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " settlement sync list answer failed: " + e);
            }
        }

        /// <summary>
        /// 客户端：主机随殖民地表一起发来的派系名。
        /// 每条都先保证派系存在（不存在就按主机的名字造替身，用 exactName 不拼 " colony"），
        /// 再落名字。这样"改名发生在替身建立之前"那个窗口就补上了。
        /// </summary>
        internal static void HandleNameList(FactionNameList list)
        {
            try
            {
                if (!Session.IsClient || list == null || list.Entries == null)
                {
                    return;
                }
                if (Current.Game == null || Find.FactionManager == null)
                {
                    RimLog.Message(Prefix + " settlement sync: faction name list dropped (no faction manager yet)");
                    return;
                }
                int mine = PlayerFactionSync.ClientFactionId;
                int applied = 0;
                for (int i = 0; i < list.Entries.Length; i++)
                {
                    FactionNameEntry e = list.Entries[i];
                    if (e == null || e.FactionId == 0 || string.IsNullOrEmpty(e.Name))
                    {
                        continue;
                    }
                    if (e.FactionId == mine)
                    {
                        // 自己的名字本地就是权威，主机那份只会是回声。
                        continue;
                    }
                    Faction f = FindFaction(e.FactionId);
                    if (f == null)
                    {
                        f = PlayerFactionSync.EnsureOtherPlayerFaction(e.FactionId, e.Name, true);
                    }
                    if (f == null)
                    {
                        RimLog.Warning(Prefix + " settlement sync: name list could not place faction " + e.FactionId);
                        continue;
                    }
                    FactionRename.ApplyName(e.FactionId, e.Name);
                    applied++;
                }
                RimLog.Message(Prefix + " settlement sync: applied " + applied + " faction names from the host");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " settlement sync name list failed: " + e);
            }
        }

        /// <summary>
        /// 兜底：玩家回线时主机发的 PeerBack 里本来就带了 SettlementTileOf(factionId)（见
        /// FactionState.BroadcastPeerBack），但客户端从来没用它建过殖民地。
        /// 这里补上：本地缺这栋房子就建一个。只在缺的时候动，不覆盖已有的；建完顺手把名字也落上。
        /// </summary>
        internal static void EnsureFromPeerBack(int factionId, int tileId, string playerName)
        {
            try
            {
                if (!Session.IsClient || factionId == 0 || tileId <= 0)
                {
                    return;
                }
                if (Current.Game == null || Find.World == null || Find.WorldObjects == null)
                {
                    return;
                }
                if (factionId == PlayerFactionSync.ClientFactionId)
                {
                    // 自己的殖民地在本地本来就存在；这里再建会凭空多一栋。
                    return;
                }
                PlanetTile tile = new PlanetTile(tileId);
                if (Find.WorldObjects.SettlementAt(tile) != null)
                {
                    return;
                }
                Faction faction = FindFaction(factionId);
                if (faction == null)
                {
                    // PeerBack 里的 Name 是主机记录的"派系显示名"，不是玩家名，
                    // 所以用 exact 模式造替身，不要再拼 " colony" 后缀。
                    faction = PlayerFactionSync.EnsureOtherPlayerFaction(factionId, playerName, true);
                }
                if (faction == null)
                {
                    RimLog.Warning(Prefix + " settlement sync: peer back backfill skipped, faction " + factionId + " unknown");
                    return;
                }
                string name = !string.IsNullOrEmpty(faction.Name)
                    ? faction.Name
                    : (string.IsNullOrEmpty(playerName) ? "player colony" : playerName);
                Settlement created = CreateSettlement(faction, tile, name);
                if (created != null)
                {
                    FactionRename.ApplyName(factionId, name);
                    RimLog.Message(Prefix + " settlement sync: peer back backfill name=" + created.Name +
                                   " tile=" + tileId + " faction=" + factionId);
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " settlement sync: peer back backfill failed: " + e.Message);
            }
        }

        private static Faction FindFaction(int loadID)
        {
            // The old guard was `loadID == 0 || Find.FactionManager == null`, which threw its own
            // NullReferenceException while Current.Game was null (client on the main menu, world
            // not downloaded yet): `== null` was never evaluated because the getter itself
            // (Verse/Find.cs:188 => World.factionManager) dereferenced a null World first.
            // Same order as HandleNameList / DumpOnce / TickHostLanded.
            if (loadID == 0 || Current.Game == null || Find.FactionManager == null)
            {
                return null;
            }
            foreach (Faction faction in Find.FactionManager.AllFactionsListForReading)
            {
                if (faction != null && faction.loadID == loadID)
                {
                    return faction;
                }
            }
            return null;
        }

        private static Settlement CreateSettlement(Faction faction, PlanetTile tile, string name)
        {
            WorldObjectDef def = tile.LayerDef != null ? tile.LayerDef.SettlementWorldObjectDef : null;
            if (def == null)
            {
                def = WorldObjectDefOf.Settlement;
            }
            if (def == null)
            {
                RimLog.Warning(Prefix + " settlement create: no settlement world object def");
                return null;
            }
            Settlement settlement = WorldObjectMaker.MakeWorldObject(def) as Settlement;
            if (settlement == null)
            {
                RimLog.Warning(Prefix + " settlement create: def " + def.defName + " is not a Settlement");
                return null;
            }
            settlement.SetFaction(faction);
            settlement.Tile = tile;
            if (!string.IsNullOrEmpty(name))
            {
                settlement.Name = name;
            }
            else if (faction.def != null && faction.def.playerInitialSettlementNameMaker != null)
            {
                settlement.Name = SettlementNameGenerator.GenerateSettlementName(
                    settlement, faction.def.playerInitialSettlementNameMaker);
            }
            Find.WorldObjects.Add(settlement);
            return settlement;
        }

        /// <summary>
        /// Landing letter. The letter is informational only, so the vanilla "automatic pause on
        /// letter" setting is temporarily disabled around it; otherwise the letter itself would be
        /// reported to TimeSync as a system pause and freeze everyone.
        /// </summary>
        private static void NotifyLanding(string player, string settlement, int tileId, bool self)
        {
            string label = self ? "\u4f60\u5df2\u964d\u843d" : "\u65b0\u73a9\u5bb6\u964d\u843d";
            string who = string.IsNullOrEmpty(player) ? "\u4e00\u540d\u73a9\u5bb6" : player;
            string text = self
                ? "\u4f60\u5728\u5730\u5757 " + tileId + " \u4e0a\u5efa\u7acb\u4e86 " + settlement + "\u3002"
                : who + " \u5728\u5730\u5757 " + tileId + " \u5efa\u7acb\u4e86 " + settlement + "\uff0c\u5df2\u52a0\u5165\u4e16\u754c\u3002";
            AutomaticPauseMode old = Prefs.AutomaticPauseMode;
            try
            {
                Prefs.AutomaticPauseMode = AutomaticPauseMode.Never;
                Find.LetterStack.ReceiveLetter(label, text, LetterDefOf.NeutralEvent);
                RimLog.Message(Prefix + " landing letter shown: self=" + self + " tile=" + tileId + " name=" + settlement);
            DumpOnce();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " landing letter failed: " + e.Message);
            }
            finally
            {
                Prefs.AutomaticPauseMode = old;
            }
        }
    }
}
