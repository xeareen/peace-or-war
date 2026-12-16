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
        private static bool CanPublish()
        {
            return Session.IsServer || (Session.IsClient && Session.HandshakeOk);
        }

        private static void Publish(byte id, object message)
        {
            if (!CanPublish())
            {
                return;
            }
            if (Session.IsServer)
            {
                NetManager net = Session.Net;
                if (net != null)
                {
                    net.Broadcast(NetCodec.Pack(id, message));
                }
                return;
            }
            if (Session.IsClient && Session.HandshakeOk)
            {
                Session.SendToHost(id, message);
            }
        }

        /// <summary>
        /// Send a route with the send tick stamped into the packet (see
        /// <see cref="WorldCommandChannel.PackRoute"/>). The receiver needs that tick to measure the
        /// one-way delay when it has no RTT to the owner — a client only ever has an RTT to the host,
        /// so a.b's half RTT is unknowable there and the packet's own timestamp is the only source.
        /// </summary>
        private static void PublishRoute(CaravanRoute route)
        {
            if (route == null || !CanPublish())
            {
                return;
            }
            PublishPacket(WorldCommandChannel.PackRoute(route, CommonNow()));
        }

        /// <summary>Already-packeted bytes, straight out. Same fan-out as <see cref="Publish"/>.</summary>
        private static void PublishPacket(byte[] packet)
        {
            if (packet == null || !CanPublish())
            {
                return;
            }
            if (Session.IsServer)
            {
                NetManager net = Session.Net;
                if (net != null)
                {
                    net.Broadcast(packet);
                }
                return;
            }
            if (Session.IsClient && Session.HandshakeOk)
            {
                Session.SendToHostRaw(packet, DeliveryMethod.ReliableOrdered);
            }
        }

        // ---- host shadow authority (caravans a connected client owns) --------------------
        //
        // The host has no Caravan object for these and never will in this design: no pawns are moved,
        // no inventory is copied, nothing is created in WorldObjects. What it does have is the plan the
        // owner sent, and that is enough to be the authority — the position of a caravan is a pure
        // function of (path, per-tile cost table, departure tick, pause flag) and the shared tick axis.
        //
        // Cadence, in one place so it cannot be guessed wrong:
        //   position      every frame (Poll → AdvanceShadows): a table lookup, nothing accumulates;
        //   announcements on a tile-index change only (one CaravanNode per crossing per caravan);
        //   timeout sweep every 250 ms of wall clock, so a paused game still expires a dead owner;
        //   adoption / re-anchor / release: event driven, when a Route arrives.

        private static void AdvanceShadows(long now)
        {
            if (!Session.IsServer || Shadows.Count == 0)
            {
                return;
            }
            long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (ms >= _nextShadowSweepMs)
            {
                _nextShadowSweepMs = ms + ShadowSweepMs;
                SweepShadows(ms, now);
            }
            if (Shadows.Count == 0)
            {
                return;
            }
            int announced = 0;
            foreach (KeyValuePair<string, Shadow> kv in Shadows)
            {
                Shadow s = kv.Value;
                ShadowCompute(s, now);
                if (s.Index == s.AnnouncedIndex && s.Tile == s.AnnouncedTile)
                {
                    continue;
                }
                if (announced >= ShadowAnnounceBudget)
                {
                    // The rest go out on the next frame. The table itself is unaffected: nothing about
                    // the schedule depends on the announcements having been sent.
                    continue;
                }
                announced++;
                s.AnnouncedIndex = s.Index;
                s.AnnouncedTile = s.Tile;
                Publish(NetCodec.IdCaravanNode, new CaravanNode
                {
                    FactionId = s.FactionId,
                    Label = s.Label,
                    NodeIndex = s.Index,
                    TileId = s.Tile,
                    Tick = now,
                });
                RimLog.Message(Prefix + " caravan shadow node owner=" + s.FactionId + " label=" + s.Label +
                               " nodeIndex=" + s.Index + " tile=" + s.Tile + " tick=" + now +
                               " pct=" + F(s.Pct) + " held=" + (s.HoldPos >= 0f ? 1 : 0));
            }
        }

        /// <summary>
        /// Advance one shadow: authoritative tile, in-tile fraction, overall pct. Same three cases as
        /// <see cref="PosAt"/> (held / owner-supplied table / linear fallback), so host and receivers
        /// cannot drift apart by using different arithmetic.
        /// </summary>
        private static void ShadowCompute(Shadow s, long now)
        {
            int n = s.Path.Length;
            if (n == 0)
            {
                s.Index = 0;
                s.Tile = 0;
                s.SegFrac = 0f;
                s.Pct = 0f;
                return;
            }
            float pct;
            float pos;
            if (s.HoldPos >= 0f)
            {
                // Held: the owner paused it, or the authority was released. The clock plays no part.
                pos = s.HoldPos * (n - 1);
                pct = s.HoldPos;
            }
            else if (!TrySchedulePos(s.NodeTicks, now, n, out pos))
            {
                long span = s.ArriveTick - s.DepartedTick;
                pct = span <= 0 ? 1f : (float)((double)(now - s.DepartedTick) / span);
                if (pct < 0f)
                {
                    pct = 0f;
                }
                else if (pct > 1f)
                {
                    pct = 1f;
                }
                pos = pct * (n - 1);
            }
            else
            {
                pct = n > 1 ? pos / (n - 1) : 0f;
            }
            int idx = ClampIndex(pos, n);
            s.Index = idx;
            s.Tile = s.Path[idx];
            s.SegFrac = pos - idx;
            if (s.SegFrac < 0f)
            {
                s.SegFrac = 0f;
            }
            else if (s.SegFrac > 1f)
            {
                s.SegFrac = 1f;
            }
            s.Pct = pct;
        }

        private static void SweepShadows(long ms, long now)
        {
            Scratch.Clear();
            foreach (KeyValuePair<string, Shadow> kv in Shadows)
            {
                if (ms - kv.Value.LastContactMs > ShadowTimeoutMs)
                {
                    Scratch.Add(kv.Key);
                }
            }
            for (int i = 0; i < Scratch.Count; i++)
            {
                ReleaseShadow(Scratch[i], "timeout", now);
            }
        }

        /// <summary>
        /// Host: stop being the authority for one caravan. Everyone (owner included) is told to park it
        /// where the last advance left it — a HoldPct snapshot with <c>StepTicks = 0</c>, a value the
        /// owner side never produces (Anchor clamps to at least MinStepTicks), so "released" can be told
        /// apart from "paused" on the wire without adding a message id or a field.
        ///
        /// The owner reads that packet as "you are on your own again" and hands the caravan back to its
        /// local simulation (<see cref="ReleaseOwnAuthority"/>). Everybody else just parks the icon. That
        /// is the required degradation: a caravan must not stand still forever because the host lost
        /// track of it.
        /// </summary>
        private static void ReleaseShadow(string key, string reason, long now)
        {
            Shadow s;
            if (!Shadows.TryGetValue(key, out s))
            {
                return;
            }
            Shadows.Remove(key);
            ShadowCompute(s, now);
            if (s.Path.Length > 0)
            {
                CaravanRoute snap = new CaravanRoute
                {
                    FactionId = s.FactionId,
                    Label = s.Label,
                    Path = s.Path,
                    NodeTicks = Array.Empty<long>(),
                    HoldPct = s.Pct,
                    DepartedTick = now,
                    ArriveTick = now,
                    StepTicks = 0,
                };
                // Host does not receive its own broadcast: apply it here too, so this end's own view of
                // the caravan parks at the same tile as everybody else's.
                PublishRoute(snap);
                ApplyRoute(snap, LinkDelay.HostLeadTicks(s.FactionId));
            }
            RimLog.Warning(Prefix + " caravan shadow released owner=" + s.FactionId + " label=" + s.Label +
                           " reason=" + reason + " tile=" + s.Tile + " pct=" + F(s.Pct) +
                           " (owner resumes local simulation)");
        }

        /// <summary>
        /// Host: take (or refresh) authority for a caravan a connected client owns.
        ///
        /// The tick table is the owner's: it was produced by <c>Caravan_PathFollower.CostToMove</c> on
        /// the machine that actually has the pawns, which is the only place TicksPerMove exists. The host
        /// advances along those per-tile costs — it does not multiply an average step, and it does not
        /// invent a second table that could drift from the one on the wire. If the table is missing
        /// (older peer), it is rebuilt here with the same vanilla function from StepTicks and published,
        /// so that every end ends up on identical numbers.
        /// </summary>
        private static void AdoptShadow(CaravanRoute route)
        {
            if (!Session.IsServer || route == null || route.Path == null || route.Path.Length == 0)
            {
                return;
            }
            long now = CommonNow();
            if (now <= 0)
            {
                return;
            }
            long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string key = Key(route.FactionId, route.Label);
            bool exact = route.NodeTicks != null && route.NodeTicks.Length == route.Path.Length;
            long[] table = exact ? route.NodeTicks : BuildShadowTable(route);
            if (table.Length != route.Path.Length)
            {
                RimLog.Warning(Prefix + " caravan shadow rejected owner=" + route.FactionId +
                               " label=" + route.Label + " (no usable tick table, pathLen=" +
                               route.Path.Length + ")");
                return;
            }
            Shadow s;
            bool created = !Shadows.TryGetValue(key, out s);
            if (!created && SameShadowPlan(s, route, table))
            {
                // Heartbeat: same plan, only the proof of life is new.
                s.LastContactMs = ms;
                return;
            }
            if (created)
            {
                s = new Shadow { FactionId = route.FactionId, Label = route.Label };
                Shadows[key] = s;
            }
            s.Path = route.Path;
            s.NodeTicks = table;
            s.DepartedTick = route.DepartedTick;
            s.ArriveTick = route.ArriveTick;
            s.StepTicks = route.StepTicks <= 0 ? DefaultStepTicks : route.StepTicks;
            s.HoldPos = route.HoldPct;
            s.LastContactMs = ms;
            s.AnnouncedIndex = int.MinValue;    // announce the adopted plan once, immediately
            s.AnnouncedTile = int.MinValue;
            ShadowCompute(s, now);
            RimLog.Message(Prefix + " caravan shadow adopt owner=" + route.FactionId + " label=" + route.Label +
                           " pathLen=" + route.Path.Length + " departed=" + route.DepartedTick +
                           " arrive=" + route.ArriveTick + " stepTicks=" + s.StepTicks +
                           " held=" + (s.HoldPos >= 0f ? 1 : 0) + " tile=" + s.Tile +
                           " index=" + s.Index + " first=" + created + " rebuilt=" + (!exact));
            if (!exact)
            {
                PublishRoute(new CaravanRoute
                {
                    FactionId = s.FactionId,
                    Label = s.Label,
                    Path = s.Path,
                    NodeTicks = s.NodeTicks,
                    HoldPct = s.HoldPos,
                    DepartedTick = s.DepartedTick,
                    ArriveTick = s.ArriveTick,
                    StepTicks = s.StepTicks,
                });
            }
        }

        /// <summary>
        /// Same plan as the one already adopted: same tiles, same per-tile ticks, same pause flag.
        /// Compared field by field because a heartbeat is a fresh JSON round-trip, not the same arrays.
        /// </summary>
        private static bool SameShadowPlan(Shadow s, CaravanRoute route, long[] table)
        {
            if (s.Path.Length != route.Path.Length || s.NodeTicks.Length != table.Length)
            {
                return false;
            }
            if (s.HoldPos != route.HoldPct || s.StepTicks != route.StepTicks)
            {
                return false;
            }
            for (int i = 0; i < s.Path.Length; i++)
            {
                if (s.Path[i] != route.Path[i] || s.NodeTicks[i] != table[i])
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// The per-tile tick table for a route that did not carry one, built with the same vanilla entry
        /// point the owner uses (<c>CostToMove(int caravanTicksPerMove, ...)</c> — the overload that takes
        /// the party's TicksPerMove instead of a Caravan, which is exactly what a shadow has).
        /// </summary>
        private static long[] BuildShadowTable(CaravanRoute route)
        {
            int[] path = route.Path;
            if (path == null || path.Length == 0)
            {
                return Array.Empty<long>();
            }
            int step = route.StepTicks;
            if (step < MinStepTicks)
            {
                step = MinStepTicks;
            }
            else if (step > MaxStepTicks)
            {
                step = MaxStepTicks;
            }
            long[] ticks = new long[path.Length];
            long at = route.DepartedTick;
            ticks[0] = at;
            try
            {
                for (int i = 0; i + 1 < path.Length; i++)
                {
                    int cost = Caravan_PathFollower.CostToMove(step, new PlanetTile(path[i]),
                                                              new PlanetTile(path[i + 1]),
                                                              (int?)Math.Min(at, (long)int.MaxValue));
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
                RimLog.Warning(Prefix + " caravan shadow table failed: " + e.Message);
                return Array.Empty<long>();
            }
            return ticks;
        }

        /// <summary>
        /// Host: is this peer the owner of that faction? A route for a client-played caravan is accepted
        /// only from the connection that registered that faction at handshake, so one client cannot
        /// steer another client's caravan. An unresolved identity (handshake still running) is let
        /// through: no caravan exists that early, and the identity is fixed before the first route.
        /// </summary>
        private static bool PeerOwns(NetPeer peer, int factionId)
        {
            if (peer == null)
            {
                return false;
            }
            try
            {
                int claimed = PlayerFactionSync.FactionOfPeer(peer);
                return claimed <= 0 || claimed == factionId;
            }
            catch (Exception)
            {
                return true;
            }
        }

        // ---- command intake: the shadow is the only thing the host can apply a command to ----

        /// <summary>
        /// Wire shape of a world-layer command, read by property name. Deliberately a private copy of the
        /// four fields this file needs instead of the WorldCommand type: that type lives in
        /// WorldCommandChannel.cs (another module, still moving), and this end only needs to read a JSON
        /// body that is already on the wire.
        /// </summary>
        private sealed class ShadowCmd
        {
            public int FactionId { get; set; }
            public string Label { get; set; } = "";
            public int Kind { get; set; }
            public int TileId { get; set; } = -1;
            public bool ResetPause { get; set; }
        }

        /// <summary>The command envelope's byte marker — <c>"mpCmd":"</c>, same as WorldCommand.Marker.</summary>
        private static readonly byte[] CmdMarkerBytes = BuildCmdMarker();

        private static byte[] BuildCmdMarker()
        {
            return Encoding.UTF8.GetBytes("\"" + WorldCommand.Marker + "\":\"");
        }

        private static ShadowCmd ReadShadowCmd(byte[] payload)
        {
            try
            {
                byte id;
                byte[] body;
                if (payload == null || !NetCodec.TryUnpack(payload, out id, out body) || body == null)
                {
                    return null;
                }
                if (id != NetCodec.IdCaravanNode && id != NetCodec.IdCaravanRoute)
                {
                    return null;
                }
                if (!HasCmdMarker(body))
                {
                    return null;
                }
                return NetCodec.Read<ShadowCmd>(body);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool HasCmdMarker(byte[] body)
        {
            int limit = body.Length - CmdMarkerBytes.Length;
            for (int i = 0; i <= limit; i++)
            {
                if (body[i] != CmdMarkerBytes[0])
                {
                    continue;
                }
                int j = 1;
                while (j < CmdMarkerBytes.Length && body[i + j] == CmdMarkerBytes[j])
                {
                    j++;
                }
                if (j == CmdMarkerBytes.Length)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Host: a world-layer command whose target is a caravan this end only holds a SHADOW for.
        ///
        /// WorldCommandChannel.Handle runs first and can only apply a command to a real Caravan; a
        /// client-owned caravan has none here, so it refuses with "no-authority-object". At the same
        /// moment the owner's own execution of that gesture is suppressed (WorldInputPatches gates on
        /// CaravanSync.IsMirrored), so without this function the player's click would land nowhere at all
        /// on either end.
        ///
        /// So the command updates the AUTHORITY instead: a destination is planned from the shadow's
        /// current tile with the vanilla pathfinder (the overload that takes no Caravan — the shadow has
        /// none), pause pins it where it stands, resume re-anchors it from that same point. The resulting
        /// table is published exactly like any other authority output, so the owner renders it and every
        /// observer parks/re-routes with it.
        ///
        /// Commands that are not a position/pause state change (discard, enter, attack, split, merge) are
        /// logged and left alone: entering a map and starting a battle belong to the battle module, and
        /// this function must not decide them.
        /// </summary>
        internal static void ApplyShadowCommand(byte[] payload, NetPeer peer)
        {
            if (!Session.IsServer || Shadows.Count == 0)
            {
                return;
            }
            ShadowCmd cmd = ReadShadowCmd(payload);
            if (cmd == null || cmd.FactionId <= 0 || string.IsNullOrEmpty(cmd.Label))
            {
                return;
            }
            Shadow s;
            if (!Shadows.TryGetValue(Key(cmd.FactionId, cmd.Label), out s))
            {
                // Not a shadow: either it is a real caravan on this end (WorldCommandChannel applied the
                // command there) or nothing of ours is involved. Nothing to do either way.
                return;
            }
            if (!PeerOwns(peer, cmd.FactionId))
            {
                RimLog.Error(Prefix + " caravan shadow command rejected owner=" + cmd.FactionId +
                             " label=" + cmd.Label + " (peer does not play that faction)");
                return;
            }
            long now = CommonNow();
            if (now <= 0)
            {
                return;
            }
            switch (cmd.Kind)
            {
                case WorldCmdKind.Destination:
                    ShadowGoTo(s, cmd.TileId, now, cmd.ResetPause);
                    return;
                case WorldCmdKind.EnterSettlement:
                case WorldCmdKind.AttackSettlement:
                    // The movement half of these orders is a position change and belongs here, otherwise
                    // the click would do nothing at all (the owner's local execution is suppressed too).
                    // The arrival ACTION is deliberately not armed: entering a map or starting a battle is
                    // decided by the battle module (BattleSession 100–119), and arming it from this file would
                    // be a second decision about the same event.
                    ShadowGoTo(s, cmd.TileId, now, cmd.ResetPause);
                    RimLog.Message(Prefix + " caravan shadow command move-only kind=" +
                                   WorldCmdKind.Name(cmd.Kind) + " owner=" + cmd.FactionId +
                                   " label=" + cmd.Label + " tile=" + cmd.TileId +
                                   " (arrival action left to the battle module)");
                    return;
                case WorldCmdKind.Pause:
                    ShadowHold(s, now);
                    return;
                case WorldCmdKind.Resume:
                    ShadowResume(s, now);
                    return;
                default:
                    RimLog.Message(Prefix + " caravan shadow command ignored kind=" +
                                   WorldCmdKind.Name(cmd.Kind) + " owner=" + cmd.FactionId +
                                   " label=" + cmd.Label + " (not an authority state change)");
                    return;
            }
        }

        /// <summary>Re-target a shadow: plan from the tile it stands on now, then publish that plan.</summary>
        private static void ShadowGoTo(Shadow s, int dest, long now, bool resetPause)
        {
            if (dest < 0)
            {
                return;
            }
            ShadowCompute(s, now);
            int start = s.Tile;
            if (start == dest)
            {
                RimLog.Message(Prefix + " caravan shadow already at owner=" + s.FactionId +
                               " label=" + s.Label + " tile=" + start);
                return;
            }
            int[] tiles;
            WorldPath path = null;
            try
            {
                path = new PlanetTile(start).Layer.Pather.FindPath(new PlanetTile(start),
                                                                  new PlanetTile(dest), null);
                if (path == null || !path.Found)
                {
                    RimLog.Warning(Prefix + " caravan shadow path failed owner=" + s.FactionId +
                                   " label=" + s.Label + " from=" + start + " to=" + dest +
                                   " (holder keeps the current plan)");
                    return;
                }
                List<int> list = new List<int>(path.NodesLeftCount + 2);
                AddTile(list, start);
                for (int i = 0; i < path.NodesLeftCount; i++)
                {
                    AddTile(list, path.Peek(i).tileId);
                }
                AddTile(list, dest);
                tiles = list.ToArray();
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " caravan shadow path failed owner=" + s.FactionId +
                               " label=" + s.Label + ": " + e.Message);
                return;
            }
            finally
            {
                if (path != null)
                {
                    path.ReleaseToPool();
                }
            }
            CaravanRoute route = new CaravanRoute
            {
                FactionId = s.FactionId,
                Label = s.Label,
                Path = tiles,
                DepartedTick = now,
                StepTicks = s.StepTicks <= 0 ? DefaultStepTicks : s.StepTicks,
                // Vanilla's "travel here" clears the pause unless the caller asked not to.
                HoldPct = resetPause ? -1f : s.HoldPos,
            };
            long[] table = BuildShadowTable(route);
            if (table.Length != tiles.Length)
            {
                RimLog.Warning(Prefix + " caravan shadow retarget failed owner=" + s.FactionId +
                               " label=" + s.Label + " (no tick table)");
                return;
            }
            route.NodeTicks = table;
            route.ArriveTick = table[table.Length - 1];
            AdoptShadow(route);
            PublishShadowRoute(route);
            RimLog.Message(Prefix + " caravan shadow retarget owner=" + s.FactionId + " label=" + s.Label +
                           " from=" + start + " dest=" + dest + " nodes=" + tiles.Length +
                           " departed=" + route.DepartedTick + " arrive=" + route.ArriveTick +
                           " held=" + (route.HoldPct >= 0f ? 1 : 0) + " resetPause=" + resetPause);
        }

        /// <summary>Pin a shadow where it stands (pause). HoldPct is the existing frozen-snapshot field.</summary>
        private static void ShadowHold(Shadow s, long now)
        {
            ShadowCompute(s, now);
            if (s.HoldPos >= 0f)
            {
                return;
            }
            int step = s.StepTicks <= 0 ? DefaultStepTicks : s.StepTicks;
            CaravanRoute route = new CaravanRoute
            {
                FactionId = s.FactionId,
                Label = s.Label,
                Path = s.Path,
                NodeTicks = Array.Empty<long>(),
                HoldPct = s.Pct,
                DepartedTick = now,
                // Real span on purpose: it is the fallback line for a peer that dropped HoldPct, and it
                // must degrade to "carry on from here", not to "jump to the destination".
                ArriveTick = now + (long)Math.Max(0, s.Path.Length - 1) * step,
                // Non-zero on purpose: StepTicks == 0 is the "authority released" marker.
                StepTicks = step,
            };
            AdoptShadow(route);
            PublishShadowRoute(route);
            RimLog.Message(Prefix + " caravan shadow hold owner=" + s.FactionId + " label=" + s.Label +
                           " tile=" + s.Tile + " pct=" + F(s.Pct) + " tick=" + now);
        }

        /// <summary>Let a held shadow carry on from where it stands (resume).</summary>
        private static void ShadowResume(Shadow s, long now)
        {
            ShadowCompute(s, now);
            int n = s.Path.Length;
            if (n == 0)
            {
                return;
            }
            int here = ClampIndex(s.Index, n);
            int[] tail = here > 0 ? SubPath(s.Path, here) : s.Path;
            int step = s.StepTicks <= 0 ? DefaultStepTicks : s.StepTicks;
            long walked = 0L;
            if (tail.Length > 1)
            {
                int firstCost = ShadowSegmentCost(step, tail[0], tail[1], now);
                walked = (long)(s.SegFrac * firstCost);
            }
            CaravanRoute route = new CaravanRoute
            {
                FactionId = s.FactionId,
                Label = s.Label,
                Path = tail,
                HoldPct = -1f,
                DepartedTick = now - walked,
                StepTicks = step,
            };
            long[] table = BuildShadowTable(route);
            if (table.Length != tail.Length)
            {
                RimLog.Warning(Prefix + " caravan shadow resume failed owner=" + s.FactionId +
                               " label=" + s.Label + " (no tick table)");
                return;
            }
            route.NodeTicks = table;
            route.ArriveTick = table[table.Length - 1];
            AdoptShadow(route);
            PublishShadowRoute(route);
            RimLog.Message(Prefix + " caravan shadow resume owner=" + s.FactionId + " label=" + s.Label +
                           " tile=" + s.Tile + " from=" + here + " segFrac=" + F(s.SegFrac) +
                           " departed=" + route.DepartedTick + " arrive=" + route.ArriveTick +
                           " nodes=" + tail.Length);
        }

        /// <summary>Per-tile cost for the tile the shadow is standing on, without a Caravan object.</summary>
        private static int ShadowSegmentCost(int step, int from, int to, long now)
        {
            if (from == to)
            {
                return 1;
            }
            try
            {
                int cost = Caravan_PathFollower.CostToMove(step, new PlanetTile(from), new PlanetTile(to),
                                                           (int?)Math.Min(now, (long)int.MaxValue));
                return cost <= 0 ? 1 : cost;
            }
            catch (Exception)
            {
                return 1;
            }
        }

        /// <summary>Send an authority table to everyone, and apply it here too (Broadcast excludes this end).</summary>
        private static void PublishShadowRoute(CaravanRoute route)
        {
            PublishRoute(route);
            ApplyRoute(route, LinkDelay.HostLeadTicks(route.FactionId));
        }

        /// <summary>
        /// Where an authority-driven caravan is right now, and when it enters the next tile.
        ///
        /// This is the input the encounter / ambush check is supposed to take: it answers from the
        /// authority on both ends — the host from the <see cref="Shadow"/> it advances, a client from the
        /// table the host handed down for its own faction — and it makes no decision of its own (this
        /// module must not).
        ///
        /// <paramref name="segFrac"/> is the progress inside the current tile (0..1).
        /// <paramref name="ticksToNextTile"/> is -1 when there is no next tile (arrived, held, or no
        /// table). On a client the value is the lead-compensated one, i.e. the same tile
        /// <see cref="TryGetAuthoritativeTile"/> reports — "where it is now", not "where the schedule
        /// stood when the packet was stamped".
        /// </summary>
        public static bool TryGetShadowPosition(int factionId, string label, out int tileId,
                                               out float segFrac, out long ticksToNextTile, out bool paused)
        {
            tileId = -1;
            segFrac = 0f;
            ticksToNextTile = -1L;
            paused = false;
            if (factionId == 0)
            {
                return false;
            }
            string key = Key(factionId, label ?? "");
            long now = CommonNow();
            Shadow s;
            if (Shadows.TryGetValue(key, out s))
            {
                tileId = s.Tile;
                segFrac = s.SegFrac;
                paused = s.HoldPos >= 0f;
                ticksToNextTile = TicksToNext(s.NodeTicks, s.Index, now, paused);
                return true;
            }
            Mirror m;
            if (Mirrors.TryGetValue(key, out m) && m.HostAuth)
            {
                tileId = m.AuthTile;
                segFrac = m.SegFrac;
                paused = m.HoldPos >= 0f;
                ticksToNextTile = TicksToNext(m.NodeTicks, m.AuthIndex, now, paused);
                return true;
            }
            return false;
        }

    }
}
