using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using LiteNetLib;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// T3: host snapshots its .rws, gzips it and streams fixed-size chunks; the client
    /// reassembles, verifies, writes the save and loads it through LongEventHandler.
    /// All scheduling runs on the main thread from <see cref="Poll"/>; only the load
    /// callback sets a flag that Poll picks up.
    ///
    /// M3: every peer gets its own <see cref="Transfer"/>; the host snapshot is taken once and
    /// shared, so a second client cannot reset the first one's chunk progress.
    /// </summary>
    internal static class WorldSync
    {
        public const int ChunkBytes = 32 * 1024;
        public const int WindowChunks = 16;
        public const int ResendMs = 5000;
        public const int StallMs = 30000;
        public const int MaxGzipBytes = 64 * 1024 * 1024;
        /// <summary>Loading a 400+ mod save takes seconds to minutes; fail instead of hanging forever.</summary>
        public const int LoadTimeoutMs = 180000;

        /// <summary>One world transfer: host send progress or client receive/load progress.</summary>
        private sealed class Transfer
        {
            public NetPeer Peer;

            // Host side.
            public int Next;
            public int Acked;
            public long LastSendMs;
            public long LastAckMs;
            public bool Active;
            // The snapshot this transfer streams. Pinned per transfer: rebuilding the shared
            // snapshot (a later joiner invalidates it) must not blank an upload already in flight.
            public byte[] SnapGzip;

            // Client side.
            public byte[] GzipBuf;
            public bool[] Got;
            public int GotCount;
            public int AckIdx;
            public int Chunks;
            public int RawExpected;
            public long GzipExpected;
            public string ShaExpected = "";
            public string SavePath;
            public long LastAckSentMs;
            public long LoadStartMs;
            /// <summary>Ticks spent waiting for the queued load long event to actually finish.</summary>
            public int LoadWaitTicks;
            public bool Loading;
            public bool LoadDone;
            public string LoadError;
            public int LoadedMaps;
            public string ExpectSeed = "";
            public string ExpectWorldHash = "";
            public int ExpectMaps;
            public int ExpectFactions;
            public int ExpectObjects;
            public int ExpectPawns;
        }

        // Host snapshot, taken once and shared by all transfers.
        private static byte[] _snapGzip;
        private static string _snapSha = "";
        private static int _snapRawBytes;
        private static string _manifestSeed = "";
        private static string _manifestWorldHash = "";
        private static int _manifestMaps;
        private static int _manifestFactions;
        private static int _manifestObjects;
        private static int _manifestPawns;

        private static readonly Dictionary<NetPeer, Transfer> _hostTransfers = new Dictionary<NetPeer, Transfer>();
        private static Transfer _client;

        private static long NowMs
        {
            get { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
        }

        public static void Reset()
        {
            _hostTransfers.Clear();
            _client = null;
            _snapGzip = null;
            _snapSha = "";
            _snapRawBytes = 0;
        }

        /// <summary>Host side: drop the cached world snapshot so the next joiner sees the current factions/settlements.</summary>
        internal static void InvalidateSnapshot(string why)
        {
            if (_snapGzip == null)
            {
                return;
            }
            _snapGzip = null;
            _snapSha = "";
            _snapRawBytes = 0;
            RimLog.Message(Bootstrap.Prefix + " world snapshot invalidated (" + why + "); next joiner gets a fresh one");
        }

        // ---------------- host ----------------

        public static void OnWorldRequest(NetPeer peer)
        {
            if (!Session.IsServer || peer == null)
            {
                return;
            }
            if (!EnsureSnapshot(peer))
            {
                return;
            }
            var t = new Transfer
            {
                Peer = peer,
                Active = true,
                Next = 0,
                Acked = 0,
                LastAckMs = NowMs,
                LastSendMs = NowMs,
                SnapGzip = _snapGzip,
            };
            _hostTransfers[peer] = t;
            byte[] snap = t.SnapGzip;
            int chunks = (snap.Length + ChunkBytes - 1) / ChunkBytes;
            var start = new WorldDataStart
            {
                Ok = true,
                TotalBytes = _snapRawBytes,
                GzipBytes = snap.Length,
                Sha256 = _snapSha,
                ChunkBytes = ChunkBytes,
                ChunkCount = chunks,
                Seed = _manifestSeed,
                WorldHash = _manifestWorldHash,
                MapCount = _manifestMaps,
                FactionCount = _manifestFactions,
                ObjectsCount = _manifestObjects,
                PawnsCount = _manifestPawns,
            };
            Send(peer, NetCodec.IdWorldDataStart, start);
            RimLog.Message(Bootstrap.Prefix + " world upload start bytes=" + _snapRawBytes + " gzip=" + snap.Length +
                           " chunks=" + chunks + " sha=" + _snapSha + " peer=" + peer.Address + ":" + peer.Port);
        }

        private static bool EnsureSnapshot(NetPeer peer)
        {
            if (_snapGzip != null)
            {
                return true;
            }
            try
            {
                if (Find.World == null || Find.World.info == null)
                {
                    Send(peer, NetCodec.IdWorldDataStart, new WorldDataStart { Ok = false, Reason = "world" });
                    RimLog.Warning(Bootstrap.Prefix + " world request rejected code=world reason=host has no world (still in menu?)");
                    return false;
                }
                long t0 = NowMs;
                // SaveGame(name) already runs the name through GenFilePaths.FilePathForSavedGame(name);
                // passing a full path double-prepends the saves folder. Keep a plain name here.
                const string snapshotName = "PeaceOrWar-snapshot";
                string path = GenFilePaths.FilePathForSavedGame(snapshotName);
                GameDataSaveLoader.SaveGame(snapshotName);
                byte[] raw = File.ReadAllBytes(path);
                // The save can come back with a whole map missing: Scribe_Deep.Look catches an
                // exception thrown inside Map.ExposeData, logs it, and carries on with that map
                // absent (2026-12-03 01:22:50, "Collection was modified; enumeration operation may
                // not execute", followed by "Thing_Human1984 is referenced but is not deep-saved").
                // That does not damage the world snapshot, because StripMaps deletes the maps node
                // anyway — but the same thing during a normal save would silently drop a colony, so
                // it gets reported instead of hidden.
                RimLog.Message(Bootstrap.Prefix + " world snapshot map check: " + DescribeSavedMaps(raw));
                // M3: world-only snapshot. Strip <game><maps> so the client never receives
                // the host's colony maps; client then lands via the vanilla landing flow.
                raw = StripMaps(raw);
                if (!LooksLikeWorldSnapshot(raw))
                {
                    RimLog.Error(Bootstrap.Prefix + " world snapshot REJECTED: the stripped file is not a " +
                                 "usable world snapshot — nothing was sent");
                    Send(peer, NetCodec.IdWorldDataStart, new WorldDataStart { Ok = false, Reason = "snapshot invalid" });
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception e)
                    {
                        RimLog.Warning(Bootstrap.Prefix + " could not delete bad snapshot: " + e.Message);
                    }
                    return false;
                }
                _snapRawBytes = raw.Length;
                _snapGzip = Gzip(raw);
                _snapSha = Sha256Hex(_snapGzip);
                _manifestSeed = Find.World.info.seedString ?? "";
                // World-only snapshot: expect the client to load with zero maps.
                _manifestMaps = 0;
                _manifestFactions = Find.FactionManager == null ? 0 : Find.FactionManager.AllFactionsListForReading.Count;
                if (!Session.GetCounts(out _manifestObjects, out _, out _))
                {
                    // A failed count used to read as 0 and then "verify" against 0; fail here.
                    RimLog.Error(Bootstrap.Prefix + " world snapshot failed: counts unavailable");
                    Send(peer, NetCodec.IdWorldDataStart, new WorldDataStart { Ok = false, Reason = "counts unavailable" });
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception e)
                    {
                        RimLog.Warning(Bootstrap.Prefix + " could not delete failed snapshot: " + e.Message);
                    }
                    return false;
                }
                // No maps in the snapshot -> the client has no pawns until it lands.
                _manifestPawns = 0;
                Session.RefreshWorldInfo();
                _manifestWorldHash = Session.ComputeWorldHash();
                long ms = NowMs - t0;
                RimLog.Message(Bootstrap.Prefix + " world snapshot bytes=" + _snapRawBytes + " gzip=" + _snapGzip.Length + " ms=" + ms +
                               " maps=" + _manifestMaps + " factions=" + _manifestFactions +
                               " objects=" + _manifestObjects + " pawns=" + _manifestPawns);
                RimLog.Message(Bootstrap.Prefix + " world manifest seed=" + _manifestSeed + " worldHash=" + _manifestWorldHash +
                               " maps=" + _manifestMaps + " factions=" + _manifestFactions +
                               " objects=" + _manifestObjects + " pawns=" + _manifestPawns);
                try
                {
                    File.Delete(path);
                }
                catch (Exception e)
                {
                    RimLog.Warning(Bootstrap.Prefix + " could not delete snapshot after reading: " + e.Message);
                }
                return true;
            }
            catch (Exception e)
            {
                _snapGzip = null;
                RimLog.Error(Bootstrap.Prefix + " world snapshot failed: " + e);
                Send(peer, NetCodec.IdWorldDataStart, new WorldDataStart { Ok = false, Reason = "snapshot failed" });
                return false;
            }
        }

        public static void OnAck(NetPeer peer, WorldDataAck ack)
        {
            Transfer t;
            if (peer == null || ack == null || !_hostTransfers.TryGetValue(peer, out t) || !t.Active)
            {
                return;
            }
            int next = ack.NextIndex;
            if (next < 0)
            {
                next = 0;
            }
            int chunks = ChunkCountOf(t);
            if (next > chunks)
            {
                next = chunks;
            }
            if (next > t.Acked)
            {
                t.Acked = next;
                t.LastAckMs = NowMs;
            }
            if (t.Acked > t.Next)
            {
                t.Next = t.Acked;
            }
        }

        private static int ChunkCountOf(Transfer t)
        {
            return t.SnapGzip == null ? 0 : (t.SnapGzip.Length + ChunkBytes - 1) / ChunkBytes;
        }

        /// <summary>True once this client has received, verified and loaded the host snapshot.</summary>
        public static bool ClientLoaded
        {
            get { return _client != null && _client.LoadDone && _client.LoadError == null; }
        }

        /// <summary>Called once per main-thread tick by Session.Poll.</summary>
        public static void Poll()
        {
            long now = NowMs;
            if (Session.IsServer)
            {
                List<NetPeer> done = null;
                foreach (var kv in _hostTransfers)
                {
                    Transfer t = kv.Value;
                    if (!t.Active)
                    {
                        continue;
                    }
                    int chunks = ChunkCountOf(t);
                    if (t.Acked >= chunks)
                    {
                        t.Active = false;
                        RimLog.Message(Bootstrap.Prefix + " world upload complete chunks=" + chunks +
                                       " peer=" + t.Peer.Address + ":" + t.Peer.Port);
                        (done = done ?? new List<NetPeer>()).Add(kv.Key);
                        continue;
                    }
                    if (now - t.LastAckMs > StallMs)
                    {
                        t.Active = false;
                        RimLog.Warning(Bootstrap.Prefix + " world upload stalled, aborted peer=" + t.Peer.Address + ":" + t.Peer.Port +
                                       " acked=" + t.Acked + "/" + chunks);
                        (done = done ?? new List<NetPeer>()).Add(kv.Key);
                        continue;
                    }
                    if (now - t.LastSendMs >= ResendMs && t.Acked < chunks)
                    {
                        t.Next = t.Acked;
                        t.LastSendMs = now;
                    }
                    while (t.Next < chunks && t.Next - t.Acked < WindowChunks)
                    {
                        SendChunk(t, t.Next);
                        t.Next++;
                    }
                }
                if (done != null)
                {
                    foreach (NetPeer p in done)
                    {
                        _hostTransfers.Remove(p);
                    }
                }
            }

            Transfer c = _client;
            if (c == null || !c.Loading || c.LoadDone)
            {
                return;
            }

            // The queued "Play" long event flips ProgramState before its map init work is
            // finished, so "Playing" alone does not mean the load is done. Wait for the
            // long event queue to drain, then verify once and let failures fail.
            bool loadFinished = Current.ProgramState == ProgramState.Playing && !LongEventHandler.AnyEventNowOrWaiting;
            if (loadFinished)
            {
                VerifyLoaded(c);
            }
            else
            {
                if (LongEventHandler.AnyEventNowOrWaiting)
                {
                    c.LoadWaitTicks++;
                }
                if (now - c.LoadStartMs > LoadTimeoutMs)
                {
                    // A failed long event never calls back; without this the client would sit in
                    // "loading" forever and the host would never learn the transfer failed.
                    c.LoadError = "load timeout after " + (now - c.LoadStartMs) + "ms (longEvent=" +
                                  LongEventHandler.AnyEventNowOrWaiting + " state=" + Current.ProgramState + ")";
                    c.LoadDone = true;
                    FinishLoad(c);
                }
            }
        }

        private static void FinishLoad(Transfer c)
        {
            bool ok = c.LoadError == null;
            var done = new WorldDataDone
            {
                Ok = ok,
                Reason = ok ? "" : c.LoadError,
                LoadMs = NowMs - c.LoadStartMs,
                MapCount = c.LoadedMaps,
            };
            if (ok)
            {
                RimLog.Message(Bootstrap.Prefix + " world loaded maps=" + done.MapCount + " ms=" + done.LoadMs);
            }
            else
            {
                RimLog.Error(Bootstrap.Prefix + " world load failed: " + done.Reason);
            }
            Send(Session.HostPeer, NetCodec.IdWorldDataDone, done);
            c.Loading = false;
            if (ok)
            {
                try
                {
                    if (c.SavePath != null && File.Exists(c.SavePath))
                    {
                        File.Delete(c.SavePath);
                        RimLog.Message(Bootstrap.Prefix + " world received file deleted");
                    }
                }
                catch (Exception e)
                {
                    RimLog.Warning(Bootstrap.Prefix + " could not delete received save: " + e.Message);
                }
            }
        }

        /// <summary>
        /// Called once the long event queue has drained after the queued load. Compares the
        /// loaded world against the manifest captured from the host's snapshot: seed, map count,
        /// faction count, world hash and object count all have to match. Any mismatch fails the
        /// transfer; any mismatch fails immediately (no waiting window, no retry).
        /// </summary>
        private static void VerifyLoaded(Transfer c)
        {
            int maps = Find.Maps == null ? 0 : Find.Maps.Count;
            int factions = Find.FactionManager == null ? 0 : Find.FactionManager.AllFactionsListForReading.Count;
            string seed = (Find.World != null && Find.World.info != null) ? (Find.World.info.seedString ?? "") : "";
            string hash = Session.ComputeWorldHash();
            int objects;
            int pawns;
            bool countsOk = Session.GetCounts(out objects, out _, out pawns);
            // World objects are part of the save itself, so they must match exactly.
            // Pawn count is not: entering a loaded map lets the game spawn wandering animals,
            // and the host keeps simulating while the client downloads, so allow a small margin.
            const int PawnTolerance = 20;
            bool ok = countsOk && seed == c.ExpectSeed && maps == c.ExpectMaps && factions == c.ExpectFactions &&
                      hash == c.ExpectWorldHash &&
                      objects == c.ExpectObjects &&
                      Math.Abs(pawns - c.ExpectPawns) <= PawnTolerance;
            c.LoadedMaps = maps;
            if (!ok)
            {
                c.LoadError = "identity mismatch countsOk=" + countsOk +
                              " seed=" + seed + " (expected " + c.ExpectSeed + ") maps=" + maps +
                              " (expected " + c.ExpectMaps + ") factions=" + factions + " (expected " + c.ExpectFactions + ")" +
                              " worldHash=" + hash + " (expected " + c.ExpectWorldHash + ")" +
                              " objects=" + objects + " (expected " + c.ExpectObjects + ")" +
                              " pawns=" + pawns + " (expected " + c.ExpectPawns + ")";
            }
            RimLog.Message(Bootstrap.Prefix + " world verified ok=" + ok + " seed=" + seed + " maps=" + maps +
                           " factions=" + factions + " worldHash=" + hash +
                           " objects=" + objects + " (expected " + c.ExpectObjects + ")" +
                           " pawns=" + pawns + " (expected " + c.ExpectPawns + ")" +
                           " loadWaitTicks=" + c.LoadWaitTicks);
            if (ok)
            {
                PlayerFactionSync.Adopt();
            }
            c.LoadDone = true;
            FinishLoad(c);
        }

        private static void SendChunk(Transfer t, int index)
        {
            byte[] snap = t.SnapGzip;
            int offset = index * ChunkBytes;
            int len = Math.Min(ChunkBytes, snap.Length - offset);
            byte[] slice = new byte[len];
            Buffer.BlockCopy(snap, offset, slice, 0, len);
            Send(t.Peer, NetCodec.IdWorldDataChunk, new WorldDataChunk { Index = index, Data = slice });
        }

        public static void OnDisconnected(NetPeer peer)
        {
            if (peer == null)
            {
                return;
            }
            _hostTransfers.Remove(peer);
            if (_client != null && _client.Peer == peer)
            {
                _client = null;
            }
        }

        // ---------------- client ----------------

        public static void OnStart(NetPeer peer, WorldDataStart start)
        {
            if (!Session.IsClient)
            {
                return;
            }
            var c = new Transfer { Peer = peer };
            _client = c;
            if (start == null || !start.Ok)
            {
                RimLog.Error(Bootstrap.Prefix + " world download rejected: " + (start == null ? "null" : start.Reason));
                return;
            }
            if (start.GzipBytes <= 0 || start.GzipBytes > MaxGzipBytes || start.ChunkCount <= 0 || start.ChunkCount > 100000 || start.ChunkBytes <= 0 || start.ChunkBytes > ChunkBytes)
            {
                RimLog.Error(Bootstrap.Prefix + " world download header invalid gzip=" + start.GzipBytes + " chunks=" + start.ChunkCount);
                return;
            }
            c.RawExpected = (int)start.TotalBytes;
            c.GzipExpected = start.GzipBytes;
            c.Chunks = start.ChunkCount;
            c.ShaExpected = start.Sha256 ?? "";
            c.ExpectSeed = start.Seed ?? "";
            c.ExpectWorldHash = start.WorldHash ?? "";
            c.ExpectMaps = start.MapCount;
            c.ExpectFactions = start.FactionCount;
            c.ExpectObjects = start.ObjectsCount;
            c.ExpectPawns = start.PawnsCount;
            c.GzipBuf = new byte[start.GzipBytes];
            c.Got = new bool[start.ChunkCount];
            RimLog.Message(Bootstrap.Prefix + " world download start bytes=" + c.RawExpected + " gzip=" + c.GzipExpected + " chunks=" + c.Chunks);
            DownloadWait.Begin("\u6b63\u5728\u540c\u6b65\u4e16\u754c\uff08\u7ea6 12MB\uff09\uff0c\u8bf7\u7a0d\u5019\u2026");
        }

        public static void OnChunk(WorldDataChunk chunk)
        {
            Transfer c = _client;
            if (c == null || chunk == null || c.GzipBuf == null || c.Got == null)
            {
                return;
            }
            int index = chunk.Index;
            if (index < 0 || index >= c.Chunks || chunk.Data == null)
            {
                return;
            }
            int offset = index * ChunkBytes;
            if (offset + chunk.Data.Length > c.GzipBuf.Length)
            {
                return;
            }
            Buffer.BlockCopy(chunk.Data, 0, c.GzipBuf, offset, chunk.Data.Length);
            if (!c.Got[index])
            {
                c.Got[index] = true;
                c.GotCount++;
                DownloadWait.Progress(c.GotCount, c.Chunks);
            }
            while (c.AckIdx < c.Chunks && c.Got[c.AckIdx])
            {
                c.AckIdx++;
            }
            if (c.GotCount == c.Chunks)
            {
                CompleteDownload(c);
            }
            else if (NowMs - c.LastAckSentMs > 250 || c.GotCount % WindowChunks == 0)
            {
                c.LastAckSentMs = NowMs;
                SendAck(c);
            }
        }

        private static void SendAck(Transfer c)
        {
            Send(Session.HostPeer, NetCodec.IdWorldDataAck, new WorldDataAck { NextIndex = c.AckIdx });
        }

        private static void CompleteDownload(Transfer c)
        {
            if (c.Loading)
            {
                return;
            }
            try
            {
                string actualSha = Sha256Hex(c.GzipBuf);
                if (!string.Equals(actualSha, c.ShaExpected, StringComparison.OrdinalIgnoreCase))
                {
                    RimLog.Error(Bootstrap.Prefix + " world download sha mismatch expected=" + c.ShaExpected + " actual=" + actualSha);
                    Send(Session.HostPeer, NetCodec.IdWorldDataDone, new WorldDataDone { Ok = false, Reason = "sha mismatch" });
                    DownloadWait.Finish();
                    return;
                }
                byte[] raw = Gunzip(c.GzipBuf);
                if (raw.Length != c.RawExpected)
                {
                    RimLog.Error(Bootstrap.Prefix + " world download size mismatch expected=" + c.RawExpected + " actual=" + raw.Length);
                    Send(Session.HostPeer, NetCodec.IdWorldDataDone, new WorldDataDone { Ok = false, Reason = "size mismatch" });
                    DownloadWait.Finish();
                    return;
                }
                c.SavePath = Path.Combine(GenFilePaths.SavedGamesFolderPath, "PeaceOrWar-received.rws");
                File.WriteAllBytes(c.SavePath, raw);
                RimLog.Message(Bootstrap.Prefix + " world download 100% bytes=" + raw.Length + " file=" + c.SavePath);
                // Tell the host the window is fully acked before we go quiet during the load.
                Send(Session.HostPeer, NetCodec.IdWorldDataAck, new WorldDataAck { NextIndex = c.Chunks });
                c.AckIdx = c.Chunks;
                c.GzipBuf = null;
                c.Got = null;
                c.LoadStartMs = NowMs;
                c.LoadWaitTicks = 0;
                c.Loading = true;
                c.LoadDone = false;
                c.LoadError = null;
                DownloadWait.SetTitle("\u4e16\u754c\u5df2\u4e0b\u8f7d\uff0c\u6b63\u5728\u8f7d\u5165\u2026");
                QueueLoad(c, "PeaceOrWar-received");
            }
            catch (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " world download failed: " + e);
                DownloadWait.Finish();
                Send(Session.HostPeer, NetCodec.IdWorldDataDone, new WorldDataDone { Ok = false, Reason = e.Message });
            }
        }

        private static void QueueLoad(Transfer c, string saveName)
        {
            // CheckVersionAndLoadGame parks a version/mods mismatch dialog and never loads in a
            // headless run; LoadGame itself queues the vanilla "Play" long event and switches scene.
            try
            {
                RimLog.Message(Bootstrap.Prefix + " world load queued name=" + saveName);
                DownloadWait.Finish();
                // A new world is replacing this client's game: the reconnect save lookup must run
                // again afterwards, otherwise a second reconnect silently goes through landing.
                SaveResume.ArmForReconnect("world-load");
                GameDataSaveLoader.LoadGame(saveName);
            }
            catch (Exception e)
            {
                c.LoadError = e.GetType().Name + ": " + e.Message;
                c.LoadDone = true;
                FinishLoad(c);
            }
        }

        public static void OnDone(WorldDataDone done)
        {
            if (done != null && done.Ok)
            {
                RimLog.Message(Bootstrap.Prefix + " world transfer acknowledged loadMs=" + done.LoadMs + " maps=" + done.MapCount);
            }
            else if (done != null)
            {
                RimLog.Warning(Bootstrap.Prefix + " world transfer reported failure: " + done.Reason);
            }
        }

        // ---------------- helpers ----------------

        private static void Send<T>(NetPeer peer, byte id, T message)
        {
            if (peer == null)
            {
                return;
            }
            byte[] packet = NetCodec.Pack(id, message);
            NetManager net = Session.Net;
            if (net != null)
            {
                net.Send(peer, packet, DeliveryMethod.ReliableOrdered);
            }
        }

        /// <summary>Read the .rws XML, remove every &lt;maps&gt; node, re-serialize.</summary>
        /// <summary>Save files may come back gzipped; StripMaps and both checks below need plain XML.</summary>
        private static byte[] DecompressIfGzip(byte[] raw)
        {
            if (raw == null || raw.Length <= 2 || raw[0] != 0x1F || raw[1] != 0x8B)
            {
                return raw;
            }
            using (var input = new MemoryStream(raw))
            using (var gz = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                gz.CopyTo(output);
                return output.ToArray();
            }
        }

        /// <summary>
        /// How many maps actually made it into the save versus how many the game thinks it has.
        /// A mismatch means one Map.ExposeData threw and was skipped — the pawns on it are then
        /// referenced by the world but never written down.
        /// </summary>
        private static string DescribeSavedMaps(byte[] raw)
        {
            try
            {
                var doc = new XmlDocument();
                using (var ms = new MemoryStream(DecompressIfGzip(raw)))
                {
                    doc.Load(ms);
                }
                XmlNode maps = doc.SelectSingleNode("/savegame/game/maps");
                int saved = 0;
                int withThings = 0;
                if (maps != null)
                {
                    foreach (XmlNode node in maps.ChildNodes)
                    {
                        if (node.NodeType != XmlNodeType.Element)
                        {
                            continue;
                        }
                        saved++;
                        if (node.SelectSingleNode("things") != null)
                        {
                            withThings++;
                        }
                    }
                }
                int live = Current.Game != null ? Current.Game.Maps.Count : -1;
                // Mirrors are left out of the save on purpose (GameDataSaveLoader.SaveGame is
                // patched for exactly that), so they must not count towards the expected total.
                // Without this the check reported "a map was skipped" on every single snapshot,
                // which would have buried the real case.
                int mirrors = MapMirror.MirrorCount;
                int expected = live >= 0 ? Math.Max(0, live - mirrors) : -1;
                string note = "mapsSaved=" + saved + " withThings=" + withThings +
                              " live=" + live + " mirrors=" + mirrors;
                if (expected >= 0 && saved != expected)
                {
                    note += " MISMATCH (a map was skipped during saving)";
                }
                return note;
            }
            catch (Exception e)
            {
                return "unreadable: " + e.Message;
            }
        }

        /// <summary>Is what we are about to ship actually a loadable world with no maps?</summary>
        private static bool LooksLikeWorldSnapshot(byte[] raw)
        {
            try
            {
                var doc = new XmlDocument();
                using (var ms = new MemoryStream(DecompressIfGzip(raw)))
                {
                    doc.Load(ms);
                }
                return doc.SelectSingleNode("/savegame/game") != null
                       && doc.SelectSingleNode("/savegame/game/world") != null;
            }
            catch
            {
                return false;
            }
        }

        private static byte[] StripMaps(byte[] raw)
        {
            byte[] xml = raw;
            if (raw.Length > 2 && raw[0] == 0x1F && raw[1] == 0x8B)
            {
                using (var input = new MemoryStream(raw))
                using (var gz = new GZipStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    gz.CopyTo(output);
                    xml = output.ToArray();
                }
            }

            var doc = new XmlDocument();
            using (var ms = new MemoryStream(xml))
            {
                doc.Load(ms);
            }

            XmlNode maps = doc.SelectSingleNode("/savegame/game/maps");
            if (maps != null)
            {
                maps.RemoveAll();
            }

            // Maps are stripped, so the saved "current map" index points at nothing; vanilla
            // Game.LoadGame then logs "Current map index out of bounds after loading." and resets
            // it anyway. Write -1 up front so the client log stays clean.
            XmlNode cur = doc.SelectSingleNode("/savegame/game/currentMapIndex");
            if (cur != null)
            {
                cur.InnerText = "-1";
            }

            using (var outMs = new MemoryStream())
            {
                doc.Save(outMs);
                return outMs.ToArray();
            }
        }

        private static byte[] Gzip(byte[] data)
        {
            using (var ms = new MemoryStream())
            {
                using (var gz = new GZipStream(ms, CompressionLevel.Optimal, true))
                {
                    gz.Write(data, 0, data.Length);
                }
                return ms.ToArray();
            }
        }

        private static byte[] Gunzip(byte[] data)
        {
            using (var input = new MemoryStream(data))
            using (var gz = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                gz.CopyTo(output);
                return output.ToArray();
            }
        }

        private static string Sha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                var sb = new System.Text.StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return sb.ToString();
            }
        }
    }
}
