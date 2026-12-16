using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using Verse;

namespace PeaceOrWar
{
    /// <summary>
    /// Probe 5: can the existing chunk framing carry a full map payload?
    ///
    /// Takes the map XML produced by probe 4, compresses it, cuts it into blocks at the
    /// same sizes the caravan manifest channel uses, reassembles them, and compares hashes.
    /// Everything happens in one process: no sockets, no peers.
    ///
    /// FACTS ONLY. No verdict, no PASS/FAIL, no threshold. Numbers + booleans about equality.
    /// Triggered by "map-pipe.flag" in the mod folder. Runs once, deletes the flag.
    /// </summary>
    public static class MapPipeProbe
    {
        private const string FlagName = "map-pipe.flag";
        private const string ResultName = "map-pipe-result.txt";
        private const string SourceName = "map-roundtrip-withparent.xml";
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

            done = true;
            try
            {
                Run(flag);
            }
            catch (Exception e)
            {
                RimLog.Error(Bootstrap.Prefix + " mappipe failed: " + e);
            }
            finally
            {
                try
                {
                    File.Delete(flag);
                }
                catch
                {
                }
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

        private static void Run(string flag)
        {
            string dir = Path.GetDirectoryName(flag);
            string src = Path.Combine(dir, SourceName);
            if (!File.Exists(src))
            {
                src = null;
                long best = -1;
                foreach (string f in Directory.GetFiles(dir, "*.xml"))
                {
                    long n = new FileInfo(f).Length;
                    if (n > best)
                    {
                        best = n;
                        src = f;
                    }
                }
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("source=" + (src == null ? "<none>" : Path.GetFileName(src)));
            if (src == null)
            {
                File.WriteAllText(Path.Combine(dir, ResultName), sb.ToString());
                return;
            }

            byte[] raw = File.ReadAllBytes(src);
            string rawSha = Sha(raw);
            sb.AppendLine("rawBytes=" + raw.Length + " rawSha=" + rawSha);

            Stopwatch swDef = Stopwatch.StartNew();
            byte[] packed = Deflate(raw);
            swDef.Stop();
            string packedSha = Sha(packed);
            sb.AppendLine("packedBytes=" + packed.Length + " packedSha=" + packedSha +
                          " deflateMs=" + swDef.ElapsedMilliseconds +
                          " ratio=" + (raw.Length == 0 ? "0" : ((double)packed.Length / raw.Length).ToString("F4")));

            long baseMem = GC.GetTotalMemory(true);

            int[] sizes = new int[] { 32 * 1024, 64 * 1024 };
            for (int s = 0; s < sizes.Length; s++)
            {
                int size = sizes[s];
                int count = Math.Max(1, (packed.Length + size - 1) / size);
                swDef = Stopwatch.StartNew();
                List<byte[]> parts = new List<byte[]>(count);
                for (int i = 0; i < count; i++)
                {
                    int off = i * size;
                    int len = Math.Min(size, packed.Length - off);
                    byte[] part = new byte[len];
                    Buffer.BlockCopy(packed, off, part, 0, len);
                    parts.Add(part);
                }

                MemoryStream back = new MemoryStream(packed.Length);
                for (int i = 0; i < parts.Count; i++)
                {
                    back.Write(parts[i], 0, parts[i].Length);
                }

                byte[] rebuilt = back.ToArray();
                swDef.Stop();
                string rebuiltSha = Sha(rebuilt);
                long mem = GC.GetTotalMemory(true) - baseMem;
                sb.AppendLine("chunk=" + size + " chunks=" + count +
                              " inflightBytes=" + packed.Length +
                              " roundTripMs=" + swDef.ElapsedMilliseconds +
                              " shaMatch=" + string.Equals(rebuiltSha, packedSha, StringComparison.Ordinal) +
                              " bytesMatch=" + (rebuilt.Length == packed.Length) +
                              " memDeltaBytes=" + mem);
                parts.Clear();
                back.Dispose();
            }

            sb.AppendLine("mapPipe done at " + DateTime.Now.ToString("HH:mm:ss"));
            File.WriteAllText(Path.Combine(dir, ResultName), sb.ToString());
            RimLog.Message(Bootstrap.Prefix + " mappipe result written");
        }

        private static byte[] Deflate(byte[] data)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                using (DeflateStream ds = new DeflateStream(ms, CompressionLevel.Optimal, true))
                {
                    ds.Write(data, 0, data.Length);
                }

                return ms.ToArray();
            }
        }

        private static string Sha(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(data);
                StringBuilder sb = new StringBuilder(h.Length * 2);
                for (int i = 0; i < h.Length; i++)
                {
                    sb.Append(h[i].ToString("x2"));
                }

                return sb.ToString();
            }
        }
    }

    [HarmonyPatch(typeof(Root_Play), nameof(Root_Play.Update))]
    internal static class Patch_MapPipeProbePlay
    {
        private static void Postfix()
        {
            MapPipeProbe.Tick();
        }
    }
}
