using System.IO;
using Verse;

namespace PeaceOrWar
{
    /// <summary>Locates this mod's folder (the packaged copy under Mods, not the source tree).</summary>
    public static class ModPaths
    {
        public static string Root
        {
            get
            {
                foreach (ModMetaData mod in ModsConfig.ActiveModsInLoadOrder)
                {
                    if (mod.PackageId == "xeareen.peaceorwar" && mod.RootDir != null)
                    {
                        return mod.RootDir.FullName;
                    }
                }
                return null;
            }
        }
    }
}
