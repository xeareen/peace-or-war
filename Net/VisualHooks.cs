using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 五个出口的拦截（方案 §3 通道 B 的发送侧）。全部是 **Postfix**：只在"原版真的做了这件事"
    /// 之后记一笔，任何一处都不改原版的行为、不改返回值、不吞异常（自己的异常自己兜）。
    ///
    /// ---- 五个出口 + 实际拦截点（审核后的正确版本）------------------------------------------
    /// 1) Mote    —— `GenSpawn.Spawn(Thing, ...)` **只登记身份**。
    ///    为什么不能在这里取字段：MoteMaker.cs:35-40 是先 GenSpawn.Spawn 再写 exactPosition/Scale/
    ///    exactRotation，SubEffecter_Sprayer 更狠（spawn 之后写 10 项且每项都吃随机）。
    ///    所以登记完要等**帧末**再快照（见 FrameEnd）。这是"抓点取不到值"的唯一正确补偿。
    /// 2) Fleck   —— `FleckSystem.CreateFleck`（**每个具体 FleckSystem 实例方法**，运行时动态挂）。
    ///    为什么不是 FleckManager.CreateFleck：那是唯一分发点没错，但 GravshipRenderer.cs:269 直接
    ///    调 `exhaustFleckSystem.CreateFleck(...)` 绕过了它。而 FleckSystem.CreateFleck 是虚方法、
    ///    实现在 FleckSystemBase&lt;T&gt; 里（1.7 实测：FleckSystemStatic / FleckSystemSplash /
    ///    FleckSystemThrown 三个闭合泛型各有一份），所以按"具体类型"挂才不漏。
    ///    FleckManager.CreateFleck 那条仍留着一个**兜底** patch：只有动态安装一个都没挂上时才生效
    ///    （FleckHookedAtSystemLevel = false），保证不会两条路各记一遍。
    /// 3) Effecter —— `Effecter.Trigger(A, B, overrideSpawnTick)`。`Effecter` 上**没有 Spawn**
    ///    （Spawn 在 EffecterDef 上，10 个重载），所以入口抓不全；Trigger 是所有 Spawn* 的汇合处。
    ///    再加 `EffecterMaintainer.AddEffecterToMaintain` 的**三个重载**，以及
    ///    `PawnRenderer.EffectersTick`（per-pawn 维持，第三条独立的路，见下）。
    /// 4) 声音   —— one-shot：`SubSoundDef.TryPlay(SoundInfo)`（唯一调用点 SoundStarter.cs:67）。
    ///    这里**故意挂在子音上**而不是 SoundStarter.PlayOneShot 上：一个 SoundDef 常有 2–3 个
    ///    subSound，接收端要按同一个 subSound 过同一道门，否则音量/音色会变。
    ///    循环音是**另一条**：不挂 Sustainer 构造器，改成每秒扫一遍
    ///    `SustainerManager.AllSustainers`（见 AnnounceSustainers）——那个构造器是 private，
    ///    而且扫表能顺带拿到"什么时候没了"，不会留下永不停止的循环音。
    /// 5) 动作   —— `Pawn_DrawTracker` 的 6 个 `Notify_*` **加** `PawnRenderer.SetAnimation`。
    ///    方案前一版只写了 6 个 Notify_*（原版 6 个调用点），漏了 SetAnimation（原版 20+ 处：
    ///    Shambler / Revenant / Devourer / 飞行 / 死亡拒绝）。
    ///
    /// ---- 帧末入口为什么是 Verse.Root.Update ------------------------------------------------
    /// Bootstrap 已经挂过 Root_Play.Update；历史记录明写"再挂一个 [HarmonyPatch] 类到
    /// Verse.Root_Play.Update 不会跑"（Bootstrap.cs:280-284，15:54 那轮）。
    /// `Verse.Root.Update` 没被任何人挂过，而且 MonoBehaviour.Update 是**整帧逻辑之后**跑的
    /// （它内部才去调 Root_Play.Update），正好是"本帧末"这个位置。
    /// </summary>
    internal static class VisualHooks
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>关掉整个发送侧只需把它设 false（接收侧不受影响）。</summary>
        internal static bool Enabled = true;

        /// <summary>重入闸：接收端重建时会回调原版入口（GenSpawn.Spawn / Trigger / TryPlay），
        /// 那些调用绝不能再被当成"本端发生的事件"发出去。</summary>
        private static int _applying;

        /// <summary>接收端重建期间把发送侧关掉（VisualRebuild 用它把 _applying 拱起来）。</summary>
        internal static void BeginApply()
        {
            _applying++;
        }

        internal static void EndApply()
        {
            if (_applying > 0)
            {
                _applying--;
            }
        }

        internal static bool Applying
        {
            get { return _applying > 0; }
        }

        // ---- 1. Mote：只登记身份，字段帧末取 ------------------------------------------------
        private struct PendingMote
        {
            public int Tile;
            public Mote Mote;
        }

        private static readonly List<PendingMote> _pendingMotes = new List<PendingMote>(64);

        // Thing 的 GetHashCode 就是 thingIDNumber，所以同一个 mote 被两条 Spawn 重载各调一次时
        // （4 参重载内部会转调 7 参重载）只会进一次。
        private static readonly HashSet<Mote> _moteSeen = new HashSet<Mote>();

        internal static void NoteMote(Map map, Mote mote)
        {
            if (mote == null || Applying || !IsLiveMap(map))
            {
                return;
            }
            if (!_moteSeen.Add(mote))
            {
                return;
            }
            PendingMote p;
            p.Tile = VisualEvent.TileOf(map);
            p.Mote = mote;
            _pendingMotes.Add(p);
        }

        // ---- 1e. MoteBubble：图标与图标色（`SetupMoteBubble` 是所有气泡的唯一初始化口）---------
        // 反编译依据（1.7）：`RimWorld.MoteBubble : MoteDualAttached`，字段只有
        //   `public Material iconMat` / `public Pawn arrowTarget` / `public MaterialPropertyBlock iconMatPropertyBlock`，
        // 图标的唯一来源是 `SetupMoteBubble(Texture2D icon, Pawn target, Color? iconColor = null)`。
        // 全库 4 个生产者（MoteMaker.MakeMoodThoughtBubble / MakeThoughtBubble / MakeInteractionBubble /
        // MakeSpeechBubble）全部经过它，mod 直接叫它也一样，所以这里就是那个"出口"。
        // 为什么颜色必须在这里抓：iconColor 只进 `iconMatPropertyBlock.SetColor(...)`，
        // 事后从 MaterialPropertyBlock 读回来分不清"没设"和"设成黑色"。
        //
        // ⚠ 别把这一个和"小人倒地那个感叹号"搞混：**倒地感叹号不是 MoteBubble，也不是任何 Mote**。
        //   反编译核实（1.7）：`Verse.PawnDownedWiggler.ProcessPostTickVisuals`（Verse/PawnDownedWiggler.cs:49-63）
        //   每 ~200 tick（TicksBetweenIncapIcons）对「倒地 + 已 spawn + 不在床上 +
        //   `HealthAIUtility.WantsToBeRescued(pawn)`」的小人调
        //   `FleckMaker.ThrowMetaIcon(pos, map, FleckDefOf.IncapIcon)`，而 ThrowMetaIcon
        //   （RimWorld/FleckMaker.cs:43-49）走的是 `map.flecks.CreateFleck(...)`
        //   → 它属于 **Fleck 通道**（KindFleck），已经由下面 FleckSystem*.CreateFleck 的动态 postfix 抓到。
        //   贴图是 Data/Core/Defs/Effects/Fleck_MetaStatus.xml:`IncapIcon` → Things/Mote/IncapIcon，
        //   fleckSystemClass = FleckSystemThrown（Fleck_Visual.xml:`FleckBase_Thrown`）。
        //   => 这一类不需要在气泡通道里补；真正需要补的是"小人头顶的气泡"（说话/想法/交互），
        //      那才是 MoteBubble（见下）。
        internal static void NoteBubbleSetup(MoteBubble bubble, Texture2D icon, Pawn arrowTarget, Color? iconColor)
        {
            if (bubble == null || Applying)
            {
                return;
            }
            VisualEvent.NoteBubbleExtras(bubble, icon, iconColor);
        }

        // ---- 1g. 气泡图标的**权威身份**：直接拦两个"身份本来就是字符串"的工厂 --------------------
        // 为什么不在 1e 里反查就完事：`SetupMoteBubble` 收到的是已经加载好的 Texture2D，字符串在那一步
        // 已经丢了，只能倒推；而下面两条工厂的形参本身就是字符串，是零误差的答案。反编译（1.7）：
        //   RimWorld/MoteMaker.cs:171  public static MoteBubble MakeThoughtBubble(Pawn pawn, string iconPath, bool maintain = false)
        //   RimWorld/MoteMaker.cs:137  public static MoteBubble MakeMoodThoughtBubble(Pawn pawn, Thought thought)
        // 两者都**return 那个 MoteBubble**（`moteBubble2` / `return moteBubble2`），所以 postfix 的
        // __result 就是刚生成的那颗气泡 —— 不需要 `ExistingMoteBubbleOn` 那种"在 pawn 脚下翻一圈"的猜法
        // （而且 MakeThoughtBubble 会先 Destroy 旧气泡，事后翻可能翻到别人的）。
        // 全库调用点（grep `MoteMaker.Make*Bubble(`）：MakeThoughtBubble 2 处、
        // MakeMoodThoughtBubble 1 处、MakeInteractionBubble 5 处、MakeSpeechBubble 2 处。
        // 后两条只有 Texture2D，仍走 1e + IconPathOf 反查（候选表已补齐）。
        internal static void NoteBubbleIconPath(MoteBubble bubble, string iconPath)
        {
            if (bubble == null || Applying || string.IsNullOrEmpty(iconPath))
            {
                return;
            }
            VisualEvent.NoteBubbleIconPath(bubble, iconPath);
        }

        internal static void NoteBubbleThoughtIcon(MoteBubble bubble, Thought thought)
        {
            if (bubble == null || Applying || thought == null)
            {
                return;
            }
            VisualEvent.NoteBubbleThoughtIcon(bubble, thought);
        }

        // ---- 1f. MoteLeaf：Initialize 的四个形参 --------------------------------------------
        // 反编译依据（1.7）：`Verse.MoteLeaf` 的 startSpatialPosition / currentSpatialPosition /
        // spawnDelay / front / treeHeight 全是 private，唯一写入口是
        //   `public void Initialize(Vector3 position, float spawnDelay, bool front, float treeHeight)`，
        // 原版唯一调用点 `Plant.cs:873-879`（def.plant.dropLeaves → MoteMaker.MakeStaticMote(Mote_Leaf)）。
        // 所以四参在 postfix 里原样抓，比事后反射四个私有字段稳（形参改名会编译报错，字段改名不会）。
        internal static void NoteLeafInit(MoteLeaf leaf, Vector3 start, float spawnDelay, bool front, float treeHeight)
        {
            if (leaf == null || Applying)
            {
                return;
            }
            VisualEvent.NoteLeafExtras(leaf, start, spawnDelay, front, treeHeight);
        }

        // ---- 2. Fleck ------------------------------------------------------------------------
        /// <summary>true = 已经按"每个具体 FleckSystem"挂上了（此时 FleckManager 那条兜底不再记）。</summary>
        internal static bool FleckHookedAtSystemLevel;

        internal static void NoteFleck(Map map, FleckCreationData data)
        {
            if (Applying || !IsLiveMap(map))
            {
                return;
            }
            VisualEvent.WriteFleck(map, data);
        }

        // ---- 3. Effecter ---------------------------------------------------------------------
        internal static void NoteEffecterTrigger(Effecter eff, TargetInfo a, TargetInfo b)
        {
            if (eff == null || Applying)
            {
                return;
            }
            Map map = MapFromTargets(a, b);
            if (!IsLiveMap(map))
            {
                return;
            }
            VisualEvent.WriteEffecterTrigger(map, eff, a, b);
        }

        internal static void NoteEffecterMaintain(EffecterMaintainer maintainer, Effecter eff,
                                                  TargetInfo a, TargetInfo b, int ticks)
        {
            if (eff == null || Applying)
            {
                return;
            }
            Map map = MapFromTargets(a, b);
            if (map == null && maintainer != null)
            {
                map = MaintainerMap(maintainer);
            }
            if (!IsLiveMap(map))
            {
                return;
            }
            VisualEvent.WriteEffecterMaintain(map, eff, a, b, ticks);
        }

        private static FieldInfo _maintainerMapField;
        private static bool _maintainerMapTried;

        /// <summary>`EffecterMaintainer.map` 是 **private 字段**，公开 API 里一个 map 访问口都没有。
        /// AddEffecterToMaintain(eff, IntVec3, ticks) 那个重载的 TargetInfo 是空的，只能从这里取。</summary>
        private static Map MaintainerMap(EffecterMaintainer maintainer)
        {
            if (!_maintainerMapTried)
            {
                _maintainerMapTried = true;
                try
                {
                    _maintainerMapField = typeof(EffecterMaintainer).GetField("map",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                }
                catch (Exception e)
                {
                    _maintainerMapField = null;
                    RimLog.Warning(Prefix + " visual hooks: reflect EffecterMaintainer.map failed: " + e.Message);
                }
                if (_maintainerMapField == null)
                {
                    RimLog.Warning(Prefix + " visual hooks: EffecterMaintainer.map NOT FOUND —" +
                                   " AddEffecterToMaintain 的格子重载无法定位地块，这类维持型特效会少发");
                }
            }
            if (_maintainerMapField == null)
            {
                return null;
            }
            try
            {
                return _maintainerMapField.GetValue(maintainer) as Map;
            }
            catch
            {
                return null;
            }
        }

        private static Map MapFromTargets(TargetInfo a, TargetInfo b)
        {
            if (a.Map != null)
            {
                return a.Map;
            }
            if (b.Map != null)
            {
                return b.Map;
            }
            if (a.HasThing && a.Thing != null)
            {
                return a.Thing.Map;
            }
            if (b.HasThing && b.Thing != null)
            {
                return b.Thing.Map;
            }
            return null;
        }

        // ---- 3c. per-pawn 的状态 effecter（PawnRenderer.EffectersTick）------------------------
        // EffectersTick 每帧每个 pawn 一次，那里**不能**发事件（那样一秒 60 条/人）。
        // 这里只登记"这个 pawn 这一阵子还活着"，帧末每 StatusSampleEveryFrames 帧采一次
        // 它身上挂着的 EffecterDef 列表，只在**列表变了**的时候发一条。
        private const int StatusSampleEveryFrames = 10;

        private static readonly Dictionary<Pawn, int> _statusPawns = new Dictionary<Pawn, int>();
        private static readonly Dictionary<int, string> _statusLastSent = new Dictionary<int, string>();

        internal static void NoteEffectersTick(PawnRenderer renderer)
        {
            if (Applying || renderer == null)
            {
                return;
            }
            Pawn pawn = renderer.renderTree != null ? renderer.renderTree.pawn : null;
            if (pawn == null || pawn.Map == null || !IsLiveMap(pawn.Map))
            {
                return;
            }
            _statusPawns[pawn] = 0;
        }

        private static FieldInfo _rendererEffectersField;
        private static FieldInfo _statusPairsField;
        /// <summary>`LiveEffecter.def`（EffecterDef）—— 旧版这里是 `Pair&lt;,&gt;.First`。</summary>
        private static FieldInfo _liveEffecterDefField;
        /// <summary>`LiveEffecter.lastMaintainTick`（int）—— 旧版这里是 `Pair&lt;,&gt;.Second`。</summary>
        private static FieldInfo _liveEffecterTickField;
        private static bool _statusReflectTried;
        private static bool _statusReflectOk;
        /// <summary>已经喊过的那句话。同一句只喊一次；结构一变（哪怕还是坏的）就是新的一句。</summary>
        private static string _statusReflectLogged = "";
        private static long _statusReflectNextMs;
        private static int _statusReflectAttempt;

        /// <summary>反射失败后的重试间隔。"永久放弃"是错的：类型可能晚到（mod 延迟装配/热重载）。</summary>
        private const int StatusReflectRetryMs = 30000;

        /// <summary>本机墙钟毫秒。只给重试节流 / 验收行用，不参与任何游戏逻辑。</summary>
        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        // 验收计数（"这条通道活了"的证据）。全部是只增不减的 long，判读表见交付文档。
        private static long _statusSampled;      // 读到 pairs 的 (地图, 人) 次数
        private static long _statusDefsSeen;     // 读到的 EffecterDef 总条数（含重复采样）
        private static long _statusSent;         // 发出去的 9 号事件（"这些 def 挂在他身上"）
        private static long _statusRetracts;     // 发出去的 9 号收摊（count=0）
        private static string _statusLastSig = "";   // 最近一次发出去的签名（def 名逗号串）
        private static bool _statusAliveLogged;
        private static long _lastStatusStatsMs;
        private static long _statusDefsSeenAtLog;
        private static long _statusSentAtLog;
        private static long _statusRetractsAtLog;
        private static string _recvStatsAtLog = "";

        /// <summary>
        /// 反射走两级 private。**2026-12-09 按反编译校正过**，原文：
        ///   · `Verse/PawnRenderer.cs:35`       `private PawnStatusEffecters effecters;`
        ///   · `Verse/PawnStatusEffecters.cs:5` `internal struct PawnStatusEffecters(Pawn pawn)`
        ///   · `Verse/PawnStatusEffecters.cs:50` `private List&lt;LiveEffecter&gt; pairs = new List&lt;LiveEffecter&gt;();`
        ///   · `Verse/PawnStatusEffecters.cs:7-13`
        ///        `private class LiveEffecter : IFullPoolable { public EffecterDef def;`
        ///        `public Effecter effecter; public int lastMaintainTick; }`
        /// 上一版按 `Verse.Pair&lt;,&gt;.First/Second` 读：`pairs` 的元素类型是 LiveEffecter，
        /// `LiveEffecter.GetProperty("First")` 返回 null ⇒ 第一次尝试就掉进
        /// "Pair&lt;,&gt;.First/Second not found"，`_statusReflectOk` 永远 false ⇒ **通道从启动就是死的**
        /// （每次启动一行 warning，然后什么都不发）。
        ///
        /// 现在分两类报，因为处理方式不一样：
        ///   · `lookup`（拿不到）：目标成员本身不存在 —— 换版本/换 DLC/别的 mod 改了类型。
        ///     日志点名**哪一个成员**找不到，并列出那个类型上**实际有**的字段，下一次照着改即可；
        ///   · `shape`（结构变了）：成员都在，但**类型对不上** —— 点名期望类型 vs 实际类型。
        /// 两类都在 `StatusReflectRetryMs` 后重试（不是永久放弃）；同一句话只喊一次。
        /// </summary>
        private static void EnsureStatusReflection()
        {
            if (_statusReflectOk)
            {
                return;
            }
            long now = NowMs();
            if (_statusReflectTried && now < _statusReflectNextMs)
            {
                return;
            }
            _statusReflectTried = true;
            _statusReflectNextMs = now + StatusReflectRetryMs;
            _statusReflectAttempt++;

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            string state;
            _rendererEffectersField = null;
            _statusPairsField = null;
            _liveEffecterDefField = null;
            _liveEffecterTickField = null;
            try
            {
                _rendererEffectersField = typeof(PawnRenderer).GetField("effecters", flags);
                if (_rendererEffectersField == null)
                {
                    state = "lookup PawnRenderer.effecters 不存在（本类型的字段有 " +
                            FieldList(typeof(PawnRenderer)) + "）";
                }
                else
                {
                    // PawnStatusEffecters 的可见性不是 public（CS0122），所以类型从字段上取，不写 typeof。
                    Type statusType = _rendererEffectersField.FieldType;
                    _statusPairsField = statusType.GetField("pairs", flags);
                    if (_statusPairsField == null)
                    {
                        state = "lookup " + statusType.Name + ".pairs 不存在（本类型的字段有 " +
                                FieldList(statusType) + "）";
                    }
                    else
                    {
                        state = CheckPairsShape(statusType, _statusPairsField.FieldType);
                    }
                }
            }
            catch (Exception e)
            {
                state = "threw " + e.GetType().Name + ": " + e.Message;
            }

            _statusReflectOk = state.StartsWith("ok ", StringComparison.Ordinal);
            if (_statusReflectLogged != state)
            {
                _statusReflectLogged = state;
                if (_statusReflectOk)
                {
                    RimLog.Message(Prefix + " status effecter channel: 反射就绪（第 " + _statusReflectAttempt +
                                   " 次尝试）— " + state.Substring(3) +
                                   "；小人身上的状态特效（hediff/精神状态驱动）现在会同步");
                }
                else
                {
                    RimLog.Warning(Prefix + " status effecter channel: OFF（第 " + _statusReflectAttempt +
                                   " 次尝试，每 " + (StatusReflectRetryMs / 1000) + " 秒重试）— " + state +
                                   " → 小人身上的状态特效不会同步");
                    _statusReflectTried = true;
                }
            }
        }

        /// <summary>
        /// 二级校验：`pairs` 必须是 `List&lt;T&gt;`，且 T 上要有 `def: EffecterDef` 与
        /// `lastMaintainTick: int`。返回 `"ok …"` 或 `"shape …/lookup …"`（见 EnsureStatusReflection 的注释）。
        /// </summary>
        private static string CheckPairsShape(Type statusType, Type listType)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type elem = null;
            if (listType.IsGenericType && listType.GetGenericTypeDefinition() == typeof(List<>))
            {
                elem = listType.GetGenericArguments()[0];
            }
            if (elem == null)
            {
                return "shape " + statusType.Name + ".pairs 期望 List<T>，实际 " + listType.FullName;
            }
            _liveEffecterDefField = elem.GetField("def", flags);
            _liveEffecterTickField = elem.GetField("lastMaintainTick", flags);
            if (_liveEffecterDefField == null || _liveEffecterTickField == null)
            {
                string missing = _liveEffecterDefField == null && _liveEffecterTickField == null
                                     ? "def 和 lastMaintainTick"
                                     : (_liveEffecterDefField == null ? "def" : "lastMaintainTick");
                return "shape " + listType.Name + " 的元素类型 " + elem.Name + " 上找不到 " + missing +
                       "（该类型的字段有 " + FieldList(elem) + "）";
            }
            if (_liveEffecterDefField.FieldType != typeof(EffecterDef))
            {
                return "shape " + elem.Name + ".def 期望 " + typeof(EffecterDef).FullName +
                       "，实际 " + _liveEffecterDefField.FieldType.FullName;
            }
            if (_liveEffecterTickField.FieldType != typeof(int))
            {
                return "shape " + elem.Name + ".lastMaintainTick 期望 System.Int32，实际 " +
                       _liveEffecterTickField.FieldType.FullName;
            }
            return "ok PawnRenderer.effecters:" + statusType.Name + " → pairs:" + listType.Name + "<" +
                   elem.Name + ">，按 def/lastMaintainTick 读";
        }

        /// <summary>一个类型上**实际有**的字段名（含 private，最多 16 个）。只用来让日志能照着改。</summary>
        private static string FieldList(Type t)
        {
            try
            {
                FieldInfo[] list = t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                string s = "";
                for (int i = 0, n = 0; i < list.Length && n < 16; i++, n++)
                {
                    if (n > 0)
                    {
                        s += ",";
                    }
                    s += list[i].Name;
                }
                if (list.Length > 16)
                {
                    s += ",…(+" + (list.Length - 16) + ")";
                }
                return s.Length == 0 ? "（无）" : s;
            }
            catch (Exception e)
            {
                return "（列不出来：" + e.Message + "）";
            }
        }

        private static void SampleStatusEffecters(Map map)
        {
            if (!_statusReflectOk || _statusPawns.Count == 0)
            {
                return;
            }
            List<EffecterDef> defs = null;
            List<int> since = null;
            List<Pawn> dead = null;
            foreach (KeyValuePair<Pawn, int> kv in _statusPawns)
            {
                Pawn pawn = kv.Key;
                if (pawn == null || pawn.Destroyed || pawn.Map != map)
                {
                    if (dead == null)
                    {
                        dead = new List<Pawn>();
                    }
                    dead.Add(pawn);
                    continue;
                }
                defs = defs ?? new List<EffecterDef>(4);
                since = since ?? new List<int>(4);
                defs.Clear();
                since.Clear();
                if (!ReadStatusEffecters(pawn, defs, since))
                {
                    continue;
                }
                _statusSampled++;
                _statusDefsSeen += defs.Count;
                string sig = Signature(defs);
                _statusLastSig = sig;
                if (!_statusAliveLogged && defs.Count > 0)
                {
                    // "这条通道活了"的**第一行**证据：反射成功 + 真的在某个活人身上读到了 def。
                    _statusAliveLogged = true;
                    RimLog.Message(Prefix + " status effecter channel: 活了 — pawn=" + pawn.thingIDNumber +
                                   " (" + pawn.LabelShortCap + ") defs=" + defs.Count + " [" + sig + "]");
                }
                // 键必须带地块：不同图主的 thingIDNumber 各自从 1 开始，同号不同人是常态。
                int id = VisualEvent.TileOf(map) * 100003 + pawn.thingIDNumber;
                string last;
                if (_statusLastSent.TryGetValue(id, out last) && last == sig)
                {
                    continue;
                }
                _statusLastSent[id] = sig;
                if (defs.Count == 0)
                {
                    // 空列表 = 这个人身上已经没有了。发一条 count=0 让接收端收摊。
                    VisualEvent.WriteStatusRetract(map, pawn);
                    _statusRetracts++;
                    continue;
                }
                VisualEvent.WriteStatusEffecters(map, pawn, defs, since);
                _statusSent++;
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    _statusPawns.Remove(dead[i]);
                }
            }
        }

        private static bool ReadStatusEffecters(Pawn pawn, List<EffecterDef> defs, List<int> since)
        {
            if (!_statusReflectOk)
            {
                return false;
            }
            try
            {
                object renderer = pawn.Drawer != null ? (object)pawn.Drawer.renderer : null;
                if (renderer == null)
                {
                    return false;
                }
                // `PawnStatusEffecters` 是 **struct**，所以这里是"装箱副本"。
                // 但 `pairs` 是 `List<LiveEffecter>`（引用类型），箱子里拿到的仍然是**活着的那些
                // LiveEffecter 实例** —— 字段值是当前值，不是快照。这也是我们不关心装箱的原因。
                object boxed = _rendererEffectersField.GetValue(renderer);
                if (boxed == null)
                {
                    return false;
                }
                object listObj = _statusPairsField.GetValue(boxed);
                System.Collections.IList list = listObj as System.Collections.IList;
                if (list == null)
                {
                    return false;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    object item = list[i];
                    if (item == null)
                    {
                        continue;
                    }
                    EffecterDef def = _liveEffecterDefField.GetValue(item) as EffecterDef;
                    if (def == null)
                    {
                        continue;
                    }
                    // `lastMaintainTick` = 最后一次被 HediffComp/精神状态续期的 TicksGame
                    // （Verse/PawnStatusEffecters.cs:33-36 Maintain()）。它是"这个特效此刻还在"的
                    // 时间戳，不是"什么时候开始挂的" —— 接收端按它算 elapsed 正好 ≈ 0，
                    // 于是 ticksLeft ≈ def.maintainTicks，等价于"按原版的维持时长重新挂一份"。
                    object tick = _liveEffecterTickField.GetValue(item);
                    defs.Add(def);
                    since.Add(tick is int ? (int)tick : 0);
                }
                return true;
            }
            catch (Exception e)
            {
                // 读到一半炸了 = 结构在这次运行里变了（热重载/别的 mod 动了字段）。
                // 不静默：把状态改回"坏的"，让 EnsureStatusReflection 30 秒后重试并**重新点名**。
                _statusReflectOk = false;
                _statusReflectNextMs = 0L;
                string state = "threw 读 pairs 时： " + e.GetType().Name + ": " + e.Message;
                if (_statusReflectLogged != state)
                {
                    _statusReflectLogged = state;
                    RimLog.Warning(Prefix + " status effecter channel: OFF — " + state +
                                   " → 小人身上的状态特效不会同步（30 秒后重试反射）");
                }
                return false;
            }
        }

        /// <summary>
        /// 10 秒一条的"这条通道到底在不在跑"。**不看画面就能判读**：
        ///   · `reflect=ok` + `sampled&gt;0` ⇒ 反射真读到了（上一版的坏代码永远不会打出这一行，
        ///     只会在启动时打一条 `status effecter channel: OFF — shape …`）；
        ///   · `defs&gt;0 / sent&gt;0`          ⇒ 真有小人身上挂着 hediff/精神状态特效，且已经发出去；
        ///   · `samples` 涨而 `defs` 不涨      ⇒ 通道活着、只是此刻没人挂特效（正常，不是故障）；
        ///   · `retract&gt;0`                ⇒ 特效消失后接收端被**明确告知**收摊（不靠租约自然过期）。
        /// </summary>
        private static void LogStatusChannelStats()
        {
            // 这条行同时覆盖两个方向：发送侧（本端是图主）和接收侧（本端是观看端）。
            // 纯观看端永远不会走到发送侧的采样，所以不能只看 _statusAliveLogged。
            if (!_statusAliveLogged && !VisualRebuild.StatusChannelAny())
            {
                return;   // 从没读到过、也从没收到过：EnsureStatusReflection 已经喊过 OFF 了，别加噪音
            }
            string recv = VisualRebuild.StatusChannelStats();
            // 有变化（有人身上真挂着特效 / 接收端真挂上了）就 10 秒一条；
            // 通道活着但没人挂（defs 不涨、recv 也没变）降到 60 秒一条，免得安静局里刷屏 ——
            // 判读表里"sampled 在涨就是活的"照样成立。
            bool hot = _statusDefsSeen > _statusDefsSeenAtLog || _statusSent > _statusSentAtLog ||
                       _statusRetracts > _statusRetractsAtLog || recv != _recvStatsAtLog;
            long period = hot ? 10000L : 60000L;
            long now = NowMs();
            if (now - _lastStatusStatsMs < period)
            {
                return;
            }
            _lastStatusStatsMs = now;
            _statusDefsSeenAtLog = _statusDefsSeen;
            _statusSentAtLog = _statusSent;
            _statusRetractsAtLog = _statusRetracts;
            _recvStatsAtLog = recv;
            RimLog.Message(Prefix + " status effecter channel: reflect=" + (_statusReflectOk ? "ok" : "off") +
                           " sampled=" + _statusSampled + " defs=" + _statusDefsSeen +
                           " sent=" + _statusSent + " retract=" + _statusRetracts +
                           " last=[" + _statusLastSig + "]" +
                           " | recv " + recv);
        }

        // ---- 3e. 咀嚼特效（吃东西的"动画"本体）----------------------------------------------
        //
        // 用户 2026-12-08 实测：「模拟图里面吃东西没有动画，原版吃东西动画得有」。
        //
        // 反编译取证（1.7）：普通小人吃饭**不走 AnimationDef**（全库 12 个 AnimationDef 全带
        // [MayRequireAnomaly]，见 RimWorld.AnimationDefOf），也**不走 ForcedBodyOffset**
        // （`JobDriver_Ingest` 没有覆写它）。吃饭看得见的东西只有三样：
        //   1) `Toils_Ingest.AddIngestionEffects`（RimWorld/Toils_Ingest.cs:355-393）里的
        //      `toil.WithEffect(...)`：取 `IngestibleProperties.ingestEffect` 这个 **EffecterDef**，
        //      每 tick 拿 (actor, 食物/餐盘格) 去 `EffectTick`；
        //   2) `ingestSound`（循环音，已由 AnnounceSustainers 那条独立覆盖）；
        //   3) `rotationTracker.FaceCell(食物)`（朝向已由 90 号流转发）。
        // 数据侧核实：`Data/Core/Defs/Things/…Items_Food.xml` 里 MealSimple/MealSurvivalPack/
        // Kibble/Pemmican 全是 `<ingestEffect>EatVegetarian</ingestEffect>`，而
        // `Data/Core/Defs/Effects/Effecter_Ingest.xml` 的 EatVegetarian =
        // `SubEffecter_SprayerContinuous` + `Mote_FoodBitVegetarian`，`ticksBetweenMotes=20`。
        // **所以"吃饭动画"就是每 20 tick 从嘴/食物之间喷一粒食物渣。**
        //
        // 为什么原来镜像端没有：`ToilEffects.WithEffect`（Verse.AI/ToilEffects.cs:84-123）是在
        // **toil 的 preTickAction 里**自己 `def.Spawn()` + `Trigger` + 每 tick `EffectTick` 的，
        // 既不进 `EffecterMaintainer`（所以 3a/3b/3c 那三个维持补丁抓不到），也不进
        // `PawnStatusEffecters.pairs`（所以 3d 那条也抓不到）。现有的
        // `Effecter.Trigger` 补丁（下面 Patch_VisualEffecterTrigger）只发出了"创建+触发"那一次，
        // 而 `SubEffecter_SprayerContinuous` 的 `SubTrigger` 一颗粒子都不生成
        // （Verse/SubEffecter_SprayerContinuous.cs:15-27：粒子只在 `SubEffectTick` 里产生，
        //   而 `makeMoteOnSubtrigger` 默认为 false）——于是镜像端**一粒渣都没有**。
        //
        // 补法：不新建消息号，直接复用已有的 4 号事件 `KindEffecterMaintain`
        // （`EffecterMaintainer.AddEffecterToMaintain` 那条通道，接收端 VisualRebuild.BuildEffecter
        //  已经在处理），在 toil 构造那一刻把"这个特效要维持 ticksLeftThisToil 个 tick"发一次。
        // 本端不额外 Spawn/Trigger 任何东西（`def.Spawn()` 只在堆上 new 一个壳，不进任何地图），
        // 所以图主自己的画面逐字不变。
        internal static void NoteIngestionEffect(Toil toil, Pawn chewer, TargetIndex ingestibleInd,
                                                 TargetIndex eatSurfaceInd)
        {
            if (toil == null || chewer == null || Applying)
            {
                return;
            }
            // 只挂一次（AddIngestionEffects 每个 toil 构造期调一次；万一被复用，这里兜住）。
            toil.AddPreTickIntervalAction((int delta) =>
            {
                try
                {
                    SendIngestionEffect(toil, chewer, ingestibleInd, eatSurfaceInd);
                }
                catch (Exception e)
                {
                    RimLog.Warning(Prefix + " visual hooks: ingest effect failed: " + e.Message);
                }
            });
        }

        /// <summary>
        /// toil 开跑后的第一次 interval tick 发一条维持事件，租期 = 这个 toil 剩下的 tick 数
        /// （`JobDriver.ticksLeftThisToil` 已被 `ChewIngestible` 的 initAction 写成
        /// `baseIngestTicks * durationMultiplier`，就是原版嚼完要多久）。
        /// 一个 toil 只发一条 —— 靠 ConditionalWeakTable 记"这个 toil 发过了"，
        /// 不用托管堆上的假状态，toil 被回池/回收后条目自己消失。
        /// </summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Toil, object> _ingestSent =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Toil, object>();

        private static void SendIngestionEffect(Toil toil, Pawn chewer, TargetIndex ingestibleInd,
                                                TargetIndex eatSurfaceInd)
        {
            Pawn actor = toil.actor;
            if (actor == null || actor.Destroyed || !actor.Spawned || actor.Map == null)
            {
                return;
            }
            Map map = actor.Map;
            if (!IsLiveMap(map))
            {
                return;
            }
            if (_ingestSent.TryGetValue(toil, out IngestSentSeen))
            {
                return;
            }
            Job job = actor.CurJob;
            if (job == null)
            {
                return;
            }
            JobDriver drv = actor.jobs != null ? actor.jobs.curDriver : null;
            if (drv == null)
            {
                return;
            }
            int ticks = drv.ticksLeftThisToil;
            if (ticks <= 0)
            {
                return;
            }
            LocalTargetInfo ing = job.GetTarget(ingestibleInd);
            Thing ingThing = ing.Thing;
            if (ingThing == null || ingThing.def == null || ingThing.def.ingestible == null)
            {
                return;
            }
            // 和原版同一个选择口径（Toils_Ingest.cs:364-368）：低智商生物用 ingestEffectEat。
            EffecterDef def = ingThing.def.ingestible.ingestEffect;
            if (chewer.RaceProps != null && (int)chewer.RaceProps.intelligence < 1 &&
                ingThing.def.ingestible.ingestEffectEat != null)
            {
                def = ingThing.def.ingestible.ingestEffectEat;
            }
            if (def == null)
            {
                return;
            }
            // A = 干活的人（原版 `effecter.Trigger(toil.actor, …)`），B = 食物 / 餐盘格。
            TargetInfo a = new TargetInfo(actor);
            TargetInfo b;
            if (eatSurfaceInd != TargetIndex.None && job.GetTarget(eatSurfaceInd).IsValid)
            {
                b = job.GetTarget(eatSurfaceInd).ToTargetInfo(map);
            }
            else
            {
                b = new TargetInfo(ingThing);
            }
            if (!b.IsValid)
            {
                b = new TargetInfo(actor.Position, map);
            }
            _ingestSent.Add(toil, IngestSentMarker);
            Effecter shell = def.Spawn();          // 只在堆上，不进地图：图主画面不变
            if (shell == null)
            {
                return;
            }
            VisualEvent.WriteEffecterMaintain(map, shell, a, b, ticks);
            VisualRebuild.NoteIngestEffectSent();
        }

        private static readonly object IngestSentMarker = new object();
        private static object IngestSentSeen;   // TryGetValue 的 out 槽（只是给"发过了"当占位值）

        private static string Signature(List<EffecterDef> defs)
        {
            if (defs.Count == 0)
            {
                return "";
            }
            List<string> names = new List<string>(defs.Count);
            for (int i = 0; i < defs.Count; i++)
            {
                names.Add(defs[i].defName);
            }
            names.Sort(StringComparer.Ordinal);
            return string.Join("|", names.ToArray());
        }

        // ---- 4. 声音：one-shot --------------------------------------------------------------
        internal static void NoteOneShot(SubSoundDef sub, SoundInfo info)
        {
            if (sub == null || Applying)
            {
                return;
            }
            SoundDef def = sub.parentDef;
            if (def == null)
            {
                return;
            }
            // **只发锚在世界里的声音**（Maker 有地图）。on-camera 那一批是 UI 点击音与环境音
            // （雨/风/MusicManagerPlay），它们不是"这张图上发生的事件"：
            //   · 转发出去等于把图主的界面音/环境音播给所有人，与"世界一致"无关；
            //   · 环境音在镜像端本来就该由镜像端自己的天气/温度去决定（那是 78 号状态层的活）。
            // 这条口径写在这里，是因为"声音算不算必须一致"（方案 §9.2）还没定；真要连环境音一起
            // 对齐，改这一处判断即可，协议不用动。
            if (info.IsOnCamera)
            {
                return;
            }
            Map map = info.Maker.Map;
            if (map == null || !IsLiveMap(map))
            {
                return;
            }
            VisualEvent.WriteOneShot(map, def, sub, info);
        }

        // ---- 4b. 声音：循环音（每秒扫一遍在响的 Sustainer）------------------------------------
        // 键 = 地块 + defName + 发芽点（thingID 或格子），这样"同一个循环音"能被认出来是同一个。
        // 表里存的是**上一轮的完整条目**（不只是 key）：发 end 时要把发芽点一起带过去，
        // 否则接收端不知道该停哪一个（同一个 SoundDef 可能同时挂在两个人身上）。
        private static readonly Dictionary<string, VisualEvent.SustainerWire> _sustainersLast =
            new Dictionary<string, VisualEvent.SustainerWire>(StringComparer.Ordinal);

        private static int _lastSustainerTick = int.MinValue;

        private static void AnnounceSustainers(int hostTick)
        {
            if (_lastSustainerTick != int.MinValue && hostTick - _lastSustainerTick < VisualEvent.SustainerAnnounceTicks)
            {
                return;
            }
            _lastSustainerTick = hostTick;
            Verse.Sound.SoundRoot root = null;
            try
            {
                root = Find.SoundRoot;
            }
            catch
            {
                return;
            }
            if (root == null || root.sustainerManager == null)
            {
                return;
            }
            List<Sustainer> all = root.sustainerManager.AllSustainers;
            if (all == null)
            {
                return;
            }

            Dictionary<string, VisualEvent.SustainerWire> current =
                new Dictionary<string, VisualEvent.SustainerWire>(StringComparer.Ordinal);
            for (int i = 0; i < all.Count; i++)
            {
                Sustainer s = all[i];
                if (s == null || s.def == null)
                {
                    continue;
                }
                // 口径同 one-shot：只报锚在世界里的循环音。on-camera 那批（雨/风）是环境音，
                // 属于"镜像端自己该不该响"的问题，不在这条通道的职责里（方案 §9.2 未定）。
                if (s.info.IsOnCamera)
                {
                    continue;
                }
                Map map = s.info.Maker.Map;
                if (map == null || !IsLiveMap(map))
                {
                    continue;
                }
                string key = SustainerKey(map, s);
                if (key == null || current.ContainsKey(key))
                {
                    continue;
                }
                VisualEvent.SustainerWire wire;
                wire.Def = s.def;
                wire.DefName = s.def.defName;
                wire.Info = s.info;
                wire.Op = VisualEvent.SustainerAlive;
                current[key] = wire;
            }

            // 分组：一块地一条事件（一条最多 8 个 Sustainer，正常情况远远够）。
            Dictionary<int, List<VisualEvent.SustainerWire>> perTile =
                new Dictionary<int, List<VisualEvent.SustainerWire>>();
            foreach (KeyValuePair<string, VisualEvent.SustainerWire> kv in current)
            {
                int tile = keyTile(kv.Key);
                List<VisualEvent.SustainerWire> bucket;
                if (!perTile.TryGetValue(tile, out bucket))
                {
                    bucket = new List<VisualEvent.SustainerWire>(2);
                    perTile[tile] = bucket;
                }
                bucket.Add(kv.Value);
            }
            foreach (KeyValuePair<string, VisualEvent.SustainerWire> kv in _sustainersLast)
            {
                if (current.ContainsKey(kv.Key))
                {
                    continue;
                }
                // 上一秒还在响、现在没了 → 明确发一条 end（不然接收端要等租约过期，最多多响 3 秒）。
                int tile = keyTile(kv.Key);
                List<VisualEvent.SustainerWire> bucket;
                if (!perTile.TryGetValue(tile, out bucket))
                {
                    bucket = new List<VisualEvent.SustainerWire>(2);
                    perTile[tile] = bucket;
                }
                VisualEvent.SustainerWire end = kv.Value;
                end.Def = null;
                end.Op = VisualEvent.SustainerEnd;
                bucket.Add(end);
            }

            foreach (KeyValuePair<int, List<VisualEvent.SustainerWire>> kv in perTile)
            {
                Map map = MirrorStream.OwnedMapOf(kv.Key);
                if (map == null)
                {
                    continue;
                }
                VisualEvent.WriteSustainerBatch(map, kv.Value);
            }

            _sustainersLast.Clear();
            foreach (KeyValuePair<string, VisualEvent.SustainerWire> kv in current)
            {
                _sustainersLast[kv.Key] = kv.Value;
            }
        }

        private static string SustainerKey(Map map, Sustainer s)
        {
            int tile = VisualEvent.TileOf(map);
            if (tile < 0)
            {
                return null;
            }
            TargetInfo maker = s.info.Maker;
            string at;
            if (maker.HasThing && maker.Thing != null)
            {
                at = "t" + maker.Thing.thingIDNumber;
            }
            else if (maker.IsValid)
            {
                at = "c" + maker.Cell.x + "," + maker.Cell.z;
            }
            else
            {
                at = "x";
            }
            return tile + "|" + s.def.defName + "|" + at;
        }

        private static int keyTile(string key)
        {
            int bar = key.IndexOf('|');
            int tile;
            if (bar > 0 && int.TryParse(key.Substring(0, bar), out tile))
            {
                return tile;
            }
            return -1;
        }

        // ---- 5. 动作 -------------------------------------------------------------------------
        internal static void NoteAnimation(PawnRenderer renderer, AnimationDef def)
        {
            if (renderer == null || Applying || renderer.renderTree == null)
            {
                return;
            }
            Pawn pawn = renderer.renderTree.pawn;
            if (pawn == null || pawn.Map == null || !IsLiveMap(pawn.Map))
            {
                return;
            }
            // animationStartTick 是 PawnRenderTree 的 public 字段（方案 §3 已确认可重建），
            // postfix 时 SetAnimation 已经把它写成当前 tick 了。
            int startTick = renderer.renderTree.animationStartTick;
            VisualEvent.WriteAnimation(pawn.Map, pawn, def, startTick);
        }

        internal static void NoteNotifySpawned(Pawn_DrawTracker drawer)
        {
            Pawn p = PawnOf(drawer);
            if (p == null || Applying || p.Map == null || !IsLiveMap(p.Map))
            {
                return;
            }
            VisualEvent.WriteNotifyPlain(p.Map, p, VisualEvent.NotifySpawned);
        }

        internal static void NoteNotifyWarmingCast(Pawn_DrawTracker drawer, ShootLine line, IntVec3 shootPos)
        {
            Pawn p = PawnOf(drawer);
            if (p == null || Applying || p.Map == null || !IsLiveMap(p.Map))
            {
                return;
            }
            VisualEvent.WriteNotifyWarmingCast(p.Map, p, line, shootPos);
        }

        internal static void NoteNotifyDamage(Pawn_DrawTracker drawer, DamageInfo dinfo, byte kind)
        {
            Pawn p = PawnOf(drawer);
            if (p == null || Applying || p.Map == null || !IsLiveMap(p.Map))
            {
                return;
            }
            VisualEvent.WriteNotifyDamage(p.Map, p, kind, dinfo);
        }

        internal static void NoteNotifyMelee(Pawn_DrawTracker drawer, Thing target)
        {
            Pawn p = PawnOf(drawer);
            if (p == null || Applying || p.Map == null || !IsLiveMap(p.Map))
            {
                return;
            }
            VisualEvent.WriteNotifyThing(p.Map, p, VisualEvent.NotifyMeleeAttackOn, target);
        }

        internal static void NoteNotifyDebugAffected(Pawn_DrawTracker drawer)
        {
            Pawn p = PawnOf(drawer);
            if (p == null || Applying || p.Map == null || !IsLiveMap(p.Map))
            {
                return;
            }
            VisualEvent.WriteNotifyPlain(p.Map, p, VisualEvent.NotifyDebugAffected);
        }

        /// <summary>`Pawn_DrawTracker.pawn` 是 **private 字段**，但 `renderer.renderTree.pawn` 是
        /// public + public（1.7 实测），所以这条链不需要反射。</summary>
        private static Pawn PawnOf(Pawn_DrawTracker drawer)
        {
            if (drawer == null || drawer.renderer == null || drawer.renderer.renderTree == null)
            {
                return null;
            }
            return drawer.renderer.renderTree.pawn;
        }

        // =====================================================================================
        // 帧末
        // =====================================================================================

        private static int _lastFrame = -1;          // UnityEngine.Time.frameCount 去重
        private static int _lastStatusSampleFrame = -1;
        private static int _frameCount;
        private static bool _loggedActive;
        private static int _lastFixStatsTick = -100000;   // 不用 int.MinValue：那样 `hostTick - 它` 会溢出成负数，永远打不出来
        private static bool _probed;

        /// <summary>验收行间隔：600 tick = 1x 下 10 秒。</summary>
        private const int FixStatsEveryTicks = 600;

        /// <summary>
        /// 「小人动作」这批修复的**挂载取证**（一次性）。口径和 Bootstrap.LogPatchOwner 一样：
        /// 问 Harmony 要补丁表，看 owners 里有没有我们 —— "RegisterPatches 里打了成功日志"和
        /// "目标方法上真有我们的补丁"是两件事（2026-12-08 那轮就是靠猜分的）。
        /// `Pawn.DrawPos` 那一行期望是 **mine=False**：那个会把 jitterer/leaner/ForcedBodyOffset
        /// 全抹平的 postfix 已经删了，它要是 True 说明又有人加回去了。
        /// </summary>
        private static void ProbeFixPatches()
        {
            if (_probed)
            {
                return;
            }
            _probed = true;
            try
            {
                ProbePatch("Pawn_DrawTracker.OffsetForcedByJob",
                           AccessTools.Method(typeof(Verse.Pawn_DrawTracker), "OffsetForcedByJob"));
                // 飞行高度的两项（2026-12-09 本版）。两行都期望 mine=True；
                // mine=False 就是"会飞的人贴地飘"，别的日志推翻不了这两行。
                ProbePatch("Pawn_DrawTracker.FlyingOffset (飞行高度 XZ)",
                           AccessTools.Method(typeof(Verse.Pawn_DrawTracker), "FlyingOffset"));
                ProbePatch("Pawn_DrawTracker.FlightYOffset (飞行高度 Y)",
                           AccessTools.Method(typeof(Verse.Pawn_DrawTracker), "FlightYOffset"));
                ProbePatch("PawnRenderer.LayingFacing",
                           AccessTools.Method(typeof(Verse.PawnRenderer), "LayingFacing"));
                ProbePatch("Toils_Ingest.AddIngestionEffects",
                           AccessTools.Method(typeof(RimWorld.Toils_Ingest),
                                              nameof(RimWorld.Toils_Ingest.AddIngestionEffects)));
                ProbePatch("Pawn.DrawPos (期望 mine=False：已删除的那个破坏性 postfix)",
                           AccessTools.PropertyGetter(typeof(Pawn), "DrawPos"));
                // 武器 / 手里拿的东西（2026-12-08 本版）。两行都期望 mine=True；
                // mine=False 就是"手上那把枪还是画不出来"，其它任何日志都推翻不了这一行。
                ProbePatch("PawnRenderUtility.DrawEquipmentAndApparelExtras (武器)",
                           AccessTools.Method(typeof(Verse.PawnRenderUtility),
                                              nameof(Verse.PawnRenderUtility.DrawEquipmentAndApparelExtras)));
                ProbePatch("PawnRenderNodeWorker_Carried.PostDraw (手里拿的东西)",
                           AccessTools.Method(typeof(Verse.PawnRenderNodeWorker_Carried),
                                              nameof(Verse.PawnRenderNodeWorker_Carried.PostDraw)));
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " patch probe (anim fixes) failed: " + e.Message);
            }
        }

        private static void ProbePatch(string label, MethodBase target)
        {
            if (target == null)
            {
                RimLog.Error(Prefix + " patch probe: " + label + " target NOT FOUND");
                return;
            }
            Patches patches = Harmony.GetPatchInfo(target);
            bool mine = patches != null && patches.Owners != null && patches.Owners.Contains("xeareen.peaceorwar");
            string owners = patches == null || patches.Owners == null ? "" : string.Join(",", patches.Owners);
            RimLog.Message(Prefix + " patch probe: " + label + " mine=" + mine + " owners=[" + owners + "]");
        }

        /// <summary>
        /// 每帧一次（Verse.Root.Update postfix，整帧逻辑之后）。顺序是硬要求：
        /// 先补帧末快照（Mote 的字段到这时候才写全），再编码发送。
        /// </summary>
        internal static void FrameEnd()
        {
            if (!Enabled)
            {
                return;
            }
            int frame = UnityEngine.Time.frameCount;
            if (frame == _lastFrame)
            {
                return;   // 同一帧被两个补丁各叫一次时只跑一次
            }
            _lastFrame = frame;
            _frameCount++;
            try
            {
                if (Current.Game == null || Find.TickManager == null || Current.ProgramState != ProgramState.Playing)
                {
                    return;
                }
                VisualEvent.EnsureRegistered();
                InstallDynamicHooks();

                int hostTick = Find.TickManager.TicksGame;
                PendingMotesToWire();

                // 接收端的租约（循环音、状态 effecter）必须在**每帧**检查：
                // 图主一旦停发，就再也没有"收到包"这个事件可以驱动收摊。
                VisualRebuild.TickLeases();
                VisualRebuild.TickStatusLeases();

                if (_frameCount % StatusSampleEveryFrames == 0)
                {
                    EnsureStatusReflection();
                    SampleAllOwnedMaps(hostTick);
                }
                AnnounceSustainers(hostTick);
                VisualEvent.FlushAll(hostTick);
                // 弹丸的"本帧已发过"去重表每帧清空（只压一帧，不会无限增长）。
                _projSeen.Clear();

                if (!_loggedActive)
                {
                    _loggedActive = true;
                    RimLog.Message(Prefix + " visual events: 发送侧已启用（91 号）；" +
                                   "fleck=" + (FleckHookedAtSystemLevel ? "per-system" : "manager-fallback") +
                                   " bodyBudget=" + VisualEvent.BodyBudget +
                                   " maxEvents/frame=" + VisualEvent.MaxEventsPerFrame);
                    ProbeFixPatches();
                }

                // 「小人动作」那批修复的验收行：只在镜像端真的动起来之后才打，单机零噪音。
                if (hostTick - _lastFixStatsTick >= FixStatsEveryTicks)
                {
                    _lastFixStatsTick = hostTick;
                    if (VisualRebuild.FixStatsNonZero())
                    {
                        RimLog.Message(Prefix + " mirror anim: " + VisualRebuild.FixStats());
                    }
                    // 弹丸通道的验收行：累计值，只有真的抓/画到过才打（单机、没开过枪时零噪音）。
                    if (_projSent > 0 || _projSkippedInstant > 0 || VisualRebuild.MirrorProjectiles.Any())
                    {
                        RimLog.Message(Prefix + " visual projectiles: sent=" + _projSent +
                                       " skippedInstant(beam)=" + _projSkippedInstant +
                                       " end(sent/natural/norec/dup/dropped)=" + _projEndSent + "/" + _projEndNatural +
                                       "/" + _projEndNoRecord + "/" + _projEndDup + "/" + _projEndDropped +
                                       " mirror(" + VisualRebuild.MirrorProjectiles.Stats() + ")");
                    }
                }
                // 状态特效通道的"活着"证据（自己按墙钟 10 秒节流，不跟 hostTick 走）。
                LogStatusChannelStats();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " visual hooks: frame end failed: " + e);
            }
        }

        private static void PendingMotesToWire()
        {
            if (_pendingMotes.Count == 0)
            {
                return;
            }
            for (int i = 0; i < _pendingMotes.Count; i++)
            {
                PendingMote p = _pendingMotes[i];
                Mote m = p.Mote;
                if (m == null)
                {
                    continue;
                }
                if (m.Destroyed || !m.Spawned || m.Map == null || !IsLiveMap(m.Map))
                {
                    continue;
                }
                VisualEvent.WriteMote(p.Tile, m);
            }
            _pendingMotes.Clear();
            _moteSeen.Clear();
            // 子类补充数据只对"本帧刚出生"的这一批有效：写完就清（不清就一直抓着已销毁的 mote）。
            VisualEvent.ClearMoteExtras();
        }

        /// <summary>这块地攒下来的状态 effecter 样本，按地图逐个采（一张图一次反射遍历）。</summary>
        private static void SampleAllOwnedMaps(int hostTick)
        {
            if (_statusPawns.Count == 0)
            {
                return;
            }
            List<Map> maps = Current.Game != null ? Current.Game.Maps : null;
            if (maps == null)
            {
                return;
            }
            for (int i = 0; i < maps.Count; i++)
            {
                Map m = maps[i];
                if (m == null || MapMirror.IsMirror(m) || !MirrorStream.IsWatched(m))
                {
                    continue;
                }
                SampleStatusEffecters(m);
            }
            _lastStatusSampleFrame = _frameCount;
        }

        // =====================================================================================
        // 动态挂载：每个具体 FleckSystem 的 CreateFleck
        // =====================================================================================
        private static bool _dynamicTried;
        private static Harmony _dynamicHarmony;

        private static void InstallDynamicHooks()
        {
            if (_dynamicTried)
            {
                return;
            }
            _dynamicTried = true;
            try
            {
                _dynamicHarmony = new Harmony("xeareen.peaceorwar.visual");
                MethodInfo postfix = typeof(VisualHooks).GetMethod("FleckSystemCreateFleckPostfix",
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (postfix == null)
                {
                    RimLog.Error(Prefix + " visual hooks: FleckSystemCreateFleckPostfix missing; flecks fall back to manager hook");
                    return;
                }
                HashSet<MethodInfo> patched = new HashSet<MethodInfo>();
                int types = 0;
                Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
                for (int a = 0; a < asms.Length; a++)
                {
                    Type[] list;
                    try
                    {
                        list = asms[a].GetTypes();
                    }
                    catch (ReflectionTypeLoadException e)
                    {
                        list = e.Types;
                    }
                    catch
                    {
                        continue;
                    }
                    if (list == null)
                    {
                        continue;
                    }
                    for (int t = 0; t < list.Length; t++)
                    {
                        Type type = list[t];
                        if (type == null || type.IsAbstract || type.ContainsGenericParameters)
                        {
                            continue;
                        }
                        if (!typeof(FleckSystem).IsAssignableFrom(type))
                        {
                            continue;
                        }
                        // 顺着基类往上找**真正声明** CreateFleck 的那一层（1.7 是 FleckSystemBase<T>，
                        // 每个闭合泛型一份实现，所以三个具体 system 会挂到三份不同的 MethodInfo 上）。
                        for (Type cur = type; cur != null && cur != typeof(object); cur = cur.BaseType)
                        {
                            MethodInfo mi = cur.GetMethod("CreateFleck",
                                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                                null, new Type[] { typeof(FleckCreationData) }, null);
                            if (mi == null || mi.DeclaringType != cur || !patched.Add(mi))
                            {
                                continue;
                            }
                            try
                            {
                                _dynamicHarmony.Patch(mi, null, new HarmonyMethod(postfix), null, null);
                                types++;
                            }
                            catch (Exception e)
                            {
                                patched.Remove(mi);
                                RimLog.Warning(Prefix + " visual hooks: patch " + cur.FullName +
                                               ".CreateFleck failed: " + e.Message);
                            }
                            break;
                        }
                    }
                }
                FleckHookedAtSystemLevel = types > 0;
                RimLog.Message(Prefix + " visual hooks: fleck capture installed on " + types +
                               " FleckSystem implementation(s); manager fallback " +
                               (FleckHookedAtSystemLevel ? "OFF (not needed)" : "ON"));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " visual hooks: dynamic fleck install failed: " + e);
            }
        }

        /// <summary>动态挂的 postfix（名字不能改，InstallDynamicHooks 按名字反射取它）。</summary>
        private static void FleckSystemCreateFleckPostfix(FleckSystem __instance, FleckCreationData __0)
        {
            try
            {
                if (__instance == null || __instance.parent == null)
                {
                    return;
                }
                NoteFleck(__instance.parent.parent, __0);
            }
            catch
            {
                // 单条 fleck 记不下来不值得刷日志（一帧可能几百条）。
            }
        }

        // =====================================================================================
        // 判定
        // =====================================================================================

        /// <summary>
        /// "这张图是我在算的、而且真有人看"。
        /// 镜像图上发生的任何事都不能再发出去（那是回声）；没人看的图一个字节也不该捕获。
        /// </summary>
        internal static bool IsLiveMap(Map map)
        {
            if (map == null || MapMirror.IsMirror(map))
            {
                return false;
            }
            return MirrorStream.IsWatched(map);
        }

        // =====================================================================================
        // 6) 主手武器 + 手里拿的那件东西：**发送侧采集**（图主端）
        //
        // 为什么这两样必须同步、以及"镜像端为什么一个像素都画不出来"，反编译取证写在
        // `VisualRebuild` 第 8 节的文件头注释里（`PawnRenderUtility.cs:212-251` 的三道门、
        // `PawnRenderNodeWorker_Carried.cs:33-43` 的 if/else、
        // `PawnRenderUtility.cs:159-165` 那句 curDriver 调用）。这里只做采集。
        //
        // 采集口径**不是自己发明公式**，而是把原版那几行原样跑一遍：
        //   · 武器姿态   —— 逐字复刻 `PawnRenderUtility.cs:216-240` 的条件，
        //                   两个分支各算成一位（`WeaponFlagAiming` / `WeaponFlagCarried`），
        //                   接收端再叠上它自己的 `PawnRenderFlags.NeverAimWeapon` 决定用哪个。
        //                   两位置成"互相独立"而不是二选一，正是为了这一点：
        //                   原版是 `if (!NeverAimWeapon && stance…) {瞄准} else if (CarryWeaponOpenly) {持握}`，
        //                   把 else 分支也发过去，接收端在肖像模式（NeverAimWeapon）下才画得对。
        //   · 瞄准角     —— `(focusTarg 世界坐标 − pawn.DrawPos).AngleFlat()`，
        //                   再被 `CurrentEffectiveVerb.AimAngleOverride` 盖一次（224-233）。
        //                   压成 1 字节：0..255 → 0..360°，分辨率 1.41°。
        //   · 手里的东西 —— defName + stuff defName（stuff 只影响颜色，发它才不会把
        //                   一把玻璃钢步枪画成钢的）。
        //   · 那个偏移   —— **直接问 driver 本人**（`curDriver.ModifyCarriedThingDrawPos`），
        //                   所以 mod 覆写的 driver 也覆盖到。结果归成三类：
        //                     桌面格子（`CarryFlagOnSurface` + 绝对格子坐标）/
        //                     相对偏移（`CarryFlagPosed`，1/256 格）/ 原版通用偏移（两位都不置）。
        //
        // **只读**：不 StartJob、不 Tick、不改 hitpoint/需求/心情/物品归属。
        // 唯一的"调用"是 `ModifyCarriedThingDrawPos` —— 一个纯函数（两个覆写者
        // `JobDriver_Ingest.cs:232-262` / `JobDriver_SocialRelax.cs:79-83` 都只读 job/pawn 字段，
        // 无 Rand、无缓存写入），而且原版渲染每秒已经在调它 60 次。
        // =====================================================================================

        internal static void CollectCarryDraw(Pawn p, VisualRebuild.CarryDrawState into)
        {
            if (into == null)
            {
                return;
            }
            into.Clear();
            if (p == null || p.Destroyed || p.def == null)
            {
                return;
            }
            try
            {
                Job job = null;
                try
                {
                    job = p.jobs != null ? p.jobs.curJob : null;
                }
                catch
                {
                    job = null;
                }

                // ---- 主手武器 ----
                ThingWithComps primary = p.equipment != null ? p.equipment.Primary : null;
                // 第一道门逐字照抄 `PawnRenderUtility.cs:214-217`：
                // `curJob.def?.neverShowWeapon == false` 在 def 为 null 时**不成立**，所以两个都要判。
                if (primary != null && primary.def != null &&
                    job != null && job.def != null && !job.def.neverShowWeapon)
                {
                    byte wf = 0;
                    float aim = 0f;
                    // 瞄准那一位：`PawnRenderUtility.cs:222-233`。它自己抛了不算"没有武器"，
                    // 所以单独一个 try —— 下面的持握位必须照样算。
                    try
                    {
                        Stance_Busy busy = p.stances != null ? p.stances.curStance as Stance_Busy : null;
                        if (busy != null && !busy.neverAimWeapon && busy.focusTarg.IsValid)
                        {
                            wf |= VisualRebuild.WeaponFlagAiming;
                            Vector3 target = busy.focusTarg.HasThing
                                ? busy.focusTarg.Thing.DrawPos
                                : busy.focusTarg.Cell.ToVector3Shifted();
                            Vector3 myPos = p.DrawPos;
                            if ((target - myPos).MagnitudeHorizontalSquared() > 0.001f)
                            {
                                aim = (target - myPos).AngleFlat();
                            }
                            Verb verb = p.CurrentEffectiveVerb;
                            if (verb != null && verb.AimAngleOverride.HasValue)
                            {
                                aim = verb.AimAngleOverride.Value;
                            }
                        }
                    }
                    catch
                    {
                        // 取不到姿态 = 原版会走 else 那一条，交给下面的 CarryWeaponOpenly 决定。
                    }
                    // 持握那一位：`PawnRenderUtility.cs:237` + 258-286。和上面**互相独立**，
                    // 因为原版是 `if (!NeverAimWeapon && 姿态有效) {瞄准} else if (持握) {端着}`，
                    // 接收端要拿这两位的组合去还原那个 if/else。
                    try
                    {
                        if (CarryWeaponOpenly(p, job))
                        {
                            wf |= VisualRebuild.WeaponFlagCarried;
                        }
                    }
                    catch
                    {
                    }
                    if (wf != 0)
                    {
                        into.WeaponDef = primary.def.defName ?? "";
                        into.WeaponStuff = primary.Stuff != null ? (primary.Stuff.defName ?? "") : "";
                        into.WeaponFlags = wf;
                        into.AimByte = AngleToByte(aim);
                    }
                }

                // ---- 手里拿的那件东西 ----
                Thing carried = p.carryTracker != null ? p.carryTracker.CarriedThing : null;
                if (carried != null && carried.def != null && carried.def.defName != null)
                {
                    into.CarryDef = carried.def.defName;
                    into.CarryStuff = carried.Stuff != null ? (carried.Stuff.defName ?? "") : "";
                    into.CarryFlags = VisualRebuild.CarryFlagHas;
                    byte extra;
                    short cx;
                    short cz;
                    if (TryCarriedDrawPose(p, carried, out extra, out cx, out cz))
                    {
                        into.CarryFlags |= extra;
                        into.CarryCellX = cx;
                        into.CarryCellZ = cz;
                    }
                }
            }
            catch (Exception e)
            {
                // 采集失败 → 这一轮当成"手上什么都没有"（100 ms 后还有下一轮全量）。
                into.Clear();
                WarnThrottled("carry:" + p.thingIDNumber,
                              Prefix + " carry collect failed id=" + p.thingIDNumber + ": " + e.Message);
            }
        }

        /// <summary>
        /// 逐字复刻 `Verse/PawnRenderUtility.cs:258-286 CarryWeaponOpenly(Pawn)`。
        /// 六条判据一条不少：手里拎着东西 / 已征召 / job.alwaysShowWeapon /
        /// duty.alwaysShowWeapon / 队长的 AlwaysShowWeapon / comp 要求持握。
        /// </summary>
        private static bool CarryWeaponOpenly(Pawn p, Job job)
        {
            if (p.carryTracker != null && p.carryTracker.CarriedThing != null)
            {
                return false;
            }
            if (p.Drafted)
            {
                return true;
            }
            if (job != null && job.def != null && job.def.alwaysShowWeapon)
            {
                return true;
            }
            try
            {
                if (p.mindState != null && p.mindState.duty != null && p.mindState.duty.def != null &&
                    p.mindState.duty.def.alwaysShowWeapon)
                {
                    return true;
                }
            }
            catch
            {
            }
            try
            {
                Verse.AI.Group.Lord lord = Verse.AI.Group.LordUtility.GetLord(p);
                if (lord != null && lord.LordJob != null && lord.LordJob.AlwaysShowWeapon)
                {
                    return true;
                }
            }
            catch
            {
            }
            try
            {
                if (p.CompsWantHoldWeapon())
                {
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        /// <summary>
        /// 问 driver 本人"这东西该画在哪"。**不重算**，因为覆写者可能是 mod 的。
        /// 结果归成接收端能直接用的三类（见 CollectCarryDraw 的注释）。
        /// </summary>
        private static bool TryCarriedDrawPose(Pawn p, Thing carried, out byte extra,
                                               out short cellX, out short cellZ)
        {
            extra = 0;
            cellX = 0;
            cellZ = 0;
            if (carried == null)
            {
                return false;
            }
            JobDriver driver = null;
            Vector3 basePos;
            try
            {
                driver = p.jobs != null ? p.jobs.curDriver : null;
                basePos = p.DrawPos;
            }
            catch
            {
                return false;
            }
            if (driver == null)
            {
                return false;
            }
            Vector3 pos = basePos;
            bool flip = false;
            bool handled;
            try
            {
                handled = driver.ModifyCarriedThingDrawPos(ref pos, ref flip);
            }
            catch
            {
                return false;
            }
            if (!handled)
            {
                return false;
            }
            extra |= VisualRebuild.CarryFlagPosed;
            if (flip)
            {
                extra |= VisualRebuild.CarryFlagFlip;
            }
            float dx = pos.x - basePos.x;
            float dz = pos.z - basePos.z;
            if (Mathf.Abs(dx) <= 0.0001f && Mathf.Abs(dz) <= 0.0001f)
            {
                // driver 说"我管了，但位置没动" —— 原版就是原地画，照原样落地。
                return true;
            }
            // 桌面那条路：原版把 drawPos 整个换成某个格子中心（x/z 都落在 .5 上）。
            int gx = Mathf.RoundToInt(pos.x - 0.5f);
            int gz = Mathf.RoundToInt(pos.z - 0.5f);
            if (Mathf.Abs(pos.x - (gx + 0.5f)) < 0.0001f &&
                Mathf.Abs(pos.z - (gz + 0.5f)) < 0.0001f &&
                gx > short.MinValue && gx < short.MaxValue && gz > short.MinValue && gz < short.MaxValue)
            {
                extra |= VisualRebuild.CarryFlagOnSurface;
                cellX = (short)gx;
                cellZ = (short)gz;
                return true;
            }
            // 其它（嘴边偏移，或者 mod driver 自己算的一个小偏移）：发相对量，1/256 格。
            int qx = Mathf.RoundToInt(dx * 256f);
            int qz = Mathf.RoundToInt(dz * 256f);
            if (qx > short.MaxValue)
            {
                qx = short.MaxValue;
            }
            else if (qx < short.MinValue)
            {
                qx = short.MinValue;
            }
            if (qz > short.MaxValue)
            {
                qz = short.MaxValue;
            }
            else if (qz < short.MinValue)
            {
                qz = short.MinValue;
            }
            cellX = (short)qx;
            cellZ = (short)qz;
            return true;
        }

        // =====================================================================================
        // 7) 射击弹丸（Projectile）：**发送侧采集**（91 号 subtype 10，v3 新增）
        //
        // ---- 钩点为什么是 `Projectile.Launch` -------------------------------------------------
        // 反编译 1.7.5028，全库发弹丸只有一种写法（`Assembly-CSharp` 里 `.Launch(` 一共 10 处）：
        //     Verb_LaunchProjectile.TryCastShot（Verse/Verb_LaunchProjectile.cs:172-260）
        //         Projectile p = (Projectile)GenSpawn.Spawn(projectile, resultingLine.Source, caster.Map);
        //         ... p.Launch(manningPawn, caster.DrawPos, 目标, ..., equipmentSource[, targetCoverDef]);
        //     另外四处同类调用：
        //       · Verb_ArcSprayProjectile.HitCell（喷射）
        //       · CompAbilityEffect_AbilityLaunchProjectile.LaunchProjectile（能力：发射弹丸）
        //       · CompAbilityEffect_SprayLiquid.Apply（能力：喷液，每格一发）
        //       · Fire 的飞火（`((Spark)GenSpawn.Spawn(ThingDefOf.Spark, ...)).Launch(...)`）
        // 全部落在同一个方法上：`Projectile.Launch(Thing, Vector3, LocalTargetInfo, LocalTargetInfo,
        // ProjectileHitFlags, bool, Thing, ThingDef)`（Verse/Projectile.cs:178-223，**虚方法**）。
        // 6 参重载（:173-176）自己就转调这个 8 参版本，所以挂一个点两条路都覆盖。
        //
        // 为什么**不**挂 `GenSpawn.Spawn(ThingDef, ...)`：spawn 的时候 `origin / destination /
        //   ticksToImpact` 还都是默认值（全在 Launch 里才写），拿到的是空的。这是本文件开头写的
        //   那条"抓点取不到值"的同型问题。
        //
        // ---- 为什么要读字段而不是用形参重算 -----------------------------------------------
        // `destination` 在 Launch 里是
        //     usedTarget.Cell.ToVector3Shifted() + Gen.RandomHorizontalVector(0.3f)   （:212）
        // 带一个**随机**落点偏移，形参里没有它。只有把字段本身发过去，镜像端才画得出同一条轨迹。
        // 同理 `ticksToImpact`（:213-217）是 `CeilToInt` 过的结果，也一并读。
        //
        // ---- 哪些弹丸**不发** ----------------------------------------------------------------
        // 1) `Verse.Beam`（`public class Beam : Bullet`，Assembly-CSharp 里唯一一个覆写 Launch 的类）：
        //    它 `base.Launch(...)` 之后**立刻** `ImpactSomething()` 自毁（这是"光束"，命中是当帧结算的）。
        //    镜像端要是按 ticksToImpact 画它，就会看到一道飞了十几 tick 的光束 —— 那是画错。
        //    按类型名顺着继承链判（缓存），不直接引用 `Verse.Beam` 类型，版本改名也不会编译不过。
        // 2) 不在真图上 / 没人看这张图（`IsLiveMap`）、以及重建期间（`Applying`）—— 与其它 subtype 同口径。
        //
        // ---- 只读，不改任何世界状态 ----------------------------------------------------------
        // 这里只反射读 3 个字段 + 读 def；不 StartJob、不 Tick、不 Spawn、不碰 Rand。
        // =====================================================================================

        /// <summary>本帧已经发过的弹丸（按引用去重；FrameEnd 里清）。</summary>
        private static readonly HashSet<Projectile> _projSeen = new HashSet<Projectile>();

        /// <summary>类型 → 是不是"当帧结算、没有飞行过程"的弹丸（目前只有 Verse.Beam）。</summary>
        private static readonly Dictionary<Type, bool> _instantProjectile = new Dictionary<Type, bool>();

        /// <summary>发射序号（subtype 10 的 `seq`）。一条弹丸一个号，subtype 11 靠它配对。</summary>
        private static uint _projSeq;

        /// <summary>
        /// 弹丸 → "我已经替它发过 subtype 10 了"的那条存根。
        /// 弱键表：弹丸没了存根自己就没了，不会泄漏，也不需要任何清理代码。
        /// **Map 存在存根里**，不能在消失那一刻去问弹丸 —— `Thing.Destroy` 跑完 `p.Map` 已经是 null
        /// （`mapIndexOrState = -2`，Verse/Thing.cs:1068），这是实测会踩的坑。
        /// </summary>
        private sealed class ProjShot
        {
            public uint Seq;
            public Map Map;
            public bool Ended;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Projectile, ProjShot> _projShots =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Projectile, ProjShot>();

        private static long _projSent;
        private static long _projSkippedInstant;
        private static long _projEndSent;
        private static long _projEndNatural;     // 正常到期 → 按口径不发
        private static long _projEndNoRecord;    // 没替它发过 subtype 10（Beam / 没人看的图 / 预算丢掉了）
        private static long _projEndDup;         // 同一个 seq 第二次来（幂等收下）
        private static long _projEndDropped;     // 事件被预算/条数闸丢了

        internal static void NoteProjectileLaunch(Projectile p)
        {
            if (p == null || Applying)
            {
                return;
            }
            if (p.Destroyed || !p.Spawned || p.def == null || p.def.projectile == null)
            {
                return;
            }
            Map map = p.Map;
            if (!IsLiveMap(map))
            {
                return;
            }
            if (IsInstantProjectile(p))
            {
                _projSkippedInstant++;
                return;
            }
            if (!_projSeen.Add(p))
            {
                // 同一发被两条路各报一次（例如某个 mod 在覆写的 Launch 里又调了一次 base.Launch）。
                return;
            }
            Vector3 origin;
            Vector3 destination;
            int ticksToImpact;
            if (!VisualEvent.TryReadProjectileLaunch(p, out origin, out destination, out ticksToImpact))
            {
                return;
            }
            int hostTick = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            uint seq = ++_projSeq;
            if (!VisualEvent.WriteProjectile(map, p.def.defName, seq, origin, destination, ticksToImpact, hostTick))
            {
                // 预算/条数闸把它丢了 ⇒ **不登记存根**：后面若来了"消失"，也不该为它再发一条 end
                //（收端根本没有这一发，发了只是白花字节；收端对配不上号的 end 也会忽略）。
                return;
            }
            _projSent++;
            try
            {
                ProjShot rec = new ProjShot();
                rec.Seq = seq;
                rec.Map = map;
                rec.Ended = false;
                _projShots.Remove(p);
                _projShots.Add(p, rec);
            }
            catch
            {
                // 存根登记失败 = 这一发不会收到 end 事件（收端会按 ticksToImpact 飞完全程）。
            }
        }

        // ---- 11. 弹丸"提前消失"的采集（v4）-----------------------------------------------------
        //
        // ---- 钩在哪两个地方，为什么是两个 ------------------------------------------------------
        // 1) `Verse.Projectile.TickInterval(int)`（protected override，:238-269）的 postfix：
        //    判 `__instance.Destroyed`。**所有在飞行途中消失的路径都在这个方法体里**：
        //      · `CheckForFreeInterceptBetween` / `CheckForFreeIntercept` → `Impact(...)` → `Destroy()`（墙/人/护盾）
        //      · `!ExactPosition.InBounds(Map)` → `Destroy()`（出界）
        //      · `ticksToImpact <= 0` → `ImpactSomething()` → `Impact(...)` → `Destroy()`（正常落地）
        //    代价：每 tick 每发只读一个 bool 字段（`Destroyed` 是 `mapIndexOrState == -2/-3` 的判定，
        //    就是一个 sbyte 比较），99.99% 的调用在这一行返回，**不做任何字典/弱表查询**。
        // 2) `Verse.ThingWithComps.Destroy(DestroyMode)`（`public override`，ThingWithComps.cs:323）的 postfix：
        //    判 `__instance as Projectile`。这是"被别的东西弄没"的兜底（爆炸/炮击/地图清理/mod 主动 Destroy），
        //    这些路径**不经过 TickInterval**。
        //
        // ---- 为什么不是 `Thing.Destroy` --------------------------------------------------------
        // 反编译实测：`Thing.Destroy` 是 `public virtual`，但 **`ThingWithComps` 覆写了它**
        // （ThingWithComps.cs:323-334，内部才调 `base.Destroy`）。弹丸是 `Projectile : ThingWithComps : Thing`，
        // 所以虚调用落到 `ThingWithComps.Destroy`；挂基类 `Thing.Destroy` 只能靠它内部那次 `base.` 调用来命中，
        // 而且会连所有纯 `Thing`（Mote 等，量最大）一起进补丁。挂 `ThingWithComps.Destroy` 更窄也更准。
        // 另：`Projectile` 自己和 7 个原版派生类（Bullet / Beam / Spark / WaterSplash / Projectile_Explosive /
        // Projectile_DoomsdayRocket / Projectile_Liquid）**都没覆写 Destroy**（逐个反编译核对过）。
        // 有 mod 覆写且一次都不调 base ⇒ 那一条漏抓，收端仍按 ticksToImpact 飞完（fail-open）。
        //
        // 两条钩子的去重与"提前 vs 正常"判据都在 NoteProjectileEnded 里（先到先发，Ended 置位后再来就丢）。
        // `Beam` 已在发射端排除（IsInstantProjectile），它没有存根 → 这里的 no-record 分支直接吞掉。
        // =====================================================================================

        internal static void NoteProjectileEnded(Projectile p)
        {
            if (p == null || Applying)
            {
                return;
            }
            ProjShot rec;
            if (!_projShots.TryGetValue(p, out rec) || rec == null)
            {
                // 没替这一发发过 subtype 10：Beam（发射端就排除了）、没人看的图、或者预算把它丢了。
                _projEndNoRecord++;
                return;
            }
            if (rec.Ended)
            {
                _projEndDup++;
                return;
            }
            int remaining;
            if (!VisualEvent.TryReadProjectileRemaining(p, out remaining))
            {
                return;
            }
            if (remaining <= 0)
            {
                // 正常到达（或落地待爆的冻结值）：按口径不发，收端自己算得出消失时刻。
                // 这里就把 Ended 置位：两道钩子会先后看到同一发，别把 natural 数成两次。
                rec.Ended = true;
                _projEndNatural++;
                return;
            }
            if (!IsLiveMap(rec.Map))
            {
                // 这块地已经不看了/已经撤了：发了也没人接。
                return;
            }
            rec.Ended = true;
            int hostTick = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            if (VisualEvent.WriteProjectileEnd(rec.Map, rec.Seq, VisualEvent.ProjEndReasonDestroyed, hostTick))
            {
                _projEndSent++;
            }
            else
            {
                // 预算/条数闸丢了这一条：收端那一发会按 ticksToImpact 飞完（fail-open，计数可见）。
                _projEndDropped++;
            }
        }

        /// <summary>
        /// 「当帧结算、没有飞行」的弹丸类型判定。`Verse.Beam` 在 1.7.5028 里是唯一覆写
        /// `Projectile.Launch` 的类（反编译取证：全库 `base.Launch(` 只有它一处），
        /// 它 launch 完立刻 `ImpactSomething()` 自毁。用类型名判定而不是 `typeof(Verse.Beam)`：
        /// 万一以后改名/删掉，这里只是"少过滤一种"，不会编译不过。
        /// </summary>
        private static bool IsInstantProjectile(Projectile p)
        {
            Type t = p.GetType();
            bool instant;
            if (_instantProjectile.TryGetValue(t, out instant))
            {
                return instant;
            }
            instant = false;
            for (Type cur = t; cur != null && cur != typeof(Projectile); cur = cur.BaseType)
            {
                if (cur.Name == "Beam")
                {
                    instant = true;
                    break;
                }
            }
            if (_instantProjectile.Count > 256)
            {
                _instantProjectile.Clear();
            }
            _instantProjectile[t] = instant;
            return instant;
        }

        /// <summary>0..360° → 0..255（分辨率 1.41°）。</summary>
        private static byte AngleToByte(float deg)
        {
            float d = deg % 360f;
            if (d < 0f)
            {
                d += 360f;
            }
            int v = Mathf.RoundToInt(d * (255f / 360f));
            if (v < 0)
            {
                v = 0;
            }
            else if (v > 255)
            {
                v = 255;
            }
            return (byte)v;
        }

        private static readonly Dictionary<string, long> _warnAt = new Dictionary<string, long>();

        /// <summary>和 PawnStatePacket.WarnThrottled 同一个口径：同一条消息 10 秒最多一次。</summary>
        private static void WarnThrottled(string key, string msg)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long last;
            if (_warnAt.TryGetValue(key, out last) && now - last < 10000L)
            {
                return;
            }
            if (_warnAt.Count > 512)
            {
                _warnAt.Clear();
            }
            _warnAt[key] = now;
            RimLog.Warning(msg);
        }
    }

    // =========================================================================================
    // Harmony 补丁类。全部 Postfix、全部自己 try/catch —— 补丁里抛异常会让原版那一步炸掉。
    // =========================================================================================

    /// <summary>1) Mote：`GenSpawn.Spawn(Thing, IntVec3, Map, WipeMode)`（MoteMaker 走这条）。</summary>
    [HarmonyPatch(typeof(Verse.GenSpawn), nameof(Verse.GenSpawn.Spawn),
        new Type[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(WipeMode) })]
    public static class Patch_VisualGenSpawnShort
    {
        private static void Postfix(Thing __0, Map __2)
        {
            try
            {
                Mote m = __0 as Mote;
                if (m != null)
                {
                    VisualHooks.NoteMote(__2, m);
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>1b) Mote：`GenSpawn.Spawn(Thing, IntVec3, Map, Rot4, WipeMode, bool, bool)`（全参重载）。
    /// 两条都挂是因为 4 参重载是否转调 7 参重载没法从元数据确认；重复登记由 NoteMote 去重。</summary>
    [HarmonyPatch(typeof(Verse.GenSpawn), nameof(Verse.GenSpawn.Spawn),
        new Type[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode),
                     typeof(bool), typeof(bool) })]
    public static class Patch_VisualGenSpawnFull
    {
        private static void Postfix(Thing __0, Map __2)
        {
            try
            {
                Mote m = __0 as Mote;
                if (m != null)
                {
                    VisualHooks.NoteMote(__2, m);
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 1c/1d) Mote 的保险：`GenSpawn.Spawn(ThingDef, ...)` 两个重载（这两个会**自己**生成东西）。
    /// MoteMaker 是"先 MakeThing 再 Spawn(Thing)"，所以正常情况下 1/1a 就能抓到；
    /// 这两条是为了"万一某条路径直接让 GenSpawn 造 mote"也不漏。重复登记由 NoteMote 去重。
    /// </summary>
    [HarmonyPatch(typeof(Verse.GenSpawn), nameof(Verse.GenSpawn.Spawn),
        new Type[] { typeof(ThingDef), typeof(IntVec3), typeof(Map), typeof(WipeMode) })]
    public static class Patch_VisualGenSpawnDefShort
    {
        private static void Postfix(Thing __result, Map __2)
        {
            try
            {
                Mote m = __result as Mote;
                if (m != null)
                {
                    VisualHooks.NoteMote(__2, m);
                }
            }
            catch
            {
            }
        }
    }

    [HarmonyPatch(typeof(Verse.GenSpawn), nameof(Verse.GenSpawn.Spawn),
        new Type[] { typeof(ThingDef), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode) })]
    public static class Patch_VisualGenSpawnDefRot
    {
        private static void Postfix(Thing __result, Map __2)
        {
            try
            {
                Mote m = __result as Mote;
                if (m != null)
                {
                    VisualHooks.NoteMote(__2, m);
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 1e) `MoteBubble.SetupMoteBubble(Texture2D, Pawn, Color?)`：气泡图标的唯一来源。
    /// 反编译（1.7）：`public void SetupMoteBubble(Texture2D icon, Pawn target, Color? iconColor = null)`。
    /// **不按参数类型定位**（Color? 的签名比较脆），按方法名定位，postfix 用 `__0/__1/__2` 取原参。
    /// </summary>
    [HarmonyPatch(typeof(RimWorld.MoteBubble), nameof(RimWorld.MoteBubble.SetupMoteBubble))]
    public static class Patch_VisualMoteBubbleSetup
    {
        private static void Postfix(RimWorld.MoteBubble __instance, Texture2D __0, Pawn __1, Color? __2)
        {
            try
            {
                VisualHooks.NoteBubbleSetup(__instance, __0, __1, __2);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 1f) `MoteLeaf.Initialize(Vector3, float, bool, float)`：树叶的起点/延迟/前后层/树高。
    /// 反编译（1.7）：四个字段全是 private，只有这个方法能写，所以它是唯一抓点。
    /// </summary>
    [HarmonyPatch(typeof(Verse.MoteLeaf), nameof(Verse.MoteLeaf.Initialize))]
    public static class Patch_VisualMoteLeafInitialize
    {
        private static void Postfix(Verse.MoteLeaf __instance, Vector3 __0, float __1, bool __2, float __3)
        {
            try
            {
                VisualHooks.NoteLeafInit(__instance, __0, __1, __2, __3);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 1g) `MoteMaker.MakeThoughtBubble(Pawn, string iconPath, bool maintain)`：
    /// 图标身份就是**形参 iconPath**（`SetupMoteBubble(ContentFinder.Get(iconPath), null)`），零反查。
    /// 按参数类型定位，避免和 `MakeThoughtBubble` 的重载混；`__result` 是工厂返回的那颗气泡。
    /// </summary>
    [HarmonyPatch(typeof(RimWorld.MoteMaker), nameof(RimWorld.MoteMaker.MakeThoughtBubble),
        new Type[] { typeof(Pawn), typeof(string), typeof(bool) })]
    public static class Patch_VisualMakeThoughtBubble
    {
        private static void Postfix(RimWorld.MoteBubble __result, string __1)
        {
            try
            {
                VisualHooks.NoteBubbleIconPath(__result, __1);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 1h) `MoteMaker.MakeMoodThoughtBubble(Pawn, Thought)`：图标身份发 `thought.def.defName`，
    /// 接收端 `DefDatabase&lt;ThoughtDef&gt;.GetNamed(name).Icon` 拿同一块图。
    /// </summary>
    [HarmonyPatch(typeof(RimWorld.MoteMaker), nameof(RimWorld.MoteMaker.MakeMoodThoughtBubble),
        new Type[] { typeof(Pawn), typeof(Thought) })]
    public static class Patch_VisualMakeMoodThoughtBubble
    {
        private static void Postfix(RimWorld.MoteBubble __result, Thought __1)
        {
            try
            {
                VisualHooks.NoteBubbleThoughtIcon(__result, __1);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 2) Fleck 兜底：`FleckManager.CreateFleck`。只有动态挂载一个都没成功时才记账。
    /// </summary>
    [HarmonyPatch(typeof(Verse.FleckManager), nameof(Verse.FleckManager.CreateFleck))]
    public static class Patch_VisualFleckManagerCreate
    {
        private static void Postfix(Verse.FleckManager __instance, FleckCreationData __0)
        {
            try
            {
                if (VisualHooks.FleckHookedAtSystemLevel || __instance == null)
                {
                    return;
                }
                VisualHooks.NoteFleck(__instance.parent, __0);
            }
            catch
            {
            }
        }
    }

    /// <summary>3) Effecter：`Effecter.Trigger(A, B, overrideSpawnTick)`（所有 Spawn* 的汇合处）。</summary>
    [HarmonyPatch(typeof(Verse.Effecter), nameof(Verse.Effecter.Trigger))]
    public static class Patch_VisualEffecterTrigger
    {
        private static void Postfix(Verse.Effecter __instance, TargetInfo __0, TargetInfo __1)
        {
            try
            {
                VisualHooks.NoteEffecterTrigger(__instance, __0, __1);
            }
            catch
            {
            }
        }
    }

    /// <summary>3a) maintain 重载 1：`(Effecter, IntVec3, int)`。</summary>
    [HarmonyPatch(typeof(RimWorld.EffecterMaintainer), nameof(RimWorld.EffecterMaintainer.AddEffecterToMaintain),
        new Type[] { typeof(Verse.Effecter), typeof(IntVec3), typeof(int) })]
    public static class Patch_VisualMaintainCell
    {
        private static void Postfix(RimWorld.EffecterMaintainer __instance, Verse.Effecter __0, IntVec3 __1, int __2)
        {
            try
            {
                VisualHooks.NoteEffecterMaintain(__instance, __0, new TargetInfo(__1, null, true), TargetInfo.Invalid, __2);
            }
            catch
            {
            }
        }
    }

    /// <summary>3b) maintain 重载 2：`(Effecter, Thing, int)`。</summary>
    [HarmonyPatch(typeof(RimWorld.EffecterMaintainer), nameof(RimWorld.EffecterMaintainer.AddEffecterToMaintain),
        new Type[] { typeof(Verse.Effecter), typeof(Thing), typeof(int) })]
    public static class Patch_VisualMaintainThing
    {
        private static void Postfix(RimWorld.EffecterMaintainer __instance, Verse.Effecter __0, Thing __1, int __2)
        {
            try
            {
                TargetInfo a = __1 != null ? new TargetInfo(__1) : TargetInfo.Invalid;
                VisualHooks.NoteEffecterMaintain(__instance, __0, a, TargetInfo.Invalid, __2);
            }
            catch
            {
            }
        }
    }

    /// <summary>3c) maintain 重载 3：`(Effecter, TargetInfo, TargetInfo, int)`。</summary>
    [HarmonyPatch(typeof(RimWorld.EffecterMaintainer), nameof(RimWorld.EffecterMaintainer.AddEffecterToMaintain),
        new Type[] { typeof(Verse.Effecter), typeof(TargetInfo), typeof(TargetInfo), typeof(int) })]
    public static class Patch_VisualMaintainPair
    {
        private static void Postfix(RimWorld.EffecterMaintainer __instance, Verse.Effecter __0,
                                    TargetInfo __1, TargetInfo __2, int __3)
        {
            try
            {
                VisualHooks.NoteEffecterMaintain(__instance, __0, __1, __2, __3);
            }
            catch
            {
            }
        }
    }

    /// <summary>3d) per-pawn 维持（第三条路）：`PawnRenderer.EffectersTick(bool)`。</summary>
    [HarmonyPatch(typeof(Verse.PawnRenderer), nameof(Verse.PawnRenderer.EffectersTick))]
    public static class Patch_VisualEffectersTick
    {
        private static void Postfix(Verse.PawnRenderer __instance)
        {
            try
            {
                VisualHooks.NoteEffectersTick(__instance);
            }
            catch
            {
            }
        }
    }

    /// <summary>4) 声音：`SubSoundDef.TryPlay(SoundInfo)`（one-shot 的唯一出口）。</summary>
    [HarmonyPatch(typeof(SubSoundDef), nameof(SubSoundDef.TryPlay))]
    public static class Patch_VisualSubSoundTryPlay
    {
        private static void Postfix(SubSoundDef __instance, SoundInfo __0)
        {
            try
            {
                VisualHooks.NoteOneShot(__instance, __0);
            }
            catch
            {
            }
        }
    }

    // 4b) 循环音**没有补丁**：改成每秒扫 SustainerManager.AllSustainers（见 AnnounceSustainers）。
    //     为什么不挂 Sustainer 构造器：它是 private，而且"什么时候停"拿不到 —— 扫表能同时拿到
    //     开始和结束，且覆盖所有创建路径（TrySpawnSustainer 之外的也一样）。

    /// <summary>5) 动作：`PawnRenderer.SetAnimation(AnimationDef)`（原版 20+ 处）。</summary>
    [HarmonyPatch(typeof(Verse.PawnRenderer), nameof(Verse.PawnRenderer.SetAnimation))]
    public static class Patch_VisualSetAnimation
    {
        private static void Postfix(Verse.PawnRenderer __instance, AnimationDef __0)
        {
            try
            {
                VisualHooks.NoteAnimation(__instance, __0);
            }
            catch
            {
            }
        }
    }

    /// <summary>5a) `Pawn_DrawTracker.Notify_Spawned()`。</summary>
    [HarmonyPatch(typeof(Verse.Pawn_DrawTracker), nameof(Verse.Pawn_DrawTracker.Notify_Spawned))]
    public static class Patch_VisualNotifySpawned
    {
        private static void Postfix(Verse.Pawn_DrawTracker __instance)
        {
            try
            {
                VisualHooks.NoteNotifySpawned(__instance);
            }
            catch
            {
            }
        }
    }

    /// <summary>5b) `Notify_WarmingCastAlongLine(ShootLine, IntVec3)`。</summary>
    [HarmonyPatch(typeof(Verse.Pawn_DrawTracker), nameof(Verse.Pawn_DrawTracker.Notify_WarmingCastAlongLine))]
    public static class Patch_VisualNotifyWarmingCast
    {
        private static void Postfix(Verse.Pawn_DrawTracker __instance, ShootLine __0, IntVec3 __1)
        {
            try
            {
                VisualHooks.NoteNotifyWarmingCast(__instance, __0, __1);
            }
            catch
            {
            }
        }
    }

    /// <summary>5c) `Notify_DamageApplied(DamageInfo)`。</summary>
    [HarmonyPatch(typeof(Verse.Pawn_DrawTracker), nameof(Verse.Pawn_DrawTracker.Notify_DamageApplied))]
    public static class Patch_VisualNotifyDamageApplied
    {
        private static void Postfix(Verse.Pawn_DrawTracker __instance, DamageInfo __0)
        {
            try
            {
                VisualHooks.NoteNotifyDamage(__instance, __0, VisualEvent.NotifyDamageApplied);
            }
            catch
            {
            }
        }
    }

    /// <summary>5d) `Notify_DamageDeflected(DamageInfo)`。</summary>
    [HarmonyPatch(typeof(Verse.Pawn_DrawTracker), nameof(Verse.Pawn_DrawTracker.Notify_DamageDeflected))]
    public static class Patch_VisualNotifyDamageDeflected
    {
        private static void Postfix(Verse.Pawn_DrawTracker __instance, DamageInfo __0)
        {
            try
            {
                VisualHooks.NoteNotifyDamage(__instance, __0, VisualEvent.NotifyDamageDeflected);
            }
            catch
            {
            }
        }
    }

    /// <summary>5e) `Notify_MeleeAttackOn(Thing)`。</summary>
    [HarmonyPatch(typeof(Verse.Pawn_DrawTracker), nameof(Verse.Pawn_DrawTracker.Notify_MeleeAttackOn))]
    public static class Patch_VisualNotifyMelee
    {
        private static void Postfix(Verse.Pawn_DrawTracker __instance, Thing __0)
        {
            try
            {
                VisualHooks.NoteNotifyMelee(__instance, __0);
            }
            catch
            {
            }
        }
    }

    /// <summary>5f) `Notify_DebugAffected()`。</summary>
    [HarmonyPatch(typeof(Verse.Pawn_DrawTracker), nameof(Verse.Pawn_DrawTracker.Notify_DebugAffected))]
    public static class Patch_VisualNotifyDebugAffected
    {
        private static void Postfix(Verse.Pawn_DrawTracker __instance)
        {
            try
            {
                VisualHooks.NoteNotifyDebugAffected(__instance);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 5g) `Toils_Ingest.AddIngestionEffects(Toil, Pawn, TargetIndex, TargetIndex)`。
    ///
    /// 这是咀嚼 toil 上唯一挂"吃到东西"特效的地方（`toil.WithEffect(() => ingestible.ingestEffect, …)`）。
    /// 原版把它藏在一个闭包里、每 tick 手动 `EffectTick`，既不经 `EffecterMaintainer` 也不经
    /// `PawnStatusEffecters`，所以现有三条 effecter 通道一条都抓不到它。
    /// 这里在**构造期**给同一个 toil 补一个 pre-tick interval action，让它把
    /// "这个特效要维持多少 tick"发成一条 4 号事件。反编译依据与完整推理见
    /// `VisualHooks.NoteIngestionEffect` 上方那段注释。
    ///
    /// 为什么挂 `AddIngestionEffects` 而不是 `JobDriver_Ingest`：它被
    /// `ChewIngestible` 调用（RimWorld/Toils_Ingest.cs:351），于是同时覆盖
    /// 自己吃（Ingest）、喂别人（Feed / FoodFeedPatient）和动物啃尸体（PredatorHunt）。
    /// </summary>
    [HarmonyPatch(typeof(RimWorld.Toils_Ingest), nameof(RimWorld.Toils_Ingest.AddIngestionEffects))]
    public static class Patch_VisualIngestEffect
    {
        private static void Postfix(Toil __result, Pawn chewer, TargetIndex ingestibleInd, TargetIndex eatSurfaceInd)
        {
            try
            {
                VisualHooks.NoteIngestionEffect(__result, chewer, ingestibleInd, eatSurfaceInd);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 5h) `Pawn_DrawTracker.OffsetForcedByJob()`（**private**）—— `DrawPos` 的第四项。
    ///
    /// 原版（Verse/Pawn_DrawTracker.cs:74-81）：
    ///     private Vector3 OffsetForcedByJob()
    ///     { if (pawn.jobs?.curDriver != null) return pawn.jobs.curDriver.ForcedBodyOffset;
    ///       return Vector3.zero; }
    ///
    /// 镜像端的 pawn 没有 curDriver（硬线：不 StartJob），这一项恒为 zero。而全库只有 **3 个**
    /// driver 覆写 `ForcedBodyOffset`（`grep -rn "override Vector3 ForcedBodyOffset"` 的结果，
    /// 加上 `Verse.AI/JobDriver.cs:50` 那个返回 zero 的基类）：
    ///   · `JobDriver_Dance`        —— 派对跳舞，正弦摆动 ±0.09 格 / 跳起 0~0.2 格
    ///   · `JobDriver_LayDownAwake` —— 躺在 2 格以上的床上清醒，(0,0,0.5) 沿床的朝向
    ///   · `JobDriver_PlayWalking`  —— Biotech 抱娃玩，走 ±0.12 格 / 站 0~0.12 格
    /// **注意：吃饭和挥拳都不在这三个里** —— `JobDriver_Ingest` / `JobDriver_MeleeAttack`
    /// 没有覆写它。所以这两个用户报的缺陷不是它造成的（真因见 MirrorStream.RegisterPatches
    /// 里那段 ★ 和本文件的 NoteIngestionEffect）。这一项是**第四个**缺口，单独补。
    ///
    /// 补法：**同步"是什么动作"而不是同步数值**（用户 2026-12-08 定的口径之一）。这三个
    /// 偏移都是 `(jobDefName, tick, 一点点变体) → 纯函数`，而 90 号包的 job 段本来就已经
    /// 把 jobDefName 送到镜像端了（`PawnStatePacket` → `JobSync.ApplyView`）。于是镜像端
    /// 用同一个公式、同一个 `Find.TickManager.TicksGame` 自己算 —— 走的是"接收端查表还原"，
    /// 逐帧 60fps 平滑，一个字节都不用追加，也**不需要升 90 号包的 schema**。
    /// 算出来的东西只进 `DrawPos`，不碰 hitpoint / 需求 / 心情 / 工作：仍然是"只画不算"。
    /// </summary>
    [HarmonyPatch(typeof(Verse.Pawn_DrawTracker), "OffsetForcedByJob")]
    public static class Patch_VisualForcedBodyOffset
    {
        private static void Postfix(Verse.Pawn_DrawTracker __instance, ref Vector3 __result,
                                    Pawn ___pawn)
        {
            try
            {
                if (___pawn == null || !MapMirror.IsMirror(___pawn.Map))
                {
                    return;
                }
                Vector3 mirrored = VisualRebuild.MirrorForcedBodyOffset(___pawn);
                if (mirrored != Vector3.zero)
                {
                    __result = mirrored;
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 5h-2) `Pawn_DrawTracker.FlyingOffset()`（**private**）—— `DrawPos` 的第五项之一。
    ///
    /// 原版（Verse/Pawn_DrawTracker.cs:83-90）：
    ///     private Vector3 FlyingOffset()
    ///     { if (pawn.flight == null) return Vector3.zero;
    ///       return new Vector3(0f, 0f, 0.6f) * pawn.flight.PositionOffsetFactor; }
    ///
    /// 镜像端的 pawn 有 `flight`（Spawn 时由 `PawnComponentsUtility.AddComponentsForSpawn`
    /// 建，RimWorld/PawnComponentsUtility.cs:175-178），但它**永远是 Grounded**
    /// （`FlightTick` 只在图主那边跑）⇒ `PositionOffsetFactor` 恒 0 ⇒ 这一项恒为 zero。
    /// 我们不建 tracker（它会 SetAnimation / ForceLand / Kill，那是"算"），只把图主那**一个**
    /// 0..1 的 float 乘回原版常量。取不到（0）时 `__result` 一个字都不改：单机/非镜像图零影响。
    ///
    /// 与 `Patch_VisualForcedBodyOffset` 的区别：那一项是 **Prefix + 覆盖**（镜像端自己是 zero，
    /// 必须替换掉）；这一项是 **Postfix 乘常量**（原版值 = 常量 × 我们的因子，因子为 0 时
    /// 原版值本来就是 zero，所以"只在我们有时才覆盖"和"逐字等价"是一回事）。
    /// </summary>
    [HarmonyPatch(typeof(Verse.Pawn_DrawTracker), "FlyingOffset")]
    public static class Patch_VisualFlyingOffset
    {
        private const float FlyingOffsetZ = 0.6f;

        private static void Postfix(Verse.Pawn_DrawTracker __instance, ref Vector3 __result, Pawn ___pawn)
        {
            try
            {
                if (___pawn == null || __result.z != 0f || !MapMirror.IsMirror(___pawn.Map))
                {
                    return;
                }
                float f = VisualRebuild.MirrorFlightFactor(___pawn);
                if (f > 0f)
                {
                    __result = new Vector3(0f, 0f, FlyingOffsetZ * f);
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 5h-3) `Pawn_DrawTracker.FlightYOffset()`（**private**）—— `DrawPos` 的第五项之二，
    /// 进的是 `.WithY(pawn.def.Altitude + FlightYOffset() + SeededYOffset)` 那一项。
    ///
    /// 原版（Verse/Pawn_DrawTracker.cs:92-99）：
    ///     private float FlightYOffset()
    ///     { if (pawn.flight == null) return 0f;
    ///       return 0.03658537f * pawn.flight.PositionOffsetFactor; }
    /// 那个 0.03658537f 和 `SeededYOffset` 的振幅是同一个数（`Pawn_DrawTracker.cs:50`：
    /// `SeededYOffset = Rand.RangeSeeded(-0.03658537f, 0.03658537f, pawn.thingIDNumber)`）。
    /// 镜像端**不必**知道原版为什么选这个数，只需要用**同一个常量**：换成别的值，这个人的
    /// 悬停高度就会和它自己贴地时的高度对不上（起飞那一瞬间会跳一下）。
    /// 注意镜像端的 `SeededYOffset` 和图主是**同一个值**（同一个 thingIDNumber + 同一个
    /// `Rand.RangeSeeded`），所以这一项不需要同步。
    /// </summary>
    [HarmonyPatch(typeof(Verse.Pawn_DrawTracker), "FlightYOffset")]
    public static class Patch_VisualFlightYOffset
    {
        private const float FlightYOffsetMax = 0.03658537f;

        private static void Postfix(Verse.Pawn_DrawTracker __instance, ref float __result, Pawn ___pawn)
        {
            try
            {
                if (___pawn == null || __result != 0f || !MapMirror.IsMirror(___pawn.Map))
                {
                    return;
                }
                float f = VisualRebuild.MirrorFlightFactor(___pawn);
                if (f > 0f)
                {
                    __result = FlightYOffsetMax * f;
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 5i) `PawnRenderer.LayingFacing()` —— 躺着的身体朝哪边。
    ///
    /// 原版第一句就是 `RotationForcedByJob()`（读 `pawn.jobs.curDriver.ForcedLayingRotation`），
    /// 全库只有 `JobDriver_LayDownAwake` 覆写它。镜像端没有 driver ⇒ 掉回
    /// `thingIDNumber % 4` 的哈希兜底 ⇒ 躺在床上清醒的人朝向和图主不一致。
    /// 这里在镜像图上按 jobDefName + 脚下那张床还原（`VisualRebuild.MirrorForcedLayingRotation`）；
    /// 拿不到就 `return true`，原版逐字照跑，绝不改变任何其它情形下的朝向。
    /// </summary>
    [HarmonyPatch(typeof(Verse.PawnRenderer), nameof(Verse.PawnRenderer.LayingFacing))]
    public static class Patch_VisualLayingFacing
    {
        private static bool Prefix(Pawn ___pawn, ref Rot4 __result)
        {
            try
            {
                if (___pawn == null || !MapMirror.IsMirror(___pawn.Map))
                {
                    return true;
                }
                Rot4 rot;
                if (!VisualRebuild.MirrorForcedLayingRotation(___pawn, out rot))
                {
                    return true;
                }
                __result = rot;
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>
    /// 5j) `PawnRenderNodeWorker_Carried.PostDraw` —— **手里那件东西和武器是同一个入口**。
    ///
    /// 原版（`Verse/PawnRenderNodeWorker_Carried.cs:33-43`）：
    ///     Vector3 vector = parms.matrix.Position() + OffsetFor(node, parms, out var _);
    ///     if (parms.pawn.carryTracker?.CarriedThing != null)
    ///         PawnRenderUtility.DrawCarriedThing(parms.pawn, vector, parms.pawn.carryTracker.CarriedThing);
    ///     else
    ///         PawnRenderUtility.DrawEquipmentAndApparelExtras(parms.pawn, vector, parms.facing, parms.flags);
    /// 这个节点在 `Data/Core/Defs/PawnRenderTreeDefs/PawnRenderTreeDefs.xml:138-141`（Humanlike）与
    /// `:184`（Animal）里都声明了（`<workerClass>PawnRenderNodeWorker_Carried</workerClass>`，
    /// `PawnRenderNodeProperties_Carried`：useGraphic=false / baseLayer=90），所以每个镜像小人都会经过这里。
    ///
    /// 三种情况严格分开：
    ///   1) 镜像端 `carryTracker.CarriedThing != null`（比如怀里抱着一个人，那是真对象）→ `return true`，
    ///      原版自己画，我们一个字都不插。
    ///   2) 图主说"手里有东西"→ 我们画那件东西，`return false` 跳过原版。
    ///      **跳过是有意的**：原版在"手里有东西"时连 apparel 附加件都不画，这里逐字一致。
    ///   3) 手里没东西 → `return true`，原版照常走 `DrawEquipmentAndApparelExtras`；
    ///      武器由下一个补丁（`Patch_MirrorWeaponDraw`）在那个函数里补。
    /// </summary>
    [HarmonyPatch(typeof(Verse.PawnRenderNodeWorker_Carried), nameof(Verse.PawnRenderNodeWorker_Carried.PostDraw))]
    public static class Patch_MirrorCarriedThingDraw
    {
        private static bool Prefix(Verse.PawnRenderNodeWorker_Carried __instance, PawnRenderNode node,
                                   PawnDrawParms parms, Mesh mesh, Matrix4x4 matrix)
        {
            try
            {
                Pawn p = parms.pawn;
                if (p == null || p.Map == null || !MapMirror.IsMirror(p.Map))
                {
                    return true;
                }
                if (p.carryTracker != null && p.carryTracker.CarriedThing != null)
                {
                    return true;   // 真对象，交给原版
                }
                Vector3 drawPos;
                try
                {
                    drawPos = matrix.Position() + __instance.OffsetFor(node, parms, out _);
                }
                catch
                {
                    drawPos = parms.matrix.Position();
                }
                return !VisualRebuild.MirrorCarryPaint.TryDrawCarriedThing(p, drawPos, parms);
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>
    /// 5k) `PawnRenderUtility.DrawEquipmentAndApparelExtras` 的 prefix —— 补"手上那把枪"。
    ///
    /// 原版（`Verse/PawnRenderUtility.cs:212-251`）第一道门就是
    /// `if (curJob != null && curJob.def?.neverShowWeapon == false)`，
    /// 镜像端 `CurJob == null` ⇒ 整段跳过。这里只在**原版画不出来**时补画，
    /// 函数体照常往下跑：apparel 附加件（247-250 那个 foreach）仍然由原版自己画。
    ///
    /// 为什么是 prefix 而不是 prefix+跳过：跳过会连 apparel 一起丢；
    /// 只补画不跳过，等于"原版画 apparel，我们画武器"，两边互不重叠。
    /// 唯一需要防重的是"镜像 pawn 真的有 equipment.Primary 而且 CurJob 也过了闸"那种，
    /// `MirrorCarryPaint.VanillaDrawsWeaponItself` 会判掉。
    /// </summary>
    [HarmonyPatch(typeof(Verse.PawnRenderUtility), nameof(Verse.PawnRenderUtility.DrawEquipmentAndApparelExtras))]
    public static class Patch_MirrorWeaponDraw
    {
        private static void Prefix(Pawn pawn, Vector3 drawPos, Rot4 facing, PawnRenderFlags flags)
        {
            try
            {
                if (pawn == null || pawn.Map == null || !MapMirror.IsMirror(pawn.Map))
                {
                    return;
                }
                VisualRebuild.MirrorCarryPaint.DrawWeaponIfMirror(pawn, drawPos, facing, flags);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 7) 射击弹丸：`Verse.Projectile.Launch(Thing, Vector3, LocalTargetInfo, LocalTargetInfo,
    ///    ProjectileHitFlags, bool, Thing, ThingDef)` 的 postfix —— **只记一笔，不改原版任何行为**。
    ///
    /// 签名核对（ilspycmd 1.7.5028 `Verse/Projectile.cs:178`）：
    ///     public virtual void Launch(Thing launcher, Vector3 origin, LocalTargetInfo usedTarget,
    ///                                LocalTargetInfo intendedTarget, ProjectileHitFlags hitFlags,
    ///                                bool preventFriendlyFire = false, Thing equipment = null,
    ///                                ThingDef targetCoverDef = null)
    /// 是**虚方法**，而且必须按参数类型定位（`Launch` 有两个重载：6 参 / 8 参；
    /// 6 参那个自己转调 8 参，所以只挂 8 参就全覆盖）。
    ///
    /// 虚方法 + 派生类只 `base.Launch(...)` 的写法（`Verse.Beam`）也能被抓到：Harmony 挂的是
    /// `Projectile.Launch` 的**方法体**，`base.Launch(...)` 编译成非虚调用，同样进补丁。
    /// 真正漏的只有"完全覆写且一次都不调 base"的 mod 派生类 —— fail-open：漏一发子弹，
    /// 不会有别的后果（见 NoteProjectileLaunch 的注释）。
    /// </summary>
    [HarmonyPatch(typeof(Verse.Projectile), nameof(Verse.Projectile.Launch),
        new Type[] { typeof(Thing), typeof(Vector3), typeof(LocalTargetInfo), typeof(LocalTargetInfo),
                     typeof(ProjectileHitFlags), typeof(bool), typeof(Thing), typeof(ThingDef) })]
    public static class Patch_VisualProjectileLaunch
    {
        private static void Postfix(Verse.Projectile __instance)
        {
            try
            {
                VisualHooks.NoteProjectileLaunch(__instance);
            }
            catch
            {
                // 抓不到一发弹丸不值得打断射击，也绝不刷日志（一秒几十发）。
            }
        }
    }

    /// <summary>
    /// 7b) 弹丸提前消失（subtype 11，v4）的第一道钩子：`Verse.Projectile.TickInterval(int)` 的 postfix。
    ///
    /// 签名核对（ilspycmd 1.7.5028 `Verse/Projectile.cs:238`）：`protected override void TickInterval(int delta)`。
    /// 飞行途中所有消失路径都在这个方法体里（拦截/撞墙撞人/护盾 → `Impact` → `Destroy`、
    /// 出界 → `Destroy`、正常落地 → `ImpactSomething` → `Impact` → `Destroy`）。
    ///
    /// **只在 `Destroyed` 为真时才往下走**：没消失的那 99.99% 的调用只读一个 sbyte 比较就返回，
    /// 没有弱表查询、没有分配。补丁自己吞掉所有异常（弹丸消失不该打断世界的 tick）。
    /// </summary>
    [HarmonyPatch(typeof(Verse.Projectile), "TickInterval", new Type[] { typeof(int) })]
    public static class Patch_VisualProjectileTickInterval
    {
        private static void Postfix(Verse.Projectile __instance)
        {
            try
            {
                if (__instance == null || !__instance.Destroyed)
                {
                    return;
                }
                VisualHooks.NoteProjectileEnded(__instance);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 7c) 弹丸提前消失的第二道钩子（兜底）：`Verse.ThingWithComps.Destroy(DestroyMode)` 的 postfix。
    ///
    /// 签名核对（ilspycmd 1.7.5028 `ThingWithComps.cs:323`）：
    /// `public override void Destroy(DestroyMode mode = DestroyMode.Vanish)`。
    ///
    /// 为什么是 `ThingWithComps` 而不是 `Thing`：`Thing.Destroy` 是 `public virtual`，但
    /// **`ThingWithComps` 覆写了它**，而 `Projectile : ThingWithComps : Thing` ⇒ 虚调用打在这里。
    /// 挂 `Thing.Destroy` 只能靠 `ThingWithComps.Destroy` 内部那次 `base.Destroy(mode)` 命中，
    /// 而且会把所有纯 `Thing`（Mote 之类，量最大）一起拖进补丁。
    ///
    /// 这一条接的是"不经过 TickInterval 的消失"：爆炸/炮击/地图清理/mod 主动 `Destroy`。
    /// `as Projectile` 过滤后绝大多数调用一行就返回；真正的判据在 `NoteProjectileEnded` 里
    /// （只发 `ticksToImpact > 0` 的那一种，正常到期不发；同一发只发一次）。
    /// </summary>
    [HarmonyPatch(typeof(Verse.ThingWithComps), nameof(Verse.ThingWithComps.Destroy),
        new Type[] { typeof(DestroyMode) })]
    public static class Patch_VisualThingWithCompsDestroy
    {
        private static void Postfix(ThingWithComps __instance)
        {
            try
            {
                Projectile p = __instance as Projectile;
                if (p != null)
                {
                    VisualHooks.NoteProjectileEnded(p);
                }
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// 帧末入口：`Verse.Root.Update` 的 postfix。
    ///
    /// Root.Update 内部才去调 Root_Play.Update / Root_Entry.Update，所以挂在这里 = 整帧逻辑之后；
    /// 而且这个位置没被任何人挂过（Bootstrap 只挂了 Root_Entry.Update 与 Root_Play.Update，
    /// 并且明写"再往 Root_Play.Update 挂第二个补丁类不会跑"）。
    /// </summary>
    [HarmonyPatch(typeof(Verse.Root), "Update")]
    public static class Patch_VisualFrameEnd
    {
        private static void Postfix()
        {
            VisualHooks.FrameEnd();
        }
    }
}
