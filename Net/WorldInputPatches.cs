using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// 玩家在世界地图上的输入 → 服务端命令。
    ///
    /// 这一层原来只有一个空口子：WorldCommandChannel.Send 没有任何调用者。现在它的调用者就是下面
    /// 两个 Prefix。本文件只做三件事：
    ///   1) 认出"这次调用是玩家点出来的"（按直接调用方的方法名认，见 GestureOf）；
    ///   2) 把目的地 / 是否重置暂停 / 到达动作打包成 WorldCommand 交给 WorldCommandChannel.Send；
    ///   3) 命令确实上路了、并且本机拿得到替代位置时，返回 false 压住原版本地执行。
    ///
    /// ── 为什么按调用方判断，而不是无条件拦 ───────────────────────────────────────
    /// StartPath / set_Paused 都是原版内部复用的底层方法，调用方不止玩家手势。1.7.5028 的
    /// Assembly-CSharp.il 里 Caravan_PathFollower::StartPath 一共 8 处 call/callvirt：
    ///
    ///   [2241739] RetainedCaravanData::Notify_CaravanFormed          —— 存档保留数据，内部
    ///   [2241778] RetainedCaravanData::Notify_CaravanFormed          —— 同上（第二处）
    ///   [4118469] CaravanArrivalActionUtility/&lt;&gt;c__DisplayClass0_0`1
    ///             /&lt;GetFloatMenuOptions&gt;b__0                       —— 玩家：右键菜单的到达动作 ★
    ///   [4132919] CaravanExitMapUtility::ExitMapAndCreateCaravan     —— 组队出图，内部
    ///   [4132978] CaravanExitMapUtility::ExitMapAndCreateCaravan     —— 同上（第二处）
    ///   [4144852] Caravan_PathFollower::ExposeData                   —— 读档恢复路径，内部
    ///   [4225408] WorldSelector::AutoOrderToTileNow                  —— 玩家：双击/点「去这里」★
    ///
    /// 无条件拦 ExposeData 那一处，读档后所有车队都不再走路；无条件拦 ExitMapAndCreateCaravan，
    /// 刚从地图里出发的队伍会永久停在图边（那支队伍是同一调用栈里刚创建的，主机端还没有它）。
    /// 所以只认 ★ 这两条，认不出的一律放行 —— 放行是安全的那一边。
    ///
    /// set_Paused 的调用方只有两个（同 IL）：
    ///   [2241754] RetainedCaravanData::Notify_CaravanFormed  —— 内部
    ///   [4128597] Caravan/&lt;GetGizmos&gt;b__123_3                —— 玩家：暂停/继续按钮 ★
    /// 那个 lambda 的完整逻辑是：if (!pather.Moving) return; pather.Paused = !pather.Paused;
    /// （配对的 getter 是 b__123_2 = get_Paused，gizmo 文案键 CommandPauseCaravan）。
    /// 另外：Caravan 自己没有 Paused 属性（IL 里没有 Caravan::set_Paused/get_Paused），
    /// 唯一入口就是 Caravan_PathFollower.Paused，所以拦这一处就够了。
    ///
    /// ── StopDead 为什么没拦 ──────────────────────────────────────────────────
    /// 任务里把 StopDead 当成"暂停/停止走这条"的落点，IL 表明它不是：全部 8 处调用点都在内部路径上
    ///   [4118518] CaravanArrivalActionUtility/.../&lt;GetFloatMenuOptions&gt;b__2 —— 已经站在目的地时
    ///             "set_Tile(目的地); StopDead(); arrivalAction.Arrived()"（先写 Tile，再停，拦 StopDead
    ///             拦不住那次 Tile 写入）
    ///   [4126945] Caravan::PostRemove          —— 队伍消失时的清理
    ///   [4129004] Caravan/&lt;GetGizmos&gt;b__123_16 —— 瞬移到目的地（set_Tile(Destination) 后 StopDead）
    ///   [4144856] Caravan_PathFollower::ExposeData        —— 读档失败兜底
    ///   [4145139] Caravan_PathFollower::PatherTickInterval —— 到达动作失效时
    ///   [4145188] Caravan_PathFollower::Notify_Teleported_Int
    ///   [4145345] Caravan_PathFollower::PatherArrived     —— 正常到达
    ///   [4145401] Caravan_PathFollower::PatherFailed      —— 走不通
    /// 拦任何一处都会打断"到达 / 走不通 / 销毁 / 瞬移"这些原版流程（例如拦 PatherArrived 里的那次，
    /// moving 留在 true，队伍会越过目的地继续走）。玩家的"停"在原版里就是暂停按钮，已经由
    /// set_Paused 那条覆盖。所以这里不拦 StopDead，理由写在交付说明里。
    /// </summary>
    internal static class WorldInputRouter
    {
        private const string Prefix = "[PeaceOrWar]";

        /// <summary>玩家这一次点的是哪种手势。</summary>
        internal enum Gesture
        {
            /// <summary>不是已知的玩家手势（原版内部调用）：不碰。</summary>
            None = 0,

            /// <summary>世界地图上的「去这里」：WorldSelector.AutoOrderToTileNow。</summary>
            GoHere = 1,

            /// <summary>右键菜单里的到达动作（进入据点 / 攻击据点 / 访问…）：CaravanArrivalActionUtility。</summary>
            ArrivalAction = 2,

            /// <summary>队伍 gizmo 上的暂停/继续按钮：Caravan 的 GetGizmos lambda。</summary>
            PauseToggle = 3,
        }

        private static bool? _forceHold;

        /// <summary>
        /// `-peaceorwar-worldhold`：强制走"压住本地执行"那条分支。
        ///
        /// 存在理由：默认情况下压不压住取决于本机有没有拿到替代位置（见 ShouldSuppressLocal），而现在
        /// 客户端自己的车队还没被主机接管，所以默认永远不会压住 —— 那"压住之后原版 UI 会不会卡在
        /// 已选择目的地"就没法实测。这个开关让那条分支可以被直接跑一遍。读法与 -peaceorwar-diag 一致
        /// （Bootstrap.cs:67 也是读 Environment.GetCommandLineArgs），不写任何配置。
        /// </summary>
        internal static bool ForceHold
        {
            get
            {
                if (!_forceHold.HasValue)
                {
                    bool on = false;
                    try
                    {
                        string[] args = Environment.GetCommandLineArgs();
                        for (int i = 0; i < args.Length; i++)
                        {
                            if (string.Equals(args[i], "-peaceorwar-worldhold", StringComparison.OrdinalIgnoreCase))
                            {
                                on = true;
                                break;
                            }
                        }
                    }
                    catch (Exception)
                    {
                        on = false;
                    }
                    _forceHold = on;
                }
                return _forceHold.Value;
            }
        }

        /// <summary>
        /// 往上翻栈帧，认出第一个"原版自己"的调用方。
        ///
        /// 为什么要跳帧：Prefix 是被 Harmony 从 StartPath 的方法体里调起来的，栈上从上到下依次是
        /// 本方法 → Prefix → 被补的方法本身（可能还夹着 Harmony/MonoMod 的跳板）。这些都跳过，
        /// 第一个剩下的非本 mod 帧才是原版调用方。
        ///
        /// 代价：一次点击一次 StackTrace。不是每 tick，可以接受。
        /// </summary>
        private static Gesture GestureOf()
        {
            StackTrace st;
            try
            {
                st = new StackTrace(false);
            }
            catch (Exception)
            {
                return Gesture.None;
            }
            for (int i = 0; i < st.FrameCount; i++)
            {
                MethodBase m;
                try
                {
                    StackFrame f = st.GetFrame(i);
                    m = f == null ? null : f.GetMethod();
                }
                catch (Exception)
                {
                    continue;
                }
                if (m == null)
                {
                    continue;
                }
                Type dt = m.DeclaringType;
                if (dt == null)
                {
                    continue;
                }
                string type = dt.FullName ?? dt.Name ?? "";
                if (type.Length == 0)
                {
                    continue;
                }
                // 本 mod / 补丁框架 / 被补的那个类型：都不是"调用方"。
                if (type.StartsWith("PeaceOrWar", StringComparison.Ordinal))
                {
                    continue;
                }
                if (type.StartsWith("HarmonyLib", StringComparison.Ordinal) ||
                    type.StartsWith("MonoMod", StringComparison.Ordinal) ||
                    type.StartsWith("System.", StringComparison.Ordinal))
                {
                    continue;
                }
                if (type == "RimWorld.Planet.Caravan_PathFollower")
                {
                    continue;
                }

                string name = m.Name ?? "";
                if (type == "RimWorld.Planet.WorldSelector" &&
                    name.IndexOf("AutoOrderToTile", StringComparison.Ordinal) >= 0)
                {
                    return Gesture.GoHere;
                }
                if (type.IndexOf("CaravanArrivalActionUtility", StringComparison.Ordinal) >= 0 &&
                    name.IndexOf("GetFloatMenuOptions", StringComparison.Ordinal) >= 0)
                {
                    return Gesture.ArrivalAction;
                }
                if (type == "RimWorld.Planet.Caravan" &&
                    name.IndexOf("GetGizmos", StringComparison.Ordinal) >= 0)
                {
                    return Gesture.PauseToggle;
                }

                // 第一个外部帧不是已知的玩家入口 —— 就是原版内部路径，放行。
                return Gesture.None;
            }
            return Gesture.None;
        }

        /// <summary>
        /// Caravan_PathFollower → 它所属的 Caravan。
        ///
        /// 原版没给反向引用：Caravan.pather 是 public，但 pather 那边只有 `private Caravan caravan`。
        /// 这里不去反射那个私有字段，而是扫一遍世界地图上的车队反查 —— 一次点击一次，几十条的量级，
        /// 不依赖字段名，跨版本更稳。
        /// </summary>
        private static Caravan OwnerOf(Caravan_PathFollower pather)
        {
            if (pather == null || Find.WorldObjects == null)
            {
                return null;
            }
            List<Caravan> caravans = Find.WorldObjects.Caravans;
            if (caravans == null)
            {
                return null;
            }
            for (int i = 0; i < caravans.Count; i++)
            {
                Caravan c = caravans[i];
                if (c != null && !c.Destroyed && ReferenceEquals(c.pather, pather))
                {
                    return c;
                }
            }
            return null;
        }

        /// <summary>
        /// 到达动作 → 线上的命令种类。主机端 ApplyTo 只实现了 Destination / EnterSettlement /
        /// AttackSettlement 三种，其它动作（访问、送礼…）降级成 Destination 并写进日志 ——
        /// 不假装主机能做它没做的事。
        /// </summary>
        private static int KindOf(CaravanArrivalAction action, out string note)
        {
            note = "";
            if (action == null)
            {
                return WorldCmdKind.Destination;
            }
            if (action is CaravanArrivalAction_Enter)
            {
                return WorldCmdKind.EnterSettlement;
            }
            if (action is CaravanArrivalAction_AttackSettlement)
            {
                return WorldCmdKind.AttackSettlement;
            }
            note = " actionDowngraded=" + action.GetType().Name + "(host has no handler)";
            return WorldCmdKind.Destination;
        }

        /// <summary>
        /// 本机要不要停手：只有"这个车队的位置已经由服务端提供"的时候才压住本地执行。
        ///
        /// 这不只是保守，是必须。客户端自己派系的车队现在由客户端自己算：
        ///   CaravanSync.SimulatedHere（CaravanSync.cs:423-434）在服务端对"有在线客户端的派系"返回
        ///   false（主机不算、不发），在客户端只对自己的派系返回 true；
        ///   CaravanSync.HandleRoute（CaravanSync.cs:1809）把本地派系的路线直接丢掉；
        ///   Patch_CaravanMirrorDrivesMove 对本地派系返回 false（CaravanSync.cs:2125），不冻结。
        /// 也就是说：客户端把自己的车队按下去之后，服务端不会接手，也不会下发它的位置 —— 屏幕上就是
        /// 钉死不动，正是"玩家点了什么都没有"。所以判据取"本机已经有这支车队的 mirror"
        /// （CaravanSync.IsMirrored），和 CaravanSync.cs:2129-2131 那句 "we only stop a caravan whose
        /// position we can actually supply" 是同一条规则。
        ///
        /// 什么时候这条会变成 true：等主机能接管客户端派系的车队（Currently TODO(架构)）。
        /// 那一侧一落地，这里不用再改就自动开始压住本地执行。
        /// </summary>
        private static bool ShouldSuppressLocal(Caravan c)
        {
            if (ForceHold)
            {
                return true;
            }
            try
            {
                if (c == null || c.Faction == null)
                {
                    return false;
                }
                return CaravanSync.IsMirrored(c.Faction.loadID, CaravanSync.PublishedLabel(c));
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string GateText(Caravan c)
        {
            if (ForceHold)
            {
                return " gate=forced(-peaceorwar-worldhold)";
            }
            bool mirror = false;
            try
            {
                mirror = c != null && c.Faction != null &&
                         CaravanSync.IsMirrored(c.Faction.loadID, CaravanSync.PublishedLabel(c));
            }
            catch (Exception)
            {
                mirror = false;
            }
            return " gate=hostDrives:" + (mirror ? "yes" : "no");
        }

        /// <summary>
        /// Caravan_PathFollower.StartPath 的 Prefix 主体。
        /// 返回 true = 压住原版执行（命令已经交给服务端）；返回 false = 原版照常执行。
        /// </summary>
        internal static bool InterceptStartPath(Caravan_PathFollower pather, PlanetTile destTile,
                                                CaravanArrivalAction arrivalAction, bool resetPauseStatus)
        {
            try
            {
                if (!Session.IsClient)
                {
                    // 服务端要真执行。这里也顺带挡住主机自己的世界地图操作。
                    return false;
                }
                Gesture gesture = GestureOf();
                if (gesture != Gesture.GoHere && gesture != Gesture.ArrivalAction)
                {
                    // 读档恢复 / 存档保留数据 / 组队出图 —— 都不是玩家手势。
                    return false;
                }
                if (!Session.HandshakeOk)
                {
                    RimLog.Warning(Prefix + " world input NOT sent (handshake pending) gesture=" + gesture +
                                   " tile=" + destTile.tileId + " → local execution allowed");
                    return false;
                }
                Caravan c = OwnerOf(pather);
                if (c == null)
                {
                    RimLog.Warning(Prefix + " world input: no caravan owns this pather gesture=" + gesture +
                                   " tile=" + destTile.tileId + " → local execution allowed");
                    return false;
                }
                int mine = FactionState.LocalFactionId();
                if (mine == 0 || c.Faction == null || c.Faction.loadID != mine)
                {
                    // 别人的车队在本机本来就是只读显示，拦了会误伤（也会把它们钉死）。
                    return false;
                }

                string note;
                int kind = KindOf(arrivalAction, out note);
                int tile = destTile.tileId;
                string label = CaravanSync.PublishedLabel(c);
                bool sent = WorldCommandChannel.Send(c.Faction.loadID, label, kind, tile, resetPauseStatus);
                if (!sent)
                {
                    RimLog.Warning(Prefix + " world input NOT sent (no host connection) owner=" + c.Faction.loadID +
                                   " label=" + label + " tile=" + tile + " gesture=" + gesture +
                                   " → local execution allowed");
                    return false;
                }
                bool suppress = ShouldSuppressLocal(c);
                // 一行说清：谁、去哪、哪条路点出来的、这次压没压住本地执行。
                RimLog.Message(Prefix + " world input StartPath owner=" + c.Faction.loadID + " label=" + label +
                               " tile=" + tile + " kind=" + WorldCmdKind.Name(kind) +
                               " gesture=" + gesture + " resetPause=" + resetPauseStatus +
                               " suppress=" + (suppress ? 1 : 0) + GateText(c) + note);
                return suppress;
            }
            catch (Exception e)
            {
                // 钩子自己出问题一律放行：宁可这一层不生效，也不能让原版点不动。
                RimLog.Error(Prefix + " world input StartPath hook failed: " + e);
                return false;
            }
        }

        /// <summary>
        /// Caravan_PathFollower.set_Paused 的 Prefix 主体。value 是原版要写进去的新值：
        /// true = 暂停，false = 继续。
        /// </summary>
        internal static bool InterceptPaused(Caravan_PathFollower pather, bool value)
        {
            try
            {
                if (!Session.IsClient)
                {
                    return false;
                }
                if (GestureOf() != Gesture.PauseToggle)
                {
                    return false;
                }
                if (!Session.HandshakeOk)
                {
                    RimLog.Warning(Prefix + " world input NOT sent (handshake pending) gesture=PauseToggle value=" +
                                   value + " → local execution allowed");
                    return false;
                }
                Caravan c = OwnerOf(pather);
                if (c == null || c.Faction == null)
                {
                    return false;
                }
                int mine = FactionState.LocalFactionId();
                if (mine == 0 || c.Faction.loadID != mine)
                {
                    return false;
                }
                int kind = value ? WorldCmdKind.Pause : WorldCmdKind.Resume;
                string label = CaravanSync.PublishedLabel(c);
                bool sent = WorldCommandChannel.Send(c.Faction.loadID, label, kind, -1, false);
                if (!sent)
                {
                    RimLog.Warning(Prefix + " world input NOT sent (no host connection) owner=" + c.Faction.loadID +
                                   " label=" + label + " kind=" + WorldCmdKind.Name(kind) +
                                   " → local execution allowed");
                    return false;
                }
                bool suppress = ShouldSuppressLocal(c);
                RimLog.Message(Prefix + " world input set_Paused owner=" + c.Faction.loadID + " label=" + label +
                               " kind=" + WorldCmdKind.Name(kind) + " gesture=PauseToggle" +
                               " suppress=" + (suppress ? 1 : 0) + GateText(c));
                return suppress;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " world input set_Paused hook failed: " + e);
                return false;
            }
        }
    }

    /// <summary>
    /// 世界地图上「去这里」/「进入据点」/「攻击据点」的落点。
    /// 原版签名（1.7.5028，反编译原文）：
    ///   public bool StartPath(PlanetTile destTile, CaravanArrivalAction arrivalAction,
    ///                         bool repathImmediately = false, bool resetPauseStatus = true)
    /// repathImmediately 不参与命令（主机端固定传 true，和两个玩家入口一样）。
    /// </summary>
    [HarmonyPatch(typeof(Caravan_PathFollower), nameof(Caravan_PathFollower.StartPath))]
    internal static class Patch_CaravanStartPathInput
    {
        private static bool Prefix(Caravan_PathFollower __instance, PlanetTile destTile,
                                   CaravanArrivalAction arrivalAction, bool resetPauseStatus)
        {
            return !WorldInputRouter.InterceptStartPath(__instance, destTile, arrivalAction, resetPauseStatus);
        }
    }

    /// <summary>
    /// 队伍 gizmo 上的暂停/继续。原版签名：public bool Paused { get; set; }
    /// 用 __0 而不是参数名绑定，避免属性 setter 的参数名（value）在各版本/编译器下变化。
    /// </summary>
    [HarmonyPatch(typeof(Caravan_PathFollower), "set_Paused")]
    internal static class Patch_CaravanPausedInput
    {
        private static bool Prefix(Caravan_PathFollower __instance, bool __0)
        {
            return !WorldInputRouter.InterceptPaused(__instance, __0);
        }
    }
}
