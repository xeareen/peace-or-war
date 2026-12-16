using System;
using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    internal static partial class BattleSession
    {
        // ================= 工具 =================

        /// <summary>这张图还在本局的地图列表里（能 tick、能存、能查）。</summary>
        private static bool MapAlive(Map map)
        {
            try
            {
                return map != null && map.info != null && Current.Game != null &&
                       Current.Game.Maps != null && Current.Game.Maps.Contains(map);
            }
            catch
            {
                return false;
            }
        }

        private static int CountPawns(Map map, int factionId, bool combatCapableOnly)
        {
            int count = 0;
            try
            {
                if (map == null || map.mapPawns == null)
                {
                    return 0;
                }
                List<Pawn> all = map.mapPawns.AllPawns;
                for (int i = 0; i < all.Count; i++)
                {
                    Pawn p = all[i];
                    if (p == null || p.Destroyed || p.Dead || !p.Spawned)
                    {
                        continue;
                    }
                    if (p.Faction == null || p.Faction.loadID != factionId)
                    {
                        continue;
                    }
                    if (combatCapableOnly && p.Downed)
                    {
                        continue;
                    }
                    count++;
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: pawn count failed: " + e.Message);
            }
            return count;
        }

        private static Pawn FindPawnOn(Map map, int thingId)
        {
            try
            {
                if (map == null || map.mapPawns == null)
                {
                    return null;
                }
                List<Pawn> all = map.mapPawns.AllPawns;
                for (int i = 0; i < all.Count; i++)
                {
                    Pawn p = all[i];
                    if (p != null && !p.Destroyed && p.thingIDNumber == thingId)
                    {
                        return p;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: pawn lookup failed id=" + thingId + ": " + e.Message);
            }
            return null;
        }

        /// <summary>
        /// 这一格上**本机的、非镜像的**真图（= 我会算的那一张）。**按引用扫列表**，不用 FindMap(tile)：
        /// 同一格上可能同时存在镜像图与真图，FindMap 返回哪一张取决于列表顺序。
        /// </summary>
        private static Map OwnRealMapAt(int tile)
        {
            try
            {
                if (Current.Game == null || Current.Game.Maps == null)
                {
                    return null;
                }
                List<Map> maps = Current.Game.Maps;
                for (int i = 0; i < maps.Count; i++)
                {
                    Map m = maps[i];
                    if (m != null && !MapMirror.IsMirror(m) && m.Tile.tileId == tile)
                    {
                        return m;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: 本机地图扫描失败 tile=" + tile + ": " + e.Message);
            }
            return null;
        }

        /// <summary>这一格上的镜像图（进攻方看的那张）。没有返回 null。</summary>
        private static Map MirrorAt(int tile)
        {
            try
            {
                if (Current.Game == null || Current.Game.Maps == null)
                {
                    return null;
                }
                List<Map> maps = Current.Game.Maps;
                for (int i = 0; i < maps.Count; i++)
                {
                    Map m = maps[i];
                    if (m != null && MapMirror.IsMirror(m) && m.Tile.tileId == tile)
                    {
                        return m;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: mirror scan failed tile=" + tile + ": " + e.Message);
            }
            return null;
        }

        /// <summary>列表里第一张"不是镜像、也不是 except"的图。找不到返回 null。</summary>
        private static Map FirstRealMap(Map except)
        {
            try
            {
                if (Current.Game == null || Current.Game.Maps == null)
                {
                    return null;
                }
                List<Map> maps = Current.Game.Maps;
                for (int i = 0; i < maps.Count; i++)
                {
                    Map m = maps[i];
                    if (m == null || MapMirror.IsMirror(m) || ReferenceEquals(m, except))
                    {
                        continue;
                    }
                    return m;
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: real map scan failed: " + e.Message);
            }
            return null;
        }

        /// <summary>读当前图，读不到/下标越界都不抛给调用方（这个字段在列表变动期可能暂时越界）。</summary>
        private static Map SafeCurrentMap()
        {
            try
            {
                return Current.Game == null ? null : Current.Game.CurrentMap;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: CurrentMap 读不到（下标越界？）: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// 按引用重指镜头。传 null = 让 Find.CurrentMap 变成 null（Game.currentMapIndex = -1）。
        /// 之所以不直接写 Current.Game.CurrentMap = x：那个 setter 会拒绝"不在列表里"的图，
        /// 而我们在列表变动的中间态里调用它，必须先自己判断一次。
        /// </summary>
        private static void RepointCamera(Map cam)
        {
            try
            {
                if (Current.Game == null)
                {
                    return;
                }
                List<Map> maps = Current.Game.Maps;
                if (cam != null && (maps == null || !maps.Contains(cam)))
                {
                    cam = null;
                }
                Current.Game.CurrentMap = cam;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: 重指镜头失败（cam=" +
                             (cam == null ? "null" : cam.Index.ToString()) + "）: " + e.Message);
            }
        }

        /// <summary>
        /// 撤一张图之前先把当前选中清掉。为什么：选中面板上那一排 gizmo（征召、治疗、允许区域…）
        /// 是直接改 pawn 状态的，绕开所有"地图点击"闸；图马上要被销毁，留着选中就是一堆悬空引用。
        /// </summary>
        private static void ClearLocalSelection(string why)
        {
            try
            {
                Selector sel = Find.Selector;
                if (sel == null)
                {
                    return;
                }
                int n = sel.NumSelected;
                if (n <= 0)
                {
                    return;
                }
                sel.ClearSelection();
                RimLog.Message(Prefix + " battle: 清掉选中 " + n + " 个（" + why + "）");
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: 清选中失败: " + e.Message);
            }
        }

        private static bool HasCaravanAt(int tileId)
        {
            try
            {
                if (Find.WorldObjects == null)
                {
                    return false;
                }
                int mine = FactionState.LocalFactionId();
                List<Caravan> caravans = Find.WorldObjects.Caravans;
                for (int i = 0; i < caravans.Count; i++)
                {
                    Caravan c = caravans[i];
                    if (c == null || c.Destroyed || c.Faction == null)
                    {
                        continue;
                    }
                    if (!c.Faction.IsPlayer || c.Faction.loadID != mine)
                    {
                        continue;
                    }
                    if (c.Tile.tileId != tileId)
                    {
                        continue;
                    }
                    if (c.PawnsListForReading == null || c.PawnsListForReading.Count == 0)
                    {
                        continue;
                    }
                    return true;
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: caravan scan failed: " + e.Message);
            }
            return false;
        }

        /// <summary>主机的派系号：主机就是本机；客户端问 PlayerFactionSync 记着的那个（可能是 -1/0）。</summary>
        private static int ServerFactionId()
        {
            if (Session.IsServer)
            {
                return FactionState.LocalFactionId();
            }
            // 星形拓扑：客户端的"主机"就是那唯一一条连接。主机派系号没记着也无所谓 ——
            // 客户端发的包只有一条路（SendToHost），这里的返回值只用于日志/提示。
            try
            {
                if (Session.HostPeer != null)
                {
                    int fid = PlayerFactionSync.FactionOfPeer(Session.HostPeer);
                    return fid > 0 ? fid : 0;
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: cannot resolve the host faction: " + e.Message);
            }
            return 0;
        }

        private static string FactionName(int factionId)
        {
            try
            {
                Faction f = FactionState.FindFaction(factionId);
                if (f != null)
                {
                    return f.Name ?? ("派系" + factionId);
                }
            }
            catch (Exception)
            {
            }
            return "派系" + factionId;
        }

        private static string LocalName()
        {
            try
            {
                Faction f = Faction.OfPlayerSilentFail;
                if (f != null)
                {
                    return f.Name ?? "我";
                }
            }
            catch (Exception)
            {
            }
            return "我";
        }

        private static int NewBattleId()
        {
            if (_nextBattleId <= 0)
            {
                // 磁盘上已有的最大编号 +1：主机重启也不会覆盖旧战报。
                int max = BattleReports.MaxBattleId();
                _nextBattleId = Math.Max(max + 1, 1);
                RimLog.Message(Prefix + " battle: next battle id starts at " + _nextBattleId);
            }
            return _nextBattleId++;
        }

        /// <summary>
        /// 把这一格上**我们手里那张镜像图**收掉（进攻方收场时用）。真图一律不动。
        /// 旧实现里这一步还要先把被摘出去的真图插回来（DetachOwnMap/ReattachOwnMap）——
        /// 摘真图那套已经随改判删掉了（谁的地图谁算，没人再摘图）。
        /// </summary>
        private static void CleanupLocalMirror(Battle b)
        {
            try
            {
                if (b == null || b.Tile < 0)
                {
                    return;
                }
                Map mirror = b.Mirror;
                b.Mirror = null;
                if (mirror == null || !MapMirror.IsMirror(mirror))
                {
                    // 手里没有镜像（防守方/主机那两端就是这样）。
                    MapEnter.ForgetHeldTile(b.Tile);
                    return;
                }
                // 撤图之前先清选中：选中面板那一排 gizmo 会继续改一张马上要被销毁的图上的 pawn。
                ClearLocalSelection("战斗结束，镜像图要收掉");
                // 落点先算好：列表里第一张非镜像的图（这张镜像一撤，镜头必须马上有个着落）。
                Map back = FirstRealMap(mirror);
                MapMirror.Unregister(mirror, b.Tile);
                // 这张镜像马上要被 DeinitAndRemoveMap 销毁，先把挂在它上面的循环音/状态 effecter 收掉。
                VisualRebuild.DropMap(mirror);
                try
                {
                    if (Current.Game != null && Current.Game.Maps.Contains(mirror))
                    {
                        Current.Game.DeinitAndRemoveMap(mirror, false);
                    }
                }
                catch (Exception de)
                {
                    RimLog.Warning(Prefix + " battle: mirror removal fell back to list-only: " + de.Message);
                    if (Current.Game != null)
                    {
                        Current.Game.Maps.Remove(mirror);
                    }
                }
                // 撤图会改动列表下标，而 Game.CurrentMap 存的就是下标（Verse.Game.currentMapIndex）。
                // 所以镜头必须在**撤完之后**再按引用重指一次；否则玩家会落到相邻那张图上，
                // 甚至指到一个已经越界的下标上（get_CurrentMap 是 maps[index]，没有边界检查）。
                RepointCamera(back);
                MapEnter.ForgetHeldTile(b.Tile);
                RimLog.Message(Prefix + " battle: local mirror dropped tile=" + b.Tile +
                               " camera=" + (back == null ? "none(world view)" : ("index" + back.Index)) +
                               " mapsNow=" + (Current.Game == null ? -1 : Current.Game.Maps.Count));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: cleanup local mirror failed: " + e.Message);
            }
        }

        private static void Note(string text)
        {
            try
            {
                Messages.Message(text, MessageTypeDefOf.NeutralEvent, false);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle note failed: " + e.Message);
            }
        }

        private static void ErrorNote(string text)
        {
            try
            {
                Messages.Message(text, MessageTypeDefOf.NegativeEvent, false);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle note failed: " + e.Message);
            }
        }

        private static void FailDialog(string title, string text)
        {
            try
            {
                Find.WindowStack.Add(new Dialog_MessageBox(title + "\n\n" + text, "知道了", null, null, null, "PeaceOrWar"));
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle dialog failed: " + e.Message);
            }
        }

        internal static void Reset()
        {
            try
            {
                int had = _battle == null ? 0 : _battle.Id;
                // 改判之后这一条里已经没有"插回被摘出去的真图"了（没人再摘图）。
                // 剩下的都是纯内存表：换局/断线必须清掉，否则上一局的 battle/faction 会串到新会话里。
                _battle = null;
                Incoming.Clear();
                OfferedMs.Clear();
                FetchRequestedMs.Clear();
                Parties.Clear();
                _lastOfferMs = 0L;
                MapEnter.SetHandoverWindow(0L);
                BattleReports.ResetMemory();
                RimLog.Message(Prefix + " battle session reset (last battle=" + had + ")");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle session reset failed: " + e.Message);
            }
        }

        internal static string Dump()
        {
            Battle b = _battle;
            if (b == null)
            {
                return "battle=none";
            }
            return "battle#" + b.Id + " phase=" + b.Phase + " tile=" + b.Tile +
                   " atk=" + b.Attacker + " def=" + b.Defender +
                   " role=" + (IsDefenderHere(b) ? "defender" : (IsAttackerHere(b) ? "attacker" : (Session.IsServer ? "host" : "?"))) +
                   " ownMap=" + (b.OwnMap == null ? -1 : b.OwnMap.Index) +
                   " mirror=" + (b.Mirror == null ? -1 : b.Mirror.Index) +
                   " checkpointStored=" + b.CheckpointStored +
                   " checkpointLabel=" + (b.CheckpointLabel ?? "") +
                   " troopsPublished=" + b.TroopsPublished;
        }
    }
}
