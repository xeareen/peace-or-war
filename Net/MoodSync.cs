using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using LiteNetLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 75 —— 心情 + 心情影响原因 + 精神崩溃。图主端每秒扫一遍自己真图上的人，
    /// 心情值变化超过 2/255 或者想法集合变了才发这个人；精神崩溃只在状态翻转时发一条。
    ///
    /// 铁律：B 是 B 图的唯一计算者。观看方把心情**值和原因**写成一份**只用于显示**的副本
    /// （needs.mood.CurLevel + needs.mood.thoughts.memories.Memories），不回传、不参与任何计算；
    /// 精神崩溃**只记日志 + 存字典**，绝不真的给镜像人挂 MentalState —— 那等于让镜像人自己算，
    /// 一个人两个计算者，状态机会走岔。
    ///
    /// ---- 2026-12-08：原因清单真正写回（以前只写回了数值）------------------------------
    ///
    /// 症状（用户实机截图）：心情**条**两端一样，下面列的原因完全是两套 ——
    ///   镜像端：Very low expectations +24 / Uncomfortable -3 / Darkness -5 / Entombed underground -9 /
    ///           Hideous environment -15 / Recreation-starved -20
    ///   实图端：Extremely low expectations +30 / Ate without table -3 / Slept outside -4 / ...
    /// 根因有两层，只补一层没用：
    ///   1) 旧实现把 defName 列表收进 Thoughts 字典就完事，从来没写进 pawn.needs.mood.thoughts；
    ///   2) 镜像图上那几行其实不是"旧数据"，而是**镜像人自己算出来的 situational 想法**
    ///      （黑暗 / 地下 / 环境恶劣 / 娱乐匮乏都是 ThoughtWorker 现算的），
    ///      以及从镜像图 wealthWatcher 算出来的 expectation 阶段。
    /// 也就是说：只把图主的 memories 写进去，屏幕上会变成"图主的 memories + 镜像人自己的 situational"
    /// 两套并排。所以写回必须两步，缺一不可：
    ///   a) 按清单对齐 memories.Memories（ApplyThoughts）；
    ///   b) 把镜像人自己算出来的 situational 缓存清掉（SuppressSituational）——
    ///      situational 是 Thought_Situational，阶段由 ThoughtWorker 现算，外面改不了
    ///      （SituationalThoughtHandler.cachedThoughts 是私有字段，RecalculateState() 每次都覆盖），
    ///      而它是镜像图上唯一会"自己长出来"的东西，不清掉就永远和图主对不上。
    ///      清空走反射（和 HealthSync 写 severityInt 同一个套路）；反射失败只告警不抛，
    ///      那种情况下 a) 仍然生效，但屏幕上会多出镜像人自己的 situational 行。
    ///
    /// 反编译核对（ilspycmd 11.2.0.10050，C:\steam\steamapps\common\RimWorld\Assembly-CSharp.dll，1.7.5028）：
    ///   Verse.Pawn
    ///     public Pawn_NeedsTracker needs;                        // 字段（这个 1.7 构建里叫 Pawn_NeedsTracker，
    ///                                                             // 不是老版本的 Pawn_Needs）
    ///     public Pawn_MindState mindState;                        // 字段（类型在 Verse.AI 命名空间下）
    ///   RimWorld.Pawn_NeedsTracker
    ///     public Need_Mood mood;                                  // **字段名是小写 mood**，没有 Mood 属性
    ///   RimWorld.Need
    ///     public virtual float CurLevel { get; set; }              // setter 只有 Mathf.Clamp(value, 0, MaxLevel)
    ///                                                             // —— 无 Notify，写它是纯赋值
    ///   RimWorld.Need_Mood : Need_Seeker
    ///     public ThoughtHandler thoughts;                         // 字段
    ///     public override float CurInstantLevel                   // = thoughts.TotalMoodOffset()（+难度偏移），
    ///                                                             // 再 Clamp01(baseLevel + x/100)
    ///     public override void NeedInterval()                     // → Need_Seeker.NeedInterval：把 CurLevel 往
    ///                                                             // CurInstantLevel 挪，并被它 Min/Max 夹住
    ///   RimWorld.ThoughtHandler
    ///     public MemoryThoughtHandler memories;                   // 字段（注意：是 ThoughtHandler.memories，
    ///                                                             // 而 MemoryThoughtHandler 里面的列表叫 Memories）
    ///     public SituationalThoughtHandler situational;           // 字段
    ///     public void GetAllMoodThoughts(List<Thought> outThoughts)
    ///                                                             // = memories 里 MoodOffset() != 0 的
    ///                                                             // + situational 里 Active 的 ← 原版 UI 取数口径
    ///     public float MoodOffsetOfGroup(Thought group)           // = 成员平均 MoodOffset × (1 + m + m² + …)，
    ///                                                             // m = def.stackedEffectMultiplier；
    ///                                                             // NeedsCardUtility:230 用它在行尾画 "+24 / -15"
    ///   RimWorld.MemoryThoughtHandler
    ///     private List<Thought_Memory> memories;                  // 私有字段
    ///     public List<Thought_Memory> Memories { get; }            // 属性直接返回同一个 list ← 我们只动这个
    ///     public void TryGainMemory(Thought_Memory, Pawn)          // 副作用：TryMergeWithExistingMemory、
    ///                                                             // 叠层上限删旧的、thoughtToMake、replaceThoughts、
    ///                                                             // MoteMaker.MakeMoodThoughtBubble（见下面"不触发"）
    ///     public void RemoveMemory(Thought_Memory)                 // 不在表里就 Log.Warning（我们绕开它）
    ///   RimWorld.Thought
    ///     public Pawn pawn; public ThoughtDef def; public abstract int CurStageIndex;
    ///     public virtual float MoodOffset();                       // 纯只读计算：ThoughtNullified / 阶段值 / Worker 倍率
    ///   RimWorld.Thought_Memory : Thought
    ///     public float moodPowerFactor = 1f; public int moodOffset; public int age;
    ///     public bool permanent; public int durationTicksOverride = -1;
    ///     public override int CurStageIndex => forcedStage;  public void SetForcedStage(int)
    ///     public override float MoodOffset() => base.MoodOffset() * moodPowerFactor + moodOffset
    ///                                           （def.lerpMoodToZero 时再 × (1 - age/DurationTicks)）
    ///     public override bool ShouldDiscard => permanent ? false : age > DurationTicks
    ///   RimWorld.SituationalThoughtHandler
    ///     private readonly List<Thought_Situational> cachedThoughts;   // ← 反射清这里
    ///     private bool thoughtsDirty;                                   // ← 反射置 false，免得下次查询立刻重建
    ///     public void AppendMoodThoughts(List<Thought>)                 // thoughtsDirty 时先 UpdateAllMoodThoughts()
    ///   Verse.AI.MentalStateHandler
    ///     public MentalState CurState { get; }                     // 属性
    ///     public MentalStateDef CurStateDef { get; }
    ///     public bool InMentalState { get; }
    ///   Verse.AI.MentalState { public MentalStateDef def; }
    ///
    /// 所以任务书里的 `p.needs.Mood.CurLevel` 实际要写成 `p.needs.mood.CurLevel`，
    /// `p.needs.Mood.thoughts.memories` 要写成 `p.needs.mood.thoughts.memories.Memories`。
    ///
    /// ---- 期望值那一条（"Very low expectations +24" vs "Extremely low +30"）----------------
    ///   它不是 memory，是 **situational**：ThoughtDef "Expectations"，
    ///   workerClass = ThoughtWorker_Expectations
    ///   （C:\steam\steamapps\common\RimWorld\Data\Core\Defs\Misc\ExpectationDefs\Expectations.xml:122-185）。
    ///   worker 用 ExpectationsUtility.CurrentExpectationFor(p) 选一个 ExpectationDef，
    ///   再 ThoughtState.ActiveAtStage(expectationDef.thoughtStage) 决定阶段：
    ///     ExtremelyLow.thoughtStage = 5 → stages[5] "extremely low expectations" baseMoodEffect 30
    ///     VeryLow.thoughtStage      = 4 → stages[4] "very low expectations"      baseMoodEffect 24
    ///   镜像图的 wealthWatcher 和图主不是一份 → CurrentExpectationFor 选中不同 ExpectationDef → 阶段不同。
    ///   所以两端一致靠的是**把阶段号传过去**：包里每条想法带一个 Stage 字节 = Thought.CurStageIndex
    ///   （期望值这一条就等于 ExpectationDef.thoughtStage），接收端按这个阶段造显示副本；
    ///   诊断日志的 expect= 再拿 ExpectationDef.thoughtStage 反查出 defName。
    ///
    /// ---- 写回之后数值会不会被原版自己算回去 -------------------------------------------
    ///   唯一的回头路是 Need_Mood.NeedInterval → Need_Seeker.NeedInterval：把 CurLevel 往
    ///   CurInstantLevel 挪（并被它 Min/Max 夹住），而 CurInstantLevel = TotalMoodOffset() 换算来的。
    ///   镜像图整张图不 tick（MirrorVisualTick 只调 Pawn_DrawTracker.ProcessPostTickVisuals），
    ///   所以这条路径平时根本不跑。就算跑了也不会拽偏：写进去的每条 thought 的 moodOffset
    ///   就是图主那条的显示值、moodPowerFactor = 0（把 def/stat/worker 那一段乘没），
    ///   于是 TotalMoodOffset() 天然等于图主那一串的和，CurInstantLevel 落在同一处；
    ///   再加上 90 号包 10 Hz 全量覆盖。
    /// </summary>
    internal static class MoodSync
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>每秒一次。</summary>
        private const int IntervalTicks = 60;

        /// <summary>心情的"变化"门槛：2/255 ≈ 0.0078（任务书口径）。</summary>
        private const int MoodDeltaBytes = 2;

        /// <summary>一包最多几个人。一个人的包 ≈ 名字 + 想法列表（20 条 × ~20 字节）≈ 400 字节。</summary>
        private const int MaxPawnsPerPacket = 20;

        /// <summary>一包最多几条精神崩溃。这种事件很稀，给 16 足够。</summary>
        private const int MaxMentalPerPacket = 16;

        private const long LogIntervalMs = 10000L;

        private static readonly Dictionary<int, Dictionary<int, MoodStamp>> Sent =
            new Dictionary<int, Dictionary<int, MoodStamp>>();

        /// <summary>观看端：tile → (图主原始 id → 最近一次拿到的想法 defName 列表)，留着给 UI 读。</summary>
        private static readonly Dictionary<int, Dictionary<int, List<string>>> Thoughts =
            new Dictionary<int, Dictionary<int, List<string>>>();

        /// <summary>观看端：tile → (图主原始 id → 精神崩溃 defName，"" 表示没有)，留着给 UI 读。</summary>
        private static readonly Dictionary<int, Dictionary<int, string>> Mental =
            new Dictionary<int, Dictionary<int, string>>();

        /// <summary>拼"想法集合"用的复用缓冲（只用来做变化判定，不发给别人）。</summary>
        private static readonly StringBuilder ThoughtKey = new StringBuilder(512);
        private static readonly HashSet<int> FirstApplyByTile = new HashSet<int>();
        private static readonly Dictionary<string, long> LoggedAt = new Dictionary<string, long>(StringComparer.Ordinal);
        private static readonly List<int> StaleTiles = new List<int>();
        private static readonly List<int> StaleIds = new List<int>();

        /// <summary>
        /// 90 号包线上一行"想法"：defName + 阶段号 + 该行显示的心情点数。
        ///   Stage  = Thought.CurStageIndex（memory 是 forcedStage，situational 是 worker 算出来的阶段；
        ///            对期望值那一条就等于 ExpectationDef.thoughtStage，见文件头）；
        ///   Offset = Thought.MoodOffset() 取整 —— 就是原版 UI 行尾那个 "+24 / -15"。
        /// 携带 Offset 的理由：镜像人不算账，只有把"该显示多少"直接送过来，
        /// 两端的这一行才会一模一样（原版 MoodOffset 里还有 stat 倍率、Worker 倍率、lerp 衰老等，
        /// 在镜像端没有同样的输入条件，算不出同一个数）。
        /// </summary>
        internal struct MoodThoughtWire
        {
            public string Def;
            public byte Stage;
            public sbyte Offset;
        }

        /// <summary>Collect 里的临时列表（每次调用清空，别在 10 Hz 路径上 new）。</summary>
        private static readonly List<Thought> CollectTmp = new List<Thought>();

        /// <summary>每个人上一轮发出去的样子：心情字节 + 想法集合 + 精神崩溃状态。</summary>
        private struct MoodStamp
        {
            public byte Mood;
            public string Thoughts;
            public string Mental;
        }

        internal static void Tick()
        {
            // 2026-12-07：心情的**内容**已经搬进 90 号大包（Net\PawnStatePacket.cs，10 Hz 一条全量）。
            // 这里不再发 75 号包 —— 空壳留着只因为 Bootstrap.cs:259 每帧还在调它（Bootstrap 不在本次改动范围）。
            // 下面 SendAll / Flush / MoodStamp / Sent 那一整套发送半段现在是**死代码**，
            // 只作为"这条链原来怎么算的"的参照留着；下次动这个文件时整段删掉，别在这里加新东西。
            // 观看端那半段还活着：90 号大包的解包端调 ApplyThoughts（心情值 + 原因清单写进镜像人）
            // 和 ApplyMental（精神崩溃只存字典）。ApplyMood/Thoughts 字典只剩 75 号那条老路在用。
        }

        /// <summary>
        /// 90 号大包用：把一个人这一刻的心情取出来。只读，不写 pawn 的任何字段
        /// （唯一碰到的写入是原版自己的 situational 缓存重建 —— 那是原版 UI 打开需求页时也会做的事）。
        ///
        /// 取数口径 = 原版 UI 的 ThoughtHandler.GetAllMoodThoughts：
        ///   memories 里 MoodOffset() != 0 的 + situational 里 Active 的。
        /// 少一条，镜像端就会少一行；多一条，就会多一行 0 点的空行。所以这里不自己挑。
        ///
        /// mood = 0..255；into = 想法清单（调用方持有，进来先清空）；
        /// cap = 最多收几条（超了置 truncated）；mental = 精神崩溃 defName，"" 表示没崩溃。
        /// </summary>
        internal static bool Collect(Pawn p, List<MoodThoughtWire> into, int cap,
                                     out byte mood, out string mental, out bool truncated)
        {
            mood = 0;
            mental = "";
            truncated = false;
            if (into != null)
            {
                into.Clear();
            }
            if (p == null || p.Destroyed || p.Dead || p.needs == null || p.needs.mood == null)
            {
                return false;
            }
            mood = ToByte(p.needs.mood.CurLevel);
            mental = MentalStateOf(p);

            ThoughtHandler handler = p.needs.mood.thoughts;
            if (handler == null)
            {
                // 读不到想法表 ≠ "这人没有想法"。标成截断，让接收端这一轮只补不删 ——
                // 否则一次读取失败会在镜像端把整张清单擦掉。
                truncated = true;
                return true;
            }
            List<Thought> all = CollectTmp;
            try
            {
                // 原版这条会 Clear 掉 outThoughts 再填。situational 那一半在
                // thoughtsDirty 时会顺带重建一次缓存（原版行为，不是我们加的副作用）。
                handler.GetAllMoodThoughts(all);
            }
            catch (Exception e)
            {
                WarnThrottled("collect:" + p.thingIDNumber,
                              Prefix + " mood: collect thoughts failed id=" + p.thingIDNumber + ": " + e.Message);
                all.Clear();
                truncated = true;   // 同上：读失败不许让接收端按"空清单"去删
                return true;
            }
            try
            {
                for (int i = 0; i < all.Count; i++)
                {
                    Thought t = all[i];
                    if (t == null || t.def == null || string.IsNullOrEmpty(t.def.defName))
                    {
                        continue;
                    }
                    if (into == null || into.Count >= cap)
                    {
                        truncated = true;
                        continue;   // 继续数，但不再往清单里放
                    }
                    float offset;
                    try
                    {
                        offset = t.MoodOffset();
                    }
                    catch (Exception e)
                    {
                        // 单条算不出来不许拖垮整包（mod def 的 worker 可能抛）。
                        WarnThrottled("offset:" + t.def.defName,
                                      Prefix + " mood: MoodOffset failed def=" + t.def.defName + ": " + e.Message);
                        offset = 0f;
                    }
                    MoodThoughtWire w;
                    w.Def = t.def.defName;
                    w.Stage = ClampStage(t.def, t.CurStageIndex);
                    w.Offset = ToSByte(offset);
                    into.Add(w);
                }
            }
            finally
            {
                all.Clear();
            }
            return true;
        }

        /// <summary>
        /// 阶段号夹进 def.stages 的合法范围：接收端要拿它去 def.stages[i] 取 label / 心情值，
        /// 越界就是 IndexOutOfRange（NeedsCardUtility 那边没有 catch，会刷屏）。
        /// </summary>
        private static byte ClampStage(ThoughtDef def, int stage)
        {
            int max = def != null && def.stages != null ? def.stages.Count - 1 : 0;
            if (max < 0)
            {
                max = 0;
            }
            if (stage < 0)
            {
                stage = 0;
            }
            else if (stage > max)
            {
                stage = max;
            }
            return (byte)Math.Min(stage, 254);
        }

        private static sbyte ToSByte(float offset)
        {
            if (offset <= -128f)
            {
                return -128;
            }
            if (offset >= 127f)
            {
                return 127;
            }
            return (sbyte)Math.Round(offset);
        }

        private static void SendAll()
        {
            List<Map> maps = Current.Game.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                Map map = maps[i];
                if (map == null || map.Tile == null || MapMirror.IsMirror(map))
                {
                    continue;
                }
                int tile = map.Tile.tileId;
                if (tile < 0 || MirrorStream.OwnedMapOf(tile) == null)
                {
                    continue;
                }
                if (!MirrorStream.HasViewers(tile))
                {
                    // 没人看：不算，签名一起扔 —— 下一个人进图拿到的是全量，不是只有增量。
                    Sent.Remove(tile);
                    continue;
                }
                List<Pawn> pawns = map.mapPawns != null ? map.mapPawns.AllPawns : null;
                if (pawns == null)
                {
                    continue;
                }
                Dictionary<int, MoodStamp> stamps;
                if (!Sent.TryGetValue(tile, out stamps))
                {
                    stamps = new Dictionary<int, MoodStamp>();
                    Sent[tile] = stamps;
                }
                PawnMoodSync packet = new PawnMoodSync { TileId = tile };
                for (int j = 0; j < pawns.Count; j++)
                {
                    Pawn p = pawns[j];
                    if (p == null || p.Destroyed || p.Dead || p.needs == null || p.needs.mood == null)
                    {
                        continue;
                    }
                    int id = p.thingIDNumber;
                    MoodStamp prev;
                    bool known = stamps.TryGetValue(id, out prev);
                    if (!known)
                    {
                        prev = new MoodStamp { Mood = 0, Thoughts = null, Mental = null };
                    }

                    // 1) 心情：0..255。CurLevel 是 0..1，超过 2 个字节刻度才算"变了"。
                    byte mood = ToByte(p.needs.mood.CurLevel);
                    bool moodChanged = !known || Math.Abs(mood - prev.Mood) > MoodDeltaBytes;

                    // 2) 想法：这条列表就是"当前正在生效的想法"，重复几次就是叠了几层。
                    string thoughts = BuildThoughts(p.needs.mood, out List<string> names);
                    bool thoughtsChanged = !known || !string.Equals(prev.Thoughts, thoughts, StringComparison.Ordinal);

                    // 3) 精神崩溃：变了才发一条；恢复了就发 State = ""。
                    string mental = MentalStateOf(p);
                    bool mentalChanged = !known || !string.Equals(prev.Mental, mental, StringComparison.Ordinal);

                    if (moodChanged || thoughtsChanged)
                    {
                        packet.Pawns.Add(new PawnMoodEntry { PawnId = id, Mood = mood, Thoughts = names });
                        if (packet.Pawns.Count >= MaxPawnsPerPacket)
                        {
                            Flush(packet);
                            packet = new PawnMoodSync { TileId = tile };
                        }
                    }
                    if (mentalChanged && (known || mental.Length > 0))
                    {
                        // 第一次见到、而且这人本来就没崩溃：不白发一条 State=""，省得观看端把"没数据"当成"结束了"。
                        packet.Mental.Add(new MentalWire { PawnId = id, State = mental });
                        if (packet.Mental.Count >= MaxMentalPerPacket)
                        {
                            Flush(packet);
                            packet = new PawnMoodSync { TileId = tile };
                        }
                    }

                    if (moodChanged || thoughtsChanged || mentalChanged)
                    {
                        stamps[id] = new MoodStamp { Mood = mood, Thoughts = thoughts, Mental = mental };
                    }
                }
                Flush(packet);
                PruneStale(stamps, pawns);
            }
        }

        private static void Flush(PawnMoodSync packet)
        {
            if (packet == null)
            {
                return;
            }
            if ((packet.Pawns == null || packet.Pawns.Count == 0) &&
                (packet.Mental == null || packet.Mental.Count == 0))
            {
                return;
            }
            MirrorStream.RelayPayload(packet.TileId, NetCodec.IdPawnMood, packet, DeliveryMethod.ReliableOrdered);
        }

        private static byte ToByte(float level)
        {
            int v = (int)Math.Round(Math.Max(0f, Math.Min(1f, level)) * 255f);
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

        /// <summary>
        /// 想法 defName 列表（带重复，重复 = 叠了几层）。排序是为了让"集合没变但顺序变了"不算变化 ——
        /// 原版 memories 的顺序会随添加/过期搬动，不排序的话每秒都会误判成"变了"。
        /// </summary>
        private static string BuildThoughts(Need_Mood mood, out List<string> names)
        {
            names = new List<string>();
            List<Thought_Memory> list = mood != null && mood.thoughts != null && mood.thoughts.memories != null
                ? mood.thoughts.memories.Memories
                : null;
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    Thought_Memory t = list[i];
                    if (t == null || t.def == null || string.IsNullOrEmpty(t.def.defName))
                    {
                        continue;
                    }
                    names.Add(t.def.defName);
                }
            }
            names.Sort(StringComparer.Ordinal);
            ThoughtKey.Length = 0;
            for (int i = 0; i < names.Count; i++)
            {
                if (i > 0)
                {
                    ThoughtKey.Append(';');
                }
                ThoughtKey.Append(names[i]);
            }
            return ThoughtKey.ToString();
        }

        private static string MentalStateOf(Pawn p)
        {
            if (p == null || p.mindState == null || p.mindState.mentalStateHandler == null)
            {
                return "";
            }
            MentalState state = p.mindState.mentalStateHandler.CurState;
            if (state == null || state.def == null || string.IsNullOrEmpty(state.def.defName))
            {
                return "";
            }
            return state.def.defName;
        }

        private static void PruneStale(Dictionary<int, MoodStamp> stamps, List<Pawn> pawns)
        {
            if (stamps.Count == 0)
            {
                return;
            }
            StaleIds.Clear();
            foreach (KeyValuePair<int, MoodStamp> kv in stamps)
            {
                bool found = false;
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p != null && p.thingIDNumber == kv.Key)
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    StaleIds.Add(kv.Key);
                }
            }
            for (int i = 0; i < StaleIds.Count; i++)
            {
                stamps.Remove(StaleIds[i]);
            }
        }

        // ---- 观看端 --------------------------------------------------------------------

        internal static void Handle(NetPeer peer, PawnMoodSync msg)
        {
            try
            {
                if (msg == null || msg.TileId < 0)
                {
                    return;
                }
                // 90 号已经写过这块图上的人之后，这条旧通道让位（否则可靠的 75 会盖掉不可靠的 90 新包）。
                if (!PawnStateService.LegacyMayWrite(msg.TileId, 0, 75))
                {
                    return;
                }
                int tile = msg.TileId;
                // 图主是客户端时的转发半段（Session 只转 52/53，74/75/76 得自己接）。
                if (Session.IsServer && MirrorStream.OwnedMapOf(tile) == null)
                {
                    MirrorStream.RelayPayload(tile, NetCodec.IdPawnMood, msg, DeliveryMethod.ReliableOrdered);
                }
                Map mirror = MirrorStream.MirrorMapOf(tile);
                if (mirror == null)
                {
                    return;
                }
                Prune(tile);
                int moodApplied = 0;
                int mentalSeen = 0;
                if (msg.Pawns != null)
                {
                    for (int i = 0; i < msg.Pawns.Count; i++)
                    {
                        PawnMoodEntry entry = msg.Pawns[i];
                        if (entry == null)
                        {
                            continue;
                        }
                        try
                        {
                            if (ApplyMood(tile, entry))
                            {
                                moodApplied++;
                            }
                        }
                        catch (Exception e)
                        {
                            WarnThrottled("mood:" + tile + ":" + entry.PawnId,
                                          Prefix + " mood: apply tile=" + tile + " pawn=" + entry.PawnId +
                                          " failed: " + e.Message);
                        }
                    }
                }
                if (msg.Mental != null)
                {
                    for (int i = 0; i < msg.Mental.Count; i++)
                    {
                        MentalWire w = msg.Mental[i];
                        if (w == null)
                        {
                            continue;
                        }
                        mentalSeen++;
                        // 只记日志 + 存字典。绝不在这里 new MentalState / StartMentalState：
                        // 那会让镜像人自己 tick 状态机，等于出现了第二个计算者。
                        Dictionary<int, string> table;
                        if (!Mental.TryGetValue(tile, out table))
                        {
                            table = new Dictionary<int, string>();
                            Mental[tile] = table;
                        }
                        table[w.PawnId] = w.State ?? "";
                        LogMental(tile, w);
                    }
                }
                LogApplied(tile, moodApplied, mentalSeen);
            }
            catch (Exception e)
            {
                WarnThrottled("handle", Prefix + " mood: handle failed: " + e.Message);
            }
        }

        internal static bool ApplyMood(int tile, PawnMoodEntry entry)
        {
            Pawn p = MirrorStream.PawnOfOriginalId(tile, entry.PawnId);
            if (p == null || p.needs == null || p.needs.mood == null)
            {
                return false;
            }
            // 只写显示用的数值。镜像人不 tick，这个值不会被原版自己往回拉，也就不会跟图主打架。
            p.needs.mood.CurLevel = entry.Mood / 255f;

            List<string> src = entry.Thoughts;
            List<string> copy = new List<string>(src != null ? src.Count : 0);
            if (src != null)
            {
                for (int i = 0; i < src.Count; i++)
                {
                    copy.Add(src[i]);
                }
            }
            ThoughtsTable(tile)[entry.PawnId] = copy;
            return true;
        }

        // ---- 观看端：按清单对齐（90 号大包）------------------------------------------------

        /// <summary>对齐用的键：同一个 def 的同一个阶段 = 一组，组内按列表顺序就是"第几条"。</summary>
        private struct ThoughtGroupKey : IEquatable<ThoughtGroupKey>
        {
            public ThoughtDef Def;
            public int Stage;

            public bool Equals(ThoughtGroupKey other)
            {
                return ReferenceEquals(Def, other.Def) && Stage == other.Stage;
            }

            public override bool Equals(object obj)
            {
                return obj is ThoughtGroupKey && Equals((ThoughtGroupKey)obj);
            }

            public override int GetHashCode()
            {
                int h = Def != null ? Def.shortHash : 0;
                return (h * 397) ^ Stage;
            }
        }

        private static readonly Dictionary<ThoughtGroupKey, List<Thought_Memory>> ThoughtGroups =
            new Dictionary<ThoughtGroupKey, List<Thought_Memory>>();

        private static readonly Dictionary<ThoughtGroupKey, int> ThoughtCursors =
            new Dictionary<ThoughtGroupKey, int>();
        private static readonly HashSet<Thought_Memory> ThoughtKept = new HashSet<Thought_Memory>();
        private static readonly Dictionary<string, string> AppliedStamp = new Dictionary<string, string>(StringComparer.Ordinal);
        private static Dictionary<int, string> ExpectByStage;

        /// <summary>
        /// 90 号大包的解包端：把镜像人的心情值和**原因清单**对齐到图主那一份。
        ///
        /// 三件事（和 HealthSync.ApplyAligned 同一个口径）：
        ///   清单有、身上没有          → 按 defName + 阶段造一条 Thought_Memory，直接塞进
        ///                               memories.Memories（不过 TryGainMemory，理由见下）
        ///   两边都有（def + 阶段 + 组内序号）→ 只改数值，对象不动
        ///   身上有、清单没有          → 从这个 list 里摘掉（清单被截断时不做，allowDelete）
        ///
        /// 为什么不走 `memories.TryGainMemory`（反编译 MemoryThoughtHandler.cs:141-200）：
        ///   · 开头 ThoughtUtility.CanGetThought 会把"镜像端条件不满足"的想法直接拒掉；
        ///   · TryMergeWithExistingMemory / stackLimit 会拿刚造的对象去跟现有的合并、还会删旧的；
        ///   · def.thoughtToMake 会再挂一条别的想法；replaceThoughts 会连带删掉清单里还有的条目；
        ///   · 末尾 showBubble 时 MoteMaker.MakeMoodThoughtBubble，屏幕上会冒心情气泡。
        ///   Memories 属性本身就是那个 list（`public List<Thought_Memory> Memories => memories`），
        ///   直接增删就是"不触发任何通知、不重算心情、不判精神崩溃"的最短路径。
        ///   删除也不走 RemoveMemory —— 那个方法找不到就 Log.Warning。
        ///
        /// 数值怎么保证和图主那一行一模一样：见 Stamp()。
        ///
        /// 有一类对象会被**换掉**而不是就地改：原版挂在 memories 里的不一定是素 Thought_Memory
        /// （Thought_MemorySocial / Thought_FoodEaten / Thought_MemoryRoyalTitle …）。它们的
        /// ShouldDiscard / VisibleInNeedsTab / OpinionOffset 依赖自己的额外字段（otherPawn、opinionOffset、
        /// food…），镜像端没有那些输入，就地改数值可能让这一行直接消失（Thought_MemorySocial.ShouldDiscard
        /// 在 otherPawn == null 时恒为 true）。所以遇到子类就摘掉、换成素的显示副本。
        /// 代价：镜像人身上那几条"社会记忆"的意见贡献（relations.OpinionOf）会归零 ——
        /// 观看端的意见本来走 SocialSync 自己那张表（SocialSync.cs:57-95「只给 UI 读，不写回原版关系」），
        /// 不读镜像人的 OpinionOf，所以不动别的东西。
        /// </summary>
        internal static bool ApplyThoughts(Pawn p, int tile, int pawnId, byte mood,
                                           List<MoodThoughtWire> wanted, bool allowDelete)
        {
            if (p == null || p.needs == null || p.needs.mood == null)
            {
                return false;
            }
            // CurLevel 的 setter 只有 Mathf.Clamp（Need.cs:39-49），没有 Notify，写它是纯赋值。
            p.needs.mood.CurLevel = mood / 255f;

            ThoughtHandler handler = p.needs.mood.thoughts;
            List<Thought_Memory> live = handler != null && handler.memories != null
                ? handler.memories.Memories
                : null;
            int wantedCount = wanted != null ? wanted.Count : 0;
            int added = 0;
            int updated = 0;
            int removed = 0;
            string expect = "";

            if (live != null)
            {
                // 1) 现有 memories 按 (def, 阶段) 分组；组内顺序 = 列表顺序 = 第几条。
                ThoughtGroups.Clear();
                for (int i = 0; i < live.Count; i++)
                {
                    Thought_Memory m = live[i];
                    if (m == null || m.def == null)
                    {
                        continue;
                    }
                    ThoughtGroupKey key;
                    key.Def = m.def;
                    key.Stage = m.CurStageIndex;
                    List<Thought_Memory> group;
                    if (!ThoughtGroups.TryGetValue(key, out group))
                    {
                        group = new List<Thought_Memory>(2);
                        ThoughtGroups[key] = group;
                    }
                    group.Add(m);
                }
                ThoughtCursors.Clear();
                ThoughtKept.Clear();

                // 2) 清单在前：有就改数值，没有就补一条。
                for (int i = 0; i < wantedCount; i++)
                {
                    MoodThoughtWire w = wanted[i];
                    if (string.IsNullOrEmpty(w.Def))
                    {
                        continue;
                    }
                    ThoughtDef def = DefDatabase<ThoughtDef>.GetNamedSilentFail(w.Def);
                    if (def == null)
                    {
                        WarnThrottled("tdef:" + w.Def,
                                      Prefix + " mood: unknown thought def '" + w.Def + "' (tile=" + tile + ")");
                        continue;
                    }
                    int stage = ClampStage(def, w.Stage);
                    ThoughtGroupKey key;
                    key.Def = def;
                    key.Stage = stage;
                    int cursor;
                    ThoughtCursors.TryGetValue(key, out cursor);
                    ThoughtCursors[key] = cursor + 1;

                    List<Thought_Memory> group;
                    if (ThoughtGroups.TryGetValue(key, out group) && cursor < group.Count)
                    {
                        Thought_Memory hit = group[cursor];
                        if (hit != null && live.Contains(hit))
                        {
                            if (hit.GetType() == typeof(Thought_Memory))
                            {
                                // 两边都有 → 只改数值，对象不动。
                                Stamp(hit, p, stage, w.Offset);
                                ThoughtKept.Add(hit);
                                updated++;
                                if (expect.Length == 0)
                                {
                                    expect = ExpectationNameOf(def, stage) ?? "";
                                }
                                continue;
                            }
                            // 类型不是"素" Thought_Memory（原版可能挂的是 Thought_MemorySocial 之类，
                            // 它的 ShouldDiscard/VisibleInNeedsTab 会按 otherPawn/opinionOffset 把这一行藏掉，
                            // 而我们没法伪造那些字段）→ 摘掉，下面重造一条素的；下一轮就走上面那条"只改数值"。
                            live.Remove(hit);
                            removed++;
                        }
                    }
                    Thought_Memory created = new Thought_Memory();
                    created.def = def;
                    Stamp(created, p, stage, w.Offset);
                    live.Add(created);
                    ThoughtKept.Add(created);
                    added++;
                    if (expect.Length == 0)
                    {
                        expect = ExpectationNameOf(def, stage) ?? "";
                    }
                }

                // 3) 身上有、清单没有 → 摘掉。清单被截断时不许摘（截断的那些条目在清单里不存在，
                //    按"清单没有就删"会误删，和 HealthSync 的 allowDelete 同一个理由）。
                if (allowDelete)
                {
                    for (int i = live.Count - 1; i >= 0; i--)
                    {
                        Thought_Memory m = live[i];
                        if (m != null && ThoughtKept.Contains(m))
                        {
                            continue;
                        }
                        live.RemoveAt(i);
                        removed++;
                    }
                }
            }

            // 4) 镜像人自己算出来的 situational 必须清掉，见 SuppressSituational。
            if (handler != null)
            {
                SuppressSituational(handler.situational);
            }

            LogThoughtsApplied(tile, pawnId, wantedCount, expect, added, updated, removed);
            return true;
        }

        /// <summary>
        /// 把一条 Thought_Memory 写成"只用于显示"的副本，让它的 MoodOffset() 精确等于图主那边的显示值。
        ///
        /// 反编译依据（Thought_Memory.cs / Thought.cs）：
        ///   Thought.MoodOffset()        = 阶段 baseMoodEffect × effectMultiplyingStat 曲线 × Worker.MoodMultiplier
        ///   Thought_Memory.MoodOffset() = 上面那个 × moodPowerFactor + moodOffset
        ///                                 （def.lerpMoodToZero 时再 × (1 - age / DurationTicks)）
        /// 所以：
        ///   · moodPowerFactor = 0 → 前一项整个乘没，阶段值/stat/Worker 在镜像端算成什么都不影响结果；
        ///   · moodOffset = 图主那一行的点数（wire.Offset）→ 结果就是它；
        ///   · age = 0 且 durationTicksOverride = int.MaxValue → lerp 因子恒为 1、
        ///     ShouldDiscard（age > DurationTicks）永不成立，镜像人哪怕哪天开始 tick 也不会自己掉。
        /// 顺带的好处：TotalMoodOffset()（= Need_Mood.CurInstantLevel 的来源）也等于图主那一串的和。
        /// </summary>
        private static void Stamp(Thought_Memory m, Pawn p, int stage, sbyte offset)
        {
            m.pawn = p;
            // 刻意不动 m.otherPawn：包里没有"对方是谁"这个字段，新造的对象本来就是 null；
            // 就地改的那条如果原来挂着 otherPawn（进图时 Scribe 过来的），留着它，
            // 标签里的 {OTHERPAWN_labelShort} 才填得出来（Thought_Memory.LabelCap）。
            m.SetForcedStage(stage);
            m.moodPowerFactor = 0f;
            m.moodOffset = offset;
            m.age = 0;
            m.durationTicksOverride = int.MaxValue;
            m.permanent = false;
        }

        // 反射拿 SituationalThoughtHandler 的两个私有成员（字段名对不上就只告警一次，不抛）。
        private static bool _reflectTried;
        private static bool _reflectWarned;
        private static FieldInfo _situationalCacheField;
        private static FieldInfo _situationalDirtyField;

        /// <summary>
        /// 清掉镜像人**自己算出来的** situational 想法。
        ///
        /// 为什么必须这么做：黑暗 / 地下 / 环境恶劣 / 娱乐匮乏 / 期望值这几行都不是 memory，
        /// 是 Thought_Situational，阶段由 ThoughtWorker 在这张图上现算
        /// （ExpectationsUtility.CurrentExpectationFor 读的是**这张图**的 wealthWatcher）。
        /// 也就是说镜像图上永远会自己长出另一套；光把图主的 memories 写进去，
        /// 屏幕上就是"图主的一套 + 镜像人的一套"。外面改不了它的阶段
        /// （cachedThoughts 是私有字段，RecalculateState() 每次都覆盖），只能让这份缓存空着：
        ///   · cachedThoughts.Clear() —— 列表清空；
        ///   · thoughtsDirty = false   —— 否则下一次 UI 查询会立刻 UpdateAllMoodThoughts() 全表重建。
        /// 不清 cachedSocialThoughts：那些是"对某人的看法"，不进心情原因列表。
        /// 之后每 100 ms 的下一包会再清一次，任何一次"变脏"最多存在 100 ms。
        /// </summary>
        private static void SuppressSituational(SituationalThoughtHandler sit)
        {
            if (sit == null)
            {
                return;
            }
            if (!_reflectTried)
            {
                _reflectTried = true;
                try
                {
                    Type t = typeof(SituationalThoughtHandler);
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    _situationalCacheField = t.GetField("cachedThoughts", flags);
                    _situationalDirtyField = t.GetField("thoughtsDirty", flags);
                }
                catch (Exception e)
                {
                    WarnThrottled("reflect:init", Prefix + " mood: reflection init failed: " + e.Message);
                }
                if (_situationalCacheField == null || _situationalDirtyField == null)
                {
                    _reflectWarned = true;
                    RimLog.Warning(Prefix + " mood: SituationalThoughtHandler.cachedThoughts/thoughtsDirty 找不到 —— " +
                                   "镜像端只对齐 memories，自己算出来的 situational 行仍会出现");
                }
            }
            if (_situationalCacheField == null || _situationalDirtyField == null)
            {
                return;
            }
            try
            {
                // List<Thought_Situational> 实现了非泛型 IList，Clear 不用碰泛型反射。
                IList cache = _situationalCacheField.GetValue(sit) as IList;
                if (cache != null && cache.Count > 0)
                {
                    cache.Clear();
                }
                object dirty = _situationalDirtyField.GetValue(sit);
                if (dirty is bool && (bool)dirty)
                {
                    _situationalDirtyField.SetValue(sit, false);
                }
            }
            catch (Exception e)
            {
                if (!_reflectWarned)
                {
                    _reflectWarned = true;
                    RimLog.Warning(Prefix + " mood: suppress situational failed: " + e.Message);
                }
            }
        }

        /// <summary>
        /// 期望值那一行是哪个 ExpectationDef：ThoughtDef "Expectations"（worker = ThoughtWorker_Expectations）
        /// 的阶段号就是 ExpectationDef.thoughtStage（ExtremelyLow=5、VeryLow=4 …，见
        /// Data/Core/Defs/Misc/ExpectationDefs/Expectations.xml:41/52/63/74/84/94）。
        /// 只用来打诊断日志的 expect=，不参与写回（写回只靠阶段号）。
        ///
        /// 不认 ThoughtWorker_ExpectationsSlave（Ideology 的“奴隶期望”ThoughtDef "ExpectationsSlave"）：
        /// 它那 4 个阶段是它自己的编号（0..3），跟 ExpectationDef.thoughtStage 不是一套，
        /// 拿 ExpectationDef 反查会查到 SkyHigh 之类的错名字 —— 宁可打 "-"。
        /// </summary>
        private static string ExpectationNameOf(ThoughtDef def, int stage)
        {
            ThoughtWorker worker = null;
            try
            {
                worker = def.workerClass != null ? def.Worker : null;
            }
            catch
            {
            }
            if (!(worker is ThoughtWorker_Expectations))
            {
                return null;
            }
            if (ExpectByStage == null)
            {
                ExpectByStage = new Dictionary<int, string>();
                try
                {
                    foreach (ExpectationDef ed in DefDatabase<ExpectationDef>.AllDefs)
                    {
                        if (ed != null && ed.thoughtStage >= 0 && !ExpectByStage.ContainsKey(ed.thoughtStage))
                        {
                            ExpectByStage[ed.thoughtStage] = ed.defName;
                        }
                    }
                }
                catch (Exception e)
                {
                    WarnThrottled("expect:init", Prefix + " mood: expectation defs scan failed: " + e.Message);
                }
            }
            string name;
            return ExpectByStage.TryGetValue(stage, out name) ? name : "";
        }

        /// <summary>
        /// 90 号大包用：精神崩溃状态只存字典给界面读。
        /// 绝不在这里 new MentalState / StartMentalState —— 那会让镜像人自己跑状态机，
        /// 等于出现了第二个计算者（这条纪律和 75 号时代完全一样）。
        /// </summary>
        internal static void ApplyMental(int tile, int pawnId, string state)
        {
            Dictionary<int, string> table;
            if (!Mental.TryGetValue(tile, out table))
            {
                table = new Dictionary<int, string>();
                Mental[tile] = table;
            }
            table[pawnId] = state ?? "";
        }

        private static Dictionary<int, List<string>> ThoughtsTable(int tile)
        {
            Dictionary<int, List<string>> table;
            if (!Thoughts.TryGetValue(tile, out table))
            {
                table = new Dictionary<int, List<string>>();
                Thoughts[tile] = table;
            }
            return table;
        }

        /// <summary>
        /// 给 UI 用：这个人当前生效的想法 defName 列表。**以镜像人身上那份为准**
        /// （90 号包现在真的写进 needs.mood.thoughts.memories 了，那是唯一真相）；
        /// 身上没有时才回落到 75 号时代那张字典（那条链现在只给老路径留个壳）。
        /// </summary>
        internal static bool TryGetThoughts(int tile, int pawnId, out List<string> thoughts)
        {
            thoughts = null;
            Pawn p = MirrorStream.PawnOfOriginalId(tile, pawnId);
            List<Thought_Memory> live = p != null && p.needs != null && p.needs.mood != null &&
                                         p.needs.mood.thoughts != null && p.needs.mood.thoughts.memories != null
                ? p.needs.mood.thoughts.memories.Memories
                : null;
            if (live != null)
            {
                List<string> names = new List<string>(live.Count);
                for (int i = 0; i < live.Count; i++)
                {
                    Thought_Memory m = live[i];
                    if (m != null && m.def != null && !string.IsNullOrEmpty(m.def.defName))
                    {
                        names.Add(m.def.defName);
                    }
                }
                names.Sort(StringComparer.Ordinal);
                thoughts = names;
                return true;
            }
            Dictionary<int, List<string>> table;
            return Thoughts.TryGetValue(tile, out table) && table.TryGetValue(pawnId, out thoughts) && thoughts != null;
        }

        /// <summary>给 UI 用：精神崩溃状态，"" 表示现在没有。观看端不挂 MentalState。</summary>
        internal static bool TryGetMentalState(int tile, int pawnId, out string state)
        {
            state = "";
            Dictionary<int, string> table;
            if (!Mental.TryGetValue(tile, out table) || !table.TryGetValue(pawnId, out state))
            {
                return false;
            }
            return !string.IsNullOrEmpty(state);
        }

        /// <summary>镜像图/人都没了就清掉，别让字典攒死引用。</summary>
        private static void Prune(int tile)
        {
            StaleTiles.Clear();
            foreach (KeyValuePair<int, Dictionary<int, List<string>>> kv in Thoughts)
            {
                if (kv.Key != tile && MirrorStream.MirrorMapOf(kv.Key) == null)
                {
                    StaleTiles.Add(kv.Key);
                }
            }
            for (int i = 0; i < StaleTiles.Count; i++)
            {
                Thoughts.Remove(StaleTiles[i]);
                Mental.Remove(StaleTiles[i]);
            }
        }

        // ---- 日志 ----------------------------------------------------------------------

        private static void LogMental(int tile, MentalWire w)
        {
            if (!RimLog.DiagOn)
            {
                // 精神崩溃不是高频事件，但一场仗里七八个人一起崩也不该刷屏；细节只在 -peaceorwar-diag 下打。
                return;
            }
            RimLog.Message(Prefix + " mood: mental tile=" + tile + " pawn=" + w.PawnId +
                           " state=" + (string.IsNullOrEmpty(w.State) ? "(ended)" : w.State));
        }

        private static void LogApplied(int tile, int moodApplied, int mentalSeen)
        {
            if (moodApplied == 0 && mentalSeen == 0)
            {
                return;
            }
            bool first = FirstApplyByTile.Add(tile);
            if (!first && !RimLog.DiagOn)
            {
                return;
            }
            RimLog.Message(Prefix + " mood: applied " + moodApplied + " pawn(s), " + mentalSeen +
                           " mental tile=" + tile);
        }

        /// <summary>
        /// 90 号包的想法写回诊断（-peaceorwar-diag）：`mood thoughts applied pawn=… n=… expect=…`。
        /// 只在"这一轮写出来的样子变了"时打（同样的东西 10 Hz 打一万遍没意义），
        /// 同一句话 1 秒内最多一次。expect= 是期望值那一条对应的 ExpectationDef defName
        /// （ExpectationDef.thoughtStage 反查出来的），没有期望值行就打 "-"。
        /// </summary>
        private static void LogThoughtsApplied(int tile, int pawnId, int n, string expect,
                                               int added, int updated, int removed)
        {
            if (!RimLog.DiagOn)
            {
                return;
            }
            string sig = n + "|" + expect + "|" + added + "|" + removed;
            string key = tile + ":" + pawnId;
            string prev;
            if (AppliedStamp.TryGetValue(key, out prev) && string.Equals(prev, sig, StringComparison.Ordinal))
            {
                return;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string logKey = "moodlog:" + key;
            long last;
            if (LoggedAt.TryGetValue(logKey, out last) && now - last < 1000L)
            {
                return;
            }
            if (AppliedStamp.Count > 400)
            {
                AppliedStamp.Clear();
            }
            if (LoggedAt.Count > 400)
            {
                LoggedAt.Clear();
            }
            AppliedStamp[key] = sig;
            LoggedAt[logKey] = now;
            RimLog.Message(Prefix + " mood thoughts applied pawn=" + pawnId + " n=" + n +
                           " expect=" + (string.IsNullOrEmpty(expect) ? "-" : expect) +
                           " add=" + added + " upd=" + updated + " del=" + removed + " tile=" + tile);
        }

        private static void WarnThrottled(string key, string text)
        {
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long last;
                if (LoggedAt.TryGetValue(key, out last) && now - last < LogIntervalMs)
                {
                    return;
                }
                if (LoggedAt.Count > 400)
                {
                    LoggedAt.Clear();
                }
                LoggedAt[key] = now;
                RimLog.Warning(text);
            }
            catch
            {
            }
        }
    }
}