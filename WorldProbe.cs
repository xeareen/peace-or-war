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
    /// T1 probe: is world generation deterministic on this mod set? Activated by a flag file in the
    /// mod folder (scripts create it); generates one World from a fixed seed on an object that is
    /// never assigned to Find.World, hashes it, logs it, then removes the flag. Run the game twice
    /// and compare the two `[PeaceOrWar] worldprobe ...` lines: equal hash => route A (seed-only sync),
    /// different => route B (host must transfer the world).
    /// </summary>
    public static class WorldProbe
    {
        public const string SeedString = "peaceorwar-probe";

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

            done = true;
            try
            {
                Run(flag);
            }
            catch (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " worldprobe failed: " + e);
                TryDelete(flag);
            }
        }

        private static string FlagPath()
        {
            foreach (ModMetaData mod in ModsConfig.ActiveModsInLoadOrder)
            {
                if (string.Equals(mod.PackageId, "xeareen.PeaceOrWar", StringComparison.OrdinalIgnoreCase))
                {
                    return Path.Combine(mod.RootDir.FullName, "probe.flag");
                }
            }

            return null;
        }

        private static void Run(string flag)
        {
            RimLog.Message(Bootstrap.Prefix + " worldprobe start seed=" + SeedString);

            var sw = Stopwatch.StartNew();

            // World generation dereferences Find.Scenario (WorldGrid.CreateRequiredLayers) and other
            // game-scoped singletons, so stand up the same minimal Game/Scenario that
            // Root_Play.SetupForQuickTestPlay uses, generate into a World we never assign to
            // Find.World, then tear the throwaway Game down again.
            Game.ClearCaches();
            Game probeGame = new Game();
            Current.Game = probeGame;
            probeGame.InitData = new GameInitData();
            probeGame.Scenario = ScenarioDefOf.Crashlanded.scenario;
            Find.Scenario.PreConfigure();
            probeGame.storyteller = new Storyteller(StorytellerDefOf.Cassandra, DifficultyDefOf.Rough);

            // Two generations in one process: if they differ, the nondeterminism is per-call
            // state inside the generator rather than something seeded from the world seed.
            World first = GenerateWorld();
            World second = GenerateWorld();
            sw.Stop();

            Current.Game = null;
            Game.ClearCaches();

            Digest a = ComputeDigest(first);
            Digest b = ComputeDigest(second);

            RimLog.Message(Describe(a, sw.ElapsedMilliseconds));
            RimLog.Message(Bootstrap.Prefix + " worldprobe cmp struct1=" + a.StructHash.ToString("x16") +
                        " struct2=" + b.StructHash.ToString("x16") +
                        " structEquals=" + (a.StructHash == b.StructHash).ToString().ToLowerInvariant() +
                        " contentEquals=" + (a.XorTiles == b.XorTiles).ToString().ToLowerInvariant() +
                        " terrainEquals=" + (a.Terrain == b.Terrain).ToString().ToLowerInvariant() +
                        " nameEquals=" + (a.NameHash == b.NameHash).ToString().ToLowerInvariant());

            try
            {
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(flag), "probe-result.txt"), Describe(a, sw.ElapsedMilliseconds) + Environment.NewLine, new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " worldprobe result write failed: " + e.Message);
            }

            TryDelete(flag);
        }

        private static World GenerateWorld()
        {
            return WorldGenerator.GenerateWorld(
                0.3f,
                SeedString,
                OverallRainfall.Normal,
                OverallTemperature.Normal,
                OverallPopulation.Normal,
                LandmarkDensity.Normal,
                null,
                0f);
        }

        private sealed class Digest
        {
            public ulong Hash;
            public ulong StructHash;
            public ulong NameHash;
            public ulong Terrain;
            public ulong XorTiles;
            public ulong XorBiome;
            public ulong XorElev;
            public ulong XorHill;
            public ulong XorTemp;
            public ulong XorRain;
            public ulong FactionDefs;
            public ulong FactionNames;
            public ulong FeatureHash;
            public ulong ObjectHash;
            public ulong ElevSum;
            public ulong TempSum;
            public ulong RainSum;
            public int Tiles;
            public int Factions;
            public int Features;
            public int Objects;
            public string BiomeText = string.Empty;
            public string FactionNameList = string.Empty;
        }

        private static Digest ComputeDigest(World world)
        {
            const ulong FnvOffset = 1469598103934665603UL;

            var d = new Digest();
            ulong terrain = FnvOffset;
            var biomeCounts = new Dictionary<string, int>();
            foreach (Tile tile in world.grid.Tiles)
            {
                d.Tiles++;
                string biome = tile.PrimaryBiome == null ? "?" : tile.PrimaryBiome.defName;
                int elev = (int)(tile.elevation * 1000f);
                int temp = (int)(tile.temperature * 100f);
                int rain = (int)(tile.rainfall * 100f);
                d.ElevSum += (ulong)(long)elev;
                d.TempSum += (ulong)(long)temp;
                d.RainSum += (ulong)(long)rain;
                int n;
                biomeCounts.TryGetValue(biome, out n);
                biomeCounts[biome] = n + 1;
                Mix(ref terrain, biome);
                Mix(ref terrain, elev.ToString());
                Mix(ref terrain, tile.hilliness.ToString());
                Mix(ref terrain, temp.ToString());
                Mix(ref terrain, rain.ToString());
                Mix(ref terrain, ((int)(tile.pollution * 100f)).ToString());

                ulong one = FnvOffset;
                Mix(ref one, biome);
                Mix(ref one, elev.ToString());
                Mix(ref one, tile.hilliness.ToString());
                Mix(ref one, temp.ToString());
                Mix(ref one, rain.ToString());
                Mix(ref one, ((int)(tile.pollution * 100f)).ToString());
                d.XorTiles ^= one;
                d.XorBiome ^= FnvOf(biome);
                d.XorElev ^= (ulong)(long)elev * 0x9E3779B97F4A7C15UL;
                d.XorHill ^= FnvOf(tile.hilliness.ToString());
                d.XorTemp ^= (ulong)(long)temp * 0xC2B2AE3D27D4EB4FUL;
                d.XorRain ^= (ulong)(long)rain * 0x165667B19E3779F9UL;
            }

            var biomeKeys = new List<string>(biomeCounts.Keys);
            biomeKeys.Sort(StringComparer.Ordinal);
            var biomeText = new StringBuilder();
            foreach (string k in biomeKeys)
            {
                biomeText.Append(k).Append(':').Append(biomeCounts[k]).Append(';');
            }

            d.BiomeText = biomeText.ToString();

            List<Faction> factions = world.factionManager.AllFactionsListForReading;
            d.Factions = factions.Count;
            ulong factionDefs = FnvOffset;
            ulong factionNames = FnvOffset;
            foreach (Faction f in factions)
            {
                Mix(ref factionDefs, f.def == null ? "?" : f.def.defName);
                Mix(ref factionNames, f.Name ?? "");
            }

            d.FactionDefs = factionDefs;
            d.FactionNames = factionNames;
            d.FactionNameList = FactionNameList(factions);

            d.Features = world.features == null || world.features.features == null ? 0 : world.features.features.Count;
            ulong featureHash = FnvOffset;
            Mix(ref featureHash, "features=" + d.Features);
            foreach (WorldFeature f in world.features.features)
            {
                Mix(ref featureHash, (f.def == null ? "?" : f.def.defName) + "|" + (f.name ?? ""));
            }

            d.FeatureHash = featureHash;

            d.Objects = world.worldObjects == null || world.worldObjects.AllWorldObjects == null ? 0 : world.worldObjects.WorldObjectsCount;
            ulong objectHash = FnvOffset;
            Mix(ref objectHash, "objects=" + d.Objects);
            foreach (WorldObject o in world.worldObjects.AllWorldObjects)
            {
                Mix(ref objectHash, (o.def == null ? "?" : o.def.defName) + "@" + o.Tile.tileId);
            }

            d.ObjectHash = objectHash;
            d.Terrain = terrain;

            ulong hash = FnvOffset;
            Mix(ref hash, terrain.ToString("x16"));
            Mix(ref hash, factions.Count.ToString());
            Mix(ref hash, factionDefs.ToString("x16"));
            Mix(ref hash, factionNames.ToString("x16"));
            Mix(ref hash, featureHash.ToString("x16"));
            Mix(ref hash, objectHash.ToString("x16"));
            d.Hash = hash;

            // Judgement split (stage 1): structure = counts, sums, marginal multisets and defs.
            // Tile content arrangement (xorTiles) is deliberately NOT part of structHash.
            ulong structHash = FnvOffset;
            Mix(ref structHash, d.Tiles.ToString());
            Mix(ref structHash, ElevSumText(d.ElevSum));
            Mix(ref structHash, ElevSumText(d.TempSum));
            Mix(ref structHash, ElevSumText(d.RainSum));
            Mix(ref structHash, d.XorBiome.ToString("x16"));
            Mix(ref structHash, d.XorElev.ToString("x16"));
            Mix(ref structHash, d.XorHill.ToString("x16"));
            Mix(ref structHash, d.XorTemp.ToString("x16"));
            Mix(ref structHash, d.XorRain.ToString("x16"));
            Mix(ref structHash, d.BiomeText);
            Mix(ref structHash, factionDefs.ToString("x16"));
            Mix(ref structHash, d.Features.ToString());
            Mix(ref structHash, d.Objects.ToString());
            d.StructHash = structHash;

            ulong nameHash = FnvOffset;
            Mix(ref nameHash, terrain.ToString("x16"));
            Mix(ref nameHash, factionNames.ToString("x16"));
            Mix(ref nameHash, featureHash.ToString("x16"));
            Mix(ref nameHash, objectHash.ToString("x16"));
            d.NameHash = nameHash;
            return d;
        }

        private static string ElevSumText(ulong v)
        {
            return ((long)v).ToString();
        }

        private static string Describe(Digest d, long ms)
        {
            return Bootstrap.Prefix + " worldprobe seed=" + SeedString +
                   " tiles=" + d.Tiles +
                   " factions=" + d.Factions +
                   " features=" + d.Features +
                   " objects=" + d.Objects +
                   " hash=" + d.Hash.ToString("x16") +
                   " structHash=" + d.StructHash.ToString("x16") +
                   " nameHash=" + d.NameHash.ToString("x16") +
                   " terrain=" + d.Terrain.ToString("x16") +
                   " xorTiles=" + d.XorTiles.ToString("x16") +
                   " xorBiome=" + d.XorBiome.ToString("x16") +
                   " xorElev=" + d.XorElev.ToString("x16") +
                   " xorHill=" + d.XorHill.ToString("x16") +
                   " xorTemp=" + d.XorTemp.ToString("x16") +
                   " xorRain=" + d.XorRain.ToString("x16") +
                   " factionDefs=" + d.FactionDefs.ToString("x16") +
                   " factionNames=" + d.FactionNames.ToString("x16") +
                   " feat=" + d.FeatureHash.ToString("x16") +
                   " obj=" + d.ObjectHash.ToString("x16") +
                   " elevSum=" + ElevSumText(d.ElevSum) +
                   " tempSum=" + ElevSumText(d.TempSum) +
                   " rainSum=" + ElevSumText(d.RainSum) +
                   " biomeCounts=" + d.BiomeText +
                   " factionNameList=" + d.FactionNameList +
                   " ms=" + ms;
        }

        private static string FactionNameList(List<Faction> factions)
        {
            var sb = new StringBuilder();
            int n = factions.Count < 6 ? factions.Count : 6;
            for (int i = 0; i < n; i++)
            {
                sb.Append(factions[i].Name).Append('|');
            }

            return sb.ToString();
        }

        private static ulong FnvOf(string text)
        {
            ulong h = 1469598103934665603UL;
            Mix(ref h, text);
            return h;
        }

        private static void Mix(ref ulong hash, string text)
        {
            if (text == null)
            {
                text = string.Empty;
            }

            for (int i = 0; i < text.Length; i++)
            {
                hash ^= text[i];
                hash *= 1099511628211UL;
            }

            hash ^= 0xFF;
            hash *= 1099511628211UL;
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e)
            {
                RimLog.Warning(Bootstrap.Prefix + " worldprobe flag cleanup failed: " + e.Message);
            }
        }
    }

    [HarmonyPatch(typeof(Root_Entry), nameof(Root_Entry.Update))]
    public static class Patch_ProbeEntry
    {
        static void Postfix()
        {
            WorldProbe.Tick();
        }
    }

    [HarmonyPatch(typeof(Root_Play), nameof(Root_Play.Update))]
    public static class Patch_ProbePlay
    {
        static void Postfix()
        {
            WorldProbe.Tick();
        }
    }
}
