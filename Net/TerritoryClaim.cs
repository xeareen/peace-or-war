using System;
using System.Collections.Generic;
using System.Text;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 领地认领：玩家在世界地图上选一格 → 请求服务端 → 服务端校验 → 建据点 → 广播。
    ///
    /// 口径（用户 2026-12 定的新架构）：**服务端权威**。客户端只能"请求"，校验和建点都在主机做；
    /// 客户端只负责算自己那张领地图。所以这里没有任何"本地先建、以后再同步"的路径 ——
    /// 主机说不行就是不行，主机说行才由主机建、主机广播。
    ///
    /// 复用现成的两条路，不另造：
    ///   - 建据点 + 广播：SettlementSync.HandleLandingReport（消息 14 的处理函数，主机会 CreateSettlement
    ///     再广播 IdSettlementAdded = 消息 15，接收端 HandleSettlementAdded 已经幂等、对没见过的派系
    ///     会先造替身）。所以"广播"这一步**不新增消息号**。
    ///   - 身份校验：PlayerFactionSync.PeerMayClaim（谁发的包，就必须是它自称的那个派系）。
    ///
    /// 号段 120–129 写在这个文件里，不碰 Messages.cs（那个文件并行有人改）：
    ///   120 IdClaimRequest  客户端 → 主机：我想认领这一格
    ///   121 IdClaimRejected 主机 → 该客户端：不行，原因在 Rule/Reason 里
    ///   122 IdClaimAccepted 主机 → 该客户端：成了（据点本身还是走消息 15 广播，这里只是给个正面答复）
    /// </summary>
    internal static class TerritoryClaim
    {
        private const string Prefix = "[PeaceOrWar]";

        // ---- 消息号（120–129 号段，只有本文件用）----------------------------------------
        internal const byte IdClaimRequest = Ids.ClaimRequest;     // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。
        internal const byte IdClaimRejected = Ids.ClaimRejected;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。
        internal const byte IdClaimAccepted = Ids.ClaimAccepted;   // 值的唯一来源是 Ids.cs，这里只是别名，别再改值。

        // ---- 数值常量：**全部待用户定**，下面的值只是占位 -------------------------------
        //
        // 为什么不自己拍：这些数直接决定"地图上能挤几家人"。用户明确要求不要拍。

        /// <summary>
        /// 两块玩家领地之间至少要隔多少世界地图格。**待用户定**。
        /// 参照：Landing.cs 的开局落点用的是 MinSettlementDistance = 3f（离任何栖身点至少 3 格），
        /// 这里给 5 是占位，比开局稍宽一点，别当成定论。
        /// </summary>
        internal const float MinTerritoryDistanceTiles = 5f;

        /// <summary>
        /// 最小距离要不要也管"同一个派系自己的两块地"。**待用户定**。
        /// true = 自己的两块前哨也得隔开（默认，和原版落点口径一致）。
        /// </summary>
        internal const bool MinDistanceAppliesToOwnTerritories = true;

        /// <summary>
        /// 一个派系最多认领几块领地。**待用户定**。0 = 不限（当前占位值）。
        /// </summary>
        internal const int MaxTerritoriesPerFaction = 0;

        /// <summary>
        /// 玩家没填名字时用的默认据点名。**待用户定**（可能要接本地化 key）。
        /// </summary>
        internal const string DefaultTerritoryName = "前哨";

        /// <summary>
        /// 一条认领请求最多等多久。超时只影响界面提示，不影响主机那边的判定
        /// （主机永远按"到的那一刻"的地图状态判）。
        /// </summary>
        internal const long ClaimTimeoutMs = 15000L;

        /// <summary>已经发出去、还在等答复的（地块 -> 发出时间）。挡住连点两次。</summary>
        private static readonly Dictionary<int, long> Pending = new Dictionary<int, long>();

        private static string _lastRule = "";

        /// <summary>
        /// 玩家选好一格之后调这个。客户端把它发给主机；主机自己就是权威，直接本地走一遍。
        /// 返回 true = 请求已经交出去（或已在本机判定），false = 连不上主机、什么也没发。
        /// </summary>
        internal static bool Request(int tileId, string name)
        {
            try
            {
                PlanetTile tile = new PlanetTile(tileId);
                if (!tile.Valid)
                {
                    Note("这个地块号不合法，认领没有发出去。", true);
                    RimLog.Error(Prefix + " territory claim: invalid tile=" + tileId);
                    return false;
                }
                int mine = FactionState.LocalFactionId();
                if (mine == 0)
                {
                    Note("还没确定你的派系，认领没有发出去。", true);
                    RimLog.Error(Prefix + " territory claim: local faction unknown, claim dropped tile=" + tileId);
                    return false;
                }
                // 连点两下别发两条：驳回/成功/超时都会把这条清掉。
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long since;
                if (Pending.TryGetValue(tileId, out since) && now - since < ClaimTimeoutMs)
                {
                    Note("这一格的认领已经在等答复了。", false);
                    RimLog.Message(Prefix + " territory claim: already pending tile=" + tileId);
                    return false;
                }
                Pending[tileId] = now;

                TerritoryClaimRequest req = new TerritoryClaimRequest
                {
                    FactionId = mine,
                    TileId = tileId,
                    Name = string.IsNullOrEmpty(name) ? DefaultTerritoryName : name,
                    PlayerName = Session.PlayerName,
                };
                if (Session.IsServer)
                {
                    // 主机：没有"转发给自己"这回事，直接走同一个处理函数（peer=null = 本机产生）。
                    HandleRequest(null, req);
                    return true;
                }
                if (!Session.IsClient || !Session.HandshakeOk)
                {
                    Pending.Remove(tileId);
                    Note("没连上主机，认领没有发出去。", true);
                    RimLog.Warning(Prefix + " territory claim: no host link, claim dropped tile=" + tileId);
                    return false;
                }
                Session.SendToHost(IdClaimRequest, req);
                RimLog.Message(Prefix + " territory claim: request sent tile=" + tileId +
                               " name=" + req.Name + " faction=" + mine);
                Note("已向主机请求认领地块 " + tileId + "，等答复。", false);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " territory claim request failed tile=" + tileId + ": " + e);
                return false;
            }
        }

        /// <summary>
        /// 主机：认领的唯一裁决点。校验通过才建点，建完由 SettlementSync 广播（消息 15）。
        /// peer == null 表示本机自己发起的请求（本地直调），身份校验一律放行（见 PeerMayClaim）。
        /// </summary>
        internal static void HandleRequest(NetPeer peer, TerritoryClaimRequest req)
        {
            try
            {
                if (req == null)
                {
                    return;
                }
                // 规则 0：发这条包的人，必须就是它自称的那个派系。
                // 不加这条：任何一端都能用别人的派系号去圈地。
                if (!PlayerFactionSync.PeerMayClaim(peer, req.FactionId))
                {
                    RimLog.Error(Prefix + " territory claim REJECTED rule=identity claimedFaction=" + req.FactionId +
                                 " tile=" + req.TileId);
                    Reject(peer, req, "identity", "请求方身份和自称的派系对不上。");
                    return;
                }
                if (!Session.IsServer && peer == null)
                {
                    // 客户端不该走到这里（Request 里已经分流），真走到了说明调用方用错了。
                    RimLog.Warning(Prefix + " territory claim: handled on a non-server with no peer, ignored tile=" + req.TileId);
                    return;
                }
                string rule;
                string why;
                if (!Validate(req.TileId, req.FactionId, out rule, out why))
                {
                    RimLog.Error(Prefix + " territory claim REJECTED rule=" + rule + " tile=" + req.TileId +
                                 " faction=" + req.FactionId + " why=" + why);
                    Reject(peer, req, rule, why);
                    return;
                }
                Accept(peer, req);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " territory claim handling failed tile=" + (req != null ? req.TileId : -1) + ": " + e);
            }
        }

        /// <summary>
        /// 认领校验。返回 false 时 rule 是**哪一条**没过（日志和回执都用这个字），
        /// why 是给玩家看的一句话。世界层的选点界面可以直接调它来提前变灰。
        /// </summary>
        internal static bool Validate(int tileId, int factionId, out string rule, out string why)
        {
            rule = "";
            why = "";
            try
            {
                // 规则 1：地块号有效。
                PlanetTile tile = new PlanetTile(tileId);
                if (!tile.Valid)
                {
                    rule = "tile";
                    why = "这个地块号不合法。";
                    return false;
                }
                if (Current.Game == null || Find.WorldObjects == null)
                {
                    rule = "noworld";
                    why = "世界还没加载好。";
                    return false;
                }
                // 规则 2：这一格还没有任何据点（归属）。已有的据点不管是谁的，都不许再认领。
                Settlement existing = Find.WorldObjects.SettlementAt(tile);
                if (existing != null)
                {
                    rule = "occupied";
                    why = "这一格已经有据点了（" + (existing.Faction != null ? existing.Faction.Name : "未知派系") + "）。";
                    return false;
                }
                // 规则 3：原版"新殖民地能不能落在这里"（地形、水面、已有世界物件、层限制……）。
                // 不自己写一套地形判断：原版这条函数就是开局落点用的那条，Landing.cs 也用它。
                StringBuilder reason = new StringBuilder();
                if (!TileFinder.IsValidTileForNewSettlement(tile, reason, false))
                {
                    rule = "vanilla";
                    why = reason.Length > 0 ? reason.ToString() : "这块地不能建据点。";
                    return false;
                }
                // 规则 4：和其它玩家领地的最小距离（数值见文件顶部的常量，**待用户定**）。
                float nearest = -1f;
                Settlement nearestAt = null;
                foreach (Settlement s in Find.WorldObjects.Settlements)
                {
                    if (s == null || s.Destroyed || s.Faction == null || !s.Tile.Valid)
                    {
                        continue;
                    }
                    if (!FactionState.IsPlayerFaction(s.Faction))
                    {
                        continue;
                    }
                    if (s.Tile.tileId == tileId)
                    {
                        rule = "occupied";
                        why = "这一格已经有玩家据点了。";
                        return false;
                    }
                    if (!MinDistanceAppliesToOwnTerritories && s.Faction.loadID == factionId)
                    {
                        continue;
                    }
                    float d = Find.WorldGrid.ApproxDistanceInTiles(tileId, s.Tile.tileId);
                    if (nearest < 0f || d < nearest)
                    {
                        nearest = d;
                        nearestAt = s;
                    }
                }
                if (nearestAt != null && nearest < MinTerritoryDistanceTiles)
                {
                    rule = "distance";
                    why = "离" + (nearestAt.Faction != null ? nearestAt.Faction.Name : "别人") + "的据点太近（" +
                          nearest.ToString("F1") + " 格，至少要 " + MinTerritoryDistanceTiles.ToString("F1") + " 格）。";
                    return false;
                }
                // 规则 5：每个派系能认领几块（数值见常量，0 = 不限，**待用户定**）。
                if (MaxTerritoriesPerFaction > 0)
                {
                    int owned = CountTerritories(factionId);
                    if (owned >= MaxTerritoriesPerFaction)
                    {
                        rule = "quota";
                        why = "你的领地已经到上限了（" + owned + "/" + MaxTerritoriesPerFaction + "）。";
                        return false;
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                rule = "threw";
                why = "校验时出错：" + e.Message;
                RimLog.Error(Prefix + " territory claim validation threw tile=" + tileId + ": " + e);
                return false;
            }
        }

        private static int CountTerritories(int factionId)
        {
            int n = 0;
            try
            {
                foreach (Settlement s in Find.WorldObjects.Settlements)
                {
                    if (s != null && !s.Destroyed && s.Faction != null && s.Faction.loadID == factionId)
                    {
                        n++;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " territory claim: territory count failed faction=" + factionId + ": " + e.Message);
            }
            return n;
        }

        /// <summary>
        /// 通过：建据点 + 广播。建点走 SettlementSync 已经写好的那条路（它内部 CreateSettlement +
        /// WorldSync 失效 + 广播 IdSettlementAdded），这里不重复实现一遍建世界物件。
        /// </summary>
        private static void Accept(NetPeer peer, TerritoryClaimRequest req)
        {
            try
            {
                Faction faction = FactionState.FindFaction(req.FactionId);
                if (faction == null)
                {
                    RimLog.Error(Prefix + " territory claim: faction " + req.FactionId +
                                 " is not in this world, cannot create the settlement tile=" + req.TileId);
                    Reject(peer, req, "faction", "主机这边没有你的派系，建不了据点。");
                    return;
                }
                int mapSize = 0;
                if (Find.World != null && Find.World.info != null)
                {
                    mapSize = Find.World.info.initialMapSize.x;
                }
                LandingReport report = new LandingReport
                {
                    FactionId = req.FactionId,
                    TileId = req.TileId,
                    Name = string.IsNullOrEmpty(req.Name) ? DefaultTerritoryName : req.Name,
                    MapSize = mapSize,
                    PlayerName = string.IsNullOrEmpty(req.PlayerName) ? Session.PlayerName : req.PlayerName,
                    PawnCount = 0,
                };
                // 这条函数会：查重（同地块已有就幂等跳过）→ CreateSettlement → WorldSync.Invalidate →
                // 广播 IdSettlementAdded（消息 15，所有端都会收到，包括提出请求的那一端）。
                SettlementSync.HandleLandingReport(peer, report);
                // 别只凭"调用没抛异常"就回成功：真去世界里看一眼据点是不是建出来了。
                // （HandleLandingReport 内部遇到查重/找不到派系会静默 return，那种情况不能算成功。）
                Settlement made = Find.WorldObjects != null
                    ? Find.WorldObjects.SettlementAt(new PlanetTile(req.TileId))
                    : null;
                if (made == null)
                {
                    RimLog.Error(Prefix + " territory claim: settlement was NOT created tile=" + req.TileId +
                                 " faction=" + req.FactionId + " — reporting the failure instead of claiming success");
                    Reject(peer, req, "create", "主机没能把据点建出来（世界状态没有变化）。");
                    return;
                }
                Pending.Remove(req.TileId);
                RimLog.Message(Prefix + " territory claim ACCEPTED tile=" + req.TileId +
                               " faction=" + req.FactionId + " name=" + made.Name +
                               " (settlement broadcast on id " + NetCodec.IdSettlementAdded + ")");
                Reply(peer, req, true, "", "");
                if (peer == null)
                {
                    Note("领地已建好：" + made.Name + "（地块 " + req.TileId + "）。", false);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " territory claim accept failed tile=" + req.TileId + ": " + e);
                Reject(peer, req, "threw", "建据点时出错：" + e.Message);
            }
        }

        private static void Reject(NetPeer peer, TerritoryClaimRequest req, string rule, string why)
        {
            _lastRule = rule ?? "";
            Reply(peer, req, false, rule, why);
        }

        /// <summary>
        /// 回话：主机自己发起的请求直接弹窗，别人的请求定向发回给那个 peer。
        /// 注意这里**不走广播**：认领结果只和发起人有关。
        /// </summary>
        private static void Reply(NetPeer peer, TerritoryClaimRequest req, bool ok, string rule, string why)
        {
            try
            {
                TerritoryClaimResult result = new TerritoryClaimResult
                {
                    TileId = req.TileId,
                    FactionId = req.FactionId,
                    Ok = ok,
                    Rule = rule ?? "",
                    Reason = why ?? "",
                    Name = req.Name ?? "",
                };
                if (peer != null)
                {
                    NetManager net = Session.Net;
                    if (net != null)
                    {
                        net.Send(peer, NetCodec.Pack(ok ? IdClaimAccepted : IdClaimRejected, result),
                                 DeliveryMethod.ReliableOrdered);
                    }
                    return;
                }
                // 本机自己发起：直接把结果交给同一套处理，界面提示就在那里。
                if (ok)
                {
                    HandleAccepted(result);
                }
                else
                {
                    HandleRejected(result);
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " territory claim reply failed tile=" + (req != null ? req.TileId : -1) + ": " + e);
            }
        }

        /// <summary>请求方：主机说成了。据点本身会随后由消息 15 建出来，这里只清等待、给一句提示。</summary>
        internal static void HandleAccepted(TerritoryClaimResult result)
        {
            try
            {
                if (result == null)
                {
                    return;
                }
                if (result.FactionId != FactionState.LocalFactionId())
                {
                    return;
                }
                Pending.Remove(result.TileId);
                RimLog.Message(Prefix + " territory claim accepted by host tile=" + result.TileId +
                               " name=" + (result.Name ?? ""));
                Note("领地认领成功：" + (string.IsNullOrEmpty(result.Name) ? ("地块 " + result.TileId) : result.Name) +
                     "。", false);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " territory claim accept handling failed: " + e);
            }
        }

        /// <summary>请求方：主机说不行。把"哪一条没过"直接写给玩家，不吞掉原因。</summary>
        internal static void HandleRejected(TerritoryClaimResult result)
        {
            try
            {
                if (result == null)
                {
                    return;
                }
                if (result.FactionId != FactionState.LocalFactionId())
                {
                    return;
                }
                Pending.Remove(result.TileId);
                RimLog.Warning(Prefix + " territory claim rejected by host tile=" + result.TileId +
                               " rule=" + (result.Rule ?? "") + " reason=" + (result.Reason ?? ""));
                Note("领地认领没成：" + (string.IsNullOrEmpty(result.Reason) ? "主机没给原因。" : result.Reason), true);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " territory claim reject handling failed: " + e);
            }
        }

        /// <summary>超时清理（主机/客户端都能调，纯本地）。认证界面用不到，留给世界层节流调用。</summary>
        internal static void Tick()
        {
            if (Pending.Count == 0)
            {
                return;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            List<int> gone = null;
            foreach (KeyValuePair<int, long> pair in Pending)
            {
                if (now - pair.Value < ClaimTimeoutMs)
                {
                    continue;
                }
                if (gone == null)
                {
                    gone = new List<int>();
                }
                gone.Add(pair.Key);
            }
            if (gone == null)
            {
                return;
            }
            for (int i = 0; i < gone.Count; i++)
            {
                Pending.Remove(gone[i]);
                RimLog.Warning(Prefix + " territory claim: no answer for tile=" + gone[i] +
                               " within " + (ClaimTimeoutMs / 1000) + "s (nothing was created on this end)");
                Note("地块 " + gone[i] + " 的认领请求没等到主机答复。据点**没有**建出来，可以再点一次。", true);
            }
        }

        /// <summary>换局 / 断线清表（由 Session.Shutdown 调，见交付说明）。</summary>
        internal static void Reset()
        {
            try
            {
                Pending.Clear();
                _lastRule = "";
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " territory claim reset failed: " + e.Message);
            }
        }

        /// <summary>上一条被驳回的原因（诊断用）。</summary>
        internal static string LastRule
        {
            get { return _lastRule; }
        }

        private static void Note(string text, bool bad)
        {
            try
            {
                Messages.Message(text, bad ? MessageTypeDefOf.RejectInput : MessageTypeDefOf.NeutralEvent, false);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " territory claim message failed: " + e.Message);
            }
        }
    }

    /// <summary>120：客户端的认领请求。FactionId 必须和连接背后的派系一致（主机校验）。</summary>
    public sealed class TerritoryClaimRequest
    {
        public int FactionId { get; set; }
        public int TileId { get; set; }
        public string Name { get; set; } = "";
        public string PlayerName { get; set; } = "";
    }

    /// <summary>121 / 122：主机对一条认领请求的答复。Rule 是没过的那一条校验的名字。</summary>
    public sealed class TerritoryClaimResult
    {
        public int TileId { get; set; }
        public int FactionId { get; set; }
        public bool Ok { get; set; }
        public string Rule { get; set; } = "";
        public string Reason { get; set; } = "";
        public string Name { get; set; } = "";
    }
}
