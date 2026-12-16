using System;
using System.Collections.Generic;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 标记（designation）同步。
    ///
    /// 原版玩家的操作分两套：job 是"现在让这个小去干"，designation 是"在这格 / 这个东西上
    /// 打个标记，谁有空谁去干"。框选砍伐、采矿、狩猎、收获、拆除、种植、禁止通行全是后者
    /// —— 所以只转 job 的表现就是"单个右键能做，框选全不动"。
    ///
    /// 铁律照旧：镜像图上打的标记不许在本地生效。镜像不 tick、不跑 AI，本地多出来的那个
    /// 标记永远不会有人执行，还会让界面伪装成"命令已经下过了"；它必须变成一条消息发给图主，
    /// 由图主在**真图**的 DesignationManager 上落下去。
    ///
    /// 为什么钩 DesignationManager.AddDesignation / RemoveDesignation 而不是
    /// Designator.DesignateThing：Designator 是抽象类，DesignateThing / DesignateSingleCell /
    /// DesignateMultiCell 全是 virtual，具体子类几乎都 override 了（Designator_PlantsCut、
    /// Designator_Mine、Designator_Hunt、Designator_Harvest……），钩基类会漏掉一大半。
    /// 不管设计工具怎么绕，最后一定要落到 Add/RemoveDesignation —— 这是唯一必经之路。
    ///
    /// 和 59（远程建造）是两条独立的链：建造要查材料查地形走原版整套流程，这里只落一个标记。
    /// 也正因为只是一个标记，"谁执行"不敏感 —— 图主端落地后由图主自己的小人在 tick 里认领。
    /// </summary>
    internal static class DesignationSync
    {
        private const string Prefix = "[PeaceOrWar]";

        // 一次拖框里原版会连着调 AddDesignation 几十上百次。同批共用一个号方便对账，
        // 但不需要精确：按 frame 归批就够 —— 框选（一次鼠标抬起）全在一 frame 里处理完，
        // 行内刷（禁止通行、种植区）会跨 frame，那就自然分成几批，一样能对上账。
        private static int _batchId;
        private static int _batchFrame = -1;

        // 只用来让"发送侧"每批打一行日志；逐条是否到达由图主端 applied 日志一一对应。
        private static int _lastLoggedBatch = -1;

        // ---- 回显（echo）：图主落地后往回走的那一半 -------------------------------------
        //
        // 为什么需要这个开关：观看端收到 echo 之后，要**在自己的镜像图上**真的把标记加/删掉。
        // 但那两件事必须走 DesignationManager.AddDesignation / RemoveDesignation，而下面两个
        // 拦截器钩的正是这两个方法 —— 不认来源的话，它们会把"图主同步过来的变化"当成
        // "玩家在镜像图上又点了一次"，再发一条命令回图主，两边来回打。
        //
        // 写法照 Net\PawnOrder.cs 的 PawnOrderService.SuppressLocalIntercepts（同一个坑，
        // 那边是每 16 ms 被状态包触发一次）。作用域只有 echo 落地那几行，进去置 true、
        // 出来还原成**进入前的值**（不是硬写 false）：嵌套或异常时都不会把开关永远留在开着的
        // 状态 —— 留开着的后果比丢一条回显严重得多，那之后所有镜像标记都会直接本地生效、
        // 再也不发给图主。
        internal static bool ApplyingEcho;

        /// <summary>
        /// "正在把访问方发来的标记落到我的真图上"。这一段里的 AddDesignation / RemoveDesignation
        /// 是替别人执行，不许被补丁当成"图主自己标了一下"再回显一遍 —— 回显由 ApplyOnThing /
        /// ApplyOnCell 在确认真的改了图之后自己做（它们要跳过 already-present 那种空转）。
        /// </summary>
        internal static bool ApplyingRemote;

        private static int _lastEchoSentBatch = -1;
        private static int _lastEchoRecvBatch = -1;

        // 回显是逐条落地的：一次框选砍伐能有两千格，图主那边也会回两千条。RimLog 每条都是一次
        // File.AppendAllText，两千次打开关闭文件就在帧里卡住了（发送侧当初就是因此改成每批一行）。
        // 所以这边也只攒够一批打一行汇总。
        private static int _echoSeen;
        private static int _echoApplied;
        private static int _echoMissing;
        private static int _echoSkipped;
        private static int _echoDropped;

        // ---- 回显攒批（批量版，取代逐条 EchoToViewers）--------------------------------
        //
        // 为什么要攒：一次框选两千格砍伐，逐条回显就是两千个可靠有序小包全挤在同一帧发出去，
        // 主机会卡一下、链路上也是一堆几十字节的头。这里把同一格、同一个 kind、同一个 def
        // 的条目并成一条 DesignationBatch（id 69）：2000 个格号约 12 KB，一条顶两千条。
        //
        // 为什么用**墙钟**而不是游戏刻：标记是界面动作，玩家可以在暂停时框选，也可以开三倍速；
        // 跟着游戏刻走的话暂停时的回显永远发不出去。120 ms 是"手指离开鼠标"这个尺度上的合并窗口。
        //
        // 合并键 (TileId, Kind, DefName)：同一格的 add 和 remove **不能**并进同一条 ——
        // 一条消息只有一个 Kind，混进去就只能整条按 add 或整条按 remove 执行，
        // 顺序也没了，观看端最终状态可能和图主反过来。
        private const int EchoBatchEveryMs = 120;
        private const int MaxEntriesPerBatch = 3000;

        // 兜底上限：正常情况 120 ms 就清一次，到不了这里。它防的是"Tick 停了但标记还在落"
        // 这种异常状态把内存攒爆（一次两千格 × 若干 def × 若干 tile）。
        private const int MaxPendingEntries = 12000;

        private sealed class EchoBucket
        {
            public int TileId;
            public bool Add;
            public string DefName;

            // 涂色类标记（PaintBuilding / PaintFloor）自带 ColorDef。它必须参与合并键：
            // 同一批里两种颜色的涂色标记并成一条，就只能整批按其中一种颜色落地，
            // 而图主端 WorkGiver_Paint* 见到 colorDef == null 会直接不派活。
            public string ColorDefName;

            // 建桶的先后。同一棵树在 120 ms 里先打标记又取消，会分成 add / remove 两个桶；
            // 发出顺序若反过来，观看端最后会留着一个图主已经没有的标记 —— 而且不会自己好，
            // 要等整图重传。按建桶顺序发，最后一条必然和真图一致。
            public int Seq;
            public readonly List<int> ThingIds = new List<int>();
            public readonly List<int> CellIndices = new List<int>();

            public int Count
            {
                get { return ThingIds.Count + CellIndices.Count; }
            }
        }

        /// <summary>合并键。用 struct 而不是拼字符串：一次框选两千格，拼两千个临时字符串不值得。</summary>
        private readonly struct EchoKey : IEquatable<EchoKey>
        {
            public readonly int TileId;
            public readonly bool Add;
            public readonly string DefName;

            // 涂色标记的颜色也进键。理由见 EchoBucket.ColorDefName。
            public readonly string ColorDefName;

            public EchoKey(int tileId, bool add, string defName, string colorDefName)
            {
                TileId = tileId;
                Add = add;
                DefName = defName ?? "";
                ColorDefName = colorDefName ?? "";
            }

            public bool Equals(EchoKey other)
            {
                return TileId == other.TileId && Add == other.Add &&
                       string.Equals(DefName, other.DefName, StringComparison.Ordinal) &&
                       string.Equals(ColorDefName, other.ColorDefName, StringComparison.Ordinal);
            }

            public override bool Equals(object obj)
            {
                return obj is EchoKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                return HashCode.Combine(TileId, Add, DefName, ColorDefName);
            }
        }

        private static readonly Dictionary<EchoKey, EchoBucket> EchoBuckets =
            new Dictionary<EchoKey, EchoBucket>();

        // 每次 flush 复用的临时表：120 ms 一次，别每次都新分配一个 List。
        private static readonly List<EchoKey> EchoFlushKeys = new List<EchoKey>();

        private static int _echoPendingEntries;
        private static long _lastEchoFlushMs;
        private static int _echoBatchSeq;
        private static int _echoBucketSeq;
        private static int _echoBatchDropped;

        // 观看端落批的汇总计数（和图主端逐条那套分开，免得两边口径混在一个数里）。
        private static int _batchSeen;
        private static int _batchApplied;
        private static int _batchMissing;
        private static int _batchSkipped;
        private static int _batchDropped;

        private static bool IsEchoKind(string kind)
        {
            return kind == "echo-add" || kind == "echo-remove";
        }

        // ---- 访问方：把本地动作翻成消息 --------------------------------------------

        internal static void Send(DesignationSyncMessage d)
        {
            try
            {
                if (d == null || string.IsNullOrEmpty(d.Kind) || string.IsNullOrEmpty(d.DefName))
                {
                    return;
                }
                if (Session.IsServer && Session.Net != null)
                {
                    // 主机自己就是中枢：直接进执行路径，不用绕一圈网络。
                    Handle(null, d);
                    return;
                }
                if (!Session.IsClient || !Session.HandshakeOk)
                {
                    RimLog.Warning(Prefix + " designation: no link, dropped kind=" + d.Kind +
                                   " def=" + d.DefName + " tile=" + d.TileId + " cell=" +
                                   d.CellX + "," + d.CellZ + " thingId=" + d.TargetThingId);
                    return;
                }
                Session.SendToHost(NetCodec.IdDesignationSync, d);

                // 发送侧每批只打一行：一整框砍伐能有两千多个格子，逐条打日志会把行数翻倍，
                // 而且 RimLog 每条都是一次 File.AppendAllText，帧里几千次打开关闭文件是要卡的。
                if (_lastLoggedBatch != d.BatchId)
                {
                    _lastLoggedBatch = d.BatchId;
                    RimLog.Message(Prefix + " designation sync batch=" + d.BatchId + " start kind=" +
                                   d.Kind + " def=" + d.DefName + " tile=" + d.TileId);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: send failed: " + e);
            }
        }

        /// <summary>
        /// 镜像图上的本地 id 换算回图主的原始 id。偏移是按地块分段分配的，必须先减掉，
        /// 否则图主端拿这个号去 listerThings 里找，要么找不到，要么撞上另一棵树。
        /// </summary>
        internal static int ToOriginalThingId(Thing t, Map map)
        {
            if (t == null || map == null)
            {
                return 0;
            }
            int offset = MapMirror.OffsetOf(map);
            return offset > 0 && t.thingIDNumber >= offset ? t.thingIDNumber - offset : t.thingIDNumber;
        }

        /// <summary>把一条本地 Designation 翻成线上消息。翻不了（没 def、目标无效）就返回 null，让原版自己走。</summary>
        internal static DesignationSyncMessage BuildMessage(string kind, Designation des, Map map)
        {
            DesignationDef def = des != null ? des.def : null;
            if (def == null || string.IsNullOrEmpty(def.defName) || map == null || map.Tile == null)
            {
                return null;
            }
            LocalTargetInfo target = des.target;
            if (!target.IsValid)
            {
                return null;
            }
            bool hasThing = target.HasThing && target.Thing != null;
            return new DesignationSyncMessage
            {
                Kind = kind,
                DefName = def.defName,
                TileId = map.Tile.tileId,
                // 涂色类标记的附加负载。不按 defName 判：Designation 上有就带走，
                // mod 新增的涂色标记因此也自动覆盖（图主端不见了这个字段就不会派活）。
                ColorDefName = des.colorDef != null ? des.colorDef.defName : null,
                // 下这条标记的是谁。图主收到后据此记账：自己下的自己干，
                // 对方下的要开跨指令协作且不敌对才让别的人帮。
                SenderFactionId = FactionState.LocalFactionId(),
                // 格子为 0,0 是合法坐标，所以不能靠"是不是 0"判断目标类型；
                // 图主端用 DesignationDef.targetType（只有 Thing / Cell 两个值）来分派，
                // 这里只要把该填的填上就行。
                TargetThingId = hasThing ? ToOriginalThingId(target.Thing, map) : 0,
                CellX = hasThing ? 0 : target.Cell.x,
                CellZ = hasThing ? 0 : target.Cell.z,
                BatchId = NextBatchId(),
            };
        }

        /// <summary>
        /// 把消息里的 ColorDef 名还原成 def。没带 / 找不到都返回 null —— 那正是原版
        /// `new Designation(target, def)` 的默认语义（colorDef 为空），不会把标记落坏。
        /// 找不到时补一行 warning：那是"两端 mod 列表不一致"的可见症状。
        /// </summary>
        private static ColorDef ColorOf(string colorDefName)
        {
            if (string.IsNullOrEmpty(colorDefName))
            {
                return null;
            }
            ColorDef def = DefDatabase<ColorDef>.GetNamedSilentFail(colorDefName);
            if (def == null)
            {
                RimLog.Warning(Prefix + " designation: unknown color def " + colorDefName +
                               " (mod lists differ) — falling back to the def's default icon");
            }
            return def;
        }

        private static int NextBatchId()
        {
            try
            {
                int frame = UnityEngine.Time.frameCount;
                if (frame != _batchFrame)
                {
                    _batchFrame = frame;
                    _batchId++;
                    if (_batchId <= 0)
                    {
                        _batchId = 1;
                    }
                }
            }
            catch
            {
                // Time 在没有 game loop 的场合（比如读档界面）会抛，那就退回用同一个号。
            }
            return _batchId;
        }

        // ---- 收发 -------------------------------------------------------------------

        /// <summary>主机转发；图主执行。谁的地图上真有那张图，谁就落地。</summary>
        internal static void Handle(NetPeer peer, DesignationSyncMessage d)
        {
            try
            {
                if (d == null || string.IsNullOrEmpty(d.Kind))
                {
                    return;
                }
                // echo 走独立分支，**必须**排在 OwnsTile / Apply 之前。
                // 为什么：Apply 里 `bool add = d.Kind == "add"`，echo-add 落进去会算成 false ——
                // 也就是把"加标记"当成"删标记"执行，方向完全反。宁可在这里截断。
                if (IsEchoKind(d.Kind))
                {
                    HandleEcho(peer, d);
                    return;
                }
                // add / remove 这条链：下标记的人必须就是它自称的那个派系（用户选"甲"：全都加校验）。
                // 我这边还拿这个字段去记"这条活归谁"，所以它更不能是假的。
                //
                // **这个校验只能在主机端做。** 它查的是 PlayerFactionSync.AssignedFactions，而那张
                // 表只在主机端被写（对端握手时由主机登记，见 Net\PlayerFactionSync.cs:78/170/214）。
                // 客户端手上是空表 → PeerMayClaim 在客户端恒为 false → "图主是客户端"时，主机转过去
                // 的每一条标记都在这里被拒。2026-12-09 00:02 的日志就是这么坏的：
                // 10 条 def=HarvestPlant tile=18171 全 REJECTED（Player.log:14819 起）——
                // 访问方在自家镜像图上点了收割，标记一直没落到图主的真图上。
                // 同款坑此前在 Net\TroopCommand.cs:437（SenderTrusted）与 Net\MapEnter.cs:475
                // （RequesterTrusted）各补过一次，这里是第三处，口径照抄。
                if (Session.IsServer)
                {
                    if (!PlayerFactionSync.PeerMayClaim(peer, d.SenderFactionId))
                    {
                        RimLog.Error(Prefix + " designation REJECTED: peer claims faction=" + d.SenderFactionId +
                                     " tile=" + d.TileId + " def=" + d.DefName + " kind=" + d.Kind);
                        return;
                    }
                    // 主机先看这条命令是不是给自己的；不是就转给图主。
                    if (OwnsTile(d.TileId))
                    {
                        Apply(d);
                        return;
                    }
                    // 转发前**盖一个只有主机能盖的章**：图主也是客户端，它没法自己核身份
                    // （上面那段），只能信任"主机已经核过了"。
                    // 盖章放在 Broadcast 之前、且直接改在这条消息上 —— 主机是唯一会走到这里的端，
                    // 不存在"把别人盖的章顶掉"的可能。
                    d.VerifiedByHost = true;
                    d.VerifiedHostFaction = FactionState.LocalFactionId();
                    Session.Net?.Broadcast(NetCodec.Pack(NetCodec.IdDesignationSync, d));
                    RimLog.Message(Prefix + " designation relayed kind=" + d.Kind +
                                   " def=" + d.DefName + " tile=" + d.TileId + " batch=" + d.BatchId +
                                   " from=" + d.SenderFactionId + " stampedBy=" + d.VerifiedHostFaction);
                    return;
                }

                // 走到这里是客户端。星形拓扑下客户端只和主机建了连接（Net\Session.cs:889 就是按
                // "peer == _hostPeer" 认主机的），所以这条包只可能来自主机 —— 再查一遍 PeerMayClaim
                // 只会把每一条转发都拒掉。这里只做两件低代价的事：确认来源就是主机连接；
                // 老版本主机没盖章时留一行 warning（不拒，混版本不能互相打死）。
                if (peer != null && Session.HostPeer != null && !ReferenceEquals(peer, Session.HostPeer))
                {
                    RimLog.Error(Prefix + " designation REJECTED: not from the host tile=" + d.TileId +
                                 " def=" + d.DefName + " kind=" + d.Kind);
                    return;
                }
                if (!d.VerifiedByHost)
                {
                    NoteUnstampedRelay(d);
                }
                if (OwnsTile(d.TileId))
                {
                    Apply(d);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: handle failed: " + e);
            }
        }

        /// <summary>
        /// 收到一条**没有主机盖章**的转发。只可能是老版本主机（新主机在 Broadcast 之前一定会盖，
        /// 见 Handle）。行为上照旧放行 —— 拒掉就等于把"图主是客户端"那条路重新堵死一次；
        /// 但要报出来，否则以后又变成"指令没反应，日志里干干净净"。
        ///
        /// 只报一次：一次框选砍树是两千条，逐条报就是把日志刷成噪声。
        /// </summary>
        private static bool _warnedUnstampedRelay;

        private static void NoteUnstampedRelay(DesignationSyncMessage d)
        {
            try
            {
                if (_warnedUnstampedRelay)
                {
                    return;
                }
                _warnedUnstampedRelay = true;
                RimLog.Warning(Prefix + " designation: relayed without a host stamp (older host?) — accepting " +
                               "anyway tile=" + (d != null ? d.TileId : -1) +
                               " def=" + (d != null ? d.DefName : "?") +
                               " kind=" + (d != null ? d.Kind : "?"));
            }
            catch
            {
            }
        }

        /// <summary>
        /// 这张 tile 的真图在不在我手上。必须是**非镜像**地图 —— 镜像也挂着同一个 tileId，
        /// 一旦把它算成"我的图"，命令就会落回镜像上，等于自己跟自己同步。
        /// </summary>
        private static bool OwnsTile(int tileId)
        {
            try
            {
                if (Current.Game == null || Current.Game.Maps == null || Faction.OfPlayer == null)
                {
                    return false;
                }
                List<Map> maps = Current.Game.Maps;
                for (int i = 0; i < maps.Count; i++)
                {
                    Map m = maps[i];
                    if (m == null || MapMirror.IsMirror(m))
                    {
                        continue;
                    }
                    if (tileId >= 0 && (m.Tile == null || m.Tile.tileId != tileId))
                    {
                        continue;
                    }
                    if (m.ParentFaction != null && m.ParentFaction.loadID == Faction.OfPlayer.loadID)
                    {
                        return true;
                    }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 这张图是不是"我自己的真图"：我在这上面标东西，正在看我这张图的人应该立刻看到。
        /// 必须排除镜像图 —— 镜像图上的标记改动走的是反方向（发回图主执行），不是回显。
        /// </summary>
        internal static bool IsOwnRealMap(Map map)
        {
            try
            {
                if (map == null || MapMirror.IsMirror(map))
                {
                    return false;
                }
                if (Faction.OfPlayer == null || map.ParentFaction == null)
                {
                    return false;
                }
                return map.ParentFaction.loadID == Faction.OfPlayer.loadID;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 图主自己在真图上加/删了一个标记 → 攒进回显桶，正在看这张图的人跟着变。
        ///
        /// 为什么原来没有：补丁只在镜像图上拦，真图上一路 return true 直接放行，
        /// 于是"B 在自己家砍树，A 的镜像图上没有红叉"。这是显示一比一里缺的一大块。
        /// </summary>
        internal static void EchoOwnMark(string kind, Designation des, Map map)
        {
            try
            {
                if (des == null || !IsOwnRealMap(map))
                {
                    return;
                }
                // 记账：这是图主自己下的标记（或者自己撤掉的）。
                // 访问方的人要不要来干这条，就看这个主是谁 —— 用户口径：自己下的自己干。
                // 必须放在"没人看就返回"之前：没人看的时候也要记，否则访客后到就没法判断归属。
                CollabWorkGate.Tag(map, des, kind == "add" && Faction.OfPlayer != null
                                                    ? Faction.OfPlayer.loadID
                                                    : 0);
                if (!MirrorStream.HasViewers(map.Tile.tileId))
                {
                    // 没人在看，攒了也发不出去。观众进图时整张图（含标记）会一起传过去。
                    return;
                }
                DesignationSyncMessage msg = BuildMessage(kind, des, map);
                if (msg == null)
                {
                    return;
                }
                int cellIndex = -1;
                DesignationDef def = DefDatabase<DesignationDef>.GetNamedSilentFail(msg.DefName);
                if (def != null && def.targetType == TargetType.Cell)
                {
                    IntVec3 c = des.target.Cell;
                    if (c.InBounds(map))
                    {
                        cellIndex = map.cellIndices.CellToIndex(c);
                    }
                }
                QueueEcho(msg, kind == "add", cellIndex);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: own mark echo failed: " + e.Message);
            }
        }

        // ---- 图主端：在真图上落地 ---------------------------------------------------

        private static void Apply(DesignationSyncMessage d)
        {
            Map map = FindMap(d.TileId);
            if (map == null)
            {
                RimLog.Warning(Prefix + " designation: no map for tile=" + d.TileId + " kind=" + d.Kind);
                return;
            }
            DesignationDef def = DefDatabase<DesignationDef>.GetNamedSilentFail(d.DefName);
            if (def == null)
            {
                // def 不在 = 两端 Mod 列表不一致。这条消息没法执行，只能报出来。
                RimLog.Warning(Prefix + " designation: unknown def " + d.DefName + " tile=" + d.TileId +
                               " kind=" + d.Kind);
                return;
            }
            DesignationManager dm = map.designationManager;
            if (dm == null)
            {
                RimLog.Warning(Prefix + " designation: no designation manager on tile=" + d.TileId);
                return;
            }

            // 只认 add / remove。echo-* 在这里必须被拒掉：真图上的那条早就落过了，
            // 再落一次就是重复；而且 Kind 判断会把它当成 remove。
            bool add;
            if (d.Kind == "add")
            {
                add = true;
            }
            else if (d.Kind == "remove")
            {
                add = false;
            }
            else
            {
                RimLog.Warning(Prefix + " designation: refusing kind " + d.Kind + " on a real map tile=" +
                               d.TileId);
                return;
            }

            // 目标类型以 def 为准：原版 DesignationDef.targetType 只有 Thing / Cell 两个值，
            // 比"TargetThingId 是不是 0"可靠（格子 0,0 是合法坐标）。
            // 这一段是"把访问方的标记落到我的真图上"。落地过程中会调原版的 AddDesignation /
            // RemoveDesignation，而那两个方法现在也负责"图主自己的标记往外回显"（见下面的
            // Patch_MirrorAddDesignation）。不挂这个开关的话，同一条标记会被回显两次：
            // 一次来自这里，一次来自补丁。真正的回显在 ApplyOnThing / ApplyOnCell 里做，
            // 因为只有那里知道"到底改没改图"（already-present 那条要提前返回、不回显）。
            ApplyingRemote = true;
            try
            {
                if (def.targetType == TargetType.Thing)
                {
                    ApplyOnThing(d, map, dm, def, add);
                }
                else
                {
                    ApplyOnCell(d, dm, def, add);
                }
            }
            finally
            {
                ApplyingRemote = false;
            }
        }

        /// <summary>
        /// 这条标记算谁下的。消息带了发送方派系就用它；老版本对端不带（0）时按图主自己的算 ——
        /// 这是最保守的一档：只会让图主自己的人去干，不会让访问方替图主干活。
        /// </summary>
        private static int SenderOf(DesignationSyncMessage d, Map map)
        {
            try
            {
                if (d != null && d.SenderFactionId > 0)
                {
                    return d.SenderFactionId;
                }
                return map != null && map.ParentFaction != null ? map.ParentFaction.loadID : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static void ApplyOnThing(DesignationSyncMessage d, Map map, DesignationManager dm,
                                        DesignationDef def, bool add)
        {            Thing t = FindThing(map, d.TargetThingId);
            if (t == null || t.Destroyed || !t.Spawned)
            {
                // 树已经被砍了、墙已经拆了、鹿已经跑了：目标消失，消息作废。
                RimLog.Warning(Prefix + " designation: target gone thingId=" + d.TargetThingId +
                               " def=" + def.defName + " tile=" + d.TileId + " kind=" + d.Kind);
                return;
            }
            Designation existing = dm.DesignationOn(t, def);
            if (add)
            {
                if (existing != null)
                {
                    // 已经有人打过同样的标记（双击、重发、广播回显）。再加一份会让图主端多出
                    // 一个永远不被消费的条目，而且框选重叠时会成倍放大。
                    RimLog.Message(Prefix + " designation: already present thingId=" + d.TargetThingId +
                                   " def=" + def.defName + " tile=" + d.TileId);
                    return;
                }
                dm.AddDesignation(new Designation(new LocalTargetInfo(t), def, ColorOf(d.ColorDefName)));
                // 记账：这条标记是访问方下的。图主据此决定"谁的人来干这个活"
                // （自己下的自己干；对方下的要开跨指令协作且不敌对才轮到别人帮）。
                CollabWorkGate.Tag(map, dm.DesignationOn(t, def), SenderOf(d, map));
            }
            else
            {
                if (existing == null)
                {
                    RimLog.Warning(Prefix + " designation: target gone thingId=" + d.TargetThingId +
                                   " def=" + def.defName + " tile=" + d.TileId + " (nothing to remove)");
                    return;
                }
                dm.RemoveDesignation(existing);
                CollabWorkGate.Tag(map, existing, 0);
            }
            // 落到真图上了 —— 现在才回显。上面 already-present / nothing-to-remove 那两条提前
            // return 的路不回显：真图没变，观看端的镜像也不该变。
            // 回显改成攒批（每 120 ms 或满 3000 条发一条 id 69），不再逐条发。
            QueueEcho(d, add, -1);
            RimLog.Message(Prefix + " designation applied tile=" + d.TileId + " def=" + def.defName +
                           " kind=" + d.Kind + " batch=" + d.BatchId + " thingId=" + d.TargetThingId);
        }

        private static void ApplyOnCell(DesignationSyncMessage d, DesignationManager dm,
                                        DesignationDef def, bool add)
        {
            Map map = dm.map;
            IntVec3 cell = new IntVec3(d.CellX, 0, d.CellZ);
            if (!cell.InBounds(map))
            {
                RimLog.Warning(Prefix + " designation: cell out of bounds " + cell + " def=" + def.defName +
                               " tile=" + d.TileId + " kind=" + d.Kind);
                return;
            }
            Designation existing = dm.DesignationAt(cell, def);
            if (add)
            {
                if (existing != null)
                {
                    RimLog.Message(Prefix + " designation: already present cell=" + cell + " def=" +
                                   def.defName + " tile=" + d.TileId);
                    return;
                }
                dm.AddDesignation(new Designation(new LocalTargetInfo(cell), def, ColorOf(d.ColorDefName)));
                CollabWorkGate.Tag(map, dm.DesignationAt(cell, def), SenderOf(d, map));
            }
            else
            {
                if (existing == null)
                {
                    RimLog.Warning(Prefix + " designation: target gone cell=" + cell + " def=" + def.defName +
                                   " tile=" + d.TileId + " (nothing to remove)");
                    return;
                }
                dm.RemoveDesignation(existing);
                CollabWorkGate.Tag(map, existing, 0);
            }
            // 同上：攒批。格子目标走格号（两端的图是同一张读回来的，尺寸一致），
            // 比 x/z 两个 int 省一半字节。
            QueueEcho(d, add, map.cellIndices.CellToIndex(cell));
            RimLog.Message(Prefix + " designation applied tile=" + d.TileId + " def=" + def.defName +
                           " kind=" + d.Kind + " batch=" + d.BatchId + " cell=" + cell);
        }

        /// <summary>
        /// 真图上落地成功之后，把这条标记回显给正在看这张图的人。
        /// 只发"这一次真改动了图"的条目（already-present / nothing-to-remove 那两条提前返回了）。
        /// 包里带的是图主的**原始 id**：观看者的镜像图按地块重编过号，只有它自己知道偏移量，
        /// 换算放在观看端做。目标类型不在这里判断，观看端照旧用 DesignationDef.targetType 分派。
        ///
        /// **已被批量版取代**（QueueEcho 攒批 + FlushEchoBatches，走 id 69）。保留不删的原因：
        /// 老版本的观看端只会认 id 67 的 echo-add / echo-remove，HandleEcho / ApplyEcho 那条路
        /// 也还留着，回退时把两处 QueueEcho 换回这个调用就能逐条发。当前**没有任何调用点**，
        /// 攒批之后图主端不许再走这里 —— 走了就是同一批标记发两遍。
        /// </summary>
        private static void EchoToViewers(DesignationSyncMessage d, bool add)
        {
            try
            {
                if (d == null)
                {
                    return;
                }
                // 没人在看这张图就连序列化都不做：一次两千格的框选，两千次 JSON 打包不能白花。
                if (!MirrorStream.HasViewers(d.TileId))
                {
                    return;
                }
                DesignationSyncMessage echo = new DesignationSyncMessage
                {
                    // 用 echo-* 而不是 add/remove：否则观看端收到会当成一条新命令再发回图主，来回打。
                    Kind = add ? "echo-add" : "echo-remove",
                    DefName = d.DefName,
                    TileId = d.TileId,
                    TargetThingId = d.TargetThingId,
                    CellX = d.CellX,
                    CellZ = d.CellZ,
                    ColorDefName = d.ColorDefName,
                    BatchId = d.BatchId,
                };
                MirrorStream.SendDesignationEchoToViewers(echo);
                if (_lastEchoSentBatch != d.BatchId)
                {
                    _lastEchoSentBatch = d.BatchId;
                    RimLog.Message(Prefix + " designation echo sent batch=" + d.BatchId + " kind=" +
                                   echo.Kind + " def=" + echo.DefName + " tile=" + echo.TileId);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: echo send failed: " + e);
            }
        }

        // ---- 图主端：攒批与发送 ---------------------------------------------------------

        /// <summary>
        /// 真图上落地成功之后，把这一条攒进待发桶（这是逐条 EchoToViewers 的替代品）。
        /// cellIndex &gt;= 0 表示目标是格子（用 CellToIndex 算出的格号），否则目标是东西、用原始 thingID。
        ///
        /// 为什么先判 HasViewers：没人在看这张图的话，攒下来也发不出去。一次两千格的框选
        /// 白占十几 KB 内存、再白序列化一次，没有任何意义。观众中途进来看的情况不用在这补 ——
        /// 他进图时整张图（含标记）会一起传过去。
        /// </summary>
        private static void QueueEcho(DesignationSyncMessage d, bool add, int cellIndex)
        {
            try
            {
                if (d == null || d.TileId < 0 || string.IsNullOrEmpty(d.DefName))
                {
                    return;
                }
                if (!MirrorStream.HasViewers(d.TileId))
                {
                    return;
                }
                EchoKey key = new EchoKey(d.TileId, add, d.DefName, d.ColorDefName);
                EchoBucket b;
                if (!EchoBuckets.TryGetValue(key, out b))
                {
                    _echoBucketSeq++;
                    if (_echoBucketSeq <= 0)
                    {
                        _echoBucketSeq = 1;
                    }
                    b = new EchoBucket
                    {
                        TileId = d.TileId,
                        Add = add,
                        DefName = d.DefName,
                        ColorDefName = d.ColorDefName,
                        Seq = _echoBucketSeq,
                    };
                    EchoBuckets[key] = b;
                }
                if (cellIndex >= 0)
                {
                    b.CellIndices.Add(cellIndex);
                }
                else
                {
                    b.ThingIds.Add(d.TargetThingId);
                }
                _echoPendingEntries++;

                // 满 3000 条立刻发：3000 个 int 的 JSON 约 18 KB，还在安全范围内；
                // 再多攒就是在赌链路的分片，不值得。
                // 满的时候整轮全发（而不是只发这一个桶）：这样发出顺序仍然是建桶顺序，
                // 不会出现"后来的 remove 抢在前面的 add 之前出去"。
                if (b.Count >= MaxEntriesPerBatch)
                {
                    FlushEchoNow("full");
                    return;
                }
                if (_echoPendingEntries >= MaxPendingEntries)
                {
                    FlushEchoNow("pending cap");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: echo queue failed: " + e);
            }
        }

        /// <summary>
        /// 每帧被 MirrorStream.Tick 调一次（Root_Play.Update 的 poll 补丁里），到 120 ms 就发一批。
        /// 放在那个 Tick 的**"我一块地都没在看"早退之前**：那个早退管的是观看方（我去看谁的图），
        /// 而回显是图主自己的事（谁在看我的图），图主通常一块别人的地都不看，放后面就永远不发。
        /// </summary>
        internal static void FlushEchoBatches()
        {
            try
            {
                // 2026-12-09：区域(79) / 清单(80) / 禁用允许(81) / 门(82) / 计划(83) 五条链的攒批
                // 也挂在这里发 —— 它们和标记回显一样是"界面动作攒 120 ms 再走一条包"，
                // 需要同一个每帧入口。MapStateSync.Tick 在三个待发表都空的时候只做三次
                // Dictionary.Count 判断就返回，等于零开销。
                // 官方接线是 Bootstrap 的 Tick（见交付），这里留一份兜底：漏了那行也不会整条链哑掉。
                MapStateSync.Tick();

                if (EchoBuckets.Count == 0)
                {
                    return;
                }
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (now - _lastEchoFlushMs < EchoBatchEveryMs)
                {
                    return;
                }
                _lastEchoFlushMs = now;
                FlushEchoNow("interval");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: echo flush failed: " + e);
            }
        }

        /// <summary>
        /// 把当前所有待发桶一条条发出去。先拷贝键再发：发的过程里不许再动字典。
        /// 发之前按建桶顺序排一次：同一棵树 120 ms 内先 add 后 remove 会分成两个桶，
        /// 顺序反了观看端就永久多一个标记（要等整图重传才会消）。桶只有几个，排序不值一提。
        /// </summary>
        private static void FlushEchoNow(string why)
        {
            try
            {
                if (EchoBuckets.Count == 0)
                {
                    return;
                }
                EchoFlushKeys.Clear();
                EchoFlushKeys.AddRange(EchoBuckets.Keys);
                EchoFlushKeys.Sort(CompareBucketOrder);
                _lastEchoFlushMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                for (int i = 0; i < EchoFlushKeys.Count; i++)
                {
                    DetachAndSend(EchoFlushKeys[i], why);
                }
                EchoFlushKeys.Clear();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: echo flush-all failed: " + e);
            }
        }

        private static int CompareBucketOrder(EchoKey a, EchoKey b)
        {
            EchoBucket ba;
            EchoBucket bb;
            int sa = EchoBuckets.TryGetValue(a, out ba) ? ba.Seq : int.MaxValue;
            int sb = EchoBuckets.TryGetValue(b, out bb) ? bb.Seq : int.MaxValue;
            return sa.CompareTo(sb);
        }

        /// <summary>把桶从字典上摘下来再发。摘和发之间不再有别的动作，计数不会和桶对不上。</summary>
        private static void DetachAndSend(EchoKey key, string why)
        {
            try
            {
                EchoBucket b;
                if (!EchoBuckets.TryGetValue(key, out b))
                {
                    return;
                }
                EchoBuckets.Remove(key);
                _echoPendingEntries -= b.Count;
                if (_echoPendingEntries < 0)
                {
                    _echoPendingEntries = 0;
                }
                SendBucket(b, why);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: echo detach failed: " + e);
            }
        }

        private static void SendBucket(EchoBucket b, string why)
        {
            try
            {
                if (b == null || b.Count == 0)
                {
                    return;
                }
                // 观众在这 120 ms 里走光了。这不是错误：他重新进图时整张图连标记一起重传。
                if (!MirrorStream.HasViewers(b.TileId))
                {
                    _echoBatchDropped++;
                    if (_echoBatchDropped % 100 == 1)
                    {
                        RimLog.Warning(Prefix + " designation echo batch dropped (no viewers left): total=" +
                                       _echoBatchDropped + " tile=" + b.TileId + " kind=" +
                                       (b.Add ? "add" : "remove") + " def=" + b.DefName + " entries=" + b.Count);
                    }
                    return;
                }
                // 空数组传 null：Messages.cs 的序列化开了 WhenWritingNull，省掉 "[]" 这几个字节。
                DesignationBatch batch = new DesignationBatch
                {
                    Kind = b.Add ? "add" : "remove",
                    DefName = b.DefName,
                    TileId = b.TileId,
                    ThingIds = b.ThingIds.Count > 0 ? b.ThingIds.ToArray() : null,
                    CellIndices = b.CellIndices.Count > 0 ? b.CellIndices.ToArray() : null,
                    ColorDefName = b.ColorDefName,
                    BatchId = NextEchoBatchId(),
                };
                MirrorStream.SendDesignationBatchToViewers(batch);

                // 一条批一行日志。逐条打就是两千次 File.AppendAllText，那正是这次要消掉的开销。
                RimLog.Message(Prefix + " designation echo batch sent id=" + batch.BatchId +
                               " tile=" + b.TileId + " kind=" + batch.Kind + " def=" + b.DefName +
                               " things=" + b.ThingIds.Count + " cells=" + b.CellIndices.Count +
                               " why=" + why);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: echo bucket send failed: " + e);
            }
        }

        /// <summary>
        /// 批自己的序号。不复用 NextBatchId（那个是按 frame 归的入站批次号）：回显这一批跨了几十帧，
        /// 用入站号会让观看端把好几批的日志认成同一批。
        /// </summary>
        private static int NextEchoBatchId()
        {
            _echoBatchSeq++;
            if (_echoBatchSeq <= 0)
            {
                _echoBatchSeq = 1;
            }
            return _echoBatchSeq;
        }

        // ---- 观看端：在自己的镜像图上落回显 ---------------------------------------------
        //
        // 这一段和上面的 Apply 是镜像关系：Apply 只碰真图（FindMap 明确跳过镜像），
        // 这里只碰镜像图（MirrorStream.MirrorMapAt 明确要求 IsMirror）。两条路不许交叉，
        // 否则同一条标记会在一个进程里落两遍，或者在对端的真图上被重复执行。

        /// <summary>
        /// 收到回显。主机先转发再考虑自己：图主是客户端时它只发得到主机，主机必须按观看名单
        /// 转给其他人；而 RelayToViewers 会跳过本机，所以主机自己也在看这张图的话要在这里补落一份。
        /// </summary>
        private static void HandleEcho(NetPeer peer, DesignationSyncMessage d)
        {
            try
            {
                if (Session.IsServer)
                {
                    MirrorStream.RelayDesignationEcho(d, peer);
                }
                ApplyEcho(d);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: echo handle failed: " + e);
            }
        }

        /// <summary>把一条 echo 落到本端的镜像图上。找不到镜像图就丢掉（回显晚到是常态，不是错误）。</summary>
        private static void ApplyEcho(DesignationSyncMessage d)
        {
            try
            {
                if (d == null || d.TileId < 0 || !IsEchoKind(d.Kind))
                {
                    return;
                }
                Map map = MirrorStream.MirrorMapAt(d.TileId);
                if (map == null)
                {
                    // 我这端没有这张镜像图：还没收到，或者已经撤图了。丢掉即可 —— 重新拉图时
                    // 整张图（含标记）会一起过来，不需要在这里补。
                    // 注意这条在"主机只是转发方"时几乎每条都会走到（主机没有那张镜像图），
                    // 所以不能逐条 warning —— 一次两千格的框选就是两千行日志。
                    EchoDropped("no mirror", d);
                    return;
                }
                if (OwnsTile(d.TileId))
                {
                    // 兜底。echo 不该出现在这张图的真图持有者那里；真出现了也绝不能落 ——
                    // 真图上那条早就落过了，再落一次就是重复（remove 还会把别人的标记删掉）。
                    EchoDropped("this end owns the real map", d);
                    return;
                }
                DesignationDef def = DefDatabase<DesignationDef>.GetNamedSilentFail(d.DefName);
                if (def == null)
                {
                    RimLog.Warning(Prefix + " designation echo: unknown def " + d.DefName +
                                   " tile=" + d.TileId + " (mod lists differ)");
                    return;
                }
                DesignationManager dm = map.designationManager;
                if (dm == null)
                {
                    RimLog.Warning(Prefix + " designation echo: no designation manager on mirror tile=" + d.TileId);
                    return;
                }
                // 镜像图上的东西是重编过号的（原始 + offset），回显带的是原始号，在这里加。
                int offset = MapMirror.OffsetOf(map);
                bool add = d.Kind == "echo-add";
                if (_lastEchoRecvBatch != d.BatchId)
                {
                    _lastEchoRecvBatch = d.BatchId;
                    RimLog.Message(Prefix + " designation echo recv batch=" + d.BatchId + " kind=" + d.Kind +
                                   " def=" + d.DefName + " tile=" + d.TileId + " offset=" + offset);
                }
                if (def.targetType == TargetType.Thing)
                {
                    ApplyEchoOnThing(d, map, dm, def, offset, add);
                }
                else
                {
                    ApplyEchoOnCell(d, map, dm, def, add);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: echo apply failed: " + e);
            }
        }

        /// <summary>
        /// 回显被丢掉时的日志。逐条打会刷爆（主机转发时会一条一条走到"没有镜像图"这条路），
        /// 所以只计数，每 200 条报一行（第 1 条也报，便于排查"一条都没落"）。
        /// </summary>
        private static void EchoDropped(string why, DesignationSyncMessage d)
        {
            try
            {
                _echoDropped++;
                if (_echoDropped % 200 != 1)
                {
                    return;
                }
                RimLog.Warning(Prefix + " designation echo dropped (" + why + "): total=" + _echoDropped +
                               " tile=" + (d != null ? d.TileId : -1) + " kind=" +
                               (d != null ? d.Kind : "?") + " def=" + (d != null ? d.DefName : "?"));
            }
            catch
            {
            }
        }

        // ---- 观看端：收一批（id 69）-----------------------------------------------------
        //
        // 和上面逐条 HandleEcho 是同一件事，只是把"一条一个"换成"一条一批"。落点必须是**镜像图**，
        // 并且整批都在 ApplyingEcho 抑制下执行 —— 这批里的每一条都是"图主那边已经落过了，
        // 我只是照着画"，一条都不许再往图主发，否则两边会对着打。

        /// <summary>
        /// 收到一批回显。主机先转发再考虑自己：图主是客户端时这批只到得了主机，
        /// 主机必须按观看名单转给其他人；RelayToViewers 会跳过本机，所以主机自己也在看这张图
        /// 的话要在这里补落一份。
        /// </summary>
        internal static void HandleBatch(NetPeer peer, DesignationBatch b)
        {
            try
            {
                if (b == null || b.TileId < 0 || string.IsNullOrEmpty(b.DefName))
                {
                    return;
                }
                // 先验再转：主机会照原样转给下一个人，坏包转出去就变成三个人的问题。
                if (b.Kind != "add" && b.Kind != "remove")
                {
                    RimLog.Warning(Prefix + " designation batch: refusing kind " + b.Kind +
                                   " tile=" + b.TileId + " def=" + b.DefName);
                    return;
                }
                if (Session.IsServer)
                {
                    MirrorStream.RelayDesignationBatch(b, peer);
                }
                ApplyBatchEcho(b);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: batch handle failed: " + e);
            }
        }

        private static void ApplyBatchEcho(DesignationBatch b)
        {
            try
            {
                int total = (b.ThingIds != null ? b.ThingIds.Length : 0) +
                            (b.CellIndices != null ? b.CellIndices.Length : 0);
                if (total == 0)
                {
                    return;
                }
                Map map = MirrorStream.MirrorMapAt(b.TileId);
                if (map == null)
                {
                    // 我这端没有这张镜像图：还没收到，或者已经撤图了。整批丢掉即可 ——
                    // 重新拉图时整张图（含标记）会一起过来，不需要在这里补。
                    BatchDropped("no mirror", b, total);
                    return;
                }
                if (OwnsTile(b.TileId))
                {
                    // 兜底。批不该出现在这张图的真图持有者那里；真出现了也绝不能落 ——
                    // 真图上那些标记早就落过了，再落一次就是重复（remove 还会把别人的标记删掉）。
                    BatchDropped("this end owns the real map", b, total);
                    return;
                }
                DesignationDef def = DefDatabase<DesignationDef>.GetNamedSilentFail(b.DefName);
                if (def == null)
                {
                    RimLog.Warning(Prefix + " designation batch: unknown def " + b.DefName +
                                   " tile=" + b.TileId + " (mod lists differ)");
                    return;
                }
                DesignationManager dm = map.designationManager;
                if (dm == null)
                {
                    RimLog.Warning(Prefix + " designation batch: no designation manager on mirror tile=" +
                                   b.TileId);
                    return;
                }

                // 镜像图上的东西是重编过号的（原始 + offset），批里带的是图主的原始号，在这里加。
                int offset = MapMirror.OffsetOf(map);
                bool add = b.Kind == "add";
                int applied = 0;
                int missing = 0;
                int skipped = 0;

                // 整批只开一次抑制开关，try/finally 还原成进入前的值（照 PawnOrder 那边同一个坑的写法）：
                // 开关留在开着的状态比丢一批严重得多 —— 那之后镜像上所有标记都会直接本地生效、
                // 再也不发给图主。
                bool prevEcho = ApplyingEcho;
                ApplyingEcho = true;
                try
                {
                    if (def.targetType == TargetType.Thing)
                    {
                        if (b.ThingIds == null)
                        {
                            RimLog.Warning(Prefix + " designation batch: thing def " + def.defName +
                                           " without ThingIds tile=" + b.TileId);
                            return;
                        }
                        for (int i = 0; i < b.ThingIds.Length; i++)
                        {
                            int originalId = b.ThingIds[i];
                            if (originalId == 0)
                            {
                                missing++;
                                continue;
                            }
                            Thing t = FindThing(map, originalId + offset);
                            if (t == null || t.Destroyed || !t.Spawned)
                            {
                                // 镜像图还是旧照片（树已经被砍、墙已经拆），或者这张图正在传。
                                // 丢掉这一条：下次整图重传会把真实状态一起带过来。**不逐条报错**，
                                // 一次框选两千格就是两千行日志。
                                missing++;
                                continue;
                            }
                            Designation existing = dm.DesignationOn(t, def);
                            if (add)
                            {
                                if (existing != null)
                                {
                                    skipped++;
                                    continue;
                                }
                                // 单条失败只计数：整批不为一条坏数据陪葬，也不刷屏。
                                try
                                {
                                    dm.AddDesignation(new Designation(new LocalTargetInfo(t), def,
                                                                     ColorOf(b.ColorDefName)));
                                    applied++;
                                }
                                catch
                                {
                                    skipped++;
                                }
                            }
                            else
                            {
                                if (existing == null)
                                {
                                    missing++;
                                    continue;
                                }
                                try
                                {
                                    dm.RemoveDesignation(existing);
                                    applied++;
                                }
                                catch
                                {
                                    skipped++;
                                }
                            }
                        }
                    }
                    else
                    {
                        if (b.CellIndices == null)
                        {
                            RimLog.Warning(Prefix + " designation batch: cell def " + def.defName +
                                           " without CellIndices tile=" + b.TileId);
                            return;
                        }
                        for (int i = 0; i < b.CellIndices.Length; i++)
                        {
                            int ind = b.CellIndices[i];
                            // Contains 先挡一次：IndexToCell 对越界下标不抛，只会算出一个假格子，
                            // 那种格子再往下走就会把标记落到图上不该落的角落。
                            if (!map.cellIndices.Contains(ind))
                            {
                                missing++;
                                continue;
                            }
                            IntVec3 cell = map.cellIndices.IndexToCell(ind);
                            // 两端地图尺寸应当一样（镜像就是同一张图存档读回来的），仍然再验一次。
                            if (!cell.InBounds(map))
                            {
                                missing++;
                                continue;
                            }
                            Designation existing = dm.DesignationAt(cell, def);
                            if (add)
                            {
                                if (existing != null)
                                {
                                    skipped++;
                                    continue;
                                }
                                try
                                {
                                    dm.AddDesignation(new Designation(new LocalTargetInfo(cell), def,
                                                                     ColorOf(b.ColorDefName)));
                                    applied++;
                                }
                                catch
                                {
                                    skipped++;
                                }
                            }
                            else
                            {
                                if (existing == null)
                                {
                                    missing++;
                                    continue;
                                }
                                try
                                {
                                    dm.RemoveDesignation(existing);
                                    applied++;
                                }
                                catch
                                {
                                    skipped++;
                                }
                            }
                        }
                    }
                }
                finally
                {
                    ApplyingEcho = prevEcho;
                }

                _batchSeen += total;
                _batchApplied += applied;
                _batchMissing += missing;
                _batchSkipped += skipped;
                // 一批一行。逐条打日志就是两千次 File.AppendAllText，那正是这次改动要消掉的开销。
                RimLog.Message(Prefix + " designation batch applied id=" + b.BatchId + " tile=" + b.TileId +
                               " kind=" + b.Kind + " def=" + b.DefName + " total=" + total +
                               " applied=" + applied + " missing=" + missing + " skipped=" + skipped +
                               " offset=" + offset + " (running seen=" + _batchSeen +
                               " applied=" + _batchApplied + " missing=" + _batchMissing +
                               " skipped=" + _batchSkipped + ")");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation: batch apply failed: " + e);
            }
        }

        /// <summary>
        /// 整批落不下时的计数日志。主机只是转发方时几乎每批都会走到"没有镜像图"这条路，
        /// 所以不能每批一行 —— 每 100 批报一行（第 1 批也报，便于排查"一批都没落"）。
        /// </summary>
        private static void BatchDropped(string why, DesignationBatch b, int total)
        {
            try
            {
                _batchDropped++;
                if (_batchDropped % 100 != 1)
                {
                    return;
                }
                RimLog.Warning(Prefix + " designation batch dropped (" + why + "): total=" + _batchDropped +
                               " tile=" + (b != null ? b.TileId : -1) + " kind=" +
                               (b != null ? b.Kind : "?") + " def=" + (b != null ? b.DefName : "?") +
                               " entries=" + total);
            }
            catch
            {
            }
        }

        private static void ApplyEchoOnThing(DesignationSyncMessage d, Map map, DesignationManager dm,
                                            DesignationDef def, int offset, bool add)
        {
            try
            {
                if (d.TargetThingId == 0)
                {
                    RimLog.Warning(Prefix + " designation echo: thing designation without an id def=" +
                                   def.defName + " tile=" + d.TileId);
                    return;
                }
                int localId = d.TargetThingId + offset;
                Thing t = FindThing(map, localId);
                if (t == null || t.Destroyed || !t.Spawned)
                {
                    // 镜像图还是旧照片（树已经被砍掉、墙已经拆掉），或者这张图正在传。
                    // 丢掉这一条：下次整图重传会把真实状态一起带过来。
                    CountEcho(false, true);
                    return;
                }
                Designation existing = dm.DesignationOn(t, def);
                if (add)
                {
                    if (existing != null)
                    {
                        // 重复回显 / 两个人同时框选同一棵树。再加一份只会多出一个永远没人消费的条目。
                        CountEcho(false, false);
                        return;
                    }
                    EchoAdd(dm, new LocalTargetInfo(t), def, ColorOf(d.ColorDefName));
                }
                else
                {
                    if (existing == null)
                    {
                        CountEcho(false, true);
                        return;
                    }
                    EchoRemove(dm, existing);
                }
                CountEcho(true, false);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation echo: thing apply failed id=" + d.TargetThingId +
                             " tile=" + d.TileId + ": " + e);
            }
        }

        private static void ApplyEchoOnCell(DesignationSyncMessage d, Map map, DesignationManager dm,
                                           DesignationDef def, bool add)
        {
            try
            {
                IntVec3 cell = new IntVec3(d.CellX, 0, d.CellZ);
                if (!cell.InBounds(map))
                {
                    CountEcho(false, true);
                    return;
                }
                Designation existing = dm.DesignationAt(cell, def);
                if (add)
                {
                    if (existing != null)
                    {
                        CountEcho(false, false);
                        return;
                    }
                    EchoAdd(dm, new LocalTargetInfo(cell), def, ColorOf(d.ColorDefName));
                }
                else
                {
                    if (existing == null)
                    {
                        CountEcho(false, true);
                        return;
                    }
                    EchoRemove(dm, existing);
                }
                CountEcho(true, false);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation echo: cell apply failed cell=" + d.CellX + "," + d.CellZ +
                             " tile=" + d.TileId + ": " + e);
            }
        }

        /// <summary>
        /// 在"这是回显"的开关下加标记：拦截器认这个开关，直接放行本地执行，不再往图主发。
        /// 开关用 try/finally 还原成进入前的值，异常也不会把它留在开着的状态。
        /// </summary>
        private static void EchoAdd(DesignationManager dm, LocalTargetInfo target, DesignationDef def,
                                    ColorDef colorDef)
        {
            bool prev = ApplyingEcho;
            ApplyingEcho = true;
            try
            {
                dm.AddDesignation(new Designation(target, def, colorDef));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation echo: local add failed def=" + def.defName + ": " + e);
            }
            finally
            {
                ApplyingEcho = prev;
            }
        }

        /// <summary>同上，删标记。</summary>
        private static void EchoRemove(DesignationManager dm, Designation des)
        {
            bool prev = ApplyingEcho;
            ApplyingEcho = true;
            try
            {
                dm.RemoveDesignation(des);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation echo: local remove failed: " + e);
            }
            finally
            {
                ApplyingEcho = prev;
            }
        }

        /// <summary>
        /// 回显落地的计数。一次框选两千格就是两千条，逐条写日志（每条一次 File.AppendAllText）
        /// 会在帧里卡住，所以每 200 条打一行汇总，和图主端"每批一行"的规矩一致。
        /// </summary>
        private static void CountEcho(bool applied, bool missing)
        {
            try
            {
                _echoSeen++;
                if (applied)
                {
                    _echoApplied++;
                }
                else if (missing)
                {
                    _echoMissing++;
                }
                else
                {
                    _echoSkipped++;
                }
                if (_echoSeen % 200 != 0)
                {
                    return;
                }
                RimLog.Message(Prefix + " designation echo applied locally: seen=" + _echoSeen +
                               " applied=" + _echoApplied + " missing=" + _echoMissing +
                               " skipped=" + _echoSkipped);
            }
            catch
            {
                // 计数和日志不许影响落地。
            }
        }

        private static Map FindMap(int tileId)
        {
            if (Current.Game == null || Current.Game.Maps == null)
            {
                return null;
            }
            List<Map> maps = Current.Game.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                Map m = maps[i];
                if (m == null || MapMirror.IsMirror(m))
                {
                    continue;
                }
                if (tileId < 0 || (m.Tile != null && m.Tile.tileId == tileId))
                {
                    return m;
                }
            }
            return null;
        }

        private static Thing FindThing(Map map, int thingId)
        {
            if (map == null || map.listerThings == null || thingId == 0)
            {
                return null;
            }
            List<Thing> things = map.listerThings.AllThings;
            for (int i = 0; i < things.Count; i++)
            {
                Thing t = things[i];
                if (t != null && t.thingIDNumber == thingId)
                {
                    return t;
                }
            }
            return null;
        }
    }

    // ---- 拦截点 ---------------------------------------------------------------------
    // 镜像图上打的任何标记都不许落地：能翻成消息的翻成消息，翻不了的也不许留 —— 留一个本地
    // 标记比丢一条消息更糟，因为它会一直挂在那儿，图和界面对不上，还没人知道它没同步。

    /// <summary>加标记：砍树、挖矿、狩猎、收获、拆除、种植、禁止通行最后都从这里过。</summary>
    [HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.AddDesignation))]
    public static class Patch_MirrorAddDesignation
    {
        static bool Prefix(DesignationManager __instance, Designation newDes)
        {
            try
            {
                // 这条是图主回显过来的（DesignationSync.ApplyEcho 正在落），放行本地执行，
                // 绝不能再发回图主 —— 那就会两边来回打。判定必须在 IsMirror 之前：
                // 开关开着时这一段**只可能**来自回声路径。
                if (DesignationSync.ApplyingEcho)
                {
                    return true;
                }
                if (newDes == null)
                {
                    return true;
                }
                // DesignationManager.map 是 public readonly 字段（ilspycmd 实测），
                // 不用反射，也不用绕 __instance.GetType()。
                Map map = __instance != null ? __instance.map : null;
                if (map == null)
                {
                    return true;
                }
                if (!MapMirror.IsMirror(map))
                {
                    // 图主自己在真图上打的标记。以前这里直接放行、什么都不发，
                    // 结果"B 在自己家砍树，A 的镜像图上永远没有红叉"。
                    // 本地照常执行（return true），只是顺手回显一份给正在看这张图的人。
                    // ApplyingRemote 时不能回显：那是"替访问方落地"，回显由 ApplyOnThing 自己做，
                    // 否则同一条标记会发两遍。
                    if (!DesignationSync.ApplyingRemote)
                    {
                        DesignationSync.EchoOwnMark("add", newDes, map);
                    }
                    return true;
                }
                DesignationSyncMessage msg = DesignationSync.BuildMessage("add", newDes, map);
                if (msg == null)
                {
                    // 翻不出 def / 目标无效：原版自己也会拒，让它按原样走，至少行为一致。
                    return true;
                }
                DesignationSync.Send(msg);
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror designation add intercept failed: " + e);
                return true;
            }
        }
    }

    /// <summary>删标记：右键取消、工具反选、清空区域全走这里。</summary>
    [HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.RemoveDesignation))]
    public static class Patch_MirrorRemoveDesignation
    {
        static bool Prefix(DesignationManager __instance, Designation des)
        {
            try
            {
                // 同上：回显在本地删标记时放行，否则会把"按图主的样子删掉"变成一条新的删除命令发回去。
                if (DesignationSync.ApplyingEcho)
                {
                    return true;
                }
                if (des == null)
                {
                    return true;
                }
                Map map = __instance != null ? __instance.map : null;
                if (map == null)
                {
                    return true;
                }
                if (!MapMirror.IsMirror(map))
                {
                    // 同 add：树砍完了、墙拆完了、右键取消；真图上少了一个标记，
                    // 正在看这张图的人也应该少一个。本地照常执行。
                    if (!DesignationSync.ApplyingRemote)
                    {
                        DesignationSync.EchoOwnMark("remove", des, map);
                    }
                    return true;
                }
                DesignationSyncMessage msg = DesignationSync.BuildMessage("remove", des, map);
                if (msg == null)
                {
                    return true;
                }
                DesignationSync.Send(msg);
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror designation remove intercept failed: " + e);
                return true;
            }
        }
    }
}
