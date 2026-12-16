using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// M4: two-way caravan movement on one shared tick axis.
    ///
    /// Owner side: whatever caravan of this side's faction exists on the world map is published once
    /// per route (tile list + departure / arrival ticks on the host axis + StepTicks). StepTicks is
    /// computed here, by the owner, from that caravan's own TicksPerMove and sent with the route.
    /// Receivers never look at any vanilla caravan: a mirror is plain data plus a self-drawn icon.
    ///
    /// Receiver side (host included, for caravans it does not own): per frame
    /// pct = clamp((common now - DepartedTick) / (ArriveTick - DepartedTick), 0, 1), and the
    /// authoritative tile is Path[floor(pct * (Path.Length - 1))]. Both ends run the same function on
    /// the same numbers, so the tile at a given tick is the same without waiting for packets. Node
    /// messages are compared, never applied: no teleport, no tile writes, no pather, no StopDead.
    ///
    /// The mirror is not a WorldObject: nothing enters WorldObjectsHolder, nothing is scribed, and
    /// nothing can be selected. Drawing is a separate layer (WorldInterface OnGUI postfix) so the
    /// authoritative tile stays an independent, queryable value — the hook smoke / ambush will need.
    ///
    /// Who publishes (see <see cref="SimulatedHere"/>): exactly the caravans an end has a real object
    /// for. The host publishes its own player faction plus every AI / hostile / offline-player caravan;
    /// a connected client publishes only its own player faction's *plan*. For a caravan a connected
    /// client owns, the two roles are split (see "Shadow authority" below): the owner is the only source
    /// of a plan, the host is the only source of a position. No end ever receives the same table from
    /// two authorities, and no faction is simulated twice (Patch_CaravanMirrorDrivesMove).
    ///
    /// Latency: marching compensates itself and nothing else does. A receiver looks the schedule up at
    /// <c>now + LeadTicks</c> (see LinkDelay), so the host and every client draw the same real moment.
    /// The global 350 ms InterpBufferMs in WorldClockSync is untouched — only its tick equivalent is
    /// read back, because a client's CommonNow is by construction that much behind the host's clock.
    ///
    /// Shadow authority (this round): a caravan that a *connected client* owns is no longer simulated
    /// on that client. The owner sends the plan (path + the per-tile tick table built with
    /// <c>Caravan_PathFollower.CostToMove</c> + departure tick + a pause flag carried by HoldPct); the
    /// host keeps a <see cref="Shadow"/> for it — a pure state machine with no Caravan object and no
    /// pawns — advances it along that table, and publishes the result down the same mirror link
    /// (CaravanRoute on adoption/re-anchor, CaravanNode per tile crossing). The owner freezes its local
    /// Caravan (<see cref="MirrorDrives"/>) and only renders: tile, in-tile fraction and the drawn
    /// position all come from the host's table. Own-faction routes are therefore accepted on a client
    /// when the host sends them back (<see cref="Mirror.HostAuth"/>), which is the one place the old
    /// "an owner never sees its own route" rule had to change.
    ///
    /// Failure paths, in the order they matter:
    ///   no authority yet   → no freeze, the local Caravan keeps running vanilla (a caravan that just
    ///                        set out must not stand still because a packet is late);
    ///   host shadow timeout → the host publishes a snapshot with StepTicks = 0 (a value the owner side
    ///                        can never produce), which parks every other end and hands the local
    ///                        simulation back to the owner;
    ///   stale announcements → even without that packet, the owner releases when the table says it has
    ///                        walked <see cref="ShadowStaleTiles"/> tiles past the last tile the host
    ///                        announced (the host announces every crossing, so that cannot lag);
    ///   big position delta  → the local copy is placed straight at the authoritative tile, never
    ///                        interpolated towards it (reconnect / release / re-plan).
    ///
    /// Client input for these caravans (destination / pause / resume) still comes from vanilla's own
    /// world-map UI. Net\WorldCommandChannel.cs sends it to the host, which has no object to apply it
    /// to (no-authority-object), so the *plan* itself travels as a Route republish from this file —
    /// see <see cref="PushFrozenIntent"/>. The command module keeps owning the messages; this module
    /// owns the state.
    /// </summary>
    public static partial class CaravanSync
    {
        private const string Prefix = "[PeaceOrWar]";

        private const int DefaultStepTicks = 120;
        private const int MinStepTicks = 24;

        /// <summary>
        /// Upper bound for StepTicksOf. It has to match the ceiling Caravan_PathFollower.CostToMove
        /// uses, because the value being clamped is the same quantity: vanilla caps a single move at
        /// 30000 and its DefaultTicksPerMove is 3300. The old 1200 silently crushed every normal
        /// party to 1200 (a real leg measured 3351), which made the ArriveTick fallback run 2.8x too
        /// fast and flattened the T3 "speed changed" check into a constant.
        /// </summary>
        private const int MaxStepTicks = 30000;

        /// <summary>Owner scan cadence in wall-clock ms; the game may be paused while a route is edited.</summary>
        private const int OwnerScanMs = 250;

        /// <summary>
        /// Floor between two publishes (wall clock, works while paused). Re-routing is picked up by the
        /// 250 ms owner scan, so a change lands on the wire within one scan (<= 250 ms) unless a publish
        /// just happened, in which case this 400 ms floor applies first.
        /// </summary>
        private const long RouteMinIntervalMs = 400;

        /// <summary>Floor between two re-anchors caused by a speed change (T3). A rest transition
        /// (T1/T2) is not throttled: that happens twice a day at most.</summary>
        private const long RepublishMinIntervalMs = 2500;

        private const long DrawLogTicks = 60;
        private const int RouteDotLimit = 80;

        // ---- shadow authority constants ---------------------------------------------------
        /// <summary>
        /// Client → host, wall clock: "the table I am walking on is still this one". It is not a
        /// position report (the host computes that itself); it exists because a caravan standing
        /// still publishes nothing, and the host must be able to tell "quiet" from "gone". The echo
        /// of this republish is also what keeps the owner's own authority fresh, so one number
        /// drives both liveness timers.
        /// </summary>
        private const int ShadowHeartbeatMs = 4000;

        /// <summary>
        /// Host: no word from a shadow's owner for this long (and the peer is still connected) → the
        /// shadow is dropped and the caravan is parked for everyone. Long enough to survive a 4 s
        /// heartbeat plus a stall; short enough that a hung client does not keep a stale authority.
        /// </summary>
        private const long ShadowTimeoutMs = 15000;

        /// <summary>Wall-clock cadence of the timeout sweep, so it also runs while the game is paused.</summary>
        private const long ShadowSweepMs = 250;

        /// <summary>
        /// Owner side: how many tile crossings past the host's last announcement the local table may
        /// reach before the authority is considered gone. The host announces every crossing, and
        /// packets on this id are ReliableOrdered, so two missing crossings cannot be jitter.
        /// </summary>
        private const int ShadowStaleTiles = 3;

        /// <summary>Nodes announced in one frame at most. A long stall must not turn into a flood.</summary>
        private const int ShadowAnnounceBudget = 8;

        private static readonly Dictionary<string, Mirror> Mirrors = new Dictionary<string, Mirror>();
        private static readonly Dictionary<string, OwnerTrack> Owned = new Dictionary<string, OwnerTrack>();
        private static readonly HashSet<string> Seen = new HashSet<string>();

        /// <summary>Host only: faction → the peer that plays it, recorded from packet handlers so the
        /// 250 ms scan can poll that peer's RoundTripTime (see SamplePeerRtt).</summary>
        private static readonly Dictionary<int, NetPeer> KnownPeers = new Dictionary<int, NetPeer>();
        private static readonly List<int> ScratchFactions = new List<int>();

        /// <summary>Host only: where a caravan stopped when its owner dropped. Never stored in the mirror.</summary>
        private static readonly Dictionary<string, FreezeNote> Notes = new Dictionary<string, FreezeNote>();
        private static readonly List<string> Scratch = new List<string>();
        private static long _nextScanMs;

        /// <summary>Host only: the authoritative state machines for caravans owned by connected clients.</summary>
        private static readonly Dictionary<string, Shadow> Shadows = new Dictionary<string, Shadow>();
        private static long _nextShadowSweepMs;

        private sealed class Mirror
        {
            public int FactionId;
            public string Label = "";
            public int[] Path = Array.Empty<int>();
            public long DepartedTick;
            public long ArriveTick;
            public int StepTicks = DefaultStepTicks;

            /// <summary>
            /// Marching-only latency compensation in ticks: this mirror's schedule is looked up at
            /// <c>now + LeadTicks</c>, never at <c>now</c>. Filled in by <see cref="LeadFor"/> from the
            /// measured link (half RTT, summed per hop in the star, smoothed over 1.5 s) plus, on a
            /// client, the fixed InterpBufferTicks. No global constant is changed by this.
            /// </summary>
            public long LeadTicks;

            /// <summary>
            /// The owner's schedule: NodeTicks[i] is the owner-side tick at which this caravan enters
            /// Path[i]. When present the receiver only looks times up here — it never derives a speed
            /// or an arrival tick of its own. Empty only for routes reconstructed without a live
            /// Caravan (OnOwnerBack), which then fall back to the old linear interpolation.
            /// </summary>
            public long[] NodeTicks = Array.Empty<long>();

            /// <summary>
            /// &gt;= 0 while this mirror is a frozen snapshot (owner offline / just came back before
            /// sending a live route). Position is then fixed at this fraction of Path and the clock
            /// is ignored, because the real caravan is standing still too.
            /// </summary>
            public float HoldPos = -1f;

            public int LastNodeIndex;
            public long LastNodeTick;
            public int Forward;
            public long LastDrawSlot = long.MinValue;
            public bool VanillaCopyNoted;

            /// <summary>Player faction (see OwnerTrack.OfPlayer): keeps AI mirror log lines on -peaceorwar-diag.</summary>
            public bool OfPlayer;

            // Authoritative position for the current frame (logic layer; never fed back into a tile).
            public int AuthIndex;
            public int AuthTile;
            public float Pct;
            public float SegFrac;
            public Vector3 DrawPos;
            public Color Tint = Color.white;

            // The same position WITHOUT the marching lead, i.e. on the plain shared axis. Used only by
            // CaravanNode's check line, so "we are behind the owner" still means something once the
            // drawing itself has been pushed forward by the compensation.
            public int RawIndex;
            public int RawTile;
            public float RawPct;

            /// <summary>Owner is offline: data stays, but no advance and no draw. Cleared by a new Route.</summary>
            public bool Hidden;

            // ---- shadow authority bookkeeping (see the class doc) ------------------------
            /// <summary>
            /// This mirror is the HOST's table for a caravan of the local faction, i.e. the authority
            /// this end must render and must not simulate. Only a client sets it, and only for a route
            /// the host sent back (HandleRoute → AcceptOwnAuthority). Everything that freezes the local
            /// Caravan hangs off this flag: no flag, no freeze.
            /// </summary>
            public bool HostAuth;

            /// <summary>Highest node index the host announced for this caravan. The stale-authority
            /// check compares the table's own index against it (advance rate vs. announcements).</summary>
            public int AuthAnnounceIndex = -1;

            /// <summary>Common-tick axis value when the last authority packet (route echo or node)
            /// arrived. Bookkeeping for the logs; the stale check uses the announcement index, because
            /// a caravan that is resting legitimately sends nothing for hours.</summary>
            public long LastAuthTick;

            /// <summary>Wall clock of the last push this end made for the caravan (heartbeat floor).</summary>
            public long LastPushMs;

            /// <summary>Hold state last pushed to the host (paused by the player OR resting for the
            /// night), so a toggle is sent once and not per frame.</summary>
            public bool PausedSeen;

            /// <summary>Destination tile of the authoritative path, so a re-plan is detected from the
            /// local pather's destination instead of from a stale local path.</summary>
            public int PlanDestTile = -1;

            /// <summary>
            /// The authority destination the local pather's intent has already been aligned to (see
            /// AcceptOwnAuthority → AlignIntentTo). One attempt per destination: a successful align makes
            /// the two destinations equal by itself, so this only keeps a FAILED align (e.g. a destination
            /// this end cannot reach) from being retried and logged on every heartbeat route the host
            /// sends (~4 s). -1 = never tried.
            /// </summary>
            public int AlignTriedDest = -1;

            /// <summary>
            /// A LOCAL destination this end already knows the authority replaced, i.e. the align to the
            /// authority's destination could not be carried out (see AcceptOwnAuthority). PushFrozenIntent
            /// skips it instead of calling PushFreshPlan, because that would hand the host the very plan
            /// the authority just replaced and undo the player's order. -1 = none.
            /// </summary>
            public int StaleLocalDest = -1;

            // Render-side cache for the local copy: vanilla draws at PatherTweenedPosRoot, which needs
            // the segment's own cost. Recomputed only when the segment is entered (not per frame).
            public int RenderTile = int.MinValue;
            public int RenderNext = int.MinValue;
            public float RenderCost;
        }

        private sealed class FreezeNote
        {
            public int FactionId;
            public string Label = "";
            public int[] Path = Array.Empty<int>();
            public int Index;
            public int StepTicks = DefaultStepTicks;
            public long Tick;

            /// <summary>How many settlements this faction owned when it froze. Recorded for the
            /// snapshot only; the drop decision uses the landing event instead.</summary>
            public int Settlements;

            /// <summary>Progress along the path when it froze. 1.0 means it had already arrived and
            /// only the arrival message never reached us.</summary>
            public float Pct;
        }

        private sealed class OwnerTrack
        {
            public int FactionId;
            public string Label = "";
            public int[] Path = Array.Empty<int>();
            public long DepartedTick;
            public long ArriveTick;
            public int StepTicks = DefaultStepTicks;

            /// <summary>
            /// True for a player faction. Once AI and hostile marches are published too, this is what
            /// keeps the per-caravan log lines at their old volume: a player caravan still logs every
            /// event (that is the line operators compare across ends), an AI one only under -peaceorwar-diag.
            /// </summary>
            public bool OfPlayer;

            /// <summary>The same table that was published, kept so the owner's own draw log is
            /// computed exactly like a receiver's and the two logs can be compared line by line.</summary>
            public long[] NodeTicks = Array.Empty<long>();

            public int LastTileId = int.MinValue;
            public int LastNodeIndex;
            public int Forward;
            public long LastDrawSlot = long.MinValue;
            public long LastRouteMs = long.MinValue;

            /// <summary>Set once the first Route is published. The change detectors below are
            /// meaningless before that, because StepTicks/LastMoving have no previous value.</summary>
            public bool HasState;

            /// <summary>Owner's own MovingNow at the last publish (false while resting or paused).</summary>
            public bool LastMoving;
        }

        /// <summary>
        /// Host-side authority for one caravan of a faction a connected client plays. It is deliberately
        /// NOT a Caravan: no pawns, no inventory, no WorldObject, nothing scribed, nothing selectable.
        /// What it holds is everything needed to answer "where is that caravan right now, and when does
        /// it enter the next tile":
        ///
        ///   Path       tile sequence, current tile first, destination last (the owner's plan);
        ///   NodeTicks  absolute tick on the shared host axis at which Path[i] is entered — the
        ///              output of Caravan_PathFollower.CostToMove per tile, i.e. party TicksPerMove x
        ///              tile difficulty x road multiplier, so no uniform "step" is ever multiplied;
        ///   HoldPos    &gt;= 0 means held (the owner paused / released): position fixed, clock ignored;
        ///   LastContactMs  wall clock of the last packet from the owner; the timeout sweep reads it.
        ///
        /// Advancing is a pure function of the tick axis (a table lookup), never an accumulation, so a
        /// late packet or a frame drop cannot make the shadow walk further than the clock says.
        /// </summary>
        private sealed class Shadow
        {
            public int FactionId;
            public string Label = "";
            public int[] Path = Array.Empty<int>();
            public long[] NodeTicks = Array.Empty<long>();
            public long DepartedTick;
            public long ArriveTick;
            public int StepTicks = DefaultStepTicks;
            public float HoldPos = -1f;

            /// <summary>Wall clock (ms) of the last route/node/heartbeat from the owner.</summary>
            public long LastContactMs;

            // Authoritative position after the last advance.
            public int Index;
            public int Tile;
            public float SegFrac;
            public float Pct;

            /// <summary>Last node index put on the wire (int.MinValue = announce on the next frame).</summary>
            public int AnnouncedIndex = int.MinValue;
            public int AnnouncedTile = int.MinValue;
        }

        public static void Reset()
        {
            Mirrors.Clear();
            Owned.Clear();
            Notes.Clear();
            Seen.Clear();
            Scratch.Clear();
            KnownPeers.Clear();
            ScratchFactions.Clear();
            Shadows.Clear();
            _nextShadowSweepMs = 0;
            _nextScanMs = 0;
            LinkDelay.Reset();
        }

        // ---- shared axis -----------------------------------------------------------------

        /// <summary>
        /// The one tick axis every end uses: the host's TicksAbs. Host reads it directly, client reads
        /// the extrapolation of the same axis. Zero means "no axis yet" and the caller must do nothing.
        /// </summary>
        internal static long CommonNow()
        {
            if (Session.IsServer)
            {
                return WorldClockSync.LocalTicks();
            }
            if (Session.IsClient && WorldClockSync.HasHostBeat)
            {
                return WorldClockSync.HostTicksNow;
            }
            return 0;
        }

        /// <summary>World, grid and object holder all present. Anything short of that is "not ready":
        /// callers skip silently (loading screens, main menu, world being generated).</summary>
        private static bool WorldReady()
        {
            return Current.Game != null && Find.World != null && Find.WorldGrid != null && Find.WorldObjects != null;
        }

        private static int LocalFactionId()
        {
            // Same hole as FactionState.LocalFactionId: Find.FactionManager dereferences Find.World,
            // which is null until a game exists, so check the lower layers first.
            if (Current.Game == null || Find.World == null || Find.FactionManager == null)
            {
                return 0;
            }
            if (Session.IsServer)
            {
                Faction f = Faction.OfPlayerSilentFail;
                return f == null ? 0 : f.loadID;
            }
            return PlayerFactionSync.ClientFactionId;
        }

        // ---- frame driver ----------------------------------------------------------------

        public static void Poll()
        {
            if (!Session.IsActive)
            {
                return;
            }
            if (!WorldReady())
            {
                return;
            }
            long now = CommonNow();
            if (now <= 0)
            {
                return;
            }
            // 行军延迟补偿的换算速率（ms → tick）。每帧叫一次，内部自己按 250ms 采样。
            LinkDelay.Poll(now);
            try
            {
                PollOwned(now);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " caravan owner poll failed: " + e);
            }
            try
            {
                PollOwnDraw(now);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " caravan owner draw log failed: " + e);
            }
            try
            {
                PollMirrors(now);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " caravan mirror poll failed: " + e);
            }
            // Host: advance / announce / expire the authority it holds for client-owned caravans.
            // Every frame, because the position is a pure lookup on the tick axis (nothing accumulates);
            // the timeout sweep inside it is the part that runs on a wall clock.
            try
            {
                AdvanceShadows(now);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " caravan shadow poll failed: " + e);
            }
            // Client: render the local Caravan from the host's table and push intent back up.
            try
            {
                PollOwnPuppet(now);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " caravan own puppet poll failed: " + e);
            }
        }

        // ---- owner side ------------------------------------------------------------------

        private static void PollOwned(long now)
        {
            long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (ms < _nextScanMs)
            {
                return;
            }
            _nextScanMs = ms + OwnerScanMs;

            int fid = LocalFactionId();
            if (Session.IsClient && fid == 0)
            {
                // Proxy identity not resolved yet (handshake still running). A client must not publish
                // anything before it knows which faction is its own. The host is not gated on this: it
                // may publish AI caravans before it has a player faction of its own.
                return;
            }
            if (!CanPublish())
            {
                return;
            }
            List<Caravan> caravans = Find.WorldObjects.Caravans;
            if (caravans == null)
            {
                return;
            }

            // Host only: keep the RTT window to every client warm, not just at route time.
            if (Session.IsServer)
            {
                SamplePeerRtt();
            }

            Seen.Clear();
            for (int i = 0; i < caravans.Count; i++)
            {
                Caravan c = caravans[i];
                if (c == null || c.Destroyed || c.Faction == null)
                {
                    continue;
                }
                int cid = c.Faction.loadID;
                if (!SimulatedHere(cid))
                {
                    // Not ours to publish (see SimulatedHere). This single check replaces the old
                    // "own faction only" filter, which is what kept AI and enemy marches off the wire.
                    continue;
                }
                string label = PublishedLabel(c);
                string key = Key(cid, label);
                Seen.Add(key);
                TrackOwned(c, key, cid, label, now);
            }

            // Arrive is sent only when the vanilla Caravan is gone from WorldObjects (entered a map,
            // merged, disbanded). Stopping at the destination is NOT a removal: such a caravan stays in
            // the list, keeps its track, and stays mirrored on the other ends.
            Scratch.Clear();
            foreach (KeyValuePair<string, OwnerTrack> kv in Owned)
            {
                if (!Seen.Contains(kv.Key))
                {
                    Scratch.Add(kv.Key);
                }
            }
            for (int i = 0; i < Scratch.Count; i++)
            {
                OwnerTrack o = Owned[Scratch[i]];
                Owned.Remove(Scratch[i]);

                // Disappearing has two very different meanings: the caravan was taken INTO a map
                // (CaravanEnterMapUtility: enter a settlement, defend a colony, land a raid) or it
                // really ceased to exist (merged, disbanded, destroyed on the world map). Vanilla
                // destroys the WorldObject in both cases, so the only handle left is the tile it was
                // last seen on: if a map exists there now, something entered it.
                bool intoMap = MapExistsAt(o.LastTileId);
                if (intoMap)
                {
                    // TODO(战斗): 由 BattleSession 提供消息 — a caravan that entered a map is a battle
                    // / settlement party from here on, not an arrival. BattleSession owns that message;
                    // this module deliberately adds no id for it (79–89 are reserved there, see
                    // WorldCommandChannel). Until it lands, the mirror is dropped by the same Arrive
                    // below, which is what makes the icon disappear on the other screens.
                    RimLog.Message(Prefix + " caravan into map owner=" + o.FactionId + " label=" + o.Label +
                                   " tile=" + o.LastTileId + " (battle hand-off point)");
                }
                Publish(NetCodec.IdCaravanArrive, new CaravanArrive
                {
                    FactionId = o.FactionId,
                    Label = o.Label,
                });
                // Owner side never receives its own Arrive (HandleArrive filters LocalFactionId),
                // so clear the send-side roster state here too. Otherwise a same-named caravan
                // with an identical roster formed later would never be published again.
                CaravanManifestSync.NotifyCaravanGone(o.FactionId, o.Label, "owner-arrive");
                RimLog.Message(Prefix + " caravan arrive sent owner=" + o.FactionId + " label=" + o.Label +
                               " reason=" + (intoMap ? "enter-map" : "vanish"));
            }
        }

        /// <summary>
        /// The one rule that decides which end walks a caravan on its own world map — i.e. which end may
        /// publish a *plan* for it. Both ends run this same function over the same facts, so a caravan
        /// can never be advanced by two places:
        ///
        ///   host:     everything EXCEPT a faction that a connected client plays. That covers the
        ///             host's own player faction, every AI faction, hostiles, and offline players'
        ///             factions (no live peer → the host takes over).
        ///   client:   only its own player faction. Anything else is the host's business; the client
        ///             just receives positions (Patch_CaravanMirrorDrivesMove freezes its local copy).
        ///
        /// For a caravan a CONNECTED client owns, this function keeps its meaning on the host side
        /// (false: the host has no object and drives no real simulation) while the client's own answer is
        /// still true — it is the only end that can produce a plan. The position those plans describe is
        /// then advanced by the host's <see cref="Shadow"/>, and the client renders it instead of ticking
        /// it. So: one owner per plan, one authority per position, and never two of either.
        ///
        /// Overlap is impossible by construction: for a faction played by an online client, the host
        /// answers false and every other client answers false too (they only ever answer true for their
        /// own faction) — exactly one sender. For any other faction the host answers true and no client
        /// answers true.
        /// </summary>
        private static bool SimulatedHere(int factionId)
        {
            if (factionId == 0)
            {
                return false;
            }
            if (Session.IsServer)
            {
                return !PlayerFactionSync.TryGetPeerForFaction(factionId, out _);
            }
            return factionId == LocalFactionId();
        }

        /// <summary>
        /// Host: sample the RTT to every client we have seen on the wire, every owner scan (250 ms).
        /// Sampling only at route time is not enough — routes are event driven and two of them can be
        /// seconds apart, which would empty the 1.5 s window and make the lead jump between 0 and its
        /// real value. A jumping lead is a jumping caravan, i.e. exactly the "correct it when it lags"
        /// behaviour the user vetoed.
        ///
        /// Peers are recorded from the packet handlers rather than asked from the transport:
        /// PeaceOrWar.Net.NetManager (the wrapper) only exposes PeerCount, and that file is not ours to
        /// touch. PlayerFactionSync.FactionOfPeer gives the faction that peer was assigned at handshake.
        /// </summary>
        private static void SamplePeerRtt()
        {
            if (KnownPeers.Count == 0)
            {
                return;
            }
            ScratchFactions.Clear();
            foreach (KeyValuePair<int, NetPeer> kv in KnownPeers)
            {
                NetPeer peer = kv.Value;
                if (peer == null || peer.ConnectionState != ConnectionState.Connected)
                {
                    ScratchFactions.Add(kv.Key);
                    continue;
                }
                LinkDelay.SampleHostRtt(kv.Key, peer.RoundTripTime);
            }
            for (int i = 0; i < ScratchFactions.Count; i++)
            {
                KnownPeers.Remove(ScratchFactions[i]);
            }
        }

        /// <summary>Remember which peer plays which faction, so the host can poll its RTT later.</summary>
        private static void NotePeer(NetPeer peer)
        {
            if (peer == null)
            {
                return;
            }
            try
            {
                int fid = PlayerFactionSync.FactionOfPeer(peer);
                if (fid > 0)
                {
                    KnownPeers[fid] = peer;
                }
            }
            catch (Exception)
            {
                // Identity not resolved yet; the next packet tries again.
            }
        }

        /// <summary>
        /// The name that goes on the wire. (faction, label) is the key of the whole chain, so it has to
        /// be unique per caravan. Player factions keep their plain label — CaravanManifestSync pairs its
        /// rosters by it and must not change. Non-player factions get the caravan ID appended:
        /// Caravan.Label falls back to WorldObject.Label when nameInt is empty (Caravan.get_Label IL:
        /// `nameInt ?? base.Label`), so every unnamed AI caravan of one faction carries the SAME word,
        /// and without the suffix two of them would share one mirror key and the dot would flip between
        /// their positions.
        /// </summary>
        internal static string PublishedLabel(Caravan c)
        {
            int cid = c.Faction == null ? 0 : c.Faction.loadID;
            string label = TrimLabel(c.Label);
            if (label.Length == 0)
            {
                label = "f" + cid + "-" + c.ID;
            }
            if (FactionState.IsPlayerFaction(c.Faction))
            {
                return label;
            }
            return label + "@" + c.ID;
        }

        /// <summary>Is there a map on this tile right now (settlement, colony, site, battle map)?</summary>
        private static bool MapExistsAt(int tileId)
        {
            if (tileId < 0)
            {
                return false;
            }
            try
            {
                return Find.WorldObjects != null && Find.WorldObjects.AnyMapParentAt(new PlanetTile(tileId));
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// True when this caravan is one the local faction owns but the HOST is authoritative for. The
        /// owner-side publisher (<see cref="TrackOwned"/>) then stops treating the local pather as the
        /// source of the plan: while frozen, its curPath and its in-tile progress describe where the
        /// caravan would have been, not where it is. Intent still goes up — from <see cref="PollOwnPuppet"/>.
        /// </summary>
        private static bool IsFrozenHere(Caravan c, int fid)
        {
            if (!Session.IsClient || !Session.HandshakeOk || fid != LocalFactionId())
            {
                return false;
            }
            Mirror m;
            return Mirrors.TryGetValue(Key(fid, PublishedLabel(c)), out m) && m.HostAuth;
        }

        private static void TrackOwned(Caravan c, string key, int fid, string label, long now)
        {
            // One line, one direction: the manifest only ships when the roster changed. Skipped for
            // non-player factions: their label carries the caravan id (PublishedLabel), so no roster
            // entry can ever pair with it, and shipping whole AI rosters to every peer would be new
            // traffic for nothing.
            if (FactionState.IsPlayerFaction(c.Faction))
            {
                CaravanManifestSync.PublishFrom(c, fid, label);
            }

            OwnerTrack o;
            if (!Owned.TryGetValue(key, out o))
            {
                o = new OwnerTrack { FactionId = fid, Label = label };
                Owned[key] = o;
            }
            o.OfPlayer = FactionState.IsPlayerFaction(c.Faction);

            if (IsFrozenHere(c, fid))
            {
                // Position and plan belong to the host now (PollOwnPuppet renders it and pushes intent).
                // Publishing from the local pather here would send a path built from a frozen curPath —
                // a second opinion, which is the one thing this design removes. The track stays alive so
                // that PollOwned still notices when the caravan really goes away (Arrive), and its mirror
                // numbers are copied in so the periodic draw log keeps printing the same values the
                // host's shadow prints (that is what makes the two logs comparable across ends).
                Mirror auth;
                if (Mirrors.TryGetValue(key, out auth))
                {
                    o.Path = auth.Path;
                    o.NodeTicks = auth.NodeTicks;
                    o.DepartedTick = auth.DepartedTick;
                    o.ArriveTick = auth.ArriveTick;
                    o.StepTicks = auth.StepTicks;
                }
                o.LastTileId = c.Tile.tileId;
                return;
            }

            int tile = c.Tile.tileId;
            int[] live = BuildPath(c);

            // Normal movement must NOT count as a route change: compare the published route from the
            // tile this caravan is on now with the live remaining path. Only a real re-path republishes.
            int onPath = IndexOf(o.Path, tile);
            bool routeStillValid = onPath >= 0 && o.Path.Length > 0 && TailEquals(o.Path, onPath, live);
            if (!routeStillValid)
            {
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (o.LastRouteMs != long.MinValue && nowMs - o.LastRouteMs < RouteMinIntervalMs)
                {
                    return;
                }
                // DepartedTick / ArriveTick / walked all come from Anchor(), the same function the
                // re-anchor path uses, so a freshly published route and a re-anchored one put the same
                // caravan at the same place at the same tick.
                long departed;
                long arrive;
                long total;
                long walked;
                long rest;
                int step;
                bool exactCost;
                Anchor(c, live, now, out departed, out arrive, out total, out walked, out rest, out step, out exactCost);
                o.Path = live;
                o.StepTicks = step;
                o.DepartedTick = departed;
                o.ArriveTick = arrive;
                o.LastRouteMs = nowMs;
                o.LastTileId = tile;
                o.LastNodeIndex = 0;
                o.HasState = true;
                o.LastMoving = MovingNowSafe(c);

                long[] schedule = BuildNodeTicks(c, live, o.DepartedTick);
                o.NodeTicks = schedule;
                PublishRoute(new CaravanRoute
                {
                    FactionId = fid,
                    Label = label,
                    Path = live,
                    NodeTicks = schedule,
                    DepartedTick = o.DepartedTick,
                    ArriveTick = o.ArriveTick,
                    StepTicks = step,
                });
                if (o.OfPlayer || RimLog.DiagOn)
                {
                    RimLog.Message(Prefix + " caravan route sent owner=" + fid + " label=" + label +
                                   " departedTick=" + o.DepartedTick + " arriveTick=" + o.ArriveTick +
                                   " stepTicks=" + step + " pathLen=" + live.Length +
                                   " walked=" + walked + " total=" + total + " rest=" + rest +
                                   " exact=" + exactCost +
                                   " tableEnd=" + (schedule.Length > 0 ? schedule[schedule.Length - 1].ToString() : "none"));
                }
                return;
            }

            // ---- re-anchor on a movement-state change -----------------------------------
            // A receiver holds two numbers (departed, arrive) and draws one straight line through
            // them. That line knows nothing about a rest or a speed change, so the moment the owner
            // stops the mirror keeps advancing and walks ahead of the caravan. The remedy is not a
            // smarter line on the receiver: the owner re-anchors the same line at the moment the
            // change happens, so p(now) stays exactly on the caravan's current position.
            bool moving = MovingNowSafe(c);
            int stepNow = StepTicksOf(c);
            string reanchorReason = null;
            if (o.HasState)
            {
                if (moving != o.LastMoving)
                {
                    reanchorReason = moving ? "T2" : "T1";
                }
                else if (stepNow != o.StepTicks)
                {
                    reanchorReason = "T3";
                }
            }
            if (reanchorReason != null)
            {
                Reanchor(c, o, fid, label, onPath, moving, stepNow, reanchorReason, now);
                return;
            }

            if (tile == o.LastTileId)
            {
                return;
            }
            o.LastTileId = tile;
            if (onPath <= o.LastNodeIndex)
            {
                return;
            }
            o.Forward = 1;
            o.LastNodeIndex = onPath;
            Publish(NetCodec.IdCaravanNode, new CaravanNode
            {
                FactionId = fid,
                Label = label,
                NodeIndex = onPath,
                TileId = tile,
                Tick = now,
            });
            if (o.OfPlayer || RimLog.DiagOn)
            {
                RimLog.Message(Prefix + " caravan node sent owner=" + fid + " label=" + label +
                               " nodeIndex=" + onPath + " tick=" + now + " tile=" + tile);
            }
        }

        /// <summary>True when path[from..] is the same tile sequence as live[0..].</summary>
        private static bool TailEquals(int[] path, int from, int[] live)
        {
            if (path == null || live == null)
            {
                return false;
            }
            if (path.Length - from != live.Length)
            {
                return false;
            }
            for (int i = 0; i < live.Length; i++)
            {
                if (path[from + i] != live[i])
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>path[from..] -- the part the caravan has not walked yet, its current tile included.</summary>
        private static int[] SubPath(int[] path, int from)
        {
            int len = path.Length - from;
            int[] tail = new int[len];
            Array.Copy(path, from, tail, 0, len);
            return tail;
        }

        /// <summary>Owner-only: per-node tick cost of this very caravan, clamped. Receivers never call this.</summary>
        private static int StepTicksOf(Caravan c)
        {
            int step = DefaultStepTicks;
            try
            {
                int t = c.TicksPerMove;
                if (t > 0)
                {
                    step = t;
                }
            }
            catch (Exception)
            {
                step = DefaultStepTicks;
            }
            if (step < MinStepTicks)
            {
                step = MinStepTicks;
            }
            else if (step > MaxStepTicks)
            {
                step = MaxStepTicks;
            }
            return step;
        }

        /// <summary>
        /// Owner-only. Re-anchor the published line without touching the path: the receiver keeps the
        /// same tile sequence, only the two time anchors change. Choosing those anchors is the whole
        /// trick -- writing departed = now would reset pct to 0 and the mirror would jump back to the
        /// start of the remaining path. They are derived from where the caravan actually is right now
        /// (ownPct), so p(now) is unchanged and only the slope is replaced.
        /// </summary>
        private static void Reanchor(Caravan c, OwnerTrack o, int fid, string label, int onPath,
                                     bool moving, int step, string reason, long now)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (reason == "T3" && o.LastRouteMs != long.MinValue &&
                nowMs - o.LastRouteMs < RepublishMinIntervalMs)
            {
                // Throttled before anything is written: LastRouteMs has to stay where it is, or this
                // check would compare against itself and never let T3 through again.
                return;
            }

            // ---- every branch below MUST leave the state it was called to record ----------
            // The detectors upstream are "moving != o.LastMoving" and "stepNow != o.StepTicks". If a
            // skip path returned without writing them, the same detector fired again on the next
            // 250 ms scan, forever: 373 lines in 93 s of `republic reason=skip:T3 ... ownPct=1.000
            // len=1`. So the two watched fields land here, above every return.
            o.HasState = true;
            o.LastMoving = moving;
            o.StepTicks = step;
            o.LastRouteMs = nowMs;

            int n = o.Path.Length;
            int here = onPath < 0 ? 0 : onPath;
            if (here > n - 1)
            {
                here = n - 1;
            }
            float sub = SegmentProgress(c);
            // Publish the path from where the caravan actually is, not from where it set out. With
            // the whole path on the wire, pct = 0 -- which is exactly what the clamped night value
            // becomes -- draws at the ORIGIN, so a caravan that starts resting half way through a
            // route would jump back to its starting tile, then jump forward again at dawn.
            int[] tail = here > 0 ? SubPath(o.Path, here) : o.Path;
            int m = tail.Length;
            float ownPct = m < 2 ? 1f : sub / (float)(m - 1);
            if (ownPct < 0f)
            {
                ownPct = 0f;
            }
            else if (ownPct > 1f)
            {
                ownPct = 1f;
            }

            if (m < 2)
            {
                // Nothing to draw: a single-node tail. The state above is already written, so this is
                // logged once per real transition instead of once per scan.
                RimLog.Message(Prefix + " caravan republic reason=skip:" + reason + " owner=" + fid +
                               " label=" + label + " ownPct=" + F(ownPct) + " len=" + m +
                               " (state landed: stepTicks=" + step + " moving=" + moving + ")");
                return;
            }

            // Same anchors as a fresh publish, from the tile the caravan is standing on now:
            //   walked   = how far into the current tile x that tile's own CostToMove
            //   departed = now + rest - walked
            //   arrive   = departed + total
            // p(now) is therefore unchanged by the re-anchor: only the slope is replaced. The old code
            // derived the arrival from `left / (1 - ownPct)`, i.e. it scaled an already full-tail cost
            // up again, which made the tail run slower than the terrain says.
            long departed;
            long arrive;
            long total;
            long walked;
            long rest;
            int stepNow;
            bool exactCost;
            Anchor(c, tail, now, out departed, out arrive, out total, out walked, out rest, out stepNow, out exactCost);

            o.DepartedTick = departed;
            o.ArriveTick = arrive;

            long[] republicSchedule = BuildNodeTicks(c, tail, departed);
            o.NodeTicks = republicSchedule;
            PublishRoute(new CaravanRoute
            {
                FactionId = fid,
                Label = label,
                Path = tail,
                NodeTicks = republicSchedule,
                DepartedTick = departed,
                ArriveTick = arrive,
                StepTicks = stepNow,
            });
            RimLog.Message(Prefix + " caravan republic reason=" + reason + " owner=" + fid +
                           " label=" + label + " ownPct=" + F(ownPct) + " moving=" + moving +
                           " tpm=" + stepNow + " rest=" + rest + " walked=" + walked +
                           " total=" + total +
                           " departed=" + departed + " arrive=" + arrive + " len=" + m +
                           " from=" + here + " exact=" + exactCost);
        }

        /// <summary>Owner-only: is the caravan actually advancing right now (false while resting or paused).</summary>
        private static bool MovingNowSafe(Caravan c)
        {
            try
            {
                return c.pather != null && c.pather.MovingNow;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Owner-only: how far into the tile being walked, 0..1. Vanilla keeps both numbers, no guess.</summary>
        private static float SegmentProgress(Caravan c)
        {
            try
            {
                Caravan_PathFollower p = c.pather;
                if (p == null || p.nextTileCostTotal <= 0f)
                {
                    return 0f;
                }
                float f = 1f - p.nextTileCostLeft / p.nextTileCostTotal;
                if (f < 0f)
                {
                    return 0f;
                }
                return f > 1f ? 1f : f;
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        /// <summary>Owner-only: ticks left in the current rest, 0 when not resting.</summary>
        private static int RestLeftSafe(Caravan c)
        {
            try
            {
                return c.NightResting ? c.LeftRestTicks : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        /// <summary>
        /// Owner-only: what the remaining path actually costs, terrain and roads included. Vanilla
        /// already owns that arithmetic (<c>Caravan_PathFollower.CostToMove</c> = TicksPerMove x tile
        /// difficulty x road multiplier), so ask it per tile instead of multiplying one uniform step.
        /// A uniform step is exactly what made the mirror walk ahead of the caravan on anything but
        /// flat ground. <paramref name="exact"/> stays false if the game call throws; the caller then
        /// falls back to the old uniform estimate.
        /// </summary>
        /// <summary>
        /// The whole trip as a table: ticks[i] is the absolute tick at which the caravan enters
        /// path[i], computed once here with Caravan_PathFollower.CostToMove — party TicksPerMove
        /// times the target tile's movement difficulty times the road multiplier, clamped the way
        /// vanilla clamps it. This replaces every "remaining segments x average step" estimate:
        /// the schedule is fixed at departure and nobody recomputes it afterwards.
        /// </summary>
        private static long[] BuildNodeTicks(Caravan c, int[] path, long startTick)
        {
            if (path == null || path.Length == 0)
            {
                return Array.Empty<long>();
            }
            long[] ticks = new long[path.Length];
            ticks[0] = startTick;
            long at = startTick;
            try
            {
                for (int i = 0; i + 1 < path.Length; i++)
                {
                    int cost = Caravan_PathFollower.CostToMove(c, new PlanetTile(path[i]),
                                                              new PlanetTile(path[i + 1]),
                                                              (int?)Math.Min(at, int.MaxValue));
                    if (cost <= 0)
                    {
                        cost = 1;
                    }
                    at += cost;
                    ticks[i + 1] = at;
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " caravan node table failed: " + e.Message);
                return Array.Empty<long>();
            }
            return ticks;
        }

        /// <summary>
        /// Owner-only: one place that turns "where the caravan is right now" into the two anchors that
        /// go on the wire. Both the fresh-route path and the re-anchor path call this, which is why a
        /// re-anchored route and a newly published one agree with each other.
        ///
        ///   walked   = SegmentProgress x CostToMove(current tile -> next tile)
        ///              Both numbers come from the very same vanilla state and the very same terrain
        ///              function that built the rest of the table, so this is a measurement, not an
        ///              estimate: it is "how many ticks of this tile are already behind us".
        ///   departed = now + rest - walked
        ///              Without a rest that is "the tick at which this caravan entered path[0]". With a
        ///              rest, departure is pushed to the END of the night (a rest is not travel time)
        ///              and then pulled back by the part already walked, so pct is still <= 0 for the
        ///              whole night (both readers clamp) and the tail resumes from the right fraction at
        ///              dawn instead of from the tile line it started on.
        ///   arrive   = departed + total
        ///              total is the whole remaining cost counted from path[0] (the tile it stands on),
        ///              so arrive - departed is exactly the trip this table describes.
        ///
        /// Consequence, and the reason both ends agree: pct(now) = walked / total. The receiver gets it
        /// from (now - departed) / (arrive - departed) using the numbers in the packet, and the owner
        /// gets it from the same numbers via NodeTicks[0] = departed, NodeTicks[1] = departed + cost of
        /// segment 0, ... Nothing is derived twice, and the clock is the shared host axis on both ends
        /// (plus the marching lead, which each end computes for itself, see LeadFor).
        /// </summary>
        private static void Anchor(Caravan c, int[] path, long now, out long departed, out long arrive,
                                   out long total, out long walked, out long rest, out int step,
                                   out bool exact)
        {
            step = StepTicksOf(c);
            rest = RestLeftSafe(c);
            int firstCost;
            total = RemainingCostTicks(c, path, 0, now + rest, out exact, out firstCost);
            if (!exact)
            {
                total = (long)Math.Max(0, path == null ? 0 : path.Length - 1) * step;
                firstCost = step;
            }
            walked = WalkedTicks(SegmentProgress(c), firstCost, total);
            departed = now + rest - walked;
            arrive = departed + total;
        }

        /// <summary>How many ticks of the current tile are already walked. Clamped to the whole trip.</summary>
        private static long WalkedTicks(float sub, int firstCost, long total)
        {
            if (sub <= 0f || firstCost <= 0)
            {
                return 0L;
            }
            long walked = (long)(sub * firstCost);
            if (walked <= 0L)
            {
                return 0L;
            }
            return walked > total ? total : walked;
        }

        /// <summary>
        /// Sum of <c>Caravan_PathFollower.CostToMove</c> over path[from..]. <paramref name="firstCost"/>
        /// is the cost of the first segment alone (the tile the caravan is standing on), which is the
        /// denominator <see cref="WalkedTicks"/> must use; it comes out of this same loop so both
        /// numbers are produced by identical calls.
        /// </summary>
        private static long RemainingCostTicks(Caravan c, int[] path, int from, long startTick,
                                               out bool exact, out int firstCost)
        {
            exact = false;
            firstCost = 0;
            if (path == null || path.Length < 2)
            {
                return 0L;
            }
            if (from < 0)
            {
                from = 0;
            }
            if (from > path.Length - 2)
            {
                return 0L;
            }
            long sum = 0L;
            long at = startTick > int.MaxValue ? int.MaxValue : startTick;
            try
            {
                for (int i = from; i < path.Length - 1; i++)
                {
                    int cost = Caravan_PathFollower.CostToMove(c, new PlanetTile(path[i]),
                                                              new PlanetTile(path[i + 1]), (int?)at);
                    if (cost <= 0)
                    {
                        cost = 1;
                    }
                    if (i == from)
                    {
                        firstCost = cost;
                    }
                    sum += cost;
                    at += cost;
                    if (at > int.MaxValue)
                    {
                        at = int.MaxValue;
                    }
                }
                exact = true;
                return sum;
            }
            catch (Exception)
            {
                exact = false;
                firstCost = 0;
                return 0L;
            }
        }

        /// <summary>Current tile first, destination last. Reads the vanilla path the owner already has.</summary>
        private static int[] BuildPath(Caravan c)
        {
            int dest = c.pather != null && c.pather.Moving ? c.pather.Destination.tileId : c.Tile.tileId;
            List<int> ahead = new List<int>();
            WorldPath p = c.pather == null ? null : c.pather.curPath;
            if (p != null && p.Found)
            {
                int left = p.NodesLeftCount;
                for (int i = 0; i < left; i++)
                {
                    try
                    {
                        ahead.Add(p.Peek(i).tileId);
                    }
                    catch (Exception)
                    {
                        break;
                    }
                }
            }
            // Peek is supposed to run in walking order; if it comes back destination-first, flip it.
            if (ahead.Count > 1 && ahead[0] == dest && ahead[ahead.Count - 1] != dest)
            {
                ahead.Reverse();
            }

            List<int> tiles = new List<int>(ahead.Count + 2);
            AddTile(tiles, c.Tile.tileId);
            for (int i = 0; i < ahead.Count; i++)
            {
                AddTile(tiles, ahead[i]);
            }
            if (c.pather != null && c.pather.Moving)
            {
                AddTile(tiles, dest);
            }
            return tiles.ToArray();
        }

        private static void AddTile(List<int> tiles, int tileId)
        {
            if (tiles.Count > 0 && tiles[tiles.Count - 1] == tileId)
            {
                return;
            }
            tiles.Add(tileId);
        }

        private static int IndexOf(int[] path, int tileId)
        {
            if (path == null)
            {
                return -1;
            }
            for (int i = 0; i < path.Length; i++)
            {
                if (path[i] == tileId)
                {
                    return i;
                }
            }
            return -1;
        }

    }
}
