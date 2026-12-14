using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Serialization;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HypeBoost
{
    public static class Engine
    {
        public const string CurrentVersion = "2.0.0";

        static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HypeBoost");
        static string SnapFile { get { return Path.Combine(Dir, "snapshot.json"); } }
        static string SelFile { get { return Path.Combine(Dir, "selection.json"); } }
        static string ProfilesFile { get { return Path.Combine(Dir, "profiles.json"); } }
        static string LocalConfigFile { get { return Path.Combine(Dir, "config.json"); } }

        static readonly object CpuLock = new object();
        static Dictionary<int, Tuple<DateTime, TimeSpan>> _prevCpu = new Dictionary<int, Tuple<DateTime, TimeSpan>>();

        public static string AppDir { get { return Dir; } }
        public static bool HasSnapshot { get { return File.Exists(SnapFile); } }

        public static string Norm(string n)
        {
            if (string.IsNullOrWhiteSpace(n)) return "";
            string s = n.Trim().ToLowerInvariant();
            if (s.EndsWith(".exe", StringComparison.Ordinal))
                s = s.Substring(0, s.Length - 4);
            return s;
        }

        // Priorita': %LocalAppData%\HypeBoost\config.json -> accanto all'exe -> incorporato
        public static Defaults LoadConfig()
        {
            string json = null;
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
                    using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("config.json"))
                    using (var r = new StreamReader(s, Encoding.UTF8))
                        json = r.ReadToEnd();
                }
            }
            var cfg = Json.Read<Defaults>(json) ?? new Defaults();
            cfg.EnsureDefaults();
            return cfg;
        }

        public static string GetConfigSourceLabel()
        {
            if (File.Exists(LocalConfigFile)) return "Locale aggiornato (%LocalAppData%)";
            string ext = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.json");
            return File.Exists(ext) ? "Esterno (cartella exe)" : "Incorporato";
        }

        // ---- Aggiornamenti config & release GitHub ----
        static Tuple<string, string> ParseGithubOwnerRepo(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            var m = Regex.Match(url.Trim(), @"github\.com/([^/\s]+)/([^/\s#?]+)", RegexOptions.IgnoreCase);
            if (!m.Success) return null;
            string owner = m.Groups[1].Value;
            string repo = m.Groups[2].Value;
            if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                repo = repo.Substring(0, repo.Length - 4);
            return Tuple.Create(owner, repo);
        }

        public static async Task<Defaults> DownloadConfigFromGithubAsync(string urlOrRepo)
        {
            if (string.IsNullOrWhiteSpace(urlOrRepo))
                throw new InvalidOperationException("Inserisci prima l'URL GitHub o un link raw config.json nelle impostazioni.");

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var candidates = new List<string>();
            var gh = ParseGithubOwnerRepo(urlOrRepo);
            if (gh != null && urlOrRepo.IndexOf("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) < 0)
            {
                candidates.Add("https://raw.githubusercontent.com/" + gh.Item1 + "/" + gh.Item2 + "/main/config.json");
                candidates.Add("https://raw.githubusercontent.com/" + gh.Item1 + "/" + gh.Item2 + "/master/config.json");
            }
            else
            {
                candidates.Add(urlOrRepo.Trim());
            }

            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("HypeBoost/" + CurrentVersion);
                Exception lastErr = null;
                foreach (var url in candidates)
                {
                    try
                    {
                        string text = await http.GetStringAsync(url);
                        var parsed = Json.Read<Defaults>(text);
                        if (parsed == null) throw new InvalidDataException("JSON non valido.");
                        parsed.EnsureDefaults();
                        if (parsed.services.Count == 0 && parsed.processes.Count == 0)
                            throw new InvalidDataException("Il file config.json scaricato e' vuoto.");
                        Json.WriteFileAtomic(LocalConfigFile, text);
                        return parsed;
                    }
                    catch (Exception ex) { lastErr = ex; }
                }
                throw lastErr ?? new InvalidOperationException("Download config.json fallito.");
            }
        }

        [DataContract]
        class GhReleaseDto
        {
            [DataMember(Name = "tag_name")] public string TagName { get; set; }
            [DataMember(Name = "html_url")] public string HtmlUrl { get; set; }
            [DataMember(Name = "name")] public string Name { get; set; }
        }

        public static async Task<GithubReleaseInfo> CheckLatestReleaseAsync(string githubRepoUrl)
        {
            var gh = ParseGithubOwnerRepo(githubRepoUrl);
            if (gh == null)
                throw new InvalidOperationException("URL repository GitHub non valido (es. https://github.com/utente/HypeBoost).");

            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string apiUrl = "https://api.github.com/repos/" + gh.Item1 + "/" + gh.Item2 + "/releases/latest";
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("HypeBoost/" + CurrentVersion);
                http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
                string body = await http.GetStringAsync(apiUrl);
                var dto = Json.Read<GhReleaseDto>(body);
                if (dto == null || string.IsNullOrWhiteSpace(dto.TagName))
                    throw new InvalidDataException("Risposta GitHub non valida.");

                string cleanRemote = dto.TagName.Trim().TrimStart('v', 'V');
                Version remoteVer, localVer;
                bool isNewer = Version.TryParse(cleanRemote, out remoteVer) &&
                               Version.TryParse(CurrentVersion, out localVer) &&
                               remoteVer > localVer;

                return new GithubReleaseInfo
                {
                    TagName = dto.TagName,
                    HtmlUrl = dto.HtmlUrl,
                    Name = dto.Name,
                    IsNewer = isNewer
                };
            }
        }

        // ---- Profili & migrazione da selection.json ----
        public static ProfileStore LoadProfileStore()
        {
            try
            {
                if (File.Exists(ProfilesFile))
                {
                    var store = Json.Read<ProfileStore>(File.ReadAllText(ProfilesFile, Encoding.UTF8));
                    if (store != null)
                    {
                        store.EnsureDefaults();
                        if (store.Profiles.Count > 0) return store;
                    }
                }
            }
            catch { }

            // Migra eventuale selection.json esistente nel profilo Predefinito
            var migrated = new ProfileStore { ActiveProfile = "Predefinito" };
            var defProfile = new Profile { Name = "Predefinito" };
            try
            {
                if (File.Exists(SelFile))
                {
                    var old = Json.Read<Selection>(File.ReadAllText(SelFile, Encoding.UTF8));
                    if (old != null && old.Items != null)
                        defProfile.Items = old.Items;
                }
            }
            catch { }
            migrated.Profiles.Add(defProfile);
            return migrated;
        }

        public static void SaveProfileStore(ProfileStore store)
        {
            if (store == null) return;
            try
            {
                store.EnsureDefaults();
                Json.WriteFileAtomic(ProfilesFile, Json.Write(store));
            }
            catch { }
        }

        public static List<SelItem> BuildPresetItems(string presetName, Defaults cfg, HashSet<string> prot)
        {
            var items = new List<SelItem>();
            if (cfg == null) return items;
            cfg.EnsureDefaults();

            // Helper per verificare se un processo di comunicazione/streaming va escluso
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
                if (isStreaming && streamingKeep.Contains(norm)) continue;

                bool include = p.c == "consigliato" ||
                               (isCompetitive && p.c == "da valutare" && p.g != "Overlay e periferiche" && !streamingKeep.Contains(norm));
                if (!include) continue;

                items.Add(new SelItem
                {
                    Name = p.n,
                    Display = p.n,
                    Level = p.c,
                    Group = p.g,
                    IsService = false,
                    IsSelected = true
                });
            }
            return items;
        }

        // ---- Boost ----
        public static void Boost(
            List<Item> procs,
            List<Item> svcs,
            HashSet<string> prot,
            Settings set,
            bool autoStarted,
            Action<string, string> log,
            Action<int, int, string> onProgress)
        {
            var snap = new Snapshot { Ticks = DateTime.Now.Ticks, AutoStarted = autoStarted };
            var toStop = new List<string>();
            var procTargetNames = new List<string>();

            log("info", "Cerco gli elementi realmente attivi...");
            foreach (var s in svcs)
            {
                if (prot.Contains(Norm(s.Name))) { log("warn", "[SKIP] " + s.Name + ": protetto"); continue; }
                try
                {
                    using (var sc = new ServiceController(s.Name))
                    {
                        if (sc.Status == ServiceControllerStatus.Running && sc.CanStop)
                            toStop.Add(s.Name);
                    }
                }
                catch { /* servizio non presente */ }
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
                    List<Process> bucket;
                    if (!liveByNorm.TryGetValue(norm, out bucket))
                    {
                        bucket = new List<Process>();
                        liveByNorm[norm] = bucket;
                    }
                    bucket.Add(pr);
                }

                var selectedProcNorms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in procs)
                {
                    string norm = Norm(p.Name);
                    if (prot.Contains(norm)) { log("warn", "[SKIP] " + p.Name + ": protetto"); continue; }
                    if (liveByNorm.ContainsKey(norm) && selectedProcNorms.Add(norm))
                        procTargetNames.Add(norm);
                }

                int totalSteps = toStop.Count + procTargetNames.Count + (set != null && set.SwitchPowerPlan ? 1 : 0);
                if (toStop.Count + procTargetNames.Count == 0)
                {
                    log("warn", "Nessuno degli elementi selezionati e' attivo: non c'e' nulla da chiudere.");
                    return;
                }

                ulong availBefore = NativeHelper.GetAvailablePhysicalMemoryBytes();
                var cmdLines = NativeHelper.GetProcessCommandLines();
                Directory.CreateDirectory(Dir);
                Action save = () => Json.WriteFileAtomic(SnapFile, Json.Write(snap));

                int step = 0;
                if (set != null && set.SwitchPowerPlan)
                {
                    step++;
                    if (onProgress != null) onProgress(step, totalSteps, "Cambio piano energetico...");
                    Guid prevPlan;
                    string planName;
                    if (NativeHelper.TryActivateGamingPowerPlan(out prevPlan, out planName))
                    {
                        snap.PreviousPowerPlanGuid = prevPlan.ToString();
                        save();
                        log("ok", "Piano energetico impostato su: " + planName);
                    }
                    else
                    {
                        log("info", "Piano energetico gia' ad alte prestazioni.");
                    }
                }

                log("info", "Ogni elemento chiuso con successo viene registrato nello snapshot.");
                int ok = 0, skip = 0, fail = 0;
                long freedPrivate = 0;
                var stoppedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var svcName in toStop)
                {
                    step++;
                    if (onProgress != null) onProgress(step, totalSteps, "Arresto servizio " + svcName + "...");
                    if (!stoppedSet.Contains(svcName))
                        StopServiceWithDependents(svcName, prot, stoppedSet, snap, save, log, ref ok, ref skip, ref fail);
                    Thread.Sleep(40);
                }

                foreach (var normName in procTargetNames)
                {
                    step++;
                    List<Process> group;
                    if (!liveByNorm.TryGetValue(normName, out group) || group.Count == 0) continue;

                    if (onProgress != null) onProgress(step, totalSteps, "Chiusura " + normName + "...");
                    CloseProcessGroup(normName, group, cmdLines, snap, save, log, ref ok, ref skip, ref fail, ref freedPrivate);
                    Thread.Sleep(30);
                }

                ulong availAfter = NativeHelper.GetAvailablePhysicalMemoryBytes();
                long realDeltaMb = availAfter > availBefore ? (long)((availAfter - availBefore) / 1048576UL) : 0;
                long estMb = freedPrivate / 1048576L;

                if (snap.Services.Count + snap.Processes.Count == 0 && string.IsNullOrEmpty(snap.PreviousPowerPlanGuid))
                {
                    if (File.Exists(SnapFile)) File.Delete(SnapFile);
                    log("warn", "Nessun elemento chiuso: non e' stato creato nessuno snapshot.");
                }
                else
                {
                    log("ok", "Snapshot salvato: " + snap.Services.Count + " servizi, " + snap.Processes.Count + " processi.");
                }

                string memMsg = realDeltaMb > 0
                    ? "RAM fisica liberata: " + realDeltaMb + " MB (privata processi: " + estMb + " MB)"
                    : "Memoria privata liberata (stima): " + estMb + " MB";
                log("info", "Fatto: " + ok + " chiusi, " + skip + " saltati, " + fail + " errori. " + memMsg);
            }
            finally
            {
                foreach (var kv in liveByNorm)
                    foreach (var p in kv.Value)
                    {
                        try { p.Dispose(); } catch { }
                    }
            }
        }

        static bool HasProtectedRunningDependent(ServiceController sc, HashSet<string> prot, out string blockedName)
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
                        string nested;
                        if (HasProtectedRunningDependent(dep, prot, out nested))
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

        static void StopServiceWithDependents(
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
                using (var sc = new ServiceController(name))
                {
                    if (sc.Status != ServiceControllerStatus.Running) return;
                    if (prot.Contains(Norm(name)) || !sc.CanStop)
                    {
                        log("warn", "[SKIP] " + name + ": servizio protetto o non arrestabile");
                        skip++;
                        return;
                    }

                    string blockedDep;
                    if (HasProtectedRunningDependent(sc, prot, out blockedDep))
                    {
                        log("warn", "[SKIP] " + name + ": dipende da " + blockedDep + " (protetto)");
                        skip++;
                        return;
                    }

                    // Ferma prima i servizi dipendenti attivi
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

                    log("cmd", "> Stop-Service " + name);
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                    stoppedSet.Add(name);
                    snap.Services.Add(name);
                    save();
                    log("ok", "  [OK] fermato");
                    ok++;
                }
            }
            catch (InvalidOperationException ex)
            {
                var win = ex.InnerException as Win32Exception;
                if (win != null && win.NativeErrorCode == 5)
                    log("warn", "  [PROTETTO] " + name + ": accesso negato dal sistema (PPL/TrustedInstaller)");
                else
                    log("err", "  [ERR] " + name + ": " + ex.Message);
                fail++;
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                log("warn", "  [TIMEOUT] " + name + ": non ha risposto entro 10s");
                fail++;
            }
            catch (Exception e)
            {
                log("err", "  [ERR] " + name + ": " + e.Message);
                fail++;
            }
        }

        static void CloseProcessGroup(
            string normName,
            List<Process> group,
            Dictionary<int, ProcLaunchInfo> cmdLines,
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
            string samplePath = null;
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

                    ProcLaunchInfo launch;
                    if (cmdLines.TryGetValue(pr.Id, out launch) && !string.IsNullOrWhiteSpace(launch.ExecutablePath))
                    {
                        if (samplePath == null || pr.MainWindowHandle != IntPtr.Zero)
                        {
                            samplePath = launch.ExecutablePath;
                            sampleArgs = launch.Arguments ?? "";
                        }
                    }
                    else if (samplePath == null)
                    {
                        try { samplePath = pr.MainModule.FileName; } catch { }
                    }

                    if (pr.MainWindowHandle != IntPtr.Zero) windowed.Add(pr);
                    else background.Add(pr);
                }
                catch { }
            }

            if (windowed.Count + background.Count == 0) return;

            if (!string.IsNullOrWhiteSpace(samplePath))
            {
                try { sampleWorkDir = Path.GetDirectoryName(samplePath); } catch { }
            }

            log("cmd", "> Stop-Process " + normName + " (" + (windowed.Count + background.Count) + " istanze)");

            // Se ci sono finestre aperte, invia chiusura gentile a TUTTE prima di toccare i worker in background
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
                        try { if (!w.HasExited) { anyStillOpen = true; break; } }
                        catch { }
                    }
                    if (!anyStillOpen) break;
                    Thread.Sleep(150);
                }

                if (anyStillOpen)
                {
                    log("warn", "  [SKIP] " + normName + ": finestra ancora aperta (possibile salvataggio in attesa); i worker non sono stati terminati");
                    skip++;
                    return;
                }

                // Attendi che i processi figli si chiudano da soli dopo la chiusura della finestra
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
                        else { log("err", "  [ERR] PID " + pr.Id + ": " + ex.Message); fail++; }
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
                log("ok", "  [OK] " + normName + " chiuso (" + (groupMem / 1048576L) + " MB)");
            }
        }

        // ---- Ripristino ----
        public static void Restore(Action<string, string> log, Action<int, int, string> onProgress, Settings set)
        {
            if (!HasSnapshot) { log("warn", "Nessuno snapshot da ripristinare."); return; }
            var snap = Json.Read<Snapshot>(File.ReadAllText(SnapFile, Encoding.UTF8));
            if (snap == null) { File.Delete(SnapFile); log("warn", "Snapshot vuoto rimosso."); return; }
            snap.EnsureDefaults();

            log("info", "Ripristino snapshot del " + snap.Taken.ToString("dd/MM/yyyy HH:mm") + "...");

            int total = (!string.IsNullOrWhiteSpace(snap.PreviousPowerPlanGuid) ? 1 : 0)
                      + (set.RestoreServices ? snap.Services.Count : 0)
                      + (set.RestoreProcesses ? snap.Processes.Count : 0);
            int step = 0;

            if (!string.IsNullOrWhiteSpace(snap.PreviousPowerPlanGuid))
            {
                step++;
                if (onProgress != null) onProgress(step, Math.Max(1, total), "Ripristino piano energetico...");
                Guid prevGuid;
                if (Guid.TryParse(snap.PreviousPowerPlanGuid, out prevGuid) && NativeHelper.SetPowerPlan(prevGuid))
                    log("ok", "Piano energetico precedente ripristinato.");
                else
                    log("warn", "Impossibile ripristinare il piano energetico precedente.");
            }

            if (!set.RestoreServices)
            {
                log("warn", "Riattivazione servizi disattivata nelle impostazioni: " + snap.Services.Count + " servizi restano fermi.");
            }
            else
            {
                // Ordine inverso: avvia prima i servizi padre, poi i dipendenti
                for (int i = snap.Services.Count - 1; i >= 0; i--)
                {
                    string name = snap.Services[i];
                    step++;
                    if (onProgress != null) onProgress(step, Math.Max(1, total), "Avvio servizio " + name + "...");
                    log("cmd", "> Start-Service " + name);
                    try
                    {
                        using (var sc = new ServiceController(name))
                        {
                            if (sc.Status != ServiceControllerStatus.Running)
                            {
                                sc.Start();
                                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
                            }
                        }
                        log("ok", "  [OK] avviato");
                    }
                    catch (Exception e) { log("err", "  [ERR] " + e.Message); }
                }
            }

            if (!set.RestoreProcesses)
            {
                log("warn", "Riapertura processi disattivata nelle impostazioni: " + snap.Processes.Count + " processi restano chiusi.");
            }
            else
            {
                foreach (var p in snap.Processes.Where(p => !string.IsNullOrWhiteSpace(p.Path) && File.Exists(p.Path)))
                {
                    step++;
                    if (onProgress != null) onProgress(step, Math.Max(1, total), "Riavvio " + p.Name + "...");
                    if (IsProcessRunning(p.Name))
                    {
                        log("info", p.Name + " e' gia' in esecuzione: non lo riapro.");
                        continue;
                    }
                    log("cmd", "> Start-Process " + p.Name);
                    try
                    {
                        bool deElevated;
                        NativeHelper.LaunchAsNormalUser(p.Path, p.Arguments, p.WorkingDirectory, out deElevated);
                        log("ok", deElevated ? "  [OK] riavviato (privilegi utente standard)" : "  [OK] riavviato (fallback)");
                    }
                    catch (Exception e) { log("err", "  [ERR] " + e.Message); }
                }
            }

            try { if (File.Exists(SnapFile)) File.Delete(SnapFile); } catch { }
            log("info", "Ripristino completato. Snapshot eliminato.");
        }

        static bool IsProcessRunning(string normName)
        {
            Process[] existing = null;
            try
            {
                existing = Process.GetProcessesByName(normName);
                return existing.Length > 0;
            }
            catch { return false; }
            finally
            {
                if (existing != null)
                    foreach (var p in existing) { try { p.Dispose(); } catch { } }
            }
        }

        // All'avvio: elimina snapshot di sessioni precedenti o gia' completamente ripristinati
        public static void CleanSnapshot(Action<string, string> log)
        {
            if (!HasSnapshot) return;
            try
            {
                var snap = Json.Read<Snapshot>(File.ReadAllText(SnapFile, Encoding.UTF8));
                if (snap == null) { File.Delete(SnapFile); return; }
                snap.EnsureDefaults();

                // Margine di 60s per tollerare piccoli scostamenti di tick/clock
                var bootTime = DateTime.Now - TimeSpan.FromMilliseconds(NativeHelper.GetTickCount64());
                bool stale = snap.Taken < bootTime.AddSeconds(-60);

                bool pendingSvc = snap.Services.Any(n =>
                {
                    try { using (var sc = new ServiceController(n)) return sc.Status != ServiceControllerStatus.Running; }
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

        public static Snapshot ReadSnapshot()
        {
            try
            {
                if (!HasSnapshot) return null;
                var s = Json.Read<Snapshot>(File.ReadAllText(SnapFile, Encoding.UTF8));
                if (s != null) s.EnsureDefaults();
                return s;
            }
            catch { return null; }
        }

        public static Tuple<int, int> SnapshotCounts()
        {
            var s = ReadSnapshot();
            return s == null ? Tuple.Create(0, 0) : Tuple.Create(s.Services.Count, s.Processes.Count);
        }

        // ---- Liste live (con CPU %, memoria privata, descrizione file e zero handle leak) ----
        public static List<Item> LivePrograms(HashSet<string> prot)
        {
            string self;
            using (var cur = Process.GetCurrentProcess()) self = cur.ProcessName;

            var snapshot1 = new Dictionary<int, Tuple<DateTime, TimeSpan>>();
            bool needWarmup = false;
            lock (CpuLock) { needWarmup = _prevCpu.Count == 0; }

            Process[] processes = Process.GetProcesses();
            var grouped = new Dictionary<string, List<Process>>(StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var p in processes)
                {
                    string name = null;
                    try { name = p.ProcessName; } catch { }
                    if (string.IsNullOrEmpty(name)) { p.Dispose(); continue; }

                    if (needWarmup)
                    {
                        try { snapshot1[p.Id] = Tuple.Create(DateTime.UtcNow, p.TotalProcessorTime); } catch { }
                    }

                    List<Process> list;
                    if (!grouped.TryGetValue(name, out list))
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

                var nowCpu = new Dictionary<int, Tuple<DateTime, TimeSpan>>();
                var items = new List<Item>();
                int cores = Math.Max(1, Environment.ProcessorCount);

                Dictionary<int, Tuple<DateTime, TimeSpan>> prevCopy;
                lock (CpuLock) { prevCopy = new Dictionary<int, Tuple<DateTime, TimeSpan>>(_prevCpu); }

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
                            nowCpu[p.Id] = Tuple.Create(now, cpuTime);
                            Tuple<DateTime, TimeSpan> prev;
                            if (prevCopy.TryGetValue(p.Id, out prev))
                            {
                                double elapsedMs = (now - prev.Item1).TotalMilliseconds;
                                if (elapsedMs > 20)
                                {
                                    double usedMs = (cpuTime - prev.Item2).TotalMilliseconds;
                                    if (usedMs >= 0)
                                        cpuTotalPct += (usedMs / (elapsedMs * cores)) * 100.0;
                                }
                            }
                        }
                        catch { }

                        if (string.IsNullOrEmpty(publisher) && string.IsNullOrEmpty(fileDesc))
                        {
                            try
                            {
                                string exePath = p.MainModule.FileName;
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
                        Display = group.Count > 1 ? procName + " ×" + group.Count : procName,
                        InstanceCount = group.Count,
                        Locked = locked,
                        Mem = mem,
                        CpuPercent = Math.Min(100.0, Math.Round(cpuTotalPct, 1)),
                        Publisher = publisher,
                        Description = fileDesc,
                        Detail = locked ? "protetto" : (mem / 1048576L) + " MB"
                    });
                }

                lock (CpuLock) { _prevCpu = nowCpu; }
                return items.OrderBy(i => i.Locked).ThenByDescending(i => i.Mem).ToList();
            }
            finally
            {
                foreach (var kv in grouped)
                    foreach (var p in kv.Value)
                    {
                        try { p.Dispose(); } catch { }
                    }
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
}
