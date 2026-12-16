using System;
using System.Collections.Generic;
using System.Text;
using LiteNetLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 选中面板的按需查询：观看方在镜像图上点一个人，向图主要一份「这人身上有什么」。
    ///
    /// 为什么不走状态流：MirrorStream 那套是每帧 30 次的位置 + 几个布尔，塞不下伤势、装备、
    /// 背包这些「一变就得重传、平时没人看」的东西。面板是点开才看，一问一答就够。
    ///
    /// 编号口径：请求里的 PawnId 是图主那边的原始 thingID。镜像端的人是重编号过的
    /// （MapMirror 给镜像地图加了 id 偏移），所以这里收到的号就是图主的号，不要换算。
    /// </summary>
    internal static class PawnDetailService
    {
        /// <summary>最近一次拿到的人话详情，按图主的原始 thingID 存。面板重绘时直接读这里，不再发请求。</summary>
        private static readonly Dictionary<int, PawnDetail> Cache = new Dictionary<int, PawnDetail>();

        /// <summary>观看方：我要看这个人的详情。图主自己不需要问，他本地就看到全部。</summary>
        internal static void Request(int pawnId, int tileId)
        {
            try
            {
                if (pawnId <= 0 || !Session.IsClient)
                {
                    return;
                }
                Session.SendToHost(NetCodec.IdPawnDetailRequest, new PawnDetailRequest
                {
                    PawnId = pawnId,
                    TileId = tileId,
                });
                RimLog.Message(Bootstrap.Prefix + " pawn detail: asked host for id=" + pawnId + " tile=" + tileId);
            }
            catch (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " pawn detail request failed: " + e);
            }
        }

        /// <summary>
        /// 图主端：按原始 thingID 在自己地图上找人，拼成一份人话回给问的人。
        /// 只回答自己真正拥有的地图（MapMirror.IsMirror 为假的）：镜像地图上那个人是本地的影子，
        /// 他的 health/equipment 是空的，照着拼出去只会是一份全 0 的假详情。
        /// </summary>
        internal static void HandleRequest(NetPeer peer, PawnDetailRequest req)
        {
            try
            {
                if (req == null || req.PawnId <= 0 || peer == null || !Session.IsActive)
                {
                    return;
                }
                Map map = FindOwnMap(req.TileId);
                if (map == null)
                {
                    // 这个 tile 上没有我自己的地图：请求该由真正的地图主回答，这里沉默比编造好。
                    RimLog.Message(Bootstrap.Prefix + " pawn detail: no own map for tile=" + req.TileId + " (ignored)");
                    return;
                }
                Pawn pawn = FindPawn(map, req.PawnId);
                if (pawn == null)
                {
                    RimLog.Warning(Bootstrap.Prefix + " pawn detail: id=" + req.PawnId + " not on my map tile=" +
                                   req.TileId + " (ignored)");
                    return;
                }
                PawnDetail detail = Build(pawn, req.TileId);
                NetManager net = Session.Net;
                if (net == null)
                {
                    return;
                }
                net.Send(peer, NetCodec.Pack(NetCodec.IdPawnDetail, detail), DeliveryMethod.ReliableOrdered);
                RimLog.Message(Bootstrap.Prefix + " pawn detail: answered id=" + detail.PawnId +
                               " name=" + detail.Name + " tile=" + req.TileId);
            }
            catch (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " pawn detail answer failed: " + e);
            }
        }

        /// <summary>观看方：图主回的详情，存起来给面板用，同时在日志里留一行可核对的事实。</summary>
        internal static void Handle(PawnDetail d)
        {
            try
            {
                if (d == null || d.PawnId <= 0)
                {
                    return;
                }
                Cache[d.PawnId] = d;
                RimLog.Message(Bootstrap.Prefix + " pawn detail: name=" + d.Name +
                               " hp=" + (d.HealthPct * 100f).ToString("0") + "%" +
                               " job=" + (string.IsNullOrEmpty(d.CurrentJob) ? "-" : d.CurrentJob));
            }
            catch (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " pawn detail receive failed: " + e);
            }
        }

        /// <summary>面板要画的时候来取；没查过就是 false，不要让面板显示上一份别人的数据。</summary>
        internal static bool TryGet(int pawnId, out PawnDetail detail)
        {
            return Cache.TryGetValue(pawnId, out detail);
        }

        /// <summary>
        /// tileId 不小于 0 时只认那一块地：同一个人可能同时被搬进搬运仓、躺在别的图上，
        /// 按 tile 收敛才不会答成「另一个位置上的同号 pawn」。镜像地图一律排除，理由见 HandleRequest。
        ///
        /// 这里原来写的是 tileId &lt;= 0，把「0 号地块」也当成「没指定」，会退回本机第一张图 ——
        /// 站在 0 号地块上点别人基地里的人，弹出来的是自己家的人。0 是合法地块号，
        /// 未指定只可能是 -1，所以判据必须是 &lt; 0。其余同类判定（PawnOrder.OwnsTile、
        /// DesignationSync、RemoteBuild）用的都是 &lt; 0，这里是唯一写反的一处。
        /// </summary>
        private static Map FindOwnMap(int tileId)
        {
            List<Map> maps = Find.Maps;
            if (maps == null)
            {
                return null;
            }
            for (int i = 0; i < maps.Count; i++)
            {
                Map map = maps[i];
                if (map == null || MapMirror.IsMirror(map))
                {
                    continue;
                }
                if (tileId < 0 || (map.Tile.tileId == tileId))
                {
                    return map;
                }
            }
            return null;
        }

        /// <summary>
        /// 用 AllPawns 而不是 AllPawnsSpawned：躺进搬运仓、被塞进运输舱的人也还得能点开看，
        /// 这类 pawn 的 Spawned 是 false，但它们确实属于这张图。
        /// </summary>
        private static Pawn FindPawn(Map map, int pawnId)
        {
            if (map.mapPawns == null)
            {
                return null;
            }
            List<Pawn> all = map.mapPawns.AllPawns;
            if (all == null)
            {
                return null;
            }
            for (int i = 0; i < all.Count; i++)
            {
                Pawn p = all[i];
                if (p != null && p.thingIDNumber == pawnId)
                {
                    return p;
                }
            }
            return null;
        }

        private static PawnDetail Build(Pawn pawn, int tileId)
        {
            var d = new PawnDetail
            {
                PawnId = pawn.thingIDNumber,
                TileId = tileId,
                Name = string.IsNullOrEmpty(pawn.LabelShort) ? pawn.ThingID : pawn.LabelShort,
                HealthPct = HealthPct(pawn),
                Injuries = Injuries(pawn),
                Equipment = Equipment(pawn),
                Apparel = Apparel(pawn),
                Inventory = Inventory(pawn),
                CurrentJob = CurrentJob(pawn),
                Downed = pawn.Downed,
                Drafted = pawn.Drafted,
                Dead = pawn.Dead,
            };
            return d;
        }

        /// <summary>summaryHealth 对没有健康组件的 pawn 是 null，这种按满血处理而不是 0——0 会被面板画成濒死。</summary>
        private static float HealthPct(Pawn pawn)
        {
            if (pawn.health == null || pawn.health.summaryHealth == null)
            {
                return 1f;
            }
            float pct = pawn.health.summaryHealth.SummaryHealthPercent;
            if (float.IsNaN(pct))
            {
                return 1f;
            }
            if (pct < 0f)
            {
                return 0f;
            }
            return pct > 1f ? 1f : pct;
        }

        /// <summary>
        /// 「左腿 12/25 流血中；右臂 已缺失」。
        /// 12/25 用的是身体部位当前血量/上限（GetPartHealth / BodyPartDef.hitPoints），
        /// 也就是游戏健康页上那个数；hediff.Severity 是这道伤口的伤害量，两者不是一回事，
        /// 面板要「跟图主看到的样」就只能是前者。Hediff_MissingPart 不是 Hediff_Injury 的子类，单独判一次。
        /// </summary>
        private static string Injuries(Pawn pawn)
        {
            if (pawn.health == null || pawn.health.hediffSet == null || pawn.health.hediffSet.hediffs == null)
            {
                return "";
            }
            HediffSet set = pawn.health.hediffSet;
            StringBuilder sb = new StringBuilder();
            List<Hediff> hediffs = set.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                Hediff h = hediffs[i];
                if (h == null)
                {
                    continue;
                }
                bool missing = h is Hediff_MissingPart;
                if (!missing && !(h is Hediff_Injury))
                {
                    continue;
                }
                BodyPartRecord part = h.Part;
                string label = part != null ? part.Label : "全身";
                if (string.IsNullOrEmpty(label))
                {
                    label = "未知部位";
                }
                string text;
                if (missing)
                {
                    text = label + " 已缺失";
                }
                else if (part != null && part.def != null && part.def.hitPoints > 0)
                {
                    float cur = set.GetPartHealth(part);
                    if (cur < 0f)
                    {
                        cur = 0f;
                    }
                    text = label + " " + ((int)Math.Round(cur)) + "/" + part.def.hitPoints;
                    if (h.Bleeding)
                    {
                        text += " 流血中";
                    }
                }
                else
                {
                    // 没有部位（全身性的伤）就只能报伤害量，没有上限可比。
                    text = label + " 伤害 " + ((int)Math.Round(h.Severity));
                    if (h.Bleeding)
                    {
                        text += " 流血中";
                    }
                }
                if (sb.Length > 0)
                {
                    sb.Append("；");
                }
                sb.Append(text);
            }
            return sb.ToString();
        }

        /// <summary>「突击步枪（良好）」。质量是扩展方法 Thing.TryGetQuality（QualityUtility），没有质量的物品就不带括号。</summary>
        private static string Equipment(Pawn pawn)
        {
            ThingWithComps primary = pawn.equipment != null ? pawn.equipment.Primary : null;
            if (primary == null)
            {
                return "";
            }
            string label = primary.LabelCap;
            QualityCategory q;
            if (primary.TryGetQuality(out q))
            {
                label += "（" + q.GetLabel() + "）";
            }
            return label;
        }

        private static string Apparel(Pawn pawn)
        {
            List<Apparel> worn = pawn.apparel != null ? pawn.apparel.WornApparel : null;
            if (worn == null || worn.Count == 0)
            {
                return "";
            }
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < worn.Count; i++)
            {
                Apparel a = worn[i];
                if (a == null)
                {
                    continue;
                }
                if (sb.Length > 0)
                {
                    sb.Append("、");
                }
                sb.Append(a.LabelCap);
            }
            return sb.ToString();
        }

        /// <summary>
        /// 「钢铁 x30、医药 x2」。按 def 合堆：背包里常常是十几件同类小堆，
        /// 一件一行既画不下也看不清总量。顺序按第一次出现的顺序走，避免每次查询字序乱跳。
        /// </summary>
        private static string Inventory(Pawn pawn)
        {
            var container = pawn.inventory != null ? pawn.inventory.innerContainer : null;
            if (container == null)
            {
                return "";
            }
            List<ThingDef> order = new List<ThingDef>();
            Dictionary<ThingDef, int> counts = new Dictionary<ThingDef, int>();
            foreach (Thing thing in container)
            {
                if (thing == null || thing.def == null)
                {
                    continue;
                }
                int have;
                if (!counts.TryGetValue(thing.def, out have))
                {
                    order.Add(thing.def);
                    have = 0;
                }
                counts[thing.def] = have + thing.stackCount;
            }
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < order.Count; i++)
            {
                ThingDef def = order[i];
                string label = string.IsNullOrEmpty(def.label) ? def.defName : def.label;
                if (sb.Length > 0)
                {
                    sb.Append("、");
                }
                sb.Append(label).Append(" x").Append(counts[def]);
            }
            return sb.ToString();
        }

        /// <summary>
        /// 「正在建造 木墙」。目标优先 targetA——原版的「去哪儿/动谁」都在 A 上，
        /// B 常常是同一个格子的第二份引用，带上反而重复。ThingDestroyed 要判：
        /// 目标刚被拆掉的那一刻 TargetInfo 仍指着一个已销毁的 Thing，读它的 Label 会抛。
        /// </summary>
        private static string CurrentJob(Pawn pawn)
        {
            JobDef def = pawn.CurJobDef;
            if (def == null || string.IsNullOrEmpty(def.label))
            {
                return "";
            }
            string text = "正在" + def.label;
            Job job = pawn.CurJob;
            if (job != null)
            {
                LocalTargetInfo target = job.targetA;
                if (target.HasThing && !target.ThingDestroyed && target.Thing != null)
                {
                    string label = target.Thing.LabelCap;
                    if (!string.IsNullOrEmpty(label))
                    {
                        text += " " + label;
                    }
                }
            }
            return text;
        }
    }
}
