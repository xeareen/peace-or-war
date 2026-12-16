using System;
using System.Collections.Generic;
using System.Text;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 回程记账：图主端把"回家 / 撤退"命令发下去之后，在这里记下该走的那几个人，
    /// 谁真的走出去了（Pawn.ExitMap -> WorldPawns.PassToWorld，已经挂着钩子），
    /// 等全走完或超时，就把走出去的人打包发回他们的派系主人，**然后清掉图主端自己那份副本**。
    ///
    /// 用户口径（2026-12-03）：回去的人在**进入时的那个地块**上变成一支属于自己的远行队，
    /// 带装备、带健康状态，可以让主人继续指挥。
    ///
    /// 按 tile 分槽（2026-12-03 补）：以前只有一份 _pending，两个地块同时撤退时后一个会覆盖前一个，
    /// 前一批人就永远发不回去。
    ///
    /// 2026-12-08 修（用户：「点回家，人撤离地图之后不再回到远行队，直接消失了，游戏直接结束了」）：
    /// 实测 22:20:56 armed → 22:21:56 到点 settle left=0/3 → 22:22:09/22:22:17 人才走到边缘。
    /// 也就是**到点的时候人还在路上**，而原来的 Tick 到点就把这一批扔了（Finish 里 leaving=0 直接 return，
    /// Pendings 早已 Remove），于是"这批人是我按回家按钮叫回去的"这个事实消失；
    /// 人随后出图被 EscapeReturn 当成越狱者**一个个**发回，收件端那条路是
    /// 「挂世界层 + 120000 tick 之后才在殖民地图边缘生成」（EscapeReturn.AcceptEscapedPawn），
    /// 不是远行队。原版 GameEnder.CheckOrUpdateGameOver（Assembly-CSharp GameEnder.cs）只认
    /// 地图上的 FreeColonistsSpawnedOrInPlayerEjectablePodsCount 和 Find.WorldObjects.Caravans，
    /// **不认 Find.WorldPawns** —— 所以 400 tick 后就是 GameOverEveryoneDead。
    ///
    /// 现在的规矩（三条，缺一条都会重新丢人）：
    ///   1. 到点不等于走完：只要还有人活着并在这张图上（还在走），就顺延，最多顺延 MaxExtensions 轮。
    ///   2. 判"走没走出去"不再只靠 PassToWorld 钩子：每帧自己看一眼（不在任何图上 + 已进世界层或远行队），
    ///      这样 Pawn.ExitMap 里"加入本地远行队"那条提前 return 的支路也能被记到。
    ///   3. 结算之后人号还留在 ClaimedHome 名册上：这批人将来真走出去时，EscapeReturn 不会把他们
    ///      塞进"两天后才回来"那条路，而是交给 ArmLeft 补一批 Kind="return" 的单人回程 —— 对面收到的是远行队。
    /// </summary>
    internal static class TroopReturn
    {
        private const string Prefix = "[PeaceOrWar]";
        private const long WaitMs = 60000L;

        /// <summary>到点还没走完时最多顺延几轮（每轮 WaitMs）。10 轮 = 10 分钟，够走完任何一个原版地图。</summary>
        private const int MaxExtensions = 10;

        /// <summary>ClaimedHome 的上限。超了整体清掉（只影响"要不要拦 EscapeReturn"，不影响已发出去的人）。</summary>
        private const int MaxClaimed = 512;

        private sealed class Pending
        {
            public int Tile;
            public int FactionId;
            public string Kind;
            public readonly Dictionary<int, Pawn> Expected = new Dictionary<int, Pawn>();
            public readonly HashSet<int> Left = new HashSet<int>();
            public long DeadlineMs;

            /// <summary>已经顺延过几轮（见 MaxExtensions）。</summary>
            public int Extensions;
        }

        private static readonly Dictionary<int, Pending> Pendings = new Dictionary<int, Pending>();

        /// <summary>
        /// 按过"回家 / 撤退"的人号 —— 结算之后**故意不清**（只清 Reset 掉的换局）。
        /// id -> 当时的 kind（"home" / "retreat"），ArmLeft 补单人回程时要把这个 kind 还原回去。
        ///
        /// 为什么必须留着：一批人结算掉（或者干脆一个人都没走出去）之后，他们仍然可能自己走到边缘出图。
        /// 那时候 EscapeReturn 是唯一看见他们的人，它必须知道"这几个人是按回家按钮叫回去的"，
        /// 才能走 Kind="return"（对面建远行队）而不是 Kind="escaped"（对面挂世界层等两天）。
        /// </summary>
        private static readonly Dictionary<int, string> ClaimedHome = new Dictionary<int, string>();

        /// <summary>
        /// PassToWorld 里发现"按过回家按钮、但账上已经没有他那一批了"的人排在这里。
        /// 不能在钩子里就打包 —— 那时候 vanilla 正处在 ExitMap 中间，Spawned 还是 true、状态只写了一半。
        /// 下一帧由 Tick 补成一批 Kind="return" 的单人回程。
        /// </summary>
        private sealed class Deferred
        {
            public int Id;
            public Pawn Pawn;
            public int Tile;
            public int FactionId;
            public string Kind;
            public int Waits;
        }

        private static readonly List<Deferred> DeferredArm = new List<Deferred>();

        /// <summary>
        /// 换局 / 断线时的清账入口（由 Session.Shutdown 调）。
        /// 不修会怎样：这份册子是静态的，会话关掉以后照样挂着。下一局同一地块再 Expect 进来时，
        /// 会先走"覆盖前先结算旧的一批"，把**上一局的人**按上一局的 faction/tile 发回给对面；
        /// 而 Tick 每帧还在按旧 deadline 结算，跨局发出去的人对面认不出来。
        /// 原有语义不变：60 秒超时、全走完即结算、"同一地块再来一次先结算旧的一批"这些规则
        /// 全部留在 Expect / Finish 里，这里只是多一个能被 Shutdown 调用的清表入口。
        /// ClaimedHome 一起清：它按 thingIDNumber 认人，那是每局重新分配的号（和 EscapeReturn.Reset 同一个理由）。
        /// </summary>
        internal static void Reset()
        {
            try
            {
                int dropped = Pendings.Count;
                int claimed = ClaimedHome.Count;
                int deferred = DeferredArm.Count;
                Pendings.Clear();
                ClaimedHome.Clear();
                DeferredArm.Clear();
                if (dropped > 0 || claimed > 0 || deferred > 0)
                {
                    RimLog.Message(Prefix + " troop return: reset, dropped " + dropped + " pending tile(s), " +
                                   claimed + " home claim(s), " + deferred + " deferred re-send(s)");
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop return reset failed: " + e.Message);
            }
        }

        /// <summary>图主端在派完"回家/撤退"之后调用。同一地块再来一次时，先把旧的结算掉。</summary>
        internal static void Expect(int tile, int factionId, string kind, List<Pawn> pawns)
        {
            try
            {
                if (tile < 0 || factionId == 0 || pawns == null || pawns.Count == 0)
                {
                    return;
                }
                Pending old;
                if (Pendings.TryGetValue(tile, out old))
                {
                    // 覆盖前先结算：不结算的话前一批人从此消失，永远不会被发回去。
                    Pendings.Remove(tile);
                    RimLog.Warning(Prefix + " troop return: tile=" + tile + " armed again before settling, settling the old batch first");
                    try
                    {
                        Settle(old, "re-armed", false);
                    }
                    catch (Exception e)
                    {
                        RimLog.Error(Prefix + " troop return: settling the old batch failed: " + e);
                    }
                }
                Pending p = new Pending
                {
                    Tile = tile,
                    FactionId = factionId,
                    Kind = kind ?? "",
                    DeadlineMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + WaitMs,
                };
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn pawn = pawns[i];
                    if (pawn == null || pawn.Destroyed)
                    {
                        continue;
                    }
                    p.Expected[pawn.thingIDNumber] = pawn;
                    Remember(pawn.thingIDNumber, p.Kind);
                }
                if (p.Expected.Count == 0)
                {
                    return;
                }
                Pendings[tile] = p;
                RimLog.Message(Prefix + " troop return armed tile=" + tile + " kind=" + kind +
                               " faction=" + factionId + " waiting=" + p.Expected.Count);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop return arm failed: " + e.Message);
            }
        }

        /// <summary>
        /// 这个人是不是正被"回家 / 撤退"这条链记着。EscapeReturn 用它来避开发两份。
        /// 结算过但人还没被发出去的也算法 —— 见 ClaimedHome 的注释。
        /// </summary>
        internal static bool IsExpecting(Pawn pawn)
        {
            try
            {
                if (pawn == null)
                {
                    return false;
                }
                int id = pawn.thingIDNumber;
                if (ClaimedHome.ContainsKey(id))
                {
                    return true;
                }
                return InLiveBatch(id);
            }
            catch
            {
            }
            return false;
        }

        private static bool InLiveBatch(int id)
        {
            foreach (KeyValuePair<int, Pending> pair in Pendings)
            {
                if (pair.Value.Expected.ContainsKey(id))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 由 OwnerDiag 的 PassToWorld 钩子调用：这个人真的离开地图了。
        /// 这里只记账，不碰 pawn（vanilla 还在 ExitMap 中间）。
        /// </summary>
        internal static void OnPawnLeft(Pawn pawn)
        {
            try
            {
                if (pawn == null || Pendings.Count == 0)
                {
                    return;
                }
                int id = pawn.thingIDNumber;
                foreach (KeyValuePair<int, Pending> pair in Pendings)
                {
                    if (pair.Value.Expected.ContainsKey(id))
                    {
                        pair.Value.Left.Add(id);
                    }
                }
            }
            catch
            {
            }
        }

        /// <summary>
        /// EscapeReturn 在 PassToWorld 里发现这个人在回家名册上、但活着的账里已经没有他时调这里。
        ///
        /// 干什么：把"这个人已经走出去了"补成一批单人的 Kind="return" 回程，下一帧由 Tick 走
        /// SendReturningTroops 发出去 —— 收件端走的是 MapTransfer.AcceptReturningTroops，会真的建一支远行队。
        ///
        /// 为什么不在钩子里直接发：那时 Pawn 还处于 ExitMap 中途（Spawned 仍是 true、guest/派系只写了一半），
        /// SavePawnsToFile 会存出一份半截状态的片段。排到下一帧，等 vanilla 走完再说。
        /// </summary>
        internal static void ArmLeft(Pawn pawn, int tile, int factionId)
        {
            try
            {
                if (pawn == null || pawn.Destroyed || pawn.Dead || tile < 0 || factionId == 0)
                {
                    return;
                }
                int id = pawn.thingIDNumber;
                if (InLiveBatch(id))
                {
                    // 活着的那一批自己会看到 Left（OnPawnLeft 已经先跑过了），别发两份。
                    return;
                }
                string kind;
                if (!ClaimedHome.TryGetValue(id, out kind))
                {
                    // 不是按按钮回家的，不归这里管。
                    return;
                }
                for (int i = 0; i < DeferredArm.Count; i++)
                {
                    if (DeferredArm[i].Id == id)
                    {
                        return;
                    }
                }
                DeferredArm.Add(new Deferred
                {
                    Id = id,
                    Pawn = pawn,
                    Tile = tile,
                    FactionId = factionId,
                    Kind = kind,
                });
                RimLog.Message(Prefix + " troop return: id=" + id + " who=" + (pawn.LabelShort ?? "?") +
                               " left after its batch was settled, queued to go back as a return package " +
                               "(tile=" + tile + " faction=" + factionId + " kind=" + kind + ")");
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop return arm-left failed: " + e.Message);
            }
        }

        /// <summary>每帧从 Patch_RootPlayUpdate 调。</summary>
        internal static void Tick()
        {
            try
            {
                DrainDeferred();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " troop return deferred arm failed: " + e);
            }
            if (Pendings.Count == 0)
            {
                return;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            List<int> done = null;
            foreach (KeyValuePair<int, Pending> pair in Pendings)
            {
                Pending p = pair.Value;
                RefreshLeft(p);
                if (p.Expected.Count > 0 && p.Left.Count >= p.Expected.Count)
                {
                    if (done == null)
                    {
                        done = new List<int>();
                    }
                    done.Add(pair.Key);
                    continue;
                }
                if (now < p.DeadlineMs)
                {
                    continue;
                }
                // 到点了。人还在图上走着的话不算超时 —— 60 秒墙钟走不完一张图是常态
                // （TroopCommand 给的是 locomotionUrgency=Walk 的 Goto，游戏一暂停墙钟照走）。
                if (p.Left.Count == 0)
                {
                    int walking = CountStillOnMap(p);
                    if (walking > 0 && p.Extensions < MaxExtensions)
                    {
                        p.Extensions++;
                        p.DeadlineMs = now + WaitMs;
                        RimLog.Message(Prefix + " troop return: deadline extended tile=" + p.Tile +
                                       " kind=" + p.Kind + " round=" + p.Extensions + "/" + MaxExtensions +
                                       " still walking=" + walking + "/" + p.Expected.Count +
                                       " (leaving only when they are actually off the map)");
                        continue;
                    }
                }
                if (done == null)
                {
                    done = new List<int>();
                }
                done.Add(pair.Key);
            }
            if (done == null)
            {
                return;
            }
            for (int i = 0; i < done.Count; i++)
            {
                Pending p;
                if (!Pendings.TryGetValue(done[i], out p))
                {
                    continue;
                }
                Pendings.Remove(done[i]);
                try
                {
                    Settle(p, "batch closed", true);
                }
                catch (Exception e)
                {
                    RimLog.Error(Prefix + " troop return finish failed tile=" + done[i] + ": " + e);
                }
            }
        }

        /// <summary>
        /// 每帧自己看一眼"谁真的离开地图了"，不再只赌 PassToWorld 钩子。
        /// 必须补这个的原因：Pawn.ExitMap（Assembly-CSharp Verse.Pawn.cs:2513）开头有一段
        /// `if (allowedToJoinOrCreateCaravan && CanExitMapAndJoinOrCreateCaravanNow(this)) { ExitMapAndJoinOrCreateCaravan(); return; }`
        /// —— 走去加入本地远行队的人和"被 PassToWorld 送进世界层"的人不一样，钩子不会响，
        /// 原来那一批就会永远停在 left=0。
        /// </summary>
        private static void RefreshLeft(Pending p)
        {
            foreach (KeyValuePair<int, Pawn> pair in p.Expected)
            {
                if (p.Left.Contains(pair.Key))
                {
                    continue;
                }
                Pawn pawn = pair.Value;
                if (pawn == null || pawn.Destroyed || pawn.Dead)
                {
                    continue;
                }
                if (pawn.SpawnedOrAnyParentSpawned)
                {
                    continue;
                }
                bool inWorld = false;
                try
                {
                    inWorld = pawn.IsCaravanMember() ||
                              (Find.WorldPawns != null && Find.WorldPawns.Contains(pawn));
                }
                catch
                {
                }
                if (inWorld)
                {
                    p.Left.Add(pair.Key);
                }
            }
        }

        /// <summary>这批人里还有几个活着并且仍在这张图上（含被容器/小人带在图上）。</summary>
        private static int CountStillOnMap(Pending p)
        {
            int n = 0;
            foreach (KeyValuePair<int, Pawn> pair in p.Expected)
            {
                Pawn pawn = pair.Value;
                if (pawn == null || pawn.Destroyed || pawn.Dead)
                {
                    continue;
                }
                if (pawn.SpawnedOrAnyParentSpawned)
                {
                    n++;
                }
            }
            return n;
        }

        private static void Remember(int id, string kind)
        {
            if (ClaimedHome.Count > MaxClaimed)
            {
                RimLog.Message(Prefix + " troop return: home claim list hit " + MaxClaimed +
                               ", clearing it (already sent batches are unaffected)");
                ClaimedHome.Clear();
            }
            ClaimedHome[id] = string.IsNullOrEmpty(kind) ? "home" : kind;
        }

        /// <summary>把 PassToWorld 里排下的单人回程变成一批真的 Kind="return" 发出去。</summary>
        private static void DrainDeferred()
        {
            if (DeferredArm.Count == 0)
            {
                return;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int i = DeferredArm.Count - 1; i >= 0; i--)
            {
                Deferred d = DeferredArm[i];
                Pawn pawn = d.Pawn;
                if (pawn == null || pawn.Destroyed || pawn.Dead)
                {
                    DeferredArm.RemoveAt(i);
                    RimLog.Warning(Prefix + " troop return: deferred re-send id=" + d.Id +
                                   " is gone/dead before it could be packed, nothing was destroyed");
                    continue;
                }
                if (pawn.SpawnedOrAnyParentSpawned || pawn.IsCaravanMember())
                {
                    // vanilla 的 ExitMap 还没走完 / 他自己又进了一支远行队（那就已经在世界地图上了）。
                    d.Waits++;
                    if (d.Waits > 600)
                    {
                        DeferredArm.RemoveAt(i);
                        RimLog.Error(Prefix + " troop return: deferred re-send id=" + d.Id + " who=" +
                                     (pawn.LabelShort ?? "?") + " stayed on a map for too long (10s), giving up " +
                                     "this attempt; the pawn itself was NOT destroyed");
                    }
                    continue;
                }
                DeferredArm.RemoveAt(i);
                Pending p;
                if (!Pendings.TryGetValue(d.Tile, out p) || p.FactionId != d.FactionId)
                {
                    if (p != null)
                    {
                        Pendings.Remove(d.Tile);
                        RimLog.Warning(Prefix + " troop return: tile=" + d.Tile +
                                       " had another batch, settling it before the single re-send");
                        try
                        {
                            Settle(p, "replaced by a single returner", false);
                        }
                        catch (Exception e)
                        {
                            RimLog.Error(Prefix + " troop return: settling the replaced batch failed: " + e);
                        }
                    }
                    p = new Pending
                    {
                        Tile = d.Tile,
                        FactionId = d.FactionId,
                        Kind = d.Kind,
                        DeadlineMs = now,
                    };
                    Pendings[d.Tile] = p;
                }
                p.Expected[d.Id] = pawn;
                p.Left.Add(d.Id);
                RimLog.Message(Prefix + " troop return: re-send armed tile=" + p.Tile + " kind=" + p.Kind +
                               " faction=" + p.FactionId + " who=" + (pawn.LabelShort ?? "?") +
                               " (this one left the map after its original batch was settled)");
            }
        }

        private static void Settle(Pending p, string why, bool announce)
        {
            RefreshLeft(p);
            List<Pawn> leaving = new List<Pawn>();
            StringBuilder missing = new StringBuilder();
            foreach (KeyValuePair<int, Pawn> pair in p.Expected)
            {
                Pawn pawn = pair.Value;
                if (p.Left.Contains(pair.Key) && pawn != null && !pawn.Destroyed)
                {
                    leaving.Add(pawn);
                }
                else
                {
                    if (missing.Length > 0)
                    {
                        missing.Append(',');
                    }
                    missing.Append(pawn != null ? (pawn.LabelShort ?? ("#" + pair.Key)) : ("#" + pair.Key));
                }
            }
            string reason = p.Kind + (missing.Length > 0 ? ";missing=" + missing : "");
            RimLog.Message(Prefix + " troop return settle tile=" + p.Tile + " kind=" + p.Kind +
                           " left=" + leaving.Count + "/" + p.Expected.Count +
                           " missing=" + (missing.Length == 0 ? "none" : missing.ToString()) +
                           " why=" + why);
            if (leaving.Count == 0)
            {
                // 一个人都没走出去：不发包、不销毁。
                // 名字留在 ClaimedHome 上 —— 他们以后真走出去时，EscapeReturn 会转给 ArmLeft 补发，
                // 而不是把人塞进"两天后才回来"那条路（那条路等于 400 tick 后全灭判定成立）。
                int walking = CountStillOnMap(p);
                if (walking > 0)
                {
                    RimLog.Warning(Prefix + " troop return: nobody left the map tile=" + p.Tile +
                                   " kind=" + p.Kind + " still on the map=" + walking +
                                   " — keeping them on the home list so a later exit still goes back as a caravan");
                    if (announce)
                    {
                        try
                        {
                            Messages.Message(walking + " 人还没走出地图（" + p.Kind + "，地块 " + p.Tile +
                                             "）。他们没有消失，也没有被删；走出地图时会自动回到你的远行队。",
                                             MessageTypeDefOf.NeutralEvent, false);
                        }
                        catch
                        {
                        }
                    }
                }
                else
                {
                    RimLog.Error(Prefix + " troop return: nobody left the map AND nobody is still on it tile=" +
                                 p.Tile + " kind=" + p.Kind + " missing=" +
                                 (missing.Length == 0 ? "none" : missing.ToString()) +
                                 " — nothing was destroyed here, see EscapeReturn for where they went");
                    if (announce)
                    {
                        try
                        {
                            Messages.Message("有 " + p.Expected.Count + " 人没能确认已经回到你的远行队（地块 " + p.Tile +
                                             "）。他们没有被删除；请检查日志 [PeaceOrWar] troop return。",
                                             MessageTypeDefOf.NegativeEvent, false);
                        }
                        catch
                        {
                        }
                    }
                }
                return;
            }
            string label;
            string path;
            string refs;
            bool sent = MapTransfer.SendReturningTroops(p.Tile, p.FactionId, reason, leaving,
                                                        out label, out path, out refs);
            if (!sent)
            {
                // 发不出去就把人留在本地，别销毁 —— 人还在总比凭空消失好。
                // 名字继续留在 ClaimedHome 上，防止以后从别的路径再被当成越狱者发一遍。
                RimLog.Error(Prefix + " troop return: send failed, keeping the local copies alive tile=" + p.Tile +
                             " pawns=" + leaving.Count);
                try
                {
                    Messages.Message("有 " + leaving.Count + " 人想回家但回程包没能发出去，人先留在这边，没销毁。",
                                     MessageTypeDefOf.NegativeEvent, false);
                }
                catch
                {
                }
                return;
            }
            // 发出去先别删：等对面回执（DeliveryAck）。丢包会按同一个 label 退避重发，
            // 只有回执回来了才执行 DropReturnedCopies。重试用光还没回执 → 保留本地那份。
            DeliveryAck.Wait(label, "return", p.FactionId, p.Tile, reason, leaving, path, refs, "");
            // 已经交出去了：从回家名册上摘掉。再留着的话，万一以后这些副本从别的路径又出一次图，
            // 会被当成"还要发一次"重复发一份。
            for (int i = 0; i < leaving.Count; i++)
            {
                if (leaving[i] != null)
                {
                    ClaimedHome.Remove(leaving[i].thingIDNumber);
                }
            }
        }
    }
}
