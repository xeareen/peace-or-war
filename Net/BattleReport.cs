using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 战报 —— 一场战斗打完之后的**差异清单**，不是地图，也不是存档片段。
    ///
    /// **2026-12-11 改判（总纲 B′1 / 总纲:106）**：战斗归地图拥有者（防守方）算，它就在自己的真图上打。
    /// 于是这份战报**不再是指令，只是摘要**：
    ///   - 死亡 / 伤 / 建筑损毁 / 物资损失本来就已经发生在那张真图上了，
    ///     旧的「副本 → 真图按 id 逐条合并」（本文件原来的 Apply）整段删除 ——
    ///     现在的规矩是"谁的地图谁算"，没有人需要把差异搬到另一张图上；
    ///   - 战报仍然永久缓存、玩家上线后同步，并让他看到发生了什么（O3/O4 的口径没改）。
    ///
    /// 所以这个文件现在只做两件事：
    ///   1. 一份可序列化的战报结构（JSON，落在产它的那一端的 Mods\PeaceOrWar\battle-reports\ 下，永远不删）；
    ///   2. 给玩家看的摘要（一封信 + 一行屏幕消息，见 BattleReports.Show）。
    ///
    /// id 口径：id 一律是**防守方自己那张真图上的 thingIDNumber**（没有副本，也就没有镜像段偏移）。
    /// 对不上的（战斗中新生成的东西、血、尸体）就是"对不上"，按规矩跳过。
    /// </summary>
    internal sealed class BattleReport
    {
        /// <summary>格式版本。改结构就 +1，并在 <see cref="BattleReports.LoadFile"/> 里加迁移分支。</summary>
        public int Version { get; set; } = BattleReports.Format;

        public int BattleId { get; set; }
        public int Tile { get; set; } = -1;
        public int AttackerFactionId { get; set; }
        public int DefenderFactionId { get; set; }
        public string AttackerName { get; set; } = "";
        public string DefenderName { get; set; } = "";

        /// <summary>UTC 毫秒。</summary>
        public long StartedUtcMs { get; set; }
        public long EndedUtcMs { get; set; }

        /// <summary>"defender" / "attacker" / "timeout" / "aborted" / "retreat"。</summary>
        public string Outcome { get; set; } = "";

        /// <summary>给玩家看的一句话结论。</summary>
        public string Summary { get; set; } = "";

        /// <summary>服务端副本里那批人：进攻方投进去几个。</summary>
        public int AttackerDeployed { get; set; }
        /// <summary>打完之后还剩几个（活着的）。</summary>
        public int AttackerSurvived { get; set; }
        public int DefenderDeployed { get; set; }
        public int DefenderSurvived { get; set; }

        /// <summary>
        /// 防守方掉线、守军交给服务端 AI 指挥过。
        /// **O2 已作废**（2026-12-11 改判：防守方掉线 = 异常收尾，部队弹回 + 按快照还原），
        /// 所以这一项现在恒为 false。字段留着不动 —— 改它就要动 BattleReports.Format 与迁移分支。
        /// </summary>
        public bool DefenderAiTakeover { get; set; }

        /// <summary>防守方领地的差异（死亡 / 伤 / 建筑 / 物资）。</summary>
        public List<BattlePawnLoss> DefenderDeaths { get; set; } = new List<BattlePawnLoss>();
        public List<BattlePawnInjury> DefenderInjuries { get; set; } = new List<BattlePawnInjury>();
        public List<BattleThingLoss> DefenderLosses { get; set; } = new List<BattleThingLoss>();

        /// <summary>进攻方死了谁（只有名字，没有可回写的本地对象 —— 他们的人已经交给副本了）。</summary>
        public List<string> AttackerDeadNames { get; set; } = new List<string>();

        /// <summary>投递标记：谁还没领这份战报。</summary>
        public bool DeliveredToAttacker { get; set; }
        public bool DeliveredToDefender { get; set; }

        public string Describe()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("战报 #").Append(BattleId).Append("（地块 ").Append(Tile).Append("）\n");
            sb.Append(AttackerName).Append(" 进攻 ").Append(DefenderName).Append("\n");
            sb.Append(Summary).Append('\n');
            sb.Append("进攻方：投入 ").Append(AttackerDeployed).Append(" 人，活下来 ")
              .Append(AttackerSurvived).Append(" 人\n");
            sb.Append("防守方：在场 ").Append(DefenderDeployed).Append(" 人，活下来 ")
              .Append(DefenderSurvived).Append(" 人\n");
            if (AttackerDeadNames != null && AttackerDeadNames.Count > 0)
            {
                sb.Append("进攻方阵亡：").Append(string.Join("、", AttackerDeadNames.ToArray())).Append('\n');
            }
            if (DefenderDeaths != null && DefenderDeaths.Count > 0)
            {
                List<string> names = new List<string>();
                for (int i = 0; i < DefenderDeaths.Count; i++)
                {
                    names.Add(string.IsNullOrEmpty(DefenderDeaths[i].Name) ? ("id" + DefenderDeaths[i].PawnId) : DefenderDeaths[i].Name);
                }
                sb.Append("防守方阵亡：").Append(string.Join("、", names.ToArray())).Append('\n');
            }
            int hurt = DefenderInjuries == null ? 0 : DefenderInjuries.Count;
            int broken = 0;
            int itemLost = 0;
            if (DefenderLosses != null)
            {
                for (int i = 0; i < DefenderLosses.Count; i++)
                {
                    BattleThingLoss loss = DefenderLosses[i];
                    if (loss == null)
                    {
                        continue;
                    }
                    if (string.Equals(loss.Kind, "building", StringComparison.Ordinal))
                    {
                        broken++;
                    }
                    else
                    {
                        itemLost += loss.Lost;
                    }
                }
            }
            sb.Append("受伤 ").Append(hurt).Append(" 人，损毁建筑 ").Append(broken)
              .Append(" 处，损失物资 ").Append(itemLost).Append(" 件\n");
            if (DefenderAiTakeover)
            {
                sb.Append("（你掉线期间，守军由服务端 AI 指挥，战斗没有判负。）\n");
            }
            return sb.ToString();
        }
    }

    /// <summary>防守方一个人身上的一条伤（defName + 部位 defName + 严重度）。</summary>
    internal sealed class BattleHediffWire
    {
        public string Def { get; set; } = "";
        public string Part { get; set; } = "";
        public float Sev { get; set; }
    }

    internal sealed class BattlePawnLoss
    {
        public int PawnId { get; set; }
        public string Name { get; set; } = "";
    }

    internal sealed class BattlePawnInjury
    {
        public int PawnId { get; set; }
        public string Name { get; set; } = "";
        public List<BattleHediffWire> Items { get; set; } = new List<BattleHediffWire>();
    }

    /// <summary>建筑/物资的损毁。"building" 走整件销毁，"item" 走减数量。</summary>
    internal sealed class BattleThingLoss
    {
        public int ThingId { get; set; }
        public string Def { get; set; } = "";
        public string Kind { get; set; } = "";
        public int Lost { get; set; }
    }

    /// <summary>
    /// 永久缓存。服务端写、服务端读；客户端只在收到分块后 parse 一份内存对象。
    ///
    /// 为什么永久：用户要求"玩家上线后同步，并让他看到发生了什么"。文件不删、不轮转，
    /// 换局也只清内存缓存（磁盘留着），否则一个掉线玩家永远不知道自己家被打了什么。
    /// </summary>
    internal static class BattleReports
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>战报结构版本。迁移函数见 LoadFile。</summary>
        internal const int Format = 1;

        // MaxHediffsPerPawn（一个人最多回写多少条伤）随 Apply 一起删掉了：
        // 现在没有回写，采集那一端的 24 条上限在 BattleSession.Finish.cs 的 CaptureHediffs 里。

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = true,
        };

        /// <summary>
        /// 走网络那一份要紧凑：缩进和换行在 64 KB 的单包上限里是白扔的字节。
        /// （反序列化两端都能吃缩进，这里只是发的时候省。）
        /// </summary>
        private static readonly JsonSerializerOptions JsonWire = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };

        /// <summary>服务端内存里的那一份。磁盘是权威，这里只是省 IO。</summary>
        private static readonly List<BattleReport> Cache = new List<BattleReport>();
        private static bool _loaded;

        internal static string Dir()
        {
            try
            {
                string root = MapTransfer.ModRoot();
                if (string.IsNullOrEmpty(root))
                {
                    RimLog.Error(Prefix + " battle report: no mod root, reports cannot be cached");
                    return null;
                }
                string dir = Path.Combine(root, "battle-reports");
                Directory.CreateDirectory(dir);
                return dir;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle report: cannot create the report folder: " + e.Message);
                return null;
            }
        }

        private static string PathFor(int battleId)
        {
            string dir = Dir();
            if (dir == null)
            {
                return null;
            }
            return Path.Combine(dir, "battle-" + battleId.ToString(CultureInfo.InvariantCulture) + ".json");
        }

        internal static bool Save(BattleReport report)
        {
            if (report == null || report.BattleId <= 0)
            {
                return false;
            }
            try
            {
                string path = PathFor(report.BattleId);
                if (path == null)
                {
                    return false;
                }
                File.WriteAllText(path, JsonSerializer.Serialize(report, Json), new UTF8Encoding(false));
                BattleReport existing = null;
                for (int i = 0; i < Cache.Count; i++)
                {
                    if (Cache[i] != null && Cache[i].BattleId == report.BattleId)
                    {
                        existing = Cache[i];
                        break;
                    }
                }
                if (existing == null)
                {
                    Cache.Add(report);
                }
                else
                {
                    Cache[Cache.IndexOf(existing)] = report;
                }
                RimLog.Message(Prefix + " battle report saved id=" + report.BattleId + " tile=" + report.Tile +
                               " deaths=" + (report.DefenderDeaths == null ? 0 : report.DefenderDeaths.Count) +
                               " injuries=" + (report.DefenderInjuries == null ? 0 : report.DefenderInjuries.Count) +
                               " losses=" + (report.DefenderLosses == null ? 0 : report.DefenderLosses.Count) +
                               " file=" + path);
                return true;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle report save failed id=" + report.BattleId + ": " + e);
                return false;
            }
        }

        internal static string SerializeForWire(BattleReport report)
        {
            try
            {
                return JsonSerializer.Serialize(report, JsonWire);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle report serialize failed id=" + (report == null ? 0 : report.BattleId) + ": " + e.Message);
                return "";
            }
        }

        internal static BattleReport ParseFromWire(string text)
        {
            try
            {
                if (string.IsNullOrEmpty(text))
                {
                    return null;
                }
                return JsonSerializer.Deserialize<BattleReport>(text, JsonWire);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle report parse failed (" + (text == null ? 0 : text.Length) +
                             " chars): " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// 读一个文件。Version 不是当前格式就进迁移分支 —— 现在只有 v1，
        /// 但格式第一天就带版本号，以后加字段不用猜旧文件长什么样。
        /// </summary>
        private static BattleReport LoadFile(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }
                BattleReport report = JsonSerializer.Deserialize<BattleReport>(File.ReadAllText(path), Json);
                if (report == null)
                {
                    return null;
                }
                if (report.Version <= 0)
                {
                    report.Version = 1;
                }
                if (report.Version > Format)
                {
                    RimLog.Warning(Prefix + " battle report " + Path.GetFileName(path) + " is version " +
                                   report.Version + ", this build speaks " + Format + " - read as-is");
                }
                // v1 -> 当前：没有字段变化。以后在这里按版本补默认值。
                if (report.DefenderDeaths == null)
                {
                    report.DefenderDeaths = new List<BattlePawnLoss>();
                }
                if (report.DefenderInjuries == null)
                {
                    report.DefenderInjuries = new List<BattlePawnInjury>();
                }
                if (report.DefenderLosses == null)
                {
                    report.DefenderLosses = new List<BattleThingLoss>();
                }
                if (report.AttackerDeadNames == null)
                {
                    report.AttackerDeadNames = new List<string>();
                }
                return report;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle report load failed " + path + ": " + e.Message);
                return null;
            }
        }

        /// <summary>把磁盘上的战报读进内存（服务端启动 / 换局后第一次要用时调一次）。</summary>
        internal static void EnsureLoaded()
        {
            if (_loaded)
            {
                return;
            }
            _loaded = true;
            Cache.Clear();
            try
            {
                string dir = Dir();
                if (dir == null)
                {
                    return;
                }
                string[] files = Directory.GetFiles(dir, "battle-*.json");
                int ok = 0;
                int bad = 0;
                for (int i = 0; i < files.Length; i++)
                {
                    BattleReport report = LoadFile(files[i]);
                    if (report == null)
                    {
                        bad++;
                        continue;
                    }
                    Cache.Add(report);
                    ok++;
                }
                RimLog.Message(Prefix + " battle reports loaded cached=" + ok + " unreadable=" + bad +
                               " dir=" + dir);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " battle report scan failed: " + e);
            }
        }

        internal static BattleReport Get(int battleId)
        {
            EnsureLoaded();
            for (int i = 0; i < Cache.Count; i++)
            {
                if (Cache[i] != null && Cache[i].BattleId == battleId)
                {
                    return Cache[i];
                }
            }
            BattleReport fromDisk = LoadFile(PathFor(battleId) ?? "");
            if (fromDisk != null)
            {
                Cache.Add(fromDisk);
            }
            return fromDisk;
        }

        /// <summary>这个派系还没领的战报（新→旧）。</summary>
        internal static List<BattleReport> PendingFor(int factionId)
        {
            EnsureLoaded();
            List<BattleReport> list = new List<BattleReport>();
            if (factionId == 0)
            {
                return list;
            }
            for (int i = 0; i < Cache.Count; i++)
            {
                BattleReport report = Cache[i];
                if (report == null)
                {
                    continue;
                }
                bool wanted = report.AttackerFactionId == factionId || report.DefenderFactionId == factionId;
                if (!wanted)
                {
                    continue;
                }
                bool delivered = report.AttackerFactionId == factionId ? report.DeliveredToAttacker : report.DeliveredToDefender;
                if (!delivered)
                {
                    list.Add(report);
                }
            }
            list.Sort((a, b) => b.BattleId.CompareTo(a.BattleId));
            return list;
        }

        internal static void MarkDelivered(int battleId, int factionId)
        {
            BattleReport report = Get(battleId);
            if (report == null)
            {
                return;
            }
            if (report.AttackerFactionId == factionId)
            {
                report.DeliveredToAttacker = true;
            }
            else if (report.DefenderFactionId == factionId)
            {
                report.DeliveredToDefender = true;
            }
            Save(report);
        }

        internal static void ResetMemory()
        {
            _loaded = false;
            Cache.Clear();
        }

        /// <summary>磁盘上最大的战报编号（没有就是 0）。新编号从它 +1 起，重启不覆盖旧战报。</summary>
        internal static int MaxBattleId()
        {
            EnsureLoaded();
            int max = 0;
            for (int i = 0; i < Cache.Count; i++)
            {
                if (Cache[i] != null && Cache[i].BattleId > max)
                {
                    max = Cache[i].BattleId;
                }
            }
            return max;
        }

        // ---- 2026-12-11 改判：差异回写（Apply）已删除 -------------------------------
        //
        // 这里原来有一个 BattleReports.Apply(report, map, out applied, out skipped)：
        // 把战报里的死亡 / 伤 / 建筑损毁 / 物资损失按 id 逐条合并进防守方本地真图。
        // 它成立的唯一前提是"战斗在别人（服务端）的副本里打，真图没动过，所以要回写一次"。
        // 现在战斗就在图主自己的真图上打（总纲 B′1），损失本来就在那张图上 ——
        // 回写不但多余，还会把同一场损失算两遍。所以整段删除，连同它的四个私有工具
        // （FindPawn / FindThing / ApplyHediff / FindPart）和 MaxHediffsPerPawn。
        // 战报从此只是**摘要**，见本文件顶部那段说明和 Show()。

        /// <summary>玩家看得到的部分：一封信 + 一行屏幕消息。信封里就是 Describe()。</summary>
        internal static void Show(BattleReport report, bool asDefender)
        {
            if (report == null)
            {
                return;
            }
            string text = report.Describe();
            try
            {
                RimLog.Message(Prefix + " battle report shown id=" + report.BattleId + " asDefender=" + asDefender);
                ConnectionWatch.Letter(asDefender ? "你的领地遭到了进攻" : "你发起的进攻结束了", text);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle report letter failed: " + e.Message);
            }
            try
            {
                Messages.Message("战报 #" + report.BattleId + "：" +
                                 (string.IsNullOrEmpty(report.Summary) ? "战斗结束" : report.Summary),
                                 MessageTypeDefOf.NeutralEvent, false);
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " battle report message failed: " + e.Message);
            }
        }
    }
}
