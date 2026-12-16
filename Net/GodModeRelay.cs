using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 镜像图上的"上帝模式直接生成成品"转发给图主（消息 71）。
    ///
    /// 为什么需要这一条：现有唯一的建造链是"玩家在镜像图上放蓝图 → RemoteBuild 把单发给图主
    /// → 图主在自己真图上放同名蓝图并建造"。上帝模式（DevMode）走的是
    /// GenSpawn.Spawn(...) / ThingMaker.MakeThing(...) 直接造出成品，**根本不经过蓝图**，
    /// 于是这条路一个字节都没发出去 —— 造出来的东西只活在观看端的镜像图上，图主那边看不见，
    /// 重进就没了（镜像图不 tick、不存盘）。
    ///
    /// 拦截点：GenSpawn.Spawn(Thing, IntVec3, Map, Rot4, WipeMode, bool, bool) —— 反编译
    /// 1.7 的 Verse.GenSpawn 确认这是**唯一**一个真正把东西落到地图上的重载（它自己调
    /// SpawnSetup），其余 Spawn 重载全部转发进它：
    ///   · Spawn(ThingDef, loc, map, rot, wipe)   → 23 行 Spawn(ThingMaker.MakeThing(def), ...)
    ///   · Spawn(Thing,  loc, map, wipe)          → 28 行 Spawn(..., Rot4.North, ...)
    ///   · SpawnIrregularLump                     → 79 行 Spawn(thing2, intVec, map, wipeMode)
    ///   · SpawnBuildingAsPossible                → 233 行 Spawn(building, ...)
    ///   · Verse.GenPlace.TryPlaceThing           → 316 行 GenSpawn.Spawn(thing2, loc, map, rot)
    /// 只拦某一个上层重载会漏掉其它入口，所以唯一正确的做法就是拦这个漏斗。
    /// </summary>
    internal static class GodModeRelay
    {
        internal const string Prefix = "[PeaceOrWar]";

        private const string Tag = Prefix + " godmode relay:";

        // ---- 节流 ------------------------------------------------------------------------
        // RimLog 每一条都 File.AppendAllText 一次（见 RimLog.Write），高频刷会让日志变成瓶颈，
        // 所以每一种"会重复出现"的日志各自带一个时间闸，最快 5 秒一次。
        private const long LogGapMs = 5000;

        private static long _lastSentMs;
        private static long _lastBlockedMs;
        private static long _lastPawnMs;
        private static long _lastRecvMs;
        private static long _lastOriginMs;
        private static long _lastMismatchMs;

        // ---- 计数（汇总行用）--------------------------------------------------------------
        private static int _sentTotal;
        private static int _recvApplied;
        private static int _recvRejected;
        private static int _blockedNoLink;
        private static int _blockedNoCollab;
        private static int _pawnSkipped;

        private static int _spawnCounter;

        private static bool Gate(ref long lastMs)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - lastMs < LogGapMs)
            {
                return false;
            }
            lastMs = now;
            return true;
        }

        // =================================================================================
        // 发送端：镜像图上的拦截判定
        // =================================================================================

        /// <summary>
        /// 从补丁的 Prefix 调进来。返回 true = "这条我接管了，本地不要再生成"；
        /// 返回 false = "放行，让原版照旧跑"。
        ///
        /// 为什么返回 true 时本地一律不生成：生成出来的东西图主那边没有，玩家看到的是一张
        /// 假图（重进就消失）。宁可本地空着 + 日志写清楚，也不要给一个会骗人的影子。
        /// </summary>
        internal static bool Intercept(Thing newThing, IntVec3 loc, Map map, Rot4 rot, WipeMode wipeMode,
                                       ref Thing result)
        {
            try
            {
                if (!IsCandidate(newThing, map))
                {
                    return false;
                }

                // 从这里往下，每一条 return true 都表示"本地不生成，这条我接管了"。
                // 结果一律回传进来那个 Thing（而不是 null）：原版调用点会拿返回值直接解引用，
                // 返回 null 会当场空引用（见下面 Patch_GenSpawnGodModeRelay 的注释）。
                result = newThing;

                // ---- 到这里已经确定：镜像图 + DevMode + 玩家自己动的手。----------------------

                // Pawn：一条 defName 造不出"同一个人"（背景、技能、伤势、装备全在别的系统里）。
                // 硬拦本地会变成"点了没反应、图主那边多一个白板小人"，比现在更糟；放行至少让人
                // 能看见自己刚 spawn 的是什么。明确记一行，别让它变成沉默的坑。
                if (newThing is Pawn)
                {
                    _pawnSkipped++;
                    if (Gate(ref _lastPawnMs))
                    {
                        RimLog.Warning(Tag + " pawn 生成不转发（defName 表达不了同一个 pawn），" +
                                       "这只存在于镜像图上 def=" + SafeDefName(newThing) +
                                       " cell=" + loc.x + "," + loc.z +
                                       " 累计=" + _pawnSkipped);
                    }
                    return false;
                }

                // 蓝图/框架归 RemoteBuild 那条链（它钩 GenConstruct.PlaceBlueprintForBuild），
                // 这里再发一次就是同一个动作发两遍。明确不碰。
                if (newThing is Blueprint || newThing is Frame)
                {
                    return false;
                }

                int tileId = TileOfMap(map);
                if (tileId < 0)
                {
                    // 镜像图认不出是哪个地块就没法路由。放行，别把人卡死。
                    if (Gate(ref _lastOriginMs))
                    {
                        RimLog.Warning(Tag + " 镜像图算不出 tileId，这条不转发 def=" + SafeDefName(newThing));
                    }
                    return false;
                }

                // 没链路：镜像图只存在于联机里，这时候本地造出来必然是假象，拦掉并说清楚。
                if (!Session.IsServer && !(Session.IsClient && Session.HandshakeOk))
                {
                    _blockedNoLink++;
                    if (Gate(ref _lastBlockedMs))
                    {
                        RimLog.Warning(Tag + " 没有主机链路，镜像图上不生成也不转发 def=" + SafeDefName(newThing) +
                                       " tile=" + tileId + " connected=" + Session.IsActive +
                                       " 累计=" + _blockedNoLink);
                        NotePlayer("还没连上图主，这件东西没有造出来。");
                    }
                    return true;
                }

                // 和 RemoteBuild.Execute 同一道闸：远程改别人的图，默认必须是拒绝。
                // 开关关着还在镜像图上造东西，本地生成就是假象、发给图主又会被拒，两头都不对，
                // 所以这里直接拦掉并告诉玩家原因，不留一个"点了没反应"的黑洞。
                if (!CollabSettings.AllowsCrossOrder(tileId))
                {
                    _blockedNoCollab++;
                    if (Gate(ref _lastBlockedMs))
                    {
                        RimLog.Warning(Tag + " 这块地没开跨指令协作，镜像图上不生成也不转发 def=" +
                                       SafeDefName(newThing) + " tile=" + tileId +
                                       " 累计=" + _blockedNoCollab);
                        NotePlayer("这块地的主人没有开放协作，这件东西没有造出来。");
                    }
                    return true;
                }

                GodModeSpawnMessage msg = Build(newThing, loc, map, rot, wipeMode, tileId);
                if (msg == null)
                {
                    // 打包失败（def 为空之类）：原版该怎么跑怎么跑。
                    return false;
                }

                _sentTotal++;
                Dispatch(msg);
                if (Gate(ref _lastSentMs))
                {
                    RimLog.Message(Tag + " sent id=" + msg.SpawnId +
                                   " def=" + msg.DefName +
                                   " stuff=" + (string.IsNullOrEmpty(msg.StuffName) ? "-" : msg.StuffName) +
                                   " tile=" + msg.TileId +
                                   " cell=" + msg.X + "," + msg.Z +
                                   " rot=" + msg.Rot +
                                   " faction=" + msg.FactionId +
                                   " target=" + msg.TargetFactionId +
                                   " 累计=" + _sentTotal);
                }
                return true;
            }
            catch (Exception e)
            {
                // 这一层绝不能把玩家的操作打断：抛出去会让 DevMode 整个点击链断在这里。
                // 放行 = 退回"只在本地生成"的老行为，看得见但图主没有，日志里有记录可追。
                RimLog.Error(Tag + " intercept failed, falling back to local spawn: " + e);
                return false;
            }
        }

        /// <summary>
        /// 判定"这一发是不是该管的"。这里每一条都是为了不误伤：任何一条不满足就整条放行，
        /// 正常游戏、别的 mod、真图上的上帝模式都不受影响。
        /// </summary>
        private static bool IsCandidate(Thing newThing, Map map)
        {
            if (newThing == null || map == null || newThing.def == null)
            {
                return false;
            }
            // 只在镜像图上生效。真图（含图主自己开上帝模式造东西）在第一个条件就被放过。
            if (!MapMirror.IsMirror(map))
            {
                return false;
            }
            // 只在上帝模式里生效。普通玩家的建造/掉落/生成一律不碰。
            if (!Prefs.DevMode)
            {
                return false;
            }
            // 自己人的内部调用一律放行，见 GodModeOrigin 的注释。
            if (GodModeOrigin.InsideOurApply())
            {
                return false;
            }
            // 会被截出来当假象的纯瞬发物：mote 是画面、projectile 落不到图主那边就没了。
            if (newThing.def.category == ThingCategory.Mote ||
                newThing.def.category == ThingCategory.Projectile)
            {
                return false;
            }
            return true;
        }

        private static GodModeSpawnMessage Build(Thing t, IntVec3 loc, Map map, Rot4 rot, WipeMode wipeMode,
                                                 int tileId)
        {
            if (t.def == null || string.IsNullOrEmpty(t.def.defName))
            {
                return null;
            }
            Faction player = Faction.OfPlayer;
            int factionId = 0;
            try
            {
                if (t.Faction != null)
                {
                    factionId = t.Faction.loadID;
                }
            }
            catch
            {
                // 拿不到派系就按"无派系"发，不影响这一件东西本身。
            }
            int stack = 1;
            try
            {
                stack = t.def.category == ThingCategory.Item ? t.stackCount : 1;
            }
            catch
            {
            }
            return new GodModeSpawnMessage
            {
                SpawnId = NextSpawnId(),
                RequesterFactionId = player == null ? 0 : player.loadID,
                TargetFactionId = OwnerFactionAt(tileId),
                TileId = tileId,
                DefName = t.def.defName ?? "",
                StuffName = t.Stuff != null ? t.Stuff.defName : "",
                X = loc.x,
                Z = loc.z,
                Rot = rot.AsInt & 3,
                FactionId = factionId,
                StackCount = stack,
                WipeMode = (int)wipeMode,
                RequesterName = Session.PlayerName ?? "",
            };
        }

        private static int NextSpawnId()
        {
            // 只用来在日志里对账，不参与任何去重判断，所以简单计数就够。
            _spawnCounter = (_spawnCounter + 1) & 0x3FFFFFFF;
            if (_spawnCounter == 0)
            {
                _spawnCounter = 1;
            }
            return _spawnCounter;
        }

        /// <summary>
        /// 主机自己也可能在看别人的镜像图，那时候没有"主机对端"可发，直接走同一条 Handle，
        /// 口径照 RemoteBuild.SendRequest。
        /// </summary>
        private static void Dispatch(GodModeSpawnMessage msg)
        {
            try
            {
                if (Session.IsServer)
                {
                    Handle(null, msg);
                    return;
                }
                Session.SendToHost(NetCodec.IdGodModeSpawn, msg);
            }
            catch (Exception e)
            {
                RimLog.Error(Tag + " send failed id=" + (msg == null ? 0 : msg.SpawnId) + ": " + e);
            }
        }

        // =================================================================================
        // 接收端：图主在自己真图上照着造
        // =================================================================================

        /// <summary>
        /// 每一端都会收到这条包。中枢（IsServer）只负责把它送到图主手里；
        /// "我是不是这块地的图主"单独判断，这样主机自己就是图主时不会被漏掉。
        /// </summary>
        internal static void Handle(NetPeer peer, GodModeSpawnMessage m)
        {
            try
            {
                if (m == null)
                {
                    return;
                }
                if (string.IsNullOrEmpty(m.DefName) || m.TileId < -1)
                {
                    RimLog.Warning(Tag + " malformed message ignored id=" + m.SpawnId +
                                   " def=" + (m.DefName ?? "") + " tile=" + m.TileId);
                    return;
                }

                // 发送方身份软校验：只记一行，不硬拒。
                // 硬拒的风险是握手还没定好派系时把合法流量丢掉；对不上留个证据就够了，
                // 真正的写入门是下面 TryGetOwnedMap + 发起方那边的跨指令协作开关。
                if (!PlayerFactionSync.PeerMayClaim(peer, m.RequesterFactionId))
                {
                    if (Gate(ref _lastMismatchMs))
                    {
                        RimLog.Warning(Tag + " 派系与对端不符（继续处理）id=" + m.SpawnId +
                                       " claims=" + m.RequesterFactionId +
                                       " peer=" + (peer == null ? "<local>" : peer.Address?.ToString()));
                    }
                }

                // ---- 中枢转发：图主可能是第三个客户端 ------------------------------------
                // 口径和 RemoteBuild.HandleRequest 一样：只有中枢转发，客户端收到别人的包
                // 无论自己是不是图主都不再往下转，所以一条包最多被转一次，转不成环。
                if (Session.IsServer && Session.Net != null)
                {
                    int local = FactionState.LocalFactionId();
                    bool iAmOwner = m.TargetFactionId != 0 && m.TargetFactionId == local;
                    if (!iAmOwner)
                    {
                        byte[] pack = NetCodec.Pack(NetCodec.IdGodModeSpawn, m);
                        NetPeer target;
                        if (m.TargetFactionId != 0 &&
                            PlayerFactionSync.TryGetPeerForFaction(m.TargetFactionId, out target))
                        {
                            Session.Net.Send(target, pack, DeliveryMethod.ReliableOrdered);
                        }
                        else
                        {
                            // 不知道图主是谁就播出去，让图主自己认领。
                            Session.Net.Broadcast(pack);
                        }
                    }
                }

                Map map;
                if (!TryGetOwnedMap(m.TileId, out map))
                {
                    // 不是这块地的图主：这一端只负责转发，一个字都不能碰地图。
                    return;
                }
                Execute(m, map);
            }
            catch (Exception e)
            {
                RimLog.Error(Tag + " handle failed id=" + (m == null ? 0 : m.SpawnId) + ": " + e);
            }
        }

        private static void Execute(GodModeSpawnMessage m, Map map)
        {
            string reason = null;
            IntVec3 cell = new IntVec3(m.X, 0, m.Z);

            if (!cell.InBounds(map))
            {
                reason = "那一格不在这张图上（" + m.X + "," + m.Z + "）。";
            }
            ThingDef def = null;
            if (reason == null)
            {
                def = DefDatabase<ThingDef>.GetNamedSilentFail(m.DefName);
                if (def == null)
                {
                    reason = "对方没有这个 def：" + m.DefName;
                }
            }
            ThingDef stuff = null;
            if (reason == null && !string.IsNullOrEmpty(m.StuffName))
            {
                stuff = DefDatabase<ThingDef>.GetNamedSilentFail(m.StuffName);
                if (stuff != null && !stuff.IsStuff)
                {
                    reason = m.StuffName + " 不是材质。";
                }
                else if (stuff == null)
                {
                    // 照 MirrorStream 的口径（用户 2026-12-04 "乙"）：缺材质用默认材质造出来，
                    // **不许丢东西**，但要报出来 —— 否则就是静默的"铀墙变木墙"。
                    if (Gate(ref _lastOriginMs))
                    {
                        RimLog.Warning(Tag + " 材质不存在，用默认材质造 id=" + m.SpawnId +
                                       " def=" + m.DefName + " stuff=" + m.StuffName);
                    }
                }
            }
            if (reason == null && def.MadeFromStuff && stuff == null)
            {
                stuff = def.defaultStuff;
                if (stuff == null)
                {
                    reason = "这个 def 需要材质，但单子里没带。";
                }
            }

            if (reason != null)
            {
                _recvRejected++;
                RimLog.Warning(Tag + " rejected id=" + m.SpawnId + " tile=" + m.TileId +
                               " def=" + m.DefName + ": " + reason + " 累计=" + _recvRejected);
                return;
            }

            Thing t = ThingMaker.MakeThing(def, stuff);
            if (t == null)
            {
                _recvRejected++;
                RimLog.Warning(Tag + " MakeThing returned null id=" + m.SpawnId + " def=" + m.DefName);
                return;
            }
            if (m.FactionId != 0 && def.CanHaveFaction)
            {
                Faction f = FactionState.FindFaction(m.FactionId);
                if (f != null)
                {
                    t.SetFactionDirect(f);
                }
                else if (Gate(ref _lastOriginMs))
                {
                    RimLog.Warning(Tag + " 派系查不到，按无派系造 id=" + m.SpawnId + " faction=" + m.FactionId);
                }
            }
            if (def.category == ThingCategory.Item && def.stackLimit > 1 && m.StackCount > 0)
            {
                t.stackCount = Math.Min(m.StackCount, def.stackLimit);
            }

            WipeMode wipe = (m.WipeMode >= (int)WipeMode.Vanish && m.WipeMode <= (int)WipeMode.VanishOrMoveAside)
                            ? (WipeMode)m.WipeMode
                            : WipeMode.Vanish;
            // 这里的 map 一定是"我真正拥有的真图"（TryGetOwnedMap 已经把镜像图排除掉），
            // 所以本方法自己的 Prefix 会在"不是镜像图"那一关直接放行，不会二次转发。
            GenSpawn.Spawn(t, cell, map, new Rot4(m.Rot & 3), wipe);

            _recvApplied++;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastRecvMs >= LogGapMs || _recvApplied <= 3)
            {
                _lastRecvMs = now;
                RimLog.Message(Tag + " applied id=" + m.SpawnId +
                               " def=" + m.DefName +
                               " stuff=" + (stuff == null ? "-" : stuff.defName) +
                               " tile=" + m.TileId + " cell=" + m.X + "," + m.Z +
                               " rot=" + (m.Rot & 3) +
                               " from=" + (m.RequesterName ?? "") +
                               " 累计=" + _recvApplied);
            }
        }

        // =================================================================================
        // 地图/派系查询（口径照抄 RemoteBuild，但不改那个文件）
        // =================================================================================

        /// <summary>
        /// 这张图是哪个地块。镜像图上 map.Tile 不可靠（那张图是从存档副本加载的），
        /// 所以先看 map.info.parent 那个世界物体的 Tile —— 和 RemoteBuild.TileOfMap 同一口径。
        /// </summary>
        private static int TileOfMap(Map map)
        {
            try
            {
                if (map == null)
                {
                    return -1;
                }
                WorldObject parent = map.info != null ? map.info.parent : null;
                if (parent != null && parent.Tile.Valid)
                {
                    return parent.Tile.tileId;
                }
                return map.Tile.tileId;
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>这块地归谁：世界对象表里的据点最权威，查不到退回 ParentFaction，再查不到填 0。</summary>
        private static int OwnerFactionAt(int tileId)
        {
            try
            {
                if (tileId < 0)
                {
                    return 0;
                }
                if (Find.WorldObjects != null)
                {
                    foreach (Settlement s in Find.WorldObjects.Settlements)
                    {
                        if (s == null || s.Destroyed || s.Faction == null)
                        {
                            continue;
                        }
                        if (s.Tile.tileId != tileId)
                        {
                            continue;
                        }
                        return s.Faction.loadID;
                    }
                }
                if (Current.Game != null && Current.Game.Maps != null)
                {
                    Faction player = Faction.OfPlayer;
                    List<Map> maps = Current.Game.Maps;
                    for (int i = 0; i < maps.Count; i++)
                    {
                        Map m = maps[i];
                        if (m == null || m.ParentFaction == null || TileOfMap(m) != tileId)
                        {
                            continue;
                        }
                        if (player != null && m.ParentFaction.loadID == player.loadID)
                        {
                            continue; // 自己的图，问不出"主人是谁"
                        }
                        return m.ParentFaction.loadID;
                    }
                }
            }
            catch
            {
                // 查不到就当未知，由主机/图主自己判断，不该把发包这条路断掉。
            }
            return 0;
        }

        /// <summary>
        /// "tileId 这块地我真正拥有"。镜像图必须排除：对着照片干活等于什么也没干。
        /// 口径照 RemoteBuild.TryGetOwnedMap / IsOwnedByLocalPlayer。
        /// </summary>
        private static bool TryGetOwnedMap(int tileId, out Map map)
        {
            map = null;
            try
            {
                List<Map> maps = Current.Game == null ? null : Current.Game.Maps;
                if (maps == null)
                {
                    return false;
                }
                Faction player = Faction.OfPlayer;
                if (player == null)
                {
                    return false;
                }
                for (int i = 0; i < maps.Count; i++)
                {
                    Map m = maps[i];
                    if (m == null || m.ParentFaction == null || MapMirror.IsMirror(m))
                    {
                        continue;
                    }
                    if (m.ParentFaction.loadID != player.loadID)
                    {
                        continue;
                    }
                    if (tileId >= 0 && TileOfMap(m) != tileId)
                    {
                        continue;
                    }
                    map = m;
                    return true;
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Tag + " owned map lookup failed tile=" + tileId + ": " + e);
            }
            return false;
        }

        // =================================================================================
        // 小工具
        // =================================================================================

        private static string SafeDefName(Thing t)
        {
            try
            {
                return t.def == null ? "?" : (t.def.defName ?? "?");
            }
            catch
            {
                return "?";
            }
        }

        private static void NotePlayer(string text)
        {
            try
            {
                Messages.Message(text, MessageTypeDefOf.NeutralEvent, false);
            }
            catch
            {
                // 屏幕消息只是顺手的提示，出问题不该影响这一发操作。
            }
        }
    }

    /// <summary>
    /// "这一次生成是不是我们自己人干的"。
    ///
    /// 为什么必须有这一层：本 mod 自己也会在镜像图上调 GenSpawn.Spawn。
    /// 查源码确认有两处，而且正好落在同一个兜底重载上：
    ///   · Net\MirrorStream.cs:3058  GenSpawn.Spawn(p, cell, map, new Rot4(rot))      —— ApplyState
    ///   · Net\MirrorStream.cs:3357  GenSpawn.Spawn(thing, cell, map, new Rot4(rot))  —— ApplyDelta
    /// 另外 MapTransfer.cs:925 和 Net\EscapeReturn.cs:589 也会在（可能）镜像图上 spawn。
    /// 不排除它们的后果是：玩家开着上帝模式看图时，图主每发一批增量，我们就把图主自己的东西
    /// 当成"玩家造的新东西"再发回给图主 —— 图主那边无限复制，镜像图反而什么都不显示。
    ///
    /// 两手准备：
    ///   1) 给 ApplyState / ApplyDelta 各挂一个 Prefix/Finalizer 压栈计数（便宜、精确，正常情况走这条）。
    ///      那两处入口要是不在（改名字/重编译），补丁类会单独失败并记一行，其余补丁照挂
    ///      （Bootstrap.PatchEveryClass 是逐类挂的）。
    ///   2) 兜底：只在"真的要转发"的那条罕见路径上走一次调用栈，看到本程序集里除了拦截层
    ///      之外的帧就当成自己人。代价可以忽略，因为上帝模式里一次点击只走一次。
    /// </summary>
    internal static class GodModeOrigin
    {
        [ThreadStatic] private static int _depth;

        internal static bool InsideOurApply()
        {
            if (_depth > 0)
            {
                return true;
            }
            return CalledFromOurAssembly();
        }

        internal static void Enter()
        {
            _depth++;
        }

        internal static void Exit()
        {
            if (_depth > 0)
            {
                _depth--;
            }
        }

        /// <summary>
        /// 调用链里有本程序集的帧，而且不是拦截层自己的帧 → 是自己人在干活，放行。
        /// 拦截层自己（GodModeRelay / 两个补丁类 / 本类）的帧要跳过，否则永远判成"自己人"。
        /// </summary>
        private static bool CalledFromOurAssembly()
        {
            try
            {
                Assembly self = typeof(GodModeOrigin).Assembly;
                StackTrace st = new StackTrace(false);
                for (int i = 0; i < st.FrameCount; i++)
                {
                    StackFrame frame = st.GetFrame(i);
                    MethodBase method = frame == null ? null : frame.GetMethod();
                    Type type = method == null ? null : method.DeclaringType;
                    if (type == null || type.Assembly != self)
                    {
                        continue;
                    }
                    if (type == typeof(GodModeRelay) ||
                        type == typeof(GodModeOrigin) ||
                        type == typeof(Patch_GenSpawnGodModeRelay) ||
                        type == typeof(Patch_MirrorApplyStateOrigin) ||
                        type == typeof(Patch_MirrorApplyDeltaOrigin))
                    {
                        continue;
                    }
                    return true;
                }
            }
            catch
            {
                // 栈读不出来就当"不是自己人"，宁可多转发一次也不要把玩家的一次生成吞掉。
            }
            return false;
        }
    }

    /// <summary>
    /// 兜底重载（唯一真正把东西落到地图上的那个）：
    /// GenSpawn.Spawn(Thing, IntVec3, Map, Rot4, WipeMode, bool respawningAfterLoad, bool forbidLeavings)。
    /// 参数类型表和 MapRoundTripProbe 里既有的那条补丁一致，Harmony 绑定口径已被验证可用。
    /// </summary>
    [HarmonyPatch(typeof(GenSpawn), nameof(GenSpawn.Spawn),
        new[]
        {
            typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4),
            typeof(WipeMode), typeof(bool), typeof(bool),
        })]
    internal static class Patch_GenSpawnGodModeRelay
    {
        /// <summary>
        /// respawningAfterLoad 单独拎出来在这里挡：读档重挂的东西不是玩家造出来的，
        /// 放进去会让"进一次存档 = 把整张图转发给图主一次"。
        /// </summary>
        private static bool Prefix(Thing newThing, IntVec3 loc, Map map, Rot4 rot, WipeMode wipeMode,
                                   bool respawningAfterLoad, ref Thing __result)
        {
            if (respawningAfterLoad)
            {
                return true;
            }
            if (GodModeRelay.Intercept(newThing, loc, map, rot, wipeMode, ref __result))
            {
                // 本地不生成：生成出来的东西图主那边没有，等于画一张假图给玩家看。
                // 但结果要回传那个 Thing 而不是 null —— 原版调用点会拿返回值直接解引用，
                // 例如 Verse.DebugToolsGeneral.PickCopy（148 行）紧接着就
                // thing2.TryGetComp<CompQuality>(...)，返回 null 会当场空引用，
                // 把整个"复制/粘贴"调试工具打死。回传未挂到地图上的那个对象，两边都不受伤。
                return false;
            }
            return true;
        }
    }

    /// <summary>MirrorStream.ApplyState 期间压栈：这段时间里的 spawn 全是"同步图主的状态"，不是玩家操作。</summary>
    [HarmonyPatch(typeof(MirrorStream), "ApplyState")]
    internal static class Patch_MirrorApplyStateOrigin
    {
        private static void Prefix()
        {
            GodModeOrigin.Enter();
        }

        private static Exception Finalizer(Exception __exception)
        {
            GodModeOrigin.Exit();
            return __exception;
        }
    }

    /// <summary>MirrorStream.ApplyDelta 期间压栈，理由同上（那里面 3357 行会直接 spawn 东西）。</summary>
    [HarmonyPatch(typeof(MirrorStream), "ApplyDelta")]
    internal static class Patch_MirrorApplyDeltaOrigin
    {
        private static void Prefix()
        {
            GodModeOrigin.Enter();
        }

        private static Exception Finalizer(Exception __exception)
        {
            GodModeOrigin.Exit();
            return __exception;
        }
    }
}
