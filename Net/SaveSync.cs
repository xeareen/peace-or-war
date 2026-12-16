using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// Step 3 slice: host-triggered colony saves. The host saves (ESC save or the 6:00 auto save),
    /// every client writes its own colony to a temp file and uploads it; the host keeps the newest
    /// three per faction under PeaceOrWar-saves/<matchId>/, so a reconnect
    /// can tell which match a file belongs to.
    /// </summary>
    internal static class SaveSync
    {
        private const string Prefix = "[PeaceOrWar] ";
        private const int ChunkBytes = 24 * 1024;
        private const int KeepDays = 3;
        private const long TicksPerDay = 60000L;
        private const string DirName = "PeaceOrWar-saves";
        private const string UploadName = "PeaceOrWar-upload.rws";

        public static string MatchId = "";

        private static byte[] _outgoing;
        private static int _outOffset;
        private static int _outFactionId;
        private static int _outTick;
        private static readonly Dictionary<NetPeer, MemoryStream> Incoming = new Dictionary<NetPeer, MemoryStream>();
        private static readonly Dictionary<NetPeer, int> IncomingExpected = new Dictionary<NetPeer, int>();
        private static readonly Dictionary<NetPeer, int> IncomingFaction = new Dictionary<NetPeer, int>();
        private static readonly Dictionary<NetPeer, int> IncomingTick = new Dictionary<NetPeer, int>();
        private static int _pendingPeers;
        private static int _autoDay = -1;
        private static SaveDialog _dialog;
        private static bool _done;
        private static long _deadlineMs;
        private static bool _pausedForSave;
        private static readonly List<string> _failures = new List<string>();

        internal static void NewMatch()
        {
            MatchId = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 4);
            RimLog.Message(Prefix + "save match id=" + MatchId);
        }

        internal static void ResumeMatch(string id)
        {
            MatchId = string.IsNullOrEmpty(id) ? "" : id;
            RimLog.Message(Prefix + "save match resumed id=" + MatchId);
        }

        private static long _nextHostSnapshotMs;

        internal static void SaveHostSnapshot()
        {
            try
            {
                if (!Session.IsServer || Current.Game == null || Find.TickManager == null)
                {
                    return;
                }
                if (Find.Maps == null || Find.Maps.Count == 0)
                {
                    RimLog.Message(Prefix + "host snapshot skipped (no map)");
                    return;
                }
                Faction pf = Faction.OfPlayerSilentFail;
                int fid = pf == null ? 0 : pf.loadID;
                int tick = Find.TickManager.TicksAbs;
                string name = "PeaceOrWar-host-" + MatchId;
                GameDataSaveLoader.SaveGame(name);
                string src = GenFilePaths.FilePathForSavedGame(name);
                if (!File.Exists(src))
                {
                    RimLog.Warning(Prefix + "save host snapshot file missing");
                    return;
                }
                byte[] bytes = File.ReadAllBytes(src);
                try { File.Delete(src); } catch (Exception) { }
                string dir = Path.Combine(GenFilePaths.SaveDataFolderPath, DirName, MatchId);
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "f" + fid + "-" + tick + ".rws");
                File.WriteAllBytes(path, bytes);
                ServerLoad.WriteMeta(path, new SaveMeta { Match = MatchId, FactionId = fid, FactionName = FactionNameOf(fid), Tick = tick, Bytes = bytes.Length, Sha = "", Source = "host" });
                Prune(dir, fid);
                RimLog.Message(Prefix + "save host snapshot bytes=" + bytes.Length + " tick=" + tick + " path=" + path);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + "save host snapshot failed: " + e);
            }
        }

        /// <summary>
        /// 主机在游戏里按「保存游戏」（或自动保存）时，把刚写好的那份存档复制进 PeaceOrWar-saves，
        /// 标 Source=host。之前只有 15 分钟 / 每日 6 点的定时快照会写这份，玩家手按的保存
        /// 只发保存请求、自己那份不进商店，于是「载入服务器」里看不到自己的殖民地。
        /// 复制而不是重新 SaveGame 一次：玩家已经等了一次整档写盘。
        /// </summary>
        internal static void StoreSavedGameAsHostSnapshot(string fileName)
        {
            try
            {
                if (!Session.IsServer || Current.Game == null || Find.TickManager == null)
                {
                    return;
                }
                if (string.IsNullOrEmpty(MatchId))
                {
                    return;
                }
                if (Find.Maps == null || Find.Maps.Count == 0)
                {
                    RimLog.Message(Prefix + "host save not stored (no map)");
                    return;
                }
                string src = GenFilePaths.FilePathForSavedGame(fileName);
                if (!File.Exists(src))
                {
                    RimLog.Warning(Prefix + "host save not stored: file missing name=" + fileName);
                    return;
                }
                Faction pf = Faction.OfPlayerSilentFail;
                int fid = pf == null ? 0 : pf.loadID;
                int tick = Find.TickManager.TicksAbs;
                string dir = Path.Combine(GenFilePaths.SaveDataFolderPath, DirName, MatchId);
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "f" + fid + "-" + tick + ".rws");
                if (string.Equals(Path.GetFullPath(src), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                File.Copy(src, path, true);
                long bytes = new FileInfo(path).Length;
                ServerLoad.WriteMeta(path, new SaveMeta { Match = MatchId, FactionId = fid, FactionName = FactionNameOf(fid), Tick = tick, Bytes = bytes, Sha = "", Source = "host" });
                Prune(dir, fid);
                RimLog.Message(Prefix + "host save stored name=" + fileName + " bytes=" + bytes + " tick=" + tick + " path=" + path);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + "host save store failed: " + e);
            }
        }
        internal static void Reset()
        {
            _outgoing = null;
            _outOffset = 0;
            Incoming.Clear();
            IncomingExpected.Clear();
            IncomingFaction.Clear();
            IncomingTick.Clear();
            _pendingPeers = 0;
            _autoDay = -1;
            _done = false;
            _deadlineMs = 0;
            if (_pausedForSave)
            {
                _pausedForSave = false;
                TimeSync.ForceResumeAfterSave();
            }
            CloseDialog();
            MatchId = "";
        }

        internal static void Poll()
        {
            try
            {
                if (Session.IsServer && _pendingPeers > 0 && _deadlineMs > 0 && Environment.TickCount64 > _deadlineMs)
                {
                    RimLog.Warning(Prefix + "save all timeout pending=" + _pendingPeers + " match=" + MatchId);
                    _failures.Add("\u7b49\u5f85\u8d85\u65f6\uff1a\u4ecd\u6709 " + _pendingPeers + " \u4eba\u6ca1\u4e0a\u4f20\u5b58\u6863");
                    _pendingPeers = 0;
                    CloseDialog();
                    Finish();
                }
                if (_outgoing != null)
                {
                    Pump();
                }
                if (Session.IsServer && Current.Game != null && Find.TickManager != null && Environment.TickCount64 >= _nextHostSnapshotMs)
                {
                    _nextHostSnapshotMs = Environment.TickCount64 + 900000;
                    SaveHostSnapshot();
                }
                // Day 0 is not a day anyone played: the clock has not ticked yet, so "past 6am" is
                // true on the very first frame. On 2026-12-03 13:49:40 this fired while the host
                // was still on tick 0, collected a 13 MB tick=0 save from a client that had not
                // landed yet, and every reconnect afterwards "resumed" that empty file instead of
                // offering the landing button. User's rule: first collection at day 1, 6am.
                if (Session.IsServer && Current.Game != null && GenDate.DaysPassed >= 1 && GenDate.HourInteger(Find.TickManager.TicksAbs, 0f) >= 6 && _autoDay != GenDate.DaysPassed)
                {
                    _autoDay = GenDate.DaysPassed;
                    RimLog.Message(Prefix + "save daily 6am trigger day=" + GenDate.DaysPassed);
                    RequestAll(false);
                    SaveHostSnapshot();
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save poll failed: " + e);
            }
        }

        internal static void RequestAll(bool dialog)
        {
            if (!Session.IsServer)
            {
                return;
            }
            NetManager net = Session.Net;
            _failures.Clear();
            _pendingPeers = net != null ? net.PeerCount : 0;
            _done = _pendingPeers == 0;
            _deadlineMs = Environment.TickCount64 + 120000;
            if (dialog && _pendingPeers > 0)
            {
                TimeSync.ForcePauseForSave();
                _pausedForSave = true;
            }
            RimLog.Message(Prefix + "save request all peers=" + _pendingPeers + " dialog=" + dialog + " match=" + MatchId);
            if (net != null && _pendingPeers > 0)
            {
                net.Broadcast(NetCodec.Pack(NetCodec.IdSaveRequest, new SaveRequest { MatchId = MatchId, Dialog = dialog }));
            }
            if (dialog)
            {
                ShowDialog();
            }
            if (_done)
            {
                Finish();
            }
        }

        internal static void HandleRequest(SaveRequest req)
        {
            if (!Session.IsClient)
            {
                return;
            }
            try
            {
                // 地图守卫：主机侧两个保存入口（SaveHostSnapshot / StoreSavedGameAsHostSnapshot）
                // 都有 Find.Maps.Count == 0 的检查，客户端这条路径以前没有。
                // 不修会怎样：还没落地的客户端被主机要求存档时，会把一份零地图的空档推上去，
                // 主机把它当成本局该玩家的"殖民地存档"存进 PeaceOrWar-saves；之后每次重连，
                // SaveResume 读回来的都是这份没有地图的档 —— 人被困在一个载入完没有地图、
                // 而落地流程又已经报过"已落地"的世界里，怎么重连都进不去。
                // 修完整形：没有地图就只打一行日志、跳过保存，也不发上传请求（见下）。
                if (Find.Maps == null || Find.Maps.Count == 0)
                {
                    RimLog.Message(Prefix + "save resume: client save skipped (no maps)");
                    // 不发明文失败包的话，主机那边 _pendingPeers 要空等满 120 秒才超时，
                    // 期间保存对话框一直压着（TimeSync.ForcePauseForSave），整局游戏停在那。
                    // 这条不是"上传请求"，只是提前告诉主机这一份没有。
                    try
                    {
                        Session.SendToHost(NetCodec.IdSaveFailed, new SaveFailed
                        {
                            FactionId = PlayerFactionSync.ClientFactionId,
                            Reason = "no maps (not landed yet)",
                        });
                    }
                    catch (Exception)
                    {
                    }
                    return;
                }
                string name = "PeaceOrWar-upload";
                GameDataSaveLoader.SaveGame(name);
                string path = GenFilePaths.FilePathForSavedGame(name);
                RimLog.Message(Prefix + "save request: wrote " + path + " dialog=" + (req != null && req.Dialog));
                byte[] bytes = File.ReadAllBytes(path);
                try { File.Delete(path); } catch (Exception) { }
                _outgoing = bytes;
                _outOffset = 0;
                _outFactionId = PlayerFactionSync.ClientFactionId;
                _outTick = Find.TickManager != null ? Find.TickManager.TicksAbs : 0;
                SaveResume.KeepLocalCopy(bytes, _outFactionId, _outTick);
                RimLog.Message(Prefix + "save upload start faction=" + _outFactionId + " bytes=" + bytes.Length + " tick=" + _outTick);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save request failed: " + e);
                try
                {
                    Session.SendToHost(NetCodec.IdSaveFailed, new SaveFailed { FactionId = PlayerFactionSync.ClientFactionId, Reason = e.GetType().Name + ": " + e.Message });
                }
                catch (Exception)
                {
                }
            }
        }

        private static void Pump()
        {
            int sent = 0;
            while (_outgoing != null && _outOffset < _outgoing.Length && sent < 8)
            {
                int n = Math.Min(ChunkBytes, _outgoing.Length - _outOffset);
                if (_outOffset == 0)
                {
                    Session.SendToHost(NetCodec.IdSaveUploadStart, new SaveUploadStart
                    {
                        FactionId = _outFactionId,
                        MatchId = MatchId,
                        Tick = _outTick,
                        Bytes = _outgoing.Length,
                    });
                }
                Session.SendToHost(NetCodec.IdSaveUploadChunk, new SaveUploadChunk
                {
                    Offset = _outOffset,
                    Data = Convert.ToBase64String(_outgoing, _outOffset, n),
                });
                _outOffset += n;
                sent++;
            }
            if (_outgoing != null && _outOffset >= _outgoing.Length)
            {
                Session.SendToHost(NetCodec.IdSaveUploadDone, new SaveUploadDone
                {
                    FactionId = _outFactionId,
                    MatchId = MatchId,
                    Tick = _outTick,
                });
                RimLog.Message(Prefix + "save upload done faction=" + _outFactionId + " bytes=" + _outgoing.Length);
                _outgoing = null;
            }
        }

        internal static void HandleStart(NetPeer peer, SaveUploadStart s)
        {
            if (!Session.IsServer || s == null)
            {
                return;
            }
            Incoming[peer] = new MemoryStream(Math.Max(0, s.Bytes));
            IncomingExpected[peer] = s.Bytes;
            IncomingFaction[peer] = s.FactionId;
            IncomingTick[peer] = s.Tick;
            RimLog.Message(Prefix + "save receiving faction=" + s.FactionId + " bytes=" + s.Bytes + " tick=" + s.Tick + " match=" + s.MatchId);
        }

        internal static void HandleChunk(NetPeer peer, SaveUploadChunk c)
        {
            MemoryStream ms;
            if (!Session.IsServer || c == null || !Incoming.TryGetValue(peer, out ms) || ms == null)
            {
                return;
            }
            byte[] data = Convert.FromBase64String(c.Data ?? "");
            ms.Seek(c.Offset, SeekOrigin.Begin);
            ms.Write(data, 0, data.Length);
        }

        private static string FactionNameOf(int fid)
        {
            try
            {
                foreach (Faction f in Find.FactionManager.AllFactionsListForReading)
                {
                    if (f.loadID == fid)
                    {
                        return f.Name;
                    }
                }
            }
            catch (Exception)
            {
            }
            return "faction " + fid;
        }

        internal static void HandleDone(NetPeer peer, SaveUploadDone d)
        {
            MemoryStream ms;
            if (!Session.IsServer || !Incoming.TryGetValue(peer, out ms) || ms == null)
            {
                return;
            }
            Incoming.Remove(peer);
            int fid = IncomingFaction.ContainsKey(peer) ? IncomingFaction[peer] : (d != null ? d.FactionId : -1);
            int tick = IncomingTick.ContainsKey(peer) ? IncomingTick[peer] : (d != null ? d.Tick : 0);
            long expected = IncomingExpected.ContainsKey(peer) ? IncomingExpected[peer] : -1;
            IncomingExpected.Remove(peer);
            IncomingFaction.Remove(peer);
            IncomingTick.Remove(peer);
            try
            {
                byte[] bytes = ms.ToArray();
                if (expected >= 0 && bytes.LongLength != expected)
                {
                    RimLog.Warning(Prefix + "save size mismatch faction=" + fid + " expected=" + expected + " got=" + bytes.LongLength);
                }
                string dir = Path.Combine(GenFilePaths.SaveDataFolderPath, DirName, MatchId);
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "f" + fid + "-" + tick + ".rws");
                File.WriteAllBytes(path, bytes);
                RimLog.Message(Prefix + "save stored faction=" + fid + " tick=" + tick + " bytes=" + bytes.Length + " name=" + ConnectionWatch.NameOf(peer) + " path=" + path);
                ServerLoad.WriteMeta(path, new SaveMeta { Match = MatchId, FactionId = fid, FactionName = FactionNameOf(fid), Tick = tick, Bytes = bytes.Length, Sha = "", Source = "client" });
                Prune(dir, fid);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save store failed: " + e);
            }
            if (_pendingPeers > 0)
            {
                _pendingPeers--;
            }
            if (_pendingPeers == 0)
            {
                Finish();
            }
        }

        private static void Prune(string dir, int factionId)
        {
            try
            {
                string[] files = Directory.GetFiles(dir, "f" + factionId + "-*.rws");
                Array.Sort(files, delegate (string a, string b)
                {
                    return File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a));
                });
                HashSet<long> keptDays = new HashSet<long>();
                int dropped = 0;
                foreach (string file in files)
                {
                    long day = DayOfSave(file);
                    bool drop;
                    if (day <= 0L)
                    {
                        // Old files without a tick in the name: keep them only while there is room.
                        drop = keptDays.Count >= KeepDays;
                    }
                    else if (keptDays.Contains(day))
                    {
                        // Already kept the newest snapshot of this game day.
                        drop = true;
                    }
                    else
                    {
                        drop = keptDays.Count >= KeepDays;
                        if (!drop)
                        {
                            keptDays.Add(day);
                        }
                    }
                    if (!drop)
                    {
                        continue;
                    }
                    try
                    {
                        File.Delete(file);
                        string meta = file + ".json";
                        if (File.Exists(meta))
                        {
                            File.Delete(meta);
                        }
                        dropped++;
                        RimLog.Message(Prefix + "save pruned " + file);
                    }
                    catch (Exception) { }
                }
                if (dropped > 0)
                {
                    RimLog.Message(Prefix + "save prune colony=f" + factionId + " days=" + keptDays.Count + " dropped=" + dropped);
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + "save prune failed: " + e.Message);
            }
        }

        private static long DayOfSave(string file)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            int dash = name.LastIndexOf('-');
            if (dash < 0 || dash + 1 >= name.Length)
            {
                return 0L;
            }
            long ticks;
            if (!long.TryParse(name.Substring(dash + 1), out ticks))
            {
                return 0L;
            }
            return ticks / TicksPerDay;
        }

        private static void Finish()
        {
            _done = true;
            _deadlineMs = 0;
            if (_pausedForSave)
            {
                _pausedForSave = false;
                TimeSync.ForceResumeAfterSave();
            }
            if (_failures.Count > 0)
            {
                CloseDialog();
                RimLog.Warning(Prefix + "save all failed match=" + MatchId + " failures=" + _failures.Count);
                ShowFailed();
                return;
            }
            CloseDialog();
            RimLog.Message(Prefix + "save all done match=" + MatchId);
        }

        internal static void HandleFailed(NetPeer peer, SaveFailed f)
        {
            if (!Session.IsServer)
            {
                return;
            }
            string who = ConnectionWatch.NameOf(peer);
            string reason = f != null && !string.IsNullOrEmpty(f.Reason) ? f.Reason : "unknown";
            RimLog.Warning(Prefix + "save upload failed name=" + who + " reason=" + reason);
            _failures.Add(who + "\uff1a" + reason);
            if (_pendingPeers > 0)
            {
                _pendingPeers--;
            }
            if (_pendingPeers == 0)
            {
                Finish();
            }
        }

        private static void ShowFailed()
        {
            try
            {
                Find.WindowStack.Add(new Dialog_SaveFailed(string.Join("\n", _failures.ToArray())));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save failed dialog error: " + e);
            }
        }

        internal sealed class Dialog_SaveFailed : Window
        {
            private readonly string _body;

            public Dialog_SaveFailed(string body)
            {
                _body = body ?? "";
                forcePause = true;
                absorbInputAroundWindow = true;
                closeOnAccept = false;
                closeOnCancel = false;
                doCloseX = false;
            }

            public override Vector2 InitialSize
            {
                get { return new Vector2(560f, 260f); }
            }

            public override void DoWindowContents(Rect inRect)
            {
                Widgets.Label(new Rect(0f, 0f, inRect.width, 32f), "\u4fdd\u5b58\u5931\u8d25");
                Widgets.Label(new Rect(0f, 36f, inRect.width, inRect.height - 90f), "\u539f\u56e0\uff1a\n" + _body);
                if (Widgets.ButtonText(new Rect(inRect.width / 2f - 60f, inRect.height - 40f, 120f, 32f), "\u5173\u95ed"))
                {
                    Close(true);
                }
            }
        }

        private static void ShowDialog()
        {
            if (_dialog == null)
            {
                _dialog = new SaveDialog();
                Find.WindowStack.Add(_dialog);
            }
        }

        internal static void CloseDialog()
        {
            if (_dialog != null)
            {
                _dialog.Close(true);
                _dialog = null;
            }
        }

        internal static string DialogText()
        {
            if (_done || _pendingPeers == 0)
            {
                return "\u5df2\u4fdd\u5b58\u5b8c\u6bd5\uff0c\u53ef\u4ee5\u9000\u51fa\u3002";
            }
            return "\u6b63\u5728\u4fdd\u5b58\u5176\u4ed6\u73a9\u5bb6\u7684\u5b58\u6863\u2026\u5269\u4f59 " + _pendingPeers + " \u4eba";
        }

        internal sealed class SaveDialog : Window
        {
            public SaveDialog()
            {
                forcePause = true;
                absorbInputAroundWindow = true;
                closeOnAccept = false;
                closeOnCancel = false;
                doCloseX = false;
            }

            public override Vector2 InitialSize
            {
                get { return new Vector2(460f, 150f); }
            }

            public override void DoWindowContents(Rect inRect)
            {
                Widgets.Label(new Rect(0f, 0f, inRect.width, 30f), "\u6b63\u5728\u4fdd\u5b58\u5b58\u6863");
                Widgets.Label(new Rect(0f, 34f, inRect.width, 40f), DialogText());
            }
        }

        [HarmonyPatch(typeof(GameDataSaveLoader), "SaveGame")]
        internal static class Patch_SaveGame
        {
            internal static void Postfix(string fileName)
            {
                try
                {
                    if (!Session.IsServer || string.IsNullOrEmpty(fileName))
                    {
                        return;
                    }
                    if (fileName.StartsWith("PeaceOrWar", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                    bool auto = fileName.IndexOf("Autosave", StringComparison.OrdinalIgnoreCase) >= 0;
                    StoreSavedGameAsHostSnapshot(fileName);
                    RequestAll(!auto);
                }
                catch (Exception e)
                {
                    RimLog.Error(Prefix + "save hook failed: " + e);
                }
            }
        }
    }
}
