using System.Runtime.InteropServices;

namespace HypeBoost;

public enum HudPosition
{
    TopLeft,
    TopCenter,
    TopRight,
    BottomLeft,
    BottomRight
}

public sealed class HudOverlaySettings
{
    public bool Enabled { get; set; } = false;
    public HudPosition Position { get; set; } = HudPosition.TopLeft;
    public int OpacityPercent { get; set; } = 85;
    public double FontSize { get; set; } = 12.0;
    public bool IsVerticalLayout { get; set; } = false;
    public bool ShowFps { get; set; } = true;
    public bool ShowOnePercentLow { get; set; } = true;
    public bool ShowFrametime { get; set; } = true;
    public bool ShowStutter { get; set; } = true;
    public bool ShowRam { get; set; } = true;
    public bool ShowTimer { get; set; } = false;
    public bool ShowBottleneck { get; set; } = false;
    public bool ShowRyzenTuner { get; set; } = true;
    public bool ShowStatus { get; set; } = true;
}

public sealed class HudTelemetrySnapshot
{
    public string StatusText { get; init; } = "STANDBY";
    public string StatusColorHex { get; init; } = "#37D6E8";
    public string FpsText { get; init; } = "Idle";
    public string FpsColorHex { get; init; } = "#8F86AC";
    public string OnePctLowText { get; init; } = "-";
    public string FrametimeText { get; init; } = "-";
    public string StutterText { get; init; } = "0 hitch";
    public string StutterColorHex { get; init; } = "#3DDC97";
    public string RamText { get; init; } = "-- MB";
    public string TimerText { get; init; } = "15.6 ms";
    public string BottleneckText { get; init; } = "OFF";
    public string BottleneckColorHex { get; init; } = "#94A0B8";
    public string RyzenTunerText { get; init; } = "";
    public string RyzenTunerColorHex { get; init; } = "#E87635";
}

// ---- Opt-In Live Bottleneck Detector & RyzenTuner IPC Bridge (Option 3) ----
public enum BottleneckCategory
{
    Disabled = 0,
    Idle = 1,
    GpuBound = 2,
    CpuOrRamBound = 3,
    Balanced = 4
}

public sealed class BottleneckLiveSnapshot
{
    public bool IsEnabled { get; init; }
    public bool IsSensorAvailable { get; init; }
    public double Gpu3dUtilizationPct { get; init; }
    public double CpuUtilizationPct { get; init; }
    public BottleneckCategory Category { get; init; } = BottleneckCategory.Disabled;
    public string BadgeText { get; init; } = "OFF";
    public string BadgeColorHex { get; init; } = "#68738A";
    public string HudCompactText { get; init; } = "OFF";
    public string SummaryLine { get; init; } = "Bottleneck Detector Live disattivato.";
    public string Advice { get; init; } = "";
}

public sealed class BridgeCommandRequest
{
    public int ProtocolVersion { get; set; } = 1;
    public string Action { get; set; } = "";
    public string GameName { get; set; } = "";
    public bool EnableCpuProfile { get; set; } = true;
    public bool EnableGpuProfile { get; set; } = true;
    public string SourceApp { get; set; } = "HypeBoost";
    public string SourceVersion { get; set; } = Engine.CurrentVersion;
}

public sealed class BridgeCommandResponse
{
    public bool Success { get; set; }
    public bool Reachable { get; set; }
    public string ServerApp { get; set; } = "";
    public string ServerVersion { get; set; } = "";
    public string Message { get; set; } = "";
    public bool CpuProfileApplied { get; set; }
    public bool GpuProfileApplied { get; set; }
}

// ---- Benchmark A/B In-Game ----
public sealed class InGameAbSession
{
    public string Slot { get; set; } = "A";
    public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
    public string GameProcessName { get; set; } = "";
    public string ProfileSummary { get; set; } = "";
    public int DurationSeconds { get; set; }
    public int SampleCount { get; set; }
    public double AverageFps { get; set; }
    public double OnePercentLowFps { get; set; }
    public double ZeroPointOnePercentLowFps { get; set; }
    public double P99FrametimeMs { get; set; }
    public double StutterPercent { get; set; }
    public long AvgAvailableRamMB { get; set; }
    public double AvgTimerResolutionMs { get; set; }
}

public sealed class InGameAbStorage
{
    public InGameAbSession? SessionA { get; set; }
    public InGameAbSession? SessionB { get; set; }
}

public sealed class InGameAbCompareReport
{
    public bool HasSessionA { get; init; }
    public bool HasSessionB { get; init; }
    public string VerdictBadge { get; init; } = "IN ATTESA";
    public string VerdictColorHex { get; init; } = "#8F86AC";
    public string Headline { get; init; } = "Registra Sessione A (senza boost), attiva HypeBoost e registra Sessione B (con boost).";
    public string SessionASummary { get; init; } = "Sessione A: non ancora registrata.";
    public string SessionBSummary { get; init; } = "Sessione B: non ancora registrata.";
    public string DeltaSummaryLine { get; init; } = "";
    public double AvgFpsDeltaPct { get; init; }
    public double OnePctLowDeltaPct { get; init; }
    public double ZeroPointOneLowDeltaPct { get; init; }
    public double P99FrametimeDeltaMs { get; init; }
    public double StutterDeltaPct { get; init; }
    public string MarkdownReport { get; init; } = "";
}

// ---- Hardware / Bottleneck Audit ----
public enum AuditSeverity
{
    Ok,
    Info,
    Warning,
    Critical
}

public sealed class BottleneckAuditItem
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string StatusValue { get; init; } = "";
    public string ImpactBadge { get; init; } = "";
    public string Explanation { get; init; } = "";
    public string Recommendation { get; init; } = "";
    public AuditSeverity Severity { get; init; } = AuditSeverity.Ok;
    public string SeverityColorHex => Severity switch
    {
        AuditSeverity.Critical => "#FF4D5E",
        AuditSeverity.Warning => "#FFB020",
        AuditSeverity.Info => "#37D6E8",
        _ => "#3DDC97"
    };
    public string SeverityBadge => Severity switch
    {
        AuditSeverity.Critical => "CRITICO",
        AuditSeverity.Warning => "OTTIMIZZABILE",
        AuditSeverity.Info => "INFO",
        _ => "OTTIMALE"
    };
}

// ---- Hardware Topology, GPU Upscaler Advisor & Game Config Optimizer ----
public enum GameAffinityMode
{
    Default = 0,
    PerformanceCoresOnly = 1,
    PrimaryCcdOnly = 2
}

public sealed class PerGameProfileConfig
{
    public GameAffinityMode AffinityMode { get; set; } = GameAffinityMode.Default;
    public string LastAbVerdict { get; set; } = "";
    public double LastAbAvgFps { get; set; }
    public double LastAbOnePctLow { get; set; }
    public DateTime? LastAbUpdatedUtc { get; set; }
}

public sealed class ShaderCacheFolderInfo
{
    public string Id { get; init; } = "";
    public string Vendor { get; init; } = "";
    public string Label { get; init; } = "";
    public string FolderPath { get; init; } = "";
    public bool Exists { get; init; }
    public long SizeBytes { get; init; }
    public int FileCount { get; init; }
    public bool CanClean { get; init; } = true;
    public string SizeDisplay => SizeBytes >= 1073741824L
        ? $"{SizeBytes / 1073741824.0:0.00} GB ({FileCount} file)"
        : $"{SizeBytes / 1048576.0:0.0} MB ({FileCount} file)";
}

public sealed class UpscalerDllInfo
{
    public string Technology { get; init; } = "";
    public string FileName { get; init; } = "";
    public string FullPath { get; init; } = "";
    public string Version { get; init; } = "N/D";
    public bool IsOutdated { get; init; }
    public bool HasBackup { get; init; }
    public bool AntiCheatBlocked { get; init; }
    public string Advice { get; init; } = "";
    public string StatusBadge => AntiCheatBlocked ? "SOLO LETTURA (AC)" : (IsOutdated ? "AGGIORNABILE" : "RECENTE");
    public string StatusColorHex => AntiCheatBlocked ? "#FFB020" : (IsOutdated ? "#FF3D6E" : "#3DDC97");
    public bool CanSwap => !AntiCheatBlocked;
}

public sealed class DpcDriverStat
{
    public string DriverName { get; init; } = "";
    public int HitCount { get; init; }
    public int MaxDpcUs { get; init; }
    public double AvgDpcUs { get; init; }
    public string Summary => $"{DriverName}: picco {MaxDpcUs} µs (media {AvgDpcUs:F0} µs · {HitCount}x)";
    public string SeverityColorHex => MaxDpcUs >= 1500 ? "#FF4D5E" : (MaxDpcUs >= 600 ? "#FFB020" : "#37D6E8");
}

public sealed record CpuTopologyInfo(
    int PhysicalCores,
    int PerformanceCores,
    int EfficiencyCores,
    int LogicalProcessors,
    bool IsHybrid,
    ulong PerformanceCoreMask = 0);

public sealed class GpuHardwareInfo
{
    public string Name { get; init; } = "GPU non rilevata";
    public string Vendor { get; init; } = "Sconosciuto";
    public string Architecture { get; init; } = "Generica";
    public ulong VramMB { get; init; }
    public string PciInstanceId { get; init; } = "";
    public bool IsDiscrete { get; init; }
}

public sealed class GpuUpscalerAdvice
{
    public string GpuName { get; init; } = "";
    public string Architecture { get; init; } = "";
    public ulong VramMB { get; init; }
    public bool HasNativeFp8 { get; init; }
    public string RecommendedUpscaler { get; init; } = "";
    public string LowLatencyTech { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Recommendation { get; init; } = "";
    public double RecommendedCodVramScale { get; init; } = 0.70;
    public string RecommendedCodVramRange { get; init; } = "0.65–0.75";
}

public sealed class GameConfigSettingItem
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string CurrentValue { get; init; } = "";
    public string RecommendedValue { get; init; } = "";
    public string Explanation { get; init; } = "";
    public bool IsOptimal { get; init; }
    public bool FoundInFile { get; init; }
    public string StatusBadge => !FoundInFile ? "NON PRESENTE" : (IsOptimal ? "OTTIMALE" : "DA OTTIMIZZARE");
    public string StatusColorHex => !FoundInFile ? "#8F86AC" : (IsOptimal ? "#3DDC97" : "#FFB020");
}

public sealed class GameConfigOptimizationPlan
{
    public string GameId { get; init; } = "";
    public string GameTitle { get; init; } = "";
    public bool Found { get; init; }
    public string ConfigFilePath { get; init; } = "";
    public string ConfigFileName { get; init; } = "";
    public string BackupFilePath { get; init; } = "";
    public bool HasBackup { get; init; }
    public bool NeedsOptimization { get; init; }
    public string HardwareSummary { get; init; } = "";
    public string MonitorCapAdvice { get; init; } = "";
    public string StatusText { get; init; } = "";
    public List<GameConfigSettingItem> Settings { get; init; } = new();
}

// ---- Stuttermeter (ETW Flight Recorder) ----
public enum StutterTriggerMode
{
    Hybrid,
    Dynamic,
    Static
}

public enum StutterTriggerType
{
    DxgiPresentStutter,
    KernelFrameStall,
    FramePacingJudder,
    DwmCompositorGlitch,
    AudioDropoutGlitch
}

public enum StutterRootCauseCategory
{
    PeriodicBackgroundProcess,
    DriverDpcIsrLatency,
    DxgiPresentDriverStall,
    HardwareSmiStall,
    ShaderOrPsoCompilation,
    VramPagingOrSpillover,
    DiskIoOrAssetStreaming,
    MemoryHardFaultOrGc,
    BackgroundCpuContention,
    DwmOrOverlayContention,
    AudioSubsystemGlitch,
    ThermalOrPowerThrottle,
    GameEngineOrUnclassified
}

public enum StutterEventKind : byte
{
    None = 0,
    DxgiPresent = 1,
    D3d9Present = 2,
    DxgKrnlPresent = 3,
    DxgKrnlMmioFlip = 4,
    DxgiPresentSubmitLatency = 5,
    D3d12PsoCreate = 6,
    DxgKrnlPagingOrSync = 7,
    DwmGlitch = 8,
    DwmGlitchDeduplicated = 9,
    AudioGlitch = 10,
    DiskIo = 11,
    HardPageFault = 12,
    KernelDpcIsr = 13,
    HardwareSmiStall = 14,
    TelemetryContext = 15,
    ThreadPreemption = 16,
    BackgroundCpuBurst = 17
}

[StructLayout(LayoutKind.Explicit, Size = 64)]
public struct StutterRingSlot
{
    [FieldOffset(0)] public int Sequence;
    [FieldOffset(4)] public uint Pid;
    [FieldOffset(8)] public long QpcTick;
    [FieldOffset(16)] public long DurationOrDeltaQpc;
    [FieldOffset(24)] public ulong AuxId;
    [FieldOffset(32)] public uint ThreadId;
    [FieldOffset(36)] public ushort EventId;
    [FieldOffset(38)] public byte Kind;
    [FieldOffset(39)] public byte Flags;
    [FieldOffset(40)] public int Value1;
    [FieldOffset(44)] public int Value2;
    [FieldOffset(48)] public long Payload1;
    [FieldOffset(56)] public long Payload2;
}

public sealed class StuttermeterPolicy
{
    public StutterTriggerMode TriggerMode { get; set; } = StutterTriggerMode.Hybrid;
    public double MinSpikeMs { get; set; } = 22.0;
    public double SpikeMultiplier { get; set; } = 2.10;
    public double MinDeltaAboveMedianMs { get; set; } = 10.0;
    public int PreWindowMs { get; set; } = 250;
    public int PostWindowMs { get; set; } = 30;
    public int CooldownMs { get; set; } = 600;
    public int MaxIncidents { get; set; } = 100;
    public int DpcThresholdUs { get; set; } = 250;
    public int BackgroundBurstMinUs { get; set; } = 300;
    public int FlushIntervalMs { get; set; } = 100;
    public int ClockResyncIntervalMs { get; set; } = 3000;
    public int DwmDedupWindowMs { get; set; } = 50;
}

public sealed class StutterTelemetryContext
{
    public double CpuAvgLoadPct { get; init; }
    public double HottestCoreLoadPct { get; init; }
    public double CpuTempC { get; init; }
    public double CpuThermalLimitC { get; init; } = 90.0;
    public int GpuLoadPct { get; init; }
    public int GpuClockMHz { get; init; }
    public int GpuTargetMaxClockMHz { get; init; }
    public double GpuHotspotTempC { get; init; }
    public double GpuHotspotLimitC { get; init; } = 98.0;
    public int VramSpilloverMB { get; init; }
    public double VramUsagePercent { get; init; }
    public bool HasVramSpilloverWarning { get; init; }
    public string TopBackgroundProcessName { get; init; } = "";
    public double TopBackgroundProcessCpuPct { get; init; }
}

public sealed class StutterCauseScore
{
    public StutterRootCauseCategory Category { get; init; }
    public string Title { get; init; } = "";
    public string ShortTag { get; init; } = "";
    public double Confidence { get; init; }
    public int ConfidencePercent { get; init; }
    public string EvidenceSummary { get; init; } = "";
    public string ActionableFixHint { get; init; } = "";
    public string ColorHex { get; init; } = "#FFB020";
}

public sealed class StutterWindowMetrics
{
    public int TotalEventsInWindow { get; init; }
    public int PresentEvents { get; init; }
    public int MmioFlipEvents { get; init; }
    public double MaxDxgiSubmitLatencyMs { get; init; }
    public int D3d12PsoEvents { get; init; }
    public double MaxD3d12PsoMs { get; init; }
    public int DxgKrnlPagingEvents { get; init; }
    public int DwmGlitchEvents { get; init; }
    public int DwmGlitchDeduplicatedEvents { get; init; }
    public int AudioGlitchEvents { get; init; }
    public int DiskIoEvents { get; init; }
    public int HardPageFaultEvents { get; init; }
    public int KernelDpcIsrEvents { get; init; }
    public int MaxDpcIsrUs { get; init; }
    public string TopDpcDriverName { get; init; } = "";
    public int HardwareSmiStallEvents { get; init; }
    public double MaxHardwareSmiMs { get; init; }
    public int ThreadPreemptionEvents { get; init; }
    public string PreemptingProcessName { get; init; } = "";
    public int BackgroundBurstEvents { get; init; }
    public double TopBackgroundBurstMs { get; init; }
    public string TopWindowBackgroundProcessName { get; init; } = "";
    public int RecurringHitchMatches { get; init; }
    public bool IsPeriodicCadence { get; init; }
    public double DetectedPeriodMs { get; init; }
    public int VramSpilloverMB { get; init; }
    public double CpuAvgLoadPct { get; init; }
    public double HottestCoreLoadPct { get; init; }
    public int GpuLoadPct { get; init; }
    public int GpuClockDropMHz { get; init; }
    public double CpuTempC { get; init; }
    public double GpuHotspotTempC { get; init; }
    public string TopBackgroundProcess { get; init; } = "";
    public double TopBackgroundCpuPct { get; init; }
}

public sealed class StutterIncidentReport
{
    public string IncidentId { get; init; } = "";
    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;
    public string LocalTimeDisplay => TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff");
    public string ProcessName { get; init; } = "";
    public uint ProcessId { get; init; }
    public StutterTriggerType TriggerType { get; init; }
    public string TriggerBadge { get; init; } = "";
    public string SeverityColorHex { get; init; } = "#FFB020";
    public double SpikeDurationMs { get; init; }
    public double BaselineFrametimeMs { get; init; }
    public double MonitorRefreshHz { get; init; } = 60.0;
    public double VBlankIntervalMs { get; init; } = 16.67;
    public int WindowPreMs { get; init; } = 250;
    public int WindowPostMs { get; init; } = 30;
    public StutterCauseScore PrimaryCause { get; init; } = new();
    public List<StutterCauseScore> RankedCauses { get; init; } = new();
    public string OffendingSubsystem { get; init; } = "";
    public StutterWindowMetrics WindowMetrics { get; init; } = new();
    public string TimelinePreview { get; init; } = "";
    public string SummaryLine =>
        $"{LocalTimeDisplay} • {ProcessName} ({MonitorRefreshHz:F0}Hz) • {SpikeDurationMs:F1} ms (base {BaselineFrametimeMs:F1} ms) • {PrimaryCause.Title} ({PrimaryCause.ConfidencePercent}%)";

    /// <summary>
    /// Extracts the actionable background process culprit name (if any) so HypeBoost can offer 1-click Restrain/Close.
    /// </summary>
    public string SuggestedCulpritProcess
    {
        get
        {
            string[] candidates =
            {
                WindowMetrics.TopWindowBackgroundProcessName,
                WindowMetrics.PreemptingProcessName,
                WindowMetrics.TopBackgroundProcess
            };
            foreach (var raw in candidates)
            {
                string norm = Engine.Norm(raw);
                if (norm.Length == 0) continue;
                if (norm.Equals(Engine.Norm(ProcessName), StringComparison.OrdinalIgnoreCase)) continue;
                if (GameBoostProService.ImmutableProtectedProcesses.Contains(norm)) continue;
                if (norm is "wmiprvse" or "searchindexer" or "conhost" or "runtimebroker" or "taskhostw" or "dllhost" or "tiworker") continue;
                return norm;
            }
            return "";
        }
    }

    public bool HasActionableCulprit => !string.IsNullOrEmpty(SuggestedCulpritProcess);
    public string CulpritRestrainLabel => HasActionableCulprit ? $"Limita {SuggestedCulpritProcess}" : "";
    public string CulpritCloseLabel => HasActionableCulprit ? $"Chiudi {SuggestedCulpritProcess}" : "";
}

public sealed class StutterSessionStats
{
    public bool IsArmed { get; init; }
    public bool IsAuxEtwLive { get; init; }
    public bool IsKernelEtwLive { get; init; }
    public string EtwStatus { get; init; } = "Disattivato";
    public string ActiveGameName { get; init; } = "-";
    public double MonitorRefreshHz { get; init; } = 60.0;
    public double VBlankIntervalMs { get; init; } = 16.67;
    public double ClockSyncAgeMs { get; init; }
    public int TotalHitches { get; init; }
    public int SevereHitches { get; init; }
    public double StuttersPerMinute { get; init; }
    public double WorstSpikeMs { get; init; }
    public double LastSpikeMs { get; init; }
    public string LastCauseShort { get; init; } = "Fluido";
    public string LastCauseColorHex { get; init; } = "#3DDC97";
    public string DominantCauseSummary { get; init; } = "Nessuno stutter rilevato in questa sessione.";
    public int RingBufferCapacity { get; init; } = 262144;
    public int RingSlotSizeBytes { get; init; } = 64;
    public long RingBufferEventsCaptured { get; init; }
    public string HudCompactText { get; init; } = "0 hitch";
    public string HudColorHex { get; init; } = "#3DDC97";
}

public sealed class StutterExportDocument
{
    public string AppVersion { get; init; } = Engine.CurrentVersion;
    public DateTime ExportedAtUtc { get; init; } = DateTime.UtcNow;
    public string CpuModel { get; init; } = "";
    public string GpuModel { get; init; } = "";
    public StutterSessionStats SessionStats { get; init; } = new();
    public List<StutterIncidentReport> Incidents { get; init; } = new();
}
