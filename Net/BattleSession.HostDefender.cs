using Verse;

namespace PeaceOrWar.Net
{
    internal static partial class BattleSession
    {
        // ================= 本文件已清空（2026-12-11 改判） =================
        //
        // 这里原来是「主机当防守方（host-as-defender）」那一整套特例。按用户 2026-12-11 拍板
        // （总纲 B′1、总纲:106「由此可以扔掉的代码」）：
        //   「主机不再是中立裁判、不再跑战斗副本，主机就是普通的地图拥有者。主机当防守方不再是特例。」
        //
        // 所以整节删除，删掉的每一样都记在这里免得以后有人以为是漏了：
        //   · HostOwnMapAt            —— 换成 Misc.cs 的 OwnRealMapAt（谁都是这么找自己那张图的）；
        //   · HostDefenderPrepare     —— 主机不再"把真图存成本机快照再让 MapMirror 载成副本"，
        //                               检查点改成"图主把整图快照发到主机硬盘"，见 Copy.cs / TakeCheckpoint；
        //   · MapUniqueIdClash        —— 只因为"本地存盘再载入"才会撞 uniqueID，副本没了就不需要；
        //   · HostDefenderDetach /
        //     DetachOwnMap / ReattachOwnMap /
        //     ReattachRetryTick / DetachWatchdogTick / ApplyTargetDetached
        //                             —— 「把真图摘出 Current.Game.Maps」这套是给"同格并存真图与副本"
        //                                用的。现在防守方就在自己的真图上打，同格没有第二张图，摘图这件事
        //                                整个消失（连带着 Patches.cs 里的存档挡板也不需要了）；
        //   · HostDefenderCopyReady   —— 换成 Request.cs 的 SendViewSignal / Copy.cs 的 OpenViewForAttacker；
        //   · HostDefenderFinish /
        //     HostDefenderAbort /
        //     HostDefenderRecover     —— 没有摘图就没有"插回"；异常收尾现在走 Finish.cs 的 Abort，
        //                                主机那一步是 Copy.cs 的 HostDefenderGone；
        //   · HostDefenderFightingNow —— 那是世界层输入闸的判据，冻结闸整套已删。
        //
        // 还留着、但**不是**特例的：Misc.cs 里的 SafeCurrentMap / RepointCamera / FirstRealMap /
        // ClearLocalSelection / OwnRealMapAt —— 它们是通用的，谁都可以用。
    }
}
