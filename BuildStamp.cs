using System;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace PeaceOrWar
{
    /// <summary>
    /// Build identity in the log so a run can be tied to the exact DLL that produced it.
    /// Logs `<sha256[0..16]> <assembly write time UTC>`; failures degrade to `unknown`.
    /// </summary>
    public static class BuildStamp
    {
        public static readonly string Stamp = Compute();

        private static string Compute()
        {
            try
            {
                string path = typeof(BuildStamp).Assembly.Location;
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    return "unknown";
                }

                using (var sha = SHA256.Create())
                using (FileStream fs = File.OpenRead(path))
                {
                    byte[] hash = sha.ComputeHash(fs);
                    var sb = new StringBuilder(17);
                    for (int i = 0; i < 8; i++)
                    {
                        sb.Append(hash[i].ToString("x2"));
                    }

                    sb.Append(' ').Append(File.GetLastWriteTimeUtc(path).ToString("yyyyMMdd'T'HHmmss'Z'"));
                    return sb.ToString();
                }
            }
            catch
            {
                return "unknown";
            }
        }
    }
}
