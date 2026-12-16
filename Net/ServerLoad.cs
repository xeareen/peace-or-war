using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>Sidecar written next to every PeaceOrWar save file so the loader can tell whose colony it is.</summary>
    public sealed class SaveMeta
    {
        public string Match { get; set; } = "";
        public int FactionId { get; set; }
        public string FactionName { get; set; } = "";
        public int Tick { get; set; }
        public long Bytes { get; set; }
        public string Sha { get; set; } = "";
        public string Source { get; set; } = "";
        public long SavedUtcTicks { get; set; }
    }

    /// <summary>
    /// Server menu: list the saves PeaceOrWar produced (host uploads and local copies) and load one.
    /// Loading a colony that is not the local player's means switching identity, so the loader
    /// flips the faction defs and rebinds FactionManager.ofPlayer after the game starts.
    /// </summary>
    internal static class ServerLoad
    {
        private const string Prefix = "[PeaceOrWar] ";
        internal const string HostStoreDir = "PeaceOrWar-saves";
        private const string LoadTempName = "PeaceOrWarLoadTemp";

        internal sealed class Entry
        {
            public string Path;
            public string Name;
            public SaveMeta Meta;
            public bool HasMeta;
            public bool FromHostStore;
        }

        private static bool _pending;
        private static SaveMeta _pendingMeta;
        private static readonly Dictionary<string, bool> MapCache = new Dictionary<string, bool>();

        /// <summary>Entries the last Scan() dropped because the save holds no map.</summary>
        internal static int LastHiddenMappless;

        internal static bool IsLoading
        {
            get { return _pending; }
        }

        internal static void Reset()
        {
            _pending = false;
            _pendingMeta = null;
        }

        internal static void WriteMeta(string rwsPath, SaveMeta meta)
        {
            try
            {
                if (string.IsNullOrEmpty(rwsPath) || meta == null)
                {
                    return;
                }
                meta.SavedUtcTicks = DateTime.UtcNow.Ticks;
                File.WriteAllText(rwsPath + ".json", JsonSerializer.Serialize(meta));
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + "save meta write failed: " + e.Message);
            }
        }

        internal static SaveMeta ReadMeta(string rwsPath)
        {
            try
            {
                string p = rwsPath + ".json";
                if (!File.Exists(p))
                {
                    return null;
                }
                return JsonSerializer.Deserialize<SaveMeta>(File.ReadAllText(p));
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>True when the save file has at least one map: a &lt;maps&gt; block that is not self-closing.</summary>
        internal static bool FileHasMaps(string path)
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists)
                {
                    return false;
                }
                string key = path + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
                bool cached;
                if (MapCache.TryGetValue(key, out cached))
                {
                    return cached;
                }
                bool hasMaps = false;
                using (StreamReader sr = new StreamReader(path, Encoding.UTF8))
                {
                    char[] buf = new char[65536];
                    string tail = "";
                    int n;
                    while ((n = sr.Read(buf, 0, buf.Length)) > 0)
                    {
                        string chunk = tail + new string(buf, 0, n);
                        int i = chunk.IndexOf("<maps", StringComparison.Ordinal);
                        while (i >= 0)
                        {
                            int j = i + 5;
                            while (j < chunk.Length && char.IsWhiteSpace(chunk[j]))
                            {
                                j++;
                            }
                            if (j < chunk.Length && chunk[j] == '>')
                            {
                                hasMaps = true;
                                break;
                            }
                            i = chunk.IndexOf("<maps", i + 5, StringComparison.Ordinal);
                        }
                        if (hasMaps)
                        {
                            break;
                        }
                        tail = chunk.Length > 5 ? chunk.Substring(chunk.Length - 5) : chunk;
                    }
                }
                MapCache[key] = hasMaps;
                return hasMaps;
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + "save map check failed: " + e.Message + " path=" + path);
                return false;
            }
        }

        internal static List<Entry> Scan()
        {
            var list = new List<Entry>();
            try
            {
                string hostRoot = Path.Combine(GenFilePaths.SaveDataFolderPath, HostStoreDir);
                if (Directory.Exists(hostRoot))
                {
                    foreach (string dir in Directory.GetDirectories(hostRoot))
                    {
                        foreach (string f in Directory.GetFiles(dir, "*.rws"))
                        {
                            list.Add(MakeEntry(f, true));
                        }
                    }
                }
                string localRoot = GenFilePaths.SavedGamesFolderPath;
                if (Directory.Exists(localRoot))
                {
                    foreach (string f in Directory.GetFiles(localRoot, "PeaceOrWar-*.rws"))
                    {
                        list.Add(MakeEntry(f, false));
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save scan failed: " + e);
            }
            var seen = new Dictionary<string, Entry>();
            foreach (Entry e2 in list)
            {
                string key = (e2.Meta != null ? e2.Meta.Match : "?") + "|" + (e2.Meta != null ? e2.Meta.FactionId : 0);
                Entry cur;
                if (!seen.TryGetValue(key, out cur) || (e2.Meta != null && (cur.Meta == null || e2.Meta.Tick > cur.Meta.Tick)))
                {
                    seen[key] = e2;
                }
            }
            var unique = new List<Entry>(seen.Values);
            unique.Sort((a, b) => b.Meta != null && a.Meta != null ? b.Meta.SavedUtcTicks.CompareTo(a.Meta.SavedUtcTicks) : 0);
            var usable = new List<Entry>();
            int hiddenMappless = 0;
            foreach (Entry e5 in unique)
            {
                if (e5.Meta == null)
                {
                    continue;
                }
                if (FileHasMaps(e5.Path))
                {
                    usable.Add(e5);
                }
                else
                {
                    hiddenMappless++;
                }
            }
            LastHiddenMappless = hiddenMappless;
            if (hiddenMappless > 0)
            {
                RimLog.Message(Prefix + "save list: hidden mappless=" + hiddenMappless);
            }
            // 列表只列「主机自己的殖民地」存档：每个对局一行，取 tick 最大的一份。
            // 玩家上传的存档留在盘上，等那个玩家重连时取回，不进主机的列表。
            var own = new List<Entry>();
            int players = 0;
            foreach (Entry e3 in usable)
            {
                if (e3.Meta.Source == "host")
                {
                    own.Add(e3);
                }
                else
                {
                    players++;
                }
            }
            RimLog.Message(Prefix + "save list: own=" + own.Count + " players=" + players);
            var best = new Dictionary<string, Entry>();
            var order = new List<string>();
            foreach (Entry e4 in own)
            {
                string match = e4.Meta.Match ?? "";
                if (!best.ContainsKey(match))
                {
                    best[match] = e4;
                    order.Add(match);
                }
            }
            var result = new List<Entry>();
            foreach (string match in order)
            {
                result.Add(best[match]);
            }
            return result;
        }

        private static Entry MakeEntry(string path, bool fromHostStore)
        {
            SaveMeta meta = ReadMeta(path);
            return new Entry
            {
                Path = path,
                Name = Path.GetFileNameWithoutExtension(path),
                Meta = meta,
                HasMeta = meta != null,
                FromHostStore = fromHostStore
            };
        }

        internal static void ShowDialog()
        {
            try
            {
                List<Entry> entries = Scan();
                Find.WindowStack.Add(new Dialog_LoadGame(entries, LastHiddenMappless));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save list dialog failed: " + e);
            }
        }

        internal static void ConfirmDelete(Entry entry)
        {
            try
            {
                string name = entry == null ? "" : (string.IsNullOrEmpty(entry.Name) ? entry.Path : entry.Name);
                Find.WindowStack.Add(new Dialog_MessageBox("\u5220\u9664\u5b58\u6863\u201c" + name + "\u201d\uff1f\n\u5220\u9664\u540e\u4e0d\u80fd\u6062\u590d\u3002", "\u5220\u9664", delegate { Delete(entry); }, "\u53d6\u6d88", null, "\u5220\u9664\u5b58\u6863"));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save delete dialog failed: " + e);
            }
        }

        internal static void Delete(Entry entry)
        {
            try
            {
                if (entry == null || string.IsNullOrEmpty(entry.Path))
                {
                    return;
                }
                if (File.Exists(entry.Path))
                {
                    File.Delete(entry.Path);
                }
                string meta = entry.Path + ".json";
                if (File.Exists(meta))
                {
                    File.Delete(meta);
                }
                RimLog.Message(Prefix + "save deleted path=" + entry.Path);
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save delete failed: " + e);
            }
        }
        internal static void Begin(Entry entry, bool confirmedSwitch)
        {
            try
            {
                if (entry == null || !entry.HasMeta)
                {
                    RimLog.Warning(Prefix + "save load refused: no metadata path=" + (entry == null ? "null" : entry.Path));
                    Dialog_MessageBox("无法载入", "这份存档没有来源信息（缺少同名 .json），不知道属于谁，已拒绝载入。");
                    return;
                }
                if (!File.Exists(entry.Path))
                {
                    RimLog.Warning(Prefix + "save load refused: reason=file-missing name=" + entry.Name);
                    Dialog_MessageBox("存档文件不见了", "列表里这份存档的文件已经不在盘上（可能刚被删除或移动）。\n没有载入。");
                    return;
                }
                if (!FileHasMaps(entry.Path))
                {
                    RimLog.Warning(Prefix + "save load refused: reason=mappless name=" + entry.Name + " path=" + entry.Path);
                    Dialog_MessageBox("这份存档里没有地图", "这份存档只有世界、没有地图（多半是主机没有地图时自动保存出来的）。\n载入后会进到一个没有殖民地、也没有人的空世界，所以已停止载入。\n文件没有删除。");
                    return;
                }
                bool mineOk = entry.Meta.Source != "client";
                if (!confirmedSwitch && !mineOk)
                {
                    Dialog_MessageBox("这份存档不是你的村庄", "这份存档属于\u201c" + entry.Meta.FactionName + "\u201d。\n载入后你会变成那个派系的玩家，原来你自己的派系会变成别的村庄。\n\n确定要继续吗？", () => Begin(entry, true));
                    return;
                }
                string targetName = LoadTempName;
                string target = Path.Combine(GenFilePaths.SavedGamesFolderPath, targetName + ".rws");
                if (!string.Equals(Path.GetFullPath(target), Path.GetFullPath(entry.Path), StringComparison.OrdinalIgnoreCase))
                {
                    File.Copy(entry.Path, target, true);
                }
                _pendingMeta = entry.Meta;
                _pending = true;
                RimLog.Message(Prefix + "save load begin name=" + entry.Name + " faction=" + entry.Meta.FactionName + " match=" + entry.Meta.Match);
                GameDataSaveLoader.LoadGame(targetName);
            }
            catch (Exception e)
            {
                _pending = false;
                _pendingMeta = null;
                RimLog.Error(Prefix + "save load failed: " + e);
            }
        }

        private static void Dialog_MessageBox(string title, string text, Action ok = null)
        {
            try
            {
                Find.WindowStack.Add(new Dialog_MessageBox(text, "确定", ok, "取消", null, title));
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "dialog failed: " + e);
            }
        }

        /// <summary>Called from the Root_Play.Start postfix: the game (and its factions) now exist.</summary>
        internal static void AfterLoad()
        {
            if (!_pending)
            {
                return;
            }
            _pending = false;
            SaveMeta meta = _pendingMeta;
            _pendingMeta = null;
            try
            {
                if (meta == null || Current.Game == null)
                {
                    return;
                }
                bool rebound = Rebind(meta);
                WorldClockSync.Rebase("after-load");
                if (!rebound)
                {
                    RimLog.Error(Prefix + "save rebind: player faction missing, server not started match=" + meta.Match);
                    Dialog_MessageBox("载入的存档里没有你的派系", "这份存档里找不到你的派系（编号 " + meta.FactionId + "），或者世界数据没有载全。\n联机服务没有启动；退出到主菜单，换一份存档再试。");
                    return;
                }
                if (!string.IsNullOrEmpty(meta.Match))
                {
                    RimLog.Message(Prefix + "host resume: serving match=" + meta.Match);
                    if (!Session.IsServer)
                    {
                        Session.StartServer(NetProtocol.DefaultPort, meta.Match);
                    }
                }
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + "save rebind failed: " + e);
            }
        }

        private static bool Rebind(SaveMeta meta)
        {
            if (Find.World == null)
            {
                RimLog.Warning(Prefix + "save rebind: world not loaded");
                return false;
            }
            FactionManager fm = Find.FactionManager;
            if (fm == null)
            {
                return false;
            }
            Faction target = null;
            foreach (Faction f in fm.AllFactionsListForReading)
            {
                if (f.loadID == meta.FactionId)
                {
                    target = f;
                    break;
                }
            }
            if (target == null && !string.IsNullOrEmpty(meta.FactionName))
            {
                foreach (Faction f in fm.AllFactionsListForReading)
                {
                    if (f.Name == meta.FactionName)
                    {
                        target = f;
                        break;
                    }
                }
            }
            if (target == null)
            {
                RimLog.Warning(Prefix + "faction rebind: faction not found id=" + meta.FactionId + " name=" + meta.FactionName);
                return false;
            }
            foreach (FactionDef d in DefDatabase<FactionDef>.AllDefs)
            {
                if (d.isPlayer && d != target.def)
                {
                    d.isPlayer = false;
                }
            }
            target.def.isPlayer = true;
            System.Reflection.FieldInfo ofPlayer = typeof(FactionManager).GetField("ofPlayer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (ofPlayer != null)
            {
                ofPlayer.SetValue(fm, target);
            }
            int maps = Find.Maps == null ? 0 : Find.Maps.Count;
            RimLog.Message(Prefix + "save rebind ok faction=" + target.loadID + " name=" + target.Name + " maps=" + maps);
            return true;
        }
    }

    internal sealed class Dialog_LoadGame : Window
    {
        private readonly List<ServerLoad.Entry> _entries;
        private readonly int _hiddenMappless;
        private readonly string _vanillaNote;
        private Vector2 _scroll;

        public Dialog_LoadGame(List<ServerLoad.Entry> entries, int hiddenMappless)
        {
            _entries = entries ?? new List<ServerLoad.Entry>();
            _hiddenMappless = hiddenMappless;
            _vanillaNote = VanillaNote();
            forcePause = true;
            absorbInputAroundWindow = true;
            closeOnAccept = false;
            closeOnCancel = false;
            doCloseX = false;
        }

        public override Vector2 InitialSize
        {
            get { return new Vector2(860f, 560f); }
        }

        public override void DoWindowContents(Rect inRect)
        {
            Text.Font = GameFont.Medium;
            Widgets.Label(new Rect(0f, 0f, inRect.width, 34f), "载入服务器");
            Text.Font = GameFont.Small;

            float top = 40f;
            if (_hiddenMappless > 0)
            {
                Color old = GUI.color;
                GUI.color = new Color(0.78f, 0.78f, 0.78f);
                Widgets.Label(new Rect(0f, top, inRect.width, 22f), "已隐藏 " + _hiddenMappless + " 份没有地图的存档（文件还在 PeaceOrWar-saves 里，没有删除）");
                GUI.color = old;
                top += 26f;
            }
            Rect listRect = new Rect(0f, top, inRect.width, inRect.height - top - 56f);
            if (_entries.Count == 0)
            {
                Widgets.Label(new Rect(listRect.x, listRect.y, listRect.width, 60f), "还没有 PeaceOrWar 保存过的对局。");
            }
            else
            {
                float height = 0f;
                string prev = null;
                foreach (ServerLoad.Entry e in _entries)
                {
                    string match = MatchOf(e);
                    if (match != prev)
                    {
                        height += 26f;
                        prev = match;
                    }
                    height += 36f;
                }
                height += 30f;
                Rect view = new Rect(0f, 0f, listRect.width - 20f, Mathf.Max(height, listRect.height));
                Widgets.BeginScrollView(listRect, ref _scroll, view);
                float y = 0f;
                prev = null;
                foreach (ServerLoad.Entry e in _entries)
                {
                    string match = MatchOf(e);
                    if (match != prev)
                    {
                        Color old = GUI.color;
                        GUI.color = new Color(0.85f, 0.85f, 0.8f);
                        Widgets.Label(new Rect(0f, y, view.width, 24f), "对局 " + match + "　最新保存 " + LatestTime(match));
                        GUI.color = old;
                        y += 26f;
                        prev = match;
                    }
                    if (Widgets.ButtonText(new Rect(0f, y, view.width - 96f, 30f), RowLabel(e)))
                    {
                        ServerLoad.Begin(e, false);
                        Close(true);
                    }
                    if (Widgets.ButtonText(new Rect(view.width - 92f, y, 88f, 30f), "删除"))
                    {
                        ServerLoad.ConfirmDelete(e);
                        Close(true);
                    }
                    y += 36f;
                }
                if (_vanillaNote.Length > 0)
                {
                    Color old = GUI.color;
                    GUI.color = new Color(0.72f, 0.72f, 0.72f);
                    Widgets.Label(new Rect(0f, y, view.width, 26f), _vanillaNote);
                    GUI.color = old;
                }
                Widgets.EndScrollView();
            }

            if (Widgets.ButtonText(new Rect(inRect.width / 2f - 60f, inRect.height - 44f, 120f, 32f), "取消"))
            {
                Close(true);
            }
        }

        private static string MatchOf(ServerLoad.Entry e)
        {
            return e.Meta != null && !string.IsNullOrEmpty(e.Meta.Match) ? e.Meta.Match : "没有对局编号";
        }

        private string LatestTime(string match)
        {
            long best = 0L;
            foreach (ServerLoad.Entry e in _entries)
            {
                if (MatchOf(e) == match && e.Meta.SavedUtcTicks > best)
                {
                    best = e.Meta.SavedUtcTicks;
                }
            }
            return FormatTime(best);
        }

        private static string RowLabel(ServerLoad.Entry e)
        {
            string faction = string.IsNullOrEmpty(e.Meta.FactionName) ? "派系名未知" : e.Meta.FactionName;
            return "你的殖民地  ·  " + faction + "  ·  第 " + (e.Meta.Tick / 60000) + " 天  ·  " + (e.Meta.Bytes / 1024) + " KB  ·  " + FormatTime(e.Meta.SavedUtcTicks);
        }

        private static string FormatTime(long utcTicks)
        {
            if (utcTicks <= 0L)
            {
                return "时间未知";
            }
            try
            {
                return new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime().ToString("MM-dd HH:mm");
            }
            catch (Exception)
            {
                return "时间未知";
            }
        }

        private static string VanillaNote()
        {
            try
            {
                string dir = GenFilePaths.SavedGamesFolderPath;
                if (!Directory.Exists(dir))
                {
                    return "";
                }
                var names = new List<string>();
                foreach (string f in Directory.GetFiles(dir, "*.rws"))
                {
                    string n = Path.GetFileNameWithoutExtension(f);
                    if (n.StartsWith("PeaceOrWar", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    names.Add(n);
                }
                if (names.Count == 0)
                {
                    return "";
                }
                names.Sort(StringComparer.OrdinalIgnoreCase);
                int take = names.Count < 2 ? names.Count : 2;
                string sample = string.Join("、", names.GetRange(0, take).ToArray());
                return "Saves 里另有 " + names.Count + " 份本机普通存档（如「" + sample + "」），不在此列出，请用游戏内「载入游戏」打开。";
            }
            catch (Exception e)
            {
                RimLog.Warning("ServerLoad: vanilla save note failed: " + e.Message);
                return "";
            }
        }
    }

    [HarmonyPatch(typeof(Verse.Game), "FinalizeInit")]
    internal static class Patch_GameFinalizeInit_Load
    {
        static void Postfix()
        {
            ServerLoad.AfterLoad();
        }
    }
}
