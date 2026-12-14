using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace HypeBoost
{
    public partial class MainWindow : Window
    {
        static readonly Brush CmdBrush = Freeze(new SolidColorBrush(Color.FromRgb(55, 214, 232)));
        static readonly Brush OkBrush = Freeze(new SolidColorBrush(Color.FromRgb(61, 220, 151)));
        static readonly Brush WarnBrush = Freeze(new SolidColorBrush(Color.FromRgb(255, 176, 32)));
        static readonly Brush ErrBrush = Freeze(new SolidColorBrush(Color.FromRgb(255, 77, 94)));
        static readonly Brush InfoBrush = Freeze(new SolidColorBrush(Color.FromRgb(200, 200, 214)));

        static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        public ObservableCollection<Item> Custom { get; } = new ObservableCollection<Item>();
        public ObservableCollection<Item> CustomSvc { get; } = new ObservableCollection<Item>();
        public ObservableCollection<Item> LiveProcs { get; } = new ObservableCollection<Item>();
        public ObservableCollection<Item> LiveSvcs { get; } = new ObservableCollection<Item>();
        public ObservableCollection<string> Running { get; } = new ObservableCollection<string>();

        ICollectionView _procView;
        ICollectionView _svcView;
        string _procPill = "all";
        string _svcPill = "all";

        Defaults _cfg = new Defaults();
        HashSet<string> _prot = new HashSet<string>();
        readonly Dictionary<string, Entry> _known = new Dictionary<string, Entry>();
        readonly Settings _set = Settings.Load();
        readonly ProfileStore _store;
        readonly DispatcherTimer _save = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        readonly Dictionary<Item, PropertyChangedEventHandler> _watchedHandlers = new Dictionary<Item, PropertyChangedEventHandler>();
        readonly TrayHelper _tray;
        readonly GameWatcher _watcher;

        bool _suppressProfileSwitch;
        bool _suppressSave;
        bool _loadedSel;
        bool _busy;
        bool _allowClose;

        public MainWindow()
        {
            InitializeComponent();
            DataContext = this;

            _procView = CollectionViewSource.GetDefaultView(LiveProcs);
            _procView.Filter = FilterProc;
            _svcView = CollectionViewSource.GetDefaultView(LiveSvcs);
            _svcView.Filter = FilterSvc;
            ApplyProcSort();
            ApplySvcSort();

            _save.Tick += (s, e) => { _save.Stop(); SaveNow(); };
            Closing += OnWindowClosing;
            Closed += OnWindowClosed;

            Watch(Custom);
            Watch(CustomSvc);

            _tray = new TrayHelper();
            _tray.OpenRequested += () => Dispatcher.BeginInvoke(new Action(RestoreFromTray));
            _tray.ToggleBoostRequested += () => Dispatcher.BeginInvoke(new Action(() => OnMain(null, null)));
            _tray.ExitRequested += () => Dispatcher.BeginInvoke(new Action(() => { _allowClose = true; Close(); }));

            _watcher = new GameWatcher(() => _set.AutoBoostGames);
            _watcher.GameStarted += OnWatchedGameStarted;
            _watcher.GameExited += OnWatchedGameExited;
            _watcher.SetEnabled(_set.AutoBoostEnabled);

            Term("info", "HypeBoost " + Engine.CurrentVersion + " · by Hypekagest");
            LoadConfigAndIndex(true);

            _store = Engine.LoadProfileStore();
            PopulateProfileCombo();
            LoadActiveProfileItems();

            Engine.CleanSnapshot(Term);
            Refresh();
            UpdateCount();
            Term("info", "Leggo processi e servizi attivi...");
            var _ = Startup();
        }

        void LoadConfigAndIndex(bool logInfo)
        {
            try { _cfg = Engine.LoadConfig(); }
            catch (Exception ex)
            {
                _cfg = new Defaults();
                Term("err", "Impossibile leggere config.json: " + ex.Message);
            }
            _prot = new HashSet<string>(_cfg.@protected.Select(Engine.Norm), StringComparer.OrdinalIgnoreCase);
            _known.Clear();
            foreach (var e in _cfg.services) { var k = "s:" + Engine.Norm(e.n); if (!_known.ContainsKey(k)) _known[k] = e; }
            foreach (var e in _cfg.processes) { var k = "p:" + Engine.Norm(e.n); if (!_known.ContainsKey(k)) _known[k] = e; }
            if (logInfo)
            {
                Term("info", "Lista di confronto (" + Engine.GetConfigSourceLabel() + "): " +
                     _cfg.services.Count + " servizi, " + _cfg.processes.Count + " processi, " + _cfg.@protected.Count + " protetti.");
            }
        }

        async Task Startup()
        {
            await RefreshLive();
            if (!_loadedSel && !Engine.HasSnapshot && _set.AutoSelect)
            {
                int n = SelectRec(false, true) + SelectRec(true, true);
                if (n > 0) Term("info", "Preselezionati " + n + " elementi consigliati (sicuri da chiudere). Controlla le liste e premi Avvia boost.");
            }
            UpdateCount();
        }

        // ---- Profili ----
        void PopulateProfileCombo()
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

        Profile GetActiveProfile()
        {
            var p = _store.Profiles.FirstOrDefault(x => string.Equals(x.Name, _store.ActiveProfile, StringComparison.OrdinalIgnoreCase));
            if (p == null && _store.Profiles.Count > 0) p = _store.Profiles[0];
            return p;
        }

        void LoadActiveProfileItems()
        {
            var profile = GetActiveProfile();
            _suppressSave = true;
            try
            {
                Custom.Clear();
                CustomSvc.Clear();
                if (profile != null && profile.Items != null && profile.Items.Count > 0)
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
                            IsSelected = i.IsSelected
                        };
                        Entry known;
                        if (_known.TryGetValue((i.IsService ? "s:" : "p:") + Engine.Norm(i.Name), out known) && !string.IsNullOrWhiteSpace(known.d))
                            item.Description = known.d;
                        (i.IsService ? CustomSvc : Custom).Add(item);
                    }
                    _loadedSel = true;
                    Term("info", "Profilo '" + profile.Name + "' caricato: " + CustomSvc.Count + " servizi, " + Custom.Count + " processi.");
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

        void SaveNow()
        {
            if (_suppressSave || _store == null) return;
            var profile = GetActiveProfile();
            if (profile == null) return;
            profile.Items = Custom.Concat(CustomSvc).Select(i => new SelItem
            {
                Name = i.Name,
                Display = i.Display,
                Level = i.Level,
                Group = i.Group,
                IsService = i.IsService,
                IsSelected = i.IsSelected
            }).ToList();
            Engine.SaveProfileStore(_store);
        }

        void QueueSave()
        {
            if (_suppressSave) return;
            _save.Stop();
            _save.Start();
        }

        void OnProfileChanged(object s, SelectionChangedEventArgs e)
        {
            if (_suppressProfileSwitch || ProfileCombo.SelectedItem == null) return;
            SaveNow();
            _store.ActiveProfile = ProfileCombo.SelectedItem.ToString();
            LoadActiveProfileItems();
            Engine.SaveProfileStore(_store);
        }

        void OnNewProfile(object s, RoutedEventArgs e)
        {
            var nameBox = new TextBox { Text = "Nuovo profilo", Margin = new Thickness(0, 0, 0, 12) };
            var presetCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 16) };
            presetCombo.Items.Add("Vuoto (solo consigliati attivi se attivo)");
            presetCombo.Items.Add("Preset: Competitivo (massime prestazioni)");
            presetCombo.Items.Add("Preset: Gaming + Streaming (mantiene OBS/Discord)");
            presetCombo.Items.Add("Preset: Leggero (solo consigliati sicuri)");
            presetCombo.SelectedIndex = 0;

            var panel = new StackPanel { Margin = new Thickness(22), Width = 340 };
            panel.Children.Add(new TextBlock { Text = "Crea nuovo profilo", FontFamily = new FontFamily("Bahnschrift"), FontSize = 19, Margin = new Thickness(0, 0, 0, 12) });
            panel.Children.Add(new TextBlock { Text = "Nome profilo", FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 0, 0, 4) });
            panel.Children.Add(nameBox);
            panel.Children.Add(new TextBlock { Text = "Base iniziale", FontSize = 12, Opacity = 0.7, Margin = new Thickness(0, 0, 0, 4) });
            panel.Children.Add(presetCombo);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var ok = new Button { Content = "Crea", Background = new SolidColorBrush(Color.FromRgb(0xFF, 0x3D, 0x6E)), Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "Annulla" };
            btns.Children.Add(ok);
            btns.Children.Add(cancel);
            panel.Children.Add(btns);

            var dlg = CreateDialog("Nuovo profilo", panel);
            bool accepted = false;
            ok.Click += (a, b) => { accepted = true; dlg.Close(); };
            cancel.Click += (a, b) => dlg.Close();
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
            if (idx == 0 && _set.AutoSelect)
            {
                SelectRec(false, true);
                SelectRec(true, true);
            }
            SaveNow();
            Term("info", "Creato profilo '" + prof.Name + "' (" + prof.Items.Count + " elementi).");
        }

        void OnRenameProfile(object s, RoutedEventArgs e)
        {
            var prof = GetActiveProfile();
            if (prof == null) return;
            var nameBox = new TextBox { Text = prof.Name, Margin = new Thickness(0, 0, 0, 16) };
            var panel = new StackPanel { Margin = new Thickness(22), Width = 320 };
            panel.Children.Add(new TextBlock { Text = "Rinomina profilo", FontFamily = new FontFamily("Bahnschrift"), FontSize = 19, Margin = new Thickness(0, 0, 0, 12) });
            panel.Children.Add(nameBox);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var ok = new Button { Content = "Salva", Background = new SolidColorBrush(Color.FromRgb(0xFF, 0x3D, 0x6E)), Margin = new Thickness(0, 0, 8, 0) };
            var cancel = new Button { Content = "Annulla" };
            btns.Children.Add(ok);
            btns.Children.Add(cancel);
            panel.Children.Add(btns);

            var dlg = CreateDialog("Rinomina profilo", panel);
            bool accepted = false;
            ok.Click += (a, b) => { accepted = true; dlg.Close(); };
            cancel.Click += (a, b) => dlg.Close();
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
            Term("info", "Profilo rinominato in '" + newName + "'.");
        }

        void OnDeleteProfile(object s, RoutedEventArgs e)
        {
            if (_store.Profiles.Count <= 1)
            {
                MessageBox.Show(this, "Deve rimanere almeno un profilo.", "Impossibile eliminare", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var prof = GetActiveProfile();
            if (prof == null) return;
            if (MessageBox.Show(this, "Eliminare il profilo '" + prof.Name + "'?", "Conferma eliminazione", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;

            _store.Profiles.Remove(prof);
            _store.ActiveProfile = _store.Profiles[0].Name;
            PopulateProfileCombo();
            LoadActiveProfileItems();
            Engine.SaveProfileStore(_store);
            Term("info", "Profilo '" + prof.Name + "' eliminato.");
        }

        // ---- Osservazione collezioni senza leak ----
        void Watch(ObservableCollection<Item> c)
        {
            c.CollectionChanged += (sender, e) =>
            {
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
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
                        PropertyChangedEventHandler handler;
                        if (_watchedHandlers.TryGetValue(oldItem, out handler))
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
                        PropertyChangedEventHandler handler = (o, a) =>
                        {
                            if (a.PropertyName == "IsSelected")
                            {
                                SetLive(item, item.IsSelected);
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

        void SetLive(Item i, bool on)
        {
            foreach (var l in (i.IsService ? LiveSvcs : LiveProcs).Where(x => Engine.Norm(x.Name) == Engine.Norm(i.Name)))
                l.IsAdded = on;
        }

        void SyncAllLiveAddedFlags()
        {
            foreach (var p in LiveProcs)
                p.IsAdded = Custom.Any(x => x.IsSelected && Engine.Norm(x.Name) == Engine.Norm(p.Name));
            foreach (var s in LiveSvcs)
                s.IsAdded = CustomSvc.Any(x => x.IsSelected && Engine.Norm(x.Name) == Engine.Norm(s.Name));
            if (_procView != null) _procView.Refresh();
            if (_svcView != null) _svcView.Refresh();
        }

        void UpdateCount()
        {
            int svcCount = CustomSvc.Count(i => i.IsSelected);
            int procCount = Custom.Count(i => i.IsSelected);

            var selectedProcNorms = new HashSet<string>(Custom.Where(i => i.IsSelected).Select(i => Engine.Norm(i.Name)), StringComparer.OrdinalIgnoreCase);
            long estBytes = 0;
            foreach (var lp in LiveProcs)
            {
                if (!lp.Locked && selectedProcNorms.Contains(Engine.Norm(lp.Name)))
                    estBytes += lp.Mem;
            }
            long estMb = estBytes / 1048576L;

            CountTxt.Text = estMb > 0
                ? svcCount + " servizi · " + procCount + " processi · ~" + estMb + " MB stimati"
                : svcCount + " servizi · " + procCount + " processi selezionati";
        }

        void Refresh()
        {
            bool boosted = Engine.HasSnapshot;
            bool noRestore = !_set.RestoreServices && !_set.RestoreProcesses;
            MainTxt.Text = boosted ? (noRestore ? "Termina boost" : "Ripristina") : "Avvia boost";
            var c = Engine.SnapshotCounts();
            Status.Text = boosted
                ? "Boost attivo: " + c.Item1 + " servizi fermati, " + c.Item2 + " processi chiusi."
                : "Nessun boost attivo. Il sistema e' com'era.";

            if (_set.AutoBoostEnabled && _set.AutoBoostGames.Count > 0)
            {
                AutoBadge.Visibility = Visibility.Visible;
                AutoBadge.Text = _watcher.ActiveGame != null
                    ? "Auto-Boost attivo (" + _watcher.ActiveGame + ")"
                    : "Auto-Boost pronto (" + _set.AutoBoostGames.Count + " giochi)";
            }
            else
            {
                AutoBadge.Visibility = Visibility.Collapsed;
            }
            _tray.UpdateStatus(boosted, _set.AutoBoostEnabled);
        }

        // ---- Terminale ----
        void Term(string kind, string text)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Brush col;
                switch (kind)
                {
                    case "cmd": col = CmdBrush; break;
                    case "ok": col = OkBrush; break;
                    case "warn": col = WarnBrush; break;
                    case "err": col = ErrBrush; break;
                    default: col = InfoBrush; break;
                }
                var run = new Run("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + text) { Foreground = col };
                LogBox.Document.Blocks.Add(new Paragraph(run) { Margin = new Thickness(0) });
                if (LogBox.Document.Blocks.Count > 600) LogBox.Document.Blocks.Remove(LogBox.Document.Blocks.FirstBlock);
                LogBox.ScrollToEnd();
            }));
        }

        string ExtractLogText()
        {
            return new TextRange(LogBox.Document.ContentStart, LogBox.Document.ContentEnd).Text;
        }

        void OnCopyLog(object s, RoutedEventArgs e)
        {
            try { Clipboard.SetText(ExtractLogText()); Term("info", "Log copiato negli appunti."); }
            catch { }
        }

        void OnExportLog(object s, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Title = "Esporta log terminale",
                Filter = "File di testo (*.txt)|*.txt|Log (*.log)|*.log",
                FileName = "hypeboost-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt"
            };
            if (dlg.ShowDialog(this) == true)
            {
                File.WriteAllText(dlg.FileName, ExtractLogText(), Encoding.UTF8);
                Term("info", "Log esportato in " + dlg.FileName);
            }
        }

        void OnClearLog(object s, RoutedEventArgs e)
        {
            LogBox.Document.Blocks.Clear();
        }

        // ---- Liste live + Ricerca/Filtri/Ordinamento ----
        async Task RefreshLive()
        {
            var prot = _prot;
            var res = await Task.Run(() => Tuple.Create(Engine.LivePrograms(prot), Engine.LiveServices(prot)));
            Classify(res.Item1, false);
            Classify(res.Item2, true);
            LiveProcs.Clear();
            foreach (var p in res.Item1) LiveProcs.Add(p);
            LiveSvcs.Clear();
            foreach (var s in res.Item2) LiveSvcs.Add(s);
            if (_procView != null) _procView.Refresh();
            if (_svcView != null) _svcView.Refresh();
            UpdateCount();
            Term("info", "Trovati " + res.Item1.Count + " processi e " + res.Item2.Count + " servizi attivi.");
        }

        void Classify(List<Item> items, bool svc)
        {
            var sel = svc ? CustomSvc : Custom;
            foreach (var i in items)
            {
                Entry k;
                if (_known.TryGetValue((svc ? "s:" : "p:") + Engine.Norm(i.Name), out k))
                {
                    i.Level = k.c;
                    i.Group = k.g;
                    if (!string.IsNullOrWhiteSpace(k.d))
                        i.Description = k.d;
                }
                i.IsAdded = sel.Any(x => x.IsSelected && Engine.Norm(x.Name) == Engine.Norm(i.Name));
            }
        }

        bool FilterCommon(object obj, string query, string pill)
        {
            var item = obj as Item;
            if (item == null) return false;

            if (pill == "selected")
            {
                if (!item.IsAdded) return false;
            }
            else if (pill != "all")
            {
                if (!string.Equals(item.Level, pill, StringComparison.OrdinalIgnoreCase)) return false;
            }

            if (string.IsNullOrWhiteSpace(query)) return true;
            string q = query.Trim();
            return (item.Display != null && item.Display.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                || (item.Name != null && item.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                || (item.Group != null && item.Group.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                || (item.Description != null && item.Description.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        bool FilterProc(object obj) { return FilterCommon(obj, ProcSearchBox != null ? ProcSearchBox.Text : "", _procPill); }
        bool FilterSvc(object obj) { return FilterCommon(obj, SvcSearchBox != null ? SvcSearchBox.Text : "", _svcPill); }

        void OnProcFilterChanged(object s, TextChangedEventArgs e) { if (_procView != null) _procView.Refresh(); }
        void OnSvcFilterChanged(object s, TextChangedEventArgs e) { if (_svcView != null) _svcView.Refresh(); }

        void OnProcPillChanged(object s, RoutedEventArgs e)
        {
            var rb = s as RadioButton;
            if (rb == null) return;
            _procPill = (rb.Tag as string) ?? "all";
            if (_procView != null) _procView.Refresh();
        }

        void OnSvcPillChanged(object s, RoutedEventArgs e)
        {
            var rb = s as RadioButton;
            if (rb == null) return;
            _svcPill = (rb.Tag as string) ?? "all";
            if (_svcView != null) _svcView.Refresh();
        }

        void ApplyProcSort()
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

        void ApplySvcSort()
        {
            if (_svcView == null || SvcSortBox == null) return;
            _svcView.SortDescriptions.Clear();
            _svcView.SortDescriptions.Add(new SortDescription("Locked", ListSortDirection.Ascending));
            if (SvcSortBox.SelectedIndex == 1)
                _svcView.SortDescriptions.Add(new SortDescription("Order", ListSortDirection.Ascending));
            _svcView.SortDescriptions.Add(new SortDescription("Display", ListSortDirection.Ascending));
        }

        void OnProcSortChanged(object s, SelectionChangedEventArgs e) { ApplyProcSort(); }
        void OnSvcSortChanged(object s, SelectionChangedEventArgs e) { ApplySvcSort(); }

        async void OnRefresh(object s, RoutedEventArgs e) { await RefreshLive(); }

        void Toggle(Item src, bool quiet = false)
        {
            if (src.Locked) return;
            var cus = src.IsService ? CustomSvc : Custom;
            var existing = cus.FirstOrDefault(i => Engine.Norm(i.Name) == Engine.Norm(src.Name));
            if (src.IsAdded)
            {
                if (existing != null) cus.Remove(existing);
                src.IsAdded = false;
                if (!quiet) Term("info", "Tolto dalla selezione: " + src.Name);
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
                        IsSelected = true
                    });
                }
                src.IsAdded = true;
                if (!quiet) Term("info", "Aggiunto alla selezione: " + src.Name);
            }
            if (_procPill == "selected" && !src.IsService && _procView != null) _procView.Refresh();
            if (_svcPill == "selected" && src.IsService && _svcView != null) _svcView.Refresh();
        }

        void OnAddLive(object s, RoutedEventArgs e)
        {
            e.Handled = true;
            var i = (s as FrameworkElement)?.DataContext as Item;
            if (i != null) Toggle(i);
        }

        void OnRowClick(object s, MouseButtonEventArgs e)
        {
            var i = (s as FrameworkElement)?.DataContext as Item;
            if (i != null) Toggle(i);
        }

        int SelectRec(bool svc, bool quiet)
        {
            var todo = (svc ? LiveSvcs : LiveProcs).Where(i => !i.Locked && i.Level == "consigliato" && !i.IsAdded).ToList();
            foreach (var i in todo) Toggle(i, true);
            if (!quiet) Term("info", todo.Count > 0 ? "Selezionati " + todo.Count + " elementi consigliati." : "Nessun elemento consigliato da aggiungere.");
            return todo.Count;
        }

        void OnSelectRec(object s, RoutedEventArgs e) { SelectRec(((s as FrameworkElement)?.Tag as string) == "s", false); }

        void OnRemove(object s, RoutedEventArgs e)
        {
            var i = (s as FrameworkElement)?.DataContext as Item;
            if (i == null) return;
            if (!(Custom.Remove(i) || CustomSvc.Remove(i))) return;
            SetLive(i, false);
            Term("info", "Eliminato dalla lista: " + i.Name);
        }

        void OnUnselectAll(object s, RoutedEventArgs e)
        {
            foreach (var i in Custom) i.IsSelected = false;
            foreach (var i in CustomSvc) i.IsSelected = false;
            SyncAllLiveAddedFlags();
            UpdateCount();
            Term("info", "Tutti gli elementi nel profilo sono stati deselezionati.");
        }

        void OnClearAdded(object s, RoutedEventArgs e)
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

        void OnDropDown(object s, EventArgs e)
        {
            Running.Clear();
            Process[] procs = Process.GetProcesses();
            try
            {
                var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in procs)
                {
                    try { if (!string.IsNullOrWhiteSpace(p.ProcessName)) names.Add(p.ProcessName); }
                    catch { }
                }
                foreach (var n in names) Running.Add(n);
            }
            finally
            {
                foreach (var p in procs) { try { p.Dispose(); } catch { } }
            }
        }

        void OnAddCustom(object s, RoutedEventArgs e)
        {
            var name = (CustomBox.Text ?? "").Trim();
            if (name.Length == 0) return;
            if (_prot.Contains(Engine.Norm(name))) { Term("warn", name + " e' un processo protetto e non puo' essere chiuso."); return; }
            var live = LiveProcs.FirstOrDefault(i => Engine.Norm(i.Name) == Engine.Norm(name));
            if (live != null) { if (!live.IsAdded) Toggle(live); }
            else if (!Custom.Any(i => Engine.Norm(i.Name) == Engine.Norm(name)))
            {
                Custom.Add(new Item { Name = name, Display = name, Level = "custom", IsSelected = true });
                Term("info", "Aggiunto alla selezione: " + name);
            }
            CustomBox.Text = "";
        }

        // ---- Auto-Boost & System Tray ----
        async void OnWatchedGameStarted(string gameName)
        {
            if (_busy || Engine.HasSnapshot) return;
            Term("info", "Gioco rilevato (" + gameName + "): avvio Auto-Boost...");
            _tray.ShowBalloon("HypeBoost Auto-Boost", "Gioco rilevato (" + gameName + "): avvio ottimizzazione...");
            await RunBoostAsync(true, true);
        }

        async void OnWatchedGameExited(string gameName)
        {
            if (_busy || !_set.AutoRestoreOnGameExit || !Engine.HasSnapshot) return;
            var snap = Engine.ReadSnapshot();
            if (snap == null || !snap.AutoStarted) return;
            Term("info", "Gioco chiuso (" + gameName + "): avvio ripristino automatico...");
            _tray.ShowBalloon("HypeBoost Auto-Boost", "Gioco terminato (" + gameName + "): ripristino in corso...");
            await RunRestoreAsync();
        }

        void RestoreFromTray()
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }

        void OnWindowClosing(object s, CancelEventArgs e)
        {
            SaveNow();
            if (_allowClose) return;

            if (_set.MinimizeToTray && (Engine.HasSnapshot || _set.AutoBoostEnabled))
            {
                e.Cancel = true;
                Hide();
                _tray.ShowBalloon("HypeBoost in background",
                    Engine.HasSnapshot
                        ? "Boost attivo: HypeBoost continua dalla barra di sistema."
                        : "Auto-Boost in ascolto nella barra di sistema.");
                return;
            }

            if (Engine.HasSnapshot)
            {
                var res = MessageBox.Show(
                    this,
                    "Il boost e' ancora attivo. Chiudendo HypeBoost ora i servizi/processi non verranno ripristinati automaticamente.\n\nVuoi uscire comunque?",
                    "Boost attivo",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (res != MessageBoxResult.Yes) e.Cancel = true;
            }
        }

        void OnWindowClosed(object s, EventArgs e)
        {
            _watcher.Dispose();
            _tray.Dispose();
        }

        // ---- Finestra Giochi Auto-Boost ----
        void OnManageGames(object s, RoutedEventArgs e)
        {
            var games = new ObservableCollection<string>(_set.AutoBoostGames.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            var inputBox = new ComboBox { IsEditable = true, Width = 240, Margin = new Thickness(0, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center };
            var addBtn = new Button { Content = "Aggiungi", Margin = new Thickness(0, 0, 8, 0) };
            var scanBtn = new Button { Content = "Scansiona Steam/Epic" };

            var topRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
            topRow.Children.Add(inputBox);
            topRow.Children.Add(addBtn);
            topRow.Children.Add(scanBtn);

            var list = new ListBox
            {
                Height = 200,
                Background = new SolidColorBrush(Color.FromRgb(0x14, 0x11, 0x1F)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x2E, 0x27, 0x45)),
                BorderThickness = new Thickness(1),
                ItemsSource = games,
                Margin = new Thickness(0, 0, 0, 12)
            };

            var rmBtn = new Button { Content = "Rimuovi selezionato", Margin = new Thickness(0, 0, 8, 0) };
            var closeBtn = new Button { Content = "Chiudi", HorizontalAlignment = HorizontalAlignment.Right };
            var bottomRow = new DockPanel();
            DockPanel.SetDock(rmBtn, Dock.Left);
            DockPanel.SetDock(closeBtn, Dock.Right);
            bottomRow.Children.Add(rmBtn);
            bottomRow.Children.Add(closeBtn);

            var panel = new StackPanel { Margin = new Thickness(22), MinWidth = 480 };
            panel.Children.Add(new TextBlock { Text = "Giochi monitorati (Auto-Boost)", FontFamily = new FontFamily("Bahnschrift"), FontSize = 20, Margin = new Thickness(0, 0, 0, 6) });
            panel.Children.Add(new TextBlock { Text = "Inserisci il nome del processo del gioco (es. VALORANT-Win64-Shipping o cs2):", Opacity = 0.7, FontSize = 12, Margin = new Thickness(0, 0, 0, 12) });
            panel.Children.Add(topRow);
            panel.Children.Add(list);
            panel.Children.Add(bottomRow);

            addBtn.Click += (a, b) =>
            {
                string val = Engine.Norm(inputBox.Text ?? "");
                if (val.Length == 0) return;
                if (!games.Any(x => Engine.Norm(x) == val)) games.Add(val);
                inputBox.Text = "";
            };
            rmBtn.Click += (a, b) =>
            {
                var sel = list.SelectedItem as string;
                if (sel != null) games.Remove(sel);
            };
            scanBtn.Click += async (a, b) =>
            {
                scanBtn.IsEnabled = false;
                scanBtn.Content = "Scansione...";
                var found = await Task.Run(() => GameWatcher.DiscoverInstalledGames());
                inputBox.Items.Clear();
                foreach (var g in found) inputBox.Items.Add(g);
                scanBtn.Content = "Scansiona Steam/Epic";
                scanBtn.IsEnabled = true;
                if (found.Count > 0) inputBox.IsDropDownOpen = true;
                else MessageBox.Show(this, "Nessun eseguibile di gioco trovato nelle cartelle standard Steam/Epic.", "Scansione", MessageBoxButton.OK, MessageBoxImage.Information);
            };

            var dlg = CreateDialog("Giochi Auto-Boost", panel);
            closeBtn.Click += (a, b) => dlg.Close();
            dlg.ShowDialog();

            _set.AutoBoostGames = games.ToList();
            _set.Save();
            Refresh();
        }

        // ---- Impostazioni ----
        void OnSettings(object s, RoutedEventArgs e)
        {
            var c1 = new CheckBox { Content = "Riattiva i servizi al ripristino", IsChecked = _set.RestoreServices, Margin = new Thickness(0, 0, 0, 10) };
            var c2 = new CheckBox { Content = "Riapri i processi chiusi al ripristino (de-elevati)", IsChecked = _set.RestoreProcesses, Margin = new Thickness(0, 0, 0, 10) };
            var c3 = new CheckBox { Content = "Preseleziona i consigliati al primo avvio", IsChecked = _set.AutoSelect, Margin = new Thickness(0, 0, 0, 10) };
            var c4 = new CheckBox { Content = "Attiva piano energetico Prestazioni Elevate/Eccellenti durante il boost", IsChecked = _set.SwitchPowerPlan, Margin = new Thickness(0, 0, 0, 10) };
            var c5 = new CheckBox { Content = "Riduci nella System Tray invece di chiudere quando il boost/Auto-Boost e' attivo", IsChecked = _set.MinimizeToTray, Margin = new Thickness(0, 0, 0, 10) };
            var c6 = new CheckBox { Content = "Auto-Boost automatico all'avvio di un gioco monitorato", IsChecked = _set.AutoBoostEnabled, Margin = new Thickness(0, 0, 0, 10) };
            var c7 = new CheckBox { Content = "Ripristina automaticamente alla chiusura del gioco", IsChecked = _set.AutoRestoreOnGameExit, Margin = new Thickness(0, 0, 0, 14) };

            var ghBox = new TextBox { Text = _set.GithubUrl ?? "", Width = 340, Margin = new Thickness(0, 0, 8, 0) };
            var openGh = new Button { Content = "Apri" };
            var ghRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 10) };
            ghRow.Children.Add(ghBox);
            ghRow.Children.Add(openGh);

            var manageGamesBtn = new Button { Content = "Gestisci giochi Auto-Boost (" + _set.AutoBoostGames.Count + ")...", Margin = new Thickness(0, 0, 8, 0) };
            var updateCfgBtn = new Button { Content = "Aggiorna definizioni", Margin = new Thickness(0, 0, 8, 0) };
            var checkRelBtn = new Button { Content = "Controlla aggiornamenti" };
            var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 14) };
            actionRow.Children.Add(manageGamesBtn);
            actionRow.Children.Add(updateCfgBtn);
            actionRow.Children.Add(checkRelBtn);

            var panel = new StackPanel { Margin = new Thickness(24) };
            panel.Children.Add(new TextBlock { Text = "Impostazioni", FontFamily = new FontFamily("Bahnschrift"), FontSize = 22, Margin = new Thickness(0, 0, 0, 14) });
            panel.Children.Add(c1);
            panel.Children.Add(c2);
            panel.Children.Add(c3);
            panel.Children.Add(c4);
            panel.Children.Add(c5);
            panel.Children.Add(c6);
            panel.Children.Add(c7);
            panel.Children.Add(new TextBlock { Text = "Repository GitHub (per link, aggiornamenti app e config.json):", FontSize = 12, Opacity = 0.7 });
            panel.Children.Add(ghRow);
            panel.Children.Add(actionRow);
            panel.Children.Add(new TextBlock
            {
                Text = "HypeBoost " + Engine.CurrentVersion + " · by Hypekagest · Config: " + Engine.GetConfigSourceLabel(),
                Opacity = 0.55,
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 16)
            });

            var close = new Button { Content = "Salva e chiudi", HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(20, 7, 20, 7) };
            panel.Children.Add(close);

            var win = CreateDialog("Impostazioni", panel);
            openGh.Click += (a, b) =>
            {
                string url = (ghBox.Text ?? "").Trim();
                if (string.IsNullOrWhiteSpace(url))
                {
                    MessageBox.Show(win, "Inserisci prima il link del repository GitHub.", "GitHub", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                catch (Exception ex) { MessageBox.Show(win, ex.Message, "Errore link", MessageBoxButton.OK, MessageBoxImage.Error); }
            };
            manageGamesBtn.Click += (a, b) =>
            {
                OnManageGames(null, null);
                manageGamesBtn.Content = "Gestisci giochi Auto-Boost (" + _set.AutoBoostGames.Count + ")...";
            };
            updateCfgBtn.Click += async (a, b) =>
            {
                string src = !string.IsNullOrWhiteSpace(_set.ConfigUpdateUrl) ? _set.ConfigUpdateUrl : ghBox.Text;
                updateCfgBtn.IsEnabled = false;
                try
                {
                    var updated = await Engine.DownloadConfigFromGithubAsync(src);
                    LoadConfigAndIndex(false);
                    await RefreshLive();
                    Term("ok", "Definizioni aggiornate da GitHub: " + updated.services.Count + " servizi, " + updated.processes.Count + " processi.");
                    MessageBox.Show(win, "Definizioni aggiornate con successo!", "Aggiornamento config.json", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    Term("err", "Aggiornamento definizioni fallito: " + ex.Message);
                    MessageBox.Show(win, ex.Message, "Aggiornamento definizioni", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                finally { updateCfgBtn.IsEnabled = true; }
            };
            checkRelBtn.Click += async (a, b) =>
            {
                checkRelBtn.IsEnabled = false;
                try
                {
                    var rel = await Engine.CheckLatestReleaseAsync(ghBox.Text);
                    if (rel.IsNewer)
                    {
                        if (MessageBox.Show(win, "Disponibile la nuova versione " + rel.TagName + "!\nVuoi aprire la pagina di download su GitHub?",
                            "Aggiornamento disponibile", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                            Process.Start(new ProcessStartInfo(rel.HtmlUrl) { UseShellExecute = true });
                    }
                    else
                    {
                        MessageBox.Show(win, "HypeBoost " + Engine.CurrentVersion + " e' gia' aggiornato (ultima release: " + rel.TagName + ").",
                            "Nessun aggiornamento", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(win, ex.Message, "Controllo aggiornamenti", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                finally { checkRelBtn.IsEnabled = true; }
            };
            close.Click += (a, b) => win.Close();
            win.ShowDialog();

            _set.RestoreServices = c1.IsChecked == true;
            _set.RestoreProcesses = c2.IsChecked == true;
            _set.AutoSelect = c3.IsChecked == true;
            _set.SwitchPowerPlan = c4.IsChecked == true;
            _set.MinimizeToTray = c5.IsChecked == true;
            _set.AutoBoostEnabled = c6.IsChecked == true;
            _set.AutoRestoreOnGameExit = c7.IsChecked == true;
            _set.GithubUrl = (ghBox.Text ?? "").Trim();
            _set.Save();

            _watcher.SetEnabled(_set.AutoBoostEnabled);
            Refresh();
            Term("info", "Impostazioni salvate: servizi " + (_set.RestoreServices ? "si'" : "no") +
                         ", processi " + (_set.RestoreProcesses ? "si'" : "no") +
                         ", power plan " + (_set.SwitchPowerPlan ? "si'" : "no") +
                         ", auto-boost " + (_set.AutoBoostEnabled ? "si'" : "no") + ".");
        }

        Window CreateDialog(string title, UIElement content)
        {
            return new Window
            {
                Title = title,
                Content = content,
                Owner = this,
                SizeToContent = SizeToContent.WidthAndHeight,
                MinWidth = 360,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = new SolidColorBrush(Color.FromRgb(0x1F, 0x1A, 0x2E)),
                Foreground = Brushes.White
            };
        }

        // ---- Boost / Ripristino ----
        void ReportProgress(int current, int total, string label)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                ProgressPanel.Visibility = Visibility.Visible;
                BoostProgress.Maximum = Math.Max(1, total);
                BoostProgress.Value = Math.Min(current, Math.Max(1, total));
                ProgressTxt.Text = label ?? "";
            }));
        }

        async void OnMain(object s, RoutedEventArgs e)
        {
            if (_busy) return;
            if (Engine.HasSnapshot) await RunRestoreAsync();
            else await RunBoostAsync(false, false);
        }

        async Task RunBoostAsync(bool autoStarted, bool skipConfirm)
        {
            if (_busy) return;
            var procs = Custom.Where(i => i.IsSelected).ToList();
            var svcs = CustomSvc.Where(i => i.IsSelected).ToList();
            if (procs.Count + svcs.Count == 0)
            {
                Term("warn", "Nessun elemento selezionato. Aggiungine dalle schede Processi attivi o Servizi attivi.");
                return;
            }
            if (!skipConfirm)
            {
                var crit = procs.Concat(svcs).Where(i => i.Level == "critico").ToList();
                if (crit.Count > 0)
                {
                    var txt = "Chiudere questi elementi puo' rompere funzioni di Windows o di alcuni giochi:\n\n" + string.Join("\n", crit.Select(i => "• " + i.Display));
                    if (MessageBox.Show(this, txt, "Elementi critici selezionati", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
                    { Term("warn", "Boost annullato."); return; }
                }
            }

            _busy = true;
            MainBtn.IsEnabled = false;
            ProgressPanel.Visibility = Visibility.Visible;
            BoostProgress.Value = 0;
            ProgressTxt.Text = "Preparazione boost...";
            try
            {
                Term("info", "Avvio boost (" + (autoStarted ? "Auto-Boost" : "manuale") + "): " + svcs.Count + " servizi, " + procs.Count + " processi selezionati.");
                var prot = _prot;
                var set = _set;
                await Task.Run(() => Engine.Boost(procs, svcs, prot, set, autoStarted, Term, ReportProgress));
            }
            finally
            {
                ProgressPanel.Visibility = Visibility.Collapsed;
                Refresh();
                await RefreshLive();
                MainBtn.IsEnabled = true;
                _busy = false;
            }
        }

        async Task RunRestoreAsync()
        {
            if (_busy) return;
            _busy = true;
            MainBtn.IsEnabled = false;
            ProgressPanel.Visibility = Visibility.Visible;
            BoostProgress.Value = 0;
            ProgressTxt.Text = "Ripristino in corso...";
            try
            {
                var set = _set;
                await Task.Run(() => Engine.Restore(Term, ReportProgress, set));
            }
            finally
            {
                ProgressPanel.Visibility = Visibility.Collapsed;
                Refresh();
                await RefreshLive();
                MainBtn.IsEnabled = true;
                _busy = false;
            }
        }
    }
}
