using System;
using System.IO;

using RimWorld;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// Client side: the host is gone (announced, disconnected or silent). Show one dialog with the
    /// two things a player actually needs: save my colony and leave, or wait for the link to come back.
    /// </summary>
    internal static class HostLostUi
    {
        private const string Prefix = "[PeaceOrWar] ";

        private static bool _open;

        /// <summary>Name of the reconnect copy written when the host vanished, empty if none.</summary>
        internal static string LastSavedName = "";

        internal static void Show(string reason)
        {
            try
            {
                if (_open)
                {
                    return;
                }
                _open = true;
                LastSavedName = SaveResumeCopy();
                Find.WindowStack.Add(new Dialog_HostLost(reason));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "host lost dialog failed: " + e);
            }
        }

        /// <summary>
        /// Writes the client's own colony as the reconnect copy (Saves/PeaceOrWar-&lt;match&gt;-f&lt;fid&gt;-&lt;tick&gt;-&lt;sha&gt;.rws),
        /// so that the next join can pick it up without a vanilla save.
        /// </summary>
        internal static string SaveResumeCopy()
        {
            try
            {
                if (Current.Game == null || Find.Maps == null || Find.Maps.Count == 0)
                {
                    RimLog.Message(Prefix + "host lost: no map to save, reconnect copy skipped");
                    return "";
                }
                Map map = Find.CurrentMap ?? Find.Maps[0];
                int fid = Faction.OfPlayer == null ? 0 : Faction.OfPlayer.loadID;
                if (fid <= 0)
                {
                    fid = PlayerFactionSync.ClientFactionId;
                }
                if (fid <= 0)
                {
                    RimLog.Warning(Prefix + "host lost: no player faction, reconnect copy skipped");
                    return "";
                }
                long tick = Find.TickManager == null ? 0L : Find.TickManager.TicksAbs;
                string temp = "PeaceOrWar-offline";
                GameDataSaveLoader.SaveGame(temp);
                string path = GenFilePaths.FilePathForSavedGame(temp);
                byte[] bytes = File.ReadAllBytes(path);
                try
                {
                    File.Delete(path);
                }
                catch (Exception) { }
                string name = SaveResume.KeepLocalCopy(bytes, fid, (int)tick);
                RimLog.Message(Prefix + "host lost: local colony saved faction=" + fid + " tick=" + tick + " bytes=" + bytes.Length + " name=" + name);
                return name ?? "";
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + "host lost: reconnect copy failed: " + e.Message);
                return "";
            }
        }

        internal static void ShowMatchMismatch(string expected, string host)
        {
            try
            {
                Find.WindowStack.Add(new Dialog_MatchMismatch(expected, host));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "match mismatch dialog failed: " + e);
            }
        }

        internal static void ShowJoinFailed(string reason)
        {
            try
            {
                Find.WindowStack.Add(new Dialog_JoinFailed(reason));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "join failed dialog failed: " + e);
            }
        }

        internal static void ShowRejoin()
        {
            try
            {
                Find.WindowStack.Add(new Dialog_Rejoin());
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "rejoin dialog failed: " + e);
            }
        }
        internal static void Closed()
        {
            _open = false;
        }

        internal static void Reset()
        {
            _open = false;
        }
    }

    internal sealed class Dialog_HostLost : Window
    {
        private const string Prefix = "[PeaceOrWar] ";

        private readonly string _reason;
        private readonly long _openedAt;
        private string _savedName;

        /// <summary>Name of the reconnect copy that the next join will pick up.</summary>
        public string SavedName
        {
            get
            {
                if (!string.IsNullOrEmpty(_savedName))
                {
                    return _savedName;
                }
                return HostLostUi.LastSavedName ?? "";
            }
        }

        public Dialog_HostLost(string reason)
        {
            _reason = reason ?? "";
            _openedAt = DateTime.Now.Ticks;
            forcePause = false;
            absorbInputAroundWindow = false;
            closeOnAccept = false;
            closeOnCancel = false;
            doCloseX = false;
            preventCameraMotion = false;
        }

        public override Vector2 InitialSize
        {
            get { return new Vector2(560f, 280f); }
        }

        public override void PostClose()
        {
            base.PostClose();
            HostLostUi.Closed();
        }

        public override void DoWindowContents(Rect inRect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width, 34f), "\u4e0e\u670d\u52a1\u5668\u65ad\u5f00");
            Text.Font = GameFont.Small;

            long seconds = (DateTime.Now.Ticks - _openedAt) / TimeSpan.TicksPerSecond;
            string match = string.IsNullOrEmpty(SaveSync.MatchId) ? "?" : SaveSync.MatchId;
            string body = "\u6700\u540e\u4e00\u6b21\u6536\u5230\u4e3b\u673a\u6d88\u606f\uff1a\u7ea6 " + seconds + " \u79d2\u524d\n" +
                          "\u672c\u5c40\uff1a" + match + "\n" +
                          "\u539f\u56e0\uff1a" + DescribeReason() + "\n\n" +
                          (string.IsNullOrEmpty(SavedName)
                              ? "\u4f60\u53ef\u4ee5\u5148\u628a\u81ea\u5df1\u7684\u6b96\u6c11\u5b58\u4e0b\u6765\u518d\u9000\u51fa\uff0c\u6216\u8005\u7559\u5728\u8fd9\u91cc\u7b49\u91cd\u8fde\uff08\u540e\u53f0\u6bcf 2 \u79d2\u91cd\u8bd5\u4e00\u6b21\uff09\u3002"
                              : "\u5df2\u4fdd\u5b58\u5230\u672c\u673a\uff1a" + SavedName + "\n\u4e0b\u6b21\u91cd\u8fde\u4f1a\u81ea\u52a8\u8bfb\u8fd9\u4efd\uff1b\u73b0\u5728\u53ef\u4ee5\u9000\u51fa\uff0c\u6216\u7ee7\u7eed\u7b49\u5f85\u91cd\u8fde\u3002");
            Widgets.Label(new Rect(0f, 40f, inRect.width, 150f), body);

            float y = inRect.height - 44f;
            if (Widgets.ButtonText(new Rect(0f, y, 220f, 36f), "\u4fdd\u5b58\u5e76\u9000\u51fa"))
            {
                SaveAndQuit();
            }
            if (Widgets.ButtonText(new Rect(236f, y, 200f, 36f), "\u7b49\u5f85\u91cd\u8fde"))
            {
                Close(true);
            }
        }

        private string DescribeReason()
        {
            if (string.IsNullOrEmpty(_reason))
            {
                return "\u672a\u77e5";
            }
            if (_reason == "menu")
            {
                return "\u4e3b\u673a\u9000\u51fa\u4e86\u5bf9\u5c40";
            }
            if (_reason == "silent")
            {
                return "\u8d85\u8fc7 10 \u79d2\u6ca1\u6536\u5230\u4e3b\u673a\u6d88\u606f";
            }
            return _reason;
        }

        private void SaveAndQuit()
        {
            try
            {
                string name = SavedName;
                if (string.IsNullOrEmpty(name))
                {
                    name = HostLostUi.SaveResumeCopy();
                }
                if (string.IsNullOrEmpty(name))
                {
                    name = "PeaceOrWar-offline-" + (string.IsNullOrEmpty(SaveSync.MatchId) ? "nomatch" : SaveSync.MatchId) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    GameDataSaveLoader.SaveGame(name);
                }
                _savedName = name;
                RimLog.Message(Prefix + "host lost: saved local colony name=" + name);
                GenScene.GoToMainMenu();
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "host lost save failed: " + e);
            }
        }
    }

    internal sealed class Dialog_MatchMismatch : Window
    {
        private const string Prefix = "[PeaceOrWar] ";

        private readonly string _expected;
        private readonly string _hostMatch;

        public Dialog_MatchMismatch(string expected, string hostMatch)
        {
            _expected = expected ?? "";
            _hostMatch = hostMatch ?? "";
            forcePause = false;
            absorbInputAroundWindow = false;
            closeOnAccept = false;
            closeOnCancel = false;
            doCloseX = false;
            preventCameraMotion = false;
        }

        public override Vector2 InitialSize
        {
            get { return new Vector2(560f, 250f); }
        }

        public override void DoWindowContents(Rect inRect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width, 34f), "\u4e0d\u662f\u540c\u4e00\u5c40");
            Text.Font = GameFont.Small;
            string body = "\u4f60\u4e0a\u4e00\u6b21\u5728\u7684\u5bf9\u5c40\u662f\uff1a" + _expected + "\n"
                          + "\u73b0\u5728\u8fde\u4e0a\u7684\u4e3b\u673a\u5f00\u7684\u662f\uff1a" + _hostMatch + "\n\n"
                          + "\u4e0d\u662f\u540c\u4e00\u5c40\uff0c\u6ca1\u6709\u529e\u6cd5\u7ee7\u7eed\u4f60\u539f\u6765\u7684\u6b96\u6c11\u5730\u3002";
            Widgets.Label(new Rect(0f, 40f, inRect.width, 120f), body);
            float by = inRect.height - 40f;
            if (Widgets.ButtonText(new Rect(0f, by, 200f, 36f), "\u4fdd\u5b58\u5e76\u9000\u51fa"))
            {
                try
                {
                    string name = "PeaceOrWar-offline-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    GameDataSaveLoader.SaveGame(name);
                    RimLog.Message(Prefix + "match mismatch: saved offline as " + name);
                }
                catch (Exception e)
                {
                    RimLog.Error(Prefix + "match mismatch save failed: " + e);
                }
                Close(true);
                GenScene.GoToMainMenu();
                return;
            }
            if (Widgets.ButtonText(new Rect(212f, by, 200f, 36f), "\u4ecd\u7136\u8fde\u5165"))
            {
                Close(true);
            }
        }
    }
    internal sealed class Dialog_JoinFailed : Window
    {
        private readonly string _reason;

        public Dialog_JoinFailed(string reason)
        {
            _reason = reason ?? "";
            doCloseX = false;
            closeOnCancel = false;
            closeOnAccept = false;
            closeOnClickedOutside = false;
            absorbInputAroundWindow = true;
            forcePause = true;
        }

        public override Vector2 InitialSize => new Vector2(560f, 230f);

        public override void DoWindowContents(Rect inRect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width, 34f), "\u8fde\u63a5\u5931\u8d25");
            Text.Font = GameFont.Small;
            Widgets.Label(new Rect(0f, 44f, inRect.width, inRect.height - 100f), _reason);
            if (Widgets.ButtonText(new Rect(0f, inRect.height - 44f, 160f, 36f), "\u91cd\u8bd5"))
            {
                Close(true);
                Session.ReconnectLast();
            }
            if (Widgets.ButtonText(new Rect(172f, inRect.height - 44f, 160f, 36f), "\u53d6\u6d88"))
            {
                Close(true);
                Session.Shutdown();
            }
        }
    }

    internal sealed class Dialog_Rejoin : Window
    {
        public Dialog_Rejoin()
        {
            doCloseX = false;
            closeOnCancel = false;
            closeOnAccept = false;
            closeOnClickedOutside = false;
            absorbInputAroundWindow = true;
            forcePause = true;
        }

        public override Vector2 InitialSize => new Vector2(600f, 250f);

        public override void DoWindowContents(Rect inRect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width, 34f), "\u5df2\u91cd\u65b0\u8fde\u63a5");
            Text.Font = GameFont.Small;
            Widgets.Label(new Rect(0f, 44f, inRect.width, inRect.height - 110f),
                "\u8fde\u4e0a\u4e86\u670d\u52a1\u5668\uff0c\u4f46\u4f60\u7684\u4e16\u754c\u53ef\u80fd\u5df2\u7ecf\u843d\u540e\u4e8e\u4e3b\u673a\u3002\n\u91cd\u65b0\u540c\u6b65\u4f1a\u56de\u5230\u4e3b\u83dc\u5355\u3001\u91cd\u65b0\u4e0b\u8f7d\u4e16\u754c\u5e76\u8f7d\u5165\u4f60\u7684\u6b96\u6c11\u5730\u3002");
            if (Widgets.ButtonText(new Rect(0f, inRect.height - 44f, 340f, 36f), "\u91cd\u65b0\u540c\u6b65\uff08\u56de\u4e3b\u83dc\u5355\u5e76\u81ea\u52a8\u8fde\u56de\uff09"))
            {
                Close(true);
                Session.QueueAutoRejoin();
                GenScene.GoToMainMenu();
            }
            if (Widgets.ButtonText(new Rect(352f, inRect.height - 44f, 120f, 36f), "\u7a0d\u540e"))
            {
                Close(true);
            }
        }
    }
}