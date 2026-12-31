using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace HypeBoost;

public interface IOsRegistryStore
{
    (RegistryBackupPresence Presence, object? Value) ReadValue(string hive, string subKey, string valueName);
    void WriteValue(string hive, string subKey, string valueName, object value, RegistryValueKind kind);
    void DeleteValue(string hive, string subKey, string valueName);
}

public sealed class WindowsOsRegistryStore : IOsRegistryStore
{
    private static RegistryKey ResolveRoot(string hive) =>
        hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase) ? Registry.CurrentUser : Registry.LocalMachine;

    public (RegistryBackupPresence Presence, object? Value) ReadValue(string hive, string subKey, string valueName)
    {
        try
        {
            using var k = ResolveRoot(hive).OpenSubKey(subKey, false);
            if (k == null) return (RegistryBackupPresence.Absent, null);
            object? val = k.GetValue(valueName);
            return val != null
                ? (RegistryBackupPresence.Present, val)
                : (RegistryBackupPresence.Absent, null);
        }
        catch { return (RegistryBackupPresence.Unknown, null); }
    }

    public void WriteValue(string hive, string subKey, string valueName, object value, RegistryValueKind kind)
    {
        var root = ResolveRoot(hive);
        using var existing = root.OpenSubKey(subKey, writable: true);
        if (existing != null)
        {
            existing.SetValue(valueName, value, kind);
            return;
        }
        using var created = root.CreateSubKey(subKey, writable: true);
        created.SetValue(valueName, value, kind);
    }

    public void DeleteValue(string hive, string subKey, string valueName)
    {
        using var k = ResolveRoot(hive).OpenSubKey(subKey, true);
        k?.DeleteValue(valueName, throwOnMissingValue: false);
    }
}

/// <summary>
/// 100% Anti-Cheat Safe Game-Boost Pro Engine (zero kernel drivers, zero DLL injection):
/// - 0.5 ms High-Precision Timer Resolution via ntdll NtSetTimerResolution (only while engaged, restored on exit).
/// - ISLC-style Standby List RAM Purge with 60s auto-cooldown and manual 1-click trigger.
/// - Background App Restraint (BelowNormal priority + secondary CPU cores) for curated background apps
///   AND any user-marked "Limita" processes, with PID-reuse guard on restore.
/// - Reversible Windows OS Gaming Audit &amp; 1-click fixes (MMCSS, Game Mode, MPO, HAGS, Power Plan).
/// </summary>
public sealed class GameBoostProService : IDisposable
{
    private const int SystemMemoryListInformation = 80;
    private const int MemoryPurgeStandbyList = 4;
    private const uint TokenAdjustPrivileges = 0x0020;
    private const uint TokenQuery = 0x0008;
    private const uint SePrivilegeEnabled = 0x00000002;
    private const uint DesiredTimerResolution100Ns = 5000; // 0.5 ms
    private const int MinAutoPurgeCooldownSeconds = 60;

    private const string MmcssGamesKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
    private const string MmcssRootKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
    private const string GameBarKey = @"Software\Microsoft\GameBar";
    private const string GameConfigStoreKey = @"System\GameConfigStore";
    private const string GameDvrPolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR";
    private const string DwmKey = @"SOFTWARE\Microsoft\Windows\Dwm";
    private const string GraphicsDriversKey = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
    private const string MouseKey = @"Control Panel\Mouse";

    private readonly object _sync = new();
    private readonly string _backupFilePath;
    private bool _isEngaged;
    private string _activeGameName = "Standby";
    private bool _timerBoostActive;
    private uint _requestedTimer100Ns;
    private int _standbyPurgeCount;
    private long _lastPurgeFreedMB;
    private string _lastPurgeSummary = "Nessuna pulizia eseguita";
    private DateTime _lastAutoPurgeUtc = DateTime.MinValue;
    private bool _disposed;

    private sealed record RestrainedProcessSnapshot(
        string ProcessName,
        ProcessPriorityClass OriginalPriority,
        nint OriginalAffinity,
        bool AffinityModified);

    private readonly Dictionary<int, RestrainedProcessSnapshot> _restrained = new();
    private readonly HashSet<int> _proBalancePids = new();
    private readonly Dictionary<int, (DateTime Utc, TimeSpan Cpu, int HighStreak, int LowStreak)> _proBalanceSamples = new();

    public IOsRegistryStore RegistryStore { get; set; } = new WindowsOsRegistryStore();
    public Func<GpuHardwareInfo> PrimaryGpuProvider { get; set; } = NativeHelper.DetectPrimaryGpu;
    public Func<int, int, int, bool> ApplyMouseLiveAction { get; set; } = NativeHelper.TryApplyMouseParamsLive;

    public static readonly IReadOnlySet<string> CuratedBackgroundApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi",
        "discord", "spotify", "steamwebhelper", "epicwebhelper", "battle.net", "onedrive",
        "slack", "teams", "ms-teams", "telegram", "whatsapp", "notion", "obsidian"
    };

    public static readonly IReadOnlySet<string> StreamingApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "obs64", "obs32", "streamlabs obs", "xsplit.core"
    };

    public static readonly IReadOnlySet<string> ImmutableProtectedProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "smss", "csrss", "wininit", "winlogon", "services",
        "lsass", "svchost", "dwm", "explorer", "audiodg", "fontdrvhost", "sihost", "ctfmon",
        "hypeboost", "ryzentuner", "ryzentuner.smuhost",
        "easyanticheat", "easyanticheat_eos", "beservice", "vgc", "vgtray", "randgrid", "pnkbstra", "pnkbstrb"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryTimerResolution(out uint minimumResolution, out uint maximumResolution, out uint currentResolution);

    [DllImport("ntdll.dll")]
    private static extern int NtSetTimerResolution(uint desiredResolution, [MarshalAs(UnmanagedType.U1)] bool setResolution, out uint currentResolution);

    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(int systemInformationClass, ref int systemInformation, int systemInformationLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr tokenHandle,
        [MarshalAs(UnmanagedType.U1)] bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState,
        uint bufferLength,
        IntPtr previousState,
        IntPtr returnLength);

    public GameBoostProService(string appDir)
    {
        _backupFilePath = Path.Combine(appDir, "os_gaming_backup.json");
    }

    public bool IsEngaged { get { lock (_sync) return _isEngaged; } }

    /// <summary>
    /// Computes an affinity mask reserving the last 2 logical/SMT pairs (tail 25% of threads) for background apps.
    /// Returns 0 when pinning is unsafe/inapplicable (e.g. &lt; 4 logical threads or &gt; 64 threads).
    /// </summary>
    public static ulong BuildBackgroundCoreMask(int logicalProcessors)
    {
        if (logicalProcessors < 4 || logicalProcessors > 64) return 0;
        int tailCount = logicalProcessors >= 12 ? 4 : 2;
        ulong mask = 0;
        for (int i = logicalProcessors - tailCount; i < logicalProcessors; i++)
            mask |= 1UL << i;
        return mask;
    }

    public static bool IsEligibleForBackgroundRestraint(
        string processName,
        string? activeGameProcessName,
        bool excludeStreamingApps,
        IReadOnlySet<string>? explicitTargets = null,
        IReadOnlySet<string>? extraProtected = null)
    {
        string norm = Engine.Norm(processName);
        if (norm.Length == 0) return false;
        if (ImmutableProtectedProcesses.Contains(norm)) return false;
        if (extraProtected != null && extraProtected.Contains(norm)) return false;
        if (!string.IsNullOrWhiteSpace(activeGameProcessName) &&
            norm.Equals(Engine.Norm(activeGameProcessName), StringComparison.OrdinalIgnoreCase))
            return false;

        if (explicitTargets != null && explicitTargets.Contains(norm)) return true;
        if (CuratedBackgroundApps.Contains(norm)) return true;
        if (!excludeStreamingApps && StreamingApps.Contains(norm)) return true;
        return false;
    }

    public static double QueryCurrentTimerResolutionMs()
    {
        try
        {
            if (NtQueryTimerResolution(out _, out _, out uint cur) == 0 && cur > 0)
                return Math.Round(cur / 10000.0, 2);
        }
        catch { }
        return 15.6;
    }

    public GameBoostLiveSnapshot Engage(
        string sessionName,
        string? activeGameProcessName,
        GameBoostSettings settings,
        IReadOnlySet<string>? explicitRestrainTargets,
        IReadOnlySet<string>? extraProtected,
        Action<string, string>? log = null)
    {
        lock (_sync)
        {
            if (_disposed) return BuildSnapshotLocked();
            _isEngaged = true;
            _activeGameName = string.IsNullOrWhiteSpace(sessionName) ? "Gaming Session" : sessionName;

            if (settings.EnableTimerResolutionBoost && !_timerBoostActive)
            {
                if (TryEngageTimerResolutionLocked())
                    log?.Invoke("ok", "Timer Resolution OS impostata a " + QueryCurrentTimerResolutionMs().ToString("0.00") + " ms.");
            }

            if (settings.EnableBackgroundRestraint || (explicitRestrainTargets != null && explicitRestrainTargets.Count > 0))
            {
                int count = ApplyBackgroundRestraintLocked(
                    activeGameProcessName,
                    settings.ExcludeStreamingApps,
                    settings.EnableBackgroundRestraint,
                    explicitRestrainTargets,
                    extraProtected);
                if (count > 0)
                    log?.Invoke("ok", $"Limitati {count} processi in background (BelowNormal + core secondari).");
            }

            if (settings.EnableStandbyRamPurge)
            {
                int safeThreshold = Math.Clamp(settings.StandbyPurgeThresholdMB, 512, 16384);
                var (ok, _, msg) = PurgeStandbyMemoryLocked(force: false, safeThreshold);
                if (ok) log?.Invoke("ok", msg);
            }

            return BuildSnapshotLocked();
        }
    }

    public GameBoostLiveSnapshot TickWhileEngaged(
        string? activeGameProcessName,
        GameBoostSettings settings,
        IReadOnlySet<string>? explicitRestrainTargets,
        IReadOnlySet<string>? extraProtected)
    {
        lock (_sync)
        {
            if (_disposed || !_isEngaged) return BuildSnapshotLocked();
            if (settings.EnableBackgroundRestraint || (explicitRestrainTargets != null && explicitRestrainTargets.Count > 0))
            {
                ApplyBackgroundRestraintLocked(
                    activeGameProcessName,
                    settings.ExcludeStreamingApps,
                    settings.EnableBackgroundRestraint,
                    explicitRestrainTargets,
                    extraProtected);
            }
            if (settings.EnableStandbyRamPurge)
            {
                int safeThreshold = Math.Clamp(settings.StandbyPurgeThresholdMB, 512, 16384);
                PurgeStandbyMemoryLocked(force: false, safeThreshold);
            }
            if (settings.EnableDynamicProBalance)
            {
                RunDynamicProBalanceTickLocked(activeGameProcessName, settings, extraProtected);
            }
            return BuildSnapshotLocked();
        }
    }

    public static bool ShouldProBalanceTrigger(double cpuPct, double thresholdPct, int consecutiveHighTicks) =>
        cpuPct >= Math.Clamp(thresholdPct, 5.0, 50.0) && consecutiveHighTicks >= 2;

    public static bool TryApplyGameAffinity(string? gameProcessName, GameAffinityMode mode, Action<string, string>? log = null)
    {
        if (mode == GameAffinityMode.Default || string.IsNullOrWhiteSpace(gameProcessName)) return false;
        string norm = Engine.Norm(gameProcessName);
        if (norm.Length == 0) return false;

        var topo = NativeHelper.GetCpuTopology();
        ulong mask = NativeHelper.BuildGameAffinityMask(mode, topo, NativeHelper.IsDualCcdX3dCpu());
        if (mask == 0) return false;

        Process[] procs = Array.Empty<Process>();
        bool anyApplied = false;
        try
        {
            procs = Process.GetProcessesByName(norm);
            foreach (var p in procs)
            {
                try
                {
                    p.ProcessorAffinity = (nint)mask;
                    anyApplied = true;
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }

        if (anyApplied)
        {
            string label = mode == GameAffinityMode.PerformanceCoresOnly ? "Solo P-Core" : "Solo CCD primario (3D V-Cache)";
            log?.Invoke("ok", $"Affinita' CPU '{label}' applicata a {norm} (mask 0x{mask:X}).");
        }
        return anyApplied;
    }

    private void RunDynamicProBalanceTickLocked(string? activeGameProcessName, GameBoostSettings settings, IReadOnlySet<string>? extraProtected)
    {
        int cores = Math.Max(1, Environment.ProcessorCount);
        double threshold = Math.Clamp(settings.ProBalanceCpuThresholdPct, 5.0, 50.0);
        ulong bgMask = BuildBackgroundCoreMask(cores);
        DateTime now = DateTime.UtcNow;
        var seen = new HashSet<int>();
        Process[] procs = Array.Empty<Process>();
        try { procs = Process.GetProcesses(); } catch { return; }

        try
        {
            foreach (var p in procs)
            {
                try
                {
                    int pid = p.Id;
                    seen.Add(pid);
                    string norm = Engine.Norm(p.ProcessName);
                    if (norm.Length == 0 || ImmutableProtectedProcesses.Contains(norm)) continue;
                    if (extraProtected != null && extraProtected.Contains(norm)) continue;
                    if (!string.IsNullOrWhiteSpace(activeGameProcessName) &&
                        norm.Equals(Engine.Norm(activeGameProcessName), StringComparison.OrdinalIgnoreCase)) continue;
                    if (settings.ExcludeStreamingApps && StreamingApps.Contains(norm)) continue;

                    TimeSpan cpu = p.TotalProcessorTime;
                    if (_proBalanceSamples.TryGetValue(pid, out var prev))
                    {
                        double elapsedMs = (now - prev.Utc).TotalMilliseconds;
                        if (elapsedMs >= 500)
                        {
                            double cpuPct = (cpu - prev.Cpu).TotalMilliseconds / (elapsedMs * cores) * 100.0;
                            int highStreak = cpuPct >= threshold ? prev.HighStreak + 1 : 0;
                            int lowStreak = cpuPct < 3.0 ? prev.LowStreak + 1 : 0;
                            _proBalanceSamples[pid] = (now, cpu, highStreak, lowStreak);

                            if (!_restrained.ContainsKey(pid) && ShouldProBalanceTrigger(cpuPct, threshold, highStreak))
                            {
                                var origPrio = p.PriorityClass;
                                nint origAff = p.ProcessorAffinity;
                                bool affChanged = false;
                                if (origPrio != ProcessPriorityClass.Idle && origPrio != ProcessPriorityClass.BelowNormal)
                                    p.PriorityClass = ProcessPriorityClass.BelowNormal;
                                if (bgMask != 0 && (ulong)origAff != bgMask)
                                {
                                    p.ProcessorAffinity = (nint)bgMask;
                                    affChanged = true;
                                }
                                _restrained[pid] = new RestrainedProcessSnapshot(p.ProcessName, origPrio, origAff, affChanged);
                                _proBalancePids.Add(pid);
                            }
                            else if (_proBalancePids.Contains(pid) && lowStreak >= 3)
                            {
                                RestoreSingleRestrainedPidLocked(pid);
                                _proBalancePids.Remove(pid);
                            }
                        }
                    }
                    else
                    {
                        _proBalanceSamples[pid] = (now, cpu, 0, 0);
                    }
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }

        foreach (int stale in _proBalanceSamples.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            _proBalanceSamples.Remove(stale);
            _proBalancePids.Remove(stale);
        }
    }

    private void RestoreSingleRestrainedPidLocked(int pid)
    {
        if (!_restrained.TryGetValue(pid, out var snap)) return;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.HasExited && p.ProcessName.Equals(snap.ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                try { p.PriorityClass = snap.OriginalPriority; } catch { }
                if (snap.AffinityModified && snap.OriginalAffinity != 0)
                {
                    try { p.ProcessorAffinity = snap.OriginalAffinity; } catch { }
                }
            }
        }
        catch { }
        _restrained.Remove(pid);
    }

    public GameBoostLiveSnapshot Disengage(Action<string, string>? log = null)
    {
        lock (_sync)
        {
            if (_timerBoostActive)
            {
                TryDisengageTimerResolutionLocked();
                log?.Invoke("ok", "Timer Resolution OS ripristinata al valore di default.");
            }
            int restored = RestoreAllBackgroundProcessesLocked();
            if (restored > 0)
                log?.Invoke("ok", $"Ripristinata priorita'/affinita' per {restored} processi in background.");

            _isEngaged = false;
            _activeGameName = "Standby";
            return BuildSnapshotLocked();
        }
    }

    public (bool Success, long FreedMB, string Message) PurgeStandbyMemoryNow()
    {
        lock (_sync)
        {
            return PurgeStandbyMemoryLocked(force: true, int.MaxValue);
        }
    }

    public GameBoostLiveSnapshot GetSnapshot()
    {
        lock (_sync) return BuildSnapshotLocked();
    }

    private bool TryEngageTimerResolutionLocked()
    {
        try
        {
            uint desired = DesiredTimerResolution100Ns;
            if (NtQueryTimerResolution(out _, out uint maxRes, out _) == 0 && maxRes > 0)
                desired = Math.Max(maxRes, DesiredTimerResolution100Ns);
            if (NtSetTimerResolution(desired, true, out _) == 0)
            {
                _requestedTimer100Ns = desired;
                _timerBoostActive = true;
                return true;
            }
        }
        catch { }
        return false;
    }

    private void TryDisengageTimerResolutionLocked()
    {
        if (!_timerBoostActive) return;
        try
        {
            NtSetTimerResolution(_requestedTimer100Ns > 0 ? _requestedTimer100Ns : DesiredTimerResolution100Ns, false, out _);
        }
        catch { }
        finally
        {
            _timerBoostActive = false;
            _requestedTimer100Ns = 0;
        }
    }

    private (bool Success, long FreedMB, string Message) PurgeStandbyMemoryLocked(bool force, int thresholdMB)
    {
        var (availBefore, totalMB) = NativeHelper.QueryPhysicalMemoryMB();
        if (!force)
        {
            if (availBefore <= 0 || availBefore >= thresholdMB)
                return (false, 0, "RAM disponibile sopra soglia.");
            if ((DateTime.UtcNow - _lastAutoPurgeUtc).TotalSeconds < MinAutoPurgeCooldownSeconds)
                return (false, 0, "Cooldown pulizia attivo (60s).");
        }

        if (!TryEnableProfileSingleProcessPrivilege())
        {
            _lastPurgeSummary = "Richiede privilegi Amministratore (SeProfileSingleProcessPrivilege).";
            return (false, 0, _lastPurgeSummary);
        }

        int cmd = MemoryPurgeStandbyList;
        int status = NtSetSystemInformation(SystemMemoryListInformation, ref cmd, sizeof(int));
        if (status != 0)
        {
            _lastPurgeSummary = $"NtSetSystemInformation status=0x{status:X8}";
            return (false, 0, _lastPurgeSummary);
        }

        var (availAfter, _) = NativeHelper.QueryPhysicalMemoryMB();
        long freed = Math.Max(0, availAfter - availBefore);
        _standbyPurgeCount++;
        _lastPurgeFreedMB = freed;
        _lastAutoPurgeUtc = DateTime.UtcNow;
        _lastPurgeSummary = freed > 0
            ? $"Standby RAM pulita alle {DateTime.Now:HH:mm:ss} (+{freed} MB • Disp. {availAfter}/{totalMB} MB)"
            : $"Standby RAM pulita alle {DateTime.Now:HH:mm:ss} (Disp. {availAfter}/{totalMB} MB)";
        return (true, freed, _lastPurgeSummary);
    }

    private static bool TryEnableProfileSingleProcessPrivilege()
    {
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out token) || token == IntPtr.Zero)
                return false;
            if (!LookupPrivilegeValueW(null, "SeProfileSingleProcessPrivilege", out LUID luid))
                return false;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                return false;
            return Marshal.GetLastWin32Error() == 0;
        }
        catch { return false; }
        finally { if (token != IntPtr.Zero) CloseHandle(token); }
    }

    private int ApplyBackgroundRestraintLocked(
        string? activeGameProcessName,
        bool excludeStreamingApps,
        bool includeCurated,
        IReadOnlySet<string>? explicitTargets,
        IReadOnlySet<string>? extraProtected)
    {
        ulong bgMask = BuildBackgroundCoreMask(Environment.ProcessorCount);
        int newlyRestrained = 0;
        Process[] procs = Array.Empty<Process>();
        try { procs = Process.GetProcesses(); } catch { return 0; }

        try
        {
            foreach (var p in procs)
            {
                try
                {
                    if (_restrained.ContainsKey(p.Id)) continue;
                    string norm = Engine.Norm(p.ProcessName);
                    bool isExplicit = explicitTargets != null && explicitTargets.Contains(norm);
                    bool eligible = isExplicit
                        ? !ImmutableProtectedProcesses.Contains(norm) &&
                          (extraProtected == null || !extraProtected.Contains(norm)) &&
                          (string.IsNullOrWhiteSpace(activeGameProcessName) || !norm.Equals(Engine.Norm(activeGameProcessName), StringComparison.OrdinalIgnoreCase))
                        : includeCurated && IsEligibleForBackgroundRestraint(p.ProcessName, activeGameProcessName, excludeStreamingApps, null, extraProtected);

                    if (!eligible) continue;

                    var origPrio = p.PriorityClass;
                    nint origAff = p.ProcessorAffinity;
                    bool affChanged = false;

                    if (origPrio != ProcessPriorityClass.Idle && origPrio != ProcessPriorityClass.BelowNormal)
                        p.PriorityClass = ProcessPriorityClass.BelowNormal;

                    if (bgMask != 0 && (ulong)origAff != bgMask)
                    {
                        p.ProcessorAffinity = (nint)bgMask;
                        affChanged = true;
                    }

                    _restrained[p.Id] = new RestrainedProcessSnapshot(p.ProcessName, origPrio, origAff, affChanged);
                    newlyRestrained++;
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }
        return newlyRestrained;
    }

    private int RestoreAllBackgroundProcessesLocked()
    {
        if (_restrained.Count == 0) return 0;
        int restored = 0;
        foreach (var kv in _restrained.ToList())
        {
            try
            {
                using var p = Process.GetProcessById(kv.Key);
                if (!p.HasExited && p.ProcessName.Equals(kv.Value.ProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    try { p.PriorityClass = kv.Value.OriginalPriority; } catch { }
                    if (kv.Value.AffinityModified && kv.Value.OriginalAffinity != 0)
                    {
                        try { p.ProcessorAffinity = kv.Value.OriginalAffinity; } catch { }
                    }
                    restored++;
                }
            }
            catch { }
        }
        _restrained.Clear();
        _proBalancePids.Clear();
        _proBalanceSamples.Clear();
        return restored;
    }

    private GameBoostLiveSnapshot BuildSnapshotLocked()
    {
        var (availMB, totalMB) = NativeHelper.QueryPhysicalMemoryMB();
        double timerMs = QueryCurrentTimerResolutionMs();
        var distinct = _restrained.Values.Select(v => v.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string restrainedSummary = _restrained.Count == 0
            ? "Nessun processo limitato"
            : $"{_restrained.Count} istanze ({string.Join(", ", distinct.Take(4))}{(distinct.Count > 4 ? "…" : "")})";

        string status = _isEngaged
            ? $"Boost attivo ({_activeGameName}) · Timer {timerMs:0.00} ms · {_restrained.Count} app limitate · RAM {availMB} MB"
            : $"Standby · Timer OS {timerMs:0.00} ms · RAM disp. {availMB}/{totalMB} MB";

        return new GameBoostLiveSnapshot
        {
            IsEngaged = _isEngaged,
            ActiveGameName = _activeGameName,
            CurrentTimerResolutionMs = timerMs,
            TimerBoostActive = _timerBoostActive,
            AvailableRamMB = availMB,
            TotalRamMB = totalMB,
            StandbyPurgeCount = _standbyPurgeCount,
            LastPurgeFreedMB = _lastPurgeFreedMB,
            LastPurgeSummary = _lastPurgeSummary,
            RestrainedProcessCount = _restrained.Count,
            ProBalanceRestrainedCount = _proBalancePids.Count,
            RestrainedProcessSummary = restrainedSummary,
            RyzenTunerDetected = NativeHelper.IsRyzenTunerRunning(),
            StatusBanner = status
        };
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // AUDIT WINDOWS GAMING 1-CLICK REVERSIBILE (BACKUP AUTOMATICO A 3 STATI)
    // ═══════════════════════════════════════════════════════════════════════════════

    public List<OsGamingAuditItem> AuditOsGamingSettings()
    {
        var items = new List<OsGamingAuditItem>();
        var backup = LoadBackupState();

        // 1. MMCSS Gaming
        int gpuPrio = ReadInt("HKLM", MmcssGamesKey, "GPU Priority", -1);
        int cpuPrio = ReadInt("HKLM", MmcssGamesKey, "Priority", -1);
        string cat = ReadString("HKLM", MmcssGamesKey, "Scheduling Category", "Medium");
        int resp = ReadInt("HKLM", MmcssRootKey, "SystemResponsiveness", 20);
        bool mmcssOk = gpuPrio >= 8 && cpuPrio >= 6 && cat.Equals("High", StringComparison.OrdinalIgnoreCase) && resp == 10;
        bool canRestoreMmcss = backup.HasMmcssBackup &&
                               backup.MmcssGpuPriorityState != RegistryBackupPresence.Unknown &&
                               backup.MmcssPriorityState != RegistryBackupPresence.Unknown &&
                               backup.MmcssSchedulingCategoryState != RegistryBackupPresence.Unknown &&
                               backup.MmcssSfioPriorityState != RegistryBackupPresence.Unknown &&
                               backup.SystemResponsivenessState != RegistryBackupPresence.Unknown;

        items.Add(new OsGamingAuditItem
        {
            Id = "MMCSS_GAMING",
            Title = "Priorita' Scheduler MMCSS Gaming",
            CurrentState = $"GPU={gpuPrio}, CPU={cpuPrio}, Cat={cat}, Resp={resp}%",
            RecommendedState = "GPU=8, CPU=6, Cat=High, Resp=10%",
            ImpactBadge = mmcssOk ? "OK" : "+1% Low",
            Explanation = "Dai priorita' ai thread di gioco riservando il 10% a audio/rete stabili (mai 0%).",
            IsOptimal = mmcssOk,
            CanApplyFix = !mmcssOk,
            CanRestoreDefault = canRestoreMmcss,
            FixActionKey = "FIX_MMCSS",
            RestoreActionKey = "RESTORE_MMCSS"
        });

        // 2. Game Mode
        int gm = ReadInt("HKCU", GameBarKey, "AutoGameModeEnabled", 1);
        bool gmOk = gm == 1;
        items.Add(new OsGamingAuditItem
        {
            Id = "WINDOWS_GAME_MODE",
            Title = "Windows Game Mode",
            CurrentState = gmOk ? "Attivo (1)" : "Disattivo (0)",
            RecommendedState = "Attivo (1)",
            ImpactBadge = gmOk ? "OK" : "Consigliato",
            Explanation = "Riduce attivita' in background / Windows Update e abilita il core parking su Ryzen X3D Dual-CCD.",
            IsOptimal = gmOk,
            CanApplyFix = !gmOk,
            CanRestoreDefault = backup.HasGameModeBackup && backup.GameModeState != RegistryBackupPresence.Unknown,
            FixActionKey = "FIX_GAMEMODE",
            RestoreActionKey = "RESTORE_GAMEMODE"
        });

        // 3. MPO Multi-Monitor
        var (mpoPres, mpoRaw) = RegistryStore.ReadValue("HKLM", DwmKey, "OverlayTestMode");
        int mpoVal = mpoPres == RegistryBackupPresence.Present && mpoRaw != null ? Convert.ToInt32(mpoRaw) : -1;
        bool mpoDisabled = mpoVal == 5;
        items.Add(new OsGamingAuditItem
        {
            Id = "MPO_MULTI_MONITOR",
            Title = "DWM Multi-Plane Overlay (MPO)",
            CurrentState = mpoDisabled ? "Disabilitato (OverlayTestMode=5)" : "Default Windows (Attivo)",
            RecommendedState = "Disabilitato se stutter/flicker multi-monitor",
            ImpactBadge = mpoDisabled ? "OK" : "Anti-Stutter",
            Explanation = "Riduce stutter in Alt-Tab e glitch su monitor multipli a Hz diversi o app Chromium (richiede riavvio).",
            IsOptimal = mpoDisabled,
            RequiresReboot = true,
            CanApplyFix = !mpoDisabled,
            CanRestoreDefault = backup.HasMpoBackup && backup.MpoState != RegistryBackupPresence.Unknown,
            FixActionKey = "FIX_MPO_OFF",
            RestoreActionKey = "RESTORE_MPO"
        });

        // 4. HAGS
        int hags = ReadInt("HKLM", GraphicsDriversKey, "HwSchMode", 1);
        bool hagsOk = hags == 2;
        items.Add(new OsGamingAuditItem
        {
            Id = "HAGS_GPU_SCHED",
            Title = "Pianificazione GPU Accelerata Hardware (HAGS)",
            CurrentState = hagsOk ? "Attivo (HwSchMode=2)" : "Disattivo (HwSchMode=1)",
            RecommendedState = "Attivo per DX12 / Frame Gen",
            ImpactBadge = hagsOk ? "ON" : "OFF",
            Explanation = "Necessario per Frame Generation e utile su DX12 moderno (richiede riavvio).",
            IsOptimal = hagsOk,
            RequiresReboot = true,
            CanApplyFix = !hagsOk,
            CanRestoreDefault = backup.HasHagsBackup && backup.HagsState != RegistryBackupPresence.Unknown,
            FixActionKey = "FIX_HAGS_ON",
            RestoreActionKey = "RESTORE_HAGS"
        });

        // 5. Power Plan (X3D-aware)
        bool isDualX3d = NativeHelper.IsDualCcdX3dCpu();
        var plans = NativeHelper.GetPowerPlans();
        var active = plans.FirstOrDefault(p => p.IsActive);
        string activeName = active?.Name ?? "N/D";
        bool planOk = isDualX3d
            ? (active?.SchemeGuid == NativeHelper.BalancedGuid || activeName.Contains("Bilanciato", StringComparison.OrdinalIgnoreCase) || activeName.Contains("Balanced", StringComparison.OrdinalIgnoreCase))
            : (active?.SchemeGuid == NativeHelper.HighPerformanceGuid || active?.SchemeGuid == NativeHelper.UltimatePerformanceGuid || activeName.Contains("Prestazioni", StringComparison.OrdinalIgnoreCase) || activeName.Contains("High", StringComparison.OrdinalIgnoreCase) || activeName.Contains("Ultimate", StringComparison.OrdinalIgnoreCase));

        items.Add(new OsGamingAuditItem
        {
            Id = "POWER_PLAN_GAMING",
            Title = isDualX3d ? "Piano Energetico (Bilanciato obbligatorio X3D Dual-CCD)" : "Piano Energetico Windows",
            CurrentState = activeName,
            RecommendedState = isDualX3d ? "Bilanciato / Balanced" : "Prestazioni Elevate / Eccellenti",
            ImpactBadge = planOk ? "OK" : (isDualX3d ? "X3D" : "+Reattivita'"),
            Explanation = isDualX3d
                ? "Il core parking 3D V-Cache sui Ryzen Dual-CCD funziona solo con piano Bilanciato."
                : "Riduce i ritardi di risveglio core nei picchi improvvisi dei giochi.",
            IsOptimal = planOk,
            CanApplyFix = !planOk,
            CanRestoreDefault = false,
            FixActionKey = isDualX3d ? "FIX_PLAN_BALANCED" : "FIX_PLAN_HIGHPERF"
        });

        // 6. NetworkThrottlingIndex (MMCSS)
        int netThrottle = ReadInt("HKLM", MmcssRootKey, "NetworkThrottlingIndex", 10);
        bool netThrottleOk = netThrottle == unchecked((int)0xFFFFFFFF);
        items.Add(new OsGamingAuditItem
        {
            Id = "NETWORK_THROTTLING",
            Title = "MMCSS Network Throttling Index",
            CurrentState = netThrottleOk ? "Disattivato (0xFFFFFFFF)" : $"Attivo (valore {netThrottle})",
            RecommendedState = "Disattivato (0xFFFFFFFF)",
            ImpactBadge = netThrottleOk ? "OK" : "-Jitter Rete",
            Explanation = "Rimuove il limite di 10 pacchetti/ms dello scheduler multimediale riducendo micro-jitter e varianza frametime nei giochi online.",
            IsOptimal = netThrottleOk,
            CanApplyFix = !netThrottleOk,
            CanRestoreDefault = backup.HasNetThrottleBackup && backup.NetThrottleState != RegistryBackupPresence.Unknown,
            FixActionKey = "FIX_NET_THROTTLE",
            RestoreActionKey = "RESTORE_NET_THROTTLE"
        });

        // 7. GameDVR / Cattura in background
        int dvrEnabled = ReadInt("HKCU", GameConfigStoreKey, "GameDVR_Enabled", 1);
        int appCapture = ReadInt("HKCU", GameDvrPolicyKey, "AppCaptureEnabled", 1);
        bool gameDvrOff = dvrEnabled == 0 && appCapture == 0;
        bool canRestoreDvr = backup.HasGameDvrBackup &&
                             backup.GameDvrEnabledState != RegistryBackupPresence.Unknown &&
                             backup.AppCaptureEnabledState != RegistryBackupPresence.Unknown;
        items.Add(new OsGamingAuditItem
        {
            Id = "GAME_DVR_OFF",
            Title = "GameDVR / Cattura Video in Background",
            CurrentState = gameDvrOff ? "Disattivato (0)" : $"Attivo (DVR={dvrEnabled}, Capture={appCapture})",
            RecommendedState = "Disattivato (0)",
            ImpactBadge = gameDvrOff ? "OK" : "+1% Low",
            Explanation = "Disattiva gli hook di registrazione continua di Windows Game Bar migliorando gli 1% Low senza toccare Windows Game Mode.",
            IsOptimal = gameDvrOff,
            CanApplyFix = !gameDvrOff,
            CanRestoreDefault = canRestoreDvr,
            FixActionKey = "FIX_GAMEDVR_OFF",
            RestoreActionKey = "RESTORE_GAMEDVR"
        });

        // 8. PCIe Link State Power Management (ASPM)
        Guid activeScheme = NativeHelper.GetActivePowerPlanGuid();
        if (activeScheme != Guid.Empty && NativeHelper.TryReadPcieAspmAcValue(activeScheme, out uint aspmVal))
        {
            bool aspmOff = aspmVal == 0;
            string aspmLabel = aspmVal switch
            {
                0 => "Disattivato (0)",
                1 => "Risparmio moderato (1)",
                2 => "Risparmio massimo (2)",
                _ => $"Valore {aspmVal}"
            };
            items.Add(new OsGamingAuditItem
            {
                Id = "PCIE_ASPM_OFF",
                Title = "Risparmio Energia Collegamento PCIe (ASPM)",
                CurrentState = aspmLabel,
                RecommendedState = "Disattivato (0) su PC Gaming",
                ImpactBadge = aspmOff ? "OK" : "-Latenza GPU",
                Explanation = "Evita che il bus PCIe della GPU entri in stati a basso consumo tra un frame e l'altro (utile su desktop; sui portatili riduce leggermente la batteria).",
                IsOptimal = aspmOff,
                CanApplyFix = !aspmOff,
                CanRestoreDefault = backup.HasPcieAspmBackup && backup.OrigPcieAspmAcValue.HasValue,
                FixActionKey = "FIX_PCIE_ASPM_OFF",
                RestoreActionKey = "RESTORE_PCIE_ASPM"
            });
        }

        // 9. GPU MSI Mode (Message Signaled-Based Interrupts — solo GPU primaria, mai controller storage)
        var gpu = PrimaryGpuProvider();
        if (!string.IsNullOrWhiteSpace(gpu.PciInstanceId))
        {
            string msiSubKey = BuildGpuMsiRegistryPath(gpu.PciInstanceId);
            var (msiPres, msiRaw) = RegistryStore.ReadValue("HKLM", msiSubKey, "MSISupported");
            int msiVal = msiPres == RegistryBackupPresence.Present && msiRaw != null ? Convert.ToInt32(msiRaw) : 0;
            bool msiOn = msiVal == 1;
            bool canRestoreMsi = backup.HasGpuMsiBackup &&
                                 !string.IsNullOrWhiteSpace(backup.GpuMsiDeviceInstanceId) &&
                                 backup.GpuMsiState != RegistryBackupPresence.Unknown;

            items.Add(new OsGamingAuditItem
            {
                Id = "GPU_MSI_MODE",
                Title = $"GPU MSI Mode ({gpu.Name})",
                CurrentState = msiOn ? "Attivo (MSISupported=1)" : "Disattivo (IRQ legacy)",
                RecommendedState = "Attivo (MSISupported=1)",
                ImpactBadge = msiOn ? "OK" : "-DPC Latency",
                Explanation = "Abilita gli interrupt Message Signaled sulla sola GPU primaria (non tocca dischi/controller) riducendo la latenza DPC e migliorando gli 1% Low (richiede riavvio).",
                IsOptimal = msiOn,
                RequiresReboot = true,
                CanApplyFix = !msiOn,
                CanRestoreDefault = canRestoreMsi,
                FixActionKey = "FIX_GPU_MSI_ON",
                RestoreActionKey = "RESTORE_GPU_MSI"
            });
        }

        // 10. USB Selective Suspend (evita micro-sospensioni mouse/tastiera/DAC USB)
        if (activeScheme != Guid.Empty && NativeHelper.TryReadUsbSelectiveSuspendAcValue(activeScheme, out uint usbVal))
        {
            bool usbOff = usbVal == 0;
            items.Add(new OsGamingAuditItem
            {
                Id = "USB_SELECTIVE_SUSPEND",
                Title = "Sospensione Selettiva USB (Input Latency)",
                CurrentState = usbOff ? "Disattivata (0)" : "Attiva (1)",
                RecommendedState = "Disattivata (0)",
                ImpactBadge = usbOff ? "OK" : "-Input Lag",
                Explanation = "Impedisce a Windows di mettere in risparmio energetico gli hub USB di mouse, tastiera e cuffie/DAC durante il gioco.",
                IsOptimal = usbOff,
                CanApplyFix = !usbOff,
                CanRestoreDefault = backup.HasUsbSuspendBackup && backup.OrigUsbSuspendAcValue.HasValue,
                FixActionKey = "FIX_USB_SUSPEND_OFF",
                RestoreActionKey = "RESTORE_USB_SUSPEND"
            });
        }

        // 11. Accelerazione Mouse Windows (Enhance Pointer Precision)
        string mSpeed = ReadString("HKCU", MouseKey, "MouseSpeed", "1");
        string mTh1 = ReadString("HKCU", MouseKey, "MouseThreshold1", "6");
        string mTh2 = ReadString("HKCU", MouseKey, "MouseThreshold2", "10");
        bool mouseAccelOff = mSpeed == "0" && mTh1 == "0" && mTh2 == "0";
        bool canRestoreMouse = backup.HasMouseAccelBackup &&
                               backup.MouseSpeedState != RegistryBackupPresence.Unknown &&
                               backup.MouseThreshold1State != RegistryBackupPresence.Unknown &&
                               backup.MouseThreshold2State != RegistryBackupPresence.Unknown;
        items.Add(new OsGamingAuditItem
        {
            Id = "MOUSE_ENHANCE_POINTER",
            Title = "Accelerazione Mouse Windows (Enhance Pointer Precision)",
            CurrentState = mouseAccelOff ? "Disattivata (1:1 Raw)" : $"Attiva (Speed={mSpeed}, T1={mTh1}, T2={mTh2})",
            RecommendedState = "Disattivata (0/0/0)",
            ImpactBadge = mouseAccelOff ? "OK" : "Aim 1:1",
            Explanation = "Disattiva la curva di accelerazione non lineare di Windows per mira costante 1:1 nei giochi FPS/competitivi (applicata subito).",
            IsOptimal = mouseAccelOff,
            CanApplyFix = !mouseAccelOff,
            CanRestoreDefault = canRestoreMouse,
            FixActionKey = "FIX_MOUSE_ACCEL_OFF",
            RestoreActionKey = "RESTORE_MOUSE_ACCEL"
        });

        return items;
    }

    public static string BuildGpuMsiRegistryPath(string pciInstanceId) =>
        $@"SYSTEM\CurrentControlSet\Enum\{pciInstanceId}\Device Parameters\Interrupt Management\MessageSignaledInterruptProperties";

    public (bool Success, string Message) ApplyAuditAction(string actionKey)
    {
        try
        {
            var backup = LoadBackupState();
            switch (actionKey)
            {
                case "FIX_MMCSS":
                    if (!backup.HasMmcssBackup)
                    {
                        var (p1, v1) = RegistryStore.ReadValue("HKLM", MmcssGamesKey, "GPU Priority");
                        var (p2, v2) = RegistryStore.ReadValue("HKLM", MmcssGamesKey, "Priority");
                        var (p3, v3) = RegistryStore.ReadValue("HKLM", MmcssGamesKey, "Scheduling Category");
                        var (p4, v4) = RegistryStore.ReadValue("HKLM", MmcssGamesKey, "SFIO Priority");
                        var (p5, v5) = RegistryStore.ReadValue("HKLM", MmcssRootKey, "SystemResponsiveness");
                        if (p1 == RegistryBackupPresence.Unknown || p2 == RegistryBackupPresence.Unknown ||
                            p3 == RegistryBackupPresence.Unknown || p4 == RegistryBackupPresence.Unknown ||
                            p5 == RegistryBackupPresence.Unknown)
                            return (false, "Impossibile leggere il backup originale MMCSS: modifica annullata per sicurezza.");

                        backup.MmcssGpuPriorityState = p1; backup.OrigMmcssGpuPriority = v1 != null ? Convert.ToInt32(v1) : null;
                        backup.MmcssPriorityState = p2; backup.OrigMmcssPriority = v2 != null ? Convert.ToInt32(v2) : null;
                        backup.MmcssSchedulingCategoryState = p3; backup.OrigMmcssSchedulingCategory = v3?.ToString();
                        backup.MmcssSfioPriorityState = p4; backup.OrigMmcssSfioPriority = v4?.ToString();
                        backup.SystemResponsivenessState = p5; backup.OrigSystemResponsiveness = v5 != null ? Convert.ToInt32(v5) : null;
                        backup.HasMmcssBackup = true;
                        SaveBackupState(backup);
                    }
                    RegistryStore.WriteValue("HKLM", MmcssGamesKey, "GPU Priority", 8, RegistryValueKind.DWord);
                    RegistryStore.WriteValue("HKLM", MmcssGamesKey, "Priority", 6, RegistryValueKind.DWord);
                    RegistryStore.WriteValue("HKLM", MmcssGamesKey, "Scheduling Category", "High", RegistryValueKind.String);
                    RegistryStore.WriteValue("HKLM", MmcssGamesKey, "SFIO Priority", "High", RegistryValueKind.String);
                    RegistryStore.WriteValue("HKLM", MmcssRootKey, "SystemResponsiveness", 10, RegistryValueKind.DWord);
                    return (true, "MMCSS Gaming ottimizzato (backup salvato).");

                case "RESTORE_MMCSS":
                    if (!backup.HasMmcssBackup) return (false, "Nessun backup MMCSS verificato disponibile.");
                    RestoreKey("HKLM", MmcssGamesKey, "GPU Priority", backup.MmcssGpuPriorityState, backup.OrigMmcssGpuPriority, RegistryValueKind.DWord);
                    RestoreKey("HKLM", MmcssGamesKey, "Priority", backup.MmcssPriorityState, backup.OrigMmcssPriority, RegistryValueKind.DWord);
                    RestoreKey("HKLM", MmcssGamesKey, "Scheduling Category", backup.MmcssSchedulingCategoryState, backup.OrigMmcssSchedulingCategory, RegistryValueKind.String);
                    RestoreKey("HKLM", MmcssGamesKey, "SFIO Priority", backup.MmcssSfioPriorityState, backup.OrigMmcssSfioPriority, RegistryValueKind.String);
                    RestoreKey("HKLM", MmcssRootKey, "SystemResponsiveness", backup.SystemResponsivenessState, backup.OrigSystemResponsiveness, RegistryValueKind.DWord);
                    backup.HasMmcssBackup = false;
                    SaveBackupState(backup);
                    return (true, "MMCSS ripristinato ai valori originali.");

                case "FIX_GAMEMODE":
                    if (!backup.HasGameModeBackup)
                    {
                        var (p, v) = RegistryStore.ReadValue("HKCU", GameBarKey, "AutoGameModeEnabled");
                        if (p == RegistryBackupPresence.Unknown) return (false, "Impossibile leggere Game Mode originale.");
                        backup.GameModeState = p; backup.OrigAutoGameModeEnabled = v != null ? Convert.ToInt32(v) : null;
                        backup.HasGameModeBackup = true;
                        SaveBackupState(backup);
                    }
                    RegistryStore.WriteValue("HKCU", GameBarKey, "AutoGameModeEnabled", 1, RegistryValueKind.DWord);
                    return (true, "Windows Game Mode attivato.");

                case "RESTORE_GAMEMODE":
                    if (!backup.HasGameModeBackup) return (false, "Nessun backup Game Mode verificato disponibile.");
                    RestoreKey("HKCU", GameBarKey, "AutoGameModeEnabled", backup.GameModeState, backup.OrigAutoGameModeEnabled, RegistryValueKind.DWord);
                    backup.HasGameModeBackup = false;
                    SaveBackupState(backup);
                    return (true, "Windows Game Mode ripristinato.");

                case "FIX_MPO_OFF":
                    if (!backup.HasMpoBackup)
                    {
                        var (p, v) = RegistryStore.ReadValue("HKLM", DwmKey, "OverlayTestMode");
                        if (p == RegistryBackupPresence.Unknown) return (false, "Impossibile leggere MPO originale.");
                        backup.MpoState = p;
                        backup.OrigMpoExisted = p == RegistryBackupPresence.Present;
                        backup.OrigMpoOverlayTestMode = v != null ? Convert.ToInt32(v) : null;
                        backup.HasMpoBackup = true;
                        SaveBackupState(backup);
                    }
                    RegistryStore.WriteValue("HKLM", DwmKey, "OverlayTestMode", 5, RegistryValueKind.DWord);
                    return (true, "MPO disabilitato (riavvia il PC per applicare).");

                case "RESTORE_MPO":
                    if (!backup.HasMpoBackup) return (false, "Nessun backup MPO verificato disponibile.");
                    RestoreKey("HKLM", DwmKey, "OverlayTestMode", backup.MpoState, backup.OrigMpoOverlayTestMode, RegistryValueKind.DWord);
                    backup.HasMpoBackup = false;
                    SaveBackupState(backup);
                    return (true, "MPO ripristinato (riavvia il PC per applicare).");

                case "FIX_HAGS_ON":
                    if (!backup.HasHagsBackup)
                    {
                        var (p, v) = RegistryStore.ReadValue("HKLM", GraphicsDriversKey, "HwSchMode");
                        if (p == RegistryBackupPresence.Unknown) return (false, "Impossibile leggere HAGS originale.");
                        backup.HagsState = p; backup.OrigHwSchMode = v != null ? Convert.ToInt32(v) : null;
                        backup.HasHagsBackup = true;
                        SaveBackupState(backup);
                    }
                    RegistryStore.WriteValue("HKLM", GraphicsDriversKey, "HwSchMode", 2, RegistryValueKind.DWord);
                    return (true, "HAGS attivato (riavvia il PC per applicare).");

                case "RESTORE_HAGS":
                    if (!backup.HasHagsBackup) return (false, "Nessun backup HAGS verificato disponibile.");
                    RestoreKey("HKLM", GraphicsDriversKey, "HwSchMode", backup.HagsState, backup.OrigHwSchMode, RegistryValueKind.DWord);
                    backup.HasHagsBackup = false;
                    SaveBackupState(backup);
                    return (true, "HAGS ripristinato (riavvia il PC per applicare).");

                case "FIX_PLAN_BALANCED":
                    return NativeHelper.SetPowerPlan(NativeHelper.BalancedGuid)
                        ? (true, "Piano energetico impostato su Bilanciato.")
                        : (false, "Impossibile attivare il piano Bilanciato.");

                case "FIX_PLAN_HIGHPERF":
                    return NativeHelper.TryActivateGamingPowerPlan(out _, out string name)
                        ? (true, "Piano energetico impostato su " + name + ".")
                        : (false, "Impossibile attivare un piano Prestazioni Elevate/Eccellenti.");

                case "FIX_NET_THROTTLE":
                    if (!backup.HasNetThrottleBackup)
                    {
                        var (p, v) = RegistryStore.ReadValue("HKLM", MmcssRootKey, "NetworkThrottlingIndex");
                        if (p == RegistryBackupPresence.Unknown) return (false, "Impossibile leggere NetworkThrottlingIndex originale.");
                        backup.NetThrottleState = p;
                        backup.OrigNetThrottle = v != null ? Convert.ToInt32(v) : null;
                        backup.HasNetThrottleBackup = true;
                        SaveBackupState(backup);
                    }
                    RegistryStore.WriteValue("HKLM", MmcssRootKey, "NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
                    return (true, "NetworkThrottlingIndex disattivato (backup automatico salvato).");

                case "RESTORE_NET_THROTTLE":
                    if (!backup.HasNetThrottleBackup) return (false, "Nessun backup NetworkThrottlingIndex disponibile.");
                    RestoreKey("HKLM", MmcssRootKey, "NetworkThrottlingIndex", backup.NetThrottleState, backup.OrigNetThrottle, RegistryValueKind.DWord);
                    backup.HasNetThrottleBackup = false;
                    SaveBackupState(backup);
                    return (true, "NetworkThrottlingIndex ripristinato al valore originale.");

                case "FIX_GAMEDVR_OFF":
                    if (!backup.HasGameDvrBackup)
                    {
                        var (p1, v1) = RegistryStore.ReadValue("HKCU", GameConfigStoreKey, "GameDVR_Enabled");
                        var (p2, v2) = RegistryStore.ReadValue("HKCU", GameDvrPolicyKey, "AppCaptureEnabled");
                        if (p1 == RegistryBackupPresence.Unknown || p2 == RegistryBackupPresence.Unknown)
                            return (false, "Impossibile leggere lo stato originale di GameDVR.");
                        backup.GameDvrEnabledState = p1; backup.OrigGameDvrEnabled = v1 != null ? Convert.ToInt32(v1) : null;
                        backup.AppCaptureEnabledState = p2; backup.OrigAppCaptureEnabled = v2 != null ? Convert.ToInt32(v2) : null;
                        backup.HasGameDvrBackup = true;
                        SaveBackupState(backup);
                    }
                    RegistryStore.WriteValue("HKCU", GameConfigStoreKey, "GameDVR_Enabled", 0, RegistryValueKind.DWord);
                    RegistryStore.WriteValue("HKCU", GameDvrPolicyKey, "AppCaptureEnabled", 0, RegistryValueKind.DWord);
                    return (true, "GameDVR / cattura in background disattivati (backup automatico salvato).");

                case "RESTORE_GAMEDVR":
                    if (!backup.HasGameDvrBackup) return (false, "Nessun backup GameDVR disponibile.");
                    RestoreKey("HKCU", GameConfigStoreKey, "GameDVR_Enabled", backup.GameDvrEnabledState, backup.OrigGameDvrEnabled, RegistryValueKind.DWord);
                    RestoreKey("HKCU", GameDvrPolicyKey, "AppCaptureEnabled", backup.AppCaptureEnabledState, backup.OrigAppCaptureEnabled, RegistryValueKind.DWord);
                    backup.HasGameDvrBackup = false;
                    SaveBackupState(backup);
                    return (true, "GameDVR ripristinato ai valori originali.");

                case "FIX_PCIE_ASPM_OFF":
                    {
                        Guid scheme = NativeHelper.GetActivePowerPlanGuid();
                        if (scheme == Guid.Empty) return (false, "Impossibile determinare il piano energetico attivo.");
                        if (!backup.HasPcieAspmBackup && NativeHelper.TryReadPcieAspmAcValue(scheme, out uint origVal))
                        {
                            backup.OrigPcieAspmSchemeGuid = scheme.ToString();
                            backup.OrigPcieAspmAcValue = origVal;
                            backup.HasPcieAspmBackup = true;
                            SaveBackupState(backup);
                        }
                        return NativeHelper.TryWritePcieAspmAcValue(scheme, 0)
                            ? (true, "Risparmio energia PCIe (ASPM) disattivato sul piano attivo.")
                            : (false, "Impossibile modificare PCIe ASPM sul piano attivo.");
                    }

                case "RESTORE_PCIE_ASPM":
                    {
                        if (!backup.HasPcieAspmBackup || !backup.OrigPcieAspmAcValue.HasValue)
                            return (false, "Nessun backup PCIe ASPM disponibile.");
                        Guid targetScheme = Guid.TryParse(backup.OrigPcieAspmSchemeGuid, out Guid savedGuid)
                            ? savedGuid
                            : NativeHelper.GetActivePowerPlanGuid();
                        if (!NativeHelper.TryWritePcieAspmAcValue(targetScheme, backup.OrigPcieAspmAcValue.Value))
                            return (false, "Impossibile ripristinare PCIe ASPM.");
                        backup.HasPcieAspmBackup = false;
                        SaveBackupState(backup);
                        return (true, "PCIe ASPM ripristinato al valore originale.");
                    }

                case "FIX_GPU_MSI_ON":
                    {
                        var gpu = PrimaryGpuProvider();
                        if (string.IsNullOrWhiteSpace(gpu.PciInstanceId))
                            return (false, "Nessuna GPU PCIe primaria rilevata per MSI Mode.");
                        string subKey = BuildGpuMsiRegistryPath(gpu.PciInstanceId);
                        if (!backup.HasGpuMsiBackup)
                        {
                            var (p, v) = RegistryStore.ReadValue("HKLM", subKey, "MSISupported");
                            if (p == RegistryBackupPresence.Unknown) return (false, "Impossibile leggere MSISupported originale della GPU.");
                            backup.GpuMsiDeviceInstanceId = gpu.PciInstanceId;
                            backup.GpuMsiState = p;
                            backup.OrigGpuMsiSupported = v != null ? Convert.ToInt32(v) : null;
                            backup.HasGpuMsiBackup = true;
                            SaveBackupState(backup);
                        }
                        try
                        {
                            RegistryStore.WriteValue("HKLM", subKey, "MSISupported", 1, RegistryValueKind.DWord);
                            // Verify the write persisted!
                            var (vp, vv) = RegistryStore.ReadValue("HKLM", subKey, "MSISupported");
                            if (vp != RegistryBackupPresence.Present || vv == null || Convert.ToInt32(vv) != 1)
                                return (false, "Scrittura MSISupported non confermata dal registro Windows (verifica permessi SYSTEM su HKLM\\SYSTEM\\CurrentControlSet\\Enum\\PCI).");
                            return (true, $"GPU MSI Mode attivato per {gpu.Name} (riavvia il PC per applicare).");
                        }
                        catch (UnauthorizedAccessException)
                        {
                            return (false, "Accesso negato alla chiave PCI della GPU (protetta da SYSTEM). Esegui HypeBoost come Amministratore oppure abilita MSI Mode dal driver.");
                        }
                    }

                case "RESTORE_GPU_MSI":
                    {
                        if (!backup.HasGpuMsiBackup || string.IsNullOrWhiteSpace(backup.GpuMsiDeviceInstanceId))
                            return (false, "Nessun backup GPU MSI Mode disponibile.");
                        string subKey = BuildGpuMsiRegistryPath(backup.GpuMsiDeviceInstanceId);
                        RestoreKey("HKLM", subKey, "MSISupported", backup.GpuMsiState, backup.OrigGpuMsiSupported, RegistryValueKind.DWord);
                        backup.HasGpuMsiBackup = false;
                        SaveBackupState(backup);
                        return (true, "GPU MSI Mode ripristinato al valore originale (riavvia il PC per applicare).");
                    }

                case "FIX_USB_SUSPEND_OFF":
                    {
                        Guid scheme = NativeHelper.GetActivePowerPlanGuid();
                        if (scheme == Guid.Empty) return (false, "Impossibile determinare il piano energetico attivo.");
                        if (!backup.HasUsbSuspendBackup && NativeHelper.TryReadUsbSelectiveSuspendAcValue(scheme, out uint origVal))
                        {
                            backup.OrigUsbSuspendSchemeGuid = scheme.ToString();
                            backup.OrigUsbSuspendAcValue = origVal;
                            backup.HasUsbSuspendBackup = true;
                            SaveBackupState(backup);
                        }
                        return NativeHelper.TryWriteUsbSelectiveSuspendAcValue(scheme, 0)
                            ? (true, "Sospensione selettiva USB disattivata sul piano energetico attivo.")
                            : (false, "Impossibile modificare Sospensione Selettiva USB.");
                    }

                case "RESTORE_USB_SUSPEND":
                    {
                        if (!backup.HasUsbSuspendBackup || !backup.OrigUsbSuspendAcValue.HasValue)
                            return (false, "Nessun backup Sospensione Selettiva USB disponibile.");
                        Guid targetScheme = Guid.TryParse(backup.OrigUsbSuspendSchemeGuid, out Guid savedGuid)
                            ? savedGuid
                            : NativeHelper.GetActivePowerPlanGuid();
                        if (!NativeHelper.TryWriteUsbSelectiveSuspendAcValue(targetScheme, backup.OrigUsbSuspendAcValue.Value))
                            return (false, "Impossibile ripristinare Sospensione Selettiva USB.");
                        backup.HasUsbSuspendBackup = false;
                        SaveBackupState(backup);
                        return (true, "Sospensione selettiva USB ripristinata al valore originale.");
                    }

                case "FIX_MOUSE_ACCEL_OFF":
                    if (!backup.HasMouseAccelBackup)
                    {
                        var (p1, v1) = RegistryStore.ReadValue("HKCU", MouseKey, "MouseSpeed");
                        var (p2, v2) = RegistryStore.ReadValue("HKCU", MouseKey, "MouseThreshold1");
                        var (p3, v3) = RegistryStore.ReadValue("HKCU", MouseKey, "MouseThreshold2");
                        if (p1 == RegistryBackupPresence.Unknown || p2 == RegistryBackupPresence.Unknown || p3 == RegistryBackupPresence.Unknown)
                            return (false, "Impossibile leggere i parametri mouse originali.");
                        backup.MouseSpeedState = p1; backup.OrigMouseSpeed = v1?.ToString();
                        backup.MouseThreshold1State = p2; backup.OrigMouseThreshold1 = v2?.ToString();
                        backup.MouseThreshold2State = p3; backup.OrigMouseThreshold2 = v3?.ToString();
                        backup.HasMouseAccelBackup = true;
                        SaveBackupState(backup);
                    }
                    RegistryStore.WriteValue("HKCU", MouseKey, "MouseSpeed", "0", RegistryValueKind.String);
                    RegistryStore.WriteValue("HKCU", MouseKey, "MouseThreshold1", "0", RegistryValueKind.String);
                    RegistryStore.WriteValue("HKCU", MouseKey, "MouseThreshold2", "0", RegistryValueKind.String);
                    ApplyMouseLiveAction(0, 0, 0);
                    return (true, "Accelerazione Mouse Windows disattivata (1:1 Raw, backup automatico salvato).");

                case "RESTORE_MOUSE_ACCEL":
                    if (!backup.HasMouseAccelBackup) return (false, "Nessun backup Mouse disponibile.");
                    RestoreKey("HKCU", MouseKey, "MouseSpeed", backup.MouseSpeedState, backup.OrigMouseSpeed, RegistryValueKind.String);
                    RestoreKey("HKCU", MouseKey, "MouseThreshold1", backup.MouseThreshold1State, backup.OrigMouseThreshold1, RegistryValueKind.String);
                    RestoreKey("HKCU", MouseKey, "MouseThreshold2", backup.MouseThreshold2State, backup.OrigMouseThreshold2, RegistryValueKind.String);
                    int rSpeed = int.TryParse(backup.OrigMouseSpeed, out int rs) ? rs : 1;
                    int rT1 = int.TryParse(backup.OrigMouseThreshold1, out int rt1) ? rt1 : 6;
                    int rT2 = int.TryParse(backup.OrigMouseThreshold2, out int rt2) ? rt2 : 10;
                    ApplyMouseLiveAction(rT1, rT2, rSpeed);
                    backup.HasMouseAccelBackup = false;
                    SaveBackupState(backup);
                    return (true, "Accelerazione Mouse ripristinata ai valori originali.");

                default:
                    return (false, "Azione audit sconosciuta.");
            }
        }
        catch (Exception ex)
        {
            return (false, "Errore applicazione tweak: " + ex.Message);
        }
    }

    private void RestoreKey(string hive, string subKey, string valueName, RegistryBackupPresence presence, object? originalValue, RegistryValueKind kind)
    {
        if (presence == RegistryBackupPresence.Present && originalValue != null)
            RegistryStore.WriteValue(hive, subKey, valueName, originalValue, kind);
        else if (presence == RegistryBackupPresence.Absent)
            RegistryStore.DeleteValue(hive, subKey, valueName);
        // Unknown: do nothing! Never delete a pre-existing value without proof it was absent.
    }

    private int ReadInt(string hive, string subKey, string valueName, int fallback)
    {
        var (p, v) = RegistryStore.ReadValue(hive, subKey, valueName);
        if (p != RegistryBackupPresence.Present || v == null) return fallback;
        try { return Convert.ToInt32(v); } catch { return fallback; }
    }

    private string ReadString(string hive, string subKey, string valueName, string fallback)
    {
        var (p, v) = RegistryStore.ReadValue(hive, subKey, valueName);
        if (p != RegistryBackupPresence.Present || v == null) return fallback;
        return v.ToString() ?? fallback;
    }

    public OsGamingBackupState LoadBackupState()
    {
        try
        {
            if (File.Exists(_backupFilePath))
                return JsonHelper.Read<OsGamingBackupState>(File.ReadAllText(_backupFilePath, Encoding.UTF8)) ?? new OsGamingBackupState();
        }
        catch { }
        return new OsGamingBackupState();
    }

    private void SaveBackupState(OsGamingBackupState state) =>
        JsonHelper.WriteFileAtomic(_backupFilePath, JsonHelper.Write(state));

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            TryDisengageTimerResolutionLocked();
            RestoreAllBackgroundProcessesLocked();
        }
    }
}
