using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 「在别人地图上下命令」的公共地基：区域(79) / 清单(80) / 禁用允许(81) / 门保持开启(82) / 计划(83)
    /// 五条链共用这一段。
    ///
    /// 五条链的形状完全一样，所以这里只写一遍：
    ///
    ///   1. **只在图主端落地**。判据就一句：`MapTransfer.ColonyAt(tile) != null`
    ///      —— 那个方法明说了"never returns a mirror"（MapTransfer.cs:216-253），
    ///      所以拿到的图一定是真图。镜像端只画，不落地。
    ///   2. **主机核身份 + 盖章转发，客户端认章不认表**。已知坑（第三次踩在 2026-12-09 00:02，
    ///      DesignationSync）：<see cref="PlayerFactionSync.PeerMayClaim"/> 查的是
    ///      「连接→派系」表，而那张表只在主机端被填。客户端拿它去核，恒为 false，
    ///      于是"图主是客户端"时，主机转过去的每一条都在入口被拒。
    ///      这里把校验写在 <see cref="Route"/> 里一处，五条链全部继承这个口径：
    ///        · 主机：PeerMayClaim 核 → 自己就是图主就地执行 → 不是就盖章 + 转发；
    ///        · 客户端：只认"来自主机连接" + 认章（老主机没盖章时放行并报一次 warning）。
    ///   3. **回显**：图主真落地之后，回同一号一条 Phase=="echo"，由主机按观看名单转发，
    ///      观看端把它落到镜像图上。这样发起方看到的永远是"图主真的做了什么"。
    ///   4. **防环**：落地这一段里的原版调用会再触发我们自己的钩子，
    ///      所以两边各有一个闸 —— <see cref="ApplyingRemote"/>（图主替访问方执行）与
    ///      <see cref="ApplyingEcho"/>（观看端照图主的样子画）。写法照 CollabWorkGate
    ///      与 DesignationSync 的既有规矩：进来置 true，出去还原成**进入前的值**，不硬写 false。
    /// </summary>
    internal static class MapStateSync
    {
        internal const string Prefix = "[PeaceOrWar]";

        /// <summary>回显用的 Phase 值。请求一律是空串。</summary>
        internal const string PhaseEcho = "echo";

        // ---- 两个闸 -------------------------------------------------------------------
        //
        // 为什么必须是两个而不是一个：它们是两件不同的事。
        //   · ApplyingEcho  = 我是观看端，我正在把图主的回显画到我的镜像图上（不要再发给图主）；
        //   · ApplyingRemote = 我是图主，我正在替访问方落地（不要当成"我自己操作了"再回显一遍）。
        // 合成一个的话，图主在替别人落地时会把回显也吃掉 —— 发起方就永远看不到自己那条生效。

        /// <summary>观看端：正在把图主的回显落到镜像图上。这一段里所有拦截器一律放行本地执行、不发包。</summary>
        [ThreadStatic] internal static bool ApplyingEcho;

        /// <summary>图主端：正在替访问方落地。这一段里的原版调用不算图主自己的操作，不许回显。</summary>
        [ThreadStatic] internal static bool ApplyingRemote;

        internal static bool IsEcho(string phase)
        {
            return string.Equals(phase, PhaseEcho, StringComparison.Ordinal);
        }

        internal static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        // ---- 地图定位 -----------------------------------------------------------------

        /// <summary>
        /// 这块地的**真图**在不在我手上。ColonyAt 明确跳过镜像（MapTransfer.cs:242），
        /// 所以它返回非 null 就等于"我是图主"。
        /// </summary>
        internal static Map OwnedMap(int tileId)
        {
            try
            {
                return MapTransfer.ColonyAt(tileId);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>我这端这张地对应的**镜像**图（没有就 null）。绝不返回真图。</summary>
        internal static Map MirrorMap(int tileId)
        {
            try
            {
                return MirrorStream.MirrorMapAt(tileId);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>我自己的真图（非镜像、ParentFaction 是玩家）。给"自己操作了要回显"那一半用。</summary>
        internal static bool IsOwnRealMap(Map map)
        {
            try
            {
                // Map.Tile 是 PlanetTile（readonly struct，RimWorld.Planet\PlanetTile.cs:6），
                // 和 null 比会走 boxing 的引用比较、永远为 false（CS8073 的老坑，本文件里已全改）。
                // 真正的"没有地块"= tileId < 0（PlanetTile.Valid 就是这个判据，:30）。
                if (map == null || MapMirror.IsMirror(map) || map.Tile.tileId < 0)
                {
                    return false;
                }
                Faction me = Faction.OfPlayer;
                return me != null && map.ParentFaction != null && map.ParentFaction.loadID == me.loadID;
            }
            catch
            {
                return false;
            }
        }

        // ---- 东西的号：镜像端重编过（原始 + offset），上链一律用原始号 -------------------

        internal static int ToWireThingId(Thing t, Map map)
        {
            if (t == null)
            {
                return 0;
            }
            if (map == null)
            {
                return t.thingIDNumber;
            }
            int offset = MapMirror.OffsetOf(map);
            return offset > 0 && t.thingIDNumber >= offset ? t.thingIDNumber - offset : t.thingIDNumber;
        }

        internal static Thing ThingByWireId(Map map, int wireId)
        {
            if (map == null || map.listerThings == null || wireId == 0)
            {
                return null;
            }
            int offset = MapMirror.OffsetOf(map);
            int localId = offset > 0 ? wireId + offset : wireId;
            List<Thing> all = map.listerThings.AllThings;
            for (int i = 0; i < all.Count; i++)
            {
                Thing t = all[i];
                if (t != null && t.thingIDNumber == localId)
                {
                    return t;
                }
            }
            return null;
        }

        // ---- 收发主干 -----------------------------------------------------------------

        /// <summary>
        /// 一条命令的完整路由。五条链共用。调用点在 Session 的分发里（收到包）和各自的钩子里（自己是主机）。
        ///
        /// ownedMapOf：给我这块地的真图，不是图主就返回 null（一般就是 OwnedMap）。
        /// applyOnOwner：在图主的真图上落地。
        /// applyOnMirror：在观看方的镜像图上落回显。
        /// </summary>
        internal static void Route<T>(NetPeer peer, byte id, T msg,
                                      Func<T, Map> ownedMapOf,
                                      Action<T> applyOnOwner,
                                      Action<T> applyOnMirror)
            where T : class, ITileCommand
        {
            try
            {
                if (msg == null || id == 0)
                {
                    return;
                }
                // 回显走独立分支，**必须排在一切身份校验之前**：它不是命令，是"图主已经这么做了"的
                // 事实陈述。对它做 PeerMayClaim 等于要求图主先证明自己是自己（主机转发时 peer 是
                // 图主那条连接，而图主的派系在主机端是登记过的，但这一路本来就不需要校验）。
                if (IsEcho(msg.Phase))
                {
                    HandleEcho(peer, id, msg, applyOnMirror);
                    return;
                }

                if (Session.IsServer)
                {
                    // 主机是唯一能核身份的一端。peer == null 表示"这条是我自己发起的"（本机自己也
                    // 可能是发起方：主机在别人的镜像图上下命令时走这条路），那种情况没有"自称"，
                    // PeerMayClaim 的既有语义就是放行（见 DesignationSync.Send → Handle(null, d)）。
                    if (peer != null && !PlayerFactionSync.PeerMayClaim(peer, msg.SenderFactionId))
                    {
                        RimLog.Error(Prefix + " map state REJECTED id=" + id + " peer claims faction=" +
                                     msg.SenderFactionId + " tile=" + msg.TileId);
                        return;
                    }
                    if (ownedMapOf(msg) != null)
                    {
                        applyOnOwner(msg);
                        return;
                    }
                    // 不是我的图：盖章转发。章只盖一次（主机是唯一会走到这里的端）。
                    msg.VerifiedByHost = true;
                    msg.VerifiedHostFaction = FactionState.LocalFactionId();
                    byte[] packet = NetCodec.Pack(id, msg);
                    if (Session.Net != null)
                    {
                        Session.Net.Broadcast(packet);
                    }
                    RimLog.Message(Prefix + " map state relayed id=" + id + " tile=" + msg.TileId +
                                   " from=" + msg.SenderFactionId + " stampedBy=" + msg.VerifiedHostFaction);
                    return;
                }

                // 走到这里是客户端。星形拓扑下客户端只和主机建了连接，所以这条包只可能来自主机。
                // 再查一遍 PeerMayClaim 只会把每一条转发都拒掉（那张表在客户端是空的）。
                if (peer != null && Session.HostPeer != null && !ReferenceEquals(peer, Session.HostPeer))
                {
                    RimLog.Error(Prefix + " map state REJECTED id=" + id + " tile=" + msg.TileId +
                                 " (not from the host)");
                    return;
                }
                if (!msg.VerifiedByHost)
                {
                    NoteUnstampedRelay(id, msg);
                }
                if (ownedMapOf(msg) != null)
                {
                    applyOnOwner(msg);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map state route failed id=" + id + ": " + e);
            }
        }

        /// <summary>
        /// 老版本主机没盖章。行为上照旧放行（拒掉就等于把"图主是客户端"那条路重新堵死一次），
        /// 但要报出来，否则以后又是"指令没反应、日志里干干净净"。每种消息号只报一次。
        /// </summary>
        private static readonly HashSet<byte> WarnedUnstamped = new HashSet<byte>();

        private static void NoteUnstampedRelay(byte id, ITileCommand msg)
        {
            try
            {
                if (!WarnedUnstamped.Add(id))
                {
                    return;
                }
                RimLog.Warning(Prefix + " map state: id=" + id + " relayed without a host stamp (older host?) " +
                               "— accepting anyway tile=" + (msg != null ? msg.TileId : -1));
            }
            catch
            {
            }
        }

        /// <summary>
        /// 收到一条回显。主机先按观看名单转发，再考虑自己：图主是客户端时它只发得到主机，
        /// 主机必须转给其他在看这张图的人；RelayPayload 会跳过本机，所以主机自己也在看这张图
        /// 的话要在这里补落一份（口径与 DesignationSync.HandleEcho 一致）。
        /// </summary>
        private static void HandleEcho<T>(NetPeer peer, byte id, T msg, Action<T> applyOnMirror)
            where T : class, ITileCommand
        {
            try
            {
                if (Session.IsServer)
                {
                    // RelayPayload：我是主机就按 ViewersByTile 逐个单发（跳过本机），
                    // 我是客户端就交给主机 —— 但这里已经是主机分支了。
                    MirrorStream.RelayPayload(msg.TileId, id, msg, DeliveryMethod.ReliableOrdered);
                }
                if (applyOnMirror != null)
                {
                    applyOnMirror(msg);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map state echo failed id=" + id + ": " + e);
            }
        }

        /// <summary>
        /// 图主端落地成功之后回显。没人在看这张图就连序列化都不做 ——
        /// 观众重新进图时整张图会一起传过去，不需要在这里补。
        /// </summary>
        internal static void SendEcho<T>(byte id, T msg) where T : class, ITileCommand
        {
            try
            {
                if (msg == null || msg.TileId < 0)
                {
                    return;
                }
                if (!MirrorStream.HasViewers(msg.TileId))
                {
                    return;
                }
                msg.Phase = PhaseEcho;
                msg.VerifiedByHost = false;   // 回显不需要章，谁也不许拿它当命令
                MirrorStream.RelayPayload(msg.TileId, id, msg, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map state echo send failed id=" + id + ": " + e);
            }
        }

        /// <summary>图主端：在"替别人执行"的闸下跑一段落地代码。finally 还原成进入前的值。</summary>
        internal static void RunApplyingRemote(Action body)
        {
            bool prev = ApplyingRemote;
            ApplyingRemote = true;
            try
            {
                body();
            }
            finally
            {
                ApplyingRemote = prev;
            }
        }

        /// <summary>观看端：在"照图主的样子画"的闸下跑一段落地代码。</summary>
        internal static void RunApplyingEcho(Action body)
        {
            bool prev = ApplyingEcho;
            ApplyingEcho = true;
            try
            {
                body();
            }
            finally
            {
                ApplyingEcho = prev;
            }
        }

        /// <summary>
        /// 每帧一次（由 Bootstrap 的 Tick 调）。只有攒批的几条链需要它：
        /// 区域和计划是"拖一次框 = 几千格"，逐格一条会把链路挤满。
        /// 没有待发内容时这里只做一次 Count 判断，等于零开销。
        /// </summary>
        internal static void Tick()
        {
            try
            {
                ZoneSync.FlushIfDue();
                PlanSync.FlushIfDue();
                ForbidSync.FlushIfDue();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map state tick failed: " + e);
            }
        }

        // ---- 注册补丁 ----------------------------------------------------------------
        //
        // 只有"门"需要在这里手工注册：它的目标类型要枚举（见 RegisterDoorHooks）。
        // 其余钩子都写成带 [HarmonyPatch] 的类，由 Bootstrap.PatchEveryClass 自动挂上
        // （Bootstrap.cs:128-159 只处理带该特性的类，逐类失败不影响别的类）。
        //   · 禁用/允许 → ForbidHooks（CompForbiddable.Forbidden 的 setter）
        //   · 区域      → ZoneSync.cs 末尾那四个 Patch_*
        //   · 清单      → BillSync.cs 末尾那三个 Patch_*
        //   · 计划      → PlanSync.cs 末尾那三个 Patch_*

        internal static void RegisterPatches(Harmony harmony)
        {
            try
            {
                RegisterDoorHooks(harmony);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map state: door hook failed: " + e);
            }
        }

        /// <summary>
        /// 门「保持开启」：holdOpenInt 是个 protected 字段，唯一的写入点是
        /// Building_Door.GetGizmos() 里那个 Command_Toggle 的 toggleAction（Building_Door.cs:583-593），
        /// 它是个 lambda，没名字可挂。所以挂 GetGizmos：枚举到的开关一律包一层，
        /// "动作前 HoldOpen 是多少、动作后是多少"，变了才同步。
        ///
        /// 为什么要枚举子类：Harmony 挂的是方法体。某个 mod 门如果自己 override 了 GetGizmos
        /// 又不调 base，挂基类就漏了。这里照 CollabWorkGate.RegisterPatches 的做法逐类挂。
        /// </summary>
        private static void RegisterDoorHooks(Harmony harmony)
        {
            int patched = 0;
            int failed = 0;
            foreach (Type type in AccessTools.AllTypes())
            {
                if (type == null || type.IsAbstract || !typeof(Building_Door).IsAssignableFrom(type))
                {
                    continue;
                }
                try
                {
                    MethodInfo mi = AccessTools.DeclaredMethod(type, "GetGizmos");
                    if (mi == null)
                    {
                        continue;
                    }
                    harmony.Patch(mi, postfix: new HarmonyMethod(typeof(DoorHoldHooks), "Postfix_GetGizmos"));
                    patched++;
                }
                catch (Exception e)
                {
                    failed++;
                    RimLog.Warning(Prefix + " map state: door " + type.Name + ".GetGizmos not patched: " +
                                   e.Message);
                }
            }
            RimLog.Message(Prefix + " map state: door gizmo hooks patched=" + patched + " failed=" + failed);
        }
    }

    // ---- 3. 禁用 / 允许（forbid）-----------------------------------------------------
    //
    // 最简单的一样，先做完。覆盖：单个物品、框选一批（框选在原版就是逐格 → 逐件调
    // Designator_Forbid.DesignateThing → SetForbidden，见 Designator_Forbid.cs:38-63）。
    //
    // 落地：图主端对每个原始 thingID 找东西，找到就 comp.Forbidden = value。
    // 找不到（东西被搬走了 / 用掉了 / 镜像还是旧照片）就丢掉这一条并计数 —— 一帧里
    // 一次框选可能有几百件，逐条 warning 会把日志刷爆。

    internal static class ForbidSync
    {
        private const string Prefix = MapStateSync.Prefix;

        // 攒批：一次框选几百件，120 ms 或超过 800 件就发一条。
        private const int FlushEveryMs = 120;
        private const int MaxPerBatch = 800;

        private sealed class Bucket
        {
            public int TileId;
            public bool Forbid;

            /// <summary>true = 图主发给观看方的回显；false = 观看方发给图主的请求。</summary>
            public bool Echo;

            public int Seq;
            public readonly List<int> ThingIds = new List<int>();
        }

        private static readonly Dictionary<string, Bucket> Buckets = new Dictionary<string, Bucket>();
        private static readonly List<string> FlushKeys = new List<string>();
        private static long _lastFlushMs;
        private static int _bucketSeq;
        private static int _batchSeq;
        private static int _sent;
        private static int _applied;
        private static int _missing;

        /// <summary>拦截器用：镜像图上的禁用/允许 → 攒进批，等 FlushIfDue 发出去。</summary>
        internal static void Queue(Map map, Thing t, bool forbid, bool echo)
        {
            try
            {
                if (map == null || t == null || map.Tile.tileId < 0)
                {
                    return;
                }
                int wireId = MapStateSync.ToWireThingId(t, map);
                if (wireId <= 0)
                {
                    return;
                }
                string key = map.Tile.tileId + "|" + (forbid ? "F" : "U") + "|" + (echo ? "E" : "Q");
                Bucket b;
                if (!Buckets.TryGetValue(key, out b))
                {
                    _bucketSeq++;
                    if (_bucketSeq <= 0)
                    {
                        _bucketSeq = 1;
                    }
                    b = new Bucket
                    {
                        TileId = map.Tile.tileId,
                        Forbid = forbid,
                        Echo = echo,
                        Seq = _bucketSeq,
                    };
                    Buckets[key] = b;
                }
                b.ThingIds.Add(wireId);
                if (b.ThingIds.Count >= MaxPerBatch)
                {
                    FlushAll("full");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " forbid: queue failed: " + e);
            }
        }

        internal static void FlushIfDue()
        {
            try
            {
                if (Buckets.Count == 0)
                {
                    return;
                }
                long now = MapStateSync.NowMs();
                if (now - _lastFlushMs < FlushEveryMs)
                {
                    return;
                }
                _lastFlushMs = now;
                FlushAll("interval");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " forbid: flush failed: " + e);
            }
        }

        private static void FlushAll(string why)
        {
            if (Buckets.Count == 0)
            {
                return;
            }
            FlushKeys.Clear();
            FlushKeys.AddRange(Buckets.Keys);
            FlushKeys.Sort(CompareSeq);
            _lastFlushMs = MapStateSync.NowMs();
            for (int i = 0; i < FlushKeys.Count; i++)
            {
                Bucket b;
                if (!Buckets.TryGetValue(FlushKeys[i], out b))
                {
                    continue;
                }
                Buckets.Remove(FlushKeys[i]);
                SendBucket(b, why);
            }
            FlushKeys.Clear();
        }

        private static int CompareSeq(string a, string b)
        {
            Bucket ba;
            Bucket bb;
            int sa = Buckets.TryGetValue(a, out ba) ? ba.Seq : int.MaxValue;
            int sb = Buckets.TryGetValue(b, out bb) ? bb.Seq : int.MaxValue;
            return sa.CompareTo(sb);
        }

        private static void SendBucket(Bucket b, string why)
        {
            try
            {
                if (b == null || b.ThingIds.Count == 0)
                {
                    return;
                }
                ForbidSyncMessage m = new ForbidSyncMessage
                {
                    Kind = b.Forbid ? "forbid" : "unforbid",
                    TileId = b.TileId,
                    ThingIds = b.ThingIds.ToArray(),
                    SenderFactionId = FactionState.LocalFactionId(),
                    BatchId = NextBatchId(),
                };
                if (Session.IsServer)
                {
                    if (b.Echo)
                    {
                        MapStateSync.SendEcho(NetCodec.IdForbidSync, m);
                    }
                    else
                    {
                        // 主机自己也可能是发起方（它在别人的镜像图上点）。走同一条 Handle，不绕网络。
                        Handle(null, m);
                    }
                }
                else if (b.Echo)
                {
                    MapStateSync.SendEcho(NetCodec.IdForbidSync, m);
                }
                else if (Session.IsClient && Session.HandshakeOk)
                {
                    Session.SendToHost(NetCodec.IdForbidSync, m);
                }
                else
                {
                    RimLog.Warning(Prefix + " forbid: no link, batch dropped tile=" + b.TileId +
                                   " kind=" + m.Kind + " things=" + b.ThingIds.Count);
                    return;
                }
                _sent += b.ThingIds.Count;
                RimLog.Message(Prefix + " forbid batch sent id=" + m.BatchId + " tile=" + b.TileId +
                               " kind=" + m.Kind + " dir=" + (b.Echo ? "echo" : "request") +
                               " things=" + b.ThingIds.Count +
                               " why=" + why + " (running sent=" + _sent + ")");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " forbid: send failed: " + e);
            }
        }

        private static int NextBatchId()
        {
            _batchSeq++;
            if (_batchSeq <= 0)
            {
                _batchSeq = 1;
            }
            return _batchSeq;
        }

        internal static void Handle(NetPeer peer, ForbidSyncMessage m)
        {
            MapStateSync.Route(peer, NetCodec.IdForbidSync, m,
                               x => MapStateSync.OwnedMap(x.TileId),
                               ApplyOnOwner, ApplyOnMirror);
        }

        private static void ApplyOnOwner(ForbidSyncMessage m)
        {
            Map map = MapStateSync.OwnedMap(m.TileId);
            if (map == null || m.ThingIds == null || m.ThingIds.Length == 0)
            {
                return;
            }
            bool value = m.Kind == "forbid";
            int applied = 0;
            int missing = 0;
            MapStateSync.RunApplyingRemote(delegate
            {
                for (int i = 0; i < m.ThingIds.Length; i++)
                {
                    Thing t = MapStateSync.ThingByWireId(map, m.ThingIds[i]);
                    CompForbiddable comp = t != null ? t.TryGetComp<CompForbiddable>() : null;
                    if (comp == null)
                    {
                        missing++;
                        continue;
                    }
                    try
                    {
                        comp.Forbidden = value;
                        applied++;
                    }
                    catch
                    {
                        missing++;
                    }
                }
            });
            _applied += applied;
            _missing += missing;
            RimLog.Message(Prefix + " forbid applied tile=" + m.TileId + " kind=" + m.Kind +
                           " total=" + m.ThingIds.Length + " applied=" + applied + " missing=" + missing +
                           " batch=" + m.BatchId + " (running applied=" + _applied +
                           " missing=" + _missing + ")");
            if (applied > 0)
            {
                MapStateSync.SendEcho(NetCodec.IdForbidSync, Clone(m));
            }
        }

        private static void ApplyOnMirror(ForbidSyncMessage m)
        {
            Map mirror = MapStateSync.MirrorMap(m.TileId);
            if (mirror == null)
            {
                return; // 我这端没有这张镜像图，丢掉即可：重新拉图时会整张重传
            }
            if (MapStateSync.OwnedMap(m.TileId) != null)
            {
                return; // 兜底：真图上那条早就落过了，再落一次是重复
            }
            if (m.ThingIds == null)
            {
                return;
            }
            bool value = m.Kind == "forbid";
            int applied = 0;
            MapStateSync.RunApplyingEcho(delegate
            {
                for (int i = 0; i < m.ThingIds.Length; i++)
                {
                    Thing t = MapStateSync.ThingByWireId(mirror, m.ThingIds[i]);
                    CompForbiddable comp = t != null ? t.TryGetComp<CompForbiddable>() : null;
                    if (comp == null)
                    {
                        continue;
                    }
                    try
                    {
                        comp.Forbidden = value;
                        applied++;
                    }
                    catch
                    {
                    }
                }
            });
            RimLog.Message(Prefix + " forbid echo applied locally tile=" + m.TileId + " kind=" + m.Kind +
                           " total=" + m.ThingIds.Length + " applied=" + applied + " batch=" + m.BatchId);
        }

        /// <summary>回显要改 Phase，不能改到正在处理的这条上（同一条消息主机还会继续用）。</summary>
        private static ForbidSyncMessage Clone(ForbidSyncMessage m)
        {
            return new ForbidSyncMessage
            {
                Kind = m.Kind,
                TileId = m.TileId,
                ThingIds = m.ThingIds,
                SenderFactionId = m.SenderFactionId,
                BatchId = m.BatchId,
            };
        }
    }

    /// <summary>
    /// CompForbiddable.Forbidden 的 setter 钩子。前后比一次值：没变就什么都不做。
    ///
    /// 为什么挂这个属性而不是挂 Designator_Forbid：gizmo 上的"允许/禁止"开关
    /// （CompForbiddable.cs:128-142）、右键菜单、原版设计工具（Designator_Forbid.cs:60-63 与
    /// Designator_Unforbid.cs:60-63）最后全都落到 `comp.Forbidden = value`，这是唯一必经之路。
    /// 属性写在别的类里、setter 是 public，但为了不依赖"属性名拼写"这种事，用 TargetMethod 显式取。
    /// </summary>
    [HarmonyPatch]
    public static class ForbidHooks
    {
        // 这个类有一对补丁方法**必须**叫 Prefix / Postfix（Harmony 按名字找）。
        // 于是本类里不能再有名叫 Prefix 的字段/常量（CS0102），也**绝不能**裸写 `Prefix + ...` ——
        // 那会把方法组当成值（CS8974，编译期不报错、运行期得到 null，日志前缀静默变空）。
        // 所以这里另起一个 LogPrefix 常量，所有日志走它。
        private const string LogPrefix = MapStateSync.Prefix;

        [ThreadStatic] private static CompForbiddable _prevTarget;
        [ThreadStatic] private static bool _prevValue;

        static MethodBase TargetMethod()
        {
            MethodInfo setter = AccessTools.PropertySetter(typeof(CompForbiddable),
                                                           nameof(CompForbiddable.Forbidden));
            if (setter == null)
            {
                RimLog.Error(LogPrefix +
                             " map state: CompForbiddable.Forbidden setter not found — forbid sync off");
            }
            return setter;
        }

        public static bool Prefix(CompForbiddable __instance)
        {
            try
            {
                _prevTarget = __instance;
                _prevValue = __instance != null && __instance.Forbidden;
            }
            catch
            {
                _prevTarget = null;
            }
            return true;
        }

        public static void Postfix(CompForbiddable __instance)
        {
            try
            {
                if (__instance == null || !ReferenceEquals(__instance, _prevTarget))
                {
                    return;
                }
                _prevTarget = null;
                bool now = __instance.Forbidden;
                if (now == _prevValue)
                {
                    return; // setter 自己会在值没变时提前返回，这里对应"什么都没发生"
                }
                // 落地引起的改动不许再发一轮：图主替别人执行 / 观看端照图主画。
                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return;
                }
                Thing parent = __instance.parent;
                if (parent == null)
                {
                    return;
                }
                Map map = parent.Map;
                if (map == null || map.Tile.tileId < 0)
                {
                    return; // 在背包里、在世界地图上：没有"这张图的主人"可同步
                }
                if (MapMirror.IsMirror(map))
                {
                    ForbidSync.Queue(map, parent, now, false);
                    return;
                }
                // 图主自己在真图上点了禁用：正在看这张图的人也应该看到。没人在看就什么都不做。
                if (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId))
                {
                    return;
                }
                // 回显也攒批：一次"允许全部"能框住上百件，逐件一条就是上百个小包。
                ForbidSync.Queue(map, parent, now, true);
            }
            catch (Exception e)
            {
                RimLog.Error(LogPrefix + " forbid hook failed: " + e);
            }
        }
    }

    // ---- 4. 门「保持开启」-----------------------------------------------------------

    internal static class DoorHoldSync
    {
        private const string Prefix = MapStateSync.Prefix;

        private static FieldInfo _holdOpenField;
        private static bool _holdOpenFieldTried;
        private static int _sent;
        private static int _applied;
        private static int _missing;

        /// <summary>
        /// holdOpenInt 是 Building_Door 上的 protected 字段（Building_Door.cs:15）。
        /// 从 typeof(Building_Door) 往上按 DeclaredOnly 找：字段声明在基类，用基类的 FieldInfo
        /// 去 SetValue 派生实例是合法的。
        /// </summary>
        private static FieldInfo HoldOpenField()
        {
            if (!_holdOpenFieldTried)
            {
                _holdOpenFieldTried = true;
                for (Type t = typeof(Building_Door); t != null && _holdOpenField == null; t = t.BaseType)
                {
                    _holdOpenField = t.GetField("holdOpenInt",
                                                BindingFlags.Instance | BindingFlags.Public |
                                                BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                }
                if (_holdOpenField == null)
                {
                    RimLog.Error(Prefix + " door hold: holdOpenInt field not found — door sync off");
                }
            }
            return _holdOpenField;
        }

        internal static bool TryGetHoldOpen(Building_Door door, out bool value)
        {
            value = false;
            FieldInfo f = HoldOpenField();
            if (door == null || f == null)
            {
                return false;
            }
            try
            {
                object raw = f.GetValue(door);
                value = raw is bool && (bool)raw;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TrySetHoldOpen(Building_Door door, bool value)
        {
            FieldInfo f = HoldOpenField();
            if (door == null || f == null)
            {
                return false;
            }
            try
            {
                f.SetValue(door, value);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " door hold: set failed: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// gizmo 包了一层之后被点：动作前后比一次 HoldOpen。变了才同步。
        /// 这一条同时覆盖"镜像图上点"和"图主在自己图上点（要回显）"两个方向。
        /// </summary>
        internal static void OnToggled(Building_Door door, bool before)
        {
            try
            {
                if (door == null)
                {
                    return;
                }
                bool now;
                if (!TryGetHoldOpen(door, out now) || now == before)
                {
                    return;
                }
                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return;
                }
                Map map = door.Map;
                if (map == null || map.Tile.tileId < 0)
                {
                    return;
                }
                DoorHoldMessage m = new DoorHoldMessage
                {
                    Kind = "set",
                    TileId = map.Tile.tileId,
                    ThingId = MapStateSync.ToWireThingId(door, map),
                    HoldOpen = now,
                    SenderFactionId = FactionState.LocalFactionId(),
                };
                if (MapMirror.IsMirror(map))
                {
                    if (Session.IsServer)
                    {
                        Handle(null, m);
                    }
                    else if (Session.IsClient && Session.HandshakeOk)
                    {
                        Session.SendToHost(NetCodec.IdDoorHold, m);
                    }
                    else
                    {
                        RimLog.Warning(Prefix + " door hold: no link, change not sent tile=" + m.TileId +
                                       " thingId=" + m.ThingId + " hold=" + now);
                        return;
                    }
                    _sent++;
                    RimLog.Message(Prefix + " door hold sent tile=" + m.TileId + " thingId=" + m.ThingId +
                                   " hold=" + now);
                    return;
                }
                if (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId))
                {
                    return;
                }
                MapStateSync.SendEcho(NetCodec.IdDoorHold, m);
                RimLog.Message(Prefix + " door hold echo tile=" + m.TileId + " thingId=" + m.ThingId +
                               " hold=" + now);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " door hold toggle failed: " + e);
            }
        }

        internal static void Handle(NetPeer peer, DoorHoldMessage m)
        {
            MapStateSync.Route(peer, NetCodec.IdDoorHold, m,
                               x => MapStateSync.OwnedMap(x.TileId),
                               ApplyOnOwner, ApplyOnMirror);
        }

        private static void ApplyOnOwner(DoorHoldMessage m)
        {
            Map map = MapStateSync.OwnedMap(m.TileId);
            Building_Door door = map != null ? MapStateSync.ThingByWireId(map, m.ThingId) as Building_Door : null;
            if (door == null)
            {
                _missing++;
                RimLog.Warning(Prefix + " door hold: no door thingId=" + m.ThingId + " tile=" + m.TileId +
                               " (running missing=" + _missing + ")");
                return;
            }
            bool prev = false;
            TryGetHoldOpen(door, out prev);
            MapStateSync.RunApplyingRemote(delegate { TrySetHoldOpen(door, m.HoldOpen); });
            _applied++;
            RimLog.Message(Prefix + " door hold applied tile=" + m.TileId + " thingId=" + m.ThingId +
                           " hold=" + m.HoldOpen + " was=" + prev + " (running applied=" + _applied + ")");
            MapStateSync.SendEcho(NetCodec.IdDoorHold, new DoorHoldMessage
            {
                Kind = m.Kind,
                TileId = m.TileId,
                ThingId = m.ThingId,
                HoldOpen = m.HoldOpen,
                SenderFactionId = m.SenderFactionId,
            });
        }

        private static void ApplyOnMirror(DoorHoldMessage m)
        {
            Map mirror = MapStateSync.MirrorMap(m.TileId);
            if (mirror == null || MapStateSync.OwnedMap(m.TileId) != null)
            {
                return;
            }
            Building_Door door = MapStateSync.ThingByWireId(mirror, m.ThingId) as Building_Door;
            if (door == null)
            {
                return; // 镜像还是旧照片，丢掉；整图重传会带上真值
            }
            MapStateSync.RunApplyingEcho(delegate { TrySetHoldOpen(door, m.HoldOpen); });
            RimLog.Message(Prefix + " door hold echo applied tile=" + m.TileId + " thingId=" + m.ThingId +
                           " hold=" + m.HoldOpen);
        }
    }

    /// <summary>
    /// 门 gizmo 的包装。挂的是 GetGizmos 本身（它返回一个迭代器对象，这里把结果再包一层），
    /// 枚举时给每个 Command_Toggle 的 toggleAction 套一层"动作后比一次 HoldOpen"。
    ///
    /// 为什么不直接挂 toggleAction：它是 GetGizmos 里现场 new 出来的 lambda
    /// （Building_Door.cs:589-592），没有名字、每次都是新实例，没有可挂的目标。
    /// 为什么可以就地改：那个 Command_Toggle 也是每次枚举时新建的（同一个 GetGizmos 迭代器
    /// 只被枚举一次），改它不会污染别的门。
    /// </summary>
    internal static class DoorHoldHooks
    {
        public static void Postfix_GetGizmos(Building_Door __instance, ref IEnumerable<Gizmo> __result)
        {
            try
            {
                if (__instance == null || __result == null)
                {
                    return;
                }
                __result = Wrap(__instance, __result);
            }
            catch (Exception e)
            {
                RimLog.Warning(MapStateSync.Prefix + " door hold: gizmo wrap failed: " + e.Message);
            }
        }

        private static IEnumerable<Gizmo> Wrap(Building_Door door, IEnumerable<Gizmo> source)
        {
            foreach (Gizmo gizmo in source)
            {
                Command_Toggle toggle = gizmo as Command_Toggle;
                if (toggle != null && toggle.toggleAction != null)
                {
                    Action original = toggle.toggleAction;
                    toggle.toggleAction = delegate
                    {
                        bool before;
                        DoorHoldSync.TryGetHoldOpen(door, out before);
                        original();
                        DoorHoldSync.OnToggled(door, before);
                    };
                }
                yield return gizmo;
            }
        }
    }
}
