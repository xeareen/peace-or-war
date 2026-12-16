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
    public static partial class CaravanSync
    {
        // ---- protocol handoff ------------------------------------------------------------

        internal static void HandleRoute(NetPeer peer, CaravanRoute route, byte[] payload)
        {
            if (WorldCommandChannel.TryHandle(NetCodec.IdCaravanRoute, payload, peer))
            {
                // Command frame carried on this id (see WorldCmdIds): consumed here so it can never be
                // mistaken for a route and never relayed as one. WorldCommandChannel only applies it to a
                // real Caravan; for a client-owned caravan this end holds a shadow instead, and that is
                // where the command lands (see ApplyShadowCommand).
                try
                {
                    ApplyShadowCommand(payload, peer);
                }
                catch (Exception e)
                {
                    RimLog.Error(Prefix + " caravan shadow command failed: " + e.Message);
                }
                return;
            }
            if (route == null || string.IsNullOrEmpty(route.Label))
            {
                return;
            }
            if (route.Path == null || route.Path.Length == 0)
            {
                return;
            }
            if (LocalFactionId() == 0)
            {
                // Proxy identity not resolved yet (handshake still running). We cannot tell our own
                // echo from a peer's caravan, so we build nothing out of it.
                return;
            }
            if (route.FactionId == LocalFactionId())
            {
                // Our own faction. On the host this is this end's own broadcast coming back — an owner
                // never "repeats" its own caravan, so it is dropped exactly as before. On a client the
                // only packet that can carry this id for this faction is the host handing down the
                // authoritative table for the caravan this end owns, which is now the whole point.
                if (Session.IsServer)
                {
                    return;
                }
                if (Session.IsClient)
                {
                    // sentTick = 0 on purpose: this packet's stamp is OUR OWN CommonNow (the host only
                    // relayed it back), so "receipt − stamp" would measure a full round trip and double
                    // count it into the lead. The axis term of ClientLeadTicks is the right target for
                    // the owner's own caravan: "where the host is now" (its clock runs
                    // InterpBufferTicks ahead of ours). Node messages from the host do carry a host
                    // stamp and keep feeding the one-way sample for everything else.
                    AcceptOwnAuthority(route, LeadFor(route.FactionId, peer, 0L));
                }
                return;
            }
            if (Session.IsServer && !SimulatedHere(route.FactionId))
            {
                // A caravan the host does not simulate because a connected client plays that faction:
                // take the plan as the authority, but only from that client's own connection.
                if (!PeerOwns(peer, route.FactionId))
                {
                    RimLog.Error(Prefix + " caravan route rejected owner=" + route.FactionId +
                                 " label=" + route.Label + " (peer does not play that faction)");
                    return;
                }
                AdoptShadow(route);
            }
            long lead = LeadFor(route.FactionId, peer, WorldCommandChannel.SentTickOf(payload));
            Relay(payload);
            ApplyRoute(route, lead);
        }

        /// <summary>
        /// Client: the host sent a table for a caravan of the LOCAL faction. Two shapes arrive here.
        ///
        /// A live table (StepTicks &gt; 0, whole NodeTicks array): adopt it as the authority this end
        /// renders from. From this moment the local Caravan stops self-ticking (<see cref="MirrorDrives"/>)
        /// and is placed by <see cref="PlaceLocalCaravan"/>; the local pather keeps only the intent.
        ///
        /// A released snapshot (StepTicks == 0 with HoldPct &gt;= 0): the host is no longer the authority
        /// (its shadow expired, or this player just came back from offline). Other ends park the icon on
        /// that tile; this end hands the caravan back to its local simulation.
        ///
        /// A table that does not cover the path is refused: rendering from a half table would put the
        /// caravan in the wrong place, and freezing on it would be worse than not freezing at all.
        /// </summary>
        private static void AcceptOwnAuthority(CaravanRoute route, long lead)
        {
            if (route == null || route.Path == null || route.Path.Length == 0)
            {
                return;
            }
            long now = CommonNow();
            if (now <= 0)
            {
                return;
            }
            if (route.StepTicks == 0 && route.HoldPct >= 0f)
            {
                ReleaseOwnAuthority("host-released", now);
                return;
            }
            if (route.StepTicks <= 0 || route.NodeTicks == null || route.NodeTicks.Length != route.Path.Length)
            {
                RimLog.Warning(Prefix + " caravan authority refused label=" + route.Label +
                               " pathLen=" + route.Path.Length +
                               " table=" + (route.NodeTicks == null ? "null" : route.NodeTicks.Length.ToString()) +
                               " stepTicks=" + route.StepTicks +
                               " (local simulation keeps running)");
                return;
            }
            Mirror m = ApplyRoute(route, lead);
            if (m == null)
            {
                return;
            }
            long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            m.HostAuth = true;
            m.LastAuthTick = now;
            m.LastPushMs = ms;
            // Held on the wire, or held locally because the caravan is resting right now (a live table
            // carries that rest in its DepartedTick). Either way there is nothing to push until the
            // state actually changes, so this starts synchronised instead of firing on the next frame.
            Caravan local = OwnCaravan(route.FactionId, route.Label);
            m.PausedSeen = route.HoldPct >= 0f || SafeHold(local);
            m.PlanDestTile = route.Path[route.Path.Length - 1];
            m.RenderTile = int.MinValue;
            m.RenderNext = int.MinValue;
            int authDest = route.Path[route.Path.Length - 1];
            // The authority may have re-targeted this caravan itself (a command the host applied to the
            // shadow, see ApplyShadowCommand). If the local pather still says something else, the local
            // copy has to say the same thing as the authority — otherwise the caravan panel shows the old
            // destination and PushFrozenIntent would immediately push that old plan back up, undoing the
            // order the player just gave.
            //
            // The comparison must read the INTENT the pather carries (IntentDestinationOf: the destTile
            // behind Caravan_PathFollower.Destination, valid with or without Moving), not SafeDestination:
            // SafeDestination answers "is it walking somewhere right now" and returns -1 after StopDead
            // (FinishArrival) and after a StartPath that WorldInputRouter suppressed (nothing walks, so
            // moving never turns true). With that gate this branch was dead code — the log line
            // "caravan intent aligned" never appeared once in the field, and the client kept showing the
            // old destination for a caravan the host had already re-routed.
            //
            // Two guards, both about not re-deriving an intent the authority did not ask for:
            //   · m.AlignTriedDest: one attempt per authority destination. A successful align leaves
            //     localDest == authDest anyway, so this only stops a FAILED align (unreachable etc.) from
            //     being retried on every heartbeat and from spamming the log every 4 s.
            //   · local.Tile.tileId == authDest: the authority has this caravan standing on its own
            //     destination (the arrival heartbeats that keep arriving after FinishArrival ran
            //     StopDead). StartPath there would run AtDestinationPosition → PatherArrived → StopDead
            //     plus a "caravan arrived" toast, i.e. it would undo the arrival edge. Leave it alone.
            if (local != null && authDest > 0 && m.AlignTriedDest != authDest)
            {
                int localDest = IntentDestinationOf(local);
                if (localDest != authDest && local.Tile.tileId != authDest)
                {
                    m.AlignTriedDest = authDest;
                    // resetPauseStatus follows the authority's own hold state: HoldPct < 0 means the
                    // table is live, i.e. the player's order won and vanilla would have cleared a pause;
                    // a held table means the pause is still in force.
                    bool resetPause = route.HoldPct < 0f;
                    if (AlignIntentTo(local, authDest, resetPause))
                    {
                        m.StaleLocalDest = -1;
                    }
                    else
                    {
                        // The local pather still names localDest. PushFrozenIntent would read that as a
                        // new order and call PushFreshPlan, handing the host the plan the authority just
                        // replaced — the exact hole the comment above is about. Record the value so the
                        // push comparison skips it until the local intent really changes.
                        m.StaleLocalDest = localDest;
                    }
                }
            }
            // Baseline for the stale check: the host announces this index as soon as it adopts, so
            // anything ShadowStaleTiles past it means announcements stopped.
            try
            {
                Compute(m, now);
                m.AuthAnnounceIndex = m.RawIndex;
            }
            catch (Exception)
            {
                m.AuthAnnounceIndex = 0;
            }
            RimLog.Message(Prefix + " caravan authority recv owner=" + route.FactionId +
                           " label=" + route.Label + " pathLen=" + route.Path.Length +
                           " departedTick=" + route.DepartedTick + " arriveTick=" + route.ArriveTick +
                           " stepTicks=" + route.StepTicks + " held=" + (route.HoldPct >= 0f ? 1 : 0) +
                           " index=" + m.AuthAnnounceIndex + " lead=" + lead +
                           " (local caravan frozen, position from host)");
        }

        internal static void HandleNode(NetPeer peer, CaravanNode node, byte[] payload)
        {
            if (WorldCommandChannel.TryHandle(NetCodec.IdCaravanNode, payload, peer))
            {
                // A client's input frame, riding on this id (see WorldCmdIds). It has been applied or
                // refused by the host; it must not fall through into the node bookkeeping and must not
                // be relayed as if it were a position report. The refusal case (a caravan the host only
                // has a shadow for) is handled here.
                try
                {
                    ApplyShadowCommand(payload, peer);
                }
                catch (Exception e)
                {
                    RimLog.Error(Prefix + " caravan shadow command failed: " + e.Message);
                }
                return;
            }
            if (node == null || string.IsNullOrEmpty(node.Label))
            {
                return;
            }
            if (LocalFactionId() == 0)
            {
                return;
            }
            if (node.FactionId == LocalFactionId())
            {
                // Own faction: normally this is this end's own report relayed back by the host, which
                // the owner must never apply. But once the host is the authority for this caravan, its
                // node messages are the position downlink — they refresh the authority's liveness and
                // record which crossing the host really reached. Anything else is still dropped.
                Mirror own;
                if (!Mirrors.TryGetValue(Key(node.FactionId, node.Label), out own) || !own.HostAuth)
                {
                    return;
                }
                own.LastAuthTick = CommonNow();
                if (node.NodeIndex > own.AuthAnnounceIndex)
                {
                    own.AuthAnnounceIndex = node.NodeIndex;
                }
                ApplyNode(node, LeadFor(node.FactionId, peer, node.Tick));
                return;
            }
            // node.Tick is the owner's own CommonNow when it entered that node, so it is another
            // one-way sample on the shared axis (nodes land far more often than routes do).
            long lead = LeadFor(node.FactionId, peer, node.Tick);
            Relay(payload);
            ApplyNode(node, lead);
        }

        internal static void HandleArrive(NetPeer peer, CaravanArrive arrive, byte[] payload)
        {
            NotePeer(peer);
            if (arrive == null || string.IsNullOrEmpty(arrive.Label))
            {
                return;
            }
            if (LocalFactionId() == 0)
            {
                return;
            }
            if (arrive.FactionId == LocalFactionId())
            {
                return;
            }
            Relay(payload);
            string key = Key(arrive.FactionId, arrive.Label);
            // The owner is the only end that can know a caravan ceased to exist, so this packet also
            // retires the host's shadow authority for it: nothing else would ever stop advancing it.
            if (Shadows.Remove(key))
            {
                RimLog.Message(Prefix + " caravan shadow gone owner=" + arrive.FactionId +
                               " label=" + arrive.Label + " reason=arrive");
            }
            if (Mirrors.Remove(key))
            {
                RimLog.Message(Prefix + " caravan arrive owner=" + arrive.FactionId + " label=" + arrive.Label);
            }
            CaravanManifestSync.NotifyCaravanGone(arrive.FactionId, arrive.Label, "arrive");
        }

        /// <summary>Host only: forward the byte-for-byte packet; not a single field is rewritten.</summary>
        private static void Relay(byte[] payload)
        {
            if (!Session.IsServer || payload == null)
            {
                return;
            }
            NetManager net = Session.Net;
            if (net != null)
            {
                net.Broadcast(payload);
            }
        }

        /// <summary>
        /// How far forward this end has to look the schedule up for a caravan owned by
        /// <paramref name="ownerFactionId"/> — marching only, nothing global.
        ///
        ///   host:     half of a↔owner, from the 1.5 s moving average of NetPeer.RoundTripTime.
        ///             The host is the far end for every owner, so this is the one hop it needs.
        ///   client:   InterpBufferTicks (the fixed amount by which a client's CommonNow sits behind the
        ///             host's clock — otherwise the host's caravan runs 350 ms early on every client)
        ///             PLUS the measured one-way of the path owner→host→me, which is what the packet
        ///             stamp gives: "receipt now − send tick". Both ends read the same host axis, so that
        ///             difference contains no clock skew, and the relay hop is included because the
        ///             packet came all the way through the host.
        ///
        /// No correction is ever applied for "being behind": the lead is a query-time offset, so a late
        /// packet still cannot move anything. That is what keeps this from degenerating into the
        /// "correct it when it lags" behaviour that was vetoed.
        /// </summary>
        private static long LeadFor(int ownerFactionId, NetPeer peer, long sentTick)
        {
            if (Session.IsServer)
            {
                NotePeer(peer);
                if (peer != null)
                {
                    LinkDelay.SampleHostRtt(ownerFactionId, peer.RoundTripTime);
                }
                return LinkDelay.HostLeadTicks(ownerFactionId);
            }
            if (sentTick > 0)
            {
                long nowTick = CommonNow();
                long oneWay = nowTick - sentTick;
                if (oneWay >= 0)
                {
                    LinkDelay.SampleClientOneWay(ownerFactionId, oneWay);
                }
                else if (RimLog.DiagOn)
                {
                    // Owner is the host itself: its stamp is on the host's clock while ours is 350 ms
                    // behind, so a short path measures negative. That is expected — the axis term
                    // alone is the right compensation for a host-owned caravan.
                    RimLog.Message(Prefix + " caravan lead owner=" + ownerFactionId +
                                   " stampBehindAxis=" + oneWay + " (host-owned caravan, axis only)");
                }
            }
            bool measured;
            long lead = LinkDelay.ClientLeadTicks(ownerFactionId, out measured);
            if (RimLog.DiagOn)
            {
                RimLog.Message(Prefix + " caravan lead owner=" + ownerFactionId + " lead=" + lead +
                               " measured=" + measured + " " + LinkDelay.Describe());
            }
            return lead;
        }

        /// <summary>
        /// Install (or refresh) a mirror from a route. Returns the mirror so the caller can hang extra
        /// per-end state on it — <see cref="AcceptOwnAuthority"/> sets HostAuth there, and nothing in this
        /// function assumes which end is calling it.
        /// </summary>
        private static Mirror ApplyRoute(CaravanRoute route, long leadTicks)
        {
            if (route == null || route.Path == null || route.Path.Length == 0)
            {
                return null;
            }
            string key = Key(route.FactionId, route.Label);
            Mirror m;
            bool created = !Mirrors.TryGetValue(key, out m);
            if (created)
            {
                m = new Mirror { FactionId = route.FactionId, Label = route.Label };
                Mirrors[key] = m;
            }
            m.Path = route.Path;
            m.LeadTicks = leadTicks;
            m.DepartedTick = route.DepartedTick;
            m.ArriveTick = route.ArriveTick;
            // The owner's schedule, taken verbatim. A receiver has no pawns and must not derive its
            // own timings; an empty table means "rebuilt without a live caravan, use the old line".
            m.NodeTicks = route.NodeTicks ?? Array.Empty<long>();
            // A live route carries HoldPct = -1 and motion resumes; a frozen one pins the mirror.
            m.HoldPos = route.HoldPct;
            // Use the owner's value verbatim: a receiver has no pawns and must not derive its own.
            m.StepTicks = route.StepTicks;
            // A re-route (or a stop, which is published as a one-tile route) restarts the owner's node
            // numbering at 0, so this side must restart with it. Otherwise the first node after the
            // re-route compares against the old route's index and reports forward=-1 / a bogus diff.
            m.Hidden = false;
            m.LastNodeIndex = 0;
            m.Forward = 0;
            m.LastDrawSlot = long.MinValue;
            m.AuthIndex = 0;
            m.AuthTile = route.Path[0];
            m.Pct = 0f;
            m.SegFrac = 0f;
            m.RawIndex = 0;
            m.RawTile = route.Path[0];
            m.RawPct = 0f;
            m.Tint = TintOf(route.FactionId);
            m.OfPlayer = IsPlayerFactionId(route.FactionId);
            if (created)
            {
                NoteVanillaCopy(m, route);
            }
            if (m.OfPlayer || RimLog.DiagOn)
            {
                RimLog.Message(Prefix + " caravan route recv owner=" + route.FactionId + " label=" + route.Label +
                               " departedTick=" + route.DepartedTick + " arriveTick=" + route.ArriveTick +
                               " stepTicks=" + route.StepTicks + " pathLen=" + route.Path.Length +
                               " lead=" + leadTicks + " first=" + created);
            }
            return m;
        }

        /// <summary>Is this faction id a player colony (own or another player's)? Used only for log volume.</summary>
        private static bool IsPlayerFactionId(int factionId)
        {
            try
            {
                return FactionState.IsPlayerFaction(FactionState.FindFaction(factionId));
            }
            catch (Exception)
            {
                return true;
            }
        }

        /// <summary>
        /// A world snapshot can already contain the owner's vanilla caravan (it existed when this side
        /// joined). We do not touch it — it is not ours to move or delete — and the mirror is drawn on
        /// top of the pct position anyway. Record the fact once so the duplicate is not mistaken for a
        /// sync fault; the authoritative position stays the mirror's computed tile.
        /// </summary>
        private static void NoteVanillaCopy(Mirror m, CaravanRoute route)
        {
            if (m.VanillaCopyNoted || !WorldReady())
            {
                return;
            }
            m.VanillaCopyNoted = true;
            if (Session.IsClient && route.FactionId == LocalFactionId())
            {
                // Own faction: the local Caravan is not a second copy to report — it is the puppet this
                // very table drives (see AcceptOwnAuthority / PlaceLocalCaravan), and the "authority recv"
                // line says exactly that. Reporting "mirror drawn alongside" here would be a lie.
                return;
            }
            List<Caravan> caravans = Find.WorldObjects.Caravans;
            if (caravans == null)
            {
                return;
            }
            for (int i = 0; i < caravans.Count; i++)
            {
                Caravan c = caravans[i];
                if (c == null || c.Destroyed || c.Faction == null)
                {
                    continue;
                }
                if (c.Faction.loadID != route.FactionId)
                {
                    continue;
                }
                if (TrimLabel(c.Label) != route.Label && PublishedLabel(c) != route.Label)
                {
                    continue;
                }
                RimLog.Message(Prefix + " caravan mirror note owner=" + route.FactionId + " label=" + route.Label +
                               " vanillaCopy=1 localTile=" + c.Tile.tileId +
                               " (local vanilla copy left untouched; mirror drawn alongside)");
                return;
            }
        }

        private static void ApplyNode(CaravanNode node, long leadTicks)
        {
            Mirror m;
            if (!Mirrors.TryGetValue(Key(node.FactionId, node.Label), out m))
            {
                RimLog.Message(Prefix + " caravan node owner=" + node.FactionId + " label=" + node.Label +
                               " nodeIndex=" + node.NodeIndex + " (no route; ignored)");
                return;
            }
            long now = CommonNow();
            if (now <= 0 || !WorldReady())
            {
                // World not ready (loading / no game): skip silently, the next poll compares again.
                return;
            }
            // Keep the lead current: the one-way measurement behind it is a 1.5 s moving average, and
            // node reports arrive far more often than routes, so they keep that window full.
            m.LeadTicks = leadTicks;
            try
            {
                Compute(m, now);
            }
            catch (Exception)
            {
                // Same: nothing to compare against yet, and no log spam from a per-packet path.
                return;
            }
            // diff = how many route nodes this side is ahead (+) or behind (-) the owner's report.
            // Compared against the UNCOMPENSATED position (RawIndex): the drawing is deliberately
            // pushed forward by the lead, so using AuthIndex here would fake an "everyone is ahead".
            int diff = m.RawIndex - node.NodeIndex;
            m.Forward = node.NodeIndex > m.LastNodeIndex ? 1 : -1;
            m.LastNodeIndex = node.NodeIndex;

            // No speed correction here any more, by design. The owner publishes the entire schedule
            // at departure (NodeTicks, built with Caravan_PathFollower.CostToMove over the real
            // terrain), so a late or jittery node report must never move the mirror. Deriving a step
            // from observed node gaps is what made the dot rush ahead and snap back: those gaps carry
            // network delay and terrain changes, i.e. they are not reproducible. This message is now
            // check-only — it records what the owner really reached so both logs can be compared.
            m.LastNodeTick = node.Tick;
            m.LastNodeIndex = node.NodeIndex;

            // Check-only for the position itself as well: no tile write, no teleport, no tick shift.
            if (m.OfPlayer || RimLog.DiagOn)
            {
                RimLog.Message(Prefix + " caravan node owner=" + node.FactionId + " label=" + node.Label +
                               " nodeIndex=" + node.NodeIndex + " nodeTick=" + node.Tick +
                               " nodeTile=" + node.TileId + " rawTile=" + m.RawTile + " diff=" + diff +
                               " lead=" + m.LeadTicks + " drawTile=" + m.AuthTile);
            }
        }

        /// <summary>True while a mirror for this caravan is still on file (used by the manifest table).</summary>
        internal static bool IsMirrored(int factionId, string label)
        {
            return Mirrors.ContainsKey(Key(factionId, label));
        }

    }
}
