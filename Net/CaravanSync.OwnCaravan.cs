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
        // ---- own caravan: render-only (client) ------------------------------------------
        //
        // While the host holds authority for a caravan of the local faction, the local Caravan is a
        // puppet: its Tile, its in-tile fraction and its drawn position all come from the host's table,
        // and its own TickInterval is skipped (Patch_CaravanMirrorDrivesMove → MirrorDrives). What the
        // local object still owns is INTENT — the destination and the pause flag the player set in
        // vanilla's own UI — and that is what travels back up as a new Route (see PushFrozenIntent).

        private static void PollOwnPuppet(long now)
        {
            if (!Session.IsClient || !Session.HandshakeOk || !WorldReady())
            {
                return;
            }
            int fid = LocalFactionId();
            if (fid == 0 || Mirrors.Count == 0)
            {
                return;
            }
            Scratch.Clear();
            foreach (KeyValuePair<string, Mirror> kv in Mirrors)
            {
                Mirror m = kv.Value;
                if (m.FactionId != fid || !m.HostAuth)
                {
                    continue;
                }
                if (AuthorityStale(m, now))
                {
                    Scratch.Add(kv.Key);
                }
            }
            if (Scratch.Count > 0)
            {
                // Mutating Mirrors inside the loop above would invalidate the enumerator; the collected
                // keys are released here instead, and that path ends this frame's work.
                ReleaseOwnAuthority("stale-announce", now);
                return;
            }
            foreach (KeyValuePair<string, Mirror> kv in Mirrors)
            {
                Mirror m = kv.Value;
                if (m.FactionId != fid || !m.HostAuth)
                {
                    continue;
                }
                Caravan c = OwnCaravan(fid, m.Label);
                if (c == null)
                {
                    // Gone from this world (entered a map, destroyed): PollOwned publishes the Arrive
                    // that retires the mirror. Nothing to place, and nothing to push.
                    continue;
                }
                PlaceLocalCaravan(c, m, now);
                FinishArrival(c, m, now);
                PushFrozenIntent(c, m, now);
            }
        }

        /// <summary>
        /// The authority's table is used up and it is not held: this caravan has reached its destination.
        /// Vanilla's own end-of-trip transition is <c>Caravan_PathFollower.StopDead</c> (what PatherArrived
        /// calls before the arrival action), and it runs once here, at the edge — not as routine
        /// bookkeeping. Without it the frozen copy keeps Moving = true with a half-consumed stale curPath,
        /// and the first tick after the authority stops marching would walk it on past the destination
        /// while the host says it stands there.
        ///
        /// The arrival ACTION (enter settlement / attack settlement) is deliberately not run here:
        /// whether a caravan enters a map or starts a battle is the host's / battle module's decision.
        /// </summary>
        private static void FinishArrival(Caravan c, Mirror m, long now)
        {
            if (m.HoldPos >= 0f || m.Path.Length == 0)
            {
                return;
            }
            long endTick;
            if (m.NodeTicks != null && m.NodeTicks.Length == m.Path.Length)
            {
                endTick = m.NodeTicks[m.Path.Length - 1];
            }
            else
            {
                endTick = m.ArriveTick;
            }
            if (now < endTick || m.AuthIndex < m.Path.Length - 1)
            {
                return;
            }
            Caravan_PathFollower p = c.pather;
            if (p == null || !p.Moving)
            {
                return;
            }
            try
            {
                p.StopDead();
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " caravan arrival stop failed label=" + m.Label + ": " + e.Message);
                return;
            }
            RimLog.Message(Prefix + " caravan arrived owner=" + m.FactionId + " label=" + m.Label +
                           " tile=" + c.Tile.tileId + " tick=" + now +
                           " (authority table exhausted; arrival action left to the host)");
        }

        /// <summary>
        /// The authority is gone when the host stopped announcing tiles it must have announced: the table
        /// says this caravan has walked <see cref="ShadowStaleTiles"/> crossings past the last node the
        /// host reported. Announcements are ReliableOrdered and the host announces at every crossing, so
        /// that gap cannot be jitter — it means the shadow was dropped or the host is gone.
        ///
        /// A held authority never expires (a paused caravan legitimately sends nothing), and neither does
        /// one with no table: silence proves nothing in those two cases.
        /// </summary>
        private static bool AuthorityStale(Mirror m, long now)
        {
            if (m.AuthAnnounceIndex < 0 || m.Path.Length < 2 || m.HoldPos >= 0f)
            {
                return false;
            }
            float pos;
            if (!TrySchedulePos(m.NodeTicks, now, m.Path.Length, out pos))
            {
                return false;
            }
            int idx = ClampIndex(pos, m.Path.Length);
            return idx >= m.AuthAnnounceIndex + ShadowStaleTiles;
        }

        /// <summary>
        /// Give the caravan back to the local simulation. The local copy keeps the tile the authority
        /// left it on; the pather is put back into "needs a path" so its next own tick plans from there
        /// instead of continuing a path generated many tiles ago.
        /// </summary>
        private static void ReleaseOwnAuthority(string reason, long now)
        {
            int fid = LocalFactionId();
            if (fid == 0 || Mirrors.Count == 0)
            {
                return;
            }
            Scratch.Clear();
            foreach (KeyValuePair<string, Mirror> kv in Mirrors)
            {
                if (kv.Value.FactionId == fid && kv.Value.HostAuth)
                {
                    Scratch.Add(kv.Key);
                }
            }
            for (int i = 0; i < Scratch.Count; i++)
            {
                Mirror m;
                if (!Mirrors.TryGetValue(Scratch[i], out m))
                {
                    continue;
                }
                Mirrors.Remove(Scratch[i]);
                Caravan c = OwnCaravan(fid, m.Label);
                RimLog.Warning(Prefix + " caravan authority released owner=" + fid + " label=" + m.Label +
                               " reason=" + reason + " tile=" + m.AuthTile + " pct=" + F(m.Pct) +
                               (c == null ? " (no local caravan; nothing to resume)" : " (local simulation resumes)"));
                if (c != null)
                {
                    m.RenderTile = int.MinValue;
                    m.RenderNext = int.MinValue;
                    ResetPatherPath(c);
                }
            }
        }

        /// <summary>
        /// Put the pather back to the state <c>Caravan_PathFollower.StartPath</c> leaves when it cannot
        /// keep the current next tile: no path, no half-walked segment, and the next PatherTickInterval
        /// regenerates one via NeedNewPath → TrySetNewPath. Used when the authority ends and when the
        /// player re-targets a frozen caravan; both need a path planned from the tile it stands on now.
        /// </summary>
        private static void ResetPatherPath(Caravan c)
        {
            Caravan_PathFollower p = c.pather;
            if (p == null)
            {
                return;
            }
            try
            {
                if (p.curPath != null)
                {
                    p.curPath.ReleaseToPool();
                    p.curPath = null;
                }
                p.nextTile = c.Tile;
                p.nextTileCostLeft = 0f;
                p.nextTileCostTotal = 0f;
                p.previousTileForDrawingIfInDoubt = PlanetTile.Invalid;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " caravan path reset failed: " + e.Message);
            }
        }

        /// <summary>
        /// Put the local copy exactly where the authority says it is.
        ///
        /// Three writes, and none of them is a position the host did not send:
        ///   Tile        — only when it actually changes (the setter notifies the renderer and dirties
        ///                 tiles). This is the value every vanilla system reads: the caravan panel, the
        ///                 world-map icon, "can this caravan reach X", the caravan's own night-rest check,
        ///                 and the manifest. It is a render of the host's state, not a client-side guess.
        ///   pather.nextTile / nextTileCostLeft / nextTileCostTotal — vanilla draws the icon at
        ///                 CaravanTweenerUtility.PatherTweenedPosRoot, i.e. between Tile and nextTile
        ///                 weighted by (1 - left/total). Feeding those three fields the authoritative
        ///                 fraction makes the vanilla icon sit at the authoritative position instead of
        ///                 hopping between tile centres; the same numbers are what vanilla would use if
        ///                 the freeze ever ends, so nothing has to be undone.
        ///   tweener.ResetTweenedPosToRoot() — snap, never interpolate. A big delta (reconnect, release,
        ///                 re-plan) must not produce a visible catch-up animation, per the accepted policy.
        /// </summary>
        private static void PlaceLocalCaravan(Caravan c, Mirror m, long now)
        {
            int n = m.Path.Length;
            if (n == 0)
            {
                return;
            }
            int idx = ClampIndex(m.AuthIndex, n);
            int tile = m.Path[idx];
            int next = idx + 1 < n ? m.Path[idx + 1] : tile;
            float frac = m.SegFrac;
            if (frac < 0f)
            {
                frac = 0f;
            }
            else if (frac > 1f)
            {
                frac = 1f;
            }
            if (c.Tile.tileId != tile)
            {
                try
                {
                    // Keep the layer the object is already on: the wire carries plain tile ids, so the
                    // authority cannot say which layer a tile belongs to (same assumption the rest of
                    // this protocol makes). Moving the object to layer 0 here would be a new bug.
                    c.Tile = new PlanetTile(tile, c.Tile.Layer);
                    if (m.RenderTile != int.MinValue && m.RenderTile != tile && RimLog.DiagOn)
                    {
                        RimLog.Message(Prefix + " caravan place label=" + m.Label + " from=" + m.RenderTile +
                                       " to=" + tile + " pct=" + F(m.Pct));
                    }
                }
                catch (Exception e)
                {
                    RimLog.Warning(Prefix + " caravan place failed label=" + m.Label + " tile=" + tile +
                                   ": " + e.Message);
                    return;
                }
            }
            Caravan_PathFollower p = c.pather;
            if (p == null)
            {
                return;
            }
            if (m.RenderTile != tile || m.RenderNext != next)
            {
                m.RenderTile = tile;
                m.RenderNext = next;
                m.RenderCost = SegmentCost(c, tile, next, now);
                if (MirrorDrives(c))
                {
                    // Only while the local pather is really frozen: a pather that still ticks consumes
                    // these nodes itself, and consuming them here too would make it skip a tile.
                    AlignLocalPath(c, m);
                }
            }
            float total = m.RenderCost <= 0f ? 1f : m.RenderCost;
            try
            {
                p.nextTile = new PlanetTile(next);
                p.nextTileCostTotal = total;
                p.nextTileCostLeft = total * (1f - frac);
                // Without this, PatherTweenedPosRoot falls back to the previous tile when
                // nextTile == Tile (end of the path), which would draw the icon one tile behind.
                p.previousTileForDrawingIfInDoubt = PlanetTile.Invalid;
                if (c.tweener != null)
                {
                    c.tweener.ResetTweenedPosToRoot();
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " caravan render failed label=" + m.Label + ": " + e.Message);
            }
        }

        private static float SegmentCost(Caravan c, int from, int to, long now)
        {
            if (from == to)
            {
                return 1f;
            }
            try
            {
                int cost = Caravan_PathFollower.CostToMove(c, new PlanetTile(from), new PlanetTile(to),
                                                           (int?)Math.Min(now, (long)int.MaxValue));
                return cost <= 0 ? 1f : cost;
            }
            catch (Exception)
            {
                return 1f;
            }
        }

        /// <summary>
        /// Keep the local pather's curPath on the same segment the authority is on.
        ///
        /// Two vanilla UIs read curPath and both would be wrong otherwise, because a frozen pather stops
        /// consuming nodes:
        ///   · the world-map route line (Caravan.Draw → WorldPath.DrawPath) would start at the tile where
        ///     the freeze began and paint a doubled line over ground already covered;
        ///   · the caravan panel's ETA (CaravanArrivalTimeEstimator: it sums CostToMove from Peek(0))
        ///     would keep reporting the whole trip from that same tile.
        /// Consuming exactly the nodes the authority has passed keeps both right. It uses the same public
        /// WorldPath members the pather itself uses, never consumes past NodesLeftCount == 2 (vanilla's
        /// own invariant — below that its SetupMoveIntoNextTile logs an error), and gives up silently if
        /// the two paths diverged: then the ETA is cosmetic-wrong until the next plan, never the position.
        /// </summary>
        private static void AlignLocalPath(Caravan c, Mirror m)
        {
            Caravan_PathFollower p = c.pather;
            if (p == null || p.curPath == null || !p.curPath.Found)
            {
                return;
            }
            int n = m.Path.Length;
            int idx = ClampIndex(m.AuthIndex, n);
            if (idx + 1 >= n)
            {
                return;             // nothing ahead: the arrival edge belongs to FinishArrival
            }
            int want = m.Path[idx + 1];
            try
            {
                int left = p.curPath.NodesLeftCount;
                int skip = -1;
                for (int i = 0; i < left && i <= 8; i++)
                {
                    if (p.curPath.Peek(i).tileId == want)
                    {
                        skip = i;
                        break;
                    }
                }
                while (skip > 0 && p.curPath.NodesLeftCount > 2)
                {
                    p.curPath.ConsumeNextNode();
                    skip--;
                }
            }
            catch (Exception)
            {
                // A pather in an unexpected shape must not break the frame; the position is unaffected.
            }
        }

        /// <summary>
        /// What the player changed locally, pushed back up. Three cases, in the order vanilla produces
        /// them: pause/resume (a toggle in the caravan's gizmos), a new destination (the world-map
        /// "travel to" order), and nothing at all (just the heartbeat that keeps both liveness timers
        /// honest).
        /// </summary>
        private static void PushFrozenIntent(Caravan c, Mirror m, long now)
        {
            long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // "Not advancing" covers both a player pause and the nightly rest, because vanilla treats
            // them the same way (Caravan.CantMove). Both have to reach the authority, otherwise the
            // frozen owner would keep quiet while the host's table walks the caravan through the night
            // — the owner no longer sends the T1 rest re-anchor, so this is the only place it can be said.
            bool hold = SafeHold(c);
            int dest = SafeDestination(c);
            if (hold != m.PausedSeen)
            {
                m.PausedSeen = hold;
                PublishPauseState(c, m, hold, now, ms);
                return;
            }
            if (dest > 0 && dest != m.PlanDestTile && dest != m.StaleLocalDest)
            {
                PushFreshPlan(c, m, dest, now, ms);
                return;
            }
            if (m.LastPushMs <= 0 || ms - m.LastPushMs >= ShadowHeartbeatMs)
            {
                m.LastPushMs = ms;
                PushHeartbeat(m, now);
            }
        }

        /// <summary>
        /// "The table I am walking on is still this one." Sent unchanged, on purpose: the host adopts it
        /// as a no-op and answers with the same table, which is what keeps the owner's own authority
        /// fresh. It also means a lost route is repaired within one heartbeat without any special case.
        /// </summary>
        private static void PushHeartbeat(Mirror m, long now)
        {
            PublishRoute(new CaravanRoute
            {
                FactionId = m.FactionId,
                Label = m.Label,
                Path = m.Path,
                NodeTicks = m.NodeTicks,
                HoldPct = m.HoldPos,
                DepartedTick = m.DepartedTick,
                ArriveTick = m.ArriveTick,
                StepTicks = m.StepTicks,
            });
            if (RimLog.DiagOn)
            {
                RimLog.Message(Prefix + " caravan heartbeat owner=" + m.FactionId + " label=" + m.Label +
                               " tile=" + m.AuthTile + " pct=" + F(m.Pct) + " tick=" + now);
            }
        }

        /// <summary>
        /// Pause and resume travel as the fields that already exist.
        ///
        /// Pause: a route whose HoldPct is the current fraction — the existing "frozen snapshot"
        /// semantic, so the host's shadow pins the caravan where it stands and every observer parks it.
        /// Resume: a fresh table anchored at the authoritative position (TailAnchors), which is what makes
        /// the host start advancing again. No new message id, and the command module keeps owning the
        /// "the player asked for this" half of the story.
        /// </summary>
        private static void PublishPauseState(Caravan c, Mirror m, bool paused, long now, long ms)
        {
            int n = m.Path.Length;
            if (n == 0)
            {
                return;
            }
            int here = ClampIndex(m.AuthIndex, n);
            int[] tail = here > 0 ? SubPath(m.Path, here) : m.Path;
            if (tail.Length == 0)
            {
                return;
            }
            m.LastPushMs = ms;
            string why = SafePaused(c) ? "pause" : "rest";
            if (paused)
            {
                float hold = tail.Length > 1 ? m.SegFrac / (tail.Length - 1) : 0f;
                int step = m.StepTicks <= 0 ? DefaultStepTicks : m.StepTicks;
                PublishRoute(new CaravanRoute
                {
                    FactionId = m.FactionId,
                    Label = m.Label,
                    Path = tail,
                    NodeTicks = Array.Empty<long>(),
                    HoldPct = hold,
                    DepartedTick = now,
                    // HoldPct pins the position; the span is only the fallback line for a peer that
                    // dropped the field, and a zero span there would snap it to the destination.
                    ArriveTick = now + (long)Math.Max(0, tail.Length - 1) * step,
                    StepTicks = step,
                });
                RimLog.Message(Prefix + " caravan push pause owner=" + m.FactionId + " label=" + m.Label +
                               " why=" + why + " tile=" + m.Path[here] + " holdPct=" + F(hold) +
                               " pct=" + F(m.Pct) + " nodes=" + tail.Length);
                return;
            }
            long departed;
            long arrive;
            int stepNow;
            long[] table = TailAnchors(c, tail, m.SegFrac, now, out departed, out arrive, out stepNow);
            PublishRoute(new CaravanRoute
            {
                FactionId = m.FactionId,
                Label = m.Label,
                Path = tail,
                NodeTicks = table,
                HoldPct = -1f,
                DepartedTick = departed,
                ArriveTick = arrive,
                StepTicks = stepNow,
            });
            RimLog.Message(Prefix + " caravan push resume owner=" + m.FactionId + " label=" + m.Label +
                           " tile=" + m.Path[here] + " from=" + here + " segFrac=" + F(m.SegFrac) +
                           " departed=" + departed + " arrive=" + arrive + " nodes=" + tail.Length +
                           " rest=" + RestLeftSafe(c) +
                           " table=" + (table.Length > 0 ? table[table.Length - 1].ToString() : "none"));
        }

        /// <summary>
        /// The player picked a new destination. The plan itself is built by vanilla: one
        /// <c>PatherTickInterval(1)</c> on a pather reset to "no next tile" runs TryEnterNextPathTile →
        /// NeedNewPath → TrySetNewPath, which generates curPath from the tile the caravan is standing on
        /// (the authoritative one) and sets nextTile, without moving anything. Building the path with
        /// WorldPathing by hand would duplicate that logic for no gain.
        /// </summary>
        private static void PushFreshPlan(Caravan c, Mirror m, int dest, long now, long ms)
        {
            if (m.LastPushMs > 0 && ms - m.LastPushMs < RouteMinIntervalMs)
            {
                return;
            }
            try
            {
                Caravan_PathFollower p = c.pather;
                if (p == null || !p.Moving || p.Paused)
                {
                    // A paused caravan cannot plan (vanilla blocks the whole pather tick when paused).
                    // Vanilla's own "set destination" clears the pause, so this is only reachable by
                    // pausing and re-targeting in the same frame; the next frame retries.
                    return;
                }
                if (p.curPath == null || !p.curPath.Found || p.curPath.NodesLeftCount < 2)
                {
                    ResetPatherPath(c);
                    p.PatherTickInterval(1);
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " caravan plan kick failed label=" + m.Label + ": " + e.Message);
                return;
            }
            int[] plan = BuildPath(c);
            if (plan.Length < 2 || plan[plan.Length - 1] != dest)
            {
                return;     // path not ready yet; the throttle above keeps this from spinning
            }
            long departed;
            long arrive;
            int step;
            long[] table = TailAnchors(c, plan, 0f, now, out departed, out arrive, out step);
            PublishRoute(new CaravanRoute
            {
                FactionId = m.FactionId,
                Label = m.Label,
                Path = plan,
                NodeTicks = table,
                HoldPct = -1f,
                DepartedTick = departed,
                ArriveTick = arrive,
                StepTicks = step,
            });
            m.LastPushMs = ms;
            // SafeHold, not false: a plan published at night already encodes the rest in DepartedTick
            // (Anchor pushes departure to dawn), so claiming "not held" here would make the very next
            // frame send a pause packet for a state that is already on the wire.
            m.PausedSeen = SafeHold(c);
            m.PlanDestTile = dest;
            RimLog.Message(Prefix + " caravan push plan owner=" + m.FactionId + " label=" + m.Label +
                           " fromTile=" + plan[0] + " dest=" + dest + " nodes=" + plan.Length +
                           " departed=" + departed + " arrive=" + arrive + " stepTicks=" + step +
                           " exact=" + (table.Length == plan.Length));
        }

        /// <summary>
        /// Anchors for a live route that starts at the caravan's current position. Same arithmetic as
        /// <see cref="Anchor"/>, except the in-tile progress comes from the authoritative mirror instead
        /// of the local pather — while frozen, SegmentProgress is precisely the value that must not be
        /// trusted, because the pather is not ticking.
        /// </summary>
        private static long[] TailAnchors(Caravan c, int[] tail, float segFrac, long now,
                                          out long departed, out long arrive, out int step)
        {
            step = StepTicksOf(c);
            long rest = RestLeftSafe(c);
            bool exact;
            int firstCost;
            long total = RemainingCostTicks(c, tail, 0, now + rest, out exact, out firstCost);
            if (!exact)
            {
                total = (long)Math.Max(0, tail == null ? 0 : tail.Length - 1) * step;
                firstCost = step;
            }
            long walked = WalkedTicks(segFrac, firstCost, total);
            departed = now + rest - walked;
            arrive = departed + total;
            return BuildNodeTicks(c, tail, departed);
        }

        /// <summary>
        /// 本地 pather 此刻「想去哪」—— 不看它是不是正在走。
        ///
        /// <see cref="SafeDestination"/> 回答的是另一个问题（"这台车现在是不是在走、走去哪"），它把
        /// <c>Caravan_PathFollower.Moving</c> 当成前提，而 Moving 只读私有字段 <c>moving</c>
        /// （反编译 Caravan_PathFollower.cs:46-57：<c>if (moving) return caravan.Spawned; return false;</c>）。
        /// moving 会在两种情况下是 false，而那时意图仍然是有效的：
        ///   · <c>StopDead()</c> 之后（Arrival 边缘，见 FinishArrival:112）。StopDead 只清 curPath /
        ///     moving / arrivalAction / nextTile，**不清 destTile**（反编译 :186-200）；
        ///   · 本地那个 <c>StartPath</c> 被 WorldInputRouter 压住之后（"world input StartPath ...
        ///     suppress=1"）—— 原版方法体根本没跑，moving 从来没被置 true，而 destTile 停在旧值。
        /// 于是 SafeDestination 返回 -1，"本地意图和权威不一致"这件事永远检测不出来 —— 那正是
        /// AcceptOwnAuthority 里对齐分支全程 0 次命中的原因。
        /// 目的地本身是 <c>public PlanetTile Destination =&gt; destTile</c>（:44），任何时刻都能读。
        /// </summary>
        private static int IntentDestinationOf(Caravan c)
        {
            try
            {
                Caravan_PathFollower p = c.pather;
                if (p == null)
                {
                    return -1;
                }
                PlanetTile d = p.Destination;
                return d.Valid ? d.tileId : -1;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>
        /// Make the local pather's intent match a destination the authority chose. The authority's plan is
        /// what the caravan walks; this only keeps the local object honest — the caravan panel's
        /// destination, the drawn route line, and the "has the player picked something new" comparison.
        /// Returns false when the local pather could NOT be set to <paramref name="dest"/>, i.e. its
        /// destination still names something older (see Mirror.StaleLocalDest).
        /// </summary>
        private static bool AlignIntentTo(Caravan c, int dest, bool resetPause)
        {
            try
            {
                Caravan_PathFollower p = c.pather;
                if (p == null)
                {
                    return false;
                }
                // Keep the layer the caravan is on, exactly like PlaceLocalCaravan: the wire carries plain
                // tile ids, and a destination on the wrong layer makes vanilla's own CanReach compare two
                // different layers and answer false, i.e. StartPath would run PatherFailed → StopDead
                // instead of setting the intent.
                PlanetTile target = new PlanetTile(dest, c.Tile.Layer);
                // Vanilla's StartPath does this same check and calls PatherFailed() → StopDead() when it
                // fails (反编译 :152-156), which would WIPE the intent we are here to write. Ask first, and
                // write nothing at all when the answer is no: an unreachable destination is not something
                // this function can fix, and the mirror position is unaffected either way.
                if (Find.World.Impassable(target) || !c.CanReach(target))
                {
                    RimLog.Warning(Prefix + " caravan intent align skipped label=" + PublishedLabel(c) +
                                   " dest=" + dest + " tile=" + c.Tile.tileId +
                                   " (destination not reachable on this layer; local intent left untouched)");
                    return false;
                }
                // Drop the local path first: ResetPatherPath puts nextTile back on the tile the caravan
                // stands on now (the authoritative one), which is what makes the replan below start from
                // that tile instead of continuing a path generated many tiles ago.
                ResetPatherPath(c);
                // repathImmediately = true: let vanilla build curPath inside StartPath. That is what the
                // two vanilla UIs read:
                //   · Caravan.DrawExtraSelectionOverlays (反编译 :456-461) draws the world-map route line
                //     from pather.curPath (WorldPath.DrawPath, Peek(0)=stand tile … last node=destination);
                //   · Caravan.GetInspectString (:636-665) prints "Traveling" + an ETA from
                //     CaravanArrivalTimeEstimator, which returns 0 whenever curPath == null.
                // The old fallback (ResetPatherPath + PatherTickInterval(1)) reaches TrySetNewPath only
                // inside `if (!caravan.CantMove && !paused)` (:210-221), so a party resting for the night
                // got destTile but no path at all: no line, ETA 0. StartPath's replan is not gated on that.
                // resetPauseStatus comes from the authority: an un-held table (HoldPct &lt; 0) means the
                // player just ordered a new destination and vanilla would have cleared the pause; a held
                // one means the pause is still in force and must not be cleared here.
                p.StartPath(target, null, true, resetPause);
                bool ok = p.Moving && p.Destination.Valid && p.Destination.tileId == dest;
                int pathLen = p.curPath != null && p.curPath.Found ? p.curPath.NodesLeftCount : 0;
                if (!ok)
                {
                    RimLog.Warning(Prefix + " caravan intent align failed label=" + PublishedLabel(c) +
                                   " dest=" + dest + " tile=" + c.Tile.tileId +
                                   " moving=" + p.Moving + " destNow=" + IntentDestinationOf(c) +
                                   " path=" + pathLen);
                    return false;
                }
                RimLog.Message(Prefix + " caravan intent aligned label=" + PublishedLabel(c) +
                               " dest=" + dest + " tile=" + c.Tile.tileId +
                               " path=" + pathLen + " resetPause=" + resetPause);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " caravan intent align failed dest=" + dest + ": " + e.Message);
                return false;
            }
        }

        private static Caravan OwnCaravan(int factionId, string label)
        {
            if (Find.WorldObjects == null)
            {
                return null;
            }
            List<Caravan> caravans = Find.WorldObjects.Caravans;
            if (caravans == null)
            {
                return null;
            }
            for (int i = 0; i < caravans.Count; i++)
            {
                Caravan c = caravans[i];
                if (c == null || c.Destroyed || c.Faction == null)
                {
                    continue;
                }
                if (c.Faction.loadID != factionId)
                {
                    continue;
                }
                if (PublishedLabel(c) != label && TrimLabel(c.Label) != label)
                {
                    continue;
                }
                return c;
            }
            return null;
        }

        private static bool SafePaused(Caravan c)
        {
            if (c == null)
            {
                return false;
            }
            try
            {
                return c.pather != null && c.pather.Moving && c.pather.Paused;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Paused by the player or resting for the night: the authority must stand still.</summary>
        private static bool SafeHold(Caravan c)
        {
            if (c == null)
            {
                return false;
            }
            if (SafePaused(c))
            {
                return true;
            }
            try
            {
                return c.NightResting;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int SafeDestination(Caravan c)
        {
            try
            {
                Caravan_PathFollower p = c.pather;
                if (p == null || !p.Moving)
                {
                    return -1;
                }
                PlanetTile d = p.Destination;
                return d.Valid ? d.tileId : -1;
            }
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>Does the authority say this caravan is between two tiles right now?</summary>
        private static bool AuthorityMarching(Mirror m, long now)
        {
            if (m.HoldPos >= 0f || m.Path.Length < 2)
            {
                return false;
            }
            if (m.NodeTicks != null && m.NodeTicks.Length == m.Path.Length)
            {
                return now >= m.NodeTicks[0] && now < m.NodeTicks[m.Path.Length - 1];
            }
            long span = m.ArriveTick - m.DepartedTick;
            return span > 0 && now >= m.DepartedTick && now < m.ArriveTick;
        }

        /// <summary>
        /// Is this local Caravan one whose position we only receive? <see cref="Patch_CaravanMirrorDrivesMove"/>
        /// then skips its whole TickInterval, so the local copy stops walking a second, competing line.
        ///
        /// Two kinds qualify now:
        ///   another faction's caravan  — the host simulates it, we only draw the mirror (unchanged);
        ///   the local faction's own    — the host holds the shadow authority for it. This is the clause
        ///                                that used to be an explicit exemption ("fid == local → false"),
        ///                                because stopping it used to mean nothing would ever move it.
        ///                                Now the host's table does, so the rule is: freeze as soon as we
        ///                                hold that authority (<see cref="Mirror.HostAuth"/>) — and never
        ///                                before it.
        ///
        /// The own-faction case is deliberately narrow. It freezes only while the authority says the
        /// caravan is actually between two tiles AND vanilla itself would have moved it (CantMove false,
        /// i.e. not resting, not paused, nobody downed). While it stands — resting at night, paused,
        /// arrived, or waiting at a destination — the local tick keeps running, so needs, foraging and
        /// beds still advance; freezing those for the whole march is the one cost of this design that
        /// cannot be paid back until the host simulates caravan contents (it has no pawns yet).
        /// </summary>
        internal static bool MirrorDrives(Caravan c)
        {
            if (c == null || c.Destroyed || c.Faction == null)
            {
                return false;
            }
            if (!Session.IsClient || !Session.HandshakeOk)
            {
                return false;
            }
            int fid = c.Faction.loadID;
            if (fid == 0)
            {
                return false;
            }
            Mirror m;
            if (!Mirrors.TryGetValue(Key(fid, PublishedLabel(c)), out m))
            {
                // No authoritative state yet → leave vanilla alone. We only stop a caravan whose position
                // we can actually supply; that is also why a caravan that just set out is not frozen
                // before its first echo arrives.
                return false;
            }
            if (fid != LocalFactionId())
            {
                return true;
            }
            if (!m.HostAuth)
            {
                return false;
            }
            if (m.HoldPos >= 0f)
            {
                return false;       // held/paused: vanilla cannot move it either
            }
            long now = CommonNow();
            if (now <= 0 || !AuthorityMarching(m, now))
            {
                return false;       // arrived, or departure still in the future (night rest)
            }
            try
            {
                if (c.CantMove)
                {
                    return false;   // night rest / paused / downed: let the rest of the tick run
                }
            }
            catch (Exception)
            {
                return false;
            }
            return true;
        }

        private static string Key(int factionId, string label)
        {
            return factionId.ToString(CultureInfo.InvariantCulture) + "|" + (label ?? "");
        }

        /// <summary>
        /// Label normalisation shared with WorldCommandChannel (it has to find the same caravan from a
        /// command frame, so it must trim exactly like the wire format does). Internal instead of private
        /// so there is one implementation, not a copy.
        /// </summary>
        internal static string TrimLabel(string text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return "";
            }
            text = text.Replace('\n', ' ').Replace('\r', ' ');
            return text.Length <= 60 ? text : text.Substring(0, 60);
        }

        private static string F(float v)
        {
            return v.ToString("0.000", CultureInfo.InvariantCulture);
        }

        private static Color TintOf(int factionId)
        {
            try
            {
                if (Find.FactionManager != null)
                {
                    foreach (Faction f in Find.FactionManager.AllFactionsListForReading)
                    {
                        if (f != null && f.loadID == factionId)
                        {
                            Color c = f.Color;
                            return new Color(c.r, c.g, c.b, 0.85f);
                        }
                    }
                }
            }
            catch (Exception)
            {
            }
            return new Color(0.9f, 0.9f, 0.9f, 0.85f);
        }

    }
}
