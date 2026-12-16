using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 只给"画面"用的 tick，**不碰任何世界状态**。
    ///
    /// 背景（用户 2026-12-06）：镜像图按铁律整张图不 tick，原版那些靠 tick 推进的
    /// 画画部分就停在第一帧。用户要求"只给动画用的 tick 开给镜像人"。
    ///
    /// 2026-12-08 实机审核发现三个现场 bug，这里一并修掉：
    ///
    /// 1) **视野内的镜像人每帧被推了两次**。`Verse.Game.UpdatePlay` 对每张图都调
    ///    `Map.MapUpdate()`，而 `MapUpdate` 里有 `postTickVisuals.ProcessPostTickVisuals()`
    ///    （`Verse/Map.cs:1161`），它已经对**视野内**的 pawn 推过了；
    ///    本文件原来又对**全部** pawn 再推一遍 → jitterer 衰减两倍、倒地摆动两倍。
    ///    现在只补视野外的那部分。
    ///
    /// 2) **朝向只更新一半**。`Pawn.ProcessPostTickVisuals` 里除了 Drawer 还有
    ///    `rotationTracker.ProcessPostTickVisuals(ticksPassed)`（`Verse/Pawn.cs:1739-1749`），
    ///    原来只抄了前一半 → 视野外的镜像人朝向永不更新。现在所有人都补 rotation。
    ///
    ///    **2026-12-08 更正**：那句"多推一次是幂等的"是错的。`UpdateRotation()` 末尾有
    ///    `if (pawn.Drafted) pawn.Rotation = Rot4.South;`，而镜像端 pawn 不 tick（pather.Moving 假、
    ///    curJob 空），所以每推一次就把流里的朝向改写成"朝南"一次 —— 就是用户看到的"全部面向镜头"。
    ///    现在整个 `UpdateRotation` 在镜像图上被前缀拦掉，朝向只认流；详见文件末尾的朝向闸。
    ///
    /// 3) **粒子/特效只进不出，会把整张图的水池灌满**。镜像图不 tick →
    ///    `Mote.Tick()` 永远不跑 → Mote 永不 `Destroy()`，`Map.moteCounter` 只增不减，
    ///    涨到 250（`MoteCounter.SaturatedCount`）之后 `MoteMaker` 直接拒绝生成，
    ///    整张图**永久**不再显示任何粒子，只能重拉图才恢复。
    ///    同理 `FleckManagerTick`（MapPostTick 里跑，被掐）和 `EffecterMaintainerTick`
    ///    （同样在 MapPostTick）也不会跑，gametime fleck 与 maintained effecter 全部永生。
    ///    这里补一段"只排水"：只推进年龄判定和销毁，不重新生成任何东西。
    ///
    /// 4) **粒子以 1/10 速度飞**（2026-12-09 修）。原来这三样统一塞进 `DrainEveryTicks = 10`
    ///    的排水闸里，10 tick 才跑一次。但它们的"推进"和"存活时长"不是一回事，反编译确认：
    ///
    ///      · `Mote.Tick()`（`Verse/Mote.cs:161-175`，已发布程序集）里写死
    ///        `TimeInterval(1f / 60f)` —— **每次调用固定推进 1/60 秒**，并且
    ///        `currentAnimationTick++` 也是每次调用加一。调用次数少 10 倍 ⇒ 位移少 10 倍。
    ///      · `MoteThrown.TimeInterval`（`Verse/MoteThrown.cs:73-131`）的位移是
    ///        `exactPosition + velocity * deltaTime`，加速度/转速/airTimeLeft 同样乘 deltaTime
    ///        —— 全是**按调用次数**推进，不是按真实经过时间。
    ///      · `FleckSystemBase<T>.Tick()`（`Verse/FleckSystemBase\`1.cs:52-74`）对 gametime fleck
    ///        同样写死 `TimeInterval(1f / 60f, map)`；`FleckThrown.TimeInterval` 同构。
    ///      · `EffecterMaintainer.EffecterMaintainerTick()`（`RimWorld/EffecterMaintainer.cs:45-61`）
    ///        每次调用 `ticksLeft--` 加一次 `EffectTick` —— 也是按调用次数。
    ///
    ///    修法：**每 tick 推一次**（不是 10 tick 攒一次），这样调用次数 == 游戏 tick 数 == 原版。
    ///    为什么不做"攒 10 次补推 10 次"：位移虽然是绝对值、平均速度一样，但会变成每 166ms
    ///    跳一大格；而且 `MoteThrown` 的撞墙判定（`WallHit`）和落地音会在批次边界上集中触发。
    ///
    ///    **排水与推进能不能分开**：不能。三个方法的"推进"和"销毁判定"在同一个方法体里
    ///    （`Mote.TimeInterval` 第一段就是 `EndOfLife -> Destroy`），没有"只推进不判死"的入口，
    ///    绕过去只能复制 RimWorld 的位移公式 —— 那会连同所有 mod 的 Mote 子类一起废掉。
    ///    所以取舍是：**整段按 tick 跑，把唯一的 O(全图 Thing) 代价（扫描 `map.spawnedThings`）
    ///    压在每帧一次**，见 `AdvanceMotes` 里的代价说明。
    ///
    /// 5) **纯视觉三件套被画两遍**（缺陷 5，用户实测："呼吸白气，雪地脚印，水花两份"）。
    ///
    ///    `Verse/Pawn_DrawTracker.cs:53-64` 一次推五样（原文）：
    ///
    ///        public void ProcessPostTickVisuals(int ticksPassed)
    ///        {
    ///            if (pawn.Spawned)
    ///            {
    ///                jitterer.ProcessPostTickVisuals(ticksPassed);        // 受击/挥拳抖动的衰减
    ///                footprintMaker.ProcessPostTickVisuals(ticksPassed);  // 雪地脚印 / 水花
    ///                breathMoteMaker.ProcessPostTickVisuals(ticksPassed); // 冷天呼吸白气
    ///                waterRippleMaker.ProcessPostTickVisuals(ticksPassed);// 水里涟漪
    ///                leaner.ProcessPostTickVisuals(ticksPassed);
    ///                renderer.ProcessPostTickVisuals(ticksPassed);        // 倒地摆动 / 状态特效
    ///            }
    ///        }
    ///
    ///    中间那三样**只干一件事：造粒子**，没有任何"必须按 tick 衰减"的本地状态：
    ///      · `RimWorld/PawnBreathMoteMaker.cs:29-48` → `FleckMaker.ThrowBreathPuff`（产 Fleck，不是 Mote）
    ///      · `RimWorld/PawnFootprintMaker.cs:27-69`   → `FleckMaker.WaterSplash` / `FleckMaker.PlaceFootprint`
    ///      · `Verse/PawnWaterRippleMaker.cs:25-37`    → `FleckMaker.WaterRipple`
    ///    四个 FleckMaker 入口末尾统统是 `map.flecks.CreateFleck(data)`（`RimWorld/FleckMaker.cs`），
    ///    而 `VisualHooks` 把 `FleckSystem.CreateFleck` 按每个具体 system 动态挂了 postfix
    ///    → 91 号通道 `KindFleck`(=2) → `VisualRebuild` 在镜像图上 `map.flecks.CreateFleck(data)` 重建。
    ///    ⇒ 这三样是**图主那边真实发生的事**，镜像端已经收到一份；本地再推一次就是第二份。
    ///
    ///    另外两样必须本地推：`jitterer` 的衰减是按 tick 走的（不推则受击抖动永不消失），
    ///    `leaner` / `renderer` 是倒地摆动与状态特效（`renderer → wiggler`，`Verse/PawnRenderer.cs:696-698`）。
    ///
    ///    **两个本地入口都要堵，别只改一个**：
    ///      a) 视野内 —— `Verse/Game.cs:675 maps[i].MapUpdate()` 对**每张图**每帧都调；
    ///         `Verse/Map.cs:1161 postTickVisuals.ProcessPostTickVisuals()` 是无条件执行的
    ///         （紧随其后那句 `if (drawingMap && Find.CurrentMap == this)` 只挡绘制），
    ///         再往下 `Verse/PostTickVisuals.cs:19-22` 用 `CurrentViewRect.ExpandedBy(3)` 过滤
    ///         → `Pawn.ProcessPostTickVisuals`（`Verse/Pawn.cs:1743-1746`）→ `Drawer.ProcessPostTickVisuals`。
    ///         **`MapMirror` 没有掐 `MapUpdate`**：它挂在 `MapPostTick` 上的那个方法名叫
    ///         `Prefix_MapUpdate`（`MapMirror.cs:860-862` 传给 `harmony.Patch` 的 target 是 `postTick`，
    ///         即 `MapPostTick`），名字骗人、掐的是时间路径。所以视野内这条原版路在镜像图上照跑。
    ///      b) 视野外 —— 下面 `AdvanceVisuals` 里的 `drawer.ProcessPostTickVisuals(...)`。
    ///    只改 b)，视野内的两个人还是双份 —— 而用户看到的就是视野内的。所以本文件另外挂一个
    ///    `Pawn_DrawTracker.ProcessPostTickVisuals` 的 prefix（`Prefix_DrawerPostTickVisuals`）：
    ///    镜像图上改成"拆开推"，非镜像图逐字放行原版。`AdvanceVisuals` 也走同一个拆分函数。
    ///
    ///    **降级**：`jitterer` / `footprintMaker` / `breathMoteMaker` / `waterRippleMaker` 全是 private，
    ///    只能反射。任何一个拿不到（版本改名 / mod 换了实现）→ **整体不拆**，prefix 放行原版
    ///    （＝退回现状：三件套双份），因为"抖动永不消失"比"画两份"更难接受。见 `EnsureDrawerReflection`。
    ///
    /// 明确不做：Pawn.Tick / Thing.Tick / TickList.Tick / MapPreTick / JobDriver —— 一个都不碰。
    /// </summary>
    internal static class MirrorVisualTick
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>关掉只需把这里设成 false。</summary>
        internal static bool Enabled = true;

        /// <summary>
        /// 推进频率：**每 1 个游戏 tick 推 1 次**（1/1）。这是原版 `TickList` 给 Mote 的频率，
        /// 也是 `Mote.Tick` 里那句写死的 `TimeInterval(1f / 60f)` 要求的频率。
        /// 改大（比如 10）立刻退化成"粒子以 1/10 速度飞"。
        /// </summary>
        private const int TickInterval = 1;

        /// <summary>限频日志间隔（游戏 tick）。600 tick = 10 秒（1x 速度）。</summary>
        private const int LogEveryTicks = 600;

        private static bool _logged;
        private static int _lastTick = -1;
        private static long _pawnsTouched;

        /// <summary>本帧扫到的 Mote 快照。跨帧复用，避免每帧 new。</summary>
        private static readonly List<Mote> MoteSnapshot = new List<Mote>(64);

        /// <summary>累计真正调用了多少次 `Mote.Tick`。</summary>
        private static long _moteTicksApplied;
        private static int _moteTickFailed;
        private static int _lastForcedScanTick = -1;

        // ---- 限频日志的窗口累计量 ----
        private static int _logTicks;
        private static long _logApplied;
        private static long _logExpected;
        private static int _logMotes;

        /// <summary>反射拿到的 `Mote.Tick`（protected virtual）。取不到时退化成只判寿命。</summary>
        private static System.Reflection.MethodInfo _moteTick;
        private static bool _moteReflectTried;
        private static readonly object[] NoArgs = new object[0];

        private static void EnsureMoteReflection()
        {
            if (_moteReflectTried)
            {
                return;
            }
            _moteReflectTried = true;
            try
            {
                _moteTick = typeof(Mote).GetMethod("Tick",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic);
                if (_moteTick == null)
                {
                    RimLog.Warning(Prefix + " mirror particles: Mote.Tick not found — 粒子只会按寿命销毁，位置/缩放不会推进");
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror particles: refleck Mote.Tick failed: " + e.Message);
            }
        }

        internal static void Tick()
        {
            if (!Enabled)
            {
                return;
            }
            try
            {
                if (Current.Game == null || Current.Game.Maps == null)
                {
                    return;
                }
                if (Find.TickManager == null || Find.TickManager.Paused)
                {
                    return;
                }
                int now = Find.TickManager.TicksGame;
                if (_lastTick < 0)
                {
                    _lastTick = now;
                    return;
                }
                int passed = now - _lastTick;
                if (passed <= 0)
                {
                    return;
                }
                _lastTick = now;
                List<Map> maps = Current.Game.Maps;
                bool anyMirror = false;
                for (int i = 0; i < maps.Count; i++)
                {
                    Map map = maps[i];
                    if (map == null || !MapMirror.IsMirror(map))
                    {
                        continue;
                    }
                    anyMirror = true;
                    AdvanceVisuals(map, passed);
                    // 粒子（Mote / gametime Fleck / Effecter）：每 tick 推一次，见文件头 4)。
                    AdvanceParticles(map, passed, now);
                }
                // 没有镜像图 → 到此为止。全部代价只有一次 O(maps) 的 IsMirror 判定。
                if (!anyMirror)
                {
                    return;
                }
                LogRate(passed);
                if (!_logged)
                {
                    _logged = true;
                    RimLog.Message(Prefix + " 镜像动画 tick 已开启：只补视野外的画面推进 + 朝向，" +
                                   "Mote/gametime Fleck/Effecter 按 1 tick 1 次推进（原版频率）；" +
                                   "不调 Pawn.Tick / 不推进工作 / 不改任何世界状态");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror visual tick failed: " + e.Message);
            }
        }

        // ---- 纯视觉闸（缺陷 5，见文件头 5)）--------------------------------------------------
        //
        // 必须本地推：jitterer（衰减按 tick 走）、leaner、renderer（倒地摆动 / 状态特效）。
        // 绝不本地推：footprintMaker / breathMoteMaker / waterRippleMaker —— 它们只造粒子，而粒子
        //             已经由 91 号 KindFleck 从图主那边转过来（证据见文件头 5)）。本地再造 = 第二份。
        //
        // 四个 private 字段只能反射；任何一个取不到就整体不拆（降级回"推整个 drawer"）。
        private static bool _drawerReflectTried;
        private static bool _drawerReflectOk;
        private static FieldInfo _fDrawerPawn;
        private static FieldInfo _fJitterer;
        private static FieldInfo _fFootprintMaker;
        private static FieldInfo _fBreathMoteMaker;
        private static FieldInfo _fWaterRippleMaker;

        /// <summary>`ProcessPostTickVisuals` 的 prefix 在镜像图上命中多少次。</summary>
        private static long _drawerPrefixHits;
        private static long _drawerSplitOk;
        private static long _drawerSplitFallback;
        private static int _drawerPrefixErrors;

        /// <summary>拆开后**真推了**的三样（必须单调涨；不涨就是抖动/倒地摆动停了）。</summary>
        private static long _pushJitter;
        private static long _pushLeaner;
        private static long _pushRenderer;

        /// <summary>拆开后**原版本来会推、我们没推**的三样（只记账，不调用）。用来证明拆分真的生效。</summary>
        private static long _skipFootprint;
        private static long _skipBreath;
        private static long _skipRipple;

        /// <summary>
        /// 反射一次，之后只看 `_drawerReflectOk`。
        ///
        /// 判定口径：**五个字段全拿到、且 `jitterer` 的类型确实是 `Verse.JitterHandler`**，才算成功。
        /// 少一个就整体降级，不做"半拆"：半拆（比如 jitterer 拿到了、footprintMaker 没拿到）会让人
        /// 以为已经拆干净，实际还在双份，而且日志里看不出。
        /// </summary>
        private static bool EnsureDrawerReflection()
        {
            if (_drawerReflectTried)
            {
                return _drawerReflectOk;
            }
            _drawerReflectTried = true;
            try
            {
                const BindingFlags F =
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type t = typeof(Pawn_DrawTracker);
                _fDrawerPawn = t.GetField("pawn", F);
                _fJitterer = t.GetField("jitterer", F);
                _fFootprintMaker = t.GetField("footprintMaker", F);
                _fBreathMoteMaker = t.GetField("breathMoteMaker", F);
                _fWaterRippleMaker = t.GetField("waterRippleMaker", F);

                string missing = "";
                if (_fDrawerPawn == null) missing += " pawn";
                if (_fJitterer == null) missing += " jitterer";
                if (_fFootprintMaker == null) missing += " footprintMaker";
                if (_fBreathMoteMaker == null) missing += " breathMoteMaker";
                if (_fWaterRippleMaker == null) missing += " waterRippleMaker";
                if (missing.Length > 0)
                {
                    _drawerReflectOk = false;
                    RimLog.Warning(Prefix + " 纯视觉闸：Pawn_DrawTracker 上反射不到" + missing +
                                   " —— **不拆**，回退成整推 drawer：呼吸白气/雪地脚印/水花仍然是两份，" +
                                   "但抖动/倒地摆动/状态特效照常衰减（版本不匹配时会看到这一行）");
                    return false;
                }
                if (_fJitterer.FieldType != typeof(JitterHandler))
                {
                    _drawerReflectOk = false;
                    RimLog.Warning(Prefix + " 纯视觉闸：Pawn_DrawTracker.jitterer 的实际类型是 " +
                                   _fJitterer.FieldType.FullName + "（不是 Verse.JitterHandler）—— 不拆，回退整推");
                    return false;
                }
                _drawerReflectOk = true;
                RimLog.Message(Prefix + " 纯视觉闸：反射就绪 pawn/jitterer(" + _fJitterer.FieldType.Name +
                               ")/footprintMaker(" + _fFootprintMaker.FieldType.Name +
                               ")/breathMoteMaker(" + _fBreathMoteMaker.FieldType.Name +
                               ")/waterRippleMaker(" + _fWaterRippleMaker.FieldType.Name + ")");
                return true;
            }
            catch (Exception e)
            {
                _drawerReflectOk = false;
                RimLog.Warning(Prefix + " 纯视觉闸：反射 Pawn_DrawTracker 失败 —— 不拆，回退整推：" + e.Message);
                return false;
            }
        }

        /// <summary>
        /// 拆开推：`jitterer` + `leaner` + `renderer` 推，`footprintMaker` / `breathMoteMaker` /
        /// `waterRippleMaker` **一次都不推**。
        ///
        /// 返回 false = 反射不全，**调用方必须退回 `drawer.ProcessPostTickVisuals(...)`**（降级，
        /// 见文件头 5)。返回 true = 本次已经按拆分语义推完了。
        ///
        /// 守卫逐字对齐原版 `Verse/Pawn_DrawTracker.cs:55 if (pawn.Spawned)`：没 spawn 的人一个
        /// 子对象都不推，和原版一致（原版也不会推）。
        /// </summary>
        private static bool TryPushSplit(Pawn p, Pawn_DrawTracker drawer, int ticksPassed)
        {
            if (!EnsureDrawerReflection())
            {
                return false;
            }
            if (drawer == null)
            {
                return true;
            }
            if (p == null || !p.Spawned)
            {
                _drawerSplitOk++;
                return true;
            }
            JitterHandler jitter = _fJitterer.GetValue(drawer) as JitterHandler;
            if (jitter != null)
            {
                jitter.ProcessPostTickVisuals(ticksPassed);
                _pushJitter++;
            }
            if (drawer.leaner != null)
            {
                drawer.leaner.ProcessPostTickVisuals(ticksPassed);
                _pushLeaner++;
            }
            if (drawer.renderer != null)
            {
                drawer.renderer.ProcessPostTickVisuals(ticksPassed);
                _pushRenderer++;
            }
            // 下面三个字段只为"计数"而取：本文件**从不调用**它们的 ProcessPostTickVisuals。
            // 拿它们的内容纯属证伪用 —— 计数涨说明原版这一刻确实会推、而我们没推。
            // 注意：这里不读它们就不知道它们是否存在；读一次 object 引用，无副作用。
            if (_fFootprintMaker.GetValue(drawer) != null)
            {
                _skipFootprint++;
            }
            if (_fBreathMoteMaker.GetValue(drawer) != null)
            {
                _skipBreath++;
            }
            if (_fWaterRippleMaker.GetValue(drawer) != null)
            {
                _skipRipple++;
            }
            _drawerSplitOk++;
            return true;
        }

        /// <summary>
        /// 镜像图上把 `Pawn_DrawTracker.ProcessPostTickVisuals` 拆开；非镜像图放行原版，一个字都不动。
        /// 返回 false = 跳过原版（三件套不再本地生成）。
        ///
        /// 两条本地入口都经过这里：
        ///   · 视野内：`Map.MapUpdate → PostTickVisuals → Pawn.ProcessPostTickVisuals → Drawer.…`
        ///     （`MapMirror` 掐的是 `MapPostTick`，不是 `MapUpdate`，见文件头 5)a)）
        ///   · 视野外：本文件 `AdvanceVisuals` 直接调 `TryPushSplit`（不走 Harmony，省一次分派）
        /// </summary>
        public static bool Prefix_DrawerPostTickVisuals(Pawn_DrawTracker __instance, int ticksPassed)
        {
            try
            {
                // 没有镜像图时这一步只有一次 int 比较就返回 —— 单人/非联机零代价。
                if (__instance == null || MapMirror.MirrorCount == 0)
                {
                    return true;
                }
                if (!EnsureDrawerReflection())
                {
                    return true; // 降级：原版全推（三件套双份，但抖动照常衰减）
                }
                Pawn p = _fDrawerPawn.GetValue(__instance) as Pawn;
                if (p == null || !p.Spawned)
                {
                    return true;
                }
                Map map = p.Map;
                if (map == null || !MapMirror.IsMirror(map))
                {
                    return true;
                }
                _drawerPrefixHits++;
                return !TryPushSplit(p, __instance, ticksPassed);
            }
            catch (Exception e)
            {
                _drawerPrefixErrors++;
                if (_drawerPrefixErrors == 1)
                {
                    RimLog.Warning(Prefix + " 纯视觉闸 prefix 出错（首次，放行原版；三件套会双份）：" + e.Message);
                }
                return true;
            }
        }

        /// <summary>
        /// 视野内由 MapUpdate 的 PostTickVisuals 负责（那张图 MapUpdate 没被掐）；
        /// 这里只补视野外，避免同一帧推两次。
        /// </summary>
        private static void AdvanceVisuals(Map map, int ticksPassed)
        {
            try
            {
                if (map.mapPawns == null)
                {
                    return;
                }
                CellRect view = CellRect.Empty;
                bool haveView = false;
                try
                {
                    if (Find.CameraDriver != null)
                    {
                        // 与 PostTickVisuals 同一口径：ExpandedBy(3)
                        view = Find.CameraDriver.CurrentViewRect.ExpandedBy(3);
                        haveView = true;
                    }
                }
                catch (Exception)
                {
                    haveView = false;
                }
                IReadOnlyList<Pawn> all = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < all.Count; i++)
                {
                    Pawn p = all[i];
                    if (p == null || p.Destroyed || p.Dead || p.Suspended)
                    {
                        continue;
                    }
                    bool inView = haveView && view.Contains(p.Position);
                    if (!inView)
                    {
                        Pawn_DrawTracker drawer = p.Drawer;
                        if (drawer != null)
                        {
                            // 拆开推（缺陷 5）：jitterer / leaner / renderer 照推，
                            // footprintMaker / breathMoteMaker / waterRippleMaker 一律不推 ——
                            // 那三样由 91 号 KindFleck 从图主那边转过来，本地再推就是第二份。
                            if (!TryPushSplit(p, drawer, ticksPassed))
                            {
                                // 降级：反射不全时退回整推。会变成三件套双份，但抖动能衰减。
                                // 注意不会递归：`ProcessPostTickVisuals` 的 prefix 里
                                // `EnsureDrawerReflection()` 已经缓存为 false → 直接 return true 放行原版。
                                _drawerSplitFallback++;
                                drawer.ProcessPostTickVisuals(ticksPassed);
                            }
                            _pawnsTouched++;
                        }
                    }
                    // 朝向：这一句现在是被"朝向闸"接住的 —— 镜像图上 `UpdateRotation` 整体跳过，
                    // 前缀会把流里的朝向写回去（见文件末尾的 Prefix_MirrorRotation）。
                    // 留着这一句的理由：旋转那一路在原版里本来就**不判视野**
                    // （`Verse/Pawn.cs:1739-1749`：viewRect 只挡 Drawer，rotationTracker 无条件调），
                    // 而 `Map.MapUpdate → postTickVisuals` 对每张图每 tick 都跑一遍；这里再走一次是幂等的，
                    // 万一哪天 MapUpdate 那一路对镜像图被掐了，朝向也不会停在这一帧。
                    if (p.rotationTracker != null)
                    {
                        p.rotationTracker.ProcessPostTickVisuals(ticksPassed);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror visual advance failed: " + e.Message);
            }
        }

        /// <summary>
        /// 按 tick 推进全部纯视觉粒子。`ticks` = 距上一帧过了几个游戏 tick（正常 1x/60fps 就是 1，
        /// 3x 速度或掉帧时会更大）—— 原版 `TickManager.DoSingleTick` 也是一帧内连跑 `ticks` 次，
        /// 所以"一帧内连续补推 ticks 次"和原版语义逐字一致，不是取巧。
        ///
        /// **推进与销毁判定分不开**（见文件头 4)）：三者都是同一个方法里既推位移又判死。
        /// 这里能做的是把唯一的大头开销（O(全图 Thing) 的 `spawnedThings` 扫描）压在**每帧一次**，
        /// 而把 O(粒子数) 的推进按 ticks 次循环。
        /// </summary>
        private static void AdvanceParticles(Map map, int ticks, int now)
        {
            AdvanceMotes(map, ticks, now);
            AdvanceGametimeFlecks(map, ticks);
            AdvanceEffecters(map, ticks);
            AdvanceProjectiles(map, now);
        }

        /// <summary>
        /// 91 号 subtype 10 的**纯视觉**弹丸：这里只做"到期摘掉"，位置/朝向全部在绘制那一刻由
        /// 原版 `Projectile.ExactPosition / DrawAt` 从字段算出来（见 VisualRebuild 第 9 节）。
        ///
        /// **"提前消失"不在这里**：那条走 91 号 subtype 11（v4），在收包时由
        /// `VisualRebuild.BuildProjectileEnd → MirrorProjectiles.End` 按 `seq` 立刻摘掉，
        /// 不等 ticksToImpact。本方法只管"没收到 end 的那一发"按本地时间轴到期。
        ///
        /// **绝不调 `Projectile.Tick / TickInterval`**：那两个方法里有命中结算、`TakeDamage`、
        /// `GenExplosion`、`Rand.Chance`（反编译依据写在 VisualRebuild 第 9 节的开头）。
        /// 所以这里连反射都不需要，只有一句减法。
        ///
        /// 代价：O(在飞的弹丸数)，通常个位数；**没有**任何全图扫描。图主疯狂发射时由
        /// `MirrorProjectiles.MaxShotsPerTile`（每块地 256 发）兜住上限。
        /// </summary>
        private static void AdvanceProjectiles(Map map, int now)
        {
            try
            {
                VisualRebuild.MirrorProjectiles.Advance(map, now);
            }
            catch (Exception e)
            {
                if (_projAdvanceErrors++ == 0)
                {
                    RimLog.Warning(Prefix + " mirror projectiles: advance failed (first): " + e.Message);
                }
            }
        }

        private static int _projAdvanceErrors;

        /// <summary>
        /// Mote：镜像图 TickList 被掐 ⇒ `Thing.DoTick -> Mote.Tick` 不跑，这里补上。
        ///
        /// **代价（务必先读再动这段）**：
        ///   Mote 不在 `map.listerThings` 里（`Verse/ListerThings.cs:309-320`：`ThingCategory.Mote`
        ///   被 `EverListable` 挡掉），也没有任何"每图 Mote 列表"的公开入口，所以唯一可靠的枚举方式
        ///   就是线性扫 `map.spawnedThings`（一张成熟基地的 250x250 图上万个 Thing）。
        ///   这个扫描是 O(全图 Thing)，不是 O(Mote)，所以它放在**每帧一次**，绝不按 `ticks` 重复。
        ///   闸门两道：
        ///     1) `map.moteCounter.MoteCount == 0` 直接返回。计数由 `Mote.SpawnSetup` / `Mote.DeSpawn`
        ///        维护（`Verse/MoteCounter.cs`），正常情况下是准的；等于 0 时确实没有 Mote 要推。
        ///     2) 计数漂移保险：每 600 tick 无论计数多少强制扫一次，防止某个 mod 绕开 `Mote.DeSpawn`
        ///        把计数留在 0，导致粒子冻住 + 水池灌满（那就是原来那个 bug 的另一种死法）。
        ///   量级实测（本机 .NET 10 x64，同形状合成基准 `ScanBench`，遍历 List&lt;Thing&gt; + `as Mote`
        ///   + Destroyed 判定，2000 次取均值）：
        ///     things=3,000  → 13.7 µs/次 → 60fps 下 0.82 ms/s ≈ 0.08% 单核
        ///     things=8,000  →  9.0 µs/次 → 60fps 下 0.54 ms/s ≈ 0.05% 单核
        ///     things=20,000 → 25.1 µs/次 → 60fps 下 1.51 ms/s ≈ 0.15% 单核
        ///   反射 invoke 本身实测 12.5 ns/次，250 个 Mote × 60 tick/s = 0.19 ms/s ≈ 0.02% 单核。
        ///   两者合计 &lt; 0.2% 单核，且**只在图上有粒子时**才发生（没有粒子时第一个闸门就返回）。
        ///   真实地图上的 `spawnedThings` 规模没有实测样板，上面的 3k/8k/20k 是参照量级。
        ///
        /// 为什么用反射调 `Mote.Tick`：它是 `protected virtual`，没有公开入口。
        /// 已实测（.NET 10 / CoreCLR）`MethodInfo.Invoke` 在虚方法上会分派到最派生 override，
        /// 所以 `MoteThrown` 的 `TimeInterval` 覆盖会被走到，不是只跑基类空壳。
        /// 取不到方法就退化成"只按 Lifespan 判死"（至少不泄漏水池），并记一行警告。
        /// </summary>
        private static void AdvanceMotes(Map map, int ticks, int now)
        {
            try
            {
                if (map.spawnedThings == null)
                {
                    return;
                }
                MoteCounter counter = map.moteCounter;
                if (counter != null && counter.MoteCount == 0 && now - _lastForcedScanTick < LogEveryTicks)
                {
                    return;
                }
                EnsureMoteReflection();

                // 先拍快照：`Tick` 里会 `Destroy()` 并把 Mote 从 spawnedThings 摘掉，
                // 不能一边按索引遍历 ThingOwner 一边让它变短。
                MoteSnapshot.Clear();
                ThingOwner things = map.spawnedThings;
                int n = things.Count;
                for (int i = 0; i < n; i++)
                {
                    Mote m = things[i] as Mote;
                    if (m != null && !m.Destroyed)
                    {
                        MoteSnapshot.Add(m);
                    }
                }
                _lastForcedScanTick = now;

                int motes = MoteSnapshot.Count;
                _logMotes = motes;
                if (motes == 0)
                {
                    return;
                }
                _logExpected += (long)motes * ticks;

                // 每 tick 推一次：`Mote.Tick` 内部写死 `TimeInterval(1f / 60f)`，
                // 调用次数就是"经过了多少 1/60 秒"，少一次就慢 1/60 秒。
                for (int t = 0; t < ticks * TickInterval; t++)
                {
                    for (int i = motes - 1; i >= 0; i--)
                    {
                        Mote m = MoteSnapshot[i];
                        if (m == null || m.Destroyed)
                        {
                            continue;
                        }
                        _moteTicksApplied++;
                        _logApplied++;
                        try
                        {
                            if (_moteTick != null)
                            {
                                _moteTick.Invoke(m, NoArgs);
                            }
                            else if (m.def != null && m.def.mote != null && m.AgeSecs >= m.def.mote.Lifespan)
                            {
                                m.Destroy(DestroyMode.Vanish);
                            }
                        }
                        catch (Exception eMote)
                        {
                            _moteTickFailed++;
                            if (_moteTickFailed == 1)
                            {
                                RimLog.Warning(Prefix + " mirror particles: Mote.Tick threw (first): " + eMote);
                            }
                        }
                    }
                }
                MoteSnapshot.Clear();
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror particles motes failed: " + e.Message);
            }
            finally
            {
                MoteSnapshot.Clear();
            }
        }

        /// <summary>
        /// gametime Fleck：原版走 `Map.MapPostTick -> flecks.FleckManagerTick()`，镜像图这一条被掐
        /// （`MapMirror.cs:834` 把前缀挂在 MapPostTick 上）⇒ 永生在图上。
        /// `FleckSystemBase<T>.Tick()` 对每个 gametime fleck 调 `TimeInterval(1f / 60f, map)`
        /// （`Verse/FleckSystemBase\`1.cs:59`），同样是**按调用次数**推进，所以必须每 tick 一次。
        ///
        /// **realtime Fleck 不在这里补**：那一路走 `Map.MapUpdate -> flecks.FleckManagerUpdate()`
        /// （`Verse/Map.cs:1196`），用的是真实 `Time.deltaTime`，而镜像图的 `MapUpdate` 从来没被掐，
        /// 所以本来就是对的；再补一次会跑快一倍。
        /// </summary>
        private static void AdvanceGametimeFlecks(Map map, int ticks)
        {
            try
            {
                if (map.flecks == null)
                {
                    return;
                }
                for (int t = 0; t < ticks * TickInterval; t++)
                {
                    map.flecks.FleckManagerTick();
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror particles flecks failed: " + e.Message);
            }
        }

        /// <summary>
        /// maintained Effecter：`EffecterMaintainer.EffecterMaintainerTick()` 每次调用做两件事
        /// （`RimWorld/EffecterMaintainer.cs:45-61`）：`EffectTick(A, B)` 推进一次表现、`ticksLeft--`。
        /// 两条都是按调用次数算 ⇒ 10 tick 一次会让特效/音效长寿 10 倍并且慢放 10 倍。
        ///
        /// 说明一处"看起来像改了世界状态"的地方：`EffectTick` 经 `SubEffecter` 可能
        /// `MoteMaker`/`FleckMaker` 生成**纯视觉** Mote/Fleck（原版在真图上每 tick 同样会做）。
        /// 这只往表现层加东西，不动 hitpoint / 需求 / 物品 / 工作；本文件自己绝不主动 GenSpawn。
        /// 列表通常只有个位数条目，每 tick 一次的成本可忽略。
        /// </summary>
        private static void AdvanceEffecters(Map map, int ticks)
        {
            try
            {
                if (map.effecterMaintainer == null)
                {
                    return;
                }
                for (int t = 0; t < ticks * TickInterval; t++)
                {
                    map.effecterMaintainer.EffecterMaintainerTick();
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror particles effecters failed: " + e.Message);
            }
        }

        /// <summary>
        /// 验收用：每 600 游戏 tick（1x 下 10 秒）一行
        /// `[PeaceOrWar] mirror visual: tick rate=1.00/tickInterval=1 passed=600 motes=12`。
        /// `rate` = 实际 `Mote.Tick` 调用次数 / (粒子数 × 经过 tick 数)。
        /// 期望 1.00；修前是 0.10。窗口内死掉的粒子会被跳过，所以略低于 1.00 是正常的。
        /// </summary>
        private static void LogRate(int passed)
        {
            _logTicks += passed;
            if (_logTicks < LogEveryTicks)
            {
                return;
            }
            double rate = _logExpected <= 0 ? 0.0 : (double)_logApplied / _logExpected;
            RimLog.Message(Prefix + " mirror visual: tick rate=" + rate.ToString("F2") +
                           "/tickInterval=" + TickInterval + " passed=" + _logTicks +
                           " motes=" + _logMotes);
            // S3 的验收行：只有真的画过弹丸才打（没有 91 号 subtype 10 进来的单机零噪音）。
            if (VisualRebuild.MirrorProjectiles.Any())
            {
                RimLog.Message(Prefix + " mirror projectiles: " + VisualRebuild.MirrorProjectiles.Stats());
            }
            // 缺陷 5 的验收行（累计值，单调涨）。**不看画面**就靠这一行：
            //   · `split` 涨 = 拆分真的在跑；`fallback` 必须**始终为 0**（>0 说明反射不全，
            //     三件套又回到双份了，前面应该已经有一行 Warning 说明缺哪个字段）；
            //   · `pushed(jitter/leaner/renderer)` 三个数同步涨 = 抖动/倒地摆动没被饿死；
            //   · `skipped(fp/breath/ripple)` 三个数同步涨 = 这三样确实被拦住了（"原版本来会推 N 次，
            //     我们推了 0 次"）。三个数的比例应约等于 1:1:1（每个人各一份子对象）。
            RimLog.Message(Prefix + " mirror visuals split: drawerPrefix=" + _drawerPrefixHits +
                           " split=" + _drawerSplitOk + " fallback=" + _drawerSplitFallback +
                           " pushErrors=" + _drawerPrefixErrors +
                           " pushed(jitter/leaner/renderer)=" + _pushJitter + "/" + _pushLeaner + "/" + _pushRenderer +
                           " skipped(fp/breath/ripple)=" + _skipFootprint + "/" + _skipBreath + "/" + _skipRipple);
            _logTicks = 0;
            _logApplied = 0;
            _logExpected = 0;
        }

        /// <summary>
        /// 手工/调试用的累计计数快照（**当前全库没有调用点**，本次只在输出里多加了
        /// rotationSkipped / rotationFixed 两个数）。它不是挂载入口、没有补丁依赖它，
        /// 留着是为了控制台/调试器里能随时手叫一次；常规验收看的是 LogRate 那行和朝向的行。
        /// 2026-12-08 自查时确认过这一点，别把它当成"漏挂"。
        /// </summary>
        internal static void LogStats()
        {
            RimLog.Message(Prefix + " mirror visual tick: pawnsTouched=" + _pawnsTouched +
                           " moteTicksApplied=" + _moteTicksApplied + " moteTickFailed=" + _moteTickFailed +
                           " rotationSkipped=" + _rotSkipped + " rotationFixed=" + _rotFixed +
                           " drawerPrefix=" + _drawerPrefixHits + " split=" + _drawerSplitOk +
                           " fallback=" + _drawerSplitFallback +
                           " pushed(jitter/leaner/renderer)=" + _pushJitter + "/" + _pushLeaner + "/" + _pushRenderer +
                           " skipped(fp/breath/ripple)=" + _skipFootprint + "/" + _skipBreath + "/" + _skipRipple);
        }

        // ---- 朝向闸（缺陷 3，2026-12-08 用户实测）----------------------------------------
        //
        // 现场：镜像图上被征召的人走路不转向，全员朝南 = 面向镜头。
        //
        // 根因（反编译 1.7.5028 rev893 的 Assembly-CSharp.dll，Verse/Pawn_RotationTracker.cs:19-67）：
        //
        //     public void UpdateRotation()
        //     {
        //         if (pawn.Destroyed) return;
        //         if (pawn.kindDef.useFixedRotation) { pawn.Rotation = pawn.kindDef.fixedRotation; }
        //         else
        //         {
        //             if (pawn.jobs.HandlingFacing || ...) return;
        //             if (pawn.stances.curStance is Stance_Busy ...) { ...; return; }
        //             if (pawn.pather.Moving) { ...FaceAdjacentCell(pawn.pather.nextCell); return; }
        //             if (pawn.jobs.curJob != null) { ... FaceTarget(target); }
        //             if (pawn.Drafted) { pawn.Rotation = Rot4.South; }        ← 就是这一句（:60-63）
        //         }
        //     }
        //
        // 镜像端的这个 pawn 不 tick：`pather.Moving` 恒 false、`jobs.curJob` 恒 null
        // （本地命令被 PawnOrder 拦下来发走了，一个 job 都不落），于是每一 tick 都掉到最后一句，
        // 把 MirrorStream.ApplyState 刚写好的朝向（`p.Rotation = new Rot4(rot)`）改回 South。
        //
        // **为什么必须在 UpdateRotation 自己身上拦**：推这一下的不止本文件。
        //   `Verse/Pawn.cs:1739-1749`  public void ProcessPostTickVisuals(int ticksPassed, CellRect viewRect)
        //   { ... rotationTracker.ProcessPostTickVisuals(ticksPassed); }   ← 只对 Drawer 判视野，旋转不判
        //   `Verse/Map.cs:1161`       MapUpdate() 里 postTickVisuals.ProcessPostTickVisuals();
        // 而 MapMirror 掐掉的是 MapPostTick，不是 MapUpdate（见 MapMirror.cs 里那段
        // "MapPreTick / TickList.Tick / MapPostTick" 的注释），所以**全图每个 pawn 每 tick 都会被推一次**。
        // 只在本文件里少推一次没用，必须让 `UpdateRotation` 在镜像图上整体不干活。
        //
        // 修法：镜像图上 `UpdateRotation` 直接 return false（跳过本体），朝向只认流里那一份
        // （MirrorStream.ApplyState 每包写一次 + 记一份到 StreamedRotation，见那边的注释）。于是：
        //   · 走路：图主的 UpdateRotation 走 `pather.Moving` 分支算出运动方向，流把结果送过来 ⇒ 这边一致，
        //     朝向跟着运动方向；
        //   · 站定 + 征召：图主那边同样掉到最后一句 South，送过来还是 South ⇒ 仍然是原版行为（朝南）；
        //   · 视野外：流是按包写的，跟视野无关 ⇒ 上一轮"视野外朝向永不更新"的修复没有回退。
        //
        // 明确不做：不碰 pather / jobs / stances，不伪造 job、不 tick 任何人；唯一的写操作是把
        // `pawn.Rotation` 写成**流里那个值**（这一步和 MirrorStream.ApplyState 里那一行是同一个语义，
        // 只是补在"被人改写之后"，所以画面上一帧都不会闪成 South）。
        private static long _rotSkipped;
        private static long _rotFixed;
        private static int _rotPatchFailures;
        private static bool _patchesDone;
        private static long _rotLogLastMs = -100000L;

        /// <summary>每个人上一次记进日志的流朝向，只用来判"变化时打一行"。</summary>
        private static readonly Dictionary<int, int> RotLastLogged = new Dictionary<int, int>();

        /// <summary>
        /// 挂载入口。**调用点只有一处**：`Bootstrap.cs` 的静态构造里，
        /// `PeaceOrWar.Net.MirrorStream.RegisterPatches(harmony);` 的下一行
        /// `PeaceOrWar.Net.MirrorVisualTick.RegisterPatches(harmony);`。
        ///
        /// 2026-12-08 验收教训：原来它是嵌套在 `MirrorStream.RegisterPatches` **末尾**调用的，
        /// 而那个方法有一长串步骤，前面任何一步没被接住异常，这一挂就跟着消失，日志里只少一行、
        /// 看不出因果（验收方按"有没有调用点"排查时也因此判成"没挂上"）。现在与别的
        /// RegisterPatches 平级，位置固定、一行 grep 就能定位。
        /// 这个方法自己不打文件级日志，挂没挂上靠它成功时那一行
        /// `[PeaceOrWar] 朝向补丁：挂在 Verse.Pawn_RotationTracker.UpdateRotation 上（prefix）`，
        /// 以及 Bootstrap 里的 `patch probe: Pawn_RotationTracker.UpdateRotation mine=True`
        /// 两处对照（前者=我调了 Patch，后者=Harmony 补丁表里真有）。
        /// </summary>
        internal static void RegisterPatches(Harmony harmony)
        {
            if (_patchesDone)
            {
                return;
            }
            _patchesDone = true;
            // 缺陷 5：纯视觉三件套的本地生成闸。独立方法、独立 try/catch，挂了也不影响下面的朝向闸。
            RegisterDrawerSplitPatch(harmony);
            // S3：镜像图上那几发"只画不算"的弹丸（91 号 subtype 10）的绘制口。
            // 同样独立 try/catch —— 挂不上只是"看不到子弹飞"，不影响别的。
            RegisterProjectileDrawPatch(harmony);
            try
            {
                MethodInfo target = AccessTools.Method(typeof(Pawn_RotationTracker), "UpdateRotation");
                if (target == null)
                {
                    RimLog.Error(Prefix + " mirror rotation: Verse.Pawn_RotationTracker.UpdateRotation 找不到 —— " +
                                 "镜像图上被征召的人会一直朝南（缺陷 3 没修上）");
                    return;
                }
                harmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(MirrorVisualTick), nameof(Prefix_MirrorRotation)));
                RimLog.Message(Prefix + " 朝向补丁：挂在 Verse.Pawn_RotationTracker.UpdateRotation 上（prefix）" +
                               " —— 镜像图上朝向只认流，不再本地重算（否则征召的人恒朝南）");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror rotation: 补丁挂载失败，镜像图上被征召的人会一直朝南：" + e);
            }
        }

        /// <summary>
        /// 缺陷 5 的挂载点：`Verse.Pawn_DrawTracker.ProcessPostTickVisuals`（prefix）。
        ///
        /// 为什么非要挂在这个方法身上：它是"三件套纯视觉"的**唯一**汇合处，而它有两个调用者
        /// （`Pawn.ProcessPostTickVisuals` 走 MapUpdate=视野内，本文件 `AdvanceVisuals`=视野外）。
        /// 白名单只允许改本文件，所以把闸放在这里，两条入口同时被接住。
        ///
        /// 挂不上 / 反射不全都**不影响**抖动衰减：prefix 放行原版 = 现状（三件套双份），
        /// 绝不会出现"抖动永不消失"。挂没挂上看这一行日志：
        /// `[PeaceOrWar] 纯视觉闸：挂在 Verse.Pawn_DrawTracker.ProcessPostTickVisuals 上（prefix）`
        /// </summary>
        private static void RegisterDrawerSplitPatch(Harmony harmony)
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(Pawn_DrawTracker), "ProcessPostTickVisuals");
                if (target == null)
                {
                    RimLog.Error(Prefix + " 纯视觉闸：Verse.Pawn_DrawTracker.ProcessPostTickVisuals 找不到 —— " +
                                 "呼吸白气/雪地脚印/水花在镜像图上会和图主转发过来的那份叠成两份（缺陷 5 没修上）");
                    return;
                }
                harmony.Patch(target,
                    prefix: new HarmonyMethod(typeof(MirrorVisualTick), nameof(Prefix_DrawerPostTickVisuals)));
                RimLog.Message(Prefix + " 纯视觉闸：挂在 Verse.Pawn_DrawTracker.ProcessPostTickVisuals 上（prefix）" +
                               " —— 镜像图上只推 jitterer/leaner/renderer；" +
                               "footprintMaker/breathMoteMaker/waterRippleMaker 由 91 号 KindFleck 转过来，本地不再生成");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " 纯视觉闸：补丁挂载失败，三件套会继续双份（缺陷 5 没修上）：" + e);
            }
        }

        /// <summary>
        /// S3 的挂载点：`Verse.DynamicDrawManager.DrawDynamicThings()`（postfix）。
        ///
        /// ---- 为什么画在这里（反编译 1.7.5028 取证）--------------------------------------------
        /// `Verse/Map.cs:77386`（`Map.Draw()`，被 `Verse/Root_Play.Update` → `CurrentMap.Draw()` 调）
        /// 里这一段是**只有当前图**才会跑的：
        ///     if (drawingMap &amp;&amp; Find.CurrentMap == this)
        ///     { … mapDrawer.DrawMapMesh(); dynamicDrawManager.DrawDynamicThings(); … }
        /// 也就是说：挂 `DrawDynamicThings` 的 postfix，天然就是"这张图正在被画、而且画完了全部
        /// dynamic thing（人 / 物品 / 建筑上的动态件）"，既不用自己判当前图，也不会给没人看的图做无用功。
        ///
        /// 为什么不自己 Spawn 一颗真弹丸让它被原版画：镜像图不 tick 是真的，但 Spawn 会同时把它
        /// 塞进 `listerThings / thingGrid / spawnedThings / dynamicDrawManager`（→ 可选、可交互、
        /// 会被镜面流当成本地图的东西）并且进存档。见 VisualRebuild 第 9 节。
        ///
        /// `___map` 是 `DynamicDrawManager` 的 **private** 字段（`private Map map;`，同一个类里
        /// `DrawDynamicThings` 自己就在读它：`if (!DebugViewSettings.drawThingsDynamic || map.Disposed) return;`），
        /// 公开 API 里没有 map 访问口，只能按 Harmony 的 `___字段名` 注入。
        /// </summary>
        private static void RegisterProjectileDrawPatch(Harmony harmony)
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(DynamicDrawManager), "DrawDynamicThings");
                if (target == null)
                {
                    RimLog.Error(Prefix + " mirror projectiles: Verse.DynamicDrawManager.DrawDynamicThings 找不到 —— " +
                                 "镜像图上不会画任何弹丸（91 号 subtype 10 收得到、画不出来）");
                    return;
                }
                harmony.Patch(target,
                    postfix: new HarmonyMethod(typeof(MirrorVisualTick), nameof(Postfix_DrawDynamicThings)));
                RimLog.Message(Prefix + " 弹丸绘制：挂在 Verse.DynamicDrawManager.DrawDynamicThings 上（postfix）" +
                               " —— 镜像图上只画 91 号 subtype 10 转来的弹丸，不 Spawn、不 Tick、不结算命中");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror projectiles: 弹丸绘制补丁挂载失败（镜像图上不会有子弹飞）：" + e);
            }
        }

        /// <summary>
        /// 只对镜像图 + 只画"别人告诉我的"弹丸。原版那张正在算的图一个字都不动 —— `MapMirror.IsMirror`
        /// 为假时直接返回，连弹丸表都不查。
        /// </summary>
        public static void Postfix_DrawDynamicThings(DynamicDrawManager __instance, Map ___map)
        {
            try
            {
                Map map = ___map;
                if (map == null || map.Disposed || !MapMirror.IsMirror(map))
                {
                    return;
                }
                VisualRebuild.MirrorProjectiles.Draw(map);
            }
            catch (Exception e)
            {
                if (_projDrawErrors++ == 0)
                {
                    RimLog.Warning(Prefix + " mirror projectiles: draw failed (first): " + e.Message);
                }
            }
        }

        private static int _projDrawErrors;

        /// <summary>
        /// 只对镜像图上的 pawn 生效；返回 false = 跳过原版 UpdateRotation。
        /// 非镜像图（本机真正在算的图）一个字都不动，原版行为逐字保留。
        /// </summary>
        public static bool Prefix_MirrorRotation(Pawn ___pawn)
        {
            try
            {
                Pawn p = ___pawn;
                if (p == null)
                {
                    return true;
                }
                Map map = p.Spawned ? p.Map : null;
                if (map == null || !MapMirror.IsMirror(map))
                {
                    return true;
                }
                _rotSkipped++;
                int sent;
                if (MirrorStream.TryGetStreamedRotation(p.thingIDNumber, out sent))
                {
                    int applied = p.Rotation.AsInt;
                    if (applied != sent)
                    {
                        // 有人（其它 mod / 原版的某条路）刚把朝向改掉了，把它交回给流里的值。
                        p.Rotation = new Rot4(sent);
                        _rotFixed++;
                    }
                    LogRotation(p, sent, applied);
                }
                // 镜像端没有本地算的朝向可言 —— 一律不重算。
                return false;
            }
            catch (Exception e)
            {
                _rotPatchFailures++;
                if (_rotPatchFailures == 1)
                {
                    RimLog.Warning(Prefix + " mirror rotation gate failed (first time, passing through to vanilla): " +
                                   e.Message);
                }
                return true;
            }
        }

        /// <summary>
        /// 验收用：`[PeaceOrWar] mirror rotation: id=… sent=… applied=…`。
        /// `sent` = 流里说的朝向（0 北 / 1 东 / 2 南 / 3 西），`applied` = 那一刻 pawn 身上实际的朝向。
        /// 只在**这个人收到的朝向变了**、或**实际值和流不一致（说明又被覆盖了）**时打；
        /// 全局最快 1 秒一行，避免几十个人一起刷屏。
        /// </summary>
        private static void LogRotation(Pawn p, int sent, int applied)
        {
            int last;
            bool changed = !RotLastLogged.TryGetValue(p.thingIDNumber, out last) || last != sent;
            bool mismatch = applied != sent;
            if (!changed && !mismatch)
            {
                return;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _rotLogLastMs < 1000L)
            {
                return;
            }
            _rotLogLastMs = now;
            if (RotLastLogged.Count > 4096)
            {
                RotLastLogged.Clear();
            }
            RotLastLogged[p.thingIDNumber] = sent;
            RimLog.Message(Prefix + " mirror rotation: id=" + p.thingIDNumber +
                           " sent=" + sent + " applied=" + applied +
                           " drafted=" + p.Drafted +
                           " fixed=" + _rotFixed + " skipped=" + _rotSkipped +
                           " name=" + (p.LabelShort ?? "?"));
        }
    }
}
