using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace HypeBoost;

public static class NativeHelper
{
    public static readonly Guid UltimatePerformanceGuid = new("e9a42b02-d5df-448d-aa00-03f14749eb61");
    public static readonly Guid HighPerformanceGuid = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid BalancedGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid SubPciExpressGuid = new("501a4d13-42af-4429-9fd1-a8218c268e20");
    public static readonly Guid PciExpressAspmGuid = new("ee12f906-d277-404b-b6da-e5fa1a576df5");
    public static readonly Guid SubUsbGuid = new("2a737441-1930-4402-8d77-b2bebba308a3");
    public static readonly Guid UsbSelectiveSuspendGuid = new("48e6b7a6-50f5-4782-a5d4-53bb8f07e226");
    private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";

    // ---- Memoria fisica (GlobalMemoryStatusEx) ----
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    public static ulong GetAvailablePhysicalMemoryBytes()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref status) ? status.ullAvailPhys : 0;
    }

    public static (long AvailableMB, long TotalMB) QueryPhysicalMemoryMB()
    {
        try
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status))
                return ((long)(status.ullAvailPhys / 1048576UL), (long)(status.ullTotalPhys / 1048576UL));
        }
        catch { }
        return (0, 0);
    }

    // ---- DWM Dark Window Frame ----
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void ApplyDarkWindowFrame(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            int useDark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int borderColor = 0x00382B25; // COLORREF BGR for #252B38 (neutral Fluent dark border)
            DwmSetWindowAttribute(hwnd, 34, ref borderColor, sizeof(int)); // DWMWA_BORDER_COLOR
            int cornerPref = 2; // DWMWCP_ROUND (Windows 11 rounded corners)
            DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE
        }
        catch { }
    }

    // ---- Rilevamento CPU & RyzenTuner ----
    public static string GetCpuBrandName()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", false);
            return (k?.GetValue("ProcessorNameString")?.ToString() ?? "").Trim();
        }
        catch { return ""; }
    }

    public static bool IsDualCcdX3dCpu()
    {
        string cpu = GetCpuBrandName();
        return cpu.Contains("7900X3D", StringComparison.OrdinalIgnoreCase) ||
               cpu.Contains("7950X3D", StringComparison.OrdinalIgnoreCase) ||
               cpu.Contains("9900X3D", StringComparison.OrdinalIgnoreCase) ||
               cpu.Contains("9950X3D", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRyzenTunerRunning()
    {
        Process[] procs = Array.Empty<Process>();
        try
        {
            procs = Process.GetProcessesByName("RyzenTuner");
            return procs.Length > 0;
        }
        catch { return false; }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }
    }

    // ---- Topologia CPU reale (core fisici / P-core vs E-core via GetLogicalProcessorInformationEx) ----
    private const int RelationProcessorCore = 0;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(
        int relationshipType,
        IntPtr buffer,
        ref uint returnedLength);

    public static CpuTopologyInfo GetCpuTopology()
    {
        int logical = Math.Max(1, Environment.ProcessorCount);
        IntPtr buf = IntPtr.Zero;
        try
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref len);
            if (len > 0 && len <= 1024 * 1024)
            {
                buf = Marshal.AllocHGlobal((int)len);
                if (GetLogicalProcessorInformationEx(RelationProcessorCore, buf, ref len))
                {
                    var cores = new List<(byte EffClass, ulong Mask)>();
                    int offset = 0;
                    while (offset + 32 <= (int)len)
                    {
                        int rel = Marshal.ReadInt32(buf, offset);
                        uint size = (uint)Marshal.ReadInt32(buf, offset + 4);
                        if (size < 32 || offset + (long)size > len) break;
                        if (rel == RelationProcessorCore)
                        {
                            byte effClass = Marshal.ReadByte(buf, offset + 9);
                            ushort groupCount = (ushort)Marshal.ReadInt16(buf, offset + 30);
                            ulong mask = 0;
                            if (groupCount >= 1 && offset + 40 <= (int)len)
                            {
                                ushort group = (ushort)Marshal.ReadInt16(buf, offset + 40);
                                if (group == 0)
                                    mask = unchecked((ulong)Marshal.ReadInt64(buf, offset + 32));
                            }
                            cores.Add((effClass, mask));
                        }
                        offset += (int)size;
                    }

                    if (cores.Count > 0)
                    {
                        byte maxClass = cores.Max(c => c.EffClass);
                        byte minClass = cores.Min(c => c.EffClass);
                        bool isHybrid = maxClass != minClass;
                        int pCores = isHybrid ? cores.Count(c => c.EffClass == maxClass) : cores.Count;
                        int eCores = isHybrid ? cores.Count - pCores : 0;
                        ulong pMask = 0;
                        foreach (var c in cores)
                        {
                            if (!isHybrid || c.EffClass == maxClass)
                                pMask |= c.Mask;
                        }
                        return new CpuTopologyInfo(cores.Count, Math.Max(1, pCores), eCores, logical, isHybrid, pMask);
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
        }

        int fallbackPhys = Math.Max(1, logical / 2);
        return new CpuTopologyInfo(fallbackPhys, fallbackPhys, 0, logical, false, 0);
    }

    /// <summary>
    /// Computes the target CPU affinity mask for a game based on user preference (P-cores only or Primary CCD0 for Dual-CCD X3D).
    /// Returns 0 when Default or unsafe (&gt;64 logical processors or inapplicable).
    /// </summary>
    public static ulong BuildGameAffinityMask(GameAffinityMode mode, CpuTopologyInfo topo, bool isDualCcdX3d)
    {
        if (mode == GameAffinityMode.Default || topo.LogicalProcessors < 4 || topo.LogicalProcessors > 64)
            return 0;

        if (mode == GameAffinityMode.PerformanceCoresOnly)
        {
            if (topo.PerformanceCoreMask != 0)
                return topo.PerformanceCoreMask;
            if (topo.IsHybrid)
            {
                int pThreads = Math.Clamp(topo.PerformanceCores * 2, 2, topo.LogicalProcessors);
                return pThreads >= 64 ? ulong.MaxValue : ((1UL << pThreads) - 1UL);
            }
            return 0;
        }

        if (mode == GameAffinityMode.PrimaryCcdOnly)
        {
            int ccdThreads = isDualCcdX3d
                ? Math.Clamp(topo.LogicalProcessors / 2, 4, 16)
                : Math.Clamp(topo.LogicalProcessors / 2, 4, 16);
            return ccdThreads >= 64 ? ulong.MaxValue : ((1UL << ccdThreads) - 1UL);
        }

        return 0;
    }

    /// <summary>
    /// Computes the optimal Call of Duty RendererWorkerCount using real physical P-cores:
    /// - Uses P-cores only (ignores SMT/Hyper-Threading and Intel E-cores).
    /// - On Dual-CCD Ryzen X3D caps to 7 so rendering stays inside the 8-core 3D V-Cache CCD.
    /// - Leaves 1 physical core free for OS/audio/networking (clamped to [4..12]).
    /// </summary>
    public static int ComputeRecommendedCodWorkerCount(CpuTopologyInfo topo, bool isDualCcdX3d)
    {
        int pCores = Math.Max(1, topo.PerformanceCores);
        if (isDualCcdX3d)
            return Math.Clamp(Math.Min(7, pCores - 1), 4, 8);
        if (pCores <= 4)
            return Math.Max(2, pCores);
        return Math.Clamp(pCores - 1, 4, 12);
    }

    // ---- Rilevamento GPU primaria, VRAM & Architettura Upscaler ----
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

    private const uint CmFilterPresent = 0x00000100;
    private const uint CmFilterClass = 0x00000200;

    public static GpuHardwareInfo DetectPrimaryGpu()
    {
        var pciDevices = EnumeratePresentPciDisplayInstances();
        var candidates = new List<GpuHardwareInfo>();

        try
        {
            using var displayClass = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{DisplayClassGuid}", false);
            if (displayClass != null)
            {
                foreach (string sub in displayClass.GetSubKeyNames())
                {
                    if (sub.Length != 4) continue;
                    using var sk = displayClass.OpenSubKey(sub, false);
                    if (sk == null) continue;
                    string name = (sk.GetValue("DriverDesc")?.ToString() ?? "").Trim();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Indirect Display", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
                        continue;

                    ulong vramBytes = ReadGpuVramBytes(sk);
                    ulong vramMB = vramBytes > 0 ? vramBytes / 1048576UL : 0;
                    string matchId = (sk.GetValue("MatchingDeviceId")?.ToString() ?? "").Trim();
                    string pciId = MatchPciInstanceId(pciDevices, matchId, name);
                    string vendor = DetectGpuVendor(name, matchId);
                    bool discrete = IsLikelyDiscreteGpu(name, vendor, vramMB);
                    var advice = AnalyzeGpuUpscalerAdvice(name, vramMB);

                    candidates.Add(new GpuHardwareInfo
                    {
                        Name = name,
                        Vendor = vendor,
                        Architecture = advice.Architecture,
                        VramMB = vramMB,
                        PciInstanceId = pciId,
                        IsDiscrete = discrete
                    });
                }
            }
        }
        catch { }

        if (candidates.Count == 0)
            return new GpuHardwareInfo();

        return candidates
            .OrderByDescending(g => g.IsDiscrete)
            .ThenByDescending(g => g.VramMB)
            .ThenByDescending(g => !string.IsNullOrEmpty(g.PciInstanceId))
            .First();
    }

    private static List<string> EnumeratePresentPciDisplayInstances()
    {
        var list = new List<string>();
        try
        {
            if (CM_Get_Device_ID_List_SizeW(out uint len, DisplayClassGuid, CmFilterClass | CmFilterPresent) == 0 && len > 1)
            {
                var buf = new char[len];
                if (CM_Get_Device_ID_ListW(DisplayClassGuid, buf, len, CmFilterClass | CmFilterPresent) == 0)
                {
                    foreach (string id in new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (id.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase))
                            list.Add(id);
                    }
                }
            }
        }
        catch { }
        return list;
    }

    private static string MatchPciInstanceId(List<string> pciDevices, string matchingDeviceId, string gpuName)
    {
        if (pciDevices.Count == 0) return "";
        if (!string.IsNullOrWhiteSpace(matchingDeviceId))
        {
            string normMatch = matchingDeviceId.Trim().ToUpperInvariant();
            string? exact = pciDevices.FirstOrDefault(p => p.StartsWith(normMatch, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;

            // Fallback match by VEN_xxxx&DEV_xxxx prefix
            int devIdx = normMatch.IndexOf("&DEV_", StringComparison.Ordinal);
            if (devIdx > 0 && devIdx + 9 <= normMatch.Length)
            {
                string venDev = normMatch[..(devIdx + 9)];
                string? byVenDev = pciDevices.FirstOrDefault(p => p.StartsWith(venDev, StringComparison.OrdinalIgnoreCase));
                if (byVenDev != null) return byVenDev;
            }
        }

        string vendorTag = gpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? "VEN_10DE"
            : (gpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) || gpuName.Contains("Radeon", StringComparison.OrdinalIgnoreCase)) ? "VEN_1002"
            : gpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "VEN_8086"
            : "";
        if (vendorTag.Length > 0)
        {
            string? byVen = pciDevices.FirstOrDefault(p => p.Contains(vendorTag, StringComparison.OrdinalIgnoreCase));
            if (byVen != null) return byVen;
        }
        return pciDevices.Count == 1 ? pciDevices[0] : "";
    }

    private static ulong ReadGpuVramBytes(RegistryKey sk)
    {
        try
        {
            object? qw = sk.GetValue("HardwareInformation.qwMemorySize");
            if (qw is long l && l > 0) return (ulong)l;
            if (qw is ulong ul && ul > 0) return ul;
            if (qw is byte[] b8 && b8.Length >= 8) return BitConverter.ToUInt64(b8, 0);

            object? dw = sk.GetValue("HardwareInformation.MemorySize");
            if (dw is int iv && iv > 0) return (ulong)(uint)iv;
            if (dw is uint uiv && uiv > 0) return uiv;
            if (dw is byte[] b4 && b4.Length >= 4) return BitConverter.ToUInt32(b4, 0);
        }
        catch { }
        return 0;
    }

    private static string DetectGpuVendor(string name, string matchId)
    {
        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || name.Contains("GeForce", StringComparison.OrdinalIgnoreCase) || matchId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase))
            return "NVIDIA";
        if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("Radeon", StringComparison.OrdinalIgnoreCase) || matchId.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase))
            return "AMD";
        if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase) || matchId.Contains("VEN_8086", StringComparison.OrdinalIgnoreCase))
            return "Intel";
        return "Altro";
    }

    private static bool IsLikelyDiscreteGpu(string name, string vendor, ulong vramMB)
    {
        if (vendor == "NVIDIA") return true;
        if (vendor == "AMD")
        {
            if (name.Equals("AMD Radeon(TM) Graphics", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("AMD Radeon Graphics", StringComparison.OrdinalIgnoreCase))
                return false;
            return name.Contains("RX ", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("PRO ", StringComparison.OrdinalIgnoreCase) ||
                   vramMB >= 3500;
        }
        if (vendor == "Intel")
            return name.Contains("Arc ", StringComparison.OrdinalIgnoreCase) && vramMB >= 3500;
        return vramMB >= 3500;
    }

    /// <summary>
    /// Architecture-aware upscaler, low-latency tech, and CoD VRAM scale recommendation.
    /// Pure function so it can be unit-tested across RX 6900 XT (RDNA 2), RDNA 3/4, RTX 30/40/50, Intel Arc.
    /// </summary>
    public static GpuUpscalerAdvice AnalyzeGpuUpscalerAdvice(string gpuName, ulong vramMB)
    {
        string n = (gpuName ?? "").Trim();
        var (vramScale, vramRange) = ComputeRecommendedCodVramScale(vramMB);

        // AMD RDNA 4 (RX 9000)
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"\bRX\s*9\d{3}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return new GpuUpscalerAdvice
            {
                GpuName = n,
                Architecture = "AMD RDNA 4",
                VramMB = vramMB,
                HasNativeFp8 = true,
                RecommendedUpscaler = "FSR 4 (FP8 nativo)",
                LowLatencyTech = "AMD Anti-Lag 2",
                Summary = "RDNA 4 integra accelerazione FP8 nativa per FSR 4 con overhead minimo.",
                Recommendation = "Usa FSR 4 (Quality/Balanced) + Anti-Lag 2 nei titoli supportati. Evita Frame Generation negli shooter competitivi.",
                RecommendedCodVramScale = vramScale,
                RecommendedCodVramRange = vramRange
            };
        }

        // AMD RDNA 3 (RX 7000)
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"\bRX\s*7\d{3}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return new GpuUpscalerAdvice
            {
                GpuName = n,
                Architecture = "AMD RDNA 3",
                VramMB = vramMB,
                HasNativeFp8 = false,
                RecommendedUpscaler = "FSR 3.1 (FPS massimi)",
                LowLatencyTech = "AMD Anti-Lag 2 / Anti-Lag",
                Summary = "RDNA 3 non dispone di unita' FP8 native: FSR 4 via INT8 ha overhead (~8–12%) rispetto a FSR 3.1.",
                Recommendation = "Usa FSR 3.1 (Quality / Native AA) per FPS massimi. Valuta FSR 4 INT8 solo scendendo di un preset (es. Performance) se cerchi migliore stabilita' visiva.",
                RecommendedCodVramScale = vramScale,
                RecommendedCodVramRange = vramRange
            };
        }

        // AMD RDNA 2 (RX 6000, es. RX 6900 XT)
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"\bRX\s*6\d{3}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return new GpuUpscalerAdvice
            {
                GpuName = n,
                Architecture = "AMD RDNA 2",
                VramMB = vramMB,
                HasNativeFp8 = false,
                RecommendedUpscaler = "FSR 3.1 (Quality / Native AA)",
                LowLatencyTech = "AMD Anti-Lag",
                Summary = "RDNA 2 non ha unita' hardware FP8: FSR 4 in fallback INT8 costa ~10–15% di FPS extra rispetto a FSR 3.1.",
                Recommendation = "Preferisci FSR 3.1 (o XeSS DP4a se gradisci meno shimmering) per FPS puri e 1% Low stabili. Usa FSR 4 INT8 solo scendendo di un preset (es. Performance) per compensare il costo di calcolo. Attiva Anti-Lag e ReBAR/SAM.",
                RecommendedCodVramScale = vramScale,
                RecommendedCodVramRange = vramRange
            };
        }

        // AMD RDNA 1 / Vega / Polaris
        if (n.Contains("Radeon", StringComparison.OrdinalIgnoreCase) || n.Contains("AMD", StringComparison.OrdinalIgnoreCase))
        {
            return new GpuUpscalerAdvice
            {
                GpuName = n,
                Architecture = System.Text.RegularExpressions.Regex.IsMatch(n, @"\bRX\s*5\d{3}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "AMD RDNA 1" : "AMD Radeon",
                VramMB = vramMB,
                HasNativeFp8 = false,
                RecommendedUpscaler = "FSR 3.1 / FSR 2.2",
                LowLatencyTech = "AMD Anti-Lag",
                Summary = "Architettura AMD senza accelerazione ML FP8 dedicata: gli upscaler shader-based FSR 2.2/3.1 offrono il miglior rendimento.",
                Recommendation = "Usa FSR 3.1 (Quality/Balanced) + AMD Anti-Lag; evita FSR 4 INT8 per non penalizzare gli 1% Low.",
                RecommendedCodVramScale = vramScale,
                RecommendedCodVramRange = vramRange
            };
        }

        // NVIDIA RTX 40 / 50
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"\bRTX\s*(40|50)\d{2}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return new GpuUpscalerAdvice
            {
                GpuName = n,
                Architecture = n.Contains("50", StringComparison.OrdinalIgnoreCase) ? "NVIDIA Blackwell (RTX 50)" : "NVIDIA Ada Lovelace (RTX 40)",
                VramMB = vramMB,
                HasNativeFp8 = true,
                RecommendedUpscaler = "DLSS Super Resolution (Quality/Balanced)",
                LowLatencyTech = "NVIDIA Reflex On+Boost",
                Summary = "Tensor Core dedicati con supporto FP8: DLSS supera FSR sia in qualita' sia in costo computazionale.",
                Recommendation = "Usa DLSS Super Resolution + Reflex On+Boost. Disattiva Frame Generation nei giochi competitivi per non aumentare la latenza di input.",
                RecommendedCodVramScale = vramScale,
                RecommendedCodVramRange = vramRange
            };
        }

        // NVIDIA RTX 20 / 30
        if (System.Text.RegularExpressions.Regex.IsMatch(n, @"\bRTX\s*(20|30)\d{2}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        {
            return new GpuUpscalerAdvice
            {
                GpuName = n,
                Architecture = n.Contains("30", StringComparison.OrdinalIgnoreCase) ? "NVIDIA Ampere (RTX 30)" : "NVIDIA Turing (RTX 20)",
                VramMB = vramMB,
                HasNativeFp8 = false,
                RecommendedUpscaler = "DLSS Super Resolution (Quality/Balanced)",
                LowLatencyTech = "NVIDIA Reflex On+Boost",
                Summary = "Tensor Core FP16 nativi: DLSS Super Resolution offre il miglior compromesso tra FPS e nitidezza.",
                Recommendation = "Preferisci sempre DLSS a FSR dove disponibile e abilita NVIDIA Reflex On+Boost.",
                RecommendedCodVramScale = vramScale,
                RecommendedCodVramRange = vramRange
            };
        }

        // NVIDIA GTX
        if (n.Contains("GTX", StringComparison.OrdinalIgnoreCase) || n.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
        {
            return new GpuUpscalerAdvice
            {
                GpuName = n,
                Architecture = "NVIDIA GTX",
                VramMB = vramMB,
                HasNativeFp8 = false,
                RecommendedUpscaler = "FSR 3.1 / NIS",
                LowLatencyTech = "NVIDIA Reflex / Low Latency Ultra",
                Summary = "GPU senza Tensor Core per DLSS: FSR 3.1 e NIS sono le scelte piu' leggere.",
                Recommendation = "Usa FSR 3.1 (Quality/Balanced) + Reflex dove disponibile.",
                RecommendedCodVramScale = vramScale,
                RecommendedCodVramRange = vramRange
            };
        }

        // Intel Arc
        if (n.Contains("Arc", StringComparison.OrdinalIgnoreCase))
        {
            return new GpuUpscalerAdvice
            {
                GpuName = n,
                Architecture = "Intel Arc (XMX)",
                VramMB = vramMB,
                HasNativeFp8 = false,
                RecommendedUpscaler = "Intel XeSS (XMX nativo)",
                LowLatencyTech = "Intel XeLL",
                Summary = "Unita' XMX hardware dedicate per XeSS con qualita' e stabilita' temporale superiori a FSR su Arc.",
                Recommendation = "Preferisci XeSS (XMX) nei giochi supportati e assicurati che Resizable BAR sia attivo nel BIOS.",
                RecommendedCodVramScale = vramScale,
                RecommendedCodVramRange = vramRange
            };
        }

        return new GpuUpscalerAdvice
        {
            GpuName = string.IsNullOrWhiteSpace(n) ? "GPU Generica" : n,
            Architecture = "Generica",
            VramMB = vramMB,
            HasNativeFp8 = false,
            RecommendedUpscaler = "FSR 3.1 / XeSS",
            LowLatencyTech = "Anti-Lag / Reflex in-game",
            Summary = "Usa l'upscaler nativo del gioco e verifica i guadagni reali con il Benchmark A/B di HypeBoost.",
            Recommendation = "Imposta un cap FPS in-game 3 FPS sotto gli Hz del monitor per ridurre latenza e stutter.",
            RecommendedCodVramScale = vramScale,
            RecommendedCodVramRange = vramRange
        };
    }

    public static (double Scale, string Range) ComputeRecommendedCodVramScale(ulong vramMB)
    {
        if (vramMB == 0) return (0.70, "0.65–0.75");
        if (vramMB <= 8400) return (0.60, "0.55–0.65");
        if (vramMB < 14336) return (0.70, "0.65–0.75");
        return (0.80, "0.75–0.85");
    }

    // ---- Power Plan (powrprof.dll) ----
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerEnumerate(
        IntPtr rootPowerKey,
        IntPtr schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        uint accessFlags,
        uint index,
        byte[] buffer,
        ref uint bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    private static extern uint PowerReadFriendlyName(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid,
        IntPtr powerSettingGuid,
        byte[]? buffer,
        ref uint bufferSize);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        out uint acValueIndex);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subGroupOfPowerSettingsGuid,
        ref Guid powerSettingGuid,
        uint acValueIndex);

    public static bool TryReadPcieAspmAcValue(Guid schemeGuid, out uint acValueIndex)
    {
        acValueIndex = 0;
        if (schemeGuid == Guid.Empty) return false;
        try
        {
            Guid s = schemeGuid;
            Guid sub = SubPciExpressGuid;
            Guid set = PciExpressAspmGuid;
            return PowerReadACValueIndex(IntPtr.Zero, ref s, ref sub, ref set, out acValueIndex) == 0;
        }
        catch { return false; }
    }

    public static bool TryWritePcieAspmAcValue(Guid schemeGuid, uint acValueIndex)
    {
        if (schemeGuid == Guid.Empty) return false;
        try
        {
            Guid s = schemeGuid;
            Guid sub = SubPciExpressGuid;
            Guid set = PciExpressAspmGuid;
            if (PowerWriteACValueIndex(IntPtr.Zero, ref s, ref sub, ref set, acValueIndex) != 0)
                return false;
            PowerSetActiveScheme(IntPtr.Zero, ref s);
            return true;
        }
        catch { return false; }
    }

    public static bool TryReadUsbSelectiveSuspendAcValue(Guid schemeGuid, out uint acValueIndex)
    {
        acValueIndex = 0;
        if (schemeGuid == Guid.Empty) return false;
        try
        {
            Guid s = schemeGuid;
            Guid sub = SubUsbGuid;
            Guid set = UsbSelectiveSuspendGuid;
            return PowerReadACValueIndex(IntPtr.Zero, ref s, ref sub, ref set, out acValueIndex) == 0;
        }
        catch { return false; }
    }

    public static bool TryWriteUsbSelectiveSuspendAcValue(Guid schemeGuid, uint acValueIndex)
    {
        if (schemeGuid == Guid.Empty) return false;
        try
        {
            Guid s = schemeGuid;
            Guid sub = SubUsbGuid;
            Guid set = UsbSelectiveSuspendGuid;
            if (PowerWriteACValueIndex(IntPtr.Zero, ref s, ref sub, ref set, acValueIndex) != 0)
                return false;
            PowerSetActiveScheme(IntPtr.Zero, ref s);
            return true;
        }
        catch { return false; }
    }

    // ---- Mouse Enhance Pointer Precision live apply (SPI_SETMOUSE) ----
    private const uint SpiSetMouse = 0x0004;
    private const uint SpifUpdateIniFile = 0x01;
    private const uint SpifSendChange = 0x02;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, int[] pvParam, uint fWinIni);

    public static bool TryApplyMouseParamsLive(int threshold1, int threshold2, int speed)
    {
        try
        {
            int[] mouseParams = { threshold1, threshold2, speed };
            return SystemParametersInfoW(SpiSetMouse, 0, mouseParams, SpifUpdateIniFile | SpifSendChange);
        }
        catch { return false; }
    }

    private const uint AccessScheme = 16;

    public static Guid GetActivePowerPlanGuid()
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out ptr) == 0 && ptr != IntPtr.Zero)
                return Marshal.PtrToStructure<Guid>(ptr);
        }
        catch { }
        finally
        {
            if (ptr != IntPtr.Zero) LocalFree(ptr);
        }
        return Guid.Empty;
    }

    public static bool SetPowerPlan(Guid schemeGuid)
    {
        if (schemeGuid == Guid.Empty) return false;
        try
        {
            var g = schemeGuid;
            return PowerSetActiveScheme(IntPtr.Zero, ref g) == 0;
        }
        catch { return false; }
    }

    public static List<WindowsPowerPlan> GetPowerPlans()
    {
        var plans = new List<WindowsPowerPlan>();
        Guid active = GetActivePowerPlanGuid();
        try
        {
            byte[] guidBuf = new byte[16];
            for (uint idx = 0; idx < 32; idx++)
            {
                uint size = (uint)guidBuf.Length;
                if (PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, idx, guidBuf, ref size) != 0)
                    break;
                var schemeGuid = new Guid(guidBuf);
                string name = ReadPowerPlanName(schemeGuid);
                if (string.IsNullOrWhiteSpace(name)) name = schemeGuid.ToString();
                plans.Add(new WindowsPowerPlan
                {
                    SchemeGuid = schemeGuid,
                    Name = name,
                    IsActive = schemeGuid == active
                });
            }
        }
        catch { }
        return plans;
    }

    private static string ReadPowerPlanName(Guid schemeGuid)
    {
        try
        {
            uint size = 0;
            var g = schemeGuid;
            PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, null, ref size);
            if (size == 0 || size > 4096) return "";
            byte[] buf = new byte[size];
            if (PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, buf, ref size) != 0)
                return "";
            return Encoding.Unicode.GetString(buf).TrimEnd('\0').Trim();
        }
        catch { return ""; }
    }

    public static bool TryActivateGamingPowerPlan(out Guid previousGuid, out string planName)
    {
        previousGuid = GetActivePowerPlanGuid();
        planName = "";
        if (previousGuid == UltimatePerformanceGuid || previousGuid == HighPerformanceGuid)
            return false;

        if (SetPowerPlan(UltimatePerformanceGuid))
        {
            planName = "Prestazioni Eccellenti (Ultimate)";
            return true;
        }
        if (SetPowerPlan(HighPerformanceGuid))
        {
            planName = "Prestazioni Elevate";
            return true;
        }
        return false;
    }

    // ---- CommandLine nativa via NtQueryInformationProcess (zero WMI!) ----
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        IntPtr processInformation,
        int processInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    public static string GetProcessCommandLine(int pid)
    {
        IntPtr hProc = IntPtr.Zero;
        IntPtr buf = IntPtr.Zero;
        try
        {
            hProc = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
            if (hProc == IntPtr.Zero) return "";

            int retLen = 0;
            NtQueryInformationProcess(hProc, ProcessCommandLineInformation, IntPtr.Zero, 0, out retLen);
            if (retLen <= 0 || retLen > 65536) return "";

            buf = Marshal.AllocHGlobal(retLen);
            if (NtQueryInformationProcess(hProc, ProcessCommandLineInformation, buf, retLen, out _) != 0)
                return "";

            var ustr = Marshal.PtrToStructure<UNICODE_STRING>(buf);
            if (ustr.Buffer == IntPtr.Zero || ustr.Length == 0) return "";
            return Marshal.PtrToStringUni(ustr.Buffer, ustr.Length / 2) ?? "";
        }
        catch { return ""; }
        finally
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            if (hProc != IntPtr.Zero) CloseHandle(hProc);
        }
    }

    public static string SplitCommandLine(string? cmdLine, string? exePath)
    {
        if (string.IsNullOrWhiteSpace(cmdLine)) return "";
        string trimmed = cmdLine.Trim();
        if (trimmed.StartsWith("\"", StringComparison.Ordinal))
        {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 0 && endQuote + 1 < trimmed.Length)
                return trimmed.Substring(endQuote + 1).Trim();
            return "";
        }
        if (!string.IsNullOrWhiteSpace(exePath) &&
            trimmed.StartsWith(exePath, StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.Length > exePath.Length ? trimmed.Substring(exePath.Length).Trim() : "";
        }
        int firstSpace = trimmed.IndexOf(' ');
        return firstSpace > 0 && firstSpace + 1 < trimmed.Length ? trimmed.Substring(firstSpace + 1).Trim() : "";
    }

    // ---- Rilancio de-elevato tramite token di explorer.exe ----
    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        int impersonationLevel,
        int tokenType,
        out IntPtr phNewToken);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithTokenW(
        IntPtr hToken,
        uint dwLogonFlags,
        string? lpApplicationName,
        string lpCommandLine,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const uint TokenAssignPrimary = 0x0001;
    private const uint TokenAdjustDefault = 0x0080;
    private const uint TokenAdjustSessionId = 0x0100;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const uint LogonWithProfile = 0x00000001;
    private const uint CreateUnicodeEnvironment = 0x00000400;

    public static void LaunchAsNormalUser(string path, string? args, string? workingDir, out bool deElevated)
    {
        deElevated = false;
        string? dir = !string.IsNullOrWhiteSpace(workingDir) && Directory.Exists(workingDir)
            ? workingDir
            : Path.GetDirectoryName(path);
        string cmdLine = "\"" + path + "\"" + (string.IsNullOrWhiteSpace(args) ? "" : " " + args);

        IntPtr shellProcess = IntPtr.Zero;
        IntPtr shellToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        PROCESS_INFORMATION pi = default;

        try
        {
            IntPtr shellWnd = GetShellWindow();
            if (shellWnd != IntPtr.Zero)
            {
                GetWindowThreadProcessId(shellWnd, out uint shellPid);
                if (shellPid != 0)
                {
                    shellProcess = OpenProcess(ProcessQueryLimitedInformation, false, shellPid);
                    if (shellProcess != IntPtr.Zero &&
                        OpenProcessToken(shellProcess, TokenDuplicate | TokenQuery, out shellToken))
                    {
                        uint access = TokenAssignPrimary | TokenDuplicate | TokenQuery | TokenAdjustDefault | TokenAdjustSessionId;
                        if (DuplicateTokenEx(shellToken, access, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
                        {
                            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = @"winsta0\default" };
                            if (CreateProcessWithTokenW(primaryToken, LogonWithProfile, null, cmdLine, CreateUnicodeEnvironment, IntPtr.Zero, dir, ref si, out pi))
                            {
                                deElevated = true;
                                return;
                            }
                        }
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);
            if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
            if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
            if (shellToken != IntPtr.Zero) CloseHandle(shellToken);
            if (shellProcess != IntPtr.Zero) CloseHandle(shellProcess);
        }

        var psi = new ProcessStartInfo(path)
        {
            Arguments = args ?? "",
            WorkingDirectory = dir ?? "",
            UseShellExecute = true
        };
        using var _ = Process.Start(psi);
    }
}
