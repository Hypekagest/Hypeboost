using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace HypeBoost;

/// <summary>
/// Universal hardware/OS gaming bottleneck audit (zero kernel drivers, Intel + AMD, NVIDIA + Radeon):
/// - Real PCIe Resizable BAR / AMD SAM aperture via cfgmgr32.dll (with registry fallback).
/// - Windows VBS / Memory Integrity (HVCI).
/// - Display Refresh Rate check via EnumDisplaySettingsW.
/// - Heavy background RAM consumers detection.
/// - Optional Call of Duty RendererWorkerCount config audit.
/// </summary>
public static class BottleneckAuditService
{
    private const uint CmGetIdListFilterPresent = 0x00000100;
    private const uint CmGetIdListFilterClass = 0x00000200;
    private const uint AllocLogConf = 0x00000002;
    private const uint ResTypeMem = 0x00000001;
    private const uint ResTypeMemLarge = 0x00000007;
    private const string DisplayClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const int EnumCurrentSettings = -1;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint pulLen, string pszFilter, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_ID_ListW(string pszFilter, [Out] char[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint pdnDevInst, string pDeviceID, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_First_Log_Conf(out IntPtr plcLogConf, uint dnDevInst, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_Next_Res_Des(out IntPtr prdResDes, IntPtr rdResDes, uint forResource, out uint pResourceID, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_Res_Des_Data_Size(out uint pulSize, IntPtr rdResDes, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_Res_Des_Data(IntPtr rdResDes, [Out] byte[] buffer, uint bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Free_Log_Conf_Handle(IntPtr lcLogConf);

    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Free_Res_Des_Handle(IntPtr rdResDes);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DEVMODEW devMode);

    public static List<BottleneckAuditItem> RunFullAudit()
    {
        var items = new List<BottleneckAuditItem>();

        // 0. GPU Architecture & Upscaler Advisor (es. RX 6900 XT RDNA 2 -> FSR 3.1 vs FSR 4 INT8)
        var gpu = NativeHelper.DetectPrimaryGpu();
        var advice = NativeHelper.AnalyzeGpuUpscalerAdvice(gpu.Name, gpu.VramMB);
        var topo = NativeHelper.GetCpuTopology();
        string vramLabel = gpu.VramMB >= 1024 ? $"{gpu.VramMB / 1024.0:0.#} GB VRAM" : "VRAM N/D";
        items.Add(new BottleneckAuditItem
        {
            Id = "gpu_upscaler",
            Title = $"GPU & Upscaler Advisor ({advice.Architecture})",
            StatusValue = $"{gpu.Name} ({vramLabel}) · Consigliato: {advice.RecommendedUpscaler} · {advice.LowLatencyTech}",
            ImpactBadge = advice.HasNativeFp8 ? "FP8 NATIVO" : "ARCH-AWARE",
            Explanation = advice.Summary,
            Recommendation = advice.Recommendation,
            Severity = AuditSeverity.Info
        });

        // 1. Resizable BAR / AMD SAM
        var (rebarOn, barMB, src) = DetectResizableBarStatus();
        if (rebarOn == true)
        {
            items.Add(new BottleneckAuditItem
            {
                Id = "rebar",
                Title = "Resizable BAR / AMD SAM",
                StatusValue = barMB >= 1024 ? $"Attivo ({barMB} MB · {src})" : $"Attivo ({src})",
                ImpactBadge = "OK",
                Explanation = "La CPU puo' accedere direttamente all'intera VRAM GPU riducendo la latenza di caricamento asset.",
                Recommendation = "Nessuna azione richiesta.",
                Severity = AuditSeverity.Ok
            });
        }
        else if (rebarOn == false)
        {
            items.Add(new BottleneckAuditItem
            {
                Id = "rebar",
                Title = "Resizable BAR / AMD SAM",
                StatusValue = barMB > 0 ? $"Disattivo (BAR {barMB} MB · {src})" : $"Disattivo ({src})",
                ImpactBadge = "+3%..+12% FPS",
                Explanation = "La GPU usa una finestra PCIe legacy piccola invece di tutta la VRAM.",
                Recommendation = "Abilita 'Above 4G Decoding' e 'Resizable BAR / Smart Access Memory' nel BIOS.",
                Severity = AuditSeverity.Warning
            });
        }
        else
        {
            items.Add(new BottleneckAuditItem
            {
                Id = "rebar",
                Title = "Resizable BAR / AMD SAM",
                StatusValue = "Non determinabile senza Admin",
                ImpactBadge = "INFO",
                Explanation = "Per leggere le aperture PCIe e' richiesto accesso Amministratore.",
                Recommendation = "Avvia HypeBoost come Amministratore per la verifica esatta.",
                Severity = AuditSeverity.Info
            });
        }

        // 2. VBS / HVCI (Memory Integrity)
        bool vbsOn = DetectVbsOrHvciEnabled(out string vbsDetail);
        items.Add(new BottleneckAuditItem
        {
            Id = "vbs",
            Title = "Windows VBS / Integrita' Memoria (HVCI)",
            StatusValue = vbsOn ? $"Attivo ({vbsDetail})" : "Disattivo",
            ImpactBadge = vbsOn ? "+4%..+9% FPS CPU" : "OK",
            Explanation = vbsOn
                ? "La virtualizzazione di sicurezza aggiunge overhead alle chiamate driver/kernel, riducendo soprattutto gli 1% Low nei giochi CPU-bound."
                : "Nessun overhead di virtualizzazione VBS/HVCI attivo.",
            Recommendation = vbsOn
                ? "Opzionale: valuta se disattivarlo in Sicurezza di Windows > Isolamento core (conoscendo il trade-off di sicurezza)."
                : "Nessuna azione richiesta.",
            Severity = vbsOn ? AuditSeverity.Info : AuditSeverity.Ok
        });

        // 3. Refresh Rate Monitor Principale + Cap FPS consigliato
        var (w, h, hz) = GetPrimaryDisplayMode();
        if (hz > 0)
        {
            bool lowHz = hz <= 60;
            uint capTarget = hz > 60 ? hz - 3 : hz;
            items.Add(new BottleneckAuditItem
            {
                Id = "display_hz",
                Title = "Frequenza aggiornamento monitor principale",
                StatusValue = $"{w}×{h} @ {hz} Hz" + (!lowHz ? $" · Cap in-game consigliato: {capTarget} FPS" : ""),
                ImpactBadge = lowHz ? "VERIFICA Hz" : "OK",
                Explanation = lowHz
                    ? "Il monitor principale e' impostato a 60 Hz: molti monitor da 120/144/165/240 Hz restano a 60 Hz dopo un aggiornamento driver."
                    : $"Refresh rate elevato attivo ({hz} Hz). Limitare gli FPS in-game a ~{capTarget} FPS riduce coda GPU e input lag con VRR/FreeSync/G-Sync.",
                Recommendation = lowHz
                    ? "Controlla Impostazioni Windows > Schermo > Schermo avanzato."
                    : $"Imposta il cap FPS in-game a {capTarget} FPS + {advice.LowLatencyTech}.",
                Severity = lowHz ? AuditSeverity.Warning : AuditSeverity.Ok
            });
        }

        // 4. Processi pesanti in RAM (> 180 MB)
        var hogs = FindHeavyBackgroundProcesses();
        if (hogs.Count > 0)
        {
            string summary = string.Join(", ", hogs.Take(4).Select(x => $"{x.Name} ({x.MemoryMB:F0} MB)"));
            items.Add(new BottleneckAuditItem
            {
                Id = "ram_hogs",
                Title = "App in background ad alto consumo RAM",
                StatusValue = $"{hogs.Count} rilevate: {summary}",
                ImpactBadge = "OTTIMIZZABILE",
                Explanation = "Queste applicazioni occupano RAM e generano wakeup CPU mentre giochi.",
                Recommendation = "Impostale su 'Chiudi' o 'Limita' nella vista Boost & Liste di HypeBoost.",
                Severity = AuditSeverity.Warning
            });
        }
        else
        {
            items.Add(new BottleneckAuditItem
            {
                Id = "ram_hogs",
                Title = "App in background ad alto consumo RAM",
                StatusValue = "Pulito",
                ImpactBadge = "OK",
                Explanation = "Nessuna app rumorosa > 180 MB rilevata in esecuzione.",
                Recommendation = "Nessuna azione richiesta.",
                Severity = AuditSeverity.Ok
            });
        }

        // 5. Call of Duty RendererWorkerCount (delega al parser unificato :0.0 / @0; / .txt0 / .txt1)
        var codPlan = GameConfigOptimizerService.AnalyzeCodConfig(null, topo, NativeHelper.IsDualCcdX3dCpu(), gpu, hz);
        var workerItem = codPlan.Settings.FirstOrDefault(s => s.Key.Equals("RendererWorkerCount", StringComparison.OrdinalIgnoreCase));
        if (codPlan.Found && workerItem != null && workerItem.FoundInFile && !workerItem.IsOptimal)
        {
            items.Add(new BottleneckAuditItem
            {
                Id = "cod_workers",
                Title = $"Call of Duty ({codPlan.ConfigFileName})",
                StatusValue = $"RendererWorkerCount = {workerItem.CurrentValue} (CPU: {topo.PerformanceCores} P-core fisici)",
                ImpactBadge = $"Consigliato: {workerItem.RecommendedValue}",
                Explanation = "Un valore errato di RendererWorkerCount puo' causare stutter e sottoutilizzo dei core nei titoli Call of Duty.",
                Recommendation = $"Usa il Multi-Game Config Optimizer Hub qui sotto per aggiornarlo a {workerItem.RecommendedValue} con backup automatico.",
                Severity = AuditSeverity.Warning
            });
        }

        return items;
    }

    public static (bool? Enabled, ulong MaxBarMB, string Source) DetectResizableBarStatus()
    {
        bool inspected = false;
        ulong maxBarMB = 0;
        try
        {
            if (CM_Get_Device_ID_List_SizeW(out uint len, DisplayClassGuid, CmGetIdListFilterClass | CmGetIdListFilterPresent) == 0 && len > 1)
            {
                var buf = new char[len];
                if (CM_Get_Device_ID_ListW(DisplayClassGuid, buf, len, CmGetIdListFilterClass | CmGetIdListFilterPresent) == 0)
                {
                    string[] ids = new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                    foreach (string id in ids)
                    {
                        if (!id.StartsWith("PCI\\", StringComparison.OrdinalIgnoreCase)) continue;
                        if (CM_Locate_DevNodeW(out uint devInst, id, 0) != 0) continue;
                        if (CM_Get_First_Log_Conf(out IntPtr logConf, devInst, AllocLogConf) != 0) continue;
                        inspected = true;
                        try
                        {
                            ulong devMax = Math.Max(
                                FindMaxMemoryDescriptorMB(logConf, ResTypeMemLarge),
                                FindMaxMemoryDescriptorMB(logConf, ResTypeMem));
                            if (devMax > maxBarMB) maxBarMB = devMax;
                        }
                        finally { CM_Free_Log_Conf_Handle(logConf); }
                    }
                }
            }
        }
        catch { }

        if (inspected)
            return maxBarMB >= 1024 ? (true, maxBarMB, "PCIe Large Memory Range") : (false, maxBarMB, "PCIe Standard BAR");

        try
        {
            using var displayClass = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{DisplayClassGuid}");
            if (displayClass != null)
            {
                foreach (string sub in displayClass.GetSubKeyNames())
                {
                    if (sub.Length != 4) continue;
                    using var sk = displayClass.OpenSubKey(sub);
                    object? v = sk?.GetValue("KMD_RebarControlMode") ?? sk?.GetValue("KMD_ReBarEnabled") ?? sk?.GetValue("EnableResizableBar");
                    if (v is int iv) return (iv != 0, 0, "Driver Registry");
                    if (v is byte[] bv && bv.Length > 0) return (bv[0] != 0, 0, "Driver Registry");
                }
            }
        }
        catch { }

        return (null, 0, "Non determinabile");
    }

    private static ulong FindMaxMemoryDescriptorMB(IntPtr logConf, uint resType)
    {
        ulong maxMB = 0;
        IntPtr current = logConf;
        bool freeCurrent = false;
        for (int guard = 0; guard < 32; guard++)
        {
            if (CM_Get_Next_Res_Des(out IntPtr next, current, resType, out _, 0) != 0) break;
            if (freeCurrent) CM_Free_Res_Des_Handle(current);
            current = next;
            freeCurrent = true;
            if (CM_Get_Res_Des_Data_Size(out uint sz, current, 0) == 0 && sz >= 24 && sz <= 4096)
            {
                byte[] data = new byte[sz];
                if (CM_Get_Res_Des_Data(current, data, sz, 0) == 0)
                {
                    ulong allocBase = BitConverter.ToUInt64(data, 8);
                    ulong allocEnd = BitConverter.ToUInt64(data, 16);
                    if (allocEnd > allocBase)
                    {
                        ulong spanMB = (allocEnd - allocBase + 1UL) / 1048576UL;
                        if (spanMB > maxMB) maxMB = spanMB;
                    }
                }
            }
        }
        if (freeCurrent) CM_Free_Res_Des_Handle(current);
        return maxMB;
    }

    public static bool DetectVbsOrHvciEnabled(out string detail)
    {
        detail = "";
        try
        {
            using var hvci = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity");
            if (hvci?.GetValue("Enabled") is int hv && hv == 1)
            {
                detail = "HVCI Integrita' Memoria";
                return true;
            }
            using var dg = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\DeviceGuard");
            if (dg?.GetValue("EnableVirtualizationBasedSecurity") is int vbs && vbs == 1)
            {
                detail = "VBS Attivo";
                return true;
            }
        }
        catch { }
        return false;
    }

    public static (uint Width, uint Height, uint RefreshHz) GetPrimaryDisplayMode()
    {
        try
        {
            var dm = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (EnumDisplaySettingsW(null, EnumCurrentSettings, ref dm))
                return (dm.dmPelsWidth, dm.dmPelsHeight, dm.dmDisplayFrequency);
        }
        catch { }
        return (0, 0, 0);
    }

    private static List<(string Name, double MemoryMB)> FindHeavyBackgroundProcesses()
    {
        var byName = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        Process[] procs = Array.Empty<Process>();
        try
        {
            procs = Process.GetProcesses();
            foreach (var p in procs)
            {
                try
                {
                    if (!GameBoostProService.CuratedBackgroundApps.Contains(Engine.Norm(p.ProcessName))) continue;
                    double mb = p.PrivateMemorySize64 / 1048576.0;
                    if (mb <= 0) mb = p.WorkingSet64 / 1048576.0;
                    byName[p.ProcessName] = byName.TryGetValue(p.ProcessName, out double cur) ? cur + mb : mb;
                }
                catch { }
            }
        }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }
        return byName.Where(kv => kv.Value >= 180.0).OrderByDescending(kv => kv.Value).Select(kv => (kv.Key, kv.Value)).ToList();
    }
}
