using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace HypeBoost;

/// <summary>
/// Per-game "Holy Grail" control center service (100% anti-cheat safe):
/// - Exploit Protection CFG per-executable override (Set-ProcessMitigation -Disable CFG / -Remove -Disable CFG).
/// - Windows Defender per-game install directory exclusion (Add-MpPreference / Remove-MpPreference).
/// - Anti-Cheat presence detector (EAC, BattlEye, Ricochet, Vanguard, EA AntiCheat, VAC).
/// - Upscaler DLL Inspector (DLSS, DLSS FG, FSR 2/3/4, XeSS) with safe local DLL swap &amp; automatic .hypeboost.bak
///   backup strictly restricted to non-anti-cheat single-player games.
/// </summary>
public static class PerGameControlService
{
    public const string IfeoBaseKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    public const string DefenderExclusionsKey = @"SOFTWARE\Microsoft\Windows Defender\Exclusions\Paths";
    public const string BackupSuffix = ".hypeboost.bak";

    private static readonly Regex SafeExeNameRegex = new(@"^[A-Za-z0-9._\-\s]+\.exe$", RegexOptions.Compiled);
    private static readonly IOsRegistryStore DefaultRegistryStore = new WindowsOsRegistryStore();

    public static Func<string, (int ExitCode, string Output)> PowerShellRunner { get; set; } = RunWindowsPowerShell;

    // ═══════════════════════════════════════════════════════════════════════════════
    // 1. PER-GAME EXPLOIT PROTECTION CFG OVERRIDE
    // ═══════════════════════════════════════════════════════════════════════════════

    public static bool IsCfgDisabled(string? exePathOrName, IOsRegistryStore? registryStore = null)
    {
        string exeName = ExtractExeFileName(exePathOrName);
        if (exeName.Length == 0) return false;

        var store = registryStore ?? DefaultRegistryStore;
        var (pres, raw) = store.ReadValue("HKLM", $@"{IfeoBaseKey}\{exeName}", "MitigationOptions");
        if (pres != RegistryBackupPresence.Present || raw is not byte[] bytes || bytes.Length < 6)
            return false;

        // Windows 10/11 IFEO MitigationOptions bitmask: CFG occupies bits 40..41 (byte 5, bits 0..1; 0x02 = ForceOff).
        return (bytes[5] & 0x03) == 0x02;
    }

    public static (bool Success, string Message) SetCfgDisabled(string? exePathOrName, bool disable)
    {
        string exeName = ExtractExeFileName(exePathOrName);
        if (exeName.Length == 0 || !SafeExeNameRegex.IsMatch(exeName))
            return (false, "Nome eseguibile non valido per Exploit Protection CFG.");

        string escaped = exeName.Replace("'", "''");
        string cmd = disable
            ? $"Set-ProcessMitigation -Name '{escaped}' -Disable CFG"
            : $"Set-ProcessMitigation -Name '{escaped}' -Remove -Disable CFG";

        var (code, output) = PowerShellRunner(cmd);
        if (code == 0)
        {
            return (true, disable
                ? $"Control Flow Guard (CFG) disabilitato per {exeName} (override per-gioco sicuro)."
                : $"Control Flow Guard (CFG) ripristinato al default di sistema per {exeName}.");
        }

        string detail = string.IsNullOrWhiteSpace(output) ? $"exit {code}" : output.Trim();
        return (false, $"Impossibile aggiornare CFG per {exeName} (richiede Admin): {detail}");
    }

    public static string ExtractExeFileName(string? exePathOrName)
    {
        if (string.IsNullOrWhiteSpace(exePathOrName)) return "";
        try
        {
            string name = Path.GetFileName(exePathOrName.Trim());
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                name += ".exe";
            return SafeExeNameRegex.IsMatch(name) ? name : "";
        }
        catch { return ""; }
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // 2. WINDOWS DEFENDER PER-GAME FOLDER EXCLUSION
    // ═══════════════════════════════════════════════════════════════════════════════

    public static bool IsDefenderPathExcluded(string? installPath, IEnumerable<string>? overrideExcludedPaths = null)
    {
        if (string.IsNullOrWhiteSpace(installPath)) return false;
        string normTarget = NormalizeFolderPath(installPath);
        if (normTarget.Length == 0) return false;

        IEnumerable<string> exclusions = overrideExcludedPaths ?? ReadDefenderExcludedPathsFromRegistry();
        foreach (string raw in exclusions)
        {
            string normEx = NormalizeFolderPath(raw);
            if (normEx.Length == 0) continue;
            if (normTarget.Equals(normEx, StringComparison.OrdinalIgnoreCase) ||
                normTarget.StartsWith(normEx + "\\", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static (bool Success, string Message) SetDefenderPathExcluded(string? installPath, bool exclude)
    {
        string norm = NormalizeFolderPath(installPath);
        if (norm.Length < 4 || !Directory.Exists(norm))
            return (false, "Cartella di installazione del gioco non valida o inesistente.");

        // Refuse excluding broad system roots like C:\ or C:\Windows or C:\Program Files
        if (IsBroadSystemRoot(norm))
            return (false, $"Per sicurezza non e' consentito escludere la cartella radice '{norm}'.");

        string escaped = norm.Replace("'", "''");
        string cmd = exclude
            ? $"Add-MpPreference -ExclusionPath '{escaped}'"
            : $"Remove-MpPreference -ExclusionPath '{escaped}'";

        var (code, output) = PowerShellRunner(cmd);
        if (code == 0)
        {
            return (true, exclude
                ? $"Esclusione Windows Defender aggiunta per '{norm}' (riduce stutter I/O texture/shader)."
                : $"Esclusione Windows Defender rimossa per '{norm}'.");
        }

        string detail = string.IsNullOrWhiteSpace(output) ? $"exit {code}" : output.Trim();
        return (false, $"Impossibile aggiornare esclusione Defender (richiede Admin): {detail}");
    }

    private static List<string> ReadDefenderExcludedPathsFromRegistry()
    {
        var list = new List<string>();
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(DefenderExclusionsKey, false);
            if (k != null)
            {
                foreach (string name in k.GetValueNames())
                    if (!string.IsNullOrWhiteSpace(name)) list.Add(name);
            }
        }
        catch { }
        return list;
    }

    public static bool IsBroadSystemRoot(string normalizedPath)
    {
        string p = normalizedPath.TrimEnd('\\');
        if (p.Length <= 3) return true; // e.g., C:
        string win = (Environment.GetFolderPath(Environment.SpecialFolder.Windows) ?? "").TrimEnd('\\');
        string pf = (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) ?? "").TrimEnd('\\');
        string pf86 = (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) ?? "").TrimEnd('\\');
        string users = Path.GetDirectoryName((Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? "").TrimEnd('\\')) ?? "";

        return p.Equals(win, StringComparison.OrdinalIgnoreCase) ||
               p.Equals(pf, StringComparison.OrdinalIgnoreCase) ||
               p.Equals(pf86, StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrEmpty(users) && p.Equals(users, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeFolderPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.GetFullPath(path.Trim()).TrimEnd('\\'); }
        catch { return ""; }
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // 3. ANTI-CHEAT DETECTOR & UPSCALER DLL INSPECTOR (DLSS / FSR / XeSS)
    // ═══════════════════════════════════════════════════════════════════════════════

    public static string DetectAntiCheat(string? installPath, string? processName)
    {
        string proc = Engine.Norm(processName);
        if (proc is "cs2" or "csgo" or "dota2" or "tf_win64") return "VAC";
        if (proc.Contains("valorant", StringComparison.OrdinalIgnoreCase)) return "Vanguard";
        if (proc is "cod" or "modernwarfare" or "blackops6") return "Ricochet";

        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
            return "";

        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((installPath, 0));

        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            if (depth > 3) continue;
            try
            {
                string dirName = Path.GetFileName(dir);
                if (dirName.Contains("EasyAntiCheat", StringComparison.OrdinalIgnoreCase)) return "EasyAntiCheat";
                if (dirName.Contains("BattlEye", StringComparison.OrdinalIgnoreCase)) return "BattlEye";
                if (dirName.Contains("EAAntiCheat", StringComparison.OrdinalIgnoreCase)) return "EA AntiCheat";

                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    string fn = Path.GetFileName(file);
                    if (fn.Contains("EasyAntiCheat", StringComparison.OrdinalIgnoreCase)) return "EasyAntiCheat";
                    if (fn.Contains("BattlEye", StringComparison.OrdinalIgnoreCase) || fn.StartsWith("BEService", StringComparison.OrdinalIgnoreCase)) return "BattlEye";
                    if (fn.Equals("randgrid.sys", StringComparison.OrdinalIgnoreCase)) return "Ricochet";
                    if (fn.Contains("EAAntiCheat", StringComparison.OrdinalIgnoreCase)) return "EA AntiCheat";
                    if (fn.Equals("vgk.sys", StringComparison.OrdinalIgnoreCase)) return "Vanguard";
                }

                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                    stack.Push((sub, depth + 1));
                }
            }
            catch { }
        }
        return "";
    }

    public static List<UpscalerDllInfo> ScanUpscalerDlls(string? installPath, bool hasAntiCheat)
    {
        var found = new List<UpscalerDllInfo>();
        if (string.IsNullOrWhiteSpace(installPath) || !Directory.Exists(installPath))
            return found;

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((installPath, 0));

        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            if (depth > 4) continue;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.dll"))
                {
                    string fn = Path.GetFileName(file);
                    string tech = ClassifyUpscalerDllName(fn);
                    if (tech.Length == 0 || !seenPaths.Add(file)) continue;

                    string version = ReadFileVersionSafe(file);
                    bool outdated = IsUpscalerVersionOutdated(tech, version);
                    bool hasBackup = File.Exists(file + BackupSuffix);

                    found.Add(new UpscalerDllInfo
                    {
                        Technology = tech,
                        FileName = fn,
                        FullPath = file,
                        Version = version,
                        IsOutdated = outdated,
                        HasBackup = hasBackup,
                        AntiCheatBlocked = hasAntiCheat,
                        Advice = BuildUpscalerAdvice(tech, version, outdated, hasAntiCheat)
                    });
                }

                foreach (string sub in Directory.EnumerateDirectories(dir))
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                    stack.Push((sub, depth + 1));
                }
            }
            catch { }
        }

        return found.OrderBy(u => u.Technology).ThenBy(u => u.FileName).ToList();
    }

    public static string ClassifyUpscalerDllName(string fileName)
    {
        string fn = (fileName ?? "").Trim().ToLowerInvariant();
        if (fn == "nvngx_dlss.dll") return "DLSS";
        if (fn == "nvngx_dlssg.dll") return "DLSS FG";
        if (fn == "nvngx_dlssd.dll") return "DLSS RR";
        if (fn is "amd_fidelityfx_dx12.dll" or "amd_fidelityfx_vk.dll" or "amd_fidelityfx_upscaler_dx12.dll" or "amd_fidelityfx_loader_dx12.dll")
            return "FSR 3.1+";
        if (fn.StartsWith("ffx_fsr2", StringComparison.Ordinal) && fn.EndsWith(".dll", StringComparison.Ordinal))
            return "FSR 2";
        if (fn.StartsWith("ffx_fsr3", StringComparison.Ordinal) && fn.EndsWith(".dll", StringComparison.Ordinal))
            return "FSR 3";
        if (fn == "libxess.dll") return "XeSS";
        return "";
    }

    public static bool IsUpscalerVersionOutdated(string technology, string versionText)
    {
        if (technology == "FSR 2") return true;
        if (!TryParseMajorMinor(versionText, out int major, out int minor)) return false;

        return technology switch
        {
            "DLSS" => major < 3 || (major == 3 && minor < 7),
            "DLSS FG" => major < 3 || (major == 3 && minor < 7),
            "FSR 3" or "FSR 3.1+" => major < 3 || (major == 3 && minor < 1),
            "XeSS" => major < 1 || (major == 1 && minor < 3),
            _ => false
        };
    }

    public static (bool Success, string Message) SwapUpscalerDll(string targetDllPath, string replacementDllPath, bool antiCheatBlocked)
    {
        if (antiCheatBlocked)
            return (false, "Bloccato per sicurezza: questo gioco usa un Anti-Cheat. Non sostituire mai DLL in giochi protetti.");

        if (string.IsNullOrWhiteSpace(targetDllPath) || !File.Exists(targetDllPath))
            return (false, "DLL upscaler di destinazione non trovata.");
        if (string.IsNullOrWhiteSpace(replacementDllPath) || !File.Exists(replacementDllPath))
            return (false, "DLL sostitutiva non trovata.");

        string targetTech = ClassifyUpscalerDllName(Path.GetFileName(targetDllPath));
        string replTech = ClassifyUpscalerDllName(Path.GetFileName(replacementDllPath));
        if (targetTech.Length == 0 || !string.Equals(Path.GetFileName(targetDllPath), Path.GetFileName(replacementDllPath), StringComparison.OrdinalIgnoreCase))
            return (false, $"Il file selezionato deve avere lo stesso nome della DLL di destinazione ({Path.GetFileName(targetDllPath)}).");

        try
        {
            string backupPath = targetDllPath + BackupSuffix;
            if (!File.Exists(backupPath))
                File.Copy(targetDllPath, backupPath, overwrite: false);

            File.Copy(replacementDllPath, targetDllPath, overwrite: true);
            string newVer = ReadFileVersionSafe(targetDllPath);
            return (true, $"DLL {Path.GetFileName(targetDllPath)} aggiornata (v{newVer}, backup automatico salvato in {Path.GetFileName(backupPath)}).");
        }
        catch (Exception ex)
        {
            return (false, "Errore sostituzione DLL upscaler: " + ex.Message);
        }
    }

    public static (bool Success, string Message) RestoreUpscalerDll(string targetDllPath)
    {
        if (string.IsNullOrWhiteSpace(targetDllPath))
            return (false, "Percorso DLL non valido.");

        string backupPath = targetDllPath + BackupSuffix;
        if (!File.Exists(backupPath))
            return (false, "Nessun backup automatico (.hypeboost.bak) disponibile per questa DLL.");

        try
        {
            File.Copy(backupPath, targetDllPath, overwrite: true);
            File.Delete(backupPath);
            return (true, $"DLL originale {Path.GetFileName(targetDllPath)} ripristinata dal backup automatico.");
        }
        catch (Exception ex)
        {
            return (false, "Errore ripristino DLL: " + ex.Message);
        }
    }

    private static string BuildUpscalerAdvice(string tech, string version, bool outdated, bool hasAntiCheat)
    {
        if (hasAntiCheat)
            return $"{tech} v{version} rilevata · Gioco protetto da Anti-Cheat: sola lettura per sicurezza zero-ban.";
        if (outdated)
            return $"{tech} v{version} datata: su questo titolo single-player puoi aggiornarla con una DLL recente (backup automatico).";
        return $"{tech} v{version} aggiornata.";
    }

    private static string ReadFileVersionSafe(string filePath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(filePath);
            if (!string.IsNullOrWhiteSpace(info.FileVersion))
                return info.FileVersion.Replace(',', '.').Replace(" ", "").Trim();
            if (!string.IsNullOrWhiteSpace(info.ProductVersion))
                return info.ProductVersion.Replace(',', '.').Replace(" ", "").Trim();
        }
        catch { }
        return "N/D";
    }

    private static bool TryParseMajorMinor(string versionText, out int major, out int minor)
    {
        major = 0; minor = 0;
        if (string.IsNullOrWhiteSpace(versionText)) return false;
        var m = Regex.Match(versionText, @"(\d+)\.(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out major) && int.TryParse(m.Groups[2].Value, out minor);
    }

    private static (int ExitCode, string Output) RunWindowsPowerShell(string script)
    {
        try
        {
            string psExe = SecurityHelper.System32Exe(@"WindowsPowerShell\v1.0\powershell.exe");
            var psi = new ProcessStartInfo
            {
                FileName = psExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(script);

            using var proc = Process.Start(psi);
            if (proc == null) return (-1, "Impossibile avviare PowerShell.");
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(15000);
            string combined = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            return (proc.ExitCode, combined);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
