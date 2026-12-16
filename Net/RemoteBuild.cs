using System;
using System.Collections.Generic;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 远程建造：访问方（A）只发"我想在这儿建个什么"，蓝图由这块地的图主（B）用原版接口放下。
    ///
    /// 为什么非得这样：A 端手里那张图是镜像（MapMirror），不 tick、不存盘、也不该被改动。
    /// A 若自己在镜像上放蓝图，只有 A 自己看得见，B 的真实地图上什么都没有；交给 B 放，
    /// 蓝图就落在真图上，A 的人站在真图上干活，两边看到的永远是同一张图。
    ///
    /// 第二个要点：蓝图挂的是**访问方 A 的派系**，不是 B 的。原版建造（WorkGiver_ConstructBuild
    /// / 建造工作分配）本来就会比对蓝图派系，所以 B 的小人天然不会去建 A 的单，这一条不用我们
    /// 自己发明标记位。
    ///
    /// 链路：A -> 主机(转发) -> 图主 => 图主放蓝图 => 回执 -> 主机(转发) -> A。
    /// </summary>
    internal static class RemoteBuild
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>
        /// 一条单等回执的上限。10 秒盖得住一次"主机广播 + 图主放蓝图 + 回执"的往返（回执是
        /// 一个 ReliableOrdered 小包），再长就说明对面根本没处理或者包丢了，留着只会让界面上
        /// 永远挂着一个"正在请求"的框。
        /// </summary>
        private const long PendingTtlMs = 10000L;

        /// <summary>
        /// OrderId 的编法：高 16 位放派系号，低 16 位放自增计数。
        ///
        /// 回执包（RemoteBuildResult）里没有"谁发的"字段，发起方只能拿 OrderId 对号。如果两端
        /// 都从 1 开始自增，A 和 C 同时向 B 下单就会撞号：B 回执 order=1 到了 A，A 把 C 那单的
        /// 结果当成自己的收下，然后把自己真正的那单丢掉。把派系号编进高位，撞号就不可能发生，
        /// 而且不用给回执包加字段（DTO 是别人在维护的）。
        /// </summary>
        private const int OrderFactionShift = 16;
        private const int OrderFactionMask = 0x7FFF;
        private const int OrderCounterMask = 0xFFFF;

        private static int _orderCounter;

        /// <summary>一条已发出、还没等到回执的单。失败提示要靠它说清是哪一格、哪个 def。</summary>
        private sealed class PendingOrder
        {
            public int OrderId;
            public int TileId;
            public IntVec3 Cell;

            /// <summary>"build" / "install" / "reinstall"：超时日志里分得清是哪类单丢了回执。</summary>
            public string Kind = "build";

            public string DefName = "";
            public long SentMs;
        }

        private static readonly Dictionary<int, PendingOrder> Pending = new Dictionary<int, PendingOrder>();

        // ---- 人走光了就撤单 ---------------------------------------------------------------
        //
        // 用户口径：A 的人全死了、或者整队撤走了，他在那块地上剩下的单要一起撤掉。
        //
        // 判据只取能静态算出来的两条：
        //   1. 这块地在我这一端已经不挂着了。在 A 的视角里"我的人不在了"本来就长这样 ——
        //      全员阵亡/被俘时图主点名"丢视野"，我这边等 2 秒走撤图流程
        //      （MirrorStream.ScheduleVisionDrop → DropWipedOut → DropMirrorAt）；整队回家 /
        //      撤退时由 MapTransfer 收下回程人之后撤图（MapTransfer.cs:1605）。两种都让这张图
        //      从 Current.Game.Maps 里消失。
        //   2. 图还挂着，但图上属于我这个派系的活人一个都没有了（主机自己下单时就只有这一条）。
        //
        // 闸门是 SawPawns：必须"先看见过我的人，再看不见"才算走光。没这道闸，单子刚发出去、
        // 镜像还没铺开的那几秒就会被当成走光，正常施工被自己撤掉。

        /// <summary>一块地 + 在这块地上放过单的本机派系。</summary>
        private sealed class ActiveTile
        {
            public int TileId;

            /// <summary>
            /// 记的是本机下单的那个派系。只可能是自己：SendOrder 一律用 Faction.OfPlayer 下单，
            /// CancelMine 也只撤 Faction.OfPlayer 的单，记别人的派系既用不上又会撤错。
            /// </summary>
            public int FactionId;

            /// <summary>曾经在这块地上看见过这个派系的活人。没看见过 = 还没到 / 镜像没铺开。</summary>
            public bool SawPawns;
        }

        /// <summary>tile -> 放过单的地块。只在发起方这一端有意义，没下过单时是空的。</summary>
        private static readonly Dictionary<int, ActiveTile> ActiveTiles = new Dictionary<int, ActiveTile>();

        /// <summary>
        /// 多久扫一次。5 秒够了：人死光到撤图本来就有 2 秒的信件延迟，撤单晚几秒看不出来；
        /// 反过来每帧遍历所有地块的 pawn 名单是白烧。
        /// </summary>
        private const long ActiveCheckMs = 5000L;

        private static long _lastActiveCheckMs;

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        // ---- A 端（访问方）发起 ------------------------------------------------------------

        /// <summary>
        /// 访问方下单：从零造一个（原版 PlaceBlueprintForBuild 那条路）。
        /// 本地什么也不放：不发蓝图、不动地图，只发一条意图包。
        /// </summary>
        internal static void Place(int tileId, string defName, string stuffName, IntVec3 cell, Rot4 rot)
        {
            try
            {
                SendOrder(tileId, "build", defName, stuffName, 0, cell, rot);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build place failed tile=" + tileId + " def=" + defName + ": " + e);
            }
        }

        /// <summary>
        /// 访问方下单：把地上那件东西装到这儿（家具/床/工作台），或者把一栋楼挪到这儿。
        /// <paramref name="sourceThingId"/> 是**图主端地图上**那件东西的 thingID。这里只转发这个
        /// 号码，不在本地查它：A 手里是镜像图，镜像里的 thingID 未必跟真图一致，查了反而会把
        /// 一个错的 id 发过去。真正认东西的是图主。
        /// </summary>
        internal static void PlaceInstall(int tileId, int sourceThingId, IntVec3 cell, Rot4 rot, bool reinstall)
        {
            try
            {
                SendOrder(tileId, reinstall ? "reinstall" : "install", "", "", sourceThingId, cell, rot);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build place install failed tile=" + tileId +
                             " src=" + sourceThingId + ": " + e);
            }
        }

        /// <summary>
        /// "这一下安装/重新安置该不该转成远程单"。返回 true = 已转走（调用方必须放弃本地执行），
        /// false = 本地原样走（不是镜像图、没连线、东西已经没了 —— 和建造那边同一个口径）。
        /// </summary>
        internal static bool IsMirrorInstall(Thing source, Map map, IntVec3 center, Rot4 rotation, bool reinstall)
        {
            try
            {
                if (map == null || !MapMirror.IsMirror(map))
                {
                    return false;
                }
                if (!Session.IsClient && !Session.IsServer)
                {
                    return false;
                }
                if (source == null || source.Destroyed)
                {
                    return false;
                }
                int tile = map.Tile.tileId;
                int originalId = DesignationSync.ToOriginalThingId(source, map);
                if (originalId <= 0)
                {
                    RimLog.Warning(Prefix + " remote build: install source id unresolved mirror=" +
                                   source.thingIDNumber + " tile=" + tile + " kind=" +
                                   (reinstall ? "reinstall" : "install"));
                    return false;
                }
                RimLog.Message(Prefix + " remote build: mirror map " + (reinstall ? "reinstall" : "install") +
                               " intercepted tile=" + tile +
                               " src(mirror)=" + source.thingIDNumber +
                               " src(owner)=" + originalId +
                               " at=" + center.x + "," + center.z +
                               " rot=" + (rotation.AsInt & 3));
                PlaceInstall(tile, originalId, center, rotation, reinstall);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build: install intercept failed, falling back to vanilla: " + e);
                return false;
            }
        }

        private static void SendOrder(int tileId, string kind, string defName, string stuffName, int sourceThingId,
                                      IntVec3 cell, Rot4 rot)
        {
            if (kind == "build" && string.IsNullOrEmpty(defName))
            {
                RimLog.Warning(Prefix + " remote build: empty defName, request dropped");
                return;
            }
            if (kind != "build" && sourceThingId <= 0)
            {
                RimLog.Warning(Prefix + " remote build: install order without SourceThingId, request dropped tile=" +
                               tileId);
                return;
            }
            Faction player = Faction.OfPlayer;
            if (player == null)
            {
                RimLog.Warning(Prefix + " remote build: no player faction yet, request dropped tile=" + tileId);
                return;
            }
            bool linked = Session.IsServer || (Session.IsClient && Session.HandshakeOk);
            if (!linked)
            {
                RimLog.Warning(Prefix + " remote build: no host link, request dropped tile=" + tileId +
                               " kind=" + kind + " def=" + (defName ?? "") + " src=" + sourceThingId);
                return;
            }
            // 客户端在"派系还没有被主机接管"之前，Faction.OfPlayer 是本机默认的那个玩家派系，
            // loadID 跟主机世界里那份对不上；这时候发出去的单会被图主当成陌生派系拒掉。
            // 等接管完成再发（PlayerFactionSync.IsAdopted 的判定口径就是两者相等）。
            if (!Session.IsServer && !PlayerFactionSync.IsAdopted())
            {
                RimLog.Warning(Prefix + " remote build: player faction not adopted yet, request dropped tile=" +
                               tileId + " kind=" + kind + " mine=" + player.loadID +
                               " local=" + FactionState.LocalFactionId());
                Note("还没拿到你在这一局里的派系，稍等一下再下单。");
                return;
            }
            int orderId = NextOrderId(player.loadID);
            RemoteBuildRequest req = new RemoteBuildRequest
            {
                OrderId = orderId,
                RequesterFactionId = player.loadID,
                TargetFactionId = OwnerFactionAt(tileId),
                TileId = tileId,
                Kind = kind,
                DefName = defName ?? "",
                StuffName = stuffName ?? "",
                SourceThingId = sourceThingId,
                X = cell.x,
                Z = cell.z,
                Rot = rot.AsInt & 3,
                RequesterName = Session.PlayerName ?? "",
            };
            // 先记账再发包：回执是走网络回来的，理论上不会快到超过下一条语句，但把顺序写死
            // 就不必再依赖这个"理论上"。
            Pending[orderId] = new PendingOrder
            {
                OrderId = orderId,
                TileId = tileId,
                Cell = cell,
                Kind = kind,
                DefName = defName ?? "",
                SentMs = NowMs(),
            };
            // 记下"这块地上有我的人要干活"：以后人全走了要把这块地的单撤掉。
            // 放在发包之前：这一单本身也得被盯上。
            RememberTile(tileId, player.loadID);
            SendRequest(req);
            RimLog.Message(Prefix + " remote build request sent order=" + orderId + " kind=" + kind +
                           " tile=" + tileId +
                           " cell=" + cell.x + "," + cell.z +
                           " def=" + (string.IsNullOrEmpty(req.DefName) ? "-" : req.DefName) +
                           " stuff=" + (string.IsNullOrEmpty(req.StuffName) ? "-" : req.StuffName) +
                           " src=" + req.SourceThingId +
                           " rot=" + req.Rot + " target=" + req.TargetFactionId +
                           " mine=" + req.RequesterFactionId);
        }

        private static void SendRequest(RemoteBuildRequest req)
        {
            try
            {
                if (Session.IsServer)
                {
                    // 主机自己也可能是发起方：走同一条 HandleRequest，广播/单发只发生一次
                    // （MapEnter.SendEnterRequest 里同款处理）。
                    HandleRequest(null, req);
                    return;
                }
                Session.SendToHost(NetCodec.IdRemoteBuildRequest, req);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build send failed order=" + (req == null ? 0 : req.OrderId) + ": " + e);
            }
        }

        private static int NextOrderId(int factionId)
        {
            _orderCounter = (_orderCounter + 1) & OrderCounterMask;
            if (_orderCounter == 0)
            {
                _orderCounter = 1; // 0 留给"没有单号"，回绕时跳过
            }
            return ((factionId & OrderFactionMask) << OrderFactionShift) | _orderCounter;
        }

        /// <summary>
        /// Kind 归一化。空值按 "build" 处理，是为了兼容之前只发 build 的老调用方（DTO 的默认值
        /// 也是 "build"）。大小写/空格一律抹平，免得手写字符串的人踩坑。
        /// </summary>
        private static string NormalizeKind(string kind)
        {
            if (string.IsNullOrWhiteSpace(kind))
            {
                return "build";
            }
            return kind.Trim().ToLowerInvariant();
        }

        private static bool IsKnownKind(string kind)
        {
            return kind == "build" || kind == "install" || kind == "reinstall";
        }

        /// <summary>
        /// 这块地归谁。世界对象表里的据点最权威（世界快照在每端都有）；查不到就退回"本机已有的
        /// 这张图的 ParentFaction"——A 手上的镜像图正是从 B 的存档来的，ParentFaction 就是 B。
        /// 查不到就填 0：包注释允许 0，由主机/图主自己判断。
        /// </summary>
        private static int OwnerFactionAt(int tileId)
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
                    if (m == null || m.ParentFaction == null || m.Tile.tileId != tileId)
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
            return 0;
        }

        // ---- 主机转发 ------------------------------------------------------------------

        /// <summary>
        /// 主机（以及每一端）都会收到这条包。主机只负责把它送到图主手里，判断"我是不是图主"
        /// 放在后面单独做，这样主机自己就是图主时不会被漏掉。
        /// </summary>
        internal static void HandleRequest(NetPeer peer, RemoteBuildRequest req)
        {
            try
            {
                if (req == null)
                {
                    return;
                }
                if (req.OrderId == 0 || req.TileId < -1)
                {
                    RimLog.Warning(Prefix + " remote build: malformed request ignored order=" + req.OrderId +
                                   " tile=" + req.TileId + " kind=" + (req.Kind ?? "") +
                                   " def=" + (req.DefName ?? "") + " src=" + req.SourceThingId);
                    return;
                }
                string incomingKind = NormalizeKind(req.Kind);
                if (!IsKnownKind(incomingKind))
                {
                    // "deconstruct" 这些在 DTO 注释里预留了、但这一版还没实现。明确拒掉，绝不
                    // 落到 build 分支去拿 defName 硬放蓝图。这里还不确定本机是不是图主，所以
                    // 不回执（回执只能由图主发），由发起方那边超时兜底。
                    RimLog.Warning(Prefix + " remote build: kind not implemented yet kind=" + incomingKind +
                                   " order=" + req.OrderId + " tile=" + req.TileId);
                    return;
                }
                // 只有 build 需要 defName；install/reinstall 的 def 由地上那件东西自己带，
                // 用同一道"DefName 不能为空"去卡会把安装单全部拒在门口。
                if (incomingKind == "build" && string.IsNullOrEmpty(req.DefName))
                {
                    RimLog.Warning(Prefix + " remote build: build request without defName ignored order=" +
                                   req.OrderId + " tile=" + req.TileId);
                    return;
                }
                if (incomingKind != "build" && req.SourceThingId <= 0)
                {
                    RimLog.Warning(Prefix + " remote build: install request without SourceThingId ignored order=" +
                                   req.OrderId + " tile=" + req.TileId + " kind=" + incomingKind);
                    return;
                }

                if (Session.IsServer)
                {
                    int local = FactionState.LocalFactionId();
                    bool iAmOwner = req.TargetFactionId != 0 && req.TargetFactionId == local;
                    if (!iAmOwner && Session.Net != null)
                    {
                        byte[] pack = NetCodec.Pack(NetCodec.IdRemoteBuildRequest, req);
                        NetPeer target;
                        if (req.TargetFactionId != 0 &&
                            PlayerFactionSync.TryGetPeerForFaction(req.TargetFactionId, out target))
                        {
                            // 知道图主是谁就单发：这条包虽然小，但没有理由让第三方也处理一遍。
                            Session.Net.Send(target, pack, DeliveryMethod.ReliableOrdered);
                        }
                        else
                        {
                            // 不知道图主是谁（TargetFactionId=0，发起方查不到）：广播，让图主自己认领。
                            Session.Net.Broadcast(pack);
                        }
                        RimLog.Message(Prefix + " remote build request relayed order=" + req.OrderId +
                                       " tile=" + req.TileId + " from=" + req.RequesterFactionId +
                                       " target=" + req.TargetFactionId);
                    }
                }

                Map map;
                if (!TryGetOwnedMap(req.TileId, out map))
                {
                    // 不是这块地的图主：这一端只负责转发，不碰任何地图。
                    RimLog.Message(Prefix + " remote build request not mine order=" + req.OrderId +
                                   " tile=" + req.TileId + " target=" + req.TargetFactionId +
                                   " (this end does not own that map)");
                    return;
                }
                Execute(req, map);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build handle request failed: " + e);
            }
        }

        /// <summary>
        /// 图主端的执行体：所有前置检查都在这一步，失败一律把原因写进 Reason 回给发起方——
        /// 发起方看不到这张图，只回一个 false 等于让人干瞪眼。
        /// </summary>
        private static void Execute(RemoteBuildRequest req, Map map)
        {
            int tileId = map.Tile.tileId;
            string reason = null;
            try
            {
                if (!AllowsCrossOrder(tileId))
                {
                    // 开关关着就整张单拒掉（含安装单）：远程改别人的图，默认必须是拒绝。
                    Reject(req, tileId, "这块地的主人没有开放协作，收不了这张单。");
                    return;
                }

                string kind = NormalizeKind(req.Kind);
                bool isBuild = kind == "build";
                bool isInstall = kind == "install";
                bool isReinstall = kind == "reinstall";
                if (!isBuild && !isInstall && !isReinstall)
                {
                    Reject(req, tileId, "不认识的单子类型：" + (req.Kind ?? "") + "。");
                    return;
                }

                ThingDef def = null;
                ThingDef stuff = null;
                if (isBuild)
                {
                    // 这一段**只对 build 有效**。install/reinstall 的主语是地上那件东西，它的 def
                    // 由 MinifiedThing.InnerThing / Building 自己带，请求里 DefName 为空是正常的；
                    // 要是把"def == null 就拒"套到安装单上，所有安装请求都会死在门口。
                    def = DefDatabase<ThingDef>.GetNamedSilentFail(req.DefName);
                    if (def == null)
                    {
                        reason = "对方没有这个建筑：" + req.DefName;
                    }
                    if (reason == null && !string.IsNullOrEmpty(req.StuffName))
                    {
                        stuff = DefDatabase<ThingDef>.GetNamedSilentFail(req.StuffName);
                        if (stuff == null)
                        {
                            reason = "材质不存在：" + req.StuffName;
                        }
                        else if (!stuff.IsStuff)
                        {
                            reason = req.StuffName + " 不是材质。";
                        }
                    }
                    if (reason == null && def.MadeFromStuff && stuff == null)
                    {
                        // 单子里没写材质就用这个建筑的默认材质；默认也没有就拒，不能拿 null stuff
                        // 硬放蓝图（Frame 那边会拿不到材质，建出来是个坏东西）。
                        stuff = def.defaultStuff;
                        if (stuff == null)
                        {
                            reason = "这个建筑需要材质，但单子里没带。";
                        }
                    }
                    if (reason == null && def.category != ThingCategory.Building)
                    {
                        reason = "远程建造只接建筑，这个 defName 不是建筑。";
                    }
                }
                else if (req.SourceThingId <= 0)
                {
                    reason = "安装单没带料件 id（SourceThingId=0）。";
                }

                IntVec3 cell = new IntVec3(req.X, 0, req.Z);
                if (reason == null && !cell.InBounds(map))
                {
                    reason = "那一格不在这张图上。";
                }
                if (reason == null && !isReinstall && cell.Impassable(map))
                {
                    // reinstall 故意跳过这一条：被搬的那栋楼本来就常常站在目标格上，而有楼的格子
                    // 天然不可通行 —— 这道检查会把"原地换个朝向"直接毙掉。剩下的交给原版。
                    reason = "那一格不可通行（山体/深水之类）。";
                }
                if (reason == null)
                {
                    Thing occupied = OccupantAt(cell, map);
                    if (occupied != null)
                    {
                        reason = "那一格已经有蓝图或框架了（" + occupied.def.defName + "）。";
                    }
                }

                Faction requesterFaction = null;
                if (reason == null)
                {
                    // 蓝图要挂在发起方的派系上，所以这一端必须能查到那个派系对象。查不到就拒：
                    // 退回挂自己的派系会让图主的人去建访问方的单，是更糟的错误。
                    requesterFaction = FactionState.FindFaction(req.RequesterFactionId);
                    if (requesterFaction == null)
                    {
                        reason = "没有找到发起方派系（id=" + req.RequesterFactionId + "）。";
                    }
                }

                if (reason != null)
                {
                    Reject(req, tileId, reason);
                    return;
                }

                int ownerFactionId = map.ParentFaction == null ? 0 : map.ParentFaction.loadID;
                Rot4 rotation = new Rot4(req.Rot & 3);

                if (isInstall || isReinstall)
                {
                    // 家具/床/工作台的正确做法不是"从零造一个"，而是把地上那个打包好的料件
                    // （或那栋要挪位置的楼）装到目标格上 —— 原版的安装工作会把料件本身消耗掉，
                    // 材料因此是从图主这边的实物来的，这也正是材料账要记的东西。
                    Thing source = FindThingById(map, req.SourceThingId);
                    if (source == null)
                    {
                        Reject(req, tileId, "要安装的那件东西不在地上（id=" + req.SourceThingId + "）。");
                        return;
                    }
                    if (isInstall)
                    {
                        MinifiedThing minified = source as MinifiedThing;
                        if (minified == null)
                        {
                            Reject(req, tileId, "那件东西不是打包好的料件（id=" + req.SourceThingId + "）。");
                            return;
                        }
                        Blueprint_Install installBp = GenConstruct.PlaceBlueprintForInstall(
                            minified, cell, map, rotation, requesterFaction);
                        if (installBp == null)
                        {
                            Reject(req, tileId, "原版拒绝了安装（格子放不下或者朝向不对）。");
                            return;
                        }
                        // 账本记的是"装上去的那件东西"，不是料件外壳：MinifiedThing 自己的 def
                        // 永远叫 MinifiedThing，记它等于什么都没记。
                        Thing inner = minified.InnerThing;
                        ThingDef itemDef = inner != null ? inner.def : source.def;
                        ThingDef itemStuff = inner != null ? inner.Stuff : source.Stuff;
                        NoteLedger(tileId, req.RequesterFactionId, ownerFactionId, itemDef, itemStuff);
                        RimLog.Message(Prefix + " remote build: install blueprint placed order=" + req.OrderId +
                                       " item=" + source.thingIDNumber + " at=" + cell.x + "," + cell.z +
                                       " def=" + (itemDef == null ? "-" : itemDef.defName) +
                                       " stuff=" + (itemStuff == null ? "-" : itemStuff.defName) +
                                       " rot=" + (req.Rot & 3) + " for=" + req.RequesterFactionId +
                                       " (owner " + ownerFactionId + ")" +
                                       " materialShare=" + AllowsMaterialShare(ownerFactionId) +
                                       " thing=" + installBp.thingIDNumber);
                        SendResult(new RemoteBuildResult
                        {
                            OrderId = req.OrderId,
                            Ok = true,
                            Reason = "",
                            ThingId = installBp.thingIDNumber,
                        }, req.RequesterFactionId);
                        return;
                    }
                    Building building = source as Building;
                    if (building == null)
                    {
                        Reject(req, tileId, "那件东西不是建筑，没法重新安装（id=" + req.SourceThingId + "）。");
                        return;
                    }
                    Blueprint_Install reinstallBp = GenConstruct.PlaceBlueprintForReinstall(
                        building, cell, map, rotation, requesterFaction);
                    if (reinstallBp == null)
                    {
                        Reject(req, tileId, "原版拒绝了重新安装（格子放不下或者朝向不对）。");
                        return;
                    }
                    NoteLedger(tileId, req.RequesterFactionId, ownerFactionId, building.def, building.Stuff);
                    RimLog.Message(Prefix + " remote build: reinstall blueprint placed order=" + req.OrderId +
                                   " item=" + building.thingIDNumber + " at=" + cell.x + "," + cell.z +
                                   " def=" + building.def.defName +
                                   " stuff=" + (building.Stuff == null ? "-" : building.Stuff.defName) +
                                   " rot=" + (req.Rot & 3) + " for=" + req.RequesterFactionId +
                                   " (owner " + ownerFactionId + ")" +
                                   " materialShare=" + AllowsMaterialShare(ownerFactionId) +
                                   " thing=" + reinstallBp.thingIDNumber);
                    SendResult(new RemoteBuildResult
                    {
                        OrderId = req.OrderId,
                        Ok = true,
                        Reason = "",
                        ThingId = reinstallBp.thingIDNumber,
                    }, req.RequesterFactionId);
                    return;
                }

                // 原版接口放蓝图。四件事一次到位：真图上的真蓝图、正确的朝向、发起方的派系、
                // 正确的材质。派系是这张单"只有发起方的人会来建"的全部依据。
                Blueprint_Build bp = GenConstruct.PlaceBlueprintForBuild(
                    def, cell, map, rotation, requesterFaction, stuff);
                if (bp == null)
                {
                    Reject(req, tileId, "原版接口没放这张蓝图。");
                    return;
                }

                NoteLedger(tileId, req.RequesterFactionId, ownerFactionId, def, stuff);
                RimLog.Message(Prefix + " remote build placed order=" + req.OrderId + " tile=" + tileId +
                               " cell=" + req.X + "," + req.Z + " def=" + def.defName +
                               " stuff=" + (stuff == null ? "-" : stuff.defName) +
                               " rot=" + (req.Rot & 3) + " for=" + req.RequesterFactionId +
                               " (owner " + ownerFactionId + ")" +
                               " materialShare=" + AllowsMaterialShare(ownerFactionId) +
                               " thing=" + bp.thingIDNumber);
                SendResult(new RemoteBuildResult
                {
                    OrderId = req.OrderId,
                    Ok = true,
                    Reason = "",
                    ThingId = bp.thingIDNumber,
                }, req.RequesterFactionId);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build execute failed order=" + req.OrderId + " tile=" + tileId + ": " + e);
                // 这里可能已经放成功一半了，但发起方那边必须有个结论，不能等到 10 秒超时。
                SendResult(new RemoteBuildResult
                {
                    OrderId = req.OrderId,
                    Ok = false,
                    Reason = "图主端放蓝图时出错了，看一眼图主的日志。",
                    ThingId = 0,
                }, req.RequesterFactionId);
            }
        }

        /// <summary>格子上已有的蓝图/框架。原版口径里这两样都算"这格被占了"。</summary>
        private static Thing OccupantAt(IntVec3 cell, Map map)
        {
            List<Thing> things = map.thingGrid.ThingsListAt(cell);
            if (things == null)
            {
                return null;
            }
            for (int i = 0; i < things.Count; i++)
            {
                Thing t = things[i];
                if (t == null)
                {
                    continue;
                }
                if (t is Blueprint || t is Frame)
                {
                    return t;
                }
            }
            return null;
        }

        /// <summary>
        /// 按 thingID 在图主自己的地图上找那个实物。只扫这张地图的 lister：请求里带的是图主端
        /// 的 id，别的图上的 id 空间跟这张图无关。
        /// </summary>
        private static Thing FindThingById(Map map, int thingId)
        {
            if (map == null || thingId <= 0)
            {
                return null;
            }
            List<Thing> all = map.listerThings.AllThings;
            if (all == null)
            {
                return null;
            }
            for (int i = 0; i < all.Count; i++)
            {
                Thing t = all[i];
                if (t != null && !t.Destroyed && t.thingIDNumber == thingId)
                {
                    return t;
                }
            }
            return null;
        }

        /// <summary>
        /// 回执的送法：主机知道收件人（请求里带着 RequesterFactionId）就直接单发；不知道就广播，
        /// 发起方按 OrderId 认领。客户端永远只发主机 —— 主机再决定往哪转发。
        /// </summary>
        /// <summary>
        /// 统一拒单：一条 Warning + 一条带 Reason 的回执。图主端的每个失败点都走这里，
        /// 日志字段固定，验证脚本按 kind=/src=/reason= 就能对账。
        /// </summary>
        private static void Reject(RemoteBuildRequest req, int tileId, string reason)
        {
            try
            {
                RimLog.Warning(Prefix + " remote build rejected order=" + req.OrderId + " tile=" + tileId +
                               " cell=" + req.X + "," + req.Z + " kind=" + NormalizeKind(req.Kind) +
                               " def=" + (req.DefName ?? "") + " src=" + req.SourceThingId +
                               " from=" + req.RequesterFactionId + " reason=" + reason);
                SendResult(new RemoteBuildResult
                {
                    OrderId = req.OrderId,
                    Ok = false,
                    Reason = reason,
                    ThingId = 0,
                }, req.RequesterFactionId);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build reject failed order=" + req.OrderId + ": " + e);
            }
        }

        private static void SendResult(RemoteBuildResult result, int requesterFactionId)
        {
            try
            {
                if (result == null)
                {
                    return;
                }
                if (Session.IsServer)
                {
                    NetManager net = Session.Net;
                    if (net == null)
                    {
                        return;
                    }
                    byte[] pack = NetCodec.Pack(NetCodec.IdRemoteBuildResult, result);
                    NetPeer target;
                    if (requesterFactionId != 0 &&
                        requesterFactionId != FactionState.LocalFactionId() &&
                        PlayerFactionSync.TryGetPeerForFaction(requesterFactionId, out target))
                    {
                        net.Send(target, pack, DeliveryMethod.ReliableOrdered);
                        return;
                    }
                    net.Broadcast(pack);
                    return;
                }
                if (Session.IsClient && Session.HandshakeOk)
                {
                    Session.SendToHost(NetCodec.IdRemoteBuildResult, result);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build result send failed order=" +
                             (result == null ? 0 : result.OrderId) + ": " + e);
            }
        }

        // ---- A 端收结果 ------------------------------------------------------------------

        /// <summary>
        /// 发起方收结果。主机也会收到别人的回执（图主是个客户端时它只能把回执发给主机），
        /// 自己表里没有这个 OrderId 就说明这单不是本机发的 —— 主机把它再广播一次，送到真正的
        /// 发起方手里。广播不会回环：客户端从不广播。
        /// </summary>
        internal static void HandleResult(RemoteBuildResult r)
        {
            try
            {
                if (r == null)
                {
                    return;
                }
                PendingOrder order;
                if (!Pending.TryGetValue(r.OrderId, out order))
                {
                    if (Session.IsServer && Session.Net != null)
                    {
                        Session.Net.Broadcast(NetCodec.Pack(NetCodec.IdRemoteBuildResult, r));
                        RimLog.Message(Prefix + " remote build result relayed order=" + r.OrderId +
                                       " ok=" + r.Ok + " thing=" + r.ThingId);
                        return;
                    }
                    RimLog.Message(Prefix + " remote build result for an order this end does not hold order=" +
                                   r.OrderId + " ok=" + r.Ok);
                    return;
                }
                Pending.Remove(r.OrderId);
                if (r.Ok)
                {
                    RimLog.Message(Prefix + " remote build ok order=" + r.OrderId + " thing=" + r.ThingId);
                    return;
                }
                string why = string.IsNullOrEmpty(r.Reason) ? "对方没有说明原因" : r.Reason;
                RimLog.Warning(Prefix + " remote build failed order=" + r.OrderId + " tile=" + order.TileId +
                               " cell=" + order.Cell.x + "," + order.Cell.z + " def=" + order.DefName +
                               " reason=" + why);
                Note("这边没能建成：" + why);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build handle result failed: " + e);
            }
        }

        // ---- 撤单 ------------------------------------------------------------------------

        /// <summary>
        /// 访问方撤单（人死了、撤走了、换主意了）。本地先把待确认清掉：撤单之后再回来的回执
        /// 不该再弹"建成了/没建成"。
        /// </summary>
        internal static void CancelMine(int tileId)
        {
            try
            {
                Faction player = Faction.OfPlayer;
                if (player == null)
                {
                    RimLog.Warning(Prefix + " remote order cancel: no player faction, dropped tile=" + tileId);
                    return;
                }
                List<int> mine = null;
                foreach (KeyValuePair<int, PendingOrder> kv in Pending)
                {
                    if (kv.Value.TileId != tileId)
                    {
                        continue;
                    }
                    if (mine == null)
                    {
                        mine = new List<int>();
                    }
                    mine.Add(kv.Key);
                }
                if (mine != null)
                {
                    for (int i = 0; i < mine.Count; i++)
                    {
                        Pending.Remove(mine[i]);
                    }
                }
                RemoteOrderCancel c = new RemoteOrderCancel
                {
                    RequesterFactionId = player.loadID,
                    TileId = tileId,
                };
                if (Session.IsServer)
                {
                    // 主机自己是发起方：走同一条路径，广播只发生一次。
                    HandleCancel(c);
                }
                else if (Session.IsClient && Session.HandshakeOk)
                {
                    Session.SendToHost(NetCodec.IdRemoteOrderCancel, c);
                }
                else
                {
                    RimLog.Warning(Prefix + " remote order cancel: no host link, dropped tile=" + tileId);
                    return;
                }
                RimLog.Message(Prefix + " remote order cancel sent tile=" + tileId + " mine=" + player.loadID +
                               " localPending=" + (mine == null ? 0 : mine.Count));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote order cancel failed tile=" + tileId + ": " + e);
            }
        }

        /// <summary>
        /// 记下这块地上有我的人要干活。下单时顺手探一次人脸：这样 SawPawns 一开始就是对的，
        /// 不会因为"单刚发完、人就在这 5 秒里死光"而漏撤。
        /// </summary>
        private static void RememberTile(int tileId, int factionId)
        {
            try
            {
                if (tileId < 0 || factionId == 0)
                {
                    return;
                }
                ActiveTile at;
                if (!ActiveTiles.TryGetValue(tileId, out at) || at == null)
                {
                    at = new ActiveTile
                    {
                        TileId = tileId,
                        FactionId = factionId,
                    };
                    ActiveTiles[tileId] = at;
                }
                else
                {
                    at.FactionId = factionId;
                }
                if (!at.SawPawns)
                {
                    Map map;
                    if (TryFindAnyMap(tileId, out map) && CountPawns(map, factionId) > 0)
                    {
                        at.SawPawns = true;
                        RimLog.Message(Prefix + " remote build: my pawns are on tile=" + tileId +
                                       " (faction=" + factionId + "), orders there will be cancelled if they leave");
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build: track tile failed tile=" + tileId + ": " + e);
            }
        }

        /// <summary>
        /// 低频（5 秒）扫一次"我的人还在不在"。走光了就把这块地上属于我的单一起撤掉。
        /// 没有记录时开销就是一个 Count，没下过单的局里等于不存在。
        /// </summary>
        private static void SweepMyTiles()
        {
            try
            {
                if (ActiveTiles.Count == 0)
                {
                    return;
                }
                long now = NowMs();
                if (now - _lastActiveCheckMs < ActiveCheckMs)
                {
                    return;
                }
                _lastActiveCheckMs = now;

                List<int> gone = null;
                foreach (KeyValuePair<int, ActiveTile> kv in ActiveTiles)
                {
                    ActiveTile at = kv.Value;
                    if (at == null)
                    {
                        continue;
                    }
                    Map map;
                    if (TryFindAnyMap(at.TileId, out map))
                    {
                        int alive = CountPawns(map, at.FactionId);
                        if (alive < 0)
                        {
                            // 数不出来（名单读炸了之类）：不下结论，下一轮再看。
                            continue;
                        }
                        if (alive > 0)
                        {
                            at.SawPawns = true;
                            continue;
                        }
                        if (!at.SawPawns)
                        {
                            // 还没看见过我的人：镜像在铺、或者人还在落地，不能算走光。
                            continue;
                        }
                    }
                    else if (!at.SawPawns)
                    {
                        // 这块地从来没在这端挂上过：分不清"我没加载"还是"我已经走了"，什么都不做。
                        continue;
                    }
                    if (gone == null)
                    {
                        gone = new List<int>();
                    }
                    gone.Add(at.TileId);
                }
                if (gone == null)
                {
                    return;
                }
                for (int i = 0; i < gone.Count; i++)
                {
                    ActiveTile at;
                    if (!ActiveTiles.TryGetValue(gone[i], out at))
                    {
                        continue;
                    }
                    // 先摘记录再撤单：CancelMine 自己吞异常，但万一以后改坏，摘早了最多漏撤一次，
                    // 摘晚了会每 5 秒对着同一块地重复撤一次。
                    ActiveTiles.Remove(gone[i]);
                    RimLog.Message(Prefix + " remote build: all my pawns left tile=" + at.TileId +
                                   " cancelling orders faction=" + at.FactionId);
                    CancelMine(at.TileId);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build: pawn sweep failed: " + e);
            }
        }

        /// <summary>
        /// 这张图上这个派系还有几个活人。口径跟 MirrorStream 数人的那几处一致：用 AllPawns
        /// 而不是 AllPawnsSpawned —— 塞在运输舱、搬运仓里的人仍然属于这张图，只看 Spawned 会把
        /// "整队进了空投舱还没起飞"当成走光。死人排除：尸体是另一个东西，但在它 despawn 之前
        /// 那具 pawn 可能还挂在名单上。
        /// 返回 -1 表示数不出来，调用方要当成"不知道"而不是"零个"。
        /// </summary>
        private static int CountPawns(Map map, int factionId)
        {
            try
            {
                if (map == null || map.mapPawns == null || factionId == 0)
                {
                    return -1;
                }
                // 用 var：AllPawns 在游戏不同版本的返回类型不一样（List<Pawn> / IReadOnlyList<Pawn>），
                // 写死一种就得跟着版本改。
                var all = map.mapPawns.AllPawns;
                if (all == null)
                {
                    return -1;
                }
                int count = 0;
                for (int i = 0; i < all.Count; i++)
                {
                    Pawn p = all[i];
                    if (p == null || p.Destroyed || p.Dead || p.Faction == null)
                    {
                        continue;
                    }
                    if (p.Faction.loadID == factionId)
                    {
                        count++;
                    }
                }
                return count;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build: pawn count failed map=" +
                             (map == null ? -1 : map.Index) + ": " + e);
                return -1;
            }
        }

        /// <summary>
        /// 按地块号找这张图，镜像图也算。
        /// 为什么不复用 TryGetOwnedMap：那个问的是"我有没有权改它"（必须是自己的、非镜像）；
        /// 这里问的是"我还能不能看见这块地上的人"，访问方手里恰恰只有一张镜像。
        /// </summary>
        private static bool TryFindAnyMap(int tileId, out Map map)
        {
            map = null;
            try
            {
                List<Map> maps = Current.Game == null ? null : Current.Game.Maps;
                if (maps == null)
                {
                    return false;
                }
                for (int i = 0; i < maps.Count; i++)
                {
                    Map m = maps[i];
                    if (m == null || TileOfMap(m) != tileId)
                    {
                        continue;
                    }
                    map = m;
                    return true;
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build: find map failed tile=" + tileId + ": " + e);
            }
            return false;
        }

        /// <summary>
        /// 这张图是哪个地块。镜像图上 map.Tile 不可靠（那张图是从存档副本加载的），
        /// 所以先看 map.info.parent 那个世界物体的 Tile —— 口径跟 MirrorStream.TileOf /
        /// MapMirror.SegmentKey 一样。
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

        /// <summary>
        /// 图主端执行撤单：这张图上派系是发起方的蓝图/框架全部清掉。
        /// 只清发起方自己的：图主和其他访客的单不能因为一个人撤走就被连坐。
        /// </summary>
        /// <summary>
        /// 这张图上还有没有这个派系已经开工的框架。用来判断撤单时那批材料是"没动过"
        /// 还是"已经吃掉了" —— Frame.Destroy(Vanish) 不退料，吃掉的就要照扣好感。
        /// </summary>
        private static bool HasFramesOf(Map map, int factionId)
        {
            try
            {
                if (map == null || map.listerThings == null)
                {
                    return false;
                }
                List<Thing> frames = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame);
                for (int i = 0; i < frames.Count; i++)
                {
                    Thing t = frames[i];
                    if (t is Frame && t.Faction != null && t.Faction.loadID == factionId)
                    {
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                // 查不出来就当"料还在"，免单。宁可让图主少赚，也不要误扣访问方的好感。
                return false;
            }
        }

        internal static void HandleCancel(RemoteOrderCancel c)
        {
            try
            {
                if (c == null || c.RequesterFactionId == 0)
                {
                    RimLog.Warning(Prefix + " remote order cancel: malformed, ignored");
                    return;
                }
                if (Session.IsServer && Session.Net != null)
                {
                    // 主机只做转发：撤单包里没有"发给谁"，只能广播，图主自己认领。
                    Session.Net.Broadcast(NetCodec.Pack(NetCodec.IdRemoteOrderCancel, c));
                }
                int count = 0;
                int tiles = 0;
                if (c.TileId < 0)
                {
                    // 没指定地块 = 我在所有自己算的图上的单都撤掉。
                    List<Map> maps = Current.Game == null ? null : Current.Game.Maps;
                    if (maps != null)
                    {
                        for (int i = 0; i < maps.Count; i++)
                        {
                            Map m = maps[i];
                            if (!IsOwnedByLocalPlayer(m))
                            {
                                continue;
                            }
                            int n = DestroyOrders(m, c.RequesterFactionId);
                            if (n > 0)
                            {
                                // 撤单时这笔账怎么办，取决于料有没有真的被吃掉：
                                //
                                //   纯蓝图阶段：材料还在仓库里没动过 → 不该让访问方背 5% → 免单。
                                //   已经有框架：材料搬进去了，而 Frame.Destroy(Vanish) 不退料
                                //   （反编译确认：它只调 base.Destroy，一行退料逻辑都没有），
                                //   那批料是真的没了 → 该扣，不能免。
                                //
                                // 第一版按二值判断：这张图上还有访问方的框架，就整块地不免单；
                                // 一个框架都没有，才免。混合情形少见，宁可让图主少亏一点。
                                bool hasFrames = HasFramesOf(m, c.RequesterFactionId);
                                try
                                {
                                    if (hasFrames)
                                    {
                                        RimLog.Message(Prefix + " remote order cancel: frames already built on tile=" +
                                                       m.Tile.tileId + " - materials are gone, keeping the ledger entry");
                                    }
                                    else if (m.Tile.Valid)
                                    {
                                        MaterialLedger.Forget(m.Tile.tileId);
                                    }
                                }
                                catch (Exception exForget)
                                {
                                    RimLog.Warning(Prefix + " remote order cancel: forget ledger failed: " + exForget.Message);
                                }
                                count += n;
                                tiles++;
                            }
                        }
                    }
                }
                else
                {
                    Map map;
                    if (TryGetOwnedMap(c.TileId, out map))
                    {
                        count = DestroyOrders(map, c.RequesterFactionId);
                        tiles = count > 0 ? 1 : 0;
                    }
                }
                RimLog.Message(Prefix + " remote orders cancelled tile=" + c.TileId + " count=" + count +
                               " from=" + c.RequesterFactionId + " maps=" + tiles);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote order cancel handling failed: " + e);
            }
        }

        private static int DestroyOrders(Map map, int requesterFactionId)
        {
            int count = 0;
            try
            {
                count += DestroyOrdersIn(map, ThingRequestGroup.Blueprint, requesterFactionId);
                count += DestroyOrdersIn(map, ThingRequestGroup.BuildingFrame, requesterFactionId);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote order cancel: destroy failed map=" + map.Index + ": " + e);
            }
            return count;
        }

        private static int DestroyOrdersIn(Map map, ThingRequestGroup group, int requesterFactionId)
        {
            // 先拷一份再销毁：Destroy 会把自己从 lister 里摘掉，直接在 lister 的表上边遍历边删
            // 是在赌人家内部的实现细节。
            List<Thing> list = map.listerThings.ThingsInGroup(group);
            if (list == null || list.Count == 0)
            {
                return 0;
            }
            List<Thing> copy = new List<Thing>(list);
            int count = 0;
            for (int i = 0; i < copy.Count; i++)
            {
                Thing t = copy[i];
                if (t == null || t.Destroyed)
                {
                    continue;
                }
                if (t.Faction == null || t.Faction.loadID != requesterFactionId)
                {
                    continue;
                }
                // Vanish：材料已经不在这张图上（还没被搬来），退回去反而凭空生材料。
                t.Destroy(DestroyMode.Vanish);
                count++;
            }
            return count;
        }

        // ---- 节流 ------------------------------------------------------------------------

        /// <summary>
        /// 每帧调。两件事：低频看"这块地上我的人还在不在"（5 秒一次，见 SweepMyTiles），
        /// 以及把等不到回执的单清掉（每帧，空表时零开销）。
        /// </summary>
        internal static void Tick()
        {
            try
            {
                SweepMyTiles();
                ExpirePending();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build tick failed: " + e);
            }
        }

        /// <summary>
        /// 每帧调：把等不到回执的单清掉并吼一声，免得界面上永远挂着"正在请求"。
        /// </summary>
        private static void ExpirePending()
        {
            try
            {
                if (Pending.Count == 0)
                {
                    return;
                }
                long now = NowMs();
                List<int> stale = null;
                foreach (KeyValuePair<int, PendingOrder> kv in Pending)
                {
                    if (now - kv.Value.SentMs <= PendingTtlMs)
                    {
                        continue;
                    }
                    if (stale == null)
                    {
                        stale = new List<int>();
                    }
                    stale.Add(kv.Key);
                }
                if (stale == null)
                {
                    return;
                }
                for (int i = 0; i < stale.Count; i++)
                {
                    PendingOrder o;
                    if (!Pending.TryGetValue(stale[i], out o))
                    {
                        continue;
                    }
                    Pending.Remove(stale[i]);
                    RimLog.Warning(Prefix + " remote build: no result order=" + stale[i] + " kind=" + o.Kind +
                                   " tile=" + o.TileId +
                                   " cell=" + o.Cell.x + "," + o.Cell.z + " def=" + o.DefName +
                                   " after " + (PendingTtlMs / 1000) + "s");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build: expire pending failed: " + e);
            }
        }

        // ---- 共用小工具 ------------------------------------------------------------------

        /// <summary>
        /// 找到"这块地、而且这张图是本机在算的"那张 Map。
        /// 判定口径就是用户定的那条：map.ParentFaction.loadID == Faction.OfPlayer.loadID。
        /// 另外显式排掉镜像图 —— 万一镜像的 ParentFaction 被改成了本机，这一端也绝不能在
        /// 不 tick 的图上放蓝图。
        /// </summary>
        private static bool TryGetOwnedMap(int tileId, out Map map)
        {
            map = null;
            List<Map> maps = Current.Game == null ? null : Current.Game.Maps;
            if (maps == null)
            {
                return false;
            }
            for (int i = 0; i < maps.Count; i++)
            {
                Map m = maps[i];
                if (!IsOwnedByLocalPlayer(m))
                {
                    continue;
                }
                if (tileId >= 0 && m.Tile.tileId != tileId)
                {
                    continue;
                }
                map = m;
                return true;
            }
            return false;
        }

        private static bool IsOwnedByLocalPlayer(Map map)
        {
            if (map == null || map.ParentFaction == null)
            {
                return false;
            }
            Faction player = Faction.OfPlayer;
            if (player == null || map.ParentFaction.loadID != player.loadID)
            {
                return false;
            }
            return !MapMirror.IsMirror(map);
        }

        private static void NoteLedger(int tileId, int requesterFactionId, int ownerFactionId, ThingDef def,
                                      ThingDef stuff)
        {
            try
            {
                MaterialLedger.NoteBlueprint(tileId, requesterFactionId, ownerFactionId, def, stuff);
            }
            catch (Exception e)
            {
                // 记账失败不能让已经放下的蓝图变成"这单失败"：蓝图确实在图上，人在建。
                RimLog.Error(Prefix + " remote build ledger note failed tile=" + tileId + ": " + e);
            }
        }

        /// <summary>
        /// 图主是否开放跨指令协作。开关由别人实现（CollabSettings），这一端只问结果；
        /// 问不出来就按"没开"处理——远程改动别人的图，默认必须是拒绝。
        /// </summary>
        private static bool AllowsCrossOrder(int tileId)
        {
            try
            {
                return CollabSettings.AllowsCrossOrder(tileId);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " collab settings query failed tile=" + tileId + ": " + e);
                return false;
            }
        }

        /// <summary>
        /// 材料主人（= 这块图的图主派系）有没有勾「物资共用」。按派系查，不按地块：
        /// 这是那个派系自己的态度，跟这块地是哪一块没关系。
        /// </summary>
        private static bool AllowsMaterialShare(int ownerFactionId)
        {
            try
            {
                return CollabSettings.AllowsMaterialShare(ownerFactionId);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " collab settings query failed owner=" + ownerFactionId + ": " + e);
                return false;
            }
        }

        private static void Note(string text)
        {
            try
            {
                if (Current.Game == null)
                {
                    return;
                }
                Messages.Message(text, MessageTypeDefOf.RejectInput, false);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " remote build note failed: " + e.Message);
            }
        }
    }

    // ---- 安装 / 重新安置的镜像端拦截点 ---------------------------------------------------
    //
    // 为什么原来没有：RemoteBuild.PlaceInstall 早就写好了（本文件 :134），但**没有任何调用点**。
    // 安装/重新安置走的不是 PlaceBlueprintForBuild，而是 GenConstruct.PlaceBlueprintForInstall
    // 与 PlaceBlueprintForReinstall（原版入口：RimWorld\Designator_Install.cs:116-129 的
    // DesignateSingleCell，两个分支各调一个），而镜像端的拦截只挂在 PlaceBlueprintForBuild 上
    // （Net\RemoteBuildDesignator.cs:19）。所以"在别人图上的安装/重新安置"完全不过网：
    // 蓝图只画在本地那张不 tick 的镜像上，图主那边什么都不存在 —— 正是"镜像端只画不算"要禁的东西，
    // 也是这次全盘审计里"安装/重新安置未支持"那一条可直接修掉的部分。
    //
    // sourceThingId 必须换成图主的号：镜像图上东西的 thingIDNumber 是"原始号 + 地块偏移"
    // （MapMirror.OffsetOf），把镜像号直接发过去，图主会在自己图上找到另一件完全不同的东西。
    // 换算用 DesignationSync.ToOriginalThingId —— 它已经处理了"没有偏移"和"号小于偏移"两种情况。
    //
    // 已知代价（不可避免，记在这里）：原版 Designator_Install.DesignateSingleCell 在调这两个函数
    // **之前**还会跑一次 GenSpawn.WipeExistingThings，那一步发生在本地镜像图上，我们拦不到
    // （要拦得钩 GenSpawn，那个入口镜像重建也在用，风险远大于收益）。它在改之前也一样会发生，
    // 而且镜像图会在下一次整图/增量刷新时被图主的真实状态覆盖回来。

    [HarmonyPatch(typeof(GenConstruct), nameof(GenConstruct.PlaceBlueprintForInstall))]
    public static class Patch_RemoteInstallFromMirror
    {
        static bool Prefix(MinifiedThing itemToInstall, IntVec3 center, Map map, Rot4 rotation,
                           ref Blueprint_Install __result)
        {
            if (!RemoteBuild.IsMirrorInstall(itemToInstall, map, center, rotation, false))
            {
                return true;
            }
            __result = null;
            return false;
        }
    }

    [HarmonyPatch(typeof(GenConstruct), nameof(GenConstruct.PlaceBlueprintForReinstall))]
    public static class Patch_RemoteReinstallFromMirror
    {
        static bool Prefix(Building buildingToReinstall, IntVec3 center, Map map, Rot4 rotation,
                           ref Blueprint_Install __result)
        {
            if (!RemoteBuild.IsMirrorInstall(buildingToReinstall, map, center, rotation, true))
            {
                return true;
            }
            __result = null;
            return false;
        }
    }
}
