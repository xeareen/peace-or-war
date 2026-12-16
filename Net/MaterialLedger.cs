using System;
using System.Collections.Generic;
using LiteNetLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 远程协作的材料账本：A 的人站在 B 的图上，原版建造逻辑先掏身上、身上不够就从 B 的图上拿。
    /// 拿的是 B 的东西，好感要掉。但"图上发生了什么"只有图主算得出来 —— 小人、材料、蓝图全在
    /// 图主那个进程里，A 端只有一份镜像（MirrorStream），既没有真物品也没有真蓝图，算不出取走了什么。
    /// 所以记账、扣好感、发汇总全部只发生在图主端，扣完再把一条汇总广播出去，A 那边照着显示。
    ///
    /// 为什么蓝图一放下就记账，不去 hook 搬运过程：
    /// 蓝图落地那一刻，原版已经按 def 的建造材料 + 材质把"这张单要多少料"定死了
    /// （<see cref="RimWorld.CostListCalculator.CostListAdjusted(Verse.BuildableDef, Verse.ThingDef)"/>
    /// 就是 Frame 向小人要料用的那一份清单）。后面谁去搬、搬了几趟、中途被取消，都不改变这个数。
    /// 去 hook WorkGiver_ConstructDeliverResources 要跟每一个分支，还得两端对账，精度换不来复杂度。
    /// 撤单时由撤单流程调 <see cref="Forget"/> 把未结算的条目直接扔掉（材料退回原处，也就没什么可记的）。
    ///
    /// 金额口径：材料件数 = 清单里每一行的 count 之和；价值 = 每一行的 count × 该材料的市场单价
    /// （<see cref="Verse.ThingDef.BaseMarketValue"/>，即原版 MarketValue 这条 stat 的基础值）。
    /// </summary>
    internal static class MaterialLedger
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>一批材料 30 秒没再变化就结一次：这帮人这一阵干完了，可以入账了。</summary>
        private const long IdleSettleMs = 30000L;

        /// <summary>攒到这个价值以上就不等 30 秒，先结一次：大工程不该一口气攒出一笔没人看见的大账。</summary>
        private const float ForceSettleValue = 500f;

        /// <summary>用户口径：按材料市场价值的 5% 扣好感。</summary>
        private const float GoodwillRate = 0.05f;

        /// <summary>一组待结算的材料：(同一块地) × (同一个取料方)。</summary>
        private sealed class Batch
        {
            public int TileId;
            public int ThiefFactionId;
            public int OwnerFactionId;
            public int Count;
            public float Value;

            /// <summary>最后一次累加的时刻（Environment.TickCount64，毫秒）。节流只看它。</summary>
            public long LastChangeMs;
        }

        /// <summary>
        /// 按 (tileId, thiefFactionId) 分组的待结算表。一张蓝图一笔太碎（一面墙 5 份料，
        /// 一个基地几十张单），所以合成一笔，30 秒或 500 价值才结算一次。
        /// </summary>
        private static readonly Dictionary<long, Batch> Batches = new Dictionary<long, Batch>();

        /// <summary>tileId 放高 32 位、派系 id 放低 32 位；-1 之类的负地块号也能对上，组之间不会撞。</summary>
        private static long Key(int tileId, int thiefFactionId)
        {
            return ((long)tileId << 32) | (uint)thiefFactionId;
        }

        private static long NowMs()
        {
            return Environment.TickCount64;
        }

        // ---------------------------------------------------------------- 记账（图主端）

        /// <summary>
        /// 图主端在远程蓝图放下之后调。把这张单要的材料算成 (件数, 市场价值) 累加进待结算表。
        /// def = 要建的 ThingDef；stuff = 建它用的材质（可为 null，见下）。
        /// </summary>
        internal static void NoteBlueprint(int tileId, int thiefFactionId, int ownerFactionId, ThingDef def, ThingDef stuff)
        {
            try
            {
                if (def == null)
                {
                    RimLog.Warning(Prefix + " material ledger: blueprint without def, tile=" + tileId
                        + " thief=" + thiefFactionId + " ignored");
                    return;
                }
                if (thiefFactionId == 0 || ownerFactionId == 0)
                {
                    // 派系号是 0 表示"不知道是谁"。这种单子结算时找不到人扣，早点记下来比结算时才发现好。
                    RimLog.Warning(Prefix + " material ledger: blueprint with unknown faction, tile=" + tileId
                        + " thief=" + thiefFactionId + " owner=" + ownerFactionId + " def=" + def.defName + " ignored");
                    return;
                }
                int count;
                float value;
                if (!TryCostOf(def, stuff, out count, out value))
                {
                    return;
                }
                if (count <= 0 && value <= 0f)
                {
                    // 没有材料成本的单子（纯粹的无料建造、地板涂装之类）本来就不用记账。
                    RimLog.Message(Prefix + " material ledger: def=" + def.defName + " has no material cost, tile=" + tileId
                        + " thief=" + thiefFactionId + " nothing to note");
                    return;
                }

                long key = Key(tileId, thiefFactionId);
                Batch batch;
                if (!Batches.TryGetValue(key, out batch))
                {
                    batch = new Batch
                    {
                        TileId = tileId,
                        ThiefFactionId = thiefFactionId,
                        OwnerFactionId = ownerFactionId,
                    };
                    Batches[key] = batch;
                }
                // 同一块地的owner不会变，但还是写一次：万一撤了又落，跟着新的来。
                batch.OwnerFactionId = ownerFactionId;
                batch.Count += count;
                batch.Value += value;
                batch.LastChangeMs = NowMs();

                RimLog.Message(Prefix + " material ledger note: tile=" + tileId + " thief=" + thiefFactionId
                    + " owner=" + ownerFactionId + " def=" + def.defName
                    + " stuff=" + (stuff != null ? stuff.defName : "-")
                    + " count=" + count + " value=" + value.ToString("F1")
                    + " pending count=" + batch.Count + " value=" + batch.Value.ToString("F1"));
            }
            catch (Exception e)
            {
                // 记账失败不能让蓝图流程炸掉：蓝图已经放下了，这里只是账没记上。
                RimLog.Error(Prefix + " material ledger note failed: " + e);
            }
        }

        /// <summary>
        /// 算一张单要多少料、值多少钱。返回 false 表示这个 def 的料算不出来（已写过日志）。
        ///
        /// 用的是原版自己的 CostListAdjusted（Blueprint_Build.TotalMaterialCost 就是它）：
        /// - 它把 <see cref="Verse.BuildableDef.CostList"/> 和材质那一部分合成一张清单，
        ///   材质按 Mathf.RoundToInt(CostStuffCount / stuff.VolumePerUnit) 折成件数（普通资源 VolumePerUnit=1）；
        /// - 它顺带处理了 costListForDifficulty（难度改价）和"清单里本来就有同种材料"的合并；
        /// - 返回的是它自己的缓存对象（按 def+stuff 缓存），只许读，不许改。
        /// </summary>
        private static bool TryCostOf(ThingDef def, ThingDef stuff, out int count, out float value)
        {
            count = 0;
            value = 0f;

            ThingDef usedStuff = stuff;
            if (!def.MadeFromStuff)
            {
                // 不需要材质的 def 带了 stuff：原版 CostListAdjusted 会为此刷一条 Error，这里先掐掉。
                if (usedStuff != null)
                {
                    RimLog.Warning(Prefix + " material ledger: def=" + def.defName + " is not made from stuff, ignoring stuff="
                        + usedStuff.defName);
                }
                usedStuff = null;
            }
            else if (usedStuff == null)
            {
                // 蓝图没带材质（RemoteBuild 的 StuffName 可能是空）：原版这时按默认材质去建，
                // 价格也必须按同一个材质算，否则这批料会被算成 0 价值 —— 拿了东西却一分不扣。
                usedStuff = GenStuff.DefaultStuffFor(def);
                RimLog.Warning(Prefix + " material ledger: def=" + def.defName + " is made from stuff but none was given,"
                    + " pricing by default stuff=" + (usedStuff != null ? usedStuff.defName : "null"));
            }

            List<ThingDefCountClass> costs;
            try
            {
                // errorOnNullStuff: false —— 上面已经自己兜了默认材质，不让原版往错误日志里写一行。
                costs = def.CostListAdjusted(usedStuff, false);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " material ledger: cost list failed def=" + def.defName
                    + " stuff=" + (usedStuff != null ? usedStuff.defName : "-") + ": " + e);
                return false;
            }
            if (costs == null)
            {
                RimLog.Warning(Prefix + " material ledger: no cost list def=" + def.defName
                    + " stuff=" + (usedStuff != null ? usedStuff.defName : "-"));
                return false;
            }

            for (int i = 0; i < costs.Count; i++)
            {
                ThingDefCountClass cost = costs[i];
                if (cost == null || cost.count <= 0)
                {
                    continue;
                }
                if (cost.thingDef == null)
                {
                    // 只有"要材质但材质为 null"的极端情况会走到这里（默认材质也查不到）。
                    // 件数算得出来、单价算不出来，按 0 价记会让人以为白拿：宁可喊一声。
                    RimLog.Warning(Prefix + " material ledger: cost entry without material def=" + def.defName
                        + " stuff=" + (usedStuff != null ? usedStuff.defName : "-") + " count=" + cost.count
                        + " priced as 0");
                    count += cost.count;
                    continue;
                }
                // 单价用材料自己的市场单价。cost.stuff 是"这一行指定的材质"，建造清单里一般是空的，
                // 但 CostListAdjusted 会把材质那一行做成 new ThingDefCountClass(stuff, num)，
                // 也就是 thingDef 已经换成材质本身了，所以这里不用再看 cost.stuff。
                float unit = cost.thingDef.BaseMarketValue;
                count += cost.count;
                value += unit * cost.count;
            }
            return true;
        }

        // ---------------------------------------------------------------- 结算（图主端）

        /// <summary>
        /// 每帧调。某组满 30 秒没变化、或者已经攒过 500 价值，就结算一次。
        /// 空表时立刻返回：这个方法每帧都被叫，常态必须是零开销。
        /// </summary>
        internal static void Tick()
        {
            try
            {
                if (Batches.Count == 0)
                {
                    return;
                }
                long now = NowMs();
                List<Batch> due = null;
                foreach (KeyValuePair<long, Batch> kv in Batches)
                {
                    Batch batch = kv.Value;
                    // 30 秒没人动 = 这批活告一段落；超过 500 = 不等了，先扣一次。
                    if (now - batch.LastChangeMs < IdleSettleMs && batch.Value <= ForceSettleValue)
                    {
                        continue;
                    }
                    if (due == null)
                    {
                        due = new List<Batch>();
                    }
                    due.Add(batch);
                }
                if (due == null)
                {
                    return;
                }
                for (int i = 0; i < due.Count; i++)
                {
                    // 先结账再删：Settle 自己吞异常，删早了等于把账悄悄丢了。
                    Settle(due[i]);
                    Batches.Remove(Key(due[i].TileId, due[i].ThiefFactionId));
                }
            }
            catch (Exception e)
            {
                // Tick 是从每帧的 Poll 里进来的，抛出去会连累后面所有模块的每帧逻辑。
                RimLog.Error(Prefix + " material ledger tick failed: " + e);
            }
        }

        /// <summary>
        /// 把一组材料入账：扣好感（物资共用/敌对另算）、广播汇总、写日志。
        /// 只由 <see cref="Tick"/> 调，只在图主端跑。
        /// </summary>
        private static void Settle(Batch batch)
        {
            try
            {
                Faction thief = FactionState.FindFaction(batch.ThiefFactionId);
                Faction owner = FactionState.FindFaction(batch.OwnerFactionId);
                if (thief == null || owner == null)
                {
                    // 派系都没了（对方退出并且这个世界的派系被删掉了）：没人可扣，只能把账扔掉并喊出来。
                    RimLog.Warning(Prefix + " material ledger: faction missing, batch dropped tile=" + batch.TileId
                        + " thief=" + batch.ThiefFactionId + " owner=" + batch.OwnerFactionId
                        + " count=" + batch.Count + " value=" + batch.Value.ToString("F1"));
                    return;
                }

                bool hostile = thief.HostileTo(owner);
                // 不宣而战在原版是常态：人已经打进来了，派系关系还停在和平，HostileTo 是 false。
                // 只看派系关系会把一次进攻当成访客，勾了「物资共用」就白拿材料。
                // 真正准的是进图时的 intent，图主在 MapEnter.HandleRequest 里把它记下来了。
                bool attacking = MapEnter.IsAttacking(batch.ThiefFactionId);
                bool share = false;
                if (!hostile && !attacking)
                {
                    // 物资共用是**材料主人这个派系**自己开的开关（按派系查，不是按地块）。
                    // batch.OwnerFactionId 就是这批料的主人派系；没开就别问，问一次也只是查表。
                    share = CollabSettings.AllowsMaterialShare(batch.OwnerFactionId);
                }

                int delta = 0;
                string why;
                if (!hostile && !attacking && share)
                {
                    // 物资共用：图主自己允许访客拿料，不扣好感，但账还是要报（A 那边要知道拿走了多少）。
                    // 敌对不看开关 —— 那是抢，不是什么共用。
                    why = "share";
                }
                else
                {
                    delta = -Mathf.RoundToInt(batch.Value * GoodwillRate);
                    if (delta > -1)
                    {
                        // 拿了东西至少掉 1 点：5% 向下取整会让一堆小单子变成"白拿"。
                        delta = -1;
                    }
                    why = hostile ? "hostile" : "no share";
                }

                // 关系对象先拿到手：缺失时原版 TryAffectGoodwillWith 会静默返回 false 并往错误日志里刷一行，
                // 这里提前判掉，并且用同一个 relation 对象读扣前/扣后的真实值（写进去就是写在这两个对象上）。
                FactionRelation relThief = thief.RelationWith(owner, true);
                FactionRelation relOwner = owner.RelationWith(thief, true);
                int beforeThief = relThief != null ? relThief.baseGoodwill : 0;
                int beforeOwner = relOwner != null ? relOwner.baseGoodwill : 0;
                if (delta != 0)
                {
                    if (relThief == null || relOwner == null)
                    {
                        RimLog.Warning(Prefix + " material ledger: no faction relation, goodwill not charged tile=" + batch.TileId
                            + " thief=" + batch.ThiefFactionId + " owner=" + batch.OwnerFactionId);
                    }
                    else
                    {
                        // 照 FactionState / MapEnter 的写法：canSendMessage=false（提示由我们自己发人话）、
                        // canSendHostilityLetter=false（掉几点不该弹一封敌对信）。
                        // 原版 Faction.TryAffectGoodwillWith 内部就已经把两边一起写了：先写
                        // this.RelationWith(other).baseGoodwill，再把 other.RelationWith(this) 设成同一个值。
                        // 所以这里只能调一次。再反向调一次等于扣两遍（2026-12-03 第一版就是这么写的，
                        // 名义 -5 实际会掉到两倍多；原版对偏离自然好感的部分还会再加 25%）。
                        bool okThief = thief.TryAffectGoodwillWith(owner, delta, canSendMessage: false, canSendHostilityLetter: false);
                        bool okOwner = okThief;
                        if (!okThief || !okOwner)
                        {
                            // 原版 CanChangeGoodwillFor 会拒绝 permanentEnemy / 已战败 / 任务锁定的组合。
                            RimLog.Warning(Prefix + " material ledger: goodwill write refused tile=" + batch.TileId
                                + " thief=" + batch.ThiefFactionId + " owner=" + batch.OwnerFactionId
                                + " delta=" + delta + " okThief=" + okThief + " okOwner=" + okOwner);
                        }
                    }
                }

                var msg = new MaterialUseMessage
                {
                    ThiefFactionId = batch.ThiefFactionId,
                    OwnerFactionId = batch.OwnerFactionId,
                    Count = batch.Count,
                    Value = batch.Value,
                    GoodwillDelta = delta,
                };
                NetManager net = Session.Net;
                if (net != null)
                {
                    net.Broadcast(NetCodec.Pack(NetCodec.IdMaterialUse, msg));
                }
                else
                {
                    // 没连网（单机调试 / 对面已经断了）：账照样入，只是没人收这条汇总。
                    RimLog.Warning(Prefix + " material ledger: no session, material use not broadcast tile=" + batch.TileId);
                }

                int afterThief = relThief != null ? relThief.baseGoodwill : 0;
                int afterOwner = relOwner != null ? relOwner.baseGoodwill : 0;
                RimLog.Message(Prefix + " material ledger: tile=" + batch.TileId
                    + " thief=" + batch.ThiefFactionId + " owner=" + batch.OwnerFactionId
                    + " count=" + batch.Count + " value=" + batch.Value.ToString("F1")
                    + " goodwill=" + delta + " why=" + why
                    + " actual=" + beforeThief + "->" + afterThief + "/" + beforeOwner + "->" + afterOwner
                    + " thiefName=" + (thief.Name ?? "-") + " ownerName=" + (owner.Name ?? "-")
                    + " by=" + (Session.PlayerName ?? ""));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " material ledger settle failed tile=" + batch.TileId
                    + " thief=" + batch.ThiefFactionId + ": " + e);
            }
        }

        // ---------------------------------------------------------------- 收汇总（所有人）

        /// <summary>
        /// 这条「材料汇总」包能不能信。三条路，口径与 CollabSettings.MayTrustSettings 一致：
        ///   1) peer == null：本机自己产生（本地直调），一律放行；
        ///   2) 直连且"我是谁"对得上：主机侧能真的核对（<see cref="PlayerFactionSync.PeerMayClaim"/>，查握手时登记的派系）；
        ///   3) 主机转发并盖了章（<see cref="MaterialUseMessage.VerifiedByHost"/>）：客户端认章不认表。
        ///      为什么必须有第 3 条：客户端上没有"连接→派系"这张表（<see cref="PlayerFactionSync.AssignedFactions"/>
        ///      只在主机端填），硬查 PeerMayClaim 必然 false，主机转发过来的汇总会被整条拒掉 ——
        ///      图主是客户端时，别人在他图上取的料永远不结算到他的好感上。
        ///      主机自己收到盖了章的包是不可能的（它自己就是盖章的人），当成冒充丢掉并记一行。
        /// </summary>
        internal static bool MayTrust(NetPeer peer, MaterialUseMessage m)
        {
            try
            {
                if (m == null)
                {
                    return false;
                }
                if (peer == null)
                {
                    return true;
                }
                if (PlayerFactionSync.PeerMayClaim(peer, m.OwnerFactionId))
                {
                    return true;
                }
                if (m.VerifiedByHost)
                {
                    if (Session.IsServer)
                    {
                        RimLog.Warning(Prefix + " material ledger: stamped material use arrived on the host itself, ignoring the stamp owner="
                            + m.OwnerFactionId + " thief=" + m.ThiefFactionId);
                        return false;
                    }
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 收到广播来的汇总。所有人都会收到，但只有取料方（A）需要给玩家看一句人话。
        /// </summary>
        internal static void Handle(MaterialUseMessage m)
        {
            try
            {
                if (m == null)
                {
                    return;
                }
                // 包里没有地块号（MaterialUseMessage 只有派系/件数/价值/好感四项），
                // 地块只写进图主端那条结算日志里。
                RimLog.Message(Prefix + " material use: thief=" + m.ThiefFactionId + " owner=" + m.OwnerFactionId
                    + " count=" + m.Count + " value=" + m.Value.ToString("F1")
                    + " goodwill=" + m.GoodwillDelta + " self=" + (Session.PlayerName ?? ""));
                if (m.ThiefFactionId == 0)
                {
                    return;
                }
                // 用 OfPlayerSilentFail：主菜单 / 换存档的空档里 Faction.OfPlayer 会往错误日志刷一行，
                // 而这条只是"是不是我"，不是错误。
                Faction mine = Faction.OfPlayerSilentFail;
                if (mine == null || mine.loadID != m.ThiefFactionId)
                {
                    return;
                }
                Messages.Message("你在这边取了 " + m.Count + " 份材料，对方好感 " + m.GoodwillDelta, MessageTypeDefOf.NeutralEvent);
            }
            catch (Exception e)
            {
                // 这是网络回调链上的一环，抛出去会打断后面所有消息的分发。
                RimLog.Error(Prefix + " material ledger handle failed: " + e);
            }
        }

        // ---------------------------------------------------------------- 撤单

        /// <summary>
        /// 这块地上的人撤走了：把这块地的待结算条目直接扔掉，不结算。
        /// 人走了、单撤了、材料按原版退回原处，这时候再扣好感就是扣了一笔没发生的取用。
        /// </summary>
        internal static void Forget(int tileId)
        {
            try
            {
                if (Batches.Count == 0)
                {
                    return;
                }
                List<long> drop = null;
                foreach (KeyValuePair<long, Batch> kv in Batches)
                {
                    if (kv.Value.TileId == tileId)
                    {
                        if (drop == null)
                        {
                            drop = new List<long>();
                        }
                        drop.Add(kv.Key);
                    }
                }
                if (drop == null)
                {
                    RimLog.Message(Prefix + " material ledger forget: tile=" + tileId + " nothing pending");
                    return;
                }
                int count = 0;
                float value = 0f;
                for (int i = 0; i < drop.Count; i++)
                {
                    Batch batch = Batches[drop[i]];
                    count += batch.Count;
                    value += batch.Value;
                    Batches.Remove(drop[i]);
                }
                RimLog.Message(Prefix + " material ledger forget: tile=" + tileId + " groups=" + drop.Count
                    + " count=" + count + " value=" + value.ToString("F1") + " (not settled, material went back)");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " material ledger forget failed tile=" + tileId + ": " + e);
            }
        }
    }
}
