using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace HypeBoost;

public partial class MainWindow : Window
{
    private static readonly Brush CmdBrush = Freeze(new SolidColorBrush(Color.FromRgb(141, 165, 255)));
    private static readonly Brush OkBrush = Freeze(new SolidColorBrush(Color.FromRgb(74, 222, 128)));
    private static readonly Brush WarnBrush = Freeze(new SolidColorBrush(Color.FromRgb(251, 191, 36)));
    private static readonly Brush ErrBrush = Freeze(new SolidColorBrush(Color.FromRgb(248, 113, 113)));
    private static readonly Brush InfoBrush = Freeze(new SolidColorBrush(Color.FromRgb(148, 160, 184)));
    private static readonly Brush StatusActiveBg = Freeze(new SolidColorBrush(Color.FromRgb(0x1C, 0x23, 0x3B)));
    private static readonly Brush StatusIdleBg = Freeze(new SolidColorBrush(Color.FromRgb(0x14, 0x29, 0x20)));
    private static readonly Brush WarnSoftBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2B, 0x22, 0x14)));

    private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

    public ObservableCollection<Item> Custom { get; } = new();
    public ObservableCollection<Item> CustomSvc { get; } = new();
    public ObservableCollection<Item> LiveProcs { get; } = new();
    public ObservableCollection<Item> LiveSvcs { get; } = new();
    public ObservableCollection<string> Running { get; } = new();
    public ObservableCollection<DiscoveredGameInfo> DiscoveredGames { get; } = new();
    public ObservableCollection<string> MonitoredGames { get; } = new();
    public ObservableCollection<StutterIncidentReport> StutterIncidents { get; } = new();

    private readonly ICollectionView _procView;
    private readonly ICollectionView _svcView;
    private string _procPill = "all";
    private string _svcPill = "all";

    private Defaults _cfg = new();
    private HashSet<string> _prot = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Entry> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly Settings _set = Settings.Load();
    private readonly ProfileStore _store;
    private readonly GameBoostProService _gameBoostPro = new(Engine.AppDir);
    private readonly FrametimeMonitorService _frametime = new();
    private readonly StutterFlightRecorderService _stutter = new();
    private readonly BottleneckTelemetryService _bottleneck = new();
    private readonly Services.RyzenTunerBridgeReader _rtBridge = new();
    private readonly InGameAbBenchmarkService _abBench = new(Engine.AppDir);
    private readonly StartupTaskService _startupService = new();
    private readonly GlobalHotkeyService _hotkeys = new();
    private readonly TrayHelper _tray;
    private readonly GameWatcher _watcher;
    private Views.GamingOverlayWindow? _hudWindow;
    private readonly DispatcherTimer _save = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly DispatcherTimer _perfTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<Item, PropertyChangedEventHandler> _watchedHandlers = new();
    private bool _etwFpsEnabled;
    private List<GameConfigOptimizationPlan> _gameOptimizerPlans = new();
    private GameConfigOptimizationPlan? _currentCodPlan;
    private List<ShaderCacheFolderInfo> _shaderCaches = new();
    private DiscoveredGameInfo? _selectedHubGame;
    private bool _suppressHubEvents;
    private bool _suppressOptimizerSelection;
    private bool _suppressThemeEvents;
    private bool _suppressHomeToggleEvents;
    private int _logEventCount;
    private GpuHardwareInfo _cachedGpu = new();
    private GpuUpscalerAdvice _cachedGpuAdvice = new();
    private CpuTopologyInfo _cachedCpuTopo = new(4, 4, 0, 8, false);
    private uint _cachedMonitorHz;

    private bool _suppressProfileSwitch;
    private bool _suppressSave;
    private bool _suppressSettingsEvents;
    private bool _loadedSel;
    private bool _busy;
    private bool _allowClose;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;

        // Applica il tema accento salvato (default: Blu / Indaco Fluent)
        ApplySavedThemeAccent();
        CacheHardwareOverview();
        BtnOpenRyzenTuner.Visibility = Services.RyzenTunerBridgeReader.FindInstalledRyzenTunerExe() != null
            ? Visibility.Visible
            : Visibility.Collapsed;

        _procView = CollectionViewSource.GetDefaultView(LiveProcs);
        _procView.Filter = FilterProc;
        _svcView = CollectionViewSource.GetDefaultView(LiveSvcs);
        _svcView.Filter = FilterSvc;
        ApplyProcSort();
        ApplySvcSort();

        SourceInitialized += (_, _) =>
        {
            NativeHelper.ApplyDarkWindowFrame(this);
            _hotkeys.ToggleBoostPressed += (_, _) => Dispatcher.BeginInvoke(() => OnMain(null, null));
            _hotkeys.PurgeRamPressed += (_, _) => Dispatcher.BeginInvoke(() => OnPurgeRamNow(null, null));
            _hotkeys.ToggleHudPressed += (_, _) => Dispatcher.BeginInvoke(() => OnToggleHudButton(null, null));
            _hotkeys.Attach(this, _set.EnableGlobalHotkeys);
        };
        StateChanged += (_, _) => UpdateMaxButtonGlyph();
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;

        _save.Tick += (_, _) => { _save.Stop(); SaveNow(); };
        _statsTimer.Tick += (_, _) => OnStatsTick();
        _statsTimer.Start();
        _perfTimer.Tick += (_, _) => OnPerfTick();
        _perfTimer.Start();

        _stutter.IncidentCaptured += (_, inc) => Dispatcher.BeginInvoke(() =>
        {
            StutterIncidents.Insert(0, inc);
            while (StutterIncidents.Count > 40) StutterIncidents.RemoveAt(StutterIncidents.Count - 1);
            UpdateStutterUi();
        });
        StutterIncidentsControl.ItemsSource = StutterIncidents;

        Watch(Custom);
        Watch(CustomSvc);

        _tray = new TrayHelper();
        _tray.OpenRequested += () => Dispatcher.BeginInvoke(RestoreFromTray);
        _tray.ToggleBoostRequested += () => Dispatcher.BeginInvoke(() => OnMain(null, null));
        _tray.PurgeRamRequested += () => Dispatcher.BeginInvoke(() => OnPurgeRamNow(null, null));
        _tray.ExitRequested += () => Dispatcher.BeginInvoke(() => { _allowClose = true; Close(); });

        _watcher = new GameWatcher(() => _set.AutoBoostGames);
        _watcher.GameStarted += OnWatchedGameStarted;
        _watcher.GameExited += OnWatchedGameExited;
        _watcher.SetEnabled(_set.AutoBoostEnabled);

        Term("info", $"HypeBoost {Engine.CurrentVersion} · by Hypekagest (.NET 10 · Zero-WinRing0)");
        LoadConfigAndIndex(true);

        _store = Engine.LoadProfileStore();
        PopulateProfileCombo();
        LoadActiveProfileItems();

        PopulateSettingsControls();
        _bottleneck.SetEnabled(_set.EnableBottleneckTelemetry);
        RefreshMonitoredGamesList();
        LoadCachedDiscoveredGames();
        RefreshAudit();
        RefreshShaderCaches();
        PopulateHudControls();
        RefreshAbReport();
        RefreshBottleneckAudit();
        RefreshCodOptimizer();
        UpdateStutterUi();

        if (_set.Hud.Enabled)
            SetHudVisible(true);

        // Aggiorna silenziosamente il path del task di avvio se l'exe e' stato spostato
        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath))
            _startupService.RefreshTaskPathIfStale(exePath);

        Engine.CleanSnapshot(Term);
        Refresh();
        UpdateLiveStatsPanel();
        UpdateCount();
        RefreshHomeDashboard();

        if (App.IsStartupLaunch && _set.StartMinimizedOnStartup)
        {
            Loaded += (_, _) =>
            {
                Hide();
                _tray.ShowBalloon("HypeBoost", "Avviato in background nella System Tray.");
            };
        }

        Term("info", "Leggo processi e servizi attivi...");
        _ = StartupAsync();
    }

    // ---- TitleBar Chrome ----
    private void UpdateMaxButtonGlyph()
    {
        bool max = WindowState == WindowState.Maximized;
        MaxBtn.Content = max ? "\uE923" : "\uE922";
        MaxBtn.ToolTip = max ? "Ripristina" : "Ingrandisci";
        RootBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);
    }

    private void OnWinMinimize(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnWinMaximize(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnWinClose(object s, RoutedEventArgs e) => Close();

    // ---- Navigazione, Tema Live & Home Dashboard ----
    private void ApplySavedThemeAccent()
    {
        var pal = ThemeService.ApplyAccent(Application.Current?.Resources, _set.ThemeAccent);
        _suppressThemeEvents = true;
        try
        {
            if (ThemeDotIndigo != null) ThemeDotIndigo.IsChecked = pal.Id == "Indigo";
            if (ThemeDotCrimson != null) ThemeDotCrimson.IsChecked = pal.Id == "Crimson";
            if (ThemeDotEmerald != null) ThemeDotEmerald.IsChecked = pal.Id == "Emerald";
            if (ThemeDotAmber != null) ThemeDotAmber.IsChecked = pal.Id == "Amber";
        }
        finally { _suppressThemeEvents = false; }
    }

    private void OnThemeAccentChanged(object s, RoutedEventArgs e)
    {
        if (_suppressThemeEvents || s is not RadioButton rb || rb.Tag is not string accentId) return;
        var pal = ThemeService.ApplyAccent(Application.Current?.Resources, accentId);
        _set.ThemeAccent = pal.Id;
        _set.Save();
        Term("info", $"Tema accento aggiornato: {pal.DisplayName}.");
    }

    private void CacheHardwareOverview()
    {
        try
        {
            _cachedGpu = NativeHelper.DetectPrimaryGpu();
            _cachedGpuAdvice = NativeHelper.AnalyzeGpuUpscalerAdvice(_cachedGpu.Name, _cachedGpu.VramMB);
            _cachedCpuTopo = NativeHelper.GetCpuTopology();
            _cachedMonitorHz = BottleneckAuditService.GetPrimaryDisplayMode().RefreshHz;
        }
        catch { }
    }

    private void OnNavChanged(object s, RoutedEventArgs e)
    {
        if (ViewBoost == null || ViewHome == null || s is not RadioButton rb) return;
        string tag = rb.Tag as string ?? "5";
        ViewHome.Visibility = tag == "5" ? Visibility.Visible : Visibility.Collapsed;
        ViewBoost.Visibility = tag == "0" ? Visibility.Visible : Visibility.Collapsed;
        ViewOsAudit.Visibility = tag == "1" ? Visibility.Visible : Visibility.Collapsed;
        ViewGames.Visibility = tag == "2" ? Visibility.Visible : Visibility.Collapsed;
        ViewSettings.Visibility = tag == "3" ? Visibility.Visible : Visibility.Collapsed;
        ViewPerf.Visibility = tag == "4" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "5") RefreshHomeDashboard();
        if (tag == "1") { RefreshAudit(); RefreshShaderCaches(); }
        if (tag == "3") PopulateSettingsControls();
        if (tag == "4") { RefreshAbReport(); RefreshBottleneckAudit(); RefreshCodOptimizer(); UpdateStutterUi(); }
    }

    private void OnGoOsAudit(object s, RoutedEventArgs e) => NavOsAudit.IsChecked = true;
    private void OnGoPerf(object s, RoutedEventArgs e) => NavPerf.IsChecked = true;
    private void OnGoGames(object s, RoutedEventArgs e) => NavGames.IsChecked = true;
    private void OnGoSettings(object s, RoutedEventArgs e) => NavSettings.IsChecked = true;

    private async void OnScanGamesFromHome(object s, RoutedEventArgs e)
    {
        var btn = s as Button;
        string? origContent = btn?.Content?.ToString();
        if (btn != null) { btn.IsEnabled = false; btn.Content = "Scansione..."; }
        try
        {
            await ScanGamesInternalAsync();
            RefreshHomeDashboard();
        }
        finally
        {
            if (btn != null) { btn.Content = origContent ?? "Scansiona Giochi"; btn.IsEnabled = true; }
        }
    }

    private void OnHomeGameCardClick(object s, MouseButtonEventArgs e)
    {
        if ((s as FrameworkElement)?.DataContext is not DiscoveredGameInfo game) return;
        NavGames.IsChecked = true;
        DiscoveredGamesList.SelectedItem = game;
        _selectedHubGame = game;
        PopulateSelectedGameHub(game);
    }

    private void OnHomeQuickToggleChanged(object s, RoutedEventArgs e)
    {
        if (_suppressHomeToggleEvents) return;
        bool wantAuto = ChkHomeAutoBoost.IsChecked == true;
        bool wantHud = ChkHomeHud.IsChecked == true;
        bool wantTimer = ChkHomeTimer.IsChecked == true;

        _set.AutoBoostEnabled = wantAuto;
        _set.GameBoost.EnableTimerResolutionBoost = wantTimer;
        _set.Save();

        _watcher.SetEnabled(wantAuto);
        if (wantHud != _set.Hud.Enabled)
            SetHudVisible(wantHud);

        _suppressSettingsEvents = true;
        try
        {
            ChkAutoBoostView.IsChecked = wantAuto;
            ChkGbTimer.IsChecked = wantTimer;
        }
        finally { _suppressSettingsEvents = false; }

        Refresh();
    }

    private void RefreshHomeDashboard()
    {
        if (HomeOsScoreTxt == null) return;

        bool boosted = Engine.HasSnapshot || _gameBoostPro.IsEngaged;
        string profName = GetActiveProfile()?.Name ?? "Predefinito";
        string pbState = _set.GameBoost.EnableDynamicProBalance ? "ProBalance ON" : "ProBalance OFF";
        HomeHeroTitleTxt.Text = boosted
            ? (_watcher.ActiveGame != null ? $"Boost attivo — {_watcher.ActiveGame}" : "Boost attivo")
            : "Pronto per giocare";
        HomeHeroSubTxt.Text = boosted
            ? $"Profilo {profName} · {pbState} · Timer {GameBoostProService.QueryCurrentTimerResolutionMs():0.00} ms"
            : $"Profilo {profName} · {pbState} · {CustomSvc.Count(i => i.IsSelected)} servizi, {Custom.Count(i => i.IsSelected)} processi pronti";
        HomeHeroDot.Fill = boosted ? CmdBrush : OkBrush;

        _suppressHomeToggleEvents = true;
        try
        {
            ChkHomeAutoBoost.IsChecked = _set.AutoBoostEnabled;
            ChkHomeHud.IsChecked = _set.Hud.Enabled;
            ChkHomeTimer.IsChecked = _set.GameBoost.EnableTimerResolutionBoost;
        }
        finally { _suppressHomeToggleEvents = false; }

        // Bento 1: Salute OS Gaming
        var audit = _gameBoostPro.AuditOsGamingSettings();
        int totalOs = Math.Max(1, audit.Count);
        int optOs = audit.Count(a => a.IsOptimal);
        HomeOsScoreTxt.Text = $"{optOs} / {totalOs}";
        HomeOsProgress.Maximum = totalOs;
        HomeOsProgress.Value = optOs;
        bool allGood = optOs >= totalOs - 1;
        HomeOsPillTxt.Text = allGood ? "OK" : $"{totalOs - optOs} fix";
        HomeOsPillTxt.Foreground = allGood ? OkBrush : WarnBrush;
        HomeOsPillBg.Background = allGood ? StatusIdleBg : WarnSoftBgBrush;

        // Bento 2: GPU & Upscaler Advisor
        string shortGpu = _cachedGpu.Name.Replace("AMD Radeon ", "", StringComparison.OrdinalIgnoreCase)
                                         .Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase);
        HomeGpuNameTxt.Text = string.IsNullOrWhiteSpace(shortGpu) ? _cachedGpu.Name : shortGpu;
        HomeGpuArchTxt.Text = _cachedGpuAdvice.Architecture;
        HomeGpuUpscalerTxt.Text = $"{_cachedGpuAdvice.RecommendedUpscaler.Split('(')[0].Trim()} + {_cachedGpuAdvice.LowLatencyTech.Split('/')[0].Trim()}";
        string vramLabel = _cachedGpu.VramMB >= 1024 ? $"{_cachedGpu.VramMB / 1024.0:0.#} GB VRAM" : "VRAM N/D";
        HomeGpuSubTxt.Text = _cachedMonitorHz > 60 ? $"{vramLabel} · Cap {_cachedMonitorHz - 3} FPS ({_cachedMonitorHz} Hz)" : vramLabel;

        // Bento 3: Shader Cache Doctor
        long totalShaderBytes = _shaderCaches.Sum(c => c.SizeBytes);
        string sizeTxt = totalShaderBytes >= 1073741824L
            ? $"{totalShaderBytes / 1073741824.0:0.00} GB"
            : $"{totalShaderBytes / 1048576.0:0.0} MB";
        HomeShaderSizeTxt.Text = $"{sizeTxt} · {_shaderCaches.Count} cache";

        // Bento 4: Ultimo Benchmark A/B
        var ab = _abBench.GetCurrentReport();
        if (ab.HasSessionA && ab.HasSessionB)
        {
            string sign = ab.OnePctLowDeltaPct >= 0 ? "+" : "";
            HomeAbDeltaTxt.Text = $"{sign}{ab.OnePctLowDeltaPct:F1}%";
            HomeAbDeltaTxt.Foreground = ab.OnePctLowDeltaPct >= 0 ? OkBrush : ErrBrush;
            HomeAbMetricTxt.Text = "1% Low";
            HomeAbSubTxt.Text = ab.VerdictBadge;
        }
        else
        {
            HomeAbDeltaTxt.Text = "Pronto";
            HomeAbDeltaTxt.Foreground = CmdBrush;
            HomeAbMetricTxt.Text = "A/B";
            HomeAbSubTxt.Text = "Registra A e B per misurare gli 1% Low";
        }

        // Giochi rapidi Home
        var quickGames = DiscoveredGames
            .OrderByDescending(g => g.AlreadyMonitored)
            .ThenByDescending(g => g.Upscalers.Count > 0)
            .Take(3)
            .ToList();
        if (quickGames.Count > 0)
        {
            HomeGamesControl.ItemsSource = quickGames;
            HomeGamesControl.Visibility = Visibility.Visible;
            HomeGamesEmptyCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            HomeGamesControl.Visibility = Visibility.Collapsed;
            HomeGamesEmptyCard.Visibility = Visibility.Visible;
        }
    }

    private void OnToggleTerminalDrawer(object s, RoutedEventArgs e)
    {
        bool open = LogBox.Visibility != Visibility.Visible;
        LogBox.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        BtnToggleTerminal.Content = open ? "Nascondi" : "Espandi";
        UpdateTerminalHeader();
    }

    private void UpdateTerminalHeader()
    {
        if (TerminalHeaderTxt == null) return;
        string state = LogBox.Visibility == Visibility.Visible ? "Nascondi" : "Espandi";
        TerminalHeaderTxt.Text = $"Terminale · {_logEventCount} eventi · {state}";
    }

    private void LoadConfigAndIndex(bool logInfo)
    {
        try { _cfg = Engine.LoadConfig(); }
        catch (Exception ex)
        {
            _cfg = new Defaults();
            Term("err", $"Impossibile leggere config.json: {ex.Message}");
        }
        _prot = new HashSet<string>(_cfg.@protected.Select(Engine.Norm), StringComparer.OrdinalIgnoreCase);
        _known.Clear();
        foreach (var e in _cfg.services) _known.TryAdd("s:" + Engine.Norm(e.n), e);
        foreach (var e in _cfg.processes) _known.TryAdd("p:" + Engine.Norm(e.n), e);
        if (logInfo)
        {
            Term("info", $"Lista di confronto ({Engine.GetConfigSourceLabel()}): {_cfg.services.Count} servizi, {_cfg.processes.Count} processi, {_cfg.@protected.Count} protetti.");
        }
        ConfigSourceTxt.Text = $"Sorgente config.json: {Engine.GetConfigSourceLabel()} ({_cfg.services.Count} servizi, {_cfg.processes.Count} processi).";
    }

    private async Task StartupAsync()
    {
        await RefreshLive();
        if (!_loadedSel && !Engine.HasSnapshot && _set.AutoSelect)
        {
            int n = SelectRec(false, true) + SelectRec(true, true);
            if (n > 0) Term("info", $"Preselezionati {n} elementi consigliati (sicuri da chiudere). Controlla le liste e premi Avvia boost.");
        }
        UpdateCount();
    }

    // ---- Profili ----
    private void PopulateProfileCombo()
    {
        _suppressProfileSwitch = true;
        try
        {
            ProfileCombo.Items.Clear();
            foreach (var p in _store.Profiles) ProfileCombo.Items.Add(p.Name);
            ProfileCombo.SelectedItem = _store.ActiveProfile;
            if (ProfileCombo.SelectedIndex < 0 && ProfileCombo.Items.Count > 0)
                ProfileCombo.SelectedIndex = 0;
        }
        finally { _suppressProfileSwitch = false; }
    }

    private Profile? GetActiveProfile() =>
        _store.Profiles.FirstOrDefault(x => string.Equals(x.Name, _store.ActiveProfile, StringComparison.OrdinalIgnoreCase))
        ?? _store.Profiles.FirstOrDefault();

    private void LoadActiveProfileItems()
    {
        var profile = GetActiveProfile();
        _suppressSave = true;
        try
        {
            Custom.Clear();
            CustomSvc.Clear();
            if (profile?.Items != null && profile.Items.Count > 0)
            {
                foreach (var i in profile.Items)
                {
                    var item = new Item
                    {
                        Name = i.Name,
                        Display = i.Display,
                        Level = string.IsNullOrWhiteSpace(i.Level) ? "custom" : i.Level,
                        Group = i.Group ?? "",
                        IsService = i.IsService,
                        IsSelected = i.IsSelected,
                        ActionMode = i.IsService ? ProcessActionMode.Close : i.ActionMode
                    };
                    if (_known.TryGetValue((i.IsService ? "s:" : "p:") + Engine.Norm(i.Name), out var known) && !string.IsNullOrWhiteSpace(known.d))
                        item.Description = known.d;
                    (i.IsService ? CustomSvc : Custom).Add(item);
                }
                _loadedSel = true;
                Term("info", $"Profilo '{profile.Name}' caricato: {CustomSvc.Count} servizi, {Custom.Count} processi.");
            }
            else
            {
                _loadedSel = false;
            }
            SyncAllLiveAddedFlags();
        }
        finally { _suppressSave = false; }
        UpdateCount();
    }

    private void SaveNow()
    {
        if (_suppressSave) return;
        var profile = GetActiveProfile();
        if (profile == null) return;
        profile.Items = Custom.Concat(CustomSvc).Select(i => new SelItem
        {
            Name = i.Name,
            Display = i.Display,
            Level = i.Level,
            Group = i.Group,
            IsService = i.IsService,
            IsSelected = i.IsSelected,
            ActionMode = i.ActionMode
        }).ToList();
        Engine.SaveProfileStore(_store);
    }

    private void QueueSave()
    {
        if (_suppressSave) return;
        _save.Stop();
        _save.Start();
    }

    private void OnProfileChanged(object s, SelectionChangedEventArgs e)
    {
        if (_suppressProfileSwitch || ProfileCombo.SelectedItem == null) return;
        SaveNow();
        _store.ActiveProfile = ProfileCombo.SelectedItem.ToString() ?? "Predefinito";
        LoadActiveProfileItems();
        Engine.SaveProfileStore(_store);
    }

    private void OnNewProfile(object s, RoutedEventArgs e)
    {
        var nameBox = new TextBox { Text = "Nuovo profilo", Margin = new Thickness(0, 0, 0, 12) };
        var presetCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 16) };
        presetCombo.Items.Add("Vuoto (usa consigliati attivi se abilitato)");
        presetCombo.Items.Add("Preset: Competitivo (massime prestazioni)");
        presetCombo.Items.Add("Preset: Gaming + Streaming (limita OBS/Discord/Spotify)");
        presetCombo.Items.Add("Preset: Leggero (solo consigliati sicuri)");
        presetCombo.SelectedIndex = 0;

        var panel = new StackPanel { Margin = new Thickness(22), Width = 360 };
        panel.Children.Add(new TextBlock { Text = "Crea nuovo profilo", FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"), FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        panel.Children.Add(new TextBlock { Text = "Nome profilo", FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(nameBox);
        panel.Children.Add(new TextBlock { Text = "Base iniziale", FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 0, 0, 4) });
        panel.Children.Add(presetCombo);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "Crea", Style = (Style)FindResource("AccentBtn"), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Annulla" };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        panel.Children.Add(btns);

        var dlg = CreateDialog("Nuovo profilo", panel);
        bool accepted = false;
        ok.Click += (_, _) => { accepted = true; dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        dlg.ShowDialog();
        if (!accepted) return;

        string name = (nameBox.Text ?? "").Trim();
        if (name.Length == 0) return;
        if (_store.Profiles.Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "Esiste gia' un profilo con questo nome.", "Profilo duplicato", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SaveNow();
        var prof = new Profile { Name = name };
        int idx = presetCombo.SelectedIndex;
        if (idx == 1) prof.Items = Engine.BuildPresetItems("Competitivo", _cfg, _prot);
        else if (idx == 2) prof.Items = Engine.BuildPresetItems("Gaming + Streaming", _cfg, _prot);
        else if (idx == 3) prof.Items = Engine.BuildPresetItems("Leggero", _cfg, _prot);

        _store.Profiles.Add(prof);
        _store.ActiveProfile = prof.Name;
        PopulateProfileCombo();
        LoadActiveProfileItems();
        if (idx == 0 && _set.AutoSelect) { SelectRec(false, true); SelectRec(true, true); }
        SaveNow();
        Term("info", $"Creato profilo '{prof.Name}' ({prof.Items.Count} elementi).");
    }

    private void OnRenameProfile(object s, RoutedEventArgs e)
    {
        var prof = GetActiveProfile();
        if (prof == null) return;
        var nameBox = new TextBox { Text = prof.Name, Margin = new Thickness(0, 0, 0, 16) };
        var panel = new StackPanel { Margin = new Thickness(22), Width = 320 };
        panel.Children.Add(new TextBlock { Text = "Rinomina profilo", FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"), FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        panel.Children.Add(nameBox);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = "Salva", Style = (Style)FindResource("AccentBtn"), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Annulla" };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        panel.Children.Add(btns);

        var dlg = CreateDialog("Rinomina profilo", panel);
        bool accepted = false;
        ok.Click += (_, _) => { accepted = true; dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        dlg.ShowDialog();
        if (!accepted) return;

        string newName = (nameBox.Text ?? "").Trim();
        if (newName.Length == 0 || string.Equals(newName, prof.Name, StringComparison.Ordinal)) return;
        if (_store.Profiles.Any(p => !ReferenceEquals(p, prof) && string.Equals(p.Name, newName, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "Esiste gia' un profilo con questo nome.", "Profilo duplicato", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        prof.Name = newName;
        _store.ActiveProfile = newName;
        PopulateProfileCombo();
        SaveNow();
        Term("info", $"Profilo rinominato in '{newName}'.");
    }

    private void OnDeleteProfile(object s, RoutedEventArgs e)
    {
        if (_store.Profiles.Count <= 1)
        {
            MessageBox.Show(this, "Deve rimanere almeno un profilo.", "Impossibile eliminare", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var prof = GetActiveProfile();
        if (prof == null) return;
        if (MessageBox.Show(this, $"Eliminare il profilo '{prof.Name}'?", "Conferma eliminazione", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _store.Profiles.Remove(prof);
        _store.ActiveProfile = _store.Profiles[0].Name;
        PopulateProfileCombo();
        LoadActiveProfileItems();
        Engine.SaveProfileStore(_store);
        Term("info", $"Profilo '{prof.Name}' eliminato.");
    }

    // ---- Osservazione collezioni senza leak ----
    private void Watch(ObservableCollection<Item> c)
    {
        c.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                var toRemove = _watchedHandlers.Keys.Where(k => !Custom.Contains(k) && !CustomSvc.Contains(k)).ToList();
                foreach (var k in toRemove)
                {
                    k.PropertyChanged -= _watchedHandlers[k];
                    _watchedHandlers.Remove(k);
                }
            }
            if (e.OldItems != null)
            {
                foreach (Item oldItem in e.OldItems)
                {
                    if (_watchedHandlers.TryGetValue(oldItem, out var handler))
                    {
                        oldItem.PropertyChanged -= handler;
                        _watchedHandlers.Remove(oldItem);
                    }
                }
            }
            if (e.NewItems != null)
            {
                foreach (Item newItem in e.NewItems)
                {
                    var item = newItem;
                    PropertyChangedEventHandler handler = (_, a) =>
                    {
                        if (a.PropertyName is nameof(Item.IsSelected) or nameof(Item.ActionMode))
                        {
                            SetLive(item, item.IsSelected, item.ActionMode);
                            UpdateCount();
                            QueueSave();
                        }
                    };
                    _watchedHandlers[item] = handler;
                    item.PropertyChanged += handler;
                }
            }
            UpdateCount();
            QueueSave();
        };
    }

    private void SetLive(Item i, bool on, ProcessActionMode mode)
    {
        foreach (var l in (i.IsService ? LiveSvcs : LiveProcs).Where(x => Engine.Norm(x.Name) == Engine.Norm(i.Name)))
        {
            l.ActionMode = mode;
            l.IsAdded = on;
        }
    }

    private void SyncAllLiveAddedFlags()
    {
        foreach (var p in LiveProcs)
        {
            var match = Custom.FirstOrDefault(x => x.IsSelected && Engine.Norm(x.Name) == Engine.Norm(p.Name));
            p.ActionMode = match?.ActionMode ?? ProcessActionMode.Close;
            p.IsAdded = match != null;
        }
        foreach (var sv in LiveSvcs)
            sv.IsAdded = CustomSvc.Any(x => x.IsSelected && Engine.Norm(x.Name) == Engine.Norm(sv.Name));
        _procView.Refresh();
        _svcView.Refresh();
    }

    private void UpdateCount()
    {
        int svcCount = CustomSvc.Count(i => i.IsSelected);
        int closeCount = Custom.Count(i => i.IsSelected && i.ActionMode == ProcessActionMode.Close);
        int restrainCount = Custom.Count(i => i.IsSelected && i.ActionMode == ProcessActionMode.Restrain);

        var closeNorms = new HashSet<string>(
            Custom.Where(i => i.IsSelected && i.ActionMode == ProcessActionMode.Close).Select(i => Engine.Norm(i.Name)),
            StringComparer.OrdinalIgnoreCase);
        long estBytes = 0;
        foreach (var lp in LiveProcs)
            if (!lp.Locked && closeNorms.Contains(Engine.Norm(lp.Name))) estBytes += lp.Mem;

        long estMb = estBytes / 1048576L;
        string baseTxt = $"{svcCount} servizi · {closeCount} chiudi · {restrainCount} limita";
        CountTxt.Text = estMb > 0 ? $"{baseTxt} · ~{estMb} MB stimati" : baseTxt;
    }

    private void Refresh()
    {
        bool boosted = Engine.HasSnapshot || _gameBoostPro.IsEngaged;
        bool noRestore = !_set.RestoreServices && !_set.RestoreProcesses;
        string ctaLabel = boosted ? (noRestore && !Engine.HasSnapshot ? "Termina boost" : (noRestore ? "Termina boost" : "Ripristina")) : "Avvia Boost";
        MainTxt.Text = ctaLabel;
        if (HomeMainTxt != null) HomeMainTxt.Text = ctaLabel;

        var (sv, pr) = Engine.SnapshotCounts();
        Status.Text = boosted
            ? $"Boost attivo ({sv} servizi fermati, {pr} processi chiusi)"
            : "Sistema in Standby";
        if (BoostHeroDot != null) BoostHeroDot.Fill = boosted ? CmdBrush : OkBrush;

        TopStatusTxt.Text = boosted ? "BOOST ATTIVO" : "STANDBY";
        TopStatusTxt.Foreground = boosted ? CmdBrush : OkBrush;
        TopStatusPill.Background = boosted ? StatusActiveBg : StatusIdleBg;
        RyzenTunerPill.Visibility = NativeHelper.IsRyzenTunerRunning() ? Visibility.Visible : Visibility.Collapsed;

        if (_set.AutoBoostEnabled && _set.AutoBoostGames.Count > 0)
        {
            AutoBadge.Visibility = Visibility.Visible;
            AutoBadge.Text = _watcher.ActiveGame != null
                ? $"· Auto-Boost attivo ({_watcher.ActiveGame})"
                : $"· Auto-Boost pronto ({_set.AutoBoostGames.Count} giochi)";
        }
        else
        {
            AutoBadge.Visibility = Visibility.Collapsed;
        }
        _tray.UpdateStatus(boosted, _set.AutoBoostEnabled);
        RefreshHomeDashboard();
    }

    private void OnStatsTick()
    {
        if (_gameBoostPro.IsEngaged)
        {
            var restrainTargets = new HashSet<string>(
                Custom.Where(i => i.IsSelected && i.ActionMode == ProcessActionMode.Restrain).Select(i => Engine.Norm(i.Name)),
                StringComparer.OrdinalIgnoreCase);
            _gameBoostPro.TickWhileEngaged(_watcher.ActiveGame, _set.GameBoost, restrainTargets, _prot);
        }
        UpdateLiveStatsPanel();
    }

    private void UpdateLiveStatsPanel()
    {
        var snap = _gameBoostPro.GetSnapshot();
        SideTimerTxt.Text = $"{snap.CurrentTimerResolutionMs:0.00} ms";
        SideRamTxt.Text = snap.AvailableRamMB >= 1024 ? $"{snap.AvailableRamMB / 1024.0:0.0} GB" : $"{snap.AvailableRamMB} MB";
        SideRestrainTxt.Text = $"{snap.RestrainedProcessCount} app";

        AuditTimerTxt.Text = $"{snap.CurrentTimerResolutionMs:0.00} ms";
        AuditRamTxt.Text = $"{snap.AvailableRamMB} / {snap.TotalRamMB} MB";
        AuditPurgeTxt.Text = snap.LastPurgeSummary;
        AuditRestrainTxt.Text = snap.ProBalanceRestrainedCount > 0
            ? $"{snap.RestrainedProcessCount} (+{snap.ProBalanceRestrainedCount} PB)"
            : snap.RestrainedProcessCount.ToString();
        AuditRestrainSubTxt.Text = snap.RestrainedProcessSummary;
        AuditCpuTxt.Text = NativeHelper.IsDualCcdX3dCpu() ? "Dual-CCD X3D" : "Standard";
        AuditRtTxt.Text = snap.RyzenTunerDetected ? "RyzenTuner: attivo (cooperativo)" : "RyzenTuner: non rilevato";
        RyzenTunerPill.Visibility = snap.RyzenTunerDetected ? Visibility.Visible : Visibility.Collapsed;

        if (StatusBarHwTxt != null)
        {
            string ramGb = snap.TotalRamMB >= 1024
                ? $"{snap.AvailableRamMB / 1024.0:0.1}/{snap.TotalRamMB / 1024.0:0} GB"
                : $"{snap.AvailableRamMB}/{snap.TotalRamMB} MB";
            StatusBarHwTxt.Text = $"{_cachedGpu.Name} ({_cachedGpuAdvice.Architecture}) · {_cachedCpuTopo.PerformanceCores}P/{_cachedCpuTopo.LogicalProcessors}T · Timer {snap.CurrentTimerResolutionMs:0.00} ms · RAM {ramGb}";
        }
    }

    // ---- Terminale ----
    private void Term(string kind, string text)
    {
        Dispatcher.BeginInvoke(() =>
        {
            Brush col = kind switch
            {
                "cmd" => CmdBrush,
                "ok" => OkBrush,
                "warn" => WarnBrush,
                "err" => ErrBrush,
                _ => InfoBrush
            };
            var run = new Run($"[{DateTime.Now:HH:mm:ss}] {text}") { Foreground = col };
            LogBox.Document.Blocks.Add(new Paragraph(run) { Margin = new Thickness(0) });
            if (LogBox.Document.Blocks.Count > 600) LogBox.Document.Blocks.Remove(LogBox.Document.Blocks.FirstBlock);
            LogBox.ScrollToEnd();
            _logEventCount++;
            UpdateTerminalHeader();
        });
    }

    private string ExtractLogText() => new TextRange(LogBox.Document.ContentStart, LogBox.Document.ContentEnd).Text;

    private void OnCopyLog(object s, RoutedEventArgs e)
    {
        try { Clipboard.SetText(ExtractLogText()); Term("info", "Log copiato negli appunti."); } catch { }
    }

    private void OnExportLog(object s, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Esporta log terminale",
            Filter = "File di testo (*.txt)|*.txt|Log (*.log)|*.log",
            FileName = $"hypeboost-{DateTime.Now:yyyyMMdd-HHmmss}.txt"
        };
        if (dlg.ShowDialog(this) == true)
        {
            File.WriteAllText(dlg.FileName, ExtractLogText(), Encoding.UTF8);
            Term("info", $"Log esportato in {dlg.FileName}");
        }
    }

    private void OnClearLog(object s, RoutedEventArgs e)
    {
        LogBox.Document.Blocks.Clear();
        _logEventCount = 0;
        UpdateTerminalHeader();
    }

    // ---- Liste live + Ricerca/Filtri/Ordinamento ----
    private async Task RefreshLive()
    {
        var prot = _prot;
        var (procs, svcs) = await Task.Run(() => (Engine.LivePrograms(prot), Engine.LiveServices(prot)));
        Classify(procs, false);
        Classify(svcs, true);
        LiveProcs.Clear();
        foreach (var p in procs) LiveProcs.Add(p);
        LiveSvcs.Clear();
        foreach (var sv in svcs) LiveSvcs.Add(sv);
        _procView.Refresh();
        _svcView.Refresh();
        UpdateCount();
        Term("info", $"Trovati {procs.Count} processi e {svcs.Count} servizi attivi.");
    }

    private void Classify(List<Item> items, bool svc)
    {
        var sel = svc ? CustomSvc : Custom;
        foreach (var i in items)
        {
            if (_known.TryGetValue((svc ? "s:" : "p:") + Engine.Norm(i.Name), out var k))
            {
                i.Level = k.c;
                i.Group = k.g;
                if (!string.IsNullOrWhiteSpace(k.d)) i.Description = k.d;
            }
            var match = sel.FirstOrDefault(x => x.IsSelected && Engine.Norm(x.Name) == Engine.Norm(i.Name));
            i.IsAdded = match != null;
            if (!svc && match != null) i.ActionMode = match.ActionMode;
        }
    }

    private static bool FilterCommon(object obj, string query, string pill)
    {
        if (obj is not Item item) return false;
        if (pill == "selected") { if (!item.IsAdded) return false; }
        else if (pill != "all") { if (!string.Equals(item.Level, pill, StringComparison.OrdinalIgnoreCase)) return false; }

        if (string.IsNullOrWhiteSpace(query)) return true;
        string q = query.Trim();
        return item.Display.Contains(q, StringComparison.OrdinalIgnoreCase)
            || item.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || item.Group.Contains(q, StringComparison.OrdinalIgnoreCase)
            || item.Description.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private bool FilterProc(object obj) => FilterCommon(obj, ProcSearchBox?.Text ?? "", _procPill);
    private bool FilterSvc(object obj) => FilterCommon(obj, SvcSearchBox?.Text ?? "", _svcPill);

    private void OnProcFilterChanged(object s, TextChangedEventArgs e) => _procView.Refresh();
    private void OnSvcFilterChanged(object s, TextChangedEventArgs e) => _svcView.Refresh();

    private void OnProcPillChanged(object s, RoutedEventArgs e)
    {
        if (s is RadioButton rb) { _procPill = (rb.Tag as string) ?? "all"; _procView?.Refresh(); }
    }

    private void OnSvcPillChanged(object s, RoutedEventArgs e)
    {
        if (s is RadioButton rb) { _svcPill = (rb.Tag as string) ?? "all"; _svcView?.Refresh(); }
    }

    private void ApplyProcSort()
    {
        if (_procView == null || ProcSortBox == null) return;
        _procView.SortDescriptions.Clear();
        _procView.SortDescriptions.Add(new SortDescription("Locked", ListSortDirection.Ascending));
        switch (ProcSortBox.SelectedIndex)
        {
            case 1:
                _procView.SortDescriptions.Add(new SortDescription("CpuPercent", ListSortDirection.Descending));
                _procView.SortDescriptions.Add(new SortDescription("Mem", ListSortDirection.Descending));
                break;
            case 2:
                _procView.SortDescriptions.Add(new SortDescription("Display", ListSortDirection.Ascending));
                break;
            case 3:
                _procView.SortDescriptions.Add(new SortDescription("Order", ListSortDirection.Ascending));
                _procView.SortDescriptions.Add(new SortDescription("Mem", ListSortDirection.Descending));
                break;
            default:
                _procView.SortDescriptions.Add(new SortDescription("Mem", ListSortDirection.Descending));
                break;
        }
    }

    private void ApplySvcSort()
    {
        if (_svcView == null || SvcSortBox == null) return;
        _svcView.SortDescriptions.Clear();
        _svcView.SortDescriptions.Add(new SortDescription("Locked", ListSortDirection.Ascending));
        if (SvcSortBox.SelectedIndex == 1)
            _svcView.SortDescriptions.Add(new SortDescription("Order", ListSortDirection.Ascending));
        _svcView.SortDescriptions.Add(new SortDescription("Display", ListSortDirection.Ascending));
    }

    private void OnProcSortChanged(object s, SelectionChangedEventArgs e) => ApplyProcSort();
    private void OnSvcSortChanged(object s, SelectionChangedEventArgs e) => ApplySvcSort();
    private async void OnRefresh(object s, RoutedEventArgs e) => await RefreshLive();

    private void Toggle(Item src, bool quiet = false)
    {
        if (src.Locked) return;
        var cus = src.IsService ? CustomSvc : Custom;
        var existing = cus.FirstOrDefault(i => Engine.Norm(i.Name) == Engine.Norm(src.Name));
        if (src.IsAdded)
        {
            if (existing != null) cus.Remove(existing);
            src.IsAdded = false;
            if (!quiet) Term("info", $"Tolto dalla selezione: {src.Name}");
        }
        else
        {
            if (existing != null) existing.IsSelected = true;
            else
            {
                cus.Add(new Item
                {
                    Name = src.Name,
                    Display = src.IsService ? src.Display : src.Name,
                    Level = src.Level == "altro" ? "custom" : src.Level,
                    Group = src.Group,
                    Description = src.Description,
                    IsService = src.IsService,
                    IsSelected = true,
                    ActionMode = src.IsService ? ProcessActionMode.Close : src.ActionMode
                });
            }
            src.IsAdded = true;
            if (!quiet) Term("info", $"Aggiunto alla selezione: {src.Name}");
        }
        if (_procPill == "selected" && !src.IsService) _procView.Refresh();
        if (_svcPill == "selected" && src.IsService) _svcView.Refresh();
    }

    private void OnAddLive(object s, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((s as FrameworkElement)?.DataContext is Item i) Toggle(i);
    }

    private void OnRowClick(object s, MouseButtonEventArgs e)
    {
        if ((s as FrameworkElement)?.DataContext is Item i) Toggle(i);
    }

    private void OnToggleActionMode(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.DataContext is not Item i || i.IsService) return;
        i.ActionMode = i.ActionMode == ProcessActionMode.Close ? ProcessActionMode.Restrain : ProcessActionMode.Close;
        Term("info", $"{i.Name}: azione impostata su '{i.ActionModeLabel}'.");
    }

    private int SelectRec(bool svc, bool quiet)
    {
        var todo = (svc ? LiveSvcs : LiveProcs).Where(i => !i.Locked && i.Level == "consigliato" && !i.IsAdded).ToList();
        foreach (var i in todo) Toggle(i, true);
        if (!quiet) Term("info", todo.Count > 0 ? $"Selezionati {todo.Count} elementi consigliati." : "Nessun elemento consigliato da aggiungere.");
        return todo.Count;
    }

    private void OnSelectRec(object s, RoutedEventArgs e) => SelectRec(((s as FrameworkElement)?.Tag as string) == "s", false);

    private void OnRemove(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.DataContext is not Item i) return;
        if (!(Custom.Remove(i) || CustomSvc.Remove(i))) return;
        SetLive(i, false, ProcessActionMode.Close);
        Term("info", $"Eliminato dalla lista: {i.Name}");
    }

    private void OnUnselectAll(object s, RoutedEventArgs e)
    {
        foreach (var i in Custom) i.IsSelected = false;
        foreach (var i in CustomSvc) i.IsSelected = false;
        SyncAllLiveAddedFlags();
        UpdateCount();
        Term("info", "Tutti gli elementi nel profilo sono stati deselezionati.");
    }

    private void OnClearAdded(object s, RoutedEventArgs e)
    {
        if (Custom.Count + CustomSvc.Count == 0) return;
        if (MessageBox.Show(this, "Svuotare la lista degli elementi del profilo attivo?", "Conferma", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        Custom.Clear();
        CustomSvc.Clear();
        SyncAllLiveAddedFlags();
        UpdateCount();
        Term("info", "Lista del profilo svuotata.");
    }

    private void OnDropDown(object s, EventArgs e)
    {
        Running.Clear();
        Process[] procs = Process.GetProcesses();
        try
        {
            var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in procs)
            {
                try { if (!string.IsNullOrWhiteSpace(p.ProcessName)) names.Add(p.ProcessName); } catch { }
            }
            foreach (var n in names) Running.Add(n);
        }
        finally
        {
            foreach (var p in procs) { try { p.Dispose(); } catch { } }
        }
    }

    private void OnAddCustom(object s, RoutedEventArgs e)
    {
        var name = (CustomBox.Text ?? "").Trim();
        if (name.Length == 0) return;
        if (_prot.Contains(Engine.Norm(name))) { Term("warn", $"{name} e' un processo protetto e non puo' essere chiuso."); return; }
        var live = LiveProcs.FirstOrDefault(i => Engine.Norm(i.Name) == Engine.Norm(name));
        if (live != null) { if (!live.IsAdded) Toggle(live); }
        else if (!Custom.Any(i => Engine.Norm(i.Name) == Engine.Norm(name)))
        {
            Custom.Add(new Item { Name = name, Display = name, Level = "custom", IsSelected = true });
            Term("info", $"Aggiunto alla selezione: {name}");
        }
        CustomBox.Text = "";
    }

    // ---- Game-Boost Pro & OS Gaming Audit ----
    private void RefreshAudit()
    {
        AuditItemsControl.ItemsSource = _gameBoostPro.AuditOsGamingSettings();
        UpdateLiveStatsPanel();
        RefreshHomeDashboard();
    }

    private void OnRefreshAudit(object s, RoutedEventArgs e)
    {
        RefreshAudit();
        Term("info", "Audit impostazioni Gaming Windows aggiornato.");
    }

    private void OnApplyAuditFix(object s, RoutedEventArgs e)
    {
        string action = (s as FrameworkElement)?.Tag as string ?? "";
        if (string.IsNullOrEmpty(action)) return;
        var (ok, msg) = _gameBoostPro.ApplyAuditAction(action);
        Term(ok ? "ok" : "warn", msg);
        AuditFeedbackTxt.Text = msg;
        AuditFeedbackTxt.Foreground = ok ? OkBrush : WarnBrush;
        AuditFeedbackTxt.Visibility = Visibility.Visible;
        RefreshAudit();
        if (!ok)
            MessageBox.Show(this, msg, "Audit Gaming Windows", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnPurgeRamNow(object? s, RoutedEventArgs? e)
    {
        var (ok, _, msg) = _gameBoostPro.PurgeStandbyMemoryNow();
        Term(ok ? "ok" : "warn", msg);
        UpdateLiveStatsPanel();
    }

    private void OnGbOptionChanged(object s, RoutedEventArgs e)
    {
        if (_suppressSettingsEvents) return;
        _set.GameBoost.Enabled = ChkGbEnabled.IsChecked == true;
        _set.GameBoost.EnableTimerResolutionBoost = ChkGbTimer.IsChecked == true;
        _set.GameBoost.EnableStandbyRamPurge = ChkGbPurge.IsChecked == true;
        _set.GameBoost.EnableBackgroundRestraint = ChkGbRestrain.IsChecked == true;
        _set.GameBoost.ExcludeStreamingApps = ChkGbExclStream.IsChecked == true;
        _set.GameBoost.EnableDynamicProBalance = ChkGbProBalance.IsChecked == true;
        _set.Save();
    }

    // ---- Shader Cache Doctor ----
    private void RefreshShaderCaches()
    {
        _shaderCaches = ShaderCacheService.ScanShaderCaches();
        ShaderCachesControl.ItemsSource = _shaderCaches;
        long totalBytes = _shaderCaches.Sum(c => c.SizeBytes);
        int totalFiles = _shaderCaches.Sum(c => c.FileCount);
        ShaderCacheHeaderTxt.Text = _shaderCaches.Count > 0
            ? $"Rilevate {_shaderCaches.Count} cache shader ({totalBytes / 1048576.0:F1} MB · {totalFiles} file). Puliscile dopo un aggiornamento driver GPU per eliminare stutter DX12/UE5."
            : "Nessuna cache shader locale trovata (AMD / NVIDIA / DirectX).";
        RefreshHomeDashboard();
    }

    private void OnRefreshShaderCaches(object s, RoutedEventArgs e)
    {
        RefreshShaderCaches();
        Term("info", "Scansione Shader Cache Doctor aggiornata.");
    }

    private void OnCleanSingleShaderCache(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.Tag is not string folder) return;
        var (ok, _, _, _, msg) = ShaderCacheService.CleanCacheFolder(folder);
        Term(ok ? "ok" : "warn", msg);
        RefreshShaderCaches();
    }

    private void OnCleanAllShaderCaches(object s, RoutedEventArgs e)
    {
        if (_shaderCaches.Count == 0) { RefreshShaderCaches(); return; }
        var (_, _, _, msg) = ShaderCacheService.CleanAllCaches(_shaderCaches);
        Term("ok", msg);
        RefreshShaderCaches();
    }

    private void OnGbThresholdChanged(object s, RoutedEventArgs e)
    {
        if (_suppressSettingsEvents) return;
        if (int.TryParse(TxtGbThreshold.Text.Trim(), out int val))
        {
            _set.GameBoost.StandbyPurgeThresholdMB = Math.Clamp(val, 512, 16384);
            TxtGbThreshold.Text = _set.GameBoost.StandbyPurgeThresholdMB.ToString();
            _set.Save();
        }
        else
        {
            TxtGbThreshold.Text = _set.GameBoost.StandbyPurgeThresholdMB.ToString();
        }
    }

    // ---- Giochi & Discovery Multi-Store ----
    private void RefreshMonitoredGamesList()
    {
        MonitoredGames.Clear();
        foreach (var g in _set.AutoBoostGames.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            MonitoredGames.Add(g);
    }

    private async void OnScanGames(object s, RoutedEventArgs e)
    {
        var btn = s as Button;
        if (btn != null) { btn.IsEnabled = false; btn.Content = "Scansione..."; }
        try
        {
            await ScanGamesInternalAsync();
        }
        finally
        {
            if (btn != null) { btn.Content = "Scansiona Librerie"; btn.IsEnabled = true; }
        }
    }

    private async void OnAddCustomGameFolder(object s, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Seleziona una cartella contenente giochi (es. D:\\Games, E:\\COD, G:\\MieiGiochi)"
        };
        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;

        string folder = dlg.FolderName.Trim();
        if (!_set.CustomGameFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            _set.CustomGameFolders.Add(folder);
            _set.Save();
            Term("ok", $"Cartella giochi personalizzata aggiunta: {folder}");
        }
        await ScanGamesInternalAsync();
    }

    private async Task ScanGamesInternalAsync()
    {
        var customFolders = _set.CustomGameFolders.ToList();
        var found = await Task.Run(() => GameDiscoveryService.ScanInstalledGames(_set.AutoBoostGames, customFolders));
        foreach (var g in found)
        {
            if (_set.PerGameProfiles.TryGetValue(Engine.Norm(g.ProcessName), out var gp))
                g.AffinityMode = gp.AffinityMode;
        }
        DiscoveredGames.Clear();
        foreach (var g in found) DiscoveredGames.Add(g);
        GameDiscoveryService.SaveDiscoveredCache(found);
        DiscoveredHeaderTxt.Text = $"Giochi trovati sul PC ({found.Count})";
        if (DiscoveredGames.Count > 0 && _selectedHubGame == null)
        {
            DiscoveredGamesList.SelectedIndex = 0;
        }
        RefreshHomeDashboard();
        Term("info", $"Scansione multi-disco completata: {found.Count} giochi rilevati e salvati in memoria.");
    }

    private void LoadCachedDiscoveredGames()
    {
        var cached = GameDiscoveryService.LoadDiscoveredCache(_set.AutoBoostGames, _set.PerGameProfiles);
        if (cached.Count == 0) return;

        DiscoveredGames.Clear();
        foreach (var g in cached) DiscoveredGames.Add(g);
        DiscoveredHeaderTxt.Text = $"Giochi trovati sul PC ({cached.Count})";
        if (DiscoveredGames.Count > 0)
        {
            DiscoveredGamesList.SelectedIndex = 0;
            _selectedHubGame = DiscoveredGames[0];
            PopulateSelectedGameHub(_selectedHubGame);
        }
    }

    private void OnToggleDiscoveredGame(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.DataContext is not DiscoveredGameInfo game) return;
        string norm = Engine.Norm(game.ProcessName);
        if (game.AlreadyMonitored)
        {
            _set.AutoBoostGames.RemoveAll(x => Engine.Norm(x) == norm);
            game.AlreadyMonitored = false;
            Term("info", $"Rimosso dal monitoraggio Auto-Boost: {game.DisplayName}");
        }
        else
        {
            if (!_set.AutoBoostGames.Any(x => Engine.Norm(x) == norm))
                _set.AutoBoostGames.Add(norm);
            game.AlreadyMonitored = true;
            Term("ok", $"Aggiunto al monitoraggio Auto-Boost: {game.DisplayName} ({norm})");
        }
        _set.Save();
        RefreshMonitoredGamesList();
        var items = DiscoveredGames.ToList();
        DiscoveredGames.Clear();
        foreach (var item in items) DiscoveredGames.Add(item);
        Refresh();
    }

    private void OnToggleGameFso(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.DataContext is not DiscoveredGameInfo game || !game.HasExecutablePath) return;
        ToggleGameFsoInternal(game);
    }

    private void ToggleGameFsoInternal(DiscoveredGameInfo game)
    {
        if (!game.HasExecutablePath) return;
        bool wantDisable = !game.FsoDisabled;
        var (ok, msg) = GameConfigOptimizerService.SetFsoDisabled(game.ExecutablePath, wantDisable);
        Term(ok ? "ok" : "warn", msg);
        if (ok)
        {
            game.FsoDisabled = wantDisable;
            RefreshDiscoveredListVisuals(game);
            RefreshHomeDashboard();
        }
        else
        {
            PopulateSelectedGameHub(game);
        }
    }

    private void RefreshDiscoveredListVisuals(DiscoveredGameInfo? keepSelected = null)
    {
        var items = DiscoveredGames.ToList();
        DiscoveredGames.Clear();
        foreach (var item in items) DiscoveredGames.Add(item);
        if (keepSelected != null)
        {
            _selectedHubGame = keepSelected;
            DiscoveredGamesList.SelectedItem = keepSelected;
            PopulateSelectedGameHub(keepSelected);
        }
    }

    private void OnDiscoveredGameSelected(object s, SelectionChangedEventArgs e)
    {
        if (DiscoveredGamesList.SelectedItem is DiscoveredGameInfo game)
        {
            _selectedHubGame = game;
            PopulateSelectedGameHub(game);
        }
    }

    private void PopulateSelectedGameHub(DiscoveredGameInfo? game)
    {
        _suppressHubEvents = true;
        try
        {
            if (game == null)
            {
                HubGameNameTxt.Text = "Seleziona un gioco a sinistra";
                HubAcPill.Visibility = Visibility.Collapsed;
                HubGamePathTxt.Text = "Clicca su un gioco rilevato per configurare FSO, CFG, Defender, Affinita' CPU e Upscaler DLL.";
                ToggleHubFso.IsEnabled = false;
                ToggleHubFso.IsChecked = true;
                ToggleHubCfg.IsEnabled = false;
                ToggleHubCfg.IsChecked = true;
                ToggleHubDefender.IsEnabled = false;
                ToggleHubDefender.IsChecked = true;
                CmbHubAffinity.IsEnabled = false;
                HubUpscalersControl.ItemsSource = null;
                HubNoUpscalersTxt.Visibility = Visibility.Visible;
                return;
            }

            HubGameNameTxt.Text = game.DisplayName;
            HubAcPill.Visibility = Visibility.Visible;
            HubAntiCheatBadgeTxt.Text = game.AntiCheatBadge;
            HubAntiCheatBadgeTxt.Foreground = (Brush)new BrushConverter().ConvertFromString(game.AntiCheatColorHex)!;
            HubGamePathTxt.Text = !string.IsNullOrWhiteSpace(game.ExecutablePath) ? game.ExecutablePath : game.InstallPath;

            // FSO: Toggle ON (verde) = Attivo (default), Toggle OFF (ambra) = Disabilitato per questo gioco
            ToggleHubFso.IsEnabled = game.HasExecutablePath;
            ToggleHubFso.IsChecked = !game.FsoDisabled;
            HubFsoStateTxt.Text = game.FsoDisabled ? " · OFF (disabilitato)" : " · ON (attivo)";
            HubFsoStateTxt.Foreground = game.FsoDisabled ? WarnBrush : OkBrush;
            HubFsoHintTxt.Text = game.FsoDisabled
                ? "Disabilitato per questo .exe — utile se riduce input lag su giochi competitivi/DX11."
                : "Attivo (default Windows) — consigliato sui giochi DX12 moderni e Borderless.";

            // CFG: Toggle ON (verde) = Attiva (default), Toggle OFF (ambra) = Disabilitata solo per questo .exe
            ToggleHubCfg.IsEnabled = game.HasExecutablePath;
            ToggleHubCfg.IsChecked = !game.CfgDisabled;
            HubCfgStateTxt.Text = game.CfgDisabled ? " · OFF (escluso)" : " · ON (attiva)";
            HubCfgStateTxt.Foreground = game.CfgDisabled ? WarnBrush : OkBrush;
            HubCfgHintTxt.Text = game.CfgDisabled
                ? "Disattivata solo per questo .exe — riduce micro-stutter CPU/DX12 (resto di Windows protetto)."
                : "Attiva (sicurezza Windows standard). Spegnila solo se noti micro-stutter DX12/UE5.";

            // Defender: Toggle ON (verde) = Scansione attiva, Toggle OFF (ambra) = Cartella esclusa
            ToggleHubDefender.IsEnabled = game.HasInstallPath;
            ToggleHubDefender.IsChecked = !game.DefenderExcluded;
            HubDefStateTxt.Text = game.DefenderExcluded ? " · OFF (cartella esclusa)" : " · ON (attiva)";
            HubDefStateTxt.Foreground = game.DefenderExcluded ? WarnBrush : OkBrush;
            HubDefHintTxt.Text = game.DefenderExcluded
                ? "Cartella gioco esclusa da Defender — evita spike I/O durante streaming texture/shader."
                : "Scansione in tempo reale attiva. Spegnila per escludere solo la cartella di questo gioco.";

            CmbHubAffinity.IsEnabled = true;
            CmbHubAffinity.SelectedIndex = Math.Clamp((int)game.AffinityMode, 0, 2);

            HubUpscalersControl.ItemsSource = game.Upscalers;
            HubNoUpscalersTxt.Visibility = game.Upscalers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _suppressHubEvents = false; }
    }

    private void OnHubToggleFso(object s, RoutedEventArgs e)
    {
        if (_suppressHubEvents || _selectedHubGame == null) return;
        ToggleGameFsoInternal(_selectedHubGame);
    }

    private async void OnHubToggleCfg(object s, RoutedEventArgs e)
    {
        if (_suppressHubEvents || _selectedHubGame == null || !_selectedHubGame.HasExecutablePath) return;
        var game = _selectedHubGame;
        bool wantDisable = ToggleHubCfg.IsChecked != true;
        ToggleHubCfg.IsEnabled = false;
        try
        {
            var (ok, msg) = await Task.Run(() => PerGameControlService.SetCfgDisabled(game.ExecutablePath, wantDisable));
            Term(ok ? "ok" : "warn", msg);
            if (ok) game.CfgDisabled = wantDisable;
            else MessageBox.Show(this, msg, "Exploit Protection CFG", MessageBoxButton.OK, MessageBoxImage.Warning);
            RefreshDiscoveredListVisuals(game);
            RefreshHomeDashboard();
        }
        finally { ToggleHubCfg.IsEnabled = game.HasExecutablePath; }
    }

    private async void OnHubToggleDefender(object s, RoutedEventArgs e)
    {
        if (_suppressHubEvents || _selectedHubGame == null || !_selectedHubGame.HasInstallPath) return;
        var game = _selectedHubGame;
        bool wantExclude = ToggleHubDefender.IsChecked != true;
        ToggleHubDefender.IsEnabled = false;
        try
        {
            var (ok, msg) = await Task.Run(() => PerGameControlService.SetDefenderPathExcluded(game.InstallPath, wantExclude));
            Term(ok ? "ok" : "warn", msg);
            if (ok) game.DefenderExcluded = wantExclude;
            else MessageBox.Show(this, msg, "Windows Defender", MessageBoxButton.OK, MessageBoxImage.Warning);
            PopulateSelectedGameHub(game);
        }
        finally { ToggleHubDefender.IsEnabled = game.HasInstallPath; }
    }

    private void OnHubAffinityChanged(object s, SelectionChangedEventArgs e)
    {
        if (_suppressHubEvents || _selectedHubGame == null) return;
        var mode = (GameAffinityMode)Math.Clamp(CmbHubAffinity.SelectedIndex, 0, 2);
        _selectedHubGame.AffinityMode = mode;
        string norm = Engine.Norm(_selectedHubGame.ProcessName);
        if (!_set.PerGameProfiles.TryGetValue(norm, out var prof))
        {
            prof = new PerGameProfileConfig();
            _set.PerGameProfiles[norm] = prof;
        }
        prof.AffinityMode = mode;
        _set.Save();
        Term("ok", $"Affinita' CPU salvata per {_selectedHubGame.DisplayName}: {mode}.");
    }

    private void OnSwapUpscalerDll(object s, RoutedEventArgs e)
    {
        if (_selectedHubGame == null || (s as FrameworkElement)?.DataContext is not UpscalerDllInfo dll) return;
        if (dll.AntiCheatBlocked)
        {
            MessageBox.Show(this, "Questo gioco utilizza un Anti-Cheat: lo swap DLL e' bloccato per sicurezza zero-ban.",
                "Protezione Anti-Cheat", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var dlg = new OpenFileDialog
        {
            Title = $"Seleziona nuova versione di {dll.FileName}",
            Filter = $"{dll.FileName}|{dll.FileName}|DLL (*.dll)|*.dll"
        };
        if (dlg.ShowDialog(this) != true) return;

        var (ok, msg) = PerGameControlService.SwapUpscalerDll(dll.FullPath, dlg.FileName, dll.AntiCheatBlocked);
        Term(ok ? "ok" : "warn", msg);
        if (ok)
        {
            _selectedHubGame.Upscalers = PerGameControlService.ScanUpscalerDlls(_selectedHubGame.InstallPath, _selectedHubGame.HasAntiCheat);
            GameDiscoveryService.SaveDiscoveredCache(DiscoveredGames);
            RefreshDiscoveredListVisuals(_selectedHubGame);
        }
        else
        {
            MessageBox.Show(this, msg, "Swap Upscaler DLL", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnRestoreUpscalerDll(object s, RoutedEventArgs e)
    {
        if (_selectedHubGame == null || (s as FrameworkElement)?.DataContext is not UpscalerDllInfo dll) return;
        var (ok, msg) = PerGameControlService.RestoreUpscalerDll(dll.FullPath);
        Term(ok ? "ok" : "warn", msg);
        if (ok)
        {
            _selectedHubGame.Upscalers = PerGameControlService.ScanUpscalerDlls(_selectedHubGame.InstallPath, _selectedHubGame.HasAntiCheat);
            GameDiscoveryService.SaveDiscoveredCache(DiscoveredGames);
            RefreshDiscoveredListVisuals(_selectedHubGame);
        }
    }

    private void OnAddManualGame(object s, RoutedEventArgs e)
    {
        string norm = Engine.Norm(ManualGameBox.Text);
        if (norm.Length == 0) return;
        if (!_set.AutoBoostGames.Any(x => Engine.Norm(x) == norm))
        {
            _set.AutoBoostGames.Add(norm);
            _set.Save();
            RefreshMonitoredGamesList();
            Term("ok", $"Gioco aggiunto manualmente all'Auto-Boost: {norm}");
            Refresh();
        }
        ManualGameBox.Text = "";
    }

    private void OnRemoveMonitoredGame(object s, RoutedEventArgs e)
    {
        if (MonitoredGamesList.SelectedItem is not string selected) return;
        _set.AutoBoostGames.RemoveAll(x => Engine.Norm(x) == Engine.Norm(selected));
        _set.Save();
        RefreshMonitoredGamesList();
        foreach (var g in DiscoveredGames.Where(x => Engine.Norm(x.ProcessName) == Engine.Norm(selected)))
            g.AlreadyMonitored = false;
        Refresh();
        Term("info", $"Rimosso gioco monitorato: {selected}");
    }

    // ---- Impostazioni & Sicurezza ----
    private void PopulateSettingsControls()
    {
        _suppressSettingsEvents = true;
        try
        {
            ChkGbEnabled.IsChecked = _set.GameBoost.Enabled;
            ChkGbTimer.IsChecked = _set.GameBoost.EnableTimerResolutionBoost;
            ChkGbPurge.IsChecked = _set.GameBoost.EnableStandbyRamPurge;
            ChkGbRestrain.IsChecked = _set.GameBoost.EnableBackgroundRestraint;
            ChkGbExclStream.IsChecked = _set.GameBoost.ExcludeStreamingApps;
            ChkGbProBalance.IsChecked = _set.GameBoost.EnableDynamicProBalance;
            TxtGbThreshold.Text = _set.GameBoost.StandbyPurgeThresholdMB.ToString();

            ChkAutoBoostView.IsChecked = _set.AutoBoostEnabled;
            ChkAutoRestoreView.IsChecked = _set.AutoRestoreOnGameExit;

            ChkRestoreServices.IsChecked = _set.RestoreServices;
            ChkRestoreProcesses.IsChecked = _set.RestoreProcesses;
            ChkAutoSelect.IsChecked = _set.AutoSelect;
            ChkSwitchPowerPlan.IsChecked = _set.SwitchPowerPlan;
            ChkMinimizeToTray.IsChecked = _set.MinimizeToTray;
            ChkHotkeys.IsChecked = _set.EnableGlobalHotkeys;
            ChkStartupMin.IsChecked = _set.StartMinimizedOnStartup;
            ChkStartupTask.IsChecked = _startupService.IsTaskRegistered();
            ChkEnableRtBridge.IsChecked = _set.EnableRyzenTunerBridge;
            ChkRtBridgeCpu.IsChecked = _set.BridgeActivateCpuProfile;
            ChkRtBridgeGpu.IsChecked = _set.BridgeActivateGpuProfile;
            ChkRtBridgeCpu.IsEnabled = _set.EnableRyzenTunerBridge;
            ChkRtBridgeGpu.IsEnabled = _set.EnableRyzenTunerBridge;
            ChkEnableBottleneckLive.IsChecked = _set.EnableBottleneckTelemetry;
            TxtRtBridgeStatus.Text = _set.EnableRyzenTunerBridge
                ? "Bridge attivo: pronto a sincronizzare CPU/GPU con RyzenTuner al Boost."
                : "Bridge disattivato (nessuna connessione IPC aperta).";
            TxtGithubUrl.Text = _set.GithubUrl;
            ConfigSourceTxt.Text = $"Sorgente config.json: {Engine.GetConfigSourceLabel()} ({_cfg.services.Count} servizi, {_cfg.processes.Count} processi).";

            bool isAdmin = SecurityHelper.IsRunningAsAdministrator();
            bool inPf = SecurityHelper.IsInProtectedProgramFiles(Environment.ProcessPath ?? "");
            SecuritySummaryTxt.Text =
                $"• Privilegi Amministratore: {(isAdmin ? "Attivi" : "Standard (alcuni fix OS/RAM richiedono Admin)")}\n" +
                $"• Driver kernel terze parti: Nessuno (100% Zero-WinRing0, compatibile HVCI & Anti-Cheat)\n" +
                $"• Apertura link esterni: Sempre de-elevata tramite explorer.exe (il browser non eredita Admin)\n" +
                $"• Aggiornamenti GitHub: Host HTTPS pinnati (github.com / raw.githubusercontent.com / api.github.com)\n" +
                $"• Backup registro OS: Backup automatico a 3 stati (Unknown non cancella mai chiavi esistenti)\n" +
                $"• Rilancio processi chiusi: De-elevato tramite token shell con preservazione argomenti\n" +
                $"• Cartella protetta Programmi: {(inPf ? "Si'" : "No (esecuzione portable)")}";
        }
        finally { _suppressSettingsEvents = false; }
    }

    private void OnQuickSettingChanged(object s, RoutedEventArgs e)
    {
        if (_suppressSettingsEvents) return;
        _set.AutoBoostEnabled = ChkAutoBoostView.IsChecked == true;
        _set.AutoRestoreOnGameExit = ChkAutoRestoreView.IsChecked == true;
        _set.RestoreServices = ChkRestoreServices.IsChecked == true;
        _set.RestoreProcesses = ChkRestoreProcesses.IsChecked == true;
        _set.AutoSelect = ChkAutoSelect.IsChecked == true;
        _set.SwitchPowerPlan = ChkSwitchPowerPlan.IsChecked == true;
        _set.MinimizeToTray = ChkMinimizeToTray.IsChecked == true;
        _set.EnableGlobalHotkeys = ChkHotkeys.IsChecked == true;
        _set.StartMinimizedOnStartup = ChkStartupMin.IsChecked == true;
        _set.EnableRyzenTunerBridge = ChkEnableRtBridge.IsChecked == true;
        _set.BridgeActivateCpuProfile = ChkRtBridgeCpu.IsChecked == true;
        _set.BridgeActivateGpuProfile = ChkRtBridgeGpu.IsChecked == true;
        _set.EnableBottleneckTelemetry = ChkEnableBottleneckLive.IsChecked == true;
        _set.Save();

        ChkRtBridgeCpu.IsEnabled = _set.EnableRyzenTunerBridge;
        ChkRtBridgeGpu.IsEnabled = _set.EnableRyzenTunerBridge;
        TxtRtBridgeStatus.Text = _set.EnableRyzenTunerBridge
            ? "Bridge attivo: pronto a sincronizzare CPU/GPU con RyzenTuner al Boost."
            : "Bridge disattivato (nessuna connessione IPC aperta).";
        _bottleneck.SetEnabled(_set.EnableBottleneckTelemetry);

        _watcher.SetEnabled(_set.AutoBoostEnabled);
        _hotkeys.Attach(this, _set.EnableGlobalHotkeys);
        Refresh();
    }

    private async void OnTestRyzenTunerBridge(object s, RoutedEventArgs e)
    {
        BtnTestRtBridge.IsEnabled = false;
        TxtRtBridgeStatus.Text = "Invio PING a RyzenTuner...";
        TxtRtBridgeStatus.Foreground = InfoBrush;
        try
        {
            var resp = await RyzenTunerBridgeService.PingAsync();
            if (resp.Success)
            {
                string ver = string.IsNullOrWhiteSpace(resp.ServerVersion) ? "" : $" v{resp.ServerVersion}";
                TxtRtBridgeStatus.Text = $"Connesso a {resp.ServerApp}{ver}: {resp.Message}";
                TxtRtBridgeStatus.Foreground = OkBrush;
                Term("ok", $"[RyzenTuner Bridge] PING OK -> {resp.ServerApp}{ver}");
            }
            else
            {
                TxtRtBridgeStatus.Text = resp.Message;
                TxtRtBridgeStatus.Foreground = WarnBrush;
                Term("warn", $"[RyzenTuner Bridge] {resp.Message}");
            }
        }
        finally
        {
            BtnTestRtBridge.IsEnabled = true;
        }
    }

    private void OnToggleStartupTask(object s, RoutedEventArgs e)
    {
        if (_suppressSettingsEvents) return;
        bool want = ChkStartupTask.IsChecked == true;
        var (ok, msg) = want
            ? _startupService.EnableStartupTask(Environment.ProcessPath ?? "")
            : _startupService.DisableStartupTask();

        Term(ok ? "ok" : "warn", msg);
        if (!ok)
        {
            _suppressSettingsEvents = true;
            ChkStartupTask.IsChecked = _startupService.IsTaskRegistered();
            _suppressSettingsEvents = false;
            MessageBox.Show(this, msg, "Avvio automatico", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnSaveGithubUrl(object s, RoutedEventArgs e)
    {
        string url = (TxtGithubUrl.Text ?? "").Trim();
        if (url.Length > 0 && !SecurityHelper.IsTrustedGitHubHttpsUrl(url))
        {
            MessageBox.Show(this, "Inserisci un URL HTTPS valido di GitHub (es. https://github.com/Hypekagest/Hypeboost).",
                "URL non valido", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _set.GithubUrl = string.IsNullOrEmpty(url) ? Settings.DefaultGithubUrl : url;
        TxtGithubUrl.Text = _set.GithubUrl;
        _set.Save();
        Term("info", $"Repository GitHub salvato: {_set.GithubUrl}");
    }

    private void OnOpenGithub(object s, RoutedEventArgs e)
    {
        string url = (TxtGithubUrl.Text ?? _set.GithubUrl).Trim();
        if (!SecurityHelper.OpenHttpsUrlDeElevated(url))
            MessageBox.Show(this, "Impossibile aprire l'URL in modo sicuro (richiesto HTTPS).", "GitHub", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private async void OnUpdateConfig(object s, RoutedEventArgs e)
    {
        var btn = s as Button;
        if (btn != null) btn.IsEnabled = false;
        try
        {
            string src = !string.IsNullOrWhiteSpace(_set.ConfigUpdateUrl) ? _set.ConfigUpdateUrl : TxtGithubUrl.Text;
            var updated = await Engine.DownloadConfigFromGithubAsync(src);
            LoadConfigAndIndex(false);
            await RefreshLive();
            Term("ok", $"Definizioni aggiornate da GitHub: {updated.services.Count} servizi, {updated.processes.Count} processi.");
            MessageBox.Show(this, "Definizioni aggiornate con successo!", "Aggiornamento config.json", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            Term("err", $"Aggiornamento definizioni fallito: {ex.Message}");
            MessageBox.Show(this, ex.Message, "Aggiornamento definizioni", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { if (btn != null) btn.IsEnabled = true; }
    }

    private async void OnCheckUpdates(object s, RoutedEventArgs e)
    {
        var btn = s as Button;
        if (btn != null) btn.IsEnabled = false;
        try
        {
            var rel = await Engine.CheckLatestReleaseAsync(TxtGithubUrl.Text);
            if (rel.IsNewer)
            {
                if (MessageBox.Show(this, $"Disponibile la nuova versione {rel.TagName}!\nVuoi aprire la pagina di download su GitHub?",
                    "Aggiornamento disponibile", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                    SecurityHelper.OpenHttpsUrlDeElevated(rel.HtmlUrl);
            }
            else
            {
                MessageBox.Show(this, $"HypeBoost {Engine.CurrentVersion} e' gia' aggiornato (ultima release: {rel.TagName}).",
                    "Nessun aggiornamento", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Controllo aggiornamenti", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { if (btn != null) btn.IsEnabled = true; }
    }

    // ---- Auto-Boost & System Tray ----
    private async void OnWatchedGameStarted(string gameName)
    {
        if (_busy || Engine.HasSnapshot || _gameBoostPro.IsEngaged) return;
        Term("info", $"Gioco rilevato ({gameName}): avvio Auto-Boost...");
        _tray.ShowBalloon("HypeBoost Auto-Boost", $"Gioco rilevato ({gameName}): avvio ottimizzazione...");
        await RunBoostAsync(gameName, true, true);
    }

    private async void OnWatchedGameExited(string gameName)
    {
        if (_busy || !_set.AutoRestoreOnGameExit || (!Engine.HasSnapshot && !_gameBoostPro.IsEngaged)) return;
        var snap = Engine.ReadSnapshot();
        if (snap != null && !snap.AutoStarted) return;
        Term("info", $"Gioco chiuso ({gameName}): avvio ripristino automatico...");
        _tray.ShowBalloon("HypeBoost Auto-Boost", $"Gioco terminato ({gameName}): ripristino in corso...");
        await RunRestoreAsync();
    }

    private void RestoreFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    private void OnWindowClosing(object? s, CancelEventArgs e)
    {
        SaveNow();
        if (_allowClose) return;

        bool active = Engine.HasSnapshot || _gameBoostPro.IsEngaged || _set.AutoBoostEnabled;
        if (_set.MinimizeToTray && active)
        {
            e.Cancel = true;
            Hide();
            _tray.ShowBalloon("HypeBoost in background",
                Engine.HasSnapshot || _gameBoostPro.IsEngaged
                    ? "Boost attivo: HypeBoost continua dalla barra di sistema."
                    : "Auto-Boost in ascolto nella barra di sistema.");
            return;
        }

        if (Engine.HasSnapshot || _gameBoostPro.IsEngaged)
        {
            var res = MessageBox.Show(
                this,
                "Il boost e' ancora attivo. Chiudendo HypeBoost ora timer e processi limitati verranno ripristinati, ma i servizi/processi chiusi resteranno fermi.\n\nVuoi uscire comunque?",
                "Boost attivo",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes) e.Cancel = true;
        }
    }

    private void OnWindowClosed(object? s, EventArgs e)
    {
        _perfTimer.Stop();
        _statsTimer.Stop();
        _hudWindow?.Close();
        _hudWindow = null;
        _hotkeys.Dispose();
        _watcher.Dispose();
        _frametime.Dispose();
        _stutter.Dispose();
        _bottleneck.Dispose();
        _gameBoostPro.Dispose();
        _tray.Dispose();
    }

    // ---- Fase 2: ETW FPS, Gaming Micro-HUD, A/B Benchmark, Stuttermeter & Bottleneck Audit ----
    private void PopulateHudControls()
    {
        _suppressSettingsEvents = true;
        try
        {
            ChkHudEnabled.IsChecked = _set.Hud.Enabled;
            CmbHudPos.SelectedIndex = Math.Clamp((int)_set.Hud.Position, 0, 4);
            TxtHudOpacity.Text = _set.Hud.OpacityPercent.ToString();
            TxtHudFont.Text = _set.Hud.FontSize.ToString("0.#");
            ChkHudVertical.IsChecked = _set.Hud.IsVerticalLayout;
            ChkHudFps.IsChecked = _set.Hud.ShowFps;
            ChkHudLow1.IsChecked = _set.Hud.ShowOnePercentLow;
            ChkHudFt.IsChecked = _set.Hud.ShowFrametime;
            ChkHudStutter.IsChecked = _set.Hud.ShowStutter;
            ChkHudRam.IsChecked = _set.Hud.ShowRam;
            ChkHudTimer.IsChecked = _set.Hud.ShowTimer;
            ChkHudBottleneck.IsChecked = _set.Hud.ShowBottleneck;
            ChkHudRyzenTuner.IsChecked = _set.Hud.ShowRyzenTuner;
        }
        finally { _suppressSettingsEvents = false; }
    }

    private void OnToggleFrametimeMonitor(object s, RoutedEventArgs e)
    {
        _etwFpsEnabled = !_etwFpsEnabled;
        if (_etwFpsEnabled)
        {
            bool started = _frametime.EnsureStarted();
            BtnToggleEtwFps.Content = started ? "Ferma Monitor FPS ETW" : "Avvia Monitor FPS ETW";
            PerfEtwStatusTxt.Text = $"ETW: {_frametime.LastEtwStatus}";
            Term(started ? "ok" : "warn", started ? "Monitor FPS ETW avviato (HypeBoostFpsEtw)." : $"ETW non avviato: {_frametime.LastEtwStatus}");
            if (!started) _etwFpsEnabled = false;
        }
        else
        {
            _frametime.Stop();
            BtnToggleEtwFps.Content = "Avvia Monitor FPS ETW";
            PerfEtwStatusTxt.Text = "ETW: fermo";
            Term("info", "Monitor FPS ETW fermato.");
        }
    }

    private void SetHudVisible(bool visible)
    {
        _set.Hud.Enabled = visible;
        _set.Save();
        _suppressSettingsEvents = true;
        ChkHudEnabled.IsChecked = visible;
        _suppressSettingsEvents = false;
        BtnToggleHudQuick.Content = visible ? "Nascondi Micro-HUD (Ctrl+Alt+H)" : "Mostra Micro-HUD (Ctrl+Alt+H)";

        if (visible)
        {
            if (_hudWindow == null) _hudWindow = new Views.GamingOverlayWindow();
            _hudWindow.ApplySettings(_set.Hud);
            if (!_hudWindow.IsVisible) _hudWindow.Show();
            if (!_etwFpsEnabled && _set.EnableFrametimeMonitor)
            {
                if (_frametime.EnsureStarted())
                {
                    _etwFpsEnabled = true;
                    BtnToggleEtwFps.Content = "Ferma Monitor FPS ETW";
                }
            }
        }
        else
        {
            _hudWindow?.Hide();
        }
    }

    private void OnToggleHudButton(object? s, EventArgs? e) => SetHudVisible(!_set.Hud.Enabled);

    private void OnHudOptionChanged(object s, RoutedEventArgs e)
    {
        if (_suppressSettingsEvents) return;
        _set.Hud.Enabled = ChkHudEnabled.IsChecked == true;
        _set.Hud.Position = (HudPosition)Math.Clamp(CmbHudPos.SelectedIndex, 0, 4);
        if (int.TryParse(TxtHudOpacity.Text.Trim(), out int op)) _set.Hud.OpacityPercent = Math.Clamp(op, 40, 95);
        if (double.TryParse(TxtHudFont.Text.Trim().Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double fs))
            _set.Hud.FontSize = Math.Clamp(fs, 10.0, 16.0);
        _set.Hud.IsVerticalLayout = ChkHudVertical.IsChecked == true;
        _set.Hud.ShowFps = ChkHudFps.IsChecked == true;
        _set.Hud.ShowOnePercentLow = ChkHudLow1.IsChecked == true;
        _set.Hud.ShowFrametime = ChkHudFt.IsChecked == true;
        _set.Hud.ShowStutter = ChkHudStutter.IsChecked == true;
        _set.Hud.ShowRam = ChkHudRam.IsChecked == true;
        _set.Hud.ShowTimer = ChkHudTimer.IsChecked == true;
        _set.Hud.ShowBottleneck = ChkHudBottleneck.IsChecked == true;
        _set.Hud.ShowRyzenTuner = ChkHudRyzenTuner.IsChecked == true;
        _set.Save();
        SetHudVisible(_set.Hud.Enabled);
    }

    private void OnPerfTick()
    {
        bool needFt = _etwFpsEnabled || _abBench.IsRecording || (_hudWindow != null && _hudWindow.IsVisible);
        FrametimeSnapshot ft = needFt
            ? _frametime.Sample(autoStartEtw: _etwFpsEnabled)
            : new FrametimeSnapshot { StatusBadge = "Idle" };

        var gbSnap = _gameBoostPro.GetSnapshot();
        var stStats = _stutter.BuildSessionStats();
        bool needBn = _set.EnableBottleneckTelemetry && (ViewPerf.IsVisible || (_hudWindow != null && _hudWindow.IsVisible && _set.Hud.ShowBottleneck));
        BottleneckLiveSnapshot bnSnap = needBn
            ? _bottleneck.Sample(ft.IsLive)
            : new BottleneckLiveSnapshot
            {
                IsEnabled = _set.EnableBottleneckTelemetry,
                BadgeText = _set.EnableBottleneckTelemetry ? "ATTIVO" : "OFF",
                BadgeColorHex = _set.EnableBottleneckTelemetry ? "#4ADE80" : "#68738A",
                HudCompactText = "OFF",
                SummaryLine = _set.EnableBottleneckTelemetry
                    ? "Bottleneck Detector Live pronto."
                    : "Bottleneck Detector Live disattivato (opzionale — attivalo in Impostazioni).",
                Advice = _set.EnableBottleneckTelemetry
                    ? "Apri un gioco 3D per rilevare GPU-BOUND vs CPU/RAM-BOUND."
                    : "Zero overhead quando spento. Se attivo mostra in tempo reale GPU-BOUND vs CPU/RAM-BOUND."
            };

        if (ViewPerf.IsVisible || _etwFpsEnabled)
        {
            if (ft.IsLive)
            {
                PerfAvgFpsTxt.Text = $"{ft.AverageFps:F0}";
                PerfLow1Txt.Text = $"{ft.OnePercentLowFps:F0}";
                PerfLow01Txt.Text = $"{ft.ZeroPointOnePercentLowFps:F0}";
                PerfP99Txt.Text = $"{ft.P99FrametimeMs:F1} ms";
                PerfAvgFtTxt.Text = $"Media: {ft.AverageFrametimeMs:F1} ms";
                PerfStutterPctTxt.Text = $"{ft.StutterPercent:F1}%";
                PerfGameNameTxt.Text = string.IsNullOrWhiteSpace(ft.ActiveProcessName) ? "App 3D" : ft.ActiveProcessName;
            }
            else
            {
                PerfAvgFpsTxt.Text = "--";
                PerfLow1Txt.Text = "--";
                PerfLow01Txt.Text = "--";
                PerfP99Txt.Text = "-- ms";
                PerfAvgFtTxt.Text = "Media: -- ms";
                PerfStutterPctTxt.Text = "0.0%";
                PerfGameNameTxt.Text = ft.StatusBadge;
            }
            PerfEtwStatusTxt.Text = _etwFpsEnabled ? $"ETW: {_frametime.LastEtwStatus}" : "ETW: fermo";

            PerfBnBadgeTxt.Text = bnSnap.BadgeText;
            PerfBnBadgeTxt.Foreground = bnSnap.Category switch
            {
                BottleneckCategory.GpuBound => CmdBrush,
                BottleneckCategory.CpuOrRamBound => WarnBrush,
                BottleneckCategory.Balanced => OkBrush,
                _ => InfoBrush
            };
            PerfBnSummaryTxt.Text = bnSnap.SummaryLine;
            PerfBnAdviceTxt.Text = bnSnap.Advice;
        }

        if (_abBench.IsRecording)
        {
            bool reached = _abBench.RecordLiveTick(ft, gbSnap.AvailableRamMB, gbSnap.CurrentTimerResolutionMs);
            BtnStopAb.Content = $"Ferma ({_abBench.RecordedSampleCount}/{_abBench.TargetDurationSeconds}s)";
            if (reached)
            {
                var saved = _abBench.StopAndSaveRecording();
                BtnStopAb.IsEnabled = false;
                BtnStopAb.Content = "Ferma e Salva";
                RefreshAbReport();
                if (saved != null) Term("ok", $"Benchmark A/B Sessione {saved.Slot} salvata: {saved.AverageFps:F1} Avg / {saved.OnePercentLowFps:F1} 1% Low.");
            }
        }

        if (_hudWindow != null && _hudWindow.IsVisible)
        {
            bool boosted = Engine.HasSnapshot || _gameBoostPro.IsEngaged;
            var rtSnap = _set.Hud.ShowRyzenTuner ? _rtBridge.ReadLiveStatus() : new Services.RyzenTunerBridgeSnapshot();
            _hudWindow.UpdateTelemetry(new HudTelemetrySnapshot
            {
                StatusText = boosted ? "BOOST ON" : "STANDBY",
                StatusColorHex = boosted ? "#3DDC97" : "#37D6E8",
                FpsText = ft.IsLive ? $"{ft.AverageFps:F0}" : "Idle",
                FpsColorHex = ft.IsLive ? "#37D6E8" : "#8F86AC",
                OnePctLowText = ft.IsLive ? $"{ft.OnePercentLowFps:F0}" : "-",
                FrametimeText = ft.IsLive ? $"{ft.AverageFrametimeMs:F1} ms" : "-",
                StutterText = stStats.IsArmed ? stStats.HudCompactText : (ft.IsLive ? $"{ft.StutterPercent:F1}%" : "OFF"),
                StutterColorHex = stStats.IsArmed ? stStats.HudColorHex : (ft.StutterPercent >= 3.0 ? "#FFB020" : "#3DDC97"),
                RamText = $"{gbSnap.AvailableRamMB} MB",
                TimerText = $"{gbSnap.CurrentTimerResolutionMs:0.00} ms",
                BottleneckText = bnSnap.HudCompactText,
                BottleneckColorHex = bnSnap.BadgeColorHex,
                RyzenTunerText = rtSnap.IsLive ? rtSnap.HudCompactText : "",
                RyzenTunerColorHex = rtSnap.HudColorHex
            });
        }
    }

    private void OnOpenRyzenTuner(object s, RoutedEventArgs e)
    {
        if (!Services.RyzenTunerBridgeReader.TryLaunchRyzenTuner(out string msg))
        {
            MessageBox.Show(this, msg, "HypeSuite — RyzenTuner", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            Term("ok", msg);
        }
    }

    // ---- Benchmark A/B ----
    private int GetSelectedAbDuration()
    {
        if (CmbAbDuration.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out int sec))
            return sec;
        return 60;
    }

    private void StartAbSlot(string slot)
    {
        if (!_etwFpsEnabled)
        {
            if (!_frametime.EnsureStarted())
            {
                MessageBox.Show(this, $"Impossibile avviare il monitor FPS ETW: {_frametime.LastEtwStatus}", "Benchmark A/B", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _etwFpsEnabled = true;
            BtnToggleEtwFps.Content = "Ferma Monitor FPS ETW";
        }
        bool boosted = Engine.HasSnapshot || _gameBoostPro.IsEngaged;
        string summary = $"{GetActiveProfile()?.Name ?? "Predefinito"} · Boost {(boosted ? "ON" : "OFF")}";
        int dur = GetSelectedAbDuration();
        _abBench.StartRecording(slot, summary, dur);
        BtnStopAb.IsEnabled = true;
        BtnStopAb.Content = $"Ferma (0/{dur}s)";
        Term("info", $"Benchmark A/B Sessione {slot} avviata ({dur}s, {summary}). Gioca ora!");
    }

    private void OnStartAbA(object s, RoutedEventArgs e) => StartAbSlot("A");
    private void OnStartAbB(object s, RoutedEventArgs e) => StartAbSlot("B");

    private void OnStopAb(object s, RoutedEventArgs e)
    {
        var saved = _abBench.StopAndSaveRecording();
        BtnStopAb.IsEnabled = false;
        BtnStopAb.Content = "Ferma e Salva";
        RefreshAbReport();
        Term(saved != null ? "ok" : "warn", saved != null
            ? $"Sessione {saved.Slot} salvata ({saved.SampleCount}s): Avg {saved.AverageFps:F1} FPS, 1%L {saved.OnePercentLowFps:F1}."
            : "Campioni insufficienti (< 3s di gioco 3D rilevato).");
    }

    private void OnClearAb(object s, RoutedEventArgs e)
    {
        _abBench.ClearSavedSessions();
        BtnStopAb.IsEnabled = false;
        BtnStopAb.Content = "Ferma e Salva";
        RefreshAbReport();
        Term("info", "Sessioni Benchmark A/B azzerate.");
    }

    private void OnExportAb(object s, RoutedEventArgs e)
    {
        var rep = _abBench.GetCurrentReport();
        if (string.IsNullOrWhiteSpace(rep.MarkdownReport))
        {
            MessageBox.Show(this, "Registra prima entrambe le sessioni A e B.", "Esporta A/B", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dlg = new SaveFileDialog { Title = "Esporta Report A/B", Filter = "Markdown (*.md)|*.md", FileName = $"hypeboost-ab-{DateTime.Now:yyyyMMdd-HHmm}.md" };
        if (dlg.ShowDialog(this) == true)
        {
            File.WriteAllText(dlg.FileName, rep.MarkdownReport, Encoding.UTF8);
            Term("ok", $"Report A/B esportato in {dlg.FileName}");
        }
    }

    private void RefreshAbReport()
    {
        var rep = _abBench.GetCurrentReport();
        AbVerdictBadgeTxt.Text = rep.VerdictBadge;
        AbVerdictBadgeTxt.Foreground = (Brush)new BrushConverter().ConvertFromString(rep.VerdictColorHex)!;
        AbHeadlineTxt.Text = rep.Headline;
        AbSessionATxt.Text = rep.SessionASummary;
        AbSessionBTxt.Text = rep.SessionBSummary;
        AbDeltaTxt.Text = rep.DeltaSummaryLine;
    }

    // ---- Stuttermeter ----
    private void OnToggleStuttermeter(object s, RoutedEventArgs e)
    {
        bool arm = !_stutter.IsArmed;
        _stutter.SetArmed(arm, startAuxEtw: true);
        BtnToggleStutter.Content = arm ? "Disarma Stuttermeter" : "Arma Stuttermeter";
        UpdateStutterUi();
        Term(arm ? "ok" : "info", arm ? $"Stuttermeter armato ({_stutter.LastEtwStatus})." : "Stuttermeter disarmato.");
    }

    private void UpdateStutterUi()
    {
        var st = _stutter.BuildSessionStats();
        StutterStatusTxt.Text = st.IsArmed
            ? $"ATTIVO · {st.EtwStatus} · Monitor {st.MonitorRefreshHz:F0} Hz ({st.VBlankIntervalMs:F1} ms) · Ring {st.RingBufferEventsCaptured:N0} eventi"
            : "In standby · Attivalo per registrare driver DPC, shader D3D12, I/O disco e processi colpevoli.";
        StutterSummaryTxt.Text = $"{st.TotalHitches} hitch ({st.SevereHitches} severi) · Peggior spike: {st.WorstSpikeMs:F1} ms · Dominante: {st.DominantCauseSummary}";
        var topDpc = _stutter.GetTopDpcDrivers(4);
        StutterDpcTxt.Text = topDpc.Count > 0
            ? "Top Driver DPC Watch: " + string.Join("  |  ", topDpc.Select(d => d.Summary))
            : "Top Driver DPC Watch: nessun picco driver DPC registrato.";
    }

    private void OnClearStutter(object s, RoutedEventArgs e)
    {
        _stutter.ClearHistory();
        StutterIncidents.Clear();
        UpdateStutterUi();
        Term("info", "Cronologia Stuttermeter pulita.");
    }

    private void OnExportStutter(object s, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { Title = "Esporta Report Stuttermeter", Filter = "JSON (*.json)|*.json", FileName = $"hypeboost-stutter-{DateTime.Now:yyyyMMdd-HHmm}.json" };
        if (dlg.ShowDialog(this) == true)
        {
            _stutter.ExportReportJson(dlg.FileName, NativeHelper.GetCpuBrandName(), "Auto");
            Term("ok", $"Report Stuttermeter esportato in {dlg.FileName}");
        }
    }

    private void AddStutterCulpritToProfile(string procName, ProcessActionMode mode)
    {
        string norm = Engine.Norm(procName);
        if (norm.Length == 0 || _prot.Contains(norm)) return;
        var existing = Custom.FirstOrDefault(i => Engine.Norm(i.Name) == norm);
        if (existing != null)
        {
            existing.ActionMode = mode;
            existing.IsSelected = true;
        }
        else
        {
            Custom.Add(new Item
            {
                Name = norm,
                Display = norm,
                Level = "custom",
                Group = "Stuttermeter",
                IsSelected = true,
                ActionMode = mode
            });
        }
        SyncAllLiveAddedFlags();
        UpdateCount();
        SaveNow();
        Term("ok", $"Stuttermeter → '{norm}' aggiunto al profilo in modalita' {(mode == ProcessActionMode.Restrain ? "Limita" : "Chiudi")}.");
    }

    private void OnRestrainStutterCulprit(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.Tag is string proc) AddStutterCulpritToProfile(proc, ProcessActionMode.Restrain);
    }

    private void OnCloseStutterCulprit(object s, RoutedEventArgs e)
    {
        if ((s as FrameworkElement)?.Tag is string proc) AddStutterCulpritToProfile(proc, ProcessActionMode.Close);
    }

    // ---- Hardware / Bottleneck Audit & Ottimizzatore Config Giochi ----
    private void RefreshBottleneckAudit() => BottleneckAuditControl.ItemsSource = BottleneckAuditService.RunFullAudit();
    private void OnRefreshBottleneckAudit(object s, RoutedEventArgs e)
    {
        RefreshBottleneckAudit();
        RefreshCodOptimizer();
        Term("info", "Audit hardware, GPU Upscaler Advisor e config giochi aggiornati.");
    }

    private void RefreshCodOptimizer()
    {
        string? prevId = _currentCodPlan?.GameId;
        _gameOptimizerPlans = GameConfigOptimizerService.AnalyzeAllGameConfigs();

        _suppressOptimizerSelection = true;
        try
        {
            CmbOptimizerGame.Items.Clear();
            foreach (var p in _gameOptimizerPlans)
                CmbOptimizerGame.Items.Add(p.GameTitle);

            int idx = prevId != null
                ? _gameOptimizerPlans.FindIndex(p => p.GameId.Equals(prevId, StringComparison.OrdinalIgnoreCase))
                : 0;
            if (idx < 0) idx = 0;
            if (CmbOptimizerGame.Items.Count > 0) CmbOptimizerGame.SelectedIndex = idx;
        }
        finally { _suppressOptimizerSelection = false; }

        DisplaySelectedOptimizerPlan();
    }

    private void OnOptimizerGameChanged(object s, SelectionChangedEventArgs e)
    {
        if (_suppressOptimizerSelection) return;
        DisplaySelectedOptimizerPlan();
    }

    private void DisplaySelectedOptimizerPlan()
    {
        int idx = CmbOptimizerGame.SelectedIndex;
        var plan = idx >= 0 && idx < _gameOptimizerPlans.Count ? _gameOptimizerPlans[idx] : _gameOptimizerPlans.FirstOrDefault();
        _currentCodPlan = plan;
        if (plan == null)
        {
            CodOptHwTxt.Text = "";
            CodOptStatusTxt.Text = "Nessun gioco supportato rilevato.";
            CodOptCapTxt.Visibility = Visibility.Collapsed;
            CodOptSettingsControl.ItemsSource = null;
            BtnApplyCodOpt.IsEnabled = false;
            BtnApplyAndAbCodOpt.IsEnabled = false;
            BtnRestoreCodOpt.IsEnabled = false;
            BtnOpenCodFolder.IsEnabled = false;
            return;
        }

        CodOptTitleTxt.Text = "Multi-Game Config Optimizer Hub";
        CodOptHwTxt.Text = plan.HardwareSummary;
        CodOptStatusTxt.Text = plan.StatusText;
        CodOptCapTxt.Text = plan.MonitorCapAdvice;
        CodOptCapTxt.Visibility = string.IsNullOrWhiteSpace(plan.MonitorCapAdvice) ? Visibility.Collapsed : Visibility.Visible;
        CodOptSettingsControl.ItemsSource = plan.Settings;
        BtnApplyCodOpt.IsEnabled = plan.Found && plan.NeedsOptimization;
        BtnApplyAndAbCodOpt.IsEnabled = plan.Found && plan.NeedsOptimization;
        BtnRestoreCodOpt.IsEnabled = plan.Found && plan.HasBackup;
        BtnOpenCodFolder.IsEnabled = plan.Found && !string.IsNullOrWhiteSpace(plan.ConfigFilePath);
    }

    private void OnRefreshCodOptimizer(object s, RoutedEventArgs e)
    {
        RefreshCodOptimizer();
        Term("info", $"Multi-Game Config Optimizer aggiornato ({_gameOptimizerPlans.Count} profili rilevati).");
    }

    private void OnApplyCodOptimization(object s, RoutedEventArgs e)
    {
        if (_currentCodPlan == null || !_currentCodPlan.Found) return;
        var (ok, count, msg) = GameConfigOptimizerService.ApplyOptimizationForPlan(_currentCodPlan);
        Term(ok ? "ok" : "warn", msg);
        RefreshCodOptimizer();
        RefreshBottleneckAudit();
        if (ok && count > 0)
        {
            MessageBox.Show(this, msg + "\n\nConsiglio: usa 'Applica & A/B' o il Benchmark A/B qui sopra per verificare il guadagno sugli 1% Low in gioco.",
                "Ottimizzatore Config Giochi", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else if (!ok)
        {
            MessageBox.Show(this, msg, "Ottimizzatore Config Giochi", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnApplyAndBenchmarkGameOpt(object s, RoutedEventArgs e)
    {
        if (_currentCodPlan == null || !_currentCodPlan.Found) return;
        string title = _currentCodPlan.GameTitle;
        var (ok, count, msg) = GameConfigOptimizerService.ApplyOptimizationForPlan(_currentCodPlan);
        Term(ok ? "ok" : "warn", msg);
        RefreshCodOptimizer();
        RefreshBottleneckAudit();
        if (!ok)
        {
            MessageBox.Show(this, msg, "Applica & A/B", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (count > 0)
        {
            StartAbSlot("B");
            Term("info", $"Benchmark A/B Sessione B armato automaticamente dopo ottimizzazione '{title}'. Avvia il gioco per verificare gli 1% Low!");
        }
    }

    private void OnRestoreCodConfig(object s, RoutedEventArgs e)
    {
        if (_currentCodPlan == null || !_currentCodPlan.Found) return;
        var (ok, msg) = GameConfigOptimizerService.RestorePlanBackup(_currentCodPlan.ConfigFilePath);
        Term(ok ? "ok" : "warn", msg);
        RefreshCodOptimizer();
        RefreshBottleneckAudit();
    }

    private void OnOpenCodConfigFolder(object s, RoutedEventArgs e)
    {
        if (_currentCodPlan == null || string.IsNullOrWhiteSpace(_currentCodPlan.ConfigFilePath)) return;
        string? dir = Path.GetDirectoryName(_currentCodPlan.ConfigFilePath);
        if (!SecurityHelper.OpenLocalPathDeElevated(dir))
            Term("warn", "Impossibile aprire la cartella config Call of Duty.");
    }

    private Window CreateDialog(string title, UIElement content) => new()
    {
        Title = title,
        Content = content,
        Owner = this,
        SizeToContent = SizeToContent.WidthAndHeight,
        MinWidth = 360,
        ResizeMode = ResizeMode.NoResize,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1B, 0x23)),
        Foreground = new SolidColorBrush(Color.FromRgb(0xED, 0xF0, 0xF5))
    };

    // ---- Boost / Ripristino ----
    private void ReportProgress(int current, int total, string label)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ProgressPanel.Visibility = Visibility.Visible;
            BoostProgress.Maximum = Math.Max(1, total);
            BoostProgress.Value = Math.Min(current, Math.Max(1, total));
            ProgressTxt.Text = label ?? "";
        });
    }

    private async void OnMain(object? s, RoutedEventArgs? e)
    {
        if (_busy) return;
        if (Engine.HasSnapshot || _gameBoostPro.IsEngaged) await RunRestoreAsync();
        else await RunBoostAsync(_watcher.ActiveGame, false, false);
    }

    private async Task RunBoostAsync(string? activeGame, bool autoStarted, bool skipConfirm)
    {
        if (_busy) return;
        var procs = Custom.Where(i => i.IsSelected).ToList();
        var svcs = CustomSvc.Where(i => i.IsSelected).ToList();

        if (!skipConfirm)
        {
            var crit = procs.Concat(svcs).Where(i => i.Level == "critico").ToList();
            if (crit.Count > 0)
            {
                var txt = "Chiudere questi elementi puo' rompere funzioni di Windows o di alcuni giochi:\n\n" +
                          string.Join("\n", crit.Select(i => "• " + i.Display));
                if (MessageBox.Show(this, txt, "Elementi critici selezionati", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
                { Term("warn", "Boost annullato."); return; }
            }
        }

        _busy = true;
        MainBtn.IsEnabled = false;
        if (HomeMainBtn != null) HomeMainBtn.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        BoostProgress.Value = 0;
        ProgressTxt.Text = "Preparazione boost...";
        try
        {
            Term("info", $"Avvio boost ({(autoStarted ? "Auto-Boost" : "manuale")}): {svcs.Count} servizi, {procs.Count} processi configurati.");
            var prot = _prot;
            var set = _set;
            await Task.Run(() => Engine.Boost(procs, svcs, prot, set, _gameBoostPro, activeGame, autoStarted, Term, ReportProgress));
        }
        finally
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            Refresh();
            UpdateLiveStatsPanel();
            await RefreshLive();
            MainBtn.IsEnabled = true;
            if (HomeMainBtn != null) HomeMainBtn.IsEnabled = true;
            _busy = false;
        }
    }

    private async Task RunRestoreAsync()
    {
        if (_busy) return;
        _busy = true;
        MainBtn.IsEnabled = false;
        if (HomeMainBtn != null) HomeMainBtn.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        BoostProgress.Value = 0;
        ProgressTxt.Text = "Ripristino in corso...";
        try
        {
            var set = _set;
            await Task.Run(() => Engine.Restore(Term, ReportProgress, set, _gameBoostPro));
        }
        finally
        {
            ProgressPanel.Visibility = Visibility.Collapsed;
            Refresh();
            UpdateLiveStatsPanel();
            await RefreshLive();
            MainBtn.IsEnabled = true;
            if (HomeMainBtn != null) HomeMainBtn.IsEnabled = true;
            _busy = false;
        }
    }
}
