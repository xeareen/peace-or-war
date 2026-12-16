using System;
using System.Collections.Generic;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 「送到没送到」这一层（用户 2026-12-03 要求）。
    ///
    /// 之前的问题：图主端发完回程 / 跑回来的人，立刻就把自己那份销毁了。丢一次包，
    /// 这个人两边都没了 —— 一边已经删掉，另一边从没收到。
    ///
    /// 现在的规矩：
    ///   - 发出去之后**先不删**，记在册子上等对方回执。
    ///   - 对方收下（或认出这是重复包）就回一条 ack，收到 ack 才删本地那份。
    ///   - 没回执就按 4s → 8s → 16s … 退避重发，最多 MaxTries 次。
    ///   - 重试用光还是没回执：**不删**，人留在本端世界层，只打一条显眼的日志。
    ///     宁可人卡在这边看不见，也不能两边都没有。
    ///
    /// 去重口径：回执按 label 认，不按 revision —— 每次重发 revision 都会变，
    /// 按 revision 认等于重发一次就当新包收一次，会收到影子副本。
    /// </summary>
    internal static class DeliveryAck
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>最多重发这么多次。</summary>
        private const int MaxTries = 10;

        /// <summary>第一次重发的间隔，之后每次翻倍，封顶 60 秒。</summary>
        private const long BaseDelayMs = 4000L;

        private const long MaxDelayMs = 60000L;

        private sealed class Waiting
        {
            public string Label;
            public string Kind;
            public string Reason;
            public string Who;
            public int TargetFactionId;
            public int Tile;
            public List<int> PawnIds = new List<int>();
            public string FragmentPath;
            public string Refs;
            public long NextTryMs;
            public int Tries;
        }

        private static readonly Dictionary<string, Waiting> Table = new Dictionary<string, Waiting>();

        /// <summary>
        /// 换局 / 断线时的清账入口（由 Session.Shutdown 调）。
        /// 不修会怎样：Table 里的 label、片段文件路径、目标派系和地块都是上一局的，而 Tick 是
        /// 从 Patch_RootPlayUpdate 每帧进的，跟会话没关系 —— 会话没了它还在按 4/8/16 秒退避
        /// 往新会话里 Republish 上一局的人，一路重试到 MaxTries 才停，日志里全是认不出的 label。
        /// 清表的口径和"一直没回执"那条一致：本地那份**不删**（人留在原处），只是不再重发。
        /// </summary>
        internal static void Reset()
        {
            try
            {
                int dropped = Table.Count;
                Table.Clear();
                if (dropped > 0)
                {
                    RimLog.Message(Prefix + " delivery reset, dropped " + dropped + " waiting ack(s)");
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " delivery reset failed: " + e.Message);
            }
        }

        /// <summary>发包成功之后调。pawns 只用来登记 id，不持有引用（重发时现找）。</summary>
        internal static void Wait(string label, string kind, int targetFactionId, int tile, string reason,
                                 IList<Pawn> pawns, string fragmentPath, string refs, string who)
        {
            try
            {
                if (string.IsNullOrEmpty(label))
                {
                    return;
                }
                Waiting w = new Waiting
                {
                    Label = label,
                    Kind = kind ?? "",
                    Reason = reason ?? "",
                    Who = who ?? "",
                    TargetFactionId = targetFactionId,
                    Tile = tile,
                    FragmentPath = fragmentPath,
                    Refs = refs ?? "",
                    NextTryMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + BaseDelayMs,
                };
                if (pawns != null)
                {
                    for (int i = 0; i < pawns.Count; i++)
                    {
                        Pawn p = pawns[i];
                        if (p != null && !p.Destroyed)
                        {
                            w.PawnIds.Add(p.thingIDNumber);
                        }
                    }
                }
                Table[label] = w;
                RimLog.Message(Prefix + " delivery waiting ack label=" + label + " kind=" + w.Kind +
                               " target=" + targetFactionId + " pawns=" + w.PawnIds.Count);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " delivery wait failed: " + e);
            }
        }

        /// <summary>每帧从 Patch_RootPlayUpdate 调。</summary>
        internal static void Tick()
        {
            if (Table.Count == 0)
            {
                return;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            List<string> due = null;
            foreach (KeyValuePair<string, Waiting> pair in Table)
            {
                if (now >= pair.Value.NextTryMs)
                {
                    if (due == null)
                    {
                        due = new List<string>();
                    }
                    due.Add(pair.Key);
                }
            }
            if (due == null)
            {
                return;
            }
            for (int i = 0; i < due.Count; i++)
            {
                Waiting w;
                if (!Table.TryGetValue(due[i], out w))
                {
                    continue;
                }
                if (w.Tries >= MaxTries)
                {
                    // 认了：不删本地那份，人就留在这边。宁可看不见，也不能两边都空。
                    Table.Remove(due[i]);
                    RimLog.Error(Prefix + " delivery NO ACK after " + w.Tries + " tries label=" + label(w) +
                                 " kind=" + w.Kind + " — keeping the local copy alive, nobody was destroyed");
                    try
                    {
                        Messages.Message("有一批人没能送到对面那边（回执一直没来），人先留在这边，没销毁。",
                                         MessageTypeDefOf.NegativeEvent, false);
                    }
                    catch
                    {
                    }
                    continue;
                }
                w.Tries++;
                long delay = BaseDelayMs << Math.Min(w.Tries, 5);
                if (delay > MaxDelayMs)
                {
                    delay = MaxDelayMs;
                }
                w.NextTryMs = now + delay;
                RimLog.Message(Prefix + " delivery retry label=" + w.Label + " kind=" + w.Kind +
                               " try=" + w.Tries + "/" + MaxTries);
                bool ok = false;
                if (w.Kind == EscapeReturn.Kind)
                {
                    ok = MapTransfer.Republish(w.Label, w.FragmentPath, w.Refs, w.Kind, w.Tile,
                                               "escaped from " + w.TargetFactionId + "'s map", w.TargetFactionId);
                }
                else
                {
                    // 回程包：片段文件第一次发之前就存好了，重发是同一份字节，
                    // 不走 SendReturningTroops（那个会重新存一遍文件）。
                    ok = MapTransfer.Republish(w.Label, w.FragmentPath, w.Refs, "return", w.Tile,
                                               w.Reason, w.TargetFactionId);
                }
                if (!ok)
                {
                    RimLog.Error(Prefix + " delivery retry couldn't republish label=" + w.Label +
                                 " path=" + w.FragmentPath);
                }
            }
        }

        private static string label(Waiting w)
        {
            return w != null ? w.Label : "?";
        }

        /// <summary>收件端收到 ack 的那一刻：这时候才允许删本地那份。</summary>
        internal static void OnAck(DeliveryAckMessage msg)
        {
            try
            {
                if (msg == null || string.IsNullOrEmpty(msg.RefId))
                {
                    return;
                }
                Waiting w;
                if (!Table.TryGetValue(msg.RefId, out w))
                {
                    RimLog.Message(Prefix + " delivery ack for unknown label=" + msg.RefId + " (already settled)");
                    return;
                }
                if (!msg.Ok)
                {
                    // 对方说收不下去，那就继续重试，别删。
                    RimLog.Warning(Prefix + " delivery ack says FAILED label=" + msg.RefId +
                                   " why=" + (msg.Why ?? "") + " — will retry");
                    return;
                }
                Table.Remove(msg.RefId);
                RimLog.Message(Prefix + " delivery ack ok label=" + msg.RefId + " kind=" + w.Kind +
                               " target=" + msg.FromFactionId);
                List<Pawn> live = new List<Pawn>();
                for (int i = 0; i < w.PawnIds.Count; i++)
                {
                    Pawn p = Resolve(w.PawnIds[i]);
                    if (p != null)
                    {
                        live.Add(p);
                    }
                }
                if (live.Count > 0)
                {
                    MapTransfer.DropReturnedCopies(live);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " delivery ack handling failed: " + e);
            }
        }

        /// <summary>收下货的那一端调：告诉发货方"我收着了，你可以删了"。</summary>
        internal static void SendAck(string label, string kind, bool ok, string why, int toFactionId)
        {
            try
            {
                if (string.IsNullOrEmpty(label) || toFactionId == 0)
                {
                    return;
                }
                DeliveryAckMessage msg = new DeliveryAckMessage
                {
                    RefId = label,
                    Kind = kind ?? "",
                    Ok = ok,
                    Why = why ?? "",
                    FromFactionId = FactionState.LocalFactionId(),
                    ToFactionId = toFactionId,
                };
                if (Session.IsClient)
                {
                    Session.SendToHost(NetCodec.IdDeliveryAck, msg);
                }
                else
                {
                    NetManager net = Session.Net;
                    if (net != null)
                    {
                        net.Broadcast(NetCodec.Pack(NetCodec.IdDeliveryAck, msg));
                    }
                }
                RimLog.Message(Prefix + " delivery ack sent label=" + label + " ok=" + ok + " to=" + toFactionId);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " delivery ack send failed: " + e.Message);
            }
        }

        /// <summary>主机转发；收件方按 ToFactionId 过滤。</summary>
        internal static void Handle(object peer, DeliveryAckMessage msg)
        {
            try
            {
                if (msg == null || string.IsNullOrEmpty(msg.RefId))
                {
                    return;
                }
                if (Session.IsServer && Session.Net != null)
                {
                    Session.Net.Broadcast(NetCodec.Pack(NetCodec.IdDeliveryAck, msg));
                }
                if (msg.ToFactionId != FactionState.LocalFactionId())
                {
                    return;
                }
                OnAck(msg);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " delivery ack dispatch failed: " + e.Message);
            }
        }

        /// <summary>
        /// 按 id 找本地那份副本。
        ///
        /// 原来只找 Find.WorldPawns.AllPawnsAlive。漏了一种情况：Pawn.ExitMap（Assembly-CSharp
        /// Verse.Pawn.cs:2513）开头有一段 `if (allowedToJoinOrCreateCaravan &amp;&amp;
        /// CanExitMapAndJoinOrCreateCaravanNow(this)) { ExitMapAndJoinOrCreateCaravan(this, exitDir); return; }`
        /// —— 走去加入本地远行队的人**不会**进 WorldPawns，只找世界层就找不到他，
        /// DropReturnedCopies 收到一张空表、什么都不删，图主端从此永远留着一支属于别人派系的远行队。
        /// 找人这一步必须覆盖「世界层 / 远行队 / 地图上的散人」三种落脚方式。
        /// </summary>
        private static Pawn Resolve(int id)
        {
            try
            {
                List<Pawn> all = Find.WorldPawns != null ? Find.WorldPawns.AllPawnsAlive : null;
                if (all != null)
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (all[i] != null && all[i].thingIDNumber == id)
                        {
                            return all[i];
                        }
                    }
                }
                if (Find.WorldObjects != null)
                {
                    List<Caravan> caravans = Find.WorldObjects.Caravans;
                    for (int c = 0; c < caravans.Count; c++)
                    {
                        Caravan caravan = caravans[c];
                        if (caravan == null || caravan.Destroyed)
                        {
                            continue;
                        }
                        List<Pawn> inside = caravan.PawnsListForReading;
                        for (int i = 0; i < inside.Count; i++)
                        {
                            if (inside[i] != null && inside[i].thingIDNumber == id)
                            {
                                return inside[i];
                            }
                        }
                    }
                }
                List<Map> maps = Find.Maps;
                if (maps != null)
                {
                    for (int m = 0; m < maps.Count; m++)
                    {
                        Map map = maps[m];
                        if (map == null || map.mapPawns == null)
                        {
                            continue;
                        }
                        IReadOnlyList<Pawn> pawns = map.mapPawns.AllPawns;
                        for (int i = 0; i < pawns.Count; i++)
                        {
                            if (pawns[i] != null && pawns[i].thingIDNumber == id)
                            {
                                return pawns[i];
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            return null;
        }
    }

    /// <summary>收件端的回执。只按 RefId（label）认，不按 revision。</summary>
    public sealed class DeliveryAckMessage
    {
        public string RefId { get; set; } = "";

        /// <summary>"return" 或 "escaped"，只用来打日志。</summary>
        public string Kind { get; set; } = "";

        public bool Ok { get; set; }

        public string Why { get; set; } = "";

        public int FromFactionId { get; set; }

        public int ToFactionId { get; set; }
    }
}
