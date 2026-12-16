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
    /// 区域（Zone）同步：新建 / 扩格 / 删格 / 删整个区 / 区域类型 / 区域颜色 /
    /// 种植区种什么 + 允许播种 + 允许砍伐 / 储存区筛选（允许物品清单 / 优先级 /
    /// 耐久区间 / 品质区间 / 特殊过滤）。
    ///
    /// 原版入口（已核实）：
    ///   · 新建 + 扩格：RimWorld\Designator_ZoneAdd.cs:147-187 —— 没有已选中的区时
    ///     `SelectedZone = MakeNewZone(); Map.zoneManager.RegisterZone(SelectedZone);
    ///      SelectedZone.AddCell(unsetCells[0]);`，之后每个格子都是 `SelectedZone.AddCell(...)`。
    ///   · 删格 / 删整个区：RimWorld\Designator_ZoneDelete.cs:42-60 逐格 `zone.RemoveCell(c)`，
    ///     区空了以后 Verse\Zone.cs:248-251 自己 `Deregister()` → ZoneManager.DeregisterZone（:58）。
    ///     所以"删整个区"不是一次调用，而是"删到空"，只挂 RemoveCell 就全覆盖，不用单独发明一条。
    ///   · 区域类型：具体子类（Zone_Growing / Zone_Stockpile / Zone_Fishing / mod 的任意 Zone 子类）。
    ///   · 种植区种什么：RimWorld\Zone_Growing.cs:208-216（GetPlantDefToGrow / SetPlantDefToGrow）。
    ///   · 储存区筛选 / 优先级：RimWorld\Zone_Stockpile.cs:121-127 Notify_SettingsChanged
    ///     （StorageSettings.filter / Priority 改动后原版自己会调它，见 StorageSettings.cs:84-95）。
    ///
    /// **为什么不用 Zone.ID 当键**：Zone.ID 是 `Find.UniqueIDsManager.GetNextZoneID()`
    /// （Verse\Zone.cs:192）在**各自存档**里自增出来的号。镜像是另一份存档读出来的，
    /// 两端的计数器毫无关系；新建一个区，两端各拿到一个号，对不上。
    /// 所以定位用「锚点格 + 类型 + 标签」，两者都失效时这一批丢掉（会漂的那一档，见下面 ResolveZone）。
    /// </summary>
    internal static class ZoneSync
    {
        private const string Prefix = MapStateSync.Prefix;

        // 拖一次框就是几百上千格。攒批：120 ms 一次，或单桶满 1500 格立刻发。
        private const int FlushEveryMs = 120;
        private const int MaxCellsPerBucket = 1500;

        private sealed class Bucket
        {
            public int TileId;
            public bool Add;
            public string ZoneType;
            public string Label;
            public int Anchor;
            public int Seq;

            /// <summary>
            /// true = 这条是图主往观看方发的回显（Phase="echo"），false = 观看方往图主发的请求。
            /// 两种方向共用一套攒批：图主自己拖一个 200 格的区，逐格回显就是 200 条小包。
            /// </summary>
            public bool Echo;

            public readonly List<int> Cells = new List<int>();
        }

        private static readonly Dictionary<string, Bucket> Buckets = new Dictionary<string, Bucket>();
        private static readonly List<string> FlushKeys = new List<string>();
        private static long _lastFlushMs;
        private static int _bucketSeq;
        private static int _batchSeq;
        private static int _sentCells;
        private static int _appliedCells;
        private static int _missingCells;
        private static int _zoneCreated;

        // ---- 颜色 / 允许播种 / 允许砍伐 / 储存区高级筛选：状态快照 ----------------------
        //
        // 为什么这三样不再"挂一个写入函数"（2026-12-09 补齐）：
        //   · Zone_Growing.allowSow / allowCut 唯一的写入点是 GetGizmos 里那两个 lambda
        //     （Zone_Growing.cs:178-200；IL 里是 '<GetGizmos>b__19_1' / '<GetGizmos>b__19_3'），
        //     照"门保持开启"那样包 gizmo 能覆盖"点按钮"这一条路；
        //   · 但 Verse.Zone.color 在 1.7 里**没有任何 UI 写它**：整份 Assembly-CSharp 的 IL 里，
        //     写 Verse.Zone::color（stfld）只有三处 —— Zone 的两个构造函数（字段初值 Color.white
        //     和 color = NextZoneColor），以及星球层 MoveableStockpile / MoveableGrowZone
        //     .TryCreateStockpile 还原区时从星球对象拷贝那一次。包 gizmo 一条也收不到 ——
        //     那三样就统一改成"状态快照比对"：
        //     **值是唯一的收敛点**，谁写的都能收（原版 gizmo、mod 的对话框、dev 工具）。
        //     每 SweepEveryMs 扫一遍，值真的变了才发一条 config；开销是"区数 × 常数"。
        // ThingFilter 的三项（耐久区间 / 品质区间 / 特殊过滤）有公开 setter 和现成回调，
        // 仍然走既有的 Notify_SettingsChanged 钩子（改一次发一次），扫描只是兜底。
        private const int SweepEveryMs = 250;

        /// <summary>
        /// 同一个区两条 config 之间的最小间隔。原版拖耐久/品质滑块时**每帧**都在写值
        /// （ThingFilterUI.cs:91-111 每帧 filter.AllowedHitPointsPercents = range），
        /// 不压一下就是一次拖动六十条包。压的方式是"这条先不发，状态表不更新"，
        /// 所以被压掉的那次改动不会丢，下一次扫描会带着最后那个值发出去。
        /// </summary>
        private const int ConfigCoalesceMs = 100;

        /// <summary>
        /// 一个区的配置里"便宜就能读到的那几项"。只用来判断"变了没有"，
        /// 真的变了才去 CaptureConfig 拼全量包（那一步要枚举 ThingDef，不能每帧做）。
        /// 注意：这里刻意不收 FilterAllowed（允许物品清单）—— 那条有现成的
        /// ThingFilter 回调，而且枚举代价大。
        /// </summary>
        private struct ZoneState
        {
            public float Red;
            public float Green;
            public float Blue;
            public float Alpha;

            public bool HasGrowing;
            public bool AllowSow;
            public bool AllowCut;

            public bool HasFilter;
            public float HitPointsMin;
            public float HitPointsMax;
            public int QualityMin;
            public int QualityMax;
            public int Priority;
            public int SpecialsCount;
            public int SpecialsHash;

            /// <summary>上一次真的发出去的时刻（ms）。0 = 还没发过。不参与比较。</summary>
            public long SentMs;

            public bool SameAs(ZoneState o)
            {
                if (Red != o.Red || Green != o.Green || Blue != o.Blue || Alpha != o.Alpha)
                {
                    return false;
                }
                if (HasGrowing != o.HasGrowing || AllowSow != o.AllowSow || AllowCut != o.AllowCut)
                {
                    return false;
                }
                if (HasFilter != o.HasFilter)
                {
                    return false;
                }
                if (HitPointsMin != o.HitPointsMin || HitPointsMax != o.HitPointsMax)
                {
                    return false;
                }
                if (QualityMin != o.QualityMin || QualityMax != o.QualityMax)
                {
                    return false;
                }
                if (Priority != o.Priority)
                {
                    return false;
                }
                if (SpecialsCount != o.SpecialsCount || SpecialsHash != o.SpecialsHash)
                {
                    return false;
                }
                return true;
            }
        }

        /// <summary>键 = (地块号, 本端的 Zone.ID)。ID 是各存档自增的，所以只能在本进程内当键用。</summary>
        private static readonly Dictionary<long, ZoneState> States = new Dictionary<long, ZoneState>();
        private static long _lastSweepMs;
        private static int _sweepErrors;

        /// <summary>
        /// 被 ConfigCoalesceMs 压住、还没发出去的那一个区。
        /// 只存"压住的那一次"，不攒历史：扫描来补发时重新读一次现状，发的是最新值。
        /// 为什么要它：允许物品清单（FilterAllowed）刻意不在 ZoneState 里（枚举代价大），
        /// 所以"拖滑块 100 ms 内又点了一个筛选勾"这种改动扫描发现不了，不留待发就丢了。
        /// </summary>
        private sealed class PendingConfig
        {
            public Zone Zone;
            public Map Map;
            public bool Mirror;
        }

        private static readonly Dictionary<long, PendingConfig> Pending = new Dictionary<long, PendingConfig>();
        private static readonly List<long> PendingKeys = new List<long>();

        /// <summary>
        /// Verse.Zone.materialInt（private 字段，Verse\Zone.cs:26）—— 只改 zone.color 不动它，
        /// 地上那条带子还是旧颜色的：Material 是惰性缓存的（Zone.cs:86-94
        /// `if (materialInt == null) materialInt = CreateMaterial();`），原版从来不改颜色，
        /// 所以也没有失效方法。这里只清缓存，颜色本身仍然是公开字段写的，不算反射改值。
        /// 旧的 Material 不用 Destroy：SolidColorMaterials.SimpleSolidColorMaterial 按颜色做静态缓存
        /// （SolidColorMaterials.cs:2-15），丢引用不会泄漏。
        /// </summary>
        private static FieldInfo _zoneMaterialField;
        private static bool _zoneMaterialFieldTried;

        // ---- 发送侧：钩子里把"真改了图"的那一格攒起来 ------------------------------

        private static void Queue(Zone zone, int tileId, bool add, int anchor, IntVec3 cell, Map map,
                                  bool echo)
        {
            try
            {
                if (zone == null || map == null || tileId < 0)
                {
                    return;
                }
                if (!map.cellIndices.Contains(cell))
                {
                    return;
                }
                string type = zone.GetType().Name;
                string label = zone.label ?? "";
                string key = tileId + "|" + (add ? "A" : "R") + "|" + (echo ? "E" : "Q") + "|" +
                             type + "|" + label + "|" + anchor;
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
                        TileId = tileId,
                        Add = add,
                        ZoneType = type,
                        Label = label,
                        Anchor = anchor,
                        Seq = _bucketSeq,
                        Echo = echo,
                    };
                    Buckets[key] = b;
                }
                int index;
                index = map.cellIndices.CellToIndex(cell);
                b.Cells.Add(index);
                if (b.Cells.Count >= MaxCellsPerBucket)
                {
                    FlushAll("full");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " zone: queue failed: " + e);
            }
        }

        internal static void FlushIfDue()
        {
            try
            {
                // 先扫状态（颜色 / 允许播种 / 允许砍伐 / 耐久 / 品质 / 特殊过滤），
                // 再冲格子攒批。扫描自己按 SweepEveryMs 限速，调用频率无所谓。
                SweepZoneStates();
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
                RimLog.Error(Prefix + " zone: flush failed: " + e);
            }
        }

        /// <summary>
        /// 按建桶顺序发：新建区的桶（Anchor = -1）一定先建，所以它一定排在"给它加格子"的桶前面。
        /// 顺序反了观看端会拿不到区、把格子全丢掉。
        /// </summary>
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
                if (b == null || b.Cells.Count == 0)
                {
                    return;
                }
                ZoneSyncMessage m = new ZoneSyncMessage
                {
                    Kind = b.Add ? "add" : "remove",
                    TileId = b.TileId,
                    ZoneType = b.ZoneType,
                    Label = b.Label,
                    Anchor = b.Anchor,
                    Cells = b.Cells.ToArray(),
                    SenderFactionId = FactionState.LocalFactionId(),
                    BatchId = NextBatchId(),
                };
                if (b.Add && b.Anchor < 0)
                {
                    // 新建区那一条顺带把配置带上（储存区筛选 / 种植区作物）：不然对方新建出来的是
                    // 个"什么都没允许"的空壳，要等下一次改配置才对得上。
                    // 区对象只能在发送端本地查（两个方向都查得到：请求方向是本机镜像图，回显方向是真图）。
                    AttachConfigOfNewZone(b, m);
                }
                if (Session.IsServer)
                {
                    if (b.Echo)
                    {
                        MapStateSync.SendEcho(NetCodec.IdZoneSync, m);
                    }
                    else
                    {
                        Handle(null, m);
                    }
                }
                else if (b.Echo)
                {
                    // 图主是客户端：回显只能发给主机，由主机按观看名单转发（SendEcho 内部认得这种身份）。
                    MapStateSync.SendEcho(NetCodec.IdZoneSync, m);
                }
                else if (Session.IsClient && Session.HandshakeOk)
                {
                    Session.SendToHost(NetCodec.IdZoneSync, m);
                }
                else
                {
                    RimLog.Warning(Prefix + " zone: no link, batch dropped tile=" + b.TileId +
                                   " kind=" + m.Kind + " type=" + b.ZoneType + " cells=" + b.Cells.Count);
                    return;
                }
                _sentCells += b.Cells.Count;
                RimLog.Message(Prefix + " zone batch sent id=" + m.BatchId + " tile=" + b.TileId +
                               " kind=" + m.Kind + " dir=" + (b.Echo ? "echo" : "request") +
                               " type=" + b.ZoneType + " label=" + b.Label +
                               " anchor=" + b.Anchor + " cells=" + b.Cells.Count +
                               " why=" + why + " (running cells=" + _sentCells + ")");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " zone: send failed: " + e);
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

        // ---- 钩子入口 ---------------------------------------------------------------

        /// <summary>
        /// 加格成功。anchor 是**改动之前**就在这个区里的一格（-1 = 这是个还没有格子的新区，
        /// 接收端据此新建一个同类型同标签的区）。
        /// </summary>
        internal static void OnCellAdded(Zone zone, IntVec3 cell, int anchor, Map map)
        {
            try
            {
                if (zone == null || map == null || map.Tile.tileId < 0)
                {
                    return;
                }
                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return;
                }
                if (MapMirror.IsMirror(map))
                {
                    Queue(zone, map.Tile.tileId, true, anchor, cell, map, false);
                    return;
                }
                if (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId))
                {
                    return;
                }
                Queue(zone, map.Tile.tileId, true, anchor, cell, map, true);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " zone: add cell hook failed: " + e);
            }
        }

        internal static void OnCellRemoved(Zone zone, IntVec3 cell, int anchor, Map map)
        {
            try
            {
                if (zone == null || map == null || map.Tile.tileId < 0)
                {
                    return;
                }
                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return;
                }
                if (MapMirror.IsMirror(map))
                {
                    Queue(zone, map.Tile.tileId, false, anchor, cell, map, false);
                    return;
                }
                if (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId))
                {
                    return;
                }
                Queue(zone, map.Tile.tileId, false, anchor, cell, map, true);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " zone: remove cell hook failed: " + e);
            }
        }

        /// <summary>
        /// 种植区改了作物 / 储存区改了筛选或优先级：走一次"变了才发"。
        /// 这条是**事件驱动**的那一路（改一次发一次）；颜色 / 允许播种 / 允许砍伐没有可挂的
        /// 写入函数，靠 <see cref="SweepZoneStates"/> 那个 250 ms 的状态扫描兜住，两条路都收敛到
        /// <see cref="SendConfigIfChanged"/>，判重和限速只有一份。
        /// </summary>
        internal static void OnConfigChanged(Zone zone)
        {
            try
            {
                if (zone == null || zone.zoneManager == null)
                {
                    return;
                }
                Map map = zone.zoneManager.map;
                if (map == null || map.Tile.tileId < 0)
                {
                    return;
                }
                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return;
                }
                bool mirror = MapMirror.IsMirror(map);
                if (!mirror && (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId)))
                {
                    return;
                }
                SendConfigIfChanged(zone, map, mirror, true);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " zone: config hook failed: " + e);
            }
        }

        /// <summary>
        /// 值真的变了才发一条 Kind=="config"（全量快照，不是增量）。
        /// 状态表里没有这个区 = 第一次看到（新建出来的镜像区、刚加载的图、刚加进来的观看方），
        /// 只登记不发：这一刻两端谁对谁错还说不清，等下一次真的有人改。
        /// 落地端（<see cref="ApplyConfig"/>）落完会把"本地落成什么样"写回状态表，
        /// 所以"图主落地 → 回显 → 镜像落地 → 镜像又发请求"这条环断在落地那一侧，不靠闸。
        /// fromEvent = 这条是原版自己回调过来的（改一次发一次）：回调已经保证了"真的变了"，
        /// 所以不比状态直接发 —— 允许物品清单（FilterAllowed）刻意不在状态里（枚举代价大），
        /// 靠状态比就永远发现不了"只改了筛选清单"，那是原有的功能，不能被我这次改动弄丢。
        /// </summary>
        private static void SendConfigIfChanged(Zone zone, Map map, bool mirror, bool fromEvent)
        {
            if (zone == null || map == null || map.Tile.tileId < 0)
            {
                return;
            }
            long key = ZoneKey(map, zone);
            ZoneState now = ReadState(zone);
            ZoneState prev;
            bool known = States.TryGetValue(key, out prev);
            if (!known)
            {
                States[key] = now;
                return;
            }
            if (!fromEvent && now.SameAs(prev))
            {
                return;
            }
            long nowMs = MapStateSync.NowMs();
            if (prev.SentMs != 0 && nowMs - prev.SentMs < ConfigCoalesceMs)
            {
                // 拖滑块那种连续改动：先不发。状态表故意不更新，所以改动没丢。
                // 事件路径额外挂一条待发：万一是"快照看不出来的那部分"（筛选清单），
                // 只有这条待发能把它带出去。
                if (fromEvent && !Pending.ContainsKey(key) && Pending.Count < 200)
                {
                    Pending[key] = new PendingConfig { Zone = zone, Map = map, Mirror = mirror };
                }
                return;
            }
            ZoneSyncMessage m = new ZoneSyncMessage
            {
                Kind = "config",
                TileId = map.Tile.tileId,
                ZoneType = zone.GetType().Name,
                Label = zone.label ?? "",
                Anchor = AnchorOf(zone, map),
                SenderFactionId = FactionState.LocalFactionId(),
            };
            CaptureConfig(zone, m);
            if (mirror)
            {
                if (Session.IsServer)
                {
                    Handle(null, m);
                }
                else if (Session.IsClient && Session.HandshakeOk)
                {
                    Session.SendToHost(NetCodec.IdZoneSync, m);
                }
                else
                {
                    RimLog.Warning(Prefix + " zone config: no link, dropped tile=" + m.TileId +
                                   " label=" + m.Label);
                    return;
                }
            }
            else
            {
                MapStateSync.SendEcho(NetCodec.IdZoneSync, m);
            }
            now.SentMs = nowMs;
            States[key] = now;
            Pending.Remove(key);
            RimLog.Message(Prefix + " zone config sent tile=" + m.TileId + " type=" + m.ZoneType +
                           " label=" + m.Label + " dir=" + (mirror ? "request" : "echo") +
                           " color=" + ColorText(m) + " sow=" + m.AllowSow + " cut=" + m.AllowCut +
                           " hp=" + m.HitPointsMin + "~" + m.HitPointsMax +
                           " quality=" + m.QualityMin + "~" + m.QualityMax +
                           " specialsOff=" + (m.SpecialFiltersDisallowed != null
                                             ? m.SpecialFiltersDisallowed.Length.ToString() : "-") +
                           " plant=" + m.PlantDef +
                           " filter=" + (m.FilterAllowed != null ? m.FilterAllowed.Length : -1) +
                           " priority=" + m.Priority);
        }

        private static string ColorText(ZoneSyncMessage m)
        {
            if (m.ColorR < 0f)
            {
                return "-";
            }
            return m.ColorR.ToString("F3") + "," + m.ColorG.ToString("F3") + "," +
                   m.ColorB.ToString("F3") + "," + m.ColorA.ToString("F3");
        }

        /// <summary>本进程内的区标识：(地块号, Zone.ID)。ID 各存档自增，只能在本进程内用。</summary>
        private static long ZoneKey(Map map, Zone zone)
        {
            return ((long)map.Tile.tileId << 32) ^ (uint)zone.ID;
        }

        /// <summary>
        /// 把"这个区现在的样子"读成一份便宜的快照（不枚举 ThingDef）。
        /// 读不出来的部分按"没有这一项"处理：地图或过滤器正在被拆的过程中不出错、也不乱发。
        /// </summary>
        private static ZoneState ReadState(Zone zone)
        {
            ZoneState s = default(ZoneState);
            try
            {
                UnityEngine.Color color = zone.color;
                s.Red = color.r;
                s.Green = color.g;
                s.Blue = color.b;
                s.Alpha = color.a;

                Zone_Growing growing = zone as Zone_Growing;
                if (growing != null)
                {
                    s.HasGrowing = true;
                    s.AllowSow = growing.allowSow;
                    s.AllowCut = growing.allowCut;
                }
                Zone_Stockpile stockpile = zone as Zone_Stockpile;
                if (stockpile != null && stockpile.settings != null && stockpile.settings.filter != null)
                {
                    ThingFilter filter = stockpile.settings.filter;
                    s.HasFilter = true;
                    Verse.FloatRange hitPoints = filter.AllowedHitPointsPercents;
                    s.HitPointsMin = hitPoints.min;
                    s.HitPointsMax = hitPoints.max;
                    QualityRange qualities = filter.AllowedQualityLevels;
                    s.QualityMin = (int)qualities.min;
                    s.QualityMax = (int)qualities.max;
                    s.Priority = (int)stockpile.settings.Priority;
                    int count;
                    int hash;
                    SpecialsFingerprint(filter, out count, out hash);
                    s.SpecialsCount = count;
                    s.SpecialsHash = hash;
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " zone: read state failed: " + e.Message);
            }
            return s;
        }

        /// <summary>
        /// 被关掉的特殊过滤的指纹（数量 + 顺序无关的哈希）。
        /// ThingFilter.disallowedSpecialFilters 是私有的、没有 getter，但 Allows(sf) 是公开的
        /// （ThingFilter.cs:913-916），所以从 DefDatabase 那一侧反推。
        /// </summary>
        private static void SpecialsFingerprint(ThingFilter filter, out int count, out int hash)
        {
            count = 0;
            hash = 0;
            try
            {
                List<SpecialThingFilterDef> all = DefDatabase<SpecialThingFilterDef>.AllDefsListForReading;
                for (int i = 0; i < all.Count; i++)
                {
                    SpecialThingFilterDef sf = all[i];
                    if (sf == null || filter.Allows(sf))
                    {
                        continue;
                    }
                    count++;
                    hash = hash * 31 + sf.shortHash;
                }
            }
            catch
            {
            }
        }

        /// <summary>把被限速压住的那几条补发掉（每条都重新读一次现状，发的是最新值）。</summary>
        private static void FlushPendingConfigs()
        {
            if (Pending.Count == 0)
            {
                return;
            }
            PendingKeys.Clear();
            PendingKeys.AddRange(Pending.Keys);
            List<Map> maps = Find.Maps;
            for (int i = 0; i < PendingKeys.Count; i++)
            {
                PendingConfig p;
                if (!Pending.TryGetValue(PendingKeys[i], out p))
                {
                    continue;
                }
                // 图卸了 / 区没了就别再发：那已经不归我管了。
                if (p == null || p.Zone == null || p.Map == null || p.Zone.zoneManager == null ||
                    p.Zone.zoneManager.map != p.Map || maps == null || !maps.Contains(p.Map))
                {
                    Pending.Remove(PendingKeys[i]);
                    continue;
                }
                try
                {
                    SendConfigIfChanged(p.Zone, p.Map, p.Mirror, true);
                }
                catch (Exception e)
                {
                    Pending.Remove(PendingKeys[i]);
                    _sweepErrors++;
                    if (_sweepErrors <= 3)
                    {
                        RimLog.Warning(Prefix + " zone sweep: pending config failed: " + e.Message);
                    }
                }
            }
            PendingKeys.Clear();
        }

        /// <summary>
        /// 每 SweepEveryMs 扫一遍"我这端该往外发的那些图"上的所有区。
        /// 只做便宜比对（ReadState），真的变了才拼包（CaptureConfig，那一步才枚举 ThingDef）。
        /// </summary>
        private static void SweepZoneStates()
        {
            try
            {
                long nowMs = MapStateSync.NowMs();
                if (nowMs - _lastSweepMs < SweepEveryMs)
                {
                    return;
                }
                _lastSweepMs = nowMs;
                if (MapStateSync.ApplyingRemote || MapStateSync.ApplyingEcho)
                {
                    return;
                }
                FlushPendingConfigs();
                List<Map> maps = Find.Maps;
                if (maps == null || maps.Count == 0)
                {
                    return;
                }
                if (States.Count > 4000)
                {
                    // 区删掉、图卸掉之后条目会留着。键里带 Zone.ID（自增不复用），所以旧条目
                    // 永远不会误命中新；攒到一定量整表丢掉重来，最多丢一次"变了才发"的基线。
                    States.Clear();
                }
                for (int i = 0; i < maps.Count; i++)
                {
                    Map map = maps[i];
                    try
                    {
                        if (map == null || map.zoneManager == null || map.Tile.tileId < 0)
                        {
                            continue;
                        }
                        bool mirror = MapMirror.IsMirror(map);
                        if (!mirror)
                        {
                            if (!MapStateSync.IsOwnRealMap(map) || !MirrorStream.HasViewers(map.Tile.tileId))
                            {
                                continue;
                            }
                        }
                        List<Zone> zones = map.zoneManager.AllZones;
                        if (zones == null)
                        {
                            continue;
                        }
                        for (int j = 0; j < zones.Count; j++)
                        {
                            Zone zone = zones[j];
                            if (zone == null)
                            {
                                continue;
                            }
                            SendConfigIfChanged(zone, map, mirror, false);
                        }
                    }
                    catch (Exception e)
                    {
                        _sweepErrors++;
                        if (_sweepErrors <= 3)
                        {
                            RimLog.Warning(Prefix + " zone sweep tile=" +
                                           (map != null ? map.Tile.tileId : -1) + " failed: " + e.Message);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                _sweepErrors++;
                if (_sweepErrors <= 3)
                {
                    RimLog.Warning(Prefix + " zone sweep failed: " + e.Message);
                }
            }
        }

        // ---- 配置的读写 -------------------------------------------------------------

        private static int AnchorOf(Zone zone, Map map)
        {
            try
            {
                if (zone.cells != null && zone.cells.Count > 0)
                {
                    return map.cellIndices.CellToIndex(zone.cells[0]);
                }
            }
            catch
            {
            }
            return -1;
        }

        /// <summary>
        /// 抓一份**全量**配置快照。每一条 Kind=="config" 都是全量的，落地端按
        /// "m.X &lt; 0 / == null 就表示旧端没带这一项、这一项不改"来处理。
        /// </summary>
        private static void CaptureConfig(Zone zone, ZoneSyncMessage m)
        {
            try
            {
                // 区域颜色：所有区都有（Verse.Zone.cs:24 `public Color color = Color.white;`）。
                UnityEngine.Color color = zone.color;
                m.ColorR = color.r;
                m.ColorG = color.g;
                m.ColorB = color.b;
                m.ColorA = color.a;

                Zone_Growing growing = zone as Zone_Growing;
                if (growing != null)
                {
                    m.PlantDef = growing.GetPlantDefToGrow() != null
                                 ? growing.GetPlantDefToGrow().defName : "";
                    // 两个 gizmo 开关是直接写 public 字段的（Zone_Growing.cs:14 / :16 + :178-200）。
                    m.AllowSow = growing.allowSow ? 1 : 0;
                    m.AllowCut = growing.allowCut ? 1 : 0;
                }
                Zone_Stockpile stockpile = zone as Zone_Stockpile;
                if (stockpile != null && stockpile.settings != null && stockpile.settings.filter != null)
                {
                    ThingFilter filter = stockpile.settings.filter;
                    List<string> names = new List<string>();
                    foreach (ThingDef def in filter.AllowedThingDefs)
                    {
                        if (def != null && !string.IsNullOrEmpty(def.defName))
                        {
                            names.Add(def.defName);
                        }
                    }
                    m.FilterAllowed = names.ToArray();
                    m.Priority = (int)stockpile.settings.Priority;

                    // 耐久区间 / 品质区间：字段是私有的，但有公开 setter
                    // （ThingFilter.cs:182-199 AllowedHitPointsPercents、:220-237 AllowedQualityLevels）。
                    Verse.FloatRange hitPoints = filter.AllowedHitPointsPercents;
                    m.HitPointsMin = hitPoints.min;
                    m.HitPointsMax = hitPoints.max;
                    QualityRange qualities = filter.AllowedQualityLevels;
                    m.QualityMin = (int)qualities.min;
                    m.QualityMax = (int)qualities.max;

                    // 特殊过滤（允许腐坏物 / 允许装进容器 / 允许尸体……）：
                    // disallowedSpecialFilters 是私有的，用公开的 Allows(sf) 反推（ThingFilter.cs:913-916）。
                    List<string> disallowed = new List<string>();
                    List<SpecialThingFilterDef> allSpecials = DefDatabase<SpecialThingFilterDef>.AllDefsListForReading;
                    for (int i = 0; i < allSpecials.Count; i++)
                    {
                        SpecialThingFilterDef sf = allSpecials[i];
                        if (sf == null || !sf.configurable || filter.Allows(sf))
                        {
                            continue;
                        }
                        if (!string.IsNullOrEmpty(sf.defName))
                        {
                            disallowed.Add(sf.defName);
                        }
                    }
                    m.SpecialFiltersDisallowed = disallowed.ToArray();
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " zone: capture config failed: " + e.Message);
            }
        }

        // ---- 落地 -------------------------------------------------------------------

        internal static void Handle(NetPeer peer, ZoneSyncMessage m)
        {
            MapStateSync.Route(peer, NetCodec.IdZoneSync, m,
                               x => MapStateSync.OwnedMap(x.TileId),
                               ApplyOnOwner, ApplyOnMirror);
        }

        /// <summary>"这一次真的改了真图吗"。图主端回显的门槛，见 ApplyOnOwner。</summary>
        [ThreadStatic] private static bool _lastChanged;

        private static void ApplyOnOwner(ZoneSyncMessage m)
        {
            Map map = MapStateSync.OwnedMap(m.TileId);
            if (map == null)
            {
                return;
            }
            // 注意：这里不能用 out 参数接落地统计 —— 匿名方法（RunApplyingRemote 的 body）
            // 不许捕获 out 参数（CS1628）。统计与日志都在 ApplyToMap 里做完。
            _lastChanged = false;
            MapStateSync.RunApplyingRemote(delegate { ApplyToMap(map, m); });
            if (_lastChanged)
            {
                MapStateSync.SendEcho(NetCodec.IdZoneSync, Clone(m));
                return;
            }
            // 真图一格都没动就**不回显**：回显的意思是"图主真的这么做了"，
            // 没做却说做了，发起方那边会显示一个图主根本不存在的状态。
            RimLog.Message(Prefix + " zone: nothing changed on the real map, no echo tile=" + m.TileId +
                           " kind=" + m.Kind + " batch=" + m.BatchId);
        }

        private static void ApplyOnMirror(ZoneSyncMessage m)
        {
            Map mirror = MapStateSync.MirrorMap(m.TileId);
            if (mirror == null)
            {
                return; // 我这端没有这张镜像图；重新拉图时整张会重传
            }
            if (MapStateSync.OwnedMap(m.TileId) != null)
            {
                return; // 兜底：真图上那条早就落过了
            }
            MapStateSync.RunApplyingEcho(delegate { ApplyToMap(mirror, m); });
        }

        private static void ApplyToMap(Map map, ZoneSyncMessage m)
        {
            int applied = 0;
            int missing = 0;
            int created = 0;
            try
            {
                ZoneManager zm = map.zoneManager;
                if (zm == null)
                {
                    RimLog.Warning(Prefix + " zone: no zone manager on tile=" + m.TileId);
                    return;
                }
                Zone zone = ResolveZone(zm, map, m);

                if (m.Kind == "add")
                {
                    if (m.Cells == null || m.Cells.Length == 0)
                    {
                        return;
                    }
                    if (zone == null)
                    {
                        // 先看第一格上是不是已经有一个同类型的区。
                        //
                        // 为什么需要这一步：镜像端**没有**拦本地的 AddCell（拦了会把 AutoHomeAreaMaker /
                        // Notify_NoZoneOverlapThingSpawned 这些原版联动一起掐掉），所以发起方拖框时
                        // 本地已经把这个区建出来了；回显再"新建一个"就会变成两个区。
                        // 第一格是两端都一定有的那一格，用它认领最稳。
                        zone = ZoneAtFirstCell(zm, map, m);
                        if (zone != null)
                        {
                            ApplyConfig(zone, m);
                        }
                    }
                    if (zone == null)
                    {
                        zone = CreateZone(m.ZoneType, map);
                        if (zone == null)
                        {
                            RimLog.Warning(Prefix + " zone: unknown zone type " + m.ZoneType +
                                           " tile=" + m.TileId + " (mod lists differ) — dropping batch " +
                                           m.BatchId);
                            missing += m.Cells.Length;
                            return;
                        }
                        zm.RegisterZone(zone);
                        if (!string.IsNullOrEmpty(m.Label))
                        {
                            // Zone 的构造函数自己会 NewZoneName，两端的重名情况不一样，出来的标签会不同；
                            // 覆盖成图主那个，之后"按标签找"才找得到。
                            zone.label = m.Label;
                        }
                        created++;
                        _zoneCreated++;
                        ApplyConfig(zone, m);
                    }
                    for (int i = 0; i < m.Cells.Length; i++)
                    {
                        int ind = m.Cells[i];
                        if (!map.cellIndices.Contains(ind))
                        {
                            missing++;
                            continue;
                        }
                        IntVec3 cell = map.cellIndices.IndexToCell(ind);
                        if (!cell.InBounds(map))
                        {
                            missing++;
                            continue;
                        }
                        if (zone.ContainsCell(cell))
                        {
                            continue; // 幂等：重发/回显撞上已经加过的格子
                        }
                        if (!CanOverlapZone(map, cell))
                        {
                            // 和原版 Zone.AddCell 的检查一模一样（Verse\Zone.cs:219-228）：
                            // 格子上有 CanOverlapZones=false 的东西时原版会 Log.Error 再放弃。
                            // 我们先自己挡掉，免得这条"替别人落地"的路把玩家日志刷成红字。
                            missing++;
                            continue;
                        }
                        try
                        {
                            // 用原版 AddCell：它自己会维护 zoneGrid、刷地图网格、通知 AutoHomeAreaMaker，
                            // 并检查格子上有没有 CanOverlapZones=false 的东西（有就 Log.Error 并放弃）。
                            zone.AddCell(cell);
                            if (zone.ContainsCell(cell))
                            {
                                applied++;
                            }
                            else
                            {
                                missing++;
                            }
                        }
                        catch (Exception e)
                        {
                            missing++;
                            RimLog.Warning(Prefix + " zone: AddCell failed cell=" + cell + " tile=" + m.TileId +
                                           ": " + e.Message);
                        }
                    }
                    LogResult("zone applied", m, applied, missing, created);
                    return;
                }

                if (m.Kind == "remove")
                {
                    if (zone == null)
                    {
                        RimLog.Warning(Prefix + " zone: nothing to remove tile=" + m.TileId +
                                       " label=" + m.Label + " anchor=" + m.Anchor + " batch=" + m.BatchId);
                        missing += m.Cells != null ? m.Cells.Length : 0;
                        return;
                    }
                    if (m.Cells == null)
                    {
                        return;
                    }
                    for (int i = 0; i < m.Cells.Length; i++)
                    {
                        int ind = m.Cells[i];
                        if (!map.cellIndices.Contains(ind))
                        {
                            missing++;
                            continue;
                        }
                        IntVec3 cell = map.cellIndices.IndexToCell(ind);
                        if (!zone.ContainsCell(cell))
                        {
                            missing++;
                            continue;
                        }
                        try
                        {
                            // RemoveCell 在格子清空时会自己 Deregister（Verse\Zone.cs:248-251），
                            // 所以"删整个区"不需要单独一条消息。
                            zone.RemoveCell(cell);
                            applied++;
                        }
                        catch (Exception e)
                        {
                            missing++;
                            RimLog.Warning(Prefix + " zone: RemoveCell failed cell=" + cell +
                                           " tile=" + m.TileId + ": " + e.Message);
                            break; // 区对象这时候可能已经没了
                        }
                    }
                    LogResult("zone removed", m, applied, missing, 0);
                    return;
                }

                if (m.Kind == "config")
                {
                    if (zone == null)
                    {
                        RimLog.Warning(Prefix + " zone config: no such zone tile=" + m.TileId +
                                       " label=" + m.Label + " anchor=" + m.Anchor);
                        return;
                    }
                    ApplyConfig(zone, m);
                    _lastChanged = true;
                    RimLog.Message(Prefix + " zone config applied tile=" + m.TileId + " type=" + m.ZoneType +
                                   " label=" + m.Label + " phase=" + (m.Phase ?? "") +
                                   " color=" + ColorText(m) + " sow=" + m.AllowSow + " cut=" + m.AllowCut +
                                   " hp=" + m.HitPointsMin + "~" + m.HitPointsMax +
                                   " quality=" + m.QualityMin + "~" + m.QualityMax +
                                   " specialsOff=" + (m.SpecialFiltersDisallowed != null
                                                     ? m.SpecialFiltersDisallowed.Length.ToString() : "-") +
                                   " plant=" + m.PlantDef +
                                   " filter=" + (m.FilterAllowed != null ? m.FilterAllowed.Length : -1) +
                                   " priority=" + m.Priority);
                    return;
                }

                RimLog.Warning(Prefix + " zone: refusing kind " + m.Kind + " tile=" + m.TileId);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " zone: apply failed tile=" + m.TileId + " kind=" + m.Kind + ": " + e);
            }
        }

        private static void LogResult(string what, ZoneSyncMessage m, int applied, int missing, int created)
        {
            if (applied > 0 || created > 0)
            {
                _lastChanged = true;
            }
            _appliedCells += applied;
            _missingCells += missing;
            RimLog.Message(Prefix + " " + what + " tile=" + m.TileId + " type=" + m.ZoneType +
                           " label=" + m.Label + " kind=" + m.Kind + " applied=" + applied +
                           " missing=" + missing + " created=" + created + " batch=" + m.BatchId +
                           " (running applied=" + _appliedCells + " missing=" + _missingCells +
                           " zonesCreated=" + _zoneCreated + ")");
        }

        /// <summary>
        /// 这一格能不能加进区域 —— 与原版 Zone.AddCell 的前置检查同口径
        /// （Verse\Zone.cs:219-228：有任何 def.CanOverlapZones == false 的东西就不行）。
        /// </summary>
        private static bool CanOverlapZone(Map map, IntVec3 cell)
        {
            try
            {
                List<Thing> things = map.thingGrid.ThingsListAt(cell);
                for (int i = 0; i < things.Count; i++)
                {
                    Thing t = things[i];
                    if (t != null && t.def != null && !t.def.CanOverlapZones)
                    {
                        return false;
                    }
                }
                return true;
            }
            catch
            {
                return true; // 查不出来就交给原版自己判（它会 Log.Error 并放弃）
            }
        }

        /// <summary>
        /// 给"新建区"那一条补上配置。查区的方式和 ApplyToMap 里一样：拿这批格子的第一格去问
        /// ZoneManager.ZoneAt —— 发送端这一刻那个区已经建出来了（请求方向查本机镜像图，回显方向查真图）。
        /// </summary>
        private static void AttachConfigOfNewZone(Bucket b, ZoneSyncMessage m)
        {
            try
            {
                if (b == null || b.Cells.Count == 0)
                {
                    return;
                }
                Map map = MapStateSync.OwnedMap(b.TileId) ?? MapStateSync.MirrorMap(b.TileId);
                if (map == null || map.zoneManager == null)
                {
                    return;
                }
                int ind = b.Cells[0];
                if (!map.cellIndices.Contains(ind))
                {
                    return;
                }
                IntVec3 cell = map.cellIndices.IndexToCell(ind);
                if (!cell.InBounds(map))
                {
                    return;
                }
                Zone zone = map.zoneManager.ZoneAt(cell);
                if (zone == null || !Matches(zone, m))
                {
                    return;
                }
                CaptureConfig(zone, m);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " zone: attach config failed: " + e.Message);
            }
        }

        /// <summary>
        /// 这批格子的第一格上已经有的、类型对得上的那个区。回显认领用（见调用点注释）。
        /// </summary>
        private static Zone ZoneAtFirstCell(ZoneManager zm, Map map, ZoneSyncMessage m)
        {
            try
            {
                if (m.Cells == null || m.Cells.Length == 0)
                {
                    return null;
                }
                int ind = m.Cells[0];
                if (!map.cellIndices.Contains(ind))
                {
                    return null;
                }
                IntVec3 cell = map.cellIndices.IndexToCell(ind);
                if (!cell.InBounds(map))
                {
                    return null;
                }
                Zone zone = zm.ZoneAt(cell);
                return zone != null && Matches(zone, m) ? zone : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// 找"图主/观看端本地那个对应的区"。两条路，先锚点后标签：
        ///   1. 锚点格：ZoneManager.ZoneAt(anchor) —— 只要两端在改动前是同一状态，这一格必然指向同一个区；
        ///   2. 标签：原版 NewZoneName（Verse\ZoneManager.cs:83-95）保证同图唯一，所以它是一个稳定键。
        /// 都不中（玩家改了名 + 锚点被别的区吃掉，或者这端刚整图重传过）→ 返回 null，
        /// 调用方按"新建"或"丢掉"处理。**这是会漂的那一档**：漂了以后要等下一次整图重传才对齐。
        /// </summary>
        private static Zone ResolveZone(ZoneManager zm, Map map, ZoneSyncMessage m)
        {
            try
            {
                if (m.Anchor >= 0 && map.cellIndices.Contains(m.Anchor))
                {
                    IntVec3 anchor = map.cellIndices.IndexToCell(m.Anchor);
                    if (anchor.InBounds(map))
                    {
                        Zone byAnchor = zm.ZoneAt(anchor);
                        if (byAnchor != null && Matches(byAnchor, m))
                        {
                            return byAnchor;
                        }
                    }
                }
                if (!string.IsNullOrEmpty(m.Label))
                {
                    List<Zone> all = zm.AllZones;
                    for (int i = 0; i < all.Count; i++)
                    {
                        Zone z = all[i];
                        if (z != null && string.Equals(z.label, m.Label, StringComparison.Ordinal) &&
                            Matches(z, m))
                        {
                            return z;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " zone: resolve failed tile=" + m.TileId + ": " + e.Message);
            }
            return null;
        }

        /// <summary>
        /// 类型必须对得上：锚点那一格可能已经属于另一个类型的区（原版允许叠不同类型的区吗？
        /// ZoneManager 的 zoneGrid 一格只放一个区，所以锚点落到别的区上就说明两端错位了，
        /// 这时候宁可不认，也不要往错的区上加格子）。
        /// </summary>
        private static bool Matches(Zone zone, ZoneSyncMessage m)
        {
            if (zone == null)
            {
                return false;
            }
            if (string.IsNullOrEmpty(m.ZoneType))
            {
                return true;
            }
            return string.Equals(zone.GetType().Name, m.ZoneType, StringComparison.Ordinal);
        }

        /// <summary>
        /// 造一个和对方同类型的区。三种构造签名按原版实际写法依次试：
        ///   (ZoneManager)                        —— Zone_Growing(ZoneManager)、Zone_Fishing(ZoneManager)
        ///   (StorageSettingsPreset, ZoneManager)  —— Zone_Stockpile(StorageSettingsPreset, ZoneManager)
        ///   无参 + 手工补 zoneManager/ID           —— mod 区域的常见写法
        /// 找不到类型（两端 mod 列表不一致）返回 null，调用方丢掉这一批并报一行。
        /// </summary>
        private static Zone CreateZone(string typeName, Map map)
        {
            try
            {
                if (string.IsNullOrEmpty(typeName))
                {
                    return null;
                }
                Type type = null;
                foreach (Type candidate in AccessTools.AllTypes())
                {
                    if (candidate == null || candidate.IsAbstract || !typeof(Zone).IsAssignableFrom(candidate))
                    {
                        continue;
                    }
                    if (string.Equals(candidate.Name, typeName, StringComparison.Ordinal))
                    {
                        type = candidate;
                        break;
                    }
                }
                if (type == null)
                {
                    return null;
                }
                ZoneManager zm = map.zoneManager;

                ConstructorInfo ctor = AccessTools.Constructor(type, new[] { typeof(ZoneManager) });
                if (ctor != null)
                {
                    return (Zone)ctor.Invoke(new object[] { zm });
                }
                ctor = AccessTools.Constructor(type, new[] { typeof(StorageSettingsPreset), typeof(ZoneManager) });
                if (ctor != null)
                {
                    return (Zone)ctor.Invoke(new object[] { StorageSettingsPreset.DefaultStockpile, zm });
                }
                ctor = AccessTools.Constructor(type, Type.EmptyTypes);
                if (ctor != null)
                {
                    Zone z = (Zone)ctor.Invoke(null);
                    z.zoneManager = zm;
                    z.ID = Find.UniqueIDsManager.GetNextZoneID();
                    return z;
                }
                RimLog.Warning(Prefix + " zone: no usable constructor for " + typeName);
                return null;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " zone: create " + typeName + " failed: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// 配置落地。全部走原版公开 API，没有反射（2026-12-09 可写性普查结论）：
        ///   · Zone.color                       —— public 字段（Verse.Zone.cs:24）
        ///   · Zone_Growing.PlantDefToGrow      —— SetPlantDefToGrow（Zone_Growing.cs:213-216）
        ///   · Zone_Growing.allowSow / allowCut  —— public 字段（Zone_Growing.cs:13-15）
        ///   · ThingFilter.AllowedHitPointsPercents / AllowedQualityLevels
        ///                                      —— public setter（ThingFilter.cs:182-199 / :220-237）
        ///   · ThingFilter 特殊过滤              —— SetAllow(SpecialThingFilterDef, bool)（ThingFilter.cs:694-716）
        ///   · StorageSettings.filter 允许清单 + Priority
        /// **顺序要求**：SetDisallowAll 会把 disallowedSpecialFilters 里 configurable 的那几项整个清空
        /// （ThingFilter.cs:819，等于"特殊过滤全部放开"），所以特殊过滤必须排在它后面落。
        /// 复现方式：先 SetDisallowAll 再把允许清单逐个 SetAllow，这样结果就是"图主允许的那些"。
        /// </summary>
        private static void ApplyConfig(Zone zone, ZoneSyncMessage m)
        {
            try
            {
                // ---- 颜色：四路都在才落（旧端默认 -1，等于"这一条不改颜色"）--------------
                if (m.ColorR >= 0f && m.ColorG >= 0f && m.ColorB >= 0f && m.ColorA >= 0f)
                {
                    UnityEngine.Color wanted = new UnityEngine.Color(m.ColorR, m.ColorG, m.ColorB, m.ColorA);
                    if (zone.color != wanted)
                    {
                        zone.color = wanted;
                        // 只在颜色真的变了才刷：色带是烘进 section mesh 的，标脏是 O(区格数)。
                        InvalidateZoneMaterial(zone);
                    }
                }

                Zone_Growing growing = zone as Zone_Growing;
                if (growing != null)
                {
                    if (!string.IsNullOrEmpty(m.PlantDef))
                    {
                        ThingDef plant = DefDatabase<ThingDef>.GetNamedSilentFail(m.PlantDef);
                        if (plant != null)
                        {
                            growing.SetPlantDefToGrow(plant);
                        }
                        else
                        {
                            RimLog.Warning(Prefix + " zone config: unknown plant def " + m.PlantDef +
                                           " (mod lists differ)");
                        }
                    }
                    if (m.AllowSow >= 0)
                    {
                        growing.allowSow = m.AllowSow != 0;
                    }
                    if (m.AllowCut >= 0)
                    {
                        growing.allowCut = m.AllowCut != 0;
                    }
                }

                Zone_Stockpile stockpile = zone as Zone_Stockpile;
                if (stockpile != null && stockpile.settings != null && stockpile.settings.filter != null)
                {
                    ThingFilter filter = stockpile.settings.filter;
                    bool touched = false;
                    if (m.FilterAllowed != null)
                    {
                        // 旧端不发特殊过滤（SpecialFiltersDisallowed == null）时，把本地现在关着的那几项
                        // 当"例外"交给 SetDisallowAll 保住 —— 否则它顺手把特殊过滤全放开了。
                        List<SpecialThingFilterDef> keep = null;
                        if (m.SpecialFiltersDisallowed == null)
                        {
                            keep = CurrentDisallowedSpecials(filter);
                        }
                        filter.SetDisallowAll(null, keep);
                        int ok = 0;
                        for (int i = 0; i < m.FilterAllowed.Length; i++)
                        {
                            ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(m.FilterAllowed[i]);
                            if (def == null)
                            {
                                continue;
                            }
                            filter.SetAllow(def, true);
                            ok++;
                        }
                        touched = true;
                        if (ok != m.FilterAllowed.Length)
                        {
                            RimLog.Warning(Prefix + " zone config: filter defs unknown " +
                                           (m.FilterAllowed.Length - ok) + "/" + m.FilterAllowed.Length +
                                           " (mod lists differ)");
                        }
                    }
                    if (m.HitPointsMin >= 0f && m.HitPointsMax >= 0f)
                    {
                        filter.AllowedHitPointsPercents = new Verse.FloatRange(m.HitPointsMin, m.HitPointsMax);
                        touched = true;
                    }
                    if (m.QualityMin >= 0 && m.QualityMax >= 0)
                    {
                        filter.AllowedQualityLevels = new QualityRange((QualityCategory)m.QualityMin,
                                                                      (QualityCategory)m.QualityMax);
                        touched = true;
                    }
                    if (m.SpecialFiltersDisallowed != null)
                    {
                        for (int i = 0; i < m.SpecialFiltersDisallowed.Length; i++)
                        {
                            SpecialThingFilterDef sf =
                                DefDatabase<SpecialThingFilterDef>.GetNamedSilentFail(m.SpecialFiltersDisallowed[i]);
                            if (sf == null)
                            {
                                RimLog.Warning(Prefix + " zone config: unknown special filter " +
                                               m.SpecialFiltersDisallowed[i] + " (mod lists differ)");
                                continue;
                            }
                            filter.SetAllow(sf, false);
                        }
                        touched = true;
                    }
                    // StoragePriority 是 byte 枚举 Unstored..Critical
                    if (m.Priority >= 0 && m.Priority <= (int)StoragePriority.Critical)
                    {
                        stockpile.settings.Priority = (StoragePriority)m.Priority;
                        touched = true;
                    }
                    if (touched)
                    {
                        // 这个调用本身被 Patch_MirrorZoneStorageSettings 挂着，但那一层在
                        // ApplyingRemote / ApplyingEcho 闸下面会直接返回，不会自己再发一轮。
                        stockpile.Notify_SettingsChanged();
                    }
                }

                // 落完把"本地真实的样子"写回状态表：扫描拿它比，所以刚落下去的值不会被当成
                // "本地改了"再发一遍（那条环断在这里，不靠闸 —— 扫描本来就在闸外面跑）。
                RememberState(zone);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " zone: apply config failed: " + e.Message);
            }
        }

        /// <summary>
        /// 把 Zone.materialInt 清掉、并把这一片的 section mesh 标脏，让色带按新颜色重烘。
        /// 两步都要：
        ///   1. materialInt 是惰性缓存的（Zone.cs:86-94 `if (materialInt == null) materialInt = CreateMaterial();`），
        ///      不清就一直拿旧 Material；
        ///   2. 色带不是每帧画 zone.color，而是 Regenerate 时把 `zone.Material` 塞进 LayerSubMesh
        ///      （Verse.SectionLayer_Zones.Regenerate 里的 `GetSubMesh(zone.Material)`，
        ///      该层的 relevantChangeTypes 就是 MapMeshFlagDefOf.Zone），不标脏就不重烘。
        /// 原版从来不改区域颜色，所以这两条都没有现成入口。
        /// 清引用不会泄漏 Material：SolidColorMaterials 按颜色做静态缓存（SolidColorMaterials.cs:2-15）。
        /// </summary>
        private static void InvalidateZoneMaterial(Zone zone)
        {
            if (!_zoneMaterialFieldTried)
            {
                _zoneMaterialFieldTried = true;
                _zoneMaterialField = AccessTools.Field(typeof(Zone), "materialInt");
                if (_zoneMaterialField == null)
                {
                    RimLog.Error(Prefix + " zone: Verse.Zone.materialInt not found — " +
                                 "颜色只改数据，地图上的色带不会跟着变");
                }
            }
            if (zone == null)
            {
                return;
            }
            if (_zoneMaterialField != null)
            {
                try
                {
                    _zoneMaterialField.SetValue(zone, null);
                }
                catch (Exception e)
                {
                    RimLog.Warning(Prefix + " zone: material invalidate failed: " + e.Message);
                }
            }
            try
            {
                Map map = zone.Map;
                if (map != null && map.mapDrawer != null && zone.cells != null)
                {
                    for (int i = 0; i < zone.cells.Count; i++)
                    {
                        map.mapDrawer.MapMeshDirty(zone.cells[i], MapMeshFlagDefOf.Zone);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " zone: zone mesh dirty failed: " + e.Message);
            }
        }

        /// <summary>本地现在被关掉的、configurable 的那几项特殊过滤。SetDisallowAll 的 exceptedFilters 用。</summary>
        private static List<SpecialThingFilterDef> CurrentDisallowedSpecials(ThingFilter filter)
        {
            List<SpecialThingFilterDef> list = new List<SpecialThingFilterDef>();
            try
            {
                List<SpecialThingFilterDef> all = DefDatabase<SpecialThingFilterDef>.AllDefsListForReading;
                for (int i = 0; i < all.Count; i++)
                {
                    SpecialThingFilterDef sf = all[i];
                    if (sf != null && sf.configurable && !filter.Allows(sf))
                    {
                        list.Add(sf);
                    }
                }
            }
            catch
            {
            }
            return list;
        }

        /// <summary>把本地这一刻的状态记进状态表（发出去之后、落地之后都调它）。</summary>
        private static void RememberState(Zone zone)
        {
            try
            {
                if (zone == null || zone.zoneManager == null)
                {
                    return;
                }
                Map map = zone.zoneManager.map;
                if (map == null || map.Tile.tileId < 0)
                {
                    return;
                }
                if (States.Count > 4000)
                {
                    States.Clear();
                }
                long key = ZoneKey(map, zone);
                ZoneState s = ReadState(zone);
                ZoneState prev;
                if (States.TryGetValue(key, out prev))
                {
                    s.SentMs = prev.SentMs;
                }
                States[key] = s;
            }
            catch
            {
            }
        }

        /// <summary>回显要改 Phase，不能改到正在处理的这条上。</summary>
        private static ZoneSyncMessage Clone(ZoneSyncMessage m)
        {
            return new ZoneSyncMessage
            {
                Kind = m.Kind,
                TileId = m.TileId,
                ZoneType = m.ZoneType,
                Label = m.Label,
                Anchor = m.Anchor,
                Cells = m.Cells,
                PlantDef = m.PlantDef,
                FilterAllowed = m.FilterAllowed,
                Priority = m.Priority,
                ColorR = m.ColorR,
                ColorG = m.ColorG,
                ColorB = m.ColorB,
                ColorA = m.ColorA,
                AllowSow = m.AllowSow,
                AllowCut = m.AllowCut,
                HitPointsMin = m.HitPointsMin,
                HitPointsMax = m.HitPointsMax,
                QualityMin = m.QualityMin,
                QualityMax = m.QualityMax,
                SpecialFiltersDisallowed = m.SpecialFiltersDisallowed,
                SenderFactionId = m.SenderFactionId,
                BatchId = m.BatchId,
            };
        }
    }

    // ---- 拦截点 ---------------------------------------------------------------------
    //
    // 为什么挂 Verse.Zone.AddCell / RemoveCell 而不是 Designator_ZoneAdd：
    //   Designator 都是"算出该改哪些格子然后逐个改"，子类各写各的（Designator_ZoneAdd.cs:104-195
    //   是它自己的一套邻接扩散，Designator_ZoneAdd_Growing_Expand 又是一套），挂 Designator 会漏。
    //   AddCell / RemoveCell 是唯一必经之路 —— 而且 Zone_Growing / Zone_Stockpile 都 override 了
    //   并调 base，挂基类就能全收。
    //
    // 用 prefix 记"之前有没有这一格"，postfix 再看"现在有没有"：只有**真的改了图**才发。
    // AddCell 有两条提前 return 的路（格子上有 CanOverlapZones=false 的东西、或者格子已存在），
    // 那两条不改图，发了就是让图主端白跑一趟并打一行 Log.Error。

    [HarmonyPatch(typeof(Zone), nameof(Zone.AddCell))]
    public static class Patch_MirrorZoneAddCell
    {
        [ThreadStatic] private static bool _hadCell;

        static void Prefix(Zone __instance, IntVec3 c)
        {
            try
            {
                _hadCell = __instance != null && __instance.cells != null && __instance.cells.Contains(c);
            }
            catch
            {
                _hadCell = true; // 读不出来就当"本来就有"，宁可不发
            }
        }

        static void Postfix(Zone __instance, IntVec3 c)
        {
            try
            {
                if (__instance == null || __instance.zoneManager == null)
                {
                    return;
                }
                if (_hadCell || __instance.cells == null || !__instance.cells.Contains(c))
                {
                    return;
                }
                Map map = __instance.zoneManager.map;
                int anchor = __instance.cells.Count > 1
                             ? map.cellIndices.CellToIndex(__instance.cells[0])
                             : -1;
                ZoneSync.OnCellAdded(__instance, c, anchor, map);
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror zone add cell hook failed: " + e);
            }
        }
    }

    [HarmonyPatch(typeof(Zone), nameof(Zone.RemoveCell))]
    public static class Patch_MirrorZoneRemoveCell
    {
        [ThreadStatic] private static bool _hadCell;

        static void Prefix(Zone __instance, IntVec3 c)
        {
            try
            {
                _hadCell = __instance != null && __instance.cells != null && __instance.cells.Contains(c);
            }
            catch
            {
                _hadCell = false;
            }
        }

        static void Postfix(Zone __instance, IntVec3 c)
        {
            try
            {
                if (__instance == null)
                {
                    return;
                }
                if (!_hadCell || (__instance.cells != null && __instance.cells.Contains(c)))
                {
                    return;
                }
                // 区删到空的时候 zoneManager 还在（Deregister 只是把它从 AllZones 摘掉），
                // 但 PostDeregister 之后 Map 属性可能已经不可用，所以 map 走带进来的那个字段。
                ZoneManager zm = __instance.zoneManager;
                if (zm == null || zm.map == null)
                {
                    return;
                }
                Map map = zm.map;
                int anchor;
                if (__instance.cells != null && __instance.cells.Count > 0)
                {
                    anchor = map.cellIndices.CellToIndex(__instance.cells[0]);
                }
                else
                {
                    // 最后一格：区马上就没了，锚点只能用这一格自己 —— 接收端那边这一刻它还属于那个区。
                    anchor = map.cellIndices.CellToIndex(c);
                }
                ZoneSync.OnCellRemoved(__instance, c, anchor, map);
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror zone remove cell hook failed: " + e);
            }
        }
    }

    /// <summary>种植区"种什么"。原版 gizmo 走 PlantToGrowSettableUtility → SetPlantDefToGrow。</summary>
    [HarmonyPatch(typeof(Zone_Growing), nameof(Zone_Growing.SetPlantDefToGrow))]
    public static class Patch_MirrorZonePlantToGrow
    {
        static void Postfix(Zone_Growing __instance)
        {
            try
            {
                ZoneSync.OnConfigChanged(__instance);
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror zone plant hook failed: " + e);
            }
        }
    }

    /// <summary>
    /// 储存区筛选 / 优先级 / 高级筛选（耐久区间 / 品质区间 / 特殊过滤）。
    /// 原版 StorageSettings.CopyFrom / SetFromPreset / ThingFilter 的回调
    /// 最后都落到 owner.Notify_SettingsChanged（Zone_Stockpile.cs:121-127），是唯一必经之路。
    /// 具体证据：ThingFilter 的构造拿到的是 StorageSettings.TryNotifyChanged
    /// （StorageSettings.cs:59-62），AllowedHitPointsPercents / AllowedQualityLevels 的 setter
    /// 和 SetAllow(SpecialThingFilterDef, bool) 都会调它（ThingFilter.cs:182-199 / :220-237 / :711-714）。
    /// 镜像端和真图端都会走到，方向由 ZoneSync.OnConfigChanged 判。
    /// </summary>
    [HarmonyPatch(typeof(Zone_Stockpile), nameof(Zone_Stockpile.Notify_SettingsChanged))]
    public static class Patch_MirrorZoneStorageSettings
    {
        static void Postfix(Zone_Stockpile __instance)
        {
            try
            {
                ZoneSync.OnConfigChanged(__instance);
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror zone storage hook failed: " + e);
            }
        }
    }
}
