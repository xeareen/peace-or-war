using System;
using RimWorld;
using Verse;

namespace PeaceOrWar
{
    /// <summary>
    /// Compile-time reference is pinned to Krafs.Rimworld.Ref 1.7.5011-unstable while the
    /// installed game may have drifted (observed: 1.7.5013 rev95). Assembly-CSharp's assembly
    /// version (1.7.9818.x) is a build number, not the game version, so use
    /// VersionControl.CurrentVersion; a drift is not fatal today, but it can turn into
    /// "compiled fine, TypeLoadException at runtime", so log it loudly.
    /// </summary>
    public static class VersionGuard
    {
        public const string RefVersion = "1.7.5011";

        public static void Check()
        {
            System.Version running = VersionControl.CurrentVersion;
            string text = VersionControl.CurrentVersionStringWithRev;
            RimLog.Message(Bootstrap.Prefix + " game version " + (text ?? "?") + " (ref " + RefVersion + "-unstable)");

            if (running == null)
            {
                return;
            }

            // 1.7.5011 (ref) vs 1.7.5013 (running) differ only in the patch component, which is
            // shipped regularly; warn on major/minor drift, note patch drift as info.
            bool sameLine = running.Major == 1 && running.Minor == 7;
            if (!sameLine)
            {
                RimLog.Warning(
                    Bootstrap.Prefix + " game version drift: compiled against " + RefVersion +
                    "-unstable, running " + running + "; re-check the API surface before trusting a build");
                return;
            }

            if (!running.ToString().StartsWith(RefVersion, StringComparison.Ordinal))
            {
                RimLog.Message(Bootstrap.Prefix + " game patched to " + running + " (ref " + RefVersion + "-unstable); patch drift only");
            }
        }
    }
}
