using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar
{
    /// <summary>
    /// Turns a received map fragment into a real second Map on this end.
    ///
    /// Authority rule (user, 2026-12-02): 谁的地图谁权威 — a map is computed by the machine that
    /// owns it. So a map loaded here from a peer is a MIRROR: it is shown, never ticked, never
    /// saved, and this end never decides anything about it. The owner of that map keeps being
    /// the single source of truth; anything we need from it arrives as data (step 3/4).
    ///
    /// Loading recipe is the one probe 4 proved (shape "P"): parents first, then the map, then
    /// FinalizeLoading inside ProgramState.MapInitializing so filth/listers get built.
    /// Shape "D"/"M" both died in MapPlantGrowthRateCalculator.BuildFor -> Map.get_Biome,
    /// which is why the parents node is not optional.
    /// </summary>
    public static class MapMirror
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>Maps that came from a peer. These are the ones that must not tick.</summary>
        private static readonly HashSet<Map> Mirrors = new HashSet<Map>();

        /// <summary>
        /// How many of Current.Game.Maps came from a peer. The save path deliberately leaves these
        /// out (GameDataSaveLoader.SaveGame is patched for it), so anything that compares
        /// "maps in the file" against "maps in the game" has to subtract this or it reports a
        /// false mismatch on every snapshot.
        /// </summary>
        internal static int MirrorCount => Mirrors.Count;

        private static string _pendingPath;
        private static int _pendingTile = -1;
        private static string _pendingSha = "";

        /// <summary>One live mirror per source tile, plus the sha it was built from.</summary>
        private static readonly Dictionary<string, Map> MirrorByKey = new Dictionary<string, Map>();
        private static readonly Dictionary<string, string> ShaByKey = new Dictionary<string, string>();

        private static string KeyOf(int tile, Map map)
        {
            if (tile >= 0)
            {
                return "tile:" + tile;
            }
            return map != null ? SegmentKey(map) : "unknown";
        }

        /// <summary>
        /// 把一张镜像图从"这是别人的图"名单里摘掉。撤图本身由调用方走原版撤图流程，
        /// 这里只负责我们自己的簿记 —— 不摘干净的话存档排除、镜像查找都会摸到已释放的地图。
        /// </summary>
        internal static void Unregister(Map map, int tile)
        {
            try
            {
                if (map == null)
                {
                    return;
                }
                Mirrors.Remove(map);
                string key = KeyOf(tile, map);
                MirrorByKey.Remove(key);
                ShaByKey.Remove(key);
                // parent 可能为 null（撤图前已清），字典按 tile 再扫一遍兜底。
                if (tile >= 0)
                {
                    MirrorByKey.Remove("tile:" + tile);
                    ShaByKey.Remove("tile:" + tile);
                }
                RimLog.Message(Prefix + " map mirror unregistered tile=" + tile +
                               " leftMirrors=" + Mirrors.Count);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map mirror unregister failed: " + e.Message);
            }
        }

        /// <summary>
        /// 换局 / 关会话时把镜像簿记整表清空。由 Session.Shutdown 调用（Session.cs 不在本文件
        /// 范围，这里只提供入口，谁接谁在那边加一行 MapMirror.ResetAll()）。
        ///
        /// 为什么必须有这几张表都是进程级静态表：换局以后它们还留着上一局的 Map 对象和
        /// tile→sha 记录，于是
        ///   - Load 认为「这个 tile 已经加载过、sha 没变」，把上一局的死图返回（见 Load 里的判活）；
        ///   - MirrorCount 虚高，存档排除和 TroopCommand / WorldSync 的核对全按错的数算；
        ///   - SegmentOf 里残留 tile→段号，会让新一局的第一张图沿用旧段号。
        ///
        /// 刻意不碰的两样（改了就是数据事故）：
        ///   - 本地图的 UniqueIDsManager 计数器 —— 回退会让本地新发的 id 撞上已经发出去的；
        ///   - 已经按 segment 重编过号的真图数据 —— 那些号已经写进世界（pawn 引用、存档、
        ///     网络包）里了，回头再改一次只会让它们全部对不上。
        /// _nextSegment 也保持单调不回退：宁可段号用得快一点，也不要新图拿到旧图用过的段。
        ///
        /// 若此刻还有镜像图挂在 Current.Game.Maps 里，这里不拆图（拆图是撤图流程的事），
        /// 只打一条 Warning —— 调用点在会话还活着的时候 = 那些图从此不再被当成镜像。
        /// </summary>
        internal static void ResetAll()
        {
            try
            {
                int resident = 0;
                if (Current.Game != null && Current.Game.Maps != null)
                {
                    foreach (Map m in Mirrors)
                    {
                        if (m != null && Current.Game.Maps.Contains(m))
                        {
                            resident++;
                        }
                    }
                }
                int mirrors = Mirrors.Count;
                int keys = MirrorByKey.Count;
                int shas = ShaByKey.Count;
                int segments = SegmentOf.Count;
                int detached = Detached.Count;
                Mirrors.Clear();
                MirrorByKey.Clear();
                ShaByKey.Clear();
                SegmentOf.Clear();
                Detached.Clear();
                _pendingPath = null;
                _pendingTile = -1;
                _pendingSha = "";
                _saveReturnMap = null;
                _saveReturnPos = IntVec3.Invalid;
                _saveReturnValid = false;
                _restoreMisses = 0;
                _saveDepth = 0;
                _detachStampMs = 0L;
                RimLog.Message(Prefix + " map mirror reset: mirrors=" + mirrors + " keys=" + keys +
                               " shas=" + shas + " segments=" + segments + " detachedLeft=" + detached +
                               " stillResident=" + resident + " nextSegment=" + _nextSegment);
                if (resident > 0)
                {
                    RimLog.Warning(Prefix + " map mirror reset: " + resident +
                                   " 张镜像图仍在地图列表里，它们从此不再被当成镜像（不该在会话还活着时调 ResetAll）");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map mirror reset failed: " + e.Message);
            }
        }
        private static bool _patched;

        /// <summary>
        /// TickList is a MapComponent; the map field lives on the base type and Harmony's
        /// FieldRefAccess refused it (field is protected), so it is resolved with plain reflection
        /// once and cached. A wrong answer here would leave pawns walking, hence the loud log.
        /// </summary>
        private static FieldInfo _tickListMapField;
        private static bool _tickListMapTried;

        private static Map MapOfTickList(TickList tl)
        {
            if (!_tickListMapTried)
            {
                _tickListMapTried = true;
                for (Type t = typeof(TickList); t != null && _tickListMapField == null; t = t.BaseType)
                {
                    _tickListMapField = t.GetField("map", BindingFlags.Instance | BindingFlags.Public |
                                                         BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                }
                RimLog.Message(Prefix + " map mirror: TickList.map field " +
                               (_tickListMapField == null ? "NOT FOUND" : "ok on " + _tickListMapField.DeclaringType.Name));
            }
            if (_tickListMapField == null || tl == null)
            {
                return null;
            }
            try
            {
                return _tickListMapField.GetValue(tl) as Map;
            }
            catch
            {
                return null;
            }
        }

        public static bool IsMirror(Map map)
        {
            return map != null && Mirrors.Contains(map);
        }

        internal static void QueueLoad(string file)
        {
            QueueLoad(file, -1, "");
        }

        /// <summary>
        /// tile/sha identify the piece being loaded. They are used to keep exactly ONE map per
        /// source tile in memory: a re-send with the same sha is skipped, a re-send with a new sha
        /// replaces the old map. Without that, loading the same tile twice produced two live maps
        /// holding the SAME thing ids (same segment key => same offset), which breaks the global
        /// uniqueness of thingIDNumber.
        /// </summary>
        internal static void QueueLoad(string file, int tile, string sha)
        {
            if (string.IsNullOrEmpty(file))
            {
                return;
            }
            _pendingPath = file;
            _pendingTile = tile;
            _pendingSha = sha ?? "";
            RimLog.Message(Prefix + " map mirror queued file=" + file + " tile=" + tile +
                           " sha=" + Short(sha));
        }

        private static string Short(string sha)
        {
            if (string.IsNullOrEmpty(sha))
            {
                return "-";
            }
            return sha.Substring(0, Math.Min(8, sha.Length));
        }

        /// <summary>Called from the two poll patches. Only loads once a game is actually running.</summary>
        internal static void Tick()
        {
            Heartbeat();
            TickSaveTest();
            // 存档兜底每帧跑一次：SaveGame 抛异常时 Harmony 不会执行 Postfix，只有这一道能把
            // 镜像图挂回地图列表、把镜头还回去（详见 ReattachWatchdog）。
            ReattachWatchdog();
            if (_pendingPath == null)
            {
                return;
            }
            if (Current.Game == null || Current.ProgramState != ProgramState.Playing)
            {
                return;
            }
            string file = _pendingPath;
            int tile = _pendingTile;
            string sha = _pendingSha;
            _pendingPath = null;
            _pendingTile = -1;
            _pendingSha = "";
            Load(file, tile, sha);
        }

        internal static Map Load(string file)
        {
            return Load(file, -1, "");
        }

        /// <summary>
        /// Evict the map currently registered for this key. Called before loading a newer revision
        /// so that exactly one live map exists per source tile.
        /// </summary>
        private static void EvictMirror(string key, string why)
        {
            Map old;
            if (key == null || !MirrorByKey.TryGetValue(key, out old) || old == null)
            {
                return;
            }
            try
            {
                int oldIndex = old.Index;
                if (Current.Game != null && ReferenceEquals(Find.CurrentMap, old))
                {
                    Map fallback = null;
                    foreach (Map m in Current.Game.Maps)
                    {
                        if (m != null && !ReferenceEquals(m, old))
                        {
                            fallback = m;
                            break;
                        }
                    }
                    if (fallback != null)
                    {
                        Current.Game.CurrentMap = fallback;
                        RimLog.Message(Prefix + " map mirror: stepped off the mirror before evicting it");
                    }
                }
                Mirrors.Remove(old);
                MirrorByKey.Remove(key);
                ShaByKey.Remove(key);
                try
                {
                    Current.Game.DeinitAndRemoveMap(old, false);
                }
                catch (Exception de)
                {
                    RimLog.Warning(Prefix + " map mirror evict deinit failed, list-only removal: " + de.Message);
                    if (Current.Game != null)
                    {
                        Current.Game.Maps.Remove(old);
                    }
                }
                RimLog.Message(Prefix + " map mirror evicted key=" + key + " index=" + oldIndex +
                               " why=" + why);
            }
            catch (Exception e)
            {
                // The old map is still resident. Reusing its segment would hand out the same ids
                // again, so drop the cached segment: the next load gets a fresh one. Idempotency is
                // lost for this tile, but an id collision is the worse of the two.
                SegmentOf.Remove(key);
                RimLog.Error(Prefix + " map mirror evict failed key=" + key + ": " + e);
            }
        }

        /// <summary>
        /// 这张登记过的镜像图还活着吗。判据与 MirrorStream.MirrorAt 逐字对齐：数据还在
        /// （info != null）+ 还在 Current.Game.Maps 里。两边必须是同一个定义，否则一边认为
        /// 活着、另一边认为死了，就会出现「Load 返回一张没人画着的图」这种最难查的状态。
        /// 不修会怎样：换局/读档后旧 Map 对象仍满足 != null，Load 把死图当成「已经加载过」
        /// 直接返回，玩家进不去图，而镜像流按死图算坐标每帧炸一条。
        /// </summary>
        private static bool StillResident(Map map)
        {
            try
            {
                return map != null && map.info != null && Current.Game != null &&
                       Current.Game.Maps != null && Current.Game.Maps.Contains(map);
            }
            catch (Exception e)
            {
                // 判活自己炸了（地图列表正在被改）：按已死处理，走重新加载那条路。
                // 宁可多加载一次，也不能把死图当活的返回。
                RimLog.Error(Prefix + " map mirror: 判活失败，按已死处理: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// Drop a map a probe built for verification only. Same exit as EvictMirror (vanilla
        /// DeinitAndRemoveMap), but such a map was never registered under a key, so it cannot be
        /// found through MirrorByKey and has to be named explicitly. Never removes the only map
        /// left, because that would leave the game with nothing to draw.
        /// </summary>
        internal static void RemoveProbeMap(Map map)
        {
            if (map == null || Current.Game == null)
            {
                return;
            }
            try
            {
                int index = map.Index;
                if (ReferenceEquals(Find.CurrentMap, map))
                {
                    Map fallback = null;
                    foreach (Map m in Current.Game.Maps)
                    {
                        if (m != null && !ReferenceEquals(m, map))
                        {
                            fallback = m;
                            break;
                        }
                    }
                    if (fallback == null)
                    {
                        RimLog.Warning(Prefix + " probe map: it is the only map left, not removing it");
                        return;
                    }
                    Current.Game.CurrentMap = fallback;
                    RimLog.Message(Prefix + " probe map: stepped off it before removing");
                }
                Mirrors.Remove(map);
                try
                {
                    Current.Game.DeinitAndRemoveMap(map, false);
                }
                catch (Exception de)
                {
                    RimLog.Warning(Prefix + " probe map deinit failed, list-only removal: " + de.Message);
                    if (Current.Game != null)
                    {
                        Current.Game.Maps.Remove(map);
                    }
                }
                int left = Current.Game != null ? Current.Game.Maps.Count : -1;
                RimLog.Message(Prefix + " probe map removed index=" + index + " mapsNow=" + left);
            }
            catch (Exception e)
            {
                SegmentOf.Remove(SegmentKey(map));
                RimLog.Error(Prefix + " probe map remove failed: " + e);
            }
        }

        /// <summary>
        /// Pawn count per faction, so "pawns=64" becomes "faction 51 holds 1 of the 3 that were
        /// handed over". A dropped pawn otherwise only moves a total that nobody can interpret.
        /// </summary>
        private static string DescribePawnsByFaction(Map map)
        {
            try
            {
                if (map == null || map.mapPawns == null)
                {
                    return "none";
                }
                Dictionary<int, int> counts = new Dictionary<int, int>();
                List<Pawn> all = map.mapPawns.AllPawns;
                for (int i = 0; i < all.Count; i++)
                {
                    Pawn p = all[i];
                    if (p == null)
                    {
                        continue;
                    }
                    int fid = p.Faction != null ? p.Faction.loadID : -1;
                    int seen;
                    counts[fid] = counts.TryGetValue(fid, out seen) ? seen + 1 : 1;
                }
                if (counts.Count == 0)
                {
                    return "none";
                }
                List<string> parts = new List<string>(counts.Count);
                foreach (KeyValuePair<int, int> pair in counts)
                {
                    parts.Add((pair.Key < 0 ? "null" : pair.Key.ToString()) + ":" + pair.Value);
                }
                return string.Join(",", parts);
            }
            catch (Exception e)
            {
                return "err:" + e.Message;
            }
        }

        /// <summary>
        /// The loader resolves Scribe_References through CrossRefHandler.loadedObjectDirectory, and
        /// that directory only holds what THIS load has seen. A fragment carries no ideo or faction
        /// nodes, so every pawn's reference dangles. Register the objects this end already has; the
        /// field is private but RegisterLoaded is public.
        ///
        /// Shared by both fragment loaders on purpose: maps (MapMirror.Load) and troop batches
        /// (MapTransfer.LoadPawnsFromFile). Fixing only the map side left every landed pawn with
        /// p.Ideo == null, which threw in Pawn_IdeoTracker.PostLoadInit and kept its render tree
        /// from ever being built.
        /// </summary>
        internal static void RegisterLocalCrossRefs()
        {
            try
            {
                if (Scribe.loader == null || Current.Game == null)
                {
                    return;
                }
                CrossRefHandler handler = Scribe.loader.crossRefs;
                if (handler == null)
                {
                    RimLog.Error(Prefix + " map mirror: no CrossRefHandler, references will dangle");
                    return;
                }
                if (_crossRefDirectory == null)
                {
                    _crossRefDirectory = AccessTools.FieldRefAccess<CrossRefHandler, LoadedObjectDirectory>("loadedObjectDirectory");
                }
                LoadedObjectDirectory directory = _crossRefDirectory == null ? null : _crossRefDirectory(handler);
                if (directory == null)
                {
                    RimLog.Error(Prefix + " map mirror: loadedObjectDirectory not reachable, references will dangle");
                    return;
                }
                int count = 0;
                List<Ideo> ideos = PeaceOrWar.Net.IdeoSync.AllIdeos();
                if (ideos != null)
                {
                    for (int i = 0; i < ideos.Count; i++)
                    {
                        if (ideos[i] != null)
                        {
                            directory.RegisterLoaded(ideos[i]);
                            count++;
                        }
                    }
                }
                if (Find.FactionManager != null)
                {
                    IReadOnlyList<Faction> factions = Find.FactionManager.AllFactionsListForReading;
                    for (int i = 0; i < factions.Count; i++)
                    {
                        if (factions[i] != null)
                        {
                            directory.RegisterLoaded(factions[i]);
                            count++;
                        }
                    }
                }
                RimLog.Message(Prefix + " map mirror: pre-registered " + count +
                               " cross-refs (ideos+factions) so fragment pawn references resolve");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map mirror: cross-ref pre-registration failed: " + e);
            }
        }

        private static AccessTools.FieldRef<CrossRefHandler, LoadedObjectDirectory> _crossRefDirectory;

        internal static Map Load(string file, int tile, string sha)
        {
            if (!File.Exists(file))
            {
                RimLog.Error(Prefix + " map mirror xml missing " + file);
                return null;
            }
            // Exactly one live map per source tile. Same sha => nothing to do (the map already in
            // memory already carries these ids). New sha => evict the old one FIRST, because both
            // would otherwise get the same segment offset and hand out identical thing ids.
            string key = tile >= 0 ? "tile:" + tile : null;
            if (key != null)
            {
                Map existing;
                if (MirrorByKey.TryGetValue(key, out existing) && existing != null)
                {
                    if (!StillResident(existing))
                    {
                        // 登记表里有这张图 ≠ 它还活着。换局/读档/撤图之后旧 Map 对象还在堆上，
                        // 只是已经不在 Current.Game.Maps 里了；原来这里只判 != null，于是下面那条
                        // 「同 sha 就跳过」会把一张谁也不画的死图原样返回给调用方：玩家点了进入，
                        // 屏幕上一帧都不变，而 MirrorStream 还在按这张死图的尺寸算坐标
                        // （2026-12-03 那边就这么刷了两万条空引用）。判活口径照抄
                        // MirrorStream.MirrorAt（MirrorStream.cs:3228-3237），两边必须是同一个定义。
                        RimLog.Warning(Prefix + " map mirror skip-stale: key=" + key +
                                       " 登记着的图已不在地图列表里，清掉登记后按正常路径重新加载 info=" +
                                       (existing.info == null ? "null" : "ok"));
                        Unregister(existing, tile);
                        // 清流的那一半同样照 DropMirrorAt：MirrorByTile/PawnsByTile/Motions 一次摘干净，
                        // 并 SendUnwatch 让图主别再往这条已经没人看的流里灌包。
                        // DropMirrorAt 自带「不在列表里就不 DeinitAndRemoveMap」，不会去动一张死图。
                        try
                        {
                            PeaceOrWar.Net.MirrorStream.DropMirrorAt(tile);
                        }
                        catch (Exception dropEx)
                        {
                            RimLog.Warning(Prefix + " map mirror skip-stale: 清流失败（本文件的表已清）: " +
                                           dropEx.Message);
                        }
                    }
                    else
                    {
                        string existingSha;
                        ShaByKey.TryGetValue(key, out existingSha);
                        if (!string.IsNullOrEmpty(sha) && sha == existingSha)
                        {
                            RimLog.Message(Prefix + " map mirror skip: key=" + key + " already loaded sha=" +
                                           Short(sha) + " (no second map, no second id set)");
                            return existing;
                        }
                        RimLog.Message(Prefix + " map mirror: key=" + key + " has an older revision (sha=" +
                                       Short(existingSha) + " now " + Short(sha) + "), evicting it first");
                        EvictMirror(key, "newer revision");
                    }
                }
            }
            Map loaded = null;
            try
            {
                RimLog.Message(Prefix + " map mirror load begin file=" + Path.GetFileName(file) +
                               " state=" + Current.ProgramState + " maps=" + (Current.Game != null ? Current.Game.Maps.Count : -1));
                Scribe.loader.InitLoading(file);
                Scribe.mode = LoadSaveMode.LoadingVars;
                // A fragment is loaded on its own, so its cross-references (Ideo_38, Faction_52 on
                // every pawn) can only resolve against objects registered in this loader. Without
                // this, p.Ideo came back null and vanilla's Certainty getter threw inside ExposeData
                // (2026-12-03 00:14, 21 x "Could not resolve reference Ideo_38").
                RegisterLocalCrossRefs();
                List<WorldObject> parents = null;
                Scribe_Collections.Look(ref parents, "parents", LookMode.Deep);
                Scribe_Deep.Look(ref loaded, "map");
                Scribe.loader.FinalizeLoading();

                if (loaded == null)
                {
                    RimLog.Error(Prefix + " map mirror load failed: map node empty");
                    return null;
                }
                string parentNote = "null";
                WorldObject parent = loaded.info != null ? loaded.info.parent : null;
                if (parent != null)
                {
                    parentNote = parent.GetUniqueLoadID() + " tile=" + parent.Tile + " valid=" + parent.Tile.Valid +
                                 " faction=" + (parent.Faction != null ? parent.Faction.loadID.ToString() : "null");
                }

                if (!Current.Game.Maps.Contains(loaded))
                {
                    Current.Game.Maps.Add(loaded);
                }

                ProgramState savedState = Current.ProgramState;
                try
                {
                    // FinalizeLoading builds listers; filth only registers its home-area lister
                    // while MapInitializing, which is how the vanilla loader does it.
                    Current.ProgramState = ProgramState.MapInitializing;
                    loaded.FinalizeLoading();
                }
                finally
                {
                    Current.ProgramState = savedState;
                }

                // 片段是**图主**存的，里面的客人身份也是按图主那个世界成立的：我们交过去的
                // 那几个人在图主端是「图主派系的客人」（GuestIdentity.MarkAsGuests），这个
                // hostFactionInt 跟着 Scribe 一起进了片段（Pawn_GuestTracker.ExposeData 第一行）。
                // 镜像端如果不摘，本端自己的小人就带着「别人是我主子」这个字段回来：
                // mapPawns.FreeColonists 把他们排除（头像栏空分组）、IsColonistPlayerControlled
                // 变 false（征召/攻击/区域策略/健康整排 gizmo 不出）—— 2026-12-08 19:09:50 那次
                // 进图之后用户报的「远行队失去操控权 + 头像栏没人」就是这个字段。
                // 只摘「自己的小人 + GuestStatus == Guest + 主子是别人家」那种，别人的东西一个字不动。
                if (loaded.mapPawns != null)
                {
                    try
                    {
                        List<Pawn> mirrorPawns = new List<Pawn>(loaded.mapPawns.AllPawns);
                        int freed = PeaceOrWar.Net.GuestIdentity.ClearForeignGuestStatusOnMirror(
                            mirrorPawns, "mirror tile=" + tile);
                        RimLog.Message(Prefix + " map mirror guest identity: cleared=" + freed + "/" +
                                       mirrorPawns.Count + " tile=" + tile +
                                       " (our own pawns must stay player-controlled on this end)");
                    }
                    catch (Exception gie)
                    {
                        RimLog.Warning(Prefix + " map mirror guest identity failed tile=" + tile +
                                       ": " + gie.Message);
                    }
                }

                Mirrors.Add(loaded);
                string regKey = KeyOf(tile, loaded);
                MirrorByKey[regKey] = loaded;
                ShaByKey[regKey] = sha ?? "";
                RimLog.Message(Prefix + " map mirror registered key=" + regKey + " sha=" + Short(sha));
                // A new map with pawns on it changes how the colonist bar groups portraits.
                try
                {
                    if (Find.ColonistBar != null)
                    {
                        Find.ColonistBar.MarkColonistsDirty();
                    }
                }
                catch (Exception ce)
                {
                    RimLog.Warning(Prefix + " colonist bar refresh failed: " + ce.Message);
                }

                // Vanilla's Map.FinalizeInit queues RegenerateEverythingNow through a LongEventHandler
                // callback; a map injected outside a long event never gets that callback, and the
                // result is exactly what the user saw on 2026-12-02: terrain mesh missing (black),
                // while dynamic drawers (pawns, motes) still paint. Build the mesh ourselves.
                try
                {
                    loaded.mapDrawer.RegenerateEverythingNow();
                }
                catch (Exception de)
                {
                    RimLog.Error(Prefix + " map mirror mesh regen failed: " + de);
                }

                int renumbered = RenumberThings(loaded);

                // Fog is CONTENT, not a rendering bug. The fragment carries the owner's own fog grid
                // (unexplored mountain interiors, the inside of other people's houses), and vanilla
                // draws it as the grey fog overlay. An earlier build cleared it and the user lost
                // exactly that overlay — the black screen was the skipped draw call, not fog.
                // So: count it for the record, never touch it.
                try
                {
                    int total = loaded.Size.x * loaded.Size.z;
                    int fogged = 0;
                    foreach (IntVec3 c in loaded.AllCells)
                    {
                        if (loaded.fogGrid.IsFogged(c))
                        {
                            fogged++;
                        }
                    }
                    RimLog.Message(Prefix + " map mirror fog kept=" + fogged + "/" + total + " (not cleared)");
                }
                catch (Exception fe)
                {
                    RimLog.Error(Prefix + " map mirror fog count failed: " + fe);
                }

                RimLog.Message(Prefix + " map mirror load ok index=" + loaded.Index +
                               " maps=" + Current.Game.Maps.Count +
                               " size=" + loaded.Size.x + "x" + loaded.Size.z +
                               " pawns=" + loaded.mapPawns.AllPawns.Count +
                               " byFaction=" + DescribePawnsByFaction(loaded) +
                               " parent=" + parentNote +
                               " renumbered=" + renumbered +
                               " frozen=True owner=" + (parent != null && parent.Faction != null ? parent.Faction.Name : "unknown"));

                // If THIS end asked for this tile, step into it now. Whoever requested is the only
                // one that moves the camera; a broadcast recipient leaves it where it was.
                int mirrorTile = (loaded.info != null && loaded.info.parent != null) ? loaded.info.parent.Tile.tileId : -1;
                // Build the viewer-side index BEFORE anyone can switch to the map: the owner starts
                // sending positions the moment this map exists, and ids on the wire are the owner's.
                PeaceOrWar.Net.MirrorStream.OnMirrorReady(loaded, mirrorTile);
                PeaceOrWar.Net.MapEnter.OnMirrorLoaded(loaded, mirrorTile);
                return loaded;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map mirror load throw: " + e);
                return null;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }

        /// <summary>
        /// Cross-end Thing id collision fix. Every machine numbers its things from zero, so the
        /// incoming fragment carries ids that are already taken here (probe 4 measured 14,831
        /// collisions).
        ///
        /// Ids are NOT drawn from UniqueIDsManager.GetNextThingID. Doing that ate 40k-50k ids per
        /// load and pushed the local counter further every time, and — worse — the same remote map
        /// loaded twice came back with completely different ids, so nothing that remembered an id
        /// (pawn references, WorldPawns, log lines, a second transfer of the same map) could be
        /// matched. A game moves maps many times, so this has to be idempotent.
        ///
        /// Each source tile gets a fixed segment the first time it is seen, and every thing is
        /// shifted by that segment's offset. Same map again in the same session => same ids.
        /// Segments sit far above anything a colony numbers locally, so the local counter is left
        /// alone and cannot collide.
        /// </summary>
        private const int SegmentBase = 200000000;   // far above local ids (a big colony is < 1e6)
        private const int SegmentSize = 4000000;     // room for one settlement map's things
        private const int MaxSegments = (int.MaxValue - SegmentBase) / SegmentSize - 1;

        private static readonly Dictionary<string, int> SegmentOf = new Dictionary<string, int>();
        private static int _nextSegment;

        /// <summary>Stable per-source key: two loads of the same settlement share one segment.</summary>
        private static string SegmentKey(Map map)
        {
            WorldObject parent = map.info != null ? map.info.parent : null;
            if (parent != null && parent.Tile.Valid)
            {
                return "tile:" + parent.Tile.tileId;
            }
            return "map:" + map.uniqueID;
        }

        private static int OffsetFor(Map map)
        {
            string key = SegmentKey(map);
            int segment;
            if (!SegmentOf.TryGetValue(key, out segment))
            {
                segment = ++_nextSegment;
                if (segment > MaxSegments)
                {
                    RimLog.Error(Prefix + " map mirror renumber: segment budget exhausted (" +
                                 segment + "), ids will not be stable");
                }
                SegmentOf[key] = segment;
            }
            return SegmentBase + segment * SegmentSize;
        }

        /// <summary>
        /// The id shift applied to everything on a mirror. Streams carry the owner's original ids,
        /// so a viewer must add this before it looks anything up.
        /// </summary>
        internal static int OffsetOf(Map map)
        {
            return map != null && IsMirror(map) ? OffsetFor(map) : 0;
        }

        private static int RenumberThings(Map map)
        {
            int offset = OffsetFor(map);
            int count = 0;
            int minId = int.MaxValue;
            int maxId = int.MinValue;
            try
            {
                List<Thing> things = map.listerThings.AllThings;
                for (int i = 0; i < things.Count; i++)
                {
                    Thing t = things[i];
                    if (t == null)
                    {
                        continue;
                    }
                    t.thingIDNumber = t.thingIDNumber + offset;
                    if (t.thingIDNumber < minId)
                    {
                        minId = t.thingIDNumber;
                    }
                    if (t.thingIDNumber > maxId)
                    {
                        maxId = t.thingIDNumber;
                    }
                    count++;
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map mirror renumber failed: " + e);
            }
            RimLog.Message(Prefix + " map mirror renumber key=" + SegmentKey(map) + " offset=" + offset +
                           " count=" + count + " min=" + (count == 0 ? 0 : minId) +
                           " max=" + (count == 0 ? 0 : maxId));
            return count;
        }

        /// <summary>
        /// Registered by hand from Bootstrap instead of an attribute patch class: a second
        /// [HarmonyPatch] class in this assembly silently did not run (2026-12-02 15:54 run),
        /// so anything that MUST hold is registered explicitly and logs whether it stuck.
        /// </summary>
        internal static void RegisterPatches(Harmony harmony)
        {
            if (_patched)
            {
                return;
            }
            _patched = true;

            MapOfTickList(null);

            // Mapped from the shipped assembly (2026-12-02). Getting this wrong cost two runs:
            //   Verse.Map.MapUpdate            -> SkyManagerUpdate, GlowGridUpdate_First,
            //                                     MapDrawer.DrawMapMesh, DrawDynamicThings
            //                                     => this is the DRAW path. Never skip it, or the
            //                                        map renders black while dynamic things still
            //                                        paint.
            //   Verse.TickManager.DoSingleTick -> MapPreTick, TickList.Tick, MapPostTick
            //                                     => this is the TIME path. Mirrors skip these.
            // MapPreTick 换成专用前缀：它除了跳过本体，还要在"这次 tick 的是哪张图"上留个记号，
            // 给 TickList.Tick 那道闸用（反射失效时靠它，见 Prefix_TickListTick）。
            Patch(harmony, typeof(Map), "MapPreTick", nameof(Prefix_MapPreTick));
            MethodInfo postTick = AccessTools.Method(typeof(Map), "MapPostTick");
            if (postTick == null)
            {
                RimLog.Error(Prefix + " map mirror: Map.MapPostTick not found — tick window will not be closed");
            }
            else
            {
                harmony.Patch(postTick,
                    prefix: new HarmonyMethod(typeof(MapMirror), nameof(Prefix_MapUpdate)),
                    postfix: new HarmonyMethod(typeof(MapMirror), nameof(Postfix_MapPostTick)));
            }
            Patch(harmony, typeof(TickList), "Tick", nameof(Prefix_TickListTick));

            // Keep mirror maps out of the save file. Vanilla writes Current.Game.Maps wholesale,
            // so the only safe place to intervene is right before the write and right after it.
            MethodInfo save = AccessTools.Method(typeof(GameDataSaveLoader), "SaveGame", new[] { typeof(string) });
            if (save == null)
            {
                RimLog.Error(Prefix + " map mirror: GameDataSaveLoader.SaveGame(string) not found — MIRROR MAPS WILL BE SAVED");
            }
            else
            {
                harmony.Patch(save,
                    prefix: new HarmonyMethod(typeof(MapMirror), nameof(Prefix_SaveGame)),
                    postfix: new HarmonyMethod(typeof(MapMirror), nameof(Postfix_SaveGame)));
                RimLog.Message(Prefix + " map mirror: patched GameDataSaveLoader.SaveGame (mirrors excluded from saves)");
            }
        }

        private static readonly List<KeyValuePair<int, Map>> Detached = new List<KeyValuePair<int, Map>>();

        /// <summary>
        /// 存档前玩家站在哪、镜头看哪。只有最外层那次 SaveGame 记（见 _saveDepth）：
        /// 嵌套保存（SaveSync 的上传、自动存档撞上来）发生时镜头早被挪到真图上了，那时再记
        /// 记下的就是"挪走以后"的位置，还原等于没还原。
        /// 不记这个字段的后果：玩家在镜像图上存一次档，画面从此永久停在自己家，得自己再点一次进入。
        /// </summary>
        private static Map _saveReturnMap;
        private static IntVec3 _saveReturnPos = IntVec3.Invalid;
        private static bool _saveReturnValid;

        /// <summary>_saveReturnMap 没能还原的次数：只用来把"每 5 秒一条"的 Warning 压成第一条。</summary>
        private static int _restoreMisses;

        /// <summary>
        /// SaveGame 的嵌套/重入深度。Prefix 加一、Postfix 减一，只有回到 0 的那次才重挂 + 还镜头。
        /// 没有它的话嵌套保存的 Postfix 会提前把 Detached 清空，外层那次就再也挂不回图了。
        /// </summary>
        private static int _saveDepth;

        /// <summary>
        /// 镜头被挪走 / 镜像图被摘出地图列表的时刻（毫秒）。0 = 没有待处理的东西。
        /// 兜底（ReattachWatchdog）按它判断"已经过去 5 秒还没收场"。
        /// </summary>
        private static long _detachStampMs;

        /// <summary>
        /// Take mirror maps out of Current.Game.Maps for the duration of the write. Never touches
        /// the map the player is standing on (removing that would change Find.CurrentMap mid-save),
        /// and swallows everything: a failure here must not stop the user's save.
        /// </summary>
        public static void Prefix_SaveGame()
        {
            try
            {
                _saveDepth++;
                if (_saveDepth == 1)
                {
                    // 最外层这次才记原样。记的是"存档前玩家站在哪"，Postfix 拿它决定要不要还镜头。
                    _saveReturnMap = Find.CurrentMap;
                    CameraDriver cam = Find.CameraDriver;
                    _saveReturnPos = cam != null ? cam.MapPosition : IntVec3.Invalid;
                    _saveReturnValid = true;
                    _restoreMisses = 0;
                    Detached.Clear();
                    _detachStampMs = 0L;
                }
                if (Mirrors.Count == 0 || Current.Game == null)
                {
                    return;
                }
                List<Map> maps = Current.Game.Maps;
                Map current = Find.CurrentMap;
                for (int i = maps.Count - 1; i >= 0; i--)
                {
                    Map m = maps[i];
                    if (m == null || !IsMirror(m))
                    {
                        continue;
                    }
                    if (ReferenceEquals(m, current))
                    {
                        // 玩家正站在镜像图上存档。原版存档一定会写当前图，所以不能像别的镜像
                        // 那样直接摘掉 —— 但也不能让它就这么写进去：那张图的每个 thing 都带着
                        // 2 亿级的重编号 id，落到盘上就是一张下次载入谁都不认的鬼图
                        // （2026-12-03 复核：这里原来只 Warning 一句就 continue，等于承认了这件事）。
                        // 做法是把镜头先挪到一张真图上，然后照常摘掉它。
                        Map fallback = null;
                        for (int j = 0; j < maps.Count; j++)
                        {
                            Map cand = maps[j];
                            if (cand != null && !IsMirror(cand))
                            {
                                fallback = cand;
                                break;
                            }
                        }
                        if (fallback == null)
                        {
                            RimLog.Warning(Prefix + " map mirror: standing on a mirror with no real map to step onto; it will be saved");
                            continue;
                        }
                        Current.Game.CurrentMap = fallback;
                        current = fallback;
                        // 挪镜头这一刻就开始计时：万一这次存档后面抛了异常（Postfix 不执行），
                        // 兜底会在 5 秒后按这个时间戳把镜头挪回镜像图。
                        _detachStampMs = NowMs();
                        RimLog.Message(Prefix + " map mirror: stepped off the mirror before saving so it stays out of the save");
                    }
                    Detached.Add(new KeyValuePair<int, Map>(i, m));
                    maps.RemoveAt(i);
                }
                if (Detached.Count > 0)
                {
                    if (_detachStampMs == 0L)
                    {
                        _detachStampMs = NowMs();
                    }
                    RimLog.Message(Prefix + " map mirror save: detached=" + Detached.Count +
                                   " mapsInSave=" + maps.Count +
                                   " cameraBefore=" + (_saveReturnMap == null ? -1 : _saveReturnMap.Index) +
                                   " cameraPos=" + _saveReturnPos);
                }
            }
            catch (Exception e)
            {
                // Prefix 自己炸了：原版 SaveGame 不会执行、Postfix 也不会执行。
                // 这里只把深度退回去（否则下一次存档会被当成嵌套，永远等不到"最外层"），
                // 镜像图和镜头都交给 ReattachWatchdog —— 那一步 5 秒后会看到 _detachStampMs
                // 并把事情收场。
                if (_saveDepth > 0)
                {
                    _saveDepth--;
                }
                if (Detached.Count > 0 && _detachStampMs == 0L)
                {
                    _detachStampMs = NowMs();
                }
                RimLog.Error(Prefix + " map mirror save detach failed: " + e);
            }
        }

        public static void Postfix_SaveGame()
        {
            try
            {
                if (_saveDepth > 1)
                {
                    // 嵌套的那一次：外层还在等自己的 Postfix，重挂和镜头都归外层管。
                    _saveDepth--;
                    RimLog.Message(Prefix + " map mirror save: nested save finished depth=" + _saveDepth +
                                   " - outermost still owns the reattach/camera");
                    return;
                }
                _saveDepth = 0;
                ReattachDetached("save returned");
                // 顺序不能反：先让图回到 Current.Game.Maps，再让 CurrentMap 指回它。
                RestoreCameraAfterSave();
                ReArmWatchdog();
            }
            catch (Exception e)
            {
                // 走到这里说明重挂没走完。Detached 里剩下的条目**不清**，留给兜底重试 ——
                // 原来 finally 一句 Detached.Clear() 会把"没插回去的"也一起忘掉，
                // 结果镜像图永久留在地图列表之外而 Mirrors/MirrorByKey 还登记着它。
                ReArmWatchdog();
                RimLog.Error(Prefix + " map mirror save postfix failed: " + e);
            }
        }

        /// <summary>
        /// 把 Prefix 摘出去的镜像图按原 index 插回 Current.Game.Maps。逐条吞异常、逐条记账：
        /// 插失败的那条留在 Detached 里等兜底重试，成功的立刻移出，所以重复调用不会把同一张图插两次。
        ///
        /// 为什么不修原来那样：Detached 的加（Prefix 里 RemoveAt）和重挂（Postfix）之间，
        /// 任何一次抛出都会让"图已经离开列表、表里还登记着"这个状态永久化。玩家会看到那张图
        /// 从地图栏里消失、再也进不去，而 Load 又认为它已经加载过。
        /// </summary>
        private static void ReattachDetached(string why)
        {
            try
            {
                if (Detached.Count == 0)
                {
                    return;
                }
                if (Current.Game == null)
                {
                    // 已经没有游戏了，插回去没有意义，表也别把死游戏的 index 带到下一局。
                    RimLog.Warning(Prefix + " map mirror save: 重挂时已没有游戏，丢弃 " + Detached.Count +
                                   " 条待重挂记录 why=" + why);
                    Detached.Clear();
                    return;
                }
                List<Map> maps = Current.Game.Maps;
                Detached.Sort((a, b) => a.Key.CompareTo(b.Key));
                List<KeyValuePair<int, Map>> failed = null;
                int inserted = 0;
                for (int i = 0; i < Detached.Count; i++)
                {
                    Map m = Detached[i].Value;
                    try
                    {
                        if (m == null || maps.Contains(m))
                        {
                            // 已经在列表里了（兜底和 Postfix 撞在一起）：再插一次就是同一张图出现两次，
                            // 那份存档/那次遍历都会因此出错，所以先判重。
                            continue;
                        }
                        maps.Insert(Math.Min(Detached[i].Key, maps.Count), m);
                        inserted++;
                    }
                    catch (Exception ie)
                    {
                        if (failed == null)
                        {
                            failed = new List<KeyValuePair<int, Map>>();
                        }
                        failed.Add(Detached[i]);
                        RimLog.Error(Prefix + " map mirror save: 重挂失败 index=" + Detached[i].Key +
                                     ": " + ie.Message);
                    }
                }
                int lost = failed == null ? 0 : failed.Count;
                Detached.Clear();
                if (failed != null)
                {
                    Detached.AddRange(failed);
                }
                if (inserted > 0 || lost > 0)
                {
                    RimLog.Message(Prefix + " map mirror save: reattached=" + inserted + " failed=" + lost +
                                   " mapsNow=" + maps.Count + " why=" + why);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map mirror save reattach threw: " + e);
            }
        }

        /// <summary>
        /// 存档期间为了把镜像图排除在外，Prefix 把 Current.Game.CurrentMap 挪到了一张真图上
        /// （那一步不能省，否则原版会把镜像连同 2 亿级的重编号 id 一起写进档）。这里把它还原回去。
        ///
        /// 不还原是什么样：玩家在对方地图上按保存，画面立刻跳回自己家，而且再也不回来 ——
        /// 每次存档都要手动再点一次"进入"。这是确定成立的缺陷。
        /// 站在真图上存档时这里什么都不做（Prefix 没挪过镜头），避免无谓的镜头跳动。
        /// </summary>
        private static void RestoreCameraAfterSave()
        {
            try
            {
                Map back = _saveReturnMap;
                IntVec3 pos = _saveReturnPos;
                bool valid = _saveReturnValid;
                if (!valid || back == null || Current.Game == null)
                {
                    ClearReturnState();
                    return;
                }
                if (!IsMirror(back))
                {
                    // 存档前站的就是真图：镜头没被挪过，收工。
                    ClearReturnState();
                    return;
                }
                if (Current.Game.Maps == null || !Current.Game.Maps.Contains(back))
                {
                    // 图还没挂回去（重挂失败 / 兜底还没跑）。**不清状态**：等 ReattachWatchdog
                    // 把图挂回去后按同一份记录补还原一次。
                    if (_restoreMisses == 0)
                    {
                        RimLog.Warning(Prefix + " map mirror save: 那张镜像图还没回到地图列表，镜头暂不还原，等兜底重试");
                    }
                    _restoreMisses++;
                    return;
                }
                Current.Game.CurrentMap = back;
                CameraDriver cam = Find.CameraDriver;
                if (cam != null && pos.IsValid)
                {
                    // 照原版接口还原视角：MapPosition 是镜头中心格，JumpToCurrentMapLoc 是原版
                    // 换图后重新对准的入口。不自己算 rootPos，也就不会和相机缩放打架。
                    cam.JumpToCurrentMapLoc(pos);
                }
                RimLog.Message(Prefix + " map mirror save: camera returned to the mirror index=" + back.Index +
                               " pos=" + pos +
                               " cameraNow=" + (cam != null ? cam.MapPosition.ToString() : "no-camera"));
                ClearReturnState();
            }
            catch (Exception e)
            {
                // 还原失败就停在这里：宁可镜头留在真图上（玩家还能玩），也不要为了一次跳转抛进存档流程。
                RimLog.Error(Prefix + " map mirror save: 还原镜头失败: " + e);
            }
        }

        private static void ClearReturnState()
        {
            _saveReturnMap = null;
            _saveReturnPos = IntVec3.Invalid;
            _saveReturnValid = false;
            _restoreMisses = 0;
        }

        private static long NowMs()
        {
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }

        /// <summary>
        /// 有没处理完的东西（图还在 Detached 里，或镜头记着要还原）就把兜底计时重新起一次，
        /// 都处理干净了就归零 —— 归零以后 ReattachWatchdog 每帧只看一个 long，几乎不花钱。
        /// </summary>
        private static void ReArmWatchdog()
        {
            _detachStampMs = Detached.Count > 0 || _saveReturnValid ? NowMs() : 0L;
        }

        /// <summary>
        /// 每帧兜底：镜像图被摘出地图列表（或镜头被挪走）超过 5 秒还没收场，就当那次存档没能回来。
        ///
        /// 为什么选这一道而不是"把重挂塞进 Prefix 的 try/finally"：Prefix 在原版 SaveGame **之前**
        /// 就返回了，它的 finally 看不到"存档结束"这个时刻；而 SaveGame 抛异常时 Harmony 根本不会
        /// 执行 Postfix（postfix 只在原方法正常返回后跑）。能在异常之后跑到的唯一地方就是之后的某一帧。
        /// 这一道同时兜住 Postfix 自己插一半就炸的情况（失败条目留在 Detached 里，5 秒后重试）。
        ///
        /// 5 秒不会误判：SaveGame 在这一端是主线程同步写盘，写盘期间 Tick 根本不会跑。
        /// </summary>
        private static void ReattachWatchdog()
        {
            try
            {
                if (_detachStampMs == 0L)
                {
                    return;
                }
                if (Detached.Count == 0 && !_saveReturnValid)
                {
                    _detachStampMs = 0L;
                    return;
                }
                long now = NowMs();
                long waited = now - _detachStampMs;
                if (waited < 5000L)
                {
                    return;
                }
                RimLog.Warning(Prefix + " map mirror save: 存档收场超过 " + (waited / 1000L) +
                               " 秒仍未完成（detached=" + Detached.Count +
                               " cameraPending=" + _saveReturnValid +
                               "），多半是 SaveGame 抛了异常导致 Postfix 没执行 —— 现在兜底重挂并还原镜头");
                ReattachDetached("watchdog");
                RestoreCameraAfterSave();
                ReArmWatchdog();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map mirror save: 兜底重挂失败: " + e);
            }
        }

        private static void Patch(Harmony harmony, Type type, string method, string prefix)
        {
            MethodInfo target = AccessTools.Method(type, method);
            if (target == null)
            {
                RimLog.Error(Prefix + " map mirror: " + type.Name + "." + method + " not found — mirrors will tick through it");
                return;
            }
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(MapMirror), prefix));
            RimLog.Message(Prefix + " map mirror: patched " + type.Name + "." + method);
        }

        /// <summary>false = skip the whole map update (no pre tick, no components, no post tick).</summary>
        public static bool Prefix_MapUpdate(Map __instance)
        {
            return !IsMirror(__instance);
        }

        /// <summary>
        /// false = skip TickList.Tick, i.e. the things and pawns on this map. This is the one that
        /// actually moves people: TickManager.DoSingleTick reaches pawns through TickList, not
        /// through Map.MapUpdate.
        ///
        /// 判据只有一条：**tick 窗口**。MapPreTick / MapPostTick 拿到的是 Map 本身，
        /// TickManager 的顺序是 MapPreTick → TickList.Tick → MapPostTick，所以"这一轮 tick 的
        /// 是哪张图"在窗口里是确定已知的，不需要反射。
        ///
        /// 2026-12-04 03:00 的日志证明反射这条路是断的（`TickList.map field NOT FOUND`），
        /// 所以它只能当后备，而且**绝不能**在不确定的时候拦 tick —— 上一版写成
        /// "反射拿不到 + 有镜像图 → 跳过"，结果是只要有镜像图，玩家自己的真图也一起不动了。
        /// 方向必须是这样：不确定 = 放行（最多镜像图多算一次），绝不停掉真图。
        /// </summary>
        public static bool Prefix_TickListTick(TickList __instance)
        {
            if (_tickWindowIsMirror)
            {
                return false; // 窗口里已经确定这一轮 tick 的是镜像图
            }
            if (_tickWindowSeen)
            {
                return true; // 窗口在跑，且这一轮不是镜像 → 正常 tick
            }
            // 窗口一次都没跑过 = MapPreTick / MapPostTick 补丁没生效。退回反射。
            Map owner = MapOfTickList(__instance);
            if (owner != null)
            {
                return !IsMirror(owner);
            }
            if (!_tickFallbackWarned && Mirrors.Count > 0)
            {
                _tickFallbackWarned = true;
                RimLog.Error(Prefix + " map mirror: tick 判据全失效（窗口没跑 + TickList.map 反射失败），" +
                             "只能放行；镜像图可能会自己计算。mirrors=" + Mirrors.Count);
            }
            return true;
        }

        /// <summary>当前这张图的 tick 窗口里，图是不是镜像。由 MapPreTick/MapPostTick 维护。</summary>
        [ThreadStatic] private static bool _tickWindowIsMirror;

        /// <summary>窗口是否至少跑完过一次。没跑过说明 MapPostTick 的补丁没生效，才需要退回反射。</summary>
        [ThreadStatic] private static bool _tickWindowSeen;

        private static bool _tickFallbackWarned;

        public static bool Prefix_MapPreTick(Map __instance)
        {
            bool mirror = IsMirror(__instance);
            _tickWindowIsMirror = mirror;
            return !mirror;
        }

        /// <summary>窗口收尾。 Prefix 返回 false 时 Postfix 仍会执行，所以镜像图也能被清掉。</summary>
        public static void Postfix_MapPostTick(Map __instance)
        {
            _tickWindowIsMirror = false;
            _tickWindowSeen = true;
        }

        internal static string Dump()
        {
            return "mirrors=" + Mirrors.Count + " pending=" + (_pendingPath ?? "none") + " patched=" + _patched;
        }

        private static long _lastBeatMs;

        private static bool _saveTestArmed;
        private static bool _saveTestDone;
        private static long _saveTestAtMs;

        /// <summary>Test-only hook (`-peaceorwar-savetest`): save once after a mirror exists, so the
        /// detach/reattach path is exercised in a real save instead of being assumed to work.</summary>
        internal static void ArmSaveTest()
        {
            _saveTestArmed = true;
            RimLog.Message(Prefix + " map mirror: save test armed");
        }

        private static void TickSaveTest()
        {
            if (!_saveTestArmed || _saveTestDone || Mirrors.Count == 0 || Current.Game == null)
            {
                return;
            }
            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (_saveTestAtMs == 0L)
            {
                _saveTestAtMs = now;
                return;
            }
            if (now - _saveTestAtMs < 8000L)
            {
                return;
            }
            _saveTestDone = true;
            try
            {
                RimLog.Message(Prefix + " map mirror: save test begin mirrors=" + Mirrors.Count +
                               " mapsNow=" + Current.Game.Maps.Count);
                GameDataSaveLoader.SaveGame("peaceorwar-mirrorsavetest");
                RimLog.Message(Prefix + " map mirror: save test end mapsNow=" + Current.Game.Maps.Count);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map mirror: save test failed: " + e);
            }
        }

        /// <summary>
        /// Observable proof that a mirror is not being computed: the same pawn's tile and the map's
        /// own tick counter are printed next to the game clock. If the pawn tile never changes while
        /// the game clock does, the freeze is real instead of assumed.
        /// </summary>
        private static void Heartbeat()
        {
            if (Mirrors.Count == 0 || Current.Game == null)
            {
                return;
            }
            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (now - _lastBeatMs < 5000L)
            {
                return;
            }
            _lastBeatMs = now;
            foreach (Map m in Mirrors)
            {
                if (m == null)
                {
                    continue;
                }
                int pawns = m.mapPawns != null ? m.mapPawns.AllPawns.Count : -1;
                string first = "none";
                long sum = 0L;
                if (pawns > 0)
                {
                    Pawn p = m.mapPawns.AllPawns[0];
                    first = (p.LabelShort ?? "?") + "@" + p.PositionHeld;
                    for (int i = 0; i < m.mapPawns.AllPawns.Count; i++)
                    {
                        IntVec3 pos = m.mapPawns.AllPawns[i].PositionHeld;
                        sum += (long)pos.x * 1000L + pos.z;
                    }
                }
                RimLog.Message(Prefix + " map mirror beat index=" + m.Index + " gameTicks=" +
                               (Find.TickManager != null ? Find.TickManager.TicksGame : -1) +
                               " pawns=" + pawns + " first=" + first + " posSum=" + sum);
            }
        }
    }
}
