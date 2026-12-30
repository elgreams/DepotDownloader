// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SteamKit2;

namespace DepotDownloader
{
    static class SymbolicLinks
    {
        // Manifests converted from the legacy format have the flag but no target
        public static bool IsLink(DepotManifest.FileData file)
        {
            return file.Flags.HasFlag(EDepotFileFlag.Symlink) && !string.IsNullOrEmpty(file.LinkTarget);
        }

        /// <summary>
        /// Link targets are encrypted like file names are, but SteamKit 3.2 only decrypts the names.
        /// Returns the target as is when it isn't encrypted.
        /// </summary>
        public static string GetTarget(DepotManifest.FileData file, byte[] depotKey)
        {
            var target = file.LinkTarget;

            try
            {
                var encrypted = Convert.FromBase64String(target);

                if (depotKey != null && encrypted.Length >= 32 && encrypted.Length % 16 == 0)
                {
                    using var aes = Aes.Create();
                    aes.Key = depotKey;

                    var iv = aes.DecryptEcb(encrypted.AsSpan(0, 16), PaddingMode.None);
                    target = Encoding.UTF8.GetString(aes.DecryptCbc(encrypted.AsSpan(16), iv, PaddingMode.PKCS7));
                }
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                // Not encrypted
            }

            return target.TrimEnd('\0').Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar);
        }

        /// <summary>
        /// Whether a link would point to something inside the install folder.
        /// </summary>
        public static bool StaysInside(string installDir, string linkPath, string target)
        {
            if (target.Length == 0 || Path.IsPathRooted(target))
            {
                return false;
            }

            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
            var resolved = Path.TrimEndingDirectorySeparator(ResolveTarget(linkPath, target));

            return resolved == root || resolved.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }

        /// <summary>
        /// The target of the link at this path, or null if there is no link there.
        /// </summary>
        public static string ReadTarget(string path)
        {
            return new FileInfo(path).LinkTarget;
        }

        /// <summary>
        /// Deletes the link at this path, never what it points to. Returns false if there is no link there.
        /// </summary>
        public static bool DeleteLink(string path)
        {
            var info = new FileInfo(path);

            if (info.LinkTarget == null)
            {
                return false;
            }

            // Windows has separate links for files and folders
            if (OperatingSystem.IsWindows() && info.Attributes.HasFlag(FileAttributes.Directory))
            {
                Directory.Delete(path);
            }
            else
            {
                File.Delete(path);
            }

            return true;
        }

        public static void Create(string linkPath, string target, bool targetIsDirectory)
        {
            // Only makes a difference on Windows
            if (targetIsDirectory)
            {
                Directory.CreateSymbolicLink(linkPath, target);
            }
            else
            {
                File.CreateSymbolicLink(linkPath, target);
            }

            // The caller has to know if there is no link
            if (ReadTarget(linkPath) == null)
            {
                throw new IOException("The system did not create the link.");
            }
        }

        public static string ResolveTarget(string linkPath, string target)
        {
            return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(linkPath)), target));
        }
    }
}
