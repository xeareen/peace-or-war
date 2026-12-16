using System;
using System.Collections.Generic;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 78：图主 -> 观看方，地图层增量（天气 / 温度 / 植物生长 / 污渍 / 堆叠数 / 施工进度）。
    /// 500 ms 一次，ReliableOrdered，只发变化。
    ///
    /// 类名叫 MapExtraSyncService，不叫 MapExtraSync：消息类 `PeaceOrWar.Net.MapExtraSync`
    /// 已经在 Net\Messages.cs 里（同名同命名空间，再定义一个就是 CS0101）。
    /// Bootstrap 里调的是 PeaceOrWar.Net.MapExtraSyncService.Tick()，Session 里调的是
    /// MapExtraSyncService.Handle(peer, extra)，所以这个名字必须一字不差。
    ///
    /// 铁律：B 是 B 图的唯一计算者。图主端（Tick）只**读**真图；观看端（Handle）只把值写进
    /// 镜像图的**显示字段**，一个 tick 都不推进、一个卫生/温度/生长系统都不跑。
    ///
    /// 反编译核对（ilspycmd -t，1.7.5028 rev893，C:\steam\steamapps\common\RimWorld\Assembly-CSharp.dll）：
    ///   写得进去的（真的能看到效果）：
    ///     · RimWorld.WeatherManager.curWeather —— public **字段**（WeatherManager.cs:14
    ///       `public WeatherDef curWeather = WeatherDefOf.Clear;`），可直接赋 WeatherDef。
    ///       lastWeather 也是 public 字段（:16），curWeatherAge 是 public int（:22），
    ///       TransitionLerpFactor = curWeatherAge / 4000 且夹到 1（:32-43），
    ///       TransitionTicks 是 public const float = 4000f（:26）。
    ///       => 赋值方式：lastWeather=旧、curWeather=新、curWeatherAge=4000，
    ///          插值因子正好 1，不会出现"从旧天气慢慢过渡"的假状态。
    ///     · RimWorld.Plant.Growth —— public virtual float，**有 setter**（Plant.cs:83-94，
    ///       setter 里 Mathf.Clamp01 并清掉缓存标签）。生长跨过一成就得
    ///       Map.mapDrawer.MapMeshDirty(pos, MapMeshFlagDefOf.Things) 才会重画，原版自己也是这么干的
    ///       （Plant.cs 里多处 MapMeshDirty(Position, MapMeshFlagDefOf.Things)）。
    ///     · Verse.Thing.stackCount —— public int **字段**（Thing.cs:27 `public int stackCount = 1;`）。
    ///     · RimWorld.Frame.workDone —— public float 字段（Frame.cs:15），
    ///       Frame.WorkToBuild / PercentComplete（Frame.cs:39-43）。施工中的东西是 Frame，
    ///       **不是** Building 上有个 constructionProgress：全类型列表里没有 RimWorld.Building
    ///       （是 Verse.Building），它身上也没有施工进度字段。
    ///     · 污渍用 ThingMaker.MakeThing + GenSpawn.Spawn 造（见下面 ApplyFilth 的注释，
    ///       为什么不走 FilthMaker.TryMakeFilth）。
    ///   核不到可写入口的（退化成"只记日志"）：
    ///     · Verse.MapTemperature.OutdoorTemp —— **只读计算属性**（MapTemperature.cs:25-39：
    ///       直接读 map.Biome.constantOutdoorTemperature / Find.World.tileTemperatures），
    ///       MapTemperature 整个类没有存温度的可写字段（字段只有 map / drawerInt），
    ///       所以镜像端没有任何办法把图主的温度写进去。本文件只把值记在表里并按 10 秒节流报一次差异。
    /// </summary>
    internal static class MapExtraSyncService
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>按真实时间节流（游戏暂停时 TicksGame 不走）。</summary>
        private const int SendEveryMs = 500;

        /// <summary>
        /// "这一包不带温度"的哨兵。不用 NaN：NetCodec 的 JsonSerializerOptions 没开
        /// AllowNamedFloatingPointLiterals，NaN/Infinity 序列化会直接抛（整个包发不出去）。
        /// 真实温度不可能到 -9999（原版温度是 ±300 的量级）。
        /// </summary>
        private const float TempSentinel = -9999f;

        /// <summary>温度变化超过 1°C 才算变了。</summary>
        private const float TempEpsilon = 1f;

        /// <summary>植物生长变化超过 1%（0..1 上 0.01）才算变了。</summary>
        private const float PlantEpsilon = 0.01f;

        /// <summary>一包最多带几条，防止一次把链路灌死（用户口径：植物 200 / 堆叠 300）。</summary>
        private const int MaxPlantsPerPacket = 200;
        private const int MaxStacksPerPacket = 300;
        private const int MaxFilthPerPacket = 200;
        private const int MaxBuildsPerPacket = 200;

        /// <summary>施工进度 0..255 上跨了 1 格（约 0.4%）才算变了。</summary>
        private const int BuildStep = 1;

        // ---- 图主端的状态 -------------------------------------------------------------
        private sealed class TileState
        {
            /// <summary>是否已经发过至少一包。没发过时第一包必须带全天气/温度，否则新观看者永远等不到。</summary>
            public bool SentOnce;

            public string Weather = "";
            public float Temp = TempSentinel;

            /// <summary>植物：原始 thingID -> 上次发出去的生长值（0..1）。</summary>
            public readonly Dictionary<int, float> PlantGrowth = new Dictionary<int, float>();

            /// <summary>堆叠：原始 thingID -> 上次发出去的 stackCount。</summary>
            public readonly Dictionary<int, int> StackCount = new Dictionary<int, int>();

            /// <summary>施工：原始 thingID -> 上次发出去的 0..255。</summary>
            public readonly Dictionary<int, byte> BuildPct = new Dictionary<int, byte>();

            /// <summary>
            /// 已经告诉过观看方的污渍格子（map.cellIndices 的格号）。"消失"就是这张表减去本轮的现值。
            /// 只存格号不存厚度：镜像上的污渍只负责看得见，厚度不同步（原版厚度还带随机生长计时）。
            /// </summary>
            public readonly HashSet<int> FilthCells = new HashSet<int>();

            /// <summary>三个"一次最多发 N 条"的轮转游标：没轮到的下一轮从这里接着扫。</summary>
            public int PlantCursor;
            public int StackCursor;
            public int BuildCursor;

            /// <summary>
            /// 游标转一圈的账（方案 §1 P5 要的"一圈耗时"）。
            /// SweepPackets = 这一圈已经发出去几个包（0 = 还没开始/上一圈刚结束），
            /// SweepStartMs = 这一圈第一个包的墙钟时间。
            /// 只有需要**多个包**才转得完时才会打日志 —— 一包扫完的图不会刷屏。
            /// 这就是延迟指标：took 越大、ms 越小（500 ms/包），说明轮转周期越长。
            /// </summary>
            public int PlantSweepPackets;
            public int PlantSweepScanned;
            public long PlantSweepStartMs;
            public int StackSweepPackets;
            public int StackSweepScanned;
            public long StackSweepStartMs;
            public int BuildSweepPackets;
            public int BuildSweepScanned;
            public long BuildSweepStartMs;

            /// <summary>这一轮真的发过包的时间。没人看了以后靠它回收整块地的表。</summary>
            public long LastSendMs;
        }

        private static readonly Dictionary<int, TileState> States = new Dictionary<int, TileState>();

        /// <summary>多久没再发过包就把这块地的基线表丢掉（图卸载 / 人走光）。</summary>
        private const long StateKeepMs = 300000L;

        private static long _lastTickMs = -99999L;
        private static long _lastTickErrMs;
        private static long _lastMapErrMs;
        private static int _sentPackets;

        // 日志节流槽：按"哪一类错"分开，同一类 10 秒最多一条（共用槽位会让一种错把另一种挤掉）。
        private static long _lastTempLogMs;
        private static long _lastWeatherLogMs;
        private static long _lastPlantLogMs;
        private static long _lastFilthLogMs;
        private static long _lastStackLogMs;
        private static long _lastBuildLogMs;
        private static long _lastDefLogMs;

        // ---- 观看端的状态（复用字典，别每 500 ms 造一堆垃圾）----------------------------
        private static readonly Dictionary<int, Plant> ScratchPlants = new Dictionary<int, Plant>();
        private static readonly Dictionary<int, Thing> ScratchThings = new Dictionary<int, Thing>();
        private static readonly Dictionary<int, Frame> ScratchFrames = new Dictionary<int, Frame>();
        private static readonly HashSet<int> Wanted = new HashSet<int>();
        private static readonly HashSet<int> ScratchFilthCells = new HashSet<int>();

        /// <summary>最近一次收到的图主温度（只用于显示/排查：OutdoorTemp 没有可写入口）。</summary>
        private static readonly Dictionary<int, float> OwnerTemp = new Dictionary<int, float>();

        private static int _plantApplied;
        private static int _filthSpawned;
        private static int _filthRemoved;
        private static int _stackApplied;
        private static int _buildApplied;
        private static int _handledPackets;
        private static int _lastSummaryTotal = -1;
        private static long _lastApplySummaryMs;

        // ---- 发送端 -------------------------------------------------------------------

        /// <summary>
        /// 每帧由 Patch_RootPlayUpdate 调（Bootstrap.cs:245）。内部按 500 ms 节流，
        /// 只走本端**真图**（非镜像）且有人看的 tile。
        /// </summary>
        internal static void Tick()
        {
            try
            {
                if (Current.Game == null || Current.Game.Maps == null)
                {
                    return;
                }
                long now = NowMs();
                if (now - _lastTickMs < SendEveryMs)
                {
                    return;
                }
                _lastTickMs = now;

                List<Map> maps = Current.Game.Maps;
                for (int i = 0; i < maps.Count; i++)
                {
                    Map map = maps[i];
                    if (map == null)
                    {
                        continue;
                    }
                    // 镜像图不许当数据源：它一个 tick 都不跑，读出来的全是死值，而且会自己跟自己对发。
                    if (MapMirror.IsMirror(map))
                    {
                        continue;
                    }
                    int tile = TileOf(map);
                    if (tile < 0 || !MirrorStream.HasViewers(tile))
                    {
                        continue;
                    }
                    try
                    {
                        SendOwnedMap(tile, map, StateOf(tile), now);
                    }
                    catch (Exception e)
                    {
                        LogThrottled(ref _lastMapErrMs, Prefix + " map extra: 采集/发送失败 tile=" + tile +
                                                          "：" + e.GetType().Name + ": " + e.Message);
                    }
                }
                PruneStates(now);
            }
            catch (Exception e)
            {
                LogThrottled(ref _lastTickErrMs, Prefix + " map extra: tick 失败：" +
                                                  e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>
        /// 回收"没人看了"的 tile：基线表里挂着全图的植物/堆叠条目，图卸载以后不清就是纯泄漏。
        /// 5 分钟没发过包 => 这块地的表整个丢掉（重建时会重新拍一次基线）。</summary>
        private static void PruneStates(long now)
        {
            if (States.Count == 0)
            {
                return;
            }
            List<int> dead = null;
            foreach (KeyValuePair<int, TileState> pair in States)
            {
                if (now - pair.Value.LastSendMs <= StateKeepMs)
                {
                    continue;
                }
                if (dead == null)
                {
                    dead = new List<int>();
                }
                dead.Add(pair.Key);
            }
            if (dead == null)
            {
                return;
            }
            for (int i = 0; i < dead.Count; i++)
            {
                States.Remove(dead[i]);
            }
        }

        private static void SendOwnedMap(int tile, Map map, TileState st, long now)
        {
            MapExtraSync msg = null;

            // ---- 天气：变了才发 --------------------------------------------------------
            string weather = "";
            try
            {
                if (map.weatherManager != null && map.weatherManager.curWeather != null)
                {
                    weather = map.weatherManager.curWeather.defName ?? "";
                }
            }
            catch
            {
                weather = "";
            }
            if (!st.SentOnce || !string.Equals(weather, st.Weather, StringComparison.Ordinal))
            {
                msg = EnsureMsg(msg, map.Tile.tileId);
                msg.Weather = weather;
                st.Weather = weather;
            }

            // ---- 温度：变化 > 1°C 才发 ------------------------------------------------
            float temp;
            if (TryOutdoorTemp(map, out temp))
            {
                if (!st.SentOnce || Math.Abs(temp - st.Temp) > TempEpsilon)
                {
                    msg = EnsureMsg(msg, map.Tile.tileId);
                    msg.Temp = temp;
                    st.Temp = temp;
                }
            }

            CollectPlants(map, tile, st, ref msg, now);
            CollectFilth(map, st, ref msg);
            CollectStacks(map, st, ref msg, now);
            CollectBuilds(map, st, ref msg, now);

            // "这块地这一轮被看过" —— 即使一个字段都没变也记，否则安静的地图会被 PruneStates 当死号回收。
            st.LastSendMs = now;

            if (msg == null)
            {
                return;
            }
            MirrorStream.RelayPayload(tile, NetCodec.IdMapExtraDelta, msg, DeliveryMethod.ReliableOrdered);
            st.SentOnce = true;
            _sentPackets++;
            if (_sentPackets == 1 || _sentPackets % 200 == 0)
            {
                RimLog.Message(Prefix + " map extra: 已发 " + _sentPackets + " 包（tile=" + tile +
                               " weather=" + msg.Weather + " plants=" + msg.Plants.Count +
                               " filth=" + msg.Filth.Count + "/-" + msg.FilthGone.Count +
                               " stacks=" + msg.Stacks.Count + " builds=" + msg.Builds.Count + "）");
            }
        }

        private static MapExtraSync EnsureMsg(MapExtraSync msg, int tile)
        {
            if (msg != null)
            {
                return msg;
            }
            // Temp 默认就是哨兵：这一包没打算带温度，接收端就不会去动温度。
            return new MapExtraSync { TileId = tile, Temp = TempSentinel };
        }

        /// <summary>
        /// 记一次"游标把这一圈扫完了没有"。扫完就打一行耗时 —— 这就是方案要的
        /// `map extra: sweep took=&lt;n&gt; packets`。
        /// 一圈的定义是"扫过的条目数累计到整张表的大小"（游标回到出发点），不是"碰到数组末尾一次" ——
        /// 后者从表中间起步会少算半圈。
        /// 只有 took &gt; 1 才打：一包就扫完的图没有延迟问题，打了纯刷屏。
        /// **这就是延迟指标**：周期 = took × 500 ms，也就是"最慢那一株植物多久才被更新一次"。
        /// </summary>
        private static void NoteSweep(string kind, int tile, int items, int scanned, long now,
                                      ref int packets, ref int scannedTotal, ref long startMs)
        {
            if (packets == 0)
            {
                startMs = now;
            }
            packets++;
            scannedTotal += scanned;
            if (scannedTotal < items)
            {
                return;
            }
            int took = packets;
            long ms = startMs > 0L ? now - startMs : 0L;
            if (took > 1)
            {
                RimLog.Message(Prefix + " map extra: sweep took=" + took + " packets (" + kind +
                               " tile=" + tile + " items=" + items + " ms=" + ms +
                               " interval=" + SendEveryMs + "ms cycle=" + (took * SendEveryMs) + "ms)");
            }
            packets = 0;
            scannedTotal = 0;
            startMs = 0L;
        }

        /// <summary>
        /// 植物生长。用 listerThings 的 Plant 分组（按组索引的表，比遍历 AllThings 便宜得多）。
        /// 一次最多 200 株，没轮到的下一轮从游标接着扫 —— 否则永远是列表最前面那 200 株在更新，
        /// 后面的植物在镜像上永远停在同一个大小。
        /// </summary>
        private static void CollectPlants(Map map, int tile, TileState st, ref MapExtraSync msg, long now)
        {
            List<Thing> plants;
            try
            {
                plants = map.listerThings != null ? map.listerThings.ThingsInGroup(ThingRequestGroup.Plant) : null;
            }
            catch
            {
                return;
            }
            if (plants == null || plants.Count == 0)
            {
                if (st.PlantGrowth.Count > 0)
                {
                    st.PlantGrowth.Clear();
                }
                st.PlantCursor = 0;
                st.PlantSweepPackets = 0;
                st.PlantSweepScanned = 0;
                st.PlantSweepStartMs = 0L;
                return;
            }

            // 死了/被割掉的植物会把表撑大：表比现场大太多时清一次（清完等于重新拍基线，
            // 下一轮按游标慢慢回填，不会一次性灌出去）。
            if (st.PlantGrowth.Count > plants.Count + 512)
            {
                st.PlantGrowth.Clear();
            }

            int n = plants.Count;
            int start = st.PlantCursor;
            if (start < 0 || start >= n)
            {
                start = 0;
            }
            int added = 0;
            int scan = 0;
            while (scan < n && added < MaxPlantsPerPacket)
            {
                int idx = start + scan;
                if (idx >= n)
                {
                    idx -= n;
                }
                scan++;
                Plant plant = plants[idx] as Plant;
                if (plant == null || plant.Destroyed || !plant.Spawned)
                {
                    continue;
                }
                int id = plant.thingIDNumber;
                float growth = plant.Growth;
                float prev;
                bool had = st.PlantGrowth.TryGetValue(id, out prev);
                if (had && Math.Abs(growth - prev) <= PlantEpsilon)
                {
                    continue;
                }
                msg = EnsureMsg(msg, map.Tile.tileId);
                msg.Plants.Add(new PlantWire { Id = id, Growth = ToByte(growth) });
                st.PlantGrowth[id] = growth;
                added++;
            }
            st.PlantCursor = (start + scan) % n;
            NoteSweep("plants", tile, n, scan, now,
                      ref st.PlantSweepPackets, ref st.PlantSweepScanned, ref st.PlantSweepStartMs);
        }

        /// <summary>
        /// 污渍：新增的发坐标 + defName；消失的按"上次发过的格号集合 - 本轮现存的格号集合"。
        /// 每格一条（一格上同类污渍在原版是一个 Thing 靠 thickness 叠），厚度不同步。
        /// </summary>
        private static void CollectFilth(Map map, TileState st, ref MapExtraSync msg)
        {
            List<Thing> filths;
            try
            {
                filths = map.listerThings != null ? map.listerThings.ThingsInGroup(ThingRequestGroup.Filth) : null;
            }
            catch
            {
                return;
            }
            // map.cellIndices 是结构体，不能跟 null 比；用 hashes 存在与否代表"这张图能不能用"。
            if (map == null)
            {
                return;
            }

            HashSet<int> current = null;
            if (filths != null && filths.Count > 0)
            {
                // 复用同一个集合（Clear 保留容量），别每 500 ms 造一个几百项的 HashSet。
                current = ScratchFilthCells;
                current.Clear();
                int added = 0;
                for (int i = 0; i < filths.Count; i++)
                {
                    Thing f = filths[i];
                    if (f == null || f.Destroyed || !f.Spawned)
                    {
                        continue;
                    }
                    IntVec3 pos = f.Position;
                    if (!pos.InBounds(map))
                    {
                        continue;
                    }
                    int index = map.cellIndices.CellToIndex(pos);
                    current.Add(index);
                    if (st.FilthCells.Contains(index))
                    {
                        continue;
                    }
                    if (added >= MaxFilthPerPacket)
                    {
                        // 这一包带不上了：**不记进 FilthCells**，下一轮还是"新的"，一定会补发。
                        continue;
                    }
                    string defName = f.def != null ? f.def.defName : "";
                    if (string.IsNullOrEmpty(defName))
                    {
                        continue;
                    }
                    msg = EnsureMsg(msg, map.Tile.tileId);
                    msg.Filth.Add(new FilthWire
                    {
                        Def = defName,
                        X = (short)pos.x,
                        Z = (short)pos.z,
                    });
                    st.FilthCells.Add(index);
                    added++;
                }
            }

            // 消失：上次发过、这一轮格子上没有了。
            if (st.FilthCells.Count > 0)
            {
                List<int> gone = null;
                foreach (int index in st.FilthCells)
                {
                    if (current != null && current.Contains(index))
                    {
                        continue;
                    }
                    if (gone == null)
                    {
                        gone = new List<int>();
                    }
                    gone.Add(index);
                }
                if (gone != null)
                {
                    for (int i = 0; i < gone.Count; i++)
                    {
                        msg = EnsureMsg(msg, map.Tile.tileId);
                        msg.FilthGone.Add(gone[i]);
                        st.FilthCells.Remove(gone[i]);
                    }
                }
            }
        }

        /// <summary>
        /// 堆叠数。分组用 HaulableEver（能搬就是能堆，资源/食物/药都在里面；和建筑/植物不重叠）。
        /// 一次最多 300 条，同样用游标轮转。第一次看到就 &lt;= 1 的不发（1 是默认值，白占带宽）。
        /// </summary>
        private static void CollectStacks(Map map, TileState st, ref MapExtraSync msg, long now)
        {
            List<Thing> things;
            try
            {
                things = map.listerThings != null
                             ? map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver)
                             : null;
            }
            catch
            {
                return;
            }
            if (things == null || things.Count == 0)
            {
                if (st.StackCount.Count > 0)
                {
                    st.StackCount.Clear();
                }
                st.StackCursor = 0;
                st.StackSweepPackets = 0;
                st.StackSweepScanned = 0;
                st.StackSweepStartMs = 0L;
                return;
            }
            if (st.StackCount.Count > things.Count + 1024)
            {
                st.StackCount.Clear();
            }

            int n = things.Count;
            int start = st.StackCursor;
            if (start < 0 || start >= n)
            {
                start = 0;
            }
            int added = 0;
            int scan = 0;
            while (scan < n && added < MaxStacksPerPacket)
            {
                int idx = start + scan;
                if (idx >= n)
                {
                    idx -= n;
                }
                scan++;
                Thing t = things[idx];
                if (t == null || t.Destroyed || !t.Spawned)
                {
                    continue;
                }
                int id = t.thingIDNumber;
                int count = t.stackCount;
                int prev;
                bool had = st.StackCount.TryGetValue(id, out prev);
                if (had && prev == count)
                {
                    continue;
                }
                if (!had && count <= 1)
                {
                    st.StackCount[id] = count;
                    continue;
                }
                msg = EnsureMsg(msg, map.Tile.tileId);
                msg.Stacks.Add(new StackWire { Id = id, Count = count });
                st.StackCount[id] = count;
                added++;
            }
            st.StackCursor = (start + scan) % n;
            NoteSweep("stacks", TileOf(map), n, scan, now,
                      ref st.StackSweepPackets, ref st.StackSweepScanned, ref st.StackSweepStartMs);
        }

        /// <summary>
        /// 施工进度。施工中的东西是 RimWorld.Frame（Frame : Building），进度字段是 workDone，
        /// 总工作量是 WorkToBuild（读 entityDefToBuild 的 WorkToBuild 属性，可能为 0，得挡）。
        /// 分组 ThingRequestGroup.BuildingFrame 就是 Frame。
        /// </summary>
        private static void CollectBuilds(Map map, TileState st, ref MapExtraSync msg, long now)
        {
            List<Thing> things;
            try
            {
                things = map.listerThings != null
                             ? map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame)
                             : null;
            }
            catch
            {
                return;
            }
            if (things == null || things.Count == 0)
            {
                if (st.BuildPct.Count > 0)
                {
                    st.BuildPct.Clear();
                }
                st.BuildCursor = 0;
                st.BuildSweepPackets = 0;
                st.BuildSweepScanned = 0;
                st.BuildSweepStartMs = 0L;
                return;
            }
            if (st.BuildPct.Count > things.Count + 256)
            {
                st.BuildPct.Clear();
            }

            int n = things.Count;
            int start = st.BuildCursor;
            if (start < 0 || start >= n)
            {
                start = 0;
            }
            int added = 0;
            int scan = 0;
            while (scan < n && added < MaxBuildsPerPacket)
            {
                int idx = start + scan;
                if (idx >= n)
                {
                    idx -= n;
                }
                scan++;
                Frame frame = things[idx] as Frame;
                if (frame == null || frame.Destroyed || !frame.Spawned)
                {
                    continue;
                }
                float total;
                try
                {
                    total = frame.WorkToBuild;
                }
                catch
                {
                    continue;
                }
                if (total <= 0f)
                {
                    // 除零：PercentComplete 会变成 NaN/Infinity，宁可跳过。
                    continue;
                }
                byte pct = ToByte(frame.workDone / total);
                byte prev;
                bool had = st.BuildPct.TryGetValue(frame.thingIDNumber, out prev);
                if (had && Math.Abs(prev - pct) <= BuildStep)
                {
                    continue;
                }
                msg = EnsureMsg(msg, map.Tile.tileId);
                msg.Builds.Add(new BuildWire { Id = frame.thingIDNumber, Progress = pct });
                st.BuildPct[frame.thingIDNumber] = pct;
                added++;
            }
            st.BuildCursor = (start + scan) % n;
            NoteSweep("builds", TileOf(map), n, scan, now,
                      ref st.BuildSweepPackets, ref st.BuildSweepScanned, ref st.BuildSweepStartMs);
        }

        // ---- 接收端 -------------------------------------------------------------------

        /// <summary>
        /// 观看端：把增量写进镜像图的显示字段。
        /// 顺手转发：图主是客户端时包先到主机（RelayPayload 在客户端只发给主机），
        /// 主机得按观看名单转给真正在看这张图的人。
        /// </summary>
        internal static void Handle(NetPeer peer, MapExtraSync msg)
        {
            try
            {
                if (msg == null || msg.TileId < 0)
                {
                    return;
                }
                int tile = msg.TileId;

                if (Session.IsServer && MirrorStream.OwnedMapOf(tile) == null)
                {
                    MirrorStream.RelayPayload(tile, NetCodec.IdMapExtraDelta, msg, DeliveryMethod.ReliableOrdered);
                }

                Map map = MirrorStream.MirrorMapOf(tile);
                if (map == null)
                {
                    // 本端没有这张镜像图：什么也不写（图主真图上的东西绝不在这里落地）。
                    return;
                }
                int offset = MapMirror.OffsetOf(map);

                ApplyWeather(map, tile, msg.Weather);
                ApplyTemp(map, tile, msg.Temp);
                ApplyPlants(map, offset, msg.Plants);
                ApplyFilth(map, msg.Filth, msg.FilthGone);
                ApplyStacks(map, offset, msg.Stacks);
                ApplyBuilds(map, offset, msg.Builds);

                _handledPackets++;
                LogApplySummary(tile);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " map extra: handle 失败 tile=" + (msg != null ? msg.TileId : -1) +
                             "：" + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>
        /// 10 秒一次的心跳（只在真有写入时打）：镜像端到底落了什么，出问题时靠这一行对账。
        /// 和 MirrorStream 的 "mirror delta applied" 同一个口径。
        /// </summary>
        private static void LogApplySummary(int tile)
        {
            try
            {
                int total = _plantApplied + _filthSpawned + _filthRemoved + _stackApplied + _buildApplied;
                if (total == _lastSummaryTotal)
                {
                    return;
                }
                long now = NowMs();
                if (now - _lastApplySummaryMs < 10000L)
                {
                    return;
                }
                _lastApplySummaryMs = now;
                _lastSummaryTotal = total;
                RimLog.Message(Prefix + " map extra: 已收 " + _handledPackets + " 包（tile=" + tile +
                               "）；累计落地点 植物=" + _plantApplied + " 污渍+" + _filthSpawned +
                               "/-" + _filthRemoved + " 堆叠=" + _stackApplied + " 施工=" + _buildApplied);
            }
            catch
            {
            }
        }

        /// <summary>
        /// 天气：WeatherManager.curWeather 是 public 字段，可直接写（核过，见类注释）。
        /// 同时把 lastWeather 设成旧值、curWeatherAge 设成 TransitionTicks，
        /// 这样 TransitionLerpFactor 正好是 1，画面立刻是新天气，不会从旧天气慢慢插值（那会是假状态）。
        /// </summary>
        private static void ApplyWeather(Map map, int tile, string weatherDefName)
        {
            if (string.IsNullOrEmpty(weatherDefName))
            {
                return;
            }
            try
            {
                WeatherManager wm = map.weatherManager;
                if (wm == null)
                {
                    return;
                }
                WeatherDef def = DefDatabase<WeatherDef>.GetNamedSilentFail(weatherDefName);
                if (def == null)
                {
                    LogThrottled(ref _lastWeatherLogMs, Prefix + " map extra: 天气 def 找不到 weather=" + weatherDefName +
                                                       " tile=" + tile + "（对端版本/Defs 不一致），这一条跳过");
                    return;
                }
                if (wm.curWeather == def)
                {
                    return;
                }
                wm.lastWeather = wm.curWeather;
                wm.curWeather = def;
                wm.curWeatherAge = (int)WeatherManager.TransitionTicks;
            }
            catch (Exception e)
            {
                LogThrottled(ref _lastWeatherLogMs, Prefix + " map extra: 写天气失败 tile=" + tile + "：" + e.Message);
            }
        }

        /// <summary>
        /// 温度：**写不进去**。Verse.MapTemperature.OutdoorTemp 是只读计算属性
        /// （MapTemperature.cs:25-39，直接读 world 的 tileTemperatures），
        /// MapTemperature 里没有任何存温度的可写字段，所以这里只记值 + 节流报一次差异。
        /// 观看端的室外温度本来也会由它自己的 world 快照算出来（同一块 tile、同一个种子），
        /// 差别只在"图主有局部天气/事件改了温度"的时候。
        /// </summary>
        private static void ApplyTemp(Map map, int tile, float temp)
        {
            if (temp == TempSentinel)
            {
                return;
            }
            OwnerTemp[tile] = temp;
            float local;
            if (!TryOutdoorTemp(map, out local))
            {
                return;
            }
            if (Math.Abs(local - temp) <= TempEpsilon)
            {
                return;
            }
            long now = NowMs();
            if (now - _lastTempLogMs < 10000L)
            {
                return;
            }
            _lastTempLogMs = now;
            RimLog.Warning(Prefix + " map extra: 温度只记不写 tile=" + tile + " 图主=" +
                           temp.ToString("F1") + "°C 本端 OutdoorTemp=" + local.ToString("F1") +
                           "°C —— OutdoorTemp 是只读计算属性（Verse.MapTemperature.cs:25-39），" +
                           "MapTemperature 没有可写温度字段，所以镜像图的室外温度改不了。");
        }

        private static void ApplyPlants(Map map, int offset, List<PlantWire> plants)
        {
            if (plants == null || plants.Count == 0)
            {
                return;
            }
            try
            {
                if (map.listerThings == null)
                {
                    return;
                }
                // 一次扫表 + 命中表，别每人一次 FindThingById（O(n·m)）。
                Wanted.Clear();
                for (int i = 0; i < plants.Count; i++)
                {
                    if (plants[i] != null && plants[i].Id > 0)
                    {
                        Wanted.Add(plants[i].Id + offset);
                    }
                }
                if (Wanted.Count == 0)
                {
                    return;
                }
                ScratchPlants.Clear();
                List<Thing> all = map.listerThings.ThingsInGroup(ThingRequestGroup.Plant);
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        Thing t = all[i];
                        if (t == null || t.Destroyed || !Wanted.Contains(t.thingIDNumber))
                        {
                            continue;
                        }
                        Plant p = t as Plant;
                        if (p != null)
                        {
                            ScratchPlants[t.thingIDNumber] = p;
                        }
                    }
                }
                for (int i = 0; i < plants.Count; i++)
                {
                    PlantWire w = plants[i];
                    if (w == null)
                    {
                        continue;
                    }
                    Plant p;
                    if (!ScratchPlants.TryGetValue(w.Id + offset, out p) || p == null || p.Destroyed)
                    {
                        continue;
                    }
                    float growth = w.Growth / 255f;
                    if (Math.Abs(p.Growth - growth) < 0.0001f)
                    {
                        continue;
                    }
                    // 核过：Plant.Growth 有 setter（Plant.cs:89-93），内部 Clamp01。
                    p.Growth = growth;
                    // 生长决定画出来的阶段（Plant.Graphic 读 LifeStage / growthInt），
                    // 不脏化 mesh 就还是旧图 —— 原版自己也是这么脏的（Plant.cs:MapMeshDirty(..., Things)）。
                    if (p.Spawned)
                    {
                        map.mapDrawer.MapMeshDirty(p.Position, MapMeshFlagDefOf.Things);
                    }
                    _plantApplied++;
                }
            }
            catch (Exception e)
            {
                LogThrottled(ref _lastPlantLogMs, Prefix + " map extra: 写植物生长失败：" + e.Message);
            }
        }

        /// <summary>
        /// 污渍：新增的按坐标造，消失的按格号删。
        /// 为什么不用 FilthMaker.TryMakeFilth：它内部 CanMakeFilth 里有
        /// `Rand.Value &gt; terrainDef.GetStatValueAbstract(StatDefOf.FilthMultiplier)` 的**随机拒收**
        /// （FilthMaker.cs:29），镜像上会出现"图主有、我这儿没有"的随机缺口；
        /// 它还会 shouldPropagate 往旁边格子扩散、把厚度加厚 —— 那都是计算。
        /// 所以直接走它内部最后那三行的等价写法：MakeThing + GenSpawn.Spawn（FilthMaker.cs:135-137）。
        /// </summary>
        private static void ApplyFilth(Map map, List<FilthWire> filth, List<int> gone)
        {
            try
            {
                if (filth != null && filth.Count > 0)
                {
                    for (int i = 0; i < filth.Count; i++)
                    {
                        FilthWire w = filth[i];
                        if (w == null || string.IsNullOrEmpty(w.Def))
                        {
                            continue;
                        }
                        try
                        {
                            ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(w.Def);
                            if (def == null || def.filth == null)
                            {
                                LogThrottled(ref _lastDefLogMs, Prefix + " map extra: 污渍 def 不可用 name=" +
                                                                   w.Def + "（对端版本/Defs 不一致），跳过");
                                continue;
                            }
                            IntVec3 cell = new IntVec3(w.X, 0, w.Z);
                            if (!cell.InBounds(map))
                            {
                                continue;
                            }
                            if (HasFilthAt(cell, map, def))
                            {
                                continue;
                            }
                            Filth f = ThingMaker.MakeThing(def) as Filth;
                            if (f == null)
                            {
                                continue;
                            }
                            GenSpawn.Spawn(f, cell, map);
                            _filthSpawned++;
                        }
                        catch (Exception e)
                        {
                            LogThrottled(ref _lastFilthLogMs, Prefix + " map extra: 造污渍失败 def=" + w.Def +
                                                               " cell=" + w.X + "," + w.Z + "：" + e.Message);
                        }
                    }
                }

                if (gone != null && gone.Count > 0)
                {
                    int numCells = map.cellIndices.NumGridCells;
                    for (int i = 0; i < gone.Count; i++)
                    {
                        int index = gone[i];
                        if (index < 0 || index >= numCells)
                        {
                            continue;
                        }
                        try
                        {
                            IntVec3 cell = map.cellIndices.IndexToCell(index);
                            List<Thing> things = map.thingGrid.ThingsListAt(cell);
                            if (things == null)
                            {
                                continue;
                            }
                            for (int t = 0; t < things.Count; t++)
                            {
                                Filth f = things[t] as Filth;
                                if (f == null || f.Destroyed)
                                {
                                    continue;
                                }
                                f.Destroy(DestroyMode.Vanish);
                                _filthRemoved++;
                            }
                        }
                        catch (Exception e)
                        {
                            LogThrottled(ref _lastFilthLogMs, Prefix + " map extra: 删污渍失败 cellIndex=" + index +
                                                               "：" + e.Message);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                LogThrottled(ref _lastFilthLogMs, Prefix + " map extra: 污渍这一批失败：" + e.Message);
            }
        }

        private static void ApplyStacks(Map map, int offset, List<StackWire> stacks)
        {
            if (stacks == null || stacks.Count == 0)
            {
                return;
            }
            try
            {
                if (map.listerThings == null)
                {
                    return;
                }
                Wanted.Clear();
                for (int i = 0; i < stacks.Count; i++)
                {
                    if (stacks[i] != null && stacks[i].Id > 0)
                    {
                        Wanted.Add(stacks[i].Id + offset);
                    }
                }
                if (Wanted.Count == 0)
                {
                    return;
                }
                ScratchThings.Clear();
                List<Thing> all = map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver);
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        Thing t = all[i];
                        if (t == null || t.Destroyed || !Wanted.Contains(t.thingIDNumber))
                        {
                            continue;
                        }
                        ScratchThings[t.thingIDNumber] = t;
                    }
                }
                for (int i = 0; i < stacks.Count; i++)
                {
                    StackWire w = stacks[i];
                    if (w == null || w.Count <= 0)
                    {
                        continue;
                    }
                    Thing t;
                    if (!ScratchThings.TryGetValue(w.Id + offset, out t) || t == null || t.Destroyed)
                    {
                        continue;
                    }
                    if (t.stackCount == w.Count)
                    {
                        continue;
                    }
                    // 核过：Thing.stackCount 是 public int 字段（Thing.cs:27）。
                    t.stackCount = w.Count;
                    if (t.Spawned)
                    {
                        map.mapDrawer.MapMeshDirty(t.Position, MapMeshFlagDefOf.Things);
                    }
                    _stackApplied++;
                }
            }
            catch (Exception e)
            {
                LogThrottled(ref _lastStackLogMs, Prefix + " map extra: 写堆叠数失败：" + e.Message);
            }
        }

        private static void ApplyBuilds(Map map, int offset, List<BuildWire> builds)
        {
            if (builds == null || builds.Count == 0)
            {
                return;
            }
            try
            {
                if (map.listerThings == null)
                {
                    return;
                }
                Wanted.Clear();
                for (int i = 0; i < builds.Count; i++)
                {
                    if (builds[i] != null && builds[i].Id > 0)
                    {
                        Wanted.Add(builds[i].Id + offset);
                    }
                }
                if (Wanted.Count == 0)
                {
                    return;
                }
                ScratchFrames.Clear();
                List<Thing> all = map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame);
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        Thing t = all[i];
                        if (t == null || t.Destroyed || !Wanted.Contains(t.thingIDNumber))
                        {
                            continue;
                        }
                        Frame f = t as Frame;
                        if (f != null)
                        {
                            ScratchFrames[t.thingIDNumber] = f;
                        }
                    }
                }
                for (int i = 0; i < builds.Count; i++)
                {
                    BuildWire w = builds[i];
                    if (w == null)
                    {
                        continue;
                    }
                    Frame f;
                    if (!ScratchFrames.TryGetValue(w.Id + offset, out f) || f == null || f.Destroyed)
                    {
                        continue;
                    }
                    float total;
                    try
                    {
                        total = f.WorkToBuild;
                    }
                    catch
                    {
                        continue;
                    }
                    if (total <= 0f)
                    {
                        continue;
                    }
                    // 核过：Frame.workDone 是 public float 字段（Frame.cs:15），
                    // PercentComplete = workDone / WorkToBuild（Frame.cs:43）是只读的，只能反推 workDone。
                    f.workDone = w.Progress / 255f * total;
                    _buildApplied++;
                }
            }
            catch (Exception e)
            {
                LogThrottled(ref _lastBuildLogMs, Prefix + " map extra: 写施工进度失败：" + e.Message);
            }
        }

        // ---- 小工具 -------------------------------------------------------------------

        private static bool HasFilthAt(IntVec3 cell, Map map, ThingDef def)
        {
            try
            {
                List<Thing> things = cell.GetThingList(map);
                if (things == null)
                {
                    return false;
                }
                for (int i = 0; i < things.Count; i++)
                {
                    Filth f = things[i] as Filth;
                    if (f != null && !f.Destroyed && f.def == def)
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool TryOutdoorTemp(Map map, out float temp)
        {
            temp = 0f;
            try
            {
                if (map == null || map.mapTemperature == null)
                {
                    return false;
                }
                temp = map.mapTemperature.OutdoorTemp;
                return !float.IsNaN(temp) && !float.IsInfinity(temp);
            }
            catch
            {
                return false;
            }
        }

        private static TileState StateOf(int tile)
        {
            TileState st;
            if (!States.TryGetValue(tile, out st))
            {
                st = new TileState();
                States[tile] = st;
            }
            return st;
        }

        private static int TileOf(Map map)
        {
            try
            {
                if (map == null)
                {
                    return -1;
                }
                return map.Tile.Valid ? map.Tile.tileId : -1;
            }
            catch
            {
                return -1;
            }
        }

        private static byte ToByte(float pct)
        {
            if (pct <= 0f)
            {
                return 0;
            }
            if (pct >= 1f)
            {
                return 255;
            }
            int v = (int)Math.Round(pct * 255f);
            if (v < 0)
            {
                v = 0;
            }
            if (v > 255)
            {
                v = 255;
            }
            return (byte)v;
        }

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private static void LogThrottled(ref long slot, string text)
        {
            long now = NowMs();
            if (now - slot < 10000L)
            {
                return;
            }
            slot = now;
            RimLog.Warning(text);
        }
    }
}
