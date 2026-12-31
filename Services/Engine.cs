using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.ServiceProcess;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HypeBoost;

public static class Engine
{
    public const string CurrentVersion = "4.1.0";

    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HypeBoost");
    private static string SnapFile => Path.Combine(Dir, "snapshot.json");
    private static string SelFile => Path.Combine(Dir, "selection.json");
    private static string ProfilesFile => Path.Combine(Dir, "profiles.json");
    private static string LocalConfigFile => Path.Combine(Dir, "config.json");

    private static readonly object CpuLock = new();
    private static Dictionary<int, (DateTime Utc, TimeSpan Cpu)> _prevCpu = new();

    public static string AppDir => Dir;
    public static bool HasSnapshot => File.Exists(SnapFile);

    public static string Norm(string? n)
    {
        if (string.IsNullOrWhiteSpace(n)) return "";
        string s = n.Trim().ToLowerInvariant();
        if (s.EndsWith(".exe", StringComparison.Ordinal))
            s = s[..^4];
        return s;
    }

    public static Defaults LoadConfig()
    {
        string json;
        if (File.Exists(LocalConfigFile))
        {
            json = File.ReadAllText(LocalConfigFile, Encoding.UTF8);
        }
        else
        {
            string ext = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
            if (File.Exists(ext))
            {
                json = File.ReadAllText(ext, Encoding.UTF8);
            }
            else
            {
                using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("config.json")
                    ?? throw new FileNotFoundException("Risorsa incorporata config.json non trovata.");
                using var r = new StreamReader(s, Encoding.UTF8);
                json = r.ReadToEnd();
            }
        }
        var cfg = JsonHelper.Read<Defaults>(json) ?? new Defaults();
        cfg.EnsureDefaults();
        return cfg;
    }

    public static string GetConfigSourceLabel()
    {
        if (File.Exists(LocalConfigFile)) return "Locale aggiornato (%LocalAppData%)";
        string ext = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
        return File.Exists(ext) ? "Esterno (cartella exe)" : "Incorporato";
    }

    private static (string Owner, string Repo)? ParseGithubOwnerRepo(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var m = Regex.Match(url.Trim(), @"github\.com/([^/\s]+)/([^/\s#?]+)", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        string owner = m.Groups[1].Value;
        string repo = m.Groups[2].Value;
        if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            repo = repo[..^4];
        return (owner, repo);
    }

    public static async Task<Defaults> DownloadConfigFromGithubAsync(string? urlOrRepo)
    {
        if (string.IsNullOrWhiteSpace(urlOrRepo))
            throw new InvalidOperationException("Inserisci prima l'URL GitHub o un link raw config.json nelle impostazioni.");

        if (!SecurityHelper.IsTrustedGitHubHttpsUrl(urlOrRepo))
            throw new InvalidOperationException("Per sicurezza sono consentiti solo URL HTTPS ufficiali di GitHub (github.com / raw.githubusercontent.com).");

        var candidates = new List<string>();
        var gh = ParseGithubOwnerRepo(urlOrRepo);
        if (gh != null && !urlOrRepo.Contains("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            candidates.Add($"https://raw.githubusercontent.com/{gh.Value.Owner}/{gh.Value.Repo}/main/config.json");
            candidates.Add($"https://raw.githubusercontent.com/{gh.Value.Owner}/{gh.Value.Repo}/master/config.json");
        }
        else
        {
            candidates.Add(urlOrRepo.Trim());
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"HypeBoost/{CurrentVersion}");
        Exception? lastErr = null;
        foreach (var url in candidates)
        {
            try
            {
                string text = await http.GetStringAsync(url);
                var parsed = JsonHelper.Read<Defaults>(text);
                if (parsed == null) throw new InvalidDataException("JSON non valido.");
                parsed.EnsureDefaults();
                if (parsed.services.Count == 0 && parsed.processes.Count == 0)
                    throw new InvalidDataException("Il file config.json scaricato e' vuoto.");
                JsonHelper.WriteFileAtomic(LocalConfigFile, text);
                return parsed;
            }
            catch (Exception ex) { lastErr = ex; }
        }
        throw lastErr ?? new InvalidOperationException("Download config.json fallito.");
    }

    private sealed class GhReleaseDto
    {
        [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
        [JsonPropertyName("html_url")] public string HtmlUrl { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
    }

    public static async Task<GithubReleaseInfo> CheckLatestReleaseAsync(string? githubRepoUrl)
    {
        if (!SecurityHelper.IsTrustedGitHubHttpsUrl(githubRepoUrl))
            throw new InvalidOperationException("URL repository GitHub non valido (richiesto HTTPS su github.com).");

        var gh = ParseGithubOwnerRepo(githubRepoUrl);
        if (gh == null)
            throw new InvalidOperationException("URL repository GitHub non valido (es. https://github.com/Hypekagest/Hypeboost).");

        string apiUrl = $"https://api.github.com/repos/{gh.Value.Owner}/{gh.Value.Repo}/releases/latest";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"HypeBoost/{CurrentVersion}");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        string body = await http.GetStringAsync(apiUrl);
        var dto = JsonHelper.Read<GhReleaseDto>(body);
        if (dto == null || string.IsNullOrWhiteSpace(dto.TagName))
            throw new InvalidDataException("Risposta GitHub non valida.");

        string cleanRemote = dto.TagName.Trim().TrimStart('v', 'V');
        bool isNewer = Version.TryParse(cleanRemote, out var remoteVer) &&
                       Version.TryParse(CurrentVersion, out var localVer) &&
                       remoteVer > localVer;

        return new GithubReleaseInfo
        {
            TagName = dto.TagName,
            HtmlUrl = dto.HtmlUrl,
            Name = dto.Name,
            IsNewer = isNewer
        };
    }

    // ---- Profili & migrazione ----
    public static ProfileStore LoadProfileStore()
    {
        try
        {
            if (File.Exists(ProfilesFile))
            {
                var store = JsonHelper.Read<ProfileStore>(File.ReadAllText(ProfilesFile, Encoding.UTF8));
                if (store != null)
                {
                    store.EnsureDefaults();
                    if (store.Profiles.Count > 0) return store;
                }
            }
        }
        catch { }

        var migrated = new ProfileStore { ActiveProfile = "Predefinito" };
        var defProfile = new Profile { Name = "Predefinito" };
        try
        {
            if (File.Exists(SelFile))
            {
                var old = JsonHelper.Read<Selection>(File.ReadAllText(SelFile, Encoding.UTF8));
                if (old?.Items != null) defProfile.Items = old.Items;
            }
        }
        catch { }
        migrated.Profiles.Add(defProfile);
        return migrated;
    }

    public static void SaveProfileStore(ProfileStore? store)
    {
        if (store == null) return;
        try
        {
            store.EnsureDefaults();
            JsonHelper.WriteFileAtomic(ProfilesFile, JsonHelper.Write(store));
        }
        catch { }
    }

    public static List<SelItem> BuildPresetItems(string presetName, Defaults? cfg, HashSet<string>? prot)
    {
        var items = new List<SelItem>();
        if (cfg == null) return items;
        cfg.EnsureDefaults();

        var streamingKeep = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "obs64", "discord", "nvidia share", "spotify"
        };

        bool isCompetitive = presetName.Equals("Competitivo", StringComparison.OrdinalIgnoreCase);
        bool isStreaming = presetName.Equals("Gaming + Streaming", StringComparison.OrdinalIgnoreCase);

        foreach (var s in cfg.services)
        {
            string norm = Norm(s.n);
            if (prot != null && prot.Contains(norm)) continue;
            bool include = s.c == "consigliato" || (isCompetitive && s.c == "da valutare" && s.g != "Periferiche" && s.g != "Sviluppo");
            if (!include) continue;
            items.Add(new SelItem
            {
                Name = s.n,
                Display = string.IsNullOrWhiteSpace(s.d) ? s.n : s.d,
                Level = s.c,
                Group = s.g,
                IsService = true,
                IsSelected = true
            });
        }

        foreach (var p in cfg.processes)
        {
            string norm = Norm(p.n);
            if (prot != null && prot.Contains(norm)) continue;
            bool keepSoft = isStreaming && streamingKeep.Contains(norm);
            bool include = p.c == "consigliato" ||
                           (isCompetitive && p.c == "da valutare" && p.g != "Overlay e periferiche" && !streamingKeep.Contains(norm)) ||
                           keepSoft;
            if (!include) continue;

            items.Add(new SelItem
            {
                Name = p.n,
                Display = p.n,
                Level = p.c,
                Group = p.g,
                IsService = false,
                IsSelected = true,
                ActionMode = keepSoft ? ProcessActionMode.Restrain : ProcessActionMode.Close
            });
        }
        return items;
    }

    // ---- Boost (Chiudi + Limita + Timer 0.5ms + Standby RAM + Power Plan) ----
    public static void Boost(
        List<Item> procs,
        List<Item> svcs,
        HashSet<string> prot,
        Settings set,
        GameBoostProService gameBoostPro,
        string? activeGameName,
        bool autoStarted,
        Action<string, string> log,
        Action<int, int, string>? onProgress)
    {
        var snap = new Snapshot { Ticks = DateTime.Now.Ticks, AutoStarted = autoStarted };
        var toStop = new List<string>();
        var closeTargetNorms = new List<string>();
        var restrainTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var closeProcs = procs.Where(p => p.ActionMode == ProcessActionMode.Close).ToList();
        var restrainProcs = procs.Where(p => p.ActionMode == ProcessActionMode.Restrain).ToList();
        foreach (var rp in restrainProcs)
        {
            string norm = Norm(rp.Name);
            if (prot.Contains(norm)) { log("warn", $"[SKIP] {rp.Name}: protetto"); continue; }
            restrainTargets.Add(norm);
        }

        log("info", "Cerco gli elementi realmente attivi...");
        foreach (var s in svcs)
        {
            if (prot.Contains(Norm(s.Name))) { log("warn", $"[SKIP] {s.Name}: protetto"); continue; }
            try
            {
                using var sc = new ServiceController(s.Name);
                if (sc.Status == ServiceControllerStatus.Running && sc.CanStop)
                    toStop.Add(s.Name);
            }
            catch { }
        }

        var liveByNorm = new Dictionary<string, List<Process>>(StringComparer.OrdinalIgnoreCase);
        Process[] allProcs = Process.GetProcesses();
        try
        {
            foreach (var pr in allProcs)
            {
                string norm = "";
                try { norm = Norm(pr.ProcessName); } catch { }
                if (string.IsNullOrEmpty(norm)) { pr.Dispose(); continue; }
                if (!liveByNorm.TryGetValue(norm, out var bucket))
                {
                    bucket = new List<Process>();
                    liveByNorm[norm] = bucket;
                }
                bucket.Add(pr);
            }

            var seenNorms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in closeProcs)
            {
                string norm = Norm(p.Name);
                if (prot.Contains(norm)) { log("warn", $"[SKIP] {p.Name}: protetto"); continue; }
                if (liveByNorm.ContainsKey(norm) && seenNorms.Add(norm))
                    closeTargetNorms.Add(norm);
            }

            bool hasGameBoostProWork = set.GameBoost.Enabled &&
                                       (set.GameBoost.EnableTimerResolutionBoost ||
                                        set.GameBoost.EnableStandbyRamPurge ||
                                        set.GameBoost.EnableBackgroundRestraint ||
                                        restrainTargets.Count > 0);

            if (toStop.Count + closeTargetNorms.Count + restrainTargets.Count == 0 && !hasGameBoostProWork && !set.EnableRyzenTunerBridge)
            {
                log("warn", "Nessuno degli elementi selezionati e' attivo: non c'e' nulla da chiudere.");
                return;
            }

            int totalSteps = toStop.Count + closeTargetNorms.Count + (set.SwitchPowerPlan ? 1 : 0) + (hasGameBoostProWork ? 1 : 0) + (set.EnableRyzenTunerBridge ? 1 : 0);
            int step = 0;

            ulong availBefore = NativeHelper.GetAvailablePhysicalMemoryBytes();
            Directory.CreateDirectory(Dir);
            void SaveSnap() => JsonHelper.WriteFileAtomic(SnapFile, JsonHelper.Write(snap));

            // 1. Power Plan (rispetta RyzenTuner e Dual-CCD X3D!)
            if (set.SwitchPowerPlan)
            {
                step++;
                onProgress?.Invoke(step, Math.Max(1, totalSteps), "Controllo piano energetico...");
                if (NativeHelper.IsRyzenTunerRunning())
                {
                    log("info", "RyzenTuner rilevato attivo: lascio la gestione del piano energetico a RyzenTuner.");
                }
                else if (NativeHelper.IsDualCcdX3dCpu())
                {
                    log("info", "CPU Dual-CCD X3D rilevata: mantengo piano Bilanciato per preservare il core parking 3D V-Cache.");
                }
                else if (NativeHelper.TryActivateGamingPowerPlan(out var prevPlan, out string planName))
                {
                    snap.PreviousPowerPlanGuid = prevPlan.ToString();
                    SaveSnap();
                    log("ok", $"Piano energetico impostato su: {planName}");
                }
                else
                {
                    log("info", "Piano energetico gia' ad alte prestazioni.");
                }
            }

            // 2. Game-Boost Pro (Timer 0.5 ms, Limita processi, Standby RAM Purge, ProBalance)
            if (hasGameBoostProWork || restrainTargets.Count > 0)
            {
                step++;
                onProgress?.Invoke(step, Math.Max(1, totalSteps), "Attivazione Game-Boost Pro...");
                gameBoostPro.Engage(
                    activeGameName ?? "Gaming Session",
                    activeGameName,
                    set.GameBoost,
                    restrainTargets,
                    prot,
                    log);
            }

            // 2b. Affinita' CPU per-gioco (Solo P-Core / Solo CCD 3D V-Cache)
            if (!string.IsNullOrWhiteSpace(activeGameName) &&
                set.PerGameProfiles.TryGetValue(Norm(activeGameName), out var gameProf) &&
                gameProf.AffinityMode != GameAffinityMode.Default)
            {
                GameBoostProService.TryApplyGameAffinity(activeGameName, gameProf.AffinityMode, log);
            }

            // 2c. Bridge IPC opzionale verso RyzenTuner (solo se attivato esplicitamente nelle Impostazioni!)
            if (set.EnableRyzenTunerBridge)
            {
                step++;
                onProgress?.Invoke(step, Math.Max(1, totalSteps), "Sincronizzazione profilo hardware RyzenTuner...");
                RyzenTunerBridgeService.NotifyEngageGaming(set, activeGameName, log);
            }

            // 3. Servizi
            int ok = 0, skip = 0, fail = 0;
            long freedPrivate = 0;
            var stoppedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var svcName in toStop)
            {
                step++;
                onProgress?.Invoke(step, Math.Max(1, totalSteps), $"Arresto servizio {svcName}...");
                if (!stoppedSet.Contains(svcName))
                    StopServiceWithDependents(svcName, prot, stoppedSet, snap, SaveSnap, log, ref ok, ref skip, ref fail);
                Thread.Sleep(35);
            }

            // 4. Processi da chiudere (raggruppati per nome, chiusura gentile delle finestre prima di Kill)
            foreach (var normName in closeTargetNorms)
            {
                step++;
                if (!liveByNorm.TryGetValue(normName, out var group) || group.Count == 0) continue;
                onProgress?.Invoke(step, Math.Max(1, totalSteps), $"Chiusura {normName}...");
                CloseProcessGroup(normName, group, snap, SaveSnap, log, ref ok, ref skip, ref fail, ref freedPrivate);
                Thread.Sleep(25);
            }

            // Assicura snapshot attivo anche se si usa solo Game-Boost Pro (Timer / Limita)
            if (snap.Services.Count + snap.Processes.Count == 0 &&
                string.IsNullOrEmpty(snap.PreviousPowerPlanGuid) &&
                !gameBoostPro.IsEngaged)
            {
                if (File.Exists(SnapFile)) File.Delete(SnapFile);
                log("warn", "Nessun elemento chiuso: non e' stato creato nessuno snapshot.");
            }
            else
            {
                SaveSnap();
                log("ok", $"Snapshot salvato: {snap.Services.Count} servizi, {snap.Processes.Count} processi chiusi.");
            }

            ulong availAfter = NativeHelper.GetAvailablePhysicalMemoryBytes();
            long realDeltaMb = availAfter > availBefore ? (long)((availAfter - availBefore) / 1048576UL) : 0;
            long estMb = freedPrivate / 1048576L;
            string memMsg = realDeltaMb > 0
                ? $"RAM fisica liberata: {realDeltaMb} MB (privata processi: {estMb} MB)"
                : $"Memoria privata liberata (stima): {estMb} MB";
            log("info", $"Fatto: {ok} chiusi, {skip} saltati, {fail} errori. {memMsg}");
        }
        finally
        {
            foreach (var kv in liveByNorm)
                foreach (var p in kv.Value) { try { p.Dispose(); } catch { } }
        }
    }

    private static bool HasProtectedRunningDependent(ServiceController sc, HashSet<string> prot, out string? blockedName)
    {
        blockedName = null;
        try
        {
            foreach (var dep in sc.DependentServices)
            {
                using (dep)
                {
                    if (dep.Status == ServiceControllerStatus.Stopped) continue;
                    if (prot.Contains(Norm(dep.ServiceName)) || !dep.CanStop)
                    {
                        blockedName = dep.ServiceName;
                        return true;
                    }
                    if (HasProtectedRunningDependent(dep, prot, out var nested))
                    {
                        blockedName = nested;
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    private static void StopServiceWithDependents(
        string name,
        HashSet<string> prot,
        HashSet<string> stoppedSet,
        Snapshot snap,
        Action save,
        Action<string, string> log,
        ref int ok,
        ref int skip,
        ref int fail)
    {
        if (stoppedSet.Contains(name)) return;
        try
        {
            using var sc = new ServiceController(name);
            if (sc.Status != ServiceControllerStatus.Running) return;
            if (prot.Contains(Norm(name)) || !sc.CanStop)
            {
                log("warn", $"[SKIP] {name}: servizio protetto o non arrestabile");
                skip++;
                return;
            }

            if (HasProtectedRunningDependent(sc, prot, out string? blockedDep))
            {
                log("warn", $"[SKIP] {name}: dipende da {blockedDep} (protetto)");
                skip++;
                return;
            }

            foreach (var dep in sc.DependentServices)
            {
                using (dep)
                {
                    if (dep.Status == ServiceControllerStatus.Running)
                        StopServiceWithDependents(dep.ServiceName, prot, stoppedSet, snap, save, log, ref ok, ref skip, ref fail);
                }
            }

            sc.Refresh();
            if (sc.Status != ServiceControllerStatus.Running) return;

            log("cmd", $"> Stop-Service {name}");
            sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
            stoppedSet.Add(name);
            snap.Services.Add(name);
            save();
            log("ok", "  [OK] fermato");
            ok++;
        }
        catch (InvalidOperationException ex)
        {
            if (ex.InnerException is Win32Exception win && win.NativeErrorCode == 5)
                log("warn", $"  [PROTETTO] {name}: accesso negato dal sistema (PPL/TrustedInstaller)");
            else
                log("err", $"  [ERR] {name}: {ex.Message}");
            fail++;
        }
        catch (System.ServiceProcess.TimeoutException)
        {
            log("warn", $"  [TIMEOUT] {name}: non ha risposto entro 10s");
            fail++;
        }
        catch (Exception e)
        {
            log("err", $"  [ERR] {name}: {e.Message}");
            fail++;
        }
    }

    private static void CloseProcessGroup(
        string normName,
        List<Process> group,
        Snapshot snap,
        Action save,
        Action<string, string> log,
        ref int ok,
        ref int skip,
        ref int fail,
        ref long freedPrivate)
    {
        var windowed = new List<Process>();
        var background = new List<Process>();
        long groupMem = 0;
        string? samplePath = null;
        string sampleArgs = "";
        string sampleWorkDir = "";

        foreach (var pr in group)
        {
            try
            {
                if (pr.HasExited) continue;
                pr.Refresh();
                long mem = 0;
                try { mem = pr.PrivateMemorySize64; if (mem <= 0) mem = pr.WorkingSet64; } catch { }
                groupMem += mem;

                if (samplePath == null || pr.MainWindowHandle != IntPtr.Zero)
                {
                    try
                    {
                        string? exe = pr.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(exe))
                        {
                            samplePath = exe;
                            string rawCmd = NativeHelper.GetProcessCommandLine(pr.Id);
                            sampleArgs = NativeHelper.SplitCommandLine(rawCmd, exe);
                        }
                    }
                    catch { }
                }

                if (pr.MainWindowHandle != IntPtr.Zero) windowed.Add(pr);
                else background.Add(pr);
            }
            catch { }
        }

        if (windowed.Count + background.Count == 0) return;

        if (!string.IsNullOrWhiteSpace(samplePath))
        {
            try { sampleWorkDir = Path.GetDirectoryName(samplePath) ?? ""; } catch { }
        }

        log("cmd", $"> Stop-Process {normName} ({windowed.Count + background.Count} istanze)");

        if (windowed.Count > 0)
        {
            foreach (var w in windowed)
            {
                try { w.CloseMainWindow(); } catch { }
            }

            var sw = Stopwatch.StartNew();
            bool anyStillOpen = true;
            while (sw.ElapsedMilliseconds < 5000)
            {
                anyStillOpen = false;
                foreach (var w in windowed)
                {
                    try { if (!w.HasExited) { anyStillOpen = true; break; } } catch { }
                }
                if (!anyStillOpen) break;
                Thread.Sleep(150);
            }

            if (anyStillOpen)
            {
                log("warn", $"  [SKIP] {normName}: finestra ancora aperta (possibile salvataggio in attesa); i worker non sono stati terminati");
                skip++;
                return;
            }
            Thread.Sleep(300);
        }

        int closedInGroup = 0;
        foreach (var pr in background)
        {
            try
            {
                if (!pr.HasExited)
                {
                    pr.Kill();
                    pr.WaitForExit(3000);
                }
                closedInGroup++;
            }
            catch (Exception ex)
            {
                try
                {
                    if (pr.HasExited) closedInGroup++;
                    else { log("err", $"  [ERR] PID {pr.Id}: {ex.Message}"); fail++; }
                }
                catch { closedInGroup++; }
            }
        }

        closedInGroup += windowed.Count;
        if (closedInGroup > 0)
        {
            if (samplePath == null || !snap.Processes.Any(x => string.Equals(x.Path, samplePath, StringComparison.OrdinalIgnoreCase)))
            {
                snap.Processes.Add(new ProcSnap
                {
                    Name = normName,
                    Path = samplePath,
                    Arguments = sampleArgs,
                    WorkingDirectory = sampleWorkDir
                });
            }
            save();
            freedPrivate += groupMem;
            ok++;
            log("ok", $"  [OK] {normName} chiuso ({groupMem / 1048576L} MB)");
        }
    }

    // ---- Ripristino ----
    public static void Restore(
        Action<string, string> log,
        Action<int, int, string>? onProgress,
        Settings set,
        GameBoostProService gameBoostPro)
    {
        gameBoostPro.Disengage(log);

        if (set.EnableRyzenTunerBridge)
        {
            RyzenTunerBridgeService.NotifyDisengageGaming(set, log);
        }

        if (!HasSnapshot)
        {
            log("info", "Sessione Game-Boost Pro ripristinata.");
            return;
        }

        var snap = JsonHelper.Read<Snapshot>(File.ReadAllText(SnapFile, Encoding.UTF8));
        if (snap == null)
        {
            File.Delete(SnapFile);
            log("warn", "Snapshot vuoto rimosso.");
            return;
        }
        snap.EnsureDefaults();

        log("info", $"Ripristino snapshot del {snap.Taken:dd/MM/yyyy HH:mm}...");
        int total = (!string.IsNullOrWhiteSpace(snap.PreviousPowerPlanGuid) ? 1 : 0)
                  + (set.RestoreServices ? snap.Services.Count : 0)
                  + (set.RestoreProcesses ? snap.Processes.Count : 0);
        int step = 0;

        if (!string.IsNullOrWhiteSpace(snap.PreviousPowerPlanGuid))
        {
            step++;
            onProgress?.Invoke(step, Math.Max(1, total), "Ripristino piano energetico...");
            if (Guid.TryParse(snap.PreviousPowerPlanGuid, out var prevGuid) && NativeHelper.SetPowerPlan(prevGuid))
                log("ok", "Piano energetico precedente ripristinato.");
            else
                log("warn", "Impossibile ripristinare il piano energetico precedente.");
        }

        if (!set.RestoreServices)
        {
            if (snap.Services.Count > 0)
                log("warn", $"Riattivazione servizi disattivata nelle impostazioni: {snap.Services.Count} servizi restano fermi.");
        }
        else
        {
            for (int i = snap.Services.Count - 1; i >= 0; i--)
            {
                string name = snap.Services[i];
                step++;
                onProgress?.Invoke(step, Math.Max(1, total), $"Avvio servizio {name}...");
                log("cmd", $"> Start-Service {name}");
                try
                {
                    using var sc = new ServiceController(name);
                    if (sc.Status != ServiceControllerStatus.Running)
                    {
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                    }
                    log("ok", "  [OK] avviato");
                }
                catch (Exception e) { log("err", $"  [ERR] {e.Message}"); }
            }
        }

        if (!set.RestoreProcesses)
        {
            if (snap.Processes.Count > 0)
                log("warn", $"Riapertura processi disattivata nelle impostazioni: {snap.Processes.Count} processi restano chiusi.");
        }
        else
        {
            foreach (var p in snap.Processes.Where(p => !string.IsNullOrWhiteSpace(p.Path) && File.Exists(p.Path)))
            {
                step++;
                onProgress?.Invoke(step, Math.Max(1, total), $"Riavvio {p.Name}...");
                if (IsProcessRunning(p.Name))
                {
                    log("info", $"{p.Name} e' gia' in esecuzione: non lo riapro.");
                    continue;
                }
                log("cmd", $"> Start-Process {p.Name}");
                try
                {
                    NativeHelper.LaunchAsNormalUser(p.Path!, p.Arguments, p.WorkingDirectory, out bool deElevated);
                    log("ok", deElevated ? "  [OK] riavviato (privilegi utente standard)" : "  [OK] riavviato (fallback)");
                }
                catch (Exception e) { log("err", $"  [ERR] {e.Message}"); }
            }
        }

        try { if (File.Exists(SnapFile)) File.Delete(SnapFile); } catch { }
        log("info", "Ripristino completato. Snapshot eliminato.");
    }

    private static bool IsProcessRunning(string normName)
    {
        Process[] existing = Array.Empty<Process>();
        try
        {
            existing = Process.GetProcessesByName(normName);
            return existing.Length > 0;
        }
        catch { return false; }
        finally
        {
            foreach (var p in existing) { try { p.Dispose(); } catch { } }
        }
    }

    public static void CleanSnapshot(Action<string, string> log)
    {
        if (!HasSnapshot) return;
        try
        {
            var snap = JsonHelper.Read<Snapshot>(File.ReadAllText(SnapFile, Encoding.UTF8));
            if (snap == null) { File.Delete(SnapFile); return; }
            snap.EnsureDefaults();

            var bootTime = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            bool stale = snap.Taken < bootTime.AddSeconds(-60);
            bool pendingSvc = snap.Services.Any(n =>
            {
                try { using var sc = new ServiceController(n); return sc.Status != ServiceControllerStatus.Running; }
                catch { return false; }
            });
            bool pendingProc = snap.Processes.Any(p => !IsProcessRunning(p.Name));
            bool pendingPlan = !string.IsNullOrWhiteSpace(snap.PreviousPowerPlanGuid);

            if (stale || (!pendingSvc && !pendingProc && !pendingPlan))
            {
                File.Delete(SnapFile);
                log("info", stale ? "Rimosso lo snapshot di una sessione precedente." : "Rimosso uno snapshot inutile: tutto e' gia' attivo.");
            }
        }
        catch
        {
            try { File.Delete(SnapFile); } catch { }
            log("warn", "Snapshot illeggibile rimosso.");
        }
    }

    public static Snapshot? ReadSnapshot()
    {
        try
        {
            if (!HasSnapshot) return null;
            var s = JsonHelper.Read<Snapshot>(File.ReadAllText(SnapFile, Encoding.UTF8));
            s?.EnsureDefaults();
            return s;
        }
        catch { return null; }
    }

    public static (int Services, int Processes) SnapshotCounts()
    {
        var s = ReadSnapshot();
        return s == null ? (0, 0) : (s.Services.Count, s.Processes.Count);
    }

    public static List<Item> LivePrograms(HashSet<string> prot)
    {
        string self;
        using (var cur = Process.GetCurrentProcess()) self = cur.ProcessName;

        var snapshot1 = new Dictionary<int, (DateTime Utc, TimeSpan Cpu)>();
        bool needWarmup;
        lock (CpuLock) { needWarmup = _prevCpu.Count == 0; }

        Process[] processes = Process.GetProcesses();
        var grouped = new Dictionary<string, List<Process>>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var p in processes)
            {
                string? name = null;
                try { name = p.ProcessName; } catch { }
                if (string.IsNullOrEmpty(name)) { p.Dispose(); continue; }

                if (needWarmup)
                {
                    try { snapshot1[p.Id] = (DateTime.UtcNow, p.TotalProcessorTime); } catch { }
                }

                if (!grouped.TryGetValue(name, out var list))
                {
                    list = new List<Process>();
                    grouped[name] = list;
                }
                list.Add(p);
            }

            if (needWarmup && snapshot1.Count > 0)
            {
                Thread.Sleep(180);
                lock (CpuLock) { _prevCpu = snapshot1; }
            }

            var nowCpu = new Dictionary<int, (DateTime Utc, TimeSpan Cpu)>();
            var items = new List<Item>();
            int cores = Math.Max(1, Environment.ProcessorCount);

            Dictionary<int, (DateTime Utc, TimeSpan Cpu)> prevCopy;
            lock (CpuLock) { prevCopy = new Dictionary<int, (DateTime, TimeSpan)>(_prevCpu); }

            foreach (var kv in grouped)
            {
                string procName = kv.Key;
                var group = kv.Value;
                long mem = 0;
                double cpuTotalPct = 0;
                string publisher = "";
                string fileDesc = "";

                foreach (var p in group)
                {
                    try
                    {
                        long pm = p.PrivateMemorySize64;
                        mem += pm > 0 ? pm : p.WorkingSet64;
                    }
                    catch { }

                    try
                    {
                        var now = DateTime.UtcNow;
                        var cpuTime = p.TotalProcessorTime;
                        nowCpu[p.Id] = (now, cpuTime);
                        if (prevCopy.TryGetValue(p.Id, out var prev))
                        {
                            double elapsedMs = (now - prev.Utc).TotalMilliseconds;
                            if (elapsedMs > 20)
                            {
                                double usedMs = (cpuTime - prev.Cpu).TotalMilliseconds;
                                if (usedMs >= 0) cpuTotalPct += (usedMs / (elapsedMs * cores)) * 100.0;
                            }
                        }
                    }
                    catch { }

                    if (publisher.Length == 0 && fileDesc.Length == 0)
                    {
                        try
                        {
                            string? exePath = p.MainModule?.FileName;
                            if (!string.IsNullOrEmpty(exePath))
                            {
                                var fvi = FileVersionInfo.GetVersionInfo(exePath);
                                if (!string.IsNullOrWhiteSpace(fvi.CompanyName)) publisher = fvi.CompanyName.Trim();
                                if (!string.IsNullOrWhiteSpace(fvi.FileDescription)) fileDesc = fvi.FileDescription.Trim();
                            }
                        }
                        catch { }
                    }
                }

                bool locked = prot.Contains(Norm(procName)) || procName.Equals(self, StringComparison.OrdinalIgnoreCase);
                items.Add(new Item
                {
                    Name = procName,
                    Display = group.Count > 1 ? $"{procName} ×{group.Count}" : procName,
                    InstanceCount = group.Count,
                    Locked = locked,
                    Mem = mem,
                    CpuPercent = Math.Min(100.0, Math.Round(cpuTotalPct, 1)),
                    Publisher = publisher,
                    Description = fileDesc,
                    Detail = locked ? "protetto" : $"{mem / 1048576L} MB"
                });
            }

            lock (CpuLock) { _prevCpu = nowCpu; }
            return items.OrderBy(i => i.Locked).ThenByDescending(i => i.Mem).ToList();
        }
        finally
        {
            foreach (var kv in grouped)
                foreach (var p in kv.Value) { try { p.Dispose(); } catch { } }
        }
    }

    public static List<Item> LiveServices(HashSet<string> prot)
    {
        var list = new List<Item>();
        ServiceController[] services;
        try { services = ServiceController.GetServices(); }
        catch { return list; }

        foreach (var sc in services)
        {
            using (sc)
            {
                try
                {
                    if (sc.Status != ServiceControllerStatus.Running) continue;
                    bool locked = prot.Contains(Norm(sc.ServiceName)) || !sc.CanStop;
                    list.Add(new Item
                    {
                        Name = sc.ServiceName,
                        Display = sc.DisplayName,
                        Locked = locked,
                        IsService = true,
                        Detail = locked ? "protetto" : sc.ServiceName
                    });
                }
                catch { }
            }
        }
        return list.OrderBy(i => i.Locked).ThenBy(i => i.Display).ToList();
    }
}
