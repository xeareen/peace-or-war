using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Verse;

namespace PeaceOrWar
{
    /// <summary>
    /// Fingerprint of the active mod set, used to reject clients whose mods differ.
    /// Stable across launches: only packageId + mod version take part (sorted ordinally);
    /// file timestamps, load order and absolute paths are deliberately excluded.
    /// </summary>
    public static class ModFingerprint
    {
        private static string _hash;
        private static int _count;
        private static PropertyInfo _versionProperty;

        public static int Count
        {
            get
            {
                EnsureComputed();
                return _count;
            }
        }

        public static string Hash
        {
            get
            {
                EnsureComputed();
                return _hash;
            }
        }

        private static void EnsureComputed()
        {
            if (_hash != null)
            {
                return;
            }
            if (_versionProperty == null)
            {
                _versionProperty = typeof(ModMetaData).GetProperty("ModVersion");
            }

            var mods = new List<ModMetaData>(ModsConfig.ActiveModsInLoadOrder);
            mods.Sort((a, b) => string.CompareOrdinal(a.PackageId, b.PackageId));

            var sb = new StringBuilder();
            foreach (ModMetaData mod in mods)
            {
                string version = "";
                if (_versionProperty != null)
                {
                    object value = _versionProperty.GetValue(mod, null);
                    if (value != null)
                    {
                        version = value.ToString();
                    }
                }
                sb.Append(mod.PackageId).Append('|').Append(version).Append('\n');
            }

            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                _hash = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
            }
            _count = mods.Count;
        }
    }
}
