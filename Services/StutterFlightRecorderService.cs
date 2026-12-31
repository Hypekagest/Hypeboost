using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HypeBoost;

/// <summary>
/// HypeBoost Stuttermeter v3 — 100% Universal Clean-Room C#/.NET 10 ETW Flight-Recorder ("dashcam") by Hypekagest.
///
/// Key engineering properties (zero third-party GPL code, zero hardcoded app/driver lists):
/// - Zero-Allocation Flight Recorder: 262,144 × 64-byte cache-line-aligned slots (~16 MB fixed),
///   per-slot seqlock, fixed-size FixedInFlightTable (1,024 slots) for Start->Stop latency pairing,
///   and zero-alloc rolling-mean Hybrid Trigger Engine with outlier quarantine.
/// - Active ETW Flushing + Tear-Free Clock Resync: dedicated 100 ms flush worker thread flushes user-mode
///   ETW sessions for minimal delivery latency while the kernel logger batches passively (1 s FlushTimer)
///   and flushes on-demand on trigger; periodic UTC&lt;-&gt;QPC clock resync stays within &lt;= 3.0 s + flush interval.
/// - Dynamic Display Refresh &amp; VBlank Cadence: queries the target game window's physical monitor Hz
///   via Win32 display APIs and dynamically scales Present stutter, DWM glitch, and SMI stall thresholds.
/// - Three-Tier Presentation Timing: DxgKrnl MMIOFlip/Flip, DXGI Present Start-&gt;Stop CPU submission latency,
///   and Dwm-Core SCHEDULE_GLITCH (Task 17, Event ID 24) with 50 ms peak-retaining deduplication.
/// - Exact Audio Underrun Detection: Microsoft-Windows-Audio/GlitchDetection (Channel 20, Task 123,
///   keyword 0x0400000000000000, Level 5, Event IDs 26–49; triggers on KS render 36,37,38,44,48,49
///   and target-process render overreads 31,32).
/// - Multi-Subsystem Root-Cause Correlation over 250 ms pre + 30 ms post (280 ms window):
///   ISR/DPC (.sys via EnumDeviceDrivers), D3D12 PSO creation (Microsoft-Windows-Direct3D12),
///   VRAM Paging/Demotion, Memory Hard Faults, Disk I/O, Universal CSwitch Preemption &amp; CPU Bursts (.exe),
///   Cross-Hitch Recurrence &amp; Periodic Cadence, Hardware/SMI Firmware Stalls, DWM, Audio, and Thermal/Clock.
/// </summary>
public sealed class StutterFlightRecorderService : IDisposable
{
    public StuttermeterPolicy Policy { get; set; } = new();
    public const int RingCapacity = 262144; // 262,144 slots × 64 bytes = 16 MB fixed power-of-2 ring
    private const int RingMask = RingCapacity - 1;
    private const int InFlightCapacity = 1024;
    private const int InFlightMask = InFlightCapacity - 1;
    private const int MaxTrackedCores = 128;

    private const string AuxEtwSessionName = "HypeBoostStutterEtw";
    private const string KernelEtwSessionName = "HypeBoostKernelStutterEtw";

    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint EventTraceSystemLoggerMode = 0x02000000;
    private const uint EventTraceControlStop = 1;
    private const uint EventTraceControlFlush = 3;
    private const uint EventControlCodeEnableProvider = 1;
    private const byte TraceLevelInformational = 4;
    private const byte TraceLevelVerbose = 5;
    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeRawTimestamp = 0x00001000;
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const ulong InvalidProcessTraceHandle = ulong.MaxValue;

    // Documented Windows Kernel EnableFlags (evntrace.h)
    private const uint EventTraceFlagThread = 0x00000002;
    private const uint EventTraceFlagCSwitch = 0x00000010;
    private const uint EventTraceFlagDpc = 0x00000020;
    private const uint EventTraceFlagDiskIo = 0x00000100;
    private const uint EventTraceFlagInterrupt = 0x00004000;

    // Documented standard Microsoft Windows ETW providers
    private static readonly Guid DwmCoreProviderGuid = new("9E9BBA3C-2E38-40CB-99F4-9E8281425164");
    private static readonly Guid AudioEngineProviderGuid = new("AE4BD3BE-F36F-45B6-8D21-BDD6FB832853");
    private static readonly Guid D3d12ProviderGuid = new("5D8087DD-3A9B-4F56-90DF-49196CDC4F11");
    private static readonly Guid KernelDiskProviderGuid = new("C7BDE69A-E1E0-4177-B6EF-283AD1525271");
    private static readonly Guid KernelMemoryProviderGuid = new("D1D93EF7-E1F2-4F45-9943-03D245FE6C00");
    private static readonly Guid DxgKrnlProviderGuid = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    // Classic Kernel System Logger MOF provider GUIDs (PerfInfo for DPC/ISR, Thread for Thread_V2/CSwitch, DiskIo for Read/Write)
    private static readonly Guid PerfInfoProviderGuid = new("CE1DBFB4-137E-4DA6-87B0-3F59AA102CBC");
    private static readonly Guid ThreadProviderGuid = new("3D6FA8D1-FE05-11D0-9DDA-00C04FD7BA7C");
    private static readonly Guid ClassicDiskIoProviderGuid = new("3D6FA8D4-FE05-11D0-9DDA-00C04FD7BA7C");

    // Strict manifest-aligned ETW keyword masks
    private const ulong DwmScheduleGlitchKeyword = 0x0000000000200002UL;   // SCHEDULE_GLITCH (Task 17, Event ID 24)
    private const ulong AudioGlitchDetectionKeyword = 0x0400000000000000UL; // Channel 20, Task 123, Level 5
    private const ulong D3d12PipelineKeyword = 0x0000000000000001UL;       // D3D12 API/PSO creation events
    private const ulong KernelDiskIoKeyword = 0x0000000000000010UL;        // Disk Read/Write completion
    private const ulong KernelHardFaultKeyword = 0x0000000000000020UL;     // Hard Page Faults / memory stalls
    private const ulong DxgKrnlVidMmKeyword = 0x0000000000000040UL;        // VidMm paging / budget demotion

    private static readonly (long Lo, long Hi) DwmBits = GuidToInt64Pair(DwmCoreProviderGuid);
    private static readonly (long Lo, long Hi) AudioBits = GuidToInt64Pair(AudioEngineProviderGuid);
    private static readonly (long Lo, long Hi) D3d12Bits = GuidToInt64Pair(D3d12ProviderGuid);
    private static readonly (long Lo, long Hi) DiskBits = GuidToInt64Pair(KernelDiskProviderGuid);
    private static readonly (long Lo, long Hi) MemBits = GuidToInt64Pair(KernelMemoryProviderGuid);
    private static readonly (long Lo, long Hi) DxgBits = GuidToInt64Pair(DxgKrnlProviderGuid);
    private static readonly (long Lo, long Hi) PerfInfoBits = GuidToInt64Pair(PerfInfoProviderGuid);
    private static readonly (long Lo, long Hi) ThreadBits = GuidToInt64Pair(ThreadProviderGuid);
    private static readonly (long Lo, long Hi) ClassicDiskBits = GuidToInt64Pair(ClassicDiskIoProviderGuid);

    private static readonly HashSet<string> IgnoredShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm", "csrss", "explorer", "searchhost", "shellexperiencehost",
        "startmenuexperiencehost", "lockapp", "textinputhost", "applicationframehost",
        "hypeboost", "ryzentuner", "ryzentuner.smuhost", "taskmgr", "systemsettings", "widgets"
    };

    private static readonly JsonSerializerOptions ExportJsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallbackDelegate(IntPtr eventRecord);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "StartTraceW")]
    private static extern uint StartTraceW(out ulong traceHandle, string instanceName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "ControlTraceW")]
    private static extern uint ControlTraceW(ulong traceHandle, string instanceName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnableTraceEx2")]
    private static extern uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "OpenTraceW")]
    private static extern ulong OpenTraceW(IntPtr logfile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace([In] ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EnumDeviceDrivers([Out] IntPtr[] lpImageBase, uint cb, out uint lpcbNeeded);

    [DllImport("psapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetDeviceDriverBaseNameW(IntPtr imageBase, StringBuilder lpBaseName, uint nSize);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public int cbSize;
        public int rcMonitorLeft, rcMonitorTop, rcMonitorRight, rcMonitorBottom;
        public int rcWorkLeft, rcWorkTop, rcWorkRight, rcWorkBottom;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    /// <summary>
    /// Zero-allocation fixed-size hash table for pairing ETW Start -&gt; Stop events
    /// (DXGI Present Start-&gt;Stop CPU latency and D3D12 CreatePipelineState Start-&gt;Stop).
    /// </summary>
    private sealed class FixedInFlightTable
    {
        private struct Entry
        {
            public ulong Key;
            public long StartQpc;
            public ulong Aux;
        }

        private readonly Entry[] _entries = new Entry[InFlightCapacity];

        public void Begin(ulong key, long startQpc, ulong aux = 0)
        {
            int idx = (int)((key * 11400714819323198485UL) >> 54) & InFlightMask;
            _entries[idx].Key = key;
            _entries[idx].StartQpc = startQpc;
            _entries[idx].Aux = aux;
        }

        public bool TryComplete(ulong key, long endQpc, out long durationTicks, out ulong aux)
        {
            int idx = (int)((key * 11400714819323198485UL) >> 54) & InFlightMask;
            if (_entries[idx].Key == key && _entries[idx].StartQpc > 0 && endQpc > _entries[idx].StartQpc)
            {
                durationTicks = endQpc - _entries[idx].StartQpc;
                aux = _entries[idx].Aux;
                _entries[idx].Key = 0;
                _entries[idx].StartQpc = 0;
                return true;
            }
            durationTicks = 0;
            aux = 0;
            return false;
        }
    }

    /// <summary>
    /// Fast O(log N) binary-search map from 64-bit kernel routine addresses to ANY loaded .sys driver name.
    /// </summary>
    private sealed class KernelDriverAddressMap
    {
        private (ulong BaseAddress, string Name)[] _drivers = Array.Empty<(ulong, string)>();
        private long _lastRefreshTick;

        public void RefreshIfStale(bool force = false)
        {
            long now = Stopwatch.GetTimestamp();
            if (!force && _drivers.Length > 0 && (now - _lastRefreshTick) < Stopwatch.Frequency * 60L)
                return;

            try
            {
                if (!EnumDeviceDrivers(Array.Empty<IntPtr>(), 0, out uint needed) || needed == 0)
                    return;

                int count = (int)(needed / (uint)IntPtr.Size);
                if (count <= 0 || count > 4096) return;

                var bases = new IntPtr[count];
                if (!EnumDeviceDrivers(bases, needed, out uint actualNeeded))
                    return;

                int actualCount = (int)Math.Min(count, actualNeeded / (uint)IntPtr.Size);
                var list = new List<(ulong BaseAddr, string Name)>(actualCount);
                var sb = new StringBuilder(128);

                for (int i = 0; i < actualCount; i++)
                {
                    ulong addr = unchecked((ulong)bases[i].ToInt64());
                    if (addr == 0) continue;
                    sb.Clear();
                    uint len = GetDeviceDriverBaseNameW(bases[i], sb, (uint)sb.Capacity);
                    if (len > 0)
                    {
                        list.Add((addr, sb.ToString()));
                    }
                }

                list.Sort(static (a, b) => a.BaseAddr.CompareTo(b.BaseAddr));
                _drivers = list.ToArray();
                _lastRefreshTick = now;
            }
            catch { }
        }

        public string ResolveDriverName(ulong routineAddress)
        {
            if (routineAddress == 0) return string.Empty;
            var arr = _drivers;
            if (arr.Length == 0) return string.Empty;

            int lo = 0, hi = arr.Length - 1, best = -1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (arr[mid].BaseAddress <= routineAddress)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            if (best >= 0 && (routineAddress - arr[best].BaseAddress) <= 64UL * 1024UL * 1024UL)
            {
                return arr[best].Name;
            }
            return string.Empty;
        }
    }

    /// <summary>
    /// Zero-allocation Hybrid Trigger Engine per PID:
    /// - Rolling-mean frametime baseline (64 slots) with Outlier Quarantine (spikes never poison the baseline).
    /// - Dynamic VBlank cadence scaling (e.g. 4.17 ms @ 240 Hz, 6.94 ms @ 144 Hz, 16.67 ms @ 60 Hz).
    /// - Supports Hybrid (relative multiplier + cadence + judder), Dynamic, and Static trigger modes.
    /// </summary>
    private sealed class PidPresentTracker
    {
        private const int WindowSize = 64;
        private readonly double[] _window = new double[WindowSize];
        private readonly object _sync = new();
        private int _head;
        private int _count;
        private double _runningSum;
        private long _lastTick;
        private ulong _lastSwapChain;
        private bool _hasPrimaryStream;
        private long _lastPrimaryTick;
        private long _lastTriggerTick;
        private int _steadyFrameStreak;
        private int _judderSwingStreak;
        private double _prevDtMs;
        private int _prevSwingSign;

        public (bool Triggered, StutterTriggerType TriggerType, double DtMs, double BaselineMs) Observe(
            long qpcTick,
            bool isPrimary,
            ulong swapChain,
            StuttermeterPolicy policy,
            double vblankMs,
            long cooldownTicks,
            double invFreqMs)
        {
            lock (_sync)
            {
                // FIX BUG #1: Never mix DXGI Present_Start (primary) and DxgKrnl Present_Info (secondary)
                // into the same frametime stream! Mixing them creates alternating ~10ms / 0.3ms fake judder!
                if (isPrimary)
                {
                    _hasPrimaryStream = true;
                    _lastPrimaryTick = qpcTick;
                    // Lock onto the dominant SwapChain once established to ignore secondary UI/overlay swapchains
                    if (swapChain != 0)
                    {
                        if (_lastSwapChain == 0) _lastSwapChain = swapChain;
                        else if (swapChain != _lastSwapChain && _count >= 8)
                        {
                            // Only adopt a new swapchain if the previous one has been silent > 1.5s
                            if ((qpcTick - _lastTick) * invFreqMs < 1500.0)
                                return (false, default, 0, 0);
                            _lastSwapChain = swapChain;
                        }
                    }
                }
                else if (_hasPrimaryStream && (qpcTick - _lastPrimaryTick) * invFreqMs < 1500.0)
                {
                    return (false, default, 0, 0);
                }

                if (_lastTick <= 0)
                {
                    _lastTick = qpcTick;
                    _lastSwapChain = swapChain;
                    return (false, default, 0, 0);
                }

                long dtTicks = qpcTick - _lastTick;
                _lastTick = qpcTick;
                if (dtTicks <= 0) return (false, default, 0, 0);

                double dtMs = dtTicks * invFreqMs;
                // Ignore sub-1.0 ms duplicate micro-events (impossible real frames > 1000 FPS) and idle pauses (> 2.5 s)
                if (dtMs < 1.0 || dtMs > 2500.0)
                {
                    _judderSwingStreak = 0;
                    if (dtMs > 2500.0) _steadyFrameStreak = 0;
                    return (false, default, dtMs, 0);
                }

                double baselineMs = _count > 0 ? (_runningSum / _count) : dtMs;
                // Require >= 12 consecutive steady frames (<= 70 ms) before arming triggers so on-demand UI/Electron
                // apps (browsers, chat windows) that repaint irregularly never generate fake FPS stutters.
                bool ready = _count >= 8 && _steadyFrameStreak >= 12 && baselineMs >= 1.5 && baselineMs <= 120.0;
                bool cooldownPassed = _lastTriggerTick == 0 || (qpcTick - _lastTriggerTick) >= cooldownTicks;

                bool triggered = false;
                double reportedSpikeMs = dtMs;
                StutterTriggerType trigType = isPrimary ? StutterTriggerType.DxgiPresentStutter : StutterTriggerType.KernelFrameStall;

                double vblankFloorMs = Math.Max(10.0, vblankMs * 2.35);
                double dynamicThreshMs = Math.Max(
                    vblankFloorMs,
                    Math.Max(baselineMs * policy.SpikeMultiplier, baselineMs + Math.Max(vblankMs * 1.15, policy.MinDeltaAboveMedianMs)));

                double effectiveThreshold = policy.TriggerMode switch
                {
                    StutterTriggerMode.Static => policy.MinSpikeMs,
                    _ => dynamicThreshMs
                };

                if (ready && cooldownPassed)
                {
                    if (dtMs >= effectiveThreshold)
                    {
                        triggered = true;
                        reportedSpikeMs = dtMs;
                        _lastTriggerTick = qpcTick;
                        _judderSwingStreak = 0;
                    }
                    else if (policy.TriggerMode != StutterTriggerMode.Static && _prevDtMs >= 1.5)
                    {
                        // Cadence variance ("judder") detector: require meaningful visible swing AND peak frame
                        // genuinely exceeding baseline + VBlank margin (never fire on 0.3ms noise!)
                        double judderDeltaMin = Math.Max(5.0, Math.Min(9.0, vblankMs * 0.95));
                        double delta = dtMs - _prevDtMs;
                        int sign = delta >= judderDeltaMin ? 1 : (delta <= -judderDeltaMin ? -1 : 0);
                        double peakSwingMs = Math.Max(dtMs, _prevDtMs);
                        if (sign != 0 && sign == -_prevSwingSign &&
                            Math.Abs(delta) >= baselineMs * 0.65 &&
                            peakSwingMs >= Math.Max(baselineMs * 1.45, baselineMs + judderDeltaMin))
                        {
                            _judderSwingStreak++;
                            if (_judderSwingStreak >= 3)
                            {
                                triggered = true;
                                trigType = StutterTriggerType.FramePacingJudder;
                                reportedSpikeMs = peakSwingMs;
                                _lastTriggerTick = qpcTick;
                                _judderSwingStreak = 0;
                            }
                        }
                        else if (Math.Abs(delta) < judderDeltaMin * 0.45)
                        {
                            _judderSwingStreak = 0;
                        }
                        if (sign != 0) _prevSwingSign = sign;
                    }
                }

                _prevDtMs = dtMs;
                if (dtMs <= 70.0)
                {
                    if (_steadyFrameStreak < 1000) _steadyFrameStreak++;
                }
                else if (dtMs > 180.0)
                {
                    _steadyFrameStreak = 0;
                }

                double quarantineCap = Math.Max(baselineMs * 2.0, baselineMs + vblankMs * 2.0);
                if (!ready || dtMs <= quarantineCap)
                {
                    if (_count == WindowSize)
                    {
                        _runningSum -= _window[_head];
                    }
                    else
                    {
                        _count++;
                    }
                    _window[_head] = dtMs;
                    _runningSum += dtMs;
                    _head = (_head + 1) % WindowSize;
                }

                return (triggered, trigType, reportedSpikeMs, ready ? baselineMs : dtMs);
            }
        }
    }

    private readonly StutterRingSlot[] _ring = new StutterRingSlot[RingCapacity];
    private long _writeCursor = -1;
    private long _totalEventsWritten;

    private readonly FixedInFlightTable _dxgiInFlight = new();
    private readonly FixedInFlightTable _d3d12PsoInFlight = new();

    private readonly long[] _coreLastSwitchQpc = new long[MaxTrackedCores];
    private readonly uint[] _coreLastPid = new uint[MaxTrackedCores];
    private long _lastAnyKernelQpc;

    // Tear-free UTC <-> QPC periodic resynchronization snapshot (protected by seqlock)
    private int _clockSyncSeq;
    private long _clockSyncQpc;
    private long _clockSyncUtcTicks;

    // DWM SCHEDULE_GLITCH 50 ms peak-retaining deduplication state
    private long _lastDwmGlitchQpc;
    private int _dwmDedupPeakDeltaUs;

    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private readonly double _invFreqMs = 1000.0 / Stopwatch.Frequency;
    private readonly double _ticksPerUs = Stopwatch.Frequency / 1_000_000.0;
    private readonly long _burstMinGapTicks = Math.Max(1L, Stopwatch.Frequency / 50L);

    private readonly ConcurrentDictionary<uint, PidPresentTracker> _pidTrackers = new();
    private readonly ConcurrentDictionary<uint, (string Name, bool Ignored, long CheckedTick)> _pidNameCache = new();
    private readonly ConcurrentDictionary<uint, uint> _tidToPid = new();
    private readonly ConcurrentDictionary<uint, long> _lastBurstTickByPid = new();
    private readonly ConcurrentDictionary<uint, List<long>> _recentTriggerTicksByPid = new();
    private readonly ConcurrentDictionary<uint, Queue<HashSet<string>>> _recentHitchProcsByGamePid = new();
    private readonly KernelDriverAddressMap _driverMap = new();

    private readonly object _lifecycleLock = new();
    private readonly object _incidentsLock = new();
    private readonly List<StutterIncidentReport> _incidents = new();
    private readonly DateTime _sessionStartUtc = DateTime.UtcNow;

    private volatile bool _isArmed;
    private volatile bool _disposed;
    private volatile bool _audioDetectionEnabled = true;
    private volatile StutterTelemetryContext _latestContext = new();
    private volatile string _activeGameName = string.Empty;
    private uint _activeGamePid;
    private uint _foregroundPid;
    private long _lastActiveGameTick;
    private long _lastAuxGlitchTriggerTick;
    private int _incidentCounter;
    private double _monitorRefreshHz = 60.0;
    private double _vblankIntervalMs = 16.67;

    /// <summary>When true (default in live mode), only the active foreground window PID can fire stutter triggers so background Electron/browser apps on Monitor 2 never pollute reports.</summary>
    public bool RequireForegroundProcessForTriggers { get; set; } = true;

    // Optional external user-mode flush callback (wired to FrametimeMonitorService.FlushRealtimeBuffers)
    public Action? ExternalUserModeFlushCallback { get; set; }

    // Auxiliary User-Mode ETW session handles (DWM-Core, Audio, D3D12, Disk, Memory, VidMm)
    private EventRecordCallbackDelegate? _auxCallback;
    private ulong _auxSessionHandle;
    private ulong _auxTraceHandle = InvalidProcessTraceHandle;
    private IntPtr _auxLogfilePtr = IntPtr.Zero;
    private IntPtr _auxLoggerNamePtr = IntPtr.Zero;
    private IntPtr _auxFlushPropsPtr = IntPtr.Zero;
    private int _auxFlushPropsSize;
    private Thread? _auxEtwThread;

    // Kernel System Logger ETW session handles (DPC / ISR / CSwitch / Thread + SMI gap)
    private EventRecordCallbackDelegate? _kernelCallback;
    private ulong _kernelSessionHandle;
    private ulong _kernelTraceHandle = InvalidProcessTraceHandle;
    private IntPtr _kernelLogfilePtr = IntPtr.Zero;
    private IntPtr _kernelLoggerNamePtr = IntPtr.Zero;
    private IntPtr _kernelFlushPropsPtr = IntPtr.Zero;
    private int _kernelFlushPropsSize;
    private Thread? _kernelEtwThread;

    // Active 100 ms user-mode ETW flusher + <= 3 s UTC<->QPC clock resync worker
    private CancellationTokenSource? _flushWorkerCts;
    private Thread? _flushWorkerThread;

    /// <summary>Optional override for deterministic unit testing of kernel driver address resolution.</summary>
    public Func<ulong, string>? DriverResolverOverride { get; set; }

    public bool IsArmed => _isArmed;
    public bool IsAuxEtwLive { get; private set; }
    public bool IsKernelEtwLive { get; private set; }
    public bool AudioGlitchDetectionEnabled
    {
        get => _audioDetectionEnabled;
        set => _audioDetectionEnabled = value;
    }
    public double MonitorRefreshHz => _monitorRefreshHz;
    public double VBlankIntervalMs => _vblankIntervalMs;
    public string LastEtwStatus { get; private set; } = "In standby (disattivato)";

    public event EventHandler<StutterIncidentReport>? IncidentCaptured;

    public StutterFlightRecorderService()
    {
        ResyncClockSnapshot();
        RefreshActiveDisplayCadence();
    }

    /// <summary>
    /// Overrides the detected monitor refresh rate &amp; VBlank interval (used by deterministic tests).
    /// </summary>
    public void SetDisplayRefreshOverride(double refreshHz)
    {
        double clamped = Math.Clamp(refreshHz, 30.0, 540.0);
        _monitorRefreshHz = clamped;
        _vblankIntervalMs = Math.Round(1000.0 / clamped, 3);
    }

    /// <summary>
    /// Queries the active foreground window's physical monitor refresh rate (Hz) and VBlank interval (ms)
    /// via Win32 display APIs (MonitorFromWindow + GetMonitorInfoW + EnumDisplaySettingsW).
    /// </summary>
    public (double RefreshHz, double VBlankMs) RefreshActiveDisplayCadence()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd != IntPtr.Zero)
            {
                GetWindowThreadProcessId(hwnd, out uint fgPid);
                if (fgPid > 0) _foregroundPid = fgPid;

                // FIX BUG #7: Do NOT let alt-tabbing to HypeBoost on a 60Hz secondary monitor overwrite
                // the active game's 144Hz/240Hz monitor refresh rate while a game was just active!
                if (fgPid == _selfPid && _activeGamePid != 0 && (Stopwatch.GetTimestamp() - _lastActiveGameTick) <= Stopwatch.Frequency * 30L)
                {
                    return (_monitorRefreshHz, _vblankIntervalMs);
                }
            }

            IntPtr hMon = MonitorFromWindow(hwnd, 2 /*MONITOR_DEFAULTTONEAREST*/);
            if (hMon != IntPtr.Zero)
            {
                var mi = new MONITORINFOEXW { cbSize = Marshal.SizeOf<MONITORINFOEXW>() };
                if (GetMonitorInfoW(hMon, ref mi) && !string.IsNullOrWhiteSpace(mi.szDevice))
                {
                    var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
                    if (EnumDisplaySettingsW(mi.szDevice, -1 /*ENUM_CURRENT_SETTINGS*/, ref dm) &&
                        dm.dmDisplayFrequency >= 30 && dm.dmDisplayFrequency <= 540)
                    {
                        _monitorRefreshHz = dm.dmDisplayFrequency;
                        _vblankIntervalMs = Math.Round(1000.0 / dm.dmDisplayFrequency, 3);
                        return (_monitorRefreshHz, _vblankIntervalMs);
                    }
                }
            }
        }
        catch { }

        return (_monitorRefreshHz, _vblankIntervalMs);
    }

    /// <summary>
    /// Performs a tear-free UTC &lt;-&gt; QPC clock resynchronization snapshot (bounded &lt;= 3 s + flush interval).
    /// </summary>
    public void ResyncClockSnapshot()
    {
        long qpc1 = Stopwatch.GetTimestamp();
        long utcTicks = DateTime.UtcNow.Ticks;
        long qpc2 = Stopwatch.GetTimestamp();
        long midQpc = qpc1 + ((qpc2 - qpc1) >> 1);

        int seq = Volatile.Read(ref _clockSyncSeq);
        Volatile.Write(ref _clockSyncSeq, seq + 1);
        Thread.MemoryBarrier();
        _clockSyncQpc = midQpc;
        _clockSyncUtcTicks = utcTicks;
        Thread.MemoryBarrier();
        Volatile.Write(ref _clockSyncSeq, seq + 2);
    }

    public DateTime ConvertQpcToUtc(long qpcTick)
    {
        long syncQpc, syncUtc;
        for (int tries = 0; tries < 6; tries++)
        {
            int s1 = Volatile.Read(ref _clockSyncSeq);
            if ((s1 & 1) != 0) continue;
            Thread.MemoryBarrier();
            syncQpc = _clockSyncQpc;
            syncUtc = _clockSyncUtcTicks;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref _clockSyncSeq) == s1 && syncQpc > 0)
            {
                long deltaTicks100ns = (long)Math.Round((qpcTick - syncQpc) * (10_000_000.0 / Stopwatch.Frequency));
                long utc = Math.Clamp(syncUtc + deltaTicks100ns, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks);
                return new DateTime(utc, DateTimeKind.Utc);
            }
        }
        return DateTime.UtcNow;
    }

    public double GetClockSyncAgeMs()
    {
        long syncQpc = Volatile.Read(ref _clockSyncQpc);
        if (syncQpc <= 0) return 0;
        return Math.Max(0, (Stopwatch.GetTimestamp() - syncQpc) * _invFreqMs);
    }

    public void SetArmed(bool armed, bool startAuxEtw = true)
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _isArmed = armed;
            if (armed)
            {
                ResyncClockSnapshot();
                RefreshActiveDisplayCadence();
                if (startAuxEtw)
                {
                    _driverMap.RefreshIfStale(force: true);
                    SeedExistingThreadsAndNames();
                    if (!IsAuxEtwLive) StartAuxEtwLocked();
                    if (!IsKernelEtwLive) StartKernelSystemLoggerLocked();
                    StartActiveFlushWorkerLocked();
                    UpdateCombinedStatusLocked();
                }
                else
                {
                    LastEtwStatus = "Armato (modalità simulata/Present-only)";
                }
            }
            else
            {
                StopActiveFlushWorkerLocked();
                StopAuxEtwLocked();
                StopKernelSystemLoggerLocked();
                LastEtwStatus = "In standby (disattivato)";
            }
        }
    }

    private void StartActiveFlushWorkerLocked()
    {
        if (_flushWorkerThread != null && _flushWorkerThread.IsAlive) return;
        _flushWorkerCts = new CancellationTokenSource();
        var ct = _flushWorkerCts.Token;
        _flushWorkerThread = new Thread(() =>
        {
            long lastResyncQpc = Stopwatch.GetTimestamp();
            long lastDisplayQpc = lastResyncQpc;
            while (!ct.IsCancellationRequested && !_disposed)
            {
                try
                {
                    var policy = Policy;
                    int flushMs = policy.FlushIntervalMs; // Default: 100 ms
                    if (ct.WaitHandle.WaitOne(flushMs)) break;

                    // Active 100 ms flush on user-mode ETW sessions ONLY (kernel logger batches passively at 1s!)
                    FlushAuxRealtimeBuffers();
                    ExternalUserModeFlushCallback?.Invoke();

                    long now = Stopwatch.GetTimestamp();
                    double sinceResyncMs = (now - lastResyncQpc) * _invFreqMs;
                    if (sinceResyncMs >= policy.ClockResyncIntervalMs)
                    {
                        ResyncClockSnapshot();
                        lastResyncQpc = now;
                    }

                    // Refresh foreground PID & active display Hz every 500 ms so background apps on Monitor 2 never hijack triggers!
                    if ((now - lastDisplayQpc) * _invFreqMs >= 500.0)
                    {
                        RefreshActiveDisplayCadence();
                        lastDisplayQpc = now;
                    }
                }
                catch { }
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "HypeBoost.StutterFlush"
        };
        _flushWorkerThread.Start();
    }

    private void StopActiveFlushWorkerLocked()
    {
        try { _flushWorkerCts?.Cancel(); } catch { }
        try
        {
            if (_flushWorkerThread != null && _flushWorkerThread.IsAlive)
                _flushWorkerThread.Join(500);
        }
        catch { }
        _flushWorkerThread = null;
        try { _flushWorkerCts?.Dispose(); } catch { }
        _flushWorkerCts = null;
    }

    private void UpdateCombinedStatusLocked()
    {
        if (IsKernelEtwLive && IsAuxEtwLive)
            LastEtwStatus = $"Dashcam ETW Full Kernel ({_monitorRefreshHz:F0}Hz / {_vblankIntervalMs:F2}ms • 100ms Flush • DPC .sys + CSwitch .exe + D3D12 PSO + DWM + Audio + SMI)";
        else if (IsKernelEtwLive)
            LastEtwStatus = $"Dashcam ETW Kernel ({_monitorRefreshHz:F0}Hz • DPC .sys + CSwitch .exe + SMI + Present)";
        else if (IsAuxEtwLive)
            LastEtwStatus = $"Dashcam ETW Live ({_monitorRefreshHz:F0}Hz • DXGI + D3D12 + DWM + Audio + Disk + VidMm)";
        else
            LastEtwStatus = "Present + Telemetria attivi (avvia come Amministratore per Kernel ETW completo)";
    }

    public void RefreshProcessNameCache(IEnumerable<(uint Pid, string ProcessName)> runningProcesses)
    {
        long now = Stopwatch.GetTimestamp();
        foreach (var (pid, procName) in runningProcesses)
        {
            if (pid <= 4 || string.IsNullOrWhiteSpace(procName)) continue;
            _pidNameCache[pid] = (procName, IgnoredShellProcesses.Contains(procName), now);
        }
    }

    public void RegisterProcessName(uint pid, string processName)
    {
        if (pid == 0 || string.IsNullOrWhiteSpace(processName)) return;
        _pidNameCache[pid] = (processName, IgnoredShellProcesses.Contains(processName), Stopwatch.GetTimestamp());
    }

    public sealed class BackgroundProcessSampler
    {
        private readonly Dictionary<int, (TimeSpan CpuTime, long SampleTick)> _prevCpu = new();
        private readonly int _cpuCount = Math.Max(1, Environment.ProcessorCount);

        public (string TopBgName, double TopBgCpuPct, List<(uint Pid, string Name)> Snapshot) Sample(string? activeGameProcessName)
        {
            long now = Stopwatch.GetTimestamp();
            double invFreqSec = 1.0 / Stopwatch.Frequency;
            string topName = string.Empty;
            double topCpuPct = 0.0;
            var snapshot = new List<(uint Pid, string Name)>();
            var alivePids = new HashSet<int>();
            int selfPid = Environment.ProcessId;

            Process[] procs;
            try { procs = Process.GetProcesses(); }
            catch { return (string.Empty, 0, snapshot); }

            try
            {
                foreach (var p in procs)
                {
                    try
                    {
                        int pid = p.Id;
                        if (pid <= 4) continue;
                        alivePids.Add(pid);
                        string name = p.ProcessName ?? string.Empty;
                        if (string.IsNullOrEmpty(name)) continue;

                        snapshot.Add(((uint)pid, name));

                        bool isGame = !string.IsNullOrWhiteSpace(activeGameProcessName) &&
                                      name.Equals(activeGameProcessName, StringComparison.OrdinalIgnoreCase);

                        if (isGame || pid == selfPid || IgnoredShellProcesses.Contains(name))
                            continue;

                        TimeSpan totalCpu = p.TotalProcessorTime;
                        if (_prevCpu.TryGetValue(pid, out var prev))
                        {
                            double dtWallSec = (now - prev.SampleTick) * invFreqSec;
                            if (dtWallSec >= 0.4)
                            {
                                double dtCpuSec = (totalCpu - prev.CpuTime).TotalSeconds;
                                double pct = Math.Clamp((dtCpuSec / (dtWallSec * _cpuCount)) * 100.0, 0.0, 100.0);
                                if (pct > topCpuPct)
                                {
                                    topCpuPct = pct;
                                    topName = name;
                                }
                            }
                        }
                        _prevCpu[pid] = (totalCpu, now);
                    }
                    catch { }
                }

                if (_prevCpu.Count > alivePids.Count + 32)
                {
                    foreach (int stale in _prevCpu.Keys.Where(k => !alivePids.Contains(k)).ToList())
                    {
                        _prevCpu.Remove(stale);
                    }
                }
            }
            finally
            {
                foreach (var p in procs) { try { p.Dispose(); } catch { } }
            }

            return (topName, Math.Round(topCpuPct, 1), snapshot);
        }
    }

    public void UpdateTelemetryContext(StutterTelemetryContext context, string? activeGameProcessName = null)
    {
        if (context == null || _disposed) return;
        _latestContext = context;
        if (!string.IsNullOrWhiteSpace(activeGameProcessName) && activeGameProcessName != "-")
        {
            _activeGameName = activeGameProcessName;
            _lastActiveGameTick = Stopwatch.GetTimestamp();
        }

        if (_isArmed)
        {
            WriteRingSlot(
                Stopwatch.GetTimestamp(),
                _activeGamePid,
                tid: 0,
                eventId: 0,
                StutterEventKind.TelemetryContext,
                flags: context.HasVramSpilloverWarning ? (byte)1 : (byte)0,
                value1: (int)Math.Clamp(Math.Round(context.CpuAvgLoadPct), 0, 100),
                value2: Math.Clamp(context.VramSpilloverMB, 0, 65535),
                auxId: (ulong)Math.Clamp(context.GpuLoadPct, 0, 100));
        }
    }

    /// <summary>
    /// Zero-allocation three-tier presentation callback wired to <see cref="FrametimeMonitorService.OnRawPresentationEvent"/>:
    /// tier 1 = DXGI Present Start, tier 2 = DXGI Present Stop (CPU submit latency), tier 3 = D3D9 Present Start,
    /// tier 4 = DxgKrnl Present_Info, tier 5 = DxgKrnl MMIOFlip/Flip (hardware flip completion).
    /// </summary>
    public void OnRawPresentationEvent(uint pid, uint tid, long qpcTick, byte tier, ushort eventId, ulong swapChain)
    {
        if (!_isArmed || _disposed || pid == 0 || pid == _selfPid || qpcTick <= 0) return;

        // Tier 2: DXGI Present Stop -> pair with Present Start via zero-alloc FixedInFlightTable!
        if (tier == 2)
        {
            ulong key = ((ulong)pid << 32) | tid;
            if (_dxgiInFlight.TryComplete(key, qpcTick, out long submitTicks, out ulong sc))
            {
                int submitUs = (int)(submitTicks / _ticksPerUs);
                if (submitUs >= 1000 && submitUs <= 5_000_000) // >= 1.0 ms CPU Present submission stall
                {
                    WriteRingSlot(qpcTick, pid, tid, eventId, StutterEventKind.DxgiPresentSubmitLatency,
                        flags: 0, value1: submitUs, value2: 0, auxId: sc, durationQpc: submitTicks);
                }
            }
            return;
        }

        // Tier 1 hardware completion: DxgKrnl MMIOFlip / Flip
        if (tier == 5)
        {
            WriteRingSlot(qpcTick, pid, tid, eventId, StutterEventKind.DxgKrnlMmioFlip,
                flags: 0, value1: 0, value2: 0, auxId: swapChain);
            return;
        }

        // Record DXGI Present Start in FixedInFlightTable for CPU submission latency tracking
        if (tier == 1)
        {
            _dxgiInFlight.Begin(((ulong)pid << 32) | tid, qpcTick, swapChain);
        }

        bool isPrimary = tier is 1 or 3;
        var policy = Policy;
        long cooldownTicks = (long)(Stopwatch.Frequency * (policy.CooldownMs / 1000.0));
        var tracker = _pidTrackers.GetOrAdd(pid, static _ => new PidPresentTracker());
        var (triggered, trigType, dtMs, baselineMs) = tracker.Observe(qpcTick, isPrimary, swapChain, policy, _vblankIntervalMs, cooldownTicks, _invFreqMs);

        var kind = tier == 1 ? StutterEventKind.DxgiPresent : (tier == 3 ? StutterEventKind.D3d9Present : StutterEventKind.DxgKrnlPresent);
        WriteRingSlot(
            qpcTick,
            pid,
            tid,
            eventId,
            kind,
            flags: triggered ? (byte)1 : (byte)0,
            value1: (int)Math.Clamp(Math.Round(dtMs * 10.0), 0, 1_000_000),
            value2: (int)Math.Clamp(Math.Round(baselineMs * 10.0), 0, 100_000),
            auxId: swapChain);

        if (!triggered) return;

        // FIX BUG #2: Only trigger stutter incidents for the active foreground window process!
        // Background Electron/browser windows on Monitor 2 (e.g. ChatGPT, Chrome, Discord) must NEVER
        // fire false stutters or steal _activeGamePid from the running 3D game!
        uint fgPid = _foregroundPid;
        if (RequireForegroundProcessForTriggers && fgPid != 0 && pid != fgPid)
            return;

        var (procName, ignored) = ResolveProcessInfo(pid, qpcTick);
        if (ignored) return;

        _activeGamePid = pid;
        _activeGameName = procName;
        _lastActiveGameTick = qpcTick;

        int postMs = policy.PostWindowMs;
        int preMs = policy.PreWindowMs;
        _ = Task.Run(async () =>
        {
            try
            {
                if (postMs > 0) await Task.Delay(postMs).ConfigureAwait(false);
                if (_disposed) return;
                // On-demand flush of both user-mode AND passive kernel logger right when a trigger fires!
                FlushAuxRealtimeBuffers();
                FlushKernelRealtimeBuffers();
                CaptureAndCorrelateWindow(pid, procName, trigType, qpcTick, dtMs, baselineMs, preMs, postMs);
            }
            catch { }
        });
    }

    public StutterIncidentReport? FeedPresentTickSynchronous(
        uint pid,
        string processName,
        long qpcTick,
        bool isPrimary = true,
        ulong swapChain = 1)
    {
        if (!_isArmed || _disposed || pid == 0 || qpcTick <= 0) return null;
        _pidNameCache[pid] = (processName, false, qpcTick);
        _activeGamePid = pid;
        _activeGameName = processName;
        _lastActiveGameTick = qpcTick;

        var policy = Policy;
        long cooldownTicks = (long)(Stopwatch.Frequency * (policy.CooldownMs / 1000.0));
        var tracker = _pidTrackers.GetOrAdd(pid, static _ => new PidPresentTracker());
        var (triggered, trigType, dtMs, baselineMs) = tracker.Observe(qpcTick, isPrimary, swapChain, policy, _vblankIntervalMs, cooldownTicks, _invFreqMs);

        WriteRingSlot(
            qpcTick,
            pid,
            tid: 0,
            eventId: isPrimary ? (ushort)42 : (ushort)184,
            kind: isPrimary ? StutterEventKind.DxgiPresent : StutterEventKind.DxgKrnlPresent,
            flags: triggered ? (byte)1 : (byte)0,
            value1: (int)Math.Clamp(Math.Round(dtMs * 10.0), 0, 1_000_000),
            value2: (int)Math.Clamp(Math.Round(baselineMs * 10.0), 0, 100_000),
            auxId: swapChain);

        if (!triggered) return null;
        return CaptureAndCorrelateWindow(pid, processName, trigType, qpcTick, dtMs, baselineMs, policy.PreWindowMs, policy.PostWindowMs);
    }

    public void InjectRingEvent(
        long qpcTick,
        uint pid,
        StutterEventKind kind,
        ushort eventId = 0,
        byte flags = 0,
        int value1 = 0,
        int value2 = 0,
        ulong auxId = 0,
        uint tid = 0,
        long durationQpc = 0)
    {
        if (_disposed || qpcTick <= 0) return;
        WriteRingSlot(qpcTick, pid, tid, eventId, kind, flags, value1, value2, auxId, durationQpc);
    }

    /// <summary>
    /// Evaluates whether a Microsoft-Windows-Audio/GlitchDetection event (Channel 20, IDs 26–49) should
    /// trigger a stutter report (KS render 36,37,38,44,48,49 or target-process overread 31,32) vs log-only (e.g. 41/capture).
    /// </summary>
    public static bool IsTriggeringAudioGlitchEvent(ushort eventId, uint eventPid, uint activeGamePid)
    {
        if (eventId is 36 or 37 or 38 or 44 or 48 or 49) return true; // Hardware / KS render underrun/glitch
        if ((eventId == 31 || eventId == 32) && activeGamePid != 0 && eventPid == activeGamePid) return true; // Target-process render overread
        return false; // Other IDs in 26..49 (e.g. capture/mic or closing marker 41) are log-only
    }

    /// <summary>
    /// Evaluates 50 ms peak-retaining deduplication for Dwm-Core SCHEDULE_GLITCH (Task 17, Event ID 24).
    /// Returns true if this glitch is deduplicated into the previous active 50 ms burst.
    /// </summary>
    public bool ProcessDwmScheduleGlitch(long qpcTick, uint pid, int glitchDeltaUs, out bool deduplicated)
    {
        var policy = Policy;
        long dedupTicks = (long)(Stopwatch.Frequency * (policy.DwmDedupWindowMs / 1000.0));
        long prev = Volatile.Read(ref _lastDwmGlitchQpc);

        if (prev > 0 && (qpcTick - prev) <= dedupTicks)
        {
            if (glitchDeltaUs > _dwmDedupPeakDeltaUs) _dwmDedupPeakDeltaUs = glitchDeltaUs;
            WriteRingSlot(qpcTick, pid, tid: 0, eventId: 24, StutterEventKind.DwmGlitchDeduplicated,
                flags: 0, value1: _dwmDedupPeakDeltaUs, value2: glitchDeltaUs, auxId: 0);
            deduplicated = true;
            return false;
        }

        Volatile.Write(ref _lastDwmGlitchQpc, qpcTick);
        _dwmDedupPeakDeltaUs = glitchDeltaUs;
        WriteRingSlot(qpcTick, pid, tid: 0, eventId: 24, StutterEventKind.DwmGlitch,
            flags: 1, value1: glitchDeltaUs, value2: 0, auxId: 0);
        deduplicated = false;
        return true;
    }

    public StutterIncidentReport? TriggerAuxiliaryGlitchSynchronous(
        StutterTriggerType triggerType,
        long qpcTick,
        uint pid,
        string processName,
        double estimatedGlitchMs = 33.3,
        double baselineMs = 8.3)
    {
        if (!_isArmed || _disposed) return null;
        var policy = Policy;
        return CaptureAndCorrelateWindow(pid, processName, triggerType, qpcTick, estimatedGlitchMs, baselineMs, policy.PreWindowMs, policy.PostWindowMs);
    }

    public static (bool IsPeriodic, double PeriodMs) DetectPeriodicCadence(IReadOnlyList<long> recentTriggerTicks, double invFreqMs)
    {
        if (recentTriggerTicks == null || recentTriggerTicks.Count < 4)
            return (false, 0);

        var intervals = new List<double>(recentTriggerTicks.Count - 1);
        for (int i = 1; i < recentTriggerTicks.Count; i++)
        {
            double dtMs = (recentTriggerTicks[i] - recentTriggerTicks[i - 1]) * invFreqMs;
            if (dtMs >= 250.0 && dtMs <= 10500.0)
            {
                intervals.Add(dtMs);
            }
        }

        if (intervals.Count < 3) return (false, 0);

        int start = Math.Max(0, intervals.Count - 6);
        var recent = intervals.GetRange(start, intervals.Count - start);
        var sorted = new List<double>(recent);
        sorted.Sort();
        double median = sorted[sorted.Count / 2];
        if (median < 250.0) return (false, 0);

        int matching = 0;
        double sumMatching = 0;
        for (int i = 0; i < recent.Count; i++)
        {
            double ratio = Math.Abs(recent[i] - median) / median;
            if (ratio <= 0.16)
            {
                matching++;
                sumMatching += recent[i];
            }
        }

        if (matching >= 3)
        {
            return (true, Math.Round(sumMatching / matching, 0));
        }

        return (false, 0);
    }

    private (bool IsPeriodic, double PeriodMs) RecordTriggerAndCheckCadence(uint pid, long triggerTick)
    {
        var list = _recentTriggerTicksByPid.GetOrAdd(pid, static _ => new List<long>(16));
        lock (list)
        {
            list.Add(triggerTick);
            if (list.Count > 16) list.RemoveAt(0);
            return DetectPeriodicCadence(list, _invFreqMs);
        }
    }

    private Dictionary<string, int> RecordAndQueryProcessRecurrence(uint gamePid, IEnumerable<string> activeWindowProcesses)
    {
        var history = _recentHitchProcsByGamePid.GetOrAdd(gamePid, static _ => new Queue<HashSet<string>>(10));
        var currentSet = new HashSet<string>(activeWindowProcesses.Where(s => !string.IsNullOrWhiteSpace(s)), StringComparer.OrdinalIgnoreCase);

        lock (history)
        {
            history.Enqueue(currentSet);
            while (history.Count > 8) history.Dequeue();

            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var pastSet in history)
            {
                foreach (var p in pastSet)
                {
                    counts[p] = counts.TryGetValue(p, out int c) ? c + 1 : 1;
                }
            }
            return counts;
        }
    }

    private void WriteRingSlot(
        long qpcTick,
        uint pid,
        uint tid,
        ushort eventId,
        StutterEventKind kind,
        byte flags,
        int value1,
        int value2,
        ulong auxId,
        long durationQpc = 0,
        long payload1 = 0)
    {
        long cursor = Interlocked.Increment(ref _writeCursor);
        int idx = (int)(cursor & RingMask);

        int seq = Volatile.Read(ref _ring[idx].Sequence);
        Volatile.Write(ref _ring[idx].Sequence, seq + 1);
        Thread.MemoryBarrier();

        _ring[idx].Pid = pid;
        _ring[idx].QpcTick = qpcTick;
        _ring[idx].DurationOrDeltaQpc = durationQpc;
        _ring[idx].AuxId = auxId;
        _ring[idx].ThreadId = tid;
        _ring[idx].EventId = eventId;
        _ring[idx].Kind = (byte)kind;
        _ring[idx].Flags = flags;
        _ring[idx].Value1 = value1;
        _ring[idx].Value2 = value2;
        _ring[idx].Payload1 = payload1;
        _ring[idx].Payload2 = 0;

        Thread.MemoryBarrier();
        Volatile.Write(ref _ring[idx].Sequence, seq + 2);
        Interlocked.Increment(ref _totalEventsWritten);
    }

    public List<StutterRingSlot> SnapshotRingWindow(long startTick, long endTick)
    {
        long written = Volatile.Read(ref _totalEventsWritten);
        int toScan = (int)Math.Min(written, RingCapacity);
        long latestCursor = Volatile.Read(ref _writeCursor);
        var result = new List<StutterRingSlot>(Math.Min(toScan, 256));

        for (int i = 0; i < toScan; i++)
        {
            long pos = latestCursor - i;
            if (pos < 0) break;
            int idx = (int)(pos & RingMask);

            StutterRingSlot copy;
            int retries = 0;
            while (true)
            {
                int s1 = Volatile.Read(ref _ring[idx].Sequence);
                if ((s1 & 1) != 0)
                {
                    if (++retries > 4) { copy = default; break; }
                    continue;
                }
                Thread.MemoryBarrier();
                copy = _ring[idx];
                Thread.MemoryBarrier();
                int s2 = Volatile.Read(ref _ring[idx].Sequence);
                if (s1 == s2) break;
                if (++retries > 4) { copy = default; break; }
            }

            if (copy.Kind == (byte)StutterEventKind.None || copy.QpcTick <= 0) continue;
            if (copy.QpcTick >= startTick && copy.QpcTick <= endTick)
            {
                result.Add(copy);
            }
            else if (copy.QpcTick < startTick && i > 128)
            {
                break;
            }
        }

        result.Sort(static (a, b) => a.QpcTick.CompareTo(b.QpcTick));
        return result;
    }

    private string ResolveDriverForAddress(ulong addr)
    {
        if (addr == 0) return string.Empty;
        if (DriverResolverOverride != null) return DriverResolverOverride(addr);
        _driverMap.RefreshIfStale(force: false);
        return _driverMap.ResolveDriverName(addr);
    }

    private string ResolvePidNameQuick(uint pid, long nowQpc)
    {
        if (pid == 0) return string.Empty;
        if (pid == 4) return "System";
        var (name, _) = ResolveProcessInfo(pid, nowQpc);
        return name;
    }

    private StutterIncidentReport CaptureAndCorrelateWindow(
        uint pid,
        string procName,
        StutterTriggerType triggerType,
        long triggerTick,
        double spikeMs,
        double baselineMs,
        int preMs,
        int postMs)
    {
        long preTicks = (long)(Stopwatch.Frequency * (preMs / 1000.0));
        long postTicks = (long)(Stopwatch.Frequency * (postMs / 1000.0));
        var slots = SnapshotRingWindow(triggerTick - preTicks, triggerTick + postTicks);
        var ctx = _latestContext;
        var (isPeriodic, periodMs) = RecordTriggerAndCheckCadence(pid, triggerTick);

        var observedBgNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long audiodgBurstUs = 0;
        int audiodgPreempts = 0;
        for (int i = 0; i < slots.Count; i++)
        {
            var k = (StutterEventKind)slots[i].Kind;
            if (k is StutterEventKind.ThreadPreemption or StutterEventKind.BackgroundCpuBurst &&
                slots[i].Pid > 4 && slots[i].Pid != pid)
            {
                string n = ResolvePidNameQuick(slots[i].Pid, triggerTick);
                if (string.IsNullOrEmpty(n) || IgnoredShellProcesses.Contains(n) ||
                    n.Equals(procName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (n.Equals("audiodg", StringComparison.OrdinalIgnoreCase))
                {
                    if (k == StutterEventKind.BackgroundCpuBurst) audiodgBurstUs += Math.Max(300, slots[i].Value1);
                    else audiodgPreempts++;
                    continue;
                }

                observedBgNames.Add(n);
            }
        }
        // Only treat Windows' mandatory WASAPI audio mixer (audiodg) as a background suspect if it exhibits extreme CPU/preemption spikes
        if (audiodgBurstUs >= 25_000 || audiodgPreempts >= 25)
        {
            observedBgNames.Add("audiodg");
        }
        var recurrenceMap = RecordAndQueryProcessRecurrence(pid, observedBgNames);
        DateTime eventUtc = ConvertQpcToUtc(triggerTick);

        var report = CorrelateCapturedWindow(
            pid,
            procName,
            triggerType,
            triggerTick,
            spikeMs,
            baselineMs,
            preMs,
            postMs,
            slots,
            ctx,
            _invFreqMs,
            Interlocked.Increment(ref _incidentCounter),
            resolveDriver: ResolveDriverForAddress,
            resolvePidName: p => ResolvePidNameQuick(p, triggerTick),
            isPeriodicCadence: isPeriodic,
            detectedPeriodMs: periodMs,
            processRecurrenceCounts: recurrenceMap,
            monitorRefreshHz: _monitorRefreshHz,
            vblankIntervalMs: _vblankIntervalMs,
            timestampUtcOverride: eventUtc);

        int maxIncidents = Policy.MaxIncidents;
        lock (_incidentsLock)
        {
            _incidents.Insert(0, report);
            if (_incidents.Count > maxIncidents)
            {
                _incidents.RemoveRange(maxIncidents, _incidents.Count - maxIncidents);
            }
        }

        IncidentCaptured?.Invoke(this, report);
        return report;
    }

    public static StutterIncidentReport CorrelateCapturedWindow(
        uint pid,
        string processName,
        StutterTriggerType triggerType,
        long triggerTick,
        double spikeMs,
        double baselineMs,
        int preMs,
        int postMs,
        IReadOnlyList<StutterRingSlot> windowSlots,
        StutterTelemetryContext ctx,
        double invFreqMs,
        int sequenceId,
        Func<ulong, string>? resolveDriver = null,
        Func<uint, string>? resolvePidName = null,
        bool isPeriodicCadence = false,
        double detectedPeriodMs = 0,
        IReadOnlyDictionary<string, int>? processRecurrenceCounts = null,
        double monitorRefreshHz = 60.0,
        double vblankIntervalMs = 16.67,
        DateTime? timestampUtcOverride = null)
    {
        int presentCnt = 0, mmioFlipCnt = 0, psoCnt = 0, pagingCnt = 0, dwmCnt = 0, dwmDedupCnt = 0;
        int audioCnt = 0, diskCnt = 0, hardFaultCnt = 0, dpcCnt = 0, smiCnt = 0;
        int preemptCnt = 0, burstCnt = 0;
        int maxDpcUs = 0, maxPsoUs = 0, maxDxgiSubmitUs = 0, maxSmiUs = 0;
        string topDpcDriver = string.Empty;

        var preemptCountsByProc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var burstUsByProc = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var dpcMaxUsByDriver = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < windowSlots.Count; i++)
        {
            var s = windowSlots[i];
            switch ((StutterEventKind)s.Kind)
            {
                case StutterEventKind.DxgiPresent:
                case StutterEventKind.D3d9Present:
                case StutterEventKind.DxgKrnlPresent:
                    presentCnt++;
                    break;
                case StutterEventKind.DxgKrnlMmioFlip:
                    mmioFlipCnt++;
                    break;
                case StutterEventKind.DxgiPresentSubmitLatency:
                    if (s.Value1 > maxDxgiSubmitUs) maxDxgiSubmitUs = s.Value1;
                    break;
                case StutterEventKind.D3d12PsoCreate:
                    psoCnt++;
                    if (s.Value1 > maxPsoUs) maxPsoUs = s.Value1;
                    break;
                case StutterEventKind.DxgKrnlPagingOrSync:
                    pagingCnt++;
                    break;
                case StutterEventKind.DwmGlitch:
                    dwmCnt++;
                    break;
                case StutterEventKind.DwmGlitchDeduplicated:
                    dwmDedupCnt++;
                    break;
                case StutterEventKind.AudioGlitch:
                    audioCnt++;
                    break;
                case StutterEventKind.DiskIo:
                    diskCnt++;
                    break;
                case StutterEventKind.HardPageFault:
                    hardFaultCnt++;
                    break;
                case StutterEventKind.HardwareSmiStall:
                    smiCnt++;
                    if (s.Value1 > maxSmiUs) maxSmiUs = s.Value1;
                    break;
                case StutterEventKind.KernelDpcIsr:
                    dpcCnt++;
                    string drv = resolveDriver != null && s.AuxId != 0 ? resolveDriver(s.AuxId) : string.Empty;
                    if (!string.IsNullOrEmpty(drv))
                    {
                        if (!dpcMaxUsByDriver.TryGetValue(drv, out int prevUs) || s.Value1 > prevUs)
                            dpcMaxUsByDriver[drv] = s.Value1;
                    }
                    if (s.Value1 >= maxDpcUs)
                    {
                        maxDpcUs = s.Value1;
                        if (!string.IsNullOrEmpty(drv)) topDpcDriver = drv;
                    }
                    break;
                case StutterEventKind.ThreadPreemption:
                    if (s.Pid == pid) break; // Never blame the target game for preempting itself!
                    preemptCnt++;
                    string pName = resolvePidName != null && s.Pid > 0 ? resolvePidName(s.Pid) : $"PID {s.Pid}";
                    if (!string.IsNullOrEmpty(pName) && !IgnoredShellProcesses.Contains(pName) &&
                        !pName.Equals(processName, StringComparison.OrdinalIgnoreCase))
                    {
                        preemptCountsByProc[pName] = preemptCountsByProc.TryGetValue(pName, out int c1) ? c1 + 1 : 1;
                    }
                    break;
                case StutterEventKind.BackgroundCpuBurst:
                    if (s.Pid == pid) break; // Never blame the target game for its own CPU bursts!
                    burstCnt++;
                    string bName = resolvePidName != null && s.Pid > 0 ? resolvePidName(s.Pid) : $"PID {s.Pid}";
                    if (!string.IsNullOrEmpty(bName) && !IgnoredShellProcesses.Contains(bName) &&
                        !bName.Equals(processName, StringComparison.OrdinalIgnoreCase))
                    {
                        long addUs = Math.Max(300, s.Value1);
                        burstUsByProc[bName] = burstUsByProc.TryGetValue(bName, out long prevB) ? prevB + addUs : addUs;
                    }
                    break;
            }
        }

        // Suppress normal baseline Windows Audio Engine (audiodg) mixing (~1-5ms continuous during any game)
        // unless audiodg genuinely causes heavy >=25ms CPU burst or >=25 direct preemptions.
        static bool IsNormalAudioMixerBaseline(string name, int preempts, double burstMs)
            => name.Equals("audiodg", StringComparison.OrdinalIgnoreCase) && preempts < 25 && burstMs < 25.0;

        string topPreemptingProc = string.Empty;
        int topPreemptCount = 0;
        foreach (var kv in preemptCountsByProc)
        {
            double bMs = (burstUsByProc.TryGetValue(kv.Key, out long buCheck) ? buCheck : 0) / 1000.0;
            if (IsNormalAudioMixerBaseline(kv.Key, kv.Value, bMs)) continue;
            if (kv.Value > topPreemptCount)
            {
                topPreemptCount = kv.Value;
                topPreemptingProc = kv.Key;
            }
        }

        string topWindowBgProc = string.Empty;
        double topWindowBgScore = 0;
        double topWindowBgBurstMs = 0;
        int topWindowBgRecurrence = 0;

        var allWindowBgProcs = new HashSet<string>(preemptCountsByProc.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var k in burstUsByProc.Keys) allWindowBgProcs.Add(k);

        foreach (var proc in allWindowBgProcs)
        {
            int pPreempt = preemptCountsByProc.TryGetValue(proc, out int pr) ? pr : 0;
            long pBurstUs = burstUsByProc.TryGetValue(proc, out long bu) ? bu : 0;
            double burstMs = pBurstUs / 1000.0;
            if (IsNormalAudioMixerBaseline(proc, pPreempt, burstMs)) continue;

            int pRecurrence = processRecurrenceCounts != null && processRecurrenceCounts.TryGetValue(proc, out int rc) ? rc : 1;

            double score = pPreempt * 18.0 + burstMs * 4.5 + (pRecurrence >= 2 ? (pRecurrence - 1) * 22.0 : 0.0);
            if (score > topWindowBgScore)
            {
                topWindowBgScore = score;
                topWindowBgProc = proc;
                topWindowBgBurstMs = burstMs;
                topWindowBgRecurrence = pRecurrence;
            }
        }

        int gpuClockDrop = (ctx.GpuTargetMaxClockMHz > 500 && ctx.GpuClockMHz > 300)
            ? Math.Max(0, ctx.GpuTargetMaxClockMHz - ctx.GpuClockMHz)
            : 0;

        var metrics = new StutterWindowMetrics
        {
            TotalEventsInWindow = windowSlots.Count,
            PresentEvents = presentCnt,
            MmioFlipEvents = mmioFlipCnt,
            MaxDxgiSubmitLatencyMs = Math.Round(maxDxgiSubmitUs / 1000.0, 2),
            D3d12PsoEvents = psoCnt,
            MaxD3d12PsoMs = Math.Round(maxPsoUs / 1000.0, 2),
            DxgKrnlPagingEvents = pagingCnt,
            DwmGlitchEvents = dwmCnt,
            DwmGlitchDeduplicatedEvents = dwmDedupCnt,
            AudioGlitchEvents = audioCnt,
            DiskIoEvents = diskCnt,
            HardPageFaultEvents = hardFaultCnt,
            KernelDpcIsrEvents = dpcCnt,
            MaxDpcIsrUs = maxDpcUs,
            TopDpcDriverName = topDpcDriver,
            HardwareSmiStallEvents = smiCnt,
            MaxHardwareSmiMs = Math.Round(maxSmiUs / 1000.0, 2),
            ThreadPreemptionEvents = preemptCnt,
            PreemptingProcessName = topPreemptingProc,
            BackgroundBurstEvents = burstCnt,
            TopBackgroundBurstMs = Math.Round(topWindowBgBurstMs, 2),
            TopWindowBackgroundProcessName = topWindowBgProc,
            RecurringHitchMatches = topWindowBgRecurrence,
            IsPeriodicCadence = isPeriodicCadence,
            DetectedPeriodMs = detectedPeriodMs,
            VramSpilloverMB = ctx.VramSpilloverMB,
            CpuAvgLoadPct = Math.Round(ctx.CpuAvgLoadPct, 1),
            HottestCoreLoadPct = Math.Round(ctx.HottestCoreLoadPct, 1),
            GpuLoadPct = ctx.GpuLoadPct,
            GpuClockDropMHz = gpuClockDrop,
            CpuTempC = Math.Round(ctx.CpuTempC, 1),
            GpuHotspotTempC = Math.Round(ctx.GpuHotspotTempC, 1),
            TopBackgroundProcess = ctx.TopBackgroundProcessName ?? string.Empty,
            TopBackgroundCpuPct = Math.Round(ctx.TopBackgroundProcessCpuPct, 1)
        };

        var rawScores = new List<(StutterRootCauseCategory Cat, double Weight, string Title, string ShortTag, string Evidence, string Fix, string Hex)>();

        // 0. Hardware / SMI Firmware Stall (CPU execution paused across all cores by BIOS/SMM!)
        if (smiCnt > 0 || maxSmiUs >= 3500)
        {
            double smiMs = maxSmiUs / 1000.0;
            double w = 52.0 + Math.Min(42.0, smiMs * 4.5 + smiCnt * 10.0);
            rawScores.Add((
                StutterRootCauseCategory.HardwareSmiStall, w,
                "Stall Firmware / Hardware SMI", "SMI",
                $"Pausa di esecuzione firmware/SMM su tutti i core: {smiMs:F2} ms ({smiCnt}× nella finestra, VBlank {vblankIntervalMs:F2} ms).",
                "Aggiorna BIOS AGESA, disattiva fTPM/polling sensori EC da BIOS o utility motherboard/RGB che interrogano SMM/EC.",
                "#E05D66"));
        }

        // 1. Real D3D12 Pipeline State Creation (ETW Microsoft-Windows-Direct3D12) OR high-CPU heuristic
        if (psoCnt > 0)
        {
            double psoMs = maxPsoUs / 1000.0;
            double w = 54.0 + Math.Min(40.0, psoMs * 2.0 + psoCnt * 8.0);
            rawScores.Add((
                StutterRootCauseCategory.ShaderOrPsoCompilation, w,
                "Compilazione Shader / D3D12 PSO (ETW)", "D3D12 PSO",
                $"{psoCnt} chiamate D3D12CreatePipelineState nella finestra (picco sincrono {psoMs:F1} ms).",
                "Compilazione shader runtime confermata via ETW D3D12: attendi completamento cache shader o verifica spazio Shader Cache.",
                "#9E7CF0"));
        }

        // 2. Recurring / Periodic Background Process (100% UNIVERSAL — ZERO hardcoded app lists!)
        bool hasRecurringOrPeriodicProcess =
            !string.IsNullOrEmpty(topWindowBgProc) &&
            (topWindowBgRecurrence >= 2 || (isPeriodicCadence && (topWindowBgBurstMs >= 0.5 || preemptCnt > 0)));

        if (hasRecurringOrPeriodicProcess)
        {
            int pPreempt = preemptCountsByProc.TryGetValue(topWindowBgProc, out int pr) ? pr : 0;
            double w = 44.0
                     + Math.Min(32.0, Math.Max(0, topWindowBgRecurrence - 1) * 14.0)
                     + Math.Min(22.0, topWindowBgBurstMs * 3.0 + pPreempt * 8.0)
                     + (isPeriodicCadence ? 24.0 : 0.0)
                     + (dpcCnt > 0 ? 12.0 : 0.0);

            var evParts = new List<string>
            {
                $"Processo '{topWindowBgProc}' attivo nella finestra ({topWindowBgBurstMs:F1} ms CPU, {pPreempt}× preemption)"
            };
            if (topWindowBgRecurrence >= 2) evParts.Add($"presente in {topWindowBgRecurrence} hitch recenti");
            if (isPeriodicCadence) evParts.Add($"cadenza periodica regolare ogni ~{detectedPeriodMs:F0} ms");
            if (!string.IsNullOrEmpty(topDpcDriver)) evParts.Add($"coincide con DPC {topDpcDriver} ({maxDpcUs / 1000.0:F2} ms)");

            rawScores.Add((
                StutterRootCauseCategory.PeriodicBackgroundProcess, w,
                $"Processo Ricorrente / Polling ({topWindowBgProc})", $"App:{topWindowBgProc}",
                string.Join(" • ", evParts) + ".",
                $"Chiudi temporaneamente '{topWindowBgProc}' in gioco per verifica, oppure disattiva polling sensori/timer/overlay nelle sue impostazioni.",
                "#FF5E7E"));
        }

        // 3. Driver DPC / ISR Latency (100% UNIVERSAL — ANY loaded kernel driver .sys!)
        if (dpcCnt > 0 || maxDpcUs >= 1000)
        {
            double w = 35.0 + Math.Min(48.0, dpcCnt * 10.0 + (maxDpcUs / 220.0));
            string drvLabel = string.IsNullOrEmpty(topDpcDriver) ? "Driver Kernel" : topDpcDriver;
            rawScores.Add((
                StutterRootCauseCategory.DriverDpcIsrLatency, w,
                $"Latenza Driver DPC/ISR ({drvLabel})",
                string.IsNullOrEmpty(topDpcDriver) ? "DPC/ISR" : topDpcDriver,
                $"{dpcCnt} spike DPC/ISR nella finestra (picco {maxDpcUs / 1000.0:F2} ms su {drvLabel}).",
                string.IsNullOrEmpty(topDpcDriver)
                    ? "Aggiorna driver chipset/rete/audio/GPU; verifica periferiche o driver con latenza alta."
                    : $"Aggiorna o verifica il driver '{topDpcDriver}' e i software che lo interrogano in background.",
                "#E05D66"));
        }

        // 4. VRAM Paging / Demotion / Spillover over PCIe
        // Avoid false positives on normal WDDM shared memory commit (~350-500 MB) when VRAM is low (e.g. 31% of 16 GB).
        bool vramUnderRealPressure = ctx.HasVramSpilloverWarning
                                  || ctx.VramUsagePercent >= 88.0
                                  || ctx.VramSpilloverMB >= 1024
                                  || (pagingCnt >= 1500 && ctx.VramUsagePercent >= 78.0);
        if (vramUnderRealPressure)
        {
            double w = 28.0 + Math.Min(56.0,
                (ctx.HasVramSpilloverWarning ? 20.0 : 0.0)
                + Math.Min(25.0, pagingCnt / 40.0)
                + (ctx.VramSpilloverMB >= 1024 ? Math.Min(30.0, ctx.VramSpilloverMB / 60.0) : 0.0)
                + (ctx.VramUsagePercent >= 93.0 ? 22.0 : 0.0));
            rawScores.Add((
                StutterRootCauseCategory.VramPagingOrSpillover, w,
                "VRAM Paging / Demotion PCIe", "VRAM",
                $"VidMm paging/demotion={pagingCnt} eventi • Spillover condiviso={ctx.VramSpilloverMB} MB ({ctx.VramUsagePercent:F0}% VRAM).",
                "Abbassa di 1 step la qualità Texture / Shadow Cache in-game per rientrare nel budget VRAM locale.",
                "#FF8C42"));
        }

        // 4b. DXGI Present CPU/Driver Queue Stall (IDXGISwapChain::Present blocked >= 15 ms!)
        if (maxDxgiSubmitUs >= 15_000)
        {
            double submitMs = maxDxgiSubmitUs / 1000.0;
            double w = 44.0 + Math.Min(48.0, submitMs * 0.70);
            rawScores.Add((
                StutterRootCauseCategory.DxgiPresentDriverStall, w,
                $"Stall DXGI Present / Driver Queue ({submitMs:F1} ms)", "DXGI Queue",
                $"IDXGISwapChain::Present() bloccata lato CPU/driver per {submitMs:F1} ms su uno spike di {spikeMs:F1} ms (VBlank {vblankIntervalMs:F2} ms).",
                "Tipico di coda GPU satura, conflitto overlay/capture (es. Adrenalin Instant Replay, PresentMon, Discord/RTSS) o V-Sync/MPO: testa chiudendo overlay o applicando FPS cap ~3-5% sotto il limite GPU.",
                "#FF8C42"));
        }

        // 5. Synchronous Disk I/O / Asset Streaming
        if (diskCnt >= 4)
        {
            double w = 22.0 + Math.Min(52.0, diskCnt * 4.5 + (hardFaultCnt > 0 ? 10.0 : 0.0));
            rawScores.Add((
                StutterRootCauseCategory.DiskIoOrAssetStreaming, w,
                "Stall Disk I/O / Asset Streaming", "Disk I/O",
                $"{diskCnt} operazioni Disk I/O coincidenti nella finestra di {preMs + postMs} ms.",
                "Verifica che il gioco sia su NVMe SSD con >15% spazio libero e riduci scansioni/download disco in background.",
                "#E5A93C"));
        }

        // 6. Synchronous Memory Stalls / Hard Page Faults
        if (hardFaultCnt >= 3)
        {
            double w = 24.0 + Math.Min(50.0, hardFaultCnt * 6.5);
            rawScores.Add((
                StutterRootCauseCategory.MemoryHardFaultOrGc, w,
                "Hard Page Fault / Memory Stall", "RAM Fault",
                $"{hardFaultCnt} Hard Page Fault / commit stall rilevati durante il frame spike.",
                "Attiva la pulizia automatica Standby RAM (ISLC) in Game Boost e chiudi app pesanti in memoria.",
                "#9E7CF0"));
        }

        // 7. Audio Subsystem Glitch (Microsoft-Windows-Audio/GlitchDetection Channel 20)
        if (audioCnt > 0 || triggerType == StutterTriggerType.AudioDropoutGlitch)
        {
            double w = (triggerType == StutterTriggerType.AudioDropoutGlitch ? 58.0 : 32.0) + Math.Min(30.0, audioCnt * 14.0);
            rawScores.Add((
                StutterRootCauseCategory.AudioSubsystemGlitch, w,
                "Audio Underrun / Glitch (WASAPI)", "Audio",
                $"{Math.Max(1, audioCnt)} glitch Microsoft-Windows-Audio/GlitchDetection nella finestra forense.",
                "Verifica frequenza campionamento Windows (48 kHz 24-bit), disattiva effetti audio software e controlla driver DAC/audio.",
                "#56C2D6"));
        }

        // 8. DWM Compositor SCHEDULE_GLITCH (Task 17, Event ID 24 + 50 ms dedup)
        if (dwmCnt > 0 || triggerType == StutterTriggerType.DwmCompositorGlitch)
        {
            double w = (triggerType == StutterTriggerType.DwmCompositorGlitch ? 56.0 : 28.0) + Math.Min(32.0, (dwmCnt + dwmDedupCnt) * 10.0);
            string dedupNote = dwmDedupCnt > 0 ? $" (+{dwmDedupCnt} deduplicati <50ms)" : "";
            rawScores.Add((
                StutterRootCauseCategory.DwmOrOverlayContention, w,
                "DWM Compositor SCHEDULE_GLITCH", "DWM",
                $"{Math.Max(1, dwmCnt)} eventi Dwm-Core SCHEDULE_GLITCH (ID 24){dedupNote} @ {monitorRefreshHz:F0} Hz.",
                "Usa Fullscreen Esclusivo / Flip Model, chiudi video/animazioni sul monitor secondario o verifica MPO.",
                "#56C2D6"));
        }

        // 9. Single-Incident Background CPU Contention / CSwitch Preemption
        bool hasPreemptCulprit = preemptCnt >= 2 && !string.IsNullOrEmpty(topPreemptingProc) &&
                                 !(hasRecurringOrPeriodicProcess && topPreemptingProc.Equals(topWindowBgProc, StringComparison.OrdinalIgnoreCase));
        bool hasLargeBurstCulprit = !hasRecurringOrPeriodicProcess && !string.IsNullOrEmpty(topWindowBgProc) && topWindowBgBurstMs >= 5.0;
        bool hasCpuHog = !string.IsNullOrWhiteSpace(ctx.TopBackgroundProcessName) && ctx.TopBackgroundProcessCpuPct >= 14.0;
        if (hasPreemptCulprit || hasLargeBurstCulprit || hasCpuHog)
        {
            string bgName = hasPreemptCulprit
                ? topPreemptingProc
                : (hasLargeBurstCulprit ? topWindowBgProc : (ctx.TopBackgroundProcessName ?? string.Empty));
            double w = (hasPreemptCulprit ? 36.0 + Math.Min(36.0, preemptCnt * 5.0) : 0.0)
                     + (hasLargeBurstCulprit ? 30.0 + Math.Min(36.0, topWindowBgBurstMs * 3.5) : 0.0)
                     + (hasCpuHog ? 26.0 + Math.Min(42.0, (ctx.TopBackgroundProcessCpuPct - 10.0) * 2.2) : 0.0);
            string ev = hasPreemptCulprit
                ? $"Processo '{bgName}' ha pre-emptato thread di gioco ({preemptCnt}× CSwitch nella finestra)."
                : (hasLargeBurstCulprit
                    ? $"Burst CPU di '{bgName}' ({topWindowBgBurstMs:F1} ms di esecuzione nella finestra dello spike)."
                    : $"Processo '{bgName}' al {ctx.TopBackgroundProcessCpuPct:F0}% CPU durante lo spike.");
            rawScores.Add((
                StutterRootCauseCategory.BackgroundCpuContention, w,
                $"Contesa CPU Background ({bgName})", $"BG:{bgName}",
                ev,
                $"Attiva 'Background Restraint' in Game Boost (o chiudi '{bgName}') per confinare app secondarie sugli ultimi core / CCD1.",
                "#E5A93C"));
        }

        // 10. Thermal or Clock/Power Throttling
        bool cpuThermal = ctx.CpuTempC >= Math.Max(75.0, ctx.CpuThermalLimitC - 2.5);
        bool gpuThermal = ctx.GpuHotspotTempC >= Math.Max(88.0, ctx.GpuHotspotLimitC - 2.0);
        bool gpuDownclock = ctx.GpuLoadPct > 10 && ctx.GpuLoadPct < 88 && gpuClockDrop >= 350;
        if (cpuThermal || gpuThermal || gpuDownclock)
        {
            double w = 30.0 + (cpuThermal ? 26.0 : 0) + (gpuThermal ? 26.0 : 0) + (gpuDownclock ? 22.0 : 0);
            string ev = cpuThermal
                ? $"CPU Tctl {ctx.CpuTempC:F0}°C vicino al limite ({ctx.CpuThermalLimitC:F0}°C)."
                : (gpuThermal
                    ? $"GPU Hotspot {ctx.GpuHotspotTempC:F0}°C vicino al limite ({ctx.GpuHotspotLimitC:F0}°C)."
                    : $"Downclock GPU −{gpuClockDrop} MHz sotto carico parziale ({ctx.GpuLoadPct}%).");
            rawScores.Add((
                StutterRootCauseCategory.ThermalOrPowerThrottle, w,
                "Throttling Termico / Calo Clock", "Thermal",
                ev,
                gpuDownclock
                    ? "Usa il Fix 'Blocca Min Clock GPU (Max − 100 MHz)' in FPS Advisor."
                    : "Migliora la curva ventole o riduci leggermente PPT/voltaggio per evitare tagli di frequenza.",
                "#E05D66"));
        }

        // 11. Shader / PSO Heuristic fallback (when D3D12 ETW didn't fire, e.g. DX11/Vulkan)
        if (psoCnt == 0 && maxDxgiSubmitUs < 15_000 && triggerType is StutterTriggerType.DxgiPresentStutter or StutterTriggerType.KernelFrameStall
            && spikeMs >= 30.0
            && (ctx.CpuAvgLoadPct >= 55.0 || ctx.HottestCoreLoadPct >= 88.0)
            && diskCnt < 4 && !vramUnderRealPressure && dpcCnt == 0 && smiCnt == 0 && !hasRecurringOrPeriodicProcess)
        {
            double w = 36.0 + Math.Min(34.0, (ctx.HottestCoreLoadPct - 70.0) * 1.1 + (spikeMs >= 60.0 ? 12.0 : 4.0));
            rawScores.Add((
                StutterRootCauseCategory.ShaderOrPsoCompilation, w,
                "Compilazione Shader / PSO (CPU Burst)", "Shader/PSO",
                $"Spike {spikeMs:F1} ms con picco CPU {ctx.HottestCoreLoadPct:F0}% (media {ctx.CpuAvgLoadPct:F0}%) senza paging VRAM/Disk.",
                "Tipico dopo un aggiornamento driver/gioco: attendi il completamento pre-compilazione shader o verifica Shader Cache.",
                "#9E7CF0"));
        }

        // 12. Honest Fallback: In-Engine Traversal / Sync Stall (includes DXGI CPU submit note if observed)
        if (rawScores.Count == 0)
        {
            string submitNote = maxDxgiSubmitUs >= 3000 ? $" • DXGI Present CPU submit={maxDxgiSubmitUs / 1000.0:F1} ms" : "";
            string cadenceNote = isPeriodicCadence ? $" • cadenza periodica ~{detectedPeriodMs:F0} ms" : "";
            rawScores.Add((
                StutterRootCauseCategory.GameEngineOrUnclassified, 60.0,
                "Stall Motore di Gioco / Traversal", "Engine",
                $"Nessuna anomalia OS/Driver/Disk/VRAM/SMI nella finestra {preMs + postMs} ms{submitNote}{cadenceNote}: probabile stall interno dell'engine.",
                "Prova a limitare gli FPS poco sotto il refresh (FPS cap stabile) o verificare opzioni streaming/RT del gioco.",
                "#8B95A5"));
        }

        rawScores.Sort(static (a, b) => b.Weight.CompareTo(a.Weight));
        double totalW = Math.Max(1.0, rawScores.Sum(r => r.Weight));
        var ranked = new List<StutterCauseScore>(Math.Min(3, rawScores.Count));
        for (int i = 0; i < rawScores.Count && i < 3; i++)
        {
            var r = rawScores[i];
            double normConf = rawScores.Count == 1
                ? Math.Clamp(Math.Min(0.92, r.Weight / 100.0), 0.45, 0.92)
                : Math.Clamp(r.Weight / totalW, 0.10, 0.95);
            int confPct = (int)Math.Round(normConf * 100.0);
            ranked.Add(new StutterCauseScore
            {
                Category = r.Cat,
                Title = r.Title,
                ShortTag = r.ShortTag,
                Confidence = Math.Round(normConf, 3),
                ConfidencePercent = confPct,
                EvidenceSummary = r.Evidence,
                ActionableFixHint = r.Fix,
                ColorHex = r.Hex
            });
        }

        var primary = ranked[0];
        string offending = primary.Category switch
        {
            StutterRootCauseCategory.HardwareSmiStall => "Firmware / BIOS SMM (SMI)",
            StutterRootCauseCategory.PeriodicBackgroundProcess => string.IsNullOrEmpty(topDpcDriver) ? topWindowBgProc : $"{topWindowBgProc} → {topDpcDriver}",
            StutterRootCauseCategory.BackgroundCpuContention => !string.IsNullOrEmpty(topPreemptingProc) ? topPreemptingProc : (!string.IsNullOrEmpty(topWindowBgProc) ? topWindowBgProc : (ctx.TopBackgroundProcessName ?? string.Empty)),
            StutterRootCauseCategory.VramPagingOrSpillover => "VidMm / VRAM PCIe",
            StutterRootCauseCategory.DxgiPresentDriverStall => $"{processName} → DXGI/Driver Present ({maxDxgiSubmitUs / 1000.0:F1}ms)",
            StutterRootCauseCategory.DiskIoOrAssetStreaming => "Storage / Kernel-Disk",
            StutterRootCauseCategory.MemoryHardFaultOrGc => "Memory Manager / Pagefile",
            StutterRootCauseCategory.DwmOrOverlayContention => "dwm.exe (SCHEDULE_GLITCH)",
            StutterRootCauseCategory.AudioSubsystemGlitch => "Microsoft-Windows-Audio (Ch.20)",
            StutterRootCauseCategory.DriverDpcIsrLatency => string.IsNullOrEmpty(topDpcDriver) ? "Kernel Driver DPC/ISR" : topDpcDriver,
            StutterRootCauseCategory.ThermalOrPowerThrottle => cpuThermal ? "CPU Thermal/Power" : "GPU Thermal/Clock",
            StutterRootCauseCategory.ShaderOrPsoCompilation => psoCnt > 0 ? $"{processName} (D3D12CreatePipelineState)" : $"{processName} (Shader/PSO)",
            _ => $"{processName} (Engine)"
        };

        string triggerBadge = triggerType switch
        {
            StutterTriggerType.DxgiPresentStutter => "DXGI STUTTER",
            StutterTriggerType.KernelFrameStall => "KERNEL STALL",
            StutterTriggerType.FramePacingJudder => "PACING JUDDER",
            StutterTriggerType.DwmCompositorGlitch => "DWM GLITCH",
            StutterTriggerType.AudioDropoutGlitch => "AUDIO GLITCH",
            _ => "STUTTER"
        };

        string sevHex = spikeMs >= 100.0 ? "#E05D66" : (spikeMs >= 45.0 ? "#FF8C42" : "#E5A93C");
        string timeline = BuildTimelinePreview(windowSlots, pid, triggerTick, triggerBadge, spikeMs, invFreqMs, resolveDriver, resolvePidName, isPeriodicCadence, detectedPeriodMs);

        return new StutterIncidentReport
        {
            IncidentId = $"ST-{sequenceId:D4}",
            TimestampUtc = timestampUtcOverride ?? DateTime.UtcNow,
            ProcessName = string.IsNullOrWhiteSpace(processName) ? $"PID {pid}" : processName,
            ProcessId = pid,
            TriggerType = triggerType,
            TriggerBadge = triggerBadge,
            SeverityColorHex = sevHex,
            SpikeDurationMs = Math.Round(spikeMs, 1),
            BaselineFrametimeMs = Math.Round(baselineMs, 1),
            MonitorRefreshHz = Math.Round(monitorRefreshHz, 1),
            VBlankIntervalMs = Math.Round(vblankIntervalMs, 2),
            WindowPreMs = preMs,
            WindowPostMs = postMs,
            PrimaryCause = primary,
            RankedCauses = ranked,
            OffendingSubsystem = offending,
            WindowMetrics = metrics,
            TimelinePreview = timeline
        };
    }

    private static string BuildTimelinePreview(
        IReadOnlyList<StutterRingSlot> slots,
        uint targetPid,
        long triggerTick,
        string triggerBadge,
        double spikeMs,
        double invFreqMs,
        Func<ulong, string>? resolveDriver,
        Func<uint, string>? resolvePidName,
        bool isPeriodicCadence,
        double detectedPeriodMs)
    {
        // Select the 6 notable forensic events CLOSEST to [0ms] (not the oldest -250ms events!),
        // prioritizing high-signal anomalies over high-volume VidMmPaging allocations, then display chronologically.
        var highSignal = new List<(long AbsDist, StutterRingSlot Slot)>(32);
        bool hasClosestPaging = false;
        long closestPagingDist = long.MaxValue;
        StutterRingSlot closestPagingSlot = default;

        for (int i = 0; i < slots.Count; i++)
        {
            var s = slots[i];
            var kind = (StutterEventKind)s.Kind;
            if (kind is StutterEventKind.DxgiPresent or StutterEventKind.D3d9Present or StutterEventKind.DxgKrnlPresent or StutterEventKind.DxgKrnlMmioFlip or StutterEventKind.TelemetryContext or StutterEventKind.DwmGlitchDeduplicated)
                continue;
            if ((kind is StutterEventKind.BackgroundCpuBurst or StutterEventKind.ThreadPreemption))
            {
                if (s.Pid == targetPid) continue;
                string chkName = resolvePidName != null && s.Pid > 0 ? resolvePidName(s.Pid) : string.Empty;
                if (!string.IsNullOrEmpty(chkName) && IgnoredShellProcesses.Contains(chkName)) continue;
            }

            long absDist = Math.Abs(s.QpcTick - triggerTick);
            if (kind == StutterEventKind.DxgKrnlPagingOrSync)
            {
                if (absDist < closestPagingDist)
                {
                    closestPagingDist = absDist;
                    closestPagingSlot = s;
                    hasClosestPaging = true;
                }
                continue;
            }

            highSignal.Add((absDist, s));
        }

        highSignal.Sort(static (a, b) => a.AbsDist.CompareTo(b.AbsDist));
        var chosen = new List<StutterRingSlot>(6);
        for (int i = 0; i < highSignal.Count && chosen.Count < 6; i++)
        {
            chosen.Add(highSignal[i].Slot);
        }
        if (hasClosestPaging && chosen.Count < 6)
        {
            chosen.Add(closestPagingSlot);
        }
        chosen.Sort(static (a, b) => a.QpcTick.CompareTo(b.QpcTick));

        var items = new List<string>(9);
        for (int i = 0; i < chosen.Count; i++)
        {
            var s = chosen[i];
            var kind = (StutterEventKind)s.Kind;
            double relMs = (s.QpcTick - triggerTick) * invFreqMs;
            string sign = relMs >= 0 ? "+" : "";
            string label;
            switch (kind)
            {
                case StutterEventKind.HardwareSmiStall:
                    label = $"SMI({s.Value1 / 1000.0:F2}ms)";
                    break;
                case StutterEventKind.D3d12PsoCreate:
                    label = $"D3D12PSO({s.Value1 / 1000.0:F1}ms)";
                    break;
                case StutterEventKind.DxgiPresentSubmitLatency:
                    label = $"DXGISubmit({s.Value1 / 1000.0:F1}ms)";
                    break;
                case StutterEventKind.KernelDpcIsr:
                    string drv = resolveDriver != null && s.AuxId != 0 ? resolveDriver(s.AuxId) : string.Empty;
                    label = string.IsNullOrEmpty(drv)
                        ? $"DPC/ISR({s.Value1 / 1000.0:F2}ms)"
                        : $"DPC({drv} {s.Value1 / 1000.0:F2}ms)";
                    break;
                case StutterEventKind.ThreadPreemption:
                    string pName = resolvePidName != null && s.Pid > 0 ? resolvePidName(s.Pid) : $"PID{s.Pid}";
                    label = $"Preempt({pName})";
                    break;
                case StutterEventKind.BackgroundCpuBurst:
                    string bName = resolvePidName != null && s.Pid > 0 ? resolvePidName(s.Pid) : $"PID{s.Pid}";
                    label = $"Burst({bName} {s.Value1 / 1000.0:F1}ms)";
                    break;
                case StutterEventKind.DiskIo:
                    label = "DiskIO";
                    break;
                case StutterEventKind.HardPageFault:
                    label = "HardFault";
                    break;
                case StutterEventKind.DxgKrnlPagingOrSync:
                    label = "VidMmPaging";
                    break;
                case StutterEventKind.DwmGlitch:
                    label = "DWMGlitch(ID24)";
                    break;
                case StutterEventKind.AudioGlitch:
                    label = $"AudioGlitch(ID{s.EventId})";
                    break;
                default:
                    label = kind.ToString();
                    break;
            }
            items.Add($"[{sign}{relMs:F0}ms] {label}");
        }

        string cadenceTag = isPeriodicCadence ? $" [periodico ~{detectedPeriodMs:F0}ms]" : "";
        items.Add($"[0ms] {triggerBadge} ({spikeMs:F1} ms){cadenceTag}");
        return string.Join("  →  ", items);
    }

    public List<DpcDriverStat> GetTopDpcDrivers(int maxCount = 5)
    {
        List<StutterIncidentReport> snap;
        lock (_incidentsLock)
        {
            snap = _incidents.ToList();
        }
        return AggregateDpcDrivers(snap, maxCount);
    }

    public static List<DpcDriverStat> AggregateDpcDrivers(IEnumerable<StutterIncidentReport> incidents, int maxCount = 5)
    {
        return incidents
            .Where(i => i.WindowMetrics != null &&
                        !string.IsNullOrWhiteSpace(i.WindowMetrics.TopDpcDriverName) &&
                        i.WindowMetrics.MaxDpcIsrUs > 0)
            .GroupBy(i => i.WindowMetrics.TopDpcDriverName.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => new DpcDriverStat
            {
                DriverName = g.Key,
                HitCount = g.Count(),
                MaxDpcUs = g.Max(x => x.WindowMetrics.MaxDpcIsrUs),
                AvgDpcUs = g.Average(x => x.WindowMetrics.MaxDpcIsrUs)
            })
            .OrderByDescending(d => d.MaxDpcUs)
            .ThenByDescending(d => d.HitCount)
            .Take(Math.Max(1, maxCount))
            .ToList();
    }

    public StutterSessionStats BuildSessionStats()
    {
        List<StutterIncidentReport> snap;
        lock (_incidentsLock)
        {
            snap = _incidents.ToList();
        }

        int total = snap.Count;
        int severe = snap.Count(i => i.SpikeDurationMs >= 100.0);
        double mins = Math.Max(1.0 / 6.0, (DateTime.UtcNow - _sessionStartUtc).TotalMinutes);
        double ratePerMin = Math.Round(total / mins, 1);
        double worst = total > 0 ? snap.Max(i => i.SpikeDurationMs) : 0;
        var latest = total > 0 ? snap[0] : null;

        string dominantSummary;
        if (total == 0)
        {
            dominantSummary = _isArmed
                ? $"Dashcam ETW armata ({_monitorRefreshHz:F0} Hz / VBlank {_vblankIntervalMs:F2} ms • 262k×64B zero-alloc): nessun micro-stutter rilevato."
                : "Stuttermeter in standby: attiva il Flight-Recorder per analizzare gli hitch in tempo reale.";
        }
        else
        {
            var topGroup = snap
                .GroupBy(i => i.PrimaryCause.Title)
                .OrderByDescending(g => g.Count())
                .First();
            int pct = (int)Math.Round(topGroup.Count() * 100.0 / total);
            dominantSummary = $"Causa dominante: {topGroup.Key} ({topGroup.Count()}/{total} hitch, {pct}%) • Picco max {worst:F1} ms @ {_monitorRefreshHz:F0} Hz.";
        }

        string hudText;
        string hudHex;
        if (!_isArmed)
        {
            hudText = "OFF";
            hudHex = "#8B95A5";
        }
        else if (latest == null)
        {
            hudText = "0 hitch (OK)";
            hudHex = "#43C481";
        }
        else
        {
            hudText = $"{total} • {latest.PrimaryCause.ShortTag} ({latest.SpikeDurationMs:F0}ms)";
            hudHex = latest.SeverityColorHex;
        }

        return new StutterSessionStats
        {
            IsArmed = _isArmed,
            IsAuxEtwLive = IsAuxEtwLive,
            IsKernelEtwLive = IsKernelEtwLive,
            EtwStatus = LastEtwStatus,
            ActiveGameName = string.IsNullOrWhiteSpace(_activeGameName) ? "-" : _activeGameName,
            MonitorRefreshHz = Math.Round(_monitorRefreshHz, 1),
            VBlankIntervalMs = Math.Round(_vblankIntervalMs, 2),
            ClockSyncAgeMs = Math.Round(GetClockSyncAgeMs(), 1),
            TotalHitches = total,
            SevereHitches = severe,
            StuttersPerMinute = ratePerMin,
            WorstSpikeMs = Math.Round(worst, 1),
            LastSpikeMs = latest != null ? latest.SpikeDurationMs : 0,
            LastCauseShort = latest != null ? latest.PrimaryCause.ShortTag : "Fluido",
            LastCauseColorHex = latest != null ? latest.PrimaryCause.ColorHex : "#43C481",
            DominantCauseSummary = dominantSummary,
            RingBufferCapacity = RingCapacity,
            RingSlotSizeBytes = Marshal.SizeOf<StutterRingSlot>(),
            RingBufferEventsCaptured = Volatile.Read(ref _totalEventsWritten),
            HudCompactText = hudText,
            HudColorHex = hudHex
        };
    }

    public List<StutterIncidentReport> GetRecentIncidents()
    {
        lock (_incidentsLock)
        {
            return _incidents.ToList();
        }
    }

    public void ClearHistory()
    {
        lock (_incidentsLock)
        {
            _incidents.Clear();
        }
        _recentTriggerTicksByPid.Clear();
        _recentHitchProcsByGamePid.Clear();
    }

    public string ExportReportJson(string outputPath, string cpuModel, string gpuModel)
    {
        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var doc = new StutterExportDocument
        {
            AppVersion = Engine.CurrentVersion,
            ExportedAtUtc = DateTime.UtcNow,
            CpuModel = SanitizeExportText(cpuModel),
            GpuModel = SanitizeExportText(gpuModel),
            SessionStats = BuildSessionStats(),
            Incidents = GetRecentIncidents()
        };

        string json = JsonSerializer.Serialize(doc, ExportJsonOptions);
        json = SanitizeExportText(json);
        File.WriteAllText(outputPath, json);
        return outputPath;
    }

    private static string SanitizeExportText(string? input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        string result = input;
        string user = Environment.UserName;
        if (!string.IsNullOrWhiteSpace(user) && user.Length >= 2)
            result = result.Replace(user, "<user>", StringComparison.OrdinalIgnoreCase);
        return result;
    }

    private void SeedExistingThreadsAndNames()
    {
        Process[] procs;
        try { procs = Process.GetProcesses(); }
        catch { return; }

        long now = Stopwatch.GetTimestamp();
        try
        {
            foreach (var p in procs)
            {
                try
                {
                    uint pid = unchecked((uint)p.Id);
                    if (pid <= 4) continue;
                    string name = p.ProcessName ?? string.Empty;
                    if (!string.IsNullOrEmpty(name))
                    {
                        _pidNameCache[pid] = (name, IgnoredShellProcesses.Contains(name), now);
                    }

                    foreach (ProcessThread th in p.Threads)
                    {
                        try { _tidToPid[unchecked((uint)th.Id)] = pid; } catch { }
                    }
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }
    }

    // -------------------------------------------------------------------------
    // Windows 10/11 Kernel System Logger (DPC / ISR / CSwitch / Thread / SMI)
    // Passive 1s FlushTimer, flushed on-demand on trigger.
    // -------------------------------------------------------------------------
    private void StartKernelSystemLoggerLocked()
    {
        try
        {
            StopOrphanedSession(KernelEtwSessionName, isKernelSystemLogger: true);

            IntPtr propsPtr = AllocSessionProperties(out _, isKernelSystemLogger: true);
            try
            {
                uint st = StartTraceW(out _kernelSessionHandle, KernelEtwSessionName, propsPtr);
                if (st != 0) return;
            }
            finally
            {
                Marshal.FreeHGlobal(propsPtr);
            }

            _kernelCallback = OnKernelEventRecord;
            _kernelLoggerNamePtr = Marshal.StringToHGlobalUni(KernelEtwSessionName);
            _kernelLogfilePtr = Marshal.AllocHGlobal(448);
            ZeroMemory(_kernelLogfilePtr, 448);

            uint traceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord | ProcessTraceModeRawTimestamp;
            Marshal.WriteIntPtr(_kernelLogfilePtr, 8, _kernelLoggerNamePtr);
            Marshal.WriteInt32(_kernelLogfilePtr, 28, unchecked((int)traceMode));
            Marshal.WriteIntPtr(_kernelLogfilePtr, 424, Marshal.GetFunctionPointerForDelegate(_kernelCallback));

            _kernelTraceHandle = OpenTraceW(_kernelLogfilePtr);
            if (_kernelTraceHandle == InvalidProcessTraceHandle)
            {
                StopKernelSystemLoggerLocked();
                return;
            }

            _kernelFlushPropsPtr = AllocSessionProperties(out _kernelFlushPropsSize, isKernelSystemLogger: true);
            IsKernelEtwLive = true;

            ulong handleForThread = _kernelTraceHandle;
            _kernelEtwThread = new Thread(() =>
            {
                try
                {
                    ProcessTrace(new[] { handleForThread }, 1, IntPtr.Zero, IntPtr.Zero);
                }
                catch { }
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "HypeBoost.KernelStutterEtw"
            };
            _kernelEtwThread.Start();
        }
        catch
        {
            StopKernelSystemLoggerLocked();
        }
    }

    private void OnKernelEventRecord(IntPtr recordPtr)
    {
        if (_disposed || !_isArmed || recordPtr == IntPtr.Zero) return;

        long provLo = Marshal.ReadInt64(recordPtr, 24);
        long provHi = Marshal.ReadInt64(recordPtr, 32);
        byte opcode = Marshal.ReadByte(recordPtr, 45);
        ushort userDataLen = unchecked((ushort)Marshal.ReadInt16(recordPtr, 86));
        IntPtr userData = Marshal.ReadIntPtr(recordPtr, 96);
        if (userData == IntPtr.Zero) return;

        long eventQpc = Marshal.ReadInt64(recordPtr, 16);

        // Hardware / SMI Firmware Stall Detector (all-core simultaneous execution pause scaled to VBlank!)
        uint activeGame = _activeGamePid;
        if (activeGame != 0 && eventQpc > 0 && (eventQpc - _lastActiveGameTick) <= Stopwatch.Frequency * 2L)
        {
            long prevAny = _lastAnyKernelQpc;
            _lastAnyKernelQpc = eventQpc;
            if (prevAny > 0 && eventQpc > prevAny)
            {
                double gapMs = (eventQpc - prevAny) * _invFreqMs;
                double smiThreshMs = Math.Max(3.5, _vblankIntervalMs * 0.75);
                if (gapMs >= smiThreshMs && gapMs <= 250.0)
                {
                    int gapUs = (int)Math.Round(gapMs * 1000.0);
                    WriteRingSlot(eventQpc, 4, tid: 0, eventId: 0, StutterEventKind.HardwareSmiStall,
                        flags: 1, value1: gapUs, value2: 0, auxId: 0, durationQpc: eventQpc - prevAny, payload1: prevAny);
                }
            }
        }
        else if (eventQpc > 0)
        {
            _lastAnyKernelQpc = eventQpc;
        }

        // 1. PerfInfo: DPC (66=ThreadDPC, 68=DPC, 69=TimerDPC) & ISR (67=ISR) — ANY driver .sys!
        if (provLo == PerfInfoBits.Lo && provHi == PerfInfoBits.Hi)
        {
            if (opcode is not (66 or 67 or 68 or 69) || userDataLen < 16) return;

            long initialTime = Marshal.ReadInt64(userData, 0);
            if (initialTime <= 0) return;

            long durTicks;
            int durUs;
            if (eventQpc > initialTime && (eventQpc - initialTime) < Stopwatch.Frequency * 10L)
            {
                // QPC timestamp domain (standard with ClientContext=1)
                durTicks = eventQpc - initialTime;
                durUs = (int)(durTicks / _ticksPerUs);
            }
            else if (initialTime > 100_000_000_000_000_000L)
            {
                // 100ns FILETIME domain fallback (some Windows builds emit SystemTime in InitialTime)
                long nowFt = ConvertQpcToUtc(eventQpc).ToFileTimeUtc();
                long delta100ns = nowFt - initialTime;
                if (delta100ns <= 0 || delta100ns > 50_000_000L) return;
                durUs = (int)(delta100ns / 10L);
                durTicks = (long)Math.Round(durUs * _ticksPerUs);
            }
            else
            {
                return;
            }

            int minUs = Policy.DpcThresholdUs;
            if (durUs < minUs || durUs > 5_000_000) return;

            ulong routineAddr = unchecked((ulong)Marshal.ReadInt64(userData, 8));
            WriteRingSlot(eventQpc, 4, tid: 0, eventId: opcode, StutterEventKind.KernelDpcIsr,
                flags: opcode == 67 ? (byte)1 : (byte)0, value1: durUs, value2: 0, auxId: routineAddr, durationQpc: durTicks, payload1: initialTime);
            return;
        }

        // 1b. Classic Kernel Disk I/O (Opcodes 10=Read, 11=Write, 14=Flush)
        if (provLo == ClassicDiskBits.Lo && provHi == ClassicDiskBits.Hi)
        {
            if (opcode is 10 or 11 or 14)
            {
                uint diskPid = unchecked((uint)Marshal.ReadInt32(recordPtr, 12));
                WriteRingSlot(eventQpc, diskPid, tid: 0, eventId: opcode, StutterEventKind.DiskIo,
                    flags: opcode, value1: 0, value2: 0, auxId: 0);
            }
            return;
        }

        // 2. Thread_V2: Start/DCStart/End (TID -> PID mapping) & Universal CSwitch (Opcode 36)
        if (provLo == ThreadBits.Lo && provHi == ThreadBits.Hi)
        {
            if ((opcode == 1 || opcode == 3) && userDataLen >= 8)
            {
                uint procId = unchecked((uint)Marshal.ReadInt32(userData, 0));
                uint thrId = unchecked((uint)Marshal.ReadInt32(userData, 4));
                if (thrId != 0 && procId != 0) _tidToPid[thrId] = procId;
                return;
            }
            if (opcode == 2 && userDataLen >= 8)
            {
                uint thrId = unchecked((uint)Marshal.ReadInt32(userData, 4));
                if (thrId != 0) _tidToPid.TryRemove(thrId, out _);
                return;
            }

            if (opcode == 36 && userDataLen >= 16)
            {
                if (activeGame == 0) return;
                if (eventQpc - _lastActiveGameTick > Stopwatch.Frequency * 2L) return;

                int cpuIdx = Marshal.ReadByte(recordPtr, 80) & (MaxTrackedCores - 1);
                uint newTid = unchecked((uint)Marshal.ReadInt32(userData, 0));
                uint oldTid = unchecked((uint)Marshal.ReadInt32(userData, 4));
                sbyte newPrio = unchecked((sbyte)Marshal.ReadByte(userData, 8));
                sbyte oldPrio = unchecked((sbyte)Marshal.ReadByte(userData, 9));
                sbyte oldState = unchecked((sbyte)Marshal.ReadByte(userData, 14));

                _tidToPid.TryGetValue(oldTid, out uint oldPid);
                _tidToPid.TryGetValue(newTid, out uint newPid);

                long prevSwitchQpc = _coreLastSwitchQpc[cpuIdx];
                uint prevCorePid = _coreLastPid[cpuIdx];
                _coreLastSwitchQpc[cpuIdx] = eventQpc;
                _coreLastPid[cpuIdx] = newPid;

                if (oldPid > 4 && oldPid != activeGame && oldPid != _selfPid && prevSwitchQpc > 0 && prevCorePid == oldPid && eventQpc > prevSwitchQpc)
                {
                    int runUs = (int)((eventQpc - prevSwitchQpc) / _ticksPerUs);
                    int minBurstUs = Policy.BackgroundBurstMinUs;
                    if (runUs >= minBurstUs && runUs <= 2_000_000)
                    {
                        long prevLogged = _lastBurstTickByPid.GetValueOrDefault(oldPid);
                        if (eventQpc - prevLogged >= _burstMinGapTicks)
                        {
                            _lastBurstTickByPid[oldPid] = eventQpc;
                            WriteRingSlot(eventQpc, oldPid, oldTid, eventId: 36, StutterEventKind.BackgroundCpuBurst,
                                flags: 0, value1: runUs, value2: oldPrio, auxId: oldTid, durationQpc: eventQpc - prevSwitchQpc);
                        }
                    }
                }

                if (oldPid == activeGame && oldState == 1 && newPid > 4 && newPid != activeGame && newPid != _selfPid)
                {
                    WriteRingSlot(eventQpc, newPid, newTid, eventId: 36, StutterEventKind.ThreadPreemption,
                        flags: 1, value1: newPrio, value2: oldPrio, auxId: newTid);
                }
            }
        }
    }

    private void FlushKernelRealtimeBuffers()
    {
        if (!IsKernelEtwLive || _disposed) return;
        if (!Monitor.TryEnter(_lifecycleLock)) return;
        try
        {
            if (IsKernelEtwLive && _kernelSessionHandle != 0 && _kernelFlushPropsPtr != IntPtr.Zero)
            {
                ResetSessionProperties(_kernelFlushPropsPtr, _kernelFlushPropsSize, isKernelSystemLogger: true);
                ControlTraceW(_kernelSessionHandle, KernelEtwSessionName, _kernelFlushPropsPtr, EventTraceControlFlush);
            }
        }
        catch { }
        finally
        {
            Monitor.Exit(_lifecycleLock);
        }
    }

    private void StopKernelSystemLoggerLocked()
    {
        IsKernelEtwLive = false;

        if (_kernelSessionHandle != 0)
        {
            IntPtr propsPtr = AllocSessionProperties(out _, isKernelSystemLogger: true);
            try { ControlTraceW(_kernelSessionHandle, KernelEtwSessionName, propsPtr, EventTraceControlStop); }
            catch { }
            finally { Marshal.FreeHGlobal(propsPtr); }
            _kernelSessionHandle = 0;
        }

        if (_kernelTraceHandle != InvalidProcessTraceHandle)
        {
            try { CloseTrace(_kernelTraceHandle); } catch { }
            _kernelTraceHandle = InvalidProcessTraceHandle;
        }

        bool exited = true;
        try
        {
            if (_kernelEtwThread != null && _kernelEtwThread.IsAlive)
                exited = _kernelEtwThread.Join(1500);
        }
        catch { exited = false; }
        _kernelEtwThread = null;

        if (exited)
        {
            if (_kernelLogfilePtr != IntPtr.Zero) { Marshal.FreeHGlobal(_kernelLogfilePtr); _kernelLogfilePtr = IntPtr.Zero; }
            if (_kernelLoggerNamePtr != IntPtr.Zero) { Marshal.FreeHGlobal(_kernelLoggerNamePtr); _kernelLoggerNamePtr = IntPtr.Zero; }
            if (_kernelFlushPropsPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_kernelFlushPropsPtr); _kernelFlushPropsPtr = IntPtr.Zero; }
            _kernelCallback = null;
        }
    }

    // -------------------------------------------------------------------------
    // User-Mode ETW Session (DWM SCHEDULE_GLITCH, Audio Ch.20, D3D12 PSO, Disk, Memory, VidMm)
    // Actively flushed every 100 ms by dedicated worker thread.
    // -------------------------------------------------------------------------
    private void StartAuxEtwLocked()
    {
        try
        {
            StopOrphanedSession(AuxEtwSessionName, isKernelSystemLogger: false);

            IntPtr propsPtr = AllocSessionProperties(out _, isKernelSystemLogger: false);
            try
            {
                uint st = StartTraceW(out _auxSessionHandle, AuxEtwSessionName, propsPtr);
                if (st != 0) return;
            }
            finally
            {
                Marshal.FreeHGlobal(propsPtr);
            }

            Guid dwm = DwmCoreProviderGuid;
            Guid audio = AudioEngineProviderGuid;
            Guid d3d12 = D3d12ProviderGuid;
            Guid disk = KernelDiskProviderGuid;
            Guid mem = KernelMemoryProviderGuid;
            Guid dxg = DxgKrnlProviderGuid;

            EnableTraceEx2(_auxSessionHandle, ref dwm, EventControlCodeEnableProvider, TraceLevelInformational, DwmScheduleGlitchKeyword, 0, 0, IntPtr.Zero);
            if (_audioDetectionEnabled)
            {
                // Exact Microsoft-Windows-Audio/GlitchDetection: Channel 20, Task 123, Keyword 0x0400000000000000, Level 5
                EnableTraceEx2(_auxSessionHandle, ref audio, EventControlCodeEnableProvider, TraceLevelVerbose, AudioGlitchDetectionKeyword, 0, 0, IntPtr.Zero);
            }
            EnableTraceEx2(_auxSessionHandle, ref d3d12, EventControlCodeEnableProvider, TraceLevelVerbose, D3d12PipelineKeyword, 0, 0, IntPtr.Zero);
            EnableTraceEx2(_auxSessionHandle, ref disk, EventControlCodeEnableProvider, TraceLevelInformational, KernelDiskIoKeyword, 0, 0, IntPtr.Zero);
            EnableTraceEx2(_auxSessionHandle, ref mem, EventControlCodeEnableProvider, TraceLevelInformational, KernelHardFaultKeyword, 0, 0, IntPtr.Zero);
            EnableTraceEx2(_auxSessionHandle, ref dxg, EventControlCodeEnableProvider, TraceLevelInformational, DxgKrnlVidMmKeyword, 0, 0, IntPtr.Zero);

            _auxCallback = OnAuxEventRecord;
            _auxLoggerNamePtr = Marshal.StringToHGlobalUni(AuxEtwSessionName);
            _auxLogfilePtr = Marshal.AllocHGlobal(448);
            ZeroMemory(_auxLogfilePtr, 448);

            uint traceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord | ProcessTraceModeRawTimestamp;
            Marshal.WriteIntPtr(_auxLogfilePtr, 8, _auxLoggerNamePtr);
            Marshal.WriteInt32(_auxLogfilePtr, 28, unchecked((int)traceMode));
            Marshal.WriteIntPtr(_auxLogfilePtr, 424, Marshal.GetFunctionPointerForDelegate(_auxCallback));

            _auxTraceHandle = OpenTraceW(_auxLogfilePtr);
            if (_auxTraceHandle == InvalidProcessTraceHandle)
            {
                StopAuxEtwLocked();
                return;
            }

            _auxFlushPropsPtr = AllocSessionProperties(out _auxFlushPropsSize, isKernelSystemLogger: false);
            IsAuxEtwLive = true;

            ulong handleForThread = _auxTraceHandle;
            _auxEtwThread = new Thread(() =>
            {
                try
                {
                    ProcessTrace(new[] { handleForThread }, 1, IntPtr.Zero, IntPtr.Zero);
                }
                catch { }
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = "HypeBoost.StutterEtw"
            };
            _auxEtwThread.Start();
        }
        catch
        {
            StopAuxEtwLocked();
        }
    }

    private void OnAuxEventRecord(IntPtr recordPtr)
    {
        if (_disposed || !_isArmed || recordPtr == IntPtr.Zero) return;

        uint tid = unchecked((uint)Marshal.ReadInt32(recordPtr, 8));
        uint pid = unchecked((uint)Marshal.ReadInt32(recordPtr, 12));
        if (pid == _selfPid) return;

        long provLo = Marshal.ReadInt64(recordPtr, 24);
        long provHi = Marshal.ReadInt64(recordPtr, 32);
        ushort eventId = unchecked((ushort)Marshal.ReadInt16(recordPtr, 40));
        byte channel = Marshal.ReadByte(recordPtr, 43);
        byte opcode = Marshal.ReadByte(recordPtr, 45);
        ushort task = unchecked((ushort)Marshal.ReadInt16(recordPtr, 46));

        long rawTs = Marshal.ReadInt64(recordPtr, 16);
        long nowQpc = Stopwatch.GetTimestamp();
        long qpcTs = Math.Abs(nowQpc - rawTs) <= Stopwatch.Frequency * 10L ? rawTs : nowQpc;

        // 1. Microsoft-Windows-Dwm-Core: STRICT SCHEDULE_GLITCH (Task 17, Event ID 24) + 50 ms peak-retaining dedup!
        if (provLo == DwmBits.Lo && provHi == DwmBits.Hi)
        {
            if (eventId != 24 || (task != 0 && task != 17)) return;
            ProcessDwmScheduleGlitch(qpcTs, pid, (int)Math.Round(_vblankIntervalMs * 1000.0), out _);
            return;
        }

        // 2. Microsoft-Windows-Audio/GlitchDetection: STRICT Channel 20, Event ID 26..49!
        if (provLo == AudioBits.Lo && provHi == AudioBits.Hi)
        {
            if (!_audioDetectionEnabled) return;
            if (channel != 20 || eventId < 26 || eventId > 49) return;

            bool isTrigger = IsTriggeringAudioGlitchEvent(eventId, pid, _activeGamePid);
            WriteRingSlot(qpcTs, pid, tid, eventId, StutterEventKind.AudioGlitch,
                flags: isTrigger ? (byte)1 : (byte)0, value1: eventId, value2: channel, auxId: 0);

            if (isTrigger && _activeGamePid != 0 && (nowQpc - _lastActiveGameTick) <= Stopwatch.Frequency * 2L)
            {
                var policy = Policy;
                long cooldownTicks = (long)(Stopwatch.Frequency * (policy.CooldownMs / 1000.0));
                long prevTrig = Volatile.Read(ref _lastAuxGlitchTriggerTick);
                if (qpcTs - prevTrig >= cooldownTicks &&
                    Interlocked.CompareExchange(ref _lastAuxGlitchTriggerTick, qpcTs, prevTrig) == prevTrig)
                {
                    uint gPid = _activeGamePid;
                    string gName = _activeGameName;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (policy.PostWindowMs > 0) await Task.Delay(policy.PostWindowMs).ConfigureAwait(false);
                            if (_disposed) return;
                            FlushAuxRealtimeBuffers();
                            FlushKernelRealtimeBuffers();
                            CaptureAndCorrelateWindow(gPid, gName, StutterTriggerType.AudioDropoutGlitch, qpcTs, Math.Max(20.0, _vblankIntervalMs * 2.0), _vblankIntervalMs, policy.PreWindowMs, policy.PostWindowMs);
                        }
                        catch { }
                    });
                }
            }
            return;
        }

        // 3. Microsoft-Windows-Direct3D12: D3D12CreatePipelineState Start (Opcode 1) -> Stop (Opcode 2) via FixedInFlightTable!
        if (provLo == D3d12Bits.Lo && provHi == D3d12Bits.Hi)
        {
            ulong key = ((ulong)pid << 32) | tid;
            if (opcode == 1)
            {
                _d3d12PsoInFlight.Begin(key, qpcTs, eventId);
            }
            else if (opcode == 2 && _d3d12PsoInFlight.TryComplete(key, qpcTs, out long psoTicks, out _))
            {
                int psoUs = (int)(psoTicks / _ticksPerUs);
                if (psoUs >= 1000 && psoUs <= 10_000_000) // >= 1.0 ms synchronous PSO compilation
                {
                    WriteRingSlot(qpcTs, pid, tid, eventId, StutterEventKind.D3d12PsoCreate,
                        flags: 1, value1: psoUs, value2: 0, auxId: eventId, durationQpc: psoTicks);
                }
            }
            return;
        }

        StutterEventKind kind;
        if (provLo == DiskBits.Lo && provHi == DiskBits.Hi) kind = StutterEventKind.DiskIo;
        else if (provLo == MemBits.Lo && provHi == MemBits.Hi) kind = StutterEventKind.HardPageFault;
        else if (provLo == DxgBits.Lo && provHi == DxgBits.Hi) kind = StutterEventKind.DxgKrnlPagingOrSync;
        else return;

        WriteRingSlot(qpcTs, pid, tid, eventId, kind, flags: 0, value1: 0, value2: 0, auxId: 0);
    }

    public void FlushAuxRealtimeBuffers()
    {
        if (!IsAuxEtwLive || _disposed) return;
        if (!Monitor.TryEnter(_lifecycleLock)) return;
        try
        {
            if (IsAuxEtwLive && _auxSessionHandle != 0 && _auxFlushPropsPtr != IntPtr.Zero)
            {
                ResetSessionProperties(_auxFlushPropsPtr, _auxFlushPropsSize, isKernelSystemLogger: false);
                ControlTraceW(_auxSessionHandle, AuxEtwSessionName, _auxFlushPropsPtr, EventTraceControlFlush);
            }
        }
        catch { }
        finally
        {
            Monitor.Exit(_lifecycleLock);
        }
    }

    private void StopAuxEtwLocked()
    {
        IsAuxEtwLive = false;

        if (_auxSessionHandle != 0)
        {
            IntPtr propsPtr = AllocSessionProperties(out _, isKernelSystemLogger: false);
            try { ControlTraceW(_auxSessionHandle, AuxEtwSessionName, propsPtr, EventTraceControlStop); }
            catch { }
            finally { Marshal.FreeHGlobal(propsPtr); }
            _auxSessionHandle = 0;
        }

        if (_auxTraceHandle != InvalidProcessTraceHandle)
        {
            try { CloseTrace(_auxTraceHandle); } catch { }
            _auxTraceHandle = InvalidProcessTraceHandle;
        }

        bool exited = true;
        try
        {
            if (_auxEtwThread != null && _auxEtwThread.IsAlive)
                exited = _auxEtwThread.Join(1500);
        }
        catch { exited = false; }
        _auxEtwThread = null;

        if (exited)
        {
            if (_auxLogfilePtr != IntPtr.Zero) { Marshal.FreeHGlobal(_auxLogfilePtr); _auxLogfilePtr = IntPtr.Zero; }
            if (_auxLoggerNamePtr != IntPtr.Zero) { Marshal.FreeHGlobal(_auxLoggerNamePtr); _auxLoggerNamePtr = IntPtr.Zero; }
            if (_auxFlushPropsPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_auxFlushPropsPtr); _auxFlushPropsPtr = IntPtr.Zero; }
            _auxCallback = null;
        }
    }

    private (string Name, bool Ignored) ResolveProcessInfo(uint pid, long nowQpc)
    {
        if (_pidNameCache.TryGetValue(pid, out var cached) && (nowQpc - cached.CheckedTick) < Stopwatch.Frequency * 15)
        {
            return (cached.Name, cached.Ignored);
        }

        string name;
        bool ignored;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            name = proc.ProcessName ?? $"PID {pid}";
            ignored = IgnoredShellProcesses.Contains(name);
        }
        catch
        {
            name = $"PID {pid}";
            ignored = false;
        }

        _pidNameCache[pid] = (name, ignored, nowQpc);
        return (name, ignored);
    }

    private static IntPtr AllocSessionProperties(out int totalBytes, bool isKernelSystemLogger)
    {
        const int structSize = 120;
        const int nameBufferBytes = 512;
        totalBytes = structSize + nameBufferBytes;
        IntPtr ptr = Marshal.AllocHGlobal(totalBytes);
        ResetSessionProperties(ptr, totalBytes, isKernelSystemLogger);
        return ptr;
    }

    private static void ResetSessionProperties(IntPtr ptr, int totalBytes, bool isKernelSystemLogger)
    {
        const int structSize = 120;
        ZeroMemory(ptr, totalBytes);
        Marshal.WriteInt32(ptr, 0, totalBytes);
        Marshal.WriteInt32(ptr, 40, 1); // QPC clock
        Marshal.WriteInt32(ptr, 44, unchecked((int)WnodeFlagTracedGuid));
        Marshal.WriteInt32(ptr, 48, isKernelSystemLogger ? 64 : 16);
        Marshal.WriteInt32(ptr, 52, isKernelSystemLogger ? 16 : 8);
        Marshal.WriteInt32(ptr, 56, isKernelSystemLogger ? 64 : 32);
        uint mode = isKernelSystemLogger
            ? (EventTraceRealTimeMode | EventTraceSystemLoggerMode)
            : EventTraceRealTimeMode;
        Marshal.WriteInt32(ptr, 64, unchecked((int)mode));
        Marshal.WriteInt32(ptr, 68, 1); // 1s passive FlushTimer (user-mode actively flushed every 100ms by worker thread)
        if (isKernelSystemLogger)
        {
            uint flags = EventTraceFlagThread | EventTraceFlagCSwitch | EventTraceFlagDpc | EventTraceFlagInterrupt | EventTraceFlagDiskIo;
            Marshal.WriteInt32(ptr, 72, unchecked((int)flags));
        }
        Marshal.WriteInt32(ptr, 116, structSize);
    }

    private static void StopOrphanedSession(string sessionName, bool isKernelSystemLogger)
    {
        IntPtr propsPtr = AllocSessionProperties(out _, isKernelSystemLogger);
        try { ControlTraceW(0, sessionName, propsPtr, EventTraceControlStop); }
        catch { }
        finally { Marshal.FreeHGlobal(propsPtr); }
    }

    private static void ZeroMemory(IntPtr ptr, int length)
    {
        for (int i = 0; i < length; i++) Marshal.WriteByte(ptr, i, 0);
    }

    private static (long Lo, long Hi) GuidToInt64Pair(Guid guid)
    {
        byte[] bytes = guid.ToByteArray();
        return (BitConverter.ToInt64(bytes, 0), BitConverter.ToInt64(bytes, 8));
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
            _isArmed = false;
            StopActiveFlushWorkerLocked();
            StopAuxEtwLocked();
            StopKernelSystemLoggerLocked();
        }
    }
}
