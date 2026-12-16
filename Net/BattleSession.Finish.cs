using System;
using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    internal static partial class BattleSession
    {
        // ================= 防守方（图主）：结算与清理 =================
        //
        // 2026-12-11 改判之后，**结算是图主自己的事**（B′1）：它就在自己的真图上打的，胜负也由它算。
        // 旧实现里"服务端算差异清单 + 回写到副本再合并回真图"这一整套已经删掉：
        //   · 现在没有副本，损失本来就在这张真图上；
        //   · 战报（BattleReport）只剩"给玩家看的一份摘要"这一个用途，不再是回写指令，
        //     所以 BattleReports.Apply（差异回写）也删了。

        private static void Finish(Battle b, string outcome, string summary)
        {
            if (b == null)
            {
                return;
            }
            if (b.Phase == Phase.Ended || b.Phase == Phase.Aborted)
            {
                return;
            }
            if (!IsDefenderHere(b))
            {
                // 只有图主能结算（B′1）。别的端走到这里说明是调用方写错了，记一行、什么都不动。
                RimLog.Warning(Prefix + " battle: Finish called on a non-defender end id=" + b.Id +
                               " outcome=" + outcome + " - ignored (胜负归地图拥有者算)");
                return;
            }
            b.Phase = Phase.Settling;
            b.Outcome = outcome ?? "";
            RimLog.Message(Prefix + " battle settling id=" + b.Id + " outcome=" + b.Outcome + " summary=" + summary);
            BattleReport report = null;
            try
            {
                report = BuildReport(b, outcome, summary);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: report build failed: " + e);
            }
            if (report != null)
            {
                BattleReports.Save(report);
                // 「计算完毕」这一下。文案/时机还没定（见回执的问题清单），现在走既有的那一份：
                // 一封信（Describe()）+ 一行屏幕消息。**没有**任何回写 —— 损失已经在这张图上了。
                BattleReports.Show(report, true);
            }
            b.Phase = Phase.Ended;
            // 主机自己就是防守方时，107 不会回环到本机，所以删快照这一步得本机做掉（B′4）。
            if (Session.IsServer)
            {
                HostCheckpointOnEnd(b.Id, b.Defender, true);
            }
            // 先发 107（主机收到就删检查点），再把人送回去：反了会出现"账已经结了但人还在别人图上"。
            SendToFaction(b.Attacker, BattleNet.IdEnded, new BattleEndedMsg
            {
                BattleId = b.Id,
                TileId = b.Tile,
                Outcome = b.Outcome,
                Summary = summary ?? "",
            });
            SendPhase(b, "ended", b.Outcome);
            CloseViewForAttacker(b);
            // 攻方还活着的人回他自己那边去（老流程照旧：他们在这一格上变回一支远行队）。
            SendAttackersHome(b, "battle #" + b.Id + " over");
        }

        /// <summary>
        /// 一份**给人看的**战报：拿"开打那一刻自己真图上的基线"和"现在还剩什么"比。
        /// 三类东西和用户定的损失一一对应：人死了 / 人伤了 / 建筑没了 + 物资少了。
        ///
        /// 注意：这张图就是打的那张图，所以这些差异**已经在图上了**。战报现在是摘要，
        /// 不是回写指令 —— 服务端副本那套"副本 → 真图逐条合并"（BattleReports.Apply）已删除。
        /// </summary>
        private static BattleReport BuildReport(Battle b, string outcome, string summary)
        {
            BattleReport report = new BattleReport
            {
                BattleId = b.Id,
                Tile = b.Tile,
                AttackerFactionId = b.Attacker,
                DefenderFactionId = b.Defender,
                AttackerName = b.AttackerName,
                DefenderName = b.DefenderName,
                StartedUtcMs = b.StartedMs,
                EndedUtcMs = NowMs(),
                Outcome = outcome ?? "",
                Summary = summary ?? "",
                AttackerDeployed = b.DeployedAttackerPawns,
                DefenderDeployed = b.BasePawns == null ? 0 : b.BasePawns.Count,
                // O2 作废之后这一项恒为 false（字段留着不动格式：BattleReports.Format 没变）。
                DefenderAiTakeover = false,
            };
            Map own = b.OwnMap;
            if (!MapAlive(own))
            {
                report.AttackerSurvived = 0;
                report.DefenderSurvived = 0;
                return report;
            }
            Dictionary<int, int> liveItems = new Dictionary<int, int>();
            HashSet<int> liveIds = new HashSet<int>();
            List<Thing> things = own.listerThings.AllThings;
            for (int i = 0; i < things.Count; i++)
            {
                Thing t = things[i];
                if (t == null || t.Destroyed || t.def == null)
                {
                    continue;
                }
                liveIds.Add(t.thingIDNumber);
                if (t.def.category == ThingCategory.Item && t.stackCount > 0)
                {
                    liveItems[t.thingIDNumber] = t.stackCount;
                }
            }
            int alive = 0;
            if (b.BasePawns != null)
            {
                foreach (KeyValuePair<int, string> kv in b.BasePawns)
                {
                    Pawn pawn = FindPawnOn(own, kv.Key);
                    if (pawn == null || pawn.Dead)
                    {
                        report.DefenderDeaths.Add(new BattlePawnLoss { PawnId = kv.Key, Name = kv.Value ?? "" });
                        continue;
                    }
                    alive++;
                    List<BattleHediffWire> wire = CaptureHediffs(pawn);
                    if (wire != null && wire.Count > 0)
                    {
                        report.DefenderInjuries.Add(new BattlePawnInjury
                        {
                            PawnId = kv.Key,
                            Name = kv.Value ?? "",
                            Items = wire,
                        });
                    }
                }
            }
            report.DefenderSurvived = alive;
            if (b.BaseBuildings != null)
            {
                foreach (int id in b.BaseBuildings)
                {
                    if (liveIds.Contains(id))
                    {
                        continue;
                    }
                    report.DefenderLosses.Add(new BattleThingLoss
                    {
                        ThingId = id,
                        Def = "",
                        Kind = "building",
                        Lost = 1,
                    });
                }
            }
            if (b.BaseItems != null)
            {
                foreach (KeyValuePair<int, int> kv in b.BaseItems)
                {
                    int now;
                    liveItems.TryGetValue(kv.Key, out now);
                    if (now >= kv.Value)
                    {
                        continue;
                    }
                    report.DefenderLosses.Add(new BattleThingLoss
                    {
                        ThingId = kv.Key,
                        Def = "",
                        Kind = "item",
                        Lost = kv.Value - now,
                    });
                }
            }
            // 进攻方死了谁（只有名字：他们的人回到进攻方那边是新对象）。
            int attackerNow = CountPawns(own, b.Attacker, false);
            report.AttackerSurvived = Math.Max(0, attackerNow - b.AttackerPawnsBefore);
            List<Pawn> all = own.mapPawns.AllPawns;
            for (int i = 0; i < all.Count; i++)
            {
                Pawn p = all[i];
                if (p == null || p.Faction == null || p.Faction.loadID != b.Attacker)
                {
                    continue;
                }
                if (p.Dead)
                {
                    report.AttackerDeadNames.Add(p.LabelShort ?? ("id" + p.thingIDNumber));
                }
            }
            RimLog.Message(Prefix + " battle report built id=" + b.Id +
                           " defenderDeaths=" + report.DefenderDeaths.Count +
                           " injuries=" + report.DefenderInjuries.Count +
                           " losses=" + report.DefenderLosses.Count +
                           " attackerSurvived=" + report.AttackerSurvived + "/" + report.AttackerDeployed +
                           " defenderSurvived=" + report.DefenderSurvived + "/" + report.DefenderDeployed +
                           " (图主自己的真图上，不做回写)");
            return report;
        }

        /// <summary>
        /// 开打那一刻，把"自己这张真图上有什么"记成基线。只给战报用（不再回写）。
        /// 旧的副本版要减掉 MapMirror 的镜像段偏移；现在这张图就是真图，偏移恒为 0。
        /// </summary>
        private static void SnapshotBaseline(Battle b)
        {
            if (b == null || !MapAlive(b.OwnMap))
            {
                return;
            }
            Map own = b.OwnMap;
            b.BaseBuildings = new HashSet<int>();
            b.BaseItems = new Dictionary<int, int>();
            b.BasePawns = new Dictionary<int, string>();
            try
            {
                List<Thing> things = own.listerThings.AllThings;
                for (int i = 0; i < things.Count; i++)
                {
                    Thing t = things[i];
                    if (t == null || t.Destroyed || t.def == null)
                    {
                        continue;
                    }
                    if (t.def.category == ThingCategory.Building)
                    {
                        b.BaseBuildings.Add(t.thingIDNumber);
                    }
                    else if (t.def.category == ThingCategory.Item && t.stackCount > 0)
                    {
                        b.BaseItems[t.thingIDNumber] = t.stackCount;
                    }
                }
                List<Pawn> pawns = own.mapPawns.AllPawns;
                for (int i = 0; i < pawns.Count; i++)
                {
                    Pawn p = pawns[i];
                    if (p == null || p.Destroyed || p.Faction == null || p.Faction.loadID != b.Defender)
                    {
                        continue;
                    }
                    b.BasePawns[p.thingIDNumber] = p.LabelShort ?? "";
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle baseline snapshot failed: " + e);
            }
        }

        private static List<BattleHediffWire> CaptureHediffs(Pawn pawn)
        {
            List<BattleHediffWire> wire = new List<BattleHediffWire>();
            try
            {
                if (pawn.health == null || pawn.health.hediffSet == null)
                {
                    return wire;
                }
                List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
                for (int i = 0; i < hediffs.Count && wire.Count < 24; i++)
                {
                    Hediff h = hediffs[i];
                    if (h == null || h.def == null)
                    {
                        continue;
                    }
                    if (h is Hediff_MissingPart)
                    {
                        // 缺肢在对面挂不上（AddDirect 会拒），按 HealthSync 的口径不传。
                        continue;
                    }
                    wire.Add(new BattleHediffWire
                    {
                        Def = h.def.defName,
                        Part = h.Part != null && h.Part.def != null ? h.Part.def.defName : "",
                        Sev = h.Severity,
                    });
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: hediff capture failed on " +
                               (pawn == null ? "?" : pawn.LabelShort) + ": " + e.Message);
            }
            return wire;
        }

        /// <summary>
        /// 把落在自己真图上的进攻方的人送回他自己那边（走现成的"回程"管道，Kind="return"）。
        /// 两个调用点、同一个动作：
        ///   · 正常收尾（Finish）：活下来的人回家 —— 老流程；
        ///   · 异常收尾（Abort）：B′5 的「进攻部队立刻弹回它进攻该地块之前那一刻」。
        ///     他们会在进入时的那个地块上变回一支属于自己老板的远行队，带着装备和健康状态。
        ///     这一段不依赖战斗结果、也不依赖快照是否可用（B′9）。
        ///
        /// 送不回去的情况写在这里（都进问题清单）：
        ///   · 已经死掉的人送不回去 —— 这时候"回到开打前"只能靠快照还原，而还原还没有机制；
        ///   · 进攻方不在线：主机那边没有 peer，回程包会被丢掉，人先留在图主的图上。
        /// </summary>
        private static int SendAttackersHome(Battle b, string reason)
        {
            if (b == null || !MapAlive(b.OwnMap))
            {
                return 0;
            }
            Map own = b.OwnMap;
            int dead = 0;
            try
            {
                List<Pawn> survivors = new List<Pawn>();
                List<Pawn> all = own.mapPawns.AllPawns;
                for (int i = 0; i < all.Count; i++)
                {
                    Pawn p = all[i];
                    if (p == null || p.Destroyed)
                    {
                        continue;
                    }
                    if (p.Faction == null || p.Faction.loadID != b.Attacker)
                    {
                        continue;
                    }
                    if (p.Dead)
                    {
                        dead++;
                        continue;
                    }
                    if (!p.Spawned)
                    {
                        continue;
                    }
                    survivors.Add(p);
                }
                if (survivors.Count == 0)
                {
                    RimLog.Message(Prefix + " battle: no attacker pawn left to send home id=" + b.Id +
                                   " dead=" + dead + " reason=" + reason);
                    return 0;
                }
                if (b.Attacker == FactionState.LocalFactionId())
                {
                    // 不该发生（攻方和守方不可能是同一台机器）：只记一行，绝不自作主张销毁人。
                    RimLog.Error(Prefix + " battle: the attacker is this end as well - refusing to move anyone " +
                                   "id=" + b.Id + " tile=" + b.Tile);
                    return 0;
                }
                string label;
                string path;
                string refs;
                bool sent = MapTransfer.SendReturningTroops(b.Tile, b.Attacker, reason, survivors,
                                                            out label, out path, out refs);
                RimLog.Message(Prefix + " battle: sending " + survivors.Count + " attacker pawns home to faction=" +
                               b.Attacker + " sent=" + sent + " label=" + label + " dead=" + dead +
                               " reason=" + reason);
                if (sent)
                {
                    MapTransfer.DropReturnedCopies(survivors);
                    return survivors.Count;
                }
                RimLog.Error(Prefix + " battle: sending the attackers home failed; they stay on the owner's map " +
                               "(nothing destroyed) id=" + b.Id);
                return 0;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: send attackers home failed: " + e);
                return 0;
            }
        }

        /// <summary>
        /// 异常收尾（B′5）。防守方自己调（超时/存不出检查点/自己的图没了），
        /// 或者主机调（防守方掉线/卡住 → HostDefenderGone）。
        ///
        /// 红线和旧实现一样：**失败路径不写战报、不删快照（除非防守方自己说作废）、不销毁任何人**。
        /// </summary>
        private static void Abort(Battle b, string reason)
        {
            if (b == null)
            {
                return;
            }
            if (b.Phase == Phase.Aborted || b.Phase == Phase.Ended)
            {
                return;
            }
            b.Phase = Phase.Aborted;
            b.Outcome = "aborted";
            RimLog.Warning(Prefix + " battle ABORT id=" + b.Id + " tile=" + b.Tile + " reason=" + reason);
            int local = FactionState.LocalFactionId();
            try
            {
                // 只发给对方（自己这边是调用者，不走消息回路，免得同一条 116 转两圈）。
                if (b.Attacker != 0 && b.Attacker != local)
                {
                    SendToFaction(b.Attacker, BattleNet.IdAbort, new BattleAbortMsg
                    {
                        BattleId = b.Id,
                        TileId = b.Tile,
                        Reason = reason ?? "",
                    });
                }
                if (b.Defender != 0 && b.Defender != local)
                {
                    SendToFaction(b.Defender, BattleNet.IdAbort, new BattleAbortMsg
                    {
                        BattleId = b.Id,
                        TileId = b.Tile,
                        Reason = reason ?? "",
                    });
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: abort broadcast failed: " + e.Message);
            }
            // B′9 的收尾顺序：**先弹回进攻部队，再谈还原**，两件事互不等待。
            // 部队弹回不依赖战斗结果、不依赖快照是否可用。
            if (IsDefenderHere(b))
            {
                SendAttackersHome(b, "battle #" + b.Id + " aborted: " + (reason ?? ""));
                CloseViewForAttacker(b);
            }
            // 进攻方（或主机）手里那张镜像图收掉。图主的真图一个字都不动。
            CleanupLocalMirror(b);
            if (IsDefenderHere(b) || IsAttackerHere(b))
            {
                ErrorNote("战斗取消：" + (string.IsNullOrEmpty(reason) ? "原因不明" : reason) +
                          "（你的资产没有被改动）");
            }
            b.OwnMap = null;
            b.Mirror = null;
            MapEnter.SetHandoverWindow(0L);
        }

        // ================= 战报：投放 / 领取（改判后：产它的一端持有，主机只中转） =================
        //
        // 线格式一个字段都没动（B′7），换的只是"谁产生、谁收"：
        //   109 清单    防守方 → 进攻方      （主机按 battleId 找到对面那一方，原样转）
        //   110 索取    进攻方 → 防守方
        //   111 分块    防守方 → 进攻方
        //   112 发完    防守方 → 进攻方
        //   113 回执    进攻方 → 防守方
        //
        // 战报落盘在**产它的那一端**（= 防守方）的 Mods\PeaceOrWar\battle-reports 里。主机硬盘上
        // 以前那份缓存继续按老口径投给上线的玩家（O3 不变），但新战斗的战报不再写到主机上 ——
        // 这一点和"战报永久缓存 / 上线后同步"的口径要不要改，已列进回执的问题清单。

        private static void ReportOfferTick(long now)
        {
            if (now - _lastOfferMs < OfferIntervalMs)
            {
                return;
            }
            _lastOfferMs = now;
            try
            {
                int mine = FactionState.LocalFactionId();
                // 手里有还没送出去的战报的那一端（= 防守方）→ 送给这场战斗的另一方。
                Battle b = _battle;
                if (b != null && b.Id > 0)
                {
                    int other = b.Attacker == mine ? b.Defender : (b.Defender == mine ? b.Attacker : 0);
                    if (other > 0)
                    {
                        OfferTo(other);
                    }
                }
                // 主机：硬盘上留着的战报照旧投给上线的玩家（O3 的老口径没变）。
                if (Session.IsServer && Find.FactionManager != null)
                {
                    List<Faction> all = new List<Faction>(Find.FactionManager.AllFactionsListForReading);
                    for (int i = 0; i < all.Count; i++)
                    {
                        Faction f = all[i];
                        if (f == null || f.def == null || !FactionState.IsPlayerFaction(f))
                        {
                            continue;
                        }
                        int fid = f.loadID;
                        if (fid != mine && !FactionState.IsOnlineLocal(fid))
                        {
                            continue; // 离线的不发，等他上线
                        }
                        OfferTo(fid);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle report offer tick failed: " + e.Message);
            }
        }

        private static void OfferTo(int factionId)
        {
            OfferTo(factionId, false);
        }

        private static void OfferTo(int factionId, bool force)
        {
            if (factionId <= 0)
            {
                return;
            }
            try
            {
                List<BattleReport> pending = BattleReports.PendingFor(factionId);
                if (pending.Count == 0)
                {
                    return;
                }
                long now = NowMs();
                long last;
                if (!force && OfferedMs.TryGetValue(factionId, out last) && now - last < OfferIntervalMs)
                {
                    return;
                }
                OfferedMs[factionId] = now;
                BattleReportOfferMsg msg = new BattleReportOfferMsg
                {
                    Note = "你有 " + pending.Count + " 份还没看的战报。",
                };
                for (int i = 0; i < pending.Count; i++)
                {
                    msg.BattleIds.Add(pending[i].BattleId);
                }
                RimLog.Message(Prefix + " battle report offer to faction=" + factionId +
                               " count=" + pending.Count);
                SendToFaction(factionId, BattleNet.IdReportOffer, msg);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle report offer failed: " + e.Message);
            }
        }

        private static void HandleReportOffer(int senderFaction, BattleReportOfferMsg msg)
        {
            if (msg == null || msg.BattleIds == null || msg.BattleIds.Count == 0)
            {
                return;
            }
            // 主机：这不是给我的（战报在产它的那一端）→ 原样转给这场战斗的另一方。
            if (Session.IsServer && RelayToOtherParty(BattleNet.IdReportOffer, senderFaction, msg.BattleIds[0], msg))
            {
                return;
            }
            int host = ServerFactionId();
            long now = NowMs();
            for (int i = 0; i < msg.BattleIds.Count; i++)
            {
                int id = msg.BattleIds[i];
                long requested;
                if (FetchRequestedMs.TryGetValue(id, out requested) && now - requested < FetchRetryMs)
                {
                    continue;
                }
                FetchRequestedMs[id] = now;
                RimLog.Message(Prefix + " battle report offer recv id=" + id + " (fetching)");
                SendToFaction(host, BattleNet.IdReportFetch, new BattleReportFetchMsg
                {
                    BattleId = id,
                    FactionId = FactionState.LocalFactionId(),
                });
            }
        }

        private static void HandleReportFetch(int senderFaction, BattleReportFetchMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            if (Session.IsServer && RelayToOtherParty(BattleNet.IdReportFetch, senderFaction, msg.BattleId, msg))
            {
                return;
            }
            int target = senderFaction;
            if (target <= 0)
            {
                target = msg.FactionId;
            }
            if (target <= 0)
            {
                RimLog.Warning(Prefix + " battle report fetch: cannot tell who asked for id=" + msg.BattleId);
                return;
            }
            try
            {
                BattleReport report = BattleReports.Get(msg.BattleId);
                if (report == null)
                {
                    // 战报只在产它的那一端（防守方）的硬盘上。拿不到就明说，让对面下一轮清单重来。
                    RimLog.Warning(Prefix + " battle report fetch: no such report on this end id=" + msg.BattleId +
                                   " (asker=" + target + ")");
                    SendToFaction(target, BattleNet.IdReportDone, new BattleReportDoneMsg
                    {
                        BattleId = msg.BattleId,
                        Ok = false,
                        Reason = "这一端没有这份战报。",
                    });
                    return;
                }
                if (report.AttackerFactionId != target && report.DefenderFactionId != target)
                {
                    RimLog.Warning(Prefix + " battle report fetch: faction " + target +
                                   " is not a party to report " + msg.BattleId + " - refused");
                    SendToFaction(target, BattleNet.IdReportDone, new BattleReportDoneMsg
                    {
                        BattleId = msg.BattleId,
                        Ok = false,
                        Reason = "这份战报不是你的。",
                    });
                    return;
                }
                string text = BattleReports.SerializeForWire(report);
                if (string.IsNullOrEmpty(text))
                {
                    return;
                }
                int total = (text.Length + ReportChunkChars - 1) / ReportChunkChars;
                RimLog.Message(Prefix + " battle report ship id=" + report.BattleId + " to=" + target +
                               " chars=" + text.Length + " chunks=" + total);
                for (int seq = 0; seq < total; seq++)
                {
                    int offset = seq * ReportChunkChars;
                    int len = Math.Min(ReportChunkChars, text.Length - offset);
                    SendToFaction(target, BattleNet.IdReportChunk, new BattleReportChunkMsg
                    {
                        BattleId = report.BattleId,
                        Seq = seq,
                        Total = total,
                        Data = text.Substring(offset, len),
                    });
                }
                SendToFaction(target, BattleNet.IdReportDone, new BattleReportDoneMsg
                {
                    BattleId = report.BattleId,
                    Ok = true,
                    Reason = "",
                });
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle report fetch failed: " + e);
            }
        }

        private static void HandleReportChunk(int senderFaction, BattleReportChunkMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            if (Session.IsServer && RelayToOtherParty(BattleNet.IdReportChunk, senderFaction, msg.BattleId, msg))
            {
                return;
            }
            try
            {
                IncomingReport acc;
                if (!Incoming.TryGetValue(msg.BattleId, out acc) || acc == null)
                {
                    acc = new IncomingReport { Total = msg.Total, StartedMs = NowMs() };
                    Incoming[msg.BattleId] = acc;
                }
                acc.Total = msg.Total;
                acc.Text.Append(msg.Data ?? "");
                acc.Received++;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle report chunk failed id=" + msg.BattleId + ": " + e.Message);
            }
        }

        private static void HandleReportDone(int senderFaction, BattleReportDoneMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            if (Session.IsServer && RelayToOtherParty(BattleNet.IdReportDone, senderFaction, msg.BattleId, msg))
            {
                return;
            }
            IncomingReport acc = null;
            Incoming.TryGetValue(msg.BattleId, out acc);
            Incoming.Remove(msg.BattleId);
            if (!msg.Ok || acc == null)
            {
                RimLog.Warning(Prefix + " battle report done failed id=" + msg.BattleId + " reason=" + msg.Reason);
                return;
            }
            BattleReport report = BattleReports.ParseFromWire(acc.Text.ToString());
            if (report == null)
            {
                RimLog.Error(Prefix + " battle report could not be parsed id=" + msg.BattleId);
                return;
            }
            int mine = FactionState.LocalFactionId();
            bool asDefender = report.DefenderFactionId == mine;
            // **没有回写**：改判之后战报只是摘要，损失已经在图主自己的真图上了。
            // （旧实现这里的 BattleReports.Apply 就是"副本 → 真图逐条合并"，已删除。）
            BattleReports.Show(report, asDefender);
            FetchRequestedMs.Remove(report.BattleId);
            SendToFaction(ServerFactionId(), BattleNet.IdReportClaim, new BattleReportClaimMsg
            {
                BattleId = report.BattleId,
                FactionId = mine,
                Applied = 0,
                Skipped = 0,
            });
        }

        private static void HandleReportClaim(int senderFaction, BattleReportClaimMsg msg)
        {
            if (msg == null)
            {
                return;
            }
            if (Session.IsServer && RelayToOtherParty(BattleNet.IdReportClaim, senderFaction, msg.BattleId, msg))
            {
                return;
            }
            int who = senderFaction != 0 ? senderFaction : msg.FactionId;
            if (who <= 0)
            {
                RimLog.Warning(Prefix + " battle report claim: unknown claimant for id=" + msg.BattleId);
                return;
            }
            RimLog.Message(Prefix + " battle report claimed id=" + msg.BattleId + " by faction=" + who +
                           " - marked delivered forever (产它的那一端不再重发)");
            BattleReports.MarkDelivered(msg.BattleId, who);
        }
    }
}
