using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 「访客在图主端是图主派系的客人」——用户 2026-12-08 选定的方案①（HostFaction = 图主派系）。
    ///
    /// 为什么必须这么做（原版事实，已反编译核对）：
    ///   Pawn_NeedsTracker.ShouldHaveNeed（Pawn_NeedsTracker.cs:216）：
    ///     if (nd.colonistAndPrisonersOnly
    ///         &amp;&amp; (pawn.Faction == null || !pawn.Faction.IsPlayer)
    ///         &amp;&amp; (pawn.HostFaction == null || pawn.HostFaction != Faction.OfPlayer))
    ///         return false;
    ///   Needs.xml 里带 colonistAndPrisonersOnly=true 的只有 6 个：
    ///     Beauty / Comfort / Outdoors / Indoors / DrugDesire / RoomSize（Joy 不在其中）。
    ///   我们的小人在图主端是 Faction=PeaceOrWarRemotePlayer（def.isPlayer=false）、HostFaction=null，
    ///   所以这 6 个需求对象**根本不会被创建**：实图上缺需求条，镜像端也没有值可同步。
    ///
    /// 本文件只做两件事：
    ///   1) 落地后把这些人设成「图主派系的客人」（Faction 一个字都不动，归属仍是他们自己的派系）；
    ///   2) 把「客人身份」顺带打开的原版行为挡回去（自走离图 / 被招募 / 被奴役 / 被并入殖民者）。
    ///
    /// 判据一律取自存档里的真实状态（Pawn.guest.HostFaction + Pawn.Faction），不建自己的表：
    /// 换局、读档、重连之后照样成立，也不会出现"表没清干净、误伤一个编号撞上的本地人"。
    /// </summary>
    internal static class GuestIdentity
    {
        internal const string Prefix = "[PeaceOrWar]";

        /// <summary>
        /// Needs.xml 里 colonistAndPrisonersOnly=true 的那 6 个。只用来点名取证（日志里 y/N），
        /// 判断要不要建需求仍然交给原版 ShouldHaveNeed，不在这里另写一套规则。
        /// </summary>
        private static readonly string[] HostOnlyNeedDefNames =
        {
            "Beauty", "Comfort", "Outdoors", "Indoors", "DrugDesire", "RoomSize"
        };

        private static Faction LocalPlayer()
        {
            return Faction.OfPlayerSilentFail;
        }

        // ---- 判据 ------------------------------------------------------------------------

        /// <summary>
        /// 「这个人是别的玩家派来的、此刻挂在我这张图上的客人」。
        /// 三个条件缺一不可：
        ///   HostFaction == 本端玩家派系 —— 原版 CanHaveNeed 认的就是这一个字段；
        ///   Faction != 本端玩家派系 且 Faction 是个玩家派系 —— 说明人不是我的，是另一个玩家的；
        ///   （可选）GuestStatus == Guest —— 被打倒后俘过来的那种（Prisoner）不算客人，
        ///   它有自己的原版链（EscapeReturn 就是为它写的），不能拿这里的规则去管。
        /// </summary>
        internal static bool IsGuestOfMine(Pawn p, bool requireGuestStatus = true)
        {
            try
            {
                Faction mine = LocalPlayer();
                if (mine == null || p == null || p.Destroyed || p.Dead || p.guest == null)
                {
                    return false;
                }
                if (p.guest.HostFaction == null || p.guest.HostFaction != mine)
                {
                    return false;
                }
                if (requireGuestStatus && p.guest.GuestStatus != GuestStatus.Guest)
                {
                    return false;
                }
                return p.Faction != null && p.Faction != mine && FactionState.IsPlayerFaction(p.Faction);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 别的玩家的人（不管现在是不是客人）。用来挡"被变成我的人"。
        /// 判据用 Faction.OfPlayerSilentFail（每个进程自己的玩家派系）而不是
        /// FactionState.LocalFactionId()：后者在客户端握手完成之前是 0，
        /// 靠它判"这是别人的派系"会把本端自己的殖民者也判进去。
        /// </summary>
        internal static bool IsOtherPlayersPawn(Pawn p)
        {
            try
            {
                Faction mine = LocalPlayer();
                if (mine == null || p == null || p.Destroyed)
                {
                    return false;
                }
                return p.Faction != null && p.Faction != mine && FactionState.IsPlayerFaction(p.Faction);
            }
            catch
            {
                return false;
            }
        }

        // ---- 设 / 清 ---------------------------------------------------------------------

        /// <summary>
        /// 图主端：把刚落地的一批访客设成「我这张图上的客人」。
        /// **只改 HostFaction，不改 Faction** —— 归属校验、只听自己人的指令、回程包收件人全靠 Faction。
        ///
        /// 原版入口与副作用（反编译原文）：
        ///   Pawn.HostFaction 只有 getter：`public Faction HostFaction => guest?.HostFaction;`（Verse/Pawn.cs:578）
        ///   唯一写法：Pawn_GuestTracker.SetGuestStatus（Pawn_GuestTracker.cs:443）
        ///     case GuestStatus.Guest:
        ///         if (this.pawn.Faction.HostileTo(newHost)) { Log.Error(...); return; }   // :509 敌对会被拒绝
        ///     ...
        ///     hostFactionInt = newHost;                                                   // :530
        ///     this.pawn.Notify_DisabledWorkTypesChanged();
        ///     PawnComponentsUtility.AddAndRemoveDynamicComponents(this.pawn);              // :532
        ///       -> if (pawn.needs != null) pawn.needs.AddOrRemoveNeedsAsAppropriate();    // PawnComponentsUtility.cs:373-376
        ///   也就是说：设完 HostFaction，原版**自己**就会把 6 条需求建出来（不需要我们先调）。
        ///   这里仍然复核一次并点名打日志（见 VerifyNeeds），因为"没建出来"正是这个功能的失败判据。
        /// </summary>
        internal static int MarkAsGuests(IList<Pawn> pawns, int tile, string intent)
        {
            if (pawns == null || pawns.Count == 0)
            {
                return 0;
            }
            Faction mine = LocalPlayer();
            if (mine == null)
            {
                RimLog.Error(Prefix + " guest identity: no player faction on this end, nobody was marked tile=" + tile);
                return 0;
            }
            // 进攻的人**一律**不是客人，先在这里掐掉，不看敌意字段。
            // 为什么不能只靠下面的 HostileTo 判断：不宣而战时两边关系还是中立（MapEnter.UndeclaredPenalty
            // 只在按键那一刻扣好感，战斗本身走 BattleSession），那些人带着 intent="attack" 进来却
            // HostileTo==false —— 一设客人身份，他们会拿到 ThinkNode_ConditionalGuest 那条分支里的
            // JobGiver_PatientGoToBed（Humanlike.xml:437），受伤的进攻方会跑去睡被打那一方的床。
            if (string.Equals(intent, "attack", StringComparison.OrdinalIgnoreCase))
            {
                RimLog.Message(Prefix + " guest identity: intent=attack, nobody is marked as a guest tile=" +
                               tile + " pawns=" + pawns.Count);
                return 0;
            }
            int marked = 0;
            int skipped = 0;
            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn p = pawns[i];
                if (p == null || p.Destroyed || p.Dead)
                {
                    continue;
                }
                try
                {
                    if (p.Faction == null || p.Faction == mine || !FactionState.IsPlayerFaction(p.Faction))
                    {
                        skipped++;
                        RimLog.Message(Prefix + " guest identity: not a peer player's pawn, left as is id=" +
                                       p.thingIDNumber +
                                       " faction=" + (p.Faction != null ? p.Faction.loadID.ToString() : "null"));
                        continue;
                    }
                    if (!p.RaceProps.Humanlike || p.guest == null)
                    {
                        skipped++;
                        RimLog.Warning(Prefix + " guest identity: no guest tracker (not humanlike?), left as is id=" +
                                       p.thingIDNumber + " def=" + (p.def != null ? p.def.defName : "?"));
                        continue;
                    }
                    // 敌对的人（进攻 intent）不该有客人身份：原版 Guest 分支会拒绝并打一条 Error
                    //（Pawn_GuestTracker.cs:509）。这里先判、先跳，别让原版去刷红字。
                    if (p.Faction.HostileTo(mine))
                    {
                        skipped++;
                        RimLog.Message(Prefix + " guest identity: faction is hostile, staying an attacker (no guest status) id=" +
                                       p.thingIDNumber + " faction=" + p.Faction.loadID + " intent=" +
                                       (string.IsNullOrEmpty(intent) ? "?" : intent));
                        continue;
                    }
                    if (p.guest.HostFaction == mine && p.guest.GuestStatus == GuestStatus.Guest)
                    {
                        marked++;
                        RimLog.Message(Prefix + " guest identity: already a guest of mine id=" + p.thingIDNumber +
                                       " needs=" + NeedReport(p));
                        continue;
                    }
                    int needsBefore = p.needs != null && p.needs.AllNeeds != null ? p.needs.AllNeeds.Count : -1;
                    p.guest.SetGuestStatus(mine, GuestStatus.Guest);
                    if (p.guest.HostFaction != mine || p.guest.GuestStatus != GuestStatus.Guest)
                    {
                        // 走到这里说明原版把这次设置拒了（只有 HostileTo 那一条会拒绝）。
                        skipped++;
                        RimLog.Error(Prefix + " guest identity: vanilla REFUSED the guest status id=" + p.thingIDNumber +
                                     " faction=" + p.Faction.loadID +
                                     " hostile=" + p.Faction.HostileTo(mine) +
                                     " — the 6 needs will NOT exist for this pawn");
                        continue;
                    }
                    VerifyNeeds(p, "after SetGuestStatus");
                    marked++;
                    int needsAfter = p.needs != null && p.needs.AllNeeds != null ? p.needs.AllNeeds.Count : -1;
                    RimLog.Message(Prefix + " guest identity: marked id=" + p.thingIDNumber +
                                   " who=" + (p.LabelShort ?? "?") +
                                   " faction=" + p.Faction.loadID +
                                   " host=" + mine.loadID +
                                   " guestStatus=" + p.guest.GuestStatus +
                                   " tile=" + tile +
                                   " intent=" + (string.IsNullOrEmpty(intent) ? "?" : intent) +
                                   " needs=" + needsBefore + "->" + needsAfter +
                                   " have=" + NeedReport(p));
                }
                catch (Exception e)
                {
                    skipped++;
                    RimLog.Error(Prefix + " guest identity: marking failed id=" +
                                 (p != null ? p.thingIDNumber : -1) + ": " + e);
                }
            }
            RimLog.Message(Prefix + " guest identity: tile=" + tile + " marked=" + marked +
                           " skipped=" + skipped + "/" + pawns.Count +
                           " intent=" + (string.IsNullOrEmpty(intent) ? "?" : intent) +
                           " host=" + mine.loadID);
            return marked;
        }

        /// <summary>
        /// 摘掉「图主派系的客人」这个身份。**只摘 HostFaction == 本端玩家派系的那种**：
        /// 别人的囚犯 / 奴隶身份是原版另一条链（EscapeReturn 收件时自己会摘），这里一概不碰。
        /// 返回摘了几个。
        /// </summary>
        internal static int ClearGuestStatus(IList<Pawn> pawns, string why)
        {
            return ClearGuestStatus(pawns, why, false);
        }

        internal static int ClearGuestStatus(Pawn p, string why)
        {
            if (p == null)
            {
                return 0;
            }
            return ClearGuestStatus(new List<Pawn> { p }, why, false);
        }

        /// <summary>
        /// 收件端（人要回自己家了）：撤掉**任何** HostFaction。
        /// 为什么要一个更宽的版本：片段文件里 HostFaction 是按对方的 loadID 存的，
        /// 在两台机器编号恰好撞上时会落到"本端自己的派系"上；那种人回来以后
        /// 仍然是"自己派系的客人"，IsColonistPlayerControlled 直接 false（Verse/Pawn.cs:778-790），
        /// 玩家会看到"人回来了但指挥不动"。
        /// </summary>
        internal static int ClearAnyGuestStatus(IList<Pawn> pawns, string why)
        {
            return ClearGuestStatus(pawns, why, true);
        }

        /// <summary>
        /// 镜像图（别人的图在本机的那一份拷贝）上，**本端自己的小人**不许带着别人家的客人身份。
        ///
        /// 这个身份是图主端给的：访客一落地就被设为「图主派系的客人」（MarkAsGuests），而
        /// `hostFactionInt` 会跟着 Scribe 进片段文件 —— `Pawn_GuestTracker.ExposeData` 第一行就是
        /// `Scribe_References.Look(ref hostFactionInt, "hostFaction")`（RimWorld/Pawn_GuestTracker.cs:368-370）。
        /// 本端把别人的图当镜像载入时，自己的人就带着 HostFaction = **对方**派系回来了：Faction
        /// （归属）是对的，客人身份却是按对方那个世界成立的，在本机没有任何意义。
        ///
        /// 这一个字段在本机连带关掉两样东西，正好就是玩家报的「进了图人就不归我管、头像栏也没人」：
        ///   · `MapPawns.FreeColonists`（Verse/MapPawns.cs:151）→ `FreeHumanlikesOfFaction`
        ///     （Verse/MapPawns.cs:794）的判据里有 `HostFaction == null`，客人不算自由殖民者；
        ///   · `ColonistBar.CheckRecacheEntries`（RimWorld/ColonistBar.cs:210-227）按
        ///     `Find.Maps` 逐图取 `mapPawns.FreeColonists`，取不到人就排一个空分组；
        ///   · `Pawn.IsColonistPlayerControlled`（Verse/Pawn.cs:778-790）在 HostFaction != null 时
        ///     返回 `IsSlave`（=false）⇒ `Pawn.GetGizmos` 里那两道闸
        ///     （Verse/Pawn.cs:3360 征召/攻击、Verse/Pawn.cs:3507 区域策略/健康）整排不出。
        ///     现在人还能看见一颗「回家/撤退」，那是 TroopCommand 自己补的，不是原版操控。
        ///
        /// 只摘这一种：Faction == 本端玩家派系 且 GuestStatus == Guest 且 HostFaction 是**别人家的**
        /// 派系。本端自己的囚犯/奴隶（HostFaction == 本端）、别的玩家放在我这儿的客人
        /// （Faction != 本端）、被别的派系关起来的人（GuestStatus 不是 Guest）一个都不碰 ——
        /// 那些是真实状态，镜像端没有资格改。
        /// </summary>
        internal static int ClearForeignGuestStatusOnMirror(IList<Pawn> pawns, string why)
        {
            if (pawns == null || pawns.Count == 0)
            {
                return 0;
            }
            // 先认 mod 自己记下的 loadID（服务端=ofPlayer，客户端=握手时 adopted 的那个），
            // 再退回 ofPlayer：ofPlayer 只在原版 RecacheFactions 里重算，会话刚断 / 刚接上时
            // 可能是空的、或者指着别人的派系（见 FactionView.Ensure 的注释）。判错了这一个
            // 过滤器，下面一个都摘不掉，用户当场回到「人在图上但不归我管」。
            Faction mine = FactionState.FindFaction(FactionState.LocalFactionId());
            if (mine == null)
            {
                mine = LocalPlayer();
            }
            if (mine == null)
            {
                RimLog.Warning(Prefix + " guest identity: mirror cleanup skipped, no local player faction known (" +
                               why + ") — our pawns may stay guests of the map owner");
                return 0;
            }
            List<Pawn> targets = null;
            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn p = pawns[i];
                if (p == null || p.Destroyed || p.guest == null)
                {
                    continue;
                }
                Faction host;
                try
                {
                    host = p.guest.HostFaction;
                }
                catch
                {
                    continue;
                }
                if (host == null || host == mine || p.guest.GuestStatus != GuestStatus.Guest)
                {
                    continue;
                }
                if (p.Faction == null || p.Faction != mine)
                {
                    continue;
                }
                if (targets == null)
                {
                    targets = new List<Pawn>();
                }
                targets.Add(p);
            }
            if (targets == null)
            {
                return 0;
            }
            // 目标已经按「自己人 + 别人当主子」筛过一遍了，所以这里走 anyHostFaction 那条：
            // 窄版判据（host == mine）恰好是要摘的这堆的反面。
            return ClearGuestStatus(targets, why, true);
        }

        private static int ClearGuestStatus(IList<Pawn> pawns, string why, bool anyHostFaction)
        {
            if (pawns == null || pawns.Count == 0)
            {
                return 0;
            }
            Faction mine = LocalPlayer();
            int cleared = 0;
            for (int i = 0; i < pawns.Count; i++)
            {
                Pawn p = pawns[i];
                if (p == null || p.Destroyed || p.guest == null)
                {
                    continue;
                }
                try
                {
                    Faction host = p.guest.HostFaction;
                    if (host == null)
                    {
                        continue;
                    }
                    if (!anyHostFaction)
                    {
                        // 只处理"另一个玩家的人"。本端自己的囚犯 / 奴隶（NPC 战俘）走原版那条，
                        // 这里一个字都不许碰：那是原版羁押/越狱链，动了就是把别人家的囚犯放了。
                        // 判据和 MarkAsGuests 完全一致，而且刻意不依赖 FactionState.LocalFactionId()
                        //（那个在客户端握手完成之前会返回 0，靠它判"别人的派系"在开局阶段会误判）。
                        if (mine == null || host != mine || p.Faction == null || p.Faction == mine ||
                            !FactionState.IsPlayerFaction(p.Faction))
                        {
                            continue;
                        }
                    }
                    if (p.Faction == null)
                    {
                        // SetGuestStatus 的 Guest 分支第一句就是 pawn.Faction.HostileTo(newHost)
                        //（Pawn_GuestTracker.cs:509），Faction 为 null 会空引用。先落地派系再摘身份。
                        RimLog.Warning(Prefix + " guest identity: cannot clear guest status (no faction) id=" +
                                       p.thingIDNumber + " why=" + why);
                        continue;
                    }
                    string before = NeedReport(p);
                    p.guest.SetGuestStatus(null);
                    cleared++;
                    RimLog.Message(Prefix + " guest identity: cleared host=" + host.loadID +
                                   " id=" + p.thingIDNumber +
                                   " who=" + (p.LabelShort ?? "?") +
                                   " faction=" + p.Faction.loadID +
                                   " why=" + why +
                                   " needsBefore=" + before +
                                   " needsAfter=" + NeedReport(p));
                }
                catch (Exception e)
                {
                    RimLog.Warning(Prefix + " guest identity: clearing failed id=" +
                                   (p != null ? p.thingIDNumber : -1) + " why=" + why + ": " + e.Message);
                }
            }
            return cleared;
        }

        // ---- 需求取证 --------------------------------------------------------------------

        /// <summary>这 6 条需求里缺哪几条。Def 不存在（别的版本没这条需求）就不算缺。</summary>
        internal static List<string> MissingHostNeeds(Pawn p)
        {
            List<string> missing = new List<string>();
            if (p == null || p.needs == null)
            {
                return missing;
            }
            for (int i = 0; i < HostOnlyNeedDefNames.Length; i++)
            {
                NeedDef def = DefDatabase<NeedDef>.GetNamedSilentFail(HostOnlyNeedDefNames[i]);
                if (def == null)
                {
                    continue;
                }
                Need need;
                if (!p.needs.TryGetNeed(def, out need))
                {
                    missing.Add(HostOnlyNeedDefNames[i]);
                }
            }
            return missing;
        }

        internal static string NeedReport(Pawn p)
        {
            if (p == null || p.needs == null)
            {
                return "none";
            }
            string text = "";
            for (int i = 0; i < HostOnlyNeedDefNames.Length; i++)
            {
                NeedDef def = DefDatabase<NeedDef>.GetNamedSilentFail(HostOnlyNeedDefNames[i]);
                if (def == null)
                {
                    continue;
                }
                Need need;
                bool has = p.needs.TryGetNeed(def, out need);
                text += (text.Length > 0 ? "," : "") + HostOnlyNeedDefNames[i] + "=" + (has ? "y" : "N");
            }
            return text.Length > 0 ? text : "none";
        }

        /// <summary>
        /// 复核 6 条需求在不在；缺了就补调一次原版 public 入口，还缺就报错（这是这个功能的失败判据）。
        /// 反编译证据：`public void AddOrRemoveNeedsAsAppropriate()`（Pawn_NeedsTracker.cs:170）是 public，
        /// 而原版 SetGuestStatus 已经在 AddAndRemoveDynamicComponents 里调过它一次
        ///（PawnComponentsUtility.cs:373-376），所以正常情况下这里一条都不会缺。
        /// </summary>
        internal static void VerifyNeeds(Pawn p, string when)
        {
            try
            {
                if (p == null || p.needs == null)
                {
                    RimLog.Error(Prefix + " guest identity: pawn has no needs tracker id=" +
                                 (p != null ? p.thingIDNumber : -1) + " when=" + when);
                    return;
                }
                List<string> missing = MissingHostNeeds(p);
                if (missing.Count == 0)
                {
                    RimLog.Message(Prefix + " guest identity: needs ok id=" + p.thingIDNumber +
                                   " when=" + when + " have=" + NeedReport(p));
                    return;
                }
                RimLog.Warning(Prefix + " guest identity: needs MISSING id=" + p.thingIDNumber +
                               " when=" + when +
                               " missing=" + string.Join(",", missing.ToArray()) +
                               " — calling Pawn_NeedsTracker.AddOrRemoveNeedsAsAppropriate()");
                p.needs.AddOrRemoveNeedsAsAppropriate();
                List<string> still = MissingHostNeeds(p);
                if (still.Count == 0)
                {
                    RimLog.Message(Prefix + " guest identity: needs fixed id=" + p.thingIDNumber +
                                   " when=" + when + " have=" + NeedReport(p));
                }
                else
                {
                    RimLog.Error(Prefix + " guest identity: needs STILL missing after AddOrRemoveNeedsAsAppropriate id=" +
                                 p.thingIDNumber +
                                 " when=" + when +
                                 " missing=" + string.Join(",", still.ToArray()) +
                                 " host=" + (p.guest != null && p.guest.HostFaction != null
                                     ? p.guest.HostFaction.loadID.ToString()
                                     : "null"));
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " guest identity: needs check failed id=" +
                             (p != null ? p.thingIDNumber : -1) + ": " + e);
            }
        }

        // ---- 挡住客人身份带上来的副作用 ------------------------------------------------

        private static readonly HashSet<int> RefusedWarned = new HashSet<int>();

        /// <summary>
        /// 有一条"把别的玩家的人变成我的人"的路径被挡下来了。
        /// 挡下来不是让症状消失：**人还在、身份还是对方的**，只是这一跳被拒绝，日志里有 id / 派系可查。
        /// </summary>
        internal static void NoteRefusedAssetChange(Pawn p, string what)
        {
            try
            {
                RimLog.Error(Prefix + " guest identity: REFUSED — a pawn of another player would have been " + what +
                             " id=" + (p != null ? p.thingIDNumber : -1) +
                             " who=" + (p != null ? (p.LabelShort ?? "?") : "?") +
                             " faction=" + (p != null && p.Faction != null ? p.Faction.loadID.ToString() : "null"));
                if (p == null)
                {
                    return;
                }
                if (RefusedWarned.Count > 128)
                {
                    RefusedWarned.Clear();
                }
                if (RefusedWarned.Add(p.thingIDNumber))
                {
                    Messages.Message("对方玩家的小人不能被招募或奴役：那是别人的资产，人留在他自己的派系里。",
                                     MessageTypeDefOf.RejectInput, false);
                }
            }
            catch
            {
                // 提示失败不能反过来影响游戏流程
            }
        }
    }

    /// <summary>
    /// ① 不许自己走。
    ///
    /// 客人身份给原版多开了一条分支（Humanlike.xml）：
    ///   :429  &lt;li Class="ThinkNode_ConditionalGuest"&gt;   // 注释原文 "If you're a neutral guest,... exit the map"
    ///   :431    &lt;li Class="ThinkNode_ConditionalNonPlayerNonHostileFactionOrFactionless"&gt;  // 我们的人正好命中
    ///   :436      &lt;li Class="JobGiver_PatientGoToBed"&gt;     // 受伤的客人会去睡图主的床
    ///   :443      &lt;li Class="JobGiver_ExitMapBest"&gt;        // 没受伤就走人
    /// 而 ThinkNode_ConditionalGuest 的判据就是 `pawn.HostFaction != null &amp;&amp; !pawn.IsPrisoner`
    ///（ThinkNode_ConditionalGuest.cs:9-13）——HostFaction 一设，这条分支立刻对这个人成立。
    ///
    /// 挡法：直接关原版这个开关（ThinkNode_ConditionalGuest.Satisfied 对我们的人返回 false），
    /// 整条分支都不成立。**刻意不用"拦 JobGiver_ExitMap"那种更宽的刀**，原因有两个，
    /// 都是会牺牲玩家资产的：
    ///   1) 图主地图温度失控时，原版是靠 lord 的 LordToil_ExitMap（Duty 里的 JobGiver_ExitMapBest）
    ///      让访客撤出去的（LordJob_VisitColony.CreateGraph 的 Trigger_PawnExperiencingDangerousTemperatures，
    ///      LordJob_VisitColony.cs:44-53）——把 JobGiver 一刀切掉，受伤/中暑的客人会留在原地被烤死。
    ///   2) 老板按的「回家 / 撤退」也是 exitMap job（TroopCommand.cs:432-435 直接 StartJob），
    ///      一刀切会把这条路一起切掉。
    /// 关掉开关之后，这个人的思考结果与"改之前"完全一致（老的非殖民者兜底分支
    /// Humanlike.xml:455-461 一个字没动，它本来就靠落地时挂的 arrival lord 压着，
    /// 见 MapTransfer.AttachArrivalLord）。
    /// </summary>
    [HarmonyPatch(typeof(ThinkNode_ConditionalGuest), "Satisfied")]
    internal static class Patch_ThinkNode_ConditionalGuest_VisitorsStay
    {
        private static readonly HashSet<int> NotedOnce = new HashSet<int>();

        private static bool Prefix(Pawn pawn, ref bool __result)
        {
            try
            {
                if (!GuestIdentity.IsGuestOfMine(pawn))
                {
                    return true;
                }
                __result = false;
                // 这个节点每轮思考都会被问一次，不能每次都刷日志。
                if (RimLog.DiagOn || NotedOnce.Add(pawn.thingIDNumber))
                {
                    if (NotedOnce.Count > 256)
                    {
                        NotedOnce.Clear();
                    }
                    RimLog.Message(GuestIdentity.Prefix + " guest identity: guest think-branch disabled id=" +
                                   pawn.thingIDNumber + " who=" + (pawn.LabelShort ?? "?") +
                                   " (Humanlike.xml:429 -> JobGiver_PatientGoToBed / JobGiver_ExitMapBest)");
                }
                return false;
            }
            catch (Exception e)
            {
                RimLog.Warning(GuestIdentity.Prefix + " guest identity: guest-branch guard failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// ② 不许被招募。
    ///
    /// 拦两层：
    ///   a) InteractionWorker_RecruitAttempt.DoRecruit —— 入口。只在 RecruitUtility 拦的话，
    ///      原版照样会写"招募成功"的信、Tale、记录（InteractionWorker_RecruitAttempt.cs:177-197），
    ///      屏幕上是"招募成功"、人却没变，那是骗人的。
    ///   b) RecruitUtility.Recruit —— 硬不变量。任何别的路径（任务、调试、mod）最终都走它。
    /// </summary>
    [HarmonyPatch(typeof(InteractionWorker_RecruitAttempt))]
    [HarmonyPatch("DoRecruit")]
    // 重载按签名挑：DoRecruit(Pawn, Pawn, out string, out string, bool, bool)
    // ArgumentType.Out 是 Harmony 指定的 out 参数写法（typeof(...).MakeByRefType() 不能出现在特性里）。
    [HarmonyPatch(new[]
    {
        typeof(Pawn), typeof(Pawn), typeof(string), typeof(string), typeof(bool), typeof(bool)
    }, new[]
    {
        ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Out, ArgumentType.Out,
        ArgumentType.Normal, ArgumentType.Normal
    })]
    internal static class Patch_DoRecruit_RemotePlayerPawn
    {
        private static bool Prefix(Pawn recruitee, ref string letterLabel, ref string letter)
        {
            try
            {
                if (recruitee == null || !recruitee.RaceProps.Humanlike || !GuestIdentity.IsOtherPlayersPawn(recruitee))
                {
                    return true;
                }
                // 原方法是 out 参数，跳过原方法时调用方要读到值，必须在这里给出合法的 null。
                letterLabel = null;
                letter = null;
                GuestIdentity.NoteRefusedAssetChange(recruitee, "recruited");
                return false;
            }
            catch (Exception e)
            {
                RimLog.Warning(GuestIdentity.Prefix + " guest identity: recruit guard failed: " + e.Message);
                return true;
            }
        }
    }

    [HarmonyPatch(typeof(RecruitUtility), nameof(RecruitUtility.Recruit))]
    internal static class Patch_RecruitUtility_RemotePlayerPawn
    {
        private static bool Prefix(Pawn pawn)
        {
            try
            {
                if (pawn == null || !GuestIdentity.IsOtherPlayersPawn(pawn))
                {
                    return true;
                }
                GuestIdentity.NoteRefusedAssetChange(pawn, "recruited");
                return false;
            }
            catch (Exception e)
            {
                RimLog.Warning(GuestIdentity.Prefix + " guest identity: recruit invariant failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// ③ 不许被奴役。
    /// SetGuestStatus(Slave) 会把 Faction 直接改成 newHost（Pawn_GuestTracker.cs:475-489），
    /// 那是把别人玩家的资产转成自己的，和"被招募"是同一类事。
    ///
    /// Prisoner **故意不挡**：被打倒后俘走是原版流程，EscapeReturn 那条链（越狱 -> 打包回老板）
    /// 就是为它写的，挡掉等于删功能。
    ///
    /// 顺带在这一层复核需求：客人身份最终都是从这里进来的，Postfix 里点名打一次日志，
    /// 日志里能直接看到 6 条需求 y/N，不用再猜"到底建没建"。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_GuestTracker), nameof(Pawn_GuestTracker.SetGuestStatus))]
    internal static class Patch_SetGuestStatus_Guards
    {
        private static AccessTools.FieldRef<Pawn_GuestTracker, Pawn> _pawnField;
        private static bool _pawnFieldFailed;

        /// <summary>Pawn_GuestTracker.pawn 是 private（Pawn_GuestTracker.cs:14），只能反射取。</summary>
        private static Pawn OwnerOf(Pawn_GuestTracker tracker)
        {
            try
            {
                if (tracker == null || _pawnFieldFailed)
                {
                    return null;
                }
                if (_pawnField == null)
                {
                    try
                    {
                        _pawnField = AccessTools.FieldRefAccess<Pawn_GuestTracker, Pawn>("pawn");
                    }
                    catch
                    {
                        _pawnFieldFailed = true;
                        return null;
                    }
                }
                return _pawnField(tracker);
            }
            catch
            {
                return null;
            }
        }

        private static bool Prefix(Pawn_GuestTracker __instance, GuestStatus guestStatus)
        {
            try
            {
                if (guestStatus != GuestStatus.Slave)
                {
                    return true;
                }
                Pawn p = OwnerOf(__instance);
                if (p == null || !GuestIdentity.IsOtherPlayersPawn(p))
                {
                    return true;
                }
                GuestIdentity.NoteRefusedAssetChange(p, "enslaved");
                return false;
            }
            catch (Exception e)
            {
                RimLog.Warning(GuestIdentity.Prefix + " guest identity: slave guard failed: " + e.Message);
                return true;
            }
        }

        private static void Postfix(Pawn_GuestTracker __instance, GuestStatus guestStatus)
        {
            try
            {
                if (guestStatus != GuestStatus.Guest)
                {
                    return;
                }
                Pawn p = OwnerOf(__instance);
                if (!GuestIdentity.IsGuestOfMine(p))
                {
                    return;
                }
                GuestIdentity.VerifyNeeds(p, "SetGuestStatus(Guest) postfix");
            }
            catch (Exception e)
            {
                RimLog.Warning(GuestIdentity.Prefix + " guest identity: needs postfix failed: " + e.Message);
            }
        }
    }

    /// <summary>
    /// ④ 兜底：不许被并入我的殖民者。
    ///
    /// 原版 Pawn.SetFaction 第一句就是 `guest?.SetGuestStatus(null);`（Verse/Pawn.cs:2710），
    /// 也就是说"招募 / 被救入伙（Pawn_GuestTracker.Notify_PawnUndowned 里的 SetFaction(Faction.OfPlayer)）/
    /// 奴役 / 任何 mod 转换"都会顺手把客人身份摘掉、把人变成我的殖民者。
    /// 这里拦住"**我图上的客人** → 我的派系"这一跳；判据必须是"我图上的客人"，
    /// 否则会误伤回程包在收件端的 AcceptReturningTroops（那边也是 SetFaction(我的派系)，但那是对的）。
    ///
    /// 为什么用 requireGuestStatus:false：被俘以后（Prisoner）再被招募，是最危险的那条路，
    /// 那时候 HostFaction 仍然是我，但 GuestStatus 已经不是 Guest 了。
    /// </summary>
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.SetFaction))]
    internal static class Patch_SetFaction_GuestsStayRemote
    {
        private static bool Prefix(Pawn __instance, Faction newFaction)
        {
            try
            {
                Faction mine = Faction.OfPlayerSilentFail;
                if (mine == null || __instance == null || newFaction != mine)
                {
                    return true;
                }
                if (!GuestIdentity.IsGuestOfMine(__instance, false))
                {
                    return true;
                }
                GuestIdentity.NoteRefusedAssetChange(__instance, "moved into my faction");
                return false;
            }
            catch (Exception e)
            {
                RimLog.Warning(GuestIdentity.Prefix + " guest identity: set-faction guard failed: " + e.Message);
                return true;
            }
        }
    }

    /// <summary>
    /// ⑤ 人真的离开地图时把客人身份摘干净（需求 4：不然回到自己领地还挂着客人身份）。
    ///
    /// 原版 Pawn.ExitMap 只对"已释放的囚犯/奴隶"调 SetGuestStatus(null)（Verse/Pawn.cs:2558-2583），
    /// 普通客人**不会** —— hostFactionInt 会跟着 Scribe 进片段文件，
    /// 到了对面要么指向一个编号撞上的本地派系，要么解析失败刷红字。
    /// 所以在这个唯一出口上补一刀（Postfix 在原方法跑完之后，此时人已经 DeSpawn + PassToWorld）。
    /// </summary>
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.ExitMap))]
    internal static class Patch_Pawn_ExitMap_ClearGuest
    {
        private static void Postfix(Pawn __instance)
        {
            try
            {
                if (__instance == null)
                {
                    return;
                }
                GuestIdentity.ClearGuestStatus(__instance, "ExitMap");
            }
            catch (Exception e)
            {
                RimLog.Warning(GuestIdentity.Prefix + " guest identity: exit-map clear failed: " + e.Message);
            }
        }
    }
}
