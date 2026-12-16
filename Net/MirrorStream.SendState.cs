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
        internal static void Tick()
        {
            // 速度档位 → 位置流间隔（缺陷 4）。放在最前面：**两端都要这个值** ——
            // 发端用它当发送闸，观看端用它当 TryGetDisplayPos 的兜底窗口；
            // 而且换档当帧就生效，不用等下一档。
            RefreshStateInterval();
            DiagnoseForeignPawns(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            // 观看端：我的人在镜像图上画不画得出来（只读）。放在"没人看"早退之前。
            DiagnoseMyMirrorPawns(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            // 观看方这边的待撤图列表要在"没人看这块地"的早退之前处理，否则永远轮不到。
            TickPendingVisionDrops(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            // 图主那边的标记回显攒批（120 ms 一发）。**必须**在下面"我一块地都没在看"的早退
            // 之前：那个早退管的是观看方（我去看谁的图），回显管的是图主自己的事（谁在看我的图）。
            // 图主通常一块别人的地都不看，放在早退之后就等于永远不发。
            DesignationSync.FlushEchoBatches();
            // 进度条 Mote 的清理也要在"我一块地都没在看"的早退之前 —— 观看方通常一块自己的地都不看，
            // 放在早退之后就等于永远轮不到清理，条会一直挂在画面上。
            TickProgressBars(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            // 血条/摘要的清理同理：观看方通常一块自己的地都不看，放到早退之后就永远轮不到。
            TickVitalMotes(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (WatchedTiles.Count == 0)
            {
                return;
            }
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                // _stateEveryMs 已经在 Tick 开头按当前档位刷过（两端同一份值）。
                if (now - _lastStateMs >= _stateEveryMs)
                {
                    _lastStateMs = now;
                    SendAll(NetCodec.IdMirrorState, false);
                }
                if (now - _lastDeltaMs >= DeltaEveryMs)
                {
                    _lastDeltaMs = now;
                    SendAll(NetCodec.IdMirrorDelta, true);
                }
                Summarize();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " mirror stream tick failed: " + e);
            }
        }

        private static void SendAll(byte id, bool delta)
        {
            foreach (int tile in WatchedTiles)
            {
                Map map = OwnedMapAt(tile);
                if (map == null)
                {
                    continue;
                }
                if (delta)
                {
                    SendDelta(tile, map);
                }
                else
                {
                    SendState(tile, map);
                }
            }
        }

        private static Map OwnedMapAt(int tile)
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
                if (TileOf(m) == tile)
                {
                    return m;
                }
            }
            return null;
        }

        /// <summary>
        /// 每包最多塞几个人。一个记录占 10 字节；LiteNetLib 对"不可靠"包的硬上限是 1023 字节
        /// （TooBigPacketException: Unreliable or ReliableSequenced packet size exceeded maximum of 1023）。
        /// 60 人 = 600 字节，加包头和名单还有余量。地图上人一多就必须分包 ——
        /// 2026-12-03 就是没分包、记录又变长，整条状态流全抛异常，两端画面一起死。
        /// </summary>
        /// <summary>
        /// 每包最多塞几个人。LiteNetLib 对"不可靠"包的硬上限是 1023 字节。
        /// 2026-12-07 第二次重算（用户定的口径：60 Hz 这条流只留位置 + 旗标）：
        /// 现在每人 11 字节 —— int id(4) + short x(2) + short z(2) + byte rot(1) + byte flags(1)
        /// + byte extra(1)，包尾只剩被抱/走了/死了/床/容器这五份小名单（正常 0～2 条）。
        /// 24 人 = 264 字节 + 包头 8 字节 = 272；包尾最坏情况（72 人全躺床）576 字节，合计 848 &lt; 1000。
        /// 需求 / 体征 / 进度条 / 摘要已经搬到 90 号大包（Net\PawnStatePacket.cs），不再占这里的位置。
        /// 这个值是 2026-12-07 从 60 降下来的（那时每人 38 字节，一包冲破 1023，日志 5628 条
        /// TooBigPacketException），**不要**因为"包变小了"又调回 60 —— 那正是当初出事的配置。
        /// </summary>
        private const int MaxPawnsPerPacket = 24;

        /// <summary>姿态压进 flags 的高 3 位（原版 PawnPosture 只有 0/1/3/5/7 五种）。</summary>
        private static byte PostureCode(PawnPosture posture)
        {
            switch ((byte)posture)
            {
                case 1: return 1;   // LayingOnGroundNormal
                case 3: return 2;   // LayingOnGroundFaceUp
                case 5: return 3;   // LayingInBed
                case 7: return 4;   // LayingInBedFaceUp
                default: return 0;  // Standing
            }
        }

        private static PawnPosture PostureFromCode(byte code)
        {
            switch (code)
            {
                case 1: return PawnPosture.LayingOnGroundNormal;
                case 2: return PawnPosture.LayingOnGroundFaceUp;
                case 3: return PawnPosture.LayingInBed;
                case 4: return PawnPosture.LayingInBedFaceUp;
                default: return PawnPosture.Standing;
            }
        }

        // ---- 观看端"我的人在镜像图上到底画不画得出来"（只读，2026-12-03 用户要求 1:1 复刻）----
        //
        // 用户报：图主那边把人抱起来 / 放到床上，观看端的镜像上完全看不见那个人。
        // 画不画得出来只取决于下面这几项读出来的值，所以这里一个字都不改，只把值打出来：
        //   Spawned         —— 原版不给没摆上地图的 pawn 建绘制项
        //   ParentHolder    —— 被抱 = Pawn_CarryTracker；原版改由"搬运者"的渲染节点画他
        //   IsHiddenFromPlayer / Fogged —— PawnRenderer 第一步就是这两道门（PawnRenderer.cs:317）
        //   inDrawList      —— 有没有被登记进地图的动态绘制表
        // 不许调 EnsureGraphicsInitialized 之类会推渲染的东西（上一次就是这么把游戏搞崩的）。

        private static long _lastMyPawnDiagMs;

        private static void DiagnoseMyMirrorPawns(long nowMs)
        {
            if (!RimLog.DiagOn)
            {
                return; // 默认不打（-peaceorwar-diag 打开）；这几行一局上千条，把错误埋了。
            }
            if (nowMs - _lastMyPawnDiagMs < 2000L)
            {
                return;
            }
            _lastMyPawnDiagMs = nowMs;
            try
            {
                if (Current.Game == null || Current.Game.Maps == null)
                {
                    return;
                }
                int local = FactionState.LocalFactionId();
                List<Map> maps = Current.Game.Maps;
                for (int m = 0; m < maps.Count; m++)
                {
                    Map map = maps[m];
                    if (map == null || !MapMirror.IsMirror(map) || map.mapPawns == null)
                    {
                        continue;
                    }
                    int tile = TileOf(map);
                    int shown = 0;
                    IReadOnlyList<Pawn> all = map.mapPawns.AllPawns;
                    for (int i = 0; i < all.Count && shown < 12; i++)
                    {
                        Pawn p = all[i];
                        if (p == null || p.Destroyed || p.Faction == null || p.Faction.loadID != local)
                        {
                            continue;
                        }
                        shown++;
                        string holder = "-";
                        try
                        {
                            holder = p.ParentHolder != null ? p.ParentHolder.GetType().Name : "null";
                        }
                        catch
                        {
                            holder = "err";
                        }
                        int carriedBy = -1;
                        try
                        {
                            carriedBy = p.CarriedBy != null ? p.CarriedBy.thingIDNumber : -1;
                        }
                        catch
                        {
                        }
                        bool hidden = false;
                        bool fogged = false;
                        try
                        {
                            hidden = p.IsHiddenFromPlayer();
                        }
                        catch
                        {
                        }
                        try
                        {
                            fogged = p.Spawned && map.fogGrid != null && map.fogGrid.IsFogged(p.Position);
                        }
                        catch
                        {
                        }
                        bool inDrawList = false;
                        try
                        {
                            if (map.dynamicDrawManager != null)
                            {
                                IReadOnlyList<Thing> drawThings = map.dynamicDrawManager.DrawThings;
                                for (int d = 0; d < drawThings.Count; d++)
                                {
                                    if (drawThings[d] == p)
                                    {
                                        inDrawList = true;
                                        break;
                                    }
                                }
                            }
                        }
                        catch
                        {
                        }
                        string bed = "-";
                        try
                        {
                            Building_Bed b = p.CurrentBed();
                            bed = b != null ? b.LabelShort : "-";
                        }
                        catch
                        {
                        }
                        string carrierInfo = "-";
                        try
                        {
                            if (p.CarriedBy != null && p.CarriedBy.carryTracker != null)
                            {
                                Thing inside = p.CarriedBy.carryTracker.CarriedThing;
                                carrierInfo = (inside != null ? inside.thingIDNumber.ToString() : "null") +
                                              "/carrierSpawned=" + p.CarriedBy.Spawned;
                            }
                        }
                        catch
                        {
                        }
                        RimLog.Message(Prefix + " mirror mine tile=" + tile + " map=" + map.Index +
                                       " id=" + p.thingIDNumber + " who=" + (p.LabelShort ?? "?") +
                                       " spawned=" + p.Spawned + " holder=" + holder +
                                       " carriedBy=" + carriedBy + " carrierThing=" + carrierInfo +
                                       " posture=" + p.GetPosture() + " prisoner=" + p.IsPrisoner +
                                       " downed=" + p.Downed + " bed=" + bed +
                                       " hidden=" + hidden + " fogged=" + fogged + " inDrawList=" + inDrawList +
                                       " pos=" + p.Position + " drawPos=" + p.DrawPos);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror mine diag failed: " + e.Message);
            }
        }

        private static void SendState(int tile, Map map)
        {
            IReadOnlyList<Pawn> all = map.mapPawns != null ? map.mapPawns.AllPawns : null;
            if (all == null)
            {
                return;
            }
            List<Pawn> live = new List<Pawn>(all.Count);
            for (int i = 0; i < all.Count; i++)
            {
                Pawn p = all[i];
                // Pawns inside a drop pod are not Spawned but still exist and must be reported:
                // otherwise the viewer never learns they exist, and a mirror never ticks a pod open.
                if (p != null && !p.Destroyed)
                {
                    live.Add(p);
                }
            }
            // 谁被抱着（原版关系）。只报被抱的那几个，正常情况下是 0～2 个，
            // 所以它不占每个人的位置，只在包尾单独列一遍。
            List<int> carriedIds = null;
            List<int> carrierIds = null;
            for (int i = 0; i < live.Count; i++)
            {
                Pawn carrier = live[i].CarriedBy;
                if (carrier == null)
                {
                    continue;
                }
                if (carriedIds == null)
                {
                    carriedIds = new List<int>();
                    carrierIds = new List<int>();
                }
                carriedIds.Add(live[i].thingIDNumber);
                carrierIds.Add(carrier.thingIDNumber);
            }
            // 这几个只算一次：函数内部会推进"上一次发了谁"的记账，不能每包都算。
            List<int> deadIds;
            bool visionLost;
            BuildDeathAndVision(tile, out deadIds, out visionLost);
            HashSet<int> skipLeft = deadIds != null ? new HashSet<int>(deadIds) : null;
            List<int> removed = ComputeRemoved(tile, live, skipLeft);

            // 睡在床上的：床的"占用者"是原版推出来的（RestUtility.CurrentBed：图上那一格得有床、
            // 得有 job、姿态得是躺床），所以只发"谁在哪张床上"，观看端照原版把 job 补上就行。
            List<int> bedPawnIds = null;
            List<int> bedIds = null;
            // 在容器里的（运输舱、柜子）：发"谁在哪个东西里头"，观看端塞进同一个容器里画。
            List<int> boxPawnIds = null;
            List<int> boxIds = null;
            for (int i = 0; i < live.Count; i++)
            {
                Pawn p = live[i];
                Building_Bed b = null;
                try
                {
                    b = p.CurrentBed();
                }
                catch
                {
                }
                if (b != null)
                {
                    if (bedPawnIds == null)
                    {
                        bedPawnIds = new List<int>();
                        bedIds = new List<int>();
                    }
                    bedPawnIds.Add(p.thingIDNumber);
                    bedIds.Add(b.thingIDNumber);
                    continue;
                }
                if (p.CarriedBy != null)
                {
                    continue;
                }
                Thing box = null;
                try
                {
                    ThingOwner holder = p.ParentHolder as ThingOwner;
                    if (holder != null)
                    {
                        box = holder.Owner as Thing;
                    }
                }
                catch
                {
                }
                if (box != null)
                {
                    if (boxPawnIds == null)
                    {
                        boxPawnIds = new List<int>();
                        boxIds = new List<int>();
                    }
                    boxPawnIds.Add(p.thingIDNumber);
                    boxIds.Add(box.thingIDNumber);
                }
            }
            int total = live.Count;
            int offset = 0;
            do
            {
                int count = Math.Min(MaxPawnsPerPacket, total - offset);
                if (count < 0)
                {
                    count = 0;
                }
                bool lastPacket = offset + count >= total;
                byte[] body;
                using (MemoryStream ms = new MemoryStream(16 + count * 10))
                {
                    using (BinaryWriter w = new BinaryWriter(ms))
                    {
                        w.Write(tile);
                        w.Write(count);
                        for (int i = 0; i < count; i++)
                        {
                            Pawn p = live[offset + i];
                            IntVec3 c = p.Position;
                            w.Write(p.thingIDNumber);
                            w.Write((short)c.x);
                            w.Write((short)c.z);
                            w.Write((byte)p.Rotation.AsInt);
                            // 姿态压进 flags 的高 3 位：原版画人就是按这个值画
                            // （DrawParms.posture = pawn.GetPosture()），发原版的值，这边就能画成一样的躺姿。
                            w.Write((byte)(Flags(p) | (PostureCode(p.GetPosture()) << 4)));
                            // 第八个字节：原版画人/殖民者栏图标还会读的几个状态位（爬行、空闲、征召、睡着）。
                            w.Write(Extra(p));
                        }
                        if (!lastPacket)
                        {
                            // 名单类的东西只挂在最后一包上（那个量小、而且本来就会连发好几包防丢）。
                            w.Write(0);
                            w.Write(0);
                            w.Write(0);
                            w.Write((byte)0);
                            w.Write(0);
                            w.Write(0);
                        }
                        else
                        {
                            // 包尾这五份名单共用剩下这点预算。2026-12-07 加闸：
                            // 一 tick 里死一片人 / 全员上床这类极端情况下，五份名单加起来能到 1.5 KB，
                            // 整包直接冲破 1023，LiteNetLib 会抛 —— 那不只是这一条包丢了，
                            // 是整条位置流当场死掉（2026-12-03 就是这么灭的）。
                            // 这几份名单本来就会连发 RemovalRepeat(30) 包防丢，所以少报几条下一包还在，
                            // 不存在"永久丢一个死人"的问题。
                            int room = StateBodyBudget - (int)ms.Length;
                            int carriedCount = FitList(ref room, carriedIds != null ? carriedIds.Count : 0, 8);
                            if (carriedIds != null && carriedCount < carriedIds.Count)
                            {
                                ClipLog("carried", carriedCount, carriedIds.Count);
                            }
                            w.Write(carriedCount);
                            for (int i = 0; i < carriedCount; i++)
                            {
                                w.Write(carriedIds[i]);
                                w.Write(carrierIds[i]);
                            }
                            int removedCount = FitList(ref room, removed.Count, 4);
                            if (removedCount < removed.Count)
                            {
                                ClipLog("removed", removedCount, removed.Count);
                            }
                            w.Write(removedCount);
                            for (int i = 0; i < removedCount; i++)
                            {
                                w.Write(removed[i]);
                            }
                            // 死了的那几个：接收端走原版死亡流程，变成尸体，而不是凭空消失。
                            // 每条带上伤害类型（原版 DamageDef 名），那边就能用原版的死亡信写清死因。
                            // 按 4+1+12 字节估（字符串长度按 12 字节上界算，真的超了会在下面把 count 补准）。
                            int deadTotal = deadIds != null ? deadIds.Count : 0;
                            int deadCount = FitList(ref room, deadTotal, 17);
                            if (deadCount < deadTotal)
                            {
                                ClipLog("dead", deadCount, deadTotal);
                            }
                            w.Write(deadCount);
                            for (int i = 0; i < deadCount; i++)
                            {
                                int deadId = deadIds[i];
                                w.Write(deadId);
                                string cause;
                                if (!DeathCauseOf.TryGetValue(deadId, out cause))
                                {
                                    cause = "";
                                }
                                w.Write(cause ?? "");
                            }
                            w.Write((byte)(visionLost ? 1 : 0));
                            // 床：谁在哪张床上（观看端据此补原版 LayDown，床那头才认得出占用者）。
                            int bedTotal = bedPawnIds != null ? bedPawnIds.Count : 0;
                            int bedCount = FitList(ref room, bedTotal, 8);
                            if (bedCount < bedTotal)
                            {
                                ClipLog("bed", bedCount, bedTotal);
                            }
                            w.Write(bedCount);
                            for (int i = 0; i < bedCount; i++)
                            {
                                w.Write(bedPawnIds[i]);
                                w.Write(bedIds[i]);
                            }
                            // 容器：谁在哪个东西里（运输舱、柜子……）。
                            int boxTotal = boxPawnIds != null ? boxPawnIds.Count : 0;
                            int boxCount = FitList(ref room, boxTotal, 8);
                            if (boxCount < boxTotal)
                            {
                                ClipLog("box", boxCount, boxTotal);
                            }
                            w.Write(boxCount);
                            for (int i = 0; i < boxCount; i++)
                            {
                                w.Write(boxPawnIds[i]);
                                w.Write(boxIds[i]);
                            }
                            // 包尾到此为止：进度条 / 生命体征 / 摘要 / 需求条**不再挂在这条位置流上**。
                            // 用户 2026-12-07 定：这条流只留"位置 + 旗标"，那些每秒要 10 次的东西
                            // 全部搬到 Net\PawnStatePacket.cs 的 90 号大包（一条全量、按 1023 分包）。
                            // 每包多带 38 字节/人，是人一多就冲破 1023 的直接原因；
                            // 而且体征本来就只有 10 Hz 的变化速度，按位置流的频率重发是纯浪费。
                            // 2026-12-09：这条流改成按速度按钮档位（第1档 16 ms 一发，第4档 5 ms 一发），
                            // 最高档比 60 Hz 还快，更不能往它身上挂任何"每秒 10 次就够"的字段。
                        }
                    }
                    body = ms.ToArray();
                }
                SendToViewers(tile, NetCodec.Pack(NetCodec.IdMirrorState, body), DeliveryMethod.Unreliable);
                _stateSent++;
                offset += count;
                if (count == 0)
                {
                    break;
                }
            }
            while (offset < total);
        }

        /// <summary>
        /// 包尾名单的预算闸：先扣这一份的 4 字节 count，再看剩下能放几条，把 room 更新成扣完之后的余量。
        /// 不够就返回 0 —— 调用方照常写一个 0 的 count，读端不会错位。
        /// </summary>
        private static int FitList(ref int room, int want, int perEntry)
        {
            room -= 4;
            if (room <= 0 || perEntry <= 0 || want <= 0)
            {
                return 0;
            }
            int can = room / perEntry;
            int n = want < can ? want : can;
            room -= n * perEntry;
            return n;
        }

        private static long _lastClipLogMs;

        private static void ClipLog(string what, int wrote, int total)
        {
            long now = NowMs();
            if (now - _lastClipLogMs < 10000L)
            {
                return;
            }
            _lastClipLogMs = now;
            RimLog.Warning(Prefix + " mirror state: " + what + " 名单被预算砍到 " + wrote + "/" + total +
                           "（再写下去整包超 1023，LiteNetLib 会抛、整条位置流一起死；" +
                           "这几份名单本身会连发约 30 包防丢，下一包还会带上）");
        }

        // ---- "谁走了" 的权威名单（图主端算）----
        //
        // 图主端自己知道谁刚才还在、现在没了，所以由它算差集，写进包里。
        // 包是不可靠传输，所以一次"走了"要重复发一小会儿（RemovalRepeat 包 ≈ 1 秒），
        // 丢一两包也不会漏。接收端只按这份名单删，别的一律不动。

        private const int RemovalRepeat = 30;

        /// <summary>tile -> 上一次发给这个观看者的 id 集合（原始编号）。</summary>
        private static readonly Dictionary<int, HashSet<int>> LastSentIds =
            new Dictionary<int, HashSet<int>>();

        /// <summary>tile -> (已经走了、还要重复几包的 id)。</summary>
        private static readonly Dictionary<int, Dictionary<int, int>> PendingRemoved =
            new Dictionary<int, Dictionary<int, int>>();

        private static List<int> ComputeRemoved(int tile, List<Pawn> live, HashSet<int> skip)
        {
            HashSet<int> nowIds = new HashSet<int>();
            for (int i = 0; i < live.Count; i++)
            {
                nowIds.Add(live[i].thingIDNumber);
            }
            HashSet<int> last;
            List<int> newlyGone = null;
            if (LastSentIds.TryGetValue(tile, out last) && last != null)
            {
                foreach (int id in last)
                {
                    if (!nowIds.Contains(id))
                    {
                        // 死掉的人单独走"死亡点名"，不能再当"离开"处理，
                        // 否则看图那端会先把副本删掉，尸体就永远出不来。
                        if (skip != null && skip.Contains(id))
                        {
                            continue;
                        }
                        if (newlyGone == null)
                        {
                            newlyGone = new List<int>();
                        }
                        newlyGone.Add(id);
                    }
                }
            }
            LastSentIds[tile] = nowIds;
            Dictionary<int, int> pending;
            if (!PendingRemoved.TryGetValue(tile, out pending))
            {
                pending = new Dictionary<int, int>();
                PendingRemoved[tile] = pending;
            }
            if (newlyGone != null)
            {
                for (int i = 0; i < newlyGone.Count; i++)
                {
                    pending[newlyGone[i]] = RemovalRepeat;
                }
            }
            List<int> outIds = new List<int>(pending.Count);
            List<int> dead = null;
            foreach (int id in new List<int>(pending.Keys))
            {
                outIds.Add(id);
                int left = pending[id] - 1;
                if (left <= 0)
                {
                    if (dead == null)
                    {
                        dead = new List<int>();
                    }
                    dead.Add(id);
                }
                else
                {
                    pending[id] = left;
                }
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    pending.Remove(dead[i]);
                }
            }
            if (outIds.Count == 0)
            {
                return outIds;
            }
            RimLog.Message(Prefix + " mirror stream: telling viewers " + outIds.Count +
                           " pawn(s) left tile=" + tile);
            return outIds;
        }

        // ---- 第八个字节：原版画人 + 殖民者栏图标会读的状态位（用户 2026-12-03 要求零误差）----
        //
        // Pawn.Crawling 是**推导**出来的（Downed && health.CanCrawl && CurJobDef.isCrawlingIfDowned
        // && !InBed()，Pawn.cs:233），Pawn_MindState.IsIdle 同样是推导（Pawn_MindState.cs:220）。
        // 镜像端不跑 AI，这两个值永远推不出来，所以：图主端把**它算出来的结果**发过来，
        // 观看端用同样的名字把它读出来（见 MirrorStatePatches）—— 不是复制逻辑，是复制结果。
        private const byte ExtraCrawling = 1;
        private const byte ExtraIdle = 2;
        private const byte ExtraDrafted = 4;
        private const byte ExtraSleeping = 8;

        /// <summary>
        /// 图主端这把枪在不在手上（`equipment.Primary != null`）。16 = 这个字节原来的"烟囱"里的下一位。
        ///
        /// 为什么不能拿 90 号包里的 `carry.WeaponDef` 当"有没有武器"用（2026-12-09 取证）：
        /// 那四字节的采集口 `VisualHooks.CollectCarryDraw`（VisualHooks.cs:1472-1473）是**逐字照抄
        /// 原版第一道绘制闸**的 —— `primary != null && job != null && !job.def.neverShowWeapon`。
        /// 也就是说 `WeaponDef == ""` 有两种完全不同的含义：
        ///   · 真的没武器；
        ///   · 有武器，但原版这一帧不会画它（睡在床上 LayDown、站着发呆 curJob==null……）。
        /// 分不开的后果：镜像端每次"这人睡着了"就把真装备摘掉、醒了再装一把新的 ——
        /// 每 10 Hz 造/毁一个 Thing，白吃 thingID、白吃 Rand、还让那一排按钮闪烁。
        /// 所以"有没有"走这一个位（图主端直接读 equipment，任何状态下都准），
        /// "是哪把、怎么画"仍然走原来的 `WeaponDef`/`WeaponStuff`/`WeaponFlags`。
        /// 老接收端读到 bit4 会直接忽略（这个字节一直是"认得哪几位算哪几位"），不需要升 schema。
        /// </summary>
        private const byte ExtraArmed = 16;

        /// <summary>
        /// 图主端「开火模式」开关（`Pawn_DraftController.FireAtWill`）。
        ///
        /// 为什么必须反向下发：原版那个 toggle 的 `isActive = () => FireAtWill`
        /// （RimWorld/Pawn_DraftController.cs:202），镜像端如果只把它当成一个本地布尔，
        /// 按钮显示的就是假状态 —— 用户点了"火力全开"，图主那边那个人还在自己判断打不打。
        /// </summary>
        private const byte ExtraFireAtWill = 32;

        /// <summary>镜像 pawn（本地 id）-> 图主端这一帧的 Crawling / IsIdle 结果。</summary>
        private static readonly Dictionary<int, bool> MirrorCrawling = new Dictionary<int, bool>();
        private static readonly Dictionary<int, bool> MirrorIdle = new Dictionary<int, bool>();

        /// <summary>
        /// 镜像 pawn（本地 id）-> 图主端"这个人手上有没有真装备"（ExtraArmed）。
        /// 和上面两个同一个存法：只存图主算出来的结果，不复制判断逻辑。
        /// 没登记过 = 不知道（这一帧还没收到 52 号状态流），消费方必须把"不知道"和"没有"分开。
        /// </summary>
        private static readonly Dictionary<int, bool> MirrorArmed = new Dictionary<int, bool>();

        internal static bool TryArmed(Pawn p, out bool value)
        {
            value = false;
            return p != null && MirrorArmed.TryGetValue(p.thingIDNumber, out value);
        }

        internal static bool TryCrawling(Pawn p, out bool value)
        {
            value = false;
            return p != null && MirrorCrawling.TryGetValue(p.thingIDNumber, out value);
        }

        internal static bool TryIdle(Pawn p, out bool value)
        {
            value = false;
            return p != null && MirrorIdle.TryGetValue(p.thingIDNumber, out value);
        }

        private static byte Extra(Pawn p)
        {
            byte b = 0;
            try
            {
                if (p.Crawling)
                {
                    b |= ExtraCrawling;
                }
            }
            catch
            {
            }
            try
            {
                if (p.mindState != null && p.mindState.IsIdle)
                {
                    b |= ExtraIdle;
                }
            }
            catch
            {
            }
            try
            {
                if (p.drafter != null && p.drafter.Drafted)
                {
                    b |= ExtraDrafted;
                }
            }
            catch
            {
            }
            try
            {
                if (p.jobs != null && p.jobs.curDriver != null && p.jobs.curDriver.asleep)
                {
                    b |= ExtraSleeping;
                }
            }
            catch
            {
            }
            // ---- 16 / 32：给"原版那一排按钮"用的两位（2026-12-09）--------------------------
            // 16 = 手上有没有真装备。镜像端拿它决定装/不装、摘/不摘（见 PawnStatePacket 的 MirrorGear）。
            // 32 = 开火模式。图主说"这个人现在是不是火力全开"，镜像端的 toggle 照着画。
            try
            {
                if (p.equipment != null && p.equipment.Primary != null)
                {
                    b |= ExtraArmed;
                }
            }
            catch
            {
            }
            try
            {
                if (p.drafter != null && p.drafter.FireAtWill)
                {
                    b |= ExtraFireAtWill;
                }
            }
            catch
            {
            }
            return b;
        }

        /// <summary>tile -> 观看端上"我们给他补了 LayDown job"的人（本地 id -> 床 id）。</summary>
        private static readonly Dictionary<int, int> BedJobs = new Dictionary<int, int>();

        /// <summary>
        /// 床上的人：原版不靠"存了个占用者"来画，靠 RestUtility.CurrentBed 推
        /// （RimWorld\RestUtility.cs：Spawned + CurJob != null + 姿态是躺床 + 那一格上真有床），
        /// 床的占用者也一样，是 GetCurOccupant 从睡觉格里推导出来的（Building_Bed.cs:667）。
        /// 所以这里只要给他一个原版的 LayDown job，指着那张床，床那头就认得他、被子那层也画得出来。
        /// 不跑 AI：这个 job 只是状态，镜像图上不 tick 也没关系。
        /// </summary>
        private static void ApplyBedList(int tile, Dictionary<int, int> bedPairs)
        {
            try
            {
                Dictionary<int, Pawn> table = PawnsOf(tile);
                if (table == null)
                {
                    return;
                }
                Map map = MirrorAt(tile);
                if (map == null)
                {
                    return;
                }
                // 先撤掉这一包里"已经不在床上"的那些人。
                List<int> stale = null;
                foreach (KeyValuePair<int, int> pair in BedJobs)
                {
                    if (bedPairs != null && bedPairs.ContainsKey(pair.Key))
                    {
                        continue;
                    }
                    Pawn p;
                    if (table.TryGetValue(pair.Key, out p) && p != null && !p.Destroyed && p.Spawned)
                    {
                        if (p.jobs != null && p.CurJob != null && p.CurJob.def == JobDefOf.LayDown)
                        {
                            // 同步写入，必须挂抑制开关：S1 新加了 StartJob/StopAll 的拦截
                            // （PawnOrder），这是"图主说他已经不在床上了"，不是玩家点的操作。
                            // 不包的话这里每包都会把一条命令发回图主，两边对着打
                            // （同 PawnOrderService.SuppressLocalIntercepts 的注释，同一个开关）。
                            bool oldSuppress = PawnOrderService.SuppressLocalIntercepts;
                            PawnOrderService.SuppressLocalIntercepts = true;
                            try
                            {
                                p.jobs.StopAll();
                            }
                            finally
                            {
                                PawnOrderService.SuppressLocalIntercepts = oldSuppress;
                            }
                        }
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
                        BedJobs.Remove(stale[i]);
                    }
                }
                if (bedPairs == null || bedPairs.Count == 0)
                {
                    return;
                }
                foreach (KeyValuePair<int, int> pair in bedPairs)
                {
                    Pawn p;
                    if (!table.TryGetValue(pair.Key, out p) || p == null || p.Destroyed || !p.Spawned)
                    {
                        continue;
                    }
                    int already;
                    if (BedJobs.TryGetValue(pair.Key, out already) && already == pair.Value &&
                        p.CurJob != null && p.CurJob.def == JobDefOf.LayDown)
                    {
                        continue;
                    }
                    // 线上传的是原版编号，镜像图上这些东西都被重编号过（MapMirror 的 offset），
                    // 所以找的时候要加回去 —— 和 2909 行那边同一个口径。
                    int bedOffset = MapMirror.OffsetOf(map);
                    Thing bedThing = FindThingById(map, pair.Value + bedOffset);
                    Building_Bed bed = bedThing as Building_Bed;
                    if (bed == null || !bed.Spawned)
                    {
                        continue;
                    }
                    try
                    {
                        Job job = JobMaker.MakeJob(JobDefOf.LayDown, p.Position, bed);
                        // 同步写入，必须挂抑制开关（S1 新加的 StartJob 拦截）：
                        // 这就是本文件上面那段注释说的"给他一个原版的 LayDown job 指着那张床"——
                        // 是**照抄图主的结果**，不是玩家下的令。不包的话 PawnOrder 会把它当成一次
                        // 玩家操作，每包发一条命令回图主，两边每 16 ms 对着打。
                        bool oldSuppress = PawnOrderService.SuppressLocalIntercepts;
                        PawnOrderService.SuppressLocalIntercepts = true;
                        try
                        {
                            p.jobs.StartJob(job, JobCondition.InterruptForced);
                        }
                        finally
                        {
                            PawnOrderService.SuppressLocalIntercepts = oldSuppress;
                        }
                        BedJobs[pair.Key] = pair.Value;
                        _bedJobs++;
                    }
                    catch (Exception be)
                    {
                        RimLog.Warning(Prefix + " mirror stream: bed job failed id=" + pair.Key + ": " + be.Message);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror stream: bed list failed: " + e.Message);
            }
        }

        private static int _bedJobs;

        /// <summary>
        /// 容器里的人（运输舱、柜子……）：把人从地图上摘掉、塞进同一个容器的 ThingOwner 里，
        /// 和原版一样由容器去画他。容器在这边不存在就算了（那就继续按"不在图上"收着）。
        /// </summary>
        private static void ApplyContainerList(int tile, Dictionary<int, int> boxPairs)
        {
            try
            {
                if (boxPairs == null || boxPairs.Count == 0)
                {
                    return;
                }
                Dictionary<int, Pawn> table = PawnsOf(tile);
                Map map = MirrorAt(tile);
                if (table == null || map == null)
                {
                    return;
                }
                foreach (KeyValuePair<int, int> pair in boxPairs)
                {
                    Pawn p;
                    if (!table.TryGetValue(pair.Key, out p) || p == null || p.Destroyed)
                    {
                        continue;
                    }
                    Thing box = FindThingById(map, pair.Value + MapMirror.OffsetOf(map));
                    if (box == null)
                    {
                        continue;
                    }
                    ThingOwner inner = (box as IThingHolder) != null
                        ? ((IThingHolder)box).GetDirectlyHeldThings()
                        : null;
                    if (inner == null || inner.Contains(p))
                    {
                        continue;
                    }
                    try
                    {
                        ThingOwner old = p.holdingOwner;
                        if (old != null)
                        {
                            old.Remove(p);
                        }
                        if (p.Spawned)
                        {
                            p.DeSpawn();
                        }
                        Motions.Remove(p.thingIDNumber);
                        if (inner.TryAdd(p))
                        {
                            _boxedPawns++;
                        }
                    }
                    catch (Exception ce)
                    {
                        RimLog.Warning(Prefix + " mirror stream: container apply failed: " + ce.Message);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " mirror stream: container list failed: " + e.Message);
            }
        }

        private static int _boxedPawns;

        private static byte Flags(Pawn p)        {
            byte f = 0;
            if (p.Downed)
            {
                f |= FlagDowned;
            }
            if (p.CarriedBy != null || (p.ParentHolder != null && p.ParentHolder is Pawn_CarryTracker))
            {
                f |= FlagCarried;
            }
            if (p.Spawned)
            {
                f |= FlagSpawned;
            }
            if (p.IsPrisoner)
            {
                f |= FlagPrisoner;
            }
            return f;
        }
    }
}
