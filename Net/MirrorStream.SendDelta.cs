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
        // ---- "在不在图上"这个开关的减速（2026-12-03：治囚犯床上乱晃）----
        //
        // 对面抱人、放下、进出运输舱的时候，"在不在图上"会在相邻几包里跳一次。
        // 我们每跳一次就 DeSpawn / Spawn 一遍，画面上人就在两个位置之间闪。
        // 所以要求连续 SpawnFlipStreak 包都说同一个状态才真的收/摆，一次抖动不动画面。
        //
        // **2026-12-09：这个"3 包"必须跟间隔一起缩放。** 用户 12-03 定这条时是 50-60 包/秒，
        // 3 包 ≈ 48 ms。位置流改成按速度按钮档位之后（见 StateIntervalMs：第1档 16 ms、第4档 5 ms），
        // 同一个 3 包只剩 15-24 ms —— 等于把上一轮治"囚犯乱晃"的那道减速削弱了 2~3 倍。
        // 所以这里把它换算回**同一个时间窗**：48 ms / 当前间隔，最少 3 包。
        // 下面这个除法自己跟着 _stateEveryMs 走，换档表不用改这里（数字是 4 档各自的落点）：
        //   第1档 Paused(16 ms) → 3 包（和以前一字不差）  第2档 Normal(11 ms) → 4
        //   第3档 Fast(8 ms) → 6                          第4档 Superfast(5 ms) → 10
        private const int SpawnFlipStreakMs = 48;

        private static int SpawnFlipStreak
        {
            get
            {
                int n = (int)Math.Round(SpawnFlipStreakMs / (double)_stateEveryMs);
                return n < 3 ? 3 : n;
            }
        }

        /// <summary>pawn 本地编号 -> 连续收到"不在图上"的包数（收到"在图上"就归零）。</summary>
        private static readonly Dictionary<int, int> AwayStreak = new Dictionary<int, int>();

        private static int BumpStreak(Dictionary<int, int> dict, int id, bool increment)
        {
            if (!increment)
            {
                dict[id] = 0;
                return 0;
            }
            int n;
            if (!dict.TryGetValue(id, out n))
            {
                n = 0;
            }
            n++;
            if (dict.Count > 500)
            {
                dict.Clear();
            }
            dict[id] = n;
            return n;
        }

        // ---- 落地登记 + 死亡点名 + 视野丢失（2026-12-03 用户要求）----
        //
        // 用户口径：模拟图要能看出谁死了、谁被俘，人不能凭空消失；而且只要我派进去的人
        // 全部死光或全被俘，我这边就丢失这张图的视野，直接走撤图流程。
        //
        // 死人不在 mapPawns 里了（尸体是另一个东西），所以不能靠常规名单发现，
        // 必须由图主端保留"我派进去的这一批"的直接引用，逐个看状态：
        //   死了  → 点名（连发一小会儿防丢包），看图那端走原版死亡流程变成尸体
        //   被俘  → 常规名单里的一个开关位
        //   全死或全俘 → 另一条点名："你在这张图上已经没有活人了，丢视野"

        /// <summary>tile -> 进这张图时落地的人（图主端持有引用，死了也要能看出来）。</summary>
        private static readonly Dictionary<int, List<Pawn>> LandedRefs = new Dictionary<int, List<Pawn>>();

        /// <summary>tile -> (已经点名"死了"、还要重复几包的 id)。</summary>
        private static readonly Dictionary<int, Dictionary<int, int>> PendingDead =
            new Dictionary<int, Dictionary<int, int>>();

        /// <summary>tile -> 已经喊过"丢视野"没有（只喊一次，重复几包）。</summary>
        private static readonly Dictionary<int, int> VisionLostLeft = new Dictionary<int, int>();

        /// <summary>
        /// tile -> 什么时候真的把这张图撤掉（毫秒时间戳）。
        /// 用户 2026-12-03 定：**因为全员阵亡或被俘**而丢视野时，先等 2 秒、右边弹一封信，
        /// 别让人一脸懵地看着地图突然消失。自己点撤退导致的撤图不走这条路，所以没有这封信。
        /// </summary>
        private static readonly Dictionary<int, long> PendingVisionDrops = new Dictionary<int, long>();

        private const long VisionDropDelayMs = 2000L;

        /// <summary>图主说我没活人了：排一个 2 秒后的撤图 + 一封信。重复包只排一次。</summary>
        private static void ScheduleVisionDrop(int tile)
        {
            if (tile < 0 || PendingVisionDrops.ContainsKey(tile))
            {
                return;
            }
            PendingVisionDrops[tile] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + VisionDropDelayMs;
            RimLog.Message(Prefix + " mirror stream: nobody of mine is alive or free on tile=" + tile +
                           " - dropping it in " + (VisionDropDelayMs / 1000) + "s (letter first)");
        }

        private static void TickPendingVisionDrops(long nowMs)
        {
            if (PendingVisionDrops.Count == 0)
            {
                return;
            }
            List<int> due = null;
            foreach (KeyValuePair<int, long> pair in PendingVisionDrops)
            {
                if (nowMs >= pair.Value)
                {
                    if (due == null)
                    {
                        due = new List<int>();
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
                int tile = due[i];
                PendingVisionDrops.Remove(tile);
                DropWipedOut(tile);
            }
        }

        /// <summary>全军覆没的收尾：撤图，然后在右边留一封信。</summary>
        private static void DropWipedOut(int tile)
        {
            int mine = 0;
            Dictionary<int, Pawn> table;
            if (PawnsByTile.TryGetValue(tile, out table) && table != null)
            {
                int local = FactionState.LocalFactionId();
                foreach (KeyValuePair<int, Pawn> pair in table)
                {
                    Pawn p = pair.Value;
                    if (p != null && p.Faction != null && p.Faction.loadID == local)
                    {
                        mine++;
                    }
                }
            }
            DropMirrorAt(tile);
            try
            {
                string who = mine > 0 ? (mine + " 个人") : "你派过去的人";
                Find.LetterStack.ReceiveLetter(
                    "你的部队全军覆没",
                    who + "在那边全部阵亡或被俘了。这张图（地块 " + tile + "）已经从你的地图列表里撤掉。\n\n" +
                    "阵亡的人回不来了；被俘的人还在对方手里，以后能不能跑出来看他们自己。",
                    LetterDefOf.NegativeEvent,
                    new LookTargets(new PlanetTile(tile)));
            }
            catch (Exception le)
            {
                RimLog.Warning(Prefix + " wiped-out letter failed tile=" + tile + ": " + le.Message);
            }
            RimLog.Message(Prefix + " mirror stream: wiped out on tile=" + tile + " (pawns=" + mine +
                           ") - map dropped after the 2 s delay");
        }

        /// <summary>
        /// 这一批人死时的伤害类型（原版 DamageDef 的名字）。只传类型，不传伤害数值 ——
        /// 原版的死亡信文字只用到 dinfo.Def（Verse\HealthUtility.cs GetDiedLetterText：
        /// dinfo.HasValue 时直接返回 dinfo.Value.Def.deathMessage），所以传类型就够写出死因。
        /// </summary>
        private static readonly Dictionary<int, string> DeathCauseOf =
            new Dictionary<int, string>();

        private static bool IsTrackedLanded(Pawn p)
        {
            if (p == null)
            {
                return false;
            }
            foreach (KeyValuePair<int, List<Pawn>> pair in LandedRefs)
            {
                List<Pawn> list = pair.Value;
                if (list == null)
                {
                    continue;
                }
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] == p)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>OwnerDiag 的 Pawn.Kill 钩子调这里：记下我们放进去的人是怎么死的。</summary>
        internal static void NoteDeathCause(Pawn p, DamageInfo? dinfo)
        {
            try
            {
                if (p == null || !IsTrackedLanded(p))
                {
                    return;
                }
                string def = "";
                if (dinfo.HasValue && dinfo.Value.Def != null)
                {
                    def = dinfo.Value.Def.defName;
                }
                if (string.IsNullOrEmpty(def))
                {
                    return;
                }
                if (DeathCauseOf.Count > 500)
                {
                    DeathCauseOf.Clear();
                }
                DeathCauseOf[p.thingIDNumber] = def;
            }
            catch
            {
            }
        }

        /// <summary>图主端：MapTransfer 把人 spawn 到图上之后调一次。</summary>
        internal static void RegisterLanded(int tile, List<Pawn> landed)
        {
            try
            {
                if (tile < 0 || landed == null || landed.Count == 0)
                {
                    return;
                }
                List<Pawn> list;
                if (!LandedRefs.TryGetValue(tile, out list))
                {
                    list = new List<Pawn>();
                    LandedRefs[tile] = list;
                }
                for (int i = 0; i < landed.Count; i++)
                {
                    Pawn p = landed[i];
                    if (p != null && !p.Destroyed && !list.Contains(p))
                    {
                        list.Add(p);
                    }
                }
                RimLog.Message(Prefix + " mirror stream: landed tracked tile=" + tile +
                               " added=" + landed.Count + " total=" + list.Count);
            }
            catch
            {
            }
        }

        /// <summary>
        /// 图主端：这几个"落地的人"不算死了 —— 是这次进图被取消了（MapEnter.AbortEntry）。
        /// 从名单里划掉，否则下一包会把他们当成"死了"告诉对面，对面那边人其实还在自己队伍里。
        /// </summary>
        internal static void ForgetLanded(int tile, List<Pawn> gone)
        {
            try
            {
                if (tile < 0 || gone == null || gone.Count == 0)
                {
                    return;
                }
                List<Pawn> list;
                if (!LandedRefs.TryGetValue(tile, out list) || list == null)
                {
                    return;
                }
                for (int i = 0; i < gone.Count; i++)
                {
                    list.Remove(gone[i]);
                }
            }
            catch
            {
            }
        }

        /// <summary>这一包要点的"死了的那几个"，以及"你该丢视野了"那个开关。</summary>
        private static void BuildDeathAndVision(int tile, out List<int> deadIds, out bool visionLost)
        {
            deadIds = null;
            visionLost = false;
            List<Pawn> list;
            if (!LandedRefs.TryGetValue(tile, out list) || list == null || list.Count == 0)
            {
                return;
            }
            Dictionary<int, int> pending;
            if (!PendingDead.TryGetValue(tile, out pending))
            {
                pending = new Dictionary<int, int>();
                PendingDead[tile] = pending;
            }
            int aliveOrFree = 0;
            for (int i = 0; i < list.Count; i++)
            {
                Pawn p = list[i];
                if (p == null || p.Destroyed)
                {
                    continue;
                }
                if (p.Dead || p.Corpse != null)
                {
                    if (!pending.ContainsKey(p.thingIDNumber))                    {
                        pending[p.thingIDNumber] = RemovalRepeat;
                        RimLog.Message(Prefix + " mirror stream: landed pawn died, telling viewers id=" +
                                       p.thingIDNumber + " who=" + (p.LabelShort ?? "?") + " tile=" + tile);
                    }
                    continue;
                }
                // 用户口径：全员死光或被俘就丢视野。
                if (!p.IsPrisoner)
                {
                    aliveOrFree++;
                }
            }
            if (aliveOrFree == 0)
            {
                int left;
                if (!VisionLostLeft.TryGetValue(tile, out left))
                {
                    left = RemovalRepeat;
                    RimLog.Message(Prefix + " mirror stream: nobody of theirs is alive or free on tile=" +
                                   tile + " — telling viewers to drop the map");
                }
                if (left > 0)
                {
                    visionLost = true;
                    VisionLostLeft[tile] = left - 1;
                }
            }
            if (pending.Count > 0)
            {
                deadIds = new List<int>(pending.Keys);
                List<int> dead = null;
                foreach (int id in new List<int>(pending.Keys))
                {
                    int l = pending[id] - 1;
                    if (l <= 0)
                    {
                        if (dead == null)
                        {
                            dead = new List<int>();
                        }
                        dead.Add(id);
                    }
                    else
                    {
                        pending[id] = l;
                    }
                }
                if (dead != null)
                {
                    for (int i = 0; i < dead.Count; i++)
                    {
                        pending.Remove(dead[i]);
                    }
                }
            }
        }

        private static void SendDelta(int tile, Map map)
        {
            HashSet<int> terrainCells;
            TerrainCells.TryGetValue(tile, out terrainCells);
            HashSet<int> spawnIds;
            BuildingSpawnIds.TryGetValue(tile, out spawnIds);
            List<int> deathIds;
            BuildingDeathIds.TryGetValue(tile, out deathIds);
            int terrainCount = terrainCells != null ? terrainCells.Count : 0;
            int spawnCount = spawnIds != null ? spawnIds.Count : 0;
            int deathCount = deathIds != null ? deathIds.Count : 0;
            // 门是**全量**发（不是"只发变化"）：一个基地通常几十扇门，全量最省事，也不会漏掉
            // "同一次 delta 里先开又关"这种改了两回的状态。代价是这张图只要还有一扇门，
            // 每 500 ms 就有一个 delta 包 —— 所以下面那行日志必须节流。
            List<DoorWire> doors = CollectDoors(map);
            int doorCount = doors != null ? doors.Count : 0;
            if (terrainCount == 0 && spawnCount == 0 && deathCount == 0 && doorCount == 0)
            {
                return;
            }
            List<KeyValuePair<int, string>> terrain = new List<KeyValuePair<int, string>>(terrainCount);
            if (terrainCells != null)
            {
                foreach (int index in terrainCells)
                {
                    IntVec3 cell = map.cellIndices.IndexToCell(index);
                    TerrainDef def = map.terrainGrid.TerrainAt(cell);
                    if (def != null)
                    {
                        terrain.Add(new KeyValuePair<int, string>(index, def.defName));
                    }
                }
            }
            List<Thing> spawns = new List<Thing>(spawnCount);
            if (spawnIds != null)
            {
                foreach (int id in spawnIds)
                {
                    Thing t = FindThingById(map, id);
                    if (t != null && !t.Destroyed && t.Spawned)
                    {
                        spawns.Add(t);
                    }
                }
            }
            List<int> deaths = deathIds != null ? new List<int>(deathIds) : new List<int>(0);

            // 只清这张图的桶：别的图攒的东西还在等它自己那一轮。
            TerrainCells.Remove(tile);
            BuildingSpawnIds.Remove(tile);
            BuildingDeathIds.Remove(tile);

            if (terrain.Count == 0 && spawns.Count == 0 && deaths.Count == 0 && doorCount == 0)
            {
                return;
            }
            byte[] body;
            using (MemoryStream ms = new MemoryStream(64 + terrain.Count * 24))
            {
                using (BinaryWriter w = new BinaryWriter(ms))
                {
                    w.Write(tile);
                    w.Write(terrain.Count);
                    for (int i = 0; i < terrain.Count; i++)
                    {
                        w.Write(terrain[i].Key);
                        w.Write(terrain[i].Value ?? "");
                    }
                    w.Write(spawns.Count);
                    for (int i = 0; i < spawns.Count; i++)
                    {
                        Thing t = spawns[i];
                        w.Write((short)t.Position.x);
                        w.Write((short)t.Position.z);
                        w.Write((byte)t.Rotation.AsInt);
                        w.Write(t.def.defName ?? "");
                        // 材质必须一起发。只发"是墙"不发"铀墙还是木墙"，观看端就只能造成默认材质，
                        // 于是铀墙变木墙；更糟的是 madeFromStuff 的东西没有 stuff 时渲染链会空引用
                        // （2026-12-04 17:2x 那局 OverlayDrawer.DrawAllOverlays 每帧 NRE 几千条）。
                        w.Write(t.Stuff != null && t.Stuff.defName != null ? t.Stuff.defName : "");
                        w.Write(t.thingIDNumber);
                    }
                    w.Write(deaths.Count);
                    for (int i = 0; i < deaths.Count; i++)
                    {
                        w.Write(deaths[i]);
                    }
                    // 门：全量，**必须排在 spawn 之后**。同一包里刚生成的门，得先有东西可找，
                    // 才能把开关状态按上去；顺序反了，这一包刚生成的门的开关就还是默认的关着。
                    w.Write(doorCount);
                    for (int i = 0; i < doorCount; i++)
                    {
                        w.Write(doors[i].Id);
                        w.Write((byte)(doors[i].Open ? 1 : 0));
                        w.Write((short)doors[i].TicksSinceOpen);
                    }
                }
                body = ms.ToArray();
            }
            SendToViewers(tile, NetCodec.Pack(NetCodec.IdMirrorDelta, body), DeliveryMethod.ReliableOrdered);
            _deltaSent++;
            // 门全量发之后，"没别的事"的图也会每 500 ms 走一次这条路 —— 这行日志必须节流，
            // 否则一局下来全被它刷满。门数量一变就立刻打，方便核对"到底带上了几扇"。
            long nowLog = NowMs();
            if (doorCount != _lastDeltaLogDoors || nowLog - _lastDeltaLogMs >= 10000L)
            {
                _lastDeltaLogMs = nowLog;
                _lastDeltaLogDoors = doorCount;
                RimLog.Message(Prefix + " mirror delta sent tile=" + tile + " terrain=" + terrain.Count +
                               " spawns=" + spawns.Count + " deaths=" + deaths.Count +
                               " doors=" + doorCount + " bytes=" + body.Length);
            }
        }

        private static Thing FindThingById(Map map, int id)
        {
            List<Thing> things = map.listerThings.AllThings;
            for (int i = 0; i < things.Count; i++)
            {
                Thing t = things[i];
                if (t != null && t.thingIDNumber == id)
                {
                    return t;
                }
            }
            return null;
        }

        /// <summary>
        /// 给"按地块推流"的新通道用（伤病/心情/社交/工作/地图增量这几条）。
        /// 图主是客户端时：整包交给主机，由主机按观看名单转发。
        /// 图主是主机时：直接按 ViewersByTile 逐个发，没人看就不发。
        /// </summary>
        internal static void RelayPayload(int tile, byte id, object message, DeliveryMethod method)
        {
            if (tile < 0 || message == null)
            {
                return;
            }
            try
            {
                byte[] packet = NetCodec.Pack(id, message);
                SendToViewers(tile, packet, method);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " relay payload id=" + id + " failed: " + e.Message);
            }
        }

        /// <summary>
        /// 90 号大包（Net\PawnStatePacket.cs）用的转发：body 已经是编好的二进制，
        /// 这里只贴消息号，不走 NetCodec 的 JSON 那条路 —— 10 Hz × 每条都要序列化一次太贵。
        /// 发法跟 RelayPayload 完全一致：我是主机就按 ViewersByTile 单发，我是客户端就交给主机。
        /// </summary>
        internal static void RelayBody(int tile, byte id, byte[] body, DeliveryMethod method)
        {
            if (tile < 0 || body == null)
            {
                return;
            }
            try
            {
                SendToViewers(tile, NetCodec.Pack(id, body), method);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " relay body id=" + id + " failed: " + e.Message);
            }
        }

        /// <summary>
        /// 主机转发别人家图主发来的二进制包：按 tile 发给正在看这块地的人（不发给主机自己 ——
        /// 主机自己在看的话，调用方已经本地应用过了，和 RelayToViewersOf 一个口径）。
        /// </summary>
        internal static void RelayBodyToViewersOf(int tile, NetPeer from, byte id, byte[] body, DeliveryMethod method)
        {
            if (body == null)
            {
                return;
            }
            RelayToViewers(tile, from, NetCodec.Pack(id, body), method);
        }

        private static void SendToViewers(int tile, byte[] packet, DeliveryMethod method)
        {            if (packet == null || tile < 0)
            {
                return;
            }
            if (!Session.IsServer)
            {
                // 图主是客户端：它只连得上主机，所以照旧发一份给主机，由主机按观看名单转发。
                Session.SendToHostRaw(packet, method);
                return;
            }
            NetManager net = Session.Net;
            if (net == null)
            {
                return;
            }
            HashSet<int> set;
            if (!ViewersByTile.TryGetValue(tile, out set) || set == null || set.Count == 0)
            {
                // 没人看这块地就不发 —— 这就是"按收件人单独发"对带宽的全部意义。
                _viewerPacketsSkipped++;
                return;
            }
            int local = FactionState.LocalFactionId();
            foreach (int factionId in set)
            {
                if (factionId == local)
                {
                    continue;
                }
                NetPeer target;
                if (!PlayerFactionSync.TryGetPeerForFaction(factionId, out target))
                {
                    continue;
                }
                net.Send(target, packet, method);
                _viewerPacketsSent++;
            }
        }

        private static int _viewerPacketsSent;
        private static int _viewerPacketsSkipped;

        /// <summary>
        /// 主机转发别人家地图的状态包：只看包体头 4 字节里的 tile，发给"正在看这块地"的那些人。
        /// 之前这里是无条件 BroadcastWith —— 三个人在线时，一个人看 B 的图，C 也在收。
        /// </summary>
        internal static void RelayToViewersOf(byte[] body, NetPeer from, byte id, DeliveryMethod method)
        {
            if (body == null || body.Length < 4 || !Session.IsServer)
            {
                return;
            }
            int tile = BitConverter.ToInt32(body, 0);
            RelayToViewers(tile, from, NetCodec.Pack(id, body), method);
        }

        private static void RelayToViewers(int tile, NetPeer from, byte[] packet, DeliveryMethod method)
        {
            if (packet == null)
            {
                return;
            }
            NetManager net = Session.Net;
            if (net == null)
            {
                return;
            }
            HashSet<int> set;
            if (!ViewersByTile.TryGetValue(tile, out set) || set == null || set.Count == 0)
            {
                _relayDropped++;
                if (_relayDropped % 300 == 1)
                {
                    RimLog.Warning(Prefix + " mirror relay: no viewer registered for tile=" + tile +
                                   " (dropped " + _relayDropped + ")");
                }
                return;
            }
            int local = FactionState.LocalFactionId();
            foreach (int factionId in set)
            {
                if (factionId == local)
                {
                    // 主机自己在看：上面 Session 已经本地 Apply 过，这里不能再发给自己。
                    continue;
                }
                NetPeer target;
                if (!PlayerFactionSync.TryGetPeerForFaction(factionId, out target))
                {
                    continue;
                }
                if (from != null && target == from)
                {
                    continue;
                }
                net.Send(target, packet, method);
                _relaySent++;
            }
        }

        private static int _relayDropped;
        private static int _relaySent;

        // ---- 标记回显（designation echo）-----------------------------------------------
        //
        // 缺口（用户 2026-12-03 要求"进去跟自己家一模一样"）：A 在 B 的镜像图上框选砍伐，
        // 消息在 B 的**真图**上落地了，但 A 自己的镜像图一点变化都没有 —— 红叉要等整张图
        // 重传才出现。原因不是消息丢了，是这条消息只有"往上走"的那一半，图主落地之后
        // 没有任何东西往回走。
        //
        // 补法：图主落地成功后，把这条标记**按观看名单**回显给正在看这张图的人。
        // 只发给 ViewersByTile 里登记过的人：没在看这张图的人手上根本没有那张镜像图，
        // 发过去也落不了地，纯白占带宽（这张表就是 52/53 那两条流一直在用的那张）。
        //
        // 包里放的是**图主的原始 id**，不是观看方的号：镜像图上的东西按地块重编过号
        // （MapMirror.RenumberThings，原始 + offset），每个观看者的 offset 只有它自己知道，
        // 所以换算在观看端做（DesignationSync.ApplyEcho）。
        //
        // Kind 必须是 echo-add / echo-remove：用 add/remove 的话，观看端收到会当成一条
        // 新命令再往图主那边发一次，两边对着打。

        /// <summary>这块地现在有没有人在看。没人看就不必为了回显去序列化消息。</summary>
        internal static bool HasViewers(int tile)
        {
            try
            {
                HashSet<int> set;
                return tile >= 0 && ViewersByTile.TryGetValue(tile, out set) && set != null && set.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 图主端：把一条已经落在真图上的标记回显给正在看这张图的人。
        /// 图主是主机时按观看名单逐个发（SendToViewers 就是 52/53 在用的那条单发路径）；
        /// 图主是客户端时它只认得主机这一条连接，所以发给主机，由主机按同一张名单转发
        /// （见 RelayDesignationEcho）—— 图主根本不知道还有哪些人在看。
        /// </summary>
        internal static void SendDesignationEchoToViewers(DesignationSyncMessage d)
        {
            try
            {
                if (d == null || d.TileId < 0 || string.IsNullOrEmpty(d.Kind))
                {
                    return;
                }
                if (!HasViewers(d.TileId))
                {
                    return;
                }
                byte[] packet = NetCodec.Pack(NetCodec.IdDesignationSync, d);
                if (!Session.IsServer)
                {
                    Session.SendToHostRaw(packet, DeliveryMethod.ReliableOrdered);
                    return;
                }
                SendToViewers(d.TileId, packet, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation echo: send failed tile=" + (d != null ? d.TileId : -1) +
                             ": " + e.Message);
            }
        }

        /// <summary>
        /// 主机端：图主是客户端时，回显先到主机，由主机转给"正在看这块地"的其他人。
        /// RelayToViewers 会跳过来源（图主自己不看自己的图）和本机（本机也在看的话，
        /// 由 DesignationSync 在本地落一份，不再自己给自己发包）。
        /// </summary>
        internal static void RelayDesignationEcho(DesignationSyncMessage d, NetPeer from)
        {
            try
            {
                if (d == null || d.TileId < 0)
                {
                    return;
                }
                RelayToViewers(d.TileId, from, NetCodec.Pack(NetCodec.IdDesignationSync, d),
                               DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation echo: relay failed tile=" + d.TileId + ": " + e.Message);
            }
        }

        /// <summary>
        /// 图主端：把攒好的一批标记（id 69）回显给正在看这张图的人。
        /// 出口和逐条版完全一样：SendToViewers 里面已经分了两种身份 —— 图主是主机就按观看名单
        /// 逐个单发，图主是客户端就只发给主机再由主机转发（图主不认识其他观看者）。
        /// 一条批顶两千条逐条消息，这就是这次改动的全部意义。
        /// </summary>
        internal static void SendDesignationBatchToViewers(DesignationBatch b)
        {
            try
            {
                if (b == null || b.TileId < 0 || string.IsNullOrEmpty(b.Kind) || string.IsNullOrEmpty(b.DefName))
                {
                    return;
                }
                if ((b.ThingIds == null || b.ThingIds.Length == 0) &&
                    (b.CellIndices == null || b.CellIndices.Length == 0))
                {
                    return;
                }
                if (!HasViewers(b.TileId))
                {
                    return;
                }
                SendToViewers(b.TileId, NetCodec.Pack(NetCodec.IdDesignationBatch, b),
                              DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation batch: send failed tile=" + (b != null ? b.TileId : -1) +
                             ": " + e.Message);
            }
        }

        /// <summary>
        /// 主机端：图主是客户端时，一批标记先到主机，由主机转给"正在看这块地"的其他人。
        /// RelayToViewers 会跳过来源（图主自己不看自己的图）和本机（本机也在看的话由
        /// DesignationSync.ApplyBatchEcho 在本地落一份，不再自己给自己发包）。
        /// </summary>
        internal static void RelayDesignationBatch(DesignationBatch b, NetPeer from)
        {
            try
            {
                if (b == null || b.TileId < 0)
                {
                    return;
                }
                RelayToViewers(b.TileId, from, NetCodec.Pack(NetCodec.IdDesignationBatch, b),
                               DeliveryMethod.ReliableOrdered);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " designation batch: relay failed tile=" + b.TileId + ": " + e.Message);
            }
        }

        /// <summary>
        /// 观看端：我这边这张**镜像**图（没有就 null）。绝不返回真图 —— 回显只能落在镜像上，
        /// 落到真图上就是同一条标记执行两遍。MirrorAt 顺手会验一次这张图还活着（撤图/读档后清引用）。
        /// </summary>
        internal static Map MirrorMapAt(int tile)
        {
            try
            {
                if (tile < 0)
                {
                    return null;
                }
                Map map = MirrorAt(tile);
                return map != null && MapMirror.IsMirror(map) ? map : null;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " designation echo: mirror lookup failed tile=" + tile + ": " + e.Message);
                return null;
            }
        }

        private static void Summarize()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastSummaryMs < 10000L)
            {
                return;
            }
            _lastSummaryMs = now;
            // 这两个新计数是"按收件人单发"的验收口子：packets 应随观看人数涨，
            // skipped 在没人看某块地时涨 —— 它涨说明没有再把别人家的图发给所有人。
            RimLog.Message(Prefix + " mirror stream sent: state=" + _stateSent + " delta=" + _deltaSent +
                           " watched=" + WatchedTiles.Count + " ignoredHooks=" + _ignoredHookCalls +
                           " perViewer=" + _viewerPacketsSent + " relayed=" + _relaySent +
                           " skippedNoViewer=" + _viewerPacketsSkipped + " relayDropped=" + _relayDropped +
                           // 生命体征：发出去的记录数 / 摘要数 / 因为超编没带上的血条数 / 观看端收到的记录数。
                           " vitals=" + _vitalSent + " notes=" + _noteSent +
                           " vitalsSkipped=" + _vitalSkipped + " vitalsApplied=" + _vitalApplied +
                           " vitalMotes=" + _vitalMotesSpawned);
        }
    }
}
