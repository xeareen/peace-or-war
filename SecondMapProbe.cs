using System;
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
    /// Probe 3 (开工包 五步路线 第 1 步): can this process render a SECOND map at all?
    /// Three historical crashes all sat in MapRenderFeature.CaptureFrame -> CameraDriver.get_MyCamera,
    /// so the only question here is "build a second map, switch to it, switch back, switch again and stay".
    /// Facts only: every step is logged with a timestamp; nothing here decides PASS.
    /// Triggered by "map-probe.flag" in the mod folder; flag is deleted so one run fires once.
    /// Leaves the camera sitting on map 2 on purpose so a human can look at the screen.
    /// </summary>
    public static class SecondMapProbe
    {
        private const string FlagName = "map-probe.flag";
        private const string ResultName = "map-probe-result.txt";

        private const int SettleFrames = 30;
        private const int ObserveFrames = 45;
        private const int MapSize = 75;

        private static bool finished;
        private static int phase;
        private static int frames;
        private static string flagPath;
        private static Map map1;
        private static Map map2;
        private static Settlement settlement;
        private static readonly StringBuilder log = new StringBuilder();
        private static readonly Stopwatch sw = new Stopwatch();

        public static void Tick()
        {
            if (finished)
            {
                return;
            }

            if (phase == 0)
            {
                string flag = FlagPath();
                if (flag == null || !File.Exists(flag))
                {
                    return;
                }
                if (Current.ProgramState != ProgramState.Playing)
                {
                    return;
                }
                Map cur = Find.CurrentMap;
                if (cur == null || cur.mapPawns == null)
                {
                    return;
                }

                flagPath = flag;
                sw.Start();
                map1 = cur;
                Log("baseline currentMap=" + map1.uniqueID + " maps=" + Current.Game.Maps.Count
                    + " worldView=" + WorldModeString());
                try
                {
                    BuildSecondMap();
                }
                catch (Exception e)
                {
                    Log("BUILD THREW " + e.GetType().Name + ": " + e.Message);
                    Log("BUILD STACK " + e.StackTrace);
                    Finish("build threw");
                    return;
                }

                frames = 0;
                phase = 1;
                return;
            }

            if (++frames < (phase == 1 ? SettleFrames : ObserveFrames))
            {
                return;
            }
            frames = 0;

            if (phase == 1)
            {
                TrySwitch(map2, "A->B");
                phase = 2;
                return;
            }

            if (phase == 2)
            {
                TrySwitch(map1, "B->A");
                phase = 3;
                return;
            }

            if (phase == 3)
            {
                TrySwitch(map2, "A->B again");
                phase = 4;
                return;
            }

            // phase 4: stay on map 2, record, release the flag.
            Log("staying on currentMap=" + CurrentMapString() + " maps=" + Current.Game.Maps.Count);
            Finish("ok");
        }

        private static void BuildSecondMap()
        {
            Faction player = Faction.OfPlayer;
            if (player == null)
            {
                throw new InvalidOperationException("Faction.OfPlayer is null");
            }

            var tile = TileFinder.RandomSettlementTileFor(player, false, null);
            if (!tile.Valid)
            {
                throw new InvalidOperationException("TileFinder returned no tile");
            }

            settlement = (Settlement)WorldObjectMaker.MakeWorldObject(WorldObjectDefOf.Settlement);
            settlement.Tile = tile;
            settlement.SetFaction(player);
            Find.WorldObjects.Add(settlement);
            Log("settlement added tile=" + tile.tileId + " faction=" + player.loadID
                + " gen=" + (settlement.MapGeneratorDef != null ? settlement.MapGeneratorDef.defName : "null")
                + " mapsNow=" + Current.Game.Maps.Count);

            if (Find.World.renderer != null)
            {
                Find.World.renderer.wantedMode = WorldRenderMode.None;
            }

            map2 = MapGenerator.GenerateMap(new IntVec3(MapSize, 1, MapSize), settlement,
                settlement.MapGeneratorDef, null, null);
            Log("map2 generated id=" + (map2 != null ? map2.uniqueID.ToString() : "null")
                + " maps=" + Current.Game.Maps.Count
                + " size=" + (map2 != null ? map2.Size.x + "x" + map2.Size.z : "?")
                + " pawns=" + (map2 != null && map2.mapPawns != null ? map2.mapPawns.AllPawnsSpawnedCount.ToString() : "?")
                + " t=" + sw.ElapsedMilliseconds);
        }

        private static void TrySwitch(Map target, string tag)
        {
            if (target == null)
            {
                Log(tag + " target is null");
                return;
            }
            try
            {
                if (Find.World.renderer != null)
                {
                    Find.World.renderer.wantedMode = WorldRenderMode.None;
                }
                Current.Game.CurrentMap = target;
                CameraJumper.TryJump(target.Center, target, CameraJumper.MovementMode.Pan);
                Log(tag + " ok current=" + CurrentMapString()
                    + " maps=" + Current.Game.Maps.Count
                    + " worldView=" + WorldModeString()
                    + " t=" + sw.ElapsedMilliseconds);
            }
            catch (Exception e)
            {
                Log(tag + " THREW " + e.GetType().Name + ": " + e.Message);
                Log(tag + " STACK " + e.StackTrace);
            }
        }

        private static string CurrentMapString()
        {
            try
            {
                Map m = Find.CurrentMap;
                return m != null ? m.uniqueID.ToString() : "null";
            }
            catch (Exception e)
            {
                return "throw:" + e.GetType().Name;
            }
        }

        private static string WorldModeString()
        {
            try
            {
                return Find.World != null && Find.World.renderer != null
                    ? Find.World.renderer.wantedMode.ToString()
                    : "null";
            }
            catch (Exception e)
            {
                return "throw:" + e.GetType().Name;
            }
        }

        private static void Log(string line)
        {
            string text = "[map-probe " + sw.ElapsedMilliseconds + "ms] " + line;
            log.AppendLine(text);
            RimLog.Message(Bootstrap.Prefix + " " + text);
        }

        private static void Finish(string status)
        {
            finished = true;
            Log("finish status=" + status);
            try
            {
                string dir = Path.GetDirectoryName(flagPath);
                string path = Path.Combine(dir ?? ".", ResultName);
                File.WriteAllText(path, log.ToString(), Encoding.UTF8);
                RimLog.Message(Bootstrap.Prefix + " mapprobe result written " + path);
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " mapprobe result write failed: " + e.Message);
            }

            try
            {
                if (File.Exists(flagPath))
                {
                    File.Delete(flagPath);
                }
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " mapprobe flag cleanup failed: " + e.Message);
            }
        }

        private static string FlagPath()
        {
            foreach (ModMetaData mod in ModsConfig.ActiveModsInLoadOrder)
            {
                if (mod == null || mod.PackageId == null)
                {
                    continue;
                }
                if (mod.PackageId.Equals("xeareen.PeaceOrWar", StringComparison.OrdinalIgnoreCase))
                {
                    return Path.Combine(mod.RootDir.FullName, FlagName);
                }
            }
            return null;
        }
    }

    [HarmonyPatch(typeof(Root_Play), nameof(Root_Play.Update))]
    public static class Patch_SecondMapProbePlay
    {
        static void Postfix()
        {
            SecondMapProbe.Tick();
        }
    }
}
