using System.Runtime.InteropServices;

namespace HypeBoost;

/// <summary>
/// Opt-in live CPU vs GPU Bottleneck Detector using native Windows PDH counters
/// (zero kernel drivers, zero DLL injection, 0% overhead while disabled).
/// Samples GPU 3D engine utilization (\GPU Engine(*engtype_3D*)\Utilization Percentage)
/// and system CPU utilization via GetSystemTimes delta.
/// </summary>
public sealed class BottleneckTelemetryService : IDisposable
{
    private const uint PdhFmtDouble = 0x00000200;
    private const uint PdhMoreData = 0x800007D2;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
        public ulong ToUInt64() => ((ulong)HighDateTime << 32) | LowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        public IntPtr SzName;
        public PdhFmtCounterValue FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(
        IntPtr hCounter,
        uint dwFormat,
        ref uint lpdwBufferSize,
        ref uint lpdwItemCount,
        IntPtr itemBuffer);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FileTime lpIdleTime, out FileTime lpKernelTime, out FileTime lpUserTime);

    private readonly object _sync = new();
    private IntPtr _pdhQuery = IntPtr.Zero;
    private IntPtr _gpu3dCounter = IntPtr.Zero;
    private bool _enabled;
    private bool _hasWarmup;
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuBaseline;
    private bool _disposed;

    public bool IsEnabled
    {
        get { lock (_sync) return _enabled; }
    }

    public void SetEnabled(bool enabled)
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_enabled == enabled) return;
            _enabled = enabled;
            if (enabled)
            {
                EnsurePdhOpenLocked();
                ResetCpuBaselineLocked();
            }
            else
            {
                ClosePdhLocked();
                _hasCpuBaseline = false;
            }
        }
    }

    private void EnsurePdhOpenLocked()
    {
        if (_pdhQuery != IntPtr.Zero) return;
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out IntPtr query) == 0 && query != IntPtr.Zero)
            {
                // English wildcard path works on every Windows 10/11 locale (IT/EN/DE/etc.)
                if (PdhAddEnglishCounter(query, @"\GPU Engine(*engtype_3D*)\Utilization Percentage", IntPtr.Zero, out IntPtr counter) == 0 && counter != IntPtr.Zero)
                {
                    _pdhQuery = query;
                    _gpu3dCounter = counter;
                    _hasWarmup = PdhCollectQueryData(_pdhQuery) == 0;
                }
                else
                {
                    PdhCloseQuery(query);
                }
            }
        }
        catch
        {
            ClosePdhLocked();
        }
    }

    private void ClosePdhLocked()
    {
        if (_pdhQuery != IntPtr.Zero)
        {
            try { PdhCloseQuery(_pdhQuery); } catch { }
            _pdhQuery = IntPtr.Zero;
            _gpu3dCounter = IntPtr.Zero;
            _hasWarmup = false;
        }
    }

    private void ResetCpuBaselineLocked()
    {
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            _prevIdle = idle.ToUInt64();
            _prevKernel = kernel.ToUInt64();
            _prevUser = user.ToUInt64();
            _hasCpuBaseline = true;
        }
    }

    private double SampleCpuPercentLocked()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return 0.0;

        ulong curIdle = idle.ToUInt64();
        ulong curKernel = kernel.ToUInt64();
        ulong curUser = user.ToUInt64();

        if (!_hasCpuBaseline)
        {
            _prevIdle = curIdle;
            _prevKernel = curKernel;
            _prevUser = curUser;
            _hasCpuBaseline = true;
            return 0.0;
        }

        ulong dIdle = curIdle >= _prevIdle ? curIdle - _prevIdle : 0;
        ulong dKernel = curKernel >= _prevKernel ? curKernel - _prevKernel : 0;
        ulong dUser = curUser >= _prevUser ? curUser - _prevUser : 0;

        _prevIdle = curIdle;
        _prevKernel = curKernel;
        _prevUser = curUser;

        ulong total = dKernel + dUser;
        if (total == 0) return 0.0;
        double busy = total > dIdle ? (double)(total - dIdle) / total * 100.0 : 0.0;
        return Math.Clamp(busy, 0.0, 100.0);
    }

    private double SampleGpu3dPercentLocked()
    {
        if (_pdhQuery == IntPtr.Zero || _gpu3dCounter == IntPtr.Zero)
            EnsurePdhOpenLocked();
        if (_pdhQuery == IntPtr.Zero || _gpu3dCounter == IntPtr.Zero)
            return -1.0;

        try
        {
            if (PdhCollectQueryData(_pdhQuery) != 0)
                return -1.0;
            if (!_hasWarmup)
            {
                _hasWarmup = true;
                return 0.0;
            }

            uint bufSize = 0;
            uint itemCount = 0;
            uint status = PdhGetFormattedCounterArray(_gpu3dCounter, PdhFmtDouble, ref bufSize, ref itemCount, IntPtr.Zero);
            if (status != PdhMoreData || bufSize == 0 || itemCount == 0)
                return 0.0;

            IntPtr buffer = Marshal.AllocHGlobal((int)bufSize);
            try
            {
                status = PdhGetFormattedCounterArray(_gpu3dCounter, PdhFmtDouble, ref bufSize, ref itemCount, buffer);
                if (status != 0) return 0.0;

                double sum = 0.0;
                int itemSize = Marshal.SizeOf<PdhFmtCounterValueItem>();
                for (int i = 0; i < itemCount; i++)
                {
                    var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(IntPtr.Add(buffer, i * itemSize));
                    if (item.FmtValue.CStatus == 0 && item.FmtValue.DoubleValue > 0 && !double.IsNaN(item.FmtValue.DoubleValue))
                        sum += item.FmtValue.DoubleValue;
                }
                return Math.Clamp(sum, 0.0, 100.0);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return -1.0;
        }
    }

    public BottleneckLiveSnapshot Sample(bool is3dGameLive)
    {
        lock (_sync)
        {
            if (!_enabled || _disposed)
            {
                return new BottleneckLiveSnapshot
                {
                    IsEnabled = false,
                    Category = BottleneckCategory.Disabled,
                    BadgeText = "OFF",
                    BadgeColorHex = "#68738A",
                    HudCompactText = "OFF",
                    SummaryLine = "Bottleneck Detector Live disattivato (attivalo da Impostazioni).",
                    Advice = "Opzionale: zero overhead finche' rimane disattivato."
                };
            }

            double cpuPct = SampleCpuPercentLocked();
            double gpuPct = SampleGpu3dPercentLocked();
            if (gpuPct < 0)
            {
                return new BottleneckLiveSnapshot
                {
                    IsEnabled = true,
                    IsSensorAvailable = false,
                    CpuUtilizationPct = cpuPct,
                    Gpu3dUtilizationPct = 0,
                    Category = BottleneckCategory.Idle,
                    BadgeText = "SENSORE N/D",
                    BadgeColorHex = "#94A0B8",
                    HudCompactText = $"CPU {cpuPct:F0}%",
                    SummaryLine = $"CPU {cpuPct:F0}% · Contatore GPU 3D PDH non disponibile su questo sistema.",
                    Advice = "Verifica che i driver GPU WDDM 2.0+ siano aggiornati."
                };
            }

            return ClassifyBottleneck(gpuPct, cpuPct, is3dGameLive);
        }
    }

    /// <summary>
    /// Pure, deterministic classifier for unit testing and live telemetry.
    /// </summary>
    public static BottleneckLiveSnapshot ClassifyBottleneck(double gpu3dPct, double cpuPct, bool is3dGameLive)
    {
        double gpu = Math.Clamp(gpu3dPct, 0.0, 100.0);
        double cpu = Math.Clamp(cpuPct, 0.0, 100.0);

        if (!is3dGameLive && gpu < 15.0)
        {
            return new BottleneckLiveSnapshot
            {
                IsEnabled = true,
                IsSensorAvailable = true,
                Gpu3dUtilizationPct = gpu,
                CpuUtilizationPct = cpu,
                Category = BottleneckCategory.Idle,
                BadgeText = "IDLE",
                BadgeColorHex = "#94A0B8",
                HudCompactText = "IDLE",
                SummaryLine = $"GPU 3D: {gpu:F0}% · CPU: {cpu:F0}% · Nessun gioco 3D sotto carico.",
                Advice = "Avvia un gioco per rilevare in tempo reale se sei limitato da GPU o CPU/RAM."
            };
        }

        if (gpu >= 92.0)
        {
            return new BottleneckLiveSnapshot
            {
                IsEnabled = true,
                IsSensorAvailable = true,
                Gpu3dUtilizationPct = gpu,
                CpuUtilizationPct = cpu,
                Category = BottleneckCategory.GpuBound,
                BadgeText = "GPU-BOUND",
                BadgeColorHex = "#60A5FA",
                HudCompactText = $"GPU {gpu:F0}%",
                SummaryLine = $"GPU 3D: {gpu:F0}% · CPU: {cpu:F0}% · Limite principale: scheda video (ideale per frame pacing stabile).",
                Advice = "Per piu' FPS: abbassa ombre/volumetriche, attiva FSR 3.1/DLSS o abilita il profilo GPU OC/UV in RyzenTuner."
            };
        }

        if (gpu < 85.0 && (is3dGameLive || cpu >= 55.0))
        {
            return new BottleneckLiveSnapshot
            {
                IsEnabled = true,
                IsSensorAvailable = true,
                Gpu3dUtilizationPct = gpu,
                CpuUtilizationPct = cpu,
                Category = BottleneckCategory.CpuOrRamBound,
                BadgeText = "CPU/RAM-BOUND",
                BadgeColorHex = "#FBBF24",
                HudCompactText = $"CPU LIM ({gpu:F0}%)",
                SummaryLine = $"GPU 3D: {gpu:F0}% · CPU: {cpu:F0}% · La GPU sta aspettando CPU/RAM (o un FPS cap attivo).",
                Advice = "Per piu' 1% Low: verifica RenderWorkerCount, chiudi app background con Boost e attiva PBO/CO o XMP/EXPO in RyzenTuner."
            };
        }

        return new BottleneckLiveSnapshot
        {
            IsEnabled = true,
            IsSensorAvailable = true,
            Gpu3dUtilizationPct = gpu,
            CpuUtilizationPct = cpu,
            Category = BottleneckCategory.Balanced,
            BadgeText = "BILANCIATO",
            BadgeColorHex = "#4ADE80",
            HudCompactText = $"BAL {gpu:F0}%",
            SummaryLine = $"GPU 3D: {gpu:F0}% · CPU: {cpu:F0}% · Bilanciamento ottimale tra CPU e GPU.",
            Advice = "Ottimo equilibrio: se vuoi latenza ancora inferiore, imposta un cap FPS stabile (Hz - 3)."
        };
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            ClosePdhLocked();
        }
    }
}
