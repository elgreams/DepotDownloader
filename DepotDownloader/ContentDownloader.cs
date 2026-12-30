// This file is subject to the terms and conditions defined
// in file 'LICENSE', which is part of this source code package.

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.CDN;

namespace DepotDownloader
{
    class ContentDownloaderException(string value) : Exception(value)
    {
    }

    static class ContentDownloader
    {
        public const uint INVALID_APP_ID = uint.MaxValue;
        public const uint INVALID_DEPOT_ID = uint.MaxValue;
        public const ulong INVALID_MANIFEST_ID = ulong.MaxValue;
        public const string DEFAULT_BRANCH = "public";
        public const string DEFAULT_REALM = "steamglobal";

        public static DownloadConfig Config = new();

        private static Steam3Session steam3;
        private static CDNClientPool cdnPool;

        private const string DEFAULT_DOWNLOAD_DIR = "depots";
        private const string CONFIG_DIR = ".DepotDownloader";
        private static readonly string STAGING_DIR = Path.Combine(CONFIG_DIR, "staging");

        private static readonly FrozenSet<EWorkshopFileType> SupportedWorkshopFileTypes = FrozenSet.ToFrozenSet(new[]
        {
            EWorkshopFileType.Community,
            EWorkshopFileType.Art,
            EWorkshopFileType.Screenshot,
            EWorkshopFileType.Merch,
            EWorkshopFileType.IntegratedGuide,
            EWorkshopFileType.ControllerBinding,
        });

        private sealed class DepotDownloadInfo(
            uint depotid, uint appId, ulong manifestId, string branch,
            string installDir, byte[] depotKey, uint dlcAppId, string depotName)
        {
            public uint DepotId { get; } = depotid;
            public uint AppId { get; } = appId;
            public ulong ManifestId { get; } = manifestId;
            public string Branch { get; } = branch;
            public string InstallDir { get; } = installDir;
            public byte[] DepotKey { get; } = depotKey;
            public uint DlcAppId { get; } = dlcAppId;
            public string DepotName { get; } = depotName;
        }

        static bool CreateDirectories(uint depotId, uint depotVersion, out string installDir)
        {
            installDir = null;
            try
            {
                if (string.IsNullOrWhiteSpace(Config.InstallDirectory))
                {
                    Directory.CreateDirectory(DEFAULT_DOWNLOAD_DIR);

                    var depotPath = Path.Combine(DEFAULT_DOWNLOAD_DIR, depotId.ToString());
                    Directory.CreateDirectory(depotPath);

                    installDir = Path.Combine(depotPath, depotVersion.ToString());
                    Directory.CreateDirectory(installDir);

                    Directory.CreateDirectory(Path.Combine(installDir, CONFIG_DIR));
                    Directory.CreateDirectory(Path.Combine(installDir, STAGING_DIR));
                }
                else
                {
                    Directory.CreateDirectory(Config.InstallDirectory);

                    installDir = Config.InstallDirectory;

                    Directory.CreateDirectory(Path.Combine(installDir, CONFIG_DIR));
                    Directory.CreateDirectory(Path.Combine(installDir, STAGING_DIR));
                }
            }
            catch
            {
                return false;
            }

            return true;
        }

        static bool TestIsFileIncluded(string filename)
        {
            if (!Config.UsingFileList)
                return true;

            filename = filename.Replace('\\', '/');

            if (Config.FilesToDownload.Contains(filename))
            {
                return true;
            }

            foreach (var rgx in Config.FilesToDownloadRegex)
            {
                var m = rgx.Match(filename);

                if (m.Success)
                    return true;
            }

            return false;
        }

        static async Task<bool> AccountHasAccess(uint appId, uint depotId)
        {
            if (steam3 == null || steam3.steamUser.SteamID == null || (steam3.Licenses == null && steam3.steamUser.SteamID.AccountType != EAccountType.AnonUser))
                return false;

            IEnumerable<uint> licenseQuery;
            if (steam3.steamUser.SteamID.AccountType == EAccountType.AnonUser)
            {
                licenseQuery = [17906];
            }
            else
            {
                licenseQuery = steam3.Licenses.Select(x => x.PackageID).Distinct();
            }

            await steam3.RequestPackageInfo(licenseQuery);

            foreach (var license in licenseQuery)
            {
                if (steam3.PackageInfo.TryGetValue(license, out var package) && package != null)
                {
                    if (package.KeyValues["appids"].Children.Any(child => child.AsUnsignedInteger() == depotId))
                        return true;

                    if (package.KeyValues["depotids"].Children.Any(child => child.AsUnsignedInteger() == depotId))
                        return true;
                }
            }

            // Check if this app is free to download without a license
            var info = GetSteam3AppSection(appId, EAppInfoSection.Common);
            if (info != null && info["FreeToDownload"].AsBoolean())
                return true;

            return false;
        }

        internal static KeyValue GetSteam3AppSection(uint appId, EAppInfoSection section)
        {
            if (steam3 == null || steam3.AppInfo == null)
            {
                return null;
            }

            if (!steam3.AppInfo.TryGetValue(appId, out var app) || app == null)
            {
                return null;
            }

            var appinfo = app.KeyValues;
            var section_key = section switch
            {
                EAppInfoSection.Common => "common",
                EAppInfoSection.Extended => "extended",
                EAppInfoSection.Config => "config",
                EAppInfoSection.Depots => "depots",
                _ => throw new NotImplementedException(),
            };
            var section_kv = appinfo.Children.Where(c => c.Name == section_key).FirstOrDefault();
            return section_kv;
        }

        static uint GetSteam3AppBuildNumber(uint appId, string branch)
        {
            if (appId == INVALID_APP_ID)
                return 0;


            var depots = GetSteam3AppSection(appId, EAppInfoSection.Depots);
            var branches = depots["branches"];
            var node = branches[branch];

            if (node == KeyValue.Invalid)
                return 0;

            var buildid = node["buildid"];

            if (buildid == KeyValue.Invalid)
                return 0;

            return uint.Parse(buildid.Value);
        }

        static uint GetSteam3DepotProxyAppId(uint depotId, uint appId)
        {
            var depots = GetSteam3AppSection(appId, EAppInfoSection.Depots);
            var depotChild = depots[depotId.ToString()];

            if (depotChild == KeyValue.Invalid)
                return INVALID_APP_ID;

            if (depotChild["depotfromapp"] == KeyValue.Invalid)
                return INVALID_APP_ID;

            return depotChild["depotfromapp"].AsUnsignedInteger();
        }

        static uint GetSteam3DepotDlcAppId(uint depotId, uint appId)
        {
            var depots = GetSteam3AppSection(appId, EAppInfoSection.Depots);
            var depotChild = depots[depotId.ToString()];

            if (depotChild == KeyValue.Invalid)
                return INVALID_APP_ID;

            if (depotChild["dlcappid"] == KeyValue.Invalid)
                return INVALID_APP_ID;

            return depotChild["dlcappid"].AsUnsignedInteger();
        }

        static string GetSteam3DepotName(uint depotId, uint appId)
        {
            var depots = GetSteam3AppSection(appId, EAppInfoSection.Depots);
            var depotChild = depots[depotId.ToString()];

            if (depotChild == KeyValue.Invalid)
                return null;

            // Check if the depot section has an explicit name field
            if (depotChild["name"] != KeyValue.Invalid &&
                !string.IsNullOrWhiteSpace(depotChild["name"].Value))
            {
                return depotChild["name"].Value;
            }

            // For depots with a dlcappid, try to resolve the DLC app name
            if (depotChild["dlcappid"] != KeyValue.Invalid)
            {
                var dlcAppId = depotChild["dlcappid"].AsUnsignedInteger();
                if (dlcAppId != INVALID_APP_ID)
                {
                    var dlcName = GetAppName(dlcAppId);
                    if (!string.IsNullOrWhiteSpace(dlcName))
                        return dlcName;
                }
            }

            // Fall back to the parent app name, qualified by oslist when present
            var appName = GetAppName(appId);
            if (!string.IsNullOrWhiteSpace(appName))
            {
                var depotConfig = depotChild["config"];
                if (depotConfig != KeyValue.Invalid &&
                    depotConfig["oslist"] != KeyValue.Invalid &&
                    !string.IsNullOrWhiteSpace(depotConfig["oslist"].Value))
                {
                    return $"{appName} - {depotConfig["oslist"].Value}";
                }

                return appName;
            }

            return null;
        }

        static async Task<ulong> GetSteam3DepotManifest(uint depotId, uint appId, string branch)
        {
            var depots = GetSteam3AppSection(appId, EAppInfoSection.Depots);
            var depotChild = depots[depotId.ToString()];

            if (depotChild == KeyValue.Invalid)
                return INVALID_MANIFEST_ID;

            // Shared depots can either provide manifests, or leave you relying on their parent app.
            // It seems that with the latter, "sharedinstall" will exist (and equals 2 in the one existance I know of).
            // Rather than relay on the unknown sharedinstall key, just look for manifests. Test cases: 111710, 346680.
            if (depotChild["manifests"] == KeyValue.Invalid && depotChild["depotfromapp"] != KeyValue.Invalid)
            {
                var otherAppId = depotChild["depotfromapp"].AsUnsignedInteger();
                if (otherAppId == appId)
                {
                    // This shouldn't ever happen, but ya never know with Valve. Don't infinite loop.
                    Console.WriteLine("App {0}, Depot {1} has depotfromapp of {2}!",
                        appId, depotId, otherAppId);
                    return INVALID_MANIFEST_ID;
                }

                await steam3.RequestAppInfo(otherAppId);

                return await GetSteam3DepotManifest(depotId, otherAppId, branch);
            }

            var manifests = depotChild["manifests"];

            if (manifests.Children.Count == 0)
                return INVALID_MANIFEST_ID;

            var node = manifests[branch]["gid"];

            // Non passworded branch, found the manifest
            if (node.Value != null)
                return ulong.Parse(node.Value);

            // If we requested public branch and it had no manifest, nothing to do
            if (string.Equals(branch, DEFAULT_BRANCH, StringComparison.OrdinalIgnoreCase))
                return INVALID_MANIFEST_ID;

            // Either the branch just doesn't exist, or it has a password
            if (string.IsNullOrEmpty(Config.BetaPassword))
            {
                Console.WriteLine($"Branch {branch} for depot {depotId} was not found, either it does not exist or it has a password.");
                return INVALID_MANIFEST_ID;
            }

            if (!steam3.AppBetaPasswords.ContainsKey(branch))
            {
                // Submit the password to Steam now to get encryption keys
                await steam3.CheckAppBetaPassword(appId, Config.BetaPassword);

                if (!steam3.AppBetaPasswords.ContainsKey(branch))
                {
                    Console.WriteLine($"Error: Password was invalid for branch {branch} (or the branch does not exist)");
                    return INVALID_MANIFEST_ID;
                }
            }

            // Got the password, request private depot section
            // TODO: We're probably repeating this request for every depot?
            var privateDepotSection = await steam3.GetPrivateBetaDepotSection(appId, branch);

            // Now repeat the same code to get the manifest gid from depot section
            depotChild = privateDepotSection[depotId.ToString()];

            if (depotChild == KeyValue.Invalid)
                return INVALID_MANIFEST_ID;

            manifests = depotChild["manifests"];

            if (manifests.Children.Count == 0)
                return INVALID_MANIFEST_ID;

            node = manifests[branch]["gid"];

            if (node.Value == null)
                return INVALID_MANIFEST_ID;

            return ulong.Parse(node.Value);
        }

        static string GetAppName(uint appId)
        {
            var info = GetSteam3AppSection(appId, EAppInfoSection.Common);
            if (info == null)
                return string.Empty;

            return info["name"].AsString();
        }

        public static bool InitializeSteam3(string username, string password)
        {
            string loginToken = null;

            if (username != null && Config.RememberPassword)
            {
                _ = AccountSettingsStore.Instance.LoginTokens.TryGetValue(username, out loginToken);
            }

            steam3 = new Steam3Session(
                new SteamUser.LogOnDetails
                {
                    Username = username,
                    Password = loginToken == null ? password : null,
                    ShouldRememberPassword = Config.RememberPassword,
                    AccessToken = loginToken,
                    LoginID = Config.LoginID ?? 0x534B32, // "SK2"
                }
            );

            if (!steam3.WaitForCredentials())
            {
                Console.WriteLine("Unable to get steam3 credentials.");
                return false;
            }

            Task.Run(steam3.TickCallbacks);

            return true;
        }

        public static void ShutdownSteam3()
        {
            if (steam3 == null)
                return;

            steam3.Disconnect();
        }
        private static async Task ProcessPublishedFileAsync(uint appId, ulong publishedFileId, List<ValueTuple<string, string>> fileUrls, List<ulong> contentFileIds)
        {
            var details = await steam3.GetPublishedFileDetails(appId, publishedFileId);
            var fileType = (EWorkshopFileType)details.file_type;

            if (fileType == EWorkshopFileType.Collection)
            {
                foreach (var child in details.children)
                {
                    await ProcessPublishedFileAsync(appId, child.publishedfileid, fileUrls, contentFileIds);
                }
            }
            else if (SupportedWorkshopFileTypes.Contains(fileType))
            {
                if (!string.IsNullOrEmpty(details?.file_url))
                {
                    fileUrls.Add((details.filename, details.file_url));
                }
                else if (details?.hcontent_file > 0)
                {
                    contentFileIds.Add(details.hcontent_file);
                }
                else
                {
                    Console.WriteLine("Unable to locate manifest ID for published file {0}", publishedFileId);
                }
            }
            else
            {
                Console.WriteLine("Published file {0} has unsupported file type {1}. Skipping file", publishedFileId, fileType);
            }
        }

        public static async Task DownloadPubfileAsync(uint appId, ulong publishedFileId)
        {
            List<ValueTuple<string, string>> fileUrls = new();
            List<ulong> contentFileIds = new();

            await ProcessPublishedFileAsync(appId, publishedFileId, fileUrls, contentFileIds);

            foreach (var item in fileUrls)
            {
                await DownloadWebFile(appId, item.Item1, item.Item2);
            }

            if (contentFileIds.Count > 0)
            {
                var depotManifestIds = contentFileIds.Select(id => (appId, id)).ToList();
                await DownloadAppAsync(appId, depotManifestIds, DEFAULT_BRANCH, null, null, null, false, true);
            }
        }

        public static async Task DownloadUGCAsync(uint appId, ulong ugcId)
        {
            SteamCloud.UGCDetailsCallback details = null;

            if (steam3.steamUser.SteamID.AccountType != EAccountType.AnonUser)
            {
                details = await steam3.GetUGCDetails(ugcId);
            }
            else
            {
                Console.WriteLine($"Unable to query UGC details for {ugcId} from an anonymous account");
            }

            if (!string.IsNullOrEmpty(details?.URL))
            {
                await DownloadWebFile(appId, details.FileName, details.URL);
            }
            else
            {
                await DownloadAppAsync(appId, [(appId, ugcId)], DEFAULT_BRANCH, null, null, null, false, true);
            }
        }

        private static async Task DownloadWebFile(uint appId, string fileName, string url)
        {
            if (!CreateDirectories(appId, 0, out var installDir))
            {
                Console.WriteLine("Error: Unable to create install directories!");
                return;
            }

            var stagingDir = Path.Combine(installDir, STAGING_DIR);
            var fileStagingPath = Path.Combine(stagingDir, fileName);
            var fileFinalPath = Path.Combine(installDir, fileName);

            Directory.CreateDirectory(Path.GetDirectoryName(fileFinalPath));
            Directory.CreateDirectory(Path.GetDirectoryName(fileStagingPath));

            using (var file = File.OpenWrite(fileStagingPath))
            using (var client = HttpClientFactory.CreateHttpClient())
            {
                Console.WriteLine("Downloading {0}", fileName);
                var responseStream = await client.GetStreamAsync(url);
                await responseStream.CopyToAsync(file);
            }

            if (File.Exists(fileFinalPath))
            {
                File.Delete(fileFinalPath);
            }

            File.Move(fileStagingPath, fileFinalPath);
        }

        enum DepotFilterResult { Keep, Skip, RealmSkip }

        // Whether a depot passes the OS/arch/language/low-violence/realm filters
        // applied when downloading a whole app.
        static DepotFilterResult FilterDepot(uint id, KeyValue depotSection, string os, string arch, string language, bool lv)
        {
            var depotConfig = depotSection["config"];
            if (depotConfig == KeyValue.Invalid)
                return DepotFilterResult.Keep;

            if (!Config.DownloadAllPlatforms &&
                depotConfig["oslist"] != KeyValue.Invalid &&
                !string.IsNullOrWhiteSpace(depotConfig["oslist"].Value))
            {
                var oslist = depotConfig["oslist"].Value.Split(',');
                if (Array.IndexOf(oslist, os ?? Util.GetSteamOS()) == -1)
                    return DepotFilterResult.Skip;
            }

            if (!Config.DownloadAllArchs &&
                depotConfig["osarch"] != KeyValue.Invalid &&
                !string.IsNullOrWhiteSpace(depotConfig["osarch"].Value))
            {
                var depotArch = depotConfig["osarch"].Value;
                if (depotArch != (arch ?? Util.GetSteamArch()))
                    return DepotFilterResult.Skip;
            }

            if (!Config.DownloadAllLanguages &&
                depotConfig["language"] != KeyValue.Invalid &&
                !string.IsNullOrWhiteSpace(depotConfig["language"].Value))
            {
                var depotLang = depotConfig["language"].Value;
                if (depotLang != (language ?? "english"))
                    return DepotFilterResult.Skip;
            }

            if (!lv &&
                depotConfig["lowviolence"] != KeyValue.Invalid &&
                depotConfig["lowviolence"].AsBoolean())
                return DepotFilterResult.Skip;

            // Some apps ship a separate depot per Steam realm
            // (e.g. a global and a Steam China Windows depot with
            // the same oslist). The Steam client only installs its
            // own realm's depots plus realm-less ones; without this
            // check both were downloaded and merged.
            if (!Config.DownloadAllRealms &&
                depotConfig["realm"] != KeyValue.Invalid &&
                !string.IsNullOrWhiteSpace(depotConfig["realm"].Value) &&
                !string.Equals(depotConfig["realm"].Value, Config.Realm ?? DEFAULT_REALM, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("Skipping depot {0}: realm '{1}' (downloading realm '{2}').",
                    id, depotConfig["realm"].Value, Config.Realm ?? DEFAULT_REALM);
                return DepotFilterResult.RealmSkip;
            }

            return DepotFilterResult.Keep;
        }

        // Some games (hasdepotsindlc) list a DLC's depots only under the DLC's own
        // app, not under the game (Dagon 1481400: its DLC depots 1722010, 1751590
        // and 2291520 appear only in those DLC apps). Steam and SteamCMD install
        // them with the game; without this a whole-app download skipped them.
        // Returns the extra depots (with the DLC app that lists them) that pass
        // the same filters as the game's own depots. Ownership is checked later,
        // per depot, like every other depot.
        static async Task<List<(uint depotId, uint dlcAppId)>> FindDepotsInDlcApps(
            uint appId, KeyValue depots, List<uint> depotIdsFound, string os, string arch, string language, bool lv)
        {
            var found = new List<(uint depotId, uint dlcAppId)>();

            var extended = GetSteam3AppSection(appId, EAppInfoSection.Extended);
            if (extended == null || extended["listofdlc"] == KeyValue.Invalid ||
                string.IsNullOrWhiteSpace(extended["listofdlc"].Value))
                return found;

            var dlcAppIds = extended["listofdlc"].Value
                .Split(',')
                .Select(s => uint.TryParse(s.Trim(), out var id) ? id : INVALID_APP_ID)
                .Where(id => id != INVALID_APP_ID && id != appId)
                .Distinct()
                .ToList();
            if (dlcAppIds.Count == 0)
                return found;

            // Every depot the game lists itself, whether or not it passed the
            // filters, so a DLC app that repeats one doesn't bring it back.
            var gameDepotIds = new HashSet<uint>();
            foreach (var section in depots.Children)
            {
                if (uint.TryParse(section.Name, out var id))
                    gameDepotIds.Add(id);
            }

            await steam3.RequestAppInfos(dlcAppIds);

            var seen = new HashSet<uint>(depotIdsFound);
            foreach (var dlcAppId in dlcAppIds)
            {
                var dlcDepots = GetSteam3AppSection(dlcAppId, EAppInfoSection.Depots);
                if (dlcDepots == null)
                    continue;

                foreach (var depotSection in dlcDepots.Children)
                {
                    if (depotSection.Children.Count == 0 || !uint.TryParse(depotSection.Name, out var id))
                        continue;

                    // Shared redistributables and depots the game already lists
                    // come from the game's own pass.
                    if (gameDepotIds.Contains(id) || depotSection["depotfromapp"] != KeyValue.Invalid)
                        continue;

                    // A DLC can't fall back to other realms: the game's content
                    // decides the realm, so other-realm DLC depots stay skipped.
                    if (FilterDepot(id, depotSection, os, arch, language, lv) != DepotFilterResult.Keep)
                        continue;

                    if (!seen.Add(id))
                        continue;

                    Console.WriteLine("Depot {0} is listed under DLC app {1}; adding it.", id, dlcAppId);
                    found.Add((id, dlcAppId));
                }
            }

            return found;
        }

        public static async Task DownloadAppAsync(uint appId, List<(uint depotId, ulong manifestId)> depotManifestIds, string branch, string os, string arch, string language, bool lv, bool isUgc)
        {
            cdnPool = new CDNClientPool(steam3, appId);

            // Load our configuration data containing the depots currently installed
            var configPath = Config.InstallDirectory;
            if (string.IsNullOrWhiteSpace(configPath))
            {
                configPath = DEFAULT_DOWNLOAD_DIR;
            }

            Directory.CreateDirectory(Path.Combine(configPath, CONFIG_DIR));
            DepotConfigStore.LoadFromFile(Path.Combine(configPath, CONFIG_DIR, "depot.config"));

            await steam3?.RequestAppInfo(appId);

            if (!await AccountHasAccess(appId, appId))
            {
                if (steam3.steamUser.SteamID.AccountType != EAccountType.AnonUser && await steam3.RequestFreeAppLicense(appId))
                {
                    Console.WriteLine("Obtained FreeOnDemand license for app {0}", appId);

                    // Fetch app info again in case we didn't get it fully without a license.
                    await steam3.RequestAppInfo(appId, true);
                }
                else
                {
                    var contentName = GetAppName(appId);
                    throw new ContentDownloaderException(string.Format("App {0} ({1}) is not available from this account.", appId, contentName));
                }
            }

            var hasSpecificDepots = depotManifestIds.Count > 0;
            var depotIdsFound = new List<uint>();
            var dlcDepots = new List<(uint depotId, uint dlcAppId)>();
            var depotIdsExpected = depotManifestIds.Select(x => x.depotId).ToList();
            var depots = GetSteam3AppSection(appId, EAppInfoSection.Depots);

            if (isUgc)
            {
                var workshopDepot = depots["workshopdepot"].AsUnsignedInteger();
                if (workshopDepot != 0 && !depotIdsExpected.Contains(workshopDepot))
                {
                    depotIdsExpected.Add(workshopDepot);
                    depotManifestIds = depotManifestIds.Select(pair => (workshopDepot, pair.manifestId)).ToList();
                }

                depotIdsFound.AddRange(depotIdsExpected);
            }
            else
            {
                Console.WriteLine("Using app branch: '{0}'.", branch);

                // Depots that passed every filter except the realm check, kept so an
                // app that only ships other-realm depots still downloads something.
                var realmSkippedDepotIds = new List<uint>();
                // Whether any of the app's own (non-shared) content depots passed
                // every filter, tagged with the requested realm or untagged.
                var ownContentDepotPassed = false;

                if (depots != null)
                {
                    foreach (var depotSection in depots.Children)
                    {
                        var id = INVALID_DEPOT_ID;
                        if (depotSection.Children.Count == 0)
                            continue;

                        if (!uint.TryParse(depotSection.Name, out id))
                            continue;

                        if (hasSpecificDepots && !depotIdsExpected.Contains(id))
                            continue;

                        if (!hasSpecificDepots)
                        {
                            var filter = FilterDepot(id, depotSection, os, arch, language, lv);
                            if (filter == DepotFilterResult.RealmSkip)
                            {
                                realmSkippedDepotIds.Add(id);
                                continue;
                            }

                            if (filter == DepotFilterResult.Skip)
                                continue;
                        }

                        depotIdsFound.Add(id);

                        if (!hasSpecificDepots)
                            depotManifestIds.Add((id, INVALID_MANIFEST_ID));

                        // Shared redistributables come from another app
                        // (depotfromapp); they don't count as the game's content.
                        if (depotSection["depotfromapp"] == KeyValue.Invalid)
                            ownContentDepotPassed = true;
                    }
                }

                // Fall back only when nothing of the game's own content passed (e.g. a
                // China-only app). If an untagged game depot passed, it IS the
                // requested realm's content and the other-realm depots stay out,
                // otherwise apps that tag only their China depot would mix again.
                if (!hasSpecificDepots && !ownContentDepotPassed && realmSkippedDepotIds.Count > 0)
                {
                    Console.WriteLine("No depots for realm '{0}'; using the {1} depot(s) from other realms instead.",
                        Config.Realm ?? DEFAULT_REALM, realmSkippedDepotIds.Count);
                    foreach (var skippedId in realmSkippedDepotIds)
                    {
                        depotIdsFound.Add(skippedId);
                        depotManifestIds.Add((skippedId, INVALID_MANIFEST_ID));
                    }
                }

                if (depotManifestIds.Count == 0 && !hasSpecificDepots)
                {
                    throw new ContentDownloaderException(string.Format("Couldn't find any depots to download for app {0}", appId));
                }

                if (depotIdsFound.Count < depotIdsExpected.Count)
                {
                    var remainingDepotIds = depotIdsExpected.Except(depotIdsFound);
                    throw new ContentDownloaderException(string.Format("Depot {0} not listed for app {1}", string.Join(", ", remainingDepotIds), appId));
                }

                // Separate folders can't overwrite each other, so the order given only
                // matters with -dir. Without it, list depots the way Steam installs them
                // for programs that combine the folders afterwards.
                if (hasSpecificDepots && string.IsNullOrWhiteSpace(Config.InstallDirectory))
                {
                    depotManifestIds = depotManifestIds.OrderBy(x => depotIdsFound.IndexOf(x.depotId)).ToList();
                }

                if (!hasSpecificDepots && depots != null && depots["hasdepotsindlc"].AsBoolean())
                {
                    dlcDepots = await FindDepotsInDlcApps(appId, depots, depotIdsFound, os, arch, language, lv);
                }
            }

            var infos = new List<DepotDownloadInfo>();

            foreach (var (depotId, manifestId) in depotManifestIds)
            {
                var info = await GetDepotInfo(depotId, appId, manifestId, branch);
                if (info != null)
                {
                    infos.Add(info);
                }
            }

            if (dlcDepots.Count > 0)
            {
                var gameBuild = GetSteam3AppBuildNumber(appId, branch);
                foreach (var (depotId, dlcAppId) in dlcDepots)
                {
                    // DLC apps rarely carry the game's betas. Take public quietly
                    // when the DLC doesn't list the branch, rather than logging a
                    // branch fallback (and trying the game's beta password on it).
                    var dlcBranches = GetSteam3AppSection(dlcAppId, EAppInfoSection.Depots)?["branches"];
                    var dlcBranch = dlcBranches != null && dlcBranches[branch] != KeyValue.Invalid ? branch : DEFAULT_BRANCH;
                    var info = await GetDepotInfo(depotId, dlcAppId, INVALID_MANIFEST_ID, dlcBranch, gameBuild);
                    if (info != null)
                    {
                        infos.Add(info);
                    }
                }
            }

            Console.WriteLine();

            try
            {
                await DownloadSteam3Async(infos).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("App {0} was not completely downloaded.", appId);
                throw;
            }
        }

        // gameBuild is set only for a depot listed under a DLC app rather than the
        // game (see FindDepotsInDlcApps). Its directory is then named after the
        // game's build instead of the DLC's own, so every depot of one download
        // shares a build number, and it always reports the DLC's appid.
        static async Task<DepotDownloadInfo> GetDepotInfo(uint depotId, uint appId, ulong manifestId, string branch, uint? gameBuild = null)
        {
            if (steam3 != null && appId != INVALID_APP_ID)
            {
                await steam3.RequestAppInfo(appId);
            }

            if (!await AccountHasAccess(appId, depotId))
            {
                Console.WriteLine("Depot {0} is not available from this account.", depotId);

                return null;
            }

            if (manifestId == INVALID_MANIFEST_ID)
            {
                manifestId = await GetSteam3DepotManifest(depotId, appId, branch);
                if (manifestId == INVALID_MANIFEST_ID && !string.Equals(branch, DEFAULT_BRANCH, StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("Warning: Depot {0} does not have branch named \"{1}\". Trying {2} branch.", depotId, branch, DEFAULT_BRANCH);
                    branch = DEFAULT_BRANCH;
                    manifestId = await GetSteam3DepotManifest(depotId, appId, branch);
                }

                if (manifestId == INVALID_MANIFEST_ID)
                {
                    Console.WriteLine("Depot {0} missing public subsection or manifest section.", depotId);
                    return null;
                }
            }

            await steam3.RequestDepotKey(depotId, appId);
            if (!steam3.DepotKeys.TryGetValue(depotId, out var depotKey))
            {
                Console.WriteLine("No valid depot key for {0}, unable to download.", depotId);
                return null;
            }

            var uVersion = gameBuild ?? GetSteam3AppBuildNumber(appId, branch);

            if (!CreateDirectories(depotId, uVersion, out var installDir))
            {
                Console.WriteLine("Error: Unable to create install directories!");
                return null;
            }

            // For depots that are proxied through depotfromapp, we still need to resolve the proxy app id, unless the app is freetodownload
            var containingAppId = appId;
            var proxyAppId = GetSteam3DepotProxyAppId(depotId, appId);
            if (proxyAppId != INVALID_APP_ID)
            {
                var common = GetSteam3AppSection(appId, EAppInfoSection.Common);
                if (common == null || !common["FreeToDownload"].AsBoolean())
                {
                    containingAppId = proxyAppId;
                }
            }

            var dlcAppId = GetSteam3DepotDlcAppId(depotId, appId);
            if (dlcAppId == INVALID_APP_ID && gameBuild != null)
                dlcAppId = appId;
            var depotName = GetSteam3DepotName(depotId, appId);

            return new DepotDownloadInfo(depotId, containingAppId, manifestId, branch, installDir, depotKey, dlcAppId, depotName);
        }

        private class ChunkMatch(DepotManifest.ChunkData oldChunk, DepotManifest.ChunkData newChunk)
        {
            public DepotManifest.ChunkData OldChunk { get; } = oldChunk;
            public DepotManifest.ChunkData NewChunk { get; } = newChunk;
        }

        private class DepotFilesData
        {
            public DepotDownloadInfo depotDownloadInfo;
            public DepotDownloadCounter depotCounter;
            public string stagingDir;
            public DepotManifest manifest;
            public DepotManifest previousManifest;
            public List<DepotManifest.FileData> filteredFiles;
            public HashSet<string> allFileNames;
            public HashSet<string> failedLinks = [];
        }

        private class FileStreamData
        {
            public FileStream fileStream;
            public SemaphoreSlim fileLock;
            public int chunksToDownload;
        }

        private class GlobalDownloadCounter
        {
            public ulong completeDownloadSize;
            public ulong totalBytesCompressed;
            public ulong totalBytesUncompressed;
        }

        private class DepotDownloadCounter
        {
            public ulong completeDownloadSize;
            public ulong sizeDownloaded;
            public ulong depotBytesCompressed;
            public ulong depotBytesUncompressed;
        }

        // Prints "[progress]" lines for programs driving DepotDownloader (-progress).
        // Counts uncompressed bytes, including those already on disk, so both
        // pairs run from 0 to their total.
        private class ProgressReporter(ulong jobTotal)
        {
            public static readonly TimeSpan MinInterval = TimeSpan.FromMilliseconds(250);

            private readonly Lock sync = new();
            private readonly Stopwatch sinceLastPrint = new();
            private uint depotId;
            private ulong depotDone;
            private ulong depotTotal;
            private ulong jobDone;

            public void StartDepot(uint id, ulong total)
            {
                lock (sync)
                {
                    depotId = id;
                    depotDone = 0;
                    depotTotal = total;
                    Print();
                }
            }

            public void Add(ulong bytes)
            {
                lock (sync)
                {
                    depotDone += bytes;
                    jobDone += bytes;

                    if (sinceLastPrint.Elapsed >= MinInterval)
                    {
                        Print();
                    }
                }
            }

            // Skipped by the throttle more often than not, so print the last state.
            public void FinishDepot()
            {
                lock (sync)
                {
                    Print();
                }
            }

            private void Print()
            {
                Console.WriteLine($"[progress] {depotId} {depotDone}/{depotTotal} {jobDone}/{jobTotal}");
                sinceLastPrint.Restart();
            }
        }

        private static bool IsRegularFile(DepotManifest.FileData file)
        {
            return !file.Flags.HasFlag(EDepotFileFlag.Directory) && !SymbolicLinks.IsLink(file);
        }

        private static ulong GetDownloadSize(DepotFilesData depot)
        {
            return depot.filteredFiles
                .Where(IsRegularFile)
                .Aggregate(0UL, (sum, f) => sum + f.TotalSize);
        }

        private static async Task DownloadSteam3Async(List<DepotDownloadInfo> depots)
        {
            Ansi.Progress(Ansi.ProgressState.Indeterminate);

            await cdnPool.UpdateServerList();

            var cts = new CancellationTokenSource();
            var downloadCounter = new GlobalDownloadCounter();
            var depotsToDownload = new List<DepotFilesData>(depots.Count);
            var allFileNamesAllDepots = new HashSet<string>();

            // First, fetch all the manifests for each depot (including previous manifests) and perform the initial setup
            foreach (var depot in depots)
            {
                var depotFileData = await ProcessDepotManifestAndFiles(cts, depot, downloadCounter);

                if (depotFileData != null)
                {
                    depotsToDownload.Add(depotFileData);
                    allFileNamesAllDepots.UnionWith(depotFileData.allFileNames);
                }

                cts.Token.ThrowIfCancellationRequested();
            }

            // If we're about to write all the files to the same directory, we will need to first de-duplicate any files by path
            // This is in last-depot-wins order, from Steam or the list of depots supplied by the user
            if (!string.IsNullOrWhiteSpace(Config.InstallDirectory) && depotsToDownload.Count > 0)
            {
                var claimedFileNames = new HashSet<string>();

                for (var i = depotsToDownload.Count - 1; i >= 0; i--)
                {
                    // For each depot, remove all files from the list that have been claimed by a later depot
                    depotsToDownload[i].filteredFiles.RemoveAll(file => claimedFileNames.Contains(file.FileName));

                    claimedFileNames.UnionWith(depotsToDownload[i].allFileNames);
                }
            }

            // Sized after the de-duplication above, which removes files from the lists
            var progress = Config.PrintProgress
                ? new ProgressReporter(depotsToDownload.Aggregate(0UL, (sum, d) => sum + GetDownloadSize(d)))
                : null;

            foreach (var depotFileData in depotsToDownload)
            {
                await DownloadSteam3AsyncDepotFiles(cts, downloadCounter, depotFileData, allFileNamesAllDepots, progress);
            }

            // After all depots, so no file is ever written through a link
            CreateSymbolicLinks(depotsToDownload);

            Ansi.Progress(Ansi.ProgressState.Hidden);

            Console.WriteLine("Total downloaded: {0} bytes ({1} bytes uncompressed) from {2} depots",
                downloadCounter.totalBytesCompressed, downloadCounter.totalBytesUncompressed, depots.Count);

            if (Config.VerifyDownload && depotsToDownload.Count > 0)
            {
                await VerifyDownloadedFiles(depotsToDownload);
            }
        }

        // Links that can't be created are left as empty files with one warning, because
        // Windows refuses them without administrator rights or Developer Mode.
        private static void CreateSymbolicLinks(List<DepotFilesData> depots)
        {
            var links = depots
                .SelectMany(d => d.filteredFiles.Where(SymbolicLinks.IsLink).Select(f => (
                    depot: d,
                    name: f.FileName,
                    path: Path.Combine(d.depotDownloadInfo.InstallDir, f.FileName),
                    target: SymbolicLinks.GetTarget(f, d.depotDownloadInfo.DepotKey))))
                .ToList();

            if (links.Count == 0)
            {
                return;
            }

            var linkPaths = links.Select(l => l.path).ToHashSet();
            var pending = new List<(DepotFilesData depot, string name, string path, string target)>();
            var failedCount = 0;
            string firstProblem = null;

            void Fail((DepotFilesData depot, string name, string path, string target) link, string problem)
            {
                failedCount++;
                firstProblem ??= $"{link.name}: {problem}";
                link.depot.failedLinks.Add(link.name);

                if (!Path.Exists(link.path) && SymbolicLinks.ReadTarget(link.path) == null)
                {
                    File.Create(link.path).Dispose();
                }
            }

            bool IsBelowAnotherLink(string path)
            {
                for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                {
                    if (linkPaths.Contains(parent))
                    {
                        return true;
                    }
                }

                return false;
            }

            // Clear everything that is in the way first, so an empty file from an
            // earlier run isn't mistaken for the target of another link
            foreach (var link in links)
            {
                if (IsBelowAnotherLink(link.path))
                {
                    Fail(link, "it is inside another link");
                    continue;
                }

                if (SymbolicLinks.ReadTarget(link.path) == link.target && SymbolicLinks.StaysInside(link.depot.depotDownloadInfo.InstallDir, link.path, link.target))
                {
                    continue;
                }

                try
                {
                    if (!SymbolicLinks.DeleteLink(link.path))
                    {
                        if (Directory.Exists(link.path))
                        {
                            if (Directory.EnumerateFiles(link.path, "*", SearchOption.AllDirectories).Any())
                            {
                                Fail(link, "a folder with files in it is in the way");
                                continue;
                            }

                            Directory.Delete(link.path, true);
                        }
                        else
                        {
                            File.Delete(link.path);
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Fail(link, ex.Message);
                    continue;
                }

                if (!SymbolicLinks.StaysInside(link.depot.depotDownloadInfo.InstallDir, link.path, link.target))
                {
                    Fail(link, $"it points outside the install folder ({link.target})");
                    continue;
                }

                pending.Add(link);
            }

            // Without -dir every depot has its own folder, but they belong together, so
            // the target can be in the folder of another depot
            var installDirs = depots.Select(d => d.depotDownloadInfo.InstallDir).Distinct().ToList();

            bool TargetMatches((DepotFilesData depot, string name, string path, string target) link, Func<string, bool> test)
            {
                var target = Path.GetRelativePath(link.depot.depotDownloadInfo.InstallDir, SymbolicLinks.ResolveTarget(link.path, link.target));
                return installDirs.Any(dir => test(Path.Combine(dir, target)));
            }

            // Links can point to other links, so start with the ones whose target is
            // there. What is left when nothing changes any more has no target at all.
            while (pending.Count > 0)
            {
                var ready = pending.Where(l => TargetMatches(l, Path.Exists)).ToList();

                if (ready.Count == 0)
                {
                    ready = pending;
                }

                pending = pending.Except(ready).ToList();

                foreach (var link in ready)
                {
                    try
                    {
                        SymbolicLinks.Create(link.path, link.target, TargetMatches(link, Directory.Exists));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Fail(link, ex.Message);
                    }
                }
            }

            Console.WriteLine("Created {0} of {1} symbolic links", links.Count - failedCount, links.Count);

            if (failedCount > 0)
            {
                Console.WriteLine("Warning: {0} symbolic links could not be created, so those files are empty or missing. First problem: {1}", failedCount, firstProblem);

                if (OperatingSystem.IsWindows())
                {
                    Console.WriteLine("Windows only allows symbolic links with Developer Mode turned on or when run as administrator.");
                }
            }
        }

        // Chunks are checked as they arrive, but nothing checks what ended up on
        // disk. This reads every file back and compares it to the manifest.
        private static async Task VerifyDownloadedFiles(List<DepotFilesData> depots)
        {
            Console.WriteLine("Verifying downloaded files against Steam's checksums...");

            var total = depots.Aggregate(0UL, (sum, d) => sum + GetDownloadSize(d));
            var done = 0UL;
            var fileCount = 0;
            var failedCount = 0;
            var sinceLastPrint = new Stopwatch();
            var buffer = new byte[1024 * 1024];

            void PrintProgress()
            {
                if (Config.PrintProgress)
                {
                    Console.WriteLine($"[verify] {done}/{total}");
                }

                sinceLastPrint.Restart();
            }

            PrintProgress();

            foreach (var depotFilesData in depots)
            {
                var depot = depotFilesData.depotDownloadInfo;
                var depotFailed = false;

                foreach (var link in depotFilesData.filteredFiles.Where(SymbolicLinks.IsLink))
                {
                    // Already warned about
                    if (depotFilesData.failedLinks.Contains(link.FileName))
                    {
                        continue;
                    }

                    var path = Path.Combine(depot.InstallDir, link.FileName);
                    fileCount++;

                    if (SymbolicLinks.ReadTarget(path) != SymbolicLinks.GetTarget(link, depot.DepotKey))
                    {
                        failedCount++;
                        depotFailed = true;
                        Console.WriteLine("Verification failed for {0}: the symbolic link is missing or wrong", path);
                    }
                }

                foreach (var file in depotFilesData.filteredFiles.Where(IsRegularFile))
                {
                    var path = Path.Combine(depot.InstallDir, file.FileName);
                    var doneAfterFile = done + file.TotalSize;
                    string problem = null;

                    try
                    {
                        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);

                        if ((ulong)fs.Length != file.TotalSize)
                        {
                            problem = $"size is {fs.Length} bytes, expected {file.TotalSize}";
                        }
                        // Steam lists an all-zero hash for empty files
                        else if (file.TotalSize > 0)
                        {
                            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                            int read;

                            while ((read = await fs.ReadAsync(buffer)) > 0)
                            {
                                sha.AppendData(buffer, 0, read);
                                done += (ulong)read;

                                if (sinceLastPrint.Elapsed >= ProgressReporter.MinInterval)
                                {
                                    PrintProgress();
                                }
                            }

                            if (!sha.GetHashAndReset().AsSpan().SequenceEqual(file.FileHash))
                            {
                                problem = "contents do not match";
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        problem = ex.Message;
                    }

                    done = doneAfterFile;
                    fileCount++;

                    if (problem != null)
                    {
                        failedCount++;
                        depotFailed = true;
                        Console.WriteLine("Verification failed for {0}: {1}", path, problem);
                    }
                }

                if (depotFailed)
                {
                    // Not a finished install, so the next run checks these files again
                    DepotConfigStore.Instance.InstalledManifestIDs[depot.DepotId] = INVALID_MANIFEST_ID;
                    DepotConfigStore.Save();
                }
            }

            PrintProgress();

            if (failedCount > 0)
            {
                throw new ContentDownloaderException($"Verification failed for {failedCount} of {fileCount} files.");
            }

            Console.WriteLine("Verified {0} files, all match Steam's checksums.", fileCount);
        }

        private static async Task<DepotFilesData> ProcessDepotManifestAndFiles(CancellationTokenSource cts, DepotDownloadInfo depot, GlobalDownloadCounter downloadCounter)
        {
            var depotCounter = new DepotDownloadCounter();

            if (!string.IsNullOrEmpty(depot.DepotName))
                Console.WriteLine("Processing depot {0} \"{1}\"", depot.DepotId, depot.DepotName);
            else
                Console.WriteLine("Processing depot {0}", depot.DepotId);

            if (depot.DlcAppId != INVALID_APP_ID)
                Console.WriteLine("Depot {0} dlcappid {1}", depot.DepotId, depot.DlcAppId);

            DepotManifest oldManifest = null;
            DepotManifest newManifest = null;
            var configDir = Path.Combine(depot.InstallDir, CONFIG_DIR);

            var lastManifestId = INVALID_MANIFEST_ID;
            DepotConfigStore.Instance.InstalledManifestIDs.TryGetValue(depot.DepotId, out lastManifestId);

            // In case we have an early exit, this will force equiv of verifyall next run.
            DepotConfigStore.Instance.InstalledManifestIDs[depot.DepotId] = INVALID_MANIFEST_ID;
            DepotConfigStore.Save();

            if (lastManifestId != INVALID_MANIFEST_ID)
            {
                // We only have to show this warning if the old manifest ID was different
                var badHashWarning = (lastManifestId != depot.ManifestId);
                oldManifest = Util.LoadManifestFromFile(configDir, depot.DepotId, lastManifestId, badHashWarning);
            }

            if (lastManifestId == depot.ManifestId && oldManifest != null)
            {
                newManifest = oldManifest;
                Console.WriteLine("Already have manifest {0} for depot {1}.", depot.ManifestId, depot.DepotId);
            }
            else
            {
                newManifest = Util.LoadManifestFromFile(configDir, depot.DepotId, depot.ManifestId, true);

                if (newManifest != null)
                {
                    Console.WriteLine("Already have manifest {0} for depot {1}.", depot.ManifestId, depot.DepotId);
                }
                else
                {
                    Console.WriteLine($"Downloading depot {depot.DepotId} manifest");

                    ulong manifestRequestCode = 0;
                    var manifestRequestCodeExpiration = DateTime.MinValue;
                    var failedAttempts = 0;

                    do
                    {
                        cts.Token.ThrowIfCancellationRequested();

                        Server connection = null;

                        try
                        {
                            connection = cdnPool.GetConnection();

                            string cdnToken = null;
                            if (steam3.CDNAuthTokens.TryGetValue((depot.DepotId, connection.Host), out var authTokenCallbackPromise))
                            {
                                var result = await authTokenCallbackPromise.Task;
                                cdnToken = result.Token;
                            }

                            var now = DateTime.Now;

                            // In order to download this manifest, we need the current manifest request code
                            // The manifest request code is only valid for a specific period in time
                            if (manifestRequestCode == 0 || now >= manifestRequestCodeExpiration)
                            {
                                manifestRequestCode = await steam3.GetDepotManifestRequestCodeAsync(
                                    depot.DepotId,
                                    depot.AppId,
                                    depot.ManifestId,
                                    depot.Branch);
                                // This code will hopefully be valid for one period following the issuing period
                                manifestRequestCodeExpiration = now.Add(TimeSpan.FromMinutes(5));

                                // If we could not get the manifest code, this is a fatal error
                                if (manifestRequestCode == 0)
                                {
                                    cts.Cancel();
                                }
                            }

                            DebugLog.WriteLine("ContentDownloader",
                                "Downloading manifest {0} from {1} with {2}",
                                depot.ManifestId,
                                connection,
                                cdnPool.ProxyServer != null ? cdnPool.ProxyServer : "no proxy");
                            newManifest = await cdnPool.CDNClient.DownloadManifestAsync(
                                depot.DepotId,
                                depot.ManifestId,
                                manifestRequestCode,
                                connection,
                                depot.DepotKey,
                                cdnPool.ProxyServer,
                                cdnToken).ConfigureAwait(false);

                            cdnPool.ReturnConnection(connection);
                        }
                        catch (TaskCanceledException)
                        {
                            Console.WriteLine("Connection timeout downloading depot manifest {0} {1}. Retrying.", depot.DepotId, depot.ManifestId);
                        }
                        catch (SteamKitWebRequestException e)
                        {
                            // If the CDN returned 403, attempt to get a cdn auth if we didn't yet
                            if (e.StatusCode == HttpStatusCode.Forbidden && !steam3.CDNAuthTokens.ContainsKey((depot.DepotId, connection.Host)))
                            {
                                await steam3.RequestCDNAuthToken(depot.AppId, depot.DepotId, connection);

                                cdnPool.ReturnConnection(connection);

                                continue;
                            }

                            cdnPool.ReturnBrokenConnection(connection);

                            if (e.StatusCode == HttpStatusCode.Unauthorized || e.StatusCode == HttpStatusCode.Forbidden)
                            {
                                Console.WriteLine("Encountered {2} for depot manifest {0} {1}. Aborting.", depot.DepotId, depot.ManifestId, (int)e.StatusCode);
                                break;
                            }

                            if (e.StatusCode == HttpStatusCode.NotFound)
                            {
                                Console.WriteLine("Encountered 404 for depot manifest {0} {1}. Aborting.", depot.DepotId, depot.ManifestId);
                                break;
                            }

                            Console.WriteLine("Encountered error downloading depot manifest {0} {1}: {2}", depot.DepotId, depot.ManifestId, e.StatusCode);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception e)
                        {
                            cdnPool.ReturnBrokenConnection(connection);
                            Console.WriteLine("Encountered error downloading manifest for depot {0} {1}: {2}", depot.DepotId, depot.ManifestId, e.Message);
                        }

                        if (newManifest == null)
                        {
                            await WaitBeforeRetry(++failedAttempts, cts.Token);
                        }
                    } while (newManifest == null);

                    if (newManifest == null)
                    {
                        Console.WriteLine("\nUnable to download manifest {0} for depot {1}", depot.ManifestId, depot.DepotId);
                        cts.Cancel();
                    }

                    // Throw the cancellation exception if requested so that this task is marked failed
                    cts.Token.ThrowIfCancellationRequested();

                    Util.SaveManifestToFile(configDir, newManifest);
                }
            }

            Console.WriteLine("Manifest {0} ({1})", depot.ManifestId, newManifest.CreationTime);

            if (Config.DownloadManifestOnly)
            {
                DumpManifestToTextFile(depot, newManifest);
                return null;
            }

            var stagingDir = Path.Combine(depot.InstallDir, STAGING_DIR);

            var filesAfterExclusions = newManifest.Files.AsParallel().Where(f => TestIsFileIncluded(f.FileName)).ToList();
            var allFileNames = new HashSet<string>(filesAfterExclusions.Count);

            var checkedPaths = new HashSet<string>();

            // Remove links that were created earlier where this version has a file or
            // folder, or its files would be written through them. Links that lead out of
            // the install folder are never ours, so those are kept.
            void RemoveOldLinks(string relativePath)
            {
                if (string.IsNullOrEmpty(relativePath) || !checkedPaths.Add(relativePath))
                {
                    return;
                }

                RemoveOldLinks(Path.GetDirectoryName(relativePath));

                var path = Path.Combine(depot.InstallDir, relativePath);
                var target = SymbolicLinks.ReadTarget(path);

                if (target != null && SymbolicLinks.StaysInside(depot.InstallDir, path, target))
                {
                    SymbolicLinks.DeleteLink(path);
                }
            }

            // Pre-process
            filesAfterExclusions.ForEach(file =>
            {
                allFileNames.Add(file.FileName);

                RemoveOldLinks(SymbolicLinks.IsLink(file) ? Path.GetDirectoryName(file.FileName) : file.FileName);

                var fileFinalPath = Path.Combine(depot.InstallDir, file.FileName);
                var fileStagingPath = Path.Combine(stagingDir, file.FileName);

                if (file.Flags.HasFlag(EDepotFileFlag.Directory))
                {
                    Directory.CreateDirectory(fileFinalPath);
                    Directory.CreateDirectory(fileStagingPath);
                }
                else
                {
                    // Some manifests don't explicitly include all necessary directories
                    Directory.CreateDirectory(Path.GetDirectoryName(fileFinalPath));
                    Directory.CreateDirectory(Path.GetDirectoryName(fileStagingPath));

                    if (IsRegularFile(file))
                    {
                        downloadCounter.completeDownloadSize += file.TotalSize;
                        depotCounter.completeDownloadSize += file.TotalSize;
                    }
                }
            });

            return new DepotFilesData
            {
                depotDownloadInfo = depot,
                depotCounter = depotCounter,
                stagingDir = stagingDir,
                manifest = newManifest,
                previousManifest = oldManifest,
                filteredFiles = filesAfterExclusions,
                allFileNames = allFileNames
            };
        }

        private static async Task DownloadSteam3AsyncDepotFiles(CancellationTokenSource cts,
            GlobalDownloadCounter downloadCounter, DepotFilesData depotFilesData, HashSet<string> allFileNamesAllDepots,
            ProgressReporter progress)
        {
            var depot = depotFilesData.depotDownloadInfo;
            var depotCounter = depotFilesData.depotCounter;

            Console.WriteLine("Downloading depot {0}", depot.DepotId);
            progress?.StartDepot(depot.DepotId, GetDownloadSize(depotFilesData));

            var files = depotFilesData.filteredFiles.Where(IsRegularFile).ToArray();
            var networkChunkQueue = new ConcurrentQueue<(FileStreamData fileStreamData, DepotManifest.FileData fileData, DepotManifest.ChunkData chunk)>();

            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = Config.MaxDownloads,
                CancellationToken = cts.Token
            };

            await Parallel.ForEachAsync(files, parallelOptions, async (file, cancellationToken) =>
            {
                await Task.Yield();
                DownloadSteam3AsyncDepotFile(cts, downloadCounter, depotFilesData, file, networkChunkQueue, progress);
            });

            await Parallel.ForEachAsync(networkChunkQueue, parallelOptions, async (q, cancellationToken) =>
            {
                await DownloadSteam3AsyncDepotFileChunk(
                    cts, downloadCounter, depotFilesData,
                    q.fileData, q.fileStreamData, q.chunk, progress
                );
            });

            progress?.FinishDepot();

            // Check for deleted files if updating the depot.
            if (depotFilesData.previousManifest != null)
            {
                var previousFilteredFiles = depotFilesData.previousManifest.Files.AsParallel().Where(f => TestIsFileIncluded(f.FileName)).Select(f => f.FileName).ToHashSet();

                // Check if we are writing to a single output directory. If not, each depot folder is managed independently
                if (string.IsNullOrWhiteSpace(Config.InstallDirectory))
                {
                    // Of the list of files in the previous manifest, remove any file names that exist in the current set of all file names
                    previousFilteredFiles.ExceptWith(depotFilesData.allFileNames);
                }
                else
                {
                    // Of the list of files in the previous manifest, remove any file names that exist in the current set of all file names across all depots being downloaded
                    previousFilteredFiles.ExceptWith(allFileNamesAllDepots);
                }

                foreach (var existingFileName in previousFilteredFiles)
                {
                    var fileFinalPath = Path.Combine(depot.InstallDir, existingFileName);

                    if (!SymbolicLinks.DeleteLink(fileFinalPath))
                    {
                        if (!File.Exists(fileFinalPath))
                            continue;

                        File.Delete(fileFinalPath);
                    }

                    Console.WriteLine("Deleted {0}", fileFinalPath);
                }
            }

            DepotConfigStore.Instance.InstalledManifestIDs[depot.DepotId] = depot.ManifestId;
            DepotConfigStore.Save();

            Console.WriteLine("Depot {0} - Downloaded {1} bytes ({2} bytes uncompressed)", depot.DepotId, depotCounter.depotBytesCompressed, depotCounter.depotBytesUncompressed);
        }

        private static void DownloadSteam3AsyncDepotFile(
            CancellationTokenSource cts,
            GlobalDownloadCounter downloadCounter,
            DepotFilesData depotFilesData,
            DepotManifest.FileData file,
            ConcurrentQueue<(FileStreamData, DepotManifest.FileData, DepotManifest.ChunkData)> networkChunkQueue,
            ProgressReporter progress)
        {
            cts.Token.ThrowIfCancellationRequested();

            var depot = depotFilesData.depotDownloadInfo;
            var stagingDir = depotFilesData.stagingDir;
            var depotDownloadCounter = depotFilesData.depotCounter;
            var oldProtoManifest = depotFilesData.previousManifest;
            DepotManifest.FileData oldManifestFile = null;
            if (oldProtoManifest != null)
            {
                oldManifestFile = oldProtoManifest.Files.SingleOrDefault(f => f.FileName == file.FileName);
            }

            var fileFinalPath = Path.Combine(depot.InstallDir, file.FileName);
            var fileStagingPath = Path.Combine(stagingDir, file.FileName);

            // This may still exist if the previous run exited before cleanup
            if (File.Exists(fileStagingPath))
            {
                File.Delete(fileStagingPath);
            }

            List<DepotManifest.ChunkData> neededChunks;
            var fi = new FileInfo(fileFinalPath);
            var fileDidExist = fi.Exists;
            if (!fileDidExist)
            {
                Console.WriteLine("Pre-allocating {0}", fileFinalPath);

                // create new file. need all chunks
                using var fs = File.Create(fileFinalPath);
                try
                {
                    fs.SetLength((long)file.TotalSize);
                }
                catch (IOException ex)
                {
                    throw new ContentDownloaderException(string.Format("Failed to allocate file {0}: {1}", fileFinalPath, ex.Message));
                }

                neededChunks = new List<DepotManifest.ChunkData>(file.Chunks);
            }
            else
            {
                // open existing
                if (oldManifestFile != null)
                {
                    neededChunks = [];

                    var hashMatches = oldManifestFile.FileHash.SequenceEqual(file.FileHash);
                    if (Config.VerifyAll || !hashMatches)
                    {
                        // we have a version of this file, but it doesn't fully match what we want
                        if (Config.VerifyAll)
                        {
                            Console.WriteLine("Validating {0}", fileFinalPath);
                        }

                        var matchingChunks = new List<ChunkMatch>();

                        foreach (var chunk in file.Chunks)
                        {
                            var oldChunk = oldManifestFile.Chunks.FirstOrDefault(c => c.ChunkID.SequenceEqual(chunk.ChunkID));
                            if (oldChunk != null)
                            {
                                matchingChunks.Add(new ChunkMatch(oldChunk, chunk));
                            }
                            else
                            {
                                neededChunks.Add(chunk);
                            }
                        }

                        var orderedChunks = matchingChunks.OrderBy(x => x.OldChunk.Offset);

                        var copyChunks = new List<ChunkMatch>();

                        using (var fsOld = File.Open(fileFinalPath, FileMode.Open))
                        {
                            foreach (var match in orderedChunks)
                            {
                                fsOld.Seek((long)match.OldChunk.Offset, SeekOrigin.Begin);

                                var adler = Util.AdlerHash(fsOld, (int)match.OldChunk.UncompressedLength);
                                if (!adler.SequenceEqual(BitConverter.GetBytes(match.OldChunk.Checksum)))
                                {
                                    neededChunks.Add(match.NewChunk);
                                }
                                else
                                {
                                    copyChunks.Add(match);
                                }
                            }
                        }

                        if (!hashMatches || neededChunks.Count > 0)
                        {
                            File.Move(fileFinalPath, fileStagingPath);

                            using (var fsOld = File.Open(fileStagingPath, FileMode.Open))
                            {
                                using var fs = File.Open(fileFinalPath, FileMode.Create);
                                try
                                {
                                    fs.SetLength((long)file.TotalSize);
                                }
                                catch (IOException ex)
                                {
                                    throw new ContentDownloaderException(string.Format("Failed to resize file to expected size {0}: {1}", fileFinalPath, ex.Message));
                                }

                                foreach (var match in copyChunks)
                                {
                                    fsOld.Seek((long)match.OldChunk.Offset, SeekOrigin.Begin);

                                    var tmp = new byte[match.OldChunk.UncompressedLength];
                                    fsOld.ReadExactly(tmp);

                                    fs.Seek((long)match.NewChunk.Offset, SeekOrigin.Begin);
                                    fs.Write(tmp, 0, tmp.Length);
                                }
                            }

                            File.Delete(fileStagingPath);
                        }
                    }
                }
                else
                {
                    // No old manifest or file not in old manifest. We must validate.

                    using var fs = File.Open(fileFinalPath, FileMode.Open);
                    if ((ulong)fi.Length != file.TotalSize)
                    {
                        try
                        {
                            fs.SetLength((long)file.TotalSize);
                        }
                        catch (IOException ex)
                        {
                            throw new ContentDownloaderException(string.Format("Failed to allocate file {0}: {1}", fileFinalPath, ex.Message));
                        }
                    }

                    Console.WriteLine("Validating {0}", fileFinalPath);
                    neededChunks = Util.ValidateSteam3FileChecksums(fs, [.. file.Chunks.OrderBy(x => x.Offset)]);
                }

                if (neededChunks.Count == 0)
                {
                    lock (depotDownloadCounter)
                    {
                        depotDownloadCounter.sizeDownloaded += file.TotalSize;
                        Console.WriteLine("{0,6:#00.00}% {1}", (depotDownloadCounter.sizeDownloaded / (float)depotDownloadCounter.completeDownloadSize) * 100.0f, fileFinalPath);
                    }

                    lock (downloadCounter)
                    {
                        downloadCounter.completeDownloadSize -= file.TotalSize;
                    }

                    progress?.Add(file.TotalSize);

                    return;
                }

                var sizeOnDisk = (file.TotalSize - (ulong)neededChunks.Select(x => (long)x.UncompressedLength).Sum());
                lock (depotDownloadCounter)
                {
                    depotDownloadCounter.sizeDownloaded += sizeOnDisk;
                }

                lock (downloadCounter)
                {
                    downloadCounter.completeDownloadSize -= sizeOnDisk;
                }

                progress?.Add(sizeOnDisk);
            }

            var fileIsExecutable = file.Flags.HasFlag(EDepotFileFlag.Executable);
            if (fileIsExecutable && (!fileDidExist || oldManifestFile == null || !oldManifestFile.Flags.HasFlag(EDepotFileFlag.Executable)))
            {
                PlatformUtilities.SetExecutable(fileFinalPath, true);
            }
            else if (!fileIsExecutable && oldManifestFile != null && oldManifestFile.Flags.HasFlag(EDepotFileFlag.Executable))
            {
                PlatformUtilities.SetExecutable(fileFinalPath, false);
            }

            var fileStreamData = new FileStreamData
            {
                fileStream = null,
                fileLock = new SemaphoreSlim(1),
                chunksToDownload = neededChunks.Count
            };

            foreach (var chunk in neededChunks)
            {
                networkChunkQueue.Enqueue((fileStreamData, file, chunk));
            }
        }

        /// <summary>
        /// Waits longer after each failed attempt (1s, 1.3s, 1.69s... up to 2 minutes), so a
        /// struggling or rate limiting server isn't hit with constant requests.
        /// </summary>
        private static Task WaitBeforeRetry(int failedAttempts, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var delay = TimeSpan.FromSeconds(Math.Min(Math.Pow(1.3, failedAttempts - 1), 120));
            Console.WriteLine("Retrying in {0:F1} seconds", delay.TotalSeconds);

            return Task.Delay(delay, cancellationToken);
        }

        private static async Task DownloadSteam3AsyncDepotFileChunk(
            CancellationTokenSource cts,
            GlobalDownloadCounter downloadCounter,
            DepotFilesData depotFilesData,
            DepotManifest.FileData file,
            FileStreamData fileStreamData,
            DepotManifest.ChunkData chunk,
            ProgressReporter progress)
        {
            cts.Token.ThrowIfCancellationRequested();

            var depot = depotFilesData.depotDownloadInfo;
            var depotDownloadCounter = depotFilesData.depotCounter;

            var chunkID = Convert.ToHexString(chunk.ChunkID).ToLowerInvariant();

            var written = 0;
            var failedAttempts = 0;
            var chunkBuffer = ArrayPool<byte>.Shared.Rent((int)chunk.UncompressedLength);

            try
            {
                do
                {
                    cts.Token.ThrowIfCancellationRequested();

                    Server connection = null;

                    try
                    {
                        connection = cdnPool.GetConnection();

                        string cdnToken = null;
                        if (steam3.CDNAuthTokens.TryGetValue((depot.DepotId, connection.Host), out var authTokenCallbackPromise))
                        {
                            var result = await authTokenCallbackPromise.Task;
                            cdnToken = result.Token;
                        }

                        DebugLog.WriteLine("ContentDownloader", "Downloading chunk {0} from {1} with {2}", chunkID, connection, cdnPool.ProxyServer != null ? cdnPool.ProxyServer : "no proxy");
                        written = await cdnPool.CDNClient.DownloadDepotChunkAsync(
                            depot.DepotId,
                            chunk,
                            connection,
                            chunkBuffer,
                            depot.DepotKey,
                            cdnPool.ProxyServer,
                            cdnToken).ConfigureAwait(false);

                        cdnPool.ReturnConnection(connection);

                        break;
                    }
                    catch (TaskCanceledException)
                    {
                        Console.WriteLine("Connection timeout downloading chunk {0}", chunkID);
                        cdnPool.ReturnBrokenConnection(connection);
                    }
                    catch (SteamKitWebRequestException e)
                    {
                        // If the CDN returned 403, attempt to get a cdn auth if we didn't yet,
                        // if auth task already exists, make sure it didn't complete yet, so that it gets awaited above
                        if (e.StatusCode == HttpStatusCode.Forbidden &&
                            (!steam3.CDNAuthTokens.TryGetValue((depot.DepotId, connection.Host), out var authTokenCallbackPromise) || !authTokenCallbackPromise.Task.IsCompleted))
                        {
                            await steam3.RequestCDNAuthToken(depot.AppId, depot.DepotId, connection);

                            cdnPool.ReturnConnection(connection);

                            continue;
                        }

                        cdnPool.ReturnBrokenConnection(connection);

                        if (e.StatusCode == HttpStatusCode.Unauthorized || e.StatusCode == HttpStatusCode.Forbidden)
                        {
                            Console.WriteLine("Encountered {1} for chunk {0}. Aborting.", chunkID, (int)e.StatusCode);
                            break;
                        }

                        Console.WriteLine("Encountered error downloading chunk {0}: {1}", chunkID, e.StatusCode);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception e)
                    {
                        cdnPool.ReturnBrokenConnection(connection);
                        Console.WriteLine("Encountered unexpected error downloading chunk {0}: {1}", chunkID, e.Message);
                    }

                    await WaitBeforeRetry(++failedAttempts, cts.Token);
                } while (written == 0);

                if (written == 0)
                {
                    Console.WriteLine("Failed to find any server with chunk {0} for depot {1}. Aborting.", chunkID, depot.DepotId);
                    cts.Cancel();
                }

                // Throw the cancellation exception if requested so that this task is marked failed
                cts.Token.ThrowIfCancellationRequested();

                try
                {
                    await fileStreamData.fileLock.WaitAsync().ConfigureAwait(false);

                    if (fileStreamData.fileStream == null)
                    {
                        var fileFinalPath = Path.Combine(depot.InstallDir, file.FileName);
                        fileStreamData.fileStream = File.Open(fileFinalPath, FileMode.Open);
                    }

                    fileStreamData.fileStream.Seek((long)chunk.Offset, SeekOrigin.Begin);
                    await fileStreamData.fileStream.WriteAsync(chunkBuffer.AsMemory(0, written), cts.Token);
                }
                finally
                {
                    fileStreamData.fileLock.Release();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunkBuffer);
            }

            var remainingChunks = Interlocked.Decrement(ref fileStreamData.chunksToDownload);
            if (remainingChunks == 0)
            {
                fileStreamData.fileStream?.Dispose();
                fileStreamData.fileLock.Dispose();
            }

            ulong sizeDownloaded = 0;
            lock (depotDownloadCounter)
            {
                sizeDownloaded = depotDownloadCounter.sizeDownloaded + (ulong)written;
                depotDownloadCounter.sizeDownloaded = sizeDownloaded;
                depotDownloadCounter.depotBytesCompressed += chunk.CompressedLength;
                depotDownloadCounter.depotBytesUncompressed += chunk.UncompressedLength;
            }

            lock (downloadCounter)
            {
                downloadCounter.totalBytesCompressed += chunk.CompressedLength;
                downloadCounter.totalBytesUncompressed += chunk.UncompressedLength;

                Ansi.Progress(downloadCounter.totalBytesUncompressed, downloadCounter.completeDownloadSize);
            }

            progress?.Add((ulong)written);

            if (remainingChunks == 0)
            {
                var fileFinalPath = Path.Combine(depot.InstallDir, file.FileName);
                Console.WriteLine("{0,6:#00.00}% {1}", (sizeDownloaded / (float)depotDownloadCounter.completeDownloadSize) * 100.0f, fileFinalPath);
            }
        }

        class ChunkIdComparer : IEqualityComparer<byte[]>
        {
            public bool Equals(byte[] x, byte[] y)
            {
                if (ReferenceEquals(x, y)) return true;
                if (x == null || y == null) return false;
                return x.SequenceEqual(y);
            }

            public int GetHashCode(byte[] obj)
            {
                ArgumentNullException.ThrowIfNull(obj);

                // ChunkID is SHA-1, so we can just use the first 4 bytes
                return BitConverter.ToInt32(obj, 0);
            }
        }

        static void DumpManifestToTextFile(DepotDownloadInfo depot, DepotManifest manifest)
        {
            var txtManifest = Path.Combine(depot.InstallDir, $"manifest_{depot.DepotId}_{depot.ManifestId}.txt");
            using var sw = new StreamWriter(txtManifest);

            if (!string.IsNullOrEmpty(depot.DepotName))
                sw.WriteLine($"Content Manifest for Depot {depot.DepotId} \"{depot.DepotName}\" ");
            else
                sw.WriteLine($"Content Manifest for Depot {depot.DepotId} ");
            sw.WriteLine();
            sw.WriteLine($"Manifest ID / date     : {depot.ManifestId} / {manifest.CreationTime} ");
            if (depot.DlcAppId != INVALID_APP_ID)
                sw.WriteLine($"DLC App ID             : {depot.DlcAppId} ");

            var uniqueChunks = new HashSet<byte[]>(new ChunkIdComparer());

            foreach (var file in manifest.Files)
            {
                foreach (var chunk in file.Chunks)
                {
                    uniqueChunks.Add(chunk.ChunkID);
                }
            }

            sw.WriteLine($"Total number of files  : {manifest.Files.Count} ");
            sw.WriteLine($"Total number of chunks : {uniqueChunks.Count} ");
            sw.WriteLine($"Total bytes on disk    : {manifest.TotalUncompressedSize} ");
            sw.WriteLine($"Total bytes compressed : {manifest.TotalCompressedSize} ");
            sw.WriteLine();
            sw.WriteLine();
            sw.WriteLine("          Size Chunks File SHA                                 Flags Name");

            foreach (var file in manifest.Files)
            {
                var sha1Hash = Convert.ToHexString(file.FileHash).ToLower();
                sw.WriteLine($"{file.TotalSize,14:d} {file.Chunks.Count,6:d} {sha1Hash} {(int)file.Flags,5:x} {file.FileName}");
            }
        }
    }
}
