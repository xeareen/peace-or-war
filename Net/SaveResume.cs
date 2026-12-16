using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// Step 3 reconnect: compare the colony save the host kept for this player with the copy the
    /// client itself kept (file name carries match id, faction, tick and a checksum), then load
    /// whichever is newer. Runs once per session; if neither side has a save the normal landing
    /// flow continues.
    /// </summary>
    internal static class SaveResume
    {
        private const string Prefix = "[PeaceOrWar] ";
        private const int ChunkBytes = 24 * 1024;
        private const int KeepLocal = 3;

        /// <summary>LoadGame 自己的窗口。读一份大殖民地档要几十秒，不能沿用上一步（info/fetch）剩下的时间。</summary>
        private const long LoadTimeoutMs = 120000L;

        /// <summary>载入超时最多试几次。第一次给状态归零再试，第二次就认了，否则坏档会一直重下重读。</summary>
        private const int MaxLoadAttempts = 2;

        private static int _state;          // 0 idle, 1 ask host, 2 fetch, 3 loading, 4 skip
        private static long _deadlineMs;
        private static string _skipLogged = "";
        private static int _loadTimeouts;
        private static int _localTick = -1;
        private static string _localPath = "";
        private static MemoryStream _in;
        private static int _inExpected;
        private static int _inTick;
        private static string _inSha = "";
        private static readonly Dictionary<NetPeer, byte[]> PushBytes = new Dictionary<NetPeer, byte[]>();
        private static readonly Dictionary<NetPeer, int> PushOffset = new Dictionary<NetPeer, int>();
        private static readonly Dictionary<NetPeer, int> PushTick = new Dictionary<NetPeer, int>();
        private static readonly Dictionary<NetPeer, string> PushSha = new Dictionary<NetPeer, string>();

        internal static void Reset()
        {
            _state = 0;
            _deadlineMs = 0;
            _loadTimeouts = 0;
            _localTick = -1;
            _localPath = "";
            _in = null;
            _inExpected = 0;
            _inTick = 0;
            _inSha = "";
            PushBytes.Clear();
            PushOffset.Clear();
            PushTick.Clear();
            PushSha.Clear();
        }

        internal static string Sha16(byte[] bytes)
        {
            try
            {
                byte[] h = SHA256.HashData(bytes);
                return Convert.ToHexString(h).ToLowerInvariant().Substring(0, 16);
            }
            catch (Exception)
            {
                return "0000000000000000";
            }
        }

        private static string LocalFactionName()
        {
            try
            {
                Faction f = Faction.OfPlayerSilentFail;
                if (f != null)
                {
                    return f.Name;
                }
            }
            catch (Exception)
            {
            }
            return "?";
        }

        internal static string KeepLocalCopy(byte[] bytes, int factionId, int tick)
        {
            try
            {
                string dir = GenFilePaths.SavedGamesFolderPath;
                Directory.CreateDirectory(dir);
                string name = "PeaceOrWar-" + SaveSync.MatchId + "-f" + factionId + "-" + tick + "-" + Sha16(bytes) + ".rws";
                string path = Path.Combine(dir, name);
                File.WriteAllBytes(path, bytes);
                ServerLoad.WriteMeta(path, new SaveMeta { Match = SaveSync.MatchId, FactionId = factionId, FactionName = LocalFactionName(), Tick = tick, Bytes = bytes.Length, Sha = Sha16(bytes), Source = "self" });
                RimLog.Message(Prefix + "save local copy name=" + name + " bytes=" + bytes.Length);
                PruneLocal(dir, factionId);
                return name;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + "save local copy failed: " + e.Message);
                return "";
            }
        }

        private static void PruneLocal(string dir, int factionId)
        {
            try
            {
                string prefix = "PeaceOrWar-" + SaveSync.MatchId + "-f" + factionId + "-";
                string[] files = Directory.GetFiles(dir, prefix + "*.rws");
                Array.Sort(files, delegate (string a, string b) { return File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)); });
                for (int i = KeepLocal; i < files.Length; i++)
                {
                    try { File.Delete(files[i]); RimLog.Message(Prefix + "save local pruned " + Path.GetFileName(files[i])); }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        private static bool TryFindLocal(int factionId, out string path, out int tick)
        {
            path = "";
            tick = -1;
            try
            {
                string prefix = "PeaceOrWar-" + SaveSync.MatchId + "-f" + factionId + "-";
                string[] files = Directory.GetFiles(GenFilePaths.SavedGamesFolderPath, prefix + "*.rws");
                if (files.Length == 0)
                {
                    return false;
                }
                Array.Sort(files, delegate (string a, string b) { return File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)); });
                path = files[0];
                string name = Path.GetFileNameWithoutExtension(path);
                int dash = name.LastIndexOf('-');
                if (dash > 0)
                {
                    int.TryParse(name.Substring(0, dash).Substring(prefix.Length), out tick);
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Called every frame from Session.Poll so a missing reply can never wedge the window.</summary>
        internal static void Pump()
        {
            try
            {
                if (_state == 4)
                {
                    DownloadWait.Finish();
                }
                TryPoll();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save resume pump failed: " + e);
            }
        }

        /// <summary>True once this world's save lookup has given up (timeout or no save either side).</summary>
        internal static bool SkippedWithoutSave
        {
            get { return _state == 4; }
        }

        /// <summary>
        /// A world snapshot is about to replace this client's game, so the "already decided" flag has
        /// to be cleared; otherwise a reconnect can never be answered by a colony save again.
        /// </summary>
        internal static void ArmForReconnect(string why)
        {
            _state = 0;
            _deadlineMs = 0;
            _skipLogged = "";
            _loadTimeouts = 0;
            // 世界快照每次重下都会走这里（WorldSync.QueueLoad 在 GameDataSaveLoader.LoadGame 之前调），
            // 重下来的世界一张地图都没有（WorldSync.StripMaps / _manifestMaps = 0）。
            // 所以要在这里把 Landing 的"这一局已经落地"闸一起归零：局内重连不经过 Session.Shutdown，
            // Landing.Landed 会跨局挂着，Landing.MaybeLand 第一行就返回，玩家看到一个没有地图、
            // 也点不出选点页的死界面（这就是"掉线重连后界面死住"那条）。
            // 只在这个"新世界被采纳"的点清，不是每帧清 —— Landed 仍然是"落地只报一次"的闸，
            // 每帧清会导致重复落地、重复广播。
            Landing.Reset();
            RimLog.Message(Prefix + "save resume: armed (" + why + ")");
        }

        private static bool Skip(string reason)
        {
            if (_skipLogged != reason)
            {
                _skipLogged = reason;
                RimLog.Message(Prefix + "save resume: skipped, reason=" + reason);
            }
            return false;
        }

        /// <summary>
        /// 读档状态（_state == 3）超时后的唯一出口。不修会怎样：状态永远停在 3，
        /// 重连后画面停在世界图上不动，日志停在 "save resume: loading ..." 之后再无下文，
        /// 玩家和排查的人都只能重启游戏。
        /// 归零到 0（而不是 4）是为了让下一次世界重下还能再试一次；连续 MaxLoadAttempts 次都
        /// 超时才认定为这份档读不出来，置 4 不再重试 —— 否则一个坏档会"重试 → 再超时"无限循环，
        /// 每次都白下十几 MB、再卡满一个窗口。
        /// </summary>
        private static void LoadTimedOut()
        {
            DownloadWait.Finish();
            _loadTimeouts++;
            _deadlineMs = 0;
            if (_loadTimeouts >= MaxLoadAttempts)
            {
                _state = 4;
                RimLog.Error(Prefix + "save resume: load state timed out, giving up");
                return;
            }
            _state = 0;
            RimLog.Warning(Prefix + "save resume: load state timed out, giving up");
        }

        /// <summary>Called from Landing.MaybeLand before any tile picking. True = do not land.</summary>
        internal static bool TryPoll()
        {
            try
            {
                if (!Session.IsClient || Session.Net == null || Session.HostPeer == null)
                {
                    return Skip("not connected");
                }
                if (_state == 4)
                {
                    return Skip("already skipped for this world");
                }
                if (_state == 3)
                {
                    // 顺序改过：这条早退以前排在超时检查（本文件下面的 now > _deadlineMs）之前，
                    // 而那段超时检查又排在 _state == 0 的分支之后，于是 _state == 3 时永远从这里
                    // 返回 true，超时那段永远走不到。LoadGame 是长事件，正常几十秒内出地图；
                    // 一旦它抛异常或长事件被吞（档案损坏），状态就永久停在 3，TryPoll 每帧返回
                    // true，Landing.MaybeLand 卡在"正在查殖民地存档"这一关，玩家没有任何出口。
                    if (Find.Maps != null && Find.Maps.Count > 0)
                    {
                        // 读成功了（地图已经出来）：正常收尾。不在这里收的话，_state 会一直停在 3，
                        // 120 秒后被下面的超时判断误判成"读档卡死"，日志里多一条假的超时。
                        _state = 0;
                        _deadlineMs = 0;
                        return false;
                    }
                    if (Environment.TickCount64 > _deadlineMs)
                    {
                        LoadTimedOut();
                        return false;
                    }
                    return true;
                }
                if (Find.Maps != null && Find.Maps.Count > 0)
                {
                    // A map is already up (resume finished, or the player is playing). Do not latch
                    // "skip": a later world-snapshot reload must be free to resume again.
                    DownloadWait.Finish();
                    return Skip("map already loaded");
                }
                if (!WorldSync.ClientLoaded)
                {
                    // The host's world snapshot is still on its way; loading the colony now would be
                    // overwritten by that snapshot a moment later (double load, double long event).
                    return Skip("waiting for world snapshot");
                }
                if (string.IsNullOrEmpty(SaveSync.MatchId))
                {
                    return Skip("no match id");
                }
                int fid = PlayerFactionSync.ClientFactionId;
                if (fid <= 0)
                {
                    return true;
                }
                long now = Environment.TickCount64;
                if (_state == 0)
                {
                    string path;
                    int tick;
                    _localTick = TryFindLocal(fid, out path, out tick) ? tick : -1;
                    _localPath = path ?? "";
                    DownloadWait.Begin("\u6b63\u5728\u67e5\u627e\u672c\u5c40\u7684\u6b96\u6c11\u5730\u5b58\u6863\u2026");
                    Session.SendToHost(NetCodec.IdSaveInfoRequest, new SaveInfoRequest { MatchId = SaveSync.MatchId });
                    _state = 1;
                    _deadlineMs = now + 5000;
                    RimLog.Message(Prefix + "save resume: asking host match=" + SaveSync.MatchId + " localTick=" + _localTick);
                    DownloadWait.SetTitle("\u6b63\u5728\u67e5\u627e\u672c\u5c40\u7684\u6b96\u6c11\u5730\u5b58\u6863\u2026");
                    return true;
                }
                if (now > _deadlineMs)
                {
                    RimLog.Message(Prefix + "save resume: timeout state=" + _state);
                    DownloadWait.Finish();
                    _state = 4;
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save resume failed: " + e);
                _state = 4;
                return false;
            }
        }

        internal static void OnInfo(SaveInfoReply reply)
        {
            try
            {
                if (_state != 1 || reply == null)
                {
                    return;
                }
                RimLog.Message(Prefix + "save resume: host exists=" + reply.Exists + " tick=" + reply.Tick + " localTick=" + _localTick);
                if (reply.Exists && reply.Tick > _localTick)
                {
                    DownloadWait.SetTitle("\u6b63\u5728\u4ece\u670d\u52a1\u5668\u4e0b\u8f7d\u4f60\u7684\u6b96\u6c11\u5730\u5b58\u6863\u2026");
                    Session.SendToHost(NetCodec.IdSaveFetchRequest, new SaveFetchRequest { MatchId = SaveSync.MatchId });
                    _state = 2;
                    _deadlineMs = Environment.TickCount64 + 20000;
                    return;
                }
                if (!string.IsNullOrEmpty(_localPath) && _localTick >= 0)
                {
                    DownloadWait.Finish();
                    LoadFile(_localPath, Path.GetFileNameWithoutExtension(_localPath));
                    return;
                }
                RimLog.Message(Prefix + "save resume: no colony save for match=" + SaveSync.MatchId + " faction=" + PlayerFactionSync.ClientFactionId);
                _state = 4;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save resume info failed: " + e);
                _state = 4;
            }
        }

        internal static void OnFetchStart(SaveFetchStart start)
        {
            if (start == null || _state != 2)
            {
                return;
            }
            _in = new MemoryStream(Math.Max(0, start.Bytes));
            _inExpected = start.Bytes;
            _inTick = start.Tick;
            _inSha = start.Sha ?? "";
            RimLog.Message(Prefix + "save resume: fetching tick=" + start.Tick + " bytes=" + start.Bytes);
            DownloadWait.Progress(0, start.Bytes);
        }

        internal static void OnFetchChunk(SaveFetchChunk chunk)
        {
            if (chunk == null || _in == null)
            {
                return;
            }
            byte[] data = Convert.FromBase64String(chunk.Data ?? "");
            _in.Seek(chunk.Offset, SeekOrigin.Begin);
            _in.Write(data, 0, data.Length);
            if (_inExpected > 0)
            {
                DownloadWait.Progress((int)_in.Position, _inExpected);
            }
            if (_inExpected > 0)
            {
            }
        }

        internal static void OnFetchDone(SaveFetchDone done)
        {
            if (_in == null || _state != 2)
            {
                return;
            }
            try
            {
                byte[] bytes = _in.ToArray();
                _in = null;
                if (bytes.Length != _inExpected)
                {
                    RimLog.Warning(Prefix + "save resume size mismatch expected=" + _inExpected + " got=" + bytes.Length);
                    _state = 4;
                    return;
                }
                string sha = Sha16(bytes);
                if (!string.IsNullOrEmpty(_inSha) && sha != _inSha)
                {
                    RimLog.Warning(Prefix + "save resume checksum mismatch expected=" + _inSha + " got=" + sha);
                    DownloadWait.Finish();
                    _state = 4;
                    return;
                }
                string name = "PeaceOrWar-" + SaveSync.MatchId + "-host-f" + PlayerFactionSync.ClientFactionId + "-" + _inTick + "-" + sha + ".rws";
                string path = Path.Combine(GenFilePaths.SavedGamesFolderPath, name);
                File.WriteAllBytes(path, bytes);
                LoadFile(path, name.Substring(0, name.Length - 4));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save resume load failed: " + e);
                DownloadWait.Finish();
                _state = 4;
            }
        }

        private static void LoadFile(string path, string saveName)
        {
            DownloadWait.Finish();
            _state = 3;
            // 重新起一个窗口给 LoadGame 用：以前沿用上一步（查主机 5 秒 / 下载 20 秒）剩下的时间，
            // 一次 13 MB 的殖民地档读下来要几十秒，剩余时间经常已经不够，等于一进来就"该超时"了。
            _deadlineMs = Environment.TickCount64 + LoadTimeoutMs;
            RimLog.Message(Prefix + "save resume: loading " + saveName + " path=" + path);
            GameDataSaveLoader.LoadGame(saveName);
            // The colony save rebuilds FactionManager, so ofPlayer is whatever RecacheFactions picked
            // from the isPlayer def flags - with several remote-player factions that is often another
            // player's faction, which makes our own colonists render as foreigners (blue names) and
            // leaves the colonist bar empty. Re-point ofPlayer once the load finished.
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                PlayerFactionSync.Adopt();
                Faction ofPlayer = Faction.OfPlayerSilentFail;
                RimLog.Message(Prefix + "save resume: ofPlayer after adopt id=" +
                               (ofPlayer != null ? ofPlayer.loadID.ToString() : "none") +
                               " expected=" + PlayerFactionSync.ClientFactionId);
            });
        }

        // ---------------- host side ----------------

        internal static void HostInfo(NetPeer peer, SaveInfoRequest req)
        {
            if (!Session.IsServer || peer == null)
            {
                return;
            }
            var reply = new SaveInfoReply { Exists = false, MatchId = req != null ? req.MatchId : "" };
            try
            {
                int fid;
                if (req != null && PlayerFactionSync.TryGetAssignedFactionId(peer, out fid))
                {
                    string path = NewestHostSave(req.MatchId, fid);
                    if (path != null)
                    {
                        byte[] bytes = File.ReadAllBytes(path);
                        reply.Exists = true;
                        reply.Tick = TickFromName(path);
                        reply.Bytes = bytes.Length;
                        reply.Sha = Sha16(bytes);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + "save info failed: " + e.Message);
            }
            NetManager net = Session.Net;
            if (net != null)
            {
                net.Send(peer, NetCodec.Pack(NetCodec.IdSaveInfoReply, reply), DeliveryMethod.ReliableOrdered);
            }
        }

        internal static void HostFetch(NetPeer peer, SaveFetchRequest req)
        {
            if (!Session.IsServer || peer == null)
            {
                return;
            }
            try
            {
                int fid;
                if (req == null || !PlayerFactionSync.TryGetAssignedFactionId(peer, out fid))
                {
                    return;
                }
                string path = NewestHostSave(req.MatchId, fid);
                if (path == null)
                {
                    return;
                }
                byte[] bytes = File.ReadAllBytes(path);
                int tick = TickFromName(path);
                string sha = Sha16(bytes);
                PushBytes[peer] = bytes;
                PushOffset[peer] = 0;
                PushTick[peer] = tick;
                PushSha[peer] = sha;
                NetManager net = Session.Net;
                if (net != null)
                {
                    net.Send(peer, NetCodec.Pack(NetCodec.IdSaveFetchStart, new SaveFetchStart { MatchId = req.MatchId, Tick = tick, Sha = sha, Bytes = bytes.Length }), DeliveryMethod.ReliableOrdered);
                }
                RimLog.Message(Prefix + "save push start peer=" + ConnectionWatch.NameOf(peer) + " tick=" + tick + " bytes=" + bytes.Length);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save fetch failed: " + e);
            }
        }

        internal static void PollHost()
        {
            if (!Session.IsServer || PushBytes.Count == 0)
            {
                return;
            }
            NetManager net = Session.Net;
            if (net == null)
            {
                return;
            }
            List<NetPeer> done = new List<NetPeer>();
            foreach (KeyValuePair<NetPeer, byte[]> pair in PushBytes)
            {
                NetPeer peer = pair.Key;
                byte[] bytes = pair.Value;
                int offset = PushOffset[peer];
                int sent = 0;
                while (offset < bytes.Length && sent < 8)
                {
                    int n = Math.Min(ChunkBytes, bytes.Length - offset);
                    net.Send(peer, NetCodec.Pack(NetCodec.IdSaveFetchChunk, new SaveFetchChunk { Offset = offset, Data = Convert.ToBase64String(bytes, offset, n) }), DeliveryMethod.ReliableOrdered);
                    offset += n;
                    sent++;
                }
                PushOffset[peer] = offset;
                if (offset >= bytes.Length)
                {
                    net.Send(peer, NetCodec.Pack(NetCodec.IdSaveFetchDone, new SaveFetchDone { Tick = PushTick[peer], Sha = PushSha[peer] }), DeliveryMethod.ReliableOrdered);
                    RimLog.Message(Prefix + "save push done peer=" + ConnectionWatch.NameOf(peer) + " bytes=" + bytes.Length);
                    done.Add(peer);
                }
            }
            for (int i = 0; i < done.Count; i++)
            {
                PushBytes.Remove(done[i]);
                PushOffset.Remove(done[i]);
                PushTick.Remove(done[i]);
                PushSha.Remove(done[i]);
            }
        }

        private static string NewestHostSave(string matchId, int factionId)
        {
            try
            {
                string dir = Path.Combine(GenFilePaths.SaveDataFolderPath, "PeaceOrWar-saves", matchId ?? "");
                if (!Directory.Exists(dir))
                {
                    return null;
                }
                string[] files = Directory.GetFiles(dir, "f" + factionId + "-*.rws");
                if (files.Length == 0)
                {
                    return null;
                }
                Array.Sort(files, delegate (string a, string b) { return File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)); });
                return files[0];
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static int TickFromName(string path)
        {
            try
            {
                string name = Path.GetFileNameWithoutExtension(path);
                int dash = name.LastIndexOf('-');
                int tick;
                if (dash > 0 && int.TryParse(name.Substring(dash + 1), out tick))
                {
                    return tick;
                }
            }
            catch (Exception) { }
            return 0;
        }
    }
}
