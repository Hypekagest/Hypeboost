using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
namespace HypeBoost;

public sealed partial class MainWindow : Window
{
    const string GithubUrl = "";   // TODO: inserisci qui il link al repository GitHub

    public ObservableCollection<Item> Custom { get; } = new();      // processi scelti
    public ObservableCollection<Item> CustomSvc { get; } = new();   // servizi scelti
    public ObservableCollection<Item> LiveProcs { get; } = new();
    public ObservableCollection<Item> LiveSvcs { get; } = new();
    public ObservableCollection<string> Running { get; } = new();
    readonly HashSet<string> _prot;
    readonly Dictionary<string, Entry> _known = new();   // lista di confronto (config.json)
    readonly Settings _set = Settings.Load();

    public MainWindow()
    {
        InitializeComponent();
        Title = "HypeBoost by Hypekagest";
        SystemBackdrop = new MicaBackdrop();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1150, 780));
        Watch(Custom); Watch(CustomSvc);

        var cfg = Engine.LoadConfig();
        _prot = cfg.Protected.Select(Engine.Norm).ToHashSet();
        foreach (var e in cfg.Services) _known.TryAdd("s:" + Engine.Norm(e.N), e);
        foreach (var e in cfg.Processes) _known.TryAdd("p:" + Engine.Norm(e.N), e);
        Engine.CleanSnapshot(Term);
        Refresh(); UpdateCount();
        Term("info", "HypeBoost 1.0 · by Hypekagest");
        Term("info", $"Lista di confronto caricata: {cfg.Services.Count} servizi, {cfg.Processes.Count} processi, {cfg.Protected.Count} protetti.");
        Term("info", "Leggo processi e servizi attivi...");
        _ = Startup();
    }

    async Task Startup()
    {
        await RefreshLive();
        if (!_set.AutoSelect || Engine.HasSnapshot) return;
        int n = SelectRec(false, true) + SelectRec(true, true);
        if (n > 0) Term("info", $"Preselezionati {n} elementi consigliati (sicuri da chiudere). Controlla le liste e premi Avvia boost.");
    }

    void Watch(ObservableCollection<Item> c) => c.CollectionChanged += (sender, e) =>
    {
        if (e.NewItems != null)
            foreach (Item i in e.NewItems)
                i.PropertyChanged += (o, a) => { if (a.PropertyName == nameof(Item.IsSelected)) { SetLive(i, i.IsSelected); UpdateCount(); } };
        UpdateCount();
    };

    void SetLive(Item i, bool on)
    {
        foreach (var l in (i.IsService ? LiveSvcs : LiveProcs).Where(x => Engine.Norm(x.Name) == Engine.Norm(i.Name))) l.IsAdded = on;
    }

    void UpdateCount() =>
        CountTxt.Text = $"{CustomSvc.Count(i => i.IsSelected)} servizi · {Custom.Count(i => i.IsSelected)} processi selezionati";

    void Refresh()
    {
        bool boosted = Engine.HasSnapshot;
        bool noRestore = !_set.RestoreServices && !_set.RestoreProcesses;
        MainTxt.Text = boosted ? (noRestore ? "Termina boost" : "Ripristina") : "Avvia boost";
        var (sv, pr) = Engine.SnapshotCounts();
        Status.Text = boosted ? $"Boost attivo: {sv} servizi fermati, {pr} processi chiusi." : "Nessun boost attivo. Il sistema è com'era.";
    }

    // ---- Terminale ----
    void Term(string kind, string text) => DispatcherQueue.TryEnqueue(() =>
    {
        var c = kind switch
        {
            "cmd" => Color.FromArgb(255, 55, 214, 232), "ok" => Color.FromArgb(255, 61, 220, 151),
            "warn" => Color.FromArgb(255, 255, 176, 32), "err" => Color.FromArgb(255, 255, 77, 94),
            _ => Color.FromArgb(255, 200, 200, 214)
        };
        var p = new Paragraph();
        p.Inlines.Add(new Run { Text = $"[{DateTime.Now:HH:mm:ss}] {text}", Foreground = new SolidColorBrush(c) });
        LogBox.Blocks.Add(p);
        if (LogBox.Blocks.Count > 600) LogBox.Blocks.RemoveAt(0);
        LogScroll.UpdateLayout();
        LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null);
    });

    // ---- Liste live ----
    async Task RefreshLive()
    {
        var (procs, svcs) = await Task.Run(() => (Engine.LivePrograms(_prot), Engine.LiveServices(_prot)));
        Classify(procs, false); Classify(svcs, true);
        LiveProcs.Clear(); foreach (var p in procs) LiveProcs.Add(p);
        LiveSvcs.Clear(); foreach (var s in svcs) LiveSvcs.Add(s);
        Term("info", $"Trovati {procs.Count} processi e {svcs.Count} servizi attivi.");
    }

    // Marca solo se c'è una corrispondenza con la lista di confronto
    void Classify(List<Item> items, bool svc)
    {
        var sel = svc ? CustomSvc : Custom;
        foreach (var i in items)
        {
            if (_known.TryGetValue((svc ? "s:" : "p:") + Engine.Norm(i.Name), out var k)) { i.Level = k.C; i.Group = k.G; }
            i.IsAdded = sel.Any(x => x.IsSelected && Engine.Norm(x.Name) == Engine.Norm(i.Name));
        }
    }

    async void OnRefresh(object s, RoutedEventArgs e) => await RefreshLive();

    void Toggle(Item src, bool quiet = false)
    {
        if (src.Locked) return;
        var cus = src.IsService ? CustomSvc : Custom;
        var existing = cus.FirstOrDefault(i => Engine.Norm(i.Name) == Engine.Norm(src.Name));
        if (src.IsAdded)
        {
            if (existing != null) cus.Remove(existing);
            src.IsAdded = false; if (!quiet) Term("info", $"Tolto dalla selezione: {src.Name}");
        }
        else
        {
            if (existing != null) existing.IsSelected = true;
            else cus.Add(new Item { Name = src.Name, Display = src.IsService ? src.Display : src.Name, Level = src.Level == "altro" ? "custom" : src.Level, Group = src.Group, IsService = src.IsService, IsSelected = true });
            src.IsAdded = true; if (!quiet) Term("info", $"Aggiunto alla selezione: {src.Name}");
        }
    }

    void OnAddLive(object s, RoutedEventArgs e) { if ((s as FrameworkElement)?.DataContext is Item i) Toggle(i); }
    void OnLiveClick(object s, ItemClickEventArgs e) { if (e.ClickedItem is Item i) Toggle(i); }

    int SelectRec(bool svc, bool quiet)
    {
        var todo = (svc ? LiveSvcs : LiveProcs).Where(i => !i.Locked && i.Level == "consigliato" && !i.IsAdded).ToList();
        foreach (var i in todo) Toggle(i, quiet: true);
        if (!quiet) Term("info", todo.Count > 0 ? $"Selezionati {todo.Count} elementi consigliati." : "Nessun elemento consigliato da aggiungere.");
        return todo.Count;
    }

    void OnSelectRec(object s, RoutedEventArgs e) => SelectRec((s as FrameworkElement)?.Tag as string == "s", false);

    void OnRemove(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.DataContext is not Item i) return;
        if (!(Custom.Remove(i) || CustomSvc.Remove(i))) return;
        SetLive(i, false);
        Term("info", $"Eliminato dalla lista: {i.Name}");
    }

    void OnDropDown(object? s, object e)
    {
        Running.Clear();
        foreach (var n in Process.GetProcesses().Select(p => p.ProcessName).Distinct().OrderBy(n => n)) Running.Add(n);
    }

    void OnAddCustom(object s, RoutedEventArgs e)
    {
        var name = (CustomBox.Text ?? "").Trim();
        if (name.Length == 0) return;
        if (_prot.Contains(Engine.Norm(name))) { Term("warn", $"{name} è un processo protetto e non può essere chiuso."); return; }
        var live = LiveProcs.FirstOrDefault(i => Engine.Norm(i.Name) == Engine.Norm(name));
        if (live != null) { if (!live.IsAdded) Toggle(live); }
        else if (!Custom.Any(i => Engine.Norm(i.Name) == Engine.Norm(name)))
        { Custom.Add(new Item { Name = name, Display = name, Level = "custom", IsSelected = true }); Term("info", $"Aggiunto alla selezione: {name}"); }
        CustomBox.Text = "";
    }

    // ---- Impostazioni ----
    async void OnSettings(object s, RoutedEventArgs e)
    {
        var t1 = new ToggleSwitch { Header = "Riattiva i servizi al ripristino", IsOn = _set.RestoreServices, OnContent = "Sì", OffContent = "No" };
        var t2 = new ToggleSwitch { Header = "Riapri i processi chiusi al ripristino", IsOn = _set.RestoreProcesses, OnContent = "Sì", OffContent = "No" };
        var t3 = new ToggleSwitch { Header = "Preseleziona i consigliati all'avvio", IsOn = _set.AutoSelect, OnContent = "Sì", OffContent = "No" };
        FrameworkElement link = string.IsNullOrWhiteSpace(GithubUrl)
            ? new TextBlock { Text = "GitHub: link in arrivo", Opacity = 0.6 }
            : new HyperlinkButton { Content = "Apri il progetto su GitHub", NavigateUri = new Uri(GithubUrl) };
        var panel = new StackPanel { Spacing = 16, MinWidth = 360 };
        panel.Children.Add(t1); panel.Children.Add(t2); panel.Children.Add(t3); panel.Children.Add(link);
        panel.Children.Add(new TextBlock { Text = "HypeBoost 1.0 · by Hypekagest", Opacity = 0.5, FontSize = 12 });
        var dlg = new ContentDialog { XamlRoot = Content.XamlRoot, RequestedTheme = ElementTheme.Dark, Title = "Impostazioni", Content = panel, CloseButtonText = "Chiudi" };
        await dlg.ShowAsync();
        _set.RestoreServices = t1.IsOn; _set.RestoreProcesses = t2.IsOn; _set.AutoSelect = t3.IsOn; _set.Save(); Refresh();
        Term("info", $"Impostazioni salvate: servizi {(t1.IsOn ? "sì" : "no")}, processi {(t2.IsOn ? "sì" : "no")}.");
    }

    // ---- Boost / Ripristino ----
    async Task<bool> Confirm(List<Item> crit)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = Content.XamlRoot, RequestedTheme = ElementTheme.Dark,
            Title = "Elementi critici selezionati",
            Content = "Chiudere questi elementi può rompere funzioni di Windows o di alcuni giochi:\n\n" + string.Join("\n", crit.Select(i => "• " + i.Display)),
            PrimaryButtonText = "Continua", CloseButtonText = "Annulla", DefaultButton = ContentDialogButton.Close
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    async void OnMain(object s, RoutedEventArgs e)
    {
        MainBtn.IsEnabled = false;
        try
        {
            if (Engine.HasSnapshot) await Task.Run(() => Engine.Restore(Term, _set));
            else
            {
                var procs = Custom.Where(i => i.IsSelected).ToList();
                var svcs = CustomSvc.Where(i => i.IsSelected).ToList();
                if (procs.Count + svcs.Count == 0) { Term("warn", "Nessun elemento selezionato. Aggiungine dalle schede Processi attivi o Servizi attivi."); return; }
                var crit = procs.Concat(svcs).Where(i => i.Level == "critico").ToList();
                if (crit.Count > 0 && !await Confirm(crit)) { Term("warn", "Boost annullato."); return; }
                Term("info", $"Avvio boost: {svcs.Count} servizi, {procs.Count} processi selezionati.");
                await Task.Run(() => Engine.Boost(procs, svcs, _prot, Term));
            }
        }
        finally { Refresh(); await RefreshLive(); MainBtn.IsEnabled = true; }
    }
}
