using System;
using System.Reflection;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// Vanilla assumes exactly one player faction per game: FactionManager.ofPlayer keeps the last
    /// faction whose def has isPlayer=true. Two player-def factions in one world therefore break
    /// inspect/goodwill code (GoodwillSituationManager.GetSituations logs "Called GetSituations()
    /// for faction ..." every frame, Player.log spam).
    ///
    /// Fix (per process): the host keeps the vanilla PlayerColony as its player faction; every
    /// joining client owns a faction of def PeaceOrWarRemotePlayer, which is isPlayer=false by default.
    /// Before loading the world the client flips PeaceOrWarRemotePlayer.isPlayer=true and
    /// PlayerColony.isPlayer=false, so its process also has exactly one player faction.
    ///
    /// This is per process, not per game: N players still all exist, each process just treats the
    /// others as NPC colonies. Defs are static and saves store defName only, so flipping a def
    /// field never changes what is written to disk.
    ///
    /// 不变量（由谁负责）：只要这个世界里还有本端自己的殖民者派系（def = PeaceOrWarRemotePlayer、
    /// loadID == FactionState.LocalFactionId()），它就必须是本端进程的 player 派系 ——
    /// def.isPlayer = true、PlayerColony.isPlayer = false、且 FactionManager.ofPlayer 指向它。
    /// <see cref="Ensure"/> 每帧由 Session.Poll() 调一次，负责把这三件事一起摆正；
    /// <see cref="Restore"/> 只负责"这个世界里已经没有自己的派系了"那一种收场。
    /// </summary>
    public static class FactionView
    {
        private const string Prefix = Bootstrap.Prefix;

        public const string RemoteDefName = "PeaceOrWarRemotePlayer";

        private static bool flipped;

        /// <summary>FactionManager.ofPlayer 是 private 字段，原版只在 RecacheFactions 里重算。</summary>
        private static FieldInfo _ofPlayerField;
        private static bool _ofPlayerFieldGone;
        private static int _repairs;
        private static bool _repairFailedWarned;

        public static FactionDef RemoteDef => DefDatabase<FactionDef>.GetNamedSilentFail(RemoteDefName);

        /// <summary>
        /// 这个世界里属于本端的那个派系；没有世界 / 还不知道自己是谁时返回 null。
        /// 只认 mod 自己记下的 loadID（FactionState.LocalFactionId：服务端取 ofPlayer，
        /// 客户端取 PlayerFactionSync.ClientFactionId），不去猜"哪个 remote 派系像我"——
        /// 一局里有多个 remote 派系时猜错等于把别人家的殖民地认成自己的。
        /// </summary>
        private static Faction OwnFaction()
        {
            try
            {
                // Find.FactionManager 在 Current.Game == null 时自己就空引用，先挡掉。
                if (Current.Game == null)
                {
                    return null;
                }
                // 以 mod 自己记的 loadID 为准，**不能**以 ofPlayer 为准：一局里有多个
                // def = PeaceOrWarRemotePlayer 的玩家派系时，"ofPlayer 的 def 是 remote" 并不说明
                // 那就是我（原版 RecacheFactions 取的是列表里第一个）。
                int id = FactionState.LocalFactionId();
                Faction byId = id <= 0 ? null : FactionState.FindFaction(id);
                if (byId != null)
                {
                    return byId;
                }
                // 还不知道自己是谁（例如单机读入一份 MP 存档、没握过手）：退回原版口径，
                // 只在它的 def 正好是 remote 时才当成自己的，交给 Ensure 的判据继续核。
                return Faction.OfPlayerSilentFail;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Client side: make PeaceOrWarRemotePlayer the player def of this process.</summary>
        public static void ApplyClientView()
        {
            if (flipped)
            {
                return;
            }

            FactionDef remote = RemoteDef;
            FactionDef colony = FactionDefOf.PlayerColony;
            if (remote == null || colony == null)
            {
                RimLog.Error(Prefix + " faction view skipped: def " + RemoteDefName + " missing (is mod/Defs deployed?)");
                return;
            }

            bool colonyWasPlayer = colony.isPlayer;
            remote.isPlayer = true;
            colony.isPlayer = false;
            flipped = true;
            RimLog.Message(Prefix + " faction view client: " + colony.defName + ".isPlayer=false " +
                           remote.defName + ".isPlayer=true (was " + colonyWasPlayer + ")");
            // 世界已经加载时改 def 不会让 ofPlayer 自己重算（原版的 RecacheFactions 只在
            // FactionManager.Add / LoadAll 里跑），这里顺手指过去。
            Faction mine = OwnFaction();
            if (mine != null)
            {
                ForceOfPlayer(mine, "client view applied");
            }
        }

        /// <summary>
        /// 每帧复核不变量。谁把状态弄歪都会在一帧内被拉回正，尤其是**没走到握手的重连**：
        /// Session.Connect() 第一句就是 Shutdown()（Session.cs:354），Shutdown() 里
        /// FactionView.Restore()（Session.cs:651）会把 def 翻回原版，而只有握手成功之后的
        /// ApplyClientView（Session.cs:2244）才翻回来。超时 / 被拒 / 中途退出都会让人停在
        /// "主机派系才是 player、自己的不是"的状态，后果正好是玩家报的那两条：
        ///   · Caravan.IsPlayerControlled => Faction == Faction.OfPlayer
        ///     （RimWorld/Planet/Caravan.cs:95）⇒ 远行队点不进去、改不了路线、没有 gizmo；
        ///   · MapPawns.FreeColonists => FreeHumanlikesOfFaction(Faction.OfPlayer)
        ///     （Verse/MapPawns.cs:151 / :794）⇒ ColonistBar 逐图取 FreeColonists
        ///     （RimWorld/ColonistBar.cs:227）一个头像都排不出来。
        /// 反过来，当前世界里已经没有自己的派系（退回主菜单 / 换了别的存档）时把 def 还原，
        /// 否则下一次开单机新局会没有 player 派系。
        /// </summary>
        internal static void Ensure()
        {
            try
            {
                if (Current.Game == null)
                {
                    // Find.FactionManager 在 Current.Game == null 时自己就空引用
                    // （2026-12-08 19:07:27.032 那条 "packet handler failed: System.NullReferenceException
                    //   at Verse.Find.get_FactionManager" 踩的就是它）。没世界就没得保。
                    if (flipped && !Session.IsClient && !Session.IsServer)
                    {
                        // 已经不在任何会话里，世界上也没有自己的派系了：回原版。
                        Restore();
                    }
                    return;
                }
                if ((int)Current.ProgramState != (int)ProgramState.Playing)
                {
                    return;
                }

                Faction mine = OwnFaction();
                FactionDef remote = RemoteDef;
                if (remote == null)
                {
                    return;
                }
                if (mine == null || mine.def != remote)
                {
                    // 这个世界里没有本端自己的殖民者派系（换了一份存档 / 退回单机）：
                    // 客户端那套 def 在这份世界里没有意义，还原成原版，否则下一局没有 player 派系。
                    RestoreCore();
                    return;
                }

                FactionManager fm = Find.FactionManager;
                if (fm == null)
                {
                    return;
                }

                FactionDef colony = FactionDefOf.PlayerColony;
                bool defsOk = remote.isPlayer && (colony == null || !colony.isPlayer);
                bool playerOk = ReferenceEquals(Faction.OfPlayerSilentFail, mine);
                if (defsOk && playerOk)
                {
                    flipped = true;
                    return;
                }

                string what = (defsOk ? "" : "defs ") + (playerOk ? "" : "ofPlayer ");
                remote.isPlayer = true;
                if (colony != null)
                {
                    colony.isPlayer = false;
                }
                flipped = true;
                ForceOfPlayer(mine, "Ensure");
                _repairs++;
                if (_repairs <= 3 || _repairs % 300 == 0)
                {
                    RimLog.Message(Prefix + " faction view repaired #" + _repairs + " (" + what.Trim() + "): " +
                                   "local faction id=" + mine.loadID + " name=" + mine.Name +
                                   " is the player faction of this process again");
                }
            }
            catch (Exception e)
            {
                if (!_repairFailedWarned)
                {
                    _repairFailedWarned = true;
                    RimLog.Warning(Prefix + " faction view ensure failed (will keep trying silently): " + e.Message);
                }
            }
        }

        /// <summary>
        /// 把 FactionManager.ofPlayer 直接指到本端派系。原版没有公开入口，只有 private 字段
        /// （RimWorld/FactionManager.cs："private Faction ofPlayer;" / "public Faction OfPlayer => ofPlayer;"）。
        /// 同一个做法在 ServerLoad.cs:459-463（存档重绑派系）里已经在用。
        /// </summary>
        private static void ForceOfPlayer(Faction mine, string why)
        {
            try
            {
                if (mine == null || _ofPlayerFieldGone)
                {
                    return;
                }
                FactionManager fm = Find.FactionManager;
                if (fm == null)
                {
                    return;
                }
                if (_ofPlayerField == null)
                {
                    _ofPlayerField = typeof(FactionManager).GetField(
                        "ofPlayer", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (_ofPlayerField == null)
                    {
                        _ofPlayerFieldGone = true;
                        RimLog.Warning(Prefix + " faction view: FactionManager.ofPlayer not found — " +
                                       "ofPlayer will only follow vanilla recache");
                        return;
                    }
                }
                if (ReferenceEquals(_ofPlayerField.GetValue(fm), mine))
                {
                    return;
                }
                _ofPlayerField.SetValue(fm, mine);
                RimLog.Message(Prefix + " faction view: ofPlayer -> id=" + mine.loadID + " name=" + mine.Name +
                               " why=" + why);
            }
            catch (Exception e)
            {
                if (!_ofPlayerFieldGone)
                {
                    _ofPlayerFieldGone = true;
                    RimLog.Warning(Prefix + " faction view: forcing ofPlayer failed: " + e.Message);
                }
            }
        }

        /// <summary>Restore vanilla values so single-player sessions behave normally.</summary>
        public static void Restore()
        {
            if (!flipped)
            {
                return;
            }

            // 会话只是断了链路 / 正在重连：这个世界里自己的派系还在，翻回原版等于把
            // PlayerColony（在这个进程里是**别人**的派系）变成 player，本端殖民者当场
            // 不再归本端。等世界真的没了（退回主菜单 / 换存档）由 Ensure() 收尾。
            Faction mine = OwnFaction();
            if (mine != null && mine.def == RemoteDef)
            {
                Ensure();
                RimLog.Message(Prefix + " faction view kept: local faction id=" + mine.loadID +
                               " stays the player faction (world still loaded, Restore skipped)");
                return;
            }

            RestoreCore();
        }

        private static void RestoreCore()
        {
            if (!flipped)
            {
                return;
            }

            FactionDef remote = RemoteDef;
            if (remote != null)
            {
                remote.isPlayer = false;
            }

            FactionDef colony = FactionDefOf.PlayerColony;
            if (colony != null)
            {
                colony.isPlayer = true;
            }

            flipped = false;
            RimLog.Message(Prefix + " faction view restored: PlayerColony.isPlayer=true");
        }
    }
}
