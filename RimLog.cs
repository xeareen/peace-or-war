using System.Diagnostics;
using System.IO;
using Verse;

namespace PeaceOrWar
{
    /// <summary>
    /// Two game instances share %USERPROFILE%\...\Player.log in this Waylith build
    /// (`-logFile` is ignored), so net/session events also go to a per-process file:
    /// &lt;Mods\PeaceOrWar&gt;\logs\PeaceOrWar-&lt;pid&gt;.log. Verify scripts tail that file.
    /// </summary>
    public static class RimLog
    {
        /// <summary>
        /// 高频诊断（mirror diag / mirror mine / caravan draw）的开关。默认**关**：
        /// 2026-12-04 17:1x 那局这三类每 5 秒各刷几十行，一局一千八百多行，把真正的错误埋了。
        /// 需要时命令行加 `-peaceorwar-diag` 打开。
        /// </summary>
        public static bool DiagOn;

        private static string _path;

        public static string Path
        {
            get
            {
                if (_path == null)
                {
                    string root = ModPaths.Root;
                    if (string.IsNullOrEmpty(root))
                    {
                        return null;
                    }
                    string dir = System.IO.Path.Combine(root, "logs");
                    Directory.CreateDirectory(dir);
                    _path = System.IO.Path.Combine(dir, "PeaceOrWar-" + Process.GetCurrentProcess().Id + ".log");
                }
                return _path;
            }
        }

        public static void Message(string text)
        {
            Log.Message(text);
            Write(text);
        }

        public static void Warning(string text)
        {
            Log.Warning(text);
            Write(text);
        }

        public static void Error(string text)
        {
            Log.Error(text);
            // Tag errors so verify scripts can assert "PeaceOrWar logged zero errors" without
            // guessing from message wording.
            Write("[err] " + text);
        }

        private static void Write(string text)
        {
            try
            {
                string path = Path;
                if (path == null)
                {
                    return;
                }
                File.AppendAllText(path, System.DateTime.Now.ToString("HH:mm:ss.fff") + " " + text + "\n");
            }
            catch
            {
                // Logging must never break the session; drop the file copy.
            }
        }
    }
}
