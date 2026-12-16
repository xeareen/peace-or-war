using System;
using System.Collections.Generic;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 「他自己跑回来了」这条链（用户 2026-12-03 定）。
    ///
    /// 场景：A 的人进了 B 的图，打输了被 B 抓成囚犯。之后原版那套越狱逻辑照常跑
    /// （Humanlike.xml:127 ConditionalPrisoner -> :148 JobGiver_PrisonerEscape），
    /// 他跑到边上就 Pawn.ExitMap -> WorldPawns.PassToWorld（Verse\Pawn.cs:2601）。
    ///
    /// 两个口径（用户原话）：
    ///   - 「他只要人活回来就行了」「如果能跑的话这就是个惊喜就行了」—— 所以不弹预告、不排队列，
    ///     只有真跑出去了才发一份回来。
    ///   - 被抓时原版会 DropAndForbidEverything（Pawn_GuestTracker.cs:461），所以他回来时是空手的。
    ///     用户明确说不用管装备，所以这里也不去补。
    ///
    /// 时延：A 端收到不立刻生成，等 2 天（120000 tick）之后在自己殖民地图边缘的空地生成一个人，
    /// 弹一封 Letter。等的时候把人挂在 WorldPawns（PassToWorld(KeepForever)），存档自带，
    /// 不用自己存 pawn 片段。
    ///
    /// 门：只在**双方还是敌对**时 B 才发。和谈以后（这条机制还没做）就不该再有这种惊喜。
    ///
    /// 和「回家 / 撤退」那条不重叠：按按钮走的在 TroopReturn 的册子里，这里直接跳过。
    /// </summary>
    internal static class EscapeReturn
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>2 天。原版一天 60000 tick。</summary>
        internal const int DelayTicks = 120000;

        internal const string Kind = "escaped";

        private sealed class Landed
        {
            public int OwnerFactionId;
            public int Tile;
            public string Intent;
            public int ArrivedTick;
        }

        /// <summary>落地登记：pawn 的本地 id -> 他老板是谁 / 从哪个地块进来的。</summary>
        private static readonly Dictionary<int, Landed> LandedById = new Dictionary<int, Landed>();

        /// <summary>
        /// 换局 / 断线时的清账入口（由 Session.Shutdown 调）。
        /// 不修会怎样：这张表按 thingIDNumber 认人，那是每局重新分配的 id。上一局的登记留着，
        /// 新世界里同一个 id 常常落在另一个人身上 —— 他一 PassToWorld，就会被当成上一局那个人，
        /// 带着上一局的 owner / tile / 敌我关系到对面去。
        /// Outbox / EscapedSeen 故意不清：Outbox 里是"已经走出地图、片段文件也存好了"的人，
        /// Tick 会自己按顺序排空，清了等于静默放弃这个人（他既没发出去、也不会再有人处理）；
        /// EscapedSeen 是收件端的去重表，重连后对方重发同一个 label 还要靠它挡住影子副本。
        /// Register 里 500 条上限的规则没动。
        /// </summary>
        internal static void Reset()
        {
            try
            {
                int dropped = LandedById.Count;
                LandedById.Clear();
                if (dropped > 0)
                {
                    RimLog.Message(Prefix + " escape: reset, dropped " + dropped + " landing record(s)");
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " escape reset failed: " + e.Message);
            }
        }

        private sealed class ToSend
        {
            public Landed Info;
            public string FragmentPath;
            public string Name;
            public int PawnId;
            public string Refs;

            /// <summary>发包失败过几次（见 Tick 里的重排）。</summary>
            public int Tries;

            /// <summary>下次再试的时刻（墙钟毫秒）。</summary>
            public long NextTryMs;
        }

        /// <summary>发包失败后最多重排几次。</summary>
        private const int MaxSendTries = 10;

        /// <summary>已经在 PassToWorld 里抓到的、等着下一帧发包的。</summary>
        private static readonly List<ToSend> Outbox = new List<ToSend>();

        /// <summary>MapTransfer.AcceptTroops 落地 spawn 之后调用（图主端）。</summary>
        internal static void Register(Pawn p, int ownerFactionId, int tile, string intent)
        {
            try
            {
                if (p == null || p.Destroyed || ownerFactionId == 0)
                {
                    return;
                }
                if (LandedById.Count > 500)
                {
                    LandedById.Clear();
                }
                LandedById[p.thingIDNumber] = new Landed
                {
                    OwnerFactionId = ownerFactionId,
                    Tile = tile,
                    Intent = intent ?? "",
                    ArrivedTick = Find.TickManager != null ? Find.TickManager.TicksGame : 0,
                };
            }
            catch
            {
            }
        }

        /// <summary>
        /// OwnerDiag.Prefix_PassToWorld 里调。**这里只登记，不碰 pawn** —— vanilla 正处在
        /// ExitMap 中间，这一帧之后还要继续用它。真正打包放到 Tick。
        /// </summary>
        internal static void OnPawnLeft(Pawn pawn)
        {
            try
            {
                if (pawn == null || LandedById.Count == 0)
                {
                    return;
                }
                Landed info;
                if (!LandedById.TryGetValue(pawn.thingIDNumber, out info))
                {
                    return;
                }
                LandedById.Remove(pawn.thingIDNumber);
                if (pawn.Dead || pawn.Destroyed)
                {
                    RimLog.Message(Prefix + " escape: id=" + pawn.thingIDNumber + " left the map dead, nothing to send");
                    return;
                }
                // 按按钮回家 / 撤退的由 TroopReturn 那条链负责，别发两份。
                if (TroopReturn.IsExpecting(pawn))
                {
                    // 但「别发两份」不等于「什么都不发」。2026-12-08 22:21:56 实测：
                    // TroopReturn 那一批按墙钟 60 秒到点时人还在路上走，结算成 left=0/3 就没了；
                    // 人随后（22:22:09 / 22:22:17）才出图走到这里，原来这里直接 return ——
                    // 于是两边谁都不管他，人就这么没了。
                    // 现在交回 TroopReturn 补一批 Kind="return" 的单人回程：对面收到的是一支远行队，
                    // 而不是本类的「挂世界层 + 两天后自己走回来」那条（那条 400 tick 后就全灭判定了）。
                    TroopReturn.ArmLeft(pawn, info.Tile, info.OwnerFactionId);
                    RimLog.Message(Prefix + " escape: id=" + pawn.thingIDNumber +
                                   " is on the home/retreat list, left to troop return " +
                                   "(it goes back as a Kind=return package, so the owner gets a caravan)");
                    return;
                }
                int mine = FactionState.LocalFactionId();
                Faction theirs = FactionState.FindFaction(info.OwnerFactionId);
                Faction us = FactionState.FindFaction(mine);
                if (theirs == null || us == null)
                {
                    RimLog.Warning(Prefix + " escape: can't resolve factions mine=" + mine +
                                   " theirs=" + info.OwnerFactionId + ", drop");
                    return;
                }
                // 2026-12-04 用户口径：**不管打不打仗**，我的人从别人图上走了就要打包发回他的派系，
                // 让他那边知道、并且回到自己的殖民地。原来这里要求"必须还在敌对"，
                // 结果和平状态下人活着走出去、两边都不显示（用户报的"两个人直接消失"就是这个）。
                // 关系只用来记日志，不再当门。
                RimLog.Message(Prefix + " escape: id=" + pawn.thingIDNumber + " walking off (relation=" +
                               us.RelationKindWith(theirs) + "), packing him back to owner=" + info.OwnerFactionId);
                // 片段先落地成文件：这之后就算世界层把他回收了，字节还在。
                string dir = MapTransfer.OutboxDir();
                if (dir == null)
                {
                    // 原来这里直接 return：没有日志、没有提示，等于把这个人静默扔掉。
                    // 人这时已经离开地图了（世界层），对面收不到、本地也没有归宿 —— 不能静默。
                    RimLog.Error(Prefix + " escape: no outbox directory, id=" + pawn.thingIDNumber +
                                 " who=" + (pawn.LabelShort ?? "?") + " left the map but could not be packed; " +
                                 "the pawn itself was NOT destroyed (it stays in this end's world pawns)");
                    try
                    {
                        Messages.Message("有一个人走出地图之后没能打包发回去（写盘目录不可用）。人没被删，"
                                         + "但对面那边收不到；请看日志 [PeaceOrWar] escape。",
                                         MessageTypeDefOf.NegativeEvent, false);
                    }
                    catch
                    {
                    }
                    return;
                }
                string path = System.IO.Path.Combine(dir,
                    "escape-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-id" + pawn.thingIDNumber + ".xml");
                List<Pawn> single = new List<Pawn> { pawn };
                if (!MapTransfer.SavePawnsToFile(single, path))
                {
                    RimLog.Error(Prefix + " escape: saving fragment failed id=" + pawn.thingIDNumber +
                                 " who=" + (pawn.LabelShort ?? "?") + " — the pawn itself was NOT destroyed " +
                                 "(it stays in this end's world pawns)");
                    try
                    {
                        Messages.Message("有一个人走出地图之后片段存不下来。人没被删，但对面那边收不到；"
                                         + "请看日志 [PeaceOrWar] escape。",
                                         MessageTypeDefOf.NegativeEvent, false);
                    }
                    catch
                    {
                    }
                    return;
                }
                Outbox.Add(new ToSend
                {
                    Info = info,
                    FragmentPath = path,
                    Name = pawn.LabelShort ?? ("#" + pawn.thingIDNumber),
                    PawnId = pawn.thingIDNumber,
                    Refs = MapTransfer.BuildRefsForPawns(single),
                });
                RimLog.Message(Prefix + " escape: id=" + pawn.thingIDNumber + " who=" + (pawn.LabelShort ?? "?") +
                               " walked off the map, queued for owner=" + info.OwnerFactionId +
                               " tile=" + info.Tile);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " escape: on pawn left failed: " + e);
            }
        }

        /// <summary>每帧从 Patch_RootPlayUpdate 调（图主端）。发包 + 清掉本地那份。</summary>
        internal static void Tick()
        {
            SweepLeftBehind();
            if (Outbox.Count == 0)
            {
                return;
            }
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            ToSend job = null;
            for (int i = 0; i < Outbox.Count; i++)
            {
                ToSend c = Outbox[i];
                if (c != null && c.NextTryMs <= nowMs)
                {
                    job = c;
                    Outbox.RemoveAt(i);
                    break;
                }
            }
            if (job == null)
            {
                return;
            }
            try
            {
                if (job.Info == null)
                {
                    return;
                }
                string label;
                MapTransfer.SendEscapedPawn(job.FragmentPath, job.Refs, job.Info.OwnerFactionId, job.Info.Tile,
                                            job.Name, out label);
                if (string.IsNullOrEmpty(label))
                {
                    // 原来这里直接丢：人已经不在图上了，这一丢就是"两边都没有"。
                    // 片段文件还在，就按墙钟退避再发；用光次数也不许删人，只报错。
                    job.Tries++;
                    if (job.Tries < MaxSendTries)
                    {
                        job.NextTryMs = nowMs + 2000L * job.Tries;
                        Outbox.Add(job);
                        RimLog.Warning(Prefix + " escape: publish failed, keeping the local copy id=" + job.PawnId +
                                       " try=" + job.Tries + "/" + MaxSendTries + " — will retry");
                        return;
                    }
                    RimLog.Error(Prefix + " escape: publish failed " + job.Tries + " times, id=" + job.PawnId +
                                 " who=" + (job.Name ?? "?") + " path=" + job.FragmentPath +
                                 " — the local copy was NOT destroyed, but the owner end never got it");
                    try
                    {
                        Messages.Message("有一个人跑出了地图，但片段包一直发不出去。人没被删，还在本端世界层；"
                                         + "对面那边收不到。请看日志 [PeaceOrWar] escape。",
                                         MessageTypeDefOf.NegativeEvent, false);
                    }
                    catch
                    {
                    }
                    return;
                }
                // 发包成功也不删：等对面回执再说。丢包按同一个 label 退避重发（DeliveryAck）。
                List<Pawn> mine = new List<Pawn>();
                Pawn live = FindWorldPawn(job.PawnId);
                if (live != null)
                {
                    mine.Add(live);
                }
                DeliveryAck.Wait(label, Kind, job.Info.OwnerFactionId, job.Info.Tile,
                                 "escaped from " + job.Info.OwnerFactionId + "'s map", mine,
                                 job.FragmentPath, job.Refs, job.Name);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " escape: send failed: " + e);
            }
        }

        // ---------------- 图主端：撤图时报告"没回来的人" ----------------------------
        //
        // 用户 2026-12-04 定的口径：
        //   · 撤图的信号 = 这个派系在这张图上已经没有**能自由活动**的人了
        //     （在图上、不是死的、不是囚犯。囚犯保留原派系，所以不能拿"派系还有人"判断）；
        //   · 这时候把落地登记过但没走出去的人核对一遍，合成一句话发给他的派系主人；
        //   · 原因只有两档：死了 / 被关起来了。爬出去的人走 OnPawnLeft 那条路打包回远行队，不进这里。
        //   · 一张图一个派系只报一次，避免每 5 秒重复。

        private static long _lastSweepMs;
        private static readonly HashSet<string> ReportedTiles = new HashSet<string>();

        private static void SweepLeftBehind()
        {
            try
            {
                if (LandedById.Count == 0 || Current.Game == null || Current.Game.Maps == null)
                {
                    return;
                }
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (now - _lastSweepMs < 5000L)
                {
                    return;
                }
                _lastSweepMs = now;
                List<Map> maps = Current.Game.Maps;
                for (int m = 0; m < maps.Count; m++)
                {
                    Map map = maps[m];
                    if (map == null || MapMirror.IsMirror(map) || map.ParentFaction == null || map.mapPawns == null)
                    {
                        continue;
                    }
                    int tile = map.Tile.tileId;
                    // 这张图上每个派系还剩几个"能自由活动"的人
                    HashSet<int> active = new HashSet<int>();
                    IReadOnlyList<Pawn> spawned = map.mapPawns.AllPawnsSpawned;
                    for (int i = 0; i < spawned.Count; i++)
                    {
                        Pawn p = spawned[i];
                        if (p != null && p.Faction != null && !p.Dead && !p.IsPrisoner)
                        {
                            active.Add(p.Faction.loadID);
                        }
                    }
                    HashSet<int> owners = new HashSet<int>();
                    foreach (KeyValuePair<int, Landed> kv in LandedById)
                    {
                        if (kv.Value != null && kv.Value.Tile == tile)
                        {
                            owners.Add(kv.Value.OwnerFactionId);
                        }
                    }
                    foreach (int ownerFaction in owners)
                    {
                        if (active.Contains(ownerFaction))
                        {
                            continue; // 他们还有人能自由活动 —— 还没撤图
                        }
                        string key = tile + "|" + ownerFaction;
                        if (ReportedTiles.Contains(key))
                        {
                            continue;
                        }
                        List<string> lines = new List<string>();
                        List<int> done = new List<int>();
                        foreach (KeyValuePair<int, Landed> kv in LandedById)
                        {
                            Landed info = kv.Value;
                            if (info == null || info.Tile != tile || info.OwnerFactionId != ownerFaction)
                            {
                                continue;
                            }
                            Pawn p = FindPawnOnMap(map, kv.Key);
                            if (p == null)
                            {
                                // 找不到实体：走了的人已经在 OnPawnLeft 里移出名册，
                                // 这里剩下又找不到的，只能是已经不在本局里了，不乱猜、跳过。
                                continue;
                            }
                            if (p.Dead)
                            {
                                lines.Add((p.LabelShort ?? ("#" + kv.Key)) + " 没回来，原因：死了");
                                done.Add(kv.Key);
                            }
                            else if (p.IsPrisoner)
                            {
                                lines.Add((p.LabelShort ?? ("#" + kv.Key)) + " 没回来，原因：被关起来了");
                                done.Add(kv.Key);
                            }
                        }
                        if (lines.Count == 0)
                        {
                            continue;
                        }
                        ReportedTiles.Add(key);
                        for (int d = 0; d < done.Count; d++)
                        {
                            LandedById.Remove(done[d]);
                        }
                        string text = "你的人已经从这张图上撤走了。没回来的：" + string.Join("；", lines.ToArray());
                        SendReport(tile, ownerFaction, text);
                        RimLog.Message(Prefix + " left-behind report tile=" + tile + " owner=" + ownerFaction +
                                       " count=" + lines.Count + " -> " + text);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " left-behind sweep failed: " + e.Message);
            }
        }

        private static Pawn FindPawnOnMap(Map map, int id)
        {
            try
            {
                IReadOnlyList<Pawn> all = map.mapPawns.AllPawns;
                for (int i = 0; i < all.Count; i++)
                {
                    Pawn p = all[i];
                    if (p != null && p.thingIDNumber == id)
                    {
                        return p;
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static void SendReport(int tile, int toFaction, string text)
        {
            try
            {
                EscapedReport msg = new EscapedReport
                {
                    TileId = tile,
                    FromFactionId = FactionState.LocalFactionId(),
                    ToFactionId = toFaction,
                    Text = text,
                };
                NetManager net = Session.Net;
                if (net == null)
                {
                    return;
                }
                if (Session.IsServer)
                {
                    NetPeer target;
                    if (PlayerFactionSync.TryGetPeerForFaction(toFaction, out target))
                    {
                        net.Send(target, NetCodec.Pack(NetCodec.IdEscapedReport, msg), DeliveryMethod.ReliableOrdered);
                    }
                }
                else if (Session.IsClient && Session.HandshakeOk)
                {
                    Session.SendToHost(NetCodec.IdEscapedReport, msg);
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " left-behind report send failed: " + e.Message);
            }
        }

        // ---------------- A 端：收 ----------------

        /// <summary>CaravanManifestSync 的 Kind=="escaped" 分支调这里。</summary>
        internal static void AcceptEscapedPawn(byte[] bytes, int senderFactionId, string label, int revision,
                                               int targetFactionId, int tile, string reason)
        {
            try
            {
                int mine = FactionState.LocalFactionId();
                if (targetFactionId == 0 || targetFactionId != mine)
                {
                    RimLog.Message(Prefix + " escaped ignored label=" + label + " to=" + targetFactionId +
                                   " mine=" + mine);
                    return;
                }
                if (bytes == null || bytes.Length <= 0)
                {
                    RimLog.Error(Prefix + " escaped empty payload label=" + label);
                    return;
                }
                // 按 label 去重（不带 revision）：对方没收到回执会按同一个 label 重发，
                // 按 revision 认就会每重发一次多收一个人。
                // 重复包也要回 ack，否则对方一直重发。
                string key = (label ?? "") + "#" + senderFactionId;
                if (EscapedSeen.ContainsKey(key))
                {
                    RimLog.Message(Prefix + " escaped duplicate ignored label=" + label + " rev=" + revision);
                    DeliveryAck.SendAck(label, Kind, true, "duplicate", senderFactionId);
                    return;
                }
                // 去重表**不在这里**记（原来在这里）。记在前面会出事：
                // 下面任何一条失败路径（inbox 目录不可用 / 片段读不出来 / 本端还没有玩家派系 /
                // 游戏组件还没建起来 / 全员已死）都会把 label 标成"见过"，对面按同一个 label 重发时
                // 就命中上面的 duplicate 分支、回一条 ok 回执；对面收到回执就把本地那份删了 ——
                // 而这边一个人都没收下。人就这么两边都没了。改成收到成功了再记（见方法末尾）。
                string dir = MapTransfer.InboxDir();
                if (dir == null)
                {
                    RimLog.Error(Prefix + " escaped: no inbox directory label=" + label + " — not acked, sender will retry");
                    return;
                }
                string file = System.IO.Path.Combine(dir,
                    "escaped-rev" + revision + "-from" + senderFactionId + "-" + label + ".xml");
                System.IO.File.WriteAllBytes(file, bytes);
                List<Pawn> pawns = MapTransfer.LoadPawnsFromFile(file);
                if (pawns == null || pawns.Count == 0)
                {
                    RimLog.Error(Prefix + " escaped load produced nothing file=" + file);
                    return;
                }
                Faction mineFaction = Faction.OfPlayerSilentFail;
                if (mineFaction == null)
                {
                    RimLog.Error(Prefix + " escaped: no player faction here, pawn stays in " + file);
                    return;
                }
                GameComponent_Escaped comp = GameComponent_Escaped.Instance;
                if (comp == null)
                {
                    RimLog.Error(Prefix + " escaped: no game component (game not loaded yet?), pawn stays in " + file);
                    return;
                }
                // 2026-12-08 兜底：本端已经一个自由殖民者都不剩了，还把人挂世界层等两天，
                // 原版 GameEnder.CheckOrUpdateGameOver（Assembly-CSharp RimWorld.GameEnder）只看
                // 地图上的 FreeColonists 和 Find.WorldObjects.Caravans，**不看 Find.WorldPawns** —
                // 400 tick 之后就发 GameOverEveryoneDead，人根本等不到那两天。
                // 这种情况不延后，直接按"回程"落地成一支远行队（和按按钮回家同一个落位规则）。
                bool nobodyHome = MapTransfer.PlayerHasNoFreeColonist();
                List<Pawn> readyNow = nobodyHome ? new List<Pawn>() : null;
                int accepted = 0;
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null || p.Destroyed || p.Dead)
                    {
                        continue;
                    }
                    try
                    {
                        // 换号前先看一眼：原版 PawnTextureAtlas 的字典以 thingIDNumber 当哈希
                        // （Pawn 实现了 IEquatable<Pawn>，相等按 defName+thingIDNumber 算），
                        // 已经被画进贴图集的人被改号，条目就再也查不到，下一个 tick 的
                        // PawnTextureAtlas.GC() 会抛 KeyNotFoundException。片段里读出来的人此刻
                        // 一般还没 Spawned（LoadPawnsFromFile 只走 Scribe），所以这条正常不触发。
                        if (p.Spawned)
                        {
                            MapTransfer.InvalidatePawnAtlas("escaped accept is re-numbering a spawned pawn: " +
                                                            (p.LabelShort ?? "?"));
                        }
                        p.thingIDNumber = Find.UniqueIDsManager.GetNextThingID();
                        // 顺序要紧：Pawn_GuestTracker.SetGuestStatus 的 Guest 分支第一句就是
                        // pawn.Faction.HostileTo(newHost)（Pawn_GuestTracker.cs:509），
                        // Faction 为 null 会直接空引用。所以先把派系落地，再摘囚犯身份。
                        if (p.Faction == null || p.Faction != mineFaction)
                        {
                            p.SetFaction(mineFaction);
                        }
                        // 他在 B 那边是囚犯，过来之前必须把这个身份摘掉，
                        // 否则会以「B 的囚犯」身份落在自己家的图上。
                        if (p.guest != null)
                        {
                            p.guest.SetGuestStatus(null);
                        }
                        if (p.Spawned)
                        {
                            p.DeSpawn();
                        }
                        if (nobodyHome)
                        {
                            readyNow.Add(p);
                            accepted++;
                            continue;
                        }
                        // 挂进世界层：存档会把世界 pawn 一起存下来，两天后按 id 找回来。
                        // KeepForever 是必须的：Decide 模式会被世界 pawn 回收器判掉。
                        if (!Find.WorldPawns.Contains(p))
                        {
                            Find.WorldPawns.PassToWorld(p, PawnDiscardDecideMode.KeepForever);
                        }
                        comp.Add(p.thingIDNumber, senderFactionId, reason);
                        accepted++;
                        RimLog.Message(Prefix + " escaped stored id=" + p.thingIDNumber +
                                       " who=" + (p.LabelShort ?? "?") +
                                       " from=" + senderFactionId + " tile=" + tile +
                                       " due in " + DelayTicks + " ticks");
                    }
                    catch (Exception pe)
                    {
                        RimLog.Error(Prefix + " escaped store failed: " + pe);
                    }
                }
                if (nobodyHome && readyNow.Count > 0)
                {
                    // 不延后：本端马上要全灭了，人必须在场。
                    MapTransfer.PlaceInCaravanAt(readyNow, mineFaction, tile,
                                                 "escaped, but no free colonist is left at this end");
                    RimLog.Warning(Prefix + " escaped: no free colonist left at this end, " +
                                   readyNow.Count + " pawn(s) placed straight into a caravan at tile=" + tile +
                                   " instead of waiting " + DelayTicks + " ticks in the world pawn pool " +
                                   "(world pawns do not count for GameEnder, the game would end first)");
                    try
                    {
                        Messages.Message(readyNow.Count + " 人从对面跑回来了，已经在你地块 " + tile +
                                         " 的远行队里（本来要两天后才落地的，但你这局一个人都不剩了，"
                                         + "再等就会被判全灭）。",
                                         MessageTypeDefOf.PositiveEvent, false);
                    }
                    catch
                    {
                    }
                }
                RimLog.Message(Prefix + " escaped accepted label=" + label + " pawns=" + accepted +
                               " from=" + senderFactionId + " directCaravan=" + nobodyHome +
                               " reason=" + (reason ?? ""));
                // 收下才回执。没回执对面会重发；重发过来会被上面的 label 去重挡住，不会再生成一个人。
                // 去重表的登记放在**成功之后**（上面那堆失败路径一条都不许把它标成见过，否则对面重发
                // 会拿到一条 duplicate 的 ok 回执，然后把自己那份删掉 —— 而这边一个人都没收下）。
                if (accepted > 0)
                {
                    if (EscapedSeen.Count > 128)
                    {
                        EscapedSeen.Clear();
                    }
                    EscapedSeen[key] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    DeliveryAck.SendAck(label, Kind, true, "", senderFactionId);
                }
                else
                {
                    RimLog.Error(Prefix + " escaped: nothing was accepted from label=" + label +
                                 " — NOT acked, so the sender keeps its local copy instead of destroying it");
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " escaped accept failed label=" + label + ": " + e);
            }
        }

        private static readonly Dictionary<string, long> EscapedSeen = new Dictionary<string, long>();

        /// <summary>按 id 在世界层找活着的人（存的是 id 不是引用，所以每次现找）。</summary>
        private static Pawn FindWorldPawn(int id)
        {
            try
            {
                List<Pawn> all = Find.WorldPawns != null ? Find.WorldPawns.AllPawnsAlive : null;
                if (all == null)
                {
                    return null;
                }
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i] != null && all[i].thingIDNumber == id)
                    {
                        return all[i];
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        // ---------------- 到点生成 ----------------

        /// <summary>到点生成失败过几次（按 id）。不写进存档：换局重来一遍就是了，别为一个重试计数改存档格式。</summary>
        private static readonly Dictionary<int, int> SpawnTries = new Dictionary<int, int>();

        /// <summary>最多试这么多次（每 tick 一次，原版一秒 60 tick）。</summary>
        private const int MaxSpawnTries = 36000;

        /// <summary>
        /// 组件到点时调这里，不要直接调 SpawnNow。
        /// 返回 true = 这条登记可以删了（落地成功，或者重试用光认了）；
        /// 返回 false = 现在落不了地，登记必须留着下一 tick 再试。
        ///
        /// 为什么要有这一层：原来的 GameComponentTick 不看结果、调完就 RemoveAt，
        /// 「keep waiting」的那条分支等于把这个人从队列里删掉 —— 他永远挂在本端世界层，
        /// 世界地图上没有远行队、地图上也没有人，玩家看到的就是"人没了"。
        /// </summary>
        internal static bool TrySpawnWithRetry(int pawnId, int fromFactionId, string reason)
        {
            if (SpawnNow(pawnId, fromFactionId, reason))
            {
                SpawnTries.Remove(pawnId);
                return true;
            }
            int tries;
            SpawnTries.TryGetValue(pawnId, out tries);
            tries++;
            SpawnTries[pawnId] = tries;
            if (tries < MaxSpawnTries)
            {
                return false;
            }
            RimLog.Error(Prefix + " escaped spawn: id=" + pawnId + " still cannot land after " + tries +
                         " tries; keeping the pawn in this end's world pawns " +
                         "(it is NOT destroyed, but it is not on the map either)");
            try
            {
                Messages.Message("有人从对面跑回来了，但一直没能落到你的地图上（没有可用的空地）。"
                                 + "人没被删，还挂在本端世界层；请看日志 [PeaceOrWar] escaped spawn。",
                                 MessageTypeDefOf.NegativeEvent, false);
            }
            catch
            {
            }
            SpawnTries.Remove(pawnId);
            return true;
        }

        /// <summary>
        /// 组件到点时调。在本地殖民地图边缘找一块能站人的空地放他下去。
        /// 返回 true = 这件事处理完了（成功落地，或者他确实已经不在世界层了，没什么可做）；
        /// 返回 false = 现在落不了地（本端暂时没有自己的殖民地图 / 边缘没有能站的空格），
        /// **必须留着重试** —— 原来的调用方不看返回值、调完就 RemoveAt，于是「keep waiting」的人
        /// 再也不会被处理：他就永远挂在本端世界层，那边世界地图上什么也没有，等于消失。
        /// </summary>
        internal static bool SpawnNow(int pawnId, int fromFactionId, string reason)
        {
            Pawn pawn = null;
            try
            {
                pawn = FindWorldPawn(pawnId);
                if (pawn == null)
                {
                    RimLog.Warning(Prefix + " escaped spawn: pawn id=" + pawnId + " is gone from the world layer, keep waiting");
                    return false;
                }
                Map map = MapTransfer.CurrentColony();
                if (map == null || MapMirror.IsMirror(map))
                {
                    RimLog.Warning(Prefix + " escaped spawn: no colony map of mine (id=" + pawnId + "), keep waiting");
                    return false;
                }
                // 用户口径（2026-12-03）：「不是随机落地图边缘而是有空地的，原版的，不能直接落到山里面」。
                // 所以不用 RandomEdgeCell —— 那个只保证是边缘格，可以是山。
                IntVec3 cell;
                if (!CellFinder.TryFindRandomEdgeCellWith(
                        c => c.Standable(map) && !c.Fogged(map) && c.GetFirstPawn(map) == null,
                        map, CellFinder.EdgeRoadChance_Ignore, out cell))
                {
                    RimLog.Warning(Prefix + " escaped spawn: no standable edge cell right now id=" + pawnId +
                                   ", keep waiting");
                    return false;
                }
                Faction mineFaction = Faction.OfPlayerSilentFail;
                if (mineFaction != null && pawn.Faction != mineFaction)
                {
                    pawn.SetFaction(mineFaction);
                }
                if (Find.WorldPawns.Contains(pawn))
                {
                    Find.WorldPawns.RemovePawn(pawn);
                }
                GenSpawn.Spawn(pawn, cell, map);
                try
                {
                    if (pawn.jobs != null)
                    {
                        pawn.jobs.StopAll();
                    }
                    if (pawn.pather != null)
                    {
                        pawn.pather.StopDead();
                    }
                }
                catch
                {
                }
                string who = pawn.LabelShort ?? "?";
                RimLog.Message(Prefix + " escaped spawn ok id=" + pawn.thingIDNumber + " who=" + who +
                               " cell=" + cell + " map=" + map.Index + " from=" + fromFactionId +
                               " reason=" + (reason ?? ""));
                try
                {
                    Find.LetterStack.ReceiveLetter(
                        "有人跑回来了",
                        who + " 从对面那边跑了出来，回到你的地盘边缘。\n\n" +
                        "他是在你的部队进入别人殖民地之后被俘的，身上的装备在被抓时就丢在那边了。",
                        LetterDefOf.PositiveEvent, pawn);
                }
                catch (Exception le)
                {
                    RimLog.Warning(Prefix + " escaped letter failed: " + le.Message);
                }
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " escaped spawn failed id=" + pawnId + ": " + e);
                return false;
            }
        }
    }

    /// <summary>
    /// 跑回来的人在等两天。pawn 本体挂在 WorldPawns 里（存档自带），这里只存 id + 到期 tick。
    /// GameComponent 由 Game.FillComponents（Verse\Game.cs:472-489）自动实例化，不需要手工注册。
    /// </summary>
    public class GameComponent_Escaped : GameComponent
    {
        internal static GameComponent_Escaped Instance;

        private List<EscapedPending> pending = new List<EscapedPending>();

        public class EscapedPending : IExposable
        {
            public int PawnId;
            public int DueTick;
            public int FromFactionId;
            public string Reason;

            public void ExposeData()
            {
                Scribe_Values.Look(ref PawnId, "pawnId", 0);
                Scribe_Values.Look(ref DueTick, "dueTick", 0);
                Scribe_Values.Look(ref FromFactionId, "fromFactionId", 0);
                Scribe_Values.Look(ref Reason, "reason");
            }
        }

        public GameComponent_Escaped(Game game)
        {
            Instance = this;
        }

        public override void ExposeData()
        {
            Scribe_Collections.Look(ref pending, "peaceorwarEscapedPending", LookMode.Deep);
            if (pending == null)
            {
                pending = new List<EscapedPending>();
            }
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                Instance = this;
            }
        }

        internal void Add(int pawnId, int fromFactionId, string reason)
        {
            if (pending == null)
            {
                pending = new List<EscapedPending>();
            }
            pending.Add(new EscapedPending
            {
                PawnId = pawnId,
                DueTick = (Find.TickManager != null ? Find.TickManager.TicksGame : 0) + EscapeReturn.DelayTicks,
                FromFactionId = fromFactionId,
                Reason = reason,
            });
        }

        public override void GameComponentTick()
        {
            if (pending == null || pending.Count == 0 || Find.TickManager == null)
            {
                return;
            }
            int now = Find.TickManager.TicksGame;
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                EscapedPending e = pending[i];
                if (e == null)
                {
                    pending.RemoveAt(i);
                    continue;
                }
                if (now < e.DueTick)
                {
                    continue;
                }
                // 落地成功才把这条登记删掉。落不了地（本端暂时没有殖民地图 / 边缘没有空格）
                // 就一直留着重试 —— 删了就再也不会有人管这个人了。
                if (!EscapeReturn.TrySpawnWithRetry(e.PawnId, e.FromFactionId, e.Reason))
                {
                    continue;
                }
                pending.RemoveAt(i);
            }
        }
    }
}
