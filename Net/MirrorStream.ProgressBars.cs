using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace PeaceOrWar.Net
{
    internal static partial class MirrorStream
    {
        /// <summary>
        /// 原版算进度的那次调用（Verse.AI.ToilEffects.WithProgressBar 传进去的 progressGetter）。
        /// 这个补丁把它包一层：先算原版的、原样返回，顺手把"画出来的那个百分比"记下来。
        ///
        /// 为什么不去读 pawn.jobs.curDriver.ticksLeftThisToil：原版每个 job 算进度的方法都不一样
        /// （挖矿读目标残余耐久，割植物读 driver 私有字段 workDone），没有统一字段可读；
        /// 而这里拿到的就是原版当场喂给 MoteProgressBar.progress 的那个值，天然对齐。
        /// </summary>
        public static void Prefix_ToilProgressBar(Toil toil, TargetIndex ind, ref Func<float> progressGetter,
                                                  bool interpolateBetweenActorAndTarget, float offsetZ,
                                                  bool alwaysShow)
        {
            try
            {
                if (toil == null || progressGetter == null)
                {
                    return;
                }
                Func<float> original = progressGetter;
                progressGetter = delegate
                {
                    // 先按原版算。它抛异常就让它抛（那就是原版行为），只是我们别记脏数据。
                    float v = original();
                    try
                    {
                        RecordBar(toil, ind, v, interpolateBetweenActorAndTarget, offsetZ, alwaysShow);
                    }
                    catch
                    {
                    }
                    return v;
                };
                // 不管这个 pawn 是哪一派：只要它声明了进度条，就把原版那个委托存下来。
                // 别人家的部队原版不会去调它（ToilEffects.cs:127 的 Faction.OfPlayer 判据），
                // 我们自己调——同一个闭包、同一份公式，只是调用者换成我们。
                RememberGetter(toil, ind, original, interpolateBetweenActorAndTarget, offsetZ, alwaysShow);
            }
            catch
            {
                // 拦不住就退化成"没有进度条同步"，绝不能让补丁影响图主自己这一局。
            }
        }

        private static void RecordBar(Toil toil, TargetIndex ind, float pct, bool dual, float offsetZ, bool alwaysShow)
        {
            try
            {
                Pawn actor = toil != null ? toil.actor : null;
                if (actor == null)
                {
                    return;
                }
                Map map = actor.MapHeld;
                if (map == null || MapMirror.IsMirror(map))
                {
                    // 镜像图上没有 job 在跑，记下来也没意义；真图上的才发。
                    return;
                }
                // 原版挂条的位置（ToilEffects.cs:139-151）：
                //   目标无效 / 目标不在图上 → EffectTick(actor, Invalid)      → 条挂在人身上
                //   interpolate              → EffectTick(target, actor)       → 条在中点
                //   其它                      → EffectTick(target, Invalid)     → 条挂在目标身上
                Thing anchor = TargetThingOf(actor, ind);
                if (anchor == null)
                {
                    anchor = actor;
                }
                byte flags = BarShown;
                if (anchor != actor && dual)
                {
                    flags |= BarDual;
                }
                if (alwaysShow)
                {
                    flags |= BarAlways;
                }
                BarSample s;
                s.Pawn = actor;
                s.Pct = pct < 0f ? 0f : (pct > 1f ? 1f : pct);
                s.AnchorOwnerId = anchor == actor ? 0 : anchor.thingIDNumber;
                s.Flags = flags;
                s.OffsetZ = offsetZ;
                s.Ms = NowMs();
                BarByPawn[actor.thingIDNumber] = s;
            }
            catch
            {
                // 采样失败只意味着"这个人这一帧没有进度条"，绝不能把图主的 job 弄坏。
            }
        }

        private static Thing TargetThingOf(Pawn actor, TargetIndex ind)
        {
            try
            {
                if (actor == null || actor.CurJob == null || ind == TargetIndex.None)
                {
                    return null;
                }
                LocalTargetInfo t = actor.CurJob.GetTarget(ind);
                if (!t.IsValid || t.Thing == null || !t.Thing.Spawned)
                {
                    return null;
                }
                return t.Thing;
            }
            catch
            {
                // GetTarget 越界会抛；那就当"目标挂在人身上"处理。
                return null;
            }
        }

        private static bool EnsureBarHelpers()
        {
            try
            {
                if (_barHelperTried)
                {
                    return _jobDriverCurToil != null;
                }
                _barHelperTried = true;
                _jobDriverCurToil = AccessTools.Property(typeof(JobDriver), "CurToil");
                _plantWorkDone = AccessTools.Field(typeof(JobDriver_PlantWork), "workDone");
                if (_jobDriverCurToil == null || _plantWorkDone == null)
                {
                    RimLog.Warning(Prefix + " 进度条兜底公式不可用（JobDriver.CurToil=" +
                                    (_jobDriverCurToil == null ? "找不到" : "ok") + "，" +
                                    "JobDriver_PlantWork.workDone=" +
                                    (_plantWorkDone == null ? "找不到" : "ok") +
                                    "）。只有图主玩家自己派系的活会有条，" +
                                    "别人落在你图上的部队（原版不给它们起条）不会有。");
                    return false;
                }
                RimLog.Message(Prefix + " 进度条兜底公式就绪：JobDriver.CurToil / JobDriver_PlantWork.workDone 反射取得");
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " 进度条兜底公式初始化失败：" + e);
                return false;
            }
        }

        /// <summary>图主端：记下"这个 pawn 的这个 toil 声明过进度条"，连同原版那个委托。</summary>
        private static void RememberGetter(Toil toil, TargetIndex ind, Func<float> get, bool dual,
                                           float offsetZ, bool alwaysShow)
        {
            try
            {
                Pawn actor = toil != null ? toil.actor : null;
                if (actor == null || get == null)
                {
                    return;
                }
                BarGetter g = new BarGetter();
                g.Pawn = actor;
                g.Toil = toil;
                g.Get = get;
                g.Ind = ind;
                g.Dual = dual;
                g.OffsetZ = offsetZ;
                g.AlwaysShow = alwaysShow;
                g.Ms = NowMs();
                BarGetters[actor.thingIDNumber] = g;
            }
            catch
            {
                // 登记失败只意味着"这个人这一轮没有进度条"，不能让图主的 job 出问题。
            }
        }

        /// <summary>
        /// 图主端：把"这个 toil 已经不是他的 curToil 了"或"人没了"的条目丢掉。
        /// 判据用原版当场的关系（curDriver.CurToil），不用时间猜——长活干十分钟也不会被误收。
        /// </summary>
        private static void SweepGetters(long nowMs)
        {
            try
            {
                if (nowMs - _barGetterSweepMs < BarSweepEveryMs)
                {
                    return;
                }
                _barGetterSweepMs = nowMs;
                if (BarGetters.Count == 0)
                {
                    return;
                }
                List<int> gone = null;
                foreach (KeyValuePair<int, BarGetter> pair in BarGetters)
                {
                    BarGetter g = pair.Value;
                    bool dead = g == null || g.Pawn == null || g.Pawn.Destroyed || g.Pawn.Dead;
                    if (!dead)
                    {
                        Toil cur = null;
                        try
                        {
                            if (g.Pawn.jobs != null && g.Pawn.jobs.curDriver != null && _jobDriverCurToil != null)
                            {
                                cur = _jobDriverCurToil.GetValue(g.Pawn.jobs.curDriver) as Toil;
                            }
                        }
                        catch
                        {
                        }
                        dead = cur == null || cur != g.Toil;
                    }
                    if (dead)
                    {
                        if (gone == null)
                        {
                            gone = new List<int>();
                        }
                        gone.Add(pair.Key);
                    }
                }
                if (gone != null)
                {
                    for (int i = 0; i < gone.Count; i++)
                    {
                        BarGetters.Remove(gone[i]);
                    }
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// 兜底：这个人**不是图主玩家派系**的时候（比如对面落在我图上的部队），
        /// 原版根本不会给它起条（ToilEffects.WithProgressBar 里第一句就是
        /// if (toil.actor.Faction == Faction.OfPlayer)，ToilEffects.cs:130），
        /// 于是我们也拿不到"画出来的值"。
        ///
        /// 这里只对**确认有进度条**的两个原版 driver 用它们的原版公式现算，不猜：
        ///   · JobDriver_Mine       —— 1 - MineTarget.HitPoints / MaxHitPoints（JobDriver_Mine.cs:97）
        ///   · JobDriver_PlantWork  —— workDone / plant.def.plant.harvestWork（JobDriver_PlantWork.cs:121）
        /// 两个 driver 的"干活 toil"都设成 defaultCompleteMode = Never（Mine.cs:96、PlantWork.cs:119），
        /// 而走路那个 Goto 不是 —— 所以用这个当"现在正干着活"的判据，
        /// 免得人家还在走过去的时候就画一条空条。
        ///
        /// 为什么不给所有 driver 用"1 - ticksLeftThisToil / defaultDuration"兜底：
        /// 原版一大堆 Toils_General.Wait(...) 根本没有条，套上去会在镜像上凭空多出条来，
        /// 那是另一种"和真图对不上"。
        /// </summary>
        private static bool ComputeDriverBar(Pawn p, out float pct, out Thing anchor, out bool dual,
                                            out float offsetZ, out bool alwaysShow)
        {
            pct = 0f;
            anchor = null;
            dual = false;
            offsetZ = -0.5f;
            alwaysShow = false;
            try
            {
                if (p == null || p.jobs == null || p.jobs.curDriver == null || !p.Spawned)
                {
                    return false;
                }
                if (!EnsureBarHelpers())
                {
                    return false;
                }
                Toil toil = _jobDriverCurToil.GetValue(p.jobs.curDriver) as Toil;
                if (toil == null)
                {
                    return false;
                }
                // 首选：这个 toil 自己声明过进度条 → 调原版那个委托。
                // 值跟图主屏幕上会画的完全一致（同一份公式），只是图主屏幕不会画
                // 非玩家派系的条，所以这里的调用由我们发起。
                BarGetter g;
                if (BarGetters.TryGetValue(p.thingIDNumber, out g) && g != null &&
                    g.Toil == toil && g.Pawn == p && g.Get != null)
                {
                    g.Ms = NowMs();
                    float v = g.Get();
                    if (v < 0f)
                    {
                        v = 0f;
                    }
                    if (v > 1f)
                    {
                        v = 1f;
                    }
                    pct = v;
                    Thing a = TargetThingOf(p, g.Ind);
                    anchor = a != null ? a : p;
                    dual = g.Dual && anchor != p;
                    offsetZ = g.OffsetZ;
                    alwaysShow = g.AlwaysShow;
                    _barGetterHits++;
                    long nowLog = g.Ms;
                    if (_barGetterHits == 1 || nowLog - _lastBarGetterLogMs >= 30000L)
                    {
                        _lastBarGetterLogMs = nowLog;
                        RimLog.Message(Prefix + " 进度条(原版委托)：pawn=" + p.thingIDNumber +
                                       " faction=" + (p.Faction != null ? p.Faction.Name : "null") +
                                       " driver=" + p.jobs.curDriver.GetType().Name +
                                       " pct=" + pct.ToString("F2") + " 累计 " + _barGetterHits);
                    }
                    return true;
                }
                if (toil.defaultCompleteMode != ToilCompleteMode.Never)
                {
                    return false;
                }
                JobDriver driver = p.jobs.curDriver;
                if (driver is JobDriver_Mine)
                {
                    Thing rock = TargetThingOf(p, TargetIndex.A);
                    if (rock == null || rock.MaxHitPoints <= 0)
                    {
                        return false;
                    }
                    pct = 1f - (float)rock.HitPoints / rock.MaxHitPoints;
                    anchor = rock;
                    dual = false;
                    return true;
                }
                if (driver is JobDriver_PlantWork)
                {
                    Thing plant = TargetThingOf(p, TargetIndex.A);
                    float workDone = (float)_plantWorkDone.GetValue(driver);
                    float total = plant != null && plant.def != null && plant.def.plant != null
                                      ? plant.def.plant.harvestWork
                                      : 0f;
                    if (total <= 0f)
                    {
                        return false;
                    }
                    pct = workDone / total;
                    anchor = plant ?? p;
                    dual = plant != null;   // 原版割植物是 interpolateBetweenActorAndTarget: true
                    return true;
                }
                // 走到这里 = 这个 driver 既没声明过进度条（BarGetters 里没有），也不在那两个
                // "确认有条"的原版 driver 之列 —— 原版本来就没有条。计数只为了验收时能回答
                // "这个人的活到底有没有条"（比如 JobDriver_Ingest 走的是委托路径，不该落在这里）。
                // 只在 CollectBars 里算：JobSync 会反射调这个方法去填它自己的 UI 表，
                // 那些调用不该污染这条计数。
                if (_inBarCollect)
                {
                    _barNoGetter++;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>把一条进度条编成 11 字节塞进包里；超编就跳过并（节流）报一次。</summary>
        private static void AppendBar(ref List<BarWire> list, int pawnId, float pct, int anchorOwnerId, byte flags,
                                      float offsetZ, long nowMs)
        {
            try
            {
                if (list == null)
                {
                    list = new List<BarWire>(4);
                }
                if (list.Count >= MaxBarsPerPacket)
                {
                    // 超编：这个人的条这一包带不上。宁可少画几条装饰，也不能让整包超 1023 字节
                    // （超了 LiteNetLib 直接抛，位置流一起死）。
                    _barSkipped++;
                    if (nowMs - _lastBarSkipLogMs >= 10000L)
                    {
                        _lastBarSkipLogMs = nowMs;
                        RimLog.Warning(Prefix + " 进度条超编：一包最多带 " + MaxBarsPerPacket +
                                       " 条，这一刻还有人在干活但没带上（累计跳过 " + _barSkipped +
                                       "）。人太多时会出现，位置流优先。");
                    }
                    return;
                }
                BarWire w;
                w.PawnId = pawnId;
                int p = Mathf.RoundToInt(pct * 255f);
                if (p < 0)
                {
                    p = 0;
                }
                if (p > 255)
                {
                    p = 255;
                }
                w.Pct = (byte)p;
                w.AnchorId = anchorOwnerId;
                w.Flags = flags;
                int z = Mathf.RoundToInt(offsetZ * 100f);
                if (z < -128)
                {
                    z = -128;
                }
                if (z > 127)
                {
                    z = 127;
                }
                w.OffsetZ100 = (sbyte)z;
                list.Add(w);
                _barSent++;
            }
            catch
            {
            }
        }

        internal static List<BarWire> CollectBars(Map map, List<Pawn> live, long nowMs)
        {
            // 游戏暂停时 job 不推进，原版那颗条就停在那儿（Mote 不 tick，也不会消失）。
            // 所以暂停时不按时间判新鲜度，否则这边一暂停、对面的条就闪没了。
            bool paused = false;
            try
            {
                paused = Find.TickManager != null && Find.TickManager.Paused;
            }
            catch
            {
            }
            // 显示口径（用户早就定过、原版也这样）：**谁的派系的小人的进度就展示给谁看**。
            // 所以图主**绝不发自己派系小人的条** —— 那不是给观看方看的，而且正是
            // "对面的人乱转圈"那条缺陷的根（见下面的长注释）。
            Faction mine = null;
            try
            {
                mine = Faction.OfPlayerSilentFail;
            }
            catch
            {
            }
            List<BarWire> list = null;
            HashSet<int> covered = null;
            int selfSkipped = 0;
            SweepGetters(nowMs);
            // 第一遍：图主端原版**真的画出来**的那些值（最准，任何 driver 都适用）。
            //
            // ⚠ 这一遍**按定义**只可能装着图主自己派系的人：原版那个 progressGetter 只在
            // `toil.actor.Faction == Faction.OfPlayer` 时才被调用（ToilEffects.cs:130），
            // 而 BarByPawn 只在那个委托被执行时才写（RecordBar，MirrorStream.cs:4416）。
            // 也就是说：**送出去的全是"对面的人"**。以前这里没有任何派系判断，于是
            //   ① 观看端收到一堆它根本不该显示的条（对面小人身上凭空多个条）；
            //   ② 这 24 个名额（MaxBarsPerPacket）被图主自己的殖民者占满，
            //      访客（= 观看方自己的小人，第二遍才算的那种）一个都挤不进来
            //      —— 这就是"自己小人吃东西没有进度条"。
            // 现在两遍都先过 mine 这一关：mine 的条不发，名额全留给访客。
            foreach (KeyValuePair<int, BarSample> pair in BarByPawn)
            {
                BarSample s = pair.Value;
                Pawn p = s.Pawn;
                if (p == null || p.Destroyed || p.Dead || p.MapHeld != map)
                {
                    continue;
                }
                if (mine != null && p.Faction == mine)
                {
                    // 图主自己的人：按显示口径不属于任何观看方，不发、也不占名额。
                    selfSkipped++;
                    continue;
                }
                if (!paused && nowMs - s.Ms > BarSampleKeepMs)
                {
                    // 这条活已经不在画了（job 结束 / 收工），不发。
                    continue;
                }
                AppendBar(ref list, p.thingIDNumber, s.Pct, s.AnchorOwnerId, s.Flags, s.OffsetZ, nowMs);
                if (covered == null)
                {
                    covered = new HashSet<int>();
                }
                covered.Add(p.thingIDNumber);
            }
            // 第二遍：原版**没给它们起条**的人（别人落在我图上的部队 = 观看方自己的小人）用原版
            // 委托/公式现算，只限确认有条的那几个 driver（见 ComputeDriverBar 的注释）。
            // **这一遍才是观看方真正要看的那批**，所以它必须拿到全部名额。
            if (live != null && EnsureBarHelpers())
            {
                _inBarCollect = true;
                try
                {
                    for (int i = 0; i < live.Count; i++)
                    {
                        Pawn p = live[i];
                        if (p == null || p.Destroyed || p.Dead || !p.Spawned || p.MapHeld != map)
                        {
                            continue;
                        }
                        if (mine != null && p.Faction == mine)
                        {
                            // 这一遍不记数：它遍历的是**全图所有人**，图主自己的几十个殖民者
                            // 每一轮都会走到这里（哪怕没在干活），记进来会把
                            // "自家人跳过" 这个验收数字冲成几十倍噪音。真正有意义的计数在第一遍。
                            continue;
                        }
                        if (covered != null && covered.Contains(p.thingIDNumber))
                        {
                            continue;
                        }
                        float pct;
                        Thing anchor;
                        bool dual;
                        float offsetZ;
                        bool alwaysShow;
                        if (!ComputeDriverBar(p, out pct, out anchor, out dual, out offsetZ, out alwaysShow))
                        {
                            continue;
                        }
                        int anchorId = anchor != null && anchor != p ? anchor.thingIDNumber : 0;
                        byte flags = (byte)(BarShown | (dual ? BarDual : 0) | (alwaysShow ? BarAlways : 0));
                        AppendBar(ref list, p.thingIDNumber, pct, anchorId, flags, offsetZ, nowMs);
                        _barFallbackUsed++;
                        if (_barFallbackUsed == 1)
                        {
                            RimLog.Message(Prefix + " 进度条兜底公式启用：图主不给这些人起条（原版按 Faction.OfPlayer 判，" +
                                           "ToilEffects.cs:130），改用原版公式现算。第一个：" + p.thingIDNumber +
                                           " faction=" + (p.Faction != null ? p.Faction.Name : "null") +
                                           " driver=" + p.jobs.curDriver.GetType().Name + " pct=" + pct.ToString("F2"));
                        }
                    }
                }
                finally
                {
                    _inBarCollect = false;
                }
            }
            _barSelfSkipped += selfSkipped;
            return list ?? EmptyBars;
        }

        /// <summary>
        /// 观看端：按这份名单更新/生成/收掉进度条 Mote。
        /// bars == null 表示"这一包没说进度条的事"（非末包、旧包、或采集失败）→ 一个都不动；
        /// 条的消失不靠对面再发一条"结束了"，靠 TickProgressBars 的超时清理。
        /// </summary>
        internal static void ApplyBars(int tile, Map map, List<BarWire> bars)
        {
            try
            {
                if (map == null || bars == null || bars.Count == 0)
                {
                    return;
                }
                Dictionary<int, Pawn> table = PawnsOf(tile);
                if (table == null || table.Count == 0)
                {
                    return;
                }
                int offset = MapMirror.OffsetOf(map);
                long now = NowMs();
                for (int i = 0; i < bars.Count; i++)
                {
                    BarWire bw = bars[i];
                    Pawn p;
                    if (!table.TryGetValue(bw.PawnId, out p) || p == null || p.Destroyed)
                    {
                        // 静默路径之一：**图里查不到这个人**（PawnsByTile 的键是图主端原始编号）。
                        // 原来这里什么都不记，于是"自己人没条"在日志上完全看不出来 —— 2026-12-09 加计数。
                        _barNoPawn++;
                        if (_barNoPawn == 1)
                        {
                            RimLog.Warning(Prefix + " 进度条：收到 pawn=" + bw.PawnId +
                                           " 的条，但本端人表里查不到他（表内键=图主原始编号）。" +
                                           "这一条会被丢掉 —— 若持续出现，看 `mirror stream: viewer attached … offset=` 那行对齐。");
                        }
                        continue;
                    }
                    if ((bw.Flags & BarShown) == 0)
                    {
                        BarMoteState off;
                        if (BarMotes.TryGetValue(p.thingIDNumber, out off))
                        {
                            DestroyBarMote(off);
                            BarMotes.Remove(p.thingIDNumber);
                        }
                        continue;
                    }
                    // 只看自己派系的人：原版就是这个逻辑（ToilEffects.cs:127 只给 Faction.OfPlayer 起条）。
                    // 镜像图上这个人若解析成了别人家的派系，就把条丢掉；解析不出来（null）则保留——
                    // 宁可多显示一条，也不能把自己人的条吞掉。
                    //
                    // 2026-12-09：这一道闸只是**第二道**。第一道在发端（CollectBars 的 mine 判断），
                    // 因为实测镜像图上"图主那 45 个殖民者的 Faction 解析出来是 null"
                    // （Player.log:7333 `byFaction=17:4,null:45,16:3,11:4`），
                    // 靠这一道挡不住他们 —— null 在这里是"放行"。
                    Faction mine = Faction.OfPlayer;
                    Faction his = p.Faction;
                    if (mine != null && his != null && his != mine)
                    {
                        BarMoteState foreign;
                        if (BarMotes.TryGetValue(p.thingIDNumber, out foreign))
                        {
                            DestroyBarMote(foreign);
                            BarMotes.Remove(p.thingIDNumber);
                        }
                        _barForeignSkipped++;
                        if (_barForeignSkipped == 1 || _barForeignSkipped % 2000 == 0)
                        {
                            RimLog.Message(Prefix + " 进度条只看自己派系：丢掉别人家的条 pawn=" + p.thingIDNumber +
                                           " his=" + his.Name + " 累计 " + _barForeignSkipped);
                        }
                        continue;
                    }
                    UpdateBarMote(tile, map, offset, p, bw, now);
                    _barApplied++;
                }
            }
            catch (Exception e)
            {
                _barMoteErrors++;
                if (_barMoteErrors == 1 || _barMoteErrors % 100 == 0)
                {
                    RimLog.Error(Prefix + " 应用进度条失败（累计 " + _barMoteErrors + " 次）：" + e.Message);
                }
            }
        }

        private static void UpdateBarMote(int tile, Map map, int offset, Pawn pawn, BarWire bw, long now)
        {
            try
            {
                int localId = pawn.thingIDNumber;
                BarMoteState st;
                if (!BarMotes.TryGetValue(localId, out st))
                {
                    st = new BarMoteState();
                    st.LastMs = now;
                    BarMotes[localId] = st;
                }
                if (st.Mote == null || st.Mote.Destroyed || st.Mote.Map != map)
                {
                    DestroyBarMote(st);
                    st.Mote = SpawnBarMote(map, pawn);
                    if (st.Mote == null)
                    {
                        return;
                    }
                }
                // 锚点：原版大多数工作的条挂在**目标**上（矿、树、手术台），
                // 只有 interpolate 的那几种才画在人和目标中间。锚点东西找不到（对面刚拆了）
                // 就退回挂人身上 —— 条还在，只是位置偏一格，总比"没有条"好。
                Thing anchor = pawn;
                if (bw.AnchorId != 0)
                {
                    Thing a = FindThingById(map, bw.AnchorId + offset);
                    if (a != null && !a.Destroyed && a.Spawned)
                    {
                        anchor = a;
                    }
                }
                st.Mote.Attach(new TargetInfo(anchor),
                               (bw.Flags & BarDual) != 0 ? new TargetInfo(pawn) : TargetInfo.Invalid);
                st.Mote.progress = bw.Pct / 255f;
                st.Mote.offsetZ = bw.OffsetZ100 / 100f;
                st.Mote.alwaysShow = (bw.Flags & BarAlways) != 0;
                // Maintain 只写 lastMaintainTick（Mote.Alpha 用），这里调一下免得万一有人
                // 给这颗 Mote 开了维护判据就被判成"没人管"。镜像图不 tick，本来也不会被清。
                st.Mote.Maintain();
                st.LastMs = now;
                st.Tile = tile;
            }
            catch (Exception e)
            {
                _barMoteErrors++;
                if (_barMoteErrors == 1 || _barMoteErrors % 100 == 0)
                {
                    RimLog.Error(Prefix + " 更新进度条失败（累计 " + _barMoteErrors + " 次）：" + e.Message);
                }
            }
        }

        private static MoteProgressBar SpawnBarMote(Map map, Pawn pawn)
        {
            try
            {
                IntVec3 cell = pawn.PositionHeld;
                if (!cell.IsValid || !cell.InBounds(map))
                {
                    return null;
                }
                // 原版那颗就是它：EffecterDefOf.ProgressBar → SubEffecter_ProgressBar
                // → moteDef Mote_ProgressBar（Data\Core\Defs\Effects\Effecter_WorkGeneral.xml、
                // Mote_Special.xml），thingClass = RimWorld.MoteProgressBar。
                ThingDef def = DefDatabase<ThingDef>.GetNamedSilentFail("Mote_ProgressBar");
                if (def == null)
                {
                    if (!_barDefMissingLogged)
                    {
                        _barDefMissingLogged = true;
                        RimLog.Error(Prefix + " 进度条画不出来：找不到 ThingDef Mote_ProgressBar。" +
                                     "观看端不会有进度条（图主端自己的还是原版那样）。");
                    }
                    return null;
                }
                MoteProgressBar mote = ThingMaker.MakeThing(def) as MoteProgressBar;
                if (mote == null)
                {
                    return null;
                }
                // 尺寸照原版 SubEffecter_ProgressBar.SubEffectTick：
                // MakeInteractionOverlay 先给 Scale=0.5，再 linearScale.x=0.68 / z=0.12（宽/高）。
                mote.Scale = 0.5f;
                mote.linearScale.x = 0.68f;
                mote.linearScale.z = 0.12f;
                GenSpawn.Spawn(mote, cell, map);
                _barMotesSpawned++;
                if (_barMotesSpawned == 1)
                {
                    RimLog.Message(Prefix + " 进度条已在镜像图上生成：MoteProgressBar（原版那颗），" +
                                   "只写 progress/offsetZ/alwaysShow，不开 AI、不开 job 驱动、不推进任何 tick。" +
                                   " pawn=" + pawn.thingIDNumber + " map=" + map.Index);
                }
                return mote;
            }
            catch (Exception e)
            {
                _barMoteErrors++;
                if (_barMoteErrors == 1 || _barMoteErrors % 100 == 0)
                {
                    RimLog.Error(Prefix + " 生成进度条 Mote 失败（累计 " + _barMoteErrors + " 次）：" + e.Message);
                }
                return null;
            }
        }

        private static void DestroyBarMote(BarMoteState st)
        {
            try
            {
                if (st != null && st.Mote != null && !st.Mote.Destroyed)
                {
                    st.Mote.Destroy(DestroyMode.Vanish);
                }
            }
            catch
            {
                // 收一颗 Mote 失败不该影响别的；下一个包还会再试（st.Mote 会被清空重建）。
            }
            if (st != null)
            {
                st.Mote = null;
            }
        }

        /// <summary>
        /// 每 250 ms 一次的清理（由 Tick 调）。两个方向都在这里：
        ///   · 观看端：太久没收到更新的条收掉 —— 对面 job 一结束就不再发采样，不需要额外的"结束"消息；
        ///     以及清掉"91 号流搬过来的那颗原版进度条 Mote"（SweepStrayProgressBars，任务 4 条之二）；
        ///   · 图主端：人死了/离图/太久没刷新的采样丢掉，别让 CollectBars 每 100 ms 白扫一遍。
        /// 必须放在 Tick 里"我一块地都没在看"的早退**之前**：观看方通常一块自己的地都不看，
        /// 放在早退之后就永远轮不到清理，条会一直挂在画面上。
        /// </summary>
        private static void TickProgressBars(long nowMs)
        {
            try
            {
                if (nowMs - _barSweepMs < BarSweepEveryMs)
                {
                    return;
                }
                _barSweepMs = nowMs;
                int stray = SweepStrayProgressBars(nowMs);
                if (stray > 0)
                {
                    _barStrayKilled += stray;
                }
                List<int> gone = null;
                foreach (KeyValuePair<int, BarMoteState> pair in BarMotes)
                {
                    if (nowMs - pair.Value.LastMs <= BarMoteKeepMs)
                    {
                        continue;
                    }
                    if (gone == null)
                    {
                        gone = new List<int>();
                    }
                    gone.Add(pair.Key);
                }
                if (gone != null)
                {
                    for (int i = 0; i < gone.Count; i++)
                    {
                        BarMoteState st;
                        if (BarMotes.TryGetValue(gone[i], out st))
                        {
                            DestroyBarMote(st);
                            BarMotes.Remove(gone[i]);
                        }
                    }
                }
                List<int> stale = null;
                foreach (KeyValuePair<int, BarSample> pair in BarByPawn)
                {
                    BarSample s = pair.Value;
                    bool dead = s.Pawn == null || s.Pawn.Destroyed || s.Pawn.Dead;
                    if (!dead && nowMs - s.Ms <= BarSampleDropMs)
                    {
                        continue;
                    }
                    if (stale == null)
                    {
                        stale = new List<int>();
                    }
                    stale.Add(pair.Key);
                }
                if (stale != null)
                {
                    for (int i = 0; i < stale.Count; i++)
                    {
                        BarByPawn.Remove(stale[i]);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " 进度条清理失败：" + e.Message);
            }
            LogBarStats(nowMs);
        }

        /// <summary>
        /// 观看端：把"不是本文件生成的" MoteProgressBar 从镜像图上清掉。
        ///
        /// **为什么必须有这一段（缺陷 1 的真根 + 缺陷 3 的"涨一点归零"）**：
        /// 镜像图上的 MoteProgressBar 只有两个来源：
        ///   ① 本文件（UpdateBarMote → SpawnBarMote），progress 每 100 ms 按线上的值重写一遍；
        ///   ② 91 号视觉事件流：图主真图上那颗**原版**进度条 Mote（ToilEffects.WithProgressBar →
        ///      EffecterDefOf.ProgressBar → SubEffecter_ProgressBar，Verse/SubEffecter_ProgressBar.cs:18-25）
        ///      被 VisualHooks.NoteMote 无条件登记（VisualHooks.cs:92-106，**没有任何派系判断**），
        ///      VisualEvent.WriteMote 带 flags.b7 把 progress 一起发（VisualEvent.cs:1602/1639），
        ///      VisualRebuild.BuildMote 在出生时**写一次就再也不更新**（VisualRebuild.cs:480-486）。
        ///      那颗 Mote 在图主屏幕上只给 `Faction.OfPlayer` 的人画（ToilEffects.cs:130），
        ///      也就是说它 100% 是"对面的人"的条 —— 按用户的显示口径，观看端**一个都不该看到**。
        ///
        /// ②和①在同一个格子上、同一高度层各画一遍 FillableBar，于是既"凭空多出一条别人家的条"，
        /// 又因为两颗 Mote 的填充互相压盖而看起来"涨一点归零、再涨一点再归零"。
        /// 这里不碰 VisualHooks/VisualRebuild（不在白名单），只在镜像图上把这类 Mote 收掉 ——
        /// 纯粹是销毁一颗渲染用 Mote，不碰任何世界状态、不 StartJob、不 Tick 游戏逻辑。
        ///
        /// 排除项：`MoteHealthBar`（本文件自己的血条子类，def 也是 Mote_ProgressBar，见文件末尾）
        /// 和 BarMotes 里登记着的每一颗（那就是①）。代价：每 250 ms 一次 O(全图 Thing) 扫描，
        /// 且先过 `map.moteCounter.MoteCount == 0` 闸；量级与 MirrorVisualTick.AdvanceMotes 同阶
        /// （那边每帧扫一次，这里 4 次/秒）。
        /// </summary>
        private static int SweepStrayProgressBars(long nowMs)
        {
            int killed = 0;
            try
            {
                if (MirrorByTile.Count == 0)
                {
                    return 0;
                }
                HashSet<Mote> ours = null;
                foreach (KeyValuePair<int, BarMoteState> pair in BarMotes)
                {
                    BarMoteState st = pair.Value;
                    if (st == null || st.Mote == null)
                    {
                        continue;
                    }
                    if (ours == null)
                    {
                        ours = new HashSet<Mote>();
                    }
                    ours.Add(st.Mote);
                }
                List<MoteProgressBar> stray = null;
                foreach (KeyValuePair<int, Map> tilePair in MirrorByTile)
                {
                    Map map = tilePair.Value;
                    if (map == null || map.spawnedThings == null)
                    {
                        continue;
                    }
                    MoteCounter counter = map.moteCounter;
                    if (counter != null && counter.MoteCount == 0)
                    {
                        continue;
                    }
                    ThingOwner things = map.spawnedThings;
                    int n = things.Count;
                    for (int i = 0; i < n; i++)
                    {
                        MoteProgressBar bar = things[i] as MoteProgressBar;
                        if (bar == null || bar.Destroyed || bar is MoteHealthBar)
                        {
                            continue;
                        }
                        if (ours != null && ours.Contains(bar))
                        {
                            continue;
                        }
                        if (stray == null)
                        {
                            stray = new List<MoteProgressBar>();
                        }
                        stray.Add(bar);
                    }
                }
                if (stray == null)
                {
                    return 0;
                }
                for (int i = 0; i < stray.Count; i++)
                {
                    MoteProgressBar bar = stray[i];
                    if (bar == null || bar.Destroyed)
                    {
                        continue;
                    }
                    string defName = bar.def != null ? bar.def.defName : "?";
                    bar.Destroy(DestroyMode.Vanish);
                    killed++;
                    if (nowMs - _lastStrayLogMs >= 10000L)
                    {
                        _lastStrayLogMs = nowMs;
                        RimLog.Message(Prefix + " 进度条口径：镜像图上来了一颗不是本文件造的 " + defName +
                                       "（91 号视觉事件流搬过来的图主原版进度条），按「只给自己人看」的口径收掉；" +
                                       "本次 " + killed + " 颗，累计 " + (_barStrayKilled + killed));
                    }
                }
            }
            catch (Exception e)
            {
                if (_barMoteErrors == 0)
                {
                    RimLog.Warning(Prefix + " 清理外来进度条 Mote 失败：" + e.Message);
                }
            }
            return killed;
        }

        /// <summary>
        /// 10 秒一行的进度条判读行。**必须放在"没人看这块地"早退之前**（观看方通常一块自己的地
        /// 都不看），否则"自己人没条"这类问题在日志上永远没有证据。
        /// 判读：发端 self 一直涨 = 图主的条被正确挡掉；sent 涨而 self 不涨 = 还在发别人家的条。
        ///       收端 applied 涨 = 自己人的条到了；foreign 涨 = 还在收别人家的条；stray 涨 = 91 号流还在搬。
        /// </summary>
        private static void LogBarStats(long nowMs)
        {
            try
            {
                if (nowMs - _lastBarSummaryMs < 10000L)
                {
                    return;
                }
                // 单机局也满足"有采样"（图主自己的小人干活时 RecordBar 一直在写），
                // 所以这里必须用会话当闸，否则单人玩家的日志每 10 秒多一行噪音。
                if (!Session.IsServer && !Session.IsClient)
                {
                    return;
                }
                if (BarByPawn.Count == 0 && BarGetters.Count == 0 && BarMotes.Count == 0 &&
                    _barSent == 0 && _barApplied == 0 && _barForeignSkipped == 0 && _barStrayKilled == 0)
                {
                    return;   // 单机 / 没人在干活：不刷噪音
                }
                _lastBarSummaryMs = nowMs;
                RimLog.Message(Prefix + " 进度条：发端 采样=" + BarByPawn.Count +
                               " 委托表=" + BarGetters.Count + " 自家人条挡下=" + _barSelfSkipped +
                               " 已发=" + _barSent + " 超编跳=" + _barSkipped + " 无条driver=" + _barNoGetter +
                               "；收端 已应用=" + _barApplied + " 在场Mote=" + BarMotes.Count +
                               " 查不到人=" + _barNoPawn + " 外国丢弃=" + _barForeignSkipped +
                               " 外来Mote清理=" + _barStrayKilled + " 生成失败=" + _barMoteErrors);
            }
            catch
            {
            }
        }

        /// <summary>撤图时把这张镜像图上我们自己造的进度条 Mote 一并收掉。</summary>
        private static void DropBarMotesAtTile(int tile)
        {
            try
            {
                List<int> drop = null;
                foreach (KeyValuePair<int, BarMoteState> pair in BarMotes)
                {
                    if (pair.Value.Tile != tile)
                    {
                        continue;
                    }
                    if (drop == null)
                    {
                        drop = new List<int>();
                    }
                    drop.Add(pair.Key);
                }
                if (drop == null)
                {
                    return;
                }
                for (int i = 0; i < drop.Count; i++)
                {
                    BarMoteState st;
                    if (BarMotes.TryGetValue(drop[i], out st))
                    {
                        DestroyBarMote(st);
                        BarMotes.Remove(drop[i]);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " 撤图时收进度条失败 tile=" + tile + "：" + e.Message);
            }
        }

        private static void ResetBarState()
        {
            try
            {
                // 会话结束：这些 Mote 是我这边造出来的东西，得自己收掉，别留在地图上。
                List<int> keys = new List<int>(BarMotes.Keys);
                for (int i = 0; i < keys.Count; i++)
                {
                    BarMoteState st;
                    if (BarMotes.TryGetValue(keys[i], out st))
                    {
                        DestroyBarMote(st);
                    }
                }
                BarMotes.Clear();
                BarByPawn.Clear();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " 重置进度条状态失败：" + e.Message);
            }
        }
    }
}
