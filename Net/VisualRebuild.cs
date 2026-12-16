using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 91 号的接收端：把图主发来的事件**在镜像图上重新做一遍**（方案 §4）。
    ///
    /// ---- 三条硬要求（审核确认，逐条对应实现）----------------------------------------------
    /// 1) Mote 构造期间 `Rand.PushState(seed)` / `Rand.PopState()`：`ThingMaker.MakeThing` 走的
    ///    初始化器里有两次 `Rand.Range`（大小/朝向），不压住就会**吃掉本端随机流** ——
    ///    镜像端的随机流本该只服务于本端自己的东西，被远端事件消耗之后两端会越走越偏。
    /// 2) `thingIDNumber` 显式写成事件里的那个号（`mote.thingIDNumber = ownerId`，在 Spawn 之前写）。
    ///    **但这条在 1.7 对粒子是空转的，必须写明，否则后人会以为两端 id 对上了**：
    ///    · `Verse.Thing.thingIDNumber` 初值 -1（Verse/Thing.cs:19）；
    ///    · 唯一发号点 `Thing.PostMake() -> ThingIDMaker.GiveIDTo`（Verse/Thing.cs:777-779）开头是
    ///      `if (t.def.HasThingIDNumber)`，而 `ThingDef.HasThingIDNumber => category != ThingCategory.Mote`
    ///      （Verse/ThingDef.cs:543）。粒子 def 的 category 就是 Mote → **永远不发号**。
    ///    => 图主写进载荷的 `ownerId` 对每一颗粒子都是 **-1**，本端写回去也是 -1。
    ///    真正受影响的是 `Mote.DrawPos` 里那一项 `|GetHashCode()| / int.MaxValue * 0.03658537 *
    ///    yFightingOffsetScalar01`（默认 1）：`GetHashCode` 在 id == -1 时退化成运行时身份哈希，
    ///    所以两端每颗粒子的**亚像素级纵向抖动**仍然不同（最大 0.0366 格，肉眼基本不可见，
    ///    只在两颗粒子完全重叠时影响谁盖谁）。
    ///    要彻底对齐得在载荷里**再补一个 f32**（图主算好的那一项），而不是指望 thingIDNumber ——
    ///    本轮没加（超出"补齐气泡/树叶"的范围），在这里点名，别当已解决。
    ///    **不去"复原" `UniqueIDsManager.nextThingID`**（private 无 setter）。
    /// 3) 目标 thing 可能已被销毁 → 解析失败**退化到格子**，绝不抛（VisualEvent.ReadTarget 做的）。
    ///
    /// ---- 与 MirrorVisualTick 的分工（不许越界）-------------------------------------------
    /// 本文件只负责"出生时刻的正确状态"。之后怎么随时间推进（Mote.Tick / 排水）是
    /// `MirrorVisualTick` 的事，两边不重叠：这里一个 Tick 都不推进，只做**租约到期**这种
    /// 必须有人管的收摊动作（循环音、状态 effecter）。
    ///
    /// ---- 已知的跨模块缺口（不在本文件的改动范围内，交付里点名）-----------------------------
    /// `MirrorVisualTick` 每 10 tick 才调一次 `Mote.Tick`，而 `Mote.Tick` 内部按 1/60 秒推进
    /// `TimeInterval`。于是镜像端的粒子只会以 **1/10 速度**飞行。修法在 MirrorVisualTick
    /// （按 passed 次调用，或改成传 deltaTime），不在这里。
    /// </summary>
    internal static class VisualRebuild
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>关掉重建只需把它设 false（发送侧不受影响）。</summary>
        internal static bool Enabled = true;

        // ---- 诊断 ----------------------------------------------------------------------------
        private static long _motesBuilt;
        private static long _motesFailed;
        private static long _motesSaturated;
        private static long _motesUnsupported;
        private static long _bubblesBuilt;
        private static long _bubblesNoIcon;
        private static long _leavesBuilt;
        private static long _flecksBuilt;
        private static long _effectersBuilt;
        private static long _soundsPlayed;
        private static long _sustainersStarted;
        private static long _animsSet;
        private static long _notifies;
        private static long _statusBuilt;
        private static long _degradedTargets;
        private static long _applyFailed;
        private static long _projectilesBuilt;

        internal static void NoteDegradedTarget()
        {
            _degradedTargets++;
        }

        internal static void LogStats()
        {
            RimLog.Message(Prefix + " visual rebuild: mote=" + _motesBuilt + "/fail=" + _motesFailed +
                           "/saturated=" + _motesSaturated + "/unsupported=" + _motesUnsupported +
                           " bubble=" + _bubblesBuilt + "/noicon=" + _bubblesNoIcon + " leaf=" + _leavesBuilt +
                           " fleck=" + _flecksBuilt + " effecter=" + _effectersBuilt +
                           " sound=" + _soundsPlayed + "/sustainer=" + _sustainersStarted +
                           " anim=" + _animsSet + " notify=" + _notifies + " status=" + _statusBuilt +
                           " degradedTarget=" + _degradedTargets + " failed=" + _applyFailed +
                           " projectile=" + _projectilesBuilt + "(" + MirrorProjectiles.Stats() + ")");
        }

        /// <summary>会话关掉 / 撤图时清干净：租约表里抓着的 Sustainer 属于已经不存在的图。</summary>
        internal static void Reset()
        {
            foreach (KeyValuePair<string, SustainerSlot> kv in _sustainers)
            {
                TryEnd(kv.Value);
            }
            _sustainers.Clear();
            _statusEffecters.Clear();
            _mirrorJob.Clear();
            _mirrorFlight.Clear();
            MirrorCarryPaint.Reset();
            MirrorProjectiles.Reset();
            _index = null;
            _indexMap = null;
        }

        // =====================================================================================
        // 帧边界
        // =====================================================================================
        private static Map _indexMap;
        private static Dictionary<int, Thing> _index;

        internal static void BeginFrame(Map map, int hostTick)
        {
            // 每包重建索引的**时机**：不在这里建（建一次是 O(全图东西数)），只把上一包的作废。
            // 于是"这一包里第一次需要按 id 找东西"时才真正扫一遍，同一包里的其余事件共用。
            // 必须每包作废：中间可能有东西出生/销毁，跨包沿用旧表会找到已经不在图上的对象。
            _index = null;
            _indexMap = map;
        }

        internal static void EndFrame(Map map, int hostTick)
        {
            // 这里不做事。索引留给下一包开头作废（这样同一包的 N 条事件只扫一遍全图）。
        }

        // =====================================================================================
        // 分派
        // =====================================================================================
        internal static void ReadEvent(Map map, string[] table, BinaryReader r)
        {
            if (!Enabled)
            {
                // 关掉时也必须把字节读干净？不需要：整包已经交给我们，读不完就整包作废。
                return;
            }
            byte kind = r.ReadByte();
            VisualHooks.BeginApply();
            try
            {
                switch (kind)
                {
                    case VisualEvent.KindMote:
                        BuildMote(map, table, r);
                        break;
                    case VisualEvent.KindFleck:
                        BuildFleck(map, table, r);
                        break;
                    case VisualEvent.KindEffecterTrigger:
                        BuildEffecter(map, table, r, false);
                        break;
                    case VisualEvent.KindEffecterMaintain:
                        BuildEffecter(map, table, r, true);
                        break;
                    case VisualEvent.KindSoundOneShot:
                        BuildOneShot(map, table, r);
                        break;
                    case VisualEvent.KindSoundSustainer:
                        BuildSustainer(map, table, r);
                        break;
                    case VisualEvent.KindPawnAnimation:
                        BuildAnimation(map, table, r);
                        break;
                    case VisualEvent.KindPawnNotify:
                        BuildNotify(map, table, r);
                        break;
                    case VisualEvent.KindPawnStatusEffecters:
                        BuildStatusEffecters(map, table, r);
                        break;
                    case VisualEvent.KindProjectile:
                        BuildProjectile(map, table, r);
                        break;
                    case VisualEvent.KindProjectileEnd:
                        BuildProjectileEnd(map, table, r);
                        break;
                    default:
                        _applyFailed++;
                        WarnThrottled("kind" + kind, Prefix + " visual rebuild: unknown event kind " + kind +
                                                          " — the rest of this packet cannot be parsed, dropped");
                        // 不认识的 kind 长度未知，只能整包停在这里（跳读会错位）。
                        throw new InvalidDataException("unknown visual event kind " + kind);
                }
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception e)
            {
                _applyFailed++;
                WarnThrottled("ev" + kind, Prefix + " visual rebuild: event " + VisualEvent.KindName(kind) +
                                            " failed: " + e.Message);
            }
            finally
            {
                VisualHooks.EndApply();
            }
        }

        /// <summary>同一类失败只喊有限次（限流表与 VisualEvent 共用一份，避免两套限流口径）。</summary>
        private static void WarnThrottled(string key, string text)
        {
            VisualEvent.WarnThrottled("rb:" + key, text);
        }

        // =====================================================================================
        // thing 解析（id 一律是**图主原始编号**，查之前 + OffsetOf）
        // =====================================================================================
        /// <summary>
        /// 图主原始 id → 本端那个对象。
        /// 零散查几十次不如一次建表：一包最多 64 条事件，逐条线性扫全图东西是 O(n·64)，
        /// 五千个东西就是 30 万次比较/帧。索引只在一包里有效（Begin/EndFrame 之间）。
        /// </summary>
        internal static Thing ResolveThing(Map map, int ownerId)
        {
            if (map == null || ownerId == 0)
            {
                return null;
            }
            int id = ownerId + MapMirror.OffsetOf(map);
            Dictionary<int, Thing> idx = IndexOf(map);
            if (idx == null)
            {
                return null;
            }
            Thing t;
            return idx.TryGetValue(id, out t) ? t : null;
        }

        private static Dictionary<int, Thing> IndexOf(Map map)
        {
            if (ReferenceEquals(map, _indexMap) && _index != null)
            {
                return _index;
            }
            _indexMap = map;
            _index = null;
            try
            {
                Dictionary<int, Thing> idx = new Dictionary<int, Thing>(1024);
                List<Thing> things = map.listerThings != null ? map.listerThings.AllThings : null;
                if (things != null)
                {
                    for (int i = 0; i < things.Count; i++)
                    {
                        Thing t = things[i];
                        if (t != null && !t.Destroyed)
                        {
                            idx[t.thingIDNumber] = t;
                        }
                    }
                }
                // 少数东西（例如刚生成还没进 listerThings 的）从地图的小人名单里补一遍。
                if (map.mapPawns != null)
                {
                    IReadOnlyList<Pawn> pawns = map.mapPawns.AllPawnsSpawned;
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        Pawn p = pawns[i];
                        if (p != null && !p.Destroyed)
                        {
                            idx[p.thingIDNumber] = p;
                        }
                    }
                }
                _index = idx;
                return idx;
            }
            catch (Exception e)
            {
                WarnThrottled("index", Prefix + " visual rebuild: build thing index failed: " + e.Message);
                return null;
            }
        }

        // =====================================================================================
        // 1. Mote
        // =====================================================================================
        private static void BuildMote(Map map, string[] table, BinaryReader r)
        {
            string defName = VisualEvent.TableAt(table, r.ReadByte());
            byte flags = r.ReadByte();
            int ownerId = r.ReadInt32();
            int spawnTick = r.ReadInt32();
            int offsetRandom = r.ReadInt32();
            Vector3 exactPosition = VisualEvent.ReadVector3(r);
            Vector3 linearScale = VisualEvent.ReadVector3(r);
            float exactRotation = r.ReadSingle();
            float rotationRate = r.ReadSingle();
            float yOffset = r.ReadSingle();
            float skid = r.ReadSingle();
            float solidTimeOverride = r.ReadSingle();

            bool hasCurved = (flags & (1 << 0)) != 0;
            bool hasColor = (flags & (1 << 1)) != 0;
            bool isThrown = (flags & (1 << 2)) != 0;
            bool paused = (flags & (1 << 3)) != 0;
            bool hasText = (flags & (1 << 4)) != 0;
            bool hasLink1 = (flags & (1 << 5)) != 0;
            bool hasLink2 = (flags & (1 << 6)) != 0;
            bool hasProgressBar = (flags & (1 << 7)) != 0;

            Vector3 curvedScale = VisualEvent.ReadVector3If(r, hasCurved, Vector3.one);
            Color instanceColor = hasColor ? VisualEvent.ReadColor(r) : Color.white;
            Vector3 velocity = Vector3.zero;
            float airTimeLeft = 0f;
            if (isThrown)
            {
                velocity = VisualEvent.ReadVector3(r);
                airTimeLeft = r.ReadSingle();
            }
            bool pausedFlag = paused && r.ReadByte() != 0;
            string text = null;
            Color textColor = Color.white;
            if (hasText)
            {
                text = VisualEvent.TableAt(table, r.ReadByte());
                textColor = VisualEvent.ReadColor(r);
            }
            MoteAttachLink link1 = default(MoteAttachLink);
            if (hasLink1)
            {
                link1 = VisualEvent.ReadMoteLink(map, r);
            }
            MoteAttachLink link2 = default(MoteAttachLink);
            if (hasLink2)
            {
                link2 = VisualEvent.ReadMoteLink(map, r);
            }
            float barProgress = 0f;
            float barOffsetZ = 0f;
            bool barAlwaysShow = false;
            if (hasProgressBar)
            {
                barProgress = r.ReadSingle();
                barOffsetZ = r.ReadSingle();
                barAlwaysShow = r.ReadByte() != 0;
            }

            // ---- v2 追加块：顺序必须与 VisualEvent.WriteMote 的尾巴严格一致 ----------------------
            byte flags2 = r.ReadByte();
            int iconIdx = -1;
            // b4 是 b0 那个字符串的**解释方式**，不占字节：置位 = 它是 ThoughtDef.defName。
            bool iconIsThoughtDef = (flags2 & (1 << 4)) != 0;
            Color iconColor = Color.white;
            bool hasIconColor = false;
            int arrowTargetId = 0;
            bool hasLeaf = (flags2 & (1 << 3)) != 0;
            Vector3 leafStart = Vector3.zero;
            float leafDelay = 0f;
            bool leafFront = false;
            float leafHeight = 0f;
            if ((flags2 & (1 << 0)) != 0) { iconIdx = r.ReadByte(); }
            if ((flags2 & (1 << 1)) != 0) { iconColor = VisualEvent.ReadColor(r); hasIconColor = true; }
            if ((flags2 & (1 << 2)) != 0) { arrowTargetId = r.ReadInt32(); }
            if (hasLeaf)
            {
                leafStart = VisualEvent.ReadVector3(r);
                leafDelay = r.ReadSingle();
                leafFront = r.ReadByte() != 0;
                leafHeight = r.ReadSingle();
            }

            ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
            if (def == null || def.thingClass == null || !typeof(Mote).IsAssignableFrom(def.thingClass))
            {
                _motesFailed++;
                WarnThrottled("motedef", Prefix + " visual rebuild: mote def \"" + defName +
                                          "\" missing or not a Mote; spawn skipped");
                return;
            }

            // 子类的补充数据现在是载荷的一部分（v2 尾巴），但 MoteLeaf 的四参**必须**有：
            // `startSpatialPosition/spawnDelay/front/treeHeight` 全是 private，唯一写入口是
            // `public void Initialize(Vector3, float, bool, float)`，缺了这三样就摆不出正确位置，
            // 与其画一片躺在地上的叶子，不如跳过并计数。
            Type moteType = def.thingClass;
            bool isLeaf = typeof(MoteLeaf).IsAssignableFrom(moteType);
            bool isBubble = typeof(MoteBubble).IsAssignableFrom(moteType);
            if (isLeaf && !hasLeaf)
            {
                _motesUnsupported++;
                WarnThrottled("moteskip:" + moteType.Name,
                    Prefix + " visual rebuild: mote class " + moteType.Name +
                    " 缺 MoteLeaf.Initialize 的四个参数（flags2.b3，旧版图主），位置摆不出来，事件已跳过并计数");
                return;
            }

            Mote mote = null;
            // 硬要求 1：压住初始化器里的两次 Rand.Range，别吃本端随机流。
            Rand.PushState(MoteSeed(ownerId, spawnTick));
            try
            {
                mote = ThingMaker.MakeThing(def, null) as Mote;
            }
            finally
            {
                Rand.PopState();
            }
            if (mote == null)
            {
                _motesFailed++;
                WarnThrottled("motemake", Prefix + " visual rebuild: ThingMaker.MakeThing(\"" + defName +
                                            "\") did not produce a Mote");
                return;
            }

            // 原版自己就有的那道闸：`MoteCounter.Saturated`（moteCount > 250）之后 MoteMaker 拒绝生成。
            // 重建走的是 GenSpawn.Spawn，不经过那道检查，所以这里主动照抄一次 —— 否则镜像图能堆到
            // 上千颗粒子，而图主那边早就停止生成了（那就不叫"对齐"，叫"我们的 bug"）。
            if (map.moteCounter != null && map.moteCounter.Saturated)
            {
                _motesSaturated++;
                WarnThrottled("motesat", Prefix + " visual rebuild: mirror moteCounter saturated (" +
                                         map.moteCounter.MoteCount + " motes) — spawn skipped, same as" +
                                         " vanilla MoteMaker would (MoteCounter.SaturatedCount)");
                return;
            }

            // 硬要求 2：把事件里的号写回去（在 Spawn 之前写）。**注意它对粒子是 -1**（见类注释 2)：
            // 粒子的 def.category == Mote ⇒ `HasThingIDNumber` false ⇒ 图主端压根没发过号）。
            // 写这一句仍然有意义：`Mote.DrawPos` 的纵向抖动读的是 GetHashCode()，而 id == -1 时它
            // 走 base.GetHashCode() —— 两端都是 -1，行为一致（虽然两端的具体抖动值仍不同）。
            mote.thingIDNumber = ownerId;

            IntVec3 cell = exactPosition.ToIntVec3();
            if (!cell.InBounds(map))
            {
                cell = cell.ClampInsideMap(map);
            }
            GenSpawn.Spawn(mote, cell, map, WipeMode.Vanish);

            if (!mote.Spawned)
            {
                _motesFailed++;
                return;
            }

            // 逐个字段从事件覆盖（覆盖 SpawnSetup 里算出来的全套默认值）。
            mote.exactPosition = exactPosition;
            mote.linearScale = linearScale;
            mote.curvedScale = curvedScale;
            mote.exactRotation = exactRotation;
            mote.rotationRate = rotationRate;
            mote.yOffset = yOffset;
            mote.instanceColor = instanceColor;
            mote.solidTimeOverride = solidTimeOverride;
            mote.offsetRandom = offsetRandom;
            mote.paused = pausedFlag;
            if (spawnTick > 0)
            {
                mote.ForceSpawnTick(spawnTick);
            }
            if (mote.def.mote.needsMaintenance)
            {
                // 维持型粒子（Mote_ForceJobMaintained / Mote_Stun / FlashShieldBreak …）：
                // `Mote.TimeInterval` 里有一条 "needsMaintenance && TicksGame > lastMaintainTick → Destroy"，
                // 而 lastMaintainTick 初始是 0 —— 镜像端没人 Maintain，**第一 tick 就会被判死**。
                // 这里先续一次，让它起码活到 fadeOutTime。真正的修法在 MirrorVisualTick
                // （每 tick 对 needsMaintenance 的 mote 调 Maintain），不在本文件，已在交付里点名。
                mote.Maintain();
            }
            SetSkid(mote, skid);
            MoteThrown thrown = mote as MoteThrown;
            if (thrown != null)
            {
                if (isThrown)
                {
                    thrown.Velocity = velocity;
                    thrown.airTimeLeft = airTimeLeft;
                }
            }
            MoteText textMote = mote as MoteText;
            if (textMote != null && text != null)
            {
                textMote.text = text;
                textMote.textColor = textColor;
            }
            if (hasLink1)
            {
                mote.link1 = link1;
            }
            if (hasLink2)
            {
                MoteDualAttached dual = mote as MoteDualAttached;
                if (dual != null)
                {
                    VisualEvent.SetLink2(dual, link2);
                }
            }
            MoteProgressBar progressBar = mote as MoteProgressBar;
            if (progressBar != null)
            {
                progressBar.progress = barProgress;
                progressBar.offsetZ = barOffsetZ;
                progressBar.alwaysShow = barAlwaysShow;
            }
            if (isBubble)
            {
                RebuildBubble(map, defName, table, mote, iconIdx, iconIsThoughtDef, iconColor, hasIconColor,
                              arrowTargetId);
            }
            if (isLeaf)
            {
                RebuildLeaf(defName, mote, leafStart, leafDelay, leafFront, leafHeight);
            }
            _motesBuilt++;
        }

        /// <summary>
        /// MoteBubble：接收端按**同一个身份**自己加载同一张图（不是传 Material，也不需要 iconPath 字段 ——
        /// 反编译 `MoteBubble` 只有 `public Material iconMat` / `public Pawn arrowTarget`，
        /// 图标来自 `SetupMoteBubble(Texture2D, Pawn, Color?)`）。身份有两种（`flags2.b4`）：
        ///   · b4=0 → ContentFinder 路径：`MakeThoughtBubble` 的形参、或 `MakeInteractionBubble` /
        ///     `MakeSpeechBubble` 反查出来的路径 → `ContentFinder&lt;Texture2D&gt;.Get(path, false)`；
        ///   · b4=1 → ThoughtDef.defName：`MakeMoodThoughtBubble` 的 `thought.def` →
        ///     `DefDatabase&lt;ThoughtDef&gt;.GetNamedSilentFail(name).Icon`（和发送端 `thought.Icon`
        ///     取的是同一个属性，所以连 Icon 的懒加载时机都一致）。
        /// 加载不到就只重建气泡壳 + 箭头：`MoteBubble.DrawAt` 对 `iconMat` 和 `arrowTarget` 都做了判空，不 NRE。
        /// 位置/朝向/寿命走通用字段（它是 MoteDualAttached，link1 已经指向那个 pawn，
        /// DrawAt 每帧按 link1 重算 exactPosition）。
        /// </summary>
        private static void RebuildBubble(Map map, string defName, string[] table, Mote mote,
                                          int iconIdx, bool iconIsThoughtDef, Color iconColor, bool hasIconColor,
                                          int arrowTargetId)
        {
            MoteBubble bubble = (MoteBubble)mote;
            string iconId = VisualEvent.TableAt(table, iconIdx);
            Texture2D icon = null;
            string loaded = "<none>";
            if (!string.IsNullOrEmpty(iconId))
            {
                if (iconIsThoughtDef)
                {
                    ThoughtDef thoughtDef = DefDatabase<ThoughtDef>.GetNamedSilentFail(iconId);
                    if (thoughtDef != null)
                    {
                        icon = thoughtDef.Icon;
                        loaded = "thought:" + iconId;
                    }
                }
                else
                {
                    // Get(path, reportFailure:false)：接收端没装那个 mod 时不要往日志里浇红字。
                    icon = ContentFinder<Texture2D>.Get(iconId, false);
                    loaded = iconId;
                }
            }
            Pawn arrow = arrowTargetId != 0 ? ResolveThing(map, arrowTargetId) as Pawn : null;
            if (icon != null)
            {
                bubble.SetupMoteBubble(icon, arrow, hasIconColor ? (Color?)iconColor : null);
            }
            else
            {
                // arrowTarget 是 public 字段：没有图标也要把箭头指对人。
                bubble.arrowTarget = arrow;
                _bubblesNoIcon++;
                WarnThrottled("bubbleicon", Prefix + " visual rebuild: MoteBubble def=" + defName +
                    " 没有图标（身份=" + (iconIsThoughtDef ? "thoughtDef" : "path") + ":\"" +
                    (iconId ?? "<none>") + "\"，接收端 Load 不到），只重建气泡壳 + 箭头；累计 " + _bubblesNoIcon);
            }
            _bubblesBuilt++;
            if (_bubblesBuilt <= 3 || _bubblesBuilt % 200 == 0)
            {
                RimLog.Message(Prefix + " visual rebuild: MoteBubble built def=" + defName +
                               " icon=" + (icon != null ? loaded : "<none>") +
                               " iconColor=" + (hasIconColor ? iconColor.ToString() : "<none>") +
                               " arrow=" + arrowTargetId + " (cumulative " + _bubblesBuilt + ")");
            }
        }

        /// <summary>
        /// MoteLeaf：`Initialize(Vector3 position, float spawnDelay, bool front, float treeHeight)` 是
        /// **public**，四个形参原样调回去即可（内部会 `TimeInterval(0f)` 按 startSpatialPosition 重算
        /// exactPosition）。必须放在 Spawn + ForceSpawnTick 之后：`TimeInterval` 会用 AgeSecs
        /// （= TicksGame - spawnTick）判 EndOfLife，早于 spawnTick 落笔就可能把还活着的叶子判死。
        /// </summary>
        private static void RebuildLeaf(string defName, Mote mote, Vector3 start, float spawnDelay,
                                        bool front, float treeHeight)
        {
            MoteLeaf leaf = (MoteLeaf)mote;
            leaf.Initialize(start, spawnDelay, front, treeHeight);
            _leavesBuilt++;
            if (_leavesBuilt <= 3 || _leavesBuilt % 200 == 0)
            {
                RimLog.Message(Prefix + " visual rebuild: MoteLeaf built def=" + defName +
                               " start=" + start + " delay=" + spawnDelay.ToString("F2") +
                               " front=" + front + " treeHeight=" + treeHeight.ToString("F2") +
                               " (cumulative " + _leavesBuilt + ")");
            }
        }

        /// <summary>同一个 (图主 id, tick) 得到同一个种子：两端压制随机的**方式**一致，便于复现问题。</summary>
        private static int MoteSeed(int ownerId, int spawnTick)
        {
            unchecked
            {
                return ownerId * 397 ^ spawnTick;
            }
        }

        private static void SetSkid(Mote mote, float skid)
        {
            System.Reflection.FieldInfo f = VisualEvent.SkidField;
            if (f == null)
            {
                return;
            }
            try
            {
                f.SetValue(mote, skid);
            }
            catch
            {
            }
        }

        // =====================================================================================
        // 2. Fleck
        // =====================================================================================
        private static void BuildFleck(Map map, string[] table, BinaryReader r)
        {
            string defName = VisualEvent.TableAt(table, r.ReadByte());
            Vector3 spawnPosition = VisualEvent.ReadVector3(r);
            float rotation = r.ReadSingle();
            float scale = r.ReadSingle();
            byte flags = r.ReadByte();
            float velocityAngle = r.ReadSingle();
            float velocitySpeed = r.ReadSingle();
            float rotationRate = r.ReadSingle();

            bool hasExactScale = (flags & (1 << 0)) != 0;
            bool hasColor = (flags & (1 << 1)) != 0;
            bool hasVelocity = (flags & (1 << 2)) != 0;
            bool hasSolidTime = (flags & (1 << 3)) != 0;
            bool hasAirTime = (flags & (1 << 4)) != 0;
            bool hasAgeTicks = (flags & (1 << 5)) != 0;
            bool hasOrbit = (flags & (1 << 6)) != 0;
            bool hasLink = (flags & (1 << 7)) != 0;

            FleckCreationData data = default(FleckCreationData);
            data.spawnPosition = spawnPosition;
            data.rotation = rotation;
            data.scale = scale;
            data.velocityAngle = velocityAngle;
            data.velocitySpeed = velocitySpeed;
            data.rotationRate = rotationRate;
            if (hasExactScale)
            {
                data.exactScale = VisualEvent.ReadVector3(r);
            }
            if (hasColor)
            {
                data.instanceColor = VisualEvent.ReadColor(r);
            }
            if (hasVelocity)
            {
                data.velocity = VisualEvent.ReadVector3(r);
            }
            if (hasSolidTime)
            {
                data.solidTimeOverride = r.ReadSingle();
            }
            if (hasAirTime)
            {
                data.airTimeLeft = r.ReadSingle();
            }
            if (hasAgeTicks)
            {
                data.ageTicksOverride = r.ReadInt32();
            }
            if (hasOrbit)
            {
                data.targetSize = r.ReadSingle();
                data.orbitSpeed = r.ReadSingle();
                data.orbitSnapStrength = r.ReadSingle();
            }
            if (hasLink)
            {
                TargetInfo target = VisualEvent.ReadTarget(map, r);
                int detach = r.ReadInt32();
                if (target.IsValid)
                {
                    FleckAttachLink link = new FleckAttachLink(target);
                    link.detachAfterTicks = detach;
                    data.link = link;
                }
                else
                {
                    data.link = FleckAttachLink.Invalid;
                }
            }

            FleckDef def = DefDatabase<FleckDef>.GetNamedSilentFail(defName);
            if (def == null)
            {
                WarnThrottled("fleckdef", Prefix + " visual rebuild: fleck def \"" + defName + "\" missing");
                return;
            }
            if (map.flecks == null)
            {
                return;
            }
            data.def = def;
            // 只调 CreateFleck，参数全部来自事件：不重算任何随机（FleckSystem 内部按 def 选随机图）。
            map.flecks.CreateFleck(data);
            _flecksBuilt++;
        }

        // =====================================================================================
        // 3/4. Effecter
        // =====================================================================================
        private static void BuildEffecter(Map map, string[] table, BinaryReader r, bool maintain)
        {
            string defName = VisualEvent.TableAt(table, r.ReadByte());
            float scale = r.ReadSingle();
            Vector3 offset = VisualEvent.ReadVector3(r);
            int spawnTick = r.ReadInt32();
            int ticks = r.ReadInt32();
            TargetInfo a = VisualEvent.ReadTarget(map, r);
            TargetInfo b = VisualEvent.ReadTarget(map, r);

            EffecterDef def = DefDatabase<EffecterDef>.GetNamedSilentFail(defName);
            if (def == null)
            {
                WarnThrottled("effdef", Prefix + " visual rebuild: effecter def \"" + defName + "\" missing");
                return;
            }
            if (!a.IsValid && !b.IsValid)
            {
                // 两个目标都没了：Effecter 无处可放，直接跳过（退化路径，不是错误）。
                NoteDegradedTarget();
                return;
            }
            // 用**无参**的 Spawn()：它只 new 一个 Effecter，不触发任何目标（其它 9 个重载都会触发）。
            Effecter eff = def.Spawn();
            if (eff == null)
            {
                return;
            }
            eff.scale = scale;
            eff.offset = offset;
            eff.Trigger(a, b, spawnTick > 0 ? spawnTick : -1);
            if (ticks > 0 && eff.ticksLeft != ticks)
            {
                // 剩余 tick 按事件给的写死，不自己重算时长（方案 §4 硬要求）。
                eff.ticksLeft = ticks;
            }
            if (maintain && map.effecterMaintainer != null)
            {
                if (a.HasThing && !b.IsValid)
                {
                    map.effecterMaintainer.AddEffecterToMaintain(eff, a.Thing, ticks);
                }
                else if (!a.IsValid && !b.IsValid)
                {
                    map.effecterMaintainer.AddEffecterToMaintain(eff, a.Cell, ticks);
                }
                else
                {
                    map.effecterMaintainer.AddEffecterToMaintain(eff, a, b, ticks);
                }
            }
            _effectersBuilt++;
        }

        // =====================================================================================
        // 5. 声音：one-shot
        // =====================================================================================
        private static void BuildOneShot(Map map, string[] table, BinaryReader r)
        {
            string defName = VisualEvent.TableAt(table, r.ReadByte());
            int subIdx = r.ReadByte();
            int subNameIdx = r.ReadByte();
            bool onCamera = r.ReadByte() != 0;
            float volume = r.ReadSingle();
            float pitch = r.ReadSingle();
            IntVec3 makerCell = VisualEvent.ReadCell(r);
            int makerThingId = r.ReadInt32();
            string subName = VisualEvent.TableAt(table, subNameIdx);

            SoundDef def = DefDatabase<SoundDef>.GetNamedSilentFail(defName);
            if (def == null)
            {
                WarnThrottled("snddef", Prefix + " visual rebuild: sound def \"" + defName + "\" missing");
                return;
            }
            SoundInfo info = MakeSoundInfo(map, onCamera, makerCell, makerThingId);
            info.volumeFactor = volume;
            info.pitchFactor = pitch;

            SubSoundDef sub = PickSubSound(def, subIdx, subName);
            if (sub != null)
            {
                // **直接走子音的 TryPlay**：是否真的发声完全由本端原版那 6 道门决定
                // （当前图 / SoundSlotManager 冷却 / oneShotManager 并发 / gameSpeedRange /
                //   AudioSourcePool 枯竭 / 距离衰减）。这里一个字都不绕过。
                sub.TryPlay(info);
            }
            else
            {
                // 版本/加载顺序对不上：退回整条 SoundDef（音色会差一层，但至少响）。
                SoundStarter.PlayOneShot(def, info);
            }
            _soundsPlayed++;
        }

        private static SubSoundDef PickSubSound(SoundDef def, int subIdx, string subName)
        {
            if (def.subSounds == null || def.subSounds.Count == 0)
            {
                return null;
            }
            // 先用名字（抗加载顺序错位），名字为空再退回索引。
            if (!string.IsNullOrEmpty(subName))
            {
                for (int i = 0; i < def.subSounds.Count; i++)
                {
                    SubSoundDef s = def.subSounds[i];
                    if (s != null && s.name == subName)
                    {
                        return s;
                    }
                }
            }
            if (subIdx >= 0 && subIdx < def.subSounds.Count)
            {
                return def.subSounds[subIdx];
            }
            return null;
        }

        private static SoundInfo MakeSoundInfo(Map map, bool onCamera, IntVec3 makerCell, int makerThingId)
        {
            if (onCamera)
            {
                return SoundInfo.OnCamera(MaintenanceType.None);
            }
            Thing maker = null;
            if (makerThingId != 0)
            {
                maker = ResolveThing(map, makerThingId);
            }
            TargetInfo target;
            if (maker != null && maker.Spawned)
            {
                target = new TargetInfo(maker);
            }
            else if (makerCell.IsValid)
            {
                target = new TargetInfo(makerCell, map, false);
            }
            else
            {
                target = new TargetInfo(map.Center, map, false);
            }
            return SoundInfo.InMap(target, MaintenanceType.None);
        }

        // =====================================================================================
        // 6. 声音：循环音（带租约）
        // =====================================================================================
        private sealed class SustainerSlot
        {
            internal Sustainer Handle;
            internal int LeaseUntil;
            internal int Tile;
        }

        /// <summary>key = 地块 | defName | 发芽点（图主空间的 thing id 或格子）。</summary>
        private static readonly Dictionary<string, SustainerSlot> _sustainers =
            new Dictionary<string, SustainerSlot>(StringComparer.Ordinal);

        private static void BuildSustainer(Map map, string[] table, BinaryReader r)
        {
            int count = r.ReadByte();
            int tile = VisualEvent.TileOf(map);
            int now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            for (int i = 0; i < count; i++)
            {
                byte op = r.ReadByte();
                string defName = VisualEvent.TableAt(table, r.ReadByte());
                bool onCamera = r.ReadByte() != 0;
                float volume = r.ReadSingle();
                float pitch = r.ReadSingle();
                IntVec3 makerCell = VisualEvent.ReadCell(r);
                int makerThingId = r.ReadInt32();

                string key = SustainerKey(tile, defName, onCamera, makerCell, makerThingId);
                SustainerSlot slot;
                bool exists = _sustainers.TryGetValue(key, out slot);
                if (op == VisualEvent.SustainerEnd)
                {
                    if (exists)
                    {
                        TryEnd(slot);
                        _sustainers.Remove(key);
                    }
                    continue;
                }
                if (exists)
                {
                    slot.LeaseUntil = now + VisualEvent.SustainerLeaseTicks;
                    Refresh(slot);
                    continue;
                }
                SoundDef def = defName != null ? DefDatabase<SoundDef>.GetNamedSilentFail(defName) : null;
                if (def == null)
                {
                    WarnThrottled("susdef", Prefix + " visual rebuild: sustainer def \"" + defName + "\" missing");
                    continue;
                }
                SoundInfo info = MakeSoundInfo(map, onCamera, makerCell, makerThingId);
                info.volumeFactor = volume;
                info.pitchFactor = pitch;
                Sustainer handle = null;
                try
                {
                    // 走原版工厂：它内部才会 RegisterSustainer（否则 SustainerUpdate 不会被推）。
                    handle = SoundStarter.TrySpawnSustainer(def, info);
                }
                catch (Exception e)
                {
                    WarnThrottled("susspawn", Prefix + " visual rebuild: TrySpawnSustainer(\"" + defName +
                                                "\") failed: " + e.Message);
                    continue;
                }
                if (handle == null)
                {
                    continue;
                }
                SustainerSlot fresh = new SustainerSlot();
                fresh.Handle = handle;
                fresh.LeaseUntil = now + VisualEvent.SustainerLeaseTicks;
                fresh.Tile = tile;
                _sustainers[key] = fresh;
                _sustainersStarted++;
            }
        }

        private static string SustainerKey(int tile, string defName, bool onCamera, IntVec3 cell, int thingId)
        {
            string at;
            if (onCamera)
            {
                at = "cam";
            }
            else if (thingId != 0)
            {
                at = "t" + thingId;
            }
            else
            {
                at = "c" + cell.x + "," + cell.z;
            }
            return tile + "|" + (defName ?? "") + "|" + at;
        }

        private static void Refresh(SustainerSlot slot)
        {
            try
            {
                if (slot.Handle != null && !slot.Handle.Ended)
                {
                    slot.Handle.Maintain();
                }
            }
            catch
            {
            }
        }

        private static void TryEnd(SustainerSlot slot)
        {
            try
            {
                if (slot != null && slot.Handle != null && !slot.Handle.Ended)
                {
                    slot.Handle.End();
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// 租约到期检查。**必须每帧跑**（不能挂在"收到包"上）：图主那边一旦停发，
        /// 接收端就再也收不到任何消息，靠包驱动的收摊会永远不收。
        /// 由 VisualHooks.FrameEnd 每帧调一次。
        /// </summary>
        internal static void TickLeases()
        {
            if (_sustainers.Count == 0)
            {
                return;
            }
            int now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            List<string> dead = null;
            foreach (KeyValuePair<string, SustainerSlot> kv in _sustainers)
            {
                SustainerSlot slot = kv.Value;
                bool ended = slot.Handle == null;
                try
                {
                    ended = ended || slot.Handle.Ended;
                }
                catch
                {
                    ended = true;
                }
                if (!ended && now < slot.LeaseUntil)
                {
                    continue;
                }
                if (dead == null)
                {
                    dead = new List<string>();
                }
                dead.Add(kv.Key);
                TryEnd(slot);
            }
            if (dead == null)
            {
                return;
            }
            for (int i = 0; i < dead.Count; i++)
            {
                _sustainers.Remove(dead[i]);
            }
        }

        // =====================================================================================
        // 7. 人物动画
        // =====================================================================================
        private static void BuildAnimation(Map map, string[] table, BinaryReader r)
        {
            int pawnId = r.ReadInt32();
            int defIdx = r.ReadByte();
            int startTick = r.ReadInt32();
            Pawn pawn = ResolveThing(map, pawnId) as Pawn;
            if (pawn == null || pawn.Destroyed || pawn.Drawer == null || pawn.Drawer.renderer == null)
            {
                NoteDegradedTarget();
                return;
            }
            AnimationDef def = null;
            if (defIdx != 255)
            {
                string name = VisualEvent.TableAt(table, defIdx);
                def = name != null ? DefDatabase<AnimationDef>.GetNamedSilentFail(name) : null;
                if (def == null)
                {
                    WarnThrottled("animdef", Prefix + " visual rebuild: animation def \"" + name + "\" missing");
                    return;
                }
            }
            PawnRenderer renderer = pawn.Drawer.renderer;
            renderer.SetAnimation(def);
            if (def != null && renderer.renderTree != null && startTick > 0)
            {
                // animationStartTick 是 PawnRenderTree 的 public 字段：直接写成图主的那个 tick，
                // 否则两端动画进度会差一个网络延迟（飞行/扑击这类是按 tick 取关键帧的）。
                renderer.renderTree.animationStartTick = startTick;
            }
            _animsSet++;
        }

        // =====================================================================================
        // 7b. 「这个人正在干什么」——给 OffsetForcedByJob 用
        //
        // 90 号包里本来就有 job 段（`PawnStatePacket` → `JobSync.ApplyView`），但那是给界面/悬停用的。
        // 绘制路径要读它，必须有一个 O(1)、不分配、不会拖住 Pawn 的入口，所以这里单独存一份
        // jobDefName，键用 ConditionalWeakTable（pawn 被回收时条目自己消失，不用管生命周期）。
        //
        // 为什么需要它：`Pawn_DrawTracker.OffsetForcedByJob()` 读 `pawn.jobs.curDriver`，
        // 镜像端没有 driver（硬线：不 StartJob）⇒ 恒为 zero。而这个偏移只有这样三个 driver 覆写：
        //   Dance / LayDownAwake / PlayWalking（全库 grep "override Vector3 ForcedBodyOffset" 的全部结果）。
        // 三者都是 `(jobDefName, TicksGame, 变体) → 纯函数`，所以镜像端用同一个公式自己算即可 ——
        // 逐帧平滑、零额外字节、不用升 90 号包 schema。完整取证与取舍见
        // VisualHooks.Patch_VisualForcedBodyOffset 的注释。
        //
        // **明确不是**这两个用户报缺陷的原因：`JobDriver_Ingest`（吃饭）和
        // `JobDriver_MeleeAttack`（挥拳）都没有覆写 ForcedBodyOffset。
        // =====================================================================================
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, string> _mirrorJob =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, string>();

        private static long _forcedOffsetPawns;    // 曾经进过"有躯体偏移"job 的人数（去重后）
        private static long _forcedOffsetHits;     // 真的算出非零偏移的 DrawPos 次数（每帧每人几次，正常）
        private static long _ingestSentCount;      // 发出去的"咀嚼特效"事件数（每吃一顿 +1）
        private static long _meleeApplied;         // 近战 notify 落地次数
        private static long _meleeFallback;        // 目标解析不出来、用朝向兜底的次数
        private static string _lastOffsetJob = "";
        private static Vector3 _lastOffsetValue;

        /// <summary>
        /// 验收用的一行数（**不看游戏画面**就能判断修没修上）：
        ///   · `forcedOffsetPawns` / `forcedOffsetHits` 不为 0  ⇒ 跳舞/躺床清醒/抱娃玩的躯体偏移在算；
        ///   · `ingestEffect` 不为 0                      ⇒ 有人开饭了，咀嚼特效事件已发出；
        ///   · `melee` / `meleeFallback`                  ⇒ 挥拳 notify 落地（fallback 多说明目标常常解析不到）；
        ///   · `offset=(…) job=…`                          ⇒ 最近一次算出来的偏移量（跳舞时应在 ±0.09/0.2 内摆动）。
        ///   · `flightSamples/flightHits/flightF=…`        ⇒ 飞行高度因子在走（起飞/悬停/降落时才动）。
        /// 只在有镜像活动时才由 VisualHooks 打出来，单机一个字节都不打。
        /// </summary>
        internal static string FixStats()
        {
            return "forcedOffsetPawns=" + _forcedOffsetPawns +
                   " forcedOffsetHits=" + _forcedOffsetHits +
                   " ingestEffect=" + _ingestSentCount +
                   " melee=" + _meleeApplied + "/fallback=" + _meleeFallback +
                   " offset=" + _lastOffsetValue.x.ToString("F3") + "," + _lastOffsetValue.z.ToString("F3") +
                   " job=" + (_lastOffsetJob.Length == 0 ? "-" : _lastOffsetJob) +
                   " drawPosCalls=" + MirrorStream.DrawPosCalls +
                   " flightSamples=" + _flightSamples + "/hits=" + _flightHits +
                   " flightF=" + _lastFlightFactor.ToString("F3") +
                   " | " + MirrorCarryPaint.Stats();
        }

        internal static bool FixStatsNonZero()
        {
            return _forcedOffsetPawns > 0 || _ingestSentCount > 0 || _meleeApplied > 0 || _meleeFallback > 0 ||
                   _flightSamples > 0 || MirrorCarryPaint.Any();
        }

        /// <summary>`VisualHooks` 发出"咀嚼特效要维持 N tick"之后记一笔（验收行用）。</summary>
        internal static void NoteIngestEffectSent()
        {
            _ingestSentCount++;
        }


        /// <summary>90 号包把"这个人现在在跑什么 job"落地时顺手告诉这里（空串 = 闲着）。</summary>
        internal static void NoteMirrorJob(Pawn p, string jobDefName)
        {
            if (p == null)
            {
                return;
            }
            try
            {
                string v = jobDefName ?? "";
                string old;
                if (_mirrorJob.TryGetValue(p, out old) && old == v)
                {
                    return;
                }
                _mirrorJob.Remove(p);
                _mirrorJob.Add(p, v);
                if (v.Length != 0)
                {
                    _forcedOffsetPawns++;
                }
            }
            catch
            {
            }
        }

        private static string MirrorJobOf(Pawn p)
        {
            string v;
            return _mirrorJob.TryGetValue(p, out v) ? v : null;
        }

        /// <summary>
        /// `Pawn_DrawTracker.OffsetForcedByJob()` 在镜像端的等价物：逐字复刻三个覆写者的公式。
        /// 只读 TicksGame / 床 / carryTracker，一个世界状态都不写。
        ///
        /// 相位说明（必须写明，别当成 bug）：原版 Dance 用 `AgeTicks = TicksGame - startTick`
        /// （`JobDriver.startTick`，protected，起活那刻的 TicksGame），镜像端拿不到 startTick；
        /// 这里直接用 `TicksGame`，等于整体差一个常量相位。**看不出来** —— 它是一条 8 rad/s
        /// 的正弦摆动，换个相位只是"在摆动的另一点"，幅度和频率逐字相同。
        /// 同样地，原版 `jumping` 是起活时 `Rand.Bool` 再来回翻，这里按 `(TicksGame/240)&1`
        /// 定成 240 tick 一个来回 —— 周期一样（原版也是 240 tick 翻一次，见
        /// RimWorld/JobDriver_Dance.cs:44-49 `AgeTicks % moveChangeInterval == 0`），
        /// 只是"先跳还是先摆"是猜的。`jumping` 为假时原版每 120 tick 随机转一次向 ——
        /// 那个朝向走 90 号/60 号的朝向流，镜像端拿到的就是图主的真实朝向，不需要在这里补。
        /// </summary>
        internal static Vector3 MirrorForcedBodyOffset(Pawn p)
        {
            try
            {
                if (p == null || p.Destroyed || !p.Spawned)
                {
                    return Vector3.zero;
                }
                string job = MirrorJobOf(p);
                if (string.IsNullOrEmpty(job))
                {
                    return Vector3.zero;
                }
                int now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                if (now <= 0)
                {
                    return Vector3.zero;
                }
                switch (job)
                {
                    case "Dance":
                        return Track(job, DanceOffset(now));
                    case "LayDownAwake":
                        return Track(job, LayDownAwakeOffset(p));
                    case "PlayWalking":
                        return Track(job, PlayWalkingOffset(p, now));
                    default:
                        return Vector3.zero;
                }
            }
            catch
            {
                return Vector3.zero;
            }
        }

        /// <summary>只记账，不改结果。给验收那行数用（见 FixStats）。</summary>
        private static Vector3 Track(string job, Vector3 v)
        {
            if (v != Vector3.zero)
            {
                _forcedOffsetHits++;
                _lastOffsetJob = job;
                _lastOffsetValue = v;
            }
            return v;
        }

        // =====================================================================================
        // 7c. 飞行高度 —— `Pawn_DrawTracker.FlyingOffset()` / `FlightYOffset()`（DrawPos 的第 5 项）
        //
        // 原版（Verse/Pawn_DrawTracker.cs:83-99）：
        //     private Vector3 FlyingOffset() { if (pawn.flight == null) return Vector3.zero;
        //                                      return new Vector3(0f,0f,0.6f) * pawn.flight.PositionOffsetFactor; }
        //     private float  FlightYOffset() { if (pawn.flight == null) return 0f;
        //                                      return 0.03658537f * pawn.flight.PositionOffsetFactor; }
        // `pawn.flight` 是 `RimWorld.Pawn_FlightTracker`（Verse/Pawn.cs:64）。它的
        // `PositionOffsetFactor`（RimWorld/Pawn_FlightTracker.cs:87-93）是一个 **纯读出** 的 switch：
        //     Flying → 1f；TakingOff → TakeoffCurve(lerpTick/50)；Landing → LandingCurve(lerpTick/50)；其余 0。
        //
        // 镜像端**不建 tracker**（它自己会 `SetAnimation`（:202-222）、`ForceLand`（:224）、
        // 甚至在降落时 `Kill`（:123-131）—— 全是"算"，撞硬线），所以只照抄那一个 0..1 的 float：
        // 90 号人物记录尾部 1 字节（schema=6）→ 这里登记 → 两个 postfix 在
        // `FlyingOffset`/`FlightYOffset` 上把它乘进原版那两个常量。
        //
        // 为什么要斜坡：10 Hz 采样，起飞/降落各 50 tick（0.83 s）。照直用采样值会变成
        // "每 100 ms 跳一格"（起飞中段一次跳 0.6×0.25 = 0.15 格，肉眼可见的台阶）。
        // 这里按"上一个值 → 这一个值、用 100 ms 线性走完"还原，60 fps 下是平滑的。
        // 代价：最多一个采样周期（100 ms）的滞后 —— 起飞 0.83 s 的过程里看不出。
        //
        // 明确不在本段范围：`PawnFlyer`（跳跃背包 / skip / 空投舱）走的**不是**这条路 ——
        // `PawnFlyer.MakeFlyer` 把 pawn `DeSpawn(DestroyMode.WillReplace)`
        // （RimWorld/PawnFlyer.cs:319-322）并塞进自己的 innerContainer，由 `PawnFlyer.DynamicDrawPhaseAt`
        // 按 flyer 自己的 `effectivePos` 画。那时 `pawn.flight` 已经是 null
        // （RimWorld/PawnComponentsUtility.cs:231 在 RemoveComponentsOnDespawned 里置 null），
        // 镜像端也收不到这个 pawn（52 号流报 FlagSpawned=0，MirrorStream 会把它 park 掉），
        // 所以那一条**本来就不缺**，也不需要这里做任何事。
        // =====================================================================================

        /// <summary>斜坡时长：和 90 号的发送节拍（HealthSync.IntervalMs = 100）同粒度。</summary>
        private const int FlightRampMs = 100;

        private sealed class FlightShow
        {
            /// <summary>上一份采样值（斜坡起点）。</summary>
            internal float From;
            /// <summary>这一份采样值（斜坡终点）。</summary>
            internal float To;
            internal long FromMs;
            internal long ToMs;
            /// <summary>最近一次交出去的值 —— 下一份采样到达时就是新的起点。</summary>
            internal float Current;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, FlightShow> _mirrorFlight =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, FlightShow>();

        private static long _flightSamples;      // 收到 factor>0 且**变了**的样本数（起飞/降落每个台阶一次；悬停不变时不涨）
        private static long _flightHits;         // 真的把非零高度喂进 DrawPos 的次数（每帧每人几次）
        private static float _lastFlightFactor;  // 最近一次交出去的因子（验收行用）

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        /// <summary>90 号包把"这个人现在飞多高"（0..255）落地时调这里。**只登记，不碰任何世界状态。**</summary>
        internal static void NoteMirrorFlight(Pawn p, byte factor)
        {
            if (p == null)
            {
                return;
            }
            try
            {
                float f = factor / 255f;
                FlightShow fs;
                if (!_mirrorFlight.TryGetValue(p, out fs))
                {
                    fs = new FlightShow();
                    long now0 = NowMs();
                    fs.From = f;
                    fs.To = f;
                    fs.Current = f;
                    fs.FromMs = now0 - FlightRampMs;
                    fs.ToMs = now0;
                    _mirrorFlight.Add(p, fs);
                }
                else
                {
                    if (Mathf.Abs(f - fs.To) < 0.0005f)
                    {
                        // 没变：不动斜坡。否则每条 100 ms 的重复采样都会把斜坡重置成
                        // "从当前值再走一遍"，结果永远挪不到目标。
                        return;
                    }
                    long now = NowMs();
                    fs.From = fs.Current;
                    fs.FromMs = now;
                    fs.To = f;
                    fs.ToMs = now + FlightRampMs;
                }
                if (f > 0.001f)
                {
                    _flightSamples++;
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// `FlyingOffset`/`FlightYOffset` 在镜像端的那一个乘数（0..1）。取不到就是 0 —— 原版输出逐字不变。
        /// 只读这张表 + 本机时钟，**不 tick、不算、不写**。
        /// </summary>
        internal static float MirrorFlightFactor(Pawn p)
        {
            FlightShow fs;
            if (p == null || !_mirrorFlight.TryGetValue(p, out fs))
            {
                return 0f;
            }
            float v;
            if (fs.ToMs <= fs.FromMs)
            {
                v = fs.To;
            }
            else
            {
                long now = NowMs();
                float t = (float)(now - fs.FromMs) / (float)(fs.ToMs - fs.FromMs);
                if (t < 0f)
                {
                    t = 0f;
                }
                else if (t > 1f)
                {
                    t = 1f;
                }
                v = fs.From + (fs.To - fs.From) * t;
            }
            fs.Current = v;
            if (v > 0.001f)
            {
                _flightHits++;
                _lastFlightFactor = v;
            }
            return v;
        }

        /// <summary>逐字照抄 `RimWorld/JobDriver_Dance.cs:12-28`（jumping 的来源见上面的说明）。</summary>
        private static Vector3 DanceOffset(int now)
        {
            float num = Mathf.Sin((float)now / 60f * 8f);
            bool jumping = ((now / 240) & 1) == 0;
            if (jumping)
            {
                float z = Mathf.Max(Mathf.Pow((num + 1f) * 0.5f, 2f) * 0.2f - 0.06f, 0f);
                return new Vector3(0f, 0f, z);
            }
            float num2 = Mathf.Sign(num);
            return new Vector3(EasingFunctions.EaseInOutQuad(Mathf.Abs(num) * 0.6f) * 0.09f * num2, 0f, 0f);
        }

        /// <summary>
        /// 逐字照抄 `RimWorld/JobDriver_LayDownAwake.cs:17-28`。
        /// 原版读 `job.GetTarget(A).Thing`（那张床），镜像端读不到 job，改用"脚下那张床" ——
        /// 躺床时 `pawn.Position` 就落在床格里（90 号流按格子写 Position），等价。
        /// 条件也一样：床在 z 方向 2 格以上才有这半个身位的偏移（单人床没有）。
        /// </summary>
        private static Vector3 LayDownAwakeOffset(Pawn p)
        {
            Map map = p.Map;
            if (map == null)
            {
                return Vector3.zero;
            }
            Building edifice = p.Position.GetEdifice(map);
            Building_Bed bed = edifice as Building_Bed;
            if (bed == null || bed.def == null || bed.def.Size.z <= 1)
            {
                return Vector3.zero;
            }
            return new Vector3(0f, 0f, 0.5f).RotatedBy(bed.Rotation);
        }

        /// <summary>
        /// 逐字照抄 `Verse.AI/JobDriver_PlayWalking.cs:20-40`。
        /// 原版条件 `pawn.IsCarryingPawn(Baby)`（抱的是那个娃）→ 这里退一步用"抱着任何一个 Pawn"：
        /// 能走到这条分支的 job 只有 PlayWalking 本身，所以两者等价。
        /// `pather.Moving` 这一位是**近似**（镜像端的 pather 不推进）：写在这里，别当成已解决。
        /// </summary>
        private static Vector3 PlayWalkingOffset(Pawn p, int now)
        {
            if (p.carryTracker == null || !(p.carryTracker.CarriedThing is Pawn))
            {
                return Vector3.zero;
            }
            float f = (float)now / 60f * 2f;
            if (p.pather != null && p.pather.Moving)
            {
                float f2 = Mathf.Sin(f);
                float num = Mathf.Sign(f2);
                return new Vector3(EasingFunctions.EaseInOutQuad(Mathf.Abs(f2) * 0.6f) * num * 0.12f, 0f, 0f);
            }
            float z = EasingFunctions.EaseInOutQuint(Mathf.Abs(Mathf.Sin(f) * 0.6f)) * 0.12f;
            return new Vector3(0f, 0f, z);
        }

        /// <summary>
        /// `PawnRenderer.RotationForcedByJob()`（private）在镜像端的等价物 —— `DrawPos` 之外**第二个**
        /// 读 `pawn.jobs.curDriver` 的绘制量：
        ///     private Rot4 RotationForcedByJob()
        ///     { if (pawn.jobs?.curDriver != null && pawn.jobs.curDriver.ForcedLayingRotation.IsValid)
        ///           return pawn.jobs.curDriver.ForcedLayingRotation;
        ///       return Rot4.Invalid; }
        /// 全库只有 `JobDriver_LayDownAwake` 覆写 `ForcedLayingRotation`
        /// （RimWorld/JobDriver_LayDownAwake.cs:11：`job.GetTarget(A).Thing?.Rotation
        ///   .Rotated(RotationDirection.Clockwise)`），它被 `PawnRenderer.LayingFacing()`
        /// 用来决定"躺着的人朝哪边"。镜像端没有 driver ⇒ 掉回 `thingIDNumber % 4` 的哈希兜底
        /// ⇒ 躺在床上清醒的人和图主朝的方向对不上。
        /// 同样的"查表还原"：jobDefName 已知，床就在他脚下那一格。
        /// </summary>
        internal static bool MirrorForcedLayingRotation(Pawn p, out Rot4 rot)
        {
            rot = Rot4.Invalid;
            try
            {
                if (p == null || p.Destroyed || !p.Spawned || p.Map == null)
                {
                    return false;
                }
                if (MirrorJobOf(p) != "LayDownAwake")
                {
                    return false;
                }
                Building_Bed bed = p.Position.GetEdifice(p.Map) as Building_Bed;
                if (bed == null)
                {
                    return false;
                }
                rot = bed.Rotation.Rotated(RotationDirection.Clockwise);
                return rot.IsValid;
            }
            catch
            {
                return false;
            }
        }

        // ---- 7c. 受击/近战的躯体抖动（JitterHandler）的兜底写法 --------------------------------
        //
        // `JitterHandler`（Verse/JitterHandler.cs）本身是 public，`AddOffset(float,float)` 也是
        // public；**只有** `Pawn_DrawTracker.jitterer` 这个字段是 private。所以这里只反射一层。
        // 正常情况下不走到这里：`Notify_DamageApplied` / `Notify_DamageDeflected` /
        // `Notify_MeleeAttackOn` 三条 notify 都已经在 91 号上收发，直接调原版方法最忠实。
        // 唯一的例外是"近战目标解析不出来"（见 BuildNotify 里 NotifyMeleeAttackOn 那段）。
        private static FieldInfo _jitterField;
        private static bool _jitterTried;

        internal static void AddMirrorJitter(Pawn p, float dist, float angle)
        {
            if (p == null || p.Drawer == null)
            {
                return;
            }
            if (!_jitterTried)
            {
                _jitterTried = true;
                try
                {
                    _jitterField = typeof(Verse.Pawn_DrawTracker).GetField("jitterer",
                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                }
                catch (Exception e)
                {
                    _jitterField = null;
                    RimLog.Warning(Prefix + " visual rebuild: reflect Pawn_DrawTracker.jitterer failed: " + e.Message);
                }
                if (_jitterField == null)
                {
                    RimLog.Warning(Prefix + " visual rebuild: Pawn_DrawTracker.jitterer NOT FOUND —" +
                                   " 目标解析不出来时近战前冲补不上（正常路径不受影响）");
                }
            }
            if (_jitterField == null)
            {
                return;
            }
            try
            {
                JitterHandler jh = _jitterField.GetValue(p.Drawer) as JitterHandler;
                if (jh != null)
                {
                    jh.AddOffset(dist, angle);
                }
            }
            catch
            {
            }
        }

        // =====================================================================================
        // 8. 人物动作（6 个 Notify_*）
        // =====================================================================================
        private static void BuildNotify(Map map, string[] table, BinaryReader r)
        {
            byte notifyKind = r.ReadByte();
            int pawnId = r.ReadInt32();
            Pawn pawn = ResolveThing(map, pawnId) as Pawn;
            if (pawn == null || pawn.Destroyed || pawn.Drawer == null)
            {
                // 参数还得读掉，否则后面的事件全错位 —— 所以按 kind 读完再退化。
                NoteDegradedTarget();
            }

            switch (notifyKind)
            {
                case VisualEvent.NotifySpawned:
                    if (pawn != null && pawn.Drawer != null)
                    {
                        pawn.Drawer.Notify_Spawned();
                    }
                    break;
                case VisualEvent.NotifyWarmingCastAlongLine:
                {
                    IntVec3 src = VisualEvent.ReadCell(r);
                    IntVec3 dst = VisualEvent.ReadCell(r);
                    IntVec3 pos = VisualEvent.ReadCell(r);
                    if (pawn != null && pawn.Drawer != null)
                    {
                        pawn.Drawer.Notify_WarmingCastAlongLine(new ShootLine(src, dst), pos);
                    }
                    break;
                }
                case VisualEvent.NotifyDamageApplied:
                case VisualEvent.NotifyDamageDeflected:
                {
                    string ddName = VisualEvent.TableAt(table, r.ReadByte());
                    float amount = r.ReadSingle();
                    float armorPen = r.ReadSingle();
                    float angle = r.ReadSingle();
                    int instigatorId = r.ReadInt32();
                    DamageDef dd = ddName != null ? DefDatabase<DamageDef>.GetNamedSilentFail(ddName) : null;
                    if (dd == null || pawn == null || pawn.Drawer == null)
                    {
                        break;
                    }
                    Thing instigator = instigatorId != 0 ? ResolveThing(map, instigatorId) : null;
                    DamageInfo dinfo = new DamageInfo(dd, amount, armorPen, angle, instigator,
                                                      null, null, DamageInfo.SourceCategory.ThingOrUnknown,
                                                      null, false, false, QualityCategory.Normal, false, false);
                    if (notifyKind == VisualEvent.NotifyDamageApplied)
                    {
                        pawn.Drawer.Notify_DamageApplied(dinfo);
                    }
                    else
                    {
                        pawn.Drawer.Notify_DamageDeflected(dinfo);
                    }
                    break;
                }
                case VisualEvent.NotifyMeleeAttackOn:
                {
                    int targetId = r.ReadInt32();
                    if (pawn != null && pawn.Drawer != null)
                    {
                        Thing target = targetId != 0 ? ResolveThing(map, targetId) : null;
                        if (target == null)
                        {
                            // `Pawn_DrawTracker.Notify_MeleeAttackOn`（Verse/Pawn_DrawTracker.cs:128-138）
                            // **裸解引用 Target**，没有 null 判断：
                            //     if (Target.Position != pawn.Position) jitterer.AddOffset(0.5f, …);
                            // 传 null 进来会 NRE，整条事件被 ReadEvent 的 catch 吞成一行 warning，
                            // 结果就是"镜像端这个人这一拳没有前冲"。用户 2026-12-08 报的正是这个症状。
                            // 目标解析不出来（对面那个人还没在镜像图上落地 / 已销毁）时，用**朝向**兜底：
                            // 图主那边 `Verb_MeleeAttack`（RimWorld/Verb_MeleeAttack.cs:100-103）打完
                            // 就把朝向转过去了，而镜像端的朝向是流里那一份，方向是可靠的。
                            NoteDegradedTarget();
                            _meleeFallback++;
                            AddMirrorJitter(pawn, 0.35f, pawn.Rotation.AsAngle);
                        }
                        else
                        {
                            _meleeApplied++;
                            pawn.Drawer.Notify_MeleeAttackOn(target);
                        }
                    }
                    break;
                }
                case VisualEvent.NotifyDebugAffected:
                    if (pawn != null && pawn.Drawer != null)
                    {
                        pawn.Drawer.Notify_DebugAffected();
                    }
                    break;
                default:
                    WarnThrottled("notify" + notifyKind, Prefix + " visual rebuild: unknown notify kind " + notifyKind);
                    break;
            }
            _notifies++;
        }

        // =====================================================================================
        // 9. 人物身上的状态 effecter（维持表续租）
        // =====================================================================================
        private sealed class StatusSlot
        {
            internal Effecter Effecter;
            internal int LeaseUntil;
        }

        private static readonly Dictionary<string, StatusSlot> _statusEffecters =
            new Dictionary<string, StatusSlot>(StringComparer.Ordinal);

        /// <summary>"两端 tick 基准不同"这条只解释一次，别每次挂特效都刷。</summary>
        private static bool _statusClockSkewLogged;

        // 接收端计数（"这条通道在镜像端真的落地了"的证据）。`LogStats()` 里那个 status=N 是死代码
        // （全项目没有调用点），所以这几个数由 VisualHooks 的 10 秒行一起打出来。
        private static long _statusRetracted;    // 收到 count=0 → 收摊的次数
        private static long _statusLeaseEnded;   // 租约到期自己收摊的次数

        /// <summary>接收端一行数：`built` 只增（新挂过多少份），`active` 是此刻挂着的份数。</summary>
        internal static string StatusChannelStats()
        {
            return "built=" + _statusBuilt + " active=" + _statusEffecters.Count +
                   " retract=" + _statusRetracted + " leaseEnd=" + _statusLeaseEnded;
        }

        /// <summary>接收端有没有发生过任何事（决定那行统计要不要打）。</summary>
        internal static bool StatusChannelAny()
        {
            return _statusBuilt > 0 || _statusRetracted > 0 || _statusLeaseEnded > 0;
        }

        private static void BuildStatusEffecters(Map map, string[] table, BinaryReader r)
        {
            int pawnId = r.ReadInt32();
            int count = r.ReadByte();
            if (count == 0)
            {
                // 图主说这个人身上没了：明确收摊。
                RetractStatusEffecters(map, pawnId);
                return;
            }
            Pawn pawn = ResolveThing(map, pawnId) as Pawn;
            int now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            int maintain = VisualEvent.SustainerAnnounceTicks * 4;
            int tile = VisualEvent.TileOf(map);
            for (int i = 0; i < count; i++)
            {
                string defName = VisualEvent.TableAt(table, r.ReadByte());
                int since = r.ReadInt32();
                if (defName == null)
                {
                    continue;
                }
                string key = tile + "|" + pawnId + "|" + defName;
                StatusSlot slot;
                if (_statusEffecters.TryGetValue(key, out slot))
                {
                    slot.LeaseUntil = now + maintain;
                    continue;
                }
                if (pawn == null || pawn.Destroyed || pawn.Map != map)
                {
                    NoteDegradedTarget();
                    continue;
                }
                EffecterDef def = DefDatabase<EffecterDef>.GetNamedSilentFail(defName);
                if (def == null)
                {
                    continue;
                }
                // `since` 现在是图主那边 `LiveEffecter.lastMaintainTick`
                // （Verse/PawnStatusEffecters.cs:33-36 Maintain() 每 tick 写的 TicksGame），
                // 语义是"这个特效此刻还在"的时间戳，不是"什么时候开始挂的"。
                // 因此现在正确的读法是 elapsed ≈ 0（刚续期过）→ ticksLeft ≈ def.maintainTicks，
                // 等价于"按原版的维持时长重新挂一份"。
                //
                // 但它是**图主的** TicksGame，和本端 TicksGame 不在同一个基准上（观看端可能是
                // 第 30 万 tick 才进图，图主已经第 90 万 tick）。所以这里必须夹一下：
                // 只有 `since > 0 && now >= since`（同一个基准、且不是未来）才算 elapsed，
                // 否则按 0 处理。不夹的话 now-since 会是负几万，ticksLeft 变成天文数字，
                // 这条 effecter 就永远不结束（租约是靠 LeaseUntil 收的，但 maintainTicks 那条
                // 维持记录会一直留在 map.effecterMaintainer 里）。
                int elapsed = (since > 0 && now >= since) ? now - since : 0;
                if (since > 0 && now < since && !_statusClockSkewLogged)
                {
                    _statusClockSkewLogged = true;
                    RimLog.Message(Prefix + " visual rebuild: status effecter 的 since(" + since +
                                   ") 大于本端 tick(" + now + ") — 两端 tick 基准不同，按 elapsed=0 处理" +
                                   "（这不影响可见结果，只是不再按它扣减维持时长）");
                }
                int ticksLeft = def.maintainTicks > 0 ? def.maintainTicks - elapsed : maintain;
                if (ticksLeft <= 0)
                {
                    continue;
                }
                Effecter eff = def.Spawn();
                if (eff == null)
                {
                    continue;
                }
                TargetInfo t = new TargetInfo(pawn);
                eff.Trigger(t, t, -1);
                if (map.effecterMaintainer != null)
                {
                    map.effecterMaintainer.AddEffecterToMaintain(eff, pawn, ticksLeft);
                }
                StatusSlot fresh = new StatusSlot();
                fresh.Effecter = eff;
                fresh.LeaseUntil = now + maintain;
                _statusEffecters[key] = fresh;
                _statusBuilt++;
            }
        }

        /// <summary>图主说"这个人身上已经没有了"：把本端这一批收摊（type 9 的 count=0）。</summary>
        internal static void RetractStatusEffecters(Map map, int pawnId)
        {
            string prefix = VisualEvent.TileOf(map) + "|" + pawnId + "|";
            List<string> dead = null;
            foreach (KeyValuePair<string, StatusSlot> kv in _statusEffecters)
            {
                if (!kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }
                if (dead == null)
                {
                    dead = new List<string>();
                }
                dead.Add(kv.Key);
                try
                {
                    if (kv.Value.Effecter != null)
                    {
                        kv.Value.Effecter.ForceEnd();
                    }
                }
                catch
                {
                }
            }
            if (dead == null)
            {
                return;
            }
            for (int i = 0; i < dead.Count; i++)
            {
                _statusEffecters.Remove(dead[i]);
            }
            _statusRetracted += dead.Count;
        }

        /// <summary>状态 effecter 的租约：图主不再报了（人死了/图撤了）就自己收摊。</summary>
        internal static void TickStatusLeases()
        {
            if (_statusEffecters.Count == 0)
            {
                return;
            }
            int now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
            List<string> dead = null;
            foreach (KeyValuePair<string, StatusSlot> kv in _statusEffecters)
            {
                if (now < kv.Value.LeaseUntil)
                {
                    continue;
                }
                if (dead == null)
                {
                    dead = new List<string>();
                }
                dead.Add(kv.Key);
                try
                {
                    if (kv.Value.Effecter != null)
                    {
                        kv.Value.Effecter.ForceEnd();
                    }
                }
                catch
                {
                }
            }
            if (dead == null)
            {
                return;
            }
            for (int i = 0; i < dead.Count; i++)
            {
                _statusEffecters.Remove(dead[i]);
            }
            _statusLeaseEnded += dead.Count;
        }

        /// <summary>图被撤掉时把这张图上的租约全收掉（换图/换局不该留着上一张图的音）。</summary>
        internal static void DropMap(Map map)
        {
            if (map == null)
            {
                return;
            }
            MirrorProjectiles.DropMap(map);
            int tile = VisualEvent.TileOf(map);
            List<string> dead = null;
            foreach (KeyValuePair<string, SustainerSlot> kv in _sustainers)
            {
                if (kv.Value.Tile != tile)
                {
                    continue;
                }
                if (dead == null)
                {
                    dead = new List<string>();
                }
                dead.Add(kv.Key);
                TryEnd(kv.Value);
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    _sustainers.Remove(dead[i]);
                }
            }
        }

        // =====================================================================================
        // 第 8 节：主手武器 + 手里拿的那件东西（图主采集 → 90 号包 → 镜像端只画）
        //
        // ---- 为什么必须同步（反编译取证，1.7 / PackageId Krafs.Rimworld.Ref 1.7.5028）-------
        // 1) 武器。`Verse/PawnRenderUtility.cs:212-251 DrawEquipmentAndApparelExtras`：
        //      214  if (pawn.equipment?.Primary != null)
        //      216      Job curJob = pawn.CurJob;
        //      217      if (curJob != null && curJob.def?.neverShowWeapon == false)     ← 第一道门
        //      220          float factor = pawn.ageTracker.CurLifeStage.equipmentDrawDistanceFactor;
        //      222          if (!flags.HasFlag(NeverAimWeapon) && stance_Busy != null
        //                      && !stance_Busy.neverAimWeapon && stance_Busy.focusTarg.IsValid)
        //      234              drawPos += new Vector3(0,0,0.4f + def.equippedDistanceOffset)
        //                                    .RotatedBy(num) * factor;
        //      235              DrawEquipmentAiming(pawn.equipment.Primary, drawPos, num);
        //      237          else if (CarryWeaponOpenly(pawn))                             ← 见 258-286
        //      239              DrawCarriedWeapon(pawn.equipment.Primary, drawPos, facing, factor);
        //    镜像端：没有 CurJob（硬线：不 StartJob）、没有 Stance_Busy（stances 不 tick）、
        //    而且镜像 pawn 的 equipment 本身是空的（`Net/PawnDetail.cs:50` 是同一件事的另一面）。
        //    三道门一起挡死 ⇒ 一个像素都画不出来。这就是用户报的"手上有枪却看不见"。
        //    ★ 2026-12-09：`equipment` **不再是空的**了 —— `PawnStatePacket.MirrorGear` 会给自己人挂一把
        //      真装备（那是为了让原版那排按钮长出来，不是为了让原版画）。第一道门 `curJob != null`
        //      仍然挡着（镜像 pawn 的 curJob 恒为 null），所以原版依旧不会自己画，这一节的补画路线
        //      仍然是**唯一**的绘制方。两边都不许画：判重落在 `VanillaDrawsWeaponItself`（已按 214-241
        //      逐字复刻）。
        // 2) 手里拿的东西。`Verse/PawnRenderNodeWorker_Carried.cs:33-43 PostDraw`：
        //      36  if (parms.pawn.carryTracker?.CarriedThing != null)
        //      38      PawnRenderUtility.DrawCarriedThing(parms.pawn, vector,
        //                                              parms.pawn.carryTracker.CarriedThing);
        //      42  else PawnRenderUtility.DrawEquipmentAndApparelExtras(parms.pawn, vector, ...);
        //    ⚠ 更正上一轮的一条说法：`PawnDrawParms.carriedThing` 在**正式绘制路径上从来没人写**
        //      —— 全库唯一赋值点是 `RimWorld/Dialog_DebugRenderTree.cs:108`（调试窗口）。
        //      正式路径读的是 `parms.pawn.carryTracker.CarriedThing`。所以镜像端（carryTracker 空）
        //      走 42 行那条 else，手里什么都没有，而且**连武器一起不画**（同一个 else 分支）。
        // 3) 吃饭时"往嘴边/桌上移"的偏移。`Verse/PawnRenderUtility.cs:159-165
        //    CalculateCarriedDrawPos` 第一句是：
        //      162  if (pawn.CurJob != null && pawn.jobs.curDriver
        //                                    .ModifyCarriedThingDrawPos(ref pos, ref flip)) return;
        //    两个覆写者（`RimWorld/JobDriver_Ingest.cs:238-262`、
        //    `RimWorld/JobDriver_SocialRelax.cs:79-83`）都只是把
        //    `ModifyCarriedThingDrawPosWorker(ref pos, ref flip, placeCell, pawn)` 转出去，而这个
        //    worker 只有两条 return true 的路：
        //      · 桌子：placeCell 相邻 + `HasEatSurface` + `ingestHoldUsesTable`
        //              → `drawPos = (placeCell.x+0.5, y, placeCell.z+0.5)`（绝对格子中心，和人的位置无关）
        //      · 嘴边：`def.ingestible.ingestHoldOffsetStanding.Pick(pawn.Rotation)`
        //              → `drawPos += holdOffset.offset; flip = holdOffset.flip`
        //    镜像端没有 curDriver ⇒ 这一段永远不执行 ⇒ 饭永远挂在身体中心。
        //
        // ---- aimAngle：为什么同步而不用朝向顶替（两条都评估过）-----------------------------
        // 原版那个角度（224-233）是
        //     num = (focusTarg 世界坐标 − pawn.DrawPos).AngleFlat();
        //     if (CurrentEffectiveVerb?.AimAngleOverride 有值) num = 那个值;
        // 它既不是朝向也不是 job 目标：朝向只有 4 个值，而瞄准角是连续的。
        //   · 方案 B（拿朝向顶替）：0 字节，但**朝南站着、朝东北开枪的人枪口朝下**；
        //     而且 `DrawCarriedWeapon` 那两档（143°/217°）本来就是"持握"姿势，
        //     拿它当瞄准角等于把 8 向瞄准全压成 4 向。
        //   · 方案 A（同步 1 字节）：0..255 → 0..360°，分辨率 1.41°。
        // 选 A。发送端取的就是上面那两行**原版公式本身**（不是 job 目标格、不是朝向），
        // 因为它依赖 `Stance_Busy.focusTarg` / `stance.neverAimWeapon` / `Verb.AimAngleOverride`
        // 三样镜像端根本没有的东西；用 `job.targetA` 顶替会在"站桩待命时仍然端着枪"、
        // "近战 verb 的 neverAimWeapon" 两处跑偏。
        // 接收端按 1800°/s 线性平滑（见 SmoothAim），10 Hz 不会看起来像 10 Hz。
        // 代价写明：10 Hz 一档 ⇒ 极限情况（目标 90° 急转）最多 ~50 ms 才追上，肉眼是一点点甩。
        //
        // ---- 硬约束：那个"纯绘制用的临时对象"怎么保证不进地图 -----------------------------
        // `ThingMaker.MakeThing` 只做 5 件事（`Verse/ThingMaker.cs:8-31`）：
        //   Activator.CreateInstance(thingClass) → thing.def = def → SetStuffDirect(stuff)
        //   → PostMake()（发号/补 comp） → PostPostMake()。**它不 Spawn**。
        // 一个 Thing 进地图只有三条路：`GenSpawn.Spawn`（→ SpawnSetup → listerThings.Add /
        // thingGrid.Register / spawnedThings.TryAdd）、`ThingOwner.TryAdd`（→ holdingOwner）、
        // `SpawnSetup` 本身。本文件对这三点**一次都不调**（可 grep 复核：
        // `MirrorCarryPaint` 里 0 次 `Spawn(`、0 次 `TryAdd`、0 次 `SpawnSetup`、
        // 0 次 `thingGrid`、0 次 `listerThings`）。于是它 `Spawned == false`、`Map == null`、
        // `holdingOwner == null`，三个注册表都进不去；它也不在任何 TickList 上（没 Spawn 就没有
        // tick 登记），所以不会被 tick、不会掉耐久、不会腐坏。
        // 生命周期只有一份持有者：本节的 `DrawThings`（按 defName 缓存，全体共用）。
        // 唯一销毁点是 `Reset()` / 换 def 时的 `Discard()`，走 `Thing.Destroy(DestroyMode.Vanish)`
        // （非 Spawned 的 Destroy 会跳过 DeSpawn，只把 mapIndexOrState 置 -2，
        // 见 `Verse/Thing.cs:1043-1070`）。`def.destroyable == false` 的 def 不 Destroy，
        // 只丢引用交给 GC（Destroy 那种 def 会刷一条 Log.Error，见 Thing.cs:1045-1049）。
        // 共用一份的合法性：`Graphic.Draw` / `MatSingleFor` / `DrawEquipmentAiming` /
        // `DrawEquipmentAiming` 内部的 `EquipmentUtility.Recoil` 全部只读这个对象，
        // 一帧里被 20 个人各画一次不会互相干扰（唯一被写的 `Rotation` 是同一个
        // "近似值"——同一帧里朝不同方向的人会互相覆盖，所以下面每次画之前都重写一遍）。
        // =====================================================================================

        /// <summary>武器姿态：原版会走 `DrawEquipmentAiming`（瞄准）。</summary>
        internal const byte WeaponFlagAiming = 1;

        /// <summary>武器姿态：原版会走 `DrawCarriedWeapon`（端着/挂着）。</summary>
        internal const byte WeaponFlagCarried = 2;

        /// <summary>手里有东西。</summary>
        internal const byte CarryFlagHas = 1;

        /// <summary>原版 `curDriver.ModifyCarriedThingDrawPos` 返回了 true（它自己接管了位置）。</summary>
        internal const byte CarryFlagPosed = 2;

        /// <summary>`CarryFlagPosed` 里的"放到桌面那一格"那条路，此时 CarryCellX/Z 有效。</summary>
        internal const byte CarryFlagOnSurface = 4;

        /// <summary>原版算出来的 flip。</summary>
        internal const byte CarryFlagFlip = 8;

        /// <summary>
        /// 一个人"主手拿什么、手里拎什么"。90 号包每个人记录尾部 11 字节：
        /// WeaponFlags1 + WeaponDef1 + WeaponStuff1 + Aim1 + CarryFlags1 + CarryDef1 +
        /// CarryStuff1 + CarryCellX2 + CarryCellZ2。
        /// 采集侧（VisualHooks.CollectCarryDraw）和绘制侧（MirrorCarryPaint）共用这一个类型。
        /// </summary>
        internal sealed class CarryDrawState
        {
            public string WeaponDef = "";
            public string WeaponStuff = "";
            public byte WeaponFlags;
            public byte AimByte;
            public string CarryDef = "";
            public string CarryStuff = "";
            public byte CarryFlags;
            public short CarryCellX;
            public short CarryCellZ;

            public void Clear()
            {
                WeaponDef = "";
                WeaponStuff = "";
                WeaponFlags = 0;
                AimByte = 0;
                CarryDef = "";
                CarryStuff = "";
                CarryFlags = 0;
                CarryCellX = 0;
                CarryCellZ = 0;
            }
        }

        /// <summary>
        /// 按人号/原始编号对不上的地方不用管：键是镜像端自己的 Pawn 对象，弱键表，
        /// pawn 被销毁就自动没（和上面 `_mirrorJob` 同一个理由、同一个写法）。
        /// </summary>
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, CarryDrawState>
            _carry = new System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, CarryDrawState>();

        /// <summary>90 号包落地口：只登记"图主说这个人手上是什么"，一个世界状态都不写。</summary>
        internal static void NoteCarryDraw(Pawn p, string weaponDef, string weaponStuff, byte weaponFlags,
                                           byte aimByte, string carryDef, string carryStuff, byte carryFlags,
                                           short cellX, short cellZ)
        {
            if (p == null || p.Destroyed)
            {
                return;
            }
            try
            {
                CarryDrawState st = _carry.GetOrCreateValue(p);
                st.WeaponDef = weaponDef ?? "";
                st.WeaponStuff = weaponStuff ?? "";
                st.WeaponFlags = weaponFlags;
                st.AimByte = aimByte;
                st.CarryDef = carryDef ?? "";
                st.CarryStuff = carryStuff ?? "";
                st.CarryFlags = carryFlags;
                st.CarryCellX = cellX;
                st.CarryCellZ = cellZ;
            }
            catch
            {
            }
        }

        private static CarryDrawState CarryStateOf(Pawn p)
        {
            CarryDrawState st;
            return p != null && _carry.TryGetValue(p, out st) ? st : null;
        }

        // =====================================================================================
        // 9. 射击弹丸（91 号 subtype 10，v3）
        //
        // ---- 硬约束：**绝不能调 `Projectile.Tick` / `TickInterval`** --------------------------
        // `Verse.Projectile.TickInterval`（Verse/Projectile.cs:238-269）里除了位移，还做：
        //     CheckForFreeInterceptBetween（扫 `ThingRequestGroup.ProjectileInterceptor`、
        //     吃 `Rand.Chance` 判命中）→ `Impact(thing)`（`GenClamor`、落地 effecter、
        //     `Projectile_Explosive.Explode` 的 `GenExplosion` 伤害/火焰/生成物、`Destroy()`）。
        // 镜像图上跑一次 = 凭空造成伤害/爆炸 + 吃掉本端随机流。所以这里**一发都不 tick**。
        //
        // ---- 那怎么"只画" ---------------------------------------------------------------
        // 反编译把绘制链分成两半：
        //   「状态」= 5 个 protected 字段 origin / destination / ticksToImpact / lifetime / landed
        //             （Verse/Projectile.cs:14-46）
        //   「派生」= 纯函数：ExactPosition(:99-106) ← DistanceCoveredFraction(:108) ← ticksToImpact；
        //             ExactRotation(:112) ← destination − origin；
        //             DrawPos(:116) => ExactPosition；
        //             DrawAt(:424-447) ← ArcHeightFactor × GenMath.InverseParabola(DistanceCoveredFractionArc)、
        //                                def.projectile.shadowSize / spinRate / useGraphicClass / DrawMat
        //                                （`useGraphicClass` 走 `Graphic.Draw`，否则
        //                                 `Graphics.DrawMesh(MeshPool.GridPlane(def.graphicData.drawSize), …, DrawMat)`）。
        // 所以镜像端**只维护那几个状态字段**（每帧按本地 tick 算出来写进去），然后调原版
        // `Thing.DrawNowAt` → `DrawAt`。**不 Spawn**（`GenSpawn.Spawn` 一次都不调），因此：
        //   · 不进 `map.listerThings` / `thingGrid` / `dynamicDrawManager` → 不参与选择、不参与交互；
        //   · 不进 `map.spawnedThings` / TickList → 没有任何人会 tick 它；
        //   · 不进存档（没 Spawned、不在任何 ThingOwner 里，Scribe 扫不到它）；
        //   · **命中结算 / 爆炸 / 伤害 / 火焰**：一条都不存在（那些全在 TickInterval / Impact 里）。
        // 唯一的"原版调用"是 `DrawNowAt`（纯绘制：`Graphic.Draw` / `Graphics.DrawMesh` 只是提交网格）。
        // 它内部会 `Comps_PostDraw()` —— 那是原版每个弹丸每帧本来就会做的事。
        //
        // ---- 一个 defName 只造一个绘制用实例 ------------------------------------------------
        // 实例**共用**：每帧画每一发之前把 5 个字段改成这一发的状态再画（绘制是当帧立即提交的，
        // 不是延迟读，所以共用安全）。于是 `ThingMaker.MakeThing` 的次数 = 弹丸**种类**数（几十），
        // 不是每发子弹一次。
        // ⚠ 已知代价：`ThingMaker.MakeThing` 会给实例发号（`Thing.PostMake → ThingIDMaker.GiveIDTo`，
        //   Projectile 类目的 def.HasThingIDNumber 为 true），本端 `UniqueIDsManager` 会被推进
        //   几十个数（和 MirrorCarryPaint 拿临时 Thing 画武器是同一笔账）。
        //
        // ---- 到哪里算"没" ------------------------------------------------------------------
        // 原版每个 `TickInterval(delta=1)` 做 `lifetime -= 1; ticksToImpact -= 1;`，到 0 就
        // `Impact → Destroy`；`Projectile_Explosive` 且 `explosionDelay > 0` 时先 `landed = true`
        // 在落点停 `explosionDelay` tick 再 `Explode()`。镜像端照抄这条时间轴（**只做算术**）：
        //       elapsed   = 本地 TicksGame − 收到这条事件的时刻
        //       remaining = 发射时的 ticksToImpact − elapsed      （= 原版那个 ticksToImpact）
        //       lifetime  = remaining                              （原版两者同起点、同减法）
        //       landed    = remaining <= 0
        //       消失      = elapsed ≥ ticksToImpact + def.projectile.explosionDelay
        // **锚点是本地时刻**（不是载荷里的 launchHostTick）：两端的 TicksGame 不保证对齐，
        // 用本地时刻至少"从收到那一刻开始飞满全程"，位置差一个单程延迟（≈ 一个包的时间）。
        //
        // ---- 提前消失（v4 补上）--------------------------------------------------------------
        // 上面那条时间轴只覆盖"飞到目的地"。原版 `Projectile.TickInterval` 里还有三条会当场
        // `Impact`/`Destroy` 的路：`CheckForFreeInterceptBetween/CheckForFreeIntercept` 撞墙/撞人/撞护盾、
        // `!ExactPosition.InBounds(Map)` 出界、（v4 起）被别的东西 `Destroy`。
        // 图主现在会为这些发 **subtype 11（KindProjectileEnd，带 `seq`）**，收端 `MirrorProjectiles.End`
        // 按号立刻摘掉（详见 `End` 的注释）。正常到达/落地待爆**不发**（图主那边判 `ticksToImpact > 0`），
        // 所以两条路不打架：早到就早摘，没收到就按本地时间轴到期。
        //
        // ---- 已知偏差（本轮不做，交付里点名，别当已解决）------------------------------------
        //  1) `seq` 是图主**进程内**自增的 `uint`（VisualHooks._projSeq），收端只按"本地 tile + seq"配对：
        //     图主重启后号会从头来，但只要那条 end 是对着"本端还在飞的那一发"，语义仍然正确；
        //     配不上就忽略（幂等）。
        //  2) 绘制顺序：本模块画在 `DynamicDrawManager.DrawDynamicThings` 的 **postfix**，即所有
        //     dynamic thing（人、物品）之后。原版弹丸按 altitude 混在它们中间，所以贴地飞的子弹在
        //     镜像端会盖在人身上（斜射/抛射本来就在最上层，看不出差别）。
        //  3) mod 的 `Projectile` 派生类如果**完全覆写** `Launch` 且一次都不调 `base.Launch`，
        //     采集端抓不到（fail-open：少画这一种弹丸）。
        //  4) mod 派生类在 `base.Launch` **之后**又改 origin/destination：我们抓到的是改之前的值。
        //  5) mod 派生类如果**覆写 `Destroy` 且一次都不调 base**、又不在 `TickInterval` 里消失，
        //     那条提前消失抓不到（收端按 ticksToImpact 飞完）。两条钩子的覆盖范围见 VisualHooks 7b/7c。
        // =====================================================================================

        private static void BuildProjectile(Map map, string[] table, BinaryReader r)
        {
            string defName = VisualEvent.TableAt(table, r.ReadByte());
            uint seq = r.ReadUInt32();
            float ox = r.ReadSingle();
            float oy = r.ReadSingle();
            float oz = r.ReadSingle();
            float dx = r.ReadSingle();
            float dz = r.ReadSingle();
            int ticksToImpact = r.ReadInt32();
            int launchHostTick = r.ReadInt32();
            // destination.y 没发（恒为 0，理由见 VisualEvent.WriteProjectile 上面那段）。
            MirrorProjectiles.Build(map, defName, seq, new Vector3(ox, oy, oz), new Vector3(dx, 0f, dz),
                                    ticksToImpact, launchHostTick);
            _projectilesBuilt++;
        }

        /// <summary>
        /// subtype 11（v4）：这一发**提前消失**了（被墙/人/护盾拦下、出界、或被别的什么 Destroy 掉）。
        /// 立刻把它从在飞表里摘掉，不要等 ticksToImpact。
        ///
        /// 配对靠 `seq`（图主发射时分配的那个号）：同一帧打十发也是十个不同的号，不存在"配错发"。
        /// 配不上号（发射被预算丢了、这条 end 重复到达、或者它是 Beam）→ **静默忽略**（幂等）。
        /// </summary>
        private static void BuildProjectileEnd(Map map, string[] table, BinaryReader r)
        {
            uint seq = r.ReadUInt32();
            byte reason = r.ReadByte();
            int endHostTick = r.ReadInt32();
            MirrorProjectiles.End(map, seq, reason, endHostTick);
        }

        /// <summary>第 9 节：镜像端的"只画不算"弹丸表 + 绘制。</summary>
        internal static class MirrorProjectiles
        {
            private const string Prefix = "[PeaceOrWar]";

            /// <summary>一块地最多同时画多少发（图主刷屏时的硬闸；超出的直接丢，计入 saturated）。</summary>
            private const int MaxShotsPerTile = 256;

            /// <summary>一发在飞（或已落地待爆）的弹丸。**只有数据**，不含 Thing。</summary>
            private sealed class Shot
            {
                public string DefName;
                public uint Seq;           // 图主发射时分配的号：subtype 11 靠它配对（同帧多发也不会错配）
                public Vector3 Origin;
                public Vector3 Destination;
                public int TotalTicks;     // 发射那一刻的 ticksToImpact（= lifetime）
                public int StartTick;      // 本端 TicksGame：收到这条事件的时刻
                public int HostTick;       // 图主 TicksGame（纯诊断）
                public int LandedTicks;    // def.projectile.explosionDelay
            }

            /// <summary>地号 → 在飞的弹丸。**不存 Map 引用**（避免把已撤掉的图钉在内存里）。</summary>
            private static readonly Dictionary<int, List<Shot>> ShotsByTile = new Dictionary<int, List<Shot>>(4);

            /// <summary>defName → 那条纯绘制实例（一个种类一个，全图共用）。</summary>
            private static readonly Dictionary<string, Projectile> VisByDef = new Dictionary<string, Projectile>(16);

            /// <summary>造不出来的 defName（没 projectile / 没 graphic / 类型不对）：记住别再每帧试。</summary>
            private static readonly HashSet<string> BadDefs = new HashSet<string>(StringComparer.Ordinal);

            private static long _built;
            private static long _drawn;
            private static long _expired;
            private static long _endedEarly;      // 收到 subtype 11 提前摘掉的
            private static long _endOrphans;      // 收到 subtype 11 但配不上号（幂等吞掉）
            private static long _unknownDef;
            private static long _noGraphic;
            private static long _makeFailed;
            private static long _saturated;
            private static long _drawFailed;

            internal static bool Any()
            {
                return _built > 0 || _drawn > 0;
            }

            internal static string Stats()
            {
                return "drawn=" + _drawn + "/expired=" + _expired +
                       "/endedEarly=" + _endedEarly + "/endOrphan=" + _endOrphans +
                       "/unknownDef=" + _unknownDef +
                       "/noGraphic=" + _noGraphic + "/makeFail=" + _makeFailed +
                       "/saturated=" + _saturated + "/drawFail=" + _drawFailed;
            }

            private static List<Shot> ListFor(int tile, bool create)
            {
                List<Shot> list;
                if (ShotsByTile.TryGetValue(tile, out list))
                {
                    return list;
                }
                if (!create)
                {
                    return null;
                }
                list = new List<Shot>(8);
                ShotsByTile[tile] = list;
                return list;
            }

            // ---- 收到一发（91 号 subtype 10）---------------------------------------------

            internal static void Build(Map map, string defName, uint seq, Vector3 origin, Vector3 destination,
                                      int ticksToImpact, int launchHostTick)
            {
                if (map == null || string.IsNullOrEmpty(defName))
                {
                    return;
                }
                if (BadDefs.Contains(defName))
                {
                    return;
                }
                int tile = VisualEvent.TileOf(map);
                if (tile < 0)
                {
                    return;
                }
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                if (def == null)
                {
                    _unknownDef++;
                    BadDefs.Add(defName);
                    WarnThrottled("projdef:" + defName,
                                  Prefix + " mirror projectile: 本端没有这个 ThingDef「" + defName + "」，这一种不画");
                    return;
                }
                ProjectileProperties pp = def.projectile;
                if (pp == null)
                {
                    _noGraphic++;
                    BadDefs.Add(defName);
                    WarnThrottled("projprop:" + defName,
                                  Prefix + " mirror projectile: 「" + defName + "」没有 projectile 属性，不画");
                    return;
                }
                if (!pp.useGraphicClass && (def.graphicData == null || def.graphic == null))
                {
                    // 原版这条走 `def.graphicData.drawSize` + `def.graphic.MatSingleFor`：
                    // 缺任何一个都会当场 NRE。宁可不画，也不要在图上放一块洋红/报错。
                    _noGraphic++;
                    BadDefs.Add(defName);
                    WarnThrottled("projgraphic:" + defName,
                                  Prefix + " mirror projectile: 「" + defName + "」既不用 graphicClass 又没有 graphicData，不画");
                    return;
                }
                if (ticksToImpact < 1)
                {
                    ticksToImpact = 1;   // 原版 Launch 里抬到 1（Verse/Projectile.cs:214-217）
                }
                List<Shot> list = ListFor(tile, true);
                if (list.Count >= MaxShotsPerTile)
                {
                    _saturated++;
                    WarnThrottled("projsat",
                                  Prefix + " mirror projectile: tile=" + tile + " 同时在飞的弹丸超过 " +
                                  MaxShotsPerTile + "，多出来的不画");
                    return;
                }
                list.Add(new Shot
                {
                    DefName = defName,
                    Seq = seq,
                    Origin = origin,
                    Destination = destination,
                    TotalTicks = ticksToImpact,
                    StartTick = Find.TickManager != null ? Find.TickManager.TicksGame : 0,
                    HostTick = launchHostTick,
                    LandedTicks = pp.explosionDelay > 0 ? pp.explosionDelay : 0
                });
                _built++;
            }

            // ---- 提前消失（91 号 subtype 11，v4）--------------------------------------------

            /// <summary>
            /// 按 `seq` 立刻摘掉这一发（不等 ticksToImpact）。
            ///
            /// **幂等**：配不上号就什么都不做 —— 会出现"配不上"的三种情况，都不是错误：
            ///   · 图主那边的发射事件被预算丢了（收端本来就没这一发）；
            ///   · 这条 end 重复到达（ReliableOrdered 不会重放，但同一次 Destroy 会被两道钩子各报一次，
            ///     图主已经用 `Ended` 位去重；就算漏了，这里也是第二次找不到）；
            ///   · 已经按 ticksToImpact 到期摘掉了（end 事件晚了一帧）。
            /// 匹配用 `seq` 而不是"最近一发/第一个同 def 的"：同一帧打十发、同一种弹丸也各有各的号，
            /// 不会出现"把别人的子弹摘掉"。
            /// </summary>
            internal static void End(Map map, uint seq, byte reason, int endHostTick)
            {
                if (map == null)
                {
                    return;
                }
                int tile = VisualEvent.TileOf(map);
                List<Shot> list = ListFor(tile, false);
                if (list == null)
                {
                    _endOrphans++;
                    return;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Seq == seq)
                    {
                        list.RemoveAt(i);
                        _endedEarly++;
                        if (list.Count == 0)
                        {
                            ShotsByTile.Remove(tile);
                        }
                        return;
                    }
                }
                _endOrphans++;
            }

            // ---- 每 tick：只做"到期就移除"（由 MirrorVisualTick 调，走现成的图循环）----------

            internal static void Advance(Map map, int now)
            {
                if (map == null)
                {
                    return;
                }
                int tile = VisualEvent.TileOf(map);
                List<Shot> list = ListFor(tile, false);
                if (list == null)
                {
                    return;
                }
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    Shot s = list[i];
                    if (now - s.StartTick >= s.TotalTicks + s.LandedTicks)
                    {
                        list.RemoveAt(i);
                        _expired++;
                    }
                }
                if (list.Count == 0)
                {
                    ShotsByTile.Remove(tile);
                }
            }

            // ---- 每帧：画（由 DynamicDrawManager.DrawDynamicThings 的 postfix 调）----------

            internal static void Draw(Map map)
            {
                if (map == null || !VisualRebuild.Enabled)
                {
                    return;
                }
                int tile = VisualEvent.TileOf(map);
                List<Shot> list = ListFor(tile, false);
                if (list == null || list.Count == 0)
                {
                    return;
                }
                int now = Find.TickManager != null ? Find.TickManager.TicksGame : 0;
                for (int i = 0; i < list.Count; i++)
                {
                    Shot s = list[i];
                    int elapsed = now - s.StartTick;
                    if (elapsed < 0)
                    {
                        elapsed = 0;
                    }
                    int remaining = s.TotalTicks - elapsed;
                    if (remaining <= 0 && elapsed >= s.TotalTicks + s.LandedTicks)
                    {
                        continue;   // 下一 tick 由 Advance 摘掉；这一帧不画
                    }
                    Projectile vis = VisFor(s.DefName);
                    if (vis == null)
                    {
                        continue;
                    }
                    // 原版：`ticksToImpact` 只在未落地时递减（落地后冻结），`lifetime` 一直递减，
                    // 而落地后弧线高度改用 `DistanceCoveredFractionArc`（读 lifetime）。
                    int tti = remaining > 0 ? remaining : 0;
                    if (!VisualEvent.SetProjectileVisualState(vis, s.Origin, s.Destination, tti, remaining,
                                                              remaining <= 0))
                    {
                        continue;
                    }
                    try
                    {
                        vis.Rotation = Rot4.South;   // 弹丸 def 的默认朝向（`Graphic_Multi` 才用得到）
                        vis.DrawNowAt(vis.DrawPos);  // → Projectile.DrawAt(ExactPosition)
                        _drawn++;
                    }
                    catch (Exception e)
                    {
                        _drawFailed++;
                        WarnThrottled("projdraw:" + s.DefName,
                                      Prefix + " mirror projectile: 画「" + s.DefName + "」失败：" + e.Message);
                    }
                }
            }

            /// <summary>
            /// 拿这个种类的纯绘制实例。**只造一次**（共用），造不出来就拉黑。
            /// `Rand.PushState` 是本文件的硬要求 1（`ThingMaker.MakeThing` 里的 PostMake 会吃随机）。
            /// </summary>
            private static Projectile VisFor(string defName)
            {
                Projectile p;
                if (VisByDef.TryGetValue(defName, out p) && p != null && !p.Destroyed)
                {
                    return p;
                }
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(defName);
                if (def == null)
                {
                    return null;
                }
                try
                {
                    Rand.PushState(def.shortHash * 397 + 0x9E37);
                    Thing t;
                    try
                    {
                        t = ThingMaker.MakeThing(def, null);
                    }
                    finally
                    {
                        Rand.PopState();
                    }
                    p = t as Projectile;
                    if (p == null)
                    {
                        // def 的 thingClass 不是 Projectile（mod 造了 category=Projectile 的怪东西）。
                        _makeFailed++;
                        BadDefs.Add(defName);
                        WarnThrottled("projtype:" + defName,
                                      Prefix + " mirror projectile: 「" + defName + "」的 thingClass 不是 Projectile，不画");
                        return null;
                    }
                }
                catch (Exception e)
                {
                    _makeFailed++;
                    BadDefs.Add(defName);
                    WarnThrottled("projmake:" + defName,
                                  Prefix + " mirror projectile: 造「" + defName + "」失败：" + e.Message);
                    return null;
                }
                VisByDef[defName] = p;
                return p;
            }

            // ---- 收摊 ---------------------------------------------------------------------

            internal static void DropMap(Map map)
            {
                if (map == null)
                {
                    return;
                }
                int tile = VisualEvent.TileOf(map);
                if (tile >= 0)
                {
                    ShotsByTile.Remove(tile);
                }
            }

            internal static void Reset()
            {
                ShotsByTile.Clear();
                foreach (KeyValuePair<string, Projectile> kv in VisByDef)
                {
                    Discard(kv.Value);
                }
                VisByDef.Clear();
                BadDefs.Clear();
            }

            /// <summary>
            /// 丢掉一条纯绘制实例。**只 Destroy 我们自己的、从来没 Spawn 过的那个对象**
            /// （和 MirrorCarryPaint.Discard 逐字同款：缩掉 destroyable 的 def 才调，全部 try/catch）。
            /// </summary>
            private static void Discard(Projectile p)
            {
                if (p == null)
                {
                    return;
                }
                try
                {
                    if (!p.Destroyed && p.def != null && p.def.destroyable)
                    {
                        p.Destroy(DestroyMode.Vanish);
                    }
                }
                catch
                {
                }
            }
        }

        /// <summary>接收端：这两样东西的实际绘制。全部只画不算（不 Spawn、不 Tick、不改归属）。</summary>
        internal static class MirrorCarryPaint
        {
            private const string Prefix = "[PeaceOrWar]";

            /// <summary>defName → 那件"纯绘制用"的临时对象。全体共用，只在这里被创建/销毁。</summary>
            private static readonly Dictionary<string, Thing> DrawThings = new Dictionary<string, Thing>(16);

            /// <summary>造不出来 / 没有 graphicData 的 defName：记住别每帧再试一遍。</summary>
            private static readonly HashSet<string> BadDefs = new HashSet<string>();

            /// <summary>瞄准角平滑（10 Hz 的流 → 逐帧的连续角度）。</summary>
            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, AimSmooth> AimStates =
                new System.Runtime.CompilerServices.ConditionalWeakTable<Pawn, AimSmooth>();

            private sealed class AimSmooth
            {
                public float Angle;
                public bool Valid;
            }

            private static long _aimDrawn;
            private static long _carriedWeaponDrawn;
            private static long _handDrawn;
            private static long _thingsMade;
            private static long _makeFailed;
            private static long _noGraphicSkipped;
            private static long _unknownDef;
            private static long _drawFailed;
            private static long _lastWarnMs;
            private static string _lastWarnWhat = "";

            internal static bool Any()
            {
                return _aimDrawn > 0 || _carriedWeaponDrawn > 0 || _handDrawn > 0;
            }

            internal static string Stats()
            {
                return "weaponAiming=" + _aimDrawn + " weaponHand=" + _carriedWeaponDrawn +
                       " thingInHand=" + _handDrawn + " drawThings=" + _thingsMade +
                       "/makeFail=" + _makeFailed + "/noGraphic=" + _noGraphicSkipped +
                       "/unknownDef=" + _unknownDef + "/drawFail=" + _drawFailed;
            }

            /// <summary>
            /// 会话关掉 / 撤图时收摊。**这里是临时对象唯一的销毁点**（见本节头注释）。
            /// </summary>
            internal static void Reset()
            {
                foreach (KeyValuePair<string, Thing> kv in DrawThings)
                {
                    Discard(kv.Value);
                }
                DrawThings.Clear();
                BadDefs.Clear();
            }

            private static void Discard(Thing t)
            {
                if (t == null)
                {
                    return;
                }
                try
                {
                    if (!t.Destroyed && t.def != null && t.def.destroyable)
                    {
                        t.Destroy(DestroyMode.Vanish);
                    }
                }
                catch
                {
                }
            }

            // ---- 手里拿的那件东西 --------------------------------------------------------

            /// <summary>
            /// 返回 true = 我们已经画了，调用方必须**跳过原版那段**
            /// （原版 `PawnRenderNodeWorker_Carried.PostDraw:36-43` 在"手里有东西"时
            ///  既不画武器也不画 apparel 附加件 —— 这里逐字一致，不是漏画）。
            /// </summary>
            internal static bool TryDrawCarriedThing(Pawn p, Vector3 drawPos, PawnDrawParms parms)
            {
                CarryDrawState st = CarryStateOf(p);
                if (st == null || (st.CarryFlags & CarryFlagHas) == 0 || string.IsNullOrEmpty(st.CarryDef))
                {
                    return false;
                }
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(st.CarryDef);
                if (def == null)
                {
                    NoteUnknownDef(st.CarryDef);
                    return false;
                }
                Thing thing = DrawThingFor(def, st.CarryStuff);
                if (thing == null)
                {
                    return false;
                }
                try
                {
                    bool flip = (st.CarryFlags & CarryFlagFlip) != 0;
                    Vector3 pos = drawPos;
                    if ((st.CarryFlags & CarryFlagOnSurface) != 0)
                    {
                        // 原版 JobDriver_Ingest.cs:251 —— 直接把 drawPos 换成桌面那一格的中心
                        // （绝对格子坐标，和人的位置无关，所以发的是格子而不是偏移）。
                        pos.x = st.CarryCellX + 0.5f;
                        pos.z = st.CarryCellZ + 0.5f;
                    }
                    else if ((st.CarryFlags & CarryFlagPosed) != 0)
                    {
                        // 原版 JobDriver_Ingest.cs:254-259 —— 嘴边那个偏移。
                        // 发的是 driver 算出来的**相对偏移**（1/256 格），不再本地重算：
                        // 这样 mod 覆写的 driver 也照画不误。y 分量没发（Core 里所有
                        // ingestHoldOffsetStanding 的 y 都是 0，见交付"仍然画不对"）。
                        pos.x += st.CarryCellX / 256f;
                        pos.z += st.CarryCellZ / 256f;
                    }
                    else
                    {
                        // 原版 PawnRenderUtility.cs:183-209 —— driver 没接手时那一套通用偏移。
                        pos += BaseCarriedOffset(p);
                    }
                    // 原版画的是"那件东西自己的朝向"，我们没同步它，用人的朝向近似
                    // （已知偏差，见交付里的"仍然画不对"一节）。写这个字段只改我们自己的
                    // 临时对象，不动任何世界状态。
                    thing.Rotation = p.Rotation;
                    thing.DrawNowAt(pos, flip);
                    _handDrawn++;
                    return true;
                }
                catch (Exception e)
                {
                    NoteDrawFailed("carried", e);
                    return false;
                }
            }

            /// <summary>逐字照抄 `Verse/PawnRenderUtility.cs:183-209` 那一段（driver 没接手时走它）。</summary>
            private static Vector3 BaseCarriedOffset(Pawn p)
            {
                Vector3 o = new Vector3(0f, 0f, -0.1f);
                switch (p.Rotation.AsInt)
                {
                    case 0:
                        o.z = 0f;
                        break;
                    case 1:
                        o.x = 0.18f;
                        break;
                    case 3:
                        o.x = -0.18f;
                        break;
                }
                if (p.DevelopmentalStage == DevelopmentalStage.Child)
                {
                    o.z -= 0.1f;
                }
                if (p.Rotation == Rot4.North)
                {
                    o.y -= 0.03658537f;
                }
                else
                {
                    o.y += 0.03658537f;
                }
                return o;
            }

            // ---- 主手武器 ----------------------------------------------------------------

            /// <summary>
            /// 挂在 `PawnRenderUtility.DrawEquipmentAndApparelExtras` 的 **prefix** 上：
            /// 只补"原版画不出来"的那一半，函数体照常跑（apparel 附加件还是原版自己画）。
            /// </summary>
            internal static void DrawWeaponIfMirror(Pawn p, Vector3 drawPos, Rot4 facing, PawnRenderFlags flags)
            {
                if (p == null || p.Destroyed)
                {
                    return;
                }
                CarryDrawState st = CarryStateOf(p);
                if (st == null || st.WeaponFlags == 0 || string.IsNullOrEmpty(st.WeaponDef))
                {
                    return;
                }
                // 原版自己就能画的情况（真装备 + CurJob 过了 neverShowWeapon 那道门）：不重复画。
                if (VanillaDrawsWeaponItself(p, flags))
                {
                    return;
                }
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail(st.WeaponDef);
                if (def == null)
                {
                    NoteUnknownDef(st.WeaponDef);
                    return;
                }
                Thing eq = DrawThingFor(def, st.WeaponStuff);
                if (eq == null)
                {
                    return;
                }
                float factor = 1f;
                try
                {
                    if (p.ageTracker != null && p.ageTracker.CurLifeStage != null)
                    {
                        factor = p.ageTracker.CurLifeStage.equipmentDrawDistanceFactor;
                    }
                }
                catch
                {
                }
                try
                {
                    if ((st.WeaponFlags & WeaponFlagAiming) != 0 &&
                        (flags & PawnRenderFlags.NeverAimWeapon) == 0)
                    {
                        float aim = SmoothAim(p, st.AimByte * (360f / 255f));
                        Vector3 pos = drawPos +
                                      new Vector3(0f, 0f, 0.4f + def.equippedDistanceOffset).RotatedBy(aim) * factor;
                        eq.Rotation = facing;
                        PawnRenderUtility.DrawEquipmentAiming(eq, pos, aim);
                        _aimDrawn++;
                    }
                    else if ((st.WeaponFlags & WeaponFlagCarried) != 0)
                    {
                        eq.Rotation = facing;
                        ThingWithComps twc = eq as ThingWithComps;
                        if (twc != null)
                        {
                            PawnRenderUtility.DrawCarriedWeapon(twc, drawPos, facing, factor);
                        }
                        else
                        {
                            PawnRenderUtility.DrawEquipmentAiming(eq, drawPos, facing == Rot4.West ? 217f : 143f);
                        }
                        _carriedWeaponDrawn++;
                    }
                }
                catch (Exception e)
                {
                    NoteDrawFailed("weapon", e);
                }
            }

            /// <summary>
            /// 逐字复刻 `Verse/PawnRenderUtility.cs:214-241` 那三段闸，用来判"原版会不会自己画"。
            ///
            /// 为什么必须逐字复刻（2026-12-09 改）：以前这里只看 `curJob != null && !neverShowWeapon`，
            /// 漏掉了原版第二段 `(可用的瞄准姿态) || CarryWeaponOpenly(pawn)`。装上真装备**之前**
            /// 镜像端 `equipment.Primary` 恒为 null，判松判紧都看不出来；装上之后两边都真的有东西可画，
            /// 判松一点就是"两个枪管叠在一起"，判紧一点就是"两边都不画、枪消失"。
            /// 现在这个函数返回 true **当且仅当**原版那一段真的会调
            /// `DrawEquipmentAiming` / `DrawCarriedWeapon`：
            ///   214  if (pawn.equipment?.Primary != null)                            ← 第一段
            ///   216/217  Job curJob = pawn.CurJob; if (curJob != null && def?.neverShowWeapon == false)
            ///   222  if (!flags.HasFlag(NeverAimWeapon) && stance_Busy != null
            ///            && !stance_Busy.neverAimWeapon && stance_Busy.focusTarg.IsValid) ← 瞄准
            ///   237  else if (CarryWeaponOpenly(pawn))                                    ← 持握
            /// </summary>
            private static bool VanillaDrawsWeaponItself(Pawn p, PawnRenderFlags flags)
            {
                try
                {
                    if (p.equipment == null || p.equipment.Primary == null)
                    {
                        return false;
                    }
                    Verse.AI.Job job = p.jobs != null ? p.jobs.curJob : null;
                    if (job == null || job.def == null || job.def.neverShowWeapon)
                    {
                        return false;
                    }
                    Stance_Busy busy = p.stances != null ? p.stances.curStance as Stance_Busy : null;
                    if ((flags & PawnRenderFlags.NeverAimWeapon) == 0 && busy != null &&
                        !busy.neverAimWeapon && busy.focusTarg.IsValid)
                    {
                        return true;
                    }
                    return PawnRenderUtility.CarryWeaponOpenly(p);
                }
                catch
                {
                    // 判不出来就当"原版不画"：宁可我们画一份，也不要两边都不画（枪凭空消失）。
                    return false;
                }
            }

            /// <summary>10 Hz 的瞄准角 → 逐帧连续。1800°/s，90° 的急转 ~50 ms 追上。</summary>
            private static float SmoothAim(Pawn p, float target)
            {
                AimSmooth s = AimStates.GetOrCreateValue(p);
                float dt = Time.deltaTime;
                if (dt < 0.001f)
                {
                    dt = 0.001f;
                }
                else if (dt > 0.25f)
                {
                    dt = 0.25f;
                }
                if (!s.Valid)
                {
                    s.Valid = true;
                    s.Angle = target;
                    return s.Angle;
                }
                float d = Mathf.DeltaAngle(s.Angle, target);
                float step = 1800f * dt;
                if (Mathf.Abs(d) <= step)
                {
                    s.Angle = target;
                }
                else
                {
                    s.Angle = s.Angle + Mathf.Sign(d) * step;
                }
                s.Angle = (s.Angle % 360f + 360f) % 360f;
                return s.Angle;
            }

            // ---- 临时对象池 --------------------------------------------------------------

            private static Thing DrawThingFor(ThingDef def, string stuffName)
            {
                if (def == null || def.defName == null)
                {
                    return null;
                }
                if (BadDefs.Contains(def.defName))
                {
                    return null;
                }
                if (def.graphicData == null)
                {
                    // 没 graphicData 的东西原版也只会画一个洋红方块（`Verse/Thing.cs:468-471`
                    // 落到 BaseContent.BadGraphic）—— 宁可不画，也别在图上放一块洋红。
                    BadDefs.Add(def.defName);
                    _noGraphicSkipped++;
                    WarnOnce("noGraphic:" + def.defName,
                             "这张 def 没有 graphicData，画不出来：" + def.defName);
                    return null;
                }
                string key = stuffName == null || stuffName.Length == 0
                    ? def.defName
                    : def.defName + "|" + stuffName;
                Thing t;
                if (DrawThings.TryGetValue(key, out t) && t != null && !t.Destroyed)
                {
                    return t;
                }
                ThingDef stuff = null;
                if (!string.IsNullOrEmpty(stuffName))
                {
                    stuff = DefDatabase<ThingDef>.GetNamedSilentFail(stuffName);
                }
                if (def.MadeFromStuff && (stuff == null || !stuff.IsStuff))
                {
                    // 不能传 null：`Verse/ThingMaker.cs:15-19` 会当场 Log.Error，
                    // 一秒十次就是刷屏。用原版自己的默认材料兜住（颜色会偏，已知偏差）。
                    stuff = GenStuff.DefaultStuffFor(def);
                }
                try
                {
                    // 硬要求 1 同款（见本文件头）：`PostMake`/`PostPostMake` 里有 Rand.Range，
                    // 不压住就会吃掉本端自己的随机流。
                    Rand.PushState(def.shortHash * 397 + 0x5EED);
                    try
                    {
                        t = ThingMaker.MakeThing(def, stuff);
                    }
                    finally
                    {
                        Rand.PopState();
                    }
                }
                catch (Exception e)
                {
                    BadDefs.Add(def.defName);
                    _makeFailed++;
                    WarnOnce("make:" + def.defName,
                             "造不出来（" + def.defName + "）：" + e.Message);
                    return null;
                }
                if (t == null)
                {
                    BadDefs.Add(def.defName);
                    _makeFailed++;
                    return null;
                }
                DrawThings[key] = t;
                _thingsMade++;
                return t;
            }

            // ---- 诊断 --------------------------------------------------------------------

            private static void NoteUnknownDef(string defName)
            {
                _unknownDef++;
                WarnOnce("def:" + defName, "本端没有这个 ThingDef：「" + defName + "」，这一件不画");
            }

            private static void NoteDrawFailed(string what, Exception e)
            {
                _drawFailed++;
                WarnOnce("draw:" + what, "画失败了（" + what + "）：" + e.Message);
            }

            private static void WarnOnce(string key, string msg)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (key == _lastWarnWhat && now - _lastWarnMs < 10000L)
                {
                    return;
                }
                _lastWarnWhat = key;
                _lastWarnMs = now;
                RimLog.Warning(Prefix + " mirror paint: " + msg);
            }
        }
    }
}
