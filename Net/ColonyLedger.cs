using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// M3b: every game day the client sends the host a structured snapshot of its colony.
    /// The host keeps the raw JSON (traceable backup) and prunes everything older than the
    /// two newest days. This is an audit copy, not an anti-cheat: it does not roll anything back.
    /// </summary>
    public static class ColonyLedger
    {
        private const string Prefix = Bootstrap.Prefix;
        private const int TicksPerDay = 60000;
        private const int ChunkBytes = 24 * 1024;
        private const int KeepDays = 3;
        private const long MaxLedgerBytes = 32L * 1024 * 1024;
        private const long TransferTimeoutMs = 60000;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private static bool _sentOnce;
        private static bool _ledgerOffLogged;
        private static int _lastDay = -1;
        private static string _lastHash = "genesis";
        private static long _lastAttemptMs;

        private static readonly Dictionary<NetPeer, Transfer> Transfers = new Dictionary<NetPeer, Transfer>();
        private static readonly Dictionary<int, int> LastDayByFaction = new Dictionary<int, int>();
        private static readonly Dictionary<int, string> LastHashByFaction = new Dictionary<int, string>();

        private sealed class Transfer
        {
            public LedgerStart Start;
            public byte[] Buffer;
            public bool[] Received;
            public int ReceivedCount;
            public long StartedMs;
        }

        public static void Poll()
        {
            if (!Session.IsServer && !Session.IsClient)
            {
                return;
            }
            long now = Environment.TickCount64;
            if (Session.IsClient)
            {
                ClientPoll(now);
            }
            PruneStaleTransfers(now);
            // 本地领地的摘要按 SummaryRefreshMs 节流重算一次：世界层读的就是这张表，
            // 不能等到"过了一天、账本又刚好发送成功"才刷新（主机端根本不会发账本）。
            RefreshLocalSummariesIfDue(now);
        }

        // Negative-test hook: with -peaceorwar-ledgernoop the client never sends a ledger snapshot,
        // so the acceptance script must FAIL. Test hook only, never used in normal runs.
        private static bool _noopWarned;
        private static bool NoopHooked()
        {
            if (_noopWarned) return true;
            foreach (string a in Environment.GetCommandLineArgs())
            {
                if (string.Equals(a, "-peaceorwar-ledgernoop", StringComparison.OrdinalIgnoreCase))
                {
                    _noopWarned = true;
                    RimLog.Warning(Prefix + " ledger disabled by test hook -peaceorwar-ledgernoop (negative test only)");
                    return true;
                }
            }
            return false;
        }

        private static void ClientPoll(long now)
        {
            if (!Session.HostLedgerEnabled)
            {
                if (!_ledgerOffLogged)
                {
                    _ledgerOffLogged = true;
                    RimLog.Message(Prefix + " ledger disabled by host: not sending daily snapshots");
                }
                return;
            }
            if (NoopHooked()) return;
            if (!WorldSync.ClientLoaded || !Landing.Landed)
            {
                return;
            }
            if (Current.Game == null || Find.TickManager == null || Find.Maps == null || Find.Maps.Count == 0)
            {
                return;
            }
            Faction faction = Faction.OfPlayerSilentFail;
            if (faction == null)
            {
                return;
            }
            int day = Find.TickManager.TicksAbs / TicksPerDay;
            if (_sentOnce && day == _lastDay)
            {
                return;
            }
            if (_sentOnce && now - _lastAttemptMs < 3000)
            {
                return;
            }
            _lastAttemptMs = now;
            try
            {
                SendSnapshot(faction, day);
            }
            catch (Exception e)
            {
                // Never swallow: the acceptance run must see a build/send failure.
                RimLog.Error(Prefix + " ledger build failed day=" + day + ": " + e);
            }
        }

        private static void SendSnapshot(Faction faction, int day)
        {
            if (Session.HostPeer == null)
            {
                RimLog.Warning(Prefix + " ledger skipped: no host peer");
                return;
            }
            LedgerSnapshot snapshot = BuildSnapshot(faction, day);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
            string hash = Sha256Hex(bytes);
            int chunks = (bytes.Length + ChunkBytes - 1) / ChunkBytes;
            if (chunks <= 0)
            {
                chunks = 1;
            }
            string prevHash = _lastHash;
            var start = new LedgerStart
            {
                Colony = faction.Name,
                FactionId = faction.loadID,
                Day = day,
                TotalBytes = bytes.Length,
                Sha256 = hash,
                PrevHash = prevHash,
                ChunkCount = chunks,
                ChunkBytes = ChunkBytes,
            };
            RimLog.Message(Prefix + " ledger sending colony=" + faction.Name + " faction=" + faction.loadID + " day=" + day
                + " bytes=" + bytes.Length + " chunks=" + chunks + " sha=" + hash + " prev=" + prevHash
                + " pawns=" + (snapshot.Pawns == null ? 0 : snapshot.Pawns.Count)
                + " buildings=" + (snapshot.Buildings == null ? 0 : snapshot.Buildings.Count)
                + " items=" + (snapshot.Items == null ? 0 : snapshot.Items.Count)
                + " summaries=" + (snapshot.Summaries == null ? 0 : snapshot.Summaries.Count));
            // 自己算出来的摘要同时记进本地表：世界层在本机也要能显示自己的领地，
            // 而且不能依赖"这条包一定送到宿主"。
            if (snapshot.Summaries != null)
            {
                for (int i = 0; i < snapshot.Summaries.Count; i++)
                {
                    LedgerTerritorySummary s = snapshot.Summaries[i];
                    if (s != null && s.TileId >= 0)
                    {
                        Summaries[s.TileId] = s;
                    }
                }
            }
            Session.SendToHost(NetCodec.IdLedgerStart, start);
            for (int i = 0; i < chunks; i++)
            {
                int offset = i * ChunkBytes;
                int len = Math.Min(ChunkBytes, bytes.Length - offset);
                byte[] data = new byte[Math.Max(0, len)];
                if (len > 0)
                {
                    Array.Copy(bytes, offset, data, 0, len);
                }
                Session.SendToHost(NetCodec.IdLedgerChunk, new LedgerChunk { Index = i, Data = data });
            }
            _sentOnce = true;
            _lastDay = day;
            _lastHash = hash;
        }

        // ------------------------------------------------------------------ host

        public static void OnStart(NetPeer peer, LedgerStart start)
        {
            if (!LedgerSettings.Enabled)
            {
                RimLog.Message(Prefix + " ledger start ignored: ledger disabled by host");
                return;
            }
            try
            {
                if (start == null || peer == null)
                {
                    RimLog.Error(Prefix + " ledger rejected: empty start");
                    return;
                }
                if (start.ChunkCount <= 0 || start.ChunkCount > 4096 || start.TotalBytes < 0 || start.TotalBytes > MaxLedgerBytes)
                {
                    RimLog.Error(Prefix + " ledger rejected: bad header colony=" + start.Colony + " day=" + start.Day
                        + " bytes=" + start.TotalBytes + " chunks=" + start.ChunkCount);
                    return;
                }
                int assigned;
                if (PlayerFactionSync.TryGetAssignedFactionId(peer, out assigned) && assigned != start.FactionId)
                {
                    RimLog.Error(Prefix + " ledger rejected: faction mismatch peer assigned=" + assigned
                        + " claimed=" + start.FactionId + " colony=" + start.Colony + " day=" + start.Day);
                    return;
                }
                var transfer = new Transfer
                {
                    Start = start,
                    Buffer = new byte[start.TotalBytes],
                    Received = new bool[start.ChunkCount],
                    StartedMs = Environment.TickCount64,
                };
                Transfers[peer] = transfer;
                RimLog.Message(Prefix + " ledger receiving colony=" + start.Colony + " faction=" + start.FactionId
                    + " day=" + start.Day + " bytes=" + start.TotalBytes + " chunks=" + start.ChunkCount);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " ledger start failed: " + e);
            }
        }

        public static void OnChunk(NetPeer peer, LedgerChunk chunk)
        {
            try
            {
                Transfer transfer;
                if (chunk == null || peer == null || !Transfers.TryGetValue(peer, out transfer))
                {
                    RimLog.Warning(Prefix + " ledger chunk without start");
                    return;
                }
                if (chunk.Index < 0 || chunk.Index >= transfer.Received.Length)
                {
                    RimLog.Error(Prefix + " ledger chunk index out of range index=" + chunk.Index + " chunks=" + transfer.Received.Length);
                    return;
                }
                if (transfer.Received[chunk.Index])
                {
                    return;
                }
                byte[] data = chunk.Data ?? new byte[0];
                int offset = chunk.Index * transfer.Start.ChunkBytes;
                if (offset + data.Length > transfer.Buffer.Length)
                {
                    RimLog.Error(Prefix + " ledger chunk overflows buffer index=" + chunk.Index + " bytes=" + data.Length);
                    Transfers.Remove(peer);
                    return;
                }
                Array.Copy(data, 0, transfer.Buffer, offset, data.Length);
                transfer.Received[chunk.Index] = true;
                transfer.ReceivedCount++;
                if (transfer.ReceivedCount >= transfer.Received.Length)
                {
                    Complete(peer, transfer);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " ledger chunk failed: " + e);
            }
        }

        private static void Complete(NetPeer peer, Transfer transfer)
        {
            LedgerStart start = transfer.Start;
            byte[] bytes = transfer.Buffer;
            Transfers.Remove(peer);
            string hash = Sha256Hex(bytes);
            if (!string.Equals(hash, start.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                RimLog.Error(Prefix + " ledger rejected: sha mismatch colony=" + start.Colony + " day=" + start.Day
                    + " got=" + hash + " claimed=" + start.Sha256);
                return;
            }
            int prevDay;
            if (LastDayByFaction.TryGetValue(start.FactionId, out prevDay) && start.Day > prevDay + 1)
            {
                RimLog.Warning(Prefix + " ledger day gap faction=" + start.FactionId + " prev=" + prevDay + " now=" + start.Day);
            }
            string prevHash;
            if (LastHashByFaction.TryGetValue(start.FactionId, out prevHash) && !string.Equals(prevHash, start.PrevHash, StringComparison.OrdinalIgnoreCase))
            {
                RimLog.Warning(Prefix + " ledger chain mismatch faction=" + start.FactionId + " day=" + start.Day
                    + " prev=" + start.PrevHash + " expected=" + prevHash);
            }

            int pawns = -1, buildings = -1, items = -1, maps = -1, quests = -1;
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(bytes))
                {
                    JsonElement root = doc.RootElement;
                    maps = Count(root, "Maps");
                    pawns = Count(root, "Pawns");
                    buildings = Count(root, "Buildings");
                    items = Count(root, "Items");
                    quests = Count(root, "Quests");
                    // 世界层要的四个数字在这里落地：各领地自己上报，宿主只记不算。
                    IngestSummaries(root, start.FactionId);
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " ledger summary parse failed colony=" + start.Colony + " day=" + start.Day + ": " + e.Message);
            }

            string dir = LedgerDir();
            string path = Path.Combine(dir, "f" + start.FactionId + "-d" + start.Day + ".json");
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(path, bytes);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " ledger write failed path=" + path + ": " + e);
                return;
            }
            RimLog.Message(Prefix + " ledger accepted colony=" + start.Colony + " faction=" + start.FactionId + " day=" + start.Day
                + " bytes=" + bytes.Length + " chunks=" + start.ChunkCount + " sha=" + hash
                + " maps=" + maps + " pawns=" + pawns + " buildings=" + buildings + " items=" + items + " quests=" + quests
                + " path=" + path);
            LastDayByFaction[start.FactionId] = start.Day;
            LastHashByFaction[start.FactionId] = hash;
            KeepIncremental(start.FactionId, start.Day, path, dir);
            Prune(start.FactionId, path);
        }

        /// <summary>
        /// Storage policy (user request 2026-11-22): keep one baseline full snapshot per faction
        /// plus a rolling current-state file; every later day is stored only as a diff file.
        /// </summary>
        /// <summary>
        /// Storage policy (user request 2026-11-22): each faction keeps one baseline full snapshot
        /// plus a rolling current-state file; later days are stored only as diff files.
        /// </summary>
        private static void KeepIncremental(int factionId, int day, string fullPath, string dir)
        {
            string currentPath = Path.Combine(dir, "f" + factionId + "-current.json");
            if (!File.Exists(currentPath))
            {
                string seedPath = NewestFullFile(dir, factionId, fullPath);
                if (seedPath == null)
                {
                    try
                    {
                        File.Copy(fullPath, currentPath, true);
                        RimLog.Message(Prefix + " ledger baseline kept faction=" + factionId + " day=" + day
                            + " path=" + fullPath + " current=" + currentPath);
                    }
                    catch (Exception e)
                    {
                        RimLog.Warning(Prefix + " ledger baseline copy failed faction=" + factionId + " day=" + day + ": " + e.Message);
                    }
                    return;
                }

                try
                {
                    File.Copy(seedPath, currentPath, true);
                    RimLog.Message(Prefix + " ledger current seeded faction=" + factionId + " from=" + seedPath);
                }
                catch (Exception e)
                {
                    RimLog.Warning(Prefix + " ledger seed failed faction=" + factionId + ": " + e.Message);
                }
            }

            int baseDay = 0;
            string baseSeed = "";
            try
            {
                using (JsonDocument cur = JsonDocument.Parse(File.ReadAllBytes(currentPath)))
                {
                    JsonElement value;
                    if (cur.RootElement.TryGetProperty("Day", out value) && value.ValueKind == JsonValueKind.Number)
                    {
                        baseDay = value.GetInt32();
                    }
                    if (cur.RootElement.TryGetProperty("Seed", out value) && value.ValueKind == JsonValueKind.String)
                    {
                        baseSeed = value.GetString() ?? "";
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " ledger current unreadable faction=" + factionId + ": " + e.Message);
            }

            // The ledger folder is shared by every match and day numbers restart with every
            // colony, so a different world seed means the current file belongs to another
            // world: start a new chain instead of writing a diff across worlds
            // (2026-11-29: first entry of a new world was "day=25 diff from=24").
            string newSeed = ReadSeed(fullPath);
            bool worldChanged = baseSeed.Length > 0 && newSeed.Length > 0
                && !string.Equals(baseSeed, newSeed, StringComparison.Ordinal);

            if (baseDay >= day || worldChanged)
            {
                // Day numbers restart with every colony. A current file from another save (or
                // the same day after a reload) cannot be diffed against, so start a new chain:
                // keep this snapshot as the baseline and make it the current state.
                try
                {
                    File.Copy(fullPath, currentPath, true);
                    RimLog.Message(Prefix + " ledger new chain faction=" + factionId + " day=" + day
                        + " previousDay=" + baseDay + " seedChanged=" + worldChanged
                        + " previousSeed=" + baseSeed + " seed=" + newSeed + " baseline=" + fullPath);
                }
                catch (Exception e)
                {
                    RimLog.Warning(Prefix + " ledger new chain failed faction=" + factionId + ": " + e.Message);
                }
                return;
            }

            WriteDailyDiff(factionId, day, fullPath, currentPath, baseDay);

            try
            {
                File.Copy(fullPath, currentPath, true);
                File.Delete(fullPath);
                RimLog.Message(Prefix + " ledger snapshot folded into current faction=" + factionId + " day=" + day + " current=" + currentPath);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " ledger fold failed faction=" + factionId + " day=" + day + ": " + e.Message);
            }
        }

        /// <summary>
        /// Full snapshots are picked by write time: day numbers restart with every colony, so
        /// the highest number is not the newest state (2026-11-22: f52-d55 was seeded as the
        /// baseline of an unrelated day-5 colony).
        /// </summary>
        private static string NewestFullFile(string dir, int factionId, string exclude)
        {
            string prefix = "f" + factionId + "-d";
            string best = null;
            System.DateTime bestTime = System.DateTime.MinValue;
            foreach (string file in Directory.GetFiles(dir, prefix + "*.json"))
            {
                if (string.Equals(file, exclude, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (file.EndsWith(".diff.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                System.DateTime written = File.GetLastWriteTimeUtc(file);
                if (written > bestTime)
                {
                    bestTime = written;
                    best = file;
                }
            }
            return best;
        }

        private static string ReadSeed(string path)
        {
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path)))
                {
                    JsonElement value;
                    if (doc.RootElement.TryGetProperty("Seed", out value) && value.ValueKind == JsonValueKind.String)
                    {
                        return value.GetString() ?? "";
                    }
                }
            }
            catch (Exception)
            {
            }
            return "";
        }

        private static int Count(JsonElement root, string name)
        {
            JsonElement value;
            return root.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array ? value.GetArrayLength() : 0;
        }

        /// <summary>
        /// Retention by write time, not by in-save day number: day numbers reset every new
        /// colony, so sorting by them once deleted a freshly accepted snapshot (2026-11-22).
        /// Keeps the newest KeepDays full snapshots, never the one just accepted and never
        /// the rolling current file.
        /// </summary>
        private static void Prune(int factionId, string protectPath)
        {
            string dir = LedgerDir();
            if (!Directory.Exists(dir))
            {
                return;
            }
            string prefix = "f" + factionId + "-d";
            List<string> files = new List<string>();
            foreach (string file in Directory.GetFiles(dir, prefix + "*.json"))
            {
                if (string.Equals(file, protectPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                // Diff files are named f<id>-d<day>.diff.json and are kept; this only trims
                // the full snapshots.
                if (file.EndsWith(".diff.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                files.Add(file);
            }
            if (files.Count <= KeepDays)
            {
                return;
            }
            files.Sort(delegate (string a, string b)
            {
                return File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a));
            });
            for (int i = KeepDays; i < files.Count; i++)
            {
                try
                {
                    File.Delete(files[i]);
                    RimLog.Message(Prefix + " ledger pruned file=" + Path.GetFileName(files[i]));
                }
                catch (Exception e)
                {
                    RimLog.Error(Prefix + " ledger prune failed path=" + files[i] + ": " + e);
                }
            }
        }

        private static void PruneStaleTransfers(long now)
        {
            if (Transfers.Count == 0)
            {
                return;
            }
            List<NetPeer> stale = null;
            foreach (var kv in Transfers)
            {
                if (now - kv.Value.StartedMs > TransferTimeoutMs)
                {
                    if (stale == null)
                    {
                        stale = new List<NetPeer>();
                    }
                    stale.Add(kv.Key);
                }
            }
            if (stale == null)
            {
                return;
            }
            foreach (NetPeer peer in stale)
            {
                Transfer t = Transfers[peer];
                RimLog.Error(Prefix + " ledger timed out colony=" + t.Start.Colony + " day=" + t.Start.Day
                    + " got=" + t.ReceivedCount + "/" + t.Received.Length);
                Transfers.Remove(peer);
            }
        }

        public static void OnDisconnected(NetPeer peer)
        {
            if (peer != null)
            {
                Transfers.Remove(peer);
            }
        }

        public static void Reset()
        {
            _noopWarned = false;
            Transfers.Clear();
            LastDayByFaction.Clear();
            LastHashByFaction.Clear();
            Summaries.Clear();
            _lastSummaryMs = 0L;
            _sentOnce = false;
            _lastDay = -1;
            _lastHash = "genesis";
            _lastAttemptMs = 0;
            _ledgerOffLogged = false;
        }

        // ------------------------------------------------- 领地摘要（世界层只读这张表）
        //
        // 用户定的口径：世界层显示的据点**财富 / 人口 / 库存量 / 战力**必须来自各领地自己
        // 上报的摘要，不能由世界层反推地图细节。所以这里维护一张 地块 -> 摘要 的表：
        //   - 本机拥有的领地图：本机自己算（下面 RefreshLocalSummaries / BuildSummaryFor）；
        //   - 别人的领地图：从对方的账本快照（消息 12/13）里解析，见 IngestSummaries。
        // 不重造通道：摘要只是 LedgerSnapshot 新增的一个数组，仍然跟着原来那份整快照走。
        private static readonly Dictionary<int, LedgerTerritorySummary> Summaries =
            new Dictionary<int, LedgerTerritorySummary>();

        /// <summary>
        /// 本地摘要的重算间隔。世界层那四个数字不需要每秒刷新，而算一遍要过整张图的物品表
        /// （250x250 图上几万个 thing），所以按这个间隔节流。要更快就调小这里。
        /// </summary>
        private const long SummaryRefreshMs = 30000L;

        /// <summary>摘要重算失败过一次没有；用来只打一次完整堆栈。</summary>
        private static bool _summaryFailLogged;

        private static long _lastSummaryMs;

        /// <summary>某个地块上报摘要。没有就返回 null（世界层据此显示"未知"，不要自己算别人的图）。</summary>
        public static LedgerTerritorySummary SummaryFor(int tileId)
        {
            LedgerTerritorySummary s;
            return Summaries.TryGetValue(tileId, out s) ? s : null;
        }

        /// <summary>当前已知的全部摘要（拷贝，调用方随便改）。</summary>
        public static List<LedgerTerritorySummary> AllSummaries()
        {
            return new List<LedgerTerritorySummary>(Summaries.Values);
        }

        /// <summary>
        /// 本机领地图现算一遍摘要（不发包，纯本地）。世界层在打开/刷新界面时可以直接调，
        /// 不必等下一次账本上传。镜像图**跳过**：它不是本机的领地，那边的数字由它的主人上报。
        /// </summary>
        public static void RefreshLocalSummaries()
        {
            try
            {
                // 只在真正玩的时候算：主菜单（Entry）上 Current.Game / Find.World 是半残状态，
                // 读地图/地块会抛空引用。这条以前只在 catch 里留下一行 "local summary refresh failed"，
                // 2026-12-08 客户端刚启动时就在刷。检查 ProgramState 是根因，不是把异常吞掉。
                if (Current.ProgramState != ProgramState.Playing)
                {
                    return;
                }
                if (Current.Game == null || Find.Maps == null)
                {
                    return;
                }
                Faction faction = Faction.OfPlayerSilentFail;
                if (faction == null)
                {
                    return;
                }
                for (int i = 0; i < Find.Maps.Count; i++)
                {
                    Map map = Find.Maps[i];
                    if (map == null || map.mapPawns == null)
                    {
                        continue;
                    }
                    if (MapMirror.IsMirror(map))
                    {
                        continue;
                    }
                    if (map.info == null || map.info.parent == null || !map.info.parent.Tile.Valid)
                    {
                        // 没有世界层父物体的图（口袋图之类）不属于任何地块，世界层也没法和它对上。
                        continue;
                    }
                    LedgerTerritorySummary s = BuildSummaryFor(map, faction);
                    if (s != null)
                    {
                        Summaries[s.TileId] = s;
                    }
                }
                _lastSummaryMs = Environment.TickCount64;
            }
            catch (Exception e)
            {
                // 第一次带上完整堆栈（光有 message 定位不了，2026-12-08 就吃过这个亏），
                // 之后只打一行，避免每 30 秒刷一片。
                if (!_summaryFailLogged)
                {
                    _summaryFailLogged = true;
                    RimLog.Warning(Prefix + " ledger: local summary refresh failed (first, with stack): " + e);
                }
                else
                {
                    RimLog.Warning(Prefix + " ledger: local summary refresh failed: " + e.Message);
                }
            }
        }

        private static void RefreshLocalSummariesIfDue(long now)
        {
            if (_lastSummaryMs != 0L && now - _lastSummaryMs < SummaryRefreshMs)
            {
                return;
            }
            RefreshLocalSummaries();
        }

        /// <summary>
        /// 一张图的摘要。四个数字都从这张图自己读，不做任何跨地图推断：
        ///   财富   = map.wealthWatcher.WealthTotal（原版就是给世界层看这个数用的）
        ///   人口   = 站在图上的本派系殖民者（含倒地的，不含死的）
        ///   库存量 = 图上所有物品的堆叠数之和（LedgerItems 那张表的口径）
        ///   战力   = 本派系人形 + 驯养动物的 kindDef.combatPower 之和
        ///            （原版给袭击点算的就是这个字段，不是自己拍出来的公式）
        /// </summary>
        private static LedgerTerritorySummary BuildSummaryFor(Map map, Faction faction)
        {
            int itemTotal = 0;
            if (map.listerThings != null && map.listerThings.AllThings != null)
            {
                List<Thing> things = map.listerThings.AllThings;
                for (int i = 0; i < things.Count; i++)
                {
                    Thing t = things[i];
                    if (t == null || t.def == null || t.Destroyed)
                    {
                        continue;
                    }
                    if (t.def.category == ThingCategory.Item)
                    {
                        itemTotal += t.stackCount;
                    }
                }
            }
            return BuildSummaryNumbers(map, faction, itemTotal);
        }

        /// <summary>
        /// 只算"人"那一半 + 拼号码：物品总数由调用方给（CollectMap 那边已经在遍历时数过了，
        /// 不要再过一遍整张图的物品表）。
        /// </summary>
        private static LedgerTerritorySummary BuildSummaryNumbers(Map map, Faction faction, int itemTotal)
        {
            LedgerTerritorySummary s = new LedgerTerritorySummary
            {
                FactionId = faction != null ? faction.loadID : 0,
                MapId = map.uniqueID,
                TileId = map.info != null && map.info.parent != null ? map.info.parent.Tile.tileId : -1,
                Name = map.info != null && map.info.parent != null ? map.info.parent.LabelCap : "",
                Wealth = map.wealthWatcher != null ? (long)map.wealthWatcher.WealthTotal : 0L,
                ItemCount = itemTotal,
                SentAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            if (s.TileId < 0)
            {
                return null;
            }
            float power = 0f;
            if (map.mapPawns != null && map.mapPawns.AllPawnsSpawned != null)
            {
                IReadOnlyList<Pawn> pawns = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null || p.Dead || p.Destroyed || p.def == null)
                    {
                        continue;
                    }
                    bool mine = faction != null && p.Faction == faction;
                    if (mine && p.IsColonist)
                    {
                        s.Population++;
                    }
                    // 战力只算自己人 + 自己驯养的动物，访客/囚犯/敌人不算这张图的战力。
                    bool tamedAnimal = p.RaceProps != null && p.RaceProps.Animal && p.Faction == faction;
                    if ((mine && p.RaceProps != null && p.RaceProps.Humanlike) || tamedAnimal)
                    {
                        if (p.kindDef != null)
                        {
                            // 原版 PawnKindDef.combatPower 默认是 -1（原版自己把 <0 当配置错误），
                            // 有 mod 没填的话这里不能让它把总和减下去，所以只加正数。
                            float cp = p.kindDef.combatPower;
                            if (cp > 0f)
                            {
                                power += cp;
                            }
                        }
                    }
                }
            }
            s.CombatPower = power;
            return s;
        }

        /// <summary>
        /// 宿主端：收到一份账本快照之后，把里面各领地上报的摘要抽出来记进表里。
        /// 只解析这一段，不重算、不校验别的字段（账本本身仍然原样落盘）。
        /// </summary>
        private static void IngestSummaries(JsonElement root, int factionId)
        {
            JsonElement arr;
            if (!root.TryGetProperty("Summaries", out arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return;
            }
            int n = 0;
            foreach (JsonElement e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }
                LedgerTerritorySummary s = new LedgerTerritorySummary
                {
                    // 派系号以**连接背后的真实派系**为准（账本头已经过了 faction 校验），
                    // 不信摘要里自己填的那个。
                    FactionId = factionId,
                    TileId = JsonInt(e, "TileId"),
                    MapId = JsonInt(e, "MapId"),
                    Name = JsonStr(e, "Name"),
                    Wealth = JsonLong(e, "Wealth"),
                    Population = JsonInt(e, "Population"),
                    ItemCount = JsonInt(e, "ItemCount"),
                    CombatPower = (float)JsonFloat(e, "CombatPower"),
                    SentAtMs = JsonLong(e, "SentAtMs"),
                };
                if (s.TileId < 0)
                {
                    continue;
                }
                Summaries[s.TileId] = s;
                n++;
            }
            if (n > 0)
            {
                RimLog.Message(Prefix + " ledger: ingested " + n + " territory summar(ies) from faction=" + factionId +
                               " total=" + Summaries.Count);
            }
        }

        private static string LedgerDir()
        {
            return Path.Combine(GenFilePaths.SaveDataFolderPath, "PeaceOrWar-ledger");
        }

        private static string Sha256Hex(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                {
                    sb.Append(b.ToString("x2"));
                }
                return sb.ToString();
            }
        }

        // ------------------------------------------------------------- snapshot

        private static LedgerSnapshot BuildSnapshot(Faction faction, int day)
        {
            var snapshot = new LedgerSnapshot
            {
                Proto = 1,
                Colony = faction.Name,
                FactionId = faction.loadID,
                FactionDef = faction.def.defName,
                Day = day,
                TicksAbs = Find.TickManager.TicksAbs,
                SentAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PrevHash = _lastHash,
                Seed = Find.World != null && Find.World.info != null ? Find.World.info.seedString : "",
                Maps = new List<LedgerMap>(),
                Pawns = new List<LedgerPawn>(),
                Buildings = new List<LedgerBuilding>(),
                Items = new List<LedgerItemGroup>(),
                Bills = new List<LedgerBill>(),
                Quests = new List<LedgerQuest>(),
                ResearchDone = new List<string>(),
                Relations = new List<LedgerFactionRelation>(),
                Excluded = new List<string>(),
                Summaries = new List<LedgerTerritorySummary>(),
            };
            snapshot.ResearchProject = CurrentResearch();
            CollectResearch(snapshot);
            CollectQuests(snapshot);
            CollectRelations(snapshot, faction);
            for (int i = 0; i < Find.Maps.Count; i++)
            {
                CollectMap(snapshot, Find.Maps[i], faction);
            }
            snapshot.Excluded.Add("terrain/filth/plant grid cells: only a per-map layout digest is sent, not the cell grid");
            snapshot.Excluded.Add("world map layer state: host owns the world save, the client only reports the colony side");
            snapshot.Excluded.Add("rand state / pending letters / inspiration giver details: not part of this structured snapshot");
            return snapshot;
        }

        private static void CollectMap(LedgerSnapshot snapshot, Map map, Faction faction)
        {
            var entry = new LedgerMap
            {
                MapId = map.uniqueID,
                TileId = map.Tile.tileId,
                Size = map.Size.x + "x" + map.Size.z,
                Biome = map.Biome != null ? map.Biome.defName : "",
                Weather = map.weatherManager != null && map.weatherManager.curWeather != null ? map.weatherManager.curWeather.defName : "",
                Season = GenLocalDate.Season(map).ToString(),
                Parent = map.Parent != null && map.Parent.def != null ? map.Parent.def.defName : "",
                IsPlayerHome = map.IsPlayerHome,
                Wealth = (long)map.wealthWatcher.WealthTotal,
                Conditions = new List<string>(),
            };
            if (map.gameConditionManager != null && map.gameConditionManager.ActiveConditions != null)
            {
                foreach (GameCondition cond in map.gameConditionManager.ActiveConditions)
                {
                    if (cond != null && cond.def != null)
                    {
                        entry.Conditions.Add(cond.def.defName);
                    }
                }
            }
            snapshot.Maps.Add(entry);

            var digest = new StringBuilder();
            List<Thing> things = map.listerThings.AllThings;
            int filth = 0, plants = 0, other = 0;
            // 库存量在这一趟里顺手数出来，交给下面的摘要用：再单独过一次物品表没有意义。
            int itemTotal = 0;
            foreach (Thing thing in things)
            {
                if (thing == null || thing.def == null || thing.Destroyed)
                {
                    continue;
                }
                if (thing is Pawn)
                {
                    continue;
                }
                if (thing is Filth)
                {
                    filth++;
                    continue;
                }
                if (thing.def.category == ThingCategory.Plant)
                {
                    plants++;
                    continue;
                }
                if (thing is Building)
                {
                    var b = new LedgerBuilding
                    {
                        Def = thing.def.defName,
                        MapId = map.uniqueID,
                        Cell = CellString(thing.Position),
                        Stuff = thing.Stuff != null ? thing.Stuff.defName : null,
                        Faction = thing.Faction != null ? thing.Faction.Name : null,
                        HitPoints = thing.HitPoints,
                        MaxHitPoints = thing.MaxHitPoints,
                    };
                    QualityCategory quality;
                    if (thing.TryGetQuality(out quality))
                    {
                        b.Quality = quality.ToString();
                    }
                    snapshot.Buildings.Add(b);
                    IBillGiver giver = thing as IBillGiver;
                    if (giver != null && giver.BillStack != null)
                    {
                        foreach (Bill bill in giver.BillStack.Bills)
                        {
                            if (bill == null || bill.recipe == null)
                            {
                                continue;
                            }
                            snapshot.Bills.Add(new LedgerBill
                            {
                                MapId = map.uniqueID,
                                Cell = CellString(thing.Position),
                                TableDef = thing.def.defName,
                                Recipe = bill.recipe.defName,
                                TargetCount = bill is Bill_Production ? ((Bill_Production)bill).targetCount : 0,
                                Suspended = bill.suspended,
                            });
                        }
                    }
                }
                else if (thing.def.category == ThingCategory.Item)
                {
                    LedgerItemGroup grouped = FindGroup(snapshot.Items, thing.def.defName, thing.Stuff != null ? thing.Stuff.defName : null, map.uniqueID);
                    grouped.Count += thing.stackCount;
                    itemTotal += thing.stackCount;
                }
                else
                {
                    other++;
                    continue;
                }
                digest.Append(thing.def.defName).Append('|').Append(thing.Position.x).Append(',').Append(thing.Position.z)
                    .Append('|').Append(thing.stackCount).Append('|').Append(thing.HitPoints).Append(';');
            }
            entry.LayoutHash = Sha256Hex(Encoding.UTF8.GetBytes(digest.ToString()));
            entry.FilthCount = filth;
            entry.PlantCount = plants;
            entry.UnreportedThingCount = other;

            if (map.mapPawns != null && map.mapPawns.AllPawnsSpawned != null)
            {
                foreach (Pawn pawn in map.mapPawns.AllPawnsSpawned)
                {
                    CollectPawn(snapshot, pawn, map, faction);
                }
            }
            // 这块领地的摘要（世界层只读这个，不反推地图细节）。
            // 镜像图跳过：它不是本机的领地，它的数字由它的主人上报。
            if (!MapMirror.IsMirror(map))
            {
                LedgerTerritorySummary summary = BuildSummaryNumbers(map, faction, itemTotal);
                if (summary != null)
                {
                    snapshot.Summaries.Add(summary);
                }
            }
        }

        private static LedgerItemGroup FindGroup(List<LedgerItemGroup> items, string def, string stuff, int mapId)
        {
            for (int i = 0; i < items.Count; i++)
            {
                LedgerItemGroup g = items[i];
                if (g.Def == def && g.Stuff == stuff && g.MapId == mapId)
                {
                    return g;
                }
            }
            var created = new LedgerItemGroup { Def = def, Stuff = stuff, MapId = mapId };
            items.Add(created);
            return created;
        }

        private static void CollectPawn(LedgerSnapshot snapshot, Pawn pawn, Map map, Faction faction)
        {
            if (pawn == null || pawn.Dead || pawn.def == null)
            {
                return;
            }
            bool mine = pawn.Faction == faction;
            bool animal = pawn.RaceProps != null && pawn.RaceProps.Animal;
            bool guestOfMine = pawn.guest != null && pawn.guest.HostFaction == faction;
            if (!mine && !animal && !guestOfMine)
            {
                return;
            }
            var p = new LedgerPawn
            {
                LoadId = pawn.ThingID,
                Name = pawn.Name != null ? pawn.Name.ToStringFull : pawn.LabelShort,
                Kind = pawn.def.defName,
                Gender = pawn.gender.ToString(),
                Age = pawn.ageTracker != null ? pawn.ageTracker.AgeBiologicalYearsFloat : 0f,
                Faction = pawn.Faction != null ? pawn.Faction.Name : null,
                FactionId = pawn.Faction != null ? pawn.Faction.loadID : -1,
                MapId = pawn.Spawned ? map.uniqueID : -1,
                Cell = pawn.Spawned ? CellString(pawn.Position) : null,
                Downed = pawn.Downed,
                Dead = pawn.Dead,
                IsColonist = pawn.IsColonist,
                IsAnimal = animal,
                Guest = guestOfMine,
                MentalState = pawn.MentalState != null && pawn.MentalState.def != null ? pawn.MentalState.def.defName : null,
                Traits = new List<string>(),
                Skills = new List<LedgerSkill>(),
                Hediffs = new List<LedgerHediff>(),
                Injuries = new List<LedgerHediff>(),
                Needs = new List<LedgerNeed>(),
                Apparel = new List<string>(),
                Inventory = new List<string>(),
                Relations = new List<LedgerRelation>(),
            };
            if (pawn.story != null && pawn.story.traits != null && pawn.story.traits.allTraits != null)
            {
                foreach (Trait trait in pawn.story.traits.allTraits)
                {
                    if (trait != null && trait.def != null)
                    {
                        p.Traits.Add(trait.def.defName + ":" + trait.Degree);
                    }
                }
            }
            if (pawn.skills != null && pawn.skills.skills != null)
            {
                foreach (SkillRecord skill in pawn.skills.skills)
                {
                    if (skill == null || skill.def == null || skill.TotallyDisabled)
                    {
                        continue;
                    }
                    p.Skills.Add(new LedgerSkill { Def = skill.def.defName, Level = skill.levelInt, Passion = skill.passion.ToString() });
                }
            }
            if (pawn.health != null && pawn.health.hediffSet != null && pawn.health.hediffSet.hediffs != null)
            {
                foreach (Hediff hediff in pawn.health.hediffSet.hediffs)
                {
                    if (hediff == null || hediff.def == null)
                    {
                        continue;
                    }
                    p.Hediffs.Add(new LedgerHediff
                    {
                        Def = hediff.def.defName,
                        Part = hediff.Part != null ? hediff.Part.def.defName : null,
                        Severity = hediff.Severity,
                    });
                    if (hediff is Hediff_Injury)
                    {
                        p.Injuries.Add(new LedgerHediff
                        {
                            Def = hediff.def.defName,
                            Part = hediff.Part != null ? hediff.Part.def.defName : null,
                            Severity = hediff.Severity,
                        });
                    }
                }
            }
            if (pawn.needs != null && pawn.needs.AllNeeds != null)
            {
                foreach (Need need in pawn.needs.AllNeeds)
                {
                    if (need == null || need.def == null)
                    {
                        continue;
                    }
                    p.Needs.Add(new LedgerNeed { Def = need.def.defName, Level = need.CurLevel });
                }
            }
            if (pawn.equipment != null && pawn.equipment.Primary != null)
            {
                p.Weapon = DescribeThing(pawn.equipment.Primary);
            }
            if (pawn.apparel != null && pawn.apparel.WornApparel != null)
            {
                foreach (Apparel app in pawn.apparel.WornApparel)
                {
                    if (app != null && app.def != null)
                    {
                        p.Apparel.Add(DescribeThing(app));
                    }
                }
            }
            if (pawn.inventory != null && pawn.inventory.innerContainer != null)
            {
                foreach (Thing thing in pawn.inventory.innerContainer)
                {
                    if (thing != null && thing.def != null)
                    {
                        p.Inventory.Add(thing.def.defName + "x" + thing.stackCount + (thing.Stuff != null ? "/" + thing.Stuff.defName : ""));
                    }
                }
            }
            if (pawn.relations != null && pawn.relations.DirectRelations != null)
            {
                foreach (DirectPawnRelation rel in pawn.relations.DirectRelations)
                {
                    if (rel == null || rel.otherPawn == null || rel.def == null)
                    {
                        continue;
                    }
                    p.Relations.Add(new LedgerRelation
                    {
                        Relation = rel.def.defName,
                        Other = rel.otherPawn.Name != null ? rel.otherPawn.Name.ToStringShort : rel.otherPawn.LabelShort,
                        OtherId = rel.otherPawn.ThingID,
                        Opinion = pawn.relations.OpinionOf(rel.otherPawn),
                    });
                }
            }
            snapshot.Pawns.Add(p);
        }

        private static string DescribeThing(Thing thing)
        {
            var sb = new StringBuilder();
            sb.Append(thing.def.defName);
            if (thing.Stuff != null)
            {
                sb.Append('/').Append(thing.Stuff.defName);
            }
            QualityCategory quality;
            if (thing.TryGetQuality(out quality))
            {
                sb.Append('/').Append(quality);
            }
            if (thing.HitPoints < thing.MaxHitPoints)
            {
                sb.Append("/hp").Append(thing.HitPoints);
            }
            return sb.ToString();
        }

        private static void CollectQuests(LedgerSnapshot snapshot)
        {
            if (Find.QuestManager == null || Find.QuestManager.QuestsListForReading == null)
            {
                return;
            }
            foreach (Quest quest in Find.QuestManager.QuestsListForReading)
            {
                if (quest == null)
                {
                    continue;
                }
                snapshot.Quests.Add(new LedgerQuest
                {
                    Name = quest.name,
                    State = quest.State.ToString(),
                    TicksUntilExpiry = quest.TicksUntilExpiry,
                    Accepter = quest.AccepterPawnLabelCap,
                });
            }
        }

        private static void CollectResearch(LedgerSnapshot snapshot)
        {
            if (Find.ResearchManager == null)
            {
                return;
            }
            foreach (ResearchProjectDef def in DefDatabase<ResearchProjectDef>.AllDefsListForReading)
            {
                if (def != null && def.IsFinished)
                {
                    snapshot.ResearchDone.Add(def.defName);
                }
            }
        }

        private static string CurrentResearch()
        {
            if (Find.ResearchManager == null)
            {
                return null;
            }
            // currentProj lives on the runtime ResearchManager but is missing from the 1.7.5011
            // reference assembly; read it reflectively instead of guessing another API name.
            System.Reflection.FieldInfo field = Find.ResearchManager.GetType().GetField("currentProj",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            ResearchProjectDef def = field != null ? field.GetValue(Find.ResearchManager) as ResearchProjectDef : null;
            return def != null ? def.defName : null;
        }

        private static void CollectRelations(LedgerSnapshot snapshot, Faction faction)
        {
            if (Find.FactionManager == null || Find.FactionManager.AllFactionsListForReading == null)
            {
                return;
            }
            foreach (Faction other in Find.FactionManager.AllFactionsListForReading)
            {
                if (other == null || other == faction || other.def == null || other.def.hidden)
                {
                    continue;
                }
                FactionRelation relation = other.RelationWith(faction, false);
                snapshot.Relations.Add(new LedgerFactionRelation
                {
                    Name = other.Name,
                    Def = other.def.defName,
                    Kind = other.RelationKindWith(faction).ToString(),
                    Goodwill = relation != null ? relation.baseGoodwill : 0,
                });
            }
        }

        private static string CellString(IntVec3 cell)
        {
            return cell.x + "," + cell.z;
        }
        /// <summary>Compare today's ledger file with yesterday's and write f&lt;id&gt;-d&lt;day&gt;.diff.json.</summary>
        private static void WriteDailyDiff(int factionId, int day, string curPath, string prevPath, int baseDay)
        {
            string dir = LedgerDir();
            if (!File.Exists(prevPath))
            {
                RimLog.Message(Prefix + " ledger diff skipped faction=" + factionId + " day=" + day + " reason=no baseline state");
                return;
            }
            try
            {
                using (JsonDocument cur = JsonDocument.Parse(File.ReadAllBytes(curPath)))
                using (JsonDocument prev = JsonDocument.Parse(File.ReadAllBytes(prevPath)))
                {
                    var diff = new LedgerDailyDiff
                    {
                        FactionId = factionId,
                        Day = day,
                        FromDay = baseDay > 0 ? baseDay : day - 1,
                        PawnsAdded = new List<string>(),
                        PawnsRemoved = new List<string>(),
                        InjuriesAdded = new List<string>(),
                        InjuriesGone = new List<string>(),
                        ItemsDelta = new Dictionary<string, int>(),
                        CarriedDelta = new Dictionary<string, int>(),
                        BuildingsDelta = new Dictionary<string, int>(),
                    };

                    Dictionary<string, string> curPawns = DiffPawnNames(cur.RootElement);
                    Dictionary<string, string> prevPawns = DiffPawnNames(prev.RootElement);
                    foreach (KeyValuePair<string, string> kv in curPawns)
                    {
                        if (!prevPawns.ContainsKey(kv.Key))
                        {
                            diff.PawnsAdded.Add(kv.Value + " [" + kv.Key + "]");
                        }
                    }
                    foreach (KeyValuePair<string, string> kv in prevPawns)
                    {
                        if (!curPawns.ContainsKey(kv.Key))
                        {
                            diff.PawnsRemoved.Add(kv.Value + " [" + kv.Key + "]");
                        }
                    }

                    Dictionary<string, List<string>> curInj = DiffPawnInjuries(cur.RootElement);
                    Dictionary<string, List<string>> prevInj = DiffPawnInjuries(prev.RootElement);
                    foreach (KeyValuePair<string, List<string>> kv in curInj)
                    {
                        List<string> before;
                        prevInj.TryGetValue(kv.Key, out before);
                        string name = curPawns.ContainsKey(kv.Key) ? curPawns[kv.Key] : kv.Key;
                        foreach (string inj in kv.Value)
                        {
                            if (before == null || !before.Contains(inj))
                            {
                                diff.InjuriesAdded.Add(name + ": " + inj);
                            }
                        }
                    }
                    foreach (KeyValuePair<string, List<string>> kv in prevInj)
                    {
                        List<string> now;
                        curInj.TryGetValue(kv.Key, out now);
                        string name = prevPawns.ContainsKey(kv.Key) ? prevPawns[kv.Key] : kv.Key;
                        foreach (string inj in kv.Value)
                        {
                            if (now == null || !now.Contains(inj))
                            {
                                diff.InjuriesGone.Add(name + ": " + inj);
                            }
                        }
                    }

                    AddDelta(diff.ItemsDelta, DiffItemTotals(prev.RootElement), DiffItemTotals(cur.RootElement));
                    AddDelta(diff.CarriedDelta, DiffCarriedTotals(prev.RootElement), DiffCarriedTotals(cur.RootElement));
                    AddDelta(diff.BuildingsDelta, DiffBuildingTotals(prev.RootElement), DiffBuildingTotals(cur.RootElement));

                    string outPath = Path.Combine(dir, "f" + factionId + "-d" + day + ".diff.json");
                    File.WriteAllBytes(outPath, JsonSerializer.SerializeToUtf8Bytes(diff, JsonOptions));
                    RimLog.Message(Prefix + " ledger diff faction=" + factionId + " day=" + day + " from=" + (baseDay > 0 ? baseDay : day - 1)
                        + " pawns=+" + diff.PawnsAdded.Count + "/-" + diff.PawnsRemoved.Count
                        + " inj=+" + diff.InjuriesAdded.Count + "/-" + diff.InjuriesGone.Count
                        + " items=" + DescribeDelta(diff.ItemsDelta)
                        + " carried=" + DescribeDelta(diff.CarriedDelta)
                        + " buildings=" + DescribeDelta(diff.BuildingsDelta)
                        + " path=" + outPath);
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " ledger diff failed faction=" + factionId + " day=" + day + ": " + e.Message);
            }
        }

        private static string DescribeDelta(Dictionary<string, int> delta)
        {
            int up = 0, down = 0;
            foreach (int v in delta.Values)
            {
                if (v > 0) up++;
                else if (v < 0) down++;
            }
            return "+" + up + "/-" + down;
        }

        private static void AddDelta(Dictionary<string, int> target, Dictionary<string, int> before, Dictionary<string, int> after)
        {
            foreach (KeyValuePair<string, int> kv in after)
            {
                int old;
                before.TryGetValue(kv.Key, out old);
                int d = kv.Value - old;
                if (d != 0) target[kv.Key] = d;
            }
            foreach (KeyValuePair<string, int> kv in before)
            {
                if (!after.ContainsKey(kv.Key)) target[kv.Key] = -kv.Value;
            }
        }

        private static Dictionary<string, string> DiffPawnNames(JsonElement root)
        {
            var map = new Dictionary<string, string>();
            JsonElement arr;
            if (!root.TryGetProperty("Pawns", out arr) || arr.ValueKind != JsonValueKind.Array) return map;
            foreach (JsonElement p in arr.EnumerateArray())
            {
                string id = JsonStr(p, "LoadId");
                if (string.IsNullOrEmpty(id)) continue;
                string name = JsonStr(p, "Name");
                map[id] = string.IsNullOrEmpty(name) ? id : name;
            }
            return map;
        }

        private static Dictionary<string, List<string>> DiffPawnInjuries(JsonElement root)
        {
            var map = new Dictionary<string, List<string>>();
            JsonElement arr;
            if (!root.TryGetProperty("Pawns", out arr) || arr.ValueKind != JsonValueKind.Array) return map;
            foreach (JsonElement p in arr.EnumerateArray())
            {
                string id = JsonStr(p, "LoadId");
                if (string.IsNullOrEmpty(id)) continue;
                var list = new List<string>();
                JsonElement injuries;
                if (p.TryGetProperty("Injuries", out injuries) && injuries.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement h in injuries.EnumerateArray())
                    {
                        string def = JsonStr(h, "Def") ?? "?";
                        string part = JsonStr(h, "Part");
                        list.Add(part == null ? def : def + "@" + part);
                    }
                }
                if (list.Count > 0) map[id] = list;
            }
            return map;
        }

        private static Dictionary<string, int> DiffItemTotals(JsonElement root)
        {
            var map = new Dictionary<string, int>();
            JsonElement arr;
            if (!root.TryGetProperty("Items", out arr) || arr.ValueKind != JsonValueKind.Array) return map;
            foreach (JsonElement it in arr.EnumerateArray())
            {
                string def = JsonStr(it, "Def") ?? "?";
                string stuff = JsonStr(it, "Stuff");
                string key = string.IsNullOrEmpty(stuff) ? def : def + "/" + stuff;
                int count = JsonInt(it, "Count");
                int old;
                map.TryGetValue(key, out old);
                map[key] = old + count;
            }
            return map;
        }

        private static Dictionary<string, int> DiffBuildingTotals(JsonElement root)
        {
            var map = new Dictionary<string, int>();
            JsonElement arr;
            if (!root.TryGetProperty("Buildings", out arr) || arr.ValueKind != JsonValueKind.Array) return map;
            foreach (JsonElement b in arr.EnumerateArray())
            {
                string def = JsonStr(b, "Def") ?? "?";
                int old;
                map.TryGetValue(def, out old);
                map[def] = old + 1;
            }
            return map;
        }

        /// <summary>What each colonist carries: weapon + worn apparel + inventory. Keyed by def name.</summary>
        private static Dictionary<string, int> DiffCarriedTotals(JsonElement root)
        {
            var map = new Dictionary<string, int>();
            JsonElement arr;
            if (!root.TryGetProperty("Pawns", out arr) || arr.ValueKind != JsonValueKind.Array) return map;
            foreach (JsonElement p in arr.EnumerateArray())
            {
                string weapon = JsonStr(p, "Weapon");
                if (!string.IsNullOrEmpty(weapon)) Bump(map, DefOf(weapon), 1);
                JsonElement apparel;
                if (p.TryGetProperty("Apparel", out apparel) && apparel.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement a in apparel.EnumerateArray())
                    {
                        string s = a.GetString();
                        if (!string.IsNullOrEmpty(s)) Bump(map, DefOf(s), 1);
                    }
                }
                JsonElement inv;
                if (p.TryGetProperty("Inventory", out inv) && inv.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement a in inv.EnumerateArray())
                    {
                        string s = a.GetString();
                        if (string.IsNullOrEmpty(s)) continue;
                        int x = s.LastIndexOf('x');
                        if (x <= 0) { Bump(map, DefOf(s), 1); continue; }
                        int n;
                        if (!int.TryParse(s.Substring(x + 1), out n)) n = 1;
                        Bump(map, s.Substring(0, x), n);
                    }
                }
            }
            return map;
        }

        private static string DefOf(string s)
        {
            int slash = s.IndexOf('/');
            return slash > 0 ? s.Substring(0, slash) : s;
        }

        private static void Bump(Dictionary<string, int> map, string key, int n)
        {
            int old;
            map.TryGetValue(key, out old);
            map[key] = old + n;
        }

        private static string JsonStr(JsonElement e, string name)
        {
            JsonElement v;
            if (!e.TryGetProperty(name, out v)) return null;
            return v.ValueKind == JsonValueKind.String ? v.GetString() : (v.ValueKind == JsonValueKind.Null ? null : v.ToString());
        }

        private static int JsonInt(JsonElement e, string name)
        {
            JsonElement v;
            if (!e.TryGetProperty(name, out v)) return 0;
            int n;
            return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out n) ? n : 0;
        }

        /// <summary>财富是 long（大殖民地会超过 int）。</summary>
        private static long JsonLong(JsonElement e, string name)
        {
            JsonElement v;
            if (!e.TryGetProperty(name, out v)) return 0L;
            long n;
            return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out n) ? n : 0L;
        }

        /// <summary>战力是 float（kindDef.combatPower 是 float）。</summary>
        private static double JsonFloat(JsonElement e, string name)
        {
            JsonElement v;
            if (!e.TryGetProperty(name, out v)) return 0d;
            double n;
            return v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out n) ? n : 0d;
        }


    /// <summary>What changed for one faction between two ledger days.</summary>
    public sealed class LedgerDailyDiff
    {
        public int FactionId { get; set; }
        public int Day { get; set; }
        public int FromDay { get; set; }
        public List<string> PawnsAdded { get; set; }
        public List<string> PawnsRemoved { get; set; }
        public List<string> InjuriesAdded { get; set; }
        public List<string> InjuriesGone { get; set; }
        public Dictionary<string, int> ItemsDelta { get; set; }
        public Dictionary<string, int> CarriedDelta { get; set; }
        public Dictionary<string, int> BuildingsDelta { get; set; }
    }

    }


    public sealed class LedgerSnapshot
    {
        public int Proto { get; set; }
        public string Colony { get; set; }
        public int FactionId { get; set; }
        public string FactionDef { get; set; }
        public int Day { get; set; }
        public int TicksAbs { get; set; }
        public long SentAtMs { get; set; }
        public string PrevHash { get; set; }
        public string Seed { get; set; }
        public string ResearchProject { get; set; }
        public List<LedgerMap> Maps { get; set; }
        public List<LedgerPawn> Pawns { get; set; }
        public List<LedgerBuilding> Buildings { get; set; }
        public List<LedgerItemGroup> Items { get; set; }
        public List<LedgerBill> Bills { get; set; }
        public List<LedgerQuest> Quests { get; set; }
        public List<string> ResearchDone { get; set; }
        public List<LedgerFactionRelation> Relations { get; set; }
        public List<string> Excluded { get; set; }

        /// <summary>
        /// 各领地上报的摘要（地块级）。世界层显示据点财富/人口/库存/战力只读这里，
        /// 不从地图细节反推。一个领地一条，跟着原来那份整快照一起走（消息 12/13，没有新通道）。
        /// </summary>
        public List<LedgerTerritorySummary> Summaries { get; set; }
    }

    /// <summary>
    /// 一块领地的摘要。字段都是"领地主人自己算出来的"，世界层只负责显示。
    /// 每个领地约 200 字节 JSON（含键名），一份快照里通常只有一两条。
    /// </summary>
    public sealed class LedgerTerritorySummary
    {
        /// <summary>领地归属（宿主解析时用连接背后的真实派系覆盖，不信上报值）。</summary>
        public int FactionId { get; set; }

        /// <summary>世界地图地块号。世界层按这个号和据点对上。</summary>
        public int TileId { get; set; }

        /// <summary>本机地图 id（同一局内唯一，跨端没有意义）。</summary>
        public int MapId { get; set; }

        /// <summary>据点名（世界层显示的标题）。</summary>
        public string Name { get; set; }

        /// <summary>财富：map.wealthWatcher.WealthTotal。</summary>
        public long Wealth { get; set; }

        /// <summary>人口：站在图上的本派系殖民者（含倒地，不含死亡）。</summary>
        public int Population { get; set; }

        /// <summary>库存量：图上所有物品的堆叠数之和。</summary>
        public int ItemCount { get; set; }

        /// <summary>战力：自己人（人形）+ 自己驯养动物的 kindDef.combatPower 之和。</summary>
        public float CombatPower { get; set; }

        /// <summary>这份摘要是什么时候算的（UTC 毫秒）。</summary>
        public long SentAtMs { get; set; }
    }

    public sealed class LedgerMap
    {
        public int MapId { get; set; }
        public int TileId { get; set; }
        public string Size { get; set; }
        public string Biome { get; set; }
        public string Weather { get; set; }
        public string Season { get; set; }
        public string Parent { get; set; }
        public bool IsPlayerHome { get; set; }
        public long Wealth { get; set; }
        public List<string> Conditions { get; set; }
        public string LayoutHash { get; set; }
        public int FilthCount { get; set; }
        public int PlantCount { get; set; }
        public int UnreportedThingCount { get; set; }
    }

    public sealed class LedgerPawn
    {
        public string LoadId { get; set; }
        public string Name { get; set; }
        public string Kind { get; set; }
        public string Gender { get; set; }
        public float Age { get; set; }
        public string Faction { get; set; }
        public int FactionId { get; set; }
        public int MapId { get; set; }
        public string Cell { get; set; }
        public bool Downed { get; set; }
        public bool Dead { get; set; }
        public bool IsColonist { get; set; }
        public bool IsAnimal { get; set; }
        public bool Guest { get; set; }
        public string MentalState { get; set; }
        public List<string> Traits { get; set; }
        public List<LedgerSkill> Skills { get; set; }
        public List<LedgerHediff> Hediffs { get; set; }
        public List<LedgerHediff> Injuries { get; set; }
        public List<LedgerNeed> Needs { get; set; }
        public string Weapon { get; set; }
        public List<string> Apparel { get; set; }
        public List<string> Inventory { get; set; }
        public List<LedgerRelation> Relations { get; set; }
    }

    public sealed class LedgerSkill
    {
        public string Def { get; set; }
        public int Level { get; set; }
        public string Passion { get; set; }
    }

    public sealed class LedgerHediff
    {
        public string Def { get; set; }
        public string Part { get; set; }
        public float Severity { get; set; }
    }

    public sealed class LedgerNeed
    {
        public string Def { get; set; }
        public float Level { get; set; }
    }

    public sealed class LedgerRelation
    {
        public string Relation { get; set; }
        public string Other { get; set; }
        public string OtherId { get; set; }
        public int Opinion { get; set; }
    }

    public sealed class LedgerBuilding
    {
        public string Def { get; set; }
        public int MapId { get; set; }
        public string Cell { get; set; }
        public string Stuff { get; set; }
        public string Faction { get; set; }
        public int HitPoints { get; set; }
        public int MaxHitPoints { get; set; }
        public string Quality { get; set; }
    }

    public sealed class LedgerItemGroup
    {
        public string Def { get; set; }
        public string Stuff { get; set; }
        public int MapId { get; set; }
        public int Count { get; set; }
    }

    public sealed class LedgerBill
    {
        public int MapId { get; set; }
        public string Cell { get; set; }
        public string TableDef { get; set; }
        public string Recipe { get; set; }
        public int TargetCount { get; set; }
        public bool Suspended { get; set; }
    }

    public sealed class LedgerQuest
    {
        public string Name { get; set; }
        public string State { get; set; }
        public int TicksUntilExpiry { get; set; }
        public string Accepter { get; set; }
    }

    public sealed class LedgerFactionRelation
    {
        public string Name { get; set; }
        public string Def { get; set; }
        public string Kind { get; set; }
        public int Goodwill { get; set; }
    }
}
