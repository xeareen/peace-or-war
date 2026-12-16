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
        private static long TicksToNext(long[] table, int index, long now, bool paused)
        {
            if (paused || table == null || table.Length < 2)
            {
                return -1L;
            }
            int next = index + 1;
            if (next < 0 || next > table.Length - 1)
            {
                return -1L;
            }
            long left = table[next] - now;
            return left < 0 ? 0L : left;
        }

        // ---- mirror side -----------------------------------------------------------------

        private static void PollMirrors(long now)
        {
            // A mirror lives until its owner says it is gone (Arrive). No wall-clock expiry and no
            // link-based cleanup in this order: a resting or arrived caravan stays on the map here.
            if (!WorldReady())
            {
                return;
            }
            foreach (KeyValuePair<string, Mirror> kv in Mirrors)
            {
                Mirror m = kv.Value;
                if (m.Hidden)
                {
                    // Frozen: no pct advance while the owner is away, or the re-anchor start would
                    // become the destination.
                    continue;
                }
                Compute(m, now);
                long slot = now / DrawLogTicks;
                if (slot != m.LastDrawSlot)
                {
                    m.LastDrawSlot = slot;
                    if (RimLog.DiagOn)
                    {
                        // 默认不打：一条远行队在图上走一趟就是上百行（-peaceorwar-diag 打开）。
                        RimLog.Message(Prefix + " caravan draw owner=" + m.FactionId + " label=" + m.Label +
                                       " nowTick=" + now + " pct=" + F(m.Pct) + " tile=" + m.AuthTile +
                                       " forward=" + m.Forward);
                    }
                }
            }
        }

        /// <summary>
        /// Owner-side draw log, on the same 60-tick slot as the receiver, so (§8) both ends can be
        /// compared line by line. It is the same pct math on the same published numbers, not a read of
        /// the vanilla caravan; the vanilla tile is what the node lines carry.
        /// </summary>
        private static void PollOwnDraw(long now)
        {
            foreach (KeyValuePair<string, OwnerTrack> kv in Owned)
            {
                OwnerTrack o = kv.Value;
                if (o.Path.Length == 0)
                {
                    continue;
                }
                long slot = now / DrawLogTicks;
                if (slot == o.LastDrawSlot)
                {
                    continue;
                }
                o.LastDrawSlot = slot;
                float pct;
                int tile;
                float pos;
                if (TrySchedulePos(o.NodeTicks, now, o.Path.Length, out pos))
                {
                    int idx = (int)pos;
                    if (idx > o.Path.Length - 1)
                    {
                        idx = o.Path.Length - 1;
                    }
                    else if (idx < 0)
                    {
                        idx = 0;
                    }
                    tile = o.Path[idx];
                    pct = o.Path.Length > 1 ? pos / (o.Path.Length - 1) : 0f;
                }
                else
                {
                    tile = TileAt(o.Path, o.DepartedTick, o.ArriveTick, now, out pct);
                }
                if (!o.OfPlayer && !RimLog.DiagOn)
                {
                    // AI / hostile tracks: publishing them is new, logging them every second is not
                    // worth the flood. Player caravans keep their old line.
                    continue;
                }
                RimLog.Message(Prefix + " caravan draw owner=" + o.FactionId + " label=" + o.Label +
                               " nowTick=" + now + " pct=" + F(pct) + " tile=" + tile +
                               " forward=" + o.Forward);
            }
        }

        private static int TileAt(int[] path, long departed, long arrive, long now, out float pct)
        {
            int n = path.Length;
            if (n == 0)
            {
                pct = 0f;
                return 0;
            }
            long span = arrive - departed;
            pct = span <= 0 ? 1f : (float)((double)(now - departed) / span);
            if (pct < 0f)
            {
                pct = 0f;
            }
            else if (pct > 1f)
            {
                pct = 1f;
            }
            int idx = (int)(pct * (n - 1));
            if (idx > n - 1)
            {
                idx = n - 1;
            }
            else if (idx < 0)
            {
                idx = 0;
            }
            return path[idx];
        }

        /// <summary>
        /// Where along the path we are now, as a fractional segment index (0 .. n-1), read straight
        /// out of the owner's schedule. False when there is no usable table (length mismatch or a
        /// single node), so the caller can fall back to the old linear interpolation.
        /// </summary>
        private static bool TrySchedulePos(long[] table, long now, int n, out float pos)
        {
            pos = 0f;
            if (table == null || table.Length != n || n < 2)
            {
                return false;
            }
            if (now <= table[0])
            {
                return true;
            }
            if (now >= table[n - 1])
            {
                pos = n - 1;
                return true;
            }
            int i = 0;
            while (i < n - 2 && now >= table[i + 1])
            {
                i++;
            }
            long a = table[i];
            long b = table[i + 1];
            float seg = b > a ? (float)((double)(now - a) / (double)(b - a)) : 1f;
            if (seg < 0f)
            {
                seg = 0f;
            }
            else if (seg > 1f)
            {
                seg = 1f;
            }
            pos = i + seg;
            return true;
        }

        /// <summary>pct -> authoritative tile -> draw position. Drawing never writes back into any tile.</summary>
        private static void Compute(Mirror m, long now)
        {
            int n = m.Path.Length;
            if (n == 0)
            {
                m.Pct = 0f;
                m.AuthIndex = 0;
                m.AuthTile = 0;
                m.SegFrac = 0f;
                m.RawPct = 0f;
                m.RawIndex = 0;
                m.RawTile = 0;
                return;
            }
            float pct;
            float pos;

            // What is drawn, and what the logic layer queries (hooks, ambush), is the COMPENSATED
            // position: the schedule is looked up at now + LeadTicks. That lead is the marching-only
            // latency compensation (see LinkDelay); no global clock constant is involved.
            PosAt(m, now + m.LeadTicks, out pct, out pos);
            int idx = ClampIndex(pos, n);
            m.Pct = pct;
            m.AuthIndex = idx;
            m.AuthTile = m.Path[idx];
            m.SegFrac = pos - idx;
            int next = idx + 1 < n ? m.Path[idx + 1] : m.Path[idx];
            m.DrawPos = WorldPos(m.Path[idx], next, m.SegFrac);

            // The same lookup without the lead, kept for CaravanNode's check line only. Without this
            // split, "diff" would compare the owner's report against a position we deliberately pushed
            // forward, and every log line would read as if we were ahead.
            PosAt(m, now, out pct, out pos);
            m.RawPct = pct;
            m.RawIndex = ClampIndex(pos, n);
            m.RawTile = m.Path[m.RawIndex];
        }

        private static int ClampIndex(float pos, int n)
        {
            int idx = (int)pos;
            if (idx > n - 1)
            {
                return n - 1;
            }
            return idx < 0 ? 0 : idx;
        }

        /// <summary>
        /// Position (fractional segment index + pct) at tick <paramref name="t"/>.
        /// The owner published the entire schedule at departure, so this is a lookup, not a projection:
        /// Path[i] is entered at NodeTicks[i]. Nothing here derives a speed, and no packet arriving late
        /// can move the mirror, because no time is ever recomputed.
        /// </summary>
        private static void PosAt(Mirror m, long t, out float pct, out float pos)
        {
            int n = m.Path.Length;
            if (n == 0)
            {
                pct = 0f;
                pos = 0f;
                return;
            }
            if (m.HoldPos >= 0f)
            {
                // Frozen snapshot: the owner is away and the real caravan is standing still, so the
                // mirror stands at the same point. No clock is consulted at all.
                pos = m.HoldPos * (n - 1);
                pct = m.HoldPos;
                return;
            }
            if (!TrySchedulePos(m.NodeTicks, t, n, out pos))
            {
                // Only routes rebuilt without a live Caravan (OnOwnerBack) land here.
                long span = m.ArriveTick - m.DepartedTick;
                pct = span <= 0 ? 1f : (float)((double)(t - m.DepartedTick) / span);
                if (pct < 0f)
                {
                    pct = 0f;
                }
                else if (pct > 1f)
                {
                    pct = 1f;
                }
                pos = pct * (n - 1);
                return;
            }
            pct = n > 1 ? pos / (n - 1) : 0f;
        }

        private static Vector3 WorldPos(int a, int b, float t)
        {
            Vector3 pa = Find.WorldGrid.GetTileCenter(a);
            if (b == a || t <= 0f)
            {
                return pa;
            }
            Vector3 pb = Find.WorldGrid.GetTileCenter(b);
            return Vector3.Lerp(pa, pb, t);
        }

        /// <summary>
        /// Query the authoritative tile (logic layer). Used by logs now, by ambush later.
        /// It is the same value that is drawn, i.e. already advanced by this end's marching lead
        /// (<see cref="Mirror.LeadTicks"/>). If a caller ever needs the un-compensated one, the mirror
        /// keeps it in RawTile — but that is the value of "the schedule as it stood", not of "now".
        /// </summary>
        public static bool TryGetAuthoritativeTile(int factionId, string label, out int tileId, out float pct)
        {
            tileId = -1;
            pct = 0f;
            Mirror m;
            if (!Mirrors.TryGetValue(Key(factionId, label), out m))
            {
                return false;
            }
            tileId = m.AuthTile;
            pct = m.Pct;
            return true;
        }

        /// <summary>
        /// Owner went offline. Every end hides that faction's mirrors (data untouched); the host also
        /// writes a freeze note (stop tile + original path + tick), first write wins.
        /// </summary>
        internal static void OnOwnerGone(int factionId)
        {
            if (factionId == 0 || (Mirrors.Count == 0 && Shadows.Count == 0))
            {
                return;
            }
            // No owner, no authority: the shadow would keep announcing a caravan nobody is flying.
            // The mirror/bookkeeping below stays exactly as it was (freeze note, OnOwnerBack).
            Scratch.Clear();
            foreach (KeyValuePair<string, Shadow> kv in Shadows)
            {
                if (kv.Value.FactionId == factionId)
                {
                    Scratch.Add(kv.Key);
                }
            }
            for (int i = 0; i < Scratch.Count; i++)
            {
                Shadow s;
                if (Shadows.TryGetValue(Scratch[i], out s))
                {
                    Shadows.Remove(Scratch[i]);
                    RimLog.Message(Prefix + " caravan shadow gone owner=" + s.FactionId +
                                   " label=" + s.Label + " reason=owner-offline tile=" + s.Tile);
                }
            }
            long now = CommonNow();
            int settlements = Session.IsServer ? CountSettlementsOf(factionId) : 0;
            foreach (KeyValuePair<string, Mirror> kv in Mirrors)
            {
                Mirror m = kv.Value;
                if (m.FactionId != factionId)
                {
                    continue;
                }
                // Owner is away: freeze the mirror (no advance, no draw) exactly as before. The
                // position to come back to is recorded in the FreezeNote below, and OnOwnerBack
                // re-publishes it as a HoldPct route so the caravan reappears where it stopped
                // instead of walking on with an estimated speed.
                m.Hidden = true;
                RimLog.Message(Prefix + " caravan hidden owner=" + m.FactionId + " label=" + m.Label +
                               " tile=" + m.AuthTile + " pct=" + F(m.Pct));
                if (Session.IsServer && !Notes.ContainsKey(kv.Key))
                {
                    Notes[kv.Key] = new FreezeNote
                    {
                        FactionId = m.FactionId,
                        Label = m.Label,
                        Path = m.Path,
                        Index = m.AuthIndex,
                        StepTicks = m.StepTicks,
                        Tick = now,
                        Settlements = settlements,
                        Pct = m.Pct,
                    };
                }
            }
        }

        /// <summary>
        /// Owner is back. Host only: publish a fresh Route from the freeze note (start = stop tile,
        /// end = original destination, timing restarts) and apply it here too. Clients unhide when
        /// that Route arrives.
        /// </summary>
        internal static void OnOwnerBack(int factionId)
        {
            if (!Session.IsServer || Notes.Count == 0)
            {
                return;
            }
            long now = CommonNow();
            if (now <= 0)
            {
                return;
            }
            Scratch.Clear();
            foreach (KeyValuePair<string, FreezeNote> kv in Notes)
            {
                if (kv.Value.FactionId == factionId)
                {
                    Scratch.Add(kv.Key);
                }
            }
            for (int i = 0; i < Scratch.Count; i++)
            {
                FreezeNote note = Notes[Scratch[i]];
                Notes.Remove(Scratch[i]);

                // A caravan that had already reached its destination needs no revival: only its
                // arrival message was lost. Reviving one node would leave a permanent single-tile
                // ghost on every screen.
                if (note.Pct >= 0.999f)
                {
                    SaveGhostSnapshot(note, CountSettlementsOf(note.FactionId));
                    DropMirror(note.FactionId, note.Label, true);
                    RimLog.Message(Prefix + " caravan dropped as arrived owner=" + note.FactionId +
                                   " label=" + note.Label + " frozenPct=" + F(note.Pct));
                    continue;
                }

                int total = note.Path.Length;
                if (total == 0)
                {
                    continue;
                }
                int from = note.Index;
                if (from < 0)
                {
                    from = 0;
                }
                else if (from > total - 1)
                {
                    from = total - 1;
                }
                int[] path = new int[total - from];
                Array.Copy(note.Path, from, path, 0, path.Length);
                int step = note.StepTicks <= 0 ? DefaultStepTicks : note.StepTicks;
                // Where it actually stood when the owner dropped. note.Pct is a fraction of the
                // ORIGINAL path, this route starts at note.Index, so shift it into the new tail.
                // The real caravan stops while its owner is away, so the mirror stops too: nothing
                // about the remaining trip is guessed here any more.
                float globalPos = note.Pct * (total - 1);
                float localPos = globalPos - from;
                float holdPct = path.Length > 1 ? localPos / (path.Length - 1) : 0f;
                if (holdPct < 0f)
                {
                    holdPct = 0f;
                }
                else if (holdPct > 1f)
                {
                    holdPct = 1f;
                }
                CaravanRoute route = new CaravanRoute
                {
                    FactionId = note.FactionId,
                    Label = note.Label,
                    Path = path,
                    HoldPct = holdPct,
                    DepartedTick = now,
                    // NOT now. HoldPct is what freezes this route; ArriveTick is only the fallback
                    // line used if HoldPct ever fails to reach the other end (older peer, dropped
                    // field). With span = 0 that fallback pins pct to 1 and the caravan would jump
                    // to the DESTINATION, while this route is a snapshot of where it stopped. Give
                    // the fallback a real span so it degrades to "walk on from here" instead.
                    ArriveTick = now + (long)Math.Max(0, path.Length - 1) * step,
                    // 0 = "snapshot, not an authority". Every other end parks the icon where it stopped,
                    // and the OWNER (a client that just came back) reads it as "you simulate this
                    // caravan yourself again" instead of freezing on its own return packet.
                    StepTicks = 0,
                };
                // HoldPct pins the position, so the marching lead is irrelevant here; pass the host's
                // current value anyway so the mirror carries a coherent number rather than a stale one.
                PublishRoute(route);
                ApplyRoute(route, LinkDelay.HostLeadTicks(note.FactionId));
                RimLog.Message(Prefix + " caravan held at stop owner=" + note.FactionId + " label=" + note.Label +
                               " fromTile=" + path[0] + " dest=" + path[path.Length - 1] +
                               " holdPct=" + F(holdPct) + " nodes=" + path.Length +
                               " frozenTick=" + note.Tick);
            }
        }

        /// <summary>How many settlements this faction owns right now (0 when there is no world yet).</summary>
        private static int CountSettlementsOf(int factionId)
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
                int count = 0;
                for (int i = 0; i < settlements.Count; i++)
                {
                    Settlement s = settlements[i];
                    if (s != null && s.Faction != null && s.Faction.loadID == factionId)
                    {
                        count++;
                    }
                }
                return count;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " settlement count failed faction=" + factionId + ": " +
                               e.GetType().Name);
                return 0;
            }
        }

        /// <summary>
        /// Writes the freeze note to a plain text file before the ghost is dropped, so a wrong drop can
        /// be restored by hand. Best effort: a failure here must not stop the drop.
        /// </summary>
        private static void SaveGhostSnapshot(FreezeNote note, int settlementsNow)
        {
            try
            {
                string dir = GenFilePaths.SaveDataFolderPath;
                if (string.IsNullOrEmpty(dir))
                {
                    dir = System.IO.Path.GetTempPath();
                }
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
                string file = System.IO.Path.Combine(dir, "peaceorwar-ghost-caravan-" + stamp + ".txt");
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("PeaceOrWar ghost caravan snapshot (dropped because the owner re-landed)");
                sb.AppendLine("saved=" + DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
                sb.AppendLine("factionId=" + note.FactionId.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("label=" + note.Label);
                sb.AppendLine("index=" + note.Index.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("stepTicks=" + note.StepTicks.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("frozenTick=" + note.Tick.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("settlementsAtFreeze=" + note.Settlements.ToString(CultureInfo.InvariantCulture));
                sb.AppendLine("settlementsNow=" + settlementsNow.ToString(CultureInfo.InvariantCulture));
                sb.Append("path=");
                for (int i = 0; i < note.Path.Length; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }
                    sb.Append(note.Path[i].ToString(CultureInfo.InvariantCulture));
                }
                sb.AppendLine();
                System.IO.File.WriteAllText(file, sb.ToString());
                RimLog.Message(Prefix + " ghost caravan snapshot saved: " + file);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " ghost caravan snapshot failed: " + e.Message);
            }
        }

        /// <summary>Removes one mirror plus its freeze note. The host also tells everyone else to drop it.</summary>
        private static void DropMirror(int factionId, string label, bool broadcast)
        {
            string key = Key(factionId, label);
            Mirrors.Remove(key);
            Notes.Remove(key);
            Shadows.Remove(key);
            // Host does not receive its own broadcast, so retire the local roster state here.
            CaravanManifestSync.NotifyCaravanGone(factionId, label, "drop-local");
            if (broadcast)
            {
                Publish(NetCodec.IdCaravanDrop, new CaravanDrop
                {
                    FactionId = factionId,
                    Label = label ?? "",
                });
            }
        }

        /// <summary>Anyone: the host says this caravan was a ghost. Drop it without waiting for an arrival.</summary>
        internal static void HandleDrop(CaravanDrop drop)
        {
            if (drop == null || string.IsNullOrEmpty(drop.Label))
            {
                return;
            }
            string key = Key(drop.FactionId, drop.Label);
            bool had = Mirrors.Remove(key);
            Notes.Remove(key);
            Shadows.Remove(key);
            CaravanManifestSync.NotifyCaravanGone(drop.FactionId, drop.Label, "drop");
            RimLog.Message(Prefix + " caravan dropped owner=" + drop.FactionId + " label=" + drop.Label +
                           " hadMirror=" + had);
        }

        /// <summary>
        /// Host: a player just landed a colony. If that player now owns more than one colony, the
        /// caravans we still hold for them belong to a world they no longer have (they had to pick a
        /// new tile because the game had no save). Snapshot each one, then drop it for everyone.
        /// </summary>
        internal static void OnSettlementLanded(int factionId)
        {
            if (!Session.IsServer || factionId == 0)
            {
                return;
            }
            int settlements = CountSettlementsOf(factionId);
            if (settlements < 2)
            {
                return;
            }
            int dropped = 0;

            Scratch.Clear();
            foreach (KeyValuePair<string, Mirror> kv in Mirrors)
            {
                if (kv.Value.FactionId == factionId)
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
                SaveGhostSnapshotFromMirror(m, settlements);
                DropMirror(m.FactionId, m.Label, true);
                dropped++;
            }

            if (Notes.Count > 0)
            {
                Scratch.Clear();
                foreach (KeyValuePair<string, FreezeNote> kv in Notes)
                {
                    if (kv.Value.FactionId == factionId)
                    {
                        Scratch.Add(kv.Key);
                    }
                }
                for (int i = 0; i < Scratch.Count; i++)
                {
                    FreezeNote note;
                    if (!Notes.TryGetValue(Scratch[i], out note))
                    {
                        continue;
                    }
                    Notes.Remove(Scratch[i]);
                    SaveGhostSnapshot(note, settlements);
                    Publish(NetCodec.IdCaravanDrop, new CaravanDrop
                    {
                        FactionId = note.FactionId,
                        Label = note.Label ?? "",
                    });
                    // This branch publishes Drop directly (not through DropMirror), so retire the
                    // host's own roster state here as well.
                    CaravanManifestSync.NotifyCaravanGone(note.FactionId, note.Label, "reland-note");
                    dropped++;
                }
            }

            if (dropped > 0)
            {
                RimLog.Message(Prefix + " caravan dropped after relanding owner=" + factionId +
                               " dropped=" + dropped + " settlements=" + settlements);
            }
        }

        /// <summary>Same as <see cref="SaveGhostSnapshot"/> but sourced from a live mirror.</summary>
        private static void SaveGhostSnapshotFromMirror(Mirror m, int settlementsNow)
        {
            FreezeNote note = new FreezeNote
            {
                FactionId = m.FactionId,
                Label = m.Label,
                Path = m.Path,
                Index = m.AuthIndex,
                StepTicks = m.StepTicks,
                Tick = CommonNow(),
                Settlements = settlementsNow,
                Pct = m.Pct,
            };
            SaveGhostSnapshot(note, settlementsNow);
        }

    }
}
