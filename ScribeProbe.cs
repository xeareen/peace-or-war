using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace PeaceOrWar
{
    /// <summary>
    /// Scribe probe (开工包 §10 probes 1+2). Triggered by a "scribe-probe.flag" file in the mod
    /// folder (scripts create it). Runs once inside a live quickplay game:
    ///   A) save ONE pawn via Scribe.saver.InitSaving + Scribe_Deep.Look + FinalizeSaving,
    ///      then load it back in the same process via Scribe.loader.InitLoading + Scribe_Deep.Look
    ///      + FinalizeLoading, and compare facts (name/def/gender/age/skills/apparel/hediffs).
    ///   B) reference facts: the raw faction loadID string inside the saved XML, the live game's
    ///      faction loadID for the same pawn, whether they match, whether the loaded pawn's faction
    ///      resolves automatically, and whether the loaded thingIDNumber collides with the original.
    /// Everything is logged as facts only ("scribeprobe result ..."); nothing here decides PASS.
    /// All Scribe global state is reset via Scribe.ForceStop() in finally, and the flag is deleted
    /// so a single run can never fire twice.
    /// </summary>
    public static class ScribeProbe
    {
        private const string FlagName = "scribe-probe.flag";
        private const string RootName = "peaceorwarProbe";
        private const string ResultName = "scribe-probe-result.txt";

        private static bool done;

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
            if (map == null || map.mapPawns == null)
            {
                return;
            }

            List<Pawn> colonists = map.mapPawns.FreeColonists;
            if (colonists == null || colonists.Count == 0)
            {
                return;
            }

            done = true;
            Pawn pawn = colonists[0];
            try
            {
                Run(flag, pawn);
            }
            catch (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " scribeprobe failed: " + e);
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

        private static void Run(string flag, Pawn pawn)
        {
            string dir = Path.GetDirectoryName(flag);
            string file = Path.Combine(dir, "scribe-probe-pawn.xml");
            var sw = Stopwatch.StartNew();

            // ---- facts of the original pawn ----
            string origName = pawn.Name != null ? pawn.Name.ToStringFull : "<noname>";
            string origDef = pawn.def != null && pawn.def.defName != null ? pawn.def.defName : "?";
            int origId = pawn.thingIDNumber;
            string origGender = pawn.gender.ToString();
            float origAge = pawn.ageTracker != null ? pawn.ageTracker.AgeBiologicalYearsFloat : -1f;
            int origSkills = pawn.skills != null && pawn.skills.skills != null ? pawn.skills.skills.Count : -1;
            int origApparel = pawn.apparel != null ? pawn.apparel.WornApparelCount : -1;
            int origHediffs = pawn.health != null && pawn.health.hediffSet != null && pawn.health.hediffSet.hediffs != null
                ? pawn.health.hediffSet.hediffs.Count : -1;
            string liveFactionId = pawn.Faction != null ? pawn.Faction.GetUniqueLoadID() : "<null>";

            RimLog.Message(Bootstrap.Prefix + " scribeprobe start pawn=\"" + origName + "\" def=" + origDef +
                           " id=" + origId + " liveFaction=" + liveFactionId);

            // ---- A: save one pawn ----
            bool saveOk = false;
            string saveErr = null;
            long saveBytes = 0;
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
                Pawn p = pawn;
                Scribe.saver.InitSaving(file, RootName);
                Scribe_Deep.Look(ref p, "pawn");
                Scribe.saver.FinalizeSaving();
                saveOk = true;
            }
            catch (Exception e)
            {
                saveErr = e.ToString();
            }
            finally
            {
                Scribe.ForceStop();
            }
            if (saveOk)
            {
                saveBytes = new FileInfo(file).Length;
            }
            RimLog.Message(Bootstrap.Prefix + " scribeprobe save ok=" + (saveOk ? "true" : "false") +
                           " bytes=" + saveBytes + (saveErr == null ? "" : " err=" + saveErr));

            // ---- inspect the saved XML (reference facts) ----
            string factionXml = "<none>";
            List<string> refLike = new List<string>();
            if (saveOk)
            {
                try
                {
                    XDocument doc = XDocument.Load(file);
                    XElement pawnEl = doc.Root != null ? doc.Root.Element("pawn") : null;
                    if (pawnEl != null)
                    {
                        XElement factionEl = pawnEl.Element("faction");
                        if (factionEl != null)
                        {
                            factionXml = factionEl.Value;
                        }
                        foreach (XElement el in doc.Root.Descendants())
                        {
                            string v = el.Value;
                            if (!string.IsNullOrEmpty(v) && v.Length < 60 &&
                                Regex.IsMatch(v, "^[A-Za-z][A-Za-z0-9]*(?:_[A-Za-z0-9]+)*_[0-9]+$"))
                            {
                                if (!refLike.Contains(v))
                                {
                                    refLike.Add(v);
                                }
                                if (refLike.Count >= 16)
                                {
                                    break;
                                }
                            }
                        }
                    }
                }
                catch (Exception e)
                {
                    RimLog.Warning(Bootstrap.Prefix + " scribeprobe xml inspect failed: " + e.Message);
                }
            }
            bool factionXmlMatchesLive = factionXml == liveFactionId;
            RimLog.Message(Bootstrap.Prefix + " scribeprobe xml faction=" + factionXml +
                           " liveFaction=" + liveFactionId + " match=" + (factionXmlMatchesLive ? "true" : "false") +
                           " refLike=[" + string.Join(";", refLike.ToArray()) + "]");

            // ---- A/B: load it back in the SAME process / live game ----
            bool loadOk = false;
            string loadErr = null;
            string loadedName = "<null>";
            string loadedDef = "?";
            string loadedGender = "?";
            float loadedAge = -1f;
            int loadedSkills = -1;
            int loadedApparel = -1;
            int loadedHediffs = -1;
            int loadedId = -1;
            bool idCollision = false;
            string loadedFactionId = "<not-loaded>";
            bool factionResolved = false;
            try
            {
                Pawn loaded = null;
                Scribe.loader.InitLoading(file);
                RimLog.Message(Bootstrap.Prefix + " scribeprobe load root=" +
                               (Scribe.loader.curXmlParent != null ? Scribe.loader.curXmlParent.Name : "<null>"));
                Scribe.mode = LoadSaveMode.LoadingVars;
                Scribe_Deep.Look(ref loaded, "pawn");
                Scribe.loader.FinalizeLoading();
                loadOk = loaded != null;
                if (loaded != null)
                {
                    loadedName = loaded.Name != null ? loaded.Name.ToStringFull : "<noname>";
                    loadedDef = loaded.def != null && loaded.def.defName != null ? loaded.def.defName : "?";
                    loadedGender = loaded.gender.ToString();
                    loadedAge = loaded.ageTracker != null ? loaded.ageTracker.AgeBiologicalYearsFloat : -1f;
                    loadedSkills = loaded.skills != null && loaded.skills.skills != null ? loaded.skills.skills.Count : -1;
                    loadedApparel = loaded.apparel != null ? loaded.apparel.WornApparelCount : -1;
                    loadedHediffs = loaded.health != null && loaded.health.hediffSet != null && loaded.health.hediffSet.hediffs != null
                        ? loaded.health.hediffSet.hediffs.Count : -1;
                    loadedId = loaded.thingIDNumber;
                    idCollision = loadedId == origId;
                    factionResolved = loaded.Faction != null;
                    loadedFactionId = loaded.Faction != null ? loaded.Faction.GetUniqueLoadID() : "<unresolved>";
                }
            }
            catch (Exception e)
            {
                loadErr = e.ToString();
            }
            finally
            {
                Scribe.ForceStop();
            }
            sw.Stop();

            string result =
                Bootstrap.Prefix + " scribeprobe result" +
                " save=" + (saveOk ? "ok" : "fail") +
                " saveBytes=" + saveBytes +
                " load=" + (loadOk ? "ok" : "fail") +
                " nameEq=" + (loadedName == origName ? "true" : "false") +
                " defEq=" + (loadedDef == origDef ? "true" : "false") +
                " genderEq=" + (loadedGender == origGender ? "true" : "false") +
                " ageEq=" + ((int)loadedAge == (int)origAge ? "true" : "false") +
                " skillsEq=" + (loadedSkills == origSkills ? "true" : "false") +
                " apparelEq=" + (loadedApparel == origApparel ? "true" : "false") +
                " hediffsEq=" + (loadedHediffs == origHediffs ? "true" : "false") +
                " origId=" + origId + " loadedId=" + loadedId + " idCollision=" + (idCollision ? "true" : "false") +
                " factionXml=" + factionXml + " liveFaction=" + liveFactionId +
                " factionXmlMatchesLive=" + (factionXmlMatchesLive ? "true" : "false") +
                " loadedFaction=" + loadedFactionId + " factionAutoResolved=" + (factionResolved ? "true" : "false") +
                (loadErr == null ? "" : " loadErr=" + loadErr.Replace("\n", " ").Replace("\r", "")) +
                (saveErr == null ? "" : " saveErr=" + saveErr.Replace("\n", " ").Replace("\r", "")) +
                " ms=" + sw.ElapsedMilliseconds;
            RimLog.Message(result);

            try
            {
                File.WriteAllText(Path.Combine(dir, ResultName), result + Environment.NewLine +
                    " factionXml=" + factionXml + Environment.NewLine +
                    " refLike=" + string.Join(";", refLike.ToArray()) + Environment.NewLine +
                    " loadErr=" + (loadErr ?? "<none>") + Environment.NewLine +
                    " saveErr=" + (saveErr ?? "<none>") + Environment.NewLine);
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " scribeprobe result write failed: " + e.Message);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " scribeprobe flag cleanup failed: " + e.Message);
            }
        }
    }

    [HarmonyPatch(typeof(Root_Play), nameof(Root_Play.Update))]
    public static class Patch_ScribeProbePlay
    {
        static void Postfix()
        {
            ScribeProbe.Tick();
        }
    }
}
