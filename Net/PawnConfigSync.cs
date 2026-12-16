using System;
using System.Collections.Generic;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 自己人的"设置"类操作：工作优先级、24 小时日程、着装方案、药物政策、名字。
    ///
    /// 和 PawnOrder（移动/征召/技能）同一条铁律，但落点不同：那些是"下一条命令"，这里是
    /// "改一个持久字段"。A 的殖民者站在 B 的图上时，A 手里只有一张不 tick 的镜像图，
    /// 在镜像上改设置只会改到本地副本，B 的真图完全不知道 —— 于是镜像上永远算不出新优先级。
    ///
    /// 所以这里同样是"拦截 + 转发 + 图主端执行"：
    ///   - 访问方（镜像图）：拦截 setter，不本地改，把**目标状态**发出去；
    ///   - 图主：拿到自己地图上真正那个 pawn，直接在它身上赋值。
    ///
    /// 为什么不本地改也不本地"改了再同步"：本地改了 A 会看到一个假的设置，下次镜像快照
    /// 一刷新就被真图的数据盖回去，UI 会跳来跳去；而且本地那份改动永远不会被任何人计算。
    ///
    /// 消息体是 Messages.cs 里的 PawnConfigSyncMessage（DTO 在本文件写的时候叫这个名，
    /// 早期草稿里叫 PawnConfigSync —— 同一个 namespace 下 static 类只能叫另一个名字，
    /// 否则 CS0101）。一条消息只带一种 Kind，Capture 会把整套设置拆成 5 条发出去。
    /// </summary>
    internal static class PawnConfigSync
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>日程固定 24 格，和 Pawn_TimetableTracker 的 times 列表一一对应。</summary>
        private const int HoursPerDay = 24;

        // ---- 访问方：发出去 ---------------------------------------------------------

        /// <summary>照 PawnOrderService.Send：主机自己就是中枢，直接本地执行；客户端走链路发给主机。</summary>
        internal static void Send(PawnConfigSyncMessage c)
        {
            try
            {
                if (c == null || string.IsNullOrEmpty(c.Kind))
                {
                    return;
                }
                if (Session.IsServer && Session.Net != null)
                {
                    // 主机 == 中枢：这条消息本来就是给自己的（或者是要由自己转发给图主的）。
                    // 自己拥有图上没有"转发"这一环，直接进 Handle，让它走同一套 OwnsTile 判断。
                    Handle(null, c);
                    return;
                }
                if (!Session.IsClient || !Session.HandshakeOk)
                {
                    RimLog.Warning(Prefix + " pawn config: no link, dropped kind=" + c.Kind +
                                   " pawn=" + c.PawnId);
                    return;
                }
                Session.SendToHost(NetCodec.IdPawnConfigSync, c);
                RimLog.Message(Prefix + " pawn config sent kind=" + c.Kind + " pawn=" + c.PawnId +
                               " tile=" + c.TileId + " data=" + Trim(c.Data));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn config: send failed: " + e);
            }
        }

        /// <summary>
        /// 镜像图上的本地 id 换算回图主的原始 id。偏移是按地块分段分配的，必须先减掉。
        /// 和 PawnOrderService.ToOriginalId 保持完全一致 —— 两边算出来的 id 不一样就永远找不到人。
        /// </summary>
        internal static int ToOriginalId(Pawn p)
        {
            try
            {
                if (p == null || p.Map == null)
                {
                    return 0;
                }
                int offset = MapMirror.OffsetOf(p.Map);
                return offset > 0 && p.thingIDNumber >= offset ? p.thingIDNumber - offset : p.thingIDNumber;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn config: ToOriginalId failed: " + e.Message);
                return 0;
            }
        }

        /// <summary>
        /// 把 p 当前整套设置抓成 5 条消息发出去。
        ///
        /// 用在两个场合：进图后首次对账；以及镜像图上的深拷贝（Scribe 反序列化出来的完整 Pawn，
        /// workSettings/timetable/outfits/drugs 都是真实的托管对象）需要跟图主对齐时。
        /// 读的一律是"当前字段值"，所以镜像副本上也能用 —— 镜像副本的字段值可能过期，但不会崩。
        ///
        /// 不做"是不是镜像图"的判断：在真图上调用等于把同一份设置原样打回去（图主端幂等），
        /// 判断留给 Send/Handle 那一层。
        /// </summary>
        internal static void Capture(Pawn p)
        {
            try
            {
                if (p == null || p.Map == null)
                {
                    return;
                }
                int id = ToOriginalId(p);
                int tile = p.Map.Tile.tileId;

                // 1) 工作优先级：下标 = DefDatabase<WorkTypeDef>.AllDefsListForReading 的位置。
                try
                {
                    Pawn_WorkSettings ws = p.workSettings;
                    if (ws == null)
                    {
                        RimLog.Warning(Prefix + " pawn config: work settings missing pawn=" + id);
                    }
                    else if (!ws.Initialized)
                    {
                        // 未初始化时 GetPriority 读到的是空 DefMap（全是 0/默认），
                        // 拿这份垃圾去覆盖图主会把真人的优先级全清掉。宁可跳过并留证据。
                        RimLog.Warning(Prefix + " pawn config: work settings not initialized, skip pawn=" + id);
                    }
                    else
                    {
                        List<WorkTypeDef> all = DefDatabase<WorkTypeDef>.AllDefsListForReading;
                        int[] prio = new int[all.Count];
                        for (int i = 0; i < all.Count; i++)
                        {
                            prio[i] = ws.GetPriority(all[i]);
                        }
                        Send(new PawnConfigSyncMessage
                        {
                            Kind = "work",
                            PawnId = id,
                            TileId = tile,
                            Priorities = prio,
                        });
                    }
                }
                catch (Exception eWork)
                {
                    RimLog.Error(Prefix + " pawn config: capture work failed: " + eWork.Message);
                }

                // 2) 24 小时日程
                try
                {
                    if (p.timetable == null)
                    {
                        RimLog.Warning(Prefix + " pawn config: timetable missing pawn=" + id);
                    }
                    else
                    {
                        string[] hours = new string[HoursPerDay];
                        for (int h = 0; h < HoursPerDay; h++)
                        {
                            TimeAssignmentDef ta = p.timetable.GetAssignment(h);
                            hours[h] = ta != null ? ta.defName : "";
                        }
                        Send(new PawnConfigSyncMessage
                        {
                            Kind = "schedule",
                            PawnId = id,
                            TileId = tile,
                            Hours = hours,
                        });
                    }
                }
                catch (Exception eSch)
                {
                    RimLog.Error(Prefix + " pawn config: capture schedule failed: " + eSch.Message);
                }

                // 3) 着装方案。ApparelPolicy 不是 Def，只能用 label 认（见 Execute 里的说明）。
                try
                {
                    if (p.outfits == null)
                    {
                        RimLog.Warning(Prefix + " pawn config: outfit tracker missing pawn=" + id);
                    }
                    else
                    {
                        ApparelPolicy ap = p.outfits.CurrentApparelPolicy;
                        Send(new PawnConfigSyncMessage
                        {
                            Kind = "outfit",
                            PawnId = id,
                            TileId = tile,
                            Data = ap != null && ap.label != null ? ap.label : "",
                        });
                    }
                }
                catch (Exception eOut)
                {
                    RimLog.Error(Prefix + " pawn config: capture outfit failed: " + eOut.Message);
                }

                // 4) 药物政策。同样不是 Def，用 label 认。
                try
                {
                    if (p.drugs == null)
                    {
                        RimLog.Warning(Prefix + " pawn config: drug tracker missing pawn=" + id);
                    }
                    else
                    {
                        DrugPolicy dp = p.drugs.CurrentPolicy;
                        Send(new PawnConfigSyncMessage
                        {
                            Kind = "drug",
                            PawnId = id,
                            TileId = tile,
                            Data = dp != null && dp.label != null ? dp.label : "",
                        });
                    }
                }
                catch (Exception eDrug)
                {
                    RimLog.Error(Prefix + " pawn config: capture drug failed: " + eDrug.Message);
                }

                // 5) 名字。Name 是属性（有 setter），能挂；取的是"单个名字"的原始串，
                //    图主端重建 NameSingle。
                try
                {
                    Name n = p.Name;
                    NameSingle single = n as NameSingle;
                    string raw = single != null
                        ? single.Name
                        : (n != null ? n.ToStringFull : "");
                    if (string.IsNullOrEmpty(raw))
                    {
                        RimLog.Warning(Prefix + " pawn config: name empty pawn=" + id);
                    }
                    else
                    {
                        Send(new PawnConfigSyncMessage
                        {
                            Kind = "name",
                            PawnId = id,
                            TileId = tile,
                            Data = raw,
                        });
                    }
                }
                catch (Exception eName)
                {
                    RimLog.Error(Prefix + " pawn config: capture name failed: " + eName.Message);
                }

                RimLog.Message(Prefix + " pawn config captured pawn=" + p.LabelShort + " id=" + id +
                               " tile=" + tile);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn config: capture failed: " + e);
            }
        }

        // ---- 收发 ------------------------------------------------------------------

        /// <summary>照 PawnOrderService.Handle：主机转发；谁的地图上真有人谁执行。</summary>
        internal static void Handle(NetPeer peer, PawnConfigSyncMessage c)
        {
            try
            {
                if (c == null || string.IsNullOrEmpty(c.Kind))
                {
                    return;
                }
                if (Session.IsServer)
                {
                    // 主机先看这条是不是给自己的；不是就转给图主。
                    if (OwnsTile(c.TileId))
                    {
                        Execute(c, peer);
                    }
                    else
                    {
                        Session.Net?.Broadcast(NetCodec.Pack(NetCodec.IdPawnConfigSync, c));
                        RimLog.Message(Prefix + " pawn config relayed kind=" + c.Kind +
                                       " pawn=" + c.PawnId + " tile=" + c.TileId);
                    }
                    return;
                }
                if (OwnsTile(c.TileId))
                {
                    Execute(c, peer);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn config: handle failed: " + e);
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

        // ---- 图主端：把设置写到真 pawn 身上 ------------------------------------------

        private static void Execute(PawnConfigSyncMessage c, NetPeer from)
        {
            try
            {
                Map map = FindMap(c.TileId);
                if (map == null)
                {
                    RimLog.Warning(Prefix + " pawn config: no map for tile=" + c.TileId + " kind=" + c.Kind);
                    return;
                }
                Pawn p = FindPawn(map, c.PawnId);
                if (p == null || p.Dead)
                {
                    RimLog.Warning(Prefix + " pawn config: pawn " + c.PawnId + " not found on tile=" +
                                   c.TileId + " kind=" + c.Kind);
                    return;
                }

                switch (c.Kind)
                {
                    case "work":
                        {
                            if (p.workSettings == null)
                            {
                                RimLog.Warning(Prefix + " pawn config: work settings not found pawn=" + c.PawnId);
                                return;
                            }
                            if (c.Priorities == null || c.Priorities.Length == 0)
                            {
                                RimLog.Warning(Prefix + " pawn config: empty priorities pawn=" + c.PawnId);
                                return;
                            }
                            // 下标对齐：发送端和接收端都必须是 DefDatabase<WorkTypeDef>.AllDefsListForReading
                            // 的**同一枚举顺序**（Def.index 就是这张表的下标）。两边 Def 列表不一致
                            //（一方多/少一个 mod 的 WorkType）就会错位，错位不会报错，只会把优先级写到别人身上，
                            // 所以长度对不上时直接拒绝，不做截断。
                            List<WorkTypeDef> all = DefDatabase<WorkTypeDef>.AllDefsListForReading;
                            if (c.Priorities.Length != all.Count)
                            {
                                RimLog.Warning(Prefix + " pawn config: work type count mismatch sent=" +
                                               c.Priorities.Length + " local=" + all.Count +
                                               " pawn=" + c.PawnId + " (mod 列表不一致，拒绝应用)");
                                return;
                            }
                            if (!p.workSettings.Initialized)
                            {
                                // 真图上没初始化的话先按原版默认铺一遍，否则 SetPriority 会打 "not initialized" 错误。
                                p.workSettings.EnableAndInitializeIfNotAlreadyInitialized();
                            }
                            int applied = 0;
                            for (int i = 0; i < all.Count; i++)
                            {
                                WorkTypeDef wt = all[i];
                                if (wt == null)
                                {
                                    continue;
                                }
                                int value = c.Priorities[i];
                                if (value <= 0)
                                {
                                    // 0 = 不做，走原版 Disable（它会连带清掉 workGiver 缓存）。
                                    p.workSettings.Disable(wt);
                                }
                                else
                                {
                                    if (value > Pawn_WorkSettings.LowestPriority)
                                    {
                                        value = Pawn_WorkSettings.LowestPriority;
                                    }
                                    p.workSettings.SetPriority(wt, value);
                                }
                                applied++;
                            }
                            RimLog.Message(Prefix + " pawn config applied kind=work pawn=" + p.LabelShort +
                                           " id=" + c.PawnId + " entries=" + applied);
                            break;
                        }
                    case "schedule":
                        {
                            if (p.timetable == null)
                            {
                                RimLog.Warning(Prefix + " pawn config: timetable not found pawn=" + c.PawnId);
                                return;
                            }
                            if (c.Hours == null || c.Hours.Length == 0)
                            {
                                RimLog.Warning(Prefix + " pawn config: empty hours pawn=" + c.PawnId);
                                return;
                            }
                            int applied = 0;
                            int limit = c.Hours.Length < HoursPerDay ? c.Hours.Length : HoursPerDay;
                            for (int h = 0; h < limit; h++)
                            {
                                string defName = c.Hours[h];
                                if (string.IsNullOrEmpty(defName))
                                {
                                    // 发送端没填这一格（镜像副本上取不到），保持图主原值，不拿默认值覆盖。
                                    continue;
                                }
                                TimeAssignmentDef ta = DefDatabase<TimeAssignmentDef>.GetNamedSilentFail(defName);
                                if (ta == null)
                                {
                                    RimLog.Warning(Prefix + " pawn config: time assignment not found " +
                                                   defName + " hour=" + h);
                                    continue;
                                }
                                p.timetable.SetAssignment(h, ta);
                                applied++;
                            }
                            RimLog.Message(Prefix + " pawn config applied kind=schedule pawn=" + p.LabelShort +
                                           " id=" + c.PawnId + " hours=" + applied);
                            break;
                        }
                    case "outfit":
                        {
                            if (p.outfits == null)
                            {
                                RimLog.Warning(Prefix + " pawn config: outfit tracker not found pawn=" + c.PawnId);
                                return;
                            }
                            // 注意：ApparelPolicy 是 RimWorld.Policy 的子类，**不是 Def**，
                            // DefDatabase<ApparelPolicy> 在这一版根本不存在。只能去
                            // Current.Game.outfitDatabase.AllOutfits 里按 label 找。
                            // 按 label 而不是按 id：id 是各自存档里自增的，A 的 3 号不等于 B 的 3 号。
                            ApparelPolicy ap = FindApparelPolicy(c.Data);
                            if (ap == null)
                            {
                                RimLog.Warning(Prefix + " pawn config: outfit " + c.Data +
                                               " not found pawn=" + c.PawnId);
                                return;
                            }
                            p.outfits.CurrentApparelPolicy = ap;
                            RimLog.Message(Prefix + " pawn config applied kind=outfit pawn=" + p.LabelShort +
                                           " id=" + c.PawnId + " outfit=" + ap.label);
                            break;
                        }
                    case "drug":
                        {
                            if (p.drugs == null)
                            {
                                RimLog.Warning(Prefix + " pawn config: drug tracker not found pawn=" + c.PawnId);
                                return;
                            }
                            // 同上：DrugPolicy 也不是 Def，走 drugPolicyDatabase.AllPolicies。
                            DrugPolicy dp = FindDrugPolicy(c.Data);
                            if (dp == null)
                            {
                                RimLog.Warning(Prefix + " pawn config: drug policy " + c.Data +
                                               " not found pawn=" + c.PawnId);
                                return;
                            }
                            p.drugs.CurrentPolicy = dp;
                            RimLog.Message(Prefix + " pawn config applied kind=drug pawn=" + p.LabelShort +
                                           " id=" + c.PawnId + " policy=" + dp.label);
                            break;
                        }
                    case "name":
                        {
                            if (string.IsNullOrEmpty(c.Data))
                            {
                                RimLog.Warning(Prefix + " pawn config: empty name pawn=" + c.PawnId);
                                return;
                            }
                            // Pawn.Name 是属性（public extern Name Name { get; set; }），有 setter 可以赋。
                            // 图主端重建 NameSingle：多段名字（名+姓）在这一版同步里会退化成单段。
                            p.Name = new NameSingle(c.Data);
                            RimLog.Message(Prefix + " pawn config applied kind=name pawn=" + p.LabelShort +
                                           " id=" + c.PawnId + " name=" + c.Data);
                            break;
                        }
                    default:
                        RimLog.Warning(Prefix + " pawn config: unknown kind=" + c.Kind);
                        break;
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn config: execute failed kind=" + c.Kind + ": " + e);
            }
        }

        /// <summary>按 label 找着装方案。label 是玩家自己起的名字，大小写不敏感地比一遍。</summary>
        private static ApparelPolicy FindApparelPolicy(string label)
        {
            try
            {
                if (string.IsNullOrEmpty(label) || Current.Game == null || Current.Game.outfitDatabase == null)
                {
                    return null;
                }
                List<ApparelPolicy> all = Current.Game.outfitDatabase.AllOutfits;
                if (all == null)
                {
                    return null;
                }
                for (int i = 0; i < all.Count; i++)
                {
                    ApparelPolicy ap = all[i];
                    if (ap != null && ap.label != null &&
                        string.Equals(ap.label, label, StringComparison.OrdinalIgnoreCase))
                    {
                        return ap;
                    }
                }
                return null;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn config: find outfit failed: " + e.Message);
                return null;
            }
        }

        /// <summary>按 label 找药物政策。</summary>
        private static DrugPolicy FindDrugPolicy(string label)
        {
            try
            {
                if (string.IsNullOrEmpty(label) || Current.Game == null || Current.Game.drugPolicyDatabase == null)
                {
                    return null;
                }
                List<DrugPolicy> all = Current.Game.drugPolicyDatabase.AllPolicies;
                if (all == null)
                {
                    return null;
                }
                for (int i = 0; i < all.Count; i++)
                {
                    DrugPolicy dp = all[i];
                    if (dp != null && dp.label != null &&
                        string.Equals(dp.label, label, StringComparison.OrdinalIgnoreCase))
                    {
                        return dp;
                    }
                }
                return null;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn config: find drug policy failed: " + e.Message);
                return null;
            }
        }

        private static Map FindMap(int tileId)
        {
            try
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
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn config: find map failed: " + e.Message);
                return null;
            }
        }

        private static Pawn FindPawn(Map map, int originalId)
        {
            try
            {
                if (map == null || map.mapPawns == null)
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
            catch (Exception e)
            {
                RimLog.Error(Prefix + " pawn config: find pawn failed: " + e.Message);
                return null;
            }
        }

        /// <summary>下面几个 Patch_* 类是同文件的兄弟类型，private 拿不到，所以是 internal。</summary>
        internal static bool IsMirrorPawn(Pawn p)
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

        /// <summary>日志里别把整份数组/长串名字打出来。</summary>
        private static string Trim(string s)
        {
            if (string.IsNullOrEmpty(s))
            {
                return "";
            }
            return s.Length <= 40 ? s : s.Substring(0, 40) + "…";
        }
    }

    // ---- 拦截点 ---------------------------------------------------------------------
    // 镜像图上改设置一律不落地：本地那份改动没人算，下一次镜像刷新就把它盖掉，
    // A 看到的只会是一个会自己跳回去的假设置。所以 prefix 把"想改成什么"抓下来发走，
    // 然后 return false 阻止原方法执行。
    //
    // 发的是**目标状态**而不是"差一项"：work/schedule 只有整份数组这一种载体
    //（DTO 里没有 "index + value" 字段），所以每次改一项都会把本地镜像副本的其余项
    // 一起带上。前提是进图时 PawnConfigSync.Capture 已经对过一次账，本地副本跟图主一致。

    /// <summary>
    /// 工作优先级：SetPriority(WorkTypeDef w, int priority)。
    /// pawn 字段在 Pawn_WorkSettings 里是 private，只能走 Harmony 的 ___pawn。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_WorkSettings), nameof(Pawn_WorkSettings.SetPriority))]
    public static class Patch_MirrorWorkPriority
    {
        static bool Prefix(Pawn_WorkSettings __instance, WorkTypeDef w, int priority, Pawn ___pawn)
        {
            try
            {
                Pawn p = ___pawn;
                if (!PawnConfigSync.IsMirrorPawn(p) || w == null)
                {
                    return true;
                }
                if (__instance == null || !__instance.Initialized)
                {
                    // 还没初始化说明走的是原版 EnableAndInitialize 那套内部铺默认值的路径，
                    // 不是玩家的点击，放过去，别把一堆默认值当成用户意图发给图主。
                    return true;
                }
                int[] prio = Snapshot(__instance);
                if (prio == null || w.index >= prio.Length)
                {
                    RimLog.Warning("[PeaceOrWar] mirror work priority: index out of range " + w.defName);
                    return false;
                }
                prio[w.index] = priority;
                PawnConfigSync.Send(new PawnConfigSyncMessage
                {
                    Kind = "work",
                    PawnId = PawnConfigSync.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                    Priorities = prio,
                });
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror work priority intercept failed: " + e.Message);
                return true;
            }
        }

        /// <summary>本地镜像副本当前的优先级全表，下标 = WorkTypeDef.index。</summary>
        private static int[] Snapshot(Pawn_WorkSettings ws)
        {
            try
            {
                List<WorkTypeDef> all = DefDatabase<WorkTypeDef>.AllDefsListForReading;
                int[] prio = new int[all.Count];
                for (int i = 0; i < all.Count; i++)
                {
                    prio[i] = ws.GetPriority(all[i]);
                }
                return prio;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror work priority: snapshot failed: " + e.Message);
                return null;
            }
        }
    }

    /// <summary>Disable(WorkTypeDef w)：等价于把这一项的优先级写成 0，同样发整份表。</summary>
    [HarmonyPatch(typeof(Pawn_WorkSettings), nameof(Pawn_WorkSettings.Disable))]
    public static class Patch_MirrorWorkDisable
    {
        static bool Prefix(Pawn_WorkSettings __instance, WorkTypeDef w, Pawn ___pawn)
        {
            try
            {
                Pawn p = ___pawn;
                if (!PawnConfigSync.IsMirrorPawn(p) || w == null)
                {
                    return true;
                }
                if (__instance == null || !__instance.Initialized)
                {
                    return true;
                }
                List<WorkTypeDef> all = DefDatabase<WorkTypeDef>.AllDefsListForReading;
                int[] prio = new int[all.Count];
                for (int i = 0; i < all.Count; i++)
                {
                    prio[i] = __instance.GetPriority(all[i]);
                }
                if (w.index >= prio.Length)
                {
                    RimLog.Warning("[PeaceOrWar] mirror work disable: index out of range " + w.defName);
                    return false;
                }
                prio[w.index] = 0;
                PawnConfigSync.Send(new PawnConfigSyncMessage
                {
                    Kind = "work",
                    PawnId = PawnConfigSync.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                    Priorities = prio,
                });
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror work disable intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>24 小时日程：SetAssignment(int hour, TimeAssignmentDef ta)。pawn 同样是 private 字段。</summary>
    [HarmonyPatch(typeof(Pawn_TimetableTracker), nameof(Pawn_TimetableTracker.SetAssignment))]
    public static class Patch_MirrorTimetable
    {
        static bool Prefix(Pawn_TimetableTracker __instance, int hour, TimeAssignmentDef ta, Pawn ___pawn)
        {
            try
            {
                Pawn p = ___pawn;
                if (!PawnConfigSync.IsMirrorPawn(p) || ta == null || __instance == null)
                {
                    return true;
                }
                if (hour < 0 || hour >= 24)
                {
                    return false;
                }
                string[] hours = new string[24];
                for (int h = 0; h < 24; h++)
                {
                    TimeAssignmentDef cur = __instance.GetAssignment(h);
                    hours[h] = cur != null ? cur.defName : "";
                }
                hours[hour] = ta.defName;
                PawnConfigSync.Send(new PawnConfigSyncMessage
                {
                    Kind = "schedule",
                    PawnId = PawnConfigSync.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                    Hours = hours,
                });
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror timetable intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 着装方案：1.7 里 Pawn_OutfitTracker 上已经没有 CurrentOutfit / outfit 成员了，
    /// 真正的成员是 ApparelPolicy CurrentApparelPolicy { get; set; }（私有字段 curApparelPolicy）。
    /// pawn 字段是 public，直接从 __instance 拿。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_OutfitTracker), nameof(Pawn_OutfitTracker.CurrentApparelPolicy), MethodType.Setter)]
    public static class Patch_MirrorApparelPolicy
    {
        static bool Prefix(Pawn_OutfitTracker __instance, ApparelPolicy value)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnConfigSync.IsMirrorPawn(p) || value == null)
                {
                    return true;
                }
                PawnConfigSync.Send(new PawnConfigSyncMessage
                {
                    Kind = "outfit",
                    PawnId = PawnConfigSync.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                    // 按 label 传：ApparelPolicy 不是 Def（是 Policy 子类），没有 defName。
                    Data = value.label != null ? value.label : "",
                });
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror apparel policy intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>药物政策：成员名是 DrugPolicy CurrentPolicy { get; set; }，同样不是 Def。</summary>
    [HarmonyPatch(typeof(Pawn_DrugPolicyTracker), nameof(Pawn_DrugPolicyTracker.CurrentPolicy), MethodType.Setter)]
    public static class Patch_MirrorDrugPolicy
    {
        static bool Prefix(Pawn_DrugPolicyTracker __instance, DrugPolicy value)
        {
            try
            {
                Pawn p = __instance != null ? __instance.pawn : null;
                if (!PawnConfigSync.IsMirrorPawn(p) || value == null)
                {
                    return true;
                }
                PawnConfigSync.Send(new PawnConfigSyncMessage
                {
                    Kind = "drug",
                    PawnId = PawnConfigSync.ToOriginalId(p),
                    TileId = p.Map.Tile.tileId,
                    Data = value.label != null ? value.label : "",
                });
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror drug policy intercept failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// 名字：Pawn.Name 是 public Name Name { get; set; }，有 setter，能挂。
    /// 注意这条对"任何给镜像 pawn 赋 Name 的代码"都生效 —— 反序列化走的是私有字段 nameInt，
    /// 不经过属性，所以加载过程不会被误拦；但如果有别的 mod 在镜像图上给小人改名，也会被当成改名命令发走。
    /// </summary>
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.Name), MethodType.Setter)]
    public static class Patch_MirrorPawnName
    {
        static bool Prefix(Pawn __instance, Name value)
        {
            try
            {
                if (!PawnConfigSync.IsMirrorPawn(__instance) || value == null)
                {
                    return true;
                }
                NameSingle single = value as NameSingle;
                string raw = single != null ? single.Name : value.ToStringFull;
                if (string.IsNullOrEmpty(raw))
                {
                    return false;
                }
                PawnConfigSync.Send(new PawnConfigSyncMessage
                {
                    Kind = "name",
                    PawnId = PawnConfigSync.ToOriginalId(__instance),
                    TileId = __instance.Map.Tile.tileId,
                    Data = raw,
                });
                return false;
            }
            catch (Exception e)
            {
                RimLog.Error("[PeaceOrWar] mirror pawn name intercept failed: " + e.Message);
                return true;
            }
        }
    }
}
