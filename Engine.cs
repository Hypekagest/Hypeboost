using System.ComponentModel;
using System.Diagnostics;
using System.ServiceProcess;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
namespace HypeBoost;

public record ProcSnap(string Name, string? Path);
public record Snapshot(DateTime Taken, List<ProcSnap> Processes, List<string> Services);
public class Entry { public string N { get; set; } = ""; public string D { get; set; } = ""; public string C { get; set; } = "consigliato"; public string G { get; set; } = ""; }
public class Defaults { public List<Entry> Services { get; set; } = new(); public List<Entry> Processes { get; set; } = new(); public List<string> Protected { get; set; } = new(); }

public class Item : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    void Raise(params string[] names) { foreach (var n in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n)); }

    public string Name { get; set; } = ""; public string Display { get; set; } = "";
    public string Level { get; set; } = "altro"; public string Group { get; set; } = "";
    public bool Locked { get; set; } public bool IsService { get; set; }
    public long Mem { get; set; } public string Detail { get; set; } = "";

    bool _sel; public bool IsSelected { get => _sel; set { if (_sel == value) return; _sel = value; Raise(nameof(IsSelected)); } }
    bool _added; public bool IsAdded { get => _added; set { if (_added == value) return; _added = value; Raise(nameof(IsAdded), nameof(ActionText), nameof(RowBrush), nameof(AddedMark)); } }

    public double Dim => Locked ? 0.3 : 1.0;
    public Visibility CanAdd => Locked ? Visibility.Collapsed : Visibility.Visible;
    public string ActionText => IsAdded ? "Rimuovi" : "Aggiungi";
    public string AddedMark => IsAdded ? "✓ in lista" : "";
    public int Order => Level switch { "consigliato" => 0, "da valutare" => 1, "critico" => 2, _ => 3 };
    public Brush RowBrush => new SolidColorBrush(IsAdded ? Color.FromArgb(45, 255, 61, 110) : Color.FromArgb(0, 0, 0, 0));
    public Brush LevelBrush => new SolidColorBrush(Level switch
    {
        "consigliato" => Color.FromArgb(255, 61, 220, 151),
        "da valutare" => Color.FromArgb(255, 255, 176, 32),
        "critico" => Color.FromArgb(255, 255, 77, 94),
        "custom" => Color.FromArgb(255, 55, 214, 232),
        _ => Color.FromArgb(255, 140, 140, 160)
    });
}

public class Settings
{
    public int V { get; set; }
    public bool RestoreServices { get; set; } = false;
    public bool RestoreProcesses { get; set; } = false;
    public bool AutoSelect { get; set; } = true;
    static string F => Path.Combine(Engine.AppDir, "settings.json");
    public static Settings Load()
    {
        try { var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(F)); return s == null || s.V < 2 ? new Settings { V = 2 } : s; }
        catch { return new Settings { V = 2 }; }
    }
    public void Save() { V = 2; try { Directory.CreateDirectory(Engine.AppDir); File.WriteAllText(F, JsonSerializer.Serialize(this)); } catch { } }
}

public static class Engine
{
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HypeBoost");
    static string SnapFile => Path.Combine(Dir, "snapshot.json");
    static readonly JsonSerializerOptions Opt = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    public static string AppDir => Dir;
    public static bool HasSnapshot => File.Exists(SnapFile);
    public static string Norm(string n) => n.Trim().ToLowerInvariant().Replace(".exe", "");
    public static Defaults LoadConfig() =>
        JsonSerializer.Deserialize<Defaults>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", "config.json")), Opt)!;

    // log(tipo, testo): tipo = info | cmd | ok | warn | err
    public static void Boost(List<Item> procs, List<Item> svcs, HashSet<string> prot, Action<string, string> log)
    {
        var snap = new Snapshot(DateTime.Now, new(), new());
        var toStop = new List<string>();
        var toKill = new List<Process>();

        log("info", "Cerco gli elementi realmente attivi...");
        foreach (var s in svcs)
        {
            if (prot.Contains(Norm(s.Name))) { log("warn", $"[SKIP] {s.Name}: protetto"); continue; }
            try { using var sc = new ServiceController(s.Name); if (sc.Status == ServiceControllerStatus.Running && sc.CanStop) toStop.Add(s.Name); }
            catch { /* servizio non presente su questo PC */ }
        }
        foreach (var p in procs)
        {
            if (prot.Contains(Norm(p.Name))) { log("warn", $"[SKIP] {p.Name}: protetto"); continue; }
            toKill.AddRange(Process.GetProcessesByName(Norm(p.Name)));
        }
        if (toStop.Count + toKill.Count == 0) { log("warn", "Nessuno degli elementi selezionati è attivo: non c'è nulla da chiudere."); return; }

        Directory.CreateDirectory(Dir);
        void Save() => File.WriteAllText(SnapFile, JsonSerializer.Serialize(snap, Opt));
        log("info", "Ogni elemento chiuso con successo viene registrato nello snapshot.");

        int ok = 0, skip = 0, fail = 0; long freed = 0;
        foreach (var name in toStop)
        {
            log("cmd", $"> Stop-Service {name}");
            try
            {
                using var sc = new ServiceController(name); sc.Stop(); sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(10));
                snap.Services.Add(name); Save(); log("ok", "  [OK] fermato"); ok++;
            }
            catch (Exception e) { log("err", $"  [ERR] {e.Message}"); fail++; }
            Thread.Sleep(60);
        }
        foreach (var pr in toKill)
        {
            string name = pr.ProcessName; long mem = 0; string? path = null;
            try { pr.Refresh(); mem = pr.WorkingSet64; } catch { }
            try { path = pr.MainModule?.FileName; } catch { }
            log("cmd", $"> Stop-Process {name} (PID {pr.Id})");
            try
            {
                if (pr.MainWindowHandle != IntPtr.Zero)
                {
                    pr.CloseMainWindow();
                    if (!pr.WaitForExit(5000)) { log("warn", "  [SKIP] finestra ancora aperta: forse c'è un salvataggio in attesa"); skip++; continue; }
                }
                else pr.Kill();
                if (path == null || !snap.Processes.Any(x => x.Path == path)) snap.Processes.Add(new(Norm(name), path));
                Save(); freed += mem; log("ok", $"  [OK] chiuso ({mem / 1048576} MB)"); ok++;
            }
            catch (Exception e) { log("err", $"  [ERR] {e.Message}"); fail++; }
            Thread.Sleep(40);
        }
        if (snap.Services.Count + snap.Processes.Count == 0)
        {
            if (File.Exists(SnapFile)) File.Delete(SnapFile);
            log("warn", "Nessun elemento chiuso: non è stato creato nessuno snapshot.");
        }
        else log("ok", $"Snapshot salvato: {snap.Services.Count} servizi, {snap.Processes.Count} processi.");
        log("info", $"Fatto: {ok} chiusi, {skip} saltati, {fail} errori. Memoria liberata (stima): {freed / 1048576} MB");
    }

    // All'avvio: elimina snapshot vecchi o inutili, cosi' l'app non parte in "boost attivo" per errore
    public static void CleanSnapshot(Action<string, string> log)
    {
        if (!HasSnapshot) return;
        try
        {
            var snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(SnapFile), Opt)!;
            var session = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            try { var ex = Process.GetProcessesByName("explorer").Select(p => p.StartTime).DefaultIfEmpty(session).Min(); if (ex > session) session = ex; } catch { }
            bool stale = snap.Taken < session;
            bool pending = snap.Services.Any(n => { try { using var sc = new ServiceController(n); return sc.Status != ServiceControllerStatus.Running; } catch { return false; } })
                        || snap.Processes.Any(p => Process.GetProcessesByName(p.Name).Length == 0);
            if (stale || !pending)
            {
                File.Delete(SnapFile);
                log("info", stale ? "Rimosso lo snapshot di una sessione precedente." : "Rimosso uno snapshot inutile: tutto è già attivo.");
            }
        }
        catch { try { File.Delete(SnapFile); } catch { } log("warn", "Snapshot illeggibile rimosso."); }
    }

    public static (int svc, int proc) SnapshotCounts()
    {
        try { var s = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(SnapFile), Opt)!; return (s.Services.Count, s.Processes.Count); }
        catch { return (0, 0); }
    }

    public static void Restore(Action<string, string> log, Settings set)
    {
        if (!HasSnapshot) { log("warn", "Nessuno snapshot da ripristinare."); return; }
        var snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(SnapFile), Opt)!;
        log("info", $"Ripristino snapshot del {snap.Taken:dd/MM/yyyy HH:mm}...");
        if (!set.RestoreServices) log("warn", $"Riattivazione servizi disattivata nelle impostazioni: {snap.Services.Count} servizi restano fermi.");
        else foreach (var name in snap.Services)
        {
            log("cmd", $"> Start-Service {name}");
            try { using var sc = new ServiceController(name); if (sc.Status != ServiceControllerStatus.Running) { sc.Start(); sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10)); } log("ok", "  [OK] avviato"); }
            catch (Exception e) { log("err", $"  [ERR] {e.Message}"); }
        }
        if (!set.RestoreProcesses) log("warn", $"Riapertura processi disattivata nelle impostazioni: {snap.Processes.Count} processi restano chiusi.");
        else foreach (var p in snap.Processes.Where(p => p.Path != null && File.Exists(p.Path)))
        {
            if (Process.GetProcessesByName(p.Name).Length > 0) { log("info", $"{p.Name} è già in esecuzione: non lo riapro."); continue; }
            log("cmd", $"> Start-Process {p.Name}");
            try { Process.Start(new ProcessStartInfo(p.Path!) { UseShellExecute = true }); log("ok", "  [OK] riavviato"); }
            catch (Exception e) { log("err", $"  [ERR] {e.Message}"); }
        }
        File.Delete(SnapFile);
        log("info", "Ripristino completato. Snapshot eliminato.");
    }

    public static List<Item> LivePrograms(HashSet<string> prot)
    {
        var self = Process.GetCurrentProcess().ProcessName;
        return Process.GetProcesses().GroupBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase).Select(g =>
        {
            long mem = 0; foreach (var p in g) { try { mem += p.WorkingSet64; } catch { } }
            bool locked = prot.Contains(Norm(g.Key)) || g.Key.Equals(self, StringComparison.OrdinalIgnoreCase);
            return new Item { Name = g.Key, Display = g.Count() > 1 ? $"{g.Key} ×{g.Count()}" : g.Key, Locked = locked, Mem = mem,
                              Detail = locked ? "protetto" : $"{mem / 1048576} MB" };
        }).OrderBy(i => i.Locked).ThenByDescending(i => i.Mem).ToList();
    }

    public static List<Item> LiveServices(HashSet<string> prot)
    {
        var list = new List<Item>();
        foreach (var sc in ServiceController.GetServices())
            using (sc)
            {
                try
                {
                    if (sc.Status != ServiceControllerStatus.Running) continue;
                    bool locked = prot.Contains(Norm(sc.ServiceName)) || !sc.CanStop;
                    list.Add(new Item { Name = sc.ServiceName, Display = sc.DisplayName, Locked = locked, IsService = true, Detail = locked ? "protetto" : sc.ServiceName });
                }
                catch { }
            }
        return list.OrderBy(i => i.Locked).ThenBy(i => i.Display).ToList();
    }
}
