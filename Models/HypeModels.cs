using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;

namespace HypeBoost;

public enum ProcessActionMode
{
    Close = 0,
    Restrain = 1
}

public enum RegistryBackupPresence
{
    Unknown = 0,
    Present = 1,
    Absent = 2
}

// ---- Configurazione (config.json): le chiavi restano minuscole per retrocompatibilita' ----
public sealed class Entry
{
    public string n { get; set; } = "";
    public string d { get; set; } = "";
    public string c { get; set; } = "consigliato";
    public string g { get; set; } = "";
}

public sealed class Defaults
{
    public int version { get; set; } = 1;
    public string author { get; set; } = "Hypekagest";
    public List<Entry> services { get; set; } = new();
    public List<Entry> processes { get; set; } = new();
    public List<string> @protected { get; set; } = new();

    public void EnsureDefaults()
    {
        services ??= new List<Entry>();
        processes ??= new List<Entry>();
        @protected ??= new List<string>();
    }
}

// ---- Snapshot, profili, selezione salvata ----
public sealed class ProcSnap
{
    public string Name { get; set; } = "";
    public string? Path { get; set; }
    public string? Arguments { get; set; }
    public string? WorkingDirectory { get; set; }
}

public sealed class Snapshot
{
    public long Ticks { get; set; }
    public string? PreviousPowerPlanGuid { get; set; }
    public bool AutoStarted { get; set; }
    public List<ProcSnap> Processes { get; set; } = new();
    public List<string> Services { get; set; } = new();

    [JsonIgnore]
    public DateTime Taken => Ticks > 0 ? new DateTime(Ticks) : DateTime.MinValue;

    public void EnsureDefaults()
    {
        Processes ??= new List<ProcSnap>();
        Services ??= new List<string>();
    }
}

public sealed class SelItem
{
    public string Name { get; set; } = "";
    public string Display { get; set; } = "";
    public string Level { get; set; } = "custom";
    public string Group { get; set; } = "";
    public bool IsService { get; set; }
    public bool IsSelected { get; set; }
    public ProcessActionMode ActionMode { get; set; } = ProcessActionMode.Close;
}

public sealed class Selection
{
    public List<SelItem> Items { get; set; } = new();
}

public sealed class Profile
{
    public string Name { get; set; } = "Predefinito";
    public List<SelItem> Items { get; set; } = new();

    public void EnsureDefaults()
    {
        if (string.IsNullOrWhiteSpace(Name)) Name = "Predefinito";
        Items ??= new List<SelItem>();
    }
}

public sealed class ProfileStore
{
    public int Version { get; set; } = 1;
    public string ActiveProfile { get; set; } = "Predefinito";
    public List<Profile> Profiles { get; set; } = new();

    public void EnsureDefaults()
    {
        Profiles ??= new List<Profile>();
        foreach (var p in Profiles) p.EnsureDefaults();
        if (string.IsNullOrWhiteSpace(ActiveProfile) && Profiles.Count > 0)
            ActiveProfile = Profiles[0].Name;
    }
}

// ---- Game-Boost Pro & OS Gaming Audit ----
public sealed class GameBoostSettings
{
    public bool Enabled { get; set; } = true;
    public bool EnableTimerResolutionBoost { get; set; } = true;
    public bool EnableStandbyRamPurge { get; set; } = true;
    public int StandbyPurgeThresholdMB { get; set; } = 2048;
    public bool EnableBackgroundRestraint { get; set; } = true;
    public bool ExcludeStreamingApps { get; set; } = true;
    public bool EnableDynamicProBalance { get; set; } = true;
    public double ProBalanceCpuThresholdPct { get; set; } = 12.0;
}

public sealed class GameBoostLiveSnapshot
{
    public bool IsEngaged { get; init; }
    public string ActiveGameName { get; init; } = "Standby";
    public double CurrentTimerResolutionMs { get; init; } = 15.6;
    public bool TimerBoostActive { get; init; }
    public long AvailableRamMB { get; init; }
    public long TotalRamMB { get; init; }
    public int StandbyPurgeCount { get; init; }
    public long LastPurgeFreedMB { get; init; }
    public string LastPurgeSummary { get; init; } = "Nessuna pulizia eseguita";
    public int RestrainedProcessCount { get; init; }
    public int ProBalanceRestrainedCount { get; init; }
    public string RestrainedProcessSummary { get; init; } = "Nessun processo limitato";
    public bool RyzenTunerDetected { get; init; }
    public string StatusBanner { get; init; } = "Pronto";
}

public sealed class OsGamingAuditItem
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string CurrentState { get; init; } = "";
    public string RecommendedState { get; init; } = "";
    public string ImpactBadge { get; init; } = "";
    public string Explanation { get; init; } = "";
    public bool IsOptimal { get; init; }
    public bool RequiresReboot { get; init; }
    public bool CanApplyFix { get; init; }
    public bool CanRestoreDefault { get; init; }
    public string FixActionKey { get; init; } = "";
    public string RestoreActionKey { get; init; } = "";
    public string StatusColorHex => IsOptimal ? "#3DDC97" : "#FFB020";
}

public sealed class OsGamingBackupState
{
    public int SchemaVersion { get; set; } = 2;
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;

    public bool HasMmcssBackup { get; set; }
    public RegistryBackupPresence MmcssGpuPriorityState { get; set; } = RegistryBackupPresence.Unknown;
    public int? OrigMmcssGpuPriority { get; set; }
    public RegistryBackupPresence MmcssPriorityState { get; set; } = RegistryBackupPresence.Unknown;
    public int? OrigMmcssPriority { get; set; }
    public RegistryBackupPresence MmcssSchedulingCategoryState { get; set; } = RegistryBackupPresence.Unknown;
    public string? OrigMmcssSchedulingCategory { get; set; }
    public RegistryBackupPresence MmcssSfioPriorityState { get; set; } = RegistryBackupPresence.Unknown;
    public string? OrigMmcssSfioPriority { get; set; }
    public RegistryBackupPresence SystemResponsivenessState { get; set; } = RegistryBackupPresence.Unknown;
    public int? OrigSystemResponsiveness { get; set; }

    public bool HasGameModeBackup { get; set; }
    public RegistryBackupPresence GameModeState { get; set; } = RegistryBackupPresence.Unknown;
    public int? OrigAutoGameModeEnabled { get; set; }

    public bool HasMpoBackup { get; set; }
    public RegistryBackupPresence MpoState { get; set; } = RegistryBackupPresence.Unknown;
    public bool OrigMpoExisted { get; set; }
    public int? OrigMpoOverlayTestMode { get; set; }

    public bool HasHagsBackup { get; set; }
    public RegistryBackupPresence HagsState { get; set; } = RegistryBackupPresence.Unknown;
    public int? OrigHwSchMode { get; set; }

    public bool HasNetThrottleBackup { get; set; }
    public RegistryBackupPresence NetThrottleState { get; set; } = RegistryBackupPresence.Unknown;
    public int? OrigNetThrottle { get; set; }

    public bool HasGameDvrBackup { get; set; }
    public RegistryBackupPresence GameDvrEnabledState { get; set; } = RegistryBackupPresence.Unknown;
    public int? OrigGameDvrEnabled { get; set; }
    public RegistryBackupPresence AppCaptureEnabledState { get; set; } = RegistryBackupPresence.Unknown;
    public int? OrigAppCaptureEnabled { get; set; }

    public bool HasPcieAspmBackup { get; set; }
    public string? OrigPcieAspmSchemeGuid { get; set; }
    public uint? OrigPcieAspmAcValue { get; set; }

    public bool HasGpuMsiBackup { get; set; }
    public string? GpuMsiDeviceInstanceId { get; set; }
    public RegistryBackupPresence GpuMsiState { get; set; } = RegistryBackupPresence.Unknown;
    public int? OrigGpuMsiSupported { get; set; }

    public bool HasUsbSuspendBackup { get; set; }
    public string? OrigUsbSuspendSchemeGuid { get; set; }
    public uint? OrigUsbSuspendAcValue { get; set; }

    public bool HasMouseAccelBackup { get; set; }
    public RegistryBackupPresence MouseSpeedState { get; set; } = RegistryBackupPresence.Unknown;
    public string? OrigMouseSpeed { get; set; }
    public RegistryBackupPresence MouseThreshold1State { get; set; } = RegistryBackupPresence.Unknown;
    public string? OrigMouseThreshold1 { get; set; }
    public RegistryBackupPresence MouseThreshold2State { get; set; } = RegistryBackupPresence.Unknown;
    public string? OrigMouseThreshold2 { get; set; }
}

public sealed class DiscoveredGameInfo
{
    public string DisplayName { get; init; } = "";
    public string ProcessName { get; init; } = "";
    public string Launcher { get; init; } = "";
    public string InstallPath { get; init; } = "";
    public string ExecutablePath { get; init; } = "";
    public bool AlreadyMonitored { get; set; }
    public bool FsoDisabled { get; set; }
    public bool CfgDisabled { get; set; }
    public bool DefenderExcluded { get; set; }
    public string AntiCheatName { get; set; } = "";
    public bool HasAntiCheat => !string.IsNullOrWhiteSpace(AntiCheatName);
    public GameAffinityMode AffinityMode { get; set; } = GameAffinityMode.Default;
    public List<UpscalerDllInfo> Upscalers { get; set; } = new();
    public bool HasExecutablePath => !string.IsNullOrWhiteSpace(ExecutablePath);
    public bool HasInstallPath => !string.IsNullOrWhiteSpace(InstallPath);
    public bool FsoEnabled => !FsoDisabled;
    public bool CfgEnabled => !CfgDisabled;
    public bool DefenderActive => !DefenderExcluded;
    public string ActionText => AlreadyMonitored ? "Rimuovi" : "Monitora";
    public string FsoActionText => FsoDisabled ? "FSO: OFF" : "FSO: ON";
    public string CfgActionText => CfgDisabled ? "CFG: OFF" : "CFG: ON";
    public string DefenderActionText => DefenderExcluded ? "Defender: OFF" : "Defender: ON";
    public string FsoChipColorHex => FsoDisabled ? "#FBBF24" : "#4ADE80";
    public string CfgChipColorHex => CfgDisabled ? "#FBBF24" : "#4ADE80";
    public string AntiCheatBadge => HasAntiCheat ? $"Anti-Cheat: {AntiCheatName}" : "Single-Player";
    public string AntiCheatColorHex => HasAntiCheat ? "#FBBF24" : "#4ADE80";
    public string UpscalersSummary => Upscalers.Count == 0
        ? "Nessuna DLL FSR/DLSS/XeSS rilevata"
        : string.Join(" · ", Upscalers.Select(u => $"{u.Technology} {u.Version}"));
    public string FsoTooltip => FsoDisabled
        ? "Fullscreen Optimizations DISATTIVATE per questo gioco (clicca per riattivarle)"
        : "Fullscreen Optimizations ATTIVE (default Windows — clicca per disattivarle su questo gioco)";
}

public sealed class WindowsPowerPlan
{
    public Guid SchemeGuid { get; init; }
    public string Name { get; init; } = "";
    public bool IsActive { get; init; }
    public override string ToString() => IsActive ? $"{Name} (attivo)" : Name;
}

public sealed class Settings
{
    public const string DefaultGithubUrl = "https://github.com/Hypekagest/Hypeboost";

    public int V { get; set; } = 4;
    public bool RestoreServices { get; set; } = false;
    public bool RestoreProcesses { get; set; } = false;
    public bool AutoSelect { get; set; } = true;
    public bool SwitchPowerPlan { get; set; } = false;
    public bool MinimizeToTray { get; set; } = true;
    public bool AutoBoostEnabled { get; set; } = false;
    public bool AutoRestoreOnGameExit { get; set; } = true;
    public bool EnableGlobalHotkeys { get; set; } = true;
    public bool StartMinimizedOnStartup { get; set; } = true;
    public List<string> AutoBoostGames { get; set; } = new();
    public List<string> CustomGameFolders { get; set; } = new();
    public string GithubUrl { get; set; } = DefaultGithubUrl;
    public string ConfigUpdateUrl { get; set; } = "";
    public string ThemeAccent { get; set; } = ThemeService.DefaultAccentId;
    public GameBoostSettings GameBoost { get; set; } = new();
    public HudOverlaySettings Hud { get; set; } = new();
    public Dictionary<string, PerGameProfileConfig> PerGameProfiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool EnableFrametimeMonitor { get; set; } = true;
    public bool EnableStuttermeter { get; set; } = false;
    public bool EnableRyzenTunerBridge { get; set; } = false;
    public bool BridgeActivateCpuProfile { get; set; } = true;
    public bool BridgeActivateGpuProfile { get; set; } = true;
    public bool EnableBottleneckTelemetry { get; set; } = false;

    private static string SettingsPath => Path.Combine(Engine.AppDir, "settings.json");

    public void EnsureDefaults()
    {
        AutoBoostGames ??= new List<string>();
        CustomGameFolders ??= new List<string>();
        GameBoost ??= new GameBoostSettings();
        Hud ??= new HudOverlaySettings();
        PerGameProfiles ??= new Dictionary<string, PerGameProfileConfig>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(GithubUrl)) GithubUrl = DefaultGithubUrl;
        ConfigUpdateUrl ??= "";
        ThemeAccent = ThemeService.ResolvePalette(ThemeAccent).Id;
        if (GameBoost.StandbyPurgeThresholdMB < 512 || GameBoost.StandbyPurgeThresholdMB > 16384)
            GameBoost.StandbyPurgeThresholdMB = 2048;
        GameBoost.ProBalanceCpuThresholdPct = Math.Clamp(GameBoost.ProBalanceCpuThresholdPct, 5.0, 50.0);
        Hud.OpacityPercent = Math.Clamp(Hud.OpacityPercent, 40, 95);
        Hud.FontSize = Math.Clamp(Hud.FontSize, 10.0, 16.0);
    }

    public static Settings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new Settings();
            string raw = File.ReadAllText(SettingsPath, Encoding.UTF8);
            var s = JsonHelper.Read<Settings>(raw);
            if (s == null || s.V < 2) return new Settings();
            s.EnsureDefaults();
            if (s.V < 3)
            {
                s.MinimizeToTray = true;
                s.AutoRestoreOnGameExit = true;
            }
            if (s.V < 4)
            {
                s.EnableGlobalHotkeys = true;
                s.StartMinimizedOnStartup = true;
                s.GameBoost ??= new GameBoostSettings();
                s.V = 4;
            }
            return s;
        }
        catch { return new Settings(); }
    }

    public void Save()
    {
        V = 4;
        EnsureDefaults();
        try { JsonHelper.WriteFileAtomic(SettingsPath, JsonHelper.Write(this)); } catch { }
    }
}

public sealed class GithubReleaseInfo
{
    public string TagName { get; set; } = "";
    public string HtmlUrl { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsNewer { get; set; }
}

// ---- Elemento mostrato nelle liste ----
public sealed class Item : INotifyPropertyChanged
{
    private static readonly Brush RowAddedBrush = Freeze(new SolidColorBrush(Color.FromArgb(34, 91, 124, 250)));
    private static readonly Brush RowRestrainBrush = Freeze(new SolidColorBrush(Color.FromArgb(32, 52, 199, 130)));
    private static readonly Brush RowTransparentBrush = Freeze(new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)));
    private static readonly Brush LevelConsigliatoBrush = Freeze(new SolidColorBrush(Color.FromRgb(74, 222, 128)));
    private static readonly Brush LevelValutareBrush = Freeze(new SolidColorBrush(Color.FromRgb(251, 191, 36)));
    private static readonly Brush LevelCriticoBrush = Freeze(new SolidColorBrush(Color.FromRgb(248, 113, 113)));
    private static readonly Brush LevelCustomBrush = Freeze(new SolidColorBrush(Color.FromRgb(96, 165, 250)));
    private static readonly Brush LevelAltroBrush = Freeze(new SolidColorBrush(Color.FromRgb(148, 160, 184)));
    private static readonly Brush LevelConsigliatoBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(20, 41, 32)));
    private static readonly Brush LevelValutareBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(43, 34, 20)));
    private static readonly Brush LevelCriticoBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(45, 22, 27)));
    private static readonly Brush LevelCustomBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(22, 36, 54)));
    private static readonly Brush LevelAltroBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(30, 35, 46)));
    private static readonly Brush MarkCloseBrush = Freeze(new SolidColorBrush(Color.FromRgb(141, 165, 255)));
    private static readonly Brush MarkRestrainBrush = Freeze(new SolidColorBrush(Color.FromRgb(74, 222, 128)));

    private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise(params string[] names)
    {
        var h = PropertyChanged;
        if (h == null) return;
        foreach (var n in names) h(this, new PropertyChangedEventArgs(n));
    }

    public string Name { get; set; } = "";
    public string Display { get; set; } = "";
    public string Level { get; set; } = "altro";
    public string Group { get; set; } = "";
    public string Description { get; set; } = "";
    public string Publisher { get; set; } = "";
    public bool Locked { get; set; }
    public bool IsService { get; set; }
    public long Mem { get; set; }
    public double CpuPercent { get; set; }
    public int InstanceCount { get; set; } = 1;
    public string Detail { get; set; } = "";

    private bool _sel;
    public bool IsSelected
    {
        get => _sel;
        set { if (_sel == value) return; _sel = value; Raise(nameof(IsSelected)); }
    }

    private bool _added;
    public bool IsAdded
    {
        get => _added;
        set
        {
            if (_added == value) return;
            _added = value;
            Raise(nameof(IsAdded), nameof(ActionText), nameof(RowBrush), nameof(AddedMark), nameof(AddedMarkBrush));
        }
    }

    private ProcessActionMode _actionMode = ProcessActionMode.Close;
    public ProcessActionMode ActionMode
    {
        get => _actionMode;
        set
        {
            if (_actionMode == value) return;
            _actionMode = value;
            Raise(nameof(ActionMode), nameof(ActionModeLabel), nameof(ActionModeBrush), nameof(RowBrush), nameof(AddedMark), nameof(AddedMarkBrush), nameof(TooltipText));
        }
    }

    public double Dim => Locked ? 0.35 : 1.0;
    public Visibility CanAdd => Locked ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CanToggleMode => (!IsService && !Locked) ? Visibility.Visible : Visibility.Collapsed;
    public string ActionText => IsAdded ? "Rimuovi" : "Aggiungi";
    public string ActionModeLabel => ActionMode == ProcessActionMode.Restrain ? "Limita" : "Chiudi";
    public Brush ActionModeBrush => ActionMode == ProcessActionMode.Restrain ? MarkRestrainBrush : MarkCloseBrush;
    public string AddedMark => !IsAdded ? "" : (ActionMode == ProcessActionMode.Restrain ? "◐ limita" : "✓ chiudi");
    public Brush AddedMarkBrush => ActionMode == ProcessActionMode.Restrain ? MarkRestrainBrush : MarkCloseBrush;
    public string CpuText => IsService || Locked || CpuPercent < 0.05 ? "" : CpuPercent.ToString("0.0") + "%";

    public int Order => Level switch
    {
        "consigliato" => 0,
        "da valutare" => 1,
        "critico" => 2,
        "custom" => 3,
        _ => 4
    };

    public Brush RowBrush => !IsAdded ? RowTransparentBrush : (ActionMode == ProcessActionMode.Restrain ? RowRestrainBrush : RowAddedBrush);

    public Brush LevelBrush => Level switch
    {
        "consigliato" => LevelConsigliatoBrush,
        "da valutare" => LevelValutareBrush,
        "critico" => LevelCriticoBrush,
        "custom" => LevelCustomBrush,
        _ => LevelAltroBrush
    };

    public Brush LevelBgBrush => Level switch
    {
        "consigliato" => LevelConsigliatoBgBrush,
        "da valutare" => LevelValutareBgBrush,
        "critico" => LevelCriticoBgBrush,
        "custom" => LevelCustomBgBrush,
        _ => LevelAltroBgBrush
    };

    public string TooltipText
    {
        get
        {
            var sb = new StringBuilder();
            sb.Append(Display);
            if (!string.IsNullOrWhiteSpace(Name) && !Name.Equals(Display, StringComparison.OrdinalIgnoreCase))
                sb.Append(" (").Append(Name).Append(')');
            if (!string.IsNullOrWhiteSpace(Group))
                sb.Append("\nCategoria: ").Append(Group);
            if (!string.IsNullOrWhiteSpace(Description))
                sb.Append("\nNote: ").Append(Description);
            if (!string.IsNullOrWhiteSpace(Publisher))
                sb.Append("\nProduttore: ").Append(Publisher);
            if (!IsService)
                sb.Append("\nAzione Boost: ").Append(ActionMode == ProcessActionMode.Restrain ? "Limita (BelowNormal + core secondari)" : "Chiudi in sicurezza");
            if (!IsService && Mem > 0)
                sb.Append("\nMemoria privata: ").Append(Mem / 1048576).Append(" MB");
            if (!IsService && CpuPercent >= 0.05)
                sb.Append(" · CPU: ").Append(CpuPercent.ToString("0.0")).Append('%');
            if (Locked)
                sb.Append("\nStato: elemento protetto o non arrestabile");
            return sb.ToString();
        }
    }
}

public static class JsonHelper
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public static string Write<T>(T obj) => JsonSerializer.Serialize(obj, Options);

    public static T? Read<T>(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return default;
        return JsonSerializer.Deserialize<T>(text, Options);
    }

    public static void WriteFileAtomic(string path, string content)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content, Encoding.UTF8);
        if (File.Exists(path))
        {
            try { File.Replace(tmp, path, null); return; }
            catch { File.Delete(path); }
        }
        File.Move(tmp, path);
    }
}
