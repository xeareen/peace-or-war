using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace PeaceOrWar
{
    /// <summary>
    /// Probe 4: does ONE real map survive a Scribe save/load round trip?
    ///
    /// FACTS ONLY. This class never decides PASS/FAIL, never prints a verdict and never
    /// compares against a threshold. It writes original-vs-loaded pairs; a human judges.
    ///
    /// Two shapes are attempted because vanilla itself stores maps inside Game.maps:
    ///   D  - Scribe_Deep on a single Map under node "map"
    ///   M  - Scribe_Collections on List&lt;Map&gt; under node "maps"  (the vanilla shape)
    /// Every stage is wrapped; an exception is recorded as a fact, not as a failure verdict.
    ///
    /// Triggered by "map-roundtrip.flag" in the mod folder. Runs once, deletes the flag.
    /// </summary>
    public static class MapRoundTripProbe
    {
        private const string FlagName = "map-roundtrip.flag";
        private const string RootName = "peaceorwarMapRoundTrip";
        private const string ResultName = "map-roundtrip-result.txt";
        private const string PathD = "map-roundtrip-direct.xml";
        private const string PathM = "map-roundtrip-maps.xml";
        private const string PathP = "map-roundtrip-withparent.xml";

        private static bool done;

        public static bool TraceFilth;
        private static readonly List<string> FilthTraces = new List<string>();
        private static string currentSpawn = "-";

        public static void NoteCurrentSpawn(Thing t)
        {
            if (!TraceFilth)
            {
                return;
            }
            try
            {
                currentSpawn = t != null && t.def != null ? t.def.defName : "?";
            }
            catch
            {
            }
        }

        public static void OnFilthDeSpawn(Filth f)
        {
            if (!TraceFilth || FilthTraces.Count >= 40)
            {
                return;
            }
            try
            {
                FilthTraces.Add((f != null && f.def != null ? f.def.defName : "?") +
                                " id=" + (f != null ? f.ThingID : "?") +
                                " wipedBy=" + currentSpawn +
                                "\n" + Environment.StackTrace);
            }
            catch
            {
            }
        }

        public static void Tick()
        {
            if (done)
            {
                return;
            }

            string flag = FlagPath();
            if (flag == null || !File.Exists(flag))
            {
                return;
            }

            if (Current.ProgramState != ProgramState.Playing)
            {
                return;
            }

            Map map = Find.CurrentMap;
            if (map == null || map.mapPawns == null || map.listerThings == null)
            {
                return;
            }

            done = true;
            try
            {
                Run(flag, map);
            }
            catch (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " maproundtrip failed: " + e);
            }
            finally
            {
                TryDelete(flag);
            }
        }

        private static string FlagPath()
        {
            foreach (ModMetaData mod in ModsConfig.ActiveModsInLoadOrder)
            {
                if (string.Equals(mod.PackageId, "xeareen.PeaceOrWar", StringComparison.OrdinalIgnoreCase))
                {
                    return Path.Combine(mod.RootDir.FullName, FlagName);
                }
            }

            return null;
        }

        private static void Run(string flag, Map map)
        {
            string dir = Path.GetDirectoryName(flag);
            string fileD = Path.Combine(dir, PathD);
            string fileM = Path.Combine(dir, PathM);
            string fileP = Path.Combine(dir, PathP);
            StringBuilder sb = new StringBuilder();

            int mapsBefore = Find.Maps != null ? Find.Maps.Count : -1;

            // ---------- original facts ----------
            string oSize = SizeStr(map);
            int oThings = map.listerThings.AllThings != null ? map.listerThings.AllThings.Count : -1;
            int oPawns = map.mapPawns.AllPawns != null ? map.mapPawns.AllPawns.Count : -1;
            int oFreeColonists = map.mapPawns.FreeColonists != null ? map.mapPawns.FreeColonists.Count : -1;
            ulong oTerrain = TerrainSignature(map);
            string oLoadId = map.GetUniqueLoadID();
            int oUniqueId = map.uniqueID;

            sb.AppendLine("peaceorwar maproundtrip result");
            sb.AppendLine("mapsBefore=" + mapsBefore);
            sb.AppendLine("orig size=" + oSize + " things=" + oThings + " pawns=" + oPawns +
                          " freeColonists=" + oFreeColonists + " terrainSig=" + oTerrain +
                          " uniqueID=" + oUniqueId + " loadID=" + oLoadId +
                          " filthOrig=" + FilthCount(map) +
                          " filthUnderChunkOrig=" + FilthUnderChunk(map));

            // ---------- save D ----------
            long bytesD = 0;
            bool saveD = SaveShapeD(map, fileD, out string saveDErr);
            if (saveD && File.Exists(fileD))
            {
                bytesD = new FileInfo(fileD).Length;
            }
            sb.AppendLine("saveD=" + (saveD ? "ok" : "fail") + " bytes=" + bytesD +
                          (saveDErr == null ? "" : " err=" + Flat(saveDErr)));

            // ---------- save M ----------
            long bytesM = 0;
            bool saveM = SaveShapeM(map, fileM, out string saveMErr);
            if (saveM && File.Exists(fileM))
            {
                bytesM = new FileInfo(fileM).Length;
            }
            sb.AppendLine("saveM=" + (saveM ? "ok" : "fail") + " bytes=" + bytesM +
                          (saveMErr == null ? "" : " err=" + Flat(saveMErr)));

            // ---------- load D ----------
            Map loadedD = null;
            bool loadD = LoadShapeD(fileD, out loadedD, out string loadDErr, out string finalizeD);
            sb.AppendLine("loadD=" + (loadD ? "ok" : "fail") + " mapsAfter=" +
                          (Find.Maps != null ? Find.Maps.Count : -1) +
                          " finalize=" + (finalizeD ?? "<n/a>") +
                          (loadDErr == null ? "" : " err=" + Flat(loadDErr)));
            AppendCompared(sb, "cmpD", map, loadedD,
                oSize, oThings, oPawns, oTerrain, oUniqueId, oLoadId);

            // ---------- load M ----------
            Map loadedM = null;
            bool loadM = LoadShapeM(fileM, out loadedM, out string loadMErr, out string finalizeM);
            sb.AppendLine("loadM=" + (loadM ? "ok" : "fail") + " mapsAfter=" +
                          (Find.Maps != null ? Find.Maps.Count : -1) +
                          " finalize=" + (finalizeM ?? "<n/a>") +
                          (loadMErr == null ? "" : " err=" + Flat(loadMErr)));
            AppendCompared(sb, "cmpM", map, loadedM,
                oSize, oThings, oPawns, oTerrain, oUniqueId, oLoadId);

            // ---------- save/load P: parent world object + map in one bundle ----------
            long bytesP = 0;
            bool saveP = SaveShapeP(map, fileP, out string savePErr);
            if (saveP && File.Exists(fileP))
            {
                bytesP = new FileInfo(fileP).Length;
            }
            sb.AppendLine("saveP=" + (saveP ? "ok" : "fail") + " bytes=" + bytesP +
                          (savePErr == null ? "" : " err=" + Flat(savePErr)));

            Map loadedP = null;
            bool loadP = LoadShapeP(fileP, out loadedP, out string loadPErr, out string finalizeP, out string parentNoteP);
            sb.AppendLine("loadP=" + (loadP ? "ok" : "fail") + " mapsAfter=" +
                          (Find.Maps != null ? Find.Maps.Count : -1) +
                          " finalize=" + (finalizeP ?? "<n/a>") +
                          " parent=" + (parentNoteP ?? "<n/a>") +
                          (loadPErr == null ? "" : " err=" + Flat(loadPErr)));
            AppendCompared(sb, "cmpP", map, loadedP,
                oSize, oThings, oPawns, oTerrain, oUniqueId, oLoadId);

            // ---------- samples ----------
            sb.AppendLine("");
            sb.AppendLine("[samples orig things, max 6]");
            foreach (string s in ThingSamples(map, 6))
            {
                sb.AppendLine(s);
            }
            sb.AppendLine("[samples orig pawns, max 6]");
            foreach (string s in PawnSamples(map, 6))
            {
                sb.AppendLine(s);
            }
            if (loadedD != null)
            {
                sb.AppendLine("[samples loadedD pawns, max 6]");
                foreach (string s in PawnSamples(loadedD, 6))
                {
                    sb.AppendLine(s);
                }
            }
            if (loadedM != null)
            {
                sb.AppendLine("[samples loadedM pawns, max 6]");
                foreach (string s in PawnSamples(loadedM, 6))
                {
                    sb.AppendLine(s);
                }
            }
            if (loadedP != null)
            {
                sb.AppendLine("[samples loadedP pawns, max 6]");
                foreach (string s in PawnSamples(loadedP, 6))
                {
                    sb.AppendLine(s);
                }
            }

            sb.AppendLine("");
            sb.AppendLine("note = facts only, no verdict. Rule=0 means \"matched the original\"; nothing here decides whether the route is usable.");

            string text = sb.ToString();
            RimLog.Message(Bootstrap.Prefix + " maproundtrip result saveD=" + (saveD ? "ok" : "fail") +
                           " saveM=" + (saveM ? "ok" : "fail") +
                           " saveP=" + (saveP ? "ok" : "fail") +
                           " loadD=" + (loadD ? "ok" : "fail") +
                           " loadM=" + (loadM ? "ok" : "fail") +
                           " loadP=" + (loadP ? "ok" : "fail") +
                           " bytesD=" + bytesD + " bytesM=" + bytesM + " bytesP=" + bytesP);
            try
            {
                File.WriteAllText(Path.Combine(dir, ResultName), text);
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " maproundtrip result write failed: " + e.Message);
            }
            FlushFilthTrace(dir);
        }

        public static void FlushFilthTrace(string dir)
        {
            try
            {
                if (FilthTraces.Count == 0)
                {
                    return;
                }
                File.WriteAllText(Path.Combine(dir, "map-roundtrip-filth-trace.txt"),
                    string.Join("\n=====\n", FilthTraces));
            }
            catch
            {
            }
        }

        private static void AppendCompared(StringBuilder sb, string tag, Map orig, Map loaded,
            string oSize, int oThings, int oPawns, ulong oTerrain, int oUniqueId, string oLoadId)
        {
            if (loaded == null)
            {
                sb.AppendLine(tag + " noload");
                return;
            }

            string lSize = SizeStr(loaded);
            int lThings = loaded.listerThings != null && loaded.listerThings.AllThings != null
                ? loaded.listerThings.AllThings.Count : -1;
            int lPawns = loaded.mapPawns != null && loaded.mapPawns.AllPawns != null
                ? loaded.mapPawns.AllPawns.Count : -1;
            ulong lTerrain = TerrainSignature(loaded);
            int lUniqueId = loaded.uniqueID;
            string lLoadId = loaded.GetUniqueLoadID();

            HashSet<string> liveIds = new HashSet<string>();
            if (orig.listerThings != null && orig.listerThings.AllThings != null)
            {
                foreach (Thing t in orig.listerThings.AllThings)
                {
                    if (t != null && t.ThingID != null)
                    {
                        liveIds.Add(t.ThingID);
                    }
                }
            }

            int collisions = 0;
            int nullFactionPawns = 0;
            if (loaded.listerThings != null && loaded.listerThings.AllThings != null)
            {
                foreach (Thing t in loaded.listerThings.AllThings)
                {
                    if (t != null && t.ThingID != null && liveIds.Contains(t.ThingID))
                    {
                        collisions++;
                    }
                }
            }
            if (loaded.mapPawns != null && loaded.mapPawns.AllPawns != null)
            {
                foreach (Pawn p in loaded.mapPawns.AllPawns)
                {
                    if (p != null && p.Faction == null)
                    {
                        nullFactionPawns++;
                    }
                }
            }

            sb.AppendLine(tag + " size=" + lSize + " things=" + lThings + " pawns=" + lPawns +
                          " terrainSig=" + lTerrain + " uniqueID=" + lUniqueId + " loadID=" + lLoadId);
            sb.AppendLine(tag + " sizeEq=" + (lSize == oSize ? "true" : "false") +
                          " thingsEq=" + (lThings == oThings ? "true" : "false") +
                          " pawnsEq=" + (lPawns == oPawns ? "true" : "false") +
                          " terrainEq=" + (lTerrain == oTerrain ? "true" : "false") +
                          " uniqueIDEq=" + (lUniqueId == oUniqueId ? "true" : "false") +
                          " loadIDEq=" + (lLoadId == oLoadId ? "true" : "false"));
            sb.AppendLine(tag + " thingIdCollisions=" + collisions +
                          " pawnsWithNullFaction=" + nullFactionPawns);

            // Facts only: which kinds of things are missing after the round trip, and which pawn kinds lost faction.
            HashSet<string> loadedIds = new HashSet<string>();
            if (loaded.listerThings != null && loaded.listerThings.AllThings != null)
            {
                foreach (Thing t in loaded.listerThings.AllThings)
                {
                    if (t != null && t.ThingID != null)
                    {
                        loadedIds.Add(t.ThingID);
                    }
                }
            }
            Dictionary<string, int> missingByKind = new Dictionary<string, int>();
            int missingTotal = 0;
            if (orig.listerThings != null && orig.listerThings.AllThings != null)
            {
                foreach (Thing t in orig.listerThings.AllThings)
                {
                    if (t == null || t.ThingID == null || loadedIds.Contains(t.ThingID))
                    {
                        continue;
                    }
                    missingTotal++;
                    string k = t.GetType().Name + "/" + (t.def != null ? t.def.defName : "nodef");
                    missingByKind[k] = missingByKind.TryGetValue(k, out int c0) ? c0 + 1 : 1;
                }
            }
            Dictionary<string, int> nullFactionByKind = new Dictionary<string, int>();
            if (loaded.mapPawns != null && loaded.mapPawns.AllPawns != null)
            {
                foreach (Pawn p in loaded.mapPawns.AllPawns)
                {
                    if (p == null || p.Faction != null)
                    {
                        continue;
                    }
                    string race = (p.RaceProps != null && p.RaceProps.Animal) ? "animal" : "humanlike";
                    string k = (p.kindDef != null ? p.kindDef.defName : "nokind") + "/"
                        + (p.def != null ? p.def.defName : "nodef") + "/" + race;
                    nullFactionByKind[k] = nullFactionByKind.TryGetValue(k, out int c1) ? c1 + 1 : 1;
                }
            }
            sb.AppendLine(tag + " missingTotal=" + missingTotal + " topKinds " + TopStr(missingByKind, 10));
            sb.AppendLine(tag + " nullFactionKinds " + TopStr(nullFactionByKind, 10));
        }

        private static string TopStr(Dictionary<string, int> d, int max)
        {
            if (d == null || d.Count == 0)
            {
                return "none";
            }
            List<KeyValuePair<string, int>> list = new List<KeyValuePair<string, int>>(d);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            StringBuilder sb = new StringBuilder();
            int n = 0;
            foreach (KeyValuePair<string, int> kv in list)
            {
                if (n >= max)
                {
                    break;
                }
                if (n > 0)
                {
                    sb.Append(" | ");
                }
                sb.Append(kv.Key).Append("=").Append(kv.Value);
                n++;
            }
            return sb.ToString();
        }

        private static bool SaveShapeD(Map map, string file, out string err)
        {
            err = null;
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }

                Map m = map;
                Scribe.saver.InitSaving(file, RootName);
                Scribe_Deep.Look(ref m, "map");
                Scribe.saver.FinalizeSaving();
                return true;
            }
            catch (Exception e)
            {
                err = e.ToString();
                return false;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }

        private static bool SaveShapeM(Map map, string file, out string err)
        {
            err = null;
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }

                List<Map> list = new List<Map>();
                list.Add(map);
                Scribe.saver.InitSaving(file, RootName);
                Scribe_Collections.Look(ref list, "maps", LookMode.Deep);
                Scribe.saver.FinalizeSaving();
                return true;
            }
            catch (Exception e)
            {
                err = e.ToString();
                return false;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }

        private static bool LoadShapeD(string file, out Map loaded, out string err, out string finalize)
        {
            loaded = null;
            err = null;
            finalize = null;
            if (!File.Exists(file))
            {
                err = "xml missing";
                return false;
            }

            try
            {
                Scribe.loader.InitLoading(file);
                Scribe.mode = LoadSaveMode.LoadingVars;
                Map m = null;
                Scribe_Deep.Look(ref m, "map");
                Scribe.loader.FinalizeLoading();
                loaded = m;
                if (loaded != null)
                {
                    List<Thing> grabD = GrabLoadedFullThings(loaded);
                    ProgramState stD = Current.ProgramState;
                    try
                    {
                        Current.ProgramState = ProgramState.MapInitializing;
                        loaded.FinalizeLoading();
                        finalize = "ok " + ListerNote(loaded) + " " + GrabNote(grabD, loaded);
                    }
                    catch (Exception fe)
                    {
                        finalize = "fail " + Flat(fe.ToString());
                    }
                    finally
                    {
                        Current.ProgramState = stD;
                    }
                }
                return loaded != null;
            }
            catch (Exception e)
            {
                err = e.ToString();
                return false;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }

        private static bool LoadShapeM(string file, out Map loaded, out string err, out string finalize)
        {
            loaded = null;
            err = null;
            finalize = null;
            if (!File.Exists(file))
            {
                err = "xml missing";
                return false;
            }

            try
            {
                Scribe.loader.InitLoading(file);
                Scribe.mode = LoadSaveMode.LoadingVars;
                List<Map> list = null;
                Scribe_Collections.Look(ref list, "maps", LookMode.Deep);
                Scribe.loader.FinalizeLoading();
                if (list != null && list.Count > 0)
                {
                    loaded = list[0];
                }
                if (loaded != null)
                {
                    List<Thing> grabM = GrabLoadedFullThings(loaded);
                    ProgramState stM = Current.ProgramState;
                    try
                    {
                        Current.ProgramState = ProgramState.MapInitializing;
                        loaded.FinalizeLoading();
                        finalize = "ok " + ListerNote(loaded) + " " + GrabNote(grabM, loaded);
                    }
                    catch (Exception fe)
                    {
                        finalize = "fail " + Flat(fe.ToString());
                    }
                    finally
                    {
                        Current.ProgramState = stM;
                    }
                }
                return loaded != null;
            }
            catch (Exception e)
            {
                err = e.ToString();
                return false;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }

        private static bool SaveShapeP(Map map, string file, out string err)
        {
            err = null;
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }

                List<WorldObject> parents = new List<WorldObject>();
                if (map.info != null && map.info.parent != null)
                {
                    parents.Add(map.info.parent);
                }

                Scribe.saver.InitSaving(file, RootName);
                Scribe_Collections.Look(ref parents, "parents", LookMode.Deep);
                Map m = map;
                Scribe_Deep.Look(ref m, "map");
                Scribe.saver.FinalizeSaving();
                return true;
            }
            catch (Exception e)
            {
                err = e.ToString();
                return false;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }

        private static bool LoadShapeP(string file, out Map loaded, out string err, out string finalize, out string parentNote)
        {
            loaded = null;
            err = null;
            finalize = null;
            parentNote = null;
            if (!File.Exists(file))
            {
                err = "xml missing";
                return false;
            }

            try
            {
                Scribe.loader.InitLoading(file);
                Scribe.mode = LoadSaveMode.LoadingVars;
                List<WorldObject> parents = null;
                Scribe_Collections.Look(ref parents, "parents", LookMode.Deep);
                Map m = null;
                Scribe_Deep.Look(ref m, "map");
                int nVars = LoadedFullThingsCount(m);
                Scribe.loader.FinalizeLoading();
                int nAfter = LoadedFullThingsCount(m);
                loaded = m;
                if (loaded != null && loaded.info != null)
                {
                    WorldObject p = loaded.info.parent;
                    parentNote = p == null
                        ? "null"
                        : ("okLoadID=" + p.GetUniqueLoadID() + " tileValid=" + p.Tile.Valid + " tile=" + p.Tile);
                }
                parentNote = (parentNote ?? "null") + " fullVars=" + nVars + " fullFinal=" + nAfter;
                if (loaded != null)
                {
                    List<Thing> grabP = GrabLoadedFullThings(loaded);
                    string compNote = "comp=none";
                    try
                    {
                        if (loaded.compressor != null)
                        {
                            Dictionary<string, int> compKinds = new Dictionary<string, int>();
                            int compN = 0;
                            foreach (Thing ct in loaded.compressor.ThingsToSpawnAfterLoad())
                            {
                                compN++;
                                string ck = ct.GetType().Name + "/" + (ct.def != null ? ct.def.defName : "nodef");
                                compKinds[ck] = compKinds.TryGetValue(ck, out int cc) ? cc + 1 : 1;
                            }
                            compNote = "compN=" + compN + " compTop " + TopStr(compKinds, 8);
                        }
                    }
                    catch (Exception ce)
                    {
                        compNote = "comp=threw " + Flat(ce.ToString());
                    }
                    string regNote = "reg=skipped";
                    try
                    {
                        if (Current.Game != null)
                        {
                            if (!Current.Game.Maps.Contains(loaded))
                            {
                                Current.Game.Maps.Add(loaded);
                                regNote = "reg=added";
                            }
                            else
                            {
                                regNote = "reg=already";
                            }
                            regNote += " idx=" + loaded.Index + " mapsNow=" + Current.Game.Maps.Count;
                        }
                        else
                        {
                            regNote = "reg=nogame";
                        }
                    }
                    catch (Exception re)
                    {
                        regNote = "reg=threw " + Flat(re.ToString());
                    }
                    ProgramState savedState = Current.ProgramState;
                    try
                    {
                        // Filth.SpawnSetup only notifies map.listerFilthInHomeArea when
                        // ProgramState == Playing, but that lister is created inside
                        // Map.FinalizeInit, i.e. after this spawn loop. Loading a map while
                        // the game is running therefore drops every filth thing. The vanilla
                        // loader runs with MapInitializing; mirror that for the spawn pass.
                        Current.ProgramState = ProgramState.MapInitializing;
                        TraceFilth = true;
                        loaded.FinalizeLoading();
                        TraceFilth = false;
                        finalize = "ok " + ListerNote(loaded) + " " + GrabNote(grabP, loaded) + " " + regNote
                            + " " + compNote + " state=" + savedState + " filthLoaded=" + FilthCount(loaded)
                            + " filthTraces=" + FilthTraces.Count
                            + " mapsPost=" + (Current.Game != null ? Current.Game.Maps.Count : -1);
                    }
                    catch (Exception fe)
                    {
                        finalize = "fail " + Flat(fe.ToString());
                    }
                    finally
                    {
                        Current.ProgramState = savedState;
                        TraceFilth = false;
                        // This map exists only to prove the round trip works; the numbers are in
                        // the result file already. Leaving it resident would keep 47k things
                        // ticking and get it written into every save afterwards.
                        MapMirror.RemoveProbeMap(loaded);
                        finalize += " mapsAfterRemove=" + (Current.Game != null ? Current.Game.Maps.Count : -1);
                    }
                }
                return loaded != null;
            }
            catch (Exception e)
            {
                err = e.ToString();
                return false;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }

        /// <summary>
        /// Facts only: how many things the Scribe loader actually put into Map.loadedFullThings.
        /// -2 = reflection failed, -1 = field null (nothing loaded).
        /// </summary>
        private static int LoadedFullThingsCount(Map m)
        {
            if (m == null)
            {
                return -2;
            }
            try
            {
                System.Reflection.FieldInfo f = typeof(Map).GetField(
                    "loadedFullThings",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (f == null)
                {
                    return -2;
                }
                object v = f.GetValue(m);
                if (v == null)
                {
                    return -1;
                }
                if (v is System.Collections.ICollection c)
                {
                    return c.Count;
                }
                return -2;
            }
            catch
            {
                return -2;
            }
        }

        /// <summary>
        /// Facts only: copy of Map.loadedFullThings taken BEFORE FinalizeLoading runs, so we can
        /// tell "the list was never consumed" apart from "it was consumed but nothing landed".
        /// </summary>
        private static List<Thing> GrabLoadedFullThings(Map m)
        {
            if (m == null)
            {
                return null;
            }
            try
            {
                System.Reflection.FieldInfo f = typeof(Map).GetField(
                    "loadedFullThings",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (f == null)
                {
                    return null;
                }
                if (f.GetValue(m) is List<Thing> src)
                {
                    return new List<Thing>(src);
                }
                return null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Facts only: what happened to the grabbed things after FinalizeLoading.
        /// afterClear = how many are still in Map.loadedFullThings (0 means FinalizeLoading did clear it).
        /// </summary>
        private static string GrabNote(List<Thing> grab, Map m)
        {
            if (grab == null)
            {
                return "grab=null";
            }
            int spawned = 0;
            int onMap = 0;
            int destroyed = 0;
            foreach (Thing t in grab)
            {
                if (t == null)
                {
                    continue;
                }
                if (t.Spawned)
                {
                    spawned++;
                }
                if (t.Map == m)
                {
                    onMap++;
                }
                if (t.Destroyed)
                {
                    destroyed++;
                }
            }
            return "grabN=" + grab.Count + " grabSpawned=" + spawned + " grabOnMap=" + onMap + " grabDestroyed=" + destroyed + " afterClear=" + LoadedFullThingsCount(m);
        }

        /// <summary>
        /// Facts only: after FinalizeLoading, how many things does the map's lister hold,
        /// and is the lister we read the same object the spawn path writes into?
        /// </summary>
        private static int FilthUnderChunk(Map m)
        {
            try
            {
                if (m == null || m.listerThings == null || m.listerThings.AllThings == null)
                {
                    return -1;
                }
                int n = 0;
                for (int i = 0; i < m.listerThings.AllThings.Count; i++)
                {
                    Thing t = m.listerThings.AllThings[i];
                    if (!(t is Filth) || !t.Spawned)
                    {
                        continue;
                    }
                    List<Thing> cellThings = t.Position.GetThingList(m);
                    for (int j = 0; j < cellThings.Count; j++)
                    {
                        Thing other = cellThings[j];
                        if (other != t && other.def != null && other.def.defName != null &&
                            other.def.defName.StartsWith("Chunk"))
                        {
                            n++;
                            break;
                        }
                    }
                }
                return n;
            }
            catch
            {
                return -2;
            }
        }

        private static int FilthCount(Map m)        {
            try
            {
                if (m == null || m.listerThings == null || m.listerThings.AllThings == null)
                {
                    return -1;
                }
                int n = 0;
                for (int i = 0; i < m.listerThings.AllThings.Count; i++)
                {
                    if (m.listerThings.AllThings[i] is Filth)
                    {
                        n++;
                    }
                }
                return n;
            }
            catch
            {
                return -2;
            }
        }

        private static string ListerNote(Map m)
        {
            if (m == null)
            {
                return "note=nullmap";
            }
            try
            {
                ListerThings lt = m.listerThings;
                int na = (lt != null && lt.AllThings != null) ? lt.AllThings.Count : -1;
                int nspawned = 0;
                if (lt != null && lt.AllThings != null)
                {
                    foreach (Thing t in lt.AllThings)
                    {
                        if (t != null && t.Spawned)
                        {
                            nspawned++;
                        }
                    }
                }
                int np = (m.mapPawns != null && m.mapPawns.AllPawns != null) ? m.mapPawns.AllPawns.Count : -1;
                return "listThings=" + na + " spawnedFlag=" + nspawned + " pawnsLister=" + np;
            }
            catch (Exception e)
            {
                return "note=" + e.GetType().Name;
            }
        }

        private static string SizeStr(Map m)
        {
            return m.Size.x + "x" + m.Size.z;
        }

        private static ulong TerrainSignature(Map m)
        {
            const ulong offset = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong h = offset;
            if (m.terrainGrid == null)
            {
                return 0UL;
            }

            foreach (IntVec3 c in m.AllCells)
            {
                TerrainDef t = m.terrainGrid.TerrainAt(c);
                string s = t != null && t.defName != null ? t.defName : "<null>";
                for (int i = 0; i < s.Length; i++)
                {
                    h ^= s[i];
                    h *= prime;
                }
            }

            return h;
        }

        private static List<string> ThingSamples(Map m, int max)
        {
            List<string> outp = new List<string>();
            if (m.listerThings == null || m.listerThings.AllThings == null)
            {
                return outp;
            }

            int n = 0;
            foreach (Thing t in m.listerThings.AllThings)
            {
                if (t == null || n >= max)
                {
                    break;
                }

                outp.Add(t.ThingID + "|" + (t.def != null ? t.def.defName : "?") + "|" + t.Position.x + "," + t.Position.z);
                n++;
            }

            return outp;
        }

        private static List<string> PawnSamples(Map m, int max)
        {
            List<string> outp = new List<string>();
            if (m.mapPawns == null || m.mapPawns.AllPawns == null)
            {
                return outp;
            }

            int n = 0;
            foreach (Pawn p in m.mapPawns.AllPawns)
            {
                if (p == null || n >= max)
                {
                    break;
                }

                outp.Add((p.Name != null ? p.Name.ToStringFull : "<noname>") + "|" +
                         (p.def != null ? p.def.defName : "?") + "|" + p.gender + "|" +
                         p.thingIDNumber + "|" +
                         (p.Faction != null ? p.Faction.GetUniqueLoadID() : "<null>"));
                n++;
            }

            return outp;
        }

        private static string Flat(string s)
        {
            return s.Replace("\r", " ").Replace("\n", " ").Replace("  ", " ");
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " maproundtrip flag cleanup failed: " + e.Message);
            }
        }
    }

    [HarmonyPatch(typeof(Root_Play), nameof(Root_Play.Update))]
    public static class Patch_MapRoundTripProbePlay
    {
        static void Postfix()
        {
            MapRoundTripProbe.Tick();
        }
    }

    [HarmonyPatch(typeof(Filth), nameof(Filth.DeSpawn))]
    internal static class Patch_FilthDeSpawnTrace
    {
        private static void Prefix(Filth __instance)
        {
            MapRoundTripProbe.OnFilthDeSpawn(__instance);
        }
    }

    [HarmonyPatch(typeof(GenSpawn), nameof(GenSpawn.Spawn),
        new Type[] { typeof(Thing), typeof(IntVec3), typeof(Map), typeof(Rot4), typeof(WipeMode), typeof(bool), typeof(bool) })]
    internal static class Patch_GenSpawnTrace
    {
        private static void Prefix(Thing newThing)
        {
            MapRoundTripProbe.NoteCurrentSpawn(newThing);
        }
    }
}
