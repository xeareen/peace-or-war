using System;
using System.Collections.Generic;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 76 —— 社交意见。图主端每 2 秒对自己真图上的人两两算一次 `relations.OpinionOf`，
    /// 只发 |意见| 变化 ≥ 3 的那些对，一对只发一条（A→B）。
    ///
    /// ★★ 观看端**暂不写回**，只留数据给 UI 用。★★
    /// 原版没有"只读展示两条关系"的干净入口：要把意见写进镜像人身上，得走
    /// Pawn_RelationsTracker 的 directRelations / ThoughtHandler 那套，而那套的输入是"谁对谁有什么想法"，
    /// 一旦写进去，镜像人的社交面板就会开始跟本地状态机互相拉扯（而且关系是双向的，
    /// 我们只拿到 A→B 一半）。所以这版只在 `Received` 里存一份，等有干净的只读展示入口再往里喂。
    /// 在此之前：`TryGetOpinion(tile, a, b, out opinion)` 能拿到数，谁要用谁读。
    ///
    /// 反编译核对（ilspycmd 11.2.0.10050，C:\steam\steamapps\common\RimWorld\Assembly-CSharp.dll，1.7.5028）：
    ///   Verse.Pawn
    ///     public Pawn_RelationsTracker relations;                // 字段
    ///   RimWorld.Pawn_RelationsTracker
    ///     public int OpinionOf(Pawn other)                        // 方法（relations_tracker.cs:592）
    ///       · other 不是 Humanlike 或者 other == 自己 → 直接返回 0
    ///       · pawn.Dead → 返回 0
    ///       · = 亲戚关系 opinionOffset 之和 + needs.mood.thoughts.TotalOpinionOffset(other)，
    ///         再乘 hediff 的 opinionOfOthersFactor —— 所以它**不是**常数，跟心情/伤势/时间都有关
    ///     public List<DirectPawnRelation> DirectRelations { get; }
    ///   Verse.RaceProperties.Humanlike : bool                     // = intelligence >= 2
    ///
    /// 注意 OpinionOf 是**有方向**的：A 对 B 和 B 对 A 是两个数。任务书要求"一对只发一次（A→B）"，
    /// 所以这里按 thingIDNumber 小的那个当 A、方向固定，反方向不发（见交付说明里那条没把握项）。
    /// </summary>
    internal static class SocialSync
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>2 秒一次。</summary>
        private const int IntervalTicks = 120;

        /// <summary>|意见| 变化到 3 才发（任务书口径）。</summary>
        private const int OpinionDelta = 3;

        /// <summary>
        /// 一包最多多少对。JSON 里一对大约 45 字节（{"a":123,"b":456,"opinion":-12}），
        /// 64 对 ≈ 3 KB。全表只在"第一次见"和"变化 ≥ 3"时发，常态一包都发不出去。
        /// </summary>
        private const int MaxPairsPerPacket = 64;

        private const long LogIntervalMs = 10000L;

        /// <summary>图主端：tile → (pairKey → 上一次发出去的意见)。</summary>
        private static readonly Dictionary<int, Dictionary<long, int>> Sent =
            new Dictionary<int, Dictionary<long, int>>();

        /// <summary>观看端：tile → (pairKey → 最近一次收到的意见)。只给 UI 读，不写回原版关系。</summary>
        private static readonly Dictionary<int, Dictionary<long, int>> Received =
            new Dictionary<int, Dictionary<long, int>>();

        private static readonly List<Pawn> Humans = new List<Pawn>();
        private static readonly HashSet<int> HumanIds = new HashSet<int>();
        private static readonly List<long> StalePairs = new List<long>();
        private static readonly List<int> StaleTiles = new List<int>();
        private static readonly HashSet<int> FirstApplyByTile = new HashSet<int>();
        private static readonly Dictionary<string, long> LoggedAt = new Dictionary<string, long>(StringComparer.Ordinal);

        internal static void Tick()
        {
            // 2026-12-07：社交意见的**内容**已经搬进 90 号大包（Net\PawnStatePacket.cs，10 Hz 一条全量，
            // 其中社交对按 1 Hz 随大包发一次全表 —— 理由是两两组合是 O(n²)，10 Hz 发不起，见那边的字段表）。
            // 这里不再发 76 号包 —— 空壳留着只因为 Bootstrap.cs:260 每帧还在调它（Bootstrap 不在本次改动范围）。
            // 下面 SendAll / Flush / Sent / PairKey 那一整套发送半段现在是**死代码**，
            // 只作为"这条链原来怎么算的"的参照留着；下次动这个文件时整段删掉，别在这里加新东西。
            // 观看端那半段（Received 表 + ApplyPair）还活着：90 号大包的解包端直接调它们。
        }

        /// <summary>
        /// 90 号大包用：存一条 A→B 的意见（方向按 id 小的当 A，和 SendAll 那个方向归一的口径一致）。
        /// 只落进 Received 表给界面读，**不写回**原版关系（见文件头那段 ★★）。
        /// </summary>
        internal static void ApplyPair(int tile, int a, int b, int opinion)
        {
            if (a == b)
            {
                return;
            }
            if (a > b)
            {
                int tmp = a;
                a = b;
                b = tmp;
            }
            ReceivedTable(tile)[PairKey(a, b)] = opinion;
        }

        /// <summary>
        /// 90 号大包用：图主端算"a 对 b"的意见。方向由调用方归一成"小 id 当 a"，
        /// 这样同一对每次算的都是同一个方向，不会两轮之间翻面（和 SendAll 的老口径一致）。
        /// OpinionOf 会因为关系表/想法表出问题抛异常，所以一律兜住当"没数据"。
        /// </summary>
        internal static bool TryOpinionOf(Pawn a, Pawn b, out int opinion)
        {
            opinion = 0;
            if (a == null || b == null || a.relations == null)
            {
                return false;
            }
            try
            {
                opinion = a.relations.OpinionOf(b);
                return true;
            }
            catch (Exception e)
            {
                WarnThrottled("opinion", Prefix + " social: OpinionOf failed: " + e.Message);
                return false;
            }
        }

        private static void SendAll()
        {
            List<Map> maps = Current.Game.Maps;
            for (int i = 0; i < maps.Count; i++)
            {
                Map map = maps[i];
                if (map == null || map.Tile == null || MapMirror.IsMirror(map))
                {
                    continue;
                }
                int tile = map.Tile.tileId;
                if (tile < 0 || MirrorStream.OwnedMapOf(tile) == null)
                {
                    continue;
                }
                if (!MirrorStream.HasViewers(tile))
                {
                    // 没人看：不算，上一轮的意见也一起扔掉 —— 下一个人进图拿到的是完整的一张表。
                    Sent.Remove(tile);
                    continue;
                }
                List<Pawn> pawns = map.mapPawns != null ? map.mapPawns.AllPawns : null;
                if (pawns == null)
                {
                    continue;
                }
                Humans.Clear();
                HumanIds.Clear();
                for (int j = 0; j < pawns.Count; j++)
                {
                    Pawn p = pawns[j];
                    // OpinionOf 对非 Humanlike 一律返回 0，两两算它们纯属浪费（40 只动物 = 780 次空算）。
                    if (p == null || p.Destroyed || p.Dead || p.RaceProps == null || !p.RaceProps.Humanlike)
                    {
                        continue;
                    }
                    if (p.relations == null)
                    {
                        continue;
                    }
                    Humans.Add(p);
                    HumanIds.Add(p.thingIDNumber);
                }
                if (Humans.Count < 2)
                {
                    Sent.Remove(tile);
                    continue;
                }
                Dictionary<long, int> last;
                if (!Sent.TryGetValue(tile, out last))
                {
                    last = new Dictionary<long, int>();
                    Sent[tile] = last;
                }
                PawnSocialSync packet = new PawnSocialSync { TileId = tile };
                for (int a = 0; a < Humans.Count; a++)
                {
                    for (int b = a + 1; b < Humans.Count; b++)
                    {
                        Pawn pa = Humans[a];
                        Pawn pb = Humans[b];
                        // 方向固定成"小 id 对大 id"，这样同一对每次算的是同一个方向，不会两轮之间翻面。
                        if (pa.thingIDNumber > pb.thingIDNumber)
                        {
                            Pawn tmp = pa;
                            pa = pb;
                            pb = tmp;
                        }
                        int opinion;
                        try
                        {
                            opinion = pa.relations.OpinionOf(pb);
                        }
                        catch (Exception e)
                        {
                            WarnThrottled("opinion:" + tile,
                                          Prefix + " social: OpinionOf failed tile=" + tile + " a=" + pa.thingIDNumber +
                                          " b=" + pb.thingIDNumber + ": " + e.Message);
                            continue;
                        }
                        long key = PairKey(pa.thingIDNumber, pb.thingIDNumber);
                        int prev;
                        if (last.TryGetValue(key, out prev))
                        {
                            if (Math.Abs(opinion - prev) < OpinionDelta)
                            {
                                continue;
                            }
                        }
                        else if (opinion == 0)
                        {
                            // 第一次见、而且是 0：观看端默认就是"没数据"，不值得发一条 0 过去。
                            last[key] = 0;
                            continue;
                        }
                        last[key] = opinion;
                        packet.Pairs.Add(new SocialPairWire
                        {
                            A = pa.thingIDNumber,
                            B = pb.thingIDNumber,
                            Opinion = opinion,
                        });
                        if (packet.Pairs.Count >= MaxPairsPerPacket)
                        {
                            Flush(packet);
                            packet = new PawnSocialSync { TileId = tile };
                        }
                    }
                }
                Flush(packet);
                PruneStale(last);
            }
        }

        private static void Flush(PawnSocialSync packet)
        {
            if (packet == null || packet.Pairs == null || packet.Pairs.Count == 0)
            {
                return;
            }
            MirrorStream.RelayPayload(packet.TileId, NetCodec.IdPawnSocial, packet, DeliveryMethod.ReliableOrdered);
        }

        private static void PruneStale(Dictionary<long, int> last)
        {
            if (last.Count == 0)
            {
                return;
            }
            StalePairs.Clear();
            foreach (KeyValuePair<long, int> kv in last)
            {
                int a = (int)(kv.Key >> 32);
                int b = (int)(kv.Key & 0xFFFFFFFFL);
                if (!HumanIds.Contains(a) || !HumanIds.Contains(b))
                {
                    StalePairs.Add(kv.Key);
                }
            }
            for (int i = 0; i < StalePairs.Count; i++)
            {
                last.Remove(StalePairs[i]);
            }
        }

        /// <summary>一对人的键：高 32 位小 id、低 32 位大 id。方向由调用方保证。</summary>
        private static long PairKey(int a, int b)
        {
            return ((long)a << 32) | (uint)b;
        }

        // ---- 观看端 --------------------------------------------------------------------

        internal static void Handle(NetPeer peer, PawnSocialSync msg)
        {
            try
            {
                if (msg == null || msg.TileId < 0)
                {
                    return;
                }
                // 90 号已经写过这块图上的人之后，这条旧通道让位。
                if (!PawnStateService.LegacyMayWrite(msg.TileId, 0, 76))
                {
                    return;
                }
                int tile = msg.TileId;
                // 图主是客户端时的转发半段（Session 只转 52/53，74/75/76 得自己接）。
                if (Session.IsServer && MirrorStream.OwnedMapOf(tile) == null)
                {
                    MirrorStream.RelayPayload(tile, NetCodec.IdPawnSocial, msg, DeliveryMethod.ReliableOrdered);
                }
                Map mirror = MirrorStream.MirrorMapOf(tile);
                if (mirror == null)
                {
                    return;
                }
                if (msg.Pairs == null || msg.Pairs.Count == 0)
                {
                    return;
                }
                Dictionary<long, int> table = ReceivedTable(tile);
                int stored = 0;
                for (int i = 0; i < msg.Pairs.Count; i++)
                {
                    SocialPairWire w = msg.Pairs[i];
                    if (w == null)
                    {
                        continue;
                    }
                    // 包里的 A/B 是图主端原始 id，这两个人在镜像图上认不认得出来不影响存数：
                    // 存的是"给 UI 看的意见"，不是我们自己的关系数据。
                    int a = w.A;
                    int b = w.B;
                    if (a > b)
                    {
                        // 方向归一，跟发送端一致（发送端保证 a < b）。
                        int tmp = a;
                        a = b;
                        b = tmp;
                    }
                    table[PairKey(a, b)] = w.Opinion;
                    stored++;
                }
                LogApplied(tile, stored);
            }
            catch (Exception e)
            {
                WarnThrottled("handle", Prefix + " social: handle failed: " + e.Message);
            }
        }

        /// <summary>给 UI 用：A 对 B 的意见。方向不限（发送端只发了一半，反方向会查不到）。</summary>
        internal static bool TryGetOpinion(int tile, int a, int b, out int opinion)
        {
            opinion = 0;
            Dictionary<long, int> table;
            if (!Received.TryGetValue(tile, out table))
            {
                return false;
            }
            int lo = a <= b ? a : b;
            int hi = a <= b ? b : a;
            if (lo == hi)
            {
                return false;
            }
            return table.TryGetValue(PairKey(lo, hi), out opinion);
        }

        private static Dictionary<long, int> ReceivedTable(int tile)
        {
            Dictionary<long, int> table;
            if (!Received.TryGetValue(tile, out table))
            {
                table = new Dictionary<long, int>();
                Received[tile] = table;
            }
            return table;
        }

        /// <summary>镜像图没了就把这块地的记录收掉。</summary>
        private static void Prune(int tile)
        {
            if (Received.Count == 0)
            {
                return;
            }
            StaleTiles.Clear();
            foreach (KeyValuePair<int, Dictionary<long, int>> kv in Received)
            {
                if (kv.Key != tile && MirrorStream.MirrorMapOf(kv.Key) == null)
                {
                    StaleTiles.Add(kv.Key);
                }
            }
            for (int i = 0; i < StaleTiles.Count; i++)
            {
                Received.Remove(StaleTiles[i]);
            }
        }

        // ---- 日志 ----------------------------------------------------------------------

        private static void LogApplied(int tile, int stored)
        {
            if (stored == 0)
            {
                return;
            }
            Prune(tile);
            bool first = FirstApplyByTile.Add(tile);
            if (!first && !RimLog.DiagOn)
            {
                return;
            }
            RimLog.Message(Prefix + " social: stored " + stored + " opinion pair(s) tile=" + tile +
                           " (display only, not written back)");
        }

        private static void WarnThrottled(string key, string text)
        {
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long last;
                if (LoggedAt.TryGetValue(key, out last) && now - last < LogIntervalMs)
                {
                    return;
                }
                if (LoggedAt.Count > 400)
                {
                    LoggedAt.Clear();
                }
                LoggedAt[key] = now;
                RimLog.Warning(text);
            }
            catch
            {
            }
        }
    }
}
