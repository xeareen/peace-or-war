using System;
using System.Collections.Generic;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;
using Verse.AI.Group;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 「回家 / 撤退」这一条命令链。
    ///
    /// 为什么必须在图主端执行：抵达的部队只活在**图主**那张图上（那边才算），发命令的这一端只有
    /// 一张冻结的镜像图，pawn 不 tick、job 不跑。所以 A 点按钮 → 消息经主机转给图主 → 图主给
    /// 真实 pawn 派 job。
    ///
    /// 玩法口径（用户 2026-12-03 定）：
    ///   home    —— 访客回家：所有人走向离图口、离开地图，正常步速。
    ///   retreat —— 进攻方撤退：所有人立刻往边缘跑，LocomotionUrgency.Sprint（拼命跑，不改移速属性），
    ///              不捡东西（Goto job 本身不含拾取）。
    /// 这一版只做到"离开图主的地图 + 状态回传"，回程（人回到 A 的图上）是下一步。
    /// </summary>
    internal static class TroopCommand
    {
        private const string Prefix = "[PeaceOrWar]";

        internal const string Home = "home";
        internal const string Retreat = "retreat";

        // ---- 意图：这块地这次是「访问」还是「进攻」进来的 ---------------------------------
        //
        // tile -> "visit"/"attack"。两个来源，都算"知道"：
        //   1) 本机发兵时记（MapTransfer.PublishLocalTroops -> RememberIntent）；
        //   2) 图主回答（56 号消息 Phase="intent"，见 NoteOwnerIntent / AskOwnerForIntent）。
        // 缺陷 2 的根因就是只有 (1)：换进程、重载存档、镜像图直接从存档里恢复、或者这支队伍
        // 根本不是这台机器交出去的（防守方被拖进战斗副本）时，(1) 一次都没跑过，IntentOf 返回 ""，
        // 于是按钮一律按「回家」画、job 一律按 Walk 派（TroopCommand.cs:434）。
        // 图主那边一直是知道的（MapEnter.HandleRequest 亲手记过），所以答案从那边要。
        private static readonly Dictionary<int, string> MyIntent = new Dictionary<int, string>();

        /// <summary>
        /// 已经"知道"答案的 tile。和 MyIntent 分开存，是因为"访问"这个答案本身是空串：
        /// 只靠 MyIntent.ContainsKey 分不清"答案是访问"和"从来没问过"，会把图主反复问下去。
        /// </summary>
        private static readonly HashSet<int> MyIntentKnown = new HashSet<int>();

        // 进图意图的询问 / 回答：都走已有的 56 号消息，只多两个 Phase 值（消息号、包结构不变）。
        private const string PhaseAck = "ack";        // 图主："我执行了 N 个人"（原有语义，一个字没改）
        private const string PhaseAsk = "intentq";    // 请求方："这块地我当初是以什么方式进来的？"
        private const string PhaseIntent = "intent";  // 图主："答案是 Intent 字段"

        /// <summary>
        /// 图主拒收一条命令时的回话（同一 56 号消息、同一个 Phase 字段，只多一个取值）。
        ///
        /// 为什么必须有这一条：拒收原来只写**图主那台机器**的日志（下面 REJECTED 那句），
        /// 点按钮的人在另一台机器上，屏幕上什么都没有 —— 那正是用户报的"点了没反应"。
        /// 2026-12-08 21:19:57 / 21:20:12 的实测（PeaceOrWar-33080.log 图主端连续 9 条 REJECTED，
        /// 发起端 PeaceOrWar-39832.log 只有 "troop command sent"）就是这种状态：一边在拒，另一边不知道。
        /// 不动消息号、不动包结构、不动任何既有 Phase 分支。
        /// </summary>
        private const string PhaseDeny = "deny";      // 图主："这条命令我不执行，原因是 Intent 字段"

        private const int IntentAskMax = 3;           // 同一座 tile 最多问几次（问不到就不再刷）
        private const long IntentAskGapMs = 4000L;    // 两次询问之间的最小间隔
        private static readonly Dictionary<int, long> _intentAskMs = new Dictionary<int, long>();
        private static readonly Dictionary<int, int> _intentAskCount = new Dictionary<int, int>();

        internal static void RememberIntent(int tile, string intent)
        {
            try
            {
                if (tile < 0)
                {
                    return;
                }
                MyIntent[tile] = intent ?? "";
                MyIntentKnown.Add(tile);
            }
            catch
            {
            }
        }

        internal static string IntentOf(int tile)
        {
            string s;
            return MyIntent.TryGetValue(tile, out s) ? s : "";
        }

        /// <summary>这台机器到底知不知道这块地的进图意图（"访问"也算知道，见 MyIntentKnown）。</summary>
        internal static bool KnowsIntent(int tile)
        {
            try
            {
                return tile >= 0 && MyIntentKnown.Contains(tile);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 换局 / 断线时的清表入口（由 Session.Shutdown 调，和 TroopReturn / EscapeReturn /
        /// DeliveryAck / MapEnter 那几个并排 —— 缺陷 1 就是这里漏了 TroopCommand）。
        /// 不清会怎样：上一局把 tile=7 记成 attack，下一局同一格改成访问，按钮仍然写「撤退」、
        /// job 仍然按 Sprint 派；反过来上一局访问的格子在下一局变成进攻，按钮写「回家」、按 Walk 走。
        /// 顺带清询问节流表和防抖锁：它们记的是"上一局发出去的那条包"，跨局留着会让新局
        /// 第一下点击被一条早就不存在的命令挡住（最长 5 秒 —— 症状换了张脸，还是同一个病）。
        /// </summary>
        internal static void Reset()
        {
            try
            {
                int intents = MyIntent.Count;
                int latched = _inflightMs.Count;
                MyIntent.Clear();
                MyIntentKnown.Clear();
                _intentAskMs.Clear();
                _intentAskCount.Clear();
                _inflightMs.Clear();
                _probeLastMs.Clear();
                RimLog.Message(Prefix + " troop command: reset, dropped " + intents + " intent(s) and " +
                               latched + " pending latch(es)");
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop command reset failed: " + e.Message);
            }
        }

        /// <summary>
        /// 意图判定：仓库里 "attack" 这个字面量全是小写，但这里的口径必须忽略大小写 ——
        /// 它现在是从**对端**的包里回来的（Phase="intent"），对端哪天写成 "Attack"，Ordinal
        /// 就会把一次进攻判成访问（按钮写「回家」、job 按 Walk 派），正是缺陷 2 的症状。
        /// 为什么不会放宽：取值域只有我们自己写的 "visit"/"attack" 两个常量，忽略大小写只容忍
        /// 书写差异 —— 任何别的字符串仍然匹配不上 "attack"，判定集合一个元素都没多。
        /// （GuestIdentity.cs:142 对同一个字段用的就是 OrdinalIgnoreCase，这里对齐。）
        /// </summary>
        private static bool IsAttackIntent(string intent)
        {
            return string.Equals(intent ?? "", "attack", StringComparison.OrdinalIgnoreCase);
        }

        // ---- 防抖：点下去 → 图主回执之间，锁住这座 tile ------------------------------------
        //
        // 粒度是**按 tile**，不是全局：同时看着图 1 和图 2（两张镜像图都加载着）时，两张图
        // 各自可以有一条命令在飞；但同一座 tile 上永远不会同时有两条。
        // 解锁条件：收到图主对同一条命令的 ack（Phase="ack" 且 FactionId 是本机派系）；
        //           图主就是本机时，Ack() 在本机直接解锁（广播不回流给自己）；
        //           超时兜底 InflightTtlMs：解锁 + 记一行 + 弹一句人话，玩家可以再点一次。
        // 为什么是 5 秒：这条包是几百字节的 JSON，走 ReliableOrdered，真正花时间的只有图主端
        // 给每个 pawn 找出口格那几下寻路；文件里记着的 15.9 MB / 28 s 是**整张图**的数字，
        // 跟这条命令不是一个量级。5 秒 ≈ 局域网往返的几十倍，又远小于"玩家开始觉得点了没反应"。
        private const long InflightTtlMs = 5000L;
        private static readonly Dictionary<int, long> _inflightMs = new Dictionary<int, long>();

        private static void MarkInflight(int tile)
        {
            try
            {
                if (tile >= 0)
                {
                    _inflightMs[tile] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
            }
            catch
            {
            }
        }

        private static bool Unlock(int tile, string why)
        {
            try
            {
                if (tile < 0)
                {
                    return false;
                }
                if (_inflightMs.Remove(tile))
                {
                    RimLog.Message(Prefix + " troop command: latch released tile=" + tile + " why=" + why);
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsInflight(int tile)
        {
            try
            {
                long since;
                if (tile < 0 || !_inflightMs.TryGetValue(tile, out since))
                {
                    return false;
                }
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (now - since < InflightTtlMs)
                {
                    return true;
                }
                _inflightMs.Remove(tile);
                RimLog.Warning(Prefix + " troop command: no ack within " + InflightTtlMs + "ms tile=" + tile +
                               " — latch released, the button can be used again");
                Note("上一条命令 " + (InflightTtlMs / 1000) + " 秒没等到对方回执，已经解锁，可以再点一次。");
                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 把这张镜像图上那支队伍叫回来（或撤退）。
        /// 主机和客户端都要能发：谁进了别人的图，谁就得能下命令 —— 之前这里写着
        /// "只有客户端"，主机进图时命令根本发不出去（用户 2026-12-03 报的"按了没反应"）。
        /// 主机走广播（自己不是自己的客户端，所以还要顺手本地处理一次）。
        ///
        /// 缺陷 3：这里加了一道锁。点下去就锁住这座 tile，等图主的 ack 才解；锁着的时候
        /// 第二下**不发**第二个包（但一定有可见反馈，见下面那句 Note —— 不是"点了没反应"）。
        /// </summary>
        internal static void Send(int tile, string kind)
        {
            try
            {
                if (tile < 0)
                {
                    return;
                }
                if (IsInflight(tile))
                {
                    RimLog.Message(Prefix + " troop command SUPPRESSED: tile=" + tile + " kind=" + kind +
                                   " is still waiting for the owner's ack, nothing sent");
                    Note("上一条命令还在等图主确认（最多 " + (InflightTtlMs / 1000) + " 秒），这次没有重复发。");
                    return;
                }
                TroopCommandMessage msg = new TroopCommandMessage
                {
                    TileId = tile,
                    FactionId = FactionState.LocalFactionId(),
                    Kind = kind ?? Home,
                    Phase = "",
                };
                // 先上锁再发：发出去的那一刻到 ack 回来之间都算"在飞"。
                MarkInflight(tile);
                if (!Publish(msg))
                {
                    // 一个字节都没送出去就不该占着锁，否则玩家要白等 5 秒。
                    Unlock(tile, "send failed");
                    // 原来这里只有一行 Error 日志：玩家按下去**屏幕上什么都不显示**，
                    // 和"点了没反应"一模一样。没有链路是最不该静默的一种失败。
                    Note("命令没有发出去：" +
                         (Session.IsClient ? "和主机的连接还没建立（或者刚断线）" : "本机现在没有网络连接") +
                         "。地块 " + tile + "，详见日志。");
                    return;
                }
                RimLog.Message(Prefix + " troop command sent tile=" + tile + " kind=" + kind);
            }
            catch (Exception e)
            {
                Unlock(tile, "send threw");
                RimLog.Error(Prefix + " troop command send failed: " + e.Message);
            }
        }

        /// <summary>
        /// 把一条 56 号消息送出去。客户端只有一条链路（交给主机转），主机本地广播并自己再走
        /// 一遍处理（广播不回流给自己，注释见 Send 里原来那段）。
        /// 返回 false = 一个字节都没发出去（没有链路），调用方据此放掉防抖锁。
        /// </summary>
        private static bool Publish(TroopCommandMessage msg)
        {
            if (msg == null)
            {
                return false;
            }
            if (Session.IsClient)
            {
                if (Session.Net == null || !Session.HandshakeOk)
                {
                    RimLog.Error(Prefix + " troop command: no link to the host, nothing sent tile=" + msg.TileId +
                                 " phase=" + msg.Phase);
                    return false;
                }
                Session.SendToHost(NetCodec.IdTroopCommand, msg);
                return true;
            }
            NetManager net = Session.Net;
            if (net == null)
            {
                RimLog.Error(Prefix + " troop command: no network on this end, nothing sent");
                return false;
            }
            net.Broadcast(NetCodec.Pack(NetCodec.IdTroopCommand, msg));
            // 广播不回流给自己，主机端必须自己再走一遍处理。
            // 但这个"自己再走一遍"必须标成"已经广播过了"，否则 HandleMessage 里那段
            // 主机转发会再把同一条包发第二次 —— 主机自己是图主时 Execute 会跑两遍：
            // 第一遍把人派出去（人开始往外跑、离图），第二遍同一批人有的已经不在图上，
            // 结果回给玩家的是"0 人开始撤退"。真正的原因不是人数算错，是命令发了两次。
            HandleMessage(null, msg, true);
            return true;
        }

        /// <summary>
        /// 主机负责转发；任何一端只要自己是那块地的主人，就执行。
        ///
        /// ---- 「回家按钮」这条链上还有哪些入口会让命令发不出去 / 执行不了 --------------------
        /// 2026-12-08 21:19 的实测（PeaceOrWar-33080.log / PeaceOrWar-39832.log，图主是客户端、发兵方是主机）
        /// 把每个失败点都走了一遍，清单如下（★ = 这次加了可见反馈或已排除）：
        ///   ★1) SenderTrusted 拒收（图主端 9 条 "troop command REJECTED"）：
        ///       根因是"图主是客户端时 PeerMayClaim 必然 false"，本轮已在 SenderTrusted 里补了
        ///       Session.IsClient 一条（本文件 :437-439，源码改动时间 21:27，晚于那 9 条日志）；
        ///       现在再加 SendDeny（:486），被拒时发命令的人也会收到一句人话。
        ///   ★2) Publish 一个字节都没发出去（没有链路 / 握手没完成）→ 原来只有 Error 日志，现在有 Note。
        ///   ★3) 图主端 Execute 找不到地图 → 原来裸 return，现在 Warning + deny 回话。
        ///   ★4) 图主端 Execute 找到 0 个人 / 有人找不到出口整队取消 → Ack(0)；发起端现在会弹一句，
        ///       不再只解锁防抖锁。
        ///   5) HandleMessage 里 `MapTransfer.ColonyAt(msg.TileId) == null` 直接 return：对"我不是图主"
        ///      是正确的静默；但**图主那一端**如果那块地不是原版 Settlement（战斗副本 / 临时图 /
        ///      ParentFaction 被清掉），它也会返回 null，于是所有端都静默不执行 —— 只剩发起端 5 秒
        ///      超时那句。这条**没改**（会牵动 MapEnter/BattleSession 的地图归属，不在本次白名单范围），
        ///      列在这里作为已知缺口。
        ///   6) Send(tile &lt; 0)：MirrorTile 返回 -1 时调用方直接不发、也不说话。按钮本身在 tile&lt;0
        ///      时不会画出来（Postfix_PawnGizmos 的第三道门），所以正常点不到；别的调用点要自己负责。
        ///   7) 防抖锁（IsInflight）挡下第二下点击：已有 Note，不算静默。
        /// </summary>
        /// <param name="localAlreadyBroadcast">
        /// true = 这条消息是本机刚发出去、已经广播过的那一条（见 Send 里的自处理调用）。
        /// 不标这一位会怎样：主机自己是图主时，Send 广播一次 + 本机处理时又广播一次，
        /// 同一条撤退命令在图主端结算两遍，第二遍那批人已经在往外跑，人数算成 0。
        /// 默认 false，外部（网络收包）调用方一个都不用改。
        /// </param>
        internal static void HandleMessage(NetPeer peer, TroopCommandMessage msg, bool localAlreadyBroadcast = false)
        {
            try
            {
                if (msg == null || msg.TileId < 0)
                {
                    return;
                }
                // 发这条包的人，必须就是它自称的那个派系（用户 2026-12-04 选"甲"：全都加校验）。
                // 不加的话，任何一端都能填别人的派系号让别人的兵撤退。
                if (!SenderTrusted(peer, msg))
                {
                    RimLog.Error(Prefix + " troop command REJECTED: peer claims faction=" + msg.FactionId +
                                 " tile=" + msg.TileId + " kind=" + msg.Kind + " phase=" + msg.Phase);
                    // 拒收必须让**发命令的那一端**看得见（它看不到这一端的日志）。
                    SendDeny(msg, "图主端的身份校验没过（这条连接不认这个派系号）");
                    return;
                }
                if (Session.IsServer && !localAlreadyBroadcast)
                {
                    NetManager net = Session.Net;
                    if (net != null)
                    {
                        net.Broadcast(NetCodec.Pack(NetCodec.IdTroopCommand, msg));
                    }
                }
                if (!string.IsNullOrEmpty(msg.Phase))
                {
                    // 已经是图主端的确认 / 询问 / 回答，不再执行。
                    if (msg.Phase == PhaseAck)
                    {
                        HandleAck(msg);
                    }
                    else if (msg.Phase == PhaseAsk)
                    {
                        AnswerIntentAsk(msg);
                    }
                    else if (msg.Phase == PhaseIntent)
                    {
                        TakeOwnerIntent(msg);
                    }
                    else if (msg.Phase == PhaseDeny)
                    {
                        HandleDeny(msg);
                    }
                    else
                    {
                        RimLog.Warning(Prefix + " troop command: unknown phase \"" + msg.Phase +
                                       "\" tile=" + msg.TileId + " — ignored");
                    }
                    return;
                }
                if (MapTransfer.ColonyAt(msg.TileId) == null)
                {
                    return;
                }
                Execute(msg);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " troop command handle failed: " + e.Message);
            }
        }

        /// <summary>
        /// 这条 56 号包能不能信。三条路：
        ///   1) peer == null：本机自己产生、或自己再处理一遍的那条，一律放行（原有口径）；
        ///   2) 直连且"我是谁"对得上：主机侧对有派系登记的对端能真的核对（原有口径，PeerMayClaim）；
        ///   3) 环回转发：客户端只连得上主机，主机是权威 —— 和 MapEnter.RequesterTrusted 的
        ///      "乙路"同一个口径（那边注释写得很清楚：客户端没有"连接→派系"这张表，硬查
        ///      PeerMayClaim 必然 false，会把整条链拒掉）。
        /// 为什么必须补第 3 条：**图主是客户端时**，这条链上的每个包都是主机转过来的，
        /// 原来的写法会全部 REJECTED —— 命令执行不了，ack 也回不到发起方，
        /// 缺陷 3 的"收到 ack 再解锁"就永远解不了（只能等超时）。
        /// 主机侧只对 Phase != "" 放行：那是"图主对某人的回答/回执"，说话的人天生不是它自称的
        /// 那个派系（派系字段里填的是被回答的那一方，见 Ack / NoteOwnerIntent），但仍然要求
        /// 这条连接在派系表里登记过。代价：已连接的玩家能伪造一条 ack 或一条意图回答，
        /// 最坏结果是"按钮的标签错 / 防抖锁早 5 秒解开"—— 都在日志里留痕，且都是玩家自己
        /// 点两下就能达到的效果，不是状态损坏。它换不到任何执行权（Execute 仍只认图主 + 派系）。
        /// </summary>
        private static bool SenderTrusted(NetPeer peer, TroopCommandMessage msg)
        {
            try
            {
                if (msg == null)
                {
                    return false;
                }
                if (peer == null)
                {
                    return true;
                }
                if (PlayerFactionSync.PeerMayClaim(peer, msg.FactionId))
                {
                    return true;
                }
                if (Session.IsClient)
                {
                    return true;
                }
                if (!string.IsNullOrEmpty(msg.Phase) && PlayerFactionSync.FactionOfPeer(peer) > 0)
                {
                    return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 图主回的"我动了几个"。整队取消时也回一条（Pawns=0），让发起端知道命令到了、
        /// 但一个人都没动 —— 以前取消是静默的，发起端只能靠"按了没反应"去猜。
        /// 仍然走同一条消息、同一个 Phase="ack"，不新增消息号。
        /// 发起端收到这条（并且 FactionId 就是自己）时才解开防抖锁，见 HandleAck / Ack。
        /// </summary>
        private static void HandleAck(TroopCommandMessage msg)
        {
            if (Session.IsClient)
            {
                RimLog.Message(Prefix + " troop command ack tile=" + msg.TileId + " kind=" + msg.Kind +
                               " pawns=" + msg.Pawns);
            }
            // ack 里的 FactionId 是发起方（Ack 原样抄过来的），只有发起方认这条回执。
            if (msg.FactionId != FactionState.LocalFactionId())
            {
                return;
            }
            Unlock(msg.TileId, "ack pawns=" + msg.Pawns);
            if (msg.Pawns <= 0)
            {
                // 图主收到了、也处理了，但一个人都没动（那张图上没有他的人，或者有人找不到出口
                // 整队取消）。这两种情况图主那边都会弹消息，可**发命令的人**在另一台机器上，
                // 原来这边只有一个 Unlock，屏幕上一个字都没有 —— 用户看到的就是"点了没反应"。
                Note("图主收到命令了，但一个人都没动（他那边要么没有你的人，要么有人找不到出口、整队取消）。" +
                     "地块 " + msg.TileId + "。");
            }
        }

        /// <summary>
        /// 图主端：把"我不执行"送回发命令的那一端。只在执行类命令（Phase 为空）被拒时回一条，
        /// 回执 / 询问被拒不再回声 —— 否则两个 SenderTrusted 互相拒就能对打到死。
        /// </summary>
        private static void SendDeny(TroopCommandMessage msg, string why)
        {
            try
            {
                if (msg == null || msg.FactionId == 0)
                {
                    return; // 连"该告诉谁"都不知道，只能留在本端日志里
                }
                if (!string.IsNullOrEmpty(msg.Phase))
                {
                    return;
                }
                Publish(new TroopCommandMessage
                {
                    TileId = msg.TileId,
                    FactionId = msg.FactionId,
                    Kind = msg.Kind,
                    Phase = PhaseDeny,
                    Intent = why ?? "",
                });
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop command deny reply failed: " + e.Message);
            }
        }

        /// <summary>发起端：图主拒收 / 没执行。解锁 + 一句人话，绝不留成"点了没反应"。</summary>
        private static void HandleDeny(TroopCommandMessage msg)
        {
            if (msg.FactionId != FactionState.LocalFactionId())
            {
                return;
            }
            RimLog.Message(Prefix + " troop command DENIED by the map owner tile=" + msg.TileId +
                           " kind=" + msg.Kind + " reason=\"" + (msg.Intent ?? "") + "\"");
            Unlock(msg.TileId, "denied by the map owner");
            Note("图主没有执行这条命令（" +
                 (string.IsNullOrEmpty(msg.Intent) ? "原因没带回来" : msg.Intent) +
                 "）。地块 " + msg.TileId + "。");
        }

        /// <summary>
        /// 图主端：回答"这个派系在我这块地上是以什么方式进来的"。
        /// 只有真正持有这张图的这一端才回答（跟 Execute 完全同一道门），答案取自 MapEnter 里
        /// 图主自己记下的那一笔（进图握手时写的），不是猜的、也不是从关系推的。
        ///
        /// 还要再加一道"这座 tile 上确实站着这个派系的人"：同一格上可能有两张图
        /// （防守方自己那张 + 服务端的中立战斗副本都注册在 ColonyAt 里），
        /// 但真正收着对方部队的只有一张 —— 派系人手在哪张图上，哪张图才是这道题的图主。
        /// 这一条把"防守方那张图上按派系记的老意图（参观过别的格子）"挡在门外。
        /// </summary>
        private static void AnswerIntentAsk(TroopCommandMessage msg)
        {
            try
            {
                Map map = MapTransfer.ColonyAt(msg.TileId);
                if (map == null)
                {
                    return; // 我不是图主，不插嘴
                }
                if (!HoldsTroopsOf(map, msg.FactionId))
                {
                    RimLog.Message(Prefix + " troop command: not answering intent question tile=" + msg.TileId +
                                   " faction=" + msg.FactionId + " — that faction has no pawns on my map");
                    return;
                }
                string intent = MapEnter.IntentForTile(msg.TileId, msg.FactionId);
                RimLog.Message(Prefix + " troop command: answering intent question tile=" + msg.TileId +
                               " faction=" + msg.FactionId + " intent=\"" + intent + "\"");
                Publish(new TroopCommandMessage
                {
                    TileId = msg.TileId,
                    FactionId = msg.FactionId,
                    Kind = "",
                    Phase = PhaseIntent,
                    Intent = intent,
                });
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop command intent answer failed: " + e.Message);
            }
        }

        /// <summary>这张图上还站着这个派系的人吗（和 Execute 挑队伍用同一套条件）。</summary>
        private static bool HoldsTroopsOf(Map map, int factionId)
        {
            try
            {
                if (map == null || map.mapPawns == null || factionId == 0)
                {
                    return false;
                }
                IReadOnlyList<Pawn> all = map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < all.Count; i++)
                {
                    Pawn p = all[i];
                    if (p == null || p.Destroyed || p.Dead || !p.Spawned)
                    {
                        continue;
                    }
                    if (p.Faction == null || p.Faction.loadID != factionId)
                    {
                        continue;
                    }
                    if (!p.RaceProps.Humanlike)
                    {
                        continue;
                    }
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        /// <summary>
        /// 收到图主对"我是怎么进来的"的回答。只认发给本机派系的那一条。
        /// 空串也是答案（= 图主也记不得了 / 那次是访问），照样记为"知道"，免得一直重问。
        /// </summary>
        private static void TakeOwnerIntent(TroopCommandMessage msg)
        {
            if (msg.FactionId != FactionState.LocalFactionId())
            {
                return; // 别人的答案
            }
            RememberIntent(msg.TileId, msg.Intent);
            _intentAskMs.Remove(msg.TileId);
            _intentAskCount.Remove(msg.TileId);
            RimLog.Message(Prefix + " troop command: intent from the map owner tile=" + msg.TileId +
                           " intent=\"" + (msg.Intent ?? "") + "\" -> button=" +
                           (IsAttackIntent(msg.Intent) ? Retreat : Home));
        }

        /// <summary>
        /// 图主端：收下"某人要进图"的那一刻，顺手把"他是以什么方式进来的"抄一份送回请求方。
        /// 为什么要在这一头推：请求方那边的镜像图可能根本不会再发一次进图握手（重连 / 重载存档
        /// 时镜像图直接从存档里恢复），只靠请求方问就得多一个来回。这条是 56 号消息的
        /// Phase="intent"，不是新协议、不占新号。
        /// </summary>
        internal static void NoteOwnerIntent(int tile, int factionId, string intent)
        {
            try
            {
                if (tile < 0 || factionId == 0)
                {
                    return;
                }
                if (factionId == FactionState.LocalFactionId())
                {
                    // 图主和请求方是同一台机器（主机进自己的图）。
                    RememberIntent(tile, intent);
                    return;
                }
                RimLog.Message(Prefix + " troop command: pushing intent to the requester tile=" + tile +
                               " faction=" + factionId + " intent=\"" + (intent ?? "") + "\"");
                Publish(new TroopCommandMessage
                {
                    TileId = tile,
                    FactionId = factionId,
                    Kind = "",
                    Phase = PhaseIntent,
                    Intent = intent ?? "",
                });
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop command intent push failed: " + e.Message);
            }
        }

        /// <summary>
        /// 请求方端：本机不知道这块地的进图意图时，问图主一句（缺陷 2 的兜底）。
        /// 只在真正要用到（画那个按钮）而且 MyIntent 里没有这一格时才发；同一座 tile 最多问
        /// IntentAskMax 次、两次之间至少隔 IntentAskGapMs —— 按钮是每帧重画的，不节流等于
        /// 每帧一条包。
        /// </summary>
        internal static void AskOwnerForIntent(int tile)
        {
            try
            {
                if (tile < 0 || KnowsIntent(tile))
                {
                    return;
                }
                if (Session.Net == null)
                {
                    return;
                }
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long last;
                if (_intentAskMs.TryGetValue(tile, out last) && now - last < IntentAskGapMs)
                {
                    return;
                }
                int asked;
                _intentAskCount.TryGetValue(tile, out asked);
                if (asked >= IntentAskMax)
                {
                    return;
                }
                if (_intentAskCount.Count > 64 || _intentAskMs.Count > 64)
                {
                    // 看过的地块数量有限，但断线重连几十次也会攒起来；跟 Probe 一样定期收一次。
                    _intentAskCount.Clear();
                    _intentAskMs.Clear();
                }
                _intentAskMs[tile] = now;
                _intentAskCount[tile] = asked + 1;
                RimLog.Message(Prefix + " troop command: asking the map owner for the entry intent tile=" +
                               tile + " attempt=" + (asked + 1));
                Publish(new TroopCommandMessage
                {
                    TileId = tile,
                    FactionId = FactionState.LocalFactionId(),
                    Kind = "",
                    Phase = PhaseAsk,
                });
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop command intent ask failed: " + e.Message);
            }
        }

        // ---- 撤退方向：整队一条边 ------------------------------------------------------
        //
        // 原版 RCellFinder.TryFindBestExitSpot 是"一个 pawn 一个最近的边"（RCellFinder.cs:141-186：
        // 先在他附近随机取一格，再拿这一格比四条边的距离）。三个人站的位置不一样，出来的就是
        // 东一个西一个。用户 2026-12-03 要求：撤退时全队走同一条边 —— 那就把"一个 pawn"换成
        // "整队的重心"，只用来定边；具体落哪一格还是各人自己找能站、能走到的格子。

        private const int EdgeNorth = 0;
        private const int EdgeSouth = 1;
        private const int EdgeWest = 2;
        private const int EdgeEast = 3;

        private static string EdgeName(int edge)
        {
            switch (edge)
            {
                case EdgeNorth: return "north";
                case EdgeSouth: return "south";
                case EdgeWest: return "west";
                case EdgeEast: return "east";
                default: return "none";
            }
        }

        private static IntVec3 Centroid(List<Pawn> pawns)
        {
            long x = 0;
            long z = 0;
            int n = 0;
            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn p = pawns[i];
                if (p == null || !p.Spawned)
                {
                    continue;
                }
                x += p.Position.x;
                z += p.Position.z;
                n++;
            }
            if (n == 0)
            {
                return IntVec3.Invalid;
            }
            return new IntVec3((int)(x / n), 0, (int)(z / n));
        }

        /// <summary>离这一格最近的是哪条边（比较方式照抄原版那四句）。</summary>
        private static int NearestEdgeOf(Map map, IntVec3 anchor)
        {
            if (map == null || !anchor.IsValid)
            {
                return -1;
            }
            int best = EdgeNorth;
            int dist = anchor.z;
            if (map.Size.z - 1 - anchor.z < dist)
            {
                dist = map.Size.z - 1 - anchor.z;
                best = EdgeSouth;
            }
            if (anchor.x < dist)
            {
                dist = anchor.x;
                best = EdgeWest;
            }
            if (map.Size.x - 1 - anchor.x < dist)
            {
                best = EdgeEast;
            }
            return best;
        }

        private static int EdgeIndexOf(Map map, IntVec3 c)
        {
            if (c.z <= 0)
            {
                return EdgeNorth;
            }
            if (c.z >= map.Size.z - 1)
            {
                return EdgeSouth;
            }
            if (c.x <= 0)
            {
                return EdgeWest;
            }
            if (c.x >= map.Size.x - 1)
            {
                return EdgeEast;
            }
            return -1;
        }

        /// <summary>
        /// 在这条边上给他找一格：能站、地形不危险、他自己走得到。
        /// 三样都照原版 IsGoodDestinationFor / IsGoodDestination（RCellFinder.cs:37 / 私有）的口径，
        /// 那两个是 private，所以这里照抄判断条件，不碰原版。
        /// </summary>
        private static bool TryFindExitSpotOnEdge(Pawn pawn, Map map, int edge, out IntVec3 spot)
        {
            spot = IntVec3.Invalid;
            if (pawn == null || map == null || edge < 0)
            {
                return false;
            }
            return CellFinder.TryFindRandomEdgeCellWith(delegate(IntVec3 c)
            {
                if (EdgeIndexOf(map, c) != edge)
                {
                    return false;
                }
                if (!c.Standable(map))
                {
                    return false;
                }
                if (c.GetTerrain(map).dangerous)
                {
                    return false;
                }
                return pawn.CanReach(c, PathEndMode.OnCell, Danger.Deadly, true, false, TraverseMode.ByPawn);
            }, map, 0f, out spot);
        }

        private static void Execute(TroopCommandMessage msg)
        {
            Map map = MapTransfer.ColonyAt(msg.TileId);
            if (map == null || map.mapPawns == null)
            {
                // 走到这里说明 ColonyAt 刚刚还认这张图、现在又不认了（地图在两条命令之间被卸掉）。
                // 原来这里是裸 return：发起端只会看到 5 秒超时那句，查不出原因。
                RimLog.Warning(Prefix + " troop command: no map to execute on tile=" + msg.TileId +
                               " kind=" + msg.Kind + " — nothing was done");
                SendDeny(msg, "图主这一端此刻找不到那张地图（可能刚被卸下 / 换图）");
                return;
            }
            bool retreat = string.Equals(msg.Kind, Retreat, StringComparison.OrdinalIgnoreCase);
            int moved = 0;
            int noExit = 0;
            int offEdge = 0;
            List<Pawn> commanded = new List<Pawn>();
            try
            {
                IReadOnlyList<Pawn> all = map.mapPawns.AllPawnsSpawned;
                List<Pawn> squad = new List<Pawn>();
                for (int i = 0; i < all.Count; i++)
                {
                    Pawn p = all[i];
                    if (p == null || p.Destroyed || p.Dead || !p.Spawned)
                    {
                        continue;
                    }
                    if (p.Faction == null || p.Faction.loadID != msg.FactionId)
                    {
                        continue;
                    }
                    if (!p.RaceProps.Humanlike)
                    {
                        continue;
                    }
                    squad.Add(p);
                }
                // 撤退/回家：整队只挑一条边（离队伍重心最近的那条）。原版 TryFindBestExitSpot 是
                // "一个人一个最近边"，各人位置不同就会散成东南西北 —— 用户 2026-12-03 报过一次，
                // 2026-12-04 03:21 又报了一次（"还是一个人去一边"）。那次日志里三个人的目标格是
                // (126,0,0) 北 / (127,0,249) 南 / (0,0,125) 西，正是原版逐人找边的结果。
                // 原因：这段判断当时只对 retreat 生效，而"回家"走的是 kind=home，于是又散开了。
                // 两种"整队离场"都必须走同一条边。
                bool squadLeaves = retreat || string.Equals(msg.Kind, Home, StringComparison.OrdinalIgnoreCase);
                int edge = -1;
                if (squadLeaves && squad.Count > 0)
                {
                    edge = NearestEdgeOf(map, Centroid(squad));
                    RimLog.Message(Prefix + " troop command: leaving edge=" + EdgeName(edge) +
                                   " kind=" + msg.Kind + " for tile=" + msg.TileId + " squad=" + squad.Count);
                }
                if (squad.Count == 0)
                {
                    RimLog.Warning(Prefix + " troop command: nobody to move tile=" + msg.TileId +
                                   " kind=" + msg.Kind + " faction=" + msg.FactionId +
                                   " — the order changed nothing");
                    Ack(msg, 0);
                    try
                    {
                        Messages.Message("这张图上没有你的人可以" + (retreat ? "撤退" : "回家") +
                                         "（地块 " + msg.TileId + "）", MessageTypeDefOf.RejectInput, false);
                    }
                    catch (Exception)
                    {
                    }
                    return;
                }
                // ---- 计划：只读，一个字节的游戏状态都不改 ------------------------------------
                //
                // 为什么要先算完再动手：以前是"解 lord → 找落点 → 派 job"一个人一套走完，
                // 中间任何一个人找不到出口，前面的人 lord 已经解了、job 已经派了，队伍就散成
                // "一半在走、一半还在原地"。用户的口径是整队同进退（要么一起走，要么都不走），
                // 所以落点必须先全部算出来：只要有一个没落点，这一批干脆不动。
                List<IntVec3> spots = new List<IntVec3>(squad.Count);
                for (int i = 0; i < squad.Count; i++)
                {
                    Pawn p = squad[i];
                    IntVec3 spot;
                    bool found;
                    if (edge >= 0)
                    {
                        found = TryFindExitSpotOnEdge(p, map, edge, out spot);
                        if (!found)
                        {
                            // 那条边他一个能站、能走到的格子都没有：退回原版"自己找最近的边"，
                            // 宁可让他从别的方向走，也不把人扣在地图里。
                            found = RCellFinder.TryFindBestExitSpot(p, out spot);
                            if (found)
                            {
                                offEdge++;
                            }
                        }
                    }
                    else
                    {
                        found = RCellFinder.TryFindBestExitSpot(p, out spot);
                    }
                    if (!found)
                    {
                        noExit++;
                        spots.Add(IntVec3.Invalid);
                        RimLog.Warning(Prefix + " troop command: no exit spot for " +
                                       (p.LabelShort ?? "?") + " id=" + p.thingIDNumber +
                                       " tile=" + msg.TileId + " edge=" + EdgeName(edge));
                        continue;
                    }
                    spots.Add(spot);
                }
                if (noExit > 0)
                {
                    // 整批取消。**谁都没被解 lord、谁都没被派 job、谁都没被删** ——
                    // 出发前的状态原样保留，玩家可以处理掉挡路的东西再点一次。
                    RimLog.Error(Prefix + " troop command CANCELLED tile=" + msg.TileId + " kind=" + msg.Kind +
                                 " squad=" + squad.Count + " noExit=" + noExit +
                                 " — nobody was moved, no lord was detached, no pawn was destroyed");
                    Ack(msg, 0);
                    try
                    {
                        Messages.Message("有 " + noExit + " 人找不到能走出去的格子，这次" +
                                         (retreat ? "撤退" : "回家") + "整队取消，一个人都没动。" +
                                         "（地块 " + msg.TileId + "）",
                                         MessageTypeDefOf.RejectInput, false);
                    }
                    catch (Exception)
                    {
                    }
                    return;
                }
                // ---- 执行：到这里才真正改状态 ----------------------------------------------
                for (int i = 0; i < squad.Count; i++)
                {
                    Pawn p = squad[i];
                    IntVec3 spot = i < spots.Count ? spots[i] : IntVec3.Invalid;
                    if (!spot.IsValid)
                    {
                        // 计划阶段已经保证不会走到这里；真走到了就跳过，绝不把人扣在原地还说成功。
                        noExit++;
                        continue;
                    }
                    // 先解 lord：访客/进攻的 lord 有自己的 think tree，会把我们派的 job 顶掉。
                    try
                    {
                        Lord lord = p.GetLord();
                        if (lord != null)
                        {
                            lord.RemovePawn(p);
                        }
                    }
                    catch (Exception le)
                    {
                        RimLog.Warning(Prefix + " troop command lord detach failed id=" + p.thingIDNumber + ": " + le.Message);
                    }
                    Job job = JobMaker.MakeJob(JobDefOf.Goto, spot);
                    job.exitMapOnArrival = true;
                    job.locomotionUrgency = retreat ? LocomotionUrgency.Sprint : LocomotionUrgency.Walk;
                    p.jobs.StartJob(job, JobCondition.InterruptForced);
                    commanded.Add(p);
                    moved++;
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " troop command execute failed tile=" + msg.TileId + ": " + e);
            }
            RimLog.Message(Prefix + " troop command executed tile=" + msg.TileId + " kind=" + msg.Kind +
                           " faction=" + msg.FactionId + " moved=" + moved + " noExit=" + noExit +
                           " offEdge=" + offEdge);
            // 记下该走的人，等他们真的出图之后把他们打包发回自己的老板。
            TroopReturn.Expect(msg.TileId, msg.FactionId, msg.Kind, commanded);
            Ack(msg, moved);
            try
            {
                Messages.Message(moved + " 人开始" + (retreat ? "撤退" : "回家") + "（地块 " + msg.TileId + "）",
                                 MessageTypeDefOf.NeutralEvent, false);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// 图主端的回执。仍然走同一条消息、同一个 Phase="ack"，不新增消息号（上面的说明保留）。
        /// 额外一件事：图主和发起方是同一台机器时（主机点自己看的镜像图 / 主机同时是图主），
        /// 广播不回流给自己，那条 ack 本机收不到 —— 防抖锁在这里就地解开，否则要白等 5 秒超时。
        /// </summary>
        private static void Ack(TroopCommandMessage msg, int pawns)
        {
            try
            {
                NetManager net = Session.Net;
                if (net != null)
                {
                    net.Broadcast(NetCodec.Pack(NetCodec.IdTroopCommand, new TroopCommandMessage
                    {
                        TileId = msg.TileId,
                        FactionId = msg.FactionId,
                        Kind = msg.Kind,
                        Phase = PhaseAck,
                        Pawns = pawns,
                    }));
                }
                if (msg.FactionId == FactionState.LocalFactionId())
                {
                    Unlock(msg.TileId, "executed on this end, ack pawns=" + pawns);
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop command ack failed: " + e.Message);
            }
        }

        /// <summary>
        /// 在镜像图上选中自己的人时，多给一个格子「回家」/「撤退」。
        /// 只在镜像图上、只对自己派系生效；不动原有的装备/征召/技能按钮（用户明确要求保留）。
        /// 主机和客户端都要有 —— 之前挂了 "只有客户端"，主机进图时按钮不出现。
        /// </summary>
        public static void Postfix_PawnGizmos(Pawn __instance, ref IEnumerable<Gizmo> __result)
        {
            try
            {
                if (__instance == null)
                {
                    return;
                }
                Map map = __instance.Map;
                if (map == null)
                {
                    return;
                }
                int tile = MirrorTile(map);
                bool isMirror = MapMirror.IsMirror(map);
                bool mine = __instance.Faction != null &&
                            __instance.Faction.loadID == FactionState.LocalFactionId();
                // 诊断：选中自己人时把三道门各自的结果打一行，五秒一次防刷屏。
                // 这样"按钮没出来"能直接看日志定位，不用猜。
                Probe(__instance, map, tile, isMirror, mine);
                if (!isMirror)
                {
                    return;
                }
                if (!mine)
                {
                    return;
                }
                if (tile < 0)
                {
                    return;
                }
                bool known = KnowsIntent(tile);
                if (!known)
                {
                    // 缺陷 2 的兜底：本机没记过（重连 / 重载存档 / 这支队伍不是这台机器交出去的），
                    // 但图主那边一直是知道的 —— 问它一句（有节流、有次数上限，见 AskOwnerForIntent）。
                    AskOwnerForIntent(tile);
                }
                bool retreat = IsAttackIntent(IntentOf(tile));
                bool inflight = IsInflight(tile);
                List<Gizmo> list = new List<Gizmo>();
                if (__result != null)
                {
                    foreach (Gizmo g in __result)
                    {
                        list.Add(g);
                    }
                }
                list.Add(new Command_Action
                {
                    defaultLabel = (retreat ? "撤退" : "回家") + (inflight ? "（等对方确认…）" : ""),
                    defaultDesc = (retreat
                        ? "所有人立刻往地图边缘跑，拼命跑，不捡东西。"
                        : "所有人走向地图边缘，离开这张地图回家。") +
                        (!known ? "\n\n（正在向对方确认这次进图是访问还是进攻，确认之前按「回家」画。）" : "") +
                        (inflight ? "\n\n上一条命令已经发出，正在等图主的回执（最多 " +
                                    (InflightTtlMs / 1000) + " 秒）。这期间再点不会重复发。" : ""),
                    action = delegate
                    {
                        // 缺陷 3：锁着的时候不静默——弹一句说清"已发出、在等回执"，
                        // 但绝对不发第二个包（第二个包会让图主端 Execute 跑两次）。
                        if (IsInflight(tile))
                        {
                            Note("上一条命令还在等图主确认，这次没有重复发。");
                            RimLog.Message(Prefix + " troop command click ignored: tile=" + tile +
                                           " already in flight");
                            return;
                        }
                        Send(tile, retreat ? Retreat : Home);
                    }
                });
                __result = list;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop command gizmo failed: " + e.Message);
            }
        }

        /// <summary>
        /// 只读诊断：选中一个 pawn 时，把"按钮为什么出不来"的每一道门都打出来。
        /// 五秒一次/人，防刷屏。verdict 直接说结论：not-mirror / not-mine / no-tile / button。
        /// </summary>
        private static void Probe(Pawn p, Map map, int tile, bool isMirror, bool mine)
        {
            try
            {
                // 没有镜像图的时候只对"自己的人"打，免得本图日常操作刷日志。
                if (!isMirror && MapMirror.MirrorCount == 0)
                {
                    return;
                }
                int id = p.thingIDNumber;
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long last;
                if (_probeLastMs.TryGetValue(id, out last) && now - last < 5000)
                {
                    return;
                }
                if (_probeLastMs.Count > 200)
                {
                    _probeLastMs.Clear();
                }
                _probeLastMs[id] = now;
                string verdict = !isMirror ? "not-mirror" : (!mine ? "not-mine" : (tile < 0 ? "no-tile" : "button"));
                RimLog.Message(Prefix + " gizmo probe who=" + (p.LabelShort ?? "?") +
                               " id=" + id +
                               " map=" + map.Index +
                               " mirror=" + isMirror +
                               " mirrorsLoaded=" + MapMirror.MirrorCount +
                               " tile=" + tile +
                               " pawnFaction=" + (p.Faction != null ? p.Faction.loadID.ToString() : "null") +
                               " myFaction=" + FactionState.LocalFactionId() +
                               " server=" + Session.IsServer + " client=" + Session.IsClient +
                               " verdict=" + verdict);
            }
            catch
            {
            }
        }

        private static readonly Dictionary<int, long> _probeLastMs = new Dictionary<int, long>();

        /// <summary>给玩家一句人话。UI 里弹的那些（"点了没反应"这一类）都从这里走，出错不影响主链。</summary>
        private static void Note(string text)
        {
            try
            {
                Messages.Message(text, MessageTypeDefOf.NeutralEvent, false);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " troop command note failed: " + e.Message);
            }
        }

        private static int MirrorTile(Map map)        {
            try
            {
                WorldObject parent = map.info != null ? map.info.parent : null;
                return parent != null && parent.Tile.Valid ? parent.Tile.tileId : -1;
            }
            catch
            {
                return -1;
            }
        }
    }
}
