using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    // Lets a player rename their own faction; the new name is broadcast to everyone.
    internal static class FactionRename
    {
        private static readonly FieldInfo NameField =
            typeof(Faction).GetField("name", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        // ---- "no world yet" -----------------------------------------------------------
        // Find.FactionManager => World.factionManager (Verse/Find.cs:188): the getter dereferences
        // a null World, so `Find.FactionManager == null` throws before the comparison. Find.World
        // does not throw (returns Current.CreatingWorld, possibly null), so it must be evaluated
        // first. Faction.OfPlayerSilentFail ends in `return Find.FactionManager.OfPlayer;`
        // (RimWorld/Faction.cs) and is the same hole behind another name. Order, always:
        // Current.Game -> Find.World -> field/property. Same as SettlementSync.cs:563.
        private static long _lastNoWorldMs;

        /// <summary>At most one such line every 10 s.</summary>
        private static void LogNoWorld(string text)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastNoWorldMs < 10000L)
            {
                return;
            }
            _lastNoWorldMs = now;
            RimLog.Warning(text);
        }

        public static void Request(string raw)
        {
            string name = (raw ?? "").Trim();
            if (name.Length == 0)
            {
                return;
            }
            if (name.Length > 40)
            {
                name = name.Substring(0, 40);
            }

            // Faction.OfPlayerSilentFail 收尾是 Find.FactionManager.OfPlayer，世界没加载时
            // 自己就抛 NRE。
            if (Current.Game == null || Find.World == null || Find.FactionManager == null)
            {
                LogNoWorld(Bootstrap.Prefix + " faction rename: world not loaded yet, request skipped name=" + name);
                return;
            }
            Faction mine = Faction.OfPlayerSilentFail;
            if (mine == null)
            {
                return;
            }

            var msg = new FactionRenamePacket();
            msg.FactionId = mine.loadID;
            msg.Name = name;

            if (Session.IsServer)
            {
                Apply(msg.FactionId, msg.Name);
                Broadcast(msg);
            }
            else if (Session.IsClient)
            {
                RimLog.Message(Bootstrap.Prefix + " faction rename request name=" + name);
                Session.SendToHost(NetCodec.IdFactionRename, msg);
            }
        }

        // Host side: a client asked to rename.
        public static void HandleRequest(NetPeer from, FactionRenamePacket msg)
        {
            try
            {
                if (msg == null || string.IsNullOrEmpty(msg.Name))
                {
                    return;
                }
                // 主机也可能在没世界的时候收到这条包（退出到主菜单但服务器对象还活着，或正在
                // 读档）。以前会一路撞进 Apply 的 Find.FactionManager 抛 NRE，被本方法的 catch
                // 记成"失败"；现在按"世界没加载"安静跳过。
                if (Current.Game == null || Find.World == null || Find.FactionManager == null)
                {
                    LogNoWorld(Bootstrap.Prefix + " faction rename: world not loaded yet, request packet skipped id=" +
                               msg.FactionId);
                    return;
                }
                int factionId = msg.FactionId;
                if (!PlayerFactionSync.TryGetAssignedFactionId(from, out factionId))
                {
                    return;
                }
                msg.FactionId = factionId;
                if (!Apply(factionId, msg.Name))
                {
                    // 主机这边理论上一定有自己的派系记录；真没有就别造替身（EnsureOtherPlayerFaction
                    // 在主机端是拒绝工作的），留一行证据即可。
                    RimLog.Warning(Bootstrap.Prefix + " faction rename: host has no faction id=" + factionId +
                                   " (name not applied)");
                }
                Broadcast(msg);
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " faction rename request failed: " + e.Message);
            }
        }

        // Client side: host broadcast the final name.
        public static void HandleBroadcast(FactionRenamePacket msg)
        {
            try
            {
                if (msg == null || string.IsNullOrEmpty(msg.Name))
                {
                    return;
                }
                // 客户端在世界下载完之前就会收到这条广播（主机改名了，我们还在下载）。此刻既不能
                // 改名也不能造替身：Apply 的 Find.FactionManager 和 EnsureOtherPlayerFaction 的
                // Find.FactionManager 都是 World.* 的解引用。先按"世界没加载"安静跳过。
                if (Current.Game == null || Find.World == null || Find.FactionManager == null)
                {
                    LogNoWorld(Bootstrap.Prefix + " faction rename: world not loaded yet, broadcast skipped id=" +
                               msg.FactionId);
                    return;
                }
                if (Apply(msg.FactionId, msg.Name))
                {
                    return;
                }
                // 对端（这台机器）世界里还没有这个派系。以前这里就静默丢了，名字永远补不上。
                // 现在先按主机给的名字把替身派系造出来（exact 模式，不拼 " colony"），再落名字。
                Faction stand = PlayerFactionSync.EnsureOtherPlayerFaction(msg.FactionId, msg.Name, true);
                if (stand == null)
                {
                    RimLog.Warning(Bootstrap.Prefix + " faction rename: no faction id=" + msg.FactionId +
                                   " and no stand-in could be built (name dropped)");
                    return;
                }
                if (!Apply(msg.FactionId, msg.Name))
                {
                    RimLog.Warning(Bootstrap.Prefix + " faction rename: stand-in built but name still not applied id=" +
                                   msg.FactionId);
                    return;
                }
                RimLog.Message(Bootstrap.Prefix + " faction rename: stand-in created then renamed id=" +
                               msg.FactionId + " name=" + msg.Name);
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " faction rename apply failed: " + e.Message);
            }
        }

        private static void Broadcast(FactionRenamePacket msg)
        {
            NetManager net = Session.Net;
            if (net != null && net.PeerCount > 0)
            {
                net.Broadcast(NetCodec.Pack(NetCodec.IdFactionRename, msg));
            }
        }

        /// <summary>
        /// 给"上线补齐"那条链路用：只改名字，不广播。目标派系还没建出来时 Apply 会静默什么都不做，
        /// 所以调用方必须先把替身派系建出来（SettlementSync.HandleNameList 就是这么做的）。
        /// </summary>
        internal static void ApplyName(int factionId, string name)
        {
            Apply(factionId, name);
        }

        /// <summary>改名字。返回 true 表示 FactionManager 里确实有这个 loadID 并被改掉了。</summary>
        private static bool Apply(int factionId, string name)
        {
            if (NameField == null)
            {
                return false;
            }
            // 这是三个入口共用的落地函数（HandleBroadcast / HandleRequest / SettlementSync 的
            // ApplyName），所以守卫放在这里而不是只放调用方。旧写法在 Current.Game == null 时
            // 直接撞 Verse.Find.get_FactionManager -> World.factionManager 抛 NRE。
            if (Current.Game == null || Find.World == null || Find.FactionManager == null)
            {
                LogNoWorld(Bootstrap.Prefix + " faction rename: world not loaded yet, name not applied id=" +
                           factionId);
                return false;
            }
            List<Faction> all = Find.FactionManager.AllFactionsListForReading;
            if (all == null)
            {
                // allFactions 在字段上有初始值，但 ExposeData 走的是
                // Scribe_Collections.Look(ref allFactions, ...)：读档时节点缺失就能把它置空。
                // 列表没就绪时按同一类"没准备好"跳过，别在 all.Count 上抛。
                LogNoWorld(Bootstrap.Prefix + " faction rename: faction list not ready, name not applied id=" +
                           factionId);
                return false;
            }
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null && all[i].loadID == factionId)
                {
                    NameField.SetValue(all[i], name);
                    RimLog.Message(Bootstrap.Prefix + " faction renamed id=" + factionId + " name=" + name);
                    return true;
                }
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(Settlement), "GetGizmos")]
    internal static class Patch_SettlementRenameGizmo
    {
        private static void Postfix(Settlement __instance, ref IEnumerable<Gizmo> __result)
        {
            try
            {
                if (__instance == null || __instance.Faction == null || !__instance.Faction.IsPlayer)
                {
                    return;
                }
                var list = new List<Gizmo>();
                if (__result != null)
                {
                    foreach (Gizmo g in __result)
                    {
                        list.Add(g);
                    }
                }
                list.Add(new Command_Action
                {
                    defaultLabel = "\u91cd\u547d\u540d\u6d3e\u7cfb",
                    defaultDesc = "\u4fee\u6539\u4f60\u7684\u6d3e\u7cfb\u540d\u79f0\uff0c\u5176\u4ed6\u73a9\u5bb6\u4f1a\u540c\u6b65\u770b\u5230\u3002",
                    action = delegate
                    {
                        Find.WindowStack.Add(new Dialog_RenameFactionOur());
                    }
                });
                __result = list;
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " rename gizmo failed: " + e.Message);
            }
        }
    }

    internal sealed class Dialog_RenameFactionOur : Window
    {
        private string text;

        public Dialog_RenameFactionOur()
        {
            // 窗口构造函数里抛异常会直接崩 UI。世界没加载时 OfPlayerSilentFail 会抛
            // （Find.FactionManager.OfPlayer），所以先把空世界挡在外面，名字留空。
            Faction mine = Current.Game == null || Find.World == null || Find.FactionManager == null
                ? null
                : Faction.OfPlayerSilentFail;
            text = mine != null ? mine.Name : "";
            doCloseX = false;
            closeOnAccept = false;
            closeOnCancel = false;
            forcePause = true;
            absorbInputAroundWindow = true;
        }

        public override Vector2 InitialSize => new Vector2(460f, 160f);

        public override void DoWindowContents(Rect inRect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width, 30f), "\u6d3e\u7cfb\u540d\u79f0");
            Text.Font = GameFont.Small;
            text = Widgets.TextField(new Rect(0f, 40f, inRect.width, 30f), text ?? "");
            if (Widgets.ButtonText(new Rect(0f, inRect.height - 35f, 140f, 35f), "\u786e\u5b9a"))
            {
                FactionRename.Request(text);
                Close();
            }
            if (Widgets.ButtonText(new Rect(150f, inRect.height - 35f, 140f, 35f), "\u53d6\u6d88"))
            {
                Close();
            }
        }


    }
}
