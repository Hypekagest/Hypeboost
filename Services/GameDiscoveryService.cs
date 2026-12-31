using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace HypeBoost;

/// <summary>
/// Universal read-only multi-drive &amp; multi-store PC game discovery:
/// - Steam (HKCU + HKLM WOW6432Node + libraryfolders.vdf + all fixed drives SteamLibrary/Steam).
/// - Epic Games (ProgramData manifests).
/// - GOG Galaxy, Ubisoft Connect, EA App / Origin (dedicated registry keys).
/// - Battle.net / Activision / Battlestate / Riot / Indie via Windows Uninstall (DisplayIcon + Publisher + InstallLocation).
/// - Multi-drive common game roots across ALL fixed drives (C..Z: XboxGames, Games, Giochi, Epic Games, EA Games, GOG Games, Battlestate Games, Riot Games) + user custom folders.
/// </summary>
public static class GameDiscoveryService
{
    private static readonly string[] IgnoredExeSubstrings =
    {
        "unins", "uninst", "setup", "install", "redist", "vcredist", "dxsetup", "dotnet",
        "crash", "report", "bugsplat", "handler", "updater", "patcher", "launcher",
        "easyanticheat", "battleye", "beservice", "pbsvc", "ue4prereq", "ueprereq",
        "steamservice", "cefsubprocess", "helper", "webview", "webhelper", "qtwebengine",
        "cheat engine", "cheatengine", "overlay", "discord", "7z", "curl", "python",
        "createdump", "vc_redist", "directx", "physx", "openal", "bink", "eac_", "beclient"
    };

    private static readonly string[] IgnoredAppTitles =
    {
        "steam", "battle.net", "epic games launcher", "epic online services",
        "ea app", "origin", "ubisoft connect", "ubisoft game launcher",
        "gog galaxy", "riot client", "riot vanguard", "battlestate games launcher",
        "cheat engine", "xbox", "gaming services", "microsoft gameinput",
        "rockstar games launcher", "rockstar games social club", "bethesda.net launcher",
        "amazon games", "itch", "playnite", "heroic", "curseforge", "overwolf", "mod organizer", "vortex"
    };

    private static readonly string[] KnownGamePublishers =
    {
        "Blizzard Entertainment", "Activision", "Battlestate Games", "Valve",
        "Epic Games", "Ubisoft", "Electronic Arts", "Riot Games", "Rockstar Games",
        "CD PROJEKT", "GOG.com", "Bethesda", "2K", "Capcom", "FromSoftware",
        "Larian", "Bungie", "Respawn", "Square Enix", "Bandai Namco", "SEGA",
        "Warner Bros", "Embark", "Arrowhead", "Grinding Gear", "HoYoverse", "miHoYo",
        "Krafton", "Facepunch", "Bohemia Interactive", "Crytek", "Remedy",
        "IO Interactive", "Take-Two", "THQ Nordic", "Focus Entertainment", "Devolver",
        "Paradox Interactive", "Deep Silver", "Kojima", "Supergiant", "Ghost Ship",
        "Digital Extremes", "Wargaming", "Gaijin", "Hello Games", "Coffee Stain",
        "Techland", "Gearbox", "505 Games", "Konami", "Koei Tecmo", "Codemasters", "Nacon"
    };

    private static readonly string[] CommonDriveGameSubfolders =
    {
        "Games", "Giochi", "PC Games", "XboxGames",
        "Epic Games", "EA Games", "Origin Games", "GOG Games",
        @"Ubisoft\Ubisoft Game Launcher\games", @"Ubisoft Game Launcher\games",
        "Riot Games", "Battlestate Games", "Battle.net"
    };

    private static readonly Regex SteamPathRegex = new(@"""path""\s+""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SteamNameRegex = new(@"""name""\s+""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SteamInstallDirRegex = new(@"""installdir""\s+""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static List<DiscoveredGameInfo> ScanInstalledGames(
        IEnumerable<string>? existingMonitored = null,
        IEnumerable<string>? customGameFolders = null)
    {
        var monitored = new HashSet<string>(
            (existingMonitored ?? Array.Empty<string>()).Select(Engine.Norm).Where(x => x.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        var discovered = new Dictionary<string, DiscoveredGameInfo>(StringComparer.OrdinalIgnoreCase);

        TryScanSteam(discovered);
        TryScanEpic(discovered);
        TryScanGogRegistry(discovered);
        TryScanUbisoftRegistry(discovered);
        TryScanEaRegistry(discovered);
        TryScanUninstallRegistry(discovered);
        TryScanAllFixedDrives(discovered);

        if (customGameFolders != null)
        {
            foreach (string folder in customGameFolders)
            {
                if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                    ScanGameContainerFolder(folder, "Cartella utente", discovered);
            }
        }

        var list = discovered.Values
            .OrderBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var item in list)
        {
            item.AlreadyMonitored = monitored.Contains(Engine.Norm(item.ProcessName));
            item.FsoDisabled = GameConfigOptimizerService.IsFsoDisabled(item.ExecutablePath);
            item.CfgDisabled = PerGameControlService.IsCfgDisabled(item.ExecutablePath);
            item.DefenderExcluded = PerGameControlService.IsDefenderPathExcluded(item.InstallPath);
            item.AntiCheatName = PerGameControlService.DetectAntiCheat(item.InstallPath, item.ProcessName);
            item.Upscalers = PerGameControlService.ScanUpscalerDlls(item.InstallPath, item.HasAntiCheat);
        }

        return list;
    }

    public static string DefaultCachePath => Path.Combine(Engine.AppDir, "discovered_games_cache.json");

    public static void SaveDiscoveredCache(IEnumerable<DiscoveredGameInfo> games, string? cachePath = null)
    {
        try
        {
            string path = string.IsNullOrWhiteSpace(cachePath) ? DefaultCachePath : cachePath;
            JsonHelper.WriteFileAtomic(path, JsonHelper.Write(games.ToList()));
        }
        catch { }
    }

    public static List<DiscoveredGameInfo> LoadDiscoveredCache(
        IEnumerable<string>? existingMonitored = null,
        Dictionary<string, PerGameProfileConfig>? perGameProfiles = null,
        string? cachePath = null)
    {
        try
        {
            string path = string.IsNullOrWhiteSpace(cachePath) ? DefaultCachePath : cachePath;
            if (!File.Exists(path)) return new List<DiscoveredGameInfo>();

            var raw = JsonHelper.Read<List<DiscoveredGameInfo>>(File.ReadAllText(path));
            if (raw == null || raw.Count == 0) return new List<DiscoveredGameInfo>();

            var monitored = new HashSet<string>(
                (existingMonitored ?? Array.Empty<string>()).Select(Engine.Norm).Where(x => x.Length > 0),
                StringComparer.OrdinalIgnoreCase);

            var valid = new List<DiscoveredGameInfo>();
            foreach (var item in raw)
            {
                if (string.IsNullOrWhiteSpace(item.ProcessName)) continue;
                bool exists = (!string.IsNullOrWhiteSpace(item.ExecutablePath) && File.Exists(item.ExecutablePath)) ||
                              (!string.IsNullOrWhiteSpace(item.InstallPath) && Directory.Exists(item.InstallPath));
                if (!exists) continue;

                item.Upscalers ??= new List<UpscalerDllInfo>();
                item.AlreadyMonitored = monitored.Contains(Engine.Norm(item.ProcessName));
                item.FsoDisabled = GameConfigOptimizerService.IsFsoDisabled(item.ExecutablePath);
                item.CfgDisabled = PerGameControlService.IsCfgDisabled(item.ExecutablePath);
                item.DefenderExcluded = PerGameControlService.IsDefenderPathExcluded(item.InstallPath);
                if (perGameProfiles != null && perGameProfiles.TryGetValue(Engine.Norm(item.ProcessName), out var gp))
                    item.AffinityMode = gp.AffinityMode;

                valid.Add(item);
            }

            return valid.OrderBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch { return new List<DiscoveredGameInfo>(); }
    }

    public static bool IsIgnoredAuxiliaryExecutable(string exeNameWithoutExt)
    {
        if (string.IsNullOrWhiteSpace(exeNameWithoutExt) || exeNameWithoutExt.Length < 2) return true;
        string lower = exeNameWithoutExt.Trim().ToLowerInvariant();
        if (lower is "steam" or "battle.net" or "origin" or "upc" or "eadesktop" or "galaxyclient" or "bsglauncher" or "riotclientservices")
            return true;
        foreach (string bad in IgnoredExeSubstrings)
            if (lower.Contains(bad, StringComparison.Ordinal)) return true;
        return false;
    }

    public static bool IsIgnoredLauncherOrToolTitle(string displayName)
    {
        string lower = (displayName ?? "").Trim().ToLowerInvariant();
        if (lower.Length == 0) return true;
        foreach (string bad in IgnoredAppTitles)
        {
            if (lower == bad || lower.StartsWith(bad + " ", StringComparison.Ordinal))
                return true;
        }
        return lower.Contains("redistributable", StringComparison.Ordinal) ||
               lower.Contains("runtime", StringComparison.Ordinal) ||
               lower.Contains("sdk", StringComparison.Ordinal) ||
               lower.Contains("driver", StringComparison.Ordinal) ||
               lower.Contains("dedicated server", StringComparison.Ordinal);
    }

    public static string? ExtractExecutableFromDisplayIcon(string? displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon)) return null;
        string raw = displayIcon.Trim();
        if (raw.StartsWith("\"", StringComparison.Ordinal))
        {
            int end = raw.IndexOf('"', 1);
            if (end > 1) raw = raw[1..end];
        }
        else
        {
            int comma = raw.IndexOf(',');
            if (comma > 0) raw = raw[..comma];
        }
        raw = raw.Trim().Trim('"');
        if (!raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        string stem = Path.GetFileNameWithoutExtension(raw);
        if (IsIgnoredAuxiliaryExecutable(stem)) return null;
        return raw;
    }

    public static List<string> ParseSteamLibraryPathsFromVdf(string vdfContent)
    {
        var paths = new List<string>();
        if (string.IsNullOrWhiteSpace(vdfContent)) return paths;
        foreach (Match m in SteamPathRegex.Matches(vdfContent))
        {
            string raw = m.Groups[1].Value.Replace(@"\\", @"\").Trim();
            if (!string.IsNullOrWhiteSpace(raw) && !paths.Contains(raw, StringComparer.OrdinalIgnoreCase))
                paths.Add(raw);
        }
        return paths;
    }

    public static (string DisplayName, string InstallDir)? ParseSteamAppManifestAcf(string acfContent)
    {
        if (string.IsNullOrWhiteSpace(acfContent)) return null;
        var mName = SteamNameRegex.Match(acfContent);
        var mDir = SteamInstallDirRegex.Match(acfContent);
        if (!mName.Success || !mDir.Success) return null;

        string name = mName.Groups[1].Value.Trim();
        string dir = mDir.Groups[1].Value.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dir)) return null;

        if (name.Contains("Redistributable", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Proton", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Steamworks Common", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Wallpaper Engine", StringComparison.OrdinalIgnoreCase))
            return null;

        return (name, dir);
    }

    public static DiscoveredGameInfo? ParseEpicManifestJson(string jsonContent)
    {
        if (string.IsNullOrWhiteSpace(jsonContent)) return null;
        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            var root = doc.RootElement;
            string name = root.TryGetProperty("DisplayName", out var pName) ? (pName.GetString() ?? "").Trim() : "";
            string install = root.TryGetProperty("InstallLocation", out var pLoc) ? (pLoc.GetString() ?? "").Trim() : "";
            string launch = root.TryGetProperty("LaunchExecutable", out var pExe) ? (pExe.GetString() ?? "").Trim() : "";
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(launch)) return null;

            string proc = Path.GetFileNameWithoutExtension(launch);
            if (IsIgnoredAuxiliaryExecutable(proc)) return null;

            string fullExe = !string.IsNullOrWhiteSpace(install) ? Path.Combine(install, launch) : launch;
            return new DiscoveredGameInfo
            {
                DisplayName = name,
                ProcessName = proc,
                Launcher = "Epic Games",
                InstallPath = install,
                ExecutablePath = fullExe
            };
        }
        catch { return null; }
    }

    private static void TryAddDiscovered(
        Dictionary<string, DiscoveredGameInfo> discovered,
        string displayName,
        string launcher,
        string installPath,
        string exePath)
    {
        if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(exePath)) return;
        if (IsIgnoredLauncherOrToolTitle(displayName)) return;
        string proc = Path.GetFileNameWithoutExtension(exePath);
        if (IsIgnoredAuxiliaryExecutable(proc)) return;

        string key = Engine.Norm(proc);
        if (key.Length == 0 || discovered.ContainsKey(key)) return;

        discovered[key] = new DiscoveredGameInfo
        {
            DisplayName = displayName.Trim(),
            ProcessName = proc,
            Launcher = launcher,
            InstallPath = string.IsNullOrWhiteSpace(installPath) ? (Path.GetDirectoryName(exePath) ?? "") : installPath.TrimEnd('\\'),
            ExecutablePath = exePath
        };
    }

    private static List<string> GetAllReadyFixedDriveRoots()
    {
        var roots = new List<string>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType == DriveType.Fixed && d.IsReady)
                        roots.Add(d.RootDirectory.FullName);
                }
                catch { }
            }
        }
        catch { }
        return roots;
    }

    private static void TryScanSteam(Dictionary<string, DiscoveredGameInfo> discovered)
    {
        try
        {
            var steamRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Registry HKCU + HKLM (32/64-bit)
            void TryRegSteam(RegistryKey root, string subKey, string valueName)
            {
                try
                {
                    using var k = root.OpenSubKey(subKey, false);
                    string? p = k?.GetValue(valueName)?.ToString()?.Replace('/', '\\').Trim();
                    if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p)) steamRoots.Add(p);
                }
                catch { }
            }

            TryRegSteam(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath");
            TryRegSteam(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
            TryRegSteam(Registry.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath");

            string pf86Steam = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
            if (Directory.Exists(pf86Steam)) steamRoots.Add(pf86Steam);

            var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string sr in steamRoots)
            {
                libraries.Add(sr);
                string vdf = Path.Combine(sr, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    try
                    {
                        foreach (string p in ParseSteamLibraryPathsFromVdf(File.ReadAllText(vdf)))
                            if (Directory.Exists(p)) libraries.Add(p);
                    }
                    catch { }
                }
            }

            // 2. Auto-detect SteamLibrary / Steam folders across ALL fixed drives (C:, D:, E:, F:, G:, ...)
            foreach (string drive in GetAllReadyFixedDriveRoots())
            {
                string[] extraCandidates =
                {
                    Path.Combine(drive, "SteamLibrary"),
                    Path.Combine(drive, "Steam"),
                    Path.Combine(drive, "Games", "SteamLibrary"),
                    Path.Combine(drive, "Giochi", "SteamLibrary")
                };
                foreach (string cand in extraCandidates)
                {
                    if (Directory.Exists(Path.Combine(cand, "steamapps")))
                        libraries.Add(cand);
                }
            }

            foreach (string lib in libraries)
            {
                string steamApps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(steamApps)) continue;

                foreach (string acf in Directory.EnumerateFiles(steamApps, "appmanifest_*.acf"))
                {
                    try
                    {
                        var parsed = ParseSteamAppManifestAcf(File.ReadAllText(acf));
                        if (parsed == null) continue;
                        string gameDir = Path.Combine(steamApps, "common", parsed.Value.InstallDir);
                        if (!Directory.Exists(gameDir)) continue;
                        string? bestExe = FindPrimaryGameExecutable(gameDir);
                        if (!string.IsNullOrWhiteSpace(bestExe))
                            TryAddDiscovered(discovered, parsed.Value.DisplayName, "Steam", gameDir, bestExe);
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    private static void TryScanEpic(Dictionary<string, DiscoveredGameInfo> discovered)
    {
        try
        {
            string manifestDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Epic", "EpicGamesLauncher", "Data", "Manifests");
            if (!Directory.Exists(manifestDir)) return;

            foreach (string file in Directory.EnumerateFiles(manifestDir, "*.item"))
            {
                try
                {
                    var info = ParseEpicManifestJson(File.ReadAllText(file));
                    if (info == null) continue;
                    string exe = info.ExecutablePath;
                    if (!string.IsNullOrWhiteSpace(info.InstallPath) && Directory.Exists(info.InstallPath))
                    {
                        string? shipping = FindPrimaryGameExecutable(info.InstallPath);
                        if (!string.IsNullOrWhiteSpace(shipping) &&
                            Path.GetFileName(shipping).Contains("Shipping", StringComparison.OrdinalIgnoreCase))
                        {
                            exe = shipping;
                        }
                    }
                    TryAddDiscovered(discovered, info.DisplayName, "Epic Games", info.InstallPath, exe);
                }
                catch { }
            }
        }
        catch { }
    }

    private static void TryScanGogRegistry(Dictionary<string, DiscoveredGameInfo> discovered)
    {
        try
        {
            using var gog = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games", false);
            if (gog == null) return;
            foreach (string sub in gog.GetSubKeyNames())
            {
                try
                {
                    using var k = gog.OpenSubKey(sub, false);
                    string name = (k?.GetValue("gameName")?.ToString() ?? "").Trim();
                    string path = (k?.GetValue("path")?.ToString() ?? "").Trim();
                    string exe = (k?.GetValue("exe")?.ToString() ?? "").Trim();
                    if (name.Length == 0 || path.Length == 0 || !Directory.Exists(path)) continue;
                    string? finalExe = !string.IsNullOrWhiteSpace(exe) && File.Exists(exe) ? exe : FindPrimaryGameExecutable(path);
                    if (!string.IsNullOrWhiteSpace(finalExe))
                        TryAddDiscovered(discovered, name, "GOG", path, finalExe);
                }
                catch { }
            }
        }
        catch { }
    }

    private static void TryScanUbisoftRegistry(Dictionary<string, DiscoveredGameInfo> discovered)
    {
        try
        {
            using var ubi = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs", false);
            if (ubi == null) return;
            foreach (string sub in ubi.GetSubKeyNames())
            {
                try
                {
                    using var k = ubi.OpenSubKey(sub, false);
                    string dir = (k?.GetValue("InstallDir")?.ToString() ?? "").Replace('/', '\\').Trim().TrimEnd('\\');
                    if (dir.Length == 0 || !Directory.Exists(dir)) continue;
                    string? exe = FindPrimaryGameExecutable(dir);
                    if (!string.IsNullOrWhiteSpace(exe))
                        TryAddDiscovered(discovered, Path.GetFileName(dir), "Ubisoft", dir, exe);
                }
                catch { }
            }
        }
        catch { }
    }

    private static void TryScanEaRegistry(Dictionary<string, DiscoveredGameInfo> discovered)
    {
        string[] eaKeys = { @"SOFTWARE\EA Games", @"SOFTWARE\WOW6432Node\EA Games" };
        foreach (string keyPath in eaKeys)
        {
            try
            {
                using var ea = Registry.LocalMachine.OpenSubKey(keyPath, false);
                if (ea == null) continue;
                foreach (string sub in ea.GetSubKeyNames())
                {
                    try
                    {
                        using var k = ea.OpenSubKey(sub, false);
                        string dir = (k?.GetValue("Install Dir")?.ToString() ?? "").Trim().TrimEnd('\\');
                        if (dir.Length == 0 || !Directory.Exists(dir)) continue;
                        string? exe = FindPrimaryGameExecutable(dir);
                        if (!string.IsNullOrWhiteSpace(exe))
                            TryAddDiscovered(discovered, sub, "EA App", dir, exe);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    private static void TryScanUninstallRegistry(Dictionary<string, DiscoveredGameInfo> discovered)
    {
        string[] paths =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        };

        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            foreach (var subPath in paths)
            {
                try
                {
                    using var baseKey = root.OpenSubKey(subPath, false);
                    if (baseKey == null) continue;
                    foreach (var keyName in baseKey.GetSubKeyNames())
                    {
                        try
                        {
                            using var k = baseKey.OpenSubKey(keyName, false);
                            string display = (k?.GetValue("DisplayName")?.ToString() ?? "").Trim();
                            if (display.Length == 0 || IsIgnoredLauncherOrToolTitle(display)) continue;

                            string publisher = (k?.GetValue("Publisher")?.ToString() ?? "").Trim();
                            string loc = (k?.GetValue("InstallLocation")?.ToString() ?? "").Trim().Trim('"');
                            string icon = (k?.GetValue("DisplayIcon")?.ToString() ?? "").Trim();
                            string? iconExe = ExtractExecutableFromDisplayIcon(icon);
                            if (string.IsNullOrWhiteSpace(loc) && !string.IsNullOrWhiteSpace(iconExe))
                                loc = Path.GetDirectoryName(iconExe) ?? "";

                            if (loc.Length == 0 || !Directory.Exists(loc)) continue;

                            string? launcher = ClassifyLauncherFromUninstall(keyName, publisher, loc);
                            if (launcher == null) continue;

                            string? exe = (!string.IsNullOrWhiteSpace(iconExe) && File.Exists(iconExe))
                                ? iconExe
                                : FindPrimaryGameExecutable(loc);
                            if (!string.IsNullOrWhiteSpace(exe))
                                TryAddDiscovered(discovered, display, launcher, loc, exe);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
    }

    private static string? ClassifyLauncherFromUninstall(string keyName, string publisher, string loc)
    {
        if (keyName.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase) ||
            loc.Contains(@"\steamapps\", StringComparison.OrdinalIgnoreCase))
            return "Steam";
        if (publisher.Contains("Blizzard", StringComparison.OrdinalIgnoreCase) ||
            publisher.Contains("Activision", StringComparison.OrdinalIgnoreCase) ||
            loc.Contains("Battle.net", StringComparison.OrdinalIgnoreCase))
            return "Battle.net";
        if (publisher.Contains("Battlestate", StringComparison.OrdinalIgnoreCase) ||
            loc.Contains("Battlestate Games", StringComparison.OrdinalIgnoreCase))
            return "Battlestate";
        if (loc.Contains("XboxGames", StringComparison.OrdinalIgnoreCase))
            return "Xbox / Game Pass";
        if (loc.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase) || publisher.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase))
            return "Ubisoft";
        if (loc.Contains("EA Games", StringComparison.OrdinalIgnoreCase) || loc.Contains("Origin Games", StringComparison.OrdinalIgnoreCase) ||
            publisher.Contains("Electronic Arts", StringComparison.OrdinalIgnoreCase))
            return "EA App";
        if (loc.Contains("GOG", StringComparison.OrdinalIgnoreCase) || publisher.Contains("GOG", StringComparison.OrdinalIgnoreCase))
            return "GOG";
        if (loc.Contains("Riot Games", StringComparison.OrdinalIgnoreCase) || publisher.Contains("Riot", StringComparison.OrdinalIgnoreCase))
            return "Riot Games";
        if (loc.Contains("Epic Games", StringComparison.OrdinalIgnoreCase) || publisher.Contains("Epic Games", StringComparison.OrdinalIgnoreCase))
            return "Epic Games";

        if (KnownGamePublishers.Any(p => publisher.Contains(p, StringComparison.OrdinalIgnoreCase)))
            return string.IsNullOrWhiteSpace(publisher) ? "PC Game" : publisher;

        if (loc.Contains(@"\Games\", StringComparison.OrdinalIgnoreCase) ||
            loc.Contains(@"\Giochi\", StringComparison.OrdinalIgnoreCase) ||
            loc.Contains(@"\PC Games\", StringComparison.OrdinalIgnoreCase))
            return "Libreria Locale";

        return null;
    }

    private static void TryScanAllFixedDrives(Dictionary<string, DiscoveredGameInfo> discovered)
    {
        foreach (string drive in GetAllReadyFixedDriveRoots())
        {
            foreach (string rel in CommonDriveGameSubfolders)
            {
                string container = Path.Combine(drive, rel);
                if (!Directory.Exists(container)) continue;

                string launcher = rel switch
                {
                    "XboxGames" => "Xbox / Game Pass",
                    "Epic Games" => "Epic Games",
                    "EA Games" or "Origin Games" => "EA App",
                    "GOG Games" => "GOG",
                    "Riot Games" => "Riot Games",
                    "Battlestate Games" => "Battlestate",
                    "Battle.net" => "Battle.net",
                    _ when rel.Contains("Ubisoft", StringComparison.OrdinalIgnoreCase) => "Ubisoft",
                    _ => $"Disco {drive.TrimEnd('\\')}"
                };

                ScanGameContainerFolder(container, launcher, discovered);
            }
        }
    }

    /// <summary>
    /// Scans a parent game library folder (e.g. D:\Games, F:\Games, E:\XboxGames, or a user-added folder).
    /// Each immediate subdirectory is inspected as a game installation (or the folder itself if it directly contains a game .exe).
    /// </summary>
    public static void ScanGameContainerFolder(string containerDir, string launcherLabel, Dictionary<string, DiscoveredGameInfo> discovered)
    {
        if (string.IsNullOrWhiteSpace(containerDir) || !Directory.Exists(containerDir)) return;
        try
        {
            if ((File.GetAttributes(containerDir) & FileAttributes.ReparsePoint) != 0) return;

            // Check subdirectories (each subfolder = 1 game, e.g. D:\Games\WRC 8, E:\XboxGames\Starfield)
            foreach (string subDir in Directory.EnumerateDirectories(containerDir))
            {
                try
                {
                    if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0) continue;
                    string folderName = Path.GetFileName(subDir);
                    if (string.IsNullOrWhiteSpace(folderName) ||
                        folderName.StartsWith(".", StringComparison.Ordinal) ||
                        folderName.Equals("SteamLibrary", StringComparison.OrdinalIgnoreCase) ||
                        folderName.Equals("DirectX", StringComparison.OrdinalIgnoreCase) ||
                        folderName.Equals("_CommonRedist", StringComparison.OrdinalIgnoreCase) ||
                        IsIgnoredLauncherOrToolTitle(folderName))
                        continue;

                    string? exe = FindPrimaryGameExecutable(subDir);
                    if (!string.IsNullOrWhiteSpace(exe))
                        TryAddDiscovered(discovered, folderName, launcherLabel, subDir, exe);
                }
                catch { }
            }

            // If user picked a single game folder directly (e.g. E:\COD\Call of Duty), also check root
            string? directExe = FindPrimaryGameExecutable(containerDir, maxDepth: 1);
            if (!string.IsNullOrWhiteSpace(directExe))
                TryAddDiscovered(discovered, Path.GetFileName(containerDir.TrimEnd('\\')), launcherLabel, containerDir, directExe);
        }
        catch { }
    }

    public static string? FindPrimaryGameExecutable(string rootDir, int maxDepth = 4)
    {
        var candidates = new List<(string Path, long Score)>();
        EnumerateCandidates(rootDir, 0, maxDepth, candidates);
        return candidates.OrderByDescending(c => c.Score).Select(c => c.Path).FirstOrDefault();
    }

    private static void EnumerateCandidates(string dir, int depth, int maxDepth, List<(string Path, long Score)> candidates)
    {
        try
        {
            foreach (string exe in Directory.EnumerateFiles(dir, "*.exe"))
            {
                string stem = Path.GetFileNameWithoutExtension(exe);
                if (IsIgnoredAuxiliaryExecutable(stem)) continue;
                long size = 0;
                try { size = new FileInfo(exe).Length; } catch { }
                // Skip tiny stub/tool executables < 50 KB unless they're the only match
                long score = size;
                if (stem.Contains("Win64-Shipping", StringComparison.OrdinalIgnoreCase)) score += 500_000_000;
                else if (stem.Contains("Shipping", StringComparison.OrdinalIgnoreCase)) score += 200_000_000;
                else if (depth <= 1 && size >= 500_000) score += 20_000_000;
                candidates.Add((exe, score));
            }
            if (depth >= maxDepth) return;
            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                string subName = Path.GetFileName(sub);
                if (subName.Equals("Engine", StringComparison.OrdinalIgnoreCase) ||
                    subName.Equals("Redist", StringComparison.OrdinalIgnoreCase) ||
                    subName.Equals("_CommonRedist", StringComparison.OrdinalIgnoreCase) ||
                    subName.Equals("EasyAntiCheat", StringComparison.OrdinalIgnoreCase) ||
                    subName.Equals("BattlEye", StringComparison.OrdinalIgnoreCase) ||
                    subName.Equals("Support", StringComparison.OrdinalIgnoreCase) ||
                    subName.Equals("__Installer", StringComparison.OrdinalIgnoreCase) ||
                    subName.Equals("DirectX", StringComparison.OrdinalIgnoreCase) ||
                    subName.Equals("DotNet", StringComparison.OrdinalIgnoreCase))
                    continue;
                EnumerateCandidates(sub, depth + 1, maxDepth, candidates);
            }
        }
        catch { }
    }
}
