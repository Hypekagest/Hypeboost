using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace HypeBoost;

/// <summary>
/// Per-game FPS config optimizer &amp; Windows per-executable FSO manager (100% anti-cheat safe):
/// - Call of Duty (s.1.0.cod*.txt / options.*.cst): optimizes RendererWorkerCount (physical P-cores),
///   VideoMemoryScale (VRAM-aware), AsyncCompute, and GPUUploadHeaps with automatic .hypeboost.bak backup.
/// - Per-game Fullscreen Optimizations (FSO) toggle via HKCU AppCompatFlags\Layers preserving existing flags.
/// </summary>
public static class GameConfigOptimizerService
{
    public const string AppCompatLayersKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Layers";
    public const string FsoDisableToken = "DISABLEDXMAXIMIZEDWINDOWEDMODE";
    public const string BackupSuffix = ".hypeboost.bak";

    private static readonly IOsRegistryStore DefaultRegistryStore = new WindowsOsRegistryStore();

    public static string GetBackupPath(string configFilePath) => configFilePath + BackupSuffix;

    // ═══════════════════════════════════════════════════════════════════════════════
    // CALL OF DUTY CONFIG OPTIMIZER (AUTOMATIC BACKUP + 1-CLICK RESTORE)
    // ═══════════════════════════════════════════════════════════════════════════════

    public static IEnumerable<string> GetDefaultCodSearchDirectories()
    {
        var dirs = new List<string>();
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(docs))
            dirs.Add(Path.Combine(docs, "Call of Duty", "players"));

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile))
        {
            dirs.Add(Path.Combine(profile, "OneDrive", "Documents", "Call of Duty", "players"));
            dirs.Add(Path.Combine(profile, "OneDrive", "Documenti", "Call of Duty", "players"));
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
            dirs.Add(Path.Combine(localAppData, "Activision", "Call of Duty", "players"));

        return dirs.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsCodConfigFileName(string filePath)
    {
        if (filePath.EndsWith(BackupSuffix, StringComparison.OrdinalIgnoreCase) ||
            filePath.EndsWith(".hypeboost.tmp", StringComparison.OrdinalIgnoreCase))
            return false;

        string ext = Path.GetExtension(filePath);
        return ext.Equals(".txt", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".txt0", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".txt1", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".cst", StringComparison.OrdinalIgnoreCase);
    }

    public static string? FindActiveCodConfigFile(IEnumerable<string>? searchDirs = null)
    {
        var dirs = searchDirs ?? GetDefaultCodSearchDirectories();
        var workerRx = BuildKeyRegex("RendererWorkerCount");

        foreach (string dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
            try
            {
                var candidates = Directory.GetFiles(dir, "*.*")
                    .Where(IsCodConfigFileName)
                    .OrderByDescending(File.GetLastWriteTimeUtc);

                foreach (string file in candidates)
                {
                    try
                    {
                        string content = File.ReadAllText(file);
                        if (workerRx.IsMatch(content))
                            return file;
                    }
                    catch { }
                }
            }
            catch { }
        }
        return null;
    }

    private static List<string> ResolveCodMirrorFiles(string primaryConfigPath)
    {
        var files = new List<string> { primaryConfigPath };
        string ext = Path.GetExtension(primaryConfigPath);
        if (ext.Equals(".txt0", StringComparison.OrdinalIgnoreCase))
        {
            string mirror = primaryConfigPath[..^1] + "1";
            if (File.Exists(mirror)) files.Add(mirror);
        }
        else if (ext.Equals(".txt1", StringComparison.OrdinalIgnoreCase))
        {
            string mirror = primaryConfigPath[..^1] + "0";
            if (File.Exists(mirror)) files.Add(mirror);
        }
        return files;
    }

    public static GameConfigOptimizationPlan AnalyzeCodConfig(
        string? explicitConfigPath = null,
        CpuTopologyInfo? overrideTopology = null,
        bool? overrideDualCcdX3d = null,
        GpuHardwareInfo? overrideGpu = null,
        uint? overrideRefreshHz = null)
    {
        var topo = overrideTopology ?? NativeHelper.GetCpuTopology();
        bool isDualX3d = overrideDualCcdX3d ?? NativeHelper.IsDualCcdX3dCpu();
        var gpu = overrideGpu ?? NativeHelper.DetectPrimaryGpu();
        uint hz = overrideRefreshHz ?? BottleneckAuditService.GetPrimaryDisplayMode().RefreshHz;

        int recWorkers = NativeHelper.ComputeRecommendedCodWorkerCount(topo, isDualX3d);
        var (recVramScale, recVramRange) = NativeHelper.ComputeRecommendedCodVramScale(gpu.VramMB);
        string vramText = gpu.VramMB >= 1024 ? $"{gpu.VramMB / 1024.0:0.#} GB" : "N/D";
        string cpuSummary = topo.IsHybrid
            ? $"{topo.PerformanceCores} P-core + {topo.EfficiencyCores} E-core ({topo.LogicalProcessors} thread)"
            : $"{topo.PhysicalCores} core fisici ({topo.LogicalProcessors} thread)" + (isDualX3d ? " · Dual-CCD X3D" : "");
        string hwSummary = $"CPU: {cpuSummary} · GPU: {gpu.Name} ({vramText})";
        string capAdvice = hz > 60
            ? $"Consiglio cap FPS in-game: {hz - 3} FPS (monitor {hz} Hz) per input lag minimo con VRR/FreeSync/G-Sync."
            : (hz > 0 ? $"Monitor rilevato a {hz} Hz: verifica la frequenza massima in Windows." : "");

        string? configPath = !string.IsNullOrWhiteSpace(explicitConfigPath)
            ? (File.Exists(explicitConfigPath) ? explicitConfigPath : null)
            : FindActiveCodConfigFile();

        if (string.IsNullOrWhiteSpace(configPath))
        {
            return new GameConfigOptimizationPlan
            {
                GameId = "cod",
                GameTitle = "Call of Duty (BO6 / Warzone / MWIII)",
                Found = false,
                HardwareSummary = hwSummary,
                MonitorCapAdvice = capAdvice,
                StatusText = "Nessun file config Call of Duty trovato in Documenti\\Call of Duty\\players. Avvia il gioco almeno una volta per generarlo."
            };
        }

        string text;
        try { text = File.ReadAllText(configPath, Encoding.UTF8); }
        catch (Exception ex)
        {
            return new GameConfigOptimizationPlan
            {
                GameId = "cod",
                GameTitle = "Call of Duty",
                Found = false,
                ConfigFilePath = configPath,
                ConfigFileName = Path.GetFileName(configPath),
                HardwareSummary = hwSummary,
                MonitorCapAdvice = capAdvice,
                StatusText = $"Impossibile leggere {Path.GetFileName(configPath)}: {ex.Message}"
            };
        }

        var items = new List<GameConfigSettingItem>();

        // 1. RendererWorkerCount
        var mWorker = MatchCodKey(text, out string workerKey, "RendererWorkerCount");
        string curWorkerVal = ExtractMatchedValue(mWorker);
        int curWorkers = mWorker.Success && int.TryParse(curWorkerVal, out int parsedW) ? parsedW : -1;
        bool workersOk = mWorker.Success && curWorkers == recWorkers;
        items.Add(new GameConfigSettingItem
        {
            Key = workerKey,
            Label = "RendererWorkerCount (Thread di rendering CPU)",
            CurrentValue = mWorker.Success ? curWorkerVal : "Non presente nel file",
            RecommendedValue = recWorkers.ToString(CultureInfo.InvariantCulture),
            Explanation = isDualX3d
                ? "Su Ryzen Dual-CCD X3D limita i worker a 1 CCD 3D V-Cache per evitare latenza cross-CCD e stutter."
                : "Impostato sui core fisici P-core − 1 (esclude SMT ed E-core) lasciando 1 core libero per OS/rete/audio.",
            FoundInFile = mWorker.Success,
            IsOptimal = workersOk
        });

        // 2. VideoMemoryScale
        var mVram = MatchCodKey(text, out string vramKey, "VideoMemoryScale");
        string curVramVal = ExtractMatchedValue(mVram);
        double curVram = mVram.Success && double.TryParse(curVramVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedV)
            ? parsedV
            : -1.0;
        bool vramOk = mVram.Success && curVram > 0 && Math.Abs(curVram - recVramScale) <= 0.055;
        items.Add(new GameConfigSettingItem
        {
            Key = vramKey,
            Label = "VideoMemoryScale (Budget VRAM in-game)",
            CurrentValue = mVram.Success ? curVramVal : "Non presente nel file",
            RecommendedValue = recVramScale.ToString("0.00", CultureInfo.InvariantCulture),
            Explanation = $"Target {recVramRange} calibrato per {vramText} VRAM: previene paging VRAM e micro-scatti durante lo streaming texture.",
            FoundInFile = mVram.Success,
            IsOptimal = vramOk
        });

        // 3. AsyncCompute (presente su MWII/MWIII .cst; rimosso da Activision in BO6/Warzone cod24 — mostrato solo se presente nel file)
        var mAsync = MatchCodKey(text, out string asyncKey, "AsyncCompute", "EnableAsyncCompute");
        if (mAsync.Success)
        {
            string curAsync = ExtractMatchedValue(mAsync);
            bool asyncOk = IsTruthyConfigValue(curAsync);
            string recAsync = (curAsync == "0" || curAsync == "1") ? "1" : "true";
            items.Add(new GameConfigSettingItem
            {
                Key = asyncKey,
                Label = "AsyncCompute (Compute asincrono GPU)",
                CurrentValue = curAsync,
                RecommendedValue = recAsync,
                Explanation = "Sfrutta le code compute parallele sulle GPU AMD/NVIDIA moderne migliorando frame pacing e FPS medi.",
                FoundInFile = true,
                IsOptimal = asyncOk
            });
        }

        // 4. GPUUploadHeaps (mostrato solo se presente nel file)
        var mHeaps = MatchCodKey(text, out string heapsKey, "GPUUploadHeaps");
        if (mHeaps.Success)
        {
            string curHeaps = ExtractMatchedValue(mHeaps);
            bool heapsOk = IsTruthyConfigValue(curHeaps);
            string recHeaps = (curHeaps == "0" || curHeaps == "1") ? "1" : "true";
            items.Add(new GameConfigSettingItem
            {
                Key = heapsKey,
                Label = "GPUUploadHeaps (Streaming asset / ReBAR)",
                CurrentValue = curHeaps,
                RecommendedValue = recHeaps,
                Explanation = "Accelera il caricamento degli asset in VRAM (particolarmente efficace con Resizable BAR / AMD SAM attivo).",
                FoundInFile = true,
                IsOptimal = heapsOk
            });
        }

        // 5. BO6 / Warzone s.1.0.cod24 FPS keys (mostrati solo se presenti nel file)
        var mCorpse = MatchCodKey(text, out string corpseKey, "CorpseLimit");
        if (mCorpse.Success)
        {
            string curVal = ExtractMatchedValue(mCorpse);
            bool ok = int.TryParse(curVal, out int ci) && ci == 0;
            items.Add(new GameConfigSettingItem
            {
                Key = corpseKey,
                Label = "CorpseLimit (Limite corpi a terra — FPS & visibilita')",
                CurrentValue = curVal,
                RecommendedValue = "0",
                Explanation = "Riduce draw call e carico CPU/GPU nei combattimenti intensi di BO6/Warzone (range 0–28).",
                FoundInFile = true,
                IsOptimal = ok
            });
        }

        var mBlood = MatchCodKey(text, out string bloodKey, "BloodLimit");
        if (mBlood.Success)
        {
            string curVal = ExtractMatchedValue(mBlood);
            bool ok = IsTruthyConfigValue(curVal);
            string rec = (curVal == "0" || curVal == "1") ? "1" : "true";
            items.Add(new GameConfigSettingItem
            {
                Key = bloodKey,
                Label = "BloodLimit (Limita decalcomanie sangue)",
                CurrentValue = curVal,
                RecommendedValue = rec,
                Explanation = "Evita accumulo di decalcomanie durante gli scontri ravvicinati migliorando stabilita' degli 1% Low.",
                FoundInFile = true,
                IsOptimal = ok
            });
        }

        var mSubdiv = MatchCodKey(text, out string subdivKey, "SubdivisionLevel");
        if (mSubdiv.Success)
        {
            string curVal = ExtractMatchedValue(mSubdiv);
            bool ok = int.TryParse(curVal, out int si) && si == 0;
            items.Add(new GameConfigSettingItem
            {
                Key = subdivKey,
                Label = "SubdivisionLevel (Tassellazione Catmull-Clark)",
                CurrentValue = curVal,
                RecommendedValue = "0",
                Explanation = "Disattiva la suddivisione geometrica extra (0–8) per guadagnare FPS puri e 1% Low piu' stabili.",
                FoundInFile = true,
                IsOptimal = ok
            });
        }

        var mClutter = MatchCodKey(text, out string clutterKey, "ClutterMaxDist");
        if (mClutter.Success)
        {
            string curVal = ExtractMatchedValue(mClutter);
            bool ok = double.TryParse(curVal, NumberStyles.Float, CultureInfo.InvariantCulture, out double cd) && cd > 0 && cd <= 150.0;
            items.Add(new GameConfigSettingItem
            {
                Key = clutterKey,
                Label = "ClutterMaxDist (Distanza rendering detriti/fogliame)",
                CurrentValue = curVal,
                RecommendedValue = curVal.Contains('.') ? "100.000000" : "100",
                Explanation = "Riduce la distanza di disegno dei piccoli dettagli ambientali guadagnando FPS e chiarezza visiva.",
                FoundInFile = true,
                IsOptimal = ok
            });
        }

        string backupPath = GetBackupPath(configPath);
        bool hasBackup = File.Exists(backupPath);
        bool needsOpt = items.Any(i => i.FoundInFile && !i.IsOptimal);

        return new GameConfigOptimizationPlan
        {
            GameId = "cod",
            GameTitle = $"Call of Duty ({Path.GetFileName(configPath)})",
            Found = true,
            ConfigFilePath = configPath,
            ConfigFileName = Path.GetFileName(configPath),
            BackupFilePath = backupPath,
            HasBackup = hasBackup,
            NeedsOptimization = needsOpt,
            HardwareSummary = hwSummary,
            MonitorCapAdvice = capAdvice,
            StatusText = needsOpt
                ? $"Trovati {items.Count(i => i.FoundInFile && !i.IsOptimal)} parametri ottimizzabili in {Path.GetFileName(configPath)}."
                : $"Configurazione {Path.GetFileName(configPath)} gia' ottimizzata per il tuo hardware.",
            Settings = items
        };
    }

    public static (bool Success, int UpdatedCount, string Message) ApplyCodOptimization(
        string configFilePath,
        CpuTopologyInfo? overrideTopology = null,
        bool? overrideDualCcdX3d = null,
        GpuHardwareInfo? overrideGpu = null)
    {
        if (string.IsNullOrWhiteSpace(configFilePath) || !File.Exists(configFilePath))
            return (false, 0, "File di configurazione Call of Duty non trovato.");

        try
        {
            var attrs = File.GetAttributes(configFilePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                return (false, 0, $"Il file {Path.GetFileName(configFilePath)} e' impostato in Sola Lettura: rimuovi l'attributo prima di applicare l'ottimizzazione.");

            var plan = AnalyzeCodConfig(configFilePath, overrideTopology, overrideDualCcdX3d, overrideGpu);
            if (!plan.Found)
                return (false, 0, plan.StatusText);

            var pending = plan.Settings.Where(s => s.FoundInFile && !s.IsOptimal).ToList();
            if (pending.Count == 0)
                return (true, 0, "Tutti i parametri Call of Duty sono gia' ottimali.");

            var targets = ResolveCodMirrorFiles(configFilePath);
            int primaryChanged = 0;

            foreach (string targetFile in targets)
            {
                if ((File.GetAttributes(targetFile) & FileAttributes.ReadOnly) != 0)
                    return (false, 0, $"Il file {Path.GetFileName(targetFile)} e' impostato in Sola Lettura: rimuovi l'attributo prima di applicare l'ottimizzazione.");

                string original = File.ReadAllText(targetFile, Encoding.UTF8);
                string updated = original;
                int changed = 0;

                foreach (var item in pending)
                {
                    string next = ReplaceKeyValue(updated, item.Key, item.RecommendedValue, out bool replaced);
                    if (replaced)
                    {
                        updated = next;
                        changed++;
                    }
                }

                if (changed > 0)
                {
                    string backupPath = GetBackupPath(targetFile);
                    if (!File.Exists(backupPath))
                        File.Copy(targetFile, backupPath, overwrite: false);
                    WriteFileSafe(targetFile, updated);
                    if (targetFile.Equals(configFilePath, StringComparison.OrdinalIgnoreCase))
                        primaryChanged = changed;
                }
            }

            if (primaryChanged == 0)
                return (false, 0, "Nessuna chiave modificabile trovata nel file.");

            string mirrorNote = targets.Count > 1 ? $" (+ mirror {Path.GetFileName(targets[1])})" : "";
            return (true, primaryChanged, $"Ottimizzati {primaryChanged} parametri in {Path.GetFileName(configFilePath)}{mirrorNote} (backup automatico salvato).");
        }
        catch (Exception ex)
        {
            return (false, 0, "Errore ottimizzazione config Call of Duty: " + ex.Message);
        }
    }

    public static (bool Success, string Message) RestoreCodConfig(string configFilePath)
    {
        if (string.IsNullOrWhiteSpace(configFilePath))
            return (false, "Percorso config non valido.");

        string backupPath = GetBackupPath(configFilePath);
        if (!File.Exists(backupPath))
            return (false, "Nessun backup automatico (.hypeboost.bak) disponibile per questo file.");

        try
        {
            foreach (string targetFile in ResolveCodMirrorFiles(configFilePath))
            {
                string targetBak = GetBackupPath(targetFile);
                if (!File.Exists(targetBak)) continue;
                if (File.Exists(targetFile) && (File.GetAttributes(targetFile) & FileAttributes.ReadOnly) != 0)
                    return (false, $"Il file {Path.GetFileName(targetFile)} e' in Sola Lettura: rimuovi l'attributo per ripristinare il backup.");

                string originalContent = File.ReadAllText(targetBak, Encoding.UTF8);
                WriteFileSafe(targetFile, originalContent);
                File.Delete(targetBak);
            }
            return (true, $"File {Path.GetFileName(configFilePath)} ripristinato dal backup automatico originale.");
        }
        catch (Exception ex)
        {
            return (false, "Errore ripristino backup Call of Duty: " + ex.Message);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // MULTI-GAME OPTIMIZER HUB: UNREAL ENGINE 4/5, FORTNITE, APEX LEGENDS, CS2
    // ═══════════════════════════════════════════════════════════════════════════════

    public static List<GameConfigOptimizationPlan> AnalyzeAllGameConfigs(
        CpuTopologyInfo? overrideTopology = null,
        bool? overrideDualCcdX3d = null,
        GpuHardwareInfo? overrideGpu = null,
        uint? overrideRefreshHz = null)
    {
        var topo = overrideTopology ?? NativeHelper.GetCpuTopology();
        bool isDualX3d = overrideDualCcdX3d ?? NativeHelper.IsDualCcdX3dCpu();
        var gpu = overrideGpu ?? NativeHelper.DetectPrimaryGpu();
        uint hz = overrideRefreshHz ?? BottleneckAuditService.GetPrimaryDisplayMode().RefreshHz;

        var plans = new List<GameConfigOptimizationPlan>();

        // 1. Call of Duty (sempre presente come primo slot di riferimento)
        plans.Add(AnalyzeCodConfig(null, topo, isDualX3d, gpu, hz));

        // 2. Fortnite
        var fn = AnalyzeFortniteConfig(null, gpu, hz);
        if (fn.Found) plans.Add(fn);

        // 3. Apex Legends
        var apex = AnalyzeApexConfig(null, gpu, hz);
        if (apex.Found) plans.Add(apex);

        // 4. Counter-Strike 2
        var cs2 = AnalyzeCs2Config(null, gpu, hz);
        if (cs2.Found) plans.Add(cs2);

        // 5. Unreal Engine 4/5 (auto-discovery %LocalAppData%\*\Saved\Config\Windows*\Engine.ini)
        foreach (var uePath in FindUnrealEngineIniFiles())
        {
            var uePlan = AnalyzeUnrealEngineConfig(uePath, gpu, hz);
            if (uePlan.Found) plans.Add(uePlan);
        }

        return plans;
    }

    public static (bool Success, int UpdatedCount, string Message) ApplyOptimizationForPlan(
        GameConfigOptimizationPlan plan,
        CpuTopologyInfo? overrideTopology = null,
        bool? overrideDualCcdX3d = null,
        GpuHardwareInfo? overrideGpu = null)
    {
        if (plan == null || !plan.Found || string.IsNullOrWhiteSpace(plan.ConfigFilePath))
            return (false, 0, "Nessun file config valido selezionato.");

        if (plan.GameId == "cod")
            return ApplyCodOptimization(plan.ConfigFilePath, overrideTopology, overrideDualCcdX3d, overrideGpu);
        if (plan.GameId.StartsWith("ue5:", StringComparison.OrdinalIgnoreCase))
            return ApplyUnrealEngineOptimization(plan.ConfigFilePath, overrideGpu);
        if (plan.GameId == "fortnite")
            return ApplyIniKeyOptimization(plan, "Fortnite");
        if (plan.GameId == "apex")
            return ApplyQuotedVdfOptimization(plan, "Apex Legends");
        if (plan.GameId == "cs2")
            return ApplyQuotedVdfOptimization(plan, "Counter-Strike 2");

        return (false, 0, $"Profilo ottimizzatore sconosciuto: {plan.GameId}");
    }

    public static (bool Success, string Message) RestorePlanBackup(string configFilePath) =>
        RestoreCodConfig(configFilePath);

    // ---- Unreal Engine 4/5 Engine.ini ----
    public static int ComputeRecommendedUe5PoolSizeMB(ulong vramMB)
    {
        if (vramMB == 0) return 4096;
        if (vramMB <= 8400) return 3072;
        if (vramMB < 14336) return 4096;
        return 6144;
    }

    public static List<string> FindUnrealEngineIniFiles(string? overrideLocalAppData = null)
    {
        var results = new List<string>();
        string root = !string.IsNullOrWhiteSpace(overrideLocalAppData)
            ? overrideLocalAppData
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return results;

        try
        {
            foreach (string gameDir in Directory.EnumerateDirectories(root))
            {
                string folderName = Path.GetFileName(gameDir);
                if (folderName.Equals("UnrealEngine", StringComparison.OrdinalIgnoreCase) ||
                    folderName.Equals("EpicGamesLauncher", StringComparison.OrdinalIgnoreCase) ||
                    folderName.Equals("FortniteGame", StringComparison.OrdinalIgnoreCase) ||
                    folderName.Contains("CrashReport", StringComparison.OrdinalIgnoreCase))
                    continue;

                string[] candidates =
                {
                    Path.Combine(gameDir, "Saved", "Config", "Windows", "Engine.ini"),
                    Path.Combine(gameDir, "Saved", "Config", "WindowsNoEditor", "Engine.ini"),
                    Path.Combine(gameDir, "Saved", "Config", "WindowsClient", "Engine.ini")
                };
                foreach (string c in candidates)
                {
                    if (File.Exists(c))
                    {
                        results.Add(c);
                        break;
                    }
                }
            }
        }
        catch { }

        return results.OrderByDescending(File.GetLastWriteTimeUtc).Take(12).ToList();
    }

    public static GameConfigOptimizationPlan AnalyzeUnrealEngineConfig(
        string engineIniPath,
        GpuHardwareInfo? overrideGpu = null,
        uint? overrideRefreshHz = null)
    {
        var gpu = overrideGpu ?? NativeHelper.DetectPrimaryGpu();
        uint hz = overrideRefreshHz ?? BottleneckAuditService.GetPrimaryDisplayMode().RefreshHz;
        int poolMB = ComputeRecommendedUe5PoolSizeMB(gpu.VramMB);
        string vramText = gpu.VramMB >= 1024 ? $"{gpu.VramMB / 1024.0:0.#} GB" : "N/D";
        string gameFolder = ExtractUeGameName(engineIniPath);

        if (string.IsNullOrWhiteSpace(engineIniPath) || !File.Exists(engineIniPath))
        {
            return new GameConfigOptimizationPlan
            {
                GameId = "ue5:" + gameFolder,
                GameTitle = $"Unreal Engine ({gameFolder})",
                Found = false,
                StatusText = "File Engine.ini non trovato."
            };
        }

        string text;
        try { text = File.ReadAllText(engineIniPath, Encoding.UTF8); }
        catch (Exception ex)
        {
            return new GameConfigOptimizationPlan { GameId = "ue5:" + gameFolder, GameTitle = $"Unreal Engine ({gameFolder})", Found = false, StatusText = ex.Message };
        }

        var desired = new (string Key, string Label, string Rec, string Expl)[]
        {
            ("r.CreateShadersOnLoad", "r.CreateShadersOnLoad (Pre-caricamento shader)", "1", "Riduce gli hitch da compilazione shader in-game sui titoli Unreal Engine 4/5 DX12."),
            ("r.Shaders.Optimize", "r.Shaders.Optimize (Ottimizzazione pipeline shader)", "1", "Ottimizza la compilazione degli shader caricati."),
            ("r.Streaming.PoolSize", $"r.Streaming.PoolSize (Pool texture calibrato su {vramText})", poolMB.ToString(CultureInfo.InvariantCulture), $"Calibrato su {vramText} VRAM per evitare stutter di texture streaming e pop-in."),
            ("r.Streaming.LimitPoolSizeToVRAM", "r.Streaming.LimitPoolSizeToVRAM (Guardia overflow VRAM)", "1", "Impedisce al pool texture di sforare la VRAM fisica causando paging su RAM di sistema.")
        };

        var items = new List<GameConfigSettingItem>();
        foreach (var d in desired)
        {
            string? cur = ReadIniValue(text, d.Key);
            bool ok = cur != null && cur.Equals(d.Rec, StringComparison.OrdinalIgnoreCase);
            items.Add(new GameConfigSettingItem
            {
                Key = d.Key,
                Label = d.Label,
                CurrentValue = cur ?? "Default Engine",
                RecommendedValue = d.Rec,
                Explanation = d.Expl,
                FoundInFile = true, // Engine.ini supports adding keys under [/Script/Engine.RendererSettings]
                IsOptimal = ok
            });
        }

        string backupPath = GetBackupPath(engineIniPath);
        bool needsOpt = items.Any(i => !i.IsOptimal);
        return new GameConfigOptimizationPlan
        {
            GameId = "ue5:" + gameFolder,
            GameTitle = $"Unreal Engine — {gameFolder}",
            Found = true,
            ConfigFilePath = engineIniPath,
            ConfigFileName = Path.GetFileName(engineIniPath),
            BackupFilePath = backupPath,
            HasBackup = File.Exists(backupPath),
            NeedsOptimization = needsOpt,
            HardwareSummary = $"GPU: {gpu.Name} ({vramText}) · Target PoolSize: {poolMB} MB",
            MonitorCapAdvice = hz > 60 ? $"Cap FPS consigliato in-game: {hz - 3} FPS ({hz} Hz) per lasciare headroom CPU durante gli shader UE5." : "",
            StatusText = needsOpt
                ? $"Engine.ini ({gameFolder}): {items.Count(i => !i.IsOptimal)} parametri anti-stutter UE5 pronti da applicare."
                : $"Engine.ini ({gameFolder}) gia' ottimizzato contro lo stutter UE5.",
            Settings = items
        };
    }

    public static (bool Success, int UpdatedCount, string Message) ApplyUnrealEngineOptimization(string engineIniPath, GpuHardwareInfo? overrideGpu = null)
    {
        if (string.IsNullOrWhiteSpace(engineIniPath) || !File.Exists(engineIniPath))
            return (false, 0, "File Engine.ini non trovato.");

        try
        {
            if ((File.GetAttributes(engineIniPath) & FileAttributes.ReadOnly) != 0)
                return (false, 0, $"Il file {Path.GetFileName(engineIniPath)} e' in Sola Lettura: rimuovi l'attributo prima di applicare.");

            var plan = AnalyzeUnrealEngineConfig(engineIniPath, overrideGpu);
            var pending = plan.Settings.Where(s => !s.IsOptimal).ToList();
            if (pending.Count == 0)
                return (true, 0, "Engine.ini e' gia' ottimizzato.");

            string content = File.ReadAllText(engineIniPath, Encoding.UTF8);
            string updated = UpsertIniSectionKeys(content, "[/Script/Engine.RendererSettings]", pending.Select(p => (p.Key, p.RecommendedValue)));

            string backupPath = GetBackupPath(engineIniPath);
            if (!File.Exists(backupPath))
                File.Copy(engineIniPath, backupPath, overwrite: false);

            WriteFileSafe(engineIniPath, updated);
            return (true, pending.Count, $"Engine.ini ottimizzato ({pending.Count} parametri UE5 applicati, backup automatico salvato).");
        }
        catch (Exception ex)
        {
            return (false, 0, "Errore ottimizzazione Engine.ini: " + ex.Message);
        }
    }

    // ---- Fortnite (GameUserSettings.ini) ----
    public static GameConfigOptimizationPlan AnalyzeFortniteConfig(
        string? explicitPath = null,
        GpuHardwareInfo? overrideGpu = null,
        uint? overrideRefreshHz = null)
    {
        string path = !string.IsNullOrWhiteSpace(explicitPath)
            ? explicitPath
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FortniteGame", "Saved", "Config", "WindowsClient", "GameUserSettings.ini");

        if (!File.Exists(path))
            return new GameConfigOptimizationPlan { GameId = "fortnite", GameTitle = "Fortnite", Found = false, StatusText = "Fortnite non rilevato." };

        var gpu = overrideGpu ?? NativeHelper.DetectPrimaryGpu();
        uint hz = overrideRefreshHz ?? BottleneckAuditService.GetPrimaryDisplayMode().RefreshHz;
        string text = File.ReadAllText(path, Encoding.UTF8);

        var specs = new (string Key, string Label, string Rec, string Expl)[]
        {
            ("bUseVSync", "V-Sync in-game", "False", "Disattiva il V-Sync classico per eliminare l'input lag aggiuntivo."),
            ("bShowGrass", "Erba dinamica (ShowGrass)", "False", "Riduce il carico CPU/GPU di vegetazione migliorando visibilita' e 1% Low."),
            ("bLatencyTweak1", "Modalita' Bassa Latenza (LatencyTweak1)", "True", "Abilita la pipeline a bassa latenza di Fortnite."),
            ("bLatencyTweak2", "Low Latency / Reflex Boost (LatencyTweak2)", "2", "Imposta Reflex / Low Latency su On+Boost per minimizzare la coda di rendering.")
        };

        var items = BuildIniSettingItems(text, specs);
        string backupPath = GetBackupPath(path);
        bool needsOpt = items.Any(i => i.FoundInFile && !i.IsOptimal);
        return new GameConfigOptimizationPlan
        {
            GameId = "fortnite",
            GameTitle = "Fortnite (GameUserSettings.ini)",
            Found = true,
            ConfigFilePath = path,
            ConfigFileName = Path.GetFileName(path),
            BackupFilePath = backupPath,
            HasBackup = File.Exists(backupPath),
            NeedsOptimization = needsOpt,
            HardwareSummary = $"GPU: {gpu.Name}",
            MonitorCapAdvice = hz > 60 ? $"Cap FPS consigliato in Fortnite: {hz - 3} FPS (o {hz} FPS) con modalita' DX12/Performance." : "",
            StatusText = needsOpt ? $"Trovati {items.Count(i => i.FoundInFile && !i.IsOptimal)} parametri ottimizzabili in Fortnite." : "Fortnite gia' ottimizzato.",
            Settings = items
        };
    }

    // ---- Apex Legends (videoconfig.txt) ----
    public static GameConfigOptimizationPlan AnalyzeApexConfig(
        string? explicitPath = null,
        GpuHardwareInfo? overrideGpu = null,
        uint? overrideRefreshHz = null)
    {
        string path = !string.IsNullOrWhiteSpace(explicitPath)
            ? explicitPath
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Saved Games", "Respawn", "Apex", "local", "videoconfig.txt");

        if (!File.Exists(path))
            return new GameConfigOptimizationPlan { GameId = "apex", GameTitle = "Apex Legends", Found = false, StatusText = "Apex Legends non rilevato." };

        var gpu = overrideGpu ?? NativeHelper.DetectPrimaryGpu();
        uint hz = overrideRefreshHz ?? BottleneckAuditService.GetPrimaryDisplayMode().RefreshHz;
        string streamMem = gpu.VramMB >= 14336 ? "8000000" : (gpu.VramMB >= 10000 ? "6000000" : "3000000");
        string text = File.ReadAllText(path, Encoding.UTF8);

        var specs = new (string Key, string Label, string Rec, string Expl)[]
        {
            ("setting.mat_vsync_mode", "V-Sync Mode", "0", "Disattiva V-Sync per latenza minima in combattimento."),
            ("setting.volumetric_lighting", "Volumetric Lighting", "0", "Uno dei preset piu' pesanti su Apex: disattivarlo migliora sensibilmente FPS e 1% Low."),
            ("setting.r_lod_switch_scale", "LOD Switch Scale", "0.6", "Riduce il carico geometrico lontano mantenendo leggibilita' competitiva."),
            ("setting.stream_memory", "Texture Streaming Budget (VRAM)", streamMem, "Calibrato sulla VRAM reale della tua GPU per evitare stutter di caricamento texture.")
        };

        var items = BuildQuotedVdfSettingItems(text, specs);
        string backupPath = GetBackupPath(path);
        bool needsOpt = items.Any(i => i.FoundInFile && !i.IsOptimal);
        return new GameConfigOptimizationPlan
        {
            GameId = "apex",
            GameTitle = "Apex Legends (videoconfig.txt)",
            Found = true,
            ConfigFilePath = path,
            ConfigFileName = Path.GetFileName(path),
            BackupFilePath = backupPath,
            HasBackup = File.Exists(backupPath),
            NeedsOptimization = needsOpt,
            HardwareSummary = $"GPU: {gpu.Name} · Stream Memory target: {streamMem}",
            MonitorCapAdvice = hz > 60 ? $"Cap FPS consigliato su Apex: +fps_max {Math.Min(300u, hz - 3)} nelle opzioni di avvio." : "",
            StatusText = needsOpt ? $"Trovati {items.Count(i => i.FoundInFile && !i.IsOptimal)} parametri ottimizzabili in Apex Legends." : "Apex Legends gia' ottimizzato.",
            Settings = items
        };
    }

    // ---- Counter-Strike 2 (cs2_video.txt) ----
    public static GameConfigOptimizationPlan AnalyzeCs2Config(
        string? explicitPath = null,
        GpuHardwareInfo? overrideGpu = null,
        uint? overrideRefreshHz = null)
    {
        string? path = !string.IsNullOrWhiteSpace(explicitPath)
            ? (File.Exists(explicitPath) ? explicitPath : null)
            : FindCs2VideoConfig();

        if (string.IsNullOrWhiteSpace(path))
            return new GameConfigOptimizationPlan { GameId = "cs2", GameTitle = "Counter-Strike 2", Found = false, StatusText = "CS2 non rilevato." };

        var gpu = overrideGpu ?? NativeHelper.DetectPrimaryGpu();
        uint hz = overrideRefreshHz ?? BottleneckAuditService.GetPrimaryDisplayMode().RefreshHz;
        string text = File.ReadAllText(path, Encoding.UTF8);

        var specs = new (string Key, string Label, string Rec, string Expl)[]
        {
            ("setting.mat_vsync", "V-Sync CS2", "0", "Disattiva V-Sync classico per input lag competitivo minimo."),
            ("setting.r_low_latency", "Low Latency / NVIDIA Reflex", "2", "Imposta Reflex/Low Latency su On+Boost (2) riducendo la coda render."),
            ("setting.shaderquality", "Qualita' Shader", "0", "Riduce costo shader/particelle (molotov/smoke) migliorando gli 1% Low.")
        };

        var items = BuildQuotedVdfSettingItems(text, specs);
        string backupPath = GetBackupPath(path);
        bool needsOpt = items.Any(i => i.FoundInFile && !i.IsOptimal);
        return new GameConfigOptimizationPlan
        {
            GameId = "cs2",
            GameTitle = "Counter-Strike 2 (cs2_video.txt)",
            Found = true,
            ConfigFilePath = path,
            ConfigFileName = Path.GetFileName(path),
            BackupFilePath = backupPath,
            HasBackup = File.Exists(backupPath),
            NeedsOptimization = needsOpt,
            HardwareSummary = $"GPU: {gpu.Name}",
            MonitorCapAdvice = "Anti-placebo CS2: evita vecchi flag Steam come -high, -threads o -d3d9ex (peggiorano gli 1% Low su Source 2).",
            StatusText = needsOpt ? $"Trovati {items.Count(i => i.FoundInFile && !i.IsOptimal)} parametri ottimizzabili in CS2." : "CS2 video config gia' ottimizzato.",
            Settings = items
        };
    }

    private static string? FindCs2VideoConfig()
    {
        try
        {
            string? steamPath = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null)?.ToString();
            if (string.IsNullOrWhiteSpace(steamPath)) return null;
            string userdata = Path.Combine(steamPath.Replace('/', '\\'), "userdata");
            if (!Directory.Exists(userdata)) return null;

            return Directory.EnumerateDirectories(userdata)
                .Select(u => Path.Combine(u, "730", "local", "cfg", "cs2_video.txt"))
                .Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    private static string ExtractUeGameName(string engineIniPath)
    {
        try
        {
            // ...\Local\<GameName>\Saved\Config\Windows\Engine.ini
            var dir = Directory.GetParent(engineIniPath); // Windows
            dir = dir?.Parent; // Config
            dir = dir?.Parent; // Saved
            dir = dir?.Parent; // <GameName>
            if (dir != null && !string.IsNullOrWhiteSpace(dir.Name)) return dir.Name;
        }
        catch { }
        return "UE5";
    }

    private static string? ReadIniValue(string content, string key)
    {
        var m = Regex.Match(content, $@"(?im)^\s*{Regex.Escape(key)}\s*=\s*(?<val>[^\r\n;#]+)");
        return m.Success ? m.Groups["val"].Value.Trim() : null;
    }

    private static List<GameConfigSettingItem> BuildIniSettingItems(string content, (string Key, string Label, string Rec, string Expl)[] specs)
    {
        var items = new List<GameConfigSettingItem>();
        foreach (var s in specs)
        {
            string? cur = ReadIniValue(content, s.Key);
            bool found = cur != null;
            bool ok = found && cur!.Equals(s.Rec, StringComparison.OrdinalIgnoreCase);
            items.Add(new GameConfigSettingItem
            {
                Key = s.Key,
                Label = s.Label,
                CurrentValue = found ? cur! : "Non trovato",
                RecommendedValue = s.Rec,
                Explanation = s.Expl,
                FoundInFile = found,
                IsOptimal = ok
            });
        }
        return items;
    }

    private static List<GameConfigSettingItem> BuildQuotedVdfSettingItems(string content, (string Key, string Label, string Rec, string Expl)[] specs)
    {
        var items = new List<GameConfigSettingItem>();
        foreach (var s in specs)
        {
            var m = Regex.Match(content, $@"(?im)""{Regex.Escape(s.Key)}""\s+""(?<val>[^""]*)""");
            bool found = m.Success;
            string cur = found ? m.Groups["val"].Value.Trim() : "Non trovato";
            bool ok = found && cur.Equals(s.Rec, StringComparison.OrdinalIgnoreCase);
            items.Add(new GameConfigSettingItem
            {
                Key = s.Key,
                Label = s.Label,
                CurrentValue = cur,
                RecommendedValue = s.Rec,
                Explanation = s.Expl,
                FoundInFile = found,
                IsOptimal = ok
            });
        }
        return items;
    }

    private static (bool Success, int UpdatedCount, string Message) ApplyIniKeyOptimization(GameConfigOptimizationPlan plan, string gameLabel)
    {
        try
        {
            if ((File.GetAttributes(plan.ConfigFilePath) & FileAttributes.ReadOnly) != 0)
                return (false, 0, $"Il file {plan.ConfigFileName} e' in Sola Lettura.");

            var pending = plan.Settings.Where(s => s.FoundInFile && !s.IsOptimal).ToList();
            if (pending.Count == 0) return (true, 0, $"{gameLabel} e' gia' ottimizzato.");

            string updated = File.ReadAllText(plan.ConfigFilePath, Encoding.UTF8);
            int changed = 0;
            foreach (var p in pending)
            {
                var rx = new Regex($@"(?im)^(?<pre>\s*{Regex.Escape(p.Key)}\s*=\s*)[^\r\n;#]+");
                if (rx.IsMatch(updated))
                {
                    updated = rx.Replace(updated, "${pre}" + p.RecommendedValue, 1);
                    changed++;
                }
            }
            if (changed == 0) return (false, 0, "Nessun parametro modificabile trovato.");

            string backupPath = GetBackupPath(plan.ConfigFilePath);
            if (!File.Exists(backupPath)) File.Copy(plan.ConfigFilePath, backupPath, overwrite: false);
            WriteFileSafe(plan.ConfigFilePath, updated);
            return (true, changed, $"Ottimizzati {changed} parametri in {gameLabel} (backup automatico salvato).");
        }
        catch (Exception ex) { return (false, 0, $"Errore ottimizzazione {gameLabel}: {ex.Message}"); }
    }

    private static (bool Success, int UpdatedCount, string Message) ApplyQuotedVdfOptimization(GameConfigOptimizationPlan plan, string gameLabel)
    {
        try
        {
            if ((File.GetAttributes(plan.ConfigFilePath) & FileAttributes.ReadOnly) != 0)
                return (false, 0, $"Il file {plan.ConfigFileName} e' in Sola Lettura.");

            var pending = plan.Settings.Where(s => s.FoundInFile && !s.IsOptimal).ToList();
            if (pending.Count == 0) return (true, 0, $"{gameLabel} e' gia' ottimizzato.");

            string updated = File.ReadAllText(plan.ConfigFilePath, Encoding.UTF8);
            int changed = 0;
            foreach (var p in pending)
            {
                var rx = new Regex($@"(?im)(?<pre>""{Regex.Escape(p.Key)}""\s+"")[^""]*(?<post>"")");
                if (rx.IsMatch(updated))
                {
                    updated = rx.Replace(updated, "${pre}" + p.RecommendedValue + "${post}", 1);
                    changed++;
                }
            }
            if (changed == 0) return (false, 0, "Nessun parametro modificabile trovato.");

            string backupPath = GetBackupPath(plan.ConfigFilePath);
            if (!File.Exists(backupPath)) File.Copy(plan.ConfigFilePath, backupPath, overwrite: false);
            WriteFileSafe(plan.ConfigFilePath, updated);
            return (true, changed, $"Ottimizzati {changed} parametri in {gameLabel} (backup automatico salvato).");
        }
        catch (Exception ex) { return (false, 0, $"Errore ottimizzazione {gameLabel}: {ex.Message}"); }
    }

    private static string UpsertIniSectionKeys(string content, string sectionHeader, IEnumerable<(string Key, string Value)> pairs)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n').ToList();
        int secStart = lines.FindIndex(l => l.Trim().Equals(sectionHeader, StringComparison.OrdinalIgnoreCase));
        if (secStart < 0)
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1])) lines.Add("");
            lines.Add(sectionHeader);
            foreach (var (k, v) in pairs) lines.Add($"{k}={v}");
            return string.Join("\r\n", lines);
        }

        int secEnd = lines.Count;
        for (int i = secStart + 1; i < lines.Count; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
            {
                secEnd = i;
                break;
            }
        }

        foreach (var (k, v) in pairs)
        {
            int foundIdx = -1;
            for (int i = secStart + 1; i < secEnd; i++)
            {
                string t = lines[i].TrimStart();
                if (t.StartsWith(k + "=", StringComparison.OrdinalIgnoreCase) ||
                    Regex.IsMatch(t, $@"^{Regex.Escape(k)}\s*=", RegexOptions.IgnoreCase))
                {
                    foundIdx = i;
                    break;
                }
            }
            if (foundIdx >= 0)
            {
                lines[foundIdx] = $"{k}={v}";
            }
            else
            {
                lines.Insert(secEnd, $"{k}={v}");
                secEnd++;
            }
        }

        return string.Join("\r\n", lines);
    }

    private static Match MatchCodKey(string content, out string matchedKey, params string[] keys)
    {
        foreach (string key in keys)
        {
            var m = BuildKeyRegex(key).Match(content);
            if (m.Success)
            {
                matchedKey = key;
                return m;
            }
        }
        matchedKey = keys[0];
        return Match.Empty;
    }

    private static string ExtractMatchedValue(Match m)
    {
        if (!m.Success) return "";
        return (m.Groups["qval"].Success ? m.Groups["qval"].Value : m.Groups["uval"].Value).Trim();
    }

    // Matches non-commented Call of Duty config lines supporting :0.0, @0;57752;20945, bare =, quoted or unquoted values, and trailing // comments.
    private static Regex BuildKeyRegex(string key) =>
        new($@"(?<prefix>^[ \t]*{Regex.Escape(key)}(?:(?::[0-9.]+)|(?:@[^\s=]+))?[ \t]*=[ \t]*)(?:""(?<qval>[^""\r\n]*)""|(?<uval>[^\s/\r\n;]+))",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

    private static string ReplaceKeyValue(string content, string key, string newValue, out bool replaced)
    {
        bool didReplace = false;
        string result = BuildKeyRegex(key).Replace(content, m =>
        {
            didReplace = true;
            bool isQuoted = m.Groups["qval"].Success;
            string origVal = ExtractMatchedValue(m);
            string formatted = newValue;

            // Preserve 6-decimal format when replacing VideoMemoryScale if original had decimals like 0.850000
            if (key.Equals("VideoMemoryScale", StringComparison.OrdinalIgnoreCase) &&
                origVal.Length >= 6 &&
                double.TryParse(newValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            {
                formatted = d.ToString("0.000000", CultureInfo.InvariantCulture);
            }
            // Preserve numeric 0/1 boolean convention if original was 0 or 1
            else if ((origVal == "0" || origVal == "1") &&
                     (newValue.Equals("true", StringComparison.OrdinalIgnoreCase) || newValue.Equals("false", StringComparison.OrdinalIgnoreCase)))
            {
                formatted = newValue.Equals("true", StringComparison.OrdinalIgnoreCase) ? "1" : "0";
            }

            return isQuoted
                ? m.Groups["prefix"].Value + "\"" + formatted + "\""
                : m.Groups["prefix"].Value + formatted;
        });
        replaced = didReplace;
        return result;
    }

    private static bool IsTruthyConfigValue(string val)
    {
        string v = (val ?? "").Trim();
        return v.Equals("true", StringComparison.OrdinalIgnoreCase) ||
               v == "1" ||
               v.Equals("on", StringComparison.OrdinalIgnoreCase) ||
               v.Equals("enabled", StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteFileSafe(string path, string content)
    {
        string tmp = path + ".hypeboost.tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        if (File.Exists(path))
        {
            try { File.Replace(tmp, path, null); return; }
            catch { File.Delete(path); }
        }
        File.Move(tmp, path);
    }

    // ═══════════════════════════════════════════════════════════════════════════════
    // PER-GAME FULLSCREEN OPTIMIZATIONS (FSO) TOGGLE (HKCU AppCompatFlags\Layers)
    // ═══════════════════════════════════════════════════════════════════════════════

    public static bool IsFsoDisabled(string? exePath, IOsRegistryStore? registryStore = null)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        var store = registryStore ?? DefaultRegistryStore;
        var (pres, raw) = store.ReadValue("HKCU", AppCompatLayersKey, exePath.Trim());
        if (pres != RegistryBackupPresence.Present || raw == null) return false;

        string str = raw.ToString() ?? "";
        var tokens = str.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(t => t.Equals(FsoDisableToken, StringComparison.OrdinalIgnoreCase));
    }

    public static (bool Success, string Message) SetFsoDisabled(string? exePath, bool disable, IOsRegistryStore? registryStore = null)
    {
        string cleanPath = (exePath ?? "").Trim();
        if (cleanPath.Length == 0 || !cleanPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return (false, "Percorso eseguibile (.exe) non valido per il toggle FSO.");

        var store = registryStore ?? DefaultRegistryStore;
        try
        {
            var (pres, raw) = store.ReadValue("HKCU", AppCompatLayersKey, cleanPath);
            if (pres == RegistryBackupPresence.Unknown)
                return (false, "Impossibile leggere le flag di compatibilita' Windows per questo eseguibile.");

            string existing = pres == RegistryBackupPresence.Present && raw != null ? (raw.ToString() ?? "") : "";
            var tokens = existing
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t != "~" && !t.Equals(FsoDisableToken, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (disable)
            {
                tokens.Add(FsoDisableToken);
                store.WriteValue("HKCU", AppCompatLayersKey, cleanPath, "~ " + string.Join(" ", tokens), RegistryValueKind.String);
                return (true, $"Fullscreen Optimizations (FSO) disabilitate per {Path.GetFileName(cleanPath)}.");
            }
            else
            {
                if (tokens.Count == 0)
                    store.DeleteValue("HKCU", AppCompatLayersKey, cleanPath);
                else
                    store.WriteValue("HKCU", AppCompatLayersKey, cleanPath, "~ " + string.Join(" ", tokens), RegistryValueKind.String);
                return (true, $"Fullscreen Optimizations (FSO) ripristinate al default per {Path.GetFileName(cleanPath)}.");
            }
        }
        catch (Exception ex)
        {
            return (false, "Errore modifica FSO: " + ex.Message);
        }
    }
}
