using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// M4 prerequisite ①: who is inside a caravan that was formed after this side joined.
    ///
    /// The world snapshot already carries real pawns for caravans that existed at join time
    /// (WorldSync only strips &lt;maps&gt;). Caravans formed later only exist as CaravanSync mirrors —
    /// pure data, no pawns. This class ships an identity-level manifest (not a deep Pawn copy) so the
    /// far end can generate addressable Pawn objects locally, without importing cross-save references.
    ///
    /// Deliberate limits: this table no longer builds any Pawn objects at all (the PawnGenerator
    /// half was removed 2026-12-02 — it produced inert display pawns that nobody ever called for).
    /// The roster is now bookkeeping only: identity, revision, and "this caravan exists".
    /// Real troops travel as a save fragment and are spawned by the map's owner (MapTransfer).
    /// </summary>
    public static class CaravanManifestSync
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>Raw bytes per chunk. 32 KiB -> ~43.7 KiB base64, still under the 64 KiB packet cap.</summary>
        private const int ChunkBytes = 32 * 1024;

        private const int MaxPawns = 64;
        private const long IncomingTimeoutMs = 30L * 1000L;

        /// <summary>
        /// Upper bound on one reassembled payload. This is a sanity gate, not a design limit:
        /// a 6.4 MB vanilla map fragment has to fit, so it matches WorldSync.MaxGzipBytes.
        /// </summary>
        private const int MaxPayloadBytes = 64 * 1024 * 1024;

        /// <summary>
        /// Grace for a manifest that has NEVER seen its mirror yet. This is NOT a caravan lifetime
        /// timer (Arrive / Drop end the life) and NOT the 6h TTL that was deliberately removed: it only
        /// bounds an orphan whose owner vanished between sending the manifest and sending its Route.
        /// 60s is far beyond any chunk/route transfer, so it can never delete a live caravan's roster.
        /// </summary>
        private const long OrphanGraceMs = 60L * 1000L;

        private static readonly Dictionary<string, Entry> Entries = new Dictionary<string, Entry>();
        private static readonly Dictionary<string, Incoming> Partials = new Dictionary<string, Incoming>();
        private static readonly Dictionary<string, string> SentSignature = new Dictionary<string, string>();
        private static readonly Dictionary<string, int> SentRevision = new Dictionary<string, int>();

        /// <summary>
        /// Last revision that was authoritatively terminated for a key. Late in-flight packets from
        /// that generation are ignored; a same-named caravan formed later carries a HIGHER revision
        /// (SentRevision is deliberately not reset on termination) and is therefore let through.
        /// </summary>
        private static readonly Dictionary<string, int> LastGoneRevision = new Dictionary<string, int>();

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        };

        private sealed class Entry
        {
            public int FactionId;
            public string Label = "";
            public int Revision;
            public List<ManifestPawn> Pawns = new List<ManifestPawn>();
            public long LastHeardMs;

            /// <summary>
            /// True once a mirror for this caravan has actually existed on this end. A manifest is
            /// published at the TOP of TrackOwned, while its mirror is only built later by the Route
            /// packet — so "mirror missing right now" is a normal transient state, not a death.
            /// </summary>
            public bool MirrorSeen;

            /// <summary>Log the "waiting for mirror" state once, not every frame.</summary>
            public bool WaitingLogged;
        }

        private sealed class Incoming
        {
            public int Revision;
            public int Chunks;
            public int Bytes;
            public string Sha = "";
            public byte[][] Parts;
            public int Received;
            public long StartedMs;

            /// <summary>Carried from the header: "pawns" (default) or "map".</summary>
            public string Kind = "pawns";

            /// <summary>Carried from the header: reference identity list for Kind=="map".</summary>
            public string Refs = "";

            /// <summary>Carried from the header: destination tile for Kind=="troops" (0 = none).</summary>
            public int Tile;

            /// <summary>Carried from the header: "visit" / "attack" for Kind=="troops".</summary>
            public string Intent = "";

            /// <summary>Carried from the header: pawn owner for Kind=="return".</summary>
            public int TargetFactionId;

            /// <summary>Carried from the header: why they came back, for Kind=="return".</summary>
            public string Reason = "";

            /// <summary>Header's pawn count, kept for the presence report.</summary>
            public int PawnCount;

            /// <summary>Set when the caravan died mid-transfer. Late chunks/done must not resurrect it.</summary>
            public bool Retired;
        }

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private static string Key(int factionId, string label)
        {
            return factionId.ToString() + "|" + (label ?? "");
        }

        // ---- owner side ------------------------------------------------------------------

        /// <summary>
        /// Called from the owner's scan. Sends a PRESENCE report only: faction, label, revision,
        /// pawn count. The roster itself (names, gear, health) is no longer transmitted — nothing
        /// on the receiving end ever used it after the display-pawn half was removed, so those
        /// bytes were pure cost. Only re-sends when the count changes.
        /// </summary>
        internal static void PublishFrom(Caravan caravan, int factionId, string label)
        {
            try
            {
                if (caravan == null || string.IsNullOrEmpty(label) || !CanPublish())
                {
                    return;
                }
                List<Pawn> pawns = caravan.PawnsListForReading;
                if (pawns == null)
                {
                    return;
                }
                string key = Key(factionId, label);
                int count = pawns.Count;
                string sig = count.ToString();
                string previous;
                if (SentSignature.TryGetValue(key, out previous) && previous == sig)
                {
                    return;
                }
                SentSignature[key] = sig;
                int revision;
                SentRevision.TryGetValue(key, out revision);
                revision++;
                SentRevision[key] = revision;

                Publish(NetCodec.IdCaravanManifest, new CaravanManifest
                {
                    FactionId = factionId,
                    Label = label,
                    Revision = revision,
                    PawnCount = count,
                    Sha256 = "",
                    Bytes = 0,
                    Chunks = 0,
                    Kind = "presence",
                });
                Publish(NetCodec.IdCaravanManifestDone, new CaravanManifestDone
                {
                    FactionId = factionId,
                    Label = label,
                    Revision = revision,
                });
                RimLog.Message(Prefix + " caravan presence sent owner=" + factionId + " label=" + label +
                               " rev=" + revision + " pawns=" + count);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " caravan manifest build failed label=" + label + ": " + e.Message);
            }
        }

        private static bool CanPublish()
        {
            return Session.IsServer || (Session.IsClient && Session.HandshakeOk);
        }

        /// <summary>
        /// <paramref name="targetFactionId"/> &gt; 0：只发给这个派系（主机按 peer 单发）。
        /// 0：老口径，主机广播给所有连接。
        /// 客户端永远只发主机 —— 主机再按 targetFactionId 转给真正的收件人。
        /// </summary>
        internal static void Publish(byte id, object message, int targetFactionId = 0)
        {
            if (!CanPublish())
            {
                return;
            }
            NetManager net = Session.Net;
            if (Session.IsServer)
            {
                int local = FactionState.LocalFactionId();
                if (targetFactionId > 0 && targetFactionId != local)
                {
                    NetPeer target;
                    if (net == null || !PlayerFactionSync.TryGetPeerForFaction(targetFactionId, out target))
                    {
                        RimLog.Warning(Prefix + " caravan publish: no live peer for faction " +
                                       targetFactionId + " (message id " + id + " dropped)");
                        return;
                    }
                    net.Send(target, NetCodec.Pack(id, message), DeliveryMethod.ReliableOrdered);
                    return;
                }
                if (targetFactionId > 0)
                {
                    // 目标就是本机：广播会把它送给所有人，正是要避免的事。
                    RimLog.Message(Prefix + " caravan publish: message id " + id +
                                   " is addressed to this end, not re-sent");
                    return;
                }
                if (net != null)
                {
                    net.Broadcast(NetCodec.Pack(id, message));
                }
                return;
            }
            Session.SendToHost(id, message);
        }

        // ---- receive side ----------------------------------------------------------------

        internal static void HandleHeader(NetPeer peer, CaravanManifest header, byte[] payload)
        {
            if (header == null || string.IsNullOrEmpty(header.Label) || header.FactionId == 0)
            {
                return;
            }
            if (header.FactionId == FactionState.LocalFactionId())
            {
                return;
            }
            int routed = Relay(payload, Key(header.FactionId, header.Label), header.TargetFactionId, true, false);
            if (routed > 0 && routed != FactionState.LocalFactionId())
            {
                // 不是发给我的：只负责转发，不在这一端攒那 15 MB。
                return;
            }
            string kind = string.IsNullOrEmpty(header.Kind) ? "pawns" : header.Kind;
            bool presence = kind == "presence";
            int chunks = presence ? 0 : Math.Max(1, header.Chunks);
            if (!presence && (chunks > 4096 || header.Bytes <= 0 || header.Bytes > MaxPayloadBytes))
            {
                RimLog.Warning(Prefix + " caravan manifest rejected owner=" + header.FactionId +
                               " label=" + header.Label + " bytes=" + header.Bytes + " chunks=" + chunks);
                return;
            }
            string key = Key(header.FactionId, header.Label);
            int goneRev;
            if (LastGoneRevision.TryGetValue(key, out goneRev) && header.Revision <= goneRev)
            {
                RimLog.Message(Prefix + " caravan manifest ignored (terminated generation) owner=" + header.FactionId +
                               " label=" + header.Label + " rev=" + header.Revision + " water=" + goneRev);
                return;
            }
            LastGoneRevision.Remove(key);
            Partials[key] = new Incoming
            {
                Revision = header.Revision,
                Chunks = chunks,
                Bytes = header.Bytes,
                Sha = header.Sha256 ?? "",
                Kind = kind,
                Refs = header.Refs ?? "",
                Tile = header.Tile,
                Intent = header.Intent ?? "",
                TargetFactionId = header.TargetFactionId,
                Reason = header.Reason ?? "",
                PawnCount = header.PawnCount,
                Parts = new byte[Math.Max(1, chunks)][],
                Received = 0,
                StartedMs = NowMs(),
            };
            RimLog.Message(Prefix + " caravan manifest header owner=" + header.FactionId + " label=" + header.Label +
                           " rev=" + header.Revision + " pawns=" + header.PawnCount + " bytes=" + header.Bytes +
                           " chunks=" + chunks + " kind=" + Partials[key].Kind);
        }

        internal static void HandleChunk(NetPeer peer, CaravanManifestChunk chunk, byte[] payload)
        {
            if (chunk == null || string.IsNullOrEmpty(chunk.Label) || chunk.Data == null)
            {
                return;
            }
            if (chunk.FactionId == FactionState.LocalFactionId())
            {
                return;
            }
            string key = Key(chunk.FactionId, chunk.Label);
            int routed = Relay(payload, key, 0, false, false);
            if (routed > 0 && routed != FactionState.LocalFactionId())
            {
                return;
            }
            Incoming incoming;
            if (!Partials.TryGetValue(key, out incoming) || incoming.Revision != chunk.Revision || incoming.Retired)
            {
                return;
            }
            if (chunk.Index < 0 || chunk.Index >= incoming.Chunks || incoming.Parts[chunk.Index] != null)
            {
                return;
            }
            incoming.Parts[chunk.Index] = chunk.Data;
            incoming.Received++;
        }

        internal static void HandleDone(NetPeer peer, CaravanManifestDone done, byte[] payload)
        {
            if (done == null || string.IsNullOrEmpty(done.Label))
            {
                return;
            }
            if (done.FactionId == FactionState.LocalFactionId())
            {
                return;
            }
            string key = Key(done.FactionId, done.Label);
            int routedDone = Relay(payload, key, 0, false, true);
            if (routedDone > 0 && routedDone != FactionState.LocalFactionId())
            {
                return;
            }
            int goneRev;
            if (LastGoneRevision.TryGetValue(key, out goneRev) && done.Revision <= goneRev)
            {
                // A terminated generation was ignored at header time, so its Done is stray too.
                return;
            }
            Incoming incoming;
            if (!Partials.TryGetValue(key, out incoming) || incoming.Revision != done.Revision)
            {
                RimLog.Warning(Prefix + " caravan manifest done without header owner=" + done.FactionId +
                               " label=" + done.Label + " rev=" + done.Revision);
                return;
            }
            Partials.Remove(key);
            if (incoming.Retired)
            {
                RimLog.Message(Prefix + " caravan manifest ignored (terminated during transfer) owner=" +
                               done.FactionId + " label=" + done.Label + " rev=" + done.Revision);
                return;
            }
            if (incoming.Kind == "presence")
            {
                // Presence only: no payload, no sha, nothing to assemble. Bookkeeping is the point.
                Partials.Remove(key);
                Entries[key] = new Entry
                {
                    FactionId = done.FactionId,
                    Label = done.Label,
                    Revision = incoming.Revision,
                    LastHeardMs = NowMs(),
                    MirrorSeen = CaravanSync.IsMirrored(done.FactionId, done.Label),
                };
                RimLog.Message(Prefix + " caravan presence recv owner=" + done.FactionId + " label=" + done.Label +
                               " rev=" + incoming.Revision + " pawns=" + incoming.PawnCount +
                               " mirrorSeen=" + Entries[key].MirrorSeen);
                return;
            }
            if (incoming.Received != incoming.Chunks)
            {
                RimLog.Warning(Prefix + " caravan manifest incomplete owner=" + done.FactionId +
                               " label=" + done.Label + " got=" + incoming.Received + "/" + incoming.Chunks);
                return;
            }
            byte[] payloadBytes = new byte[incoming.Bytes];
            int offset = 0;
            for (int i = 0; i < incoming.Chunks; i++)
            {
                byte[] part = incoming.Parts[i];
                if (part == null || offset + part.Length > payloadBytes.Length)
                {
                    RimLog.Warning(Prefix + " caravan manifest bad chunk owner=" + done.FactionId +
                                   " label=" + done.Label + " index=" + i);
                    return;
                }
                Array.Copy(part, 0, payloadBytes, offset, part.Length);
                offset += part.Length;
            }
            string sha = ShaHex(payloadBytes);
            if (!string.IsNullOrEmpty(incoming.Sha) && sha != incoming.Sha)
            {
                RimLog.Warning(Prefix + " caravan manifest sha mismatch owner=" + done.FactionId +
                               " label=" + done.Label + " got=" + sha.Substring(0, 8) +
                               " want=" + incoming.Sha.Substring(0, Math.Min(8, incoming.Sha.Length)));
                return;
            }
            List<ManifestPawn> pawns;
            if (incoming.Kind == "map")
            {
                // Raw vanilla save fragment: hand the verified bytes over and stop here.
                // Deliberately no JSON, no PawnGenerator, no Map, no Current.Game access.
                MapTransfer.AcceptPayload(payloadBytes, done.FactionId, done.Label, incoming.Revision, sha, incoming.Refs, incoming.Tile);
                return;
            }
            if (incoming.Kind == "troops")
            {
                // Real pawns, spawned by whoever owns the target map. Same verified bytes.
                MapTransfer.AcceptTroops(payloadBytes, done.FactionId, done.Label, incoming.Revision, sha, incoming.Refs, incoming.Tile, incoming.Intent);
                return;
            }
            if (incoming.Kind == "return")
            {
                // 回程：图主端把走出去的几个人发回他们的派系主人，收件人在本地把他们组成远行队。
                MapTransfer.AcceptReturningTroops(payloadBytes, done.FactionId, done.Label, incoming.Revision,
                                                  incoming.Tile, incoming.Reason, incoming.TargetFactionId);
                return;
            }
            if (incoming.Kind == EscapeReturn.Kind)
            {
                // 跑回来的：人被俘之后自己越狱跑出图主的地图。收件这边先挂到世界层，两天后在
                // 自己殖民地图边缘的空地生成，不立刻出现。
                EscapeReturn.AcceptEscapedPawn(payloadBytes, done.FactionId, done.Label, incoming.Revision,
                                               incoming.TargetFactionId, incoming.Tile, incoming.Reason);
                return;
            }
            if (incoming.Kind == "ideo")
            {
                // A whole ideoligion (~90 KB) — too big for one packet, so it rides this pipe.
                IdeoSync.AcceptPayload(payloadBytes, done.FactionId, done.Label, incoming.Revision, sha);
                return;
            }
            try
            {
                pawns = JsonSerializer.Deserialize<List<ManifestPawn>>(payloadBytes, Json);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " caravan manifest parse failed owner=" + done.FactionId + ": " + e.Message);
                return;
            }
            if (pawns == null)
            {
                return;
            }
            Entry existing;
            if (Entries.TryGetValue(key, out existing) && existing.Revision > incoming.Revision)
            {
                RimLog.Message(Prefix + " caravan manifest ignored (older revision) owner=" + done.FactionId +
                               " label=" + done.Label + " rev=" + incoming.Revision +
                               " have=" + existing.Revision);
                return;
            }
            Entries[key] = new Entry
            {
                FactionId = done.FactionId,
                Label = done.Label,
                Revision = incoming.Revision,
                Pawns = pawns,
                LastHeardMs = NowMs(),
                // If the mirror already exists (manifest arrived after Route), the pair is complete
                // immediately. If not, Poll must NOT treat "no mirror yet" as a death.
                MirrorSeen = CaravanSync.IsMirrored(done.FactionId, done.Label),
            };
            RimLog.Message(Prefix + " caravan manifest recv owner=" + done.FactionId + " label=" + done.Label +
                           " rev=" + incoming.Revision + " pawns=" + pawns.Count + " bytes=" + payloadBytes.Length +
                           " sha=" + sha.Substring(0, 8) + " mirrorSeen=" + Entries[key].MirrorSeen);
        }

        /// <summary>
        /// 主机转发别人发给别人家的包（largest first: 一张完整的图）。
        /// key = 派系+label，靠它记住"这批包要转给谁" —— 头包里带着 TargetFactionId，
        /// 分块和结束包里没有，所以只能在这里记账。之前是无条件 Broadcast：谁都能收到别人家
        /// 那 15 MB 的地图，虽然会被忽略，带宽是实打实花掉了。
        /// </summary>
        private static readonly Dictionary<string, int> RelayTargets = new Dictionary<string, int>();

        private static int _relayUnknown;

        private static int Relay(byte[] payload, string key, int targetFactionId, bool isHeader, bool isDone)
        {
            // 返回值：这批包是发给哪个派系的（>0 定向，0 = 老口径广播，-1 = 不知道发给谁、已丢）。
            if (!Session.IsServer || payload == null)
            {
                return 0;
            }
            NetManager net = Session.Net;
            if (net == null)
            {
                return 0;
            }
            int target = 0;
            if (isHeader)
            {
                if (!string.IsNullOrEmpty(key))
                {
                    if (targetFactionId > 0)
                    {
                        RelayTargets[key] = targetFactionId;
                    }
                    else
                    {
                        RelayTargets.Remove(key);
                    }
                }
                target = targetFactionId;
            }
            else
            {
                if (string.IsNullOrEmpty(key) || !RelayTargets.TryGetValue(key, out target))
                {
                    // 没有头包就没有收件人。这里宁可不发也不广播：广播等于把它又变成"所有人都收"。
                    _relayUnknown++;
                    if (_relayUnknown % 200 == 1)
                    {
                        RimLog.Warning(Prefix + " caravan relay: no target on record for " + key +
                                       " (dropped " + _relayUnknown + " packet(s) so far)");
                    }
                    return -1;
                }
            }
            if (isDone && !string.IsNullOrEmpty(key))
            {
                RelayTargets.Remove(key);
            }
            int local = FactionState.LocalFactionId();
            if (target > 0)
            {
                if (target == local)
                {
                    // 收件人就是本机，本地处理已经发生，不用再发。
                    return target;
                }
                NetPeer peer;
                if (!PlayerFactionSync.TryGetPeerForFaction(target, out peer))
                {
                    RimLog.Warning(Prefix + " caravan relay: faction " + target + " has no live peer, dropped");
                    return target;
                }
                net.Send(peer, payload, DeliveryMethod.ReliableOrdered);
                return target;
            }
            net.Broadcast(payload);
            return 0;
        }

        // ---- explicit end-of-life --------------------------------------------------------

        /// <summary>
        /// Authoritative "this caravan is gone". Called from every place that removes a mirror
        /// (Arrive / Drop / relanding) and by the owner when it publishes Arrive. Idempotent.
        ///
        /// This is the fix for the ordering race: the manifest is published at the TOP of
        /// TrackOwned, but the receiving end only builds the mirror later, from IdCaravanRoute.
        /// Deleting a manifest because "the mirror is not in Mirrors right now" silently dropped
        /// freshly received rosters (and the owner would not resend: its signature was unchanged).
        /// Lifetime is now driven by explicit termination events, not by a snapshot of the mirror
        /// table. The Poll cleanup below stays as a backstop, not as the primary rule.
        /// </summary>
        internal static void NotifyCaravanGone(int factionId, string label, string reason)
        {
            if (factionId == 0 || string.IsNullOrEmpty(label))
            {
                return;
            }
            string key = Key(factionId, label);

            // Highest revision this key has reached. Any packet at or below it belongs to the dead
            // generation: late chunks / Done that arrive after Arrive must not resurrect the roster.
            int water = 0;
            Entry e;
            if (Entries.TryGetValue(key, out e))
            {
                water = Math.Max(water, e.Revision);
            }
            Incoming inc;
            if (Partials.TryGetValue(key, out inc))
            {
                water = Math.Max(water, inc.Revision);
                inc.Retired = true;
            }
            int sentRev;
            if (SentRevision.TryGetValue(key, out sentRev))
            {
                water = Math.Max(water, sentRev);
            }
            int prev;
            if (LastGoneRevision.TryGetValue(key, out prev))
            {
                water = Math.Max(water, prev);
            }
            if (water > 0)
            {
                LastGoneRevision[key] = water;
            }

            bool had = Entries.Remove(key);
            // Owner side only: allow an identical roster to be published again if a same-named
            // caravan is formed later. SentRevision is deliberately KEPT so the new generation gets
            // a revision ABOVE the water mark and is accepted instead of being treated as stray.
            SentSignature.Remove(key);

            RimLog.Message(Prefix + " caravan manifest terminated owner=" + factionId + " label=" + label +
                           " reason=" + reason + " hadManifest=" + had + " water=" + water);
        }

        /// <summary>
        /// A player (re)connected. Their SentRevision restarts at 1 after Shutdown, while the host
        /// and the other clients keep their tables. Without this, a stale termination water mark
        /// would reject the new generation's manifest as "already terminated". ReliableOrdered
        /// sequencing is per-connection, so no packet from the old connection can arrive now and
        /// dropping the water mark is safe. Entries / Partials are deliberately left intact: the
        /// caravan itself still exists and will be re-anchored.
        /// </summary>
        internal static void OnPeerBack(int factionId)
        {
            if (factionId == 0)
            {
                return;
            }
            string prefix = factionId.ToString() + "|";
            List<string> dead = null;
            foreach (KeyValuePair<string, int> kv in LastGoneRevision)
            {
                if (kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    if (dead == null)
                    {
                        dead = new List<string>();
                    }
                    dead.Add(kv.Key);
                }
            }
            if (dead == null)
            {
                return;
            }
            for (int i = 0; i < dead.Count; i++)
            {
                LastGoneRevision.Remove(dead[i]);
            }
            RimLog.Message(Prefix + " caravan manifest water marks cleared on peer back fid=" + factionId +
                           " count=" + dead.Count);
        }

        // ---- frame driver / queries ------------------------------------------------------

        /// <summary>
        /// Backstop only. The primary removal path is NotifyCaravanGone (explicit termination).
        /// Here a manifest is dropped ONLY when it was already paired with a mirror and that mirror
        /// has since disappeared, i.e. a termination event was missed. A manifest that has not yet
        /// been paired is KEPT: that is the normal "manifest arrived before its Route" window, not
        /// a death. Partial transfers that stalled are still reclaimed on their own timeout.
        /// </summary>
        public static void Poll()
        {
            if (Entries.Count > 0)
            {
                long now = NowMs();
                List<string> gone = null;
                foreach (KeyValuePair<string, Entry> kv in Entries)
                {
                    Entry e = kv.Value;
                    if (CaravanSync.IsMirrored(e.FactionId, e.Label))
                    {
                        // Pair established (possibly several frames after the manifest landed).
                        // From now on, a missing mirror is a real termination, not "Route in flight".
                        if (!e.MirrorSeen)
                        {
                            e.MirrorSeen = true;
                            RimLog.Message(Prefix + " caravan manifest paired owner=" + e.FactionId +
                                           " label=" + e.Label + " rev=" + e.Revision);
                        }
                        continue;
                    }
                    if (e.MirrorSeen)
                    {
                        // Was paired, mirror is gone: the Arrive/Drop event did not reach us.
                        // Drop it here rather than leak a stale roster forever.
                        if (gone == null)
                        {
                            gone = new List<string>();
                        }
                        gone.Add(kv.Key);
                        continue;
                    }
                    if (!e.WaitingLogged)
                    {
                        e.WaitingLogged = true;
                        RimLog.Message(Prefix + " caravan manifest awaiting mirror owner=" + e.FactionId +
                                       " label=" + e.Label + " rev=" + e.Revision + " kept=true");
                    }
                    // Orphan guard, NOT a caravan lifetime timer: only a manifest that never paired
                    // with ANY mirror. Its owner vanished between publishing the roster and sending
                    // the Route, and no termination event ever arrived. 60s cannot hit a live
                    // caravan (a Route is a single reliable packet).
                    if (now - e.LastHeardMs > OrphanGraceMs)
                    {
                        if (gone == null)
                        {
                            gone = new List<string>();
                        }
                        gone.Add(kv.Key);
                    }
                }
                if (gone != null)
                {
                    for (int i = 0; i < gone.Count; i++)
                    {
                        Entry e;
                        if (!Entries.TryGetValue(gone[i], out e))
                        {
                            continue;
                        }
                        Entries.Remove(gone[i]);
                        RimLog.Message(Prefix + " caravan manifest dropped owner=" + e.FactionId +
                                       " label=" + e.Label + " pawns=" + e.Pawns.Count +
                                       " why=" + (e.MirrorSeen ? "mirror-gone" : "never-paired-orphan"));
                    }
                }
            }
            if (Partials.Count > 0)
            {
                long now = NowMs();
                List<string> stale = null;
                foreach (KeyValuePair<string, Incoming> kv in Partials)
                {
                    if (now - kv.Value.StartedMs > IncomingTimeoutMs)
                    {
                        if (stale == null)
                        {
                            stale = new List<string>();
                        }
                        stale.Add(kv.Key);
                    }
                }
                if (stale != null)
                {
                    for (int i = 0; i < stale.Count; i++)
                    {
                        Partials.Remove(stale[i]);
                        RimLog.Warning(Prefix + " caravan manifest partial timed out key=" + stale[i]);
                    }
                }
            }
        }

        public static void Reset()
        {
            Entries.Clear();
            Partials.Clear();
            SentSignature.Clear();
            SentRevision.Clear();
            LastGoneRevision.Clear();
        }


        internal static string ShaHex(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }
    }
}
