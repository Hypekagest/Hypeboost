using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace HypeBoost.Services;

public sealed class RyzenTunerBridgeSnapshot
{
    public bool IsLive { get; init; }
    public string AppVersion { get; init; } = "";
    public string ActiveProfile { get; init; } = "";
    public string OperatingMode { get; init; } = "";
    public string HybridTier { get; init; } = "";
    public double CpuTempC { get; init; }
    public double VcoreV { get; init; }
    public double VdroopMv { get; init; }
    public double ClockStretchPercent { get; init; }
    public double PeakClockMHz { get; init; }
    public int RecentWheaCount { get; init; }
    public string HudCompactText { get; init; } = "";
    public string HudColorHex { get; init; } = "#E87635";
}

/// <summary>
/// Lightweight, lock-free cooperative reader for RyzenTuner Pure's %LocalAppData%\RyzenTuner\live_status.json.
/// Displays active RyzenTuner silicon profile, CPU temp, Vdroop &amp; Clock Stretch inside HypeBoost's Micro-HUD
/// with ZERO duplicate SMU or ADLX/NVML polling. Also locates sibling RyzenTuner.exe for 1-click HypeSuite switching.
/// </summary>
public sealed class RyzenTunerBridgeReader
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly string _statusFilePath;
    private DateTime _lastReadUtc = DateTime.MinValue;
    private RyzenTunerBridgeSnapshot _cached = new();

    public RyzenTunerBridgeReader(string? customStatusPath = null)
    {
        _statusFilePath = customStatusPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RyzenTuner",
            "live_status.json");
    }

    public string StatusFilePath => _statusFilePath;

    public RyzenTunerBridgeSnapshot ReadLiveStatus(int maxAgeSeconds = 15, bool bypassThrottle = false)
    {
        var now = DateTime.UtcNow;
        if (!bypassThrottle && (now - _lastReadUtc).TotalMilliseconds < 900)
            return _cached;

        _lastReadUtc = now;
        try
        {
            if (!File.Exists(_statusFilePath))
            {
                _cached = new RyzenTunerBridgeSnapshot { IsLive = false };
                return _cached;
            }

            string json;
            using (var fs = new FileStream(_statusFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs))
            {
                json = sr.ReadToEnd();
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            bool running = root.TryGetProperty("running", out var runEl) && runEl.ValueKind == JsonValueKind.True;
            DateTime tsUtc = DateTime.MinValue;
            if (root.TryGetProperty("timestampUtc", out var tsEl) && tsEl.ValueKind == JsonValueKind.String)
                DateTime.TryParse(tsEl.GetString(), null, System.Globalization.DateTimeStyles.AdjustToUniversal, out tsUtc);

            if (!running || tsUtc == DateTime.MinValue || (now - tsUtc).TotalSeconds > maxAgeSeconds)
            {
                _cached = new RyzenTunerBridgeSnapshot { IsLive = false };
                return _cached;
            }

            string appVer = GetStr(root, "appVersion");
            string profile = GetStr(root, "activeProfile");
            string mode = GetStr(root, "operatingMode");
            string hybridTier = GetStr(root, "hybridTier");
            double tempC = GetNum(root, "cpuTempC");
            double vcoreV = GetNum(root, "vcoreV");
            double vdroopMv = GetNum(root, "vdroopMv");
            double stretchPct = GetNum(root, "clockStretchPercent");
            double peakMhz = GetNum(root, "peakClockMHz");
            int whea = (int)Math.Round(GetNum(root, "recentWheaCount"));

            string tag = !string.IsNullOrWhiteSpace(hybridTier) && !hybridTier.Equals("Off", StringComparison.OrdinalIgnoreCase)
                ? hybridTier
                : (string.IsNullOrWhiteSpace(profile) ? mode : profile);
            if (tag.Length > 18) tag = tag[..18];

            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(tag)) parts.Add(tag);
            if (tempC >= 15 && tempC <= 115) parts.Add($"{tempC:F0}°C");
            if (vdroopMv >= 1.0) parts.Add($"Vd {vdroopMv:F0}mV");
            if (stretchPct >= 3.5) parts.Add($"CS {stretchPct:F1}%");

            string color = (tempC >= 86 || stretchPct >= 3.5 || whea > 0)
                ? "#F87171"
                : (tempC >= 78 ? "#FBBF24" : "#E87635");

            _cached = new RyzenTunerBridgeSnapshot
            {
                IsLive = true,
                AppVersion = appVer,
                ActiveProfile = profile,
                OperatingMode = mode,
                HybridTier = hybridTier,
                CpuTempC = tempC,
                VcoreV = vcoreV,
                VdroopMv = vdroopMv,
                ClockStretchPercent = stretchPct,
                PeakClockMHz = peakMhz,
                RecentWheaCount = whea,
                HudCompactText = parts.Count > 0 ? string.Join(" · ", parts) : "LIVE",
                HudColorHex = color
            };
            return _cached;
        }
        catch
        {
            _cached = new RyzenTunerBridgeSnapshot { IsLive = false };
            return _cached;
        }
    }

    public static string? FindInstalledRyzenTunerExe()
    {
        string baseDir = AppContext.BaseDirectory;
        string? parentDir = Directory.GetParent(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            candidates.Add(Path.Combine(parentDir, "RyzenTuner", "RyzenTuner.exe"));
        }

        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        candidates.Add(Path.Combine(pf, "HypeSuite", "RyzenTuner", "RyzenTuner.exe"));
        candidates.Add(Path.Combine(pf, "RyzenTuner", "RyzenTuner.exe"));
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "RyzenTuner", "RyzenTuner.exe"));

        foreach (string c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        // Check Windows Uninstall registry keys (HypeSuite or standalone RyzenTuner)
        foreach (string subKey in new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\HypeSuite",
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\RyzenTuner"
        })
        {
            try
            {
                using var k = Registry.LocalMachine.OpenSubKey(subKey);
                string? loc = k?.GetValue("InstallLocation") as string;
                if (!string.IsNullOrWhiteSpace(loc))
                {
                    string direct = Path.Combine(loc, "RyzenTuner.exe");
                    if (File.Exists(direct)) return direct;
                    string nested = Path.Combine(loc, "RyzenTuner", "RyzenTuner.exe");
                    if (File.Exists(nested)) return nested;
                }
            }
            catch { }
        }

        return null;
    }

    public static bool TryLaunchRyzenTuner(out string message)
    {
        string? exe = FindInstalledRyzenTunerExe();
        if (string.IsNullOrWhiteSpace(exe))
        {
            message = "RyzenTuner non trovato. Installalo tramite HypeSuite-Setup.";
            return false;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true
            });
            message = $"Avviato RyzenTuner ({exe}).";
            return true;
        }
        catch (Exception ex)
        {
            message = $"Impossibile avviare RyzenTuner: {ex.Message}";
            return false;
        }
    }

    private static string GetStr(JsonElement root, string prop) =>
        root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : "";

    private static double GetNum(JsonElement root, string prop) =>
        root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) ? d : 0;
}
