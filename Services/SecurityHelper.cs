using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace HypeBoost;

/// <summary>
/// Central security helper for elevated (requireAdministrator) HypeBoost operations:
/// - Full System32 binary resolution (prevents binary planting).
/// - Strict HTTPS &amp; GitHub host pinning for config updates and release checks.
/// - De-elevated browser/folder opening via desktop explorer.exe.
/// - Admin-only staging directory creation with reparse-point rejection.
/// - Reserved Windows filename checks and SHA-256 verification.
/// </summary>
public static class SecurityHelper
{
    private static readonly HashSet<string> TrustedGitHubHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "raw.githubusercontent.com",
        "codeload.github.com"
    };

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string System32Exe(string relativeExePath)
        => Path.Combine(Environment.SystemDirectory, relativeExePath);

    public static string SchtasksExePath => System32Exe("schtasks.exe");

    public static bool IsTrustedGitHubHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        return TrustedGitHubHosts.Contains(uri.Host);
    }

    public static bool IsTrustedHypeBoostUrl(string? url, string repoOwner = "Hypekagest", string repoName = "Hypeboost")
    {
        if (!IsTrustedGitHubHttpsUrl(url)) return false;
        if (!Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var uri)) return false;

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("codeload.github.com", StringComparison.OrdinalIgnoreCase))
        {
            string expectedPrefix = $"/{repoOwner}/{repoName}";
            return uri.AbsolutePath.Equals(expectedPrefix, StringComparison.OrdinalIgnoreCase) ||
                   uri.AbsolutePath.StartsWith(expectedPrefix + "/", StringComparison.OrdinalIgnoreCase);
        }

        if (uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase))
        {
            string expectedApiPrefix = $"/repos/{repoOwner}/{repoName}/";
            return uri.AbsolutePath.StartsWith(expectedApiPrefix, StringComparison.OrdinalIgnoreCase);
        }

        return uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSafeExternalHttpsUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(uri.Host);
    }

    public static bool IsReservedWindowsFilename(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return true;
        string stem = Path.GetFileNameWithoutExtension(fileName).Trim().TrimEnd('.');
        return ReservedWindowsNames.Contains(stem);
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static bool IsInProtectedProgramFiles(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string full = Path.GetFullPath(path);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            return (!string.IsNullOrEmpty(pf) && full.StartsWith(pf.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) ||
                   (!string.IsNullOrEmpty(pf86) && full.StartsWith(pf86.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    public static string EnsureAdminOnlyStagingDirectory(string subFolderName, bool requireAdminProtection = true)
    {
        bool isAdmin = IsRunningAsAdministrator();
        if (requireAdminProtection && !isAdmin)
            throw new UnauthorizedAccessException("La directory di staging protetta richiede privilegi Amministratore.");

        string parentRoot = isAdmin
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "HypeBoost")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HypeBoost");
        string baseRoot = Path.Combine(parentRoot, subFolderName);

        if (Directory.Exists(parentRoot) && (File.GetAttributes(parentRoot) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Bloccato reparse point/junction non attendibile su '{parentRoot}'.");
        if (Directory.Exists(baseRoot) && (File.GetAttributes(baseRoot) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Bloccato reparse point/junction non attendibile su '{baseRoot}'.");

        var dirInfo = Directory.CreateDirectory(baseRoot);
        if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Bloccato reparse point/junction non attendibile su '{baseRoot}'.");

        if (isAdmin)
        {
            var sec = new DirectorySecurity();
            sec.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.ReadAndExecute,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            dirInfo.SetAccessControl(sec);
        }
        return baseRoot;
    }

    public static bool OpenHttpsUrlDeElevated(string? url)
    {
        if (!IsSafeExternalHttpsUrl(url)) return false;
        return LaunchViaExplorerDeElevated(url!.Trim());
    }

    public static bool OpenLocalPathDeElevated(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        try
        {
            string canonical = Path.GetFullPath(fullPath);
            if (!File.Exists(canonical) && !Directory.Exists(canonical)) return false;
            return LaunchViaExplorerDeElevated(canonical);
        }
        catch { return false; }
    }

    private static bool LaunchViaExplorerDeElevated(string target)
    {
        try
        {
            string explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var psi = new ProcessStartInfo
            {
                FileName = explorerPath,
                UseShellExecute = false
            };
            psi.ArgumentList.Add(target);
            using var _ = Process.Start(psi);
            return true;
        }
        catch { return false; }
    }
}
