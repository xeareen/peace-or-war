using System;
using System.Collections.Generic;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 访问方对自己人的操作：移动、征召、攻击、技能。
    ///
    /// 铁律：镜像图上不跑小人、不跑 AI。A 点的每一下都不能在本地执行，只能变成一条命令
    /// 送到图主那边，由图主对**真实的那个 pawn** 下指令。所以这一整套是"拦截 + 转发 + 远端执行"，
    /// 不是"本地先动一下再同步"——本地动一下就是两个计算者，位置会漂。
    ///
    /// 和 59（远程建造）是两条独立的链：建造要查材料查地形走原版整套流程，这里只是下一条 job。
    /// </summary>
    internal static class PawnOrderService
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>
        /// 打开时所有"本地操作转命令"的拦截一律放行。
        ///
        /// 为什么必须有这个开关：镜像流每 16 ms 会把图主的征召状态写进镜像人身上
        /// （MirrorStream.ApplyState）。如果拦截器不认来源，它会把这条**同步**当成玩家点的
        /// 一次操作，再发一条命令回图主 —— 本地因为被拦下来值没变，下一个包又不等，
        /// 于是每 16 ms 往图主发一条，来回打。这个开关只包住同步那几行。
        /// </summary>
        internal static bool SuppressLocalIntercepts;

        // ---- 访问方：把本地动作翻成命令 --------------------------------------------

        internal static void Send(PawnOrder order)
        {
            try
            {
                if (order == null || string.IsNullOrEmpty(order.Kind))
                {
                    return;
                }
                // 盖上"谁发的"：图主要用它判断这个人该不该听这条命令（三方场景必备）。
                if (order.RequesterFactionId <= 0)
                {
                    order.RequesterFactionId = FactionState.LocalFactionId();
                }
                if (Session.IsServer && Session.Net != null)
                {
                    // "我是主机"不等于"这块地是我的"：主机当访客跑到别人图上时，
                    // 本地根本没有那张真图（只有镜像），自己执行必然查不到人。
                    // 2026-12-04 03:19 的日志就是这条路：`pawn order: no map for tile=118032 kind=draft`
                    // 连打三次，征召点了没反应。所以要和 Handle 一样分两路：我的地图就地执行，
                    // 不是我的转给图主（广播不回流给自己，图主那一端会认领并执行）。
                    if (OwnsTile(order.TileId))
                    {
                        Execute(order, null);
                        return;
                    }
                    Session.Net.Broadcast(NetCodec.Pack(NetCodec.IdPawnOrder, order));
                    RimLog.Message(Prefix + " pawn order relayed from host kind=" + order.Kind +
                                   " pawn=" + order.PawnId + " tile=" + order.TileId);
                    return;
                }
                if (!Session.IsClient || !Session.HandshakeOk)
                {
                    RimLog.Warning(Prefix + " pawn order: no link, dropped kind=" + order.Kind +
                                   " pawn=" + order.PawnId);
                    return;
                }
                Session.SendToHost(NetCodec.IdPawnOrder, order);
                // kind=job 时 DefName 恒为空（JobDef 放在 JobDefName 里），打 DefName 只会写出
                // "def="，排查时看不出到底发的是哪个 job。ability 仍然要看 DefName，所以分开取。
                RimLog.Message(Prefix + " pawn order sent kind=" + order.Kind + " pawn=" + order.PawnId +
                               " tile=" + order.TileId + " cell=" + order.CellX + "," + order.CellZ +
                               " def=" + (order.Kind == "job" ? order.JobDefName : order.DefName));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn order: send failed: " + e);
            }
        }

        /// <summary>镜像图上的本地 id 换算回图主的原始 id。偏移是按地块分段分配的，必须先减掉。</summary>
        internal static int ToOriginalId(Pawn p)
        {
            if (p == null || p.Map == null)
            {
                return 0;
            }
            int offset = MapMirror.OffsetOf(p.Map);
            return offset > 0 && p.thingIDNumber >= offset ? p.thingIDNumber - offset : p.thingIDNumber;
        }

        /// <summary>同上，但对象是 job 目标：可能是一堆材料、一块矿、一张床。</summary>
        internal static int ToOriginalThingId(Thing t, Map map)
        {
            if (t == null || map == null)
            {
                return 0;
            }
            int offset = MapMirror.OffsetOf(map);
            return offset > 0 && t.thingIDNumber >= offset ? t.thingIDNumber - offset : t.thingIDNumber;
        }

        internal static bool IsMirrorPawn(Pawn p)
        {
            return p != null && p.Map != null && MapMirror.IsMirror(p.Map);
        }

        /// <summary>
        /// 这个人是不是站在这端的**镜像图**上（没有"他是不是我的人"这层判断）。
        /// 给"装备不许掉到地上"那两道闸用：别人的兵也不许掉，因为镜像图上任何一次
        /// "丢到地上"都是在本端凭空 Spawn 一个图主那边已经有的东西。
        /// </summary>
        internal static bool OnMirrorMap(Pawn p)
        {
            try
            {
                return p != null && p.Map != null && MapMirror.IsMirror(p.Map);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 这个人是不是**本端玩家自己**的兵。
        ///
        /// StartJob 那道拦截要用它分"谁下的令"：镜像图上还有别人的兵（图主的、第三方的、
        /// 野生动物的），他们身上出现的 job 一律不是我在下命令。
        ///
        /// 两条判据取并集，缺一不可：
        ///   · `Faction.OfPlayerSilentFail`：每个进程自己的玩家派系对象。访客端会把
        ///     PeaceOrWarRemotePlayer 那份 def 翻成 isPlayer=true（FactionView.cs:79），所以镜像图上
        ///     "我派过去的兵"落地后解析到的就是这个对象。
        ///   · `Faction.loadID == FactionState.LocalFactionId()`：握手时分配到的那份派系号。
        ///     这一条是 Send/Execute 那条已经跑通的链用的同一个口径（Execute 拿它比对
        ///     "这个人的派系是不是发起方"），所以哪怕上面的对象判据在某个阶段（握手前
        ///     LocalFactionId 还是 0、或者 FactionView 没翻）不成立，这条也能兜住。
        /// 两条都不成立才判"不是我的"。口径与 GuestIdentity.IsOtherPlayersPawn 对称（那边判"不是我的"）。
        /// </summary>
        internal static bool IsLocalOwnPawn(Pawn p)
        {
            try
            {
                if (p == null || p.Destroyed || p.Dead || p.Faction == null)
                {
                    return false;
                }
                Faction mine = Faction.OfPlayerSilentFail;
                if (mine != null && p.Faction == mine)
                {
                    return true;
                }
                int myId = FactionState.LocalFactionId();
                return myId > 0 && p.Faction.loadID == myId;
            }
            catch
            {
                return false;
            }
        }

        // ---- 收发 ------------------------------------------------------------------

        /// <summary>主机转发；图主执行。谁的地图上真有人，谁就执行。</summary>
        internal static void Handle(NetPeer peer, PawnOrder order)
        {
            try
            {
                if (order == null || string.IsNullOrEmpty(order.Kind))
                {
                    return;
                }
                if (Session.IsServer)
                {
                    // 主机先看这条命令是不是给自己的；不是就转给图主。
                    if (OwnsTile(order.TileId))
                    {
                        Execute(order, peer);
                    }
                    else
                    {
                        Session.Net?.Broadcast(NetCodec.Pack(NetCodec.IdPawnOrder, order));
                        RimLog.Message(Prefix + " pawn order relayed kind=" + order.Kind +
                                       " tile=" + order.TileId);
                    }
                    return;
                }
                if (OwnsTile(order.TileId))
                {
                    Execute(order, peer);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn order: handle failed: " + e);
            }
        }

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
                    if (tileId >= 0 && m.Tile.tileId != tileId)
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

        // ---- 图主端：对真实 pawn 执行 ------------------------------------------------

        private static void Execute(PawnOrder order, NetPeer from)
        {
            Map map = FindMap(order.TileId);
            if (map == null)
            {
                RimLog.Warning(Prefix + " pawn order: no map for tile=" + order.TileId + " kind=" + order.Kind);
                return;
            }
            Pawn p = FindPawn(map, order.PawnId);
            if (p == null || p.Dead)
            {
                RimLog.Warning(Prefix + " pawn order: pawn not found id=" + order.PawnId +
                               " tile=" + order.TileId + " kind=" + order.Kind);
                return;
            }
            // 谁的兵谁下令：三方场景（A、B 同时进 C 的图）下，A 不能指挥 B 的人。
            // 只在"这个人有派系、命令也带了发起方"时比对；没派系的（野生动物之类）维持原样。
            if (p.Faction != null && order.RequesterFactionId > 0 &&
                p.Faction.loadID != order.RequesterFactionId)
            {
                RimLog.Warning(Prefix + " pawn order REFUSED kind=" + order.Kind +
                               " pawn=" + order.PawnId + " owns=" + p.Faction.loadID +
                               " requester=" + order.RequesterFactionId +
                               " tile=" + order.TileId + "（不是他的兵）");
                return;
            }
            // 成功也给一行：之前成功完全静默，2026-12-05 23:46 那次"点征召没反应"就卡在这里 ——
            // 对面到底收到没有、执行没有，日志里一个字都查不到，只能靠猜。
            RimLog.Message(Prefix + " pawn order EXEC kind=" + order.Kind + " pawn=" + order.PawnId +
                           " tile=" + order.TileId + " map=" + map.Index);

            switch (order.Kind)
            {
                case "move":
                    {
                        IntVec3 cell = new IntVec3(order.CellX, 0, order.CellZ);
                        if (!cell.InBounds(map))
                        {
                            RimLog.Warning(Prefix + " pawn order: move out of bounds " + cell);
                            return;
                        }
                        Job job = JobMaker.MakeJob(JobDefOf.Goto, cell);
                        Give(p, job, order);
                        RimLog.Message(Prefix + " pawn order executed kind=move pawn=" + p.LabelShort +
                                       " id=" + order.PawnId + " cell=" + cell);
                        break;
                    }
                case "attack":
                    {
                        Thing target = FindThing(map, order.TargetId);
                        if (target == null || target.Destroyed)
                        {
                            RimLog.Warning(Prefix + " pawn order: attack target gone id=" + order.TargetId);
                            return;
                        }
                        // ---- 2026-12-10 修的缺陷：近战打非 Pawn 目标（墙 / 树 / 门）被换成射击 ----
                        //
                        // 改前这一行是 `target is Pawn ? AttackMelee : AttackStatic`。
                        // 原版 `Verb.OrderForceTarget`（Verse/Verb.cs:545-554）对近战 verb 造的就是
                        // `AttackMelee`：
                        //     Job job = JobMaker.MakeJob(JobDefOf.AttackMelee, target);
                        //     job.playerForced = true;
                        //     if (target.Thing is Pawn pawn) job.killIncappedTarget = pawn.Downed;
                        //     CasterPawn.jobs.TryTakeOrderedJob(job, JobTag.Misc);
                        // 玩家在镜像图上点"近战攻击"这面墙（FloatMenuUtility.GetMeleeAttackAction →
                        // AttackMelee）时，命令带的就是 AttackMelee；改前图主端却因为"目标不是 Pawn"
                        // 给了 AttackStatic —— 拿着枪的人被派去"射击"那面墙，拿着刀的人原地发呆。
                        //
                        // 修法：**按命令里带的 JobDef 严格映射**（镜像端 OrderFromJob 现在会把
                        // job.def.defName 一起带过来），没带（老发送端）才退回老启发式。
                        // 这样三个方向都保住：新端 AttackMelee→AttackMelee（不管目标是什么）、
                        // 新端 AttackStatic→走 kind=shoot（根本不进这里）、老端→老行为逐字不变。
                        JobDef def = null;
                        if (!string.IsNullOrEmpty(order.JobDefName))
                        {
                            def = DefDatabase<JobDef>.GetNamedSilentFail(order.JobDefName);
                            if (def == null)
                            {
                                RimLog.Warning(Prefix + " pawn order: attack job def unknown '" + order.JobDefName +
                                               "'，按目标类型退回老判据");
                            }
                        }
                        if (def == null)
                        {
                            def = target is Pawn ? JobDefOf.AttackMelee : JobDefOf.AttackStatic;
                        }
                        Job job = JobMaker.MakeJob(def, target);
                        Give(p, job, order);
                        RimLog.Message(Prefix + " pawn order executed kind=attack pawn=" + p.LabelShort +
                                       " id=" + order.PawnId + " target=" + target.LabelShort +
                                       " def=" + def.defName);
                        break;
                    }
                case "shoot":
                    {
                        // ---- 武器开火：图主端在自己身上找回那条 verb，再走原版 Verb.OrderForceTarget ----
                        //
                        // 为什么不在这里自己造 job：原版 Verb.OrderForceTarget（Verse/Verb.cs:543-567）
                        // 就是"按玩家点的那一下"造 job 的那段 —— 近战 verb 造 AttackMelee、远程 verb 造
                        // AttackStatic（ai_IsWeapon）或 UseVerbOnThing，`job.verbToUse = this`、
                        // `endIfCantShootInMelee = true`，最后 `CasterPawn.jobs.TryTakeOrderedJob(job, JobTag.Misc)`。
                        // 直接调它 = 图主那边走的就是玩家点按钮时那条**原版**路，不用我猜。
                        LocalTargetInfo t = TargetOf(map, order);
                        if (!t.IsValid)
                        {
                            RimLog.Warning(Prefix + " pawn order: shoot with no usable target pawn=" +
                                           p.LabelShort + " id=" + order.PawnId +
                                           " targetId=" + order.TargetId + " cell=" + order.CellX + "," + order.CellZ);
                            return;
                        }
                        string why;
                        Verb verb = FindVerb(p, order.DefName, order.VerbIndex, out why);
                        if (verb == null)
                        {
                            RimLog.Warning(Prefix + " pawn order: shoot but no usable verb on " + p.LabelShort +
                                           " id=" + order.PawnId + " def=" + order.DefName +
                                           " idx=" + order.VerbIndex + " why=" + why);
                            return;
                        }
                        if (order.Queued)
                        {
                            // 原版 OrderForceTarget 恒 `TryTakeOrderedJob(job, JobTag.Misc)`，**不带排队**。
                            // 镜像端那位是按着 Shift 排的（Queued=true），照原版那一下会把队列冲掉、
                            // 换成"立刻打"。所以排队的这条按原版同样的 job 形状自己造一条再排队：
                            // 字段逐字抄 Verse/Verb.cs:562-566。
                            Job qjob = JobMaker.MakeJob(
                                verb.verbProps.ai_IsWeapon ? JobDefOf.AttackStatic : JobDefOf.UseVerbOnThing, t);
                            qjob.verbToUse = verb;
                            qjob.endIfCantShootInMelee = true;
                            Give(p, qjob, order);
                        }
                        else
                        {
                            verb.OrderForceTarget(t);
                        }
                        RimLog.Message(Prefix + " pawn order executed kind=shoot pawn=" + p.LabelShort +
                                       " id=" + order.PawnId + " target=" + t + " weapon=" + order.DefName +
                                       " verbIdx=" + order.VerbIndex + " verb=" + verb.GetType().Name +
                                       " queued=" + order.Queued);
                        break;
                    }
                case "cast":
                    {
                        // ---- 技能排队施法：原版 Ability.QueueCastingJob 的图主端版本 ----
                        //
                        // 为什么不能走 kind=job 的通用转发：原版那条 job 是 Ability.GetJob 造出来的
                        // （RimWorld/Ability.cs:629-638），判别信息全在 `job.ability` 和 `job.verbToUse`
                        // 两个字段里；而通用转发只会 `JobMaker.MakeJob(jdef, a, b)`，两个字段都没有，
                        // 图主端 driver 一上手就没有技能可放。
                        if (p.abilities == null)
                        {
                            RimLog.Warning(Prefix + " pawn order: no abilities on " + p.LabelShort);
                            return;
                        }
                        AbilityDef adef = DefDatabase<AbilityDef>.GetNamedSilentFail(order.DefName);
                        if (adef == null)
                        {
                            RimLog.Warning(Prefix + " pawn order: unknown ability " + order.DefName);
                            return;
                        }
                        Ability ab = p.abilities.GetAbility(adef);
                        if (ab == null)
                        {
                            RimLog.Warning(Prefix + " pawn order: " + p.LabelShort + " has no " + order.DefName);
                            return;
                        }
                        // ---- 世界图目标那一支（Farskip 这一类）------------------------------------
                        //
                        // 走的是原版 Ability.QueueCastingJob(GlobalTargetInfo) 的本体
                        // （RimWorld/Ability.cs:640-662），逐字对应，**只去掉 ShowCastingConfirmationIfNeeded**：
                        // 确认弹窗是"下单那个人"的事，镜像端已经照原版弹过了
                        // （Patch_MirrorAbilityQueueWorld），图主端再弹一次就没人点、订单永远卡住。
                        if (IsWorldTargetOrder(order))
                        {
                            GlobalTargetInfo gt;
                            string gwhy;
                            if (!TryBuildGlobalTarget(order, out gt, out gwhy))
                            {
                                RimLog.Warning(Prefix + " pawn order: cast world target unbuildable pawn=" +
                                               p.LabelShort + " id=" + order.PawnId + " ability=" +
                                               order.DefName + " tile=" + order.TargetTileId +
                                               " worldObject=" + order.TargetWorldObjectId + " why=" + gwhy);
                                return;
                            }
                            // 原版 QueueCastingJob 头一句：不能排队 / 这个世界目标放不了 → 什么也不做。
                            // 这里同样照抄（图的这边是同一份世界 + 同一个人，判定该一致；
                            // 不一致时以图主这边为准，宁可拒）。
                            if (!ab.CanQueueCast || !ab.CanApplyOn(gt))
                            {
                                RimLog.Warning(Prefix + " pawn order: cast world refused by vanilla rules pawn=" +
                                               p.LabelShort + " id=" + order.PawnId + " ability=" + order.DefName +
                                               " canQueue=" + ab.CanQueueCast + " canApplyOn=" + ab.CanApplyOn(gt) +
                                               " gt=" + gt + " (" + gwhy + ")");
                                return;
                            }
                            if (!p.IsCaravanMember())
                            {
                                // 原版 :650-655 的四个字段，一个不少。job.ability / job.verbToUse 是
                                // JobDriver_CastAbilityWorld（Verse/JobDriver_CastAbilityWorld.cs:17/21）
                                // 要用的；job.globalTarget 是它 :21 交给 Activate 的东西；
                                // WarmupTick（Ability.cs:929）还会拿 pawn.CurJob.globalTarget 再判一次 CanApplyOn。
                                //
                                // 原版这里还有一句私有字段赋值 `needToRecacheWarmupMotes = true`
                                // （:654）。**故意不抄**：那个字段只被 CastingTick（:905）读，而那条
                                // 分支还要 `verb.CurrentTarget.Thing != null`；世界图施法全程没有本地目标，
                                // 这个标志永远用不到。不去为一句装饰性赋值引一次私有字段反射。
                                Job wjob = JobMaker.MakeJob(ab.def.jobDef ?? JobDefOf.CastAbilityOnWorldTile);
                                wjob.verbToUse = ab.verb;
                                wjob.globalTarget = gt;
                                wjob.ability = ab;
                                p.jobs.TryTakeOrderedJob(wjob, ParseTag(order.JobTagName) ?? JobTag.Misc, order.Queued);
                            }
                            else
                            {
                                // 原版 :657-660：远行队成员直接 Activate（没有 job 可排）。
                                ab.Activate(gt);
                            }
                            RimLog.Message(Prefix + " pawn order executed kind=cast(world) pawn=" + p.LabelShort +
                                           " id=" + order.PawnId + " ability=" + order.DefName +
                                           " gt=" + gt + " tile=" + order.TargetTileId +
                                           " layer=" + order.TargetTileLayerId +
                                           " worldObject=" + order.TargetWorldObjectId +
                                           " queued=" + order.Queued + " (" + gwhy + ")");
                            break;
                        }
                        LocalTargetInfo t = TargetOf(map, order);
                        LocalTargetInfo d = TargetBOf(map, order);
                        // 原版 QueueCastingJob 头两句（RimWorld/Ability.cs:613）：不能排队 /
                        // 这个目标放不了 —— 就直接什么也不做。照抄，不自己发明行为。
                        if (!ab.CanQueueCast || !ab.CanApplyOn(t))
                        {
                            RimLog.Warning(Prefix + " pawn order: cast refused by vanilla rules pawn=" +
                                           p.LabelShort + " id=" + order.PawnId + " ability=" + order.DefName +
                                           " canQueue=" + ab.CanQueueCast + " canApplyOn=" + ab.CanApplyOn(t) +
                                           " target=" + t);
                            return;
                        }
                        // 剩下的是 QueueCastingJob 的本体，只有一处差别：原版这里套着
                        // ShowCastingConfirmationIfNeeded（确认弹窗）。确认是"下单那个人"的事，
                        // 镜像端已经弹过（Patch_MirrorAbilityQueue 里照原版弹的），图主端再弹一次
                        // 就等于让别人的订单卡在图主的屏幕上等人点。
                        if (ab.verb != null && ab.verb.verbProps.nonInterruptingSelfCast)
                        {
                            ab.verb.TryStartCastOn(ab.verb.Caster);
                        }
                        else
                        {
                            Job job = ab.GetJob(t, d);
                            p.jobs.TryTakeOrderedJob(job, ParseTag(order.JobTagName) ?? JobTag.Misc, order.Queued);
                        }
                        RimLog.Message(Prefix + " pawn order executed kind=cast pawn=" + p.LabelShort +
                                       " id=" + order.PawnId + " ability=" + order.DefName +
                                       " target=" + t + " dest=" + d + " queued=" + order.Queued);
                        break;
                    }
                case "draft":
                case "undraft":
                    {
                        // 先把"改之前的状态"落一行。原来这里是 `if (p.drafter == null) return;`，
                        // 静默返回、一个字都不留，日志里只剩发送端的 sent 和执行端的 EXEC，
                        // 永远看不出命令被吞在哪一句。
                        //
                        // drafter 为什么是 null：原版 PawnComponentsUtility.AddAndRemoveDynamicComponents
                        // 里 `bool flag = pawn.Faction != null && pawn.Faction.IsPlayer;`，
                        // Humanlike 且 !flag 的分支直接 `pawn.drafter = null;`。
                        // A 的小人在 B 端属 PeaceOrWarRemotePlayer（FactionDef.isPlayer=false），所以恒为 null。
                        //
                        // 为什么每次都判、每次都补：AddAndRemoveDynamicComponents 在 SetFaction /
                        // SpawnSetup / Despawned（RemoveComponentsOnDespawned）时都会再置 null，
                        // 补一次不能一劳永逸。
                        //
                        // 构造函数签名（ilspycmd -t RimWorld.Pawn_DraftController 原文）：
                        //   public Pawn_DraftController(Pawn pawn)
                        //   {
                        //       this.pawn = pawn;
                        //       autoUndrafter = new AutoUndrafter(pawn);
                        //   }
                        string why = p.Faction != null
                            ? "faction=" + p.Faction.def.defName + "#" + p.Faction.loadID +
                              " isPlayer=" + p.Faction.def.isPlayer
                            : "faction=null";
                        bool hadDrafter = p.drafter != null;
                        bool wasDrafted = hadDrafter && p.drafter.Drafted;
                        bool on = order.Kind == "draft";
                        RimLog.Message(Prefix + " pawn order draft before pawn=" + p.LabelShort +
                                       " id=" + order.PawnId + " hadDrafter=" + hadDrafter +
                                       " drafted=" + wasDrafted + " want=" + on + " " + why);
                        if (!hadDrafter)
                        {
                            p.drafter = new Pawn_DraftController(p);
                        }
                        p.drafter.Drafted = on;
                        // 设了不等于生效，必须回读。以前这里"设完就直接打 executed"等于自证，
                        // 真出问题时 executed 照样打出来，误导排查。
                        bool actual = p.drafter != null && p.drafter.Drafted;
                        if (actual != on)
                        {
                            RimLog.Warning(Prefix + " pawn order DRAFT NOT APPLIED kind=" + order.Kind +
                                           " pawn=" + p.LabelShort + " id=" + order.PawnId +
                                           " want=" + on + " actual=" + actual +
                                           " drafterNull=" + (p.drafter == null) + " " + why +
                                           "（补建 drafter 后回读仍不一致）");
                            return;
                        }
                        RimLog.Message(Prefix + " pawn order executed kind=" + order.Kind +
                                       " pawn=" + p.LabelShort + " id=" + order.PawnId +
                                       " drafted=" + actual);
                        if (on)
                        {
                            // 设上不等于站住：原版 set_Drafted 只在 IsCurrentJobPlayerInterruptible()
                            // 为真时才 EndCurrentJob，而且它压根不解 LordJob_VisitColony。
                            // 两件事都在这里补上，理由见 MustNotBeGivenAiJob 上面那段。
                            StopForDraft(p);
                        }
                        break;
                    }
                case "fireatwill":
                    {
                        // 镜像端点了原版那个「开火模式」toggle。它的 toggleAction 只有一句
                        // `FireAtWill = !FireAtWill`（RimWorld/Pawn_DraftController.cs:203-206），
                        // **不产生任何 job**，所以这条链永远不会经过 Patch_MirrorOrderedJob ——
                        // 必须单独一条命令，否则镜像端只是改了一个本地布尔。
                        if (p.drafter == null)
                        {
                            // drafter 为 null ⇒ 原版这一端根本不会画出那个 toggle
                            // （`PawnComponentsUtility.AddAndRemoveDynamicComponents` 里
                            //  `flag = Faction != null && Faction.IsPlayer` 为假就不给）。
                            // 不补建：补了等于给一个不能征召的人凭空发按钮。
                            RimLog.Warning(Prefix + " pawn order: no drafter on " + p.LabelShort +
                                           " id=" + order.PawnId + " (fireatwill ignored)");
                            return;
                        }
                        p.drafter.FireAtWill = order.On;
                        RimLog.Message(Prefix + " pawn order executed kind=fireatwill pawn=" + p.LabelShort +
                                       " id=" + order.PawnId + " on=" + p.drafter.FireAtWill);
                        break;
                    }
                case "dropweapon":
                    {
                        // 「丢下武器」：装备页那个 Drop 按钮 → `JobDefOf.DropEquipment`
                        // （RimWorld/ITab_Pawn_Gear.cs:354-356），在镜像端被 Patch_MirrorOrderedJob
                        // 翻成了这条命令。只带 defName、不带 thingID，理由见那个 patch 里的注释。
                        ThingWithComps eq = FindEquipment(p, order.DefName);
                        if (eq == null)
                        {
                            RimLog.Warning(Prefix + " pawn order: dropweapon but no such equipment on " +
                                           p.LabelShort + " id=" + order.PawnId + " def=" + order.DefName);
                            return;
                        }
                        // 走原版自己的 job（30 tick 的抬手动作 + `equipment.TryDropEquipment`），
                        // 不在这里直接 TryDrop —— 图主那边是**真的**要掉在地上，得走原版那条路。
                        Give(p, JobMaker.MakeJob(JobDefOf.DropEquipment, eq), order);
                        RimLog.Message(Prefix + " pawn order executed kind=dropweapon pawn=" + p.LabelShort +
                                       " id=" + order.PawnId + " def=" + eq.def.defName);
                        break;
                    }
                case "ability":
                    {
                        if (p.abilities == null)
                        {
                            RimLog.Warning(Prefix + " pawn order: no abilities on " + p.LabelShort);
                            return;
                        }
                        AbilityDef adef = DefDatabase<AbilityDef>.GetNamedSilentFail(order.DefName);
                        if (adef == null)
                        {
                            RimLog.Warning(Prefix + " pawn order: unknown ability " + order.DefName);
                            return;
                        }
                        Ability ab = p.abilities.GetAbility(adef);
                        if (ab == null)
                        {
                            RimLog.Warning(Prefix + " pawn order: " + p.LabelShort + " has no " + order.DefName);
                            return;
                        }
                        LocalTargetInfo t = LocalTargetInfo.Invalid;
                        Thing targetThing = order.TargetId != 0 ? FindThing(map, order.TargetId) : null;
                        if (targetThing != null)
                        {
                            t = new LocalTargetInfo(targetThing);
                        }
                        else if (order.CellX != 0 || order.CellZ != 0)
                        {
                            t = new LocalTargetInfo(new IntVec3(order.CellX, 0, order.CellZ));
                        }
                        ab.Activate(t, LocalTargetInfo.Invalid);
                        RimLog.Message(Prefix + " pawn order executed kind=ability pawn=" + p.LabelShort +
                                       " def=" + order.DefName + " target=" + t);
                        break;
                    }
                case "job":
                    {
                        JobDef jdef = DefDatabase<JobDef>.GetNamedSilentFail(order.JobDefName);
                        if (jdef == null)
                        {
                            RimLog.Warning(Prefix + " pawn order: unknown JobDef " + order.JobDefName);
                            return;
                        }
                        LocalTargetInfo a = LocalTargetInfo.Invalid;
                        Thing ta = order.TargetId != 0 ? FindThing(map, order.TargetId) : null;
                        if (ta != null)
                        {
                            a = new LocalTargetInfo(ta);
                        }
                        else if (order.CellX != 0 || order.CellZ != 0)
                        {
                            a = new LocalTargetInfo(new IntVec3(order.CellX, 0, order.CellZ));
                        }
                        LocalTargetInfo b = LocalTargetInfo.Invalid;
                        Thing tb = order.TargetBId != 0 ? FindThing(map, order.TargetBId) : null;
                        if (tb != null)
                        {
                            b = new LocalTargetInfo(tb);
                        }
                        else if (order.CellBX != 0 || order.CellBZ != 0)
                        {
                            b = new LocalTargetInfo(new IntVec3(order.CellBX, 0, order.CellBZ));
                        }
                        Job job = JobMaker.MakeJob(jdef, a, b);
                        Give(p, job, order);
                        RimLog.Message(Prefix + " pawn order executed kind=job def=" + jdef.defName +
                                       " pawn=" + p.LabelShort + " id=" + order.PawnId +
                                       " a=" + a + " b=" + b);
                        break;
                    }
                default:
                    RimLog.Warning(Prefix + " pawn order: unknown kind=" + order.Kind);
                    break;
            }
        }

        // ---- 征召 = 这个人从此只认玩家命令 ----------------------------------------------
        //
        // 缺陷「进别人图用访问时，征召小人还会自主移动」的根因（2026-12-08 21:1x 实测，
        // 图主端日志 PeaceOrWar-33080.log，这局图主是客户端、发兵方是主机）：
        //
        //   21:13:39.348  pawn order draft before pawn=Campos id=53855 hadDrafter=False drafted=False want=True
        //   21:13:39.350  pawn order executed kind=draft pawn=Campos id=53855 drafted=True
        //   21:13:40.591  owner trace start-job id=53855 job=Goto targetA=(119, 0, 125)
        //                 stack=Pawn_JobTracker.StartJob <- TryFindAndStartJob <- JobTrackerTickInterval
        //   21:14:13.591  owner trace start-job id=53855 job=Goto targetA=(125, 0, 119)   （同样来自 think tree）
        //
        // 征召**成功**了（drafted=True 已回读），一秒后这个人又被 AI 派了 Goto，目标全在 map.Center
        // (125,125) 一带 —— 那是 MapTransfer 落地时挂的 LordJob_VisitColony(faction, map.Center,
        // int.MaxValue) 的 duty 在下活。
        //
        // "征召会把访客从 lord 里摘掉"这条前提是错的，反编译原文（ilspycmd，Assembly-CSharp 1.7.5028）：
        //   public class LordJob_VisitColony : LordJob          ← 直接继承 LordJob
        //   public abstract class LordJob_VoluntarilyJoinable : LordJob
        //   Pawn_DraftController.set_Drafted 里只有：
        //     Lord lord = pawn.GetLord();
        //     if (lord != null && lord.LordJob is LordJob_VoluntarilyJoinable)
        //         lord.Notify_PawnLost(pawn, PawnLostCondition.Drafted);
        // 所以这个 lord 一个字节都没动：ownedPawns 里还有他、mindState.duty 还在，
        // think tree 的 ThinkNode_Duty 照旧出活，Drafted 对非原版 lord 没有任何约束力。
        //
        // 修法：不动 lord（动了就会把访客其余的原版行为一起改掉，任务约束明确不许），
        // 只掐"AI 要给人派活"的入口 —— 判据一条：Drafted==true 且这个人是别的玩家的。
        // 玩家自己的命令走 Pawn_JobTracker.StartJob（见下面 Give），不经过这两个入口，照旧生效。
        //
        // 同类入口清单（"还有哪条路能让征召了的人自己走"）：
        //   1) Pawn_JobTracker.CheckForJobOverride（:571）—— 扰动 / lord 转场时直接从 think tree
        //      起活，不经过 TryFindAndStartJob。**已拦**（Patch_DraftedGuestNoAiJob_Override）。
        //   2) Pawn_JobTracker.JobTrackerTickInterval 里每 30 tick 的 DetermineNextConstantThinkTreeJob
        //      （:142）—— 只跑 RaceProps.thinkTreeConstant；Humanlike 没有这棵树
        //      （Humanlike.xml 只有 thinkRoot，没有 thinkTreeConstant 定义），实测栈里一次都没出现过。
        //      **没拦**；将来若给访客种族挂了 constant 树 + JobGiver，这里要补。
        //   3) mental state（Berserk / 逃跑 / 着火狂奔）：原版直接 StartJob，属于"不受控"，
        //      和原版征召表现一致，**不拦**。
        //   4) 传输/进图那一刻的落地 job（MapTransfer 的 caravan-enter）：那时还没征召，
        //      **不拦**；征召后由 StopForDraft 把在飞的那条停掉。
        //   5) 镜像端（发兵方）：镜像小人本来不 tick，Patch_MirrorDraftToggle 只负责把动作转成命令，
        //      这里再拦一次既无意义也会误伤本地渲染，所以只判 IsOtherPlayersPawn（镜像端判成 false）。

        /// <summary>同一 tick 里 think tree 会被问很多次，按人 10 秒一行，够取证又不刷屏。</summary>
        private static readonly Dictionary<int, long> _draftedGateMs = new Dictionary<int, long>();

        /// <summary>
        /// 这个人现在是不是"征召中、且不是本端玩家的兵"——是就不许任何 AI 给他派活。
        /// 判据全取自存档里的真实状态（drafter.Drafted + Faction），不建表，换局/读档/重连都成立。
        /// </summary>
        internal static bool MustNotBeGivenAiJob(Pawn p)
        {
            try
            {
                if (p == null || p.Destroyed || p.Dead || p.drafter == null || !p.drafter.Drafted)
                {
                    return false;
                }
                return GuestIdentity.IsOtherPlayersPawn(p);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>闸门真的挡下一条活时留一行，别让"他为什么不动"又变成黑盒。</summary>
        internal static void NoteDraftedGate(Pawn p, string where)
        {
            try
            {
                int id = p.thingIDNumber;
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long last;
                if (_draftedGateMs.TryGetValue(id, out last) && now - last < 10000L)
                {
                    return;
                }
                if (_draftedGateMs.Count > 128)
                {
                    _draftedGateMs.Clear();
                }
                _draftedGateMs[id] = now;
                RimLog.Message(Prefix + " drafted pawn refuses AI work: pawn=" + (p.LabelShort ?? "?") +
                               " id=" + id + " where=" + where + " drafted=True faction=" +
                               (p.Faction != null ? p.Faction.loadID.ToString() : "null") +
                               " (only player orders are accepted while drafted)");
            }
            catch
            {
            }
        }

        /// <summary>
        /// 征召那一刻把人钉住。
        /// 原版 set_Drafted 自己 EndCurrentJob 过一次，但前提是 IsCurrentJobPlayerInterruptible()
        /// （Pawn_JobTracker.cs:855-873）：JobDef.playerInterruptible=false、driver 不允许中断、
        /// 或者这个人身上着着火（HasAttachment(Fire)）时，它**跳过**这次中断，人就带着原来那条
        /// Goto 继续走过去。所以这里无条件再停一次；startNewJob=false 是关键 ——
        /// 默认的 true 会顺势 EndCurrentJob -> TryFindAndStartJob 去 think tree 要下一份活，
        /// 那正是要修的症状。
        /// </summary>
        private static void StopForDraft(Pawn p)
        {
            try
            {
                Job cur = p.jobs != null ? p.jobs.curJob : null;
                if (p.jobs != null && cur != null)
                {
                    p.jobs.EndCurrentJob(JobCondition.InterruptForced, false);
                }
                if (p.pather != null && p.pather.Moving)
                {
                    p.pather.StopDead();
                }
                RimLog.Message(Prefix + " drafted pawn stopped: pawn=" + (p.LabelShort ?? "?") +
                               " id=" + p.thingIDNumber + " curJob=" +
                               (cur != null && cur.def != null ? cur.def.defName : "null"));
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " drafted pawn stop failed id=" +
                               (p != null ? p.thingIDNumber : -1) + ": " + e.Message);
            }
        }

        /// <summary>
        /// 把一条 job 交到图主那个真 pawn 手上。
        ///
        /// queued 与 tag 都从命令里透传（2026-12-10 补的）：
        ///   · queued=true → 原版 TryTakeOrderedJob(job, tag, requestQueueing: true)（Pawn_JobTracker.cs:889），
        ///     走的是它里面 `isDownEvent |= requestQueueing` 那一支 —— 和玩家按着 Shift 下单同一条路。
        ///   · tag 以前一直是 `JobTag.Misc`（写死的）。原版把它记进 `pawn.mindState.lastJobTag`
        ///     （:348-358），只影响"最后一份活"的记账，不影响行为；但既然对面带了就照带。
        ///     JobTagName 为空（老端 / 没带）时行为**逐字保持原样**：非排队那条走
        ///     `StartJob(job, JobCondition.InterruptForced)`，连 tag 参数都不传。
        /// </summary>
        private static void Give(Pawn p, Job job, PawnOrder order)
        {
            if (job == null)
            {
                return;
            }
            bool queued = order != null && order.Queued;
            JobTag? tag = ParseTag(order != null ? order.JobTagName : null);
            if (queued)
            {
                p.jobs.TryTakeOrderedJob(job, tag ?? JobTag.Misc, true);
            }
            else if (tag.HasValue)
            {
                p.jobs.StartJob(job, JobCondition.InterruptForced, tag: tag);
            }
            else
            {
                p.jobs.StartJob(job, JobCondition.InterruptForced);
            }
        }

        /// <summary>JobTag 枚举名 → 枚举值。空/解析不了返回 null（= 按老行为不传 tag）。</summary>
        private static JobTag? ParseTag(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                return null;
            }
            try
            {
                JobTag parsed;
                if (Enum.TryParse(name, true, out parsed))
                {
                    return parsed;
                }
            }
            catch
            {
            }
            return null;
        }

        /// <summary>JobTag? → 线上那个字符串。没带 tag 就是空串。</summary>
        internal static string TagNameOf(JobTag? tag)
        {
            return tag.HasValue ? tag.Value.ToString() : "";
        }

        /// <summary>
        /// 命令里的目标（thing 优先、其次格子）还原成图主地图上的 LocalTargetInfo。
        /// 图主端的 FindThing 按原始 thingID 找；找不到才退回格子，并且**判一下在图内** ——
        /// 镜像端没目标时发出来的格子是 IntVec3.Invalid（-1000），不判就会拿它去下命令。
        /// </summary>
        private static LocalTargetInfo TargetOf(Map map, PawnOrder order)
        {
            Thing th = order.TargetId != 0 ? FindThing(map, order.TargetId) : null;
            if (th != null && !th.Destroyed)
            {
                return new LocalTargetInfo(th);
            }
            if (order.CellX != 0 || order.CellZ != 0)
            {
                IntVec3 c = new IntVec3(order.CellX, 0, order.CellZ);
                if (c.InBounds(map))
                {
                    return new LocalTargetInfo(c);
                }
            }
            return LocalTargetInfo.Invalid;
        }

        /// <summary>同上，第二个目标（targetB）。</summary>
        private static LocalTargetInfo TargetBOf(Map map, PawnOrder order)
        {
            Thing th = order.TargetBId != 0 ? FindThing(map, order.TargetBId) : null;
            if (th != null && !th.Destroyed)
            {
                return new LocalTargetInfo(th);
            }
            if (order.CellBX != 0 || order.CellBZ != 0)
            {
                IntVec3 c = new IntVec3(order.CellBX, 0, order.CellBZ);
                if (c.InBounds(map))
                {
                    return new LocalTargetInfo(c);
                }
            }
            return LocalTargetInfo.Invalid;
        }

        // ---- 世界地图目标（WorldTargeter 那一支）------------------------------------------
        //
        // 原版只有一条世界图目标的路（ilspycmd，Assembly-CSharp 1.7.9833）：
        //   Command_Ability.ProcessInput:202-226 —— `def.targetRequired && def.targetWorldCell` 时
        //   走 `Find.WorldTargeter.BeginTargeting(callback, …)`，callback 里
        //     `if (ability.ValidateGlobalTarget(t)) { ability.QueueCastingJob(t); return true; }`
        //   WorldTargeter.CurrentTargetUnderMouse:212-233 交出来的 GlobalTargetInfo **只有两种形状**：
        //     鼠标下有世界对象 → `new GlobalTargetInfo(WorldObject)`（GlobalTargetInfo 有 WorldObject 的隐式转换）
        //     否则            → `new GlobalTargetInfo(PlanetTile)`
        //   然后 Ability.QueueCastingJob(GlobalTargetInfo):640-662 分两支：
        //     `!pawn.IsCaravanMember()` → 造 `JobDefOf.CastAbilityOnWorldTile`（job.ability /
        //                                 job.verbToUse / job.globalTarget 三个字段）→ TryTakeOrderedJob
        //     是远行队成员            → `Activate(target)`
        //   —— 全库只有 Royalty 的 **Farskip** 一个原版技能是 targetWorldCell（查过游戏 Data 里
        //   `targetWorldCell` 只出现一次：Royalty/Defs/AbilityDefs/Abilities.xml:1064），
        //   mod 自己挂这个标记的走的是同一条路。

        /// <summary>
        /// 这个 `GlobalTargetInfo` 的形状**发得过去**吗（填充 + 预校验放行**共用**这一份判据）。
        ///
        /// 支持的就是原版 WorldTargeter 会产出的两种：WorldObject 和空地块。
        /// Thing 形状 / cell+map 形状**不支持**（原版这条路上不会出现；硬发只会把目标降级成
        /// "一个格子"，让图主端按另一件事去执行 —— 那比自己发明还糟）。
        ///
        /// 2026-12-10 第二轮：镜像端的原版预校验（Patch_MirrorAbilityValidateGlobalTarget）也拿它
        /// 当闸 —— **只放行真能发出去的那些**，发不过去的仍然按原版判定（不乱放行）。
        /// </summary>
        internal static bool CanShipWorldTarget(GlobalTargetInfo gt)
        {
            // 判形状的次序必须是先 Thing：`GlobalTargetInfo.Cell` 对 Thing 形状返回的是 thing 的位置，
            // 拿 Cell.IsValid 先判会把"某个东西"误判成"某张图上的格子"。
            if (gt.HasThing)
            {
                return false;
            }
            if (!gt.HasWorldObject && gt.Cell.IsValid)
            {
                return false;   // cell+map 形状（原版世界图目标不会产出它）
            }
            if (gt.HasWorldObject)
            {
                WorldObject wo = gt.WorldObject;
                return wo.ID > 0 || wo.Tile.Valid;
            }
            return gt.Tile.Valid;   // 空地块
        }

        /// <summary>
        /// 镜像端：把世界图目标翻成命令里那三个字段。false = 这个形状发不过去（调用点会拦下并留日志）。
        /// 能不能发的判据在 `CanShipWorldTarget`。
        /// </summary>
        internal static bool FillGlobalTarget(PawnOrder order, GlobalTargetInfo gt)
        {
            if (order == null || !CanShipWorldTarget(gt))
            {
                return false;
            }
            if (gt.HasWorldObject)
            {
                WorldObject wo = gt.WorldObject;
                PlanetTile wotile = wo.Tile;
                if (wotile.Valid)
                {
                    order.TargetTileId = wotile.tileId;
                    order.TargetTileLayerId = LayerIdOf(wotile);
                }
                if (wo.ID > 0)
                {
                    order.TargetWorldObjectId = wo.ID;
                    return true;
                }
                // 有的 WorldObject 不是走 WorldObjectMaker 造的，ID 还是 -1（WorldObject.cs:15）。
                // 拿不到身份就只发格子：图主端会按"空地块"重建，依赖 WorldObject 的技能在那里
                // 自己判成不能放（原版 CanApplyOn/Valid 会拒），不会错打。
                return order.TargetTileId >= 0;
            }
            PlanetTile tile = gt.Tile;
            order.TargetTileId = tile.tileId;
            order.TargetTileLayerId = LayerIdOf(tile);
            return true;
        }

        /// <summary>这条命令是不是"世界图目标"那一种（三个新字段里有一个被填了）。</summary>
        internal static bool IsWorldTargetOrder(PawnOrder order)
        {
            return order != null && (order.TargetTileId >= 0 || order.TargetWorldObjectId > 0);
        }

        private static int LayerIdOf(PlanetTile tile)
        {
            try
            {
                PlanetLayer layer = tile.Layer;
                return layer != null ? layer.LayerID : -1;
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>
        /// 图主端：把那三个字段还原成 `GlobalTargetInfo`，照原版 WorldTargeter 的两种形状各造各的：
        /// 有 WorldObject.Id 就找那个世界对象（`new GlobalTargetInfo(wo)`，等于原版
        /// `CurrentTargetUnderMouse:221` 的 `return list[0]` 通过隐式转换做的事），
        /// 否则按格造 `new GlobalTargetInfo(new PlanetTile(tileId, layerId))`（等于原版 :228）。
        ///
        /// WorldObject 必须按 ID 找回来而不是"按格子造一个"：Farskip 整条逻辑都挂在
        /// `target.WorldObject` 上（CompAbilityEffect_Farskip 的 Valid/CanApplyOn/Apply/ShouldEnterMap），
        /// 少了它技能在图主端会被自己判成不能用。ID 两端一致的前提是 WorldSync 把主机的 .rws
        /// 整份发给访客加载（Net\WorldSync.cs），两端 `Find.WorldObjects.AllWorldObjects` 是同一批对象。
        /// </summary>
        private static bool TryBuildGlobalTarget(PawnOrder order, out GlobalTargetInfo gt, out string why)
        {
            gt = GlobalTargetInfo.Invalid;
            why = "";
            int woId = order.TargetWorldObjectId;
            if (woId > 0)
            {
                WorldObject found = null;
                try
                {
                    List<WorldObject> all = Find.WorldObjects != null ? Find.WorldObjects.AllWorldObjects : null;
                    if (all != null)
                    {
                        for (int i = 0; i < all.Count; i++)
                        {
                            WorldObject o = all[i];
                            if (o != null && o.ID == woId)
                            {
                                found = o;
                                break;
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    why += "world object lookup threw: " + e.Message + "; ";
                }
                if (found != null)
                {
                    gt = new GlobalTargetInfo(found);
                    return true;
                }
                why += "world object id=" + woId + " not found on this end; ";
            }
            if (order.TargetTileId >= 0)
            {
                // 层号 -1（老端没带）按 0 处理 —— 和 `new PlanetTile(int)` 的默认完全一致（PlanetTile.cs:37-41）。
                int layer = order.TargetTileLayerId >= 0 ? order.TargetTileLayerId : 0;
                gt = new GlobalTargetInfo(new PlanetTile(order.TargetTileId, layer));
                why += "rebuilt from tile " + order.TargetTileId + " layer " + layer;
                return true;
            }
            why += "no tile and no world object";
            return false;
        }

        /// <summary>
        /// 镜像端共用：把"世界图目标的施法"发成一条 kind=cast 命令。false = 发不出去（已留日志）。
        /// `QueueCastingJob(GlobalTargetInfo)` 和 `Activate(GlobalTargetInfo)` 两条入口共用这一份。
        /// </summary>
        internal static bool SendWorldCast(Pawn p, Ability ab, GlobalTargetInfo gt, string where)
        {
            if (p == null || ab == null || ab.def == null)
            {
                return false;
            }
            PawnOrder order = new PawnOrder
            {
                Kind = "cast",
                PawnId = ToOriginalId(p),
                TileId = p.Map.Tile.tileId,
                DefName = ab.def.defName,
            };
            if (!FillGlobalTarget(order, gt))
            {
                // 形状发不过去（Thing / cell+map / 无效）：**拦下并留一行**，不本地执行。
                // 口径和本文件"拦截点"那段的总规矩一致：翻译不了也一律拦掉，
                // 因为本地放一次技能 / 在图主不知情的情况下改状态，比"点了没反应"更坏。
                RimLog.Warning(Prefix + " mirror world cast: untranslatable global target, blocked where=" + where +
                               " pawn=" + (p.LabelShort ?? "?") + " id=" + p.thingIDNumber +
                               " ability=" + ab.def.defName + " target=" + gt +
                               " hasThing=" + gt.HasThing + " hasWorldObject=" + gt.HasWorldObject);
                return false;
            }
            Send(order);
            return true;
        }

        /// <summary>
        /// 武器 defName：verb 的装备来源（`Verb.EquipmentSource`，Verse/Verb.cs:71-89 —— 既覆盖
        /// CompEquippable 的武器，也覆盖服装/充能服装上的 verb）的 defName。
        ///
        /// verb 为空时要另找：FloatMenu 那条「射击」造出来的 AttackStatic **不带 verbToUse**
        /// （RimWorld/FloatMenuUtility.cs:83-87），这时候按主手武器带 —— 玩家的意图就是"用手上这把打"。
        /// 两样都没有就发空串，图主端照样按主手武器找回 verb（FindVerb 的最后一条路）。
        /// </summary>
        internal static string WeaponDefNameOf(Verb v, Pawn p)
        {
            try
            {
                ThingWithComps src = v != null ? v.EquipmentSource : null;
                if (src != null && src.def != null)
                {
                    return src.def.defName;
                }
            }
            catch
            {
            }
            try
            {
                ThingWithComps primary = p != null && p.equipment != null ? p.equipment.Primary : null;
                if (primary != null && primary.def != null)
                {
                    return primary.def.defName;
                }
            }
            catch
            {
            }
            return "";
        }

        /// <summary>
        /// 这条 verb 在它那把装备 verbTracker.AllVerbs 里的下标；问不出来就是 -1。
        /// 两端是同一个 def 用同一套 CompProperties 造出来的装备，AllVerbs 顺序一致，所以下标可比。
        /// </summary>
        internal static int VerbIndexOf(Verb v)
        {
            try
            {
                if (v == null)
                {
                    return -1;
                }
                CompEquippable ce = v.EquipmentCompSource;
                if (ce == null || ce.verbTracker == null)
                {
                    return -1;
                }
                List<Verb> all = ce.verbTracker.AllVerbs;
                return all != null ? all.IndexOf(v) : -1;
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>
        /// 图主端：在真 pawn 身上找回"镜像端那条 verb"。
        /// 顺序：按 DefName 找装备（FindEquipment 找不到会退回主手）→ 优先用带过来的下标 →
        /// 下标越界/指向近战 verb 就取那把装备上第一把远程 verb → 装备上没有远程 verb 时
        /// 退回原版 `Pawn.TryGetAttackVerb(null, allowManualCastWeapons: true)`（Verse/Pawn.cs:2938）。
        /// 找不到返回 null 并把原因写在 why 里（调用方打日志，不静默）。
        /// </summary>
        private static Verb FindVerb(Pawn p, string weaponDefName, int verbIndex, out string why)
        {
            why = "";
            try
            {
                ThingWithComps eq = FindEquipment(p, weaponDefName);
                if (eq != null)
                {
                    CompEquippable ce = eq.TryGetComp<CompEquippable>();
                    List<Verb> all = ce != null && ce.verbTracker != null ? ce.verbTracker.AllVerbs : null;
                    if (all != null && all.Count > 0)
                    {
                        if (verbIndex >= 0 && verbIndex < all.Count &&
                            all[verbIndex] != null && all[verbIndex].verbProps != null &&
                            !all[verbIndex].verbProps.IsMeleeAttack)
                        {
                            return all[verbIndex];
                        }
                        for (int i = 0; i < all.Count; i++)
                        {
                            if (all[i] != null && all[i].verbProps != null && !all[i].verbProps.IsMeleeAttack)
                            {
                                why = "idx " + verbIndex + " unusable, took first ranged of " + eq.def.defName;
                                return all[i];
                            }
                        }
                        why = eq.def.defName + " has no ranged verb (" + all.Count + " verbs)";
                    }
                    else
                    {
                        why = eq.def.defName + " has no verbs";
                    }
                }
                else
                {
                    why = "no equipment for def='" + weaponDefName + "'";
                }
            }
            catch (Exception e)
            {
                why = "equipment lookup failed: " + e.Message;
            }
            try
            {
                // allowTurrets=true：机械体的炮塔枪挂在 CompTurretGun 上，不在 equipment 里
                // （Verse/Pawn.cs:2952-2962 那一条分支）。allowManualCastWeapons=true 同理带服装 verb。
                Verb fallback = p.TryGetAttackVerb(null, true, true);
                if (fallback != null && fallback.verbProps != null && !fallback.verbProps.IsMeleeAttack)
                {
                    why += "; fell back to Pawn.TryGetAttackVerb";
                    return fallback;
                }
                why += fallback == null ? "; TryGetAttackVerb=null" : "; TryGetAttackVerb is melee";
            }
            catch (Exception e)
            {
                why += "; TryGetAttackVerb threw: " + e.Message;
            }
            return null;
        }

        /// <summary>
        /// 镜像端：把一条 job 翻成一条命令。TryTakeOrderedJob（Patch_MirrorOrderedJob）和
        /// StartJob（Patch_MirrorStartJob）两个拦截点共用这一份 —— 翻译规则只能有一份，
        /// 两处各写一套迟早对不上。
        /// 翻不了（job 或 job.def 为空）返回 null，调用方放行。
        /// </summary>
        internal static PawnOrder OrderFromJob(Pawn p, Job job, bool queued, string jobTagName)
        {
            if (p == null || p.Map == null || job == null || job.def == null)
            {
                return null;
            }
            PawnOrder order = new PawnOrder
            {
                PawnId = ToOriginalId(p),
                TileId = p.Map.Tile.tileId,
                CellX = job.targetA.HasThing ? 0 : job.targetA.Cell.x,
                CellZ = job.targetA.HasThing ? 0 : job.targetA.Cell.z,
                Queued = queued,
                JobTagName = jobTagName ?? "",
            };
            if (job.def == JobDefOf.Goto)
            {
                order.Kind = "move";
            }
            else if (job.def == JobDefOf.AttackMelee)
            {
                // 近战：目标一定是那个东西，走旧 kind=attack。
                order.Kind = "attack";
                // 2026-12-10：把 job.def 的 defName 一起带过去。图主端以前只看"目标是不是 Pawn"
                // 来猜该给 AttackMelee 还是 AttackStatic，拿近战打墙/树就会被换成射击（见 Execute 那条分支）。
                // 带的是决定性的那一位信息，图主端不用猜。
                order.JobDefName = job.def.defName;
                // 必须走 ToOriginalThingId：镜像图上所有 thing 的编号都被加了按地块
                // 分段的两亿级偏移，原样发过去图主那边按真编号查，永远查不到。
                // 这里原来直接写 thingIDNumber，结果是"访客永远打不了人"。
                order.TargetId = ToOriginalThingId(job.targetA.Thing, p.Map);
            }
            else if (job.def == JobDefOf.AttackStatic || job.def == JobDefOf.UseVerbOnThing)
            {
                // ---- 「开火 / 武器施放」→ 新 kind=shoot ------------------------------------
                //
                // 反编译实证（ilspycmd，Assembly-CSharp 1.7.9833，都在 Verse/RimWorld 里）：
                //   · 征召小人身上那个武器「开火」按钮（Verse/Command_VerbTarget.ProcessInput:96-112）
                //     → Find.Targeter.BeginTargeting(verb) → Targeter.OrderVerbForceTarget(:370-404)
                //     → OrderPawnForceTarget(:406-413) → Verb.OrderForceTarget(:543-567)：
                //         JobMaker.MakeJob(verbProps.ai_IsWeapon ? AttackStatic : UseVerbOnThing)
                //         + job.verbToUse = this + endIfCantShootInMelee = true
                //         + CasterPawn.jobs.TryTakeOrderedJob(job, JobTag.Misc)
                //   · 右键敌人选「射击」（RimWorld/FloatMenuOptionProvider_DraftedAttack:81-93 →
                //     FloatMenuUtility.GetRangedAttackAction:83-87）造的是同一条 AttackStatic，
                //     只是**不带 verbToUse**。
                //   · 而 Verse/Verb.TryStartCastOn 在这两条路里一次都没被调用 —— 所以"武器开火"
                //     在镜像端根本是走 TryTakeOrderedJob 这条链，不是走 Verb。
                //
                // 以前这里归到 kind=attack，图主端那条分支看到"目标是 pawn"就给 AttackMelee：
                // 征召的枪手被换成走过去抡拳头（打建筑/地面又恰好对，所以不容易发现）。
                // 现在单独一条 kind=shoot，把武器 defName + verb 下标一起带过去，
                // 图主端按它找回**同一条 verb** 再走原版 Verb.OrderForceTarget。
                order.Kind = "shoot";
                Verb v = job.verbToUse;
                order.DefName = WeaponDefNameOf(v, p);
                order.VerbIndex = VerbIndexOf(v);
                order.TargetId = ToOriginalThingId(job.targetA.Thing, p.Map);
            }
            else if (job.ability != null && job.ability.def != null)
            {
                // ---- 技能 job → 新 kind=cast --------------------------------------------
                //
                // 原版那条施法 job 是 Ability.GetJob 造的（RimWorld/Ability.cs:629-638），
                // 判别信息全在 job.ability / job.verbToUse 两个字段上；下面那条通用转发只会
                // JobMaker.MakeJob(def, a, b)，两个字段都带不过去，图主端 driver 一跑就废。
                // 走到这里的通常是队列施法 / 别的 mod 自己造的能力 job（玩家点技能按钮那条
                // 已经被 Patch_MirrorAbilityQueue 在更上游拦住了）。
                order.Kind = "cast";
                order.DefName = job.ability.def.defName;
                order.TargetId = ToOriginalThingId(job.targetA.Thing, p.Map);
                order.TargetBId = ToOriginalThingId(job.targetB.Thing, p.Map);
                order.CellBX = job.targetB.HasThing ? 0 : job.targetB.Cell.x;
                order.CellBZ = job.targetB.HasThing ? 0 : job.targetB.Cell.z;
                // 世界图目标的那条 job（JobDefOf.CastAbilityOnWorldTile）判别信息在 job.globalTarget 上，
                // 上面那几个 LocalTargetInfo 字段全空。把世界目标也翻出来（翻不出来就留 -1，
                // 图主端会按"本地目标"那条路走并因为目标无效而拒，日志里说得出原因）。
                if (job.globalTarget.IsValid)
                {
                    FillGlobalTarget(order, job.globalTarget);
                }
            }
            else if (job.def == JobDefOf.DropEquipment && job.targetA.Thing != null)
            {
                // 「丢下武器」：装备页那个 Drop 按钮（RimWorld/ITab_Pawn_Gear.cs:354-356）
                // → `TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.DropEquipment, thingWithComps))`。
                //
                // 为什么不能走下面那条通用转发：那条带的是 TargetId，而镜像 pawn 身上那把枪是
                // `PawnStatePacket.MirrorGear` 在本端 `ThingMaker.MakeThing` 造出来的，
                // thingIDNumber 来自本端发号器，和图主的原始编号没有任何对应关系 ——
                // `ToOriginalThingId` 会照着镜像图那个两亿级的重编号偏移去减，
                // 减出来的号在图主那边要么查不到，要么**撞上别人的东西**（那就丢错东西了）。
                // 所以这里只带 defName，图主端按 def 在自己身上找那一把（PawnOrderService.FindEquipment）。
                // 丢下必须转命令：不转就是"本地凭空少一把、图主不知道"。
                order.Kind = "dropweapon";
                order.DefName = job.targetA.Thing.def != null ? job.targetA.Thing.def.defName : "";
            }
            else
            {
                // 认不出专用类型的，走通用转发：把 JobDef 和两个目标原样带过去，
                // 图主端用原版 JobMaker 重建。覆盖强制搬运、采矿、砍树、收获、拆除、
                // 装备、进食、手术、招募这些右键操作。
                // 带额外参数的 job（搬运数量、指定 bill）第一版会退化成默认值。
                order.Kind = "job";
                order.JobDefName = job.def.defName;
                order.TargetId = ToOriginalThingId(job.targetA.Thing, p.Map);
                order.CellX = job.targetA.HasThing ? 0 : job.targetA.Cell.x;
                order.CellZ = job.targetA.HasThing ? 0 : job.targetA.Cell.z;
                order.TargetBId = ToOriginalThingId(job.targetB.Thing, p.Map);
                order.CellBX = job.targetB.HasThing ? 0 : job.targetB.Cell.x;
                order.CellBZ = job.targetB.HasThing ? 0 : job.targetB.Cell.z;
            }
            return order;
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
                if (tileId < 0 || m.Tile.tileId == tileId)
                {
                    return m;
                }
            }
            return null;
        }

        private static Pawn FindPawn(Map map, int originalId)
        {
            if (map.mapPawns == null)
            {
                return null;
            }
            List<Pawn> all = map.mapPawns.AllPawns;
            for (int i = 0; i < all.Count; i++)
            {
                Pawn p = all[i];
                if (p != null && p.thingIDNumber == originalId)
                {
                    return p;
                }
            }
            return null;
        }

        /// <summary>
        /// 图主端：在这**真** pawn 身上按 defName 找一件装备（Kind == "dropweapon" 用）。
        /// 为什么按 def 而不按 thingID：镜像端那把枪是 `PawnStatePacket.MirrorGear` 在本端造出来的，
        /// 它的 thingIDNumber 来自本端发号器，和图主的原始编号没有任何对应关系；
        /// `ToOriginalThingId` 会照着两亿级的镜像重编号偏移去减，减出来要么查不到，要么撞上别人的东西。
        /// </summary>
        private static ThingWithComps FindEquipment(Pawn p, string defName)
        {
            if (p == null || p.equipment == null)
            {
                return null;
            }
            List<ThingWithComps> list = p.equipment.AllEquipmentListForReading;
            if (!string.IsNullOrEmpty(defName))
            {
                for (int i = 0; i < list.Count; i++)
                {
                    ThingWithComps eq = list[i];
                    if (eq != null && eq.def != null && eq.def.defName == defName)
                    {
                        return eq;
                    }
                }
            }
            // 同名找不到（对面换了武器、或者 def 名对不上）就退回主手：玩家的意图是"把手上这把丢了"，
            // 丢掉一把总比"点了完全没反应"好；丢错的风险由上面那道按 def 的匹配兜住。
            return p.equipment.Primary;
        }

        private static Thing FindThing(Map map, int thingId)
        {
            if (thingId == 0)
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
    // 镜像图上给 pawn 下的任何 job 都不许在本地执行：能翻译的翻成命令发走，
    // 翻译不了的也一律拦掉并留一行日志。留着"本地能跑一部分"比全拦更危险 ——
    // 本地跑的那部分永远不会被图主承认，位置和状态会跟真图对不上。

    /// <summary>
    /// 移动、攻击、开火、以及各类"去干点什么"都从这里过。
    ///
    /// 2026-12-10 起这个前缀多了两件事：
    ///   1) 把原版的 tag / requestQueueing 两个参数带进命令（以前恒丢，Queued 永远是 false，
    ///      tag 永远是 Misc）—— 见 PawnOrderService.Give 的注释。
    ///   2) 翻 job 的那一段整体搬进 PawnOrderService.OrderFromJob，因为 StartJob 那道新拦截
    ///      （Patch_MirrorStartJob）要用**同一套**翻译，两处各写一份迟早对不上。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_JobTracker), "TryTakeOrderedJob")]
    public static class Patch_MirrorOrderedJob
    {
        static bool Prefix(Pawn_JobTracker __instance, Job job, Pawn ___pawn, JobTag? tag,
                           bool requestQueueing, ref bool __result)
        {
            try
            {
                // pawn 字段是 protected，只能靠 Harmony 的 ___ 前缀取。
                Pawn p = ___pawn;
                if (!PawnOrderService.IsMirrorPawn(p) || job == null)
                {
                    return true;
                }
                // 原版 TryTakeOrderedJob 里排队判据是
                //   `isDownEvent = KeyBindingDefOf.QueueOrder.IsDownEvent; isDownEvent |= requestQueueing;`
                // （Verse.AI/Pawn_JobTracker.cs:904-909）。镜像端照抄这两个来源，图主端才不会
                // "我按着 Shift 排的队，结果它把我手上的活打断了"。
                bool queueKey = false;
                try
                {
                    queueKey = KeyBindingDefOf.QueueOrder != null && KeyBindingDefOf.QueueOrder.IsDownEvent;
                }
                catch
                {
                }
                PawnOrder order = PawnOrderService.OrderFromJob(
                    p, job, requestQueueing || queueKey, PawnOrderService.TagNameOf(tag));
                if (order == null)
                {
                    return true;
                }
                PawnOrderService.Send(order);
                __result = false;
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror ordered job intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>征召 / 解除征召：镜像图上改的是一个本地副本，改了也没人算，必须送给图主。</summary>
    [HarmonyPatch(typeof(Pawn_DraftController), "Drafted", MethodType.Setter)]
    public static class Patch_MirrorDraftToggle
    {
        static bool Prefix(Pawn_DraftController __instance, bool value)
        {
            try
            {
                // 镜像流自己把图主的状态写过来时要放行，否则会被当成玩家操作再发回去，
                // 两边每 16 ms 对着打（见 PawnOrderService.SuppressLocalIntercepts 的注释）。
                if (PawnOrderService.SuppressLocalIntercepts)
                {
                    return true;
                }
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.IsMirrorPawn(p))
                {
                    return true;
                }
                if (__instance.Drafted == value)
                {
                    return true;
                }
                PawnOrderService.Send(new PawnOrder
                {
                    Kind = value ? "draft" : "undraft",
                    PawnId = PawnOrderService.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                });
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror draft intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 技能：施法也要在真图上发生，镜像图上放技能只会消耗一个假冷却。
    /// </summary>
    [HarmonyPatch(typeof(Ability), "Activate", new Type[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo) })]
    public static class Patch_MirrorAbility
    {
        static bool Prefix(Ability __instance, LocalTargetInfo target, LocalTargetInfo dest)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.IsMirrorPawn(p))
                {
                    return true;
                }
                PawnOrderService.Send(new PawnOrder
                {
                    Kind = "ability",
                    PawnId = PawnOrderService.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                    DefName = __instance.def != null ? __instance.def.defName : "",
                    // 同 attack：技能目标也是镜像图上的 thing，编号带着两亿级偏移，
                    // 必须换回图主的原始编号，否则图主那边查不到目标、技能落空。
                    TargetId = PawnOrderService.ToOriginalThingId(target.Thing, p.Map),
                    CellX = target.HasThing ? 0 : target.Cell.x,
                    CellZ = target.HasThing ? 0 : target.Cell.z,
                });
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror ability intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 征召中不许 AI 派活（入口一）：think tree 出活的那一下。
    ///
    /// 为什么打这里：图主端每一条 AI 活最后都从这两个方法进 StartJob ——
    ///   Pawn_JobTracker.JobTrackerTickInterval（:203，curJob==null 时）-> TryFindAndStartJob（:601）
    ///   Pawn_JobTracker.EndCurrentJob（:472，startNewJob=true 时）-> TryFindAndStartJob
    /// 而玩家命令走 PawnOrderService.Give -> StartJob，**不经过**这里，所以拦它不影响操作。
    /// 落地 lord（LordJob_VisitColony）的 duty 也是从 think tree 的 ThinkNode_Duty 出活的，
    /// 一起被这道闸门挡住，见 PawnOrderService.MustNotBeGivenAiJob 上面那段取证。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_JobTracker), "TryFindAndStartJob")]
    public static class Patch_DraftedGuestNoAiJob_ThinkTree
    {
        static bool Prefix(Pawn ___pawn)
        {
            try
            {
                if (!PawnOrderService.MustNotBeGivenAiJob(___pawn))
                {
                    return true;
                }
                PawnOrderService.NoteDraftedGate(___pawn, "TryFindAndStartJob");
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] drafted think-tree gate failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 「开火模式」：`Pawn_DraftController.FireAtWill` 的 setter。
    ///
    /// 为什么必须单独拦：原版那个 Command_Toggle（RimWorld/Pawn_DraftController.cs:197-212）的
    /// toggleAction 只有一句 `FireAtWill = !FireAtWill`（:203-206），**不产生任何 job** ——
    /// Patch_MirrorOrderedJob 那条链一点都管不到它。不拦的话镜像端只是改了一个本地布尔，
    /// 图主那边那个人照旧自己判断打不打，按钮画出来的状态是假的。
    ///
    /// 不本地改值（直接 return false）：和征召那条同一个纪律 —— 值以图主回传的
    /// `MirrorStream.ExtraFireAtWill` 位为准。否则两边各记一份，"点了没反应"和
    /// "点了闪一下又弹回去"会同时出现。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_DraftController), "FireAtWill", MethodType.Setter)]
    public static class Patch_MirrorFireAtWill
    {
        static bool Prefix(Pawn_DraftController __instance, bool value)
        {
            try
            {
                // 镜像流自己把图主的状态写过来时要放行，否则会被当成玩家操作再发回去，
                // 两边每 16 ms 对着打（同 Patch_MirrorDraftToggle，见 SuppressLocalIntercepts 注释）。
                if (PawnOrderService.SuppressLocalIntercepts)
                {
                    return true;
                }
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.IsMirrorPawn(p))
                {
                    return true;
                }
                if (__instance.FireAtWill == value)
                {
                    return true;
                }
                PawnOrderService.Send(new PawnOrder
                {
                    Kind = "fireatwill",
                    PawnId = PawnOrderService.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                    On = value,
                });
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror fire-at-will intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 镜像 pawn 身上那把"真装备"**一条路都不许掉到地上**。
    ///
    /// 那把枪是 `PawnStatePacket.MirrorGear` 用 `ThingMaker.MakeThing` 造的，只属于 pawn
    /// （`Spawned == false` / `Map == null` / `holdingOwner == pawn.equipment` 里那个 ThingOwner），
    /// 不进 `ListerThings` / `ThingGrid`。但原版有三条路会主动把它丢到地图上 —— 一丢就是
    /// **真的进了地图**：从那以后它能被捡、被点、被存进下一份地图片段，而图主那边还有
    /// 一模一样的一把，等于凭空多一件。
    ///
    ///   1) `Verse/Pawn.cs:1415` `SpawnSetup → equipment?.Notify_PawnSpawned()`
    ///      → `Pawn_EquipmentTracker.cs:341-354`：`HasAnything() && pawn.Downed && !InBed()`
    ///      就 `DropAllEquipment(pawn.Position)`（`kindDef.destroyGearOnDrop` 则改成销毁）。
    ///      镜像端 `MirrorStream.ApplyState` 用 `GenSpawn.Spawn` 把"离开视野又回来"的人摆回图上，
    ///      倒地的到处都是 —— 这条路必踩。
    ///   2) `Verse/Pawn_HealthTracker.cs:856-858` `SetDowned → DropAndForbidEverything(...)`
    ///      → `Verse/Pawn.cs:2921 equipment?.DropAllEquipment(...)`。镜像端的"倒地"是 HealthSync
    ///      照抄图主的伤病推出来的，同样会走 SetDowned。
    ///   3) `Pawn_EquipmentTracker.MakeRoomFor`（:125-143）—— 装第二把主手武器时先把旧的丢地上。
    /// 三条最后都落到 `TryDropEquipment`（`Pawn_EquipmentTracker.cs:150-167`），它里面是
    /// `equipment.TryDrop` → `GenDrop.TryDropSpawn`（`Verse/ThingOwner.cs:876-890`）—— 就是 Spawn。
    /// 所以闸设在这一个方法上：返回 false 的意思是"这一次丢不出去"（不是"丢到别处"）。
    ///
    /// 玩家自己点「丢下」**不走这条路**（那是 `JobDefOf.DropEquipment` 的 job，已经被
    /// Patch_MirrorOrderedJob 翻成 `dropweapon` 命令发给图主），所以对玩家的操作没有副作用。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.TryDropEquipment))]
    public static class Patch_MirrorGearNoDrop
    {
        static bool Prefix(Pawn_EquipmentTracker __instance, ref ThingWithComps resultingEq, ref bool __result)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.OnMirrorMap(p))
                {
                    return true;
                }
                resultingEq = null;
                __result = false;
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>
    /// 同上，另一条口子：`DropAndForbidEverything` 在"人在容器里"那一支走的是
    /// `TryTransferEquipmentToContainer`（`Verse/Pawn.cs:2903-2906`），它不 Spawn，
    /// 但会把枪塞进那个容器（运输舱 / 尸体的持有链）。塞进去之后它就成了别人容器里的
    /// **真东西**，一样是凭空多一件。一起挡住。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_EquipmentTracker), nameof(Pawn_EquipmentTracker.TryTransferEquipmentToContainer))]
    public static class Patch_MirrorGearNoTransfer
    {
        static bool Prefix(Pawn_EquipmentTracker __instance, ref bool __result)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.OnMirrorMap(p))
                {
                    return true;
                }
                __result = false;
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    // ---- 镜像 pawn 身上的"真衣服"也不许掉到地上 --------------------------------------
    //
    // 和上面那把枪同型（同一件事的两个半场），2026-12-10 由 S2 提出来补上。
    //
    // **为什么是同一件事**：镜像 pawn 身上的衣服是 `PawnStatePacket.MirrorGear` 用
    // `ThingMaker.MakeThing` 在本端造的，只挂在 `pawn.apparel.wornApparel`（一个 ThingOwner）里，
    // 不进 `ListerThings` / `ThingGrid`。任何一次"丢到地上"都会顺着
    // `ThingOwner.TryDrop` → `GenDrop.TryDropSpawn` **在本端凭空 Spawn 一件真东西**，
    // 而图主那边他本来就穿着这一件 —— 等于复制。
    //
    // **反编译核对的签名（ilspycmd，本机 `C:\steam\...\Assembly-CSharp.dll`，FileVersion 1.7.9833.26819）**：
    // 类型是 `RimWorld.Pawn_ApparelTracker`（**不是** Verse），`pawn` 字段是 public。
    //   :492  public bool TryDrop(Apparel ap)                                  → 转调下面那个
    //   :498  public bool TryDrop(Apparel ap, out Apparel resultingAp)          → 转调下面那个
    //   :503  public bool TryDrop(Apparel ap, out Apparel resultingAp, IntVec3 pos, bool forbid = true)
    //             { if (wornApparel.TryDrop(ap, pos, pawn.MapHeld, ThingPlaceMode.Near, out resultingAp)) … }
    //   :526  public void DropAll(IntVec3 pos, bool forbid = true, bool dropLocked = true,
    //                             Predicate<Apparel> selector = null)   ← **void**，循环调 :503
    //   :558  public void DropAllOrMoveAllToInventory(Predicate<Apparel> selector = null)
    //   :516  public bool TryMoveToInventory(Apparel apparel)
    //   :570  public void DestroyAll(DestroyMode mode = DestroyMode.Vanish)
    //
    // **两点和交办时的假设不一样，写清楚**：
    //   1) 这个版本**没有 `TryDropAll`**（全库只有 `Verse.ThingOwner.TryDropAll`，那是另一个类型，
    //      几百处原版代码在用，**绝不能**对它下闸）。`Pawn_ApparelTracker` 上对应的批量口子叫
    //      `DropAll`，返回 void。所以这里挂的是 `TryDrop(4 参重载)` + `DropAll`，不是 `TryDropAll`。
    //   2) 真正的"丢"只有一处：`Pawn_ApparelTracker.cs:505` 的 `wornApparel.TryDrop(...)`。
    //      所有重载、`DropAll`、`DropAllOrMoveAllToInventory` 的内核最后都落到那个 4 参 `TryDrop`。
    //      所以**只要闸住 4 参那一个**，其余全部自动失效（它们本身不再做别的事）。
    //      `DropAll` 再单独挂一道只是为了少跑一圈循环 + 留一行日志，不是必需。
    //
    // **踩到这条路的是谁（反编译全库搜过）**：
    //   · `Verse/Pawn.cs:3914` `Strip()` → `apparel?.DropAll(pos, forbid: false, Destroyed)`
    //     （剥尸体 / 剥囚犯 / 剥敌人，镜像图上被剥的那个是我们自己人的镜像时就会凭空多一件）
    //   · `Verse.AI/JobDriver_RemoveApparel.cs:43`、`RimWorld/JobDriver_Wear.cs:140`（换衣服先丢旧的）、
    //     `RimWorld/JobDriver_ForceTargetWear.cs:199`（强迫别的人换）
    //   · `RimWorld/Pawn_MutantTracker.cs:338` `pawn.apparel.DropAll(pawn.Position)`
    // 判据照 `Patch_MirrorGearNoDrop`：`PawnOrderService.OnMirrorMap(p)` —— 只对**镜像图上的 pawn**，
    // 不分谁的兵（别人的兵在本端掉一地同样是凭空多一件）。真图上的真 pawn 一条都不受影响。
    // 方向是 fail-closed：返回 false = "这一次丢不出去"（不是"丢到别处"），异常时 catch 回去放行。

    /// <summary>
    /// 镜像图上的衣服不许掉到地上。挂 `Pawn_ApparelTracker.TryDrop` 的**4 参重载**
    /// （`:503`）—— 它是 1 参 / 2 参两个重载和 `DropAll` 的共同内核，闸住这一个就都挡住了。
    ///
    /// 为什么用 `TargetMethod()` 而不是 `[HarmonyPatch(typeof(...), "TryDrop", new Type[]{…})]`：
    /// 那个重载带一个 `out Apparel` 参数，attribute 里要写 `typeof(Apparel).MakeByRefType()`，
    /// 而方法调用**不是**合法的 attribute 常量表达式（编译期就直接报错）。Harmony 给了
    /// `TargetMethod()` 这条约定，`Bootstrap.PatchEveryClass` 走 `CreateClassProcessor(t).Patch()`
    /// 正好支持它（解析不到方法时 Harmony 会抛，被 Bootstrap 逐类接住并打一行
    /// `patch class FAILED`，其它补丁照挂 —— 和别的补丁类同样的失败语义）。
    /// </summary>
    [HarmonyPatch]
    public static class Patch_MirrorApparelNoDrop
    {
        /// <summary>前几行 + 之后每 50 行一条。挡下来的每一件都打日志会刷屏（剥一个人的衣服能十几件）。</summary>
        private static int _hits;

        static System.Reflection.MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(Pawn_ApparelTracker), "TryDrop", new Type[]
            {
                typeof(Apparel), typeof(Apparel).MakeByRefType(), typeof(IntVec3), typeof(bool)
            });
        }

        static bool Prefix(Pawn_ApparelTracker __instance, Apparel ap, ref Apparel resultingAp, ref bool __result)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.OnMirrorMap(p))
                {
                    return true;
                }
                // out 参数必须自己写掉：前缀返回 false 时原方法体不跑，不给值调用方会读到不确定的东西
                // （同 Patch_MirrorGearNoDrop 的 resultingEq）。
                resultingAp = null;
                __result = false;
                _hits++;
                if (_hits <= 5 || _hits % 50 == 0)
                {
                    RimLog.Message("[PeaceOrWar] mirror apparel drop BLOCKED id=" + p.thingIDNumber +
                                   " who=" + (p.LabelShort ?? "?") +
                                   " apparel=" + (ap != null && ap.def != null ? ap.def.defName : "?") +
                                   " hits=" + _hits +
                                   "（镜像身上这件衣服是本端造的，丢下去就是凭空多一件）");
                }
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>
    /// 同上，批量口子：`Pawn_ApparelTracker.DropAll`（`:526`，**void**，无重载）。
    ///
    /// 功能上多余（它只是循环调上面那个已被闸住的 `TryDrop`），但留着更清楚：
    /// 一次整身剥光只留一行日志，不用看十几个静默的 no-op；而且万一以后原版改了
    /// `DropAll` 的实现（例如改成自己 Spawn），这里已经是关着的。
    /// 挂在 void 方法上，返回 false = 整个方法体不执行，没有 `__result` 要写。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.DropAll))]
    public static class Patch_MirrorApparelNoDropAll
    {
        private static int _hits;

        static bool Prefix(Pawn_ApparelTracker __instance)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.OnMirrorMap(p))
                {
                    return true;
                }
                _hits++;
                if (_hits <= 5 || _hits % 50 == 0)
                {
                    RimLog.Message("[PeaceOrWar] mirror apparel DropAll BLOCKED id=" + p.thingIDNumber +
                                   " who=" + (p.LabelShort ?? "?") + " hits=" + _hits);
                }
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>
    /// 同上，另一条口子：`Pawn_ApparelTracker.TryMoveToInventory(Apparel)`（`:516`，**bool**，无重载）。
    ///
    /// 它不 Spawn，但它是单向的本地状态改写：`Remove(apparel)` 把衣服从 wornApparel 里摘掉，
    /// 再 `pawn.inventory.innerContainer.TryAdd(apparel)` 塞进背包 —— 镜像 pawn 身上少一件、
    /// 背包里多一件，图主那边一无所知。走到它的原版路径是
    /// `DropAllOrMoveAllToInventory:558-568`（人在**不在图上**时走 `MoveAllToInventory:542`）。
    /// 判据与遮挡方向同上：`OnMirrorMap` + fail-closed（返回 false = 这次挪不动）。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.TryMoveToInventory))]
    public static class Patch_MirrorApparelNoMoveToInventory
    {
        private static int _hits;

        static bool Prefix(Pawn_ApparelTracker __instance, Apparel apparel, ref bool __result)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.OnMirrorMap(p))
                {
                    return true;
                }
                __result = false;
                _hits++;
                if (_hits <= 5 || _hits % 50 == 0)
                {
                    RimLog.Message("[PeaceOrWar] mirror apparel move-to-inventory BLOCKED id=" + p.thingIDNumber +
                                   " who=" + (p.LabelShort ?? "?") +
                                   " apparel=" + (apparel != null && apparel.def != null ? apparel.def.defName : "?") +
                                   " hits=" + _hits);
                }
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>
    /// 同上，最后一条口子：`Pawn_ApparelTracker.DestroyAll(DestroyMode)`（`:570`，**void**，无重载）。
    ///
    /// `wornApparel.ClearAndDestroyContents(mode)` —— 不 Spawn，但那件衣服在镜像端被**销毁**了。
    /// 走到它的原版路径：`Verse/Pawn.cs:2890-2896` 的 `DropAndForbidEverything`（`kindDef.destroyGearOnDrop`
    /// 那一支，`SetDowned` / `Notify_PawnKilled` 都会调）、`Pawn_MutantTracker.cs:338-342`、
    /// `HediffComp_DissolveGearOnDeath:39`、`HediffComp_ExplodeOnDeath:15` 等等。
    /// 镜像端这件衣服本来就是本端造的假件，销毁它对图主没有任何意义，反而让画面少一层、
    /// 下一包 `MirrorGear` 再补回来（闪烁）。同装备那边 `Patch_MirrorGearNoTransfer` 的口径：一起挡住。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_ApparelTracker), nameof(Pawn_ApparelTracker.DestroyAll))]
    public static class Patch_MirrorApparelNoDestroyAll
    {
        private static int _hits;

        static bool Prefix(Pawn_ApparelTracker __instance)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.OnMirrorMap(p))
                {
                    return true;
                }
                _hits++;
                if (_hits <= 5 || _hits % 50 == 0)
                {
                    RimLog.Message("[PeaceOrWar] mirror apparel DestroyAll BLOCKED id=" + p.thingIDNumber +
                                   " who=" + (p.LabelShort ?? "?") + " hits=" + _hits);
                }
                return false;
            }
            catch
            {
                return true;
            }
        }
    }

    /// <summary>征召中不许 AI 派活（入口二）：扰动 / lord 转场触发的重新评估。
    /// CheckForJobOverride 自己从 think tree 拿活并 StartJob，不经过 TryFindAndStartJob
    /// （Pawn_JobTracker.cs:571-590），只堵入口一会漏这条。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_JobTracker), "CheckForJobOverride")]
    public static class Patch_DraftedGuestNoAiJob_Override
    {
        static bool Prefix(Pawn ___pawn)
        {
            try
            {
                if (!PawnOrderService.MustNotBeGivenAiJob(___pawn))
                {
                    return true;
                }
                PawnOrderService.NoteDraftedGate(___pawn, "CheckForJobOverride");
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] drafted override gate failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 武器「施放/开火」的后半条路：`Verse.Verb.TryStartCastOn`。
    ///
    /// **为什么这个补丁只算"后半条"**：玩家点原版那个武器「开火」按钮、或者右键敌人选「射击」，
    /// 走的都是 Verb.OrderForceTarget → TryTakeOrderedJob（见 OrderFromJob 里那段反编译记录），
    /// 那条已经由 Patch_MirrorOrderedJob 拦成 kind=shoot 了。TryStartCastOn 是**另外**几条路：
    ///   · Verse/Pawn.cs:2982 `Pawn.TryStartAttack` → verb.TryStartCastOn（JobDriver_AttackStatic /
    ///     JobDriver_Wait 每 tick 调它；镜像图上不 tick，所以正常轮不到，但 mod 会）。
    ///   · Verse.AI/Toils_Combat.cs:91、RimWorld/Pawn_MeleeVerbs.cs:110。
    ///   · 别的 mod 自己直接调 verb.TryStartCastOn（这正是不拦就"本地悄悄改 stance"的那种）。
    /// 不拦的后果：本地 TryStartCastOn 会给镜像 pawn 挂 Stance_Warmup、把 verb 置成 Bursting、
    /// 消耗弹药/冷却，而图主那边什么都不知道 —— 两个计算者。
    ///
    /// 打的是 6 参数那个**虚**重载：5 参数那个非虚重载只是转调它（Verse/Verb.cs:319-322），
    /// 唯一的两个 override（RimWorld/Verb_CastAbility.cs:160、Verse/Verb_ShootBeam.cs:174）
    /// 都 `base.TryStartCastOn` 回来，所以这一个补丁覆盖全部入口。
    ///
    /// **不拦技能自己的 verb**：`DirectOwner is Ability` 直接放行 —— 技能那条路要的结果是
    /// "放技能"，由 Patch_MirrorAbility（Activate）和 Patch_MirrorAbilityQueue（QueueCastingJob）
    /// 负责；在这里拦会把一条技能当成"武器开火"发给图主，两件事都错。
    /// </summary>
    [HarmonyPatch(typeof(Verb), "TryStartCastOn", new Type[]
    {
        typeof(LocalTargetInfo), typeof(LocalTargetInfo),
        typeof(bool), typeof(bool), typeof(bool), typeof(bool)
    })]
    public static class Patch_MirrorVerbCast
    {
        static bool Prefix(Verb __instance, LocalTargetInfo castTarg, ref bool __result)
        {
            try
            {
                if (__instance == null)
                {
                    return true;
                }
                // 只看 caster 是 pawn 的：炮塔/建筑（CasterIsPawn=false）有自己的路，
                // 不在这一轮范围里，拿不准就放行。
                Pawn p = __instance.CasterPawn;
                if (!PawnOrderService.IsMirrorPawn(p))
                {
                    return true;
                }
                if (__instance.verbProps == null)
                {
                    return true;
                }
                if (__instance.DirectOwner is Ability)
                {
                    return true;
                }
                bool melee = __instance.verbProps.IsMeleeAttack;
                PawnOrder order = new PawnOrder
                {
                    // 近战 verb 走旧 kind=attack（和 job 那条链同一个口径）；
                    // 远程 verb 走新 kind=shoot。
                    Kind = melee ? "attack" : "shoot",
                    PawnId = PawnOrderService.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                    TargetId = PawnOrderService.ToOriginalThingId(castTarg.Thing, p.Map),
                    CellX = castTarg.HasThing ? 0 : castTarg.Cell.x,
                    CellZ = castTarg.HasThing ? 0 : castTarg.Cell.z,
                };
                if (!melee)
                {
                    order.DefName = PawnOrderService.WeaponDefNameOf(__instance, p);
                    order.VerbIndex = PawnOrderService.VerbIndexOf(__instance);
                }
                else
                {
                    // 近战 verb 那条路图主端要给 AttackMelee（原版 Verb.OrderForceTarget:547 就是它），
                    // 不管目标是 Pawn 还是墙/树；带上 defName 让图主端别再去猜（同 Execute 的 attack 分支）。
                    order.JobDefName = JobDefOf.AttackMelee.defName;
                }
                PawnOrderService.Send(order);
                // 本地一次都不施放：stance / burst 状态只能由图主那边那个真人算。
                __result = false;
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror verb cast intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 镜像图上"不走 TryTakeOrderedJob 的那一半指令"：`Pawn_JobTracker.StartJob`。
    ///
    /// **为什么必须补这道**：很多原版/mod 指令是直接 `pawn.jobs.StartJob(...)` 的，压根不经过
    /// TryTakeOrderedJob，所以以前点了只有镜像本地变（图主收不到）。反编译核对过 StartJob 是
    /// **单**重载（Verse.AI/Pawn_JobTracker.cs:252，13 个可选参数），按方法名挂不会歧义。
    ///
    /// **为什么敢挂在这个几乎所有 AI 都过的口子上**：镜像图的整段 tick 窗口是被掐掉的 ——
    /// `MapMirror.Prefix_MapPreTick` 返回 false（MapMirror.cs:852/1291），MapPreTick→TickList.Tick
    /// →MapPostTick 那一轮对镜像图整个跳过，think tree / job driver 一步都不跑。所以镜像 pawn 身上
    /// 出现的 StartJob 只可能是"tick 之外的代码"发起的：玩家点的指令，或者我们自己的同步写入。
    /// 为了万一，还是加了三道 fail-open：
    ///   1) SuppressLocalIntercepts 亮着（同步写入期间）→ 放行；
    ///   2) jobGiver / thinkTree / fromQueue 任一非空 → 那是 think tree 或队列内部产生的活，放行；
    ///   3) 不是"本端自己人"（IsLocalOwnPawn）→ 放行，别人的兵轮不到我下命令。
    /// 再加一道硬保护：LayDown / Deathrest 放行（床上状态是镜像同步写进来的，见下）。
    ///
    /// **落地那一半仍然在本地发生**（返回 false 就是"这次 StartJob 别执行"），
    /// 翻译成命令发走的是 PawnOrderService.OrderFromJob —— 和 TryTakeOrderedJob 同一套翻译，
    /// 所以 Goto→move、AttackStatic→shoot、能力 job→cast、其余→job。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_JobTracker), "StartJob")]
    public static class Patch_MirrorStartJob
    {
        static bool Prefix(Pawn ___pawn, Job newJob, ThinkNode jobGiver, ThinkTreeDef thinkTree,
                           bool fromQueue, JobTag? tag)
        {
            try
            {
                if (PawnOrderService.SuppressLocalIntercepts)
                {
                    return true;
                }
                if (newJob == null || newJob.def == null)
                {
                    return true;
                }
                Pawn p = ___pawn;
                if (!PawnOrderService.IsMirrorPawn(p))
                {
                    return true;
                }
                if (jobGiver != null || thinkTree != null || fromQueue)
                {
                    return true;
                }
                if (!PawnOrderService.IsLocalOwnPawn(p))
                {
                    return true;
                }
                // 床上状态：`MirrorStream.SendState.cs:872` 给镜像 pawn 补的 LayDown job 是
                // "把图主那边他正睡在哪张床上画出来"用的状态，不是玩家命令。它还没包进
                // SuppressLocalIntercepts（清单交出去了），所以这里先自己挡一次 —— 否则每包
                // 都会变成一条"让图主那边躺下"的真命令（16ms 一条，还带不存在的目标）。
                // 玩家自己点的"去睡"走 TryTakeOrderedJob（TryTakeOrderedJob → EnqueueFirst →
                // → CheckForJobOverride → StartJob(fromQueue:true)，上面那道 fromQueue 已经放行），
                // 不经过这里，不受影响。
                //
                // 这一条是**故意**反向的（拦下来但不发命令）：镜像图上躺着只是画面，
                // 真躺下永远是图主那边算的。四个躺下的 def 一起挡，因为 SendState 那边
                // 以后换成 LayDownAwake / LayDownResting / Deathrest 时不该再踩一次。
                if (newJob.def == JobDefOf.LayDown || newJob.def == JobDefOf.LayDownAwake ||
                    newJob.def == JobDefOf.LayDownResting || newJob.def == JobDefOf.Deathrest)
                {
                    return true;
                }
                PawnOrder order = PawnOrderService.OrderFromJob(p, newJob, false, PawnOrderService.TagNameOf(tag));
                if (order == null)
                {
                    return true;
                }
                RimLog.Message("[PeaceOrWar] mirror start job intercepted job=" + newJob.def.defName +
                               " pawn=" + (p.LabelShort ?? "?") + " -> kind=" + order.Kind);
                PawnOrderService.Send(order);
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror start job intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 技能「排队施法」：`Ability.QueueCastingJob`（LocalTargetInfo 那个重载）。
    ///
    /// 反编译核对（ilspycmd，Assembly-CSharp 1.7.9833）—— Command_Ability / Command_Psycast 到底
    /// 走哪条路，逐个查过：
    ///   · `Command_Psycast` 是 `Command_Ability` 的子类，**没有**重写 ProcessInput，
    ///     只重写了 TopRightLabel / DisabledCheck（RimWorld/Command_Psycast.cs）。
    ///   · `Command_Ability.ProcessInput`（RimWorld/Command_Ability.cs:198-232）：
    ///       - 需要目标的：`Find.Targeter.BeginTargeting(ability.verb)` → Targeter →
    ///         `Verb_CastAbility.OrderForceTarget`（RimWorld/Verb_CastAbility.cs:64-75，**重写过**）
    ///         → `ability.QueueCastingJob(target, null)`；
    ///       - 不需要目标的：直接 `ability.QueueCastingJob(ability.pawn, LocalTargetInfo.Invalid)`；
    ///       - targetWorldCell（世界地图目标）：`ability.QueueCastingJob(GlobalTargetInfo)` ← 另一条重载。
    ///   · 也就是说技能按钮**既不经过** Verb.TryStartCastOn，**也不经过** Ability.Activate ——
    ///     Activate 只有在该技能 nonInterruptingSelfCast 时才会被 verb 那条路叫到。
    ///     以前这条链唯一被拦到的地方是下游的 TryTakeOrderedJob（CastAbilityOnThing 那条 job
    ///     被当成通用 job 转发，而 job.ability / job.verbToUse 全丢 → 图主端 driver 废掉）。
    /// 所以补这个重载：命令用新 kind=cast，图主端用 Ability.GetJob 重建原版那条施法 job。
    ///
    /// `QueueCastingJob(GlobalTargetInfo)` 那条重载**没补**（见交付说明里"没把握/要主会话定"）：
    /// 世界地图目标需要一个"目标地块号"字段，DTO 里目前没有，硬塞进 TileId 会把语义搞乱。
    /// </summary>
    [HarmonyPatch(typeof(Ability), "QueueCastingJob", new Type[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo) })]
    public static class Patch_MirrorAbilityQueue
    {
        static bool Prefix(Ability __instance, LocalTargetInfo target, LocalTargetInfo destination)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.IsMirrorPawn(p))
                {
                    return true;
                }
                // 原版 QueueCastingJob 的头一句（RimWorld/Ability.cs:613）：
                // `if (!CanQueueCast || !CanApplyOn(target)) return;` —— 条件不满足时原版什么都
                // 不做（不弹确认框、不建 job）。照抄，并且**不发命令**：镜像端图主那边是同一个人、
                // 同一份状态，这边判定不能施法，那边也一定施不了。返回 false 而不是 true，
                // 是因为放行回原版虽然也不做事，但会去碰 ShowCastingConfirmationIfNeeded 那条链。
                if (!__instance.CanQueueCast || !__instance.CanApplyOn(target))
                {
                    return false;
                }
                PawnOrder order = new PawnOrder
                {
                    Kind = "cast",
                    PawnId = PawnOrderService.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                    DefName = __instance.def != null ? __instance.def.defName : "",
                    // 同 attack/ability：镜像图上的 thing 编号带着按地块分段的两亿级偏移，
                    // 必须换回图主的原始编号，否则图主那边查不到目标。
                    TargetId = PawnOrderService.ToOriginalThingId(target.Thing, p.Map),
                    CellX = target.HasThing ? 0 : target.Cell.x,
                    CellZ = target.HasThing ? 0 : target.Cell.z,
                };
                if (destination.IsValid)
                {
                    order.TargetBId = PawnOrderService.ToOriginalThingId(destination.Thing, p.Map);
                    order.CellBX = destination.HasThing ? 0 : destination.Cell.x;
                    order.CellBZ = destination.HasThing ? 0 : destination.Cell.z;
                }
                // 确认弹窗：原版 QueueCastingJob 是先 ShowCastingConfirmationIfNeeded 再建 job
                // （RimWorld/Ability.cs:622-626）—— 有些技能（def.confirmationDialogText 非空）
                // 点下去要先弹个确认框。弹窗必须留在**下单的人**这边（镜像端）弹，
                // 图主端那边不能再弹（别人的订单卡在我屏幕上等人点，就永远执行不了），
                // 所以这里照原版弹窗，只是把 cast 动作换成"发这条命令"。
                Window w = __instance.ConfirmationDialog(target, () => PawnOrderService.Send(order));
                if (w != null)
                {
                    Find.WindowStack.Add(w);
                }
                else
                {
                    PawnOrderService.Send(order);
                }
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror ability queue intercept failed: " + e.Message);
                return true;
            }
        }
    }

    // ---- 世界地图目标技能（原版只有 Farskip 一个；mod 挂 targetWorldCell 的走同一条路）------

    /// <summary>
    /// 世界图目标的**选择器预校验**：`Ability.ValidateGlobalTarget(GlobalTargetInfo)`
    /// （RimWorld/Ability.cs:690-700，非虚，单重载）。
    ///
    /// **为什么必须放行这一道，否则上面那些钩子一个都走不到**（2026-12-10 用户拍板后反编译核过）：
    /// 世界图目标的选人/落点链是
    ///   `Command_Ability.ProcessInput:218-226`
    ///     → `Find.WorldTargeter.BeginTargeting(action, canTargetTiles:true, mouseAttachment,
    ///        closeWorldTabWhenFinished, onUpdate, extraLabelGetter:ability.WorldMapExtraLabel,
    ///        canSelectTarget: ability.ValidateGlobalTarget)`（WorldTargeter.cs:51 的参数序，
    ///        第 7 个正好是 `canSelectTarget`）
    ///     → 点击时 `WorldTargeter.ProcessInputEvents:90-95`
    ///          `(canSelectTarget == null || canSelectTarget(arg)) && action(arg)`
    ///     → `action` 是 Command_Ability 那个 lambda，里面**又**判一次 `ability.ValidateGlobalTarget(t)`
    ///  → 也就是说：这一个方法不返回 true，**点击就被丢掉**，`QueueCastingJob(GlobalTargetInfo)`
    ///    根本不会被调用（上一轮挂的两个钩子永远等不到）。
    ///
    /// `ValidateGlobalTarget` 本体（:690-700）只是对每个 `CompAbilityEffect` 调
    /// `Valid(target, throwMessages: true)`。卡住我们的是 Farskip 的覆盖：
    /// `CompAbilityEffect_Farskip.Valid:189-205` → `ShouldEnterMap:163-178` 要
    /// `target.WorldObject is MapParent { HasMap: not false }`，而 `MapParent.HasMap => Map != null`
    /// 问的是"**我这台机器上**有没有这位 MapParent 的地图"；访客机对别人的据点恒 null
    /// （`MapMirror` 从不给镜像图设 `Map.Parent`，全库搜过）→ 必假。
    /// 所以这个"合法"与否的判断在镜像端**没有可用的输入**，按用户 2026-12-10 的口径
    /// （世界图目标的校验与执行都交给图主），这里直接放行给图主判。
    ///
    /// **只放行这几种**（别的一律走原版）：
    ///   · 施法者是**镜像图上的本端自己人**（`IsMirrorPawn && IsLocalOwnPawn`）；
    ///   · 目标形状**发得过去**（`CanShipWorldTarget`：WorldObject 或空地块；Thing / cell+map 放行也没用，
    ///     发不过去，仍按原版判定）。
    /// 放行方式 `__result = true; return false;` —— 原方法体一行不跑 ⇒ **不弹消息、不碰本地状态**
    /// （`throwMessages: true` 那条链彻底跳过）。
    ///
    /// **踩下去会不会本地执行？不会：** 放行只让"点击"这件事通过；真正动手的两处
    /// `Ability.QueueCastingJob(GlobalTargetInfo)`（Patch_MirrorAbilityQueueWorld）和
    /// `Ability.Activate(GlobalTargetInfo)` / `Psycast.Activate(GlobalTargetInfo)`
    /// （Patch_MirrorAbilityActivateWorld）都在镜像端被前缀拦死、只发命令，
    /// 图主端那边才用原版 `CanQueueCast` / `CanApplyOn(gt)` / `Valid(gt)` 判并执行。
    ///
    /// **没挂哪些（也是故意的）**：
    ///   · `CompAbilityEffect.Valid(GlobalTargetInfo, bool)`：全库**只有** `Ability.ValidateGlobalTarget:694`
    ///     一处调它（grep 过），放行上面那一个就够；再挂它就成重复放行。
    ///   · `Ability.CanApplyOn(GlobalTargetInfo)`：只被 `QueueCastingJob(GlobalTargetInfo):642` 和
    ///     `WarmupTick:929` 调；前者在镜像端已被我们的前缀取代、后者只发生在图主的真 pawn 上。
    ///     镜像端不需要它放行，而图主端要靠它真判，绝不能动。
    ///   · `Ability.CanQueueCast` / `Ability.GizmoDisabled` / `Ability.CanCast`：那是"技能按钮灰不灰"，
    ///     用的是冷却/次数/灵能焦点这类**镜像端状态**，放行会造出点得到但永远失败的按钮
    ///     （属"乱放行"）。若实测发现按钮在镜像端是灰的，那是另一件事（能力状态没镜像），另议。
    /// </summary>
    [HarmonyPatch(typeof(Ability), nameof(Ability.ValidateGlobalTarget))]
    public static class Patch_MirrorAbilityValidateGlobalTarget
    {
        static bool Prefix(Ability __instance, GlobalTargetInfo target, ref bool __result)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.IsMirrorPawn(p) || !PawnOrderService.IsLocalOwnPawn(p))
                {
                    return true;
                }
                if (!PawnOrderService.CanShipWorldTarget(target))
                {
                    return true;
                }
                __result = true;
                return false;
            }
            catch (Exception e)
            {
                // fail-open：判不出来就走原版（原版大概率会拒，那是安全方向：不本地施法）。
                RimLog.Error("[PeaceOrWar] mirror world target validate bypass failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 技能「世界图目标排队施法」：`Ability.QueueCastingJob(GlobalTargetInfo)`（RimWorld/Ability.cs:640）。
    ///
    /// **这是原版世界图目标技能的唯一入口**（反编译核过全链）：
    ///   `Command_Ability.ProcessInput:202-226` → 当 `def.targetRequired && def.targetWorldCell` 时
    ///   `Find.WorldTargeter.BeginTargeting(callback, …)` → 点下去回调
    ///   `(GlobalTargetInfo t) => { if (ability.ValidateGlobalTarget(t)) { ability.QueueCastingJob(t); return true; } }`。
    /// 也就是说这条链**既不经过** `QueueCastingJob(LocalTargetInfo, LocalTargetInfo)`（上一轮挂的那个），
    /// 也**不经过** `Verb_CastAbility.OrderForceTarget`（世界图目标没有 verb 瞄准过程），更不经过
    /// `Activate` —— 上一轮那个补丁对它完全无效，点了就是本端自己算。
    ///
    /// 弹窗照旧留在下单人这边：原版这个重载也是先 `ShowCastingConfirmationIfNeeded(target, cast)`
    /// （:646-661）再建 job，Farskip 的确认框（`CompAbilityEffect_Farskip.ConfirmationDialog:217-225`，
    /// 队里有任务暂住者时才弹）必须在点的人屏幕上出现。
    ///
    /// 命令还是 66 号那条、还是 `kind=cast`，只是多带三个字段（`TargetTileId` /
    /// `TargetTileLayerId` / `TargetWorldObjectId`）。老端读到不认识的字段直接忽略。
    /// </summary>
    [HarmonyPatch(typeof(Ability), "QueueCastingJob", new Type[] { typeof(GlobalTargetInfo) })]
    public static class Patch_MirrorAbilityQueueWorld
    {
        static bool Prefix(Ability __instance, GlobalTargetInfo target)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.IsMirrorPawn(p))
                {
                    return true;
                }
                // **本地不判 CanQueueCast / CanApplyOn**（2026-12-10 第二轮改的）。
                // 原版 :642 的头一句确实是在这里判 `!CanQueueCast || !CanApplyOn(target)` 就 return，
                // 但这两个判据对镜像图来说是**假数据**：
                //   · `CanApplyOn(GlobalTargetInfo)` → `CompAbilityEffect.CanApplyOn(GlobalTargetInfo)`，
                //     Farskip 的覆盖（CompAbilityEffect_Farskip.cs:208-215）要
                //     `target.WorldObject is MapParent { Map: not null }` 再去那张图上找自己人 ——
                //     而 `MapParent.Map`（`HasMap`）在访客机上是"我这台机器有没有这张图"，
                //     别人的据点恒 null；`AlliedPawnOnMap(mapParent.Map)` 更是要在**真图**上数人。
                //   · `CanQueueCast`（Ability.cs:249-273）读的是 `pawn.jobs.AllJobs()` 这条队列 ——
                //     镜像 pawn 的队列本来就只是本端的渲染用副本。
                // 按用户口径（2026-12-10）：**校验与执行都交给图主**。所以这里一律把命令发出去，
                // 图主端在 Execute 里用原版 CanQueueCast/CanApplyOn(GlobalTargetInfo) 判，
                // 拒绝时打一行 `cast world refused by vanilla rules …`。
                PawnOrder order = new PawnOrder
                {
                    Kind = "cast",
                    PawnId = PawnOrderService.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                    DefName = __instance.def != null ? __instance.def.defName : "",
                };
                if (!PawnOrderService.FillGlobalTarget(order, target))
                {
                    // 形状发不过去（Thing / cell+map / 无效，见 CanShipWorldTarget 的注释）。
                    // 拦下来并留一行 —— 不本地执行（镜像图只是观战/渲染窗口）。
                    RimLog.Warning("[PeaceOrWar] mirror world cast: untranslatable global target, blocked where=" +
                                   "QueueCastingJob(GlobalTargetInfo) pawn=" + (p.LabelShort ?? "?") +
                                   " id=" + p.thingIDNumber + " ability=" + order.DefName +
                                   " target=" + target + " hasThing=" + target.HasThing +
                                   " hasWorldObject=" + target.HasWorldObject);
                    return false;
                }
                // 弹窗照原版弹，cast 动作换成"发这条命令"（同上一轮 LocalTargetInfo 那个补丁）。
                Window w = __instance.ConfirmationDialog(target, () => PawnOrderService.Send(order));
                if (w != null)
                {
                    Find.WindowStack.Add(w);
                }
                else
                {
                    PawnOrderService.Send(order);
                }
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror world ability queue intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 技能「世界图目标直接施放」：`Ability.Activate(GlobalTargetInfo)` **和**它的唯一原版覆盖
    /// `Psycast.Activate(GlobalTargetInfo)`（RimWorld/Psycast.cs:103-115）。
    ///
    /// 为什么两条都挂：
    ///   · `QueueCastingJob(GlobalTargetInfo):657-660` 在"施法者是远行队成员"那一支直接调
    ///     `Activate(target)`；`JobDriver_CastAbilityWorld:21` 也在做同一件事。
    ///   · 而 `Psycast.Activate(GlobalTargetInfo)` 是**先扣神经热 / 灵能焦点再调 base**
    ///     （Psycast.cs:105-113）。只挂 base 的话，镜像端这一边会先把熵和焦点扣掉、然后才被拦下 ——
    ///     本地状态和图主对不上（Farskip 是 Psycast，走的就是这条）。
    /// 两条一起挂，且前缀返回 false ⇒ 永远只走一次、只发一条命令（不会 base+override 各发一遍）。
    ///
    /// 用 `TargetMethods()` 一次挂两个：它们签名完全一样（`(Ability, GlobalTargetInfo)` 实例方法），
    /// 一个前缀就够。两个方法名的解析用 AccessTools 显式按参数类型来（`Activate` 有三个重载）。
    /// </summary>
    [HarmonyPatch]
    public static class Patch_MirrorAbilityActivateWorld
    {
        static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            List<System.Reflection.MethodBase> list = new List<System.Reflection.MethodBase>();
            System.Reflection.MethodBase onAbility = AccessTools.Method(
                typeof(Ability), "Activate", new Type[] { typeof(GlobalTargetInfo) });
            if (onAbility != null)
            {
                list.Add(onAbility);
            }
            System.Reflection.MethodBase onPsycast = AccessTools.Method(
                typeof(Psycast), "Activate", new Type[] { typeof(GlobalTargetInfo) });
            if (onPsycast != null)
            {
                list.Add(onPsycast);
            }
            return list;
        }

        static bool Prefix(Ability __instance, GlobalTargetInfo target, ref bool __result)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.IsMirrorPawn(p))
                {
                    return true;
                }
                PawnOrderService.SendWorldCast(p, __instance, target, "Activate(GlobalTargetInfo)");
                // 本地一次都不施放：熵 / 焦点 / 效果 / 冷却全部只能由图主那边那个真人算。
                // 发不出去（形状不认识）时也拦住 —— SendWorldCast 已经留了 warn。
                __result = false;
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror world ability activate intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 技能「本地目标直接施放」的**灵能子类那一份**：`Psycast.Activate(LocalTargetInfo, LocalTargetInfo)`
    /// （RimWorld/Psycast.cs:66-101）。
    ///
    /// 这条是这一轮顺带补的（不在三条清单里，同型、原版 Royalty）：
    /// 已有那道闸 `Patch_MirrorAbility` 挂在 **base** `Ability.Activate(LocalTargetInfo, LocalTargetInfo)` 上，
    /// 而 `Psycast.Activate` 是**先**扣神经热（:72-75 的 `TryAddEntropy`）和灵能焦点（:76-80 的
    /// `OffsetPsyfocusDirectly`）、**再** `return base.Activate(...)`（:100）。于是镜像端放一个灵能技能，
    /// 会先把熵和焦点在这边扣掉一份，然后才被 base 那道前缀拦成命令发给图主。
    /// 挂到覆盖上之后，前缀在扣之前就拦下（`__instance` 传成 `Ability` 收得下 Psycast）。
    ///
    /// 触发面有多窄（写清楚，方便判断要不要留）：走技能按钮那条路已经被
    /// `Patch_MirrorAbilityQueue`（QueueCastingJob）在上游拦住，这里只剩
    ///   · `Verb_CastAbility.TryCastShot:61` 那条（`Verb.TryStartCastOn` 对技能 verb 是**故意放行**的，
    ///     见 Patch_MirrorVerbCast 的注释）—— 其中 warmupTime==0 的技能会立刻 TryCastShot；
    ///   · 以及 mod 直接调 `ability.Activate(...)`。
    /// 所以这是个"窄但真"的口子。
    /// </summary>
    [HarmonyPatch(typeof(Psycast), "Activate", new Type[] { typeof(LocalTargetInfo), typeof(LocalTargetInfo) })]
    public static class Patch_MirrorPsycastActivateLocal
    {
        static bool Prefix(Psycast __instance, LocalTargetInfo target, LocalTargetInfo dest)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnOrderService.IsMirrorPawn(p))
                {
                    return true;
                }
                PawnOrderService.Send(new PawnOrder
                {
                    Kind = "ability",
                    PawnId = PawnOrderService.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                    DefName = __instance.def != null ? __instance.def.defName : "",
                    TargetId = PawnOrderService.ToOriginalThingId(target.Thing, p.Map),
                    CellX = target.HasThing ? 0 : target.Cell.x,
                    CellZ = target.HasThing ? 0 : target.Cell.z,
                });
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror psycast activate intercept failed: " + e.Message);
                return true;
            }
        }
    }
}
