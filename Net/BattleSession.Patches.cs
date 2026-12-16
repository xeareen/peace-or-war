using HarmonyLib;
using Verse;

namespace PeaceOrWar.Net
{
    internal static partial class BattleSession
    {
        // ================= 补丁：全部撤掉（2026-12-11 改判） =================
        //
        // 这个文件原来挂九条补丁，全都是为了一件事：**战斗期间把防守方的本地世界冻住**
        // （那会儿战斗在服务端的中立副本里打，防守方自己的图必须停 tick、挡输入、挡存档，
        //  还要把真图暂时摘出 Current.Game.Maps）。挂过的九条，签名当时都逐条对着
        //  Assembly-CSharp.dll（1.7.5028）核过：
        //   1. Map.MapPreTick(Map)                              prefix false
        //   2. Map.MapPostTick(Map)                             prefix false
        //   3. TickList.Tick(TickList)                          prefix false（三张全局 tick 表）
        //   4. MapInterface.HandleMapClicks()                   prefix false
        //   5. MapInterface.HandleLowPriorityInput()            prefix false
        //   6. Selector.Select(object, bool, bool)              prefix false
        //   7. WorldInterface.HandleLowPriorityInput()          prefix false
        //   8. Storyteller.TryFire(FiringIncident, bool)        prefix false
        //   9. GameDataSaveLoader.SaveGame(string)              prefix false（priority = First）
        //
        // 按用户 2026-12-11 拍板（总纲 B′1 / 总纲:106）：
        //   「战斗归地图拥有者（防守方）算，主机不再当中立裁判、不再跑战斗副本」——
        //   **防守方就在自己的真图上打**，它要继续 tick、玩家要继续能点、也要能照常存档。
        //   所以"冻结闸"这个前提没有了，九条补丁一并撤掉（撤掉 ≠ 空转：它们现在一条都不挂，
        //   没有 prefix 会再把 tick / 点击 / 存档 拦掉）。
        //   连带消失的判据：FrozenByBattle / AnyFrozenMapNow / HostDefenderFightingNow /
        //   FrozenLocal / FrozenMap / 冻结诊断计数（_blockedPreTick…）与 FreezeSummary。
        //
        // RegisterPatches 这个入口还要留着：Bootstrap.cs:26 在调它（那个文件不在本轮可改范围）。
        // 口径按 fail-open：一条都不挂，只打一行日志说清为什么。
        internal static void RegisterPatches(Harmony harmony)
        {
            RimLog.Message(Prefix + " battle: 冻结闸已按 2026-12-11 改判撤掉 —— " +
                           "战斗在图主（防守方）自己的真图上打，不再冻 tick、不再挡输入、不再挡存档，" +
                           "九条补丁一条都不挂（harmony=" + (harmony != null) + "）");
        }
    }
}
