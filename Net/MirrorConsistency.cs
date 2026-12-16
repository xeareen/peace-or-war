using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using LiteNetLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 板块 6：一致性探针。**只报不修**，一行一个字段类。
    ///
    /// 为什么不能整图哈希（方案 §6 的硬约束）：
    ///   `Verse.Thing.GetHashCode()` 返回的就是 `thingIDNumber`（Verse\Thing.cs:1912），
    ///   而镜像图上的东西按 `MapMirror.RenumberThings` 整段重编过号
    ///   （offset = SegmentBase 200000000 + 段号 × 4000000，MapMirror.cs:719-751），
    ///   同一件东西两端号必然不同 → 整图哈希恒不相等，一点信息量都没有。
    ///   所以改成**按字段分桶**：位置分大格、hediff 按 (def, 部位, 严重度档)、
    ///   job / 堆叠 / 生长 / 表现对象按 def，各自算"桶 → 计数"，再比。
    ///
    /// 两端怎么比（这是本文件的核心设计，不看懂这段会误判日志）：
    ///   1. 图主每 <see cref="IntervalMs"/> 抓一份**快照**（分桶计数 + 每个人的位置），
    ///      用 `MirrorStream.RelayBody(tile, 118, ...)` 发给正在看这张图的观看方；
    ///   2. 观看方收到后**立刻**抓自己镜像图的快照，逐字段比对并打日志；
    ///   3. 快照里不带任何 thingIDNumber 作为身份：人用"图主端原始编号"
    ///      （= 本地号 − `MapMirror.OffsetOf(map)`，与 MirrorStream.cs:3276 同一套换算），
    ///      其余东西只留 def 的**纯名字哈希**（见下），两端由 defName 决定，天然一致
    ///      —— 这就是 §6 要的"统一 defName 字典"，不需要 90 号那种 per-packet 名字表。
    ///
    /// 为什么用 `GenText.StableStringHash(defName)` 而**不是** `Def.shortHash`：
    ///   反编译核过（C:\steam\...\Assembly-CSharp.dll，1.7.5028，Def.GiveShortHash）：
    ///     `shortHash = (ushort)(GenText.StableStringHash(defName) % 65535)`，
    ///   撞号时**按加载顺序往后线性探测加一**（`while (num == 0 || takenHashes.Contains(num)) num++;`）。
    ///   也就是说 shortHash 不是 defName 的纯函数：两端的 mod 集合/加载顺序只要差一点，
    ///   撞号之后的一串 def 全都会拿到不同的号。探针不能在这种地基上比对，
    ///   所以这里自己算：`DefId(d) = GenText.StableStringHash(d.defName)`（32 位，纯函数）。
    ///
    /// 为什么需要"churn"（自比基线）：
    ///   两端快照天然差一个 RTT，观测时刻对不齐。拿一个静态容差去兜"这 150 ms 里世界变了多少"
    ///   只能靠拍脑袋。本文件让图主把**自己上一份快照**和这一份的 L1 差（churn）一起发过去：
    ///   "我自己 10 秒里都变了这么多，你那边差这么多属于正常"。世界静止时 churn=0，
    ///   于是探针在该敏感的时候敏感。
    ///
    /// 只读承诺：
    ///   · 不写任何游戏状态、不消耗本端随机流（`Rand.PushState(0x5EED)` / `PopState()` 包住整个抓取）；
    ///   · 只调不产生副作用的方法：`AllPawnsSpawned` / `Position` / `Growth` 的 getter /
    ///     `def.defName`（经 `GenText.StableStringHash` 折成号）/ `JobSync.TryGetJob`；
    ///   · 唯一会碰副作用的是 `MapMirror.OffsetOf`（它的 `OffsetFor` 在段表缺项时会**新分配一段**），
    ///     所以这里按 Map 缓存一次并打日志留证；段表缺项时宁可整块地报 `offset-untrusted` 也不乱比。
    ///
    /// **刻意不纳入校验的字段（别往这里加，理由都验过）**：
    ///   1. `Thing.thingIDNumber`（任何形式）：镜像端按段重编号（MapMirror.cs:719-751），
    ///      同一个东西两端号必然不同；要它一致是 §4 的重建器任务，不是探针能判的。
    ///   2. `pawn.CurJob`（镜像端）：镜像图上没有人跑 AI，`CurJob` 是转移时的残留、有的路径还被
    ///      `StopAll` 清掉 —— 拿它比必然假警。job 一律拿 JobSync 那张只给界面看的表比。
    ///   3. `Hediff_MissingPart`：HealthSync.Wireable 明确不传（HealthSync.cs:274-281），
    ///      镜像端那份是随着整图转移过来的，两端本来就不该一致。
    ///   4. `Hediff.ageTicks / TendTicksLeft`：显示用，HealthSync 直接写；镜像图不 tick 所以它不会漂，
    ///      但它对"看得对不对"没有增量信息（也不在 §6 的清单里）。
    ///   5. 地形 / 屋顶 / 污渍 / 房间温度：格子级全量比是 62500 格 × 每 10 秒，
    ///      而且是"要么全等要么明确相差"的确定性数据 —— 那是 MapRoundTripProbe 与
    ///      MapTransfer 的 sha 在管的事；放进这里只会把开销翻几倍、把日志淹掉。
    ///   6. 需求 / 心情 / 社交：走 MoodSync 的显示表（MoodSync.cs:994-1022），
    ///      镜像端自己的 `needs`/`mindState` 没有真实来源，比了就是比"两边各自的空值"。
    ///   7. 每 pawn 的 `PawnRenderer.EffectersTick` 维持表（方案 §3 的第三条路）：
    ///      挂在 `PawnRenderer` 上，得先反射拿到 renderer 再拿内部表，且 §3 那条通道还没落地；
    ///      本文件只数 `map.effecterMaintainer`（全局维持表）。
    ///
    /// **已知覆盖缺口（会少报，不会误报）**：
    ///   · 镜像端自建的对象（号 &lt; 分段的 offset，例如 GodModeRelay 在镜像图上直接生成的东西）
    ///     在人的位置/job 那两条里会被跳过（拿不到图主号）；
    ///   · 表现对象只有"还活着的"这一层（见 `EventWindowSecs`），已经消失的补不回来；
    ///   · 图主 `MoteCounter.Saturated` 时原版自己就不生成，两端都会少，日志里用 `sat=` 标出来。
    /// </summary>
    internal static class MirrorConsistency
    {
        internal const string Prefix = "[PeaceOrWar]";

        // ================= 线缆 =================

        /// <summary>
        /// 118 号。方案 §1-P3 列的可用号段 117–119 里取一个，**不和现有任何号冲突**
        /// （Net\Messages.cs:28-278 核过：117/118/119 都还没人用；WireRegistry.CombatImplementedLast=116）。
        /// 收包走 `WireRegistry.RegisterBytes`（Session 的链尾 else 会把 ≥79 的未知号转过去，
        /// Session.cs:1946），所以接这个探针不用改 Session.cs 一行。
        /// </summary>
        public const byte MsgId = Ids.MirrorConsistency;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        /// <summary>线缆版本。字段顺序一变就 +1，老版本对端直接丢，别猜。</summary>
        public const byte WireFormatVersion = 1;

        private const int ChunkHeaderBytes = 17;   // ver(1) tile(4) seq(4) idx(2) count(2) total(4)

        /// <summary>单块上限。留在 1023 的 MTU 安全线以内，让 LiteNetLib 不必自己分包
        /// （大包在可靠通道上丢一片就要整包重传，会把世界状态那条流卡住）。</summary>
        private const int MaxChunkBytes = 1000;

        /// <summary>一份快照最多几块。1000×64 = 64 KB，超了说明这张图规模失控，宁可放弃这次探测。</summary>
        private const int MaxChunks = 64;

        // ================= 频率 / 开关 =================

        /// <summary>
        /// 总开关。默认开：探针是"只报不修"的诊断件，只有正在有人看镜像图时才会发包，
        /// 关掉用命令行 `-peaceorwar-consistency=off`，换频率用 `-peaceorwar-consistency=30000`。
        /// </summary>
        public static bool Enabled = true;

        /// <summary>探测周期（真实时间）。10 秒 ≈ 一次全图遍历 + 约 20 KB 上行，见交付说明的开销表。</summary>
        public static int IntervalMs = 10000;

        private const int FallbackRttMs = 100;

        // ================= 容差（每个都写了来源） =================

        /// <summary>
        /// 位置大格边长（格）。250×250 的图上是 32×32 = 1024 个大格。
        /// 选 8 而不是 1：一格的桶会让"走一步"就换个桶，信号全是边界噪声；
        /// 选 8 而容差按格算（见 <see cref="PositionToleranceCells"/>），两件事分开：
        /// 桶给"分布"看，容差判"这个人有没有跑丢"。
        /// </summary>
        private const int PositionBucketCells = 8;

        /// <summary>
        /// 位置容差里的固定余量（tick）。两端 `TicksGame` 同速不同相（方案 §1-P1），
        /// 加上把 RTT 折成 tick 时的向上取整，给 2 tick 兜住。
        /// </summary>
        private const int PositionToleranceSlackTicks = 2;

        private const int PositionToleranceMinCells = 2;

        /// <summary>上限。超过 64 格（一整屏）就没资格叫"位置对上了"，但也不想因为一次卡顿刷 warn。</summary>
        private const int PositionToleranceMaxCells = 64;

        /// <summary>hediff 严重度分档数：每 0.1 点一档。原版伤口的 severity 是"伤害点数"，
        /// 一条枪伤 10~20 点 → 第 100~200 档，`sub` 用一个 byte 装得下（上限 250）。</summary>
        private const int SeverityBuckets = 10;

        /// <summary>
        /// 严重度 ±1 档容差，实现成"同一 (def,部位) 家族内**相邻档位之间的流量**允许 1"。
        /// 为什么不是逐条比：镜像端的 Hediff 对象和图主端不是同一批对象，
        /// 唯一的对齐键是 (def, 部位, 同组序号)（HealthSync.cs:231-251），
        /// 而本探针不想为了对齐去重放那个序号表 —— 于是按档位分布比：
        ///   · 同家族**条数必须相等**（少一条/多一条直接计入 delta，不允许被容差吃掉）；
        ///   · 条数相等时算前缀差 Σ|cum|：一条伤从第 3 档滑到第 4 档只让第 3 个切点出现 |1|，总和 1，
        ///     正好被这一档容差吃掉；两条各自滑一档 = 2 → 报 warn。
        /// </summary>
        private const int HediffFamilyFlowAllowance = 1;

        /// <summary>
        /// 每个 pawn 最多比多少条 hediff。与 `HealthSync.MaxHediffsPerPawn`（HealthSync.cs:119）对齐：
        /// 那是**真截断**（方案 §1-P5），镜像端最多只会收到 40 条，
        /// 所以图主这边也按同样的遍历顺序只取前 40 条 —— 两边口径一致，
        /// 超编的部分单独用 `capped=` 报出来（已知丢失，不算探针失败）。
        /// </summary>
        private const int HediffHardCap = 40;

        /// <summary>植物生长分档：每 10% 一档。</summary>
        private const int GrowthBuckets = 10;

        /// <summary>
        /// 生长分桶的"边缘带"半宽（桶单位）。为什么需要：
        /// 镜像端的生长是 `MapExtraSync` 用 `ToByte(growth)` 写回去的（MapExtraSync.cs:370、833），
        /// 量化步长 1/255 ≈ 0.39%，折成桶 = 0.039 桶；再加上一次同步间隔内图主自己涨的那点。
        /// 落在 10% 边界 ±这个宽度内的植物，两端可能各进一个桶 —— 这种不算不一致，
        /// 单独记进 `edge` 桶（两边都排除在比对之外），于是剩下的桶计数必须**完全相等**，
        /// 不需要给生长留任何模糊容差。
        /// </summary>
        private const float GrowthEdgeGuard = 0.08f;

        /// <summary>边缘带用的 sub 值（正常档位是 0..9，255 空出来做标记）。</summary>
        private const int EdgeSub = 255;

        /// <summary>
        /// 表现对象按 def 比时的计数容差：同一 def 在一段滞后（≤150 ms）内出生/消亡的条数上限。
        /// 表现对象寿命只有 1~3 秒、上限 250 颗（`MoteCounter.Saturated`），
        /// 取 4 是"一帧生成两批"的量级。**这里不用 churn**：10 秒里 mote 的 churn 是几百，
        /// 拿它当容差等于把这层探针关掉。
        /// </summary>
        private const int EventCountSlack = 4;

        /// <summary>
        /// 平均年龄容差（秒）。两端同一 def 的表现对象平均年龄天然差一个 RTT（镜像端的对象生得晚），
        /// 60 TPS 下 150 ms = 0.15 s，取 1 秒给相位、暂停、取整留够余量。
        /// </summary>
        private const float EventAgeSlackSecs = 1.0f;

        /// <summary>
        /// "最近 N 秒"的口径：本探针用"还活着的表现对象"近似"最近生成的"，
        /// 另外把年龄超过这个窗口的单独数进 `stale=`，于是"漏了销毁导致越积越多"这种病
        /// 会以 stale 差的形式出现在日志里，而不是被平均年龄糊过去。
        /// </summary>
        private const float EventWindowSecs = 5.0f;

        /// <summary>job 比对容差：一次 job 切换是"结束一条 + 开始一条"两个事件，
        /// 在 100 ms 状态包 + 一个 RTT 的滞后里最多同时发生两次。</summary>
        private const int JobSlack = 2;

        // churn 豁免的**上限**。为什么必须封顶：churn 是"我自己 10 秒里变了多少"，
        // 在枪战/大搬运时它可以是几百，用它无限豁免等于把这层探针关掉 ——
        // 而"永久少了一条伤/少了一堆物资"正是最该被抓到的病。
        // 封顶之后：小抖动由 churn 吃掉，超过封顶的部分照报 warn。
        private const int PosPresenceChurnCap = 4;      // 人进出：最多豁免 4 人
        private const int HediffChurnCap = 2;           // 伤：最多豁免 2 条
        private const int StackChurnCap = 200;          // 堆叠：最多豁免 200 件（含堆数差）
        private const int GrowthChurnCap = 64;          // 生长：最多豁免 64 棵跨档

        /// <summary>全量遍历上限。超过之后按 `图主号 % stride` 抽样（两端同一规则），
        /// 抽样步长写进快照头，日志里用 `stride=` / `sampled=a/b` 报出来。</summary>
        private const int FullScanLimit = 50000;

        private const int MaxPawnRecs = 8192;

        // ================= 桶布局 =================
        //
        // 9 个桶，8 条日志。item.stack 用两个（堆数 + 件数），事件三个各带 sum（年龄/剩余 tick）。

        private const int BPos = 0;
        private const int BHediff = 1;
        private const int BJob = 2;
        private const int BStackObj = 3;
        private const int BStackUnits = 4;
        private const int BGrowth = 5;
        private const int BMote = 6;
        private const int BFleck = 7;
        private const int BEffecter = 8;
        private const int BucketCount = 9;

        private static readonly bool[] BucketHasSums = { false, false, false, false, false, false, true, true, true };

        // ================= 运行期状态 =================

        private static long _lastProbeMs;
        private static long _lastErrorMs;
        private static long _lastHookLogMs;
        private static bool _parsedArgs;
        private static bool _armedLogged;
        private static int _probeSeq;

        private static readonly Dictionary<int, Snapshot> LastHost = new Dictionary<int, Snapshot>();

        /// <summary>
        /// 收齐但还没比对的图主快照。**不在收包回调里跑遍历**：`OnPacket` 是 LiteNetLib
        /// `PollEvents` 里被调的，那里面做一次 5 万 thing 的扫描会把后面的包一起压住；
        /// 挪到本帧的 Tick 里做（延迟一帧 ≈ 1 tick，已经算进位置容差的 2 tick 余量）。
        /// </summary>
        private static readonly Dictionary<int, Snapshot> Ready = new Dictionary<int, Snapshot>();
        private static readonly Dictionary<int, Pending> Pend = new Dictionary<int, Pending>();
        private static readonly Dictionary<Map, int> Offsets = new Dictionary<Map, int>();
        private static readonly HashSet<int> NoMirrorLogged = new HashSet<int>();

        // ================= 入口 =================

        /// <summary>
        /// 每帧由 `Bootstrap.cs` 的 `Patch_RootPlayUpdate.Postfix` 调（与 HealthSync/JobSync 同一处）。
        /// 内部按真实时间节流到 <see cref="IntervalMs"/>，所以每帧调它没有额外代价。
        /// 第一次调用自己挂 `NetManager.PacketReceived`（118 号走裸钩子，不动现有派发链）。
        /// </summary>
        internal static void Tick()
        {
            // stage 是给 "tick failed" 那一行用的：三段各自的失败原因完全不是一回事
            // （drain=收到的快照解析/巡检、host-probe=抓快照+编码+发包、prune=超时清理），
            // 光有一句 ex.Message 分不出是段里哪一步，日志就得靠猜。
            string stage = "setup";
            try
            {
                ParseArgsOnce();
                if (!Enabled)
                {
                    return;
                }
                EnsureHooked();
                NetManager net = Session.Net;
                if (net == null)
                {
                    // 会话没了：把按地块的静态表收干净（重连后同一块地不能拿着上一局的基线比）。
                    if (LastHost.Count > 0 || Pend.Count > 0 || Offsets.Count > 0 || Ready.Count > 0)
                    {
                        LastHost.Clear();
                        Pend.Clear();
                        Offsets.Clear();
                        Ready.Clear();
                        NoMirrorLogged.Clear();
                    }
                    return;
                }
                if (!Session.IsServer && !Session.IsClient)
                {
                    return;
                }
                if (Current.Game == null || Current.Game.Maps == null)
                {
                    return;
                }
                long now = NowMs;
                // 先把上一帧收到的图主快照比掉（重活放在这里，不在收包回调里）。
                stage = "drain";
                DrainReady();
                if (_lastProbeMs != 0L && now - _lastProbeMs < IntervalMs)
                {
                    return;
                }
                _lastProbeMs = now;
                stage = "host-probe";
                HostProbe(now);
                stage = "prune";
                PrunePending(now);
            }
            catch (Exception e)
            {
                LogThrottled(ref _lastErrorMs, Prefix + " consistency: tick failed [" + stage + "]: " + Where(e));
            }
        }

        private static void ParseArgsOnce()
        {
            if (_parsedArgs)
            {
                return;
            }
            _parsedArgs = true;
            try
            {
                foreach (string arg in Environment.GetCommandLineArgs())
                {
                    if (arg == null || !arg.StartsWith("-peaceorwar-consistency", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    int eq = arg.IndexOf('=');
                    if (eq < 0)
                    {
                        Enabled = true;
                        RimLog.Message(Prefix + " consistency: enabled by command line");
                        continue;
                    }
                    string value = arg.Substring(eq + 1).Trim();
                    if (string.Equals(value, "off", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(value, "0", StringComparison.Ordinal))
                    {
                        Enabled = false;
                        RimLog.Message(Prefix + " consistency: disabled by command line");
                        continue;
                    }
                    int ms;
                    if (int.TryParse(value, out ms) && ms >= 1000)
                    {
                        IntervalMs = ms;
                        Enabled = true;
                        RimLog.Message(Prefix + " consistency: interval=" + ms + "ms by command line");
                    }
                }
            }
            catch
            {
                // 命令行解析失败不许影响会话。
            }
        }

        private static void EnsureHooked()
        {
            // 走 WireRegistry（79 以上号段的既定入口）而不是裸 `NetManager.PacketReceived`：
            //   · Session 的链尾 else 会把不认识的号转给 WireRegistry.Dispatch（Session.cs:1946），
            //     所以注册完就能收到，**不用改 Session.cs 一行**；
            //   · 注册过的号不会再被当成"没人认领"喊 `has no registered handler`（那个噪声会误导排查）。
            // WireRegistry.Clear() 会清注册表（换局/断线时），所以每次 Tick 都问一句，便宜。
            if (WireRegistry.IsRegistered(MsgId))
            {
                return;
            }
            if (WireRegistry.RegisterBytes(MsgId, OnBody, "consistency.probe"))
            {
                LogThrottled(ref _lastHookLogMs, Prefix + " consistency: registered msgId=" + MsgId +
                                                  " (consistency.probe) in WireRegistry");
            }
        }

        // ================= 图主端：抓快照并发出去 =================

        private static void HostProbe(long now)
        {
            List<Map> maps = Current.Game.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                Map map = maps[i];
                if (map == null || map.listerThings == null || map.mapPawns == null || map.info == null)
                {
                    continue;
                }
                if (MapMirror.IsMirror(map))
                {
                    continue;
                }
                int tile = map.Tile.tileId;
                if (tile < 0)
                {
                    continue;
                }
                if (!MirrorStream.HasViewers(tile))
                {
                    continue;   // 没人看这张图：一个字节都不抓、不发。
                }
                Stopwatch sw = Stopwatch.StartNew();
                Snapshot snap = Capture(map, tile, false);
                sw.Stop();
                snap.CaptureMs = (int)sw.ElapsedMilliseconds;
                Snapshot prev;
                if (LastHost.TryGetValue(tile, out prev))
                {
                    ComputeChurn(prev, snap);
                }
                LastHost[tile] = snap;
                byte[] payload = Encode(snap);
                if (payload == null)
                {
                    continue;
                }
                int chunks = SendChunks(tile, payload);
                if (RimLog.DiagOn)
                {
                    RimLog.Message(Prefix + " consistency: host snapshot tile=" + tile +
                                   " pawns=" + snap.PawnList.Count + " things=" + snap.Things +
                                   " bytes=" + payload.Length + " chunks=" + chunks +
                                   " capture=" + snap.CaptureMs + "ms");
                }
            }
        }

        private static int SendChunks(int tile, byte[] payload)
        {
            int count = (payload.Length + MaxChunkBytes - 1) / MaxChunkBytes;
            if (count <= 0)
            {
                return 0;
            }
            if (count > MaxChunks)
            {
                RimLog.Warning(Prefix + " consistency: snapshot too large (" + payload.Length +
                               " bytes, " + count + " chunks > cap " + MaxChunks + "), skipped tile=" + tile);
                return 0;
            }
            int seq = ++_probeSeq;
            int sent = 0;
            for (int idx = 0; idx < count; idx++)
            {
                int off = idx * MaxChunkBytes;
                int len = Math.Min(MaxChunkBytes, payload.Length - off);
                byte[] body = new byte[ChunkHeaderBytes + len];
                // 第 4 个参数是 writable，**这里必须是 true**：这个流是用来往里写块头的。
                // 之前写成 false（从下面 OnBody / Decode 那两处只读分支照抄过来的），
                // `new BinaryWriter(ms)` 在构造时直接抛 ArgumentException("Stream was not writable.")
                // —— 43880 日志里每周期一条的 `consistency: tick failed` 就是它。
                // 注意抛出点在 BinaryWriter 的 ctor，不在本方法的 Write：栈上只看得到 HostProbe→ctor，
                // 所以排查时容易误以为问题在"哪个 Write"，实际是"流的 writable 位"。
                // 目标缓冲是定长的（Capacity == Length），所以块头写完要核一次 Position（见下）。
                using (MemoryStream ms = new MemoryStream(body, 0, body.Length, true, true))
                using (BinaryWriter w = new BinaryWriter(ms))
                {
                    w.Write(WireFormatVersion);
                    w.Write(tile);
                    w.Write(seq);
                    w.Write((ushort)idx);
                    w.Write((ushort)count);
                    w.Write(payload.Length);
                    // 块头到此为止，`ms.Position` 必须正好等于 ChunkHeaderBytes。目标缓冲是定长的
                    // （Capacity == body.Length == 头长 + len），所以两种错法都必须在这里拦住：
                    //   · 头写多了 → 下一句 Write(payload, ...) 会抛 NotSupportedException("not expandable")；
                    //   · 头写少了 → payload 之后的尾巴留 0，对端按错位的字段解析，**没人报错**。
                    // 两种情况都是"加/删了头字段忘了改 ChunkHeaderBytes"，用一句明确的话报出来。
                    long headerEnd = ms.Position;
                    if (headerEnd != ChunkHeaderBytes)
                    {
                        RimLog.Warning(Prefix + " consistency: chunk header is " + headerEnd + " bytes, expected " +
                                       ChunkHeaderBytes + " (tile=" + tile + " idx=" + idx +
                                       ") — header layout changed without updating ChunkHeaderBytes; delta dropped");
                        break;
                    }
                    w.Write(payload, off, len);
                    sent++;
                }
                // 走既有转发：我是主机就按 ViewersByTile 单发，我是客户端就交给主机（由主机再转）。
                MirrorStream.RelayBody(tile, MsgId, body, DeliveryMethod.ReliableOrdered);
            }
            return sent;
        }

        // ================= 观看端：收齐 → 抓自己的 → 比 =================

        private static void OnBody(NetPeer peer, byte[] body)
        {
            try
            {
                if (body == null || body.Length < ChunkHeaderBytes)
                {
                    return;
                }
                byte version;
                int tile;
                int seq;
                ushort idx;
                ushort count;
                int total;
                using (MemoryStream ms = new MemoryStream(body, 0, body.Length, false, true))
                using (BinaryReader r = new BinaryReader(ms))
                {
                    version = r.ReadByte();
                    tile = r.ReadInt32();
                    seq = r.ReadInt32();
                    idx = r.ReadUInt16();
                    count = r.ReadUInt16();
                    total = r.ReadInt32();
                }
                if (version != WireFormatVersion || tile < 0 || count <= 0 || count > MaxChunks ||
                    total <= 0 || total > MaxChunks * MaxChunkBytes || idx >= count)
                {
                    RimLog.Warning(Prefix + " consistency: bad chunk header from " + (peer == null ? "?" : peer.Address.ToString()) +
                                   " v=" + version + " tile=" + tile + " idx=" + idx + "/" + count + " total=" + total);
                    return;
                }
                // 三方拓扑：A 是图主（客户端）、B 是主机、C 在看 A 的图。
                // A 的包只会到 B（MirrorStream.SendToViewers 里 "不是主机就只发主机"），
                // B 既不拥有这块地也没有这块地的镜像 → 这里替 A 转给正在看的人，
                // 否则 C 永远收不到（和 JobSync.Handle 的转发口径一致，JobSync.cs:453-457）。
                if (Session.IsServer && MirrorStream.OwnedMapOf(tile) == null && MirrorStream.MirrorMapOf(tile) == null)
                {
                    MirrorStream.RelayBodyToViewersOf(tile, peer, MsgId, body, DeliveryMethod.ReliableOrdered);
                    return;
                }
                Pending p;
                if (!Pend.TryGetValue(tile, out p) || p.Seq != seq || p.Count != count || p.Total != total)
                {
                    p = new Pending { Seq = seq, Count = count, Total = total, Buf = new byte[total] };
                    Pend[tile] = p;
                }
                p.LastMs = NowMs;
                if (idx < p.Got)
                {
                    return;   // 重复块：可靠通道理论上不会出现，出现了也只是浪费，不推翻已收的。
                }
                if (idx != p.Got)
                {
                    // 可靠有序通道上不该出现空洞；真出现了就整份丢掉，等下一轮（10 秒后）。
                    RimLog.Warning(Prefix + " consistency: chunk gap tile=" + tile + " want=" + p.Got +
                                   " got=" + idx + " — dropped");
                    Pend.Remove(tile);
                    return;
                }
                int at = idx * MaxChunkBytes;
                int len = Math.Min(MaxChunkBytes, total - at);
                if (len <= 0)
                {
                    Pend.Remove(tile);
                    return;
                }
                // 块体长度必须**正好**等于头里声明的 total 算出来的这一段：
                //   · 短了 → 下面 BlockCopy 抛 ArgumentException（原来只能落到 "packet failed" 那句泛泛的话）；
                //   · 长了 → 对端编码和本端不一致（多发的那截会被静默丢掉）。
                // 两种都整份丢掉等下一轮：宁可少一次探测，也不要拿错位的字节去比。
                if (body.Length != ChunkHeaderBytes + len)
                {
                    RimLog.Warning(Prefix + " consistency: chunk size mismatch tile=" + tile +
                                   " idx=" + idx + "/" + count + " body=" + body.Length +
                                   " want=" + (ChunkHeaderBytes + len) + " total=" + total + " — dropped");
                    Pend.Remove(tile);
                    return;
                }
                Buffer.BlockCopy(body, ChunkHeaderBytes, p.Buf, at, len);
                p.Got++;
                if (p.Got < p.Count)
                {
                    return;
                }
                Pend.Remove(tile);
                Snapshot host = Decode(p.Buf, tile);
                if (host != null)
                {
                    host.PayloadBytes = p.Total;
                    // 只留最新一份：慢端积压时旧快照没有比较价值。
                    Ready[tile] = host;
                }
            }
            catch (Exception e)
            {
                LogThrottled(ref _lastErrorMs, Prefix + " consistency: packet failed: " + Where(e));
            }
        }

        private static void DrainReady()
        {
            if (Ready.Count == 0)
            {
                return;
            }
            List<Snapshot> batch = new List<Snapshot>(Ready.Values);
            Ready.Clear();
            for (int i = 0; i < batch.Count; i++)
            {
                HandleHostSnapshot(batch[i]);
            }
        }

        private static void HandleHostSnapshot(Snapshot host)
        {
            Map mirror = MirrorStream.MirrorMapOf(host.Tile);
            if (mirror == null)
            {
                if (NoMirrorLogged.Add(host.Tile))
                {
                    RimLog.Message(Prefix + " consistency: got host snapshot tile=" + host.Tile +
                                   " but no mirror map here — ignored (viewer left the map?)");
                }
                return;
            }
            Stopwatch sw = Stopwatch.StartNew();
            Snapshot mine = Capture(mirror, host.Tile, true);
            sw.Stop();
            mine.CaptureMs = (int)sw.ElapsedMilliseconds;
            Compare(host, mine);
        }

        private static void PrunePending(long now)
        {
            if (Pend.Count == 0)
            {
                return;
            }
            List<int> dead = null;
            foreach (KeyValuePair<int, Pending> pair in Pend)
            {
                if (now - pair.Value.LastMs > 30000L)
                {
                    if (dead == null)
                    {
                        dead = new List<int>();
                    }
                    dead.Add(pair.Key);
                }
            }
            if (dead == null)
            {
                return;
            }
            for (int i = 0; i < dead.Count; i++)
            {
                Pend.Remove(dead[i]);
                RimLog.Warning(Prefix + " consistency: incomplete snapshot expired tile=" + dead[i]);
            }
        }

        // ================= 抓快照（唯一的遍历） =================

        private static Snapshot Capture(Map map, int tile, bool mirrorSide)
        {
            Snapshot s = new Snapshot(tile);
            // 只读承诺：即使下面某个 getter 在某 mod 里偷偷吃了随机，也不会污染本端的随机流。
            Rand.PushState(0x5EED);
            try
            {
                s.Tick = TicksNow();
                int offset = 0;
                if (mirrorSide)
                {
                    offset = OffsetOf(map);
                    if (offset <= 0)
                    {
                        s.OffsetUntrusted = true;
                        RimLog.Warning(Prefix + " consistency: mirror offset unusable on tile=" + tile +
                                       " — 整块地这次不比（见 MapMirror.OffsetOf）");
                        return s;
                    }
                }

                List<Thing> all = map.listerThings != null ? map.listerThings.AllThings : null;
                s.Things = all != null ? all.Count : 0;
                int stride = 1;
                if (s.Things > FullScanLimit)
                {
                    stride = (s.Things + FullScanLimit - 1) / FullScanLimit;
                }
                s.Stride = stride;

                // ---- 人（位置 / job / hediff）----
                IReadOnlyList<Pawn> pawns = map.mapPawns != null ? map.mapPawns.AllPawnsSpawned : null;
                s.Pawns = pawns != null ? pawns.Count : 0;
                if (pawns != null)
                {
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        Pawn p = pawns[i];
                        if (p == null || p.Destroyed || !p.Spawned)
                        {
                            continue;
                        }
                        int hostId = mirrorSide ? p.thingIDNumber - offset : p.thingIDNumber;
                        if (hostId <= 0)
                        {
                            continue;   // 镜像端自己新生成的东西（号 < offset），没有对应的图主号。
                        }
                        if (stride > 1 && hostId % stride != 0)
                        {
                            continue;
                        }
                        PawnRec rec;
                        rec.Id = hostId;
                        IntVec3 pos = p.Position;
                        rec.X = (short)pos.x;
                        rec.Z = (short)pos.z;
                        rec.DefHash = DefId(p.def);
                        rec.JobHash = JobHashOf(p, tile, mirrorSide, hostId);
                        if (s.PawnList.Count < MaxPawnRecs)
                        {
                            s.PawnList.Add(rec);
                        }
                        int bx = pos.x >= 0 ? pos.x / PositionBucketCells : 0;
                        int bz = pos.z >= 0 ? pos.z / PositionBucketCells : 0;
                        if (bx > 255)
                        {
                            bx = 255;
                        }
                        if (bz > 255)
                        {
                            bz = 255;
                        }
                        s.B[BPos].Add((Hash16(p.def) << 16) | (bx << 8) | bz, 0, 1, 0);
                        s.B[BJob].Add(rec.JobHash, 0, 1, 0);
                        CollectHediffs(p, s);
                    }
                }

                // ---- 东西（堆叠 / 植物 / mote）----
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        Thing t = all[i];
                        if (t == null || t.Destroyed)
                        {
                            continue;
                        }
                        Mote mote = t as Mote;
                        if (mote != null)
                        {
                            // mote 必须全量数：镜像端的 mote 是观看端自己造的，号和图主不对应，
                            // 抽样规则（按图主号取模）在这层不成立。
                            s.Sampled++;
                            CollectMote(mote, s);
                            continue;
                        }
                        if (t is Pawn)
                        {
                            continue;   // 人那条路已经走过，别重复计。
                        }
                        int hostId = mirrorSide ? t.thingIDNumber - offset : t.thingIDNumber;
                        if (stride > 1 && hostId % stride != 0)
                        {
                            continue;
                        }
                        s.Sampled++;
                        Plant plant = t as Plant;
                        if (plant != null)
                        {
                            CollectGrowth(plant, s);
                            continue;
                        }
                        if (t.def != null && t.def.category == ThingCategory.Item && t.stackCount > 0 && t.Spawned)
                        {
                            int dh = DefId(t.def);
                            s.B[BStackObj].Add(dh, 0, 1, 0);
                            s.B[BStackUnits].Add(dh, 0, t.stackCount, 0);
                        }
                    }
                }

                s.MoteCount = map.moteCounter != null ? map.moteCounter.MoteCount : 0;
                s.Saturated = map.moteCounter != null && map.moteCounter.Saturated;

                CollectFlecks(map, s);
                CollectEffecters(map, s);
            }
            finally
            {
                Rand.PopState();
            }
            return s;
        }

        private static int JobHashOf(Pawn p, int tile, bool mirrorSide, int hostId)
        {
            if (!mirrorSide)
            {
                try
                {
                    Job job = p.jobs != null ? p.jobs.curJob : null;
                    return job != null ? DefId(job.def) : 0;
                }
                catch
                {
                    return NoData;
                }
            }
            // 镜像端：**绝不能读 pawn.CurJob** —— 镜像图上没有人跑 AI，
            // 那上面挂的是转移时带过来的旧 job（有的路径还被 StopAll 清空），读它必然假警。
            // 唯一正确的对照物是 JobSync 那张"只给界面看"的表（JobSync.cs:501-548）。
            string name;
            int targetId;
            int cx;
            int cz;
            byte pct;
            if (!JobSync.TryGetJob(tile, hostId, out name, out targetId, out cx, out cz, out pct))
            {
                return NoData;
            }
            if (string.IsNullOrEmpty(name))
            {
                return 0;
            }
            // 表里存的就是 defName（JobSync.BuildEntry：e.Job = job.def.defName），
            // 所以这里直接对名字取哈希，和图主端 DefId(job.def) 同一函数、同一结果，
            // 也不需要去 DefDatabase 里查（少一次可能查不到的机会）。
            return NameHash(name);
        }

        private static void CollectHediffs(Pawn p, Snapshot s)
        {
            List<Hediff> hediffs = null;
            try
            {
                hediffs = p.health != null && p.health.hediffSet != null ? p.health.hediffSet.hediffs : null;
            }
            catch
            {
                hediffs = null;
            }
            if (hediffs == null)
            {
                return;
            }
            int added = 0;
            for (int i = 0; i < hediffs.Count; i++)
            {
                Hediff h = hediffs[i];
                if (h == null || h.def == null)
                {
                    continue;
                }
                // 与 HealthSync.Wireable（HealthSync.cs:274-281）同口径：缺肢不传，两端都不算。
                if (h is Hediff_MissingPart)
                {
                    continue;
                }
                if (added >= HediffHardCap)
                {
                    s.HediffCapped++;
                    continue;
                }
                added++;
                int partHash = 0;
                string partName = "";
                try
                {
                    if (h.Part != null && h.Part.def != null)
                    {
                        partHash = Hash16(h.Part.def);
                        partName = h.Part.def.defName;
                    }
                }
                catch
                {
                    partHash = 0;
                }
                int sev = 0;
                try
                {
                    float severity = h.Severity;
                    if (severity < 0f)
                    {
                        severity = 0f;
                    }
                    sev = (int)Math.Floor(severity * SeverityBuckets);
                    if (sev < 0)
                    {
                        sev = 0;
                    }
                    if (sev > 250)
                    {
                        sev = 250;
                    }
                }
                catch
                {
                    sev = 0;
                }
                // def 和部位各折成 16 位塞进一个 key（32 位），档位放 sub。
                // 16 位意味着可能撞号：撞了会把两个家族并成一个，两端口径一致所以不会误报，
                // 但会少分辨力。这里主动检测并报 keys=/coll=，别让读者以为一切正常。
                int key = (Hash16(h.def) << 16) | partHash;
                string pair = h.def.defName + "|" + partName;
                string seen;
                if (s.HediffKeyNames.TryGetValue(key, out seen))
                {
                    if (!string.Equals(seen, pair, StringComparison.Ordinal))
                    {
                        s.HediffKeyCollisions++;
                    }
                }
                else
                {
                    s.HediffKeyNames[key] = pair;
                }
                s.B[BHediff].Add(key, sev, 1, 0);
            }
        }

        private static void CollectGrowth(Plant plant, Snapshot s)
        {
            int dh = plant.def != null ? DefId(plant.def) : 0;
            float growth;
            try
            {
                growth = plant.Growth;
            }
            catch
            {
                return;
            }
            if (growth < 0f)
            {
                growth = 0f;
            }
            if (growth > 1f)
            {
                growth = 1f;
            }
            float scaled = growth * GrowthBuckets;
            int b = (int)Math.Floor(scaled);
            if (b >= GrowthBuckets)
            {
                b = GrowthBuckets - 1;
            }
            float frac = scaled - b;
            if (frac < GrowthEdgeGuard || frac > 1f - GrowthEdgeGuard)
            {
                // 边界带：两端可能各进一档，排除在比对之外（在日志里以 edge= 出现）。
                s.B[BGrowth].Add(dh, EdgeSub, 1, 0);
                s.GrowthEdge++;
                return;
            }
            s.B[BGrowth].Add(dh, b, 1, 0);
        }

        private static void CollectMote(Mote mote, Snapshot s)
        {
            int dh = mote.def != null ? DefId(mote.def) : 0;
            int ageTicks = 0;
            try
            {
                if (mote.def != null && mote.def.mote != null && !mote.def.mote.realTime)
                {
                    ageTicks = s.Tick - mote.spawnTick - mote.pausedTicks;
                }
            }
            catch
            {
                ageTicks = 0;
            }
            if (ageTicks < 0)
            {
                ageTicks = 0;
            }
            if (ageTicks > (int)(EventWindowSecs * 60f))
            {
                s.StaleMotes++;
            }
            s.B[BMote].Add(dh, 0, 1, ageTicks);
        }

        // ---- fleck：原版没有公开计数，只能读 FleckSystemBase<T>.dataRealtime/dataGametime ----

        private static readonly Dictionary<Type, FieldInfo[]> FleckPairCache = new Dictionary<Type, FieldInfo[]>();
        private static readonly Dictionary<Type, FieldInfo> FleckDefFieldCache = new Dictionary<Type, FieldInfo>();
        private static readonly Dictionary<Type, FieldInfo> FleckAgeFieldCache = new Dictionary<Type, FieldInfo>();
        private static bool _fleckReflectLogged;
        private static bool _fleckLoggedOnce;

        private static void CollectFlecks(Map map, Snapshot s)
        {
            FleckManager manager = map.flecks;
            if (manager == null)
            {
                return;
            }
            try
            {
                foreach (FleckSystem sys in manager.Systems)
                {
                    if (sys == null)
                    {
                        continue;
                    }
                    Type st = sys.GetType();
                    FieldInfo f1;
                    FieldInfo f2;
                    EnsureFleckListFields(st, out f1, out f2);
                    CollectFleckList(f1 != null ? f1.GetValue(sys) as IList : null, s);
                    CollectFleckList(f2 != null ? f2.GetValue(sys) as IList : null, s);
                }
            }
            catch (Exception e)
            {
                if (!_fleckReflectLogged)
                {
                    _fleckReflectLogged = true;
                    RimLog.Warning(Prefix + " consistency: fleck reflection failed (" + Where(e) +
                                   ") — event.fleck 这层本轮不报");
                }
            }
        }

        private static void EnsureFleckListFields(Type systemType, out FieldInfo realtime, out FieldInfo gametime)
        {
            // 缓存"这个具体 FleckSystem 类型的两个私有列表字段"：泛型基类 FleckSystemBase<T> 上各一份
            // （反编译 Verse.FleckSystemBase`1 确认字段名 dataRealtime / dataGametime）。
            FieldInfo[] pair;
            if (FleckPairCache.TryGetValue(systemType, out pair))
            {
                realtime = pair[0];
                gametime = pair[1];
                return;
            }
            pair = new FieldInfo[2];
            for (Type t = systemType; t != null; t = t.BaseType)
            {
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(FleckSystemBase<>))
                {
                    pair[0] = t.GetField("dataRealtime", BindingFlags.Instance | BindingFlags.NonPublic);
                    pair[1] = t.GetField("dataGametime", BindingFlags.Instance | BindingFlags.NonPublic);
                    break;
                }
            }
            FleckPairCache[systemType] = pair;
            realtime = pair[0];
            gametime = pair[1];
            if (!_fleckLoggedOnce)
            {
                _fleckLoggedOnce = true;
                RimLog.Message(Prefix + " consistency: fleck lists on " + systemType.Name +
                               " realtime=" + (pair[0] != null ? "ok" : "MISS") +
                               " gametime=" + (pair[1] != null ? "ok" : "MISS"));
            }
        }

        private static void CollectFleckList(IList list, Snapshot s)
        {
            if (list == null || list.Count == 0)
            {
                return;
            }
            for (int i = 0; i < list.Count; i++)
            {
                object item = list[i];
                if (item == null)
                {
                    continue;
                }
                Type et = item.GetType();
                FieldInfo defField;
                if (!FleckDefFieldCache.TryGetValue(et, out defField))
                {
                    defField = et.GetField("def");
                    FleckDefFieldCache[et] = defField;
                    FieldInfo ageTicks = et.GetField("ageTicks");
                    if (ageTicks == null)
                    {
                        ageTicks = et.GetField("ageSecs");
                    }
                    FleckAgeFieldCache[et] = ageTicks;
                }
                FieldInfo af;
                FleckAgeFieldCache.TryGetValue(et, out af);
                int dh = 0;
                FleckDef fd = defField != null ? defField.GetValue(item) as FleckDef : null;
                if (fd != null)
                {
                    dh = DefId(fd);
                }
                int age = 0;
                if (af != null)
                {
                    object v = af.GetValue(item);
                    if (v is int)
                    {
                        age = (int)v;
                    }
                    else if (v is float)
                    {
                        age = (int)((float)v * 60f);
                    }
                }
                if (age < 0)
                {
                    age = 0;
                }
                if (age > (int)(EventWindowSecs * 60f))
                {
                    s.StaleFlecks++;
                }
                s.B[BFleck].Add(dh, 0, 1, age);
            }
        }

        // ---- effecter：EffecterMaintainer.maintainedEffecters 是 private，反射读 ----

        private static FieldInfo _effecterListField;
        private static FieldInfo _maintainedEffecterField;
        private static bool _effecterReflectTried;

        private static void CollectEffecters(Map map, Snapshot s)
        {
            EffecterMaintainer maintainer = map.effecterMaintainer;
            if (maintainer == null)
            {
                return;
            }
            try
            {
                if (!_effecterReflectTried)
                {
                    _effecterReflectTried = true;
                    _effecterListField = typeof(EffecterMaintainer).GetField("maintainedEffecters",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    _maintainedEffecterField = typeof(EffecterMaintainer.MaintainedEffecter).GetField("Effecter");
                    RimLog.Message(Prefix + " consistency: effecter list field " +
                                   (_effecterListField != null ? "ok" : "MISS") + " / item field " +
                                   (_maintainedEffecterField != null ? "ok" : "MISS"));
                }
                if (_effecterListField == null || _maintainedEffecterField == null)
                {
                    return;
                }
                IList list = _effecterListField.GetValue(maintainer) as IList;
                if (list == null)
                {
                    return;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    object boxed = list[i];
                    if (boxed == null)
                    {
                        continue;
                    }
                    Effecter eff = _maintainedEffecterField.GetValue(boxed) as Effecter;
                    if (eff == null || eff.def == null)
                    {
                        continue;
                    }
                    int left = eff.ticksLeft;
                    if (left < 0)
                    {
                        left = 0;
                    }
                    s.B[BEffecter].Add(DefId(eff.def), 0, 1, left);
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " consistency: effecter reflection failed: " + Where(e));
            }
        }

        // ================= 比对 =================

        private static void Compare(Snapshot host, Snapshot mine)
        {
            if (host.OffsetUntrusted || mine.OffsetUntrusted)
            {
                RimLog.Warning(Prefix + " consistency field=all buckets=0 host=- mirror=- delta=1 " +
                               "reason=offset-untrusted tile=" + host.Tile + " verdict=warn");
                return;
            }
            int warns = 0;
            int tol = PositionToleranceCells();
            bool diag = RimLog.DiagOn;

            // ---------- 1. pawn.pos ----------
            Dictionary<int, PawnRec> hostById = new Dictionary<int, PawnRec>(host.PawnList.Count);
            for (int i = 0; i < host.PawnList.Count; i++)
            {
                hostById[host.PawnList[i].Id] = host.PawnList[i];
            }
            Dictionary<int, PawnRec> mineById = new Dictionary<int, PawnRec>(mine.PawnList.Count);
            for (int i = 0; i < mine.PawnList.Count; i++)
            {
                mineById[mine.PawnList[i].Id] = mine.PawnList[i];
            }
            int miss = 0;
            int extra = 0;
            int moved = 0;
            StringBuilder worst = new StringBuilder();
            for (int i = 0; i < host.PawnList.Count; i++)
            {
                PawnRec h = host.PawnList[i];
                PawnRec m;
                if (!mineById.TryGetValue(h.Id, out m))
                {
                    miss++;
                    continue;
                }
                int d = Math.Max(Math.Abs(h.X - m.X), Math.Abs(h.Z - m.Z));
                if (d > tol)
                {
                    moved++;
                    if (diag && worst.Length < 160)
                    {
                        worst.Append(" id=").Append(h.Id).Append("d=").Append(d);
                    }
                }
            }
            foreach (KeyValuePair<int, PawnRec> pair in mineById)
            {
                if (!hostById.ContainsKey(pair.Key))
                {
                    extra++;
                }
            }
            int presenceAllow = host.ChurnPawnPresence > 0 ? Math.Min(host.ChurnPawnPresence, PosPresenceChurnCap) : 0;
            int posDelta = moved + Math.Max(0, miss + extra - presenceAllow);
            warns += Emit("pawn.pos", host.B[BPos].Counts.Count, host.B[BPos].Sig(), mine.B[BPos].Sig(), posDelta,
                "churn=" + host.ChurnPawnPresence + " tol=" + tol + " miss=" + miss + " extra=" + extra +
                " stride=" + host.Stride + " sampled=" + (host.PawnList.Count) + "/" + host.Pawns +
                (worst.Length > 0 ? " worst=" + worst.ToString().Trim() : ""));

            // ---------- 2. pawn.hediff ----------
            int hediffRaw = CompareHediff(host.B[BHediff], mine.B[BHediff]);
            int hediffAllow = Math.Min(Math.Max(0, host.Churn[BHediff]), HediffChurnCap);
            int hediffDelta = Math.Max(0, hediffRaw - hediffAllow);
            warns += Emit("pawn.hediff", host.B[BHediff].Counts.Count, host.B[BHediff].Sig(), mine.B[BHediff].Sig(),
                hediffDelta,
                "raw=" + hediffRaw + " churn=" + Math.Max(0, host.Churn[BHediff]) + " allow=" + hediffAllow +
                " tol=flow±" + HediffFamilyFlowAllowance +
                " capped=" + host.HediffCapped + " coll=" + mine.HediffKeyCollisions +
                " mirrorB=" + mine.B[BHediff].Counts.Count);

            // ---------- 3. pawn.job ----------
            int jobDiff = 0;
            int jobNoData = 0;
            StringBuilder jobWorst = new StringBuilder();
            for (int i = 0; i < host.PawnList.Count; i++)
            {
                PawnRec h = host.PawnList[i];
                PawnRec m;
                if (!mineById.TryGetValue(h.Id, out m))
                {
                    continue;   // 人的有无在上一条已经记过，别双记。
                }
                if (m.JobHash == NoData || h.JobHash == NoData)
                {
                    jobNoData++;
                    continue;
                }
                if (h.JobHash != m.JobHash)
                {
                    jobDiff++;
                    if (diag && jobWorst.Length < 160)
                    {
                        jobWorst.Append(" id=").Append(h.Id).Append(" h=").Append(HashText(h.JobHash))
                            .Append(" m=").Append(HashText(m.JobHash));
                    }
                }
            }
            int jobDelta = Math.Max(0, jobDiff - JobSlack);
            warns += Emit("pawn.job", host.B[BJob].Counts.Count, host.B[BJob].Sig(), mine.B[BJob].Sig(), jobDelta,
                "churn=" + Math.Max(0, host.Churn[BJob]) + " tol=" + JobSlack + " diff=" + jobDiff +
                " nodata=" + jobNoData + (jobWorst.Length > 0 ? " worst=" + jobWorst.ToString().Trim() : ""));

            // ---------- 4. item.stack ----------
            int stackObj = L1(host.B[BStackObj], mine.B[BStackObj]);
            int stackUnits = L1(host.B[BStackUnits], mine.B[BStackUnits]);
            int stackChurnRaw = Math.Max(0, host.Churn[BStackObj]) + Math.Max(0, host.Churn[BStackUnits]);
            int stackChurn = Math.Min(stackChurnRaw, StackChurnCap);
            int stackDelta = Math.Max(0, stackObj + stackUnits - stackChurn);
            warns += Emit("item.stack", host.B[BStackObj].Counts.Count + host.B[BStackUnits].Counts.Count,
                Combine(host.B[BStackObj].Sig(), host.B[BStackUnits].Sig()),
                Combine(mine.B[BStackObj].Sig(), mine.B[BStackUnits].Sig()),
                stackDelta,
                "churn=" + stackChurnRaw + " allow=" + stackChurn + " stacks=" + stackObj + " units=" + stackUnits);

            // ---------- 5. plant.growth ----------
            int growEdge = 0;
            int growRaw = L1Excluding(host.B[BGrowth], mine.B[BGrowth], EdgeSub, out growEdge);
            int growChurn = Math.Min(Math.Max(0, host.Churn[BGrowth]), GrowthChurnCap);
            int growDelta = Math.Max(0, growRaw - growChurn);
            warns += Emit("plant.growth", host.B[BGrowth].Counts.Count, host.B[BGrowth].Sig(), mine.B[BGrowth].Sig(),
                growDelta,
                "raw=" + growRaw + " churn=" + Math.Max(0, host.Churn[BGrowth]) + " allow=" + growChurn +
                " edge=" + growEdge + " guard=" + GrowthEdgeGuard.ToString("0.###"));

            // ---------- 6~8. 事件层 ----------
            warns += EmitEvent("event.mote", host, mine, BMote, "sat=" + (host.Saturated ? 1 : 0) +
                                                              "/" + (mine.Saturated ? 1 : 0) +
                                                              " stale=" + host.StaleMotes + "/" + mine.StaleMotes +
                                                              " counter=" + host.MoteCount + "/" + mine.MoteCount);
            warns += EmitEvent("event.fleck", host, mine, BFleck, "stale=" + host.StaleFlecks + "/" + mine.StaleFlecks);
            warns += EmitEvent("event.effecter", host, mine, BEffecter, "avgLeftTicks");

            // 日志口径（用户要求）：`-peaceorwar-diag` 关着时**只报 warn**，别把一局刷成几千行。
            // 唯一的例外是"第一次真的比完一整轮"打一行：没有这行，日志里分不清
            // "探针没跑 / 跑了但两端全对"，而这两件事的排查方向完全相反。
            if (warns > 0 || diag || !_armedLogged)
            {
                _armedLogged = true;
                RimLog.Message(Prefix + " consistency probe tile=" + host.Tile +
                               " hostTick=" + host.Tick + " mirrorTick=" + mine.Tick +
                               " skew=" + (mine.Tick - host.Tick) + " pawns=" + mine.Pawns +
                               " things=" + host.Things + "/" + mine.Things +
                               " sampled=" + host.Sampled + "/" + mine.Sampled +
                               " stride=" + host.Stride + "/" + mine.Stride +
                               " tol=" + tol + " fields=8 warns=" + warns +
                               " bytes=" + host.PayloadBytes + " captureMs=" + mine.CaptureMs);
            }
        }

        private static int EmitEvent(string field, Snapshot host, Snapshot mine, int bucket, string extra)
        {
            Bucket hb = host.B[bucket];
            Bucket mb = mine.B[bucket];
            int countDelta = 0;
            int ageBad = 0;
            List<long> keys = Union(hb, mb);
            for (int i = 0; i < keys.Count; i++)
            {
                long k = keys[i];
                int hc = hb.Count(k);
                int mc = mb.Count(k);
                int diff = Math.Abs(hc - mc) - EventCountSlack;
                if (diff > 0)
                {
                    countDelta += diff;
                }
                if (hc > 0 && mc > 0)
                {
                    long hs = hb.Sum(k);
                    long mSum = mb.Sum(k);
                    float hAvg = (float)hs / hc;
                    float mAvg = (float)mSum / mc;
                    if (Math.Abs(hAvg - mAvg) > EventAgeSlackSecs * 60f)
                    {
                        ageBad++;
                    }
                }
            }
            int delta = countDelta + ageBad;
            return Emit(field, hb.Counts.Count, hb.Sig(), mb.Sig(), delta,
                extra + " count=" + countDelta + " age=" + ageBad + " tol=" + EventCountSlack + "/" +
                EventAgeSlackSecs.ToString("0.#") + "s");
        }

        private static int CompareHediff(Bucket host, Bucket mine)
        {
            // 家族 = (def 号 << 16 | 部位号)；档位 = sub。
            //
            // 判据分两步，顺序不能换：
            //   1. 先比**条数**。同一 (def,部位) 上少一条/多一条是硬伤，直接计入 delta ——
            //      不能靠下面的"滑档容差"糊过去；
            //   2. 条数相等时，才算"两边的档位分布差几格"。用前缀差 Σ|cum|：
            //      一条伤从第 3 档滑到第 4 档只让第 3 个切点出现 |1|，总和 = 1；
            //      两条各自滑一档 = 2。所以容差 1 恰好等于"容一次滑档"（严重度 ±1 档）。
            Dictionary<int, int[]> hostFam = Family(host);
            Dictionary<int, int[]> mineFam = Family(mine);
            int delta = 0;
            foreach (KeyValuePair<int, int[]> pair in hostFam)
            {
                int[] m;
                if (!mineFam.TryGetValue(pair.Key, out m))
                {
                    delta += Total(pair.Value);
                    continue;
                }
                int hTot = Total(pair.Value);
                int mTot = Total(m);
                if (hTot != mTot)
                {
                    delta += Math.Abs(hTot - mTot);
                    continue;
                }
                int cum = 0;
                int flow = 0;
                for (int i = 0; i < pair.Value.Length; i++)
                {
                    cum += pair.Value[i] - m[i];
                    flow += Math.Abs(cum);
                }
                delta += Math.Max(0, flow - HediffFamilyFlowAllowance);
            }
            foreach (KeyValuePair<int, int[]> pair in mineFam)
            {
                if (hostFam.ContainsKey(pair.Key))
                {
                    continue;
                }
                delta += Total(pair.Value);
            }
            return delta;
        }

        private static int Total(int[] arr)
        {
            int n = 0;
            for (int i = 0; i < arr.Length; i++)
            {
                n += arr[i];
            }
            return n;
        }

        private static Dictionary<int, int[]> Family(Bucket b)
        {
            Dictionary<int, int[]> fam = new Dictionary<int, int[]>();
            foreach (KeyValuePair<long, int> pair in b.Counts)
            {
                int key = (int)(pair.Key >> 8);
                int sub = (int)(pair.Key & 0xFF);
                if (sub > 250)
                {
                    sub = 250;
                }
                int[] arr;
                if (!fam.TryGetValue(key, out arr))
                {
                    arr = new int[251];
                    fam[key] = arr;
                }
                arr[sub] += pair.Value;
            }
            return fam;
        }

        private static int Flow(int[] host, int[] mine)
        {
            int cum = 0;
            int total = 0;
            for (int i = 0; i < host.Length; i++)
            {
                cum += host[i] - mine[i];
                total += Math.Abs(cum);
            }
            return total;
        }

        // ================= 线缆编解码 =================

        private static byte[] Encode(Snapshot s)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream())
                {
                    // leaveOpen: true —— `BinaryWriter(Stream)` 默认 leaveOpen=false，那个重载的
                    // Dispose() 会**连带关掉底层流**。下面 dispose 之后只用 ms.ToArray()，
                    // 而 MemoryStream 关掉之后 ToArray/GetBuffer 仍然可用（实测；抛
                    // UnauthorizedAccessException 的是 publiclyVisible=false 那种，不是"已关闭"），
                    // 真正会炸的是再往流里写（ObjectDisposedException）。
                    // 也就是说原写法能跑，但正确性押在"MemoryStream 关了以后哪些方法还容忍"上。
                    // 显式 leaveOpen 之后，"用完就关、关了还用"这一类在本文件里一处都不剩。
                    using (BinaryWriter w = new BinaryWriter(ms, Encoding.UTF8, true))
                    {
                        w.Write(s.Tile);
                        w.Write(s.Tick);
                        w.Write(s.Things);
                        w.Write(s.Stride);
                        w.Write(s.Pawns);
                        w.Write(s.MoteCount);
                        w.Write(s.Saturated ? (byte)1 : (byte)0);
                        w.Write(s.HediffCapped);
                        w.Write(s.GrowthEdge);
                        w.Write(s.StaleMotes);
                        w.Write(s.StaleFlecks);
                        w.Write(s.ChurnPawnPresence);
                        w.Write(s.PawnList.Count);
                        for (int i = 0; i < s.PawnList.Count; i++)
                        {
                            PawnRec r = s.PawnList[i];
                            w.Write(r.Id);
                            w.Write(r.X);
                            w.Write(r.Z);
                            w.Write(r.DefHash);
                            w.Write(r.JobHash);
                        }
                        for (int bi = 0; bi < BucketCount; bi++)
                        {
                            Bucket b = s.B[bi];
                            List<long> keys = b.SortedKeys();
                            w.Write((ushort)Math.Min(keys.Count, 65535));
                            int written = 0;
                            for (int i = 0; i < keys.Count && written < 65535; i++, written++)
                            {
                                long k = keys[i];
                                w.Write((int)(k >> 8));
                                w.Write((byte)(k & 0xFF));
                                w.Write((ushort)Math.Min(b.Count(k), 65535));
                                if (b.HasSums)
                                {
                                    w.Write(b.Sum(k));
                                }
                            }
                            w.Write(s.Churn[bi]);
                        }
                    }
                    return ms.ToArray();
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " consistency: encode failed: " + Where(e));
                return null;
            }
        }

        private static Snapshot Decode(byte[] payload, int tile)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream(payload, 0, payload.Length, false, true))
                using (BinaryReader r = new BinaryReader(ms))
                {
                    int t = r.ReadInt32();
                    if (t != tile)
                    {
                        RimLog.Warning(Prefix + " consistency: tile mismatch in payload (" + t + " vs " + tile + ")");
                        return null;
                    }
                    Snapshot s = new Snapshot(tile);
                    s.Tick = r.ReadInt32();
                    s.Things = r.ReadInt32();
                    s.Stride = r.ReadInt32();
                    s.Pawns = r.ReadInt32();
                    s.MoteCount = r.ReadInt32();
                    s.Saturated = r.ReadByte() != 0;
                    s.HediffCapped = r.ReadInt32();
                    s.GrowthEdge = r.ReadInt32();
                    s.StaleMotes = r.ReadInt32();
                    s.StaleFlecks = r.ReadInt32();
                    s.ChurnPawnPresence = r.ReadInt32();
                    if (s.Stride <= 0)
                    {
                        s.Stride = 1;
                    }
                    int pawnCount = r.ReadInt32();
                    if (pawnCount < 0 || pawnCount > MaxPawnRecs)
                    {
                        RimLog.Warning(Prefix + " consistency: bad pawn count " + pawnCount);
                        return null;
                    }
                    for (int i = 0; i < pawnCount; i++)
                    {
                        PawnRec rec;
                        rec.Id = r.ReadInt32();
                        rec.X = r.ReadInt16();
                        rec.Z = r.ReadInt16();
                        rec.DefHash = r.ReadInt32();
                        rec.JobHash = r.ReadInt32();
                        s.PawnList.Add(rec);
                    }
                    for (int bi = 0; bi < BucketCount; bi++)
                    {
                        int n = r.ReadUInt16();
                        Bucket b = s.B[bi];
                        for (int i = 0; i < n; i++)
                        {
                            int key = r.ReadInt32();
                            int sub = r.ReadByte();
                            int count = r.ReadUInt16();
                            long sum = b.HasSums ? r.ReadInt64() : 0L;
                            b.Add(key, sub, count, sum);
                        }
                        s.Churn[bi] = r.ReadInt32();
                    }
                    return s;
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " consistency: decode failed tile=" + tile + ": " + Where(e));
                return null;
            }
        }

        // ================= churn（图主自比） =================

        private static void ComputeChurn(Snapshot prev, Snapshot now)
        {
            for (int i = 0; i < BucketCount; i++)
            {
                now.Churn[i] = L1(prev.B[i], now.B[i]);
            }
            HashSet<int> before = new HashSet<int>();
            for (int i = 0; i < prev.PawnList.Count; i++)
            {
                before.Add(prev.PawnList[i].Id);
            }
            int sym = 0;
            HashSet<int> after = new HashSet<int>();
            for (int i = 0; i < now.PawnList.Count; i++)
            {
                int id = now.PawnList[i].Id;
                after.Add(id);
                if (!before.Contains(id))
                {
                    sym++;
                }
            }
            foreach (int id in before)
            {
                if (!after.Contains(id))
                {
                    sym++;
                }
            }
            now.ChurnPawnPresence = sym;
        }

        // ================= 小工具 =================

        /// <summary>
        /// def 的跨端身份：`GenText.StableStringHash(defName)`。
        /// 纯函数、与加载顺序无关（对照 `Def.GiveShortHash` 的探测式分配，见类头说明）。
        /// </summary>
        private static int DefId(Def def)
        {
            if (def == null || def.defName == null)
            {
                return 0;
            }
            return NameHash(def.defName);
        }

        private static int NameHash(string name)
        {
            int h = GenText.StableStringHash(name);
            return h == NoData ? NoData - 1 : h;
        }

        /// <summary>折成 16 位，只给"一个 key 里要塞两个 def"的场合（位置、hediff 部位）。</summary>
        private static int Hash16(Def def)
        {
            uint h = (uint)DefId(def);
            return (int)((h ^ (h >> 16)) & 0xFFFFu);
        }

        private static int PositionToleranceCells()
        {
            int rtt = Session.LastRttMs > 0 ? Session.LastRttMs : FallbackRttMs;
            float rate = 1f;
            try
            {
                if (Find.TickManager != null)
                {
                    rate = Find.TickManager.TickRateMultiplier;
                }
            }
            catch
            {
                rate = 1f;
            }
            if (rate < 1f)
            {
                rate = 1f;
            }
            // 位移上界 = 滞后 tick 数 × 1 格/tick：
            //   · 一 tick 最多进一格 —— Pawn_PathFollower.PatherTick 里 `if (nextCellCostLeft <= 0f) TryEnterNextPathCell()`
            //     （反编译 C:\steam\steamapps\common\RimWorld\Assembly-CSharp.dll，1.7.5028）；
            //   · RTT 覆盖两段滞后：镜像端位置流（MirrorStream.cs:3524 直接写 p.Position）+ 本探针的快照；
            //   · 倍速会让同样 150 ms 走掉更多 tick，所以乘 TickRateMultiplier。
            int lagTicks = (int)Math.Ceiling(rtt / 1000f * 60f * rate);
            int tol = lagTicks + PositionToleranceSlackTicks;
            if (tol < PositionToleranceMinCells)
            {
                tol = PositionToleranceMinCells;
            }
            if (tol > PositionToleranceMaxCells)
            {
                tol = PositionToleranceMaxCells;
            }
            return tol;
        }

        private static int OffsetOf(Map map)
        {
            int offset;
            if (Offsets.TryGetValue(map, out offset))
            {
                return offset;
            }
            int computed = 0;
            try
            {
                computed = MapMirror.OffsetOf(map);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " consistency: MapMirror.OffsetOf failed: " + Where(e));
                computed = 0;
            }
            Offsets[map] = computed;
            RimLog.Message(Prefix + " consistency: mirror id offset tile=" + map.Tile.tileId +
                           " offset=" + computed);
            return computed;
        }

        private static int TicksNow()
        {
            try
            {
                if (Current.Game == null || Find.TickManager == null)
                {
                    return 0;
                }
                return Find.TickManager.TicksGame;
            }
            catch
            {
                return 0;
            }
        }

        private static int Emit(string field, int buckets, uint hostSig, uint mirrorSig, int delta, string extra)
        {
            bool warn = delta > 0;
            string line = Prefix + " consistency field=" + field + " buckets=" + buckets +
                          " host=" + SigText(hostSig) + " mirror=" + SigText(mirrorSig) +
                          " delta=" + delta + (string.IsNullOrEmpty(extra) ? "" : " " + extra) +
                          " verdict=" + (warn ? "warn" : "ok");
            if (warn)
            {
                RimLog.Warning(line);
            }
            else if (RimLog.DiagOn)
            {
                RimLog.Message(line);
            }
            return warn ? 1 : 0;
        }

        private static string SigText(uint sig)
        {
            return sig.ToString("x8");
        }

        private static uint Combine(uint a, uint b)
        {
            unchecked
            {
                uint h = 2166136261u;
                h = (h ^ a) * 16777619u;
                h = (h ^ b) * 16777619u;
                return h;
            }
        }

        private static string HashText(int hash)
        {
            if (hash == NoData)
            {
                return "nodata";
            }
            if (hash == 0)
            {
                return "idle";
            }
            return "#" + hash.ToString("x8");
        }

        private static int L1(Bucket a, Bucket b)
        {
            int total = 0;
            foreach (KeyValuePair<long, int> pair in a.Counts)
            {
                total += Math.Abs(pair.Value - b.Count(pair.Key));
            }
            foreach (KeyValuePair<long, int> pair in b.Counts)
            {
                if (!a.Counts.ContainsKey(pair.Key))
                {
                    total += pair.Value;
                }
            }
            return total;
        }

        private static int L1Excluding(Bucket a, Bucket b, int excludeSub, out int excluded)
        {
            excluded = 0;
            int total = 0;
            foreach (KeyValuePair<long, int> pair in a.Counts)
            {
                int sub = (int)(pair.Key & 0xFF);
                if (sub == excludeSub)
                {
                    excluded += pair.Value;
                    continue;
                }
                total += Math.Abs(pair.Value - b.Count(pair.Key));
            }
            foreach (KeyValuePair<long, int> pair in b.Counts)
            {
                int sub = (int)(pair.Key & 0xFF);
                if (sub == excludeSub)
                {
                    continue;
                }
                if (!a.Counts.ContainsKey(pair.Key))
                {
                    total += pair.Value;
                }
            }
            return total;
        }

        private static List<long> Union(Bucket a, Bucket b)
        {
            List<long> keys = new List<long>(a.Counts.Count + b.Counts.Count);
            foreach (KeyValuePair<long, int> pair in a.Counts)
            {
                keys.Add(pair.Key);
            }
            foreach (KeyValuePair<long, int> pair in b.Counts)
            {
                if (!a.Counts.ContainsKey(pair.Key))
                {
                    keys.Add(pair.Key);
                }
            }
            return keys;
        }

        private static long NowMs
        {
            get { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
        }

        private static void LogThrottled(ref long lastMs, string text)
        {
            long now = NowMs;
            if (now - lastMs < 30000L)
            {
                return;
            }
            lastMs = now;
            RimLog.Message(text);
        }

        /// <summary>
        /// 报错行的正文：**异常类型 + 抛出的那个方法** + 消息。
        /// 为什么不能只打 ex.Message：这次 `Stream was not writable.` 抛出的是
        /// `BinaryWriter` 的**构造器**，栈上根本看不到本类的 Write —— 只凭这句话要在一堆
        /// MemoryStream 里逐个猜；带上 ctor 名字一眼就能指到"那是写给写用的流"。
        /// Unity Mono 不带本地化资源，所以真机日志里这句永远是英文。
        /// </summary>
        private static string Where(Exception e)
        {
            Exception inner = e;
            while (inner != null && inner.InnerException != null)
            {
                inner = inner.InnerException;
            }
            if (inner == null)
            {
                return "?";
            }
            string site = null;
            try
            {
                MethodBase m = inner.TargetSite;
                if (m != null)
                {
                    site = (m.DeclaringType != null ? m.DeclaringType.Name + "." : "") + m.Name;
                }
                else if (!string.IsNullOrEmpty(inner.StackTrace))
                {
                    // 跨线程/委托里抛的没有 TargetSite，退一格拿栈的第一行。
                    string st = inner.StackTrace;
                    int nl = st.IndexOf('\n');
                    site = (nl > 0 ? st.Substring(0, nl) : st).Trim();
                }
            }
            catch
            {
                // 报错路径上不许再抛一次：拿不到栈帧就只留类型 + 消息。
            }
            return inner.GetType().Name + (string.IsNullOrEmpty(site) ? "" : " at " + site) + ": " + inner.Message;
        }

        /// <summary>
        /// job 那条路上"不知道"的哨兵：镜像端还没收到这个人的工作包。
        /// -1 不会和任何 defName 的哈希冲突（哈希是 32 位 int，NameHash 还额外避让了 -1）。
        /// </summary>
        private const int NoData = -1;

        // ================= 数据结构 =================

        private struct PawnRec
        {
            public int Id;          // 图主端原始编号
            public short X;
            public short Z;
            public int DefHash;     // DefId(def)：defName 的纯哈希，两端一致
            public int JobHash;     // 0 = 闲着，NoData(-1) = 镜像端没有这条数据（JobSync 表里还没有）
        }

        private sealed class Snapshot
        {
            public int Tile;
            public int Tick;
            public int Things;
            public int Stride = 1;
            public int Pawns;
            public int MoteCount;
            public bool Saturated;
            public int HediffCapped;
            public int GrowthEdge;
            public int StaleMotes;
            public int StaleFlecks;
            public int HediffKeyCollisions;
            /// <summary>hediff 家族 key → "def|部位" 原文，只用来发现 16 位撞号（每个家族一次，量很小）。</summary>
            public readonly Dictionary<int, string> HediffKeyNames = new Dictionary<int, string>();
            public int ChurnPawnPresence;
            public int CaptureMs;
            public int PayloadBytes;
            public bool OffsetUntrusted;
            public int Sampled;
            public readonly List<PawnRec> PawnList = new List<PawnRec>();
            public readonly Bucket[] B = new Bucket[BucketCount];
            public readonly int[] Churn = new int[BucketCount];

            public Snapshot(int tile)
            {
                Tile = tile;
                for (int i = 0; i < BucketCount; i++)
                {
                    B[i] = new Bucket(BucketHasSums[i]);
                    Churn[i] = -1;
                }
            }
        }

        private sealed class Pending
        {
            public int Seq;
            public int Count;
            public int Total;
            public int Got;
            public long LastMs;
            public byte[] Buf;
        }

        /// <summary>
        /// 一个字段类的分桶计数。key 打包成 (uint key32 &lt;&lt; 8 | sub)：
        /// 高 32 位放 def 号 / (def&lt;&lt;16|部位) / (def&lt;&lt;16|格)，低 8 位放档位。
        /// 计数在线缆上按 ushort 传（单桶 65535 封顶，两端同一封顶，因此大数仍然可比）。
        /// </summary>
        private sealed class Bucket
        {
            private readonly bool _sums;
            public readonly Dictionary<long, int> Counts = new Dictionary<long, int>();
            public readonly Dictionary<long, long> Sums;

            public Bucket(bool sums)
            {
                _sums = sums;
                if (sums)
                {
                    Sums = new Dictionary<long, long>();
                }
            }

            public bool HasSums
            {
                get { return _sums; }
            }

            private static long Key(int key, int sub)
            {
                return ((long)(uint)key << 8) | (uint)(sub & 0xFF);
            }

            public void Add(int key, int sub, int count, long sum)
            {
                long k = Key(key, sub);
                int have;
                Counts.TryGetValue(k, out have);
                int v = have + count;
                if (v > 65535)
                {
                    v = 65535;
                }
                Counts[k] = v;
                if (_sums && sum != 0L)
                {
                    long s;
                    Sums.TryGetValue(k, out s);
                    Sums[k] = s + sum;
                }
            }

            public int Count(long k)
            {
                int v;
                return Counts.TryGetValue(k, out v) ? v : 0;
            }

            public long Sum(long k)
            {
                if (Sums == null)
                {
                    return 0L;
                }
                long v;
                return Sums.TryGetValue(k, out v) ? v : 0L;
            }

            /// <summary>
            /// 分桶计数的短哈希（FNV-1a 32）。**不用 thingIDNumber**，只用"桶 → 计数"，
            /// 所以同一张图在两端只要分布一样，哈希就一样；顺序无关（键先排序）。
            /// 特意**不哈希 Sums**：事件类那几个桶里 sum 是年龄/剩余 tick，
            /// 两端天然差一个 RTT，混进来会让 sig 永远不等，读日志的人会以为出了事。
            /// 年龄单列在 age= 那一栏比。
            /// </summary>
            public uint Sig()
            {
                List<long> keys = SortedKeys();
                unchecked
                {
                    uint h = 2166136261u;
                    for (int i = 0; i < keys.Count; i++)
                    {
                        long k = keys[i];
                        h = (h ^ (uint)(k >> 8)) * 16777619u;
                        h = (h ^ (uint)(k & 0xFF)) * 16777619u;
                        h = (h ^ (uint)Count(k)) * 16777619u;
                    }
                    return h;
                }
            }

            public List<long> SortedKeys()
            {
                List<long> keys = new List<long>(Counts.Keys);
                keys.Sort();
                return keys;
            }
        }
    }
}
