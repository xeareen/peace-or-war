using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 世界层的据点信息面板：财富 / 人口 / 库存 / 战力这四个数字，改成读各领地自己上报的摘要
    /// （ColonyLedger.SummaryFor(tile)），不再让世界层去反推别人的地图。
    ///
    /// 为什么不能读本地那张图（用户定的口径）：
    ///   · 别人的领地在**本进程里根本没有 Map**（Settlement.Map == null），读 .Map 就是空壳/异常；
    ///   · 自己领地的 map.wealthWatcher 是本机现算的实时值，别人看不到同一个数，
    ///     于是"我看到的我的基地"和"别人看到的我的基地"会不一样。
    ///   所以这四个数字唯一正确来源是"领地主人自己算、自己上报"的那份摘要。
    ///
    /// 挂在哪（反编译逐个确认过，1.7.5028 / Assembly-CSharp.dll）：
    ///   Verse.InspectPaneFiller.DrawInspectStringFor(ISelectable, Rect)   每帧一次
    ///     → sel.GetInspectString()
    ///     → RimWorld.Planet.Settlement.GetInspectString()      Settlement.cs:239
    ///     → RimWorld.Planet.MapParent.GetInspectString()       MapParent.cs:328（调 base）
    ///     → RimWorld.Planet.WorldObject.GetInspectString()     WorldObject.cs:320（"Faction: X"）
    ///   这条链上原版**一个财富/人口数字都没有**（Settlement 只给派系关系、建立日期），
    ///   世界层也没有 GetInspectStringLowPriority / GetTooltipString（那两个是 Thing 的，
    ///   见 InspectPaneFiller.cs:663319 的 `if (sel is Thing)`），Settlement 的 WorldObjectDef
    ///   也没有 inspectorTabs。所以这里是"把数字补上并让它来自上报摘要"，摘要缺失时**原样返回**，
    ///   玩家看到的和原版完全一致（不会出现 0）。
    ///
    /// 只改显示：Settlement / Map / WealthWatcher 的任何字段都不写回，
    /// 存档内容、袭击点数、贸易估值一律不受影响。
    /// </summary>
    [HarmonyPatch(typeof(Settlement), nameof(Settlement.GetInspectString))]
    internal static class Patch_SettlementInspectString
    {
        private static void Postfix(Settlement __instance, ref string __result)
        {
            try
            {
                string block = WorldSummaryUi.BlockFor(__instance);
                if (block == null)
                {
                    // 没摘要（对方还没上报 / AI 据点 / 本机还没算过自己那张图）：保留原版字符串。
                    return;
                }
                if (!__result.NullOrEmpty())
                {
                    __result = __result.TrimEndNewlines() + "\n";
                }
                __result += block;
            }
            catch (Exception)
            {
                // 显示层不许把世界面板搞崩：算不出来就退回原版字符串。
            }
        }
    }

    /// <summary>摘要 → 信息面板上那几行的纯显示逻辑（无副作用，不写任何游戏状态）。</summary>
    internal static class WorldSummaryUi
    {
        private const string Prefix = "[PeaceOrWar] ";

        /// <summary>
        /// 摘要超过这个年龄就标"（旧）"。
        /// **待用户定**：这里是暂定的 5 分钟 —— 比 ColonyLedger 的本地下算间隔（30s）宽一个量级，
        /// 对方连续掉线几分钟才会被标旧；要更严就调小，要更松就调大，只改这一个常量。
        /// </summary>
        public const long StaleAfterMs = 5L * 60L * 1000L;

        private sealed class SeenAt
        {
            public long SentAtMs;
            public long LocalMs;
        }

        /// <summary>
        /// 每个地块"第一次看到这份 SentAtMs"的本地时间。用来给年龄兜底：
        /// 对方时钟比本机快的时候 (now - SentAtMs) 会是负数，光看它会永远显示"刚刚"。
        /// </summary>
        private static readonly Dictionary<int, SeenAt> Seen = new Dictionary<int, SeenAt>(8);

        private static bool _logged;

        /// <summary>
        /// 这个据点该追加的摘要块。没有摘要返回 null（调用方据此保留原版字符串）。
        /// </summary>
        internal static string BlockFor(Settlement settlement)
        {
            if (settlement == null)
            {
                return null;
            }
            // Settlement : MapParent : WorldObject，WorldObject.Tile 是 PlanetTile（1.6+），
            // 摘要表按 tileId 索引（ColonyLedger.Summaries 的键就是这个）。
            PlanetTile tile = settlement.Tile;
            if (!tile.Valid)
            {
                return null;
            }
            LedgerTerritorySummary summary = ColonyLedger.SummaryFor(tile.tileId);
            if (summary == null)
            {
                return null;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long age = AgeMs(tile.tileId, summary.SentAtMs, now);
            bool stale = age > StaleAfterMs;

            var sb = new StringBuilder(96);
            sb.Append(Prefix);
            sb.Append("wealth ").Append(summary.Wealth.ToString("N0", CultureInfo.InvariantCulture));
            sb.Append(" · pop ").Append(summary.Population.ToString(CultureInfo.InvariantCulture));
            sb.Append(" · items ").Append(summary.ItemCount.ToString("N0", CultureInfo.InvariantCulture));
            sb.Append(" · power ").Append(summary.CombatPower.ToString("0.#", CultureInfo.InvariantCulture));
            sb.Append(" · ").Append(AgeText(age)).Append(" ago");
            if (stale)
            {
                sb.Append(" （旧）");
            }

            if (!_logged)
            {
                _logged = true;
                RimLog.Message(Prefix + "world summary ui: reporting summary for tile=" + tile.tileId +
                               " (wealth=" + summary.Wealth + " pop=" + summary.Population +
                               " items=" + summary.ItemCount + " power=" + summary.CombatPower +
                               " ageMs=" + age + ")");
            }
            return sb.ToString();
        }

        /// <summary>
        /// 摘要的年龄（毫秒）。取两者较大值：
        ///   now - SentAtMs         —— 摘要里自己写的时间（用户要的口径）；
        ///   now - 首次看到的本地时间 —— 对方时钟偏快时上面那个会变成负数，靠这个兜住；
        ///     同时也等价于"这份摘要已经多久没更新过了"。
        /// </summary>
        private static long AgeMs(int tileId, long sentAtMs, long now)
        {
            SeenAt rec;
            if (!Seen.TryGetValue(tileId, out rec) || rec.SentAtMs != sentAtMs)
            {
                rec = new SeenAt { SentAtMs = sentAtMs, LocalMs = now };
                Seen[tileId] = rec;
            }
            long byStamp = now - sentAtMs;
            long byObserve = now - rec.LocalMs;
            long age = byStamp > byObserve ? byStamp : byObserve;
            return age > 0L ? age : 0L;
        }

        private static string AgeText(long ms)
        {
            long s = ms / 1000L;
            if (s < 60L)
            {
                return s.ToString(CultureInfo.InvariantCulture) + "s";
            }
            long m = s / 60L;
            if (m < 60L)
            {
                return m.ToString(CultureInfo.InvariantCulture) + "m" +
                       (s % 60L).ToString("00", CultureInfo.InvariantCulture) + "s";
            }
            long h = m / 60L;
            if (h < 48L)
            {
                return h.ToString(CultureInfo.InvariantCulture) + "h" +
                       (m % 60L).ToString("00", CultureInfo.InvariantCulture) + "m";
            }
            return (h / 24L).ToString(CultureInfo.InvariantCulture) + "d" +
                   (h % 24L).ToString(CultureInfo.InvariantCulture) + "h";
        }
    }
}
