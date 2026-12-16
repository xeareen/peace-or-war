using System;
using System.Collections.Generic;
using System.IO;
using Verse;

namespace PeaceOrWar.Net
{
    internal static partial class BattleSession
    {
        // ================= 检查点快照（2026-12-11 改判，取代旧的「造服务端副本」） =================
        //
        // 这个文件以前放的是"把防守方的快照接管成服务端可 tick 的战斗副本"（TakeOverCopy /
        // ServerTickSnapshot / ServerTickDeploy / ServerTickFighting / AiTakeover / TearDownCopy /
        // SnapshotBaseline / TearDownCopyIfAny）。按 2026-12-11 用户拍板（总纲 B′ 段）：
        //   · 战斗归地图拥有者（防守方）算，主机不再跑战斗副本 → TakeOverCopy 那一整套**整段删除**；
        //   · O2 作废 → AiTakeover（守军交服务端 AI 指挥）**删除**，谁也别再按 O2 实现；
        //   · 「主机当防守方」不再是特例 → HostDefender* 那一套删除（那个文件已留空壳）；
        //   · 副本合并回真图 → Finish.cs 里的差异回写与 BattleReports.Apply 一并删除。
        //
        // 现在这里只放改判之后**图主这一侧**的两件事：
        //   1. 开打前把整图快照存到**主机硬盘**（B′3），正常收尾时由主机删掉（B′4）；
        //   2. 把自己那张真图对进攻方开放成镜像（和「访问」那条链路同一件事：客人进你的图 → 镜像 → 图主算）。

        private const string CheckpointLabelPrefix = "BATTLECK";

        private static string CheckpointLabel(int battleId, int tile)
        {
            return CheckpointLabelPrefix + battleId + "-" + tile;
        }

        /// <summary>
        /// 防守方：**开打前一刻**把自己这张真图整份存成检查点，放到主机硬盘上。
        ///
        /// 做法全部是现成能力，一行新机制都不加：
        ///   MapTransfer.SaveMapToFile（"图 + world parent" 那个形状，客户端发图用的就是它）
        ///   → MapTransfer.PublishFile(kind="map", target=主机)。
        ///
        /// 已知的两件事（都在回执的问题清单里，不是这里能解决的）：
        ///   · kind 只有 "map" 会被 CaravanManifestSync 路由（那个文件不在本轮可改范围），
        ///     所以主机收到之后除了落盘，还会经 MapTransfer.AcceptPayload → MapMirror.QueueLoad
        ///     把这份检查点**载成一张不 tick 的镜像图**。这不是"跑战斗副本"（它不 tick、不存档），
        ///     但要彻底避免它，只能给 CaravanManifestSync/MapTransfer 加一个 "checkpoint" kind；
        ///   · 快照文件格式就是 MapTransfer 那份 fragment。要不要换成整份存档、要不要带版本号，未定。
        ///
        /// 本机就是主机时不给自己发这 15 MB（文件已经在这块硬盘上了；CaravanManifestSync 也会把
        /// "发给自己"的包直接丢掉）—— 这是"别给自己发包"，不是"主机当防守方换个做法"。
        /// </summary>
        private static bool TakeCheckpoint(Battle b, Map own, out string why)
        {
            why = "";
            try
            {
                if (b == null || own == null)
                {
                    why = "没有要存的地图";
                    return false;
                }
                string label = CheckpointLabel(b.Id, b.Tile);
                string dir = MapTransfer.OutboxDir();
                if (string.IsNullOrEmpty(dir))
                {
                    why = "拿不到 outbox 目录（mod 根目录不可写）";
                    return false;
                }
                string path = Path.Combine(dir, "checkpoint-" + b.Id + "-" + b.Tile + ".xml");
                if (!MapTransfer.SaveMapToFile(own, path))
                {
                    why = "整图快照存盘失败";
                    return false;
                }
                b.CheckpointLabel = label;
                b.CheckpointFile = path;
                int host = ServerFactionId();
                int local = FactionState.LocalFactionId();
                if (host == local)
                {
                    b.CheckpointStored = true;
                    RimLog.Message(Prefix + " battle checkpoint: 本机就是主机，快照已经在这块硬盘上 " +
                                   "id=" + b.Id + " tile=" + b.Tile + " label=" + label +
                                   " file=" + path + " (不给自己发这 15 MB)");
                    return true;
                }
                string refs = MapTransfer.BuildRefs(own);
                bool sent = MapTransfer.PublishFile(path, label, refs, "map", b.Tile, "",
                                                    "battle-checkpoint", host);
                if (!sent)
                {
                    why = "快照发不到主机（传输层一个字节都没接住）";
                    return false;
                }
                RimLog.Message(Prefix + " battle checkpoint shipped id=" + b.Id + " tile=" + b.Tile +
                               " label=" + label + " toHost=" + host +
                               " index=" + own.Index + " file=" + path +
                               " - 主机落盘后它会变成一张不 tick 的镜像图（kind=\"map\" 是唯一会被路由的 kind）");
                return true;
            }
            catch (Exception e)
            {
                why = "抛异常: " + e.Message;
                RimLog.Error(Prefix + " battle checkpoint: take failed id=" + (b == null ? 0 : b.Id) + ": " + e);
                return false;
            }
        }

        /// <summary>主机：按 label 在自己硬盘上找那份检查点（AcceptPayload 落盘的名字带 rev 前缀）。</summary>
        private static string FindCheckpointFile(Battle b)
        {
            try
            {
                if (b == null || string.IsNullOrEmpty(b.CheckpointLabel))
                {
                    return "";
                }
                string dir = MapTransfer.InboxDir();
                if (string.IsNullOrEmpty(dir))
                {
                    return "";
                }
                string[] files = Directory.GetFiles(dir, "*-from" + b.Defender + "-" + b.CheckpointLabel + ".xml");
                return files != null && files.Length > 0 ? files[0] : "";
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle checkpoint: lookup failed: " + e.Message);
                return "";
            }
        }

        /// <summary>
        /// 主机：收尾时对检查点的处置。
        ///   normal = true           → 删（B′4：正常收尾，完毕之后让主机把快照删了）；
        ///   异常收尾 + 发起人是防守方 → 删（防守方那台机器还活着、它自己说这一场作废，地图没坏，快照没用了）；
        ///   异常收尾 + 发起人不是防守方 → **留着**：这时防守方不在，那份快照是开打前唯一的一份，
        ///     而「用快照还原」还没有机制。宁可多留一个文件，也不能把唯一的一份删掉。
        /// </summary>
        private static void HostCheckpointOnEnd(int battleId, int senderFaction, bool normal)
        {
            try
            {
                if (!Session.IsServer || battleId <= 0)
                {
                    return;
                }
                Battle b = _battle;
                if (b == null || b.Id != battleId)
                {
                    RimLog.Message(Prefix + " battle checkpoint: 收尾时已经没有这场战斗的记录 id=" + battleId +
                                   " (快照文件留在硬盘上，需要人工清的见 map-inbox)");
                    return;
                }
                bool defenderAlive = senderFaction != 0 && senderFaction == b.Defender;
                if (!normal && !defenderAlive)
                {
                    RimLog.Error(Prefix + " battle checkpoint: 异常收尾而防守方不在（sender=" + senderFaction +
                                 " defender=" + b.Defender + "），**快照留着不删**：它是开打前唯一的一份，" +
                                 "而'用快照还原'还没有机制。id=" + b.Id + " tile=" + b.Tile +
                                 " label=" + b.CheckpointLabel +
                                 " file=" + (string.IsNullOrEmpty(b.CheckpointFile) ? FindCheckpointFile(b) : b.CheckpointFile));
                    return;
                }
                int n = DeleteCheckpointFiles(b, normal ? "normal-end" : "defender-abort");
                RimLog.Message(Prefix + " battle checkpoint: 收尾删快照 id=" + b.Id + " tile=" + b.Tile +
                               " label=" + b.CheckpointLabel + " deleted=" + n +
                               " why=" + (normal ? "正常收尾(B′4)" : "防守方宣布作废(B′5)"));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle checkpoint: end cleanup failed id=" + battleId + ": " + e.Message);
            }
        }

        /// <summary>真的删文件。同一 label 可能因为重发有多份，按通配一起收。</summary>
        private static int DeleteCheckpointFiles(Battle b, string why)
        {
            int n = 0;
            if (b == null)
            {
                return 0;
            }
            try
            {
                if (!string.IsNullOrEmpty(b.CheckpointFile) && File.Exists(b.CheckpointFile))
                {
                    File.Delete(b.CheckpointFile);
                    n++;
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle checkpoint: 删那份记着的失败 why=" + why + ": " + e.Message);
            }
            try
            {
                string inbox = MapTransfer.InboxDir();
                if (!string.IsNullOrEmpty(inbox) && !string.IsNullOrEmpty(b.CheckpointLabel) && b.Defender > 0)
                {
                    string[] files = Directory.GetFiles(inbox, "*-from" + b.Defender + "-" + b.CheckpointLabel + ".xml");
                    for (int i = 0; files != null && i < files.Length; i++)
                    {
                        File.Delete(files[i]);
                        n++;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle checkpoint: 按 label 收 inbox 失败 why=" + why + ": " + e.Message);
            }
            try
            {
                // 防守方本机 outbox 里那份临时文件：本机就是防守方时顺手清掉（别人那台的清不到，见回执）。
                string outbox = MapTransfer.OutboxDir();
                if (!string.IsNullOrEmpty(outbox))
                {
                    string temp = Path.Combine(outbox, "checkpoint-" + b.Id + "-" + b.Tile + ".xml");
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                        n++;
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle checkpoint: 清 outbox 临时文件失败 why=" + why + ": " + e.Message);
            }
            return n;
        }

        // ================= 图主：把真图对进攻方开放成镜像 =================

        /// <summary>
        /// 防守方：检查点存好之后，告诉进攻方"可以交部队了"（105）。只发一次。
        ///
        /// 为什么发在这时候：攻方必须等到检查点存完之后才交部队 —— 顺序反了的话，攻方的人可能
        /// 先落到图上，那份"开打前一刻"的快照里就会混进进攻方的兵，还原时就不对了。
        /// </summary>
        private static void SendViewSignal(Battle b)
        {
            if (b == null || b.ViewSignaled)
            {
                return;
            }
            b.ViewSignaled = true;
            SendToFaction(b.Attacker, BattleNet.IdCopyReady, new BattleCopyReadyMsg
            {
                BattleId = b.Id,
                TileId = b.Tile,
            });
            RimLog.Message(Prefix + " battle: 105 sent to the attacker id=" + b.Id + " tile=" + b.Tile);
        }

        /// <summary>
        /// 防守方：把**自己这张真图**发给进攻方一张镜像，并把这场的"谁在看、谁是图主"记下来。
        /// 这一段和「访问」那条链路（MapEnter.HandleRequest 的尾段）是同一件事：
        /// 客人进你的图 → 镜像 → 图主算。
        ///
        /// 顺带补两条记账，缺了会出真问题：
        ///   · MapEnter.NoteIntent(attacker,"attack") —— 材料账要靠它分清进攻和访客
        ///     （不宣而战时 HostileTo 还是 false，光看关系会把一次进攻当成访客）；
        ///   · TroopCommand.NoteOwnerIntent —— 攻方那边点自家人时，按钮该是「回家」还是「撤退」。
        /// </summary>
        private static void OpenViewForAttacker(Battle b)
        {
            try
            {
                if (b == null || b.Tile < 0 || b.Attacker <= 0)
                {
                    return;
                }
                int mine = FactionState.LocalFactionId();
                MirrorStream.NoteViewer(b.Tile, b.Attacker);
                MirrorStream.NoteOwner(b.Tile, mine);
                MirrorStream.Watch(b.Tile, b.Attacker);
                MapEnter.NoteIntent(b.Attacker, "attack");
                TroopCommand.NoteOwnerIntent(b.Tile, b.Attacker, "attack");
                MapTransfer.PublishColonyAt(b.Tile, "BATTLEVIEW-" + b.Id, b.Attacker);
                RimLog.Message(Prefix + " battle view open id=" + b.Id + " tile=" + b.Tile +
                               " viewer=" + b.Attacker + " owner=" + mine +
                               " - 攻方拿到的是我这边的镜像（我算，他看 + 用 PawnOrder 下令）");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle: open view for the attacker failed: " + e);
            }
        }

        /// <summary>收场时把"在看"这一笔清掉（图主端）：别再往一条没人看的流里灌包。</summary>
        private static void CloseViewForAttacker(Battle b)
        {
            try
            {
                if (b == null || b.Tile < 0 || b.Attacker <= 0)
                {
                    return;
                }
                MirrorStream.Unwatch(b.Tile, b.Attacker);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle: closing the view failed: " + e.Message);
            }
        }

        /// <summary>
        /// 主机：防守方掉线 / 卡住（B′5 异常收尾）。
        ///
        /// **O2 作废**：主机不许接管守军、不许判负，它只能把这一场作废。
        /// 主机能做和不能做的，写清楚免得以后有人以为这里漏了：
        ///   能做 —— 发 116 告诉双方；把检查点留着不删（还原机制还没有）；
        ///   做不到 —— 「进攻部队立刻弹回进攻该地块之前那一刻」：人在防守方的图上，
        ///     送他们回去要防守方那台机器调 MapTransfer.SendReturningTroops，而它已经不在了。
        ///     B′9 说的办法（用主机手上 CaravanSync.HostShadow 的权威坐标把部队弹回去）
        ///     需要 CaravanSync 那侧的入口，本文件改不到 —— 已列进回执的问题清单。
        /// </summary>
        private static void HostDefenderGone(Battle b, string why)
        {
            if (b == null)
            {
                return;
            }
            RimLog.Error(Prefix + " battle host: " + why + " id=" + b.Id + " tile=" + b.Tile +
                         " - 按 B′5 异常收尾（O2 已作废：不接管、不判负）。" +
                         "快照先留着：那份是开打前唯一的一份，'用快照还原'还没有机制。");
            Abort(b, why + "：这一场作废（全有或全无，回到开打前）。");
        }
    }
}
