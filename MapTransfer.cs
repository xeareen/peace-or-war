using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using PeaceOrWar.Net;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace PeaceOrWar
{
    /// <summary>
    /// Cargo for the existing 45/46/47 pipe when Kind == "map".
    ///
    /// This class moves bytes and stores bytes. It deliberately does NOT:
    ///   - create, load, add to Current.Game.Maps, or tick any Map;
    ///   - touch WorldPawns, saves, or ProgramState;
    ///   - define a new message id, a new chunk size, or a new transfer window.
    ///
    /// Loading the received fragment into a second Map is 2b and is decided separately:
    /// it changes game state, so it needs the "A side does zero autonomous work / no ticking"
    /// guardrails written first. Everything here is reversible by deleting a file.
    /// </summary>
    public static class MapTransfer
    {
        private const string Prefix = "[PeaceOrWar]";
        private const int ChunkBytes = 32 * 1024;
        private const int MaxPayloadBytes = 64 * 1024 * 1024;

        private static int _revision = 7900;
        private static bool _autoSend;
        private static bool _autoDone;
        private static long _waitStartMs;

        /// <summary>已经收下的回程包 (label#sender#tile)。回程包是广播的，去重防影子。</summary>
        private static readonly Dictionary<string, long> _returnSeen = new Dictionary<string, long>();

        /// <summary>
        /// 已经落地过的部队包 (label#sender#tile)。口径与 <see cref="_returnSeen"/> 完全一致：
        /// 按 label 认、不按 revision 认（重发一定换 revision，按 revision 认就是每重发一次多收一批影子人）。
        /// 只把**成功落地**的那一批记进来：落地失败 / 回滚掉的不记，这样重发还有第二次机会。
        /// </summary>
        private static readonly Dictionary<string, long> _troopsSeen = new Dictionary<string, long>();

        /// <summary>
        /// 每一批货一个递增号，拼进 label。必须是"首发时定死、重发时不变"，
        /// 否则重发会被对面当成新包收第二份；也不能省掉，否则同一地块两批货撞同一个
        /// label，后一批会被对面当重复包整批丢掉 —— 人就此消失。
        /// </summary>
        private static int _batchSeq;

        private static int NextBatch()
        {
            _batchSeq++;
            if (_batchSeq > 100000)
            {
                _batchSeq = 1;
            }
            return _batchSeq;
        }

        /// <summary>Cargo shipped by the command-line / debug entry until 2b makes B save a real colony.</summary>
        private const string BundledCargoFile = "map-roundtrip-withparent.xml";

        /// <summary>Mods\PeaceOrWar — the assembly lives in Mods\PeaceOrWar\1.7\Assemblies.</summary>
        internal static string ModRoot()
        {
            string asm = typeof(MapTransfer).Assembly.Location;
            if (string.IsNullOrEmpty(asm))
            {
                return null;
            }
            string dir = Path.GetDirectoryName(asm);
            if (string.IsNullOrEmpty(dir))
            {
                return null;
            }
            return Path.GetFullPath(Path.Combine(dir, "..", ".."));
        }

        internal static string InboxDir()
        {
            string root = ModRoot();
            if (root == null)
            {
                return null;
            }
            string dir = Path.Combine(root, "map-inbox");
            Directory.CreateDirectory(dir);
            return dir;
        }

        public static void EnableAutoSend()
        {
            _autoSend = true;
        }

        /// <summary>
        /// Command-line / debug driver. Sends the sender's OWN colony, once, when it exists.
        /// Side-agnostic on purpose: whoever holds the map is the authority for it, so either end
        /// may be the one that ships its colony.
        /// </summary>
        internal static void TickAutoSend()
        {
            // 交接台账对账：不依赖调试用的 _autoSend 闸门，所以放在它前面。
            // 这一份只管"谁已经收尾、谁该放弃了"，不发包 —— 重发是 DeliveryAck 的活。
            HandoverTick();
            if (!_autoSend || _autoDone)
            {
                return;
            }
            if (!Session.IsActive)
            {
                return;
            }
            Map colony = CurrentColony();
            if (colony == null)
            {
                _waitStartMs = 0L;
                return;
            }
            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (_waitStartMs == 0L)
            {
                _waitStartMs = now;
                RimLog.Message(Prefix + " map xfer armed on colony index=" + colony.Index + ", waiting 8s for it to settle");
                return;
            }
            if (now - _waitStartMs < 8000L)
            {
                return;
            }
            if (!_colonySent)
            {
                _colonySent = true;
                RimLog.Message(Prefix + " map xfer auto: sending colony");
                PublishCurrentColony();
                return;
            }
            // the same arming also ships the troops, 12 s later, so one run exercises both cargoes
            if (now - _waitStartMs < 20000L)
            {
                return;
            }
            _autoDone = true;
            RimLog.Message(Prefix + " map xfer auto: handing over troops");
            PublishLocalTroops();
        }

        private static bool _colonySent;

        internal static Map CurrentColony()
        {
            // Find.AnyPlayerHomeMap walks Current.Game.Maps; before a game exists it throws, and
            // this is called every frame from the poll patches. Guard, and log at most once.
            if (Current.Game == null || Current.ProgramState != ProgramState.Playing)
            {
                return null;
            }
            try
            {
                Map home = Find.AnyPlayerHomeMap;
                if (home != null)
                {
                    return home;
                }
                Map cur = Find.CurrentMap;
                if (cur != null && cur.IsPlayerHome)
                {
                    return cur;
                }
            }
            catch (Exception e)
            {
                if (!_colonyLookupWarned)
                {
                    _colonyLookupWarned = true;
                    RimLog.Error(Prefix + " map xfer colony lookup failed (logged once): " + e.Message);
                }
            }
            return null;
        }

        private static bool _colonyLookupWarned;

        internal static void PublishCurrentColony()
        {
            Map colony = CurrentColony();
            if (colony == null)
            {
                RimLog.Error(Prefix + " map xfer: no player colony on this end, nothing to send");
                return;
            }
            if (MapMirror.IsMirror(colony))
            {
                RimLog.Error(Prefix + " map xfer: refusing to send a mirrored map back (it belongs to a peer)");
                return;
            }
            string dir = OutboxDir();
            if (dir == null)
            {
                RimLog.Error(Prefix + " map xfer: no mod root");
                return;
            }
            string path = Path.Combine(dir, "colony-" + colony.uniqueID + "-" +
                                                 DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".xml");
            if (!SaveMapToFile(colony, path))
            {
                return;
            }
            string refs = BuildRefs(colony);
            PublishFile(path, "COLONY" + colony.uniqueID, refs);
        }

        /// <summary>
        /// The map this end owns at a given world tile, or null. Walks the local settlements and
        /// asks each one for its map — never guesses from CurrentMap, and never returns a mirror
        /// (a mirror belongs to a peer, so it is not ours to ship back).
        /// </summary>
        internal static Map ColonyAt(int tileId)
        {
            if (tileId < 0 || Current.Game == null || Find.WorldObjects == null)
            {
                return null;
            }
            try
            {
                List<Settlement> all = Find.WorldObjects.Settlements;
                if (all == null)
                {
                    return null;
                }
                for (int i = 0; i < all.Count; i++)
                {
                    Settlement s = all[i];
                    if (s == null || s.Destroyed || s.Tile.tileId != tileId)
                    {
                        continue;
                    }
                    Map m = s.Map;
                    if (m != null && !MapMirror.IsMirror(m))
                    {
                        return m;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter: tile lookup failed tile=" + tileId + ": " + e.Message);
            }
            return null;
        }

        /// <summary>
        /// Ship the map of the settlement at <paramref name="tileId"/>. This is the answer to an
        /// IdMapEnterRequest: the owner of that tile sends its own map, not just any colony.
        /// </summary>
        internal static void PublishColonyAt(int tileId, string label)
        {
            PublishColonyAt(tileId, label, 0);
        }

        /// <summary>
        /// 同上，但指定收件人：<paramref name="targetFactionId"/> 是提出要图的那一方。
        /// 0 表示不知道（退回广播，老路径用）。
        /// </summary>
        internal static void PublishColonyAt(int tileId, string label, int targetFactionId)
        {
            Map colony = ColonyAt(tileId);
            if (colony == null)
            {
                RimLog.Error(Prefix + " map enter: no map of mine at tile=" + tileId +
                             " — nothing shipped (the settlement has no map on this end)");
                return;
            }
            string dir = OutboxDir();
            if (dir == null)
            {
                RimLog.Error(Prefix + " map enter: no mod root, map not sent");
                return;
            }
            string path = Path.Combine(dir, "enter-" + tileId + "-" +
                                                 DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".xml");
            if (!SaveMapToFile(colony, path))
            {
                return;
            }
            string refs = BuildRefs(colony);
            RimLog.Message(Prefix + " map enter: shipping map tile=" + tileId + " index=" + colony.Index +
                           " label=" + label + " to=" + targetFactionId);
            PublishFile(path, label, refs, "map", tileId, "", "", targetFactionId);
        }

        /// <summary>
        /// Identity of everything the fragment will refer to. Only two reference kinds exist in a
        /// pawn/map fragment (probe 2: Faction_16, Ideo_8), and loadID alone is not identity: two
        /// different worlds can hand out the same number. The receiver compares these strings with
        /// its own objects before it is allowed to load anything.
        /// </summary>
        internal static string BuildRefs(Map map)
        {
            try
            {
                Dictionary<int, string> factions = new Dictionary<int, string>();
                Dictionary<int, string> ideos = new Dictionary<int, string>();

                if (map.info != null && map.info.parent != null && map.info.parent.Faction != null)
                {
                    Faction pf = map.info.parent.Faction;
                    factions[pf.loadID] = (pf.def != null ? pf.def.defName : "?") + "~" + pf.Name;
                }
                List<Pawn> pawns = map.mapPawns.AllPawns;
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null)
                    {
                        continue;
                    }
                    if (p.Faction != null)
                    {
                        factions[p.Faction.loadID] = (p.Faction.def != null ? p.Faction.def.defName : "?") +
                                                     "~" + p.Faction.Name;
                    }
                    Ideo idea = p.Ideo;
                    if (idea != null)
                    {
                        ideos[idea.id] = idea.name ?? "?";
                    }
                }

                string text = "";
                foreach (KeyValuePair<int, string> kv in factions)
                {
                    text += "F|" + kv.Key + "|" + kv.Value + ";";
                }                foreach (KeyValuePair<int, string> kv in ideos)
                {
                    text += "I|" + kv.Key + "|" + kv.Value + ";";
                }
                RimLog.Message(Prefix + " map xfer refs factions=" + factions.Count + " ideos=" + ideos.Count);
                return text;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer refs build failed (receiver will skip validation): " + e);
                return "";
            }
        }

        /// <summary>
        /// Refuse to load when a reference cannot be proven to point at the same thing. Three
        /// outcomes, all logged: ok / missing (no object with that loadID here) / mismatch (same
        /// number, different content). Missing-or-mismatch means the fragment would silently
        /// attach to the wrong faction or ideoligion, so it is not loaded at all.
        /// </summary>
        internal static bool ValidateRefs(string refs, out string report)
        {
            report = "";
            if (string.IsNullOrEmpty(refs))
            {
                report = "absent";
                return true;
            }
            try
            {
                string[] parts = refs.Split(';');
                int okCount = 0;
                int bad = 0;
                int missing = 0;
                for (int i = 0; i < parts.Length; i++)
                {
                    string part = parts[i];
                    if (string.IsNullOrEmpty(part))
                    {
                        continue;
                    }
                    string[] f = part.Split('|');
                    if (f.Length < 3)
                    {
                        continue;
                    }
                    string kind = f[0];
                    int loadId;
                    if (!int.TryParse(f[1], out loadId))
                    {
                        continue;
                    }
                    string identity = f[2];
                    if (kind == "F")
                    {
                        string remoteDef = identity;
                        string remoteName = "";
                        int tilde = identity.IndexOf('~');
                        if (tilde >= 0)
                        {
                            remoteDef = identity.Substring(0, tilde);
                            remoteName = identity.Substring(tilde + 1);
                        }
                        Faction local = null;
                        foreach (Faction cand in Find.FactionManager.AllFactionsListForReading)
                        {
                            if (cand != null && cand.loadID == loadId)
                            {
                                local = cand;
                                break;
                            }
                        }
                        if (local == null)
                        {
                            report += " missing-faction " + loadId + "=" + identity + ";";
                            missing++;
                            continue;
                        }
                        string localDef = local.def != null ? local.def.defName : "?";
                        if (localDef != remoteDef || local.Name != remoteName)
                        {
                            report += " MISMATCH faction " + loadId + " remote=" + remoteDef + "~" + remoteName +
                                      " local=" + localDef + "~" + local.Name + ";";
                            bad++;
                            continue;
                        }
                        okCount++;
                    }
                    else if (kind == "I")
                    {
                        Ideo local = null;
                        foreach (Ideo cand in Find.IdeoManager.IdeosListForReading)
                        {
                            if (cand != null && cand.id == loadId)
                            {
                                local = cand;
                                break;
                            }
                        }
                        if (local == null)
                        {
                            report += " missing-ideo " + loadId + "=" + identity + ";";
                            missing++;
                            continue;
                        }
                        if ((local.name ?? "?") != identity)
                        {
                            report += " mismatch ideo " + loadId + " remote=" + identity + " local=" + (local.name ?? "?") + ";";
                            bad++;
                            continue;
                        }
                        okCount++;
                    }
                }
                report = "ok=" + okCount + " mismatch=" + bad + " missing=" + missing + report;
                // Only a MISMATCH is fatal: same number, different content would silently attach the
                // fragment to the wrong faction or ideoligion. A missing one cannot mislink — the
                // peer legitimately has an ideoligion this end has never heard of — so it is
                // reported loudly and allowed through.
                return bad == 0;
            }
            catch (Exception e)
            {
                report = "threw " + e.Message;
                return false;
            }
        }

        internal static string OutboxDir()
        {
            string root = ModRoot();
            if (root == null)
            {
                return null;
            }
            string dir = Path.Combine(root, "map-outbox");
            Directory.CreateDirectory(dir);
            return dir;
        }

        /// <summary>
        /// Shape "P" from probe 4: the map's world parent first, then the map itself. That is the
        /// only one of the three shapes whose load finished (shape D/M died in
        /// MapPlantGrowthRateCalculator.BuildFor -> Map.get_Biome), so this is not a free choice.
        /// </summary>
        internal static bool SaveMapToFile(Map map, string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                List<WorldObject> parents = new List<WorldObject>();
                if (map.info != null && map.info.parent != null)
                {
                    parents.Add(map.info.parent);
                }
                Scribe.saver.InitSaving(path, "peaceorwarMapFragment");
                Scribe_Collections.Look(ref parents, "parents", LookMode.Deep);
                Map m = map;
                Scribe_Deep.Look(ref m, "map");
                Scribe.saver.FinalizeSaving();
                long size = new FileInfo(path).Length;
                RimLog.Message(Prefix + " map xfer saved colony index=" + map.Index + " bytes=" + size + " file=" + path);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer save failed: " + e);
                return false;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }

        internal static void PublishBundledCargo()
        {
            string root = ModRoot();
            if (root == null)
            {
                RimLog.Error(Prefix + " map xfer no mod root, cargo not sent");
                return;
            }
            PublishFile(Path.Combine(root, BundledCargoFile), "MAP1");
        }

        internal static void PublishFile(string path, string label)
        {
            PublishFile(path, label, "", "map");
        }

        internal static void PublishFile(string path, string label, string refs)
        {
            PublishFile(path, label, refs, "map");
        }

        internal static void PublishFile(string path, string label, string refs, string kind)
        {
            PublishFile(path, label, refs, kind, -1);
        }

        internal static void PublishFile(string path, string label, string refs, string kind, int tile)
        {
            PublishFile(path, label, refs, kind, tile, "");
        }

        /// <summary>intent 只在 kind=="troops" 时有意义（"visit"/"attack"），见 CaravanManifest.Intent。</summary>
        internal static void PublishFile(string path, string label, string refs, string kind, int tile, string intent)
        {
            PublishFile(path, label, refs, kind, tile, intent, "", 0);
        }

        /// <summary>reason / targetFactionId 只在 kind=="return" 时有意义。</summary>
        /// <returns>
        /// true = 包头 + 所有分块 + 结束包都真的交给了传输层。
        /// 以前这个方法什么也不返回，调用方以为"发出去了"，其实一个字节都没出去也能走到下一步
        /// （marker 是 2026-12-03 的"部队已移交，等对方确认"——对面什么也没收到）。
        /// </returns>
        internal static bool PublishFile(string path, string label, string refs, string kind, int tile, string intent,
                                         string reason, int targetFactionId)
        {
            try
            {
                if (!File.Exists(path))
                {
                    RimLog.Error(Prefix + " map xfer cargo missing " + path);
                    return false;
                }
                byte[] bytes = File.ReadAllBytes(path);
                if (bytes.Length <= 0 || bytes.Length > MaxPayloadBytes)
                {
                    RimLog.Error(Prefix + " map xfer cargo size out of range bytes=" + bytes.Length);
                    return false;
                }
                int chunks = (bytes.Length + ChunkBytes - 1) / ChunkBytes;
                int rev = ++_revision;
                string sha = ShaHex(bytes);
                int fid = FactionState.LocalFactionId();
                RimLog.Message(Prefix + " map xfer header label=" + label + " rev=" + rev + " faction=" + fid +
                               " bytes=" + bytes.Length + " chunks=" + chunks + " sha=" + sha.Substring(0, 8) +
                               " tile=" + tile + " to=" + targetFactionId + " cargo=" + Path.GetFileName(path));
                CaravanManifestSync.Publish(NetCodec.IdCaravanManifest, new CaravanManifest
                {
                    FactionId = fid,
                    Label = label,
                    Revision = rev,
                    PawnCount = 0,
                    Sha256 = sha,
                    Bytes = bytes.Length,
                    Chunks = chunks,
                    Kind = kind,
                    Refs = refs ?? "",
                    Tile = tile,
                    Intent = intent ?? "",
                    Reason = reason ?? "",
                    TargetFactionId = targetFactionId,
                }, targetFactionId);
                for (int i = 0; i < chunks; i++)
                {
                    int offset = i * ChunkBytes;
                    int len = Math.Min(ChunkBytes, bytes.Length - offset);
                    byte[] part = new byte[len];
                    Array.Copy(bytes, offset, part, 0, len);
                    CaravanManifestSync.Publish(NetCodec.IdCaravanManifestChunk, new CaravanManifestChunk
                    {
                        FactionId = fid,
                        Label = label,
                        Revision = rev,
                        Index = i,
                        Data = part,
                    }, targetFactionId);
                }
                CaravanManifestSync.Publish(NetCodec.IdCaravanManifestDone, new CaravanManifestDone
                {
                    FactionId = fid,
                    Label = label,
                    Revision = rev,
                }, targetFactionId);
                RimLog.Message(Prefix + " map xfer sent label=" + label + " rev=" + rev + " bytes=" + bytes.Length +
                               " chunks=" + chunks + " sha=" + sha.Substring(0, 8));
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer publish failed: " + e);
                return false;
            }
        }

        /// <summary>
        /// Called by CaravanManifestSync AFTER it has reassembled the payload and verified the sha.
        /// Writes exactly the bytes it was given; no parsing, no interpretation.
        /// </summary>
        internal static void AcceptPayload(byte[] bytes, int factionId, string label, int revision, string sha, string refs)
        {
            AcceptPayload(bytes, factionId, label, revision, sha, refs, -1);
        }

        internal static void AcceptPayload(byte[] bytes, int factionId, string label, int revision, string sha, string refs, int tile)
        {
            try
            {
                if (bytes == null || bytes.Length <= 0)
                {
                    RimLog.Error(Prefix + " map xfer accept empty payload label=" + label);
                    return;
                }
                string refReport;
                bool refsOk = ValidateRefs(refs, out refReport);
                RimLog.Message(Prefix + " map xfer refs check label=" + label + " " + refReport);
                if (!refsOk)
                {
                    RimLog.Error(Prefix + " map xfer REJECTED label=" + label +
                                 " — reference identity could not be proven, nothing was loaded");
                    return;
                }
                string dir = InboxDir();
                if (dir == null)
                {
                    RimLog.Error(Prefix + " map xfer accept no mod root label=" + label);
                    return;
                }
                string file = Path.Combine(dir, "rev" + revision + "-from" + factionId + "-" + label + ".xml");
                File.WriteAllBytes(file, bytes);
                string check = ShaHex(File.ReadAllBytes(file));
                RimLog.Message(Prefix + " map xfer recv label=" + label + " rev=" + revision + " from=" + factionId +
                               " bytes=" + bytes.Length + " sha=" + sha.Substring(0, 8) +
                               " file=" + file + " diskSha=" + check.Substring(0, 8) +
                               " match=" + (check == sha));
                if (check == sha)
                {
                    MapMirror.QueueLoad(file, tile, sha);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer accept failed label=" + label + ": " + e);
            }
        }

        // ---- troops (Kind=="troops") -----------------------------------------------------
        //
        // The owner of the TARGET map computes every pawn standing on it, including a peer's
        // troops. So troops are handed over, not mirrored: this end saves the pawns as a vanilla
        // fragment, the map owner loads them and spawns them as real pawns. From that moment the
        // map owner's ticks move them; the originating end only sends orders.
        //
        // 交接口径（用户 2026-12 定）：
        //   1) 小人 + 身上物资**原子**转移：整队人 Deep 存成**一个**片段。Pawn 的装备、
        //      innerContainer 就在这个 Pawn 的序列化里，所以"只带走人不带物资"在字节层面
        //      就不可能发生；对面只要收下就是整份收下（收不下就整份回绝，见 AcceptTroops）。
        //   2) 发出去之后**先不删本地**：登记在 Handovers，并挂进 DeliveryAck 的等待表
        //      （那一套就是为"丢一次包、两边都没了"写的，这里沿用，不另造一套）。
        //   3) 对面收下才回 DeliveryAck（消息 57，RefId 就是下面这个 label）。
        //   4) 回执一直不来 / 对面回绝：本地那份**原地不动**，人和队伍都还在，只打日志 + 弹一句。
        //      DeliveryAck 自己的收尾口径也一样（重试用光不删，人留在这边）。
        //
        // 为什么"销毁"不在这里做：用户 2026-12-05 的规矩是「图没等到就不许让远行队消失」。
        // 回执只证明对面落地了，图还没到手；图没到的时候对面会被 AbortLanded 把人撤掉
        // （MapEnter.cs:557-561），这时候本地这份就是**唯一**的一份。所以真正的销毁仍然留在地图
        // 到手之后那条老路（MapEnter.CompleteHandover -> RemoveCaravanAt），
        // 而 DropReturnedCopies 碰到还没走完的交接会**拒绝销毁**（见那个方法里的注释）。

        /// <summary>部队交接用的 kind 字符串，和 CaravanManifestSync 的路由、DeliveryAck 的 Kind 一致。</summary>
        private const string KindTroops = "troops";

        /// <summary>
        /// 一批交接"还算新鲜"多久。过了这个时间就当成陈旧：不再重发、允许重新下一批，
        /// 回执也不再拦住本地那份的销毁。
        ///
        /// 为什么是 90 秒：它必须**同时**盖住两件事 ——
        ///   MapEnter 的交接窗口（HandoverWaitMs = 30s，图没等到就会让对面 AbortLanded 撤人）
        ///   和 MapEnter 等部队回执的窗口（TroopsWaitMs = 60s，超时才去要地图）。
        /// 在这两个窗口里，本地这份随时可能变成"两边只剩这一份"，所以那段时间里
        /// 任何回执都不许删它（见 DropReturnedCopies）。窗口都过了才允许。
        /// </summary>
        private const long HandoverStaleMs = 90000L;

        private sealed class Handover
        {
            public string Label;
            public int Tile;
            public int TargetFactionId;
            public string Intent;
            public string Path;
            public string Refs;

            /// <summary>出发时的编号快照。只存号，不持有 Pawn 引用（存档/换局后引用会失效）。</summary>
            public readonly List<int> PawnIds = new List<int>();

            public long SentMs;

            /// <summary>对面回执到了（人已经在对面图上）。</summary>
            public bool Acked;

            /// <summary>过了 HandoverStaleMs：不再重发、允许重新交接（本地那份照样不删）。</summary>
            public bool Stale;

            /// <summary>本地这份已经没了（正常收尾：地图到手后 RemoveCaravanAt 销毁）。</summary>
            public bool Released;
        }

        private static readonly Dictionary<string, Handover> Handovers = new Dictionary<string, Handover>();

        /// <summary>同一地块上还没收尾的交接（label）。用来挡住"同一个队伍发两遍"。</summary>
        private static bool HandoverInFlight(int tile, out string label)
        {
            label = "";
            foreach (KeyValuePair<string, Handover> pair in Handovers)
            {
                Handover h = pair.Value;
                if (h != null && h.Tile == tile && !h.Released && !h.Stale)
                {
                    label = h.Label;
                    return true;
                }
            }
            return false;
        }

        private static void RegisterHandover(string label, int tile, int targetFactionId, string intent,
                                             string path, string refs, List<Pawn> pawns)
        {
            if (string.IsNullOrEmpty(label))
            {
                return;
            }
            Handover h = new Handover
            {
                Label = label,
                Tile = tile,
                TargetFactionId = targetFactionId,
                Intent = intent ?? "",
                Path = path ?? "",
                Refs = refs ?? "",
                SentMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            if (pawns != null)
            {
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p != null && !p.Destroyed)
                    {
                        h.PawnIds.Add(p.thingIDNumber);
                    }
                }
            }
            // 台账只增不减地留在本局里：Republish 要按 label 查真实 kind，删掉就会退回到
            // DeliveryAck 硬编码的 "return"，把一批已经落地的人当成回程包再收一遍。
            // 条目很小（几个 int + 一个 label），但也不能无限长：超过上限先清已经收尾的。
            if (Handovers.Count > 256)
            {
                List<string> done = null;
                foreach (KeyValuePair<string, Handover> pair in Handovers)
                {
                    if (pair.Value != null && (pair.Value.Released || pair.Value.Stale))
                    {
                        if (done == null)
                        {
                            done = new List<string>();
                        }
                        done.Add(pair.Key);
                    }
                }
                if (done != null)
                {
                    for (int i = 0; i < done.Count; i++)
                    {
                        Handovers.Remove(done[i]);
                    }
                }
            }
            Handovers[label] = h;
            RimLog.Message(Prefix + " map xfer handover registered label=" + label + " tile=" + tile +
                           " to=" + targetFactionId + " pawns=" + h.PawnIds.Count +
                           " file=" + path);
        }

        /// <summary>找本机还活着的那一份（世界层远行队成员优先，其次图上）。</summary>
        private static Pawn FindLocalPawn(int id)
        {
            try
            {
                List<Pawn> all = Find.WorldPawns != null ? Find.WorldPawns.AllPawnsAlive : null;
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (all[i] != null && all[i].thingIDNumber == id)
                        {
                            return all[i];
                        }
                    }
                }
                // 没进远行队、还站在图上的情况（调试入口会走这条）。
                if (Find.Maps != null)
                {
                    for (int m = 0; m < Find.Maps.Count; m++)
                    {
                        Map map = Find.Maps[m];
                        if (map == null || map.mapPawns == null)
                        {
                            continue;
                        }
                        IReadOnlyList<Pawn> spawned = map.mapPawns.AllPawnsSpawned;
                        for (int i = 0; i < spawned.Count; i++)
                        {
                            if (spawned[i] != null && spawned[i].thingIDNumber == id)
                            {
                                return spawned[i];
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static int CountLiveLocal(List<int> ids)
        {
            int n = 0;
            for (int i = 0; i < ids.Count; i++)
            {
                if (FindLocalPawn(ids[i]) != null)
                {
                    n++;
                }
            }
            return n;
        }

        /// <summary>这个 label 是不是本模块正在飞的交接（Republish 用它改回真实 kind）。</summary>
        private static bool TryGetHandover(string label, out Handover handover)
        {
            handover = null;
            return label != null && Handovers.TryGetValue(label, out handover) && handover != null;
        }

        /// <summary>这个人是不是被一笔还没收尾的交接管着。管着就**不许**销毁。</summary>
        private static bool HandoverHoldsPawn(int pawnId, out Handover handover)
        {
            handover = null;
            foreach (KeyValuePair<string, Handover> pair in Handovers)
            {
                Handover h = pair.Value;
                // 陈旧的不再拦：那时候 MapEnter 的交接窗口和等回执窗口都已经过去了，
                // 回执说"对面收下了"就该让 DeliveryAck 按它的口径收尾。
                if (h == null || h.Released || h.Stale)
                {
                    continue;
                }
                if (h.PawnIds.Contains(pawnId))
                {
                    handover = h;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 交接台账每帧对账（由 TickAutoSend 在调试闸门之前调，见那边）。
        /// 只对账、不发包：重发是 DeliveryAck 的活（同一套退避、同一个上限），这里绝不重复发。
        /// </summary>
        internal static void HandoverTick()
        {
            if (Handovers.Count == 0)
            {
                return;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            try
            {
                foreach (KeyValuePair<string, Handover> pair in Handovers)
                {
                    Handover h = pair.Value;
                    if (h == null || h.Released)
                    {
                        continue;
                    }
                    int alive = CountLiveLocal(h.PawnIds);
                    if (alive == 0)
                    {
                        // 本地这份没了 = 正规收尾（地图到手后 RemoveCaravanAt 销毁的）。
                        h.Released = true;
                        RimLog.Message(Prefix + " map xfer handover released label=" + h.Label +
                                       " tile=" + h.Tile + " acked=" + h.Acked +
                                       " — the local copy is gone, the owner has them");
                        continue;
                    }
                    if (h.Stale)
                    {
                        continue;
                    }
                    if (now - h.SentMs < HandoverStaleMs)
                    {
                        continue;
                    }
                    h.Stale = true;
                    RimLog.Error(Prefix + " map xfer handover went stale label=" + h.Label +
                                 " tile=" + h.Tile + " alive=" + alive + "/" + h.PawnIds.Count +
                                 " acked=" + h.Acked +
                                 " — no more republishing; nobody was destroyed, the caravan and every pawn stay");
                    try
                    {
                        Messages.Message("有一批人没能确认交接进对方的地图。人和队伍都留在原地，一个都没删。",
                                         MessageTypeDefOf.NegativeEvent, false);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer handover tick failed: " + e);
            }
        }

        /// <summary>换局 / 断线清表入口（由 Session.Shutdown 调，见交付说明）。</summary>
        internal static void ResetHandovers()
        {
            try
            {
                int dropped = Handovers.Count;
                Handovers.Clear();
                if (dropped > 0)
                {
                    RimLog.Message(Prefix + " map xfer handover table cleared, dropped " + dropped + " entry(ies)");
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " map xfer handover reset failed: " + e.Message);
            }
        }

        internal static bool PublishLocalTroops()
        {
            return PublishLocalTroops(-1);
        }

        /// <summary>
        /// tile &gt;= 0: the receiving owner may only spawn these pawns on the map at that tile.
        /// Returns true when a fragment was actually sent, so the caller can wait for the owner's
        /// receipt before asking for the map (see MapEnter.RequestEnter).
        /// </summary>
        internal static bool PublishLocalTroops(int tile)
        {
            return PublishLocalTroops(tile, "");
        }

        /// <summary>intent: "visit" / "attack"，跟着部队片段一起发给图主端，用来决定落地后挂哪种 lord。</summary>
        internal static bool PublishLocalTroops(int tile, string intent)
        {
            // 同一地块上已经有一批在飞：不能再发第二份。
            // 发两批 = 对面把同一个人落地两次（第二次是**新的** pawn，编号也换过，谁也看不出来），
            // 正好是"回来变两个人"那个现象。这一批的回执/超时由 HandoverTick 收尾。
            string flying;
            if (tile >= 0 && HandoverInFlight(tile, out flying))
            {
                RimLog.Message(Prefix + " map xfer troops: a handover is already in flight tile=" + tile +
                               " label=" + flying + " — not sending a second copy");
                return true;
            }
            List<Pawn> pawns = new List<Pawn>();
            string source = "none";
            try
            {
                foreach (Caravan c in Find.WorldObjects.Caravans)
                {
                    if (c == null || c.Faction == null || !c.Faction.IsPlayer)
                    {
                        continue;
                    }
                    // Only the caravan that is standing ON the asked-for tile goes in — that is the
                    // user's rule ("停靠在世界地图那一格上的远行队"). A caravan of mine elsewhere on
                    // the planet is not part of this attack.
                    if (tile >= 0 && c.Tile.tileId != tile)
                    {
                        continue;
                    }
                    pawns.AddRange(c.PawnsListForReading);
                    source = "caravan:" + c.LabelCap + "@" + c.Tile.tileId;
                    break;
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer troop caravan scan failed: " + e.Message);
            }
            if (pawns.Count == 0)
            {
                // tile != 0 means "the caravan that just reached that settlement". Falling back to
                // the whole colony here would duplicate every colonist onto the peer's map, so a
                // missing caravan is an error, not something to paper over.
                if (tile >= 0)
                {
                    RimLog.Error(Prefix + " map enter: no caravan of mine to hand over tile=" + tile +
                                 " — nothing sent (colony fallback suppressed)");
                    return false;
                }
                Map home = CurrentColony();
                if (home != null)
                {
                    pawns.AddRange(home.mapPawns.FreeColonists);
                    source = "colony:" + home.Index;
                }
            }
            if (pawns.Count == 0)
            {
                RimLog.Error(Prefix + " map xfer troops: nothing to send (no caravan, no colony)");
                return false;
            }
            string dir = OutboxDir();
            if (dir == null)
            {
                // 原来这里静默 return false：日志里看不出是"没根目录"还是"没有队伍"。
                RimLog.Error(Prefix + " map xfer troops: no mod root, nothing sent tile=" + tile +
                             " — the caravan and every pawn stay where they are");
                return false;
            }
            string path = Path.Combine(dir, "troops-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".xml");
            if (!SavePawnsToFile(pawns, path))
            {
                RimLog.Error(Prefix + " map xfer troops: could not save the pawn fragment, nothing sent tile=" + tile +
                             " — the caravan and every pawn stay where they are");
                return false;
            }
            RimLog.Message(Prefix + " map xfer troops saved source=" + source + " pawns=" + pawns.Count + " file=" + path);
            // 记下这次进入的意图，A 端选中镜像图上自己的人时据此决定按钮是「回家」还是「撤退」。
            TroopCommand.RememberIntent(tile, intent);
            string refs = BuildRefsForPawns(pawns);
            int fid = Faction.OfPlayer.loadID;
            // label 必须"首发时定死、重发时不变"，而且必须带地块 + 批次号。
            // 以前是 "TROOPS"+factionId：两个地块共用同一个 label，重发与去重全撞在一起
            // （对面按 label 去重，第二次交接会被当成重复包直接丢掉）。批次号的道理见 _batchSeq 注释。
            string label = tile >= 0
                ? "TROOPS" + fid + "-" + tile + "-" + NextBatch()
                : "TROOPS" + fid;
            int target = TargetFactionAt(tile);
            bool sent = PublishFile(path, label, refs, KindTroops, tile, intent, "", target);
            if (!sent)
            {
                // 一个字节都没发出去：本地什么都没删，这就是"回滚到出发前状态"。
                RimLog.Error(Prefix + " map enter: troops fragment was NOT published tile=" + tile +
                             " label=" + label + " — nothing was destroyed, the caravan and every pawn stay");
                try
                {
                    Messages.Message("部队没交出去（发送失败）。人和队伍都留在原地，没有动。",
                                     MessageTypeDefOf.NegativeEvent, false);
                }
                catch (Exception)
                {
                }
                return false;
            }
            if (tile >= 0)
            {
                // 挂进 DeliveryAck 的等待表：丢包就按 4/8/16… 退避重发，对面收下（或认出重复）
                // 回一条 ack 才收账；重试用光也不删本地（那一套自己的口径就是这么定的）。
                RegisterHandover(label, tile, target, intent, path, refs, pawns);
                DeliveryAck.Wait(label, KindTroops, target, tile, "troops handover", pawns, path, refs, source);
            }
            return true;
        }

        /// <summary>
        /// 这个地块归谁（世界层上该地块的据点主人）。0 = 不知道（退回广播，老路径）。
        /// 有了它，重发只发给对面一个人，而不是每次都广播给全场。
        /// </summary>
        private static int TargetFactionAt(int tile)
        {
            if (tile < 0)
            {
                return 0;
            }
            try
            {
                if (Find.WorldObjects == null)
                {
                    return 0;
                }
                Settlement s = Find.WorldObjects.SettlementAt(new PlanetTile(tile));
                if (s != null && s.Faction != null)
                {
                    int target = s.Faction.loadID;
                    // 主机：目标必须真有活着的连接，否则 CaravanManifestSync.Publish 会把整包丢掉
                    // （那边 target>0 且找不到 peer 就是 dropped）。宁可退回广播（老口径），
                    // 也不能因为一张过期的派系表把部队包扔了。
                    // 客户端不查：客户端只连得上主机，带着 target 发出去、由主机转，这是那条管道的口径。
                    if (Session.IsServer && target > 0 && target != FactionState.LocalFactionId())
                    {
                        // out _ 而不是声明 NetPeer：这个文件没有 using LiteNetLib，只做存在性判断。
                        if (!PlayerFactionSync.TryGetPeerForFaction(target, out _))
                        {
                            RimLog.Warning(Prefix + " map xfer troops: no live peer for the owner of tile=" + tile +
                                           " (faction " + target + "), falling back to a broadcast");
                            return 0;
                        }
                    }
                    return target;
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " map xfer troops: target faction lookup failed tile=" + tile + ": " + e.Message);
            }
            return 0;
        }

        internal static bool SavePawnsToFile(List<Pawn> pawns, string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                Scribe.saver.InitSaving(path, "peaceorwarTroopFragment");
                Scribe_Collections.Look(ref pawns, "pawns", LookMode.Deep);
                Scribe.saver.FinalizeSaving();
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer troop save failed: " + e);
                return false;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }

        internal static string BuildRefsForPawns(List<Pawn> pawns)
        {
            try
            {
                Dictionary<int, string> factions = new Dictionary<int, string>();
                Dictionary<int, string> ideos = new Dictionary<int, string>();
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null)
                    {
                        continue;
                    }
                    if (p.Faction != null)
                    {
                        factions[p.Faction.loadID] = (p.Faction.def != null ? p.Faction.def.defName : "?") +
                                                     "~" + p.Faction.Name;
                    }
                    Ideo idea = p.Ideo;
                    if (idea != null)
                    {
                        ideos[idea.id] = idea.name ?? "?";
                    }
                }
                string text = "";
                foreach (KeyValuePair<int, string> kv in factions)
                {
                    text += "F|" + kv.Key + "|" + kv.Value + ";";
                }
                foreach (KeyValuePair<int, string> kv in ideos)
                {
                    text += "I|" + kv.Key + "|" + kv.Value + ";";
                }
                return text;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer troop refs build failed: " + e);
                return "";
            }
        }

        internal static void AcceptTroops(byte[] bytes, int factionId, string label, int revision, string sha, string refs)
        {
            AcceptTroops(bytes, factionId, label, revision, sha, refs, -1);
        }

        internal static void AcceptTroops(byte[] bytes, int factionId, string label, int revision, string sha, string refs, int tile)
        {
            AcceptTroops(bytes, factionId, label, revision, sha, refs, tile, "");
        }

        internal static void AcceptTroops(byte[] bytes, int factionId, string label, int revision, string sha, string refs, int tile, string intent)
        {
            try
            {
                // 先确定"这块地是不是我的"。45/46/47 是广播管道，每一端都会看到这个包，而
                // **只有地的主人有资格回执**：别人回执等于替对面确认收货，发货方会把自己那份删掉，
                // 于是两边都没了。所以"不是我的地"这条路静默丢弃，一个字都不回。
                if (tile >= 0 && ColonyAt(tile) == null)
                {
                    RimLog.Message(Prefix + " map xfer troops ignored label=" + label + " tile=" + tile +
                                   " - not my map");
                    return;
                }
                if (bytes == null || bytes.Length <= 0)
                {
                    RimLog.Error(Prefix + " map xfer troops empty payload label=" + label);
                    AckTroops(label, false, "empty payload", factionId, tile);
                    return;
                }
                // 同一批货会到两次：主机转发 + 直连；对面没收到回执时还会按**同一个 label** 重发
                // （重发一定换 revision）。所以按 label 认、不按 revision 认 —— 和回程包 _returnSeen 一个口径。
                // 重复包也必须回一条回执，否则对面会一直重发到用完重试次数。
                string seenKey = (label ?? "") + "#" + factionId + "#" + tile;
                if (_troopsSeen.ContainsKey(seenKey))
                {
                    RimLog.Message(Prefix + " map xfer troops duplicate ignored label=" + label + " rev=" + revision);
                    AckTroops(label, true, "duplicate", factionId, tile);
                    return;
                }
                string refReport;
                bool refsOk = ValidateRefs(refs, out refReport);
                RimLog.Message(Prefix + " map xfer troops refs check label=" + label + " " + refReport);
                if (!refsOk)
                {
                    RimLog.Error(Prefix + " map xfer troops REJECTED label=" + label + " — reference mismatch");
                    AckTroops(label, false, "refs mismatch", factionId, tile);
                    return;
                }
                string dir = InboxDir();
                if (dir == null)
                {
                    AckTroops(label, false, "no inbox", factionId, tile);
                    return;
                }
                string file = Path.Combine(dir, "troops-rev" + revision + "-from" + factionId + "-" + label + ".xml");
                File.WriteAllBytes(file, bytes);
                List<Pawn> pawns = LoadPawnsFromFile(file);
                if (pawns == null || pawns.Count == 0)
                {
                    RimLog.Error(Prefix + " map xfer troops load produced nothing file=" + file);
                    AckTroops(label, false, "load produced nothing", factionId, tile);
                    return;
                }
                Map map = TargetMapForTroops(tile);
                if (map == null)
                {
                    RimLog.Error(Prefix + " map xfer troops: no map of mine to land on tile=" + tile +
                                 " (pawns stay in " + file + ")");
                    AckTroops(label, false, "no map to land on", factionId, tile);
                    return;
                }
                // 先把编号换成本地号，再交给原版进图。必须在任何 spawn 之前做完：
                // SpawnSetup 是按当前编号登记的。
                // 进来的人还带着对面存档里的编号，两边都从 1 数，会正好压在本地某个东西上
                // （这局就是 2056/2059/2062 压在新殖民地身上）。两个东西共用编号会搞坏
                // Find.ThingByID、选择器（一个 pawn 变成点不到），以及回给对面存档片段
                // （CrossRefHandler 一个编号只留一个对象，对面看到的人比交出去的少）。
                List<int> idBefore = new List<int>(pawns.Count);
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p0 = pawns[i];
                    if (p0 == null || p0.Destroyed)
                    {
                        idBefore.Add(-1);
                        continue;
                    }
                    idBefore.Add(p0.thingIDNumber);
                    p0.thingIDNumber = Find.UniqueIDsManager.GetNextThingID();
                }
                // 换号 = 改了 Thing.GetHashCode() 的返回值（它返回 thingIDNumber）。原版
                // PawnTextureAtlas.frameAssignments 是 Dictionary<Pawn, …>，哈希就是它 —— 谁在拿到
                // frameSet 之后被改过号，条目就再也查不到，PawnTextureAtlas.GC() 第二圈
                // frameAssignments[item] 会抛 KeyNotFoundException（key 打出来是 LabelShort）。
                // 正常路径这里不会触发：这批人刚从片段里读出来（LoadPawnsFromFile 只走 Scribe，
                // 不 Spawn），不可能已经在贴图集里。真触发了说明有人已经被画过，必须整批重烘。
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn reIded = pawns[i];
                    if (reIded != null && !reIded.Destroyed && reIded.Spawned)
                    {
                        InvalidatePawnAtlas("troop landing re-numbered a pawn that is already spawned: " +
                                            (reIded.LabelShort ?? "?"));
                        break;
                    }
                }
                // 原版进图流程：先把他们装成一支世界层远行队，再让原版把整队从地图边缘带进来
                // （CaravanEnterMapUtility.Enter：落点、每人站位、朝向全按原版）。
                // 走不通再退回下面手写的那条路 —— 那样至少人还能落地，日志会说清为什么退。
                bool alreadySpawned = TryVanillaEnter(map, pawns, factionId, tile);
                RimLog.Message(Prefix + " map xfer troops entry cell=" + FindEntryCell(map) +
                               " standable=" + FindEntryCell(map).Standable(map) +
                               " vanillaEnter=" + alreadySpawned);
                int spawned = 0;
                int failed = 0;
                List<Pawn> landed = new List<Pawn>();
                // Counted before any spawn. Without a "before" value the "after" total cannot tell
                // you whether the arriving pawns were registered at all.
                int mapPawnsBefore = map.mapPawns.AllPawns.Count;
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null || p.Destroyed)
                    {
                        continue;
                    }
                    try
                    {
                        // 原版已经把他摆好了就不再动；没摆好（或原版那条路没走通）才自己摆。
                        if (!p.Spawned)
                        {
                            IntVec3 entryCell = FindEntryCell(map);
                            IntVec3 cell = CellFinder.RandomClosewalkCellNear(entryCell, map, 5);
                            if (!cell.IsValid || !cell.Standable(map))
                            {
                                cell = entryCell.Standable(map) ? entryCell : CellFinder.RandomCell(map);
                            }
                            GenSpawn.Spawn(p, cell, map);
                        }
                        spawned++;
                        landed.Add(p);
                        int idBeforeThis = i < idBefore.Count ? idBefore[i] : -1;
                        // A pawn serialized on the other end carries THAT end's path state with it.
                        // With pather.Moving=true and MovePercentage=1.00 the vanilla formula
                        //     TweenedPosRoot() = nextCell * MovePercentage + Position * (1 - MovePercentage)
                        // evaluates to nextCell alone, and DynamicDrawManager culls pawns by
                        // thing.DrawPos — not by Position. The pawn then sits at a cell that belongs to
                        // the other end's map, gets culled every frame, and is never drawn (its render
                        // tree is never built either, because drawing is what builds it).
                        // Read the stale values first — they are the evidence — then clear them. StopDead
                        // is the only entry point that zeroes cachedMovePercentage.
                        bool pathMovingBefore = false;
                        float pathPercentBefore = 0f;
                        IntVec3 pathNextBefore = IntVec3.Invalid;
                        try
                        {
                            if (p.pather != null)
                            {
                                pathMovingBefore = p.pather.Moving;
                                pathPercentBefore = p.pather.MovePercentage;
                                pathNextBefore = p.pather.nextCell;
                                p.pather.StopDead();
                            }
                            // 遗留 job 必须清掉。部队片段会把 A 那边"走到地图边缘离图"的那个
                            // Goto 一起带过来，而原版 JobDriver_Goto.MakeNewToils 的每 tick
                            // 前置动作是：
                            //     if (job.exitMapOnArrival && Map.exitMapGrid.IsExitCell(Position))
                            //         TryExitMap();
                            // 而 TryExitMap -> Pawn.ExitMap(true,..) -> DeSpawn + WorldPawns.PassToWorld。
                            // 我们按要求把部队落在边缘格，两个条件一凑，落地第一 tick 他们就走人了
                            // （2026-12-03 13:14:44 实测：spawn 后 1.8 秒 mapPawns 17->14，
                            //   owner trace 的栈是 Pawn.ExitMap <- JobDriver_Goto.TryExitMap）。
                            // StopDead 只停脚不停 job，所以 job 和 mindState 的离图计时都得清。
                            if (p.jobs != null)
                            {
                                p.jobs.StopAll();
                            }
                            if (p.mindState != null)
                            {
                                p.mindState.exitMapAfterTick = -99999;
                            }
                        }
                        catch (Exception pe)
                        {
                            RimLog.Warning(Prefix + " map xfer troop pather reset failed id=" + p.thingIDNumber +
                                           ": " + pe.Message);
                        }
                        // The owner reports "I cannot see them on my map", so record what the pawn
                        // actually looks like after the spawn instead of only counting it. The three
                        // things that make a spawned pawn invisible: fog, an unstandable cell, or a
                        // pawn that never got its appearance data from the fragment.
                        // 落地格：原版摆的也好、退回手写摆的也好，都读它自己的位置。
                        IntVec3 landedAt = p.Spawned ? p.Position : IntVec3.Invalid;
                        bool fogged = false;
                        bool standable = false;
                        bool rendererOk = false;
                        // A pawn can be spawned, unfogged and renderable and still never reach the
                        // screen if nothing registers it with the map's dynamic draw list. These four
                        // read-only probes separate the three remaining explanations in one line:
                        //   inDrawList=False -> the spawn never got registered (bug on our side)
                        //   inView=False     -> it is registered but outside the camera rect right now
                        //   treeResolved=False -> the render tree was never built, so Draw() returns early
                        bool inDrawList = false;
                        bool inView = false;
                        bool treeResolved = false;
                        string ideoNote = "?";
                        try
                        {
                            fogged = map.fogGrid != null && landedAt.IsValid && map.fogGrid.IsFogged(landedAt);
                            standable = landedAt.IsValid && landedAt.Standable(map);
                            rendererOk = p.Drawer != null && p.Drawer.renderer != null;
                            // Read-only on purpose: the fields below must never push the renderer.
                            // Anything that calls DrawPos / EnsureGraphicsInitialized from here runs
                            // the render path outside the render loop, and this runtime allocates
                            // graphics through the same native heap as everything else.
                            treeResolved = p.Drawer != null && p.Drawer.renderer != null
                                           && p.Drawer.renderer.renderTree != null
                                           && p.Drawer.renderer.renderTree.Resolved;
                            // PostLoadInit on Pawn_IdeoTracker is what throws when the reference could
                            // not be resolved; recording Ideo here proves whether the cross-ref fix
                            // actually landed for THIS pawn.
                            ideoNote = p.Ideo == null ? "null" : ("id" + p.Ideo.id);
                            DynamicDrawManager ddm = map.dynamicDrawManager;
                            if (ddm != null && ddm.DrawThings != null)
                            {
                                IReadOnlyList<Thing> drawThings = ddm.DrawThings;
                                for (int di = 0; di < drawThings.Count; di++)
                                {
                                    if (drawThings[di] == p)
                                    {
                                        inDrawList = true;
                                        break;
                                    }
                                }
                            }
                            CameraDriver cam = Find.CameraDriver;
                            if (cam != null)
                            {
                                // The landing cell, not DrawPos: asking a pawn where it draws is what
                                // we just removed, and the cell is what the spawn actually used.
                                CellRect view = cam.CurrentViewRect;
                                inView = landedAt.IsValid
                                         && landedAt.x >= view.minX && landedAt.x <= view.maxX
                                         && landedAt.z >= view.minZ && landedAt.z <= view.maxZ;
                            }
                        }
                        catch
                        {
                        }
                        // 落地即登记：之后谁把这个人从图上拿掉，OwnerDiag 的锁会带调用栈打出来。
                        OwnerDiag.Track(p);
                        // 登记"他老板是谁、从哪个地块进来的"：他自己跑出地图时要按这个发回去。
                        EscapeReturn.Register(p, factionId, tile, intent);
                        RimLog.Message(Prefix + " map xfer troop placed id=" + p.thingIDNumber +
                                       " idBefore=" + idBeforeThis +
                                       " def=" + (p.def != null ? p.def.defName : "?") +
                                       " kindDef=" + (p.kindDef != null ? p.kindDef.defName : "null") +
                                       " race=" + (p.def != null && p.def.race != null) +
                                       " faction=" + (p.Faction != null ? p.Faction.loadID.ToString() : "null") +
                                       " isColonist=" + p.IsColonist +
                                       " pos=" + p.Position +
                                       " fogged=" + fogged +
                                       " standable=" + standable +
                                       " drawerType=" + (p.def != null ? p.def.drawerType.ToString() : "?") +
                                       " renderer=" + rendererOk +
                                       " spawned=" + p.Spawned +
                                       " map=" + (p.Map != null ? p.Map.Index : -1) +
                                       " downed=" + p.Downed +
                                       " dead=" + p.Dead +
                                       " treeResolved=" + treeResolved +
                                       " ideo=" + ideoNote +
                                       " inDrawList=" + inDrawList +
                                       " inView=" + inView +
                                       " pathMovingBefore=" + pathMovingBefore +
                                       " pathPercentBefore=" + pathPercentBefore.ToString("F2") +
                                       " pathNextBefore=" + pathNextBefore);
                    }
                    catch (Exception se)
                    {
                        failed++;
                        RimLog.Error(Prefix + " map xfer troop spawn failed " + (p.LabelShort ?? "?") + ": " + se.Message);
                    }
                }
                RimLog.Message(Prefix + " map xfer troops landed label=" + label + " from=" + factionId +
                               " spawned=" + spawned + "/" + pawns.Count + " failed=" + failed +
                               " map=" + map.Index + " mapPawnsBefore=" + mapPawnsBefore +
                               " mapPawns=" + map.mapPawns.AllPawns.Count +
                               " file=" + file);
                // 原子交接：要么整队落地，要么一个都不留。
                // 只落一半的时候，对面那边整支队伍都还在（没收到回执），于是两边各有半个队 ——
                // 用户报的"回来变两个人"就是这一类。这里把**这次刚落地的那几个**原路收回，
                // 回一条失败回执，对面按同一套机制重发或放弃（放弃时人留在对面，一个都不删）。
                if (spawned <= 0 || failed > 0)
                {
                    List<Pawn> back = new List<Pawn>();
                    int rolledBack = 0;
                    for (int i = 0; i < landed.Count; i++)
                    {
                        Pawn p = landed[i];
                        if (p == null || p.Destroyed)
                        {
                            continue;
                        }
                        back.Add(p);
                        try
                        {
                            if (p.Spawned)
                            {
                                p.DeSpawn();
                            }
                            p.Destroy(DestroyMode.Vanish);
                            rolledBack++;
                        }
                        catch (Exception pe)
                        {
                            RimLog.Error(Prefix + " map xfer troops rollback failed id=" + p.thingIDNumber +
                                         ": " + pe.Message);
                        }
                    }
                    try
                    {
                        MirrorStream.ForgetLanded(tile, back);
                    }
                    catch (Exception fe)
                    {
                        RimLog.Warning(Prefix + " map xfer troops rollback forget failed: " + fe.Message);
                    }
                    // 没落成的那几个已经在上面销毁了，这里**不登记**：重发还有第二次机会。
                    RimLog.Error(Prefix + " map xfer troops ROLLED BACK label=" + label +
                                 " spawned=" + spawned + " failed=" + failed +
                                 " rolledBack=" + rolledBack + "/" + landed.Count +
                                 " — nothing from this batch was kept on this map");
                    AckTroops(label, false, "partial landing rolled back (spawned=" + spawned +
                                            " failed=" + failed + ")", factionId, tile);
                    // 回执照发（Spawned=0）：MapEnter.HandleTroopsLanded 对 spawned<=0 的反应就是
                    // "远行队留在原地"，正是这次要的结果。不发的话对面只能干等 60 秒再问地图，
                    // 日志里也看不出"图主没收下这批人"。
                    try
                    {
                        NetManager netRollback = Session.Net;
                        if (netRollback != null)
                        {
                            netRollback.Broadcast(NetCodec.Pack(NetCodec.IdTroopsLanded, new TroopsLanded
                            {
                                TileId = tile,
                                FactionId = factionId,
                                Spawned = 0,
                                Failed = failed,
                            }));
                        }
                    }
                    catch (Exception ne)
                    {
                        RimLog.Warning(Prefix + " map xfer troops rollback receipt failed: " + ne.Message);
                    }
                    try
                    {
                        Messages.Message("对方部队没能整队落地（" + spawned + "/" + pawns.Count +
                                         "），已整批撤回，这张图上没有留下零散的人。",
                                         MessageTypeDefOf.NegativeEvent, false);
                    }
                    catch (Exception)
                    {
                    }
                    return;
                }
                // The owner is the one who has to go look at them; say so instead of leaving it to a
                // log line nobody reads.
                try
                {
                    Messages.Message("对方部队进入你的地图：" + spawned + " 人（图 " + map.Index + "）",
                                     MessageTypeDefOf.NeutralEvent, false);
                }
                catch (Exception me)
                {
                    RimLog.Warning(Prefix + " troop arrival message failed: " + me.Message);
                }
                // Tell the sender its people are real now, and re-ship the map: the snapshot the
                // requester already holds was taken BEFORE these pawns existed, which is exactly
                // why the user saw an empty map on their side.
                NetManager net = Session.Net;
                if (net != null)
                {
                    net.Broadcast(NetCodec.Pack(NetCodec.IdTroopsLanded, new TroopsLanded
                    {
                        TileId = tile,
                        FactionId = factionId,
                        Spawned = spawned,
                        Failed = failed,
                    }));
                }
                if (tile >= 0 && spawned > 0)
                {
                    // No whole-map re-send here any more. The requester now sends its troops FIRST and
                    // only asks for the map after this receipt, so the single snapshot it downloads
                    // already contains these pawns. Re-shipping doubled the transfer (15.8 MB + 15.9 MB,
                    // 28 s end to end, measured 2026-12-03 00:14).
                    RimLog.Message(Prefix + " map enter: troops are on the map; the requester will now ask for the map");
                }
                AttachArrivalLord(map, landed, intent);
                // 落地完、lord 也挂好了，这时才把人设成「我这张图上的客人」（用户 2026-12-08 的方案①）。
                //
                // 为什么必须在这里、在 spawn 之后：
                //   原版 Pawn_NeedsTracker.ShouldHaveNeed 的第三道门（Pawn_NeedsTracker.cs:216）是
                //   colonistAndPrisonersOnly && 既不 IsPlayer 又不 HostFaction==Faction.OfPlayer -> 没有这条需求。
                //   我们的人是别的玩家派系（def.isPlayer=false），HostFaction 原本是 null，
                //   于是 Beauty/Comfort/Outdoors/Indoors/DrugDesire/RoomSize 这 6 个需求对象根本没被创建，
                //   实图上缺条、镜像端也没值可同步。
                //   设 HostFaction 的唯一入口是 pawn.guest.SetGuestStatus（Pawn.HostFaction 只有 getter，
                //   Verse/Pawn.cs:578），它内部会调
                //   PawnComponentsUtility.AddAndRemoveDynamicComponents -> needs.AddOrRemoveNeedsAsAppropriate
                //   （PawnComponentsUtility.cs:373-376），所以需求对象由原版自己补齐；
                //   GuestIdentity 里再点名复核一次并打日志（"needs ok ... have=Beauty=y,Comfort=y,..."）。
                //   SetGuestStatus 里还会 Map.mapPawns.UpdateRegistryForPawn(pawn)，那要求人已经在图上，
                //   所以顺序必须是 spawn -> lord -> 客人身份。
                //
                // **只改 HostFaction，Faction 一个字都不动**：归属校验、"只听自己人的指令"、
                // 回程包收件人全靠 Faction，改了等于把人变成图主的殖民者（那就不是访客了）。
                // 敌对（intent=="attack"）的人在这里会被跳过：原版 Guest 分支第一句就是
                // pawn.Faction.HostileTo(newHost) 就拒绝（Pawn_GuestTracker.cs:509），进攻方本来也不该是客人。
                GuestIdentity.MarkAsGuests(landed, tile, intent);
                // 图主端记下"这一批人是我放进来的"：之后要能看出谁死了、谁被俘，
                // 死了还要点名告诉对面（死人不在 mapPawns 里，常规名单发现不了）。
                MirrorStream.RegisterLanded(tile, landed);
                RememberLanded(tile, factionId, landed);
                // 整批落地、也登记完了，这才是"我收下了"。发货端收到这条回执才允许动本地那份；
                // 这条之前任何一步失败都不回 ok（见上面每一条 return）。
                _troopsSeen[(label ?? "") + "#" + factionId + "#" + tile] =
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (_troopsSeen.Count > 128)
                {
                    _troopsSeen.Clear();
                    _troopsSeen[(label ?? "") + "#" + factionId + "#" + tile] =
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
                AckTroops(label, true, "", factionId, tile);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer troops accept failed label=" + label + ": " + e);
                AckTroops(label, false, "accept threw", factionId, tile);
            }
        }

        /// <summary>
        /// 图主端回执：这是"收下 / 收不下"的唯一出口（消息 57，RefId 就是发货端的 label）。
        /// tile &lt; 0 是调试入口（PublishLocalTroops() 不带地块），那一批从来不等回执，也不回。
        /// 回执只在**确认自己是这块地的主人之后**才发（见 AcceptTroops 开头），
        /// 否则第三方回一条 ok 会让发货端删掉本地那份，两边都没了。
        /// </summary>
        private static void AckTroops(string label, bool ok, string why, int senderFactionId, int tile)
        {
            if (tile < 0)
            {
                return;
            }
            try
            {
                DeliveryAck.SendAck(label, KindTroops, ok, why, senderFactionId);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " map xfer troop ack failed label=" + label + ": " + e.Message);
            }
        }

        /// <summary>
        /// 图主端：这一批"我放进来的外人"，按地块+派系记着。
        /// 只在"请求方说不进了"时用来原地撤人；绝不动本地本来就有的 pawn。
        /// </summary>
        private static readonly Dictionary<string, List<Pawn>> LandedByTileFaction =
            new Dictionary<string, List<Pawn>>();

        private static string LandedKey(int tile, int factionId)
        {
            return tile.ToString() + "|" + factionId.ToString();
        }

        internal static void RememberLanded(int tile, int factionId, List<Pawn> pawns)
        {
            try
            {
                if (tile < 0 || factionId <= 0 || pawns == null || pawns.Count == 0)
                {
                    return;
                }
                string key = LandedKey(tile, factionId);
                List<Pawn> list;
                if (!LandedByTileFaction.TryGetValue(key, out list) || list == null)
                {
                    list = new List<Pawn>();
                    LandedByTileFaction[key] = list;
                }
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p != null && !p.Destroyed && !list.Contains(p))
                    {
                        list.Add(p);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remember landed failed: " + e.Message);
            }
        }

        /// <summary>
        /// "我不进了"：把这次落地的那批人原地收走，返回收走了几个。
        /// 只 DestroyMode.Vanish 我们自己 spawn 的那几个人 —— 他们刚刚从对面交过来，
        /// 世界上没有任何别的地方还留着他们的正本（本地那份在交接时已经删了）。
        /// </summary>
        internal static int AbortLanded(int tile, int factionId)
        {
            int removed = 0;
            try
            {
                string key = LandedKey(tile, factionId);
                List<Pawn> list;
                if (!LandedByTileFaction.TryGetValue(key, out list) || list == null)
                {
                    RimLog.Warning(Prefix + " map enter abort: nothing remembered for tile=" + tile +
                                   " faction=" + factionId);
                    return 0;
                }
                LandedByTileFaction.Remove(key);
                List<Pawn> gone = new List<Pawn>();
                for (int i = 0; i < list.Count; i++)
                {
                    Pawn p = list[i];
                    if (p == null || p.Destroyed)
                    {
                        continue;
                    }
                    gone.Add(p);
                    try
                    {
                        if (p.Spawned)
                        {
                            p.DeSpawn();
                        }
                        p.Destroy(DestroyMode.Vanish);
                        removed++;
                    }
                    catch (Exception pe)
                    {
                        RimLog.Error(Prefix + " map enter abort: could not remove pawn " + p.ThingID + ": " + pe.Message);
                    }
                }
                // 告诉推流那边别再为这几个"死人"报警 —— 他们不是死了，是这次进图取消了。
                MirrorStream.ForgetLanded(tile, gone);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " abort landed failed: " + e);
            }
            return removed;
        }

        /// <summary>
        /// 给刚落到图主地图上的部队挂一个 lord，按进入意图分两种：
        ///   visit  -> LordJob_VisitColony   （原版访客：留在图上活动）
        ///   attack -> LordJob_AssaultColony （原版进攻方：会跟殖民者打）
        ///
        /// 为什么必须挂：原版 Humanlike think tree 最后一条兜底是
        ///     &lt;li Class="ThinkNode_ConditionalColonist"&gt;&lt;invert/&gt; → JobGiver_ExitMapBest
        /// 注释原文 "If you're just here for no apparent reason, and not a colonist, leave the map"。
        /// 我们的人 isColonist=False，又没有 lord，于是每轮思考都被派一次 exitMapOnArrival 的 Goto，
        /// 走到最近边就 ExitMap + PassToWorld（2026-12-03 14:38 实测，栈
        /// StartJob &lt;- TryFindAndStartJob &lt;- JobTrackerTickInterval，targetA=(249,0,45)）。
        /// 有了 lord，lord 的 think tree 接管，就不会掉到那条兜底。
        /// </summary>
        private static void AttachArrivalLord(Map map, List<Pawn> pawns, string intent)
        {
            if (map == null || pawns == null || pawns.Count <= 0)
            {
                return;
            }
            try
            {
                List<Pawn> members = new List<Pawn>();
                Faction faction = null;
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null || p.Destroyed || !p.Spawned || p.Dead)
                    {
                        continue;
                    }
                    if (p.Faction == null || p.Faction == Faction.OfPlayer)
                    {
                        continue;
                    }
                    if (faction == null)
                    {
                        faction = p.Faction;
                    }
                    if (p.Faction == faction)
                    {
                        members.Add(p);
                    }
                }
                if (faction == null || members.Count == 0)
                {
                    return;
                }
                bool attack = string.Equals(intent, "attack", StringComparison.Ordinal);
                IntVec3 chillSpot = IntVec3.Invalid;
                string chillWhy = "attack：LordJob_AssaultColony 没有 chillSpot";
                if (!attack)
                {
                    // chillSpot 不许再硬写 map.Center（用户 2026-12-15 实机：三人一落地就各自
                    // Goto 随机边缘格 exitMapOnArrival=True，走出图去）。为什么是它导致离图、
                    // 以及「可用」的判定口径，全写在 PickVisitChillSpot 的注释里。
                    chillSpot = PickVisitChillSpot(map, members, out chillWhy);
                }
                LordJob job = attack
                    ? (LordJob)new LordJob_AssaultColony(faction)
                    // durationTicks 传 null 时原版会掷 Rand.Range(8000, 22000)，也就是访客自己到点就走。
                    // 用户要的是"无限期待着"，所以这里给一个大到用不完的 tick 数，
                    // 让 Trigger_TicksPassed 那条"访客离开"的转移永远不触发。
                    : (LordJob)new LordJob_VisitColony(faction, chillSpot, int.MaxValue);
                Lord lord = LordMaker.MakeNewLord(faction, job, map, members);
                RimLog.Message(Prefix + " map enter: arrival lord=" + job.GetType().Name +
                               " intent=" + (string.IsNullOrEmpty(intent) ? "?" : intent) +
                               " faction=" + faction.loadID +
                               " pawns=" + members.Count +
                               " lord=" + (lord != null) +
                               // 取证用：chillSpot 选的是哪一格、为什么是它（map.Center 能不能用）。
                               " chillSpot=" + (attack ? "-" : chillSpot.ToString()) +
                               " chillWhy=" + chillWhy);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map enter: arrival lord failed intent=" + (intent ?? "?") + ": " + e);
            }
        }

        /// <summary>
        /// 「访问」的 LordJob_VisitColony 该把 chillSpot 放在哪 —— 必须站得住、而且这批访客
        /// **每个人**都走得到。选定顺序：map.Center → 以 map.Center 为圆心的同心环 →
        /// 以每个已落地访客为圆心的同心环 → 访客自己脚下的格子（兜底）。
        /// 每一档都在 out why 里说清，随 arrival lord 那条日志一起打出来备取证。
        /// </summary>
        private static IntVec3 PickVisitChillSpot(Map map, List<Pawn> members, out string why)
        {
            IntVec3 center = map.Center;
            // 第 1 档：原行为。map.Center 站得住、且每个访客都走得到才用。
            if (ChillSpotOk(map, members, center))
            {
                why = "map.Center 可用（可站 + 每个访客 CanReach(OnCell)）";
                return center;
            }
            bool centerStandable = center.IsValid && center.InBounds(map) && center.Standable(map);
            string centerWhy = !center.IsValid || !center.InBounds(map)
                ? "Center 无效/越界"
                : (!centerStandable ? "Center 站不住(Standable=false)" : "Center 站得住但至少一个访客走不到");
            // 第 2/3 档：同心环搜索。先围着 map.Center 找，再围着每个已落地访客脚下的格子找
            // （他们落地的那一片才是「人真能走到」的地方；围着 Center 搜一整张山图会白烧路径查询）。
            // 候选格预算：每格要跑 members.Count 次 CanReach，无上限地搜全图会把这一 tick 卡住。
            int budget = 240;
            IntVec3 found;
            int usedRadius;
            if (ScanChillSpotRings(map, members, center, 1, 24, ref budget, out found, out usedRadius))
            {
                why = "map.Center 不可用（" + centerWhy + "）；改用离 map.Center 半径 " + usedRadius +
                      " 环上的 " + found.ToString();
                return found;
            }
            for (int i = 0; i < members.Count; i++)
            {
                Pawn m = members[i];
                if (m == null || m.Destroyed || !m.Spawned)
                {
                    continue;
                }
                if (ScanChillSpotRings(map, members, m.Position, 1, 8, ref budget, out found, out usedRadius))
                {
                    why = "map.Center 不可用（" + centerWhy + "）；改用已落地访客 " + (m.LabelShort ?? "?") +
                          " 落地格 " + m.Position.ToString() + " 半径 " + usedRadius + " 环上的 " + found.ToString();
                    return found;
                }
            }
            // 第 4 档：某个已落地访客自己脚下的格子。他们本来就被 Spawn 在可站格上，而且
            // CanReach(自己的位置) 走 ReachabilityImmediate 的 `start == target.Cell` 短路，恒真。
            for (int i = 0; i < members.Count; i++)
            {
                Pawn m = members[i];
                if (m == null || m.Destroyed || !m.Spawned)
                {
                    continue;
                }
                if (ChillSpotOk(map, members, m.Position))
                {
                    why = "map.Center 不可用（" + centerWhy + "）；同心环没找到，兜底用已落地访客 " +
                          (m.LabelShort ?? "?") + " 自己的位置 " + m.Position.ToString() + "（全员可达）";
                    return m.Position;
                }
            }
            for (int i = 0; i < members.Count; i++)
            {
                Pawn m = members[i];
                if (m == null || m.Destroyed || !m.Spawned)
                {
                    continue;
                }
                why = "map.Center 不可用（" + centerWhy + "）；同心环和「全员可达」都失败，" +
                      "兜底用已落地访客 " + (m.LabelShort ?? "?") + " 自己的位置 " + m.Position.ToString() +
                      "（只保证他自己走得到，别人可能仍会离图 —— 请把这个日志发出来）";
                return m.Position;
            }
            why = "map.Center 不可用（" + centerWhy + "）；这批人里没有一个 Spawned，退回原行为 map.Center";
            return center;
        }

        /// <summary>
        /// 在 center 周围按半径 1..maxRadius 由内向外找第一个合格格。用完预算就停（返回 false）。
        /// </summary>
        private static bool ScanChillSpotRings(Map map, List<Pawn> members, IntVec3 center,
                                              int minRadius, int maxRadius, ref int budget,
                                              out IntVec3 found, out int usedRadius)
        {
            found = IntVec3.Invalid;
            usedRadius = 0;
            for (int r = minRadius; r <= maxRadius && budget > 0; r++)
            {
                // 用「环带」那个重载（GenRadial.RadialCellsAround(center, minRadius, maxRadius)，
                // 内部按 squared 距离筛），不要用 (center, radius, useCenter:false) —— 那个是
                // 「半径以内」，一圈一圈点会把内圈格子重复算，预算白烧。
                // 半径上限 24 远小于 GenRadial.MAX_RADIUS(80) / RadialPattern(20000)，不会越界。
                foreach (IntVec3 c in GenRadial.RadialCellsAround(center, r - 0.5f, r + 0.5f))
                {
                    if (budget <= 0)
                    {
                        return false;
                    }
                    if (!c.InBounds(map) || !c.Standable(map))
                    {
                        continue;
                    }
                    budget--;
                    if (ChillSpotOk(map, members, c))
                    {
                        found = c;
                        usedRadius = r;
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// 「这个 chillSpot 原版会认」的判定 —— 必须与 JobGiver_GotoTravelDestination.TryGiveJob
        /// 的第一道门逐字对齐，否则挑出来的格子原版照样返回 null、同 duty 的
        /// JobGiver_ExitMapRandom 照样把人送走。
        ///
        /// 对齐点：
        ///   · PathEndMode.OnCell
        ///   · maxDanger：LordToil_Travel.UpdateAllDuties 建的 PawnDuty 不吃参数，
        ///     maxDanger 来自 LordToil_Travel.maxDanger 这个 public 字段，LordJob_Travel 没赋值
        ///     → default(Danger) == Danger.Unspecified；PawnUtility.ResolveMaxDanger(pawn, ...)
        ///     见 duty.maxDanger 是 Unspecified 就原样返回 Unspecified。
        ///     这里直接写死 Danger.Unspecified（最严），不读 pawn.mindState.duty ——
        ///     落地这一刻 duty 还是片段里带过来的旧值，读它只会比原版真正用到的口径松。
        ///   · 逐人判定：duty 是逐人下发的，只要有一个访客到不了，他就单独离图。
        /// </summary>
        private static bool ChillSpotOk(Map map, List<Pawn> members, IntVec3 cell)
        {
            if (!cell.IsValid || !cell.InBounds(map) || !cell.Standable(map))
            {
                return false;
            }
            for (int i = 0; i < members.Count; i++)
            {
                Pawn m = members[i];
                if (m == null || m.Destroyed || !m.Spawned)
                {
                    continue;
                }
                // ReachabilityUtility.CanReach(Pawn, LocalTargetInfo, PathEndMode, Danger, ...)，
                // LocalTargetInfo 有 IntVec3 的隐式转换；PathEndMode 在 Verse.AI 里，本文件没有
                // using Verse.AI，所以写全名。
                if (!m.CanReach(cell, Verse.AI.PathEndMode.OnCell, Danger.Unspecified))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Where an arriving pawn lands, copied from vanilla CaravanEnterMapUtility.FindNearEdgeCell:
        /// an edge tile that is Standable (never inside a mountain) and reachable from the faction
        /// base, weighted towards roads. RandomEdgeCell alone can pick solid rock, which is what the
        /// user hit ("直接欠到山里面了怎么打").
        /// </summary>
        /// <summary>
        /// 原版进图流程：把我们手里这几个还没落地的人先装成一支世界层远行队，
        /// 再交给原版的"远行队从边缘进图"带进来 —— 落点、每个人的站位、朝向全部原版算。
        /// （CaravanMaker.MakeCaravan + CaravanEnterMapUtility.Enter，两个都是原版接口。）
        /// 返回 false 表示这条路没走通，调用方退回手写摆人的那条，并会打日志说清原因。
        /// </summary>
        private static bool TryVanillaEnter(Map map, List<Pawn> pawns, int senderFactionId, int tile)
        {
            try
            {
                Faction owner = null;
                for (int i = 0; i < pawns.Count && owner == null; i++)
                {
                    if (pawns[i] != null && !pawns[i].Destroyed)
                    {
                        owner = pawns[i].Faction;
                    }
                }
                if (owner == null)
                {
                    owner = FactionState.FindFaction(senderFactionId);
                }
                if (owner == null)
                {
                    RimLog.Warning(Prefix + " map xfer troops: no faction for the incoming pawns, using the fallback spawn");
                    return false;
                }
                Caravan incoming = CaravanMaker.MakeCaravan(pawns, owner, new PlanetTile(tile), true);
                if (incoming == null)
                {
                    RimLog.Warning(Prefix + " map xfer troops: vanilla caravan could not be formed, using the fallback spawn");
                    return false;
                }
                CaravanEnterMapUtility.Enter(incoming, map, CaravanEnterMode.Edge,
                                             CaravanDropInventoryMode.DoNotDrop, false);
                RimLog.Message(Prefix + " map xfer troops entered through vanilla caravan-enter edge=" +
                               map.Index + " pawns=" + pawns.Count + " faction=" + owner.loadID);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " map xfer troops: vanilla caravan-enter failed (" + e.Message +
                               "), using the fallback spawn");
                return false;
            }
        }

        private static IntVec3 FindEntryCell(Map map)
        {
            try
            {
                Faction hostFaction = map.ParentFaction;
                Predicate<IntVec3> reachable = x =>
                    x.Standable(map) &&
                    ((hostFaction != null && map.reachability.CanReachFactionBase(x, hostFaction)) ||
                     (hostFaction == null && map.reachability.CanReachBiggestMapEdgeDistrict(x)));
                IntVec3 edge;
                if (CellFinder.TryFindRandomEdgeCellWith(reachable, map, CellFinder.EdgeRoadChance_Neutral, out edge))
                {
                    return edge;
                }
                // Roads/base unreachable (e.g. a hostile map with no path): standable edge only.
                if (CellFinder.TryFindRandomEdgeCellWith(c => c.Standable(map), map, 0f, out edge))
                {
                    return edge;
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop entry cell search failed: " + e.Message);
            }
            return CellFinder.RandomCell(map);
        }

        /// <summary>
        /// 回程：把"已经从这张图撤出去"的那几个人打包发回他们的派系主人。
        /// 用户口径（2026-12-03）：他们在**进入时的那个地块**上变成一支属于自己老板的远行队，
        /// 带着装备和健康状态，老板可以继续指挥。
        /// 复用现成的 45/46/47 分块管道，Kind="return"，用 TargetFactionId 指明收件派系
        /// （包头的 FactionId 是发送者=图主，不能拿来当收件人）。
        /// </summary>
        internal static bool SendReturningTroops(int tile, int targetFactionId, string reason, List<Pawn> pawns,
                                                 out string label, out string path, out string refs)
        {
            label = "";
            path = "";
            refs = "";
            try
            {
                if (pawns == null || pawns.Count == 0 || targetFactionId == 0)
                {
                    RimLog.Warning(Prefix + " map xfer return: nothing to send tile=" + tile);
                    return false;
                }
                string dir = OutboxDir();
                if (dir == null)
                {
                    return false;
                }
                path = Path.Combine(dir, "return-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".xml");
                // 走之前把「图主派系的客人」这个身份摘掉（需求 4）。
                // 原版 Pawn.ExitMap 只对"已释放的囚犯/奴隶"调 SetGuestStatus(null)（Verse/Pawn.cs:2558-2583），
                // 普通客人不会，于是 hostFactionInt 会跟着 Scribe 进片段文件；到了对面那张地图上，
                // 这个引用要么指向一个编号撞上的本地派系（人回来却指挥不动：HostFaction != null 会让
                // IsColonistPlayerControlled 直接 false，Verse/Pawn.cs:778-790），
                // 要么解析失败刷一条红字。所以打包前必须摘干净，不能指望收件端兜。
                GuestIdentity.ClearGuestStatus(pawns, "return fragment tile=" + tile);
                if (!SavePawnsToFile(pawns, path))
                {
                    path = "";
                    return false;
                }
                refs = BuildRefsForPawns(pawns);
                label = "RETURN" + targetFactionId + "-" + tile + "-" + NextBatch();
                RimLog.Message(Prefix + " map xfer return saved tile=" + tile + " pawns=" + pawns.Count +
                               " to=" + targetFactionId + " reason=" + reason);
                PublishFile(path, label, refs, "return", tile, "", reason, targetFactionId);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer return send failed: " + e);
                label = "";
                return false;
            }
        }

        /// <summary>
        /// 图主端：发完回程包之后，把这几个人的**本地副本**清掉。
        /// 不清会怎样：人 ExitMap 之后原版在图主端世界层给他们组了一支远行队，
        /// 于是双方各有一份同样的人，图主的世界地图上还永远停着一支属于别人派系的远行队，
        /// 压在自己的殖民地上。
        /// 只在回程包确实发出去之后调用；发失败就留着，人还在总比凭空消失好。
        ///
        /// 第三个调用方：部队交接的回执（DeliveryAck.OnAck，Kind=="troops"）。那一路的人
        /// **不能**在回执时删 —— 图还没到手，删了两边就都空了，见下面开头那段过滤。
        /// </summary>
        internal static void DropReturnedCopies(List<Pawn> returned)
        {
            try
            {
                if (returned == null || returned.Count == 0)
                {
                    return;
                }
                // 还没走完的交接：本地这一份**不许删**。
                //
                // 回执只证明"对面把我的人落地了"，图还没到手。图没到的时候 MapEnter 会在 30 秒后
                // 通知对面 AbortLanded 把人撤掉（MapEnter.cs:557-561，用户 2026-12-05 定的规矩：
                // 「图没等到就不许让远行队消失」）。那时候本地这一份就是**唯一**的一份，
                // 在这里先删掉就等于两边都没了 —— 正是 DeliveryAck 那张表当初要防的事。
                // 真正销毁的时机是地图到手之后那条老路（MapEnter.CompleteHandover -> RemoveCaravanAt），
                // 那条路按远行队成员删，不看这张台账。
                List<Pawn> keep = new List<Pawn>(returned.Count);
                int held = 0;
                for (int i = 0; i < returned.Count; i++)
                {
                    Pawn p = returned[i];
                    if (p == null || p.Destroyed)
                    {
                        continue;
                    }
                    Handover owner;
                    if (HandoverHoldsPawn(p.thingIDNumber, out owner))
                    {
                        // 这条回执就是"对面收下了"的证据，记在台账上（HandoverTick 会用到）。
                        owner.Acked = true;
                        held++;
                        continue;
                    }
                    keep.Add(p);
                }
                if (held > 0)
                {
                    RimLog.Message(Prefix + " map xfer return cleanup: kept " + held +
                                   " pawn(s) that belong to a handover still in progress " +
                                   "(the map has not arrived yet; destroying them here would empty both ends)");
                }
                returned = keep;
                if (returned.Count == 0)
                {
                    return;
                }
                HashSet<int> ids = new HashSet<int>();
                for (int i = 0; i < returned.Count; i++)
                {
                    Pawn p = returned[i];
                    if (p != null && !p.Destroyed)
                    {
                        ids.Add(p.thingIDNumber);
                    }
                }
                if (ids.Count == 0)
                {
                    return;
                }
                // 销毁之前先把原版运行时 Pawn 贴图集整批作废。
                //
                // 为什么（2026-12-15 18:53:13.816 起主机 Player.log 每秒一条
                //   Root level exception in Update(): KeyNotFoundException: The given key 'Liu'
                //   was not present in the dictionary.  栈顶 Verse.PawnTextureAtlas.GC ←
                //   Verse.GlobalTextureAtlasManager.GlobalTextureAtlasManagerUpdate）：
                //   · PawnTextureAtlas.frameAssignments 是 Dictionary<Pawn, PawnTextureAtlasFrameSet>。
                //     Pawn 实现了 IEquatable<Pawn>（Verse/Pawn.cs `public class Pawn : …, IEquatable<Pawn>`），
                //     EqualityComparer<Pawn>.Default 因此走 GenericEqualityComparer：
                //     **相等** = Pawn.Equals(Pawn)「def.defName 相同 && thingIDNumber 相同」，
                //     **哈希** = Thing.GetHashCode()「thingIDNumber，=-1 时退回 base.GetHashCode()」。
                //     哈希取自一个**可变字段**，这就是坑。
                //   · GC() 第一圈 foreach (Pawn key in frameAssignments.Keys) 只遍历 Keys（不做按哈希查找），
                //     第二圈 frameAssignments[item] 才是按哈希查。只要某个人的 thingIDNumber 在他拿到
                //     frameSet 之后被改过，第一圈收得到他、第二圈查不到 → KeyNotFoundException，
                //     而消息里的 key 正是 Pawn.ToString() == LabelShort（那条日志里的 'Liu'）。
                //   · 一旦命中就**永久**命中（条目留在字典里再也取不出来，GC 每 tick 都抛）；而且相等是
                //     按值算的，`frameAssignments.Remove(某人)` 会顺手删掉**同号的另一个 pawn 对象**的条目，
                //     于是 tmpPawnsToFree 里留着一个已经不在字典里的 key，那一圈必抛。
                //   · Destroy 本身不动 thingIDNumber（全库 `stfld … Thing::thingIDNumber` 只有
                //     ThingIDMaker.GiveIDTo / Thing.set_ThingID / Thing..ctor 三处），所以不是
                //     「销毁时漏了清贴图」；销毁只是让 SpawnedOrAnyParentSpawned 变 false，
                //     于是 GC 开始想回收他，才把这个坏条目**暴露**出来（异常起点 13.816 比
                //     DropReturnedCopies 的 Destroy 13.857 早 41ms，也印证这一点）。
                //   · 原版没有「按人移除」的接口：frameAssignments 是 private，PawnTextureAtlas 只暴露
                //     ContainsFrameSet / TryGetFrameSet / GC / Destroy；GlobalTextureAtlasManager 里
                //     pawnTextureAtlases 也是 private static。注意 TryMarkPawnFrameSetDirty / 
                //     TryGetPawnFrameSet 都**不能**当探测器用：内部走 PawnTextureAtlas.TryGetFrameSet，
                //     查不到且 FreeCount>0 时会顺手给他新建一个 frameSet（有副作用）。
                //   · 所以只能走原版自己的重烘开关：GlobalTextureAtlasManager.rebakeAtlas = true，
                //     下一次 GlobalTextureAtlasManagerUpdate（Game.UpdatePlay 末尾每 tick 一次）
                //     先 FreeAllRuntimeAtlases() 再 GC —— Destroy 走 frameAssignments.Values（只遍历值，
                //     不做按哈希查找）所以安全，清单清空后那圈 GC 是空转；之后每张脸由
                //     TryGetPawnFrameSet 惰性重建（代价：所有 Pawn 的 frameSet 重建一次 + PortraitsCache 清空）。
                InvalidatePawnAtlas("return cleanup: about to destroy " + ids.Count + " local pawn copy/copies");
                int cleared = 0;
                List<Caravan> caravans = Find.WorldObjects == null ? null : Find.WorldObjects.Caravans;
                if (caravans != null)
                {
                    for (int i = caravans.Count - 1; i >= 0; i--)
                    {
                        Caravan c = caravans[i];
                        if (c == null || c.Destroyed)
                        {
                            continue;
                        }
                        List<Pawn> inside = new List<Pawn>(c.PawnsListForReading);
                        bool touched = false;
                        for (int j = 0; j < inside.Count; j++)
                        {
                            Pawn p = inside[j];
                            if (p == null || p.Destroyed || !ids.Contains(p.thingIDNumber))
                            {
                                continue;
                            }
                            touched = true;
                            try
                            {
                                c.RemovePawn(p);
                                if (p.Spawned)
                                {
                                    p.DeSpawn();
                                }
                                p.Destroy(DestroyMode.Vanish);
                                cleared++;
                            }
                            catch (Exception pe)
                            {
                                RimLog.Error(Prefix + " map xfer return cleanup pawn failed " +
                                             (p.LabelShort ?? "?") + ": " + pe.Message);
                            }
                        }
                        if (touched && (c.PawnsListForReading == null || c.PawnsListForReading.Count == 0))
                        {
                            try
                            {
                                c.Destroy();
                            }
                            catch (Exception ce)
                            {
                                RimLog.Warning(Prefix + " map xfer return cleanup caravan destroy failed: " + ce.Message);
                            }
                        }
                    }
                }
                // 剩下不在远行队里的（世界层散人 / 还站在图上）
                for (int i = 0; i < returned.Count; i++)
                {
                    Pawn p = returned[i];
                    if (p == null || p.Destroyed || !ids.Contains(p.thingIDNumber))
                    {
                        continue;
                    }
                    try
                    {
                        if (Find.WorldPawns != null && Find.WorldPawns.Contains(p))
                        {
                            Find.WorldPawns.RemovePawn(p);
                        }
                        if (p.Spawned)
                        {
                            p.DeSpawn();
                        }
                        p.Destroy(DestroyMode.Vanish);
                        cleared++;
                    }
                    catch (Exception pe)
                    {
                        RimLog.Error(Prefix + " map xfer return cleanup stray pawn failed " +
                                     (p.LabelShort ?? "?") + ": " + pe.Message);
                    }
                }
                RimLog.Message(Prefix + " map xfer return cleaned up local copies=" + cleared + "/" + returned.Count);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer return cleanup failed: " + e);
            }
        }

        /// <summary>
        /// 让原版运行时 Pawn 贴图集下一 tick 整批作废重建。
        ///
        /// 这是绕开「PawnTextureAtlas.frameAssignments 用可变字段 thingIDNumber 当哈希」的唯一
        /// 不砍腿的写法：原版没有按人移除 frameSet 的接口（frameAssignments 是 private，
        /// pawnTextureAtlases 是 private static，PawnTextureAtlas 只暴露 ContainsFrameSet /
        /// TryGetFrameSet / GC / Destroy），而 TryGetPawnFrameSet / TryMarkPawnFrameSetDirty
        /// 查不到时会顺手新建 frameSet（有副作用），不能拿来当探测器。
        /// rebakeAtlas 是 Verse.GlobalTextureAtlasManager 的 public static 字段，
        /// GlobalTextureAtlasManagerUpdate（Game.UpdatePlay 末尾，每 tick）第一件事就是
        /// `if (rebakeAtlas) { FreeAllRuntimeAtlases(); PortraitsCache.Clear(); rebakeAtlas = false; }`，
        /// 排在每个 atlas 的 GC() **之前** —— 所以坏条目不会被解引用。
        /// 调用点一律是「已经把 thingIDNumber 改掉」或「即将销毁可能被改过号的人」的地方。
        /// 注意：这不是 try/catch 吞异常，异常路径一个都没加。
        /// </summary>
        internal static void InvalidatePawnAtlas(string why)
        {
            try
            {
                GlobalTextureAtlasManager.rebakeAtlas = true;
                RimLog.Message(Prefix + " pawn atlas rebake requested: " + why);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " pawn atlas rebake request failed: " + e.Message);
            }
        }

        /// <summary>
        /// 图主端：一个人自己跑出去了（越狱 / 走到边缘），把这一份发给他老板那一端。
        /// 和 SendReturningTroops 走同一条分块管道，Kind="escaped"。
        /// 单发一个，所以片段就是单元素列表（EscapeReturn 那边已经存好文件了）。
        /// </summary>
        /// <summary>
        /// 重发一份已经存好的片段。label 不变（去重按 label 认），只换 revision。
        /// 给 DeliveryAck 的退避重试用。
        /// </summary>
        internal static bool Republish(string label, string path, string refs, string kind, int tile,
                                       string reason, int targetFactionId)
        {
            try
            {
                // DeliveryAck.Tick 对非 escaped 的等待项一律按 "return" 重发（那个文件不归本模块改）。
                // 部队交接的重发必须仍然是 "troops"：按 "return" 发过去，对面会把它当回程包收，
                // 把一批**已经落在对面图上的人**再组成一支自己的远行队 —— 又是"一个人变两个"。
                // 台账里记着这一批真实的 kind / 地块 / 收件人，以台账为准。
                Handover h;
                if (TryGetHandover(label, out h))
                {
                    if (h.Released || h.Stale)
                    {
                        // 本机已经收尾或陈旧：不再发包。
                        // 返回 true 只是为了让 DeliveryAck 不要打 error（它那一套会按自己的计划收尾：
                        // 重试用光后删掉等待项，本地那份照样不删）。
                        RimLog.Message(Prefix + " map xfer republish skipped label=" + label +
                                       " released=" + h.Released + " stale=" + h.Stale);
                        return true;
                    }
                    kind = KindTroops;
                    tile = h.Tile;
                    refs = h.Refs;
                    if (h.TargetFactionId > 0)
                    {
                        targetFactionId = h.TargetFactionId;
                    }
                    if (!string.IsNullOrEmpty(h.Path))
                    {
                        path = h.Path;
                    }
                }
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    RimLog.Error(Prefix + " map xfer republish: fragment missing " + path);
                    return false;
                }
                return PublishFile(path, label, refs ?? "", kind, tile, "", reason ?? "", targetFactionId);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer republish failed label=" + label + ": " + e);
                return false;
            }
        }

        internal static void SendEscapedPawn(string fragmentPath, string refs, int targetFactionId, int tile, string who, out string label)
        {
            label = "";
            try
            {
                if (string.IsNullOrEmpty(fragmentPath) || !File.Exists(fragmentPath))
                {
                    RimLog.Error(Prefix + " map xfer escape: fragment missing " + fragmentPath);
                    return;
                }
                label = "ESCAPED" + targetFactionId + "-" + tile + "-" + NextBatch();
                RimLog.Message(Prefix + " map xfer escape saved who=" + who + " tile=" + tile +
                               " to=" + targetFactionId + " bytes=" + new FileInfo(fragmentPath).Length);
                PublishFile(fragmentPath, label, refs ?? "",
                            EscapeReturn.Kind, tile, "", "escaped from " + targetFactionId + "'s map", targetFactionId);
            }
            catch (Exception e)
            {
                label = "";
                RimLog.Error(Prefix + " map xfer escape send failed: " + e);
            }
        }

        /// <summary>
        /// 收件端：把回来的那几个人在本地的那个地块上组成一支自己的远行队。
        /// 同地块已经有自己的远行队就往里加，不另开一支。
        /// </summary>
        internal static void AcceptReturningTroops(byte[] bytes, int senderFactionId, string label, int revision,
                                                   int tile, string reason, int targetFactionId)
        {
            try
            {
                int mine = FactionState.LocalFactionId();
                if (targetFactionId == 0 || targetFactionId != mine)
                {
                    RimLog.Message(Prefix + " map xfer return ignored label=" + label + " to=" + targetFactionId +
                                   " mine=" + mine);
                    return;
                }
                // 这包是广播的，同一个人可能收到两次（主机转发 + 直连）；而且发货方没收到回执
                // 会按同一个 label 重发。所以**按 label 去重**（不能带 revision —— 重发会换 revision，
                // 按 revision 认就等于每重发一次多收一批影子）。
                // 重复包也要回一条 ack，不然对方会一直重发下去。
                string seenKey = (label ?? "") + "#" + senderFactionId + "#" + tile;
                if (_returnSeen.ContainsKey(seenKey))
                {
                    RimLog.Message(Prefix + " map xfer return duplicate ignored label=" + label + " rev=" + revision);
                    DeliveryAck.SendAck(label, "return", true, "duplicate", senderFactionId);
                    return;
                }
                if (bytes == null || bytes.Length <= 0)
                {
                    RimLog.Error(Prefix + " map xfer return empty payload label=" + label);
                    return;
                }
                if (!new PlanetTile(tile).Valid)
                {
                    RimLog.Error(Prefix + " map xfer return dropped: tile invalid tile=" + tile);
                    return;
                }
                string dir = InboxDir();
                if (dir == null)
                {
                    return;
                }
                string file = Path.Combine(dir, "return-rev" + revision + "-from" + senderFactionId + "-" + label + ".xml");
                File.WriteAllBytes(file, bytes);
                List<Pawn> pawns = LoadPawnsFromFile(file);
                if (pawns == null || pawns.Count == 0)
                {
                    RimLog.Error(Prefix + " map xfer return load produced nothing file=" + file);
                    return;
                }
                Faction mineFaction = Faction.OfPlayerSilentFail;
                if (mineFaction == null)
                {
                    RimLog.Error(Prefix + " map xfer return: no player faction on this end, pawns stay in " + file);
                    return;
                }
                List<Pawn> ready = new List<Pawn>();
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null || p.Destroyed || p.Dead)
                    {
                        continue;
                    }
                    // 这些 id 是图主端分配的，本地必须换新的，否则会撞上本地既有物件。
                    p.thingIDNumber = Find.UniqueIDsManager.GetNextThingID();
                    if (p.Faction != mineFaction)
                    {
                        try
                        {
                            p.SetFaction(mineFaction);
                        }
                        catch (Exception fe)
                        {
                            RimLog.Warning(Prefix + " map xfer return SetFaction failed id=" + p.thingIDNumber + ": " + fe.Message);
                        }
                    }
                    ready.Add(p);
                }
                // 同 AcceptTroops：换号就是改 Thing.GetHashCode() 的取值，原版 PawnTextureAtlas 的
                // 字典以它当哈希。片段里读出来的人此刻还没 Spawned，正常不会命中；命中就整批重烘。
                for (int i = 0; i < ready.Count; i++)
                {
                    Pawn reIded = ready[i];
                    if (reIded != null && !reIded.Destroyed && reIded.Spawned)
                    {
                        InvalidatePawnAtlas("return accept re-numbered a pawn that is already spawned: " +
                                            (reIded.LabelShort ?? "?"));
                        break;
                    }
                }
                if (ready.Count == 0)
                {
                    RimLog.Error(Prefix + " map xfer return: every pawn was dead/destroyed, nothing added");
                    return;
                }
                // 收件端兜底：人要回自己家了，身上不能还挂着任何 HostFaction。
                // 正常情况下发货端已经在 SendReturningTroops 里摘过（以及 Pawn.ExitMap 的 Postfix 摘过一次），
                // 这里是给"旧版片段 / 别的路径写出来的片段"留的一道闸：
                // 挂着客人身份回来的人，IsColonistPlayerControlled 是 false（Verse/Pawn.cs:778-790），
                // 玩家看到的就是"人回来了但指挥不动、工作标签里也没有他"。
                GuestIdentity.ClearAnyGuestStatus(ready, "return accepted tile=" + tile);
                Caravan caravan = PlaceInCaravanAt(ready, mineFaction, tile, "return label=" + label);
                RimLog.Message(Prefix + " map xfer return accepted label=" + label + " tile=" + tile +
                               " pawns=" + ready.Count + " reason=" + (reason ?? "") +
                               " caravan=" + (caravan != null));
                // 去重表记在这里、不是记在方法开头 —— 记在前面的话，上面任何一条失败路径
                // （tile 无效 / 片段读不出来 / 本端还没玩家派系）都会把 label 标成"见过"，
                // 对面按同一个 label 重发时就会命中 duplicate 分支并回一条 ok 回执，
                // 对面收到回执就把人删了 —— 而这边一个人都没收下。人就这么两边都没了。
                RememberReturnSeen(seenKey);
                // 收下了才回执；对方收到这个才允许删本地那份。丢包重发的时候靠它收敛。
                DeliveryAck.SendAck(label, "return", true, "", senderFactionId);
                // 用户口径（2026-12-03）：人已经在世界地图上变成自己的远行队了，这块地的镜像图
                // 就该撤掉 —— 我的人都不在那儿了，没道理还挂着一张别人的地图让我翻。
                // 撤图走原版流程，图上残留的副本（假人）一并销毁。
                MirrorStream.DropMirrorAt(tile);
                try
                {
                    Messages.Message("你的 " + ready.Count + " 人回来了（地块 " + tile + "）" +
                                     (string.IsNullOrEmpty(reason) ? "" : "：" + reason),
                                     MessageTypeDefOf.PositiveEvent, false);
                }
                catch (Exception)
                {
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer return accept failed label=" + label + ": " + e);
            }
        }

        /// <summary>
        /// 把一批已经到本端的人放进本端世界地图：同地块已经有自己的远行队就并进去，没有就新开一支。
        ///
        /// 为什么单独抽出来：这条落位规则现在有两个调用方 —— AcceptReturningTroops（按按钮回家 / 撤退）
        /// 和 EscapeReturn 的「本端一个自由殖民者都不剩了」兜底。两处必须是同一套口径，否则
        /// 一个建新队、一个加旧队，人会分到两支远行队里去。
        ///
        /// CaravanMaker.MakeCaravan(IEnumerable&lt;Pawn&gt;, Faction, PlanetTile, bool addToWorldPawnsIfNotAlready)
        /// —— Assembly-CSharp RimWorld.Planet.CaravanMaker.MakeCaravan：建 WorldObject、Add 进
        /// Find.WorldObjects、逐个 AddPawn 之后 `if (addToWorldPawnsIfNotAlready &amp;&amp; !pawn.IsWorldPawn()) PassToWorld(pawn)`。
        /// addToWorldPawnsIfNotAlready 必须传 true，否则人不进世界层，存档里没有他。
        /// </summary>
        internal static Caravan PlaceInCaravanAt(List<Pawn> ready, Faction mineFaction, int tile, string why)
        {
            if (ready == null || ready.Count == 0 || mineFaction == null || tile < 0)
            {
                return null;
            }
            if (!new PlanetTile(tile).Valid)
            {
                RimLog.Error(Prefix + " map xfer caravan place: tile invalid tile=" + tile + " why=" + why);
                return null;
            }
            Caravan existing = null;
            try
            {
                foreach (Caravan c in Find.WorldObjects.Caravans)
                {
                    if (c != null && !c.Destroyed && c.Faction == mineFaction && c.Tile.tileId == tile)
                    {
                        existing = c;
                        break;
                    }
                }
            }
            catch (Exception)
            {
            }
            Caravan caravan = existing;
            if (caravan != null)
            {
                for (int i = 0; i < ready.Count; i++)
                {
                    Pawn p = ready[i];
                    if (p == null || caravan.ContainsPawn(p))
                    {
                        continue;
                    }
                    caravan.AddPawn(p, false);
                    // Caravan.AddPawn 自己只做 DeSpawnOrDeselect + 塞进 pawns 容器，不把人登记进
                    // Find.WorldPawns（那个 PassToWorld 是 CaravanMaker.MakeCaravan 额外做的）：
                    // 不补这一步，人虽然在远行队里、也算进 GameEnder 的 Caravan 判定，但按 id 找不到他
                    // （DeliveryAck.Resolve / 存档里的世界 pawn 点名都会落空）。对齐原版 MakeCaravan 的写法。
                    if (!p.IsWorldPawn())
                    {
                        Find.WorldPawns.PassToWorld(p);
                    }
                }
                RimLog.Message(Prefix + " map xfer return: joined the caravan already at tile=" + tile +
                               " added=" + ready.Count + " why=" + why);
            }
            else
            {
                caravan = CaravanMaker.MakeCaravan(ready, mineFaction, new PlanetTile(tile), true);
                RimLog.Message(Prefix + " map xfer return: new caravan at tile=" + tile +
                               " pawns=" + ready.Count + " why=" + why);
            }
            return caravan;
        }

        /// <summary>
        /// 本端是不是「一个自由殖民者都不剩了」（地图上 / 远行队里 / 运输舱里都没有）。
        ///
        /// 口径对齐 Assembly-CSharp RimWorld.GameEnder.CheckOrUpdateGameOver：它只看
        ///   · 每张图 mapPawns.FreeColonistsSpawnedOrInPlayerEjectablePodsCount &gt;= 1
        ///   · Find.WorldObjects.Caravans 里 IsPlayerControlled 且有人 IsColonist &amp;&amp; HostFaction == null
        ///   · Find.WorldObjects.TravellingTransporters 的 PodsHaveAnyFreeColonist
        /// —— **不看 Find.WorldPawns**。所以被挂进世界层的人对它是隐形的，400 tick 之后就是
        /// 「GameOverEveryoneDead」。
        ///
        /// 比原版更严的一点：镜像图（MapMirror.IsMirror）里的人不算。镜像图上的"我的人"是
        /// 对面那张图上那个人的本地副本，图一撤就没了（2026-12-08 22:22:21 实测：
        /// 镜像图撤掉之后本端立刻一个自由殖民者都没有）—— 拿它当"我还有”会把全灭判定推后 400 tick 再砸下来。
        /// </summary>
        internal static bool PlayerHasNoFreeColonist()
        {
            try
            {
                List<Map> maps = Find.Maps;
                if (maps != null)
                {
                    for (int i = 0; i < maps.Count; i++)
                    {
                        Map map = maps[i];
                        if (map == null || MapMirror.IsMirror(map) || map.mapPawns == null)
                        {
                            continue;
                        }
                        if (map.mapPawns.FreeColonistsSpawnedOrInPlayerEjectablePodsCount >= 1)
                        {
                            return false;
                        }
                    }
                }
                Faction mine = Faction.OfPlayerSilentFail;
                if (mine != null && Find.WorldObjects != null)
                {
                    List<Caravan> caravans = Find.WorldObjects.Caravans;
                    for (int i = 0; i < caravans.Count; i++)
                    {
                        Caravan c = caravans[i];
                        if (c == null || c.Destroyed || c.Faction != mine)
                        {
                            continue;
                        }
                        List<Pawn> inside = c.PawnsListForReading;
                        for (int j = 0; j < inside.Count; j++)
                        {
                            Pawn p = inside[j];
                            if (p != null && !p.Dead && p.IsColonist && p.HostFaction == null)
                            {
                                return false;
                            }
                        }
                    }
                    List<TravellingTransporters> pods = Find.WorldObjects.TravellingTransporters;
                    for (int i = 0; i < pods.Count; i++)
                    {
                        if (pods[i] != null && pods[i].PodsHaveAnyFreeColonist)
                        {
                            return false;
                        }
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " map xfer free-colonist probe failed: " + e.Message);
                return false;
            }
        }

        private static void RememberReturnSeen(string seenKey)
        {
            try
            {
                if (_returnSeen.Count > 128)
                {
                    _returnSeen.Clear();
                }
                _returnSeen[seenKey] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            catch
            {
            }
        }

        internal static List<Pawn> LoadPawnsFromFile(string file)
        {
            try
            {
                Scribe.loader.InitLoading(file);
                Scribe.mode = LoadSaveMode.LoadingVars;
                // Same hole MapMirror.Load had: a troop fragment names Ideo_38 / Faction_52 on every
                // pawn, and the loader can only resolve those against objects registered in THIS load.
                // Without this line p.Ideo came back null, Pawn_IdeoTracker.PostLoadInit threw
                // ("Could not do PostLoadInit on RimWorld.Pawn_IdeoTracker", 3x for 3 pawns), and the
                // render tree never resolved — a spawned pawn that is never drawn.
                MapMirror.RegisterLocalCrossRefs();
                List<Pawn> list = null;
                Scribe_Collections.Look(ref list, "pawns", LookMode.Deep);
                Scribe.loader.FinalizeLoading();
                return list;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer troop load failed: " + e);
                return null;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }

        /// <summary>Where troops land: a map this end actually owns. Never a mirror — a mirror is
        /// someone else's map and its owner is the one that has to spawn them.</summary>
        internal static Map TargetMapForTroops()
        {
            return TargetMapForTroops(-1);
        }

        /// <summary>
        /// tile &gt;= 0 pins the landing to the settlement at that tile (the map the requester asked
        /// for). If this end has no map there yet, fall back to the colony and say so — landing on
        /// the wrong map silently would be worse than a visible warning.
        /// </summary>
        internal static Map TargetMapForTroops(int tileId)
        {
            try
            {
                if (tileId >= 0)
                {
                    Map at = ColonyAt(tileId);
                    if (at != null)
                    {
                        return at;
                    }
                    RimLog.Warning(Prefix + " map xfer troops: no local map at tile=" + tileId +
                                   ", falling back to the colony");
                }
                Map home = CurrentColony();
                if (home != null && !MapMirror.IsMirror(home))
                {
                    return home;
                }
                if (Current.Game != null)
                {
                    for (int i = 0; i < Current.Game.Maps.Count; i++)
                    {
                        Map m = Current.Game.Maps[i];
                        if (m != null && !MapMirror.IsMirror(m))
                        {
                            return m;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map xfer troop target lookup failed: " + e.Message);
            }
            return null;
        }

        private static string ShaHex(byte[] bytes)        {
            using (SHA256 sha256 = SHA256.Create())
            {
                byte[] hash = sha256.ComputeHash(bytes);
                string text = "";
                for (int i = 0; i < hash.Length; i++)
                {
                    text += hash[i].ToString("x2");
                }
                return text;
            }
        }
    }
}
