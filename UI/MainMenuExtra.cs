using System;
using System.Collections.Generic;
using HarmonyLib;
using PeaceOrWar.Net;
using RimWorld;
using UnityEngine;
using Verse;

namespace PeaceOrWar.UI
{
    /// <summary>
    /// Adds one "server" entry to the main menu right below "New colony"; it opens a small hub
    /// with "start server" / "join server" and the host-side ledger switch. Injected into the
    /// vanilla option list (OptionListingUtility.DrawOptionListing) so layout stays vanilla.
    /// </summary>
    [HarmonyPatch(typeof(OptionListingUtility), nameof(OptionListingUtility.DrawOptionListing))]
    public static class Patch_MainMenuMultiplayerOptions
    {
        private const string LogPrefix = Bootstrap.Prefix;
        private const string ServerLabel = "\u670d\u52a1\u5668";
        private const string HostLabel = "\u5f00\u542f\u670d\u52a1\u5668";
        private const string JoinLabel = "\u52a0\u5165\u670d\u52a1\u5668";

        private static ListableOption serverOption;

        [HarmonyPrefix]
        public static void Prefix(List<ListableOption> optList)
        {
            try
            {
                if (Current.ProgramState != ProgramState.Entry || optList == null)
                {
                    return;
                }

                // Only the main menu has a "NewColony" entry; insert right after it, once per list.
                string newColony = "NewColony".Translate();
                int at = -1;
                bool already = false;
                for (int i = 0; i < optList.Count; i++)
                {
                    ListableOption option = optList[i];
                    if (option == null)
                    {
                        continue;
                    }

                    if (option.label == ServerLabel || option.label == HostLabel || option.label == JoinLabel)
                    {
                        already = true;
                        break;
                    }

                    if (at < 0 && option.label == newColony)
                    {
                        at = i;
                    }
                }

                if (already || at < 0)
                {
                    return;
                }

                serverOption ??= new ListableOption(ServerLabel, ShowServerDialog, "Start a server or join one");
                optList.Insert(at + 1, serverOption);
            }
            catch (Exception e)
            {
                RimLog.Error(LogPrefix + " main menu options failed: " + e);
            }
        }

        private static void ShowServerDialog()
        {
            Find.WindowStack.Add(new Dialog_ServerMenu());
        }

        internal static void StartHost()
        {
            try
            {
                Session.EnableRunInBackground();
                if (!Session.IsServer && !Session.StartServer(NetProtocol.DefaultPort))
                {
                    Find.WindowStack.Add(new Dialog_MessageBox(
                        "\u5f00\u542f\u670d\u52a1\u5668\u5931\u8d25\uff1aUDP \u7aef\u53e3 " + NetProtocol.DefaultPort + " \u88ab\u5360\u7528\u3002\n\n" +
                        "\u6700\u5e38\u89c1\u7684\u539f\u56e0\uff1a\u4e0a\u4e00\u4e2a\u6e38\u620f\u8fdb\u7a0b\u8fd8\u6ca1\u9000\u5e72\u51c0\uff08\u4efb\u52a1\u7ba1\u7406\u5668\u91cc RimWorld.exe \u8fd8\u5728\uff09\u3002\n" +
                        "\u628a\u6240\u6709\u6e38\u620f\u7a97\u53e3\u5173\u6389\u3001\u7b49\u51e0\u79d2\u518d\u5f00\uff0c\u7136\u540e\u91cd\u65b0\u70b9\u300c\u670d\u52a1\u5668\u300d\u3002",
                        "\u786e\u5b9a", null, null, null, "\u5f00\u542f\u670d\u52a1\u5668\u5931\u8d25"));
                    RimLog.Error(LogPrefix + " menu start server: bind failed, told player");
                    return;
                }

                Find.WindowStack.Add(new Page_SelectScenario());
                RimLog.Message(LogPrefix + " menu start server: picking scenario next (ledger=" + LedgerSettings.Enabled + ")");
            }
            catch (Exception e)
            {
                RimLog.Error(LogPrefix + " menu start server failed: " + e);
            }
        }

        internal static void ShowJoinDialog()
        {
            Find.WindowStack.Add(new Dialog_JoinServer());
        }
    }

    /// <summary>Main-menu hub: start a server (with the ledger switch) or join one.</summary>
    public sealed class Dialog_ServerMenu : Window
    {
        private const string LedgerLabel = "\u8bb0\u5f55\u6bcf\u65e5\u8d26\u672c\uff08\u5ba1\u8ba1\u7528\uff09";
        private const string CancelLabel = "\u53d6\u6d88";
        private bool ledgerEnabled;

        public Dialog_ServerMenu()
        {
            doCloseX = true;
            closeOnCancel = true;
            closeOnAccept = false;
            drawShadow = true;
            absorbInputAroundWindow = true;
            forcePause = false;
            ledgerEnabled = LedgerSettings.Enabled;
        }

        public override Vector2 InitialSize => new Vector2(460f, 250f);

        public override void DoWindowContents(Rect inRect)
        {
            Widgets.CheckboxLabeled(new Rect(0f, 0f, inRect.width, 28f), LedgerLabel, ref ledgerEnabled);
            LedgerSettings.Enabled = ledgerEnabled;
            Widgets.Label(new Rect(0f, 34f, inRect.width, 60f),
                "\u5173\u95ed\u540e\u4e0d\u5199\u6bcf\u65e5\u8d26\u672c\uff0c\u8de8\u73a9\u5bb6\u56de\u6eda\u4e5f\u5c31\u6ca1\u6709\u5ba1\u8ba1\u6570\u636e\u3002\u5f00\u670d\u524d\u8bbe\u5b9a\uff0c\u8fd0\u884c\u4e2d\u4e0d\u518d\u6539\u3002");

            float by = inRect.height - 40f;
            if (Widgets.ButtonText(new Rect(0f, by, 108f, 36f), "\u5f00\u542f\u670d\u52a1\u5668"))
            {
                LedgerSettings.Enabled = ledgerEnabled;
                Close();
                Patch_MainMenuMultiplayerOptions.StartHost();
            }

            if (Widgets.ButtonText(new Rect(116f, by, 108f, 36f), "\u52a0\u5165\u670d\u52a1\u5668"))
            {
                Close();
                Patch_MainMenuMultiplayerOptions.ShowJoinDialog();
            }

            if (Widgets.ButtonText(new Rect(232f, by, 108f, 36f), "\u8f7d\u5165\u670d\u52a1\u5668"))
            {
                Close();
                ServerLoad.ShowDialog();
            }

            if (Widgets.ButtonText(new Rect(348f, by, 108f, 36f), CancelLabel))
            {
                Close();
            }
        }
    }

    /// <summary>Ask for host:port and connect. The world loads through the normal join path.</summary>
    public sealed class Dialog_JoinServer : Window
    {
        private string address = "localhost:7777";

        public Dialog_JoinServer()
        {
            doCloseX = true;
            closeOnCancel = true;
            closeOnAccept = false;
            drawShadow = true;
            absorbInputAroundWindow = true;
            forcePause = false;
        }

        public override Vector2 InitialSize => new Vector2(460f, 210f);

        public override void DoWindowContents(Rect inRect)
        {
            float y = 0f;
            Widgets.Label(new Rect(0f, y, inRect.width, 28f), "服务器地址（主机名或 IP:端口）");
            y += 30f;
            address = Widgets.TextField(new Rect(0f, y, inRect.width, 32f), address);
            y += 40f;
            Widgets.Label(new Rect(0f, y, inRect.width, 40f), "加入后用鼠标在世界地图选一块地，按 Next 或回车确认降落。");

            var joinRect = new Rect(0f, inRect.height - 40f, 130f, 36f);
            if (Widgets.ButtonText(joinRect, "加入"))
            {
                Join();
            }

            var cancelRect = new Rect(140f, inRect.height - 40f, 130f, 36f);
            if (Widgets.ButtonText(cancelRect, "取消"))
            {
                Close();
            }
        }

        private void Join()
        {
            string text = (address ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                RimLog.Warning(Bootstrap.Prefix + " join dialog: empty address");
                return;
            }

            string host = text;
            int port = NetProtocol.DefaultPort;
            int colon = text.LastIndexOf(':');
            if (colon > 0 && colon < text.Length - 1)
            {
                host = text.Substring(0, colon);
                int.TryParse(text.Substring(colon + 1), out port);
            }

            RimLog.Message(Bootstrap.Prefix + " menu join: connecting " + host + ":" + port);
            Close();
            Session.Connect(host, port);
            DownloadWait.Begin("\u6b63\u5728\u8fde\u63a5\u670d\u52a1\u5668\u2026");
        }
    }
}
