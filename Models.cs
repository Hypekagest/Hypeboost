using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Windows;
using System.Windows.Media;

namespace HypeBoost
{
    // ---- Configurazione (config.json): le chiavi restano minuscole per retrocompatibilita' ----
    public class Entry
    {
        public string n { get; set; } = "";
        public string d { get; set; } = "";
        public string c { get; set; } = "consigliato";
        public string g { get; set; } = "";
    }

    public class Defaults
    {
        public int version { get; set; } = 1;
        public string author { get; set; } = "Hypekagest";
        public List<Entry> services { get; set; } = new List<Entry>();
        public List<Entry> processes { get; set; } = new List<Entry>();
        public List<string> @protected { get; set; } = new List<string>();

        public void EnsureDefaults()
        {
            if (services == null) services = new List<Entry>();
            if (processes == null) processes = new List<Entry>();
            if (@protected == null) @protected = new List<string>();
        }
    }

    // ---- Snapshot, profili, selezione salvata ----
    public class ProcSnap
    {
        public string Name { get; set; }
        public string Path { get; set; }
        public string Arguments { get; set; }
        public string WorkingDirectory { get; set; }
    }

    public class Snapshot
    {
        public long Ticks { get; set; }
        public string PreviousPowerPlanGuid { get; set; }
        public bool AutoStarted { get; set; }
        public List<ProcSnap> Processes { get; set; } = new List<ProcSnap>();
        public List<string> Services { get; set; } = new List<string>();
        public DateTime Taken { get { return new DateTime(Ticks); } }

        public void EnsureDefaults()
        {
            if (Processes == null) Processes = new List<ProcSnap>();
            if (Services == null) Services = new List<string>();
        }
    }

    public class SelItem
    {
        public string Name { get; set; }
        public string Display { get; set; }
        public string Level { get; set; }
        public string Group { get; set; }
        public bool IsService { get; set; }
        public bool IsSelected { get; set; }
    }

    public class Selection
    {
        public List<SelItem> Items { get; set; } = new List<SelItem>();
    }

    public class Profile
    {
        public string Name { get; set; } = "Predefinito";
        public List<SelItem> Items { get; set; } = new List<SelItem>();

        public void EnsureDefaults()
        {
            if (string.IsNullOrWhiteSpace(Name)) Name = "Predefinito";
            if (Items == null) Items = new List<SelItem>();
        }
    }

    public class ProfileStore
    {
        public int Version { get; set; } = 1;
        public string ActiveProfile { get; set; } = "Predefinito";
        public List<Profile> Profiles { get; set; } = new List<Profile>();

        public void EnsureDefaults()
        {
            if (Profiles == null) Profiles = new List<Profile>();
            foreach (var p in Profiles) p.EnsureDefaults();
            if (string.IsNullOrWhiteSpace(ActiveProfile) && Profiles.Count > 0)
                ActiveProfile = Profiles[0].Name;
        }
    }

    public class Settings
    {
        public const string DefaultGithubUrl = "https://github.com/Hypekagest/Hypeboost";

        public int V { get; set; } = 3;
        public bool RestoreServices { get; set; } = false;
        public bool RestoreProcesses { get; set; } = false;
        public bool AutoSelect { get; set; } = true;
        public bool SwitchPowerPlan { get; set; } = false;
        public bool MinimizeToTray { get; set; } = true;
        public bool AutoBoostEnabled { get; set; } = false;
        public bool AutoRestoreOnGameExit { get; set; } = true;
        public List<string> AutoBoostGames { get; set; } = new List<string>();
        public string GithubUrl { get; set; } = DefaultGithubUrl;
        public string ConfigUpdateUrl { get; set; } = "";

        static string F { get { return Path.Combine(Engine.AppDir, "settings.json"); } }

        public void EnsureDefaults()
        {
            if (AutoBoostGames == null) AutoBoostGames = new List<string>();
            if (string.IsNullOrWhiteSpace(GithubUrl)) GithubUrl = DefaultGithubUrl;
            if (ConfigUpdateUrl == null) ConfigUpdateUrl = "";
        }

        public static Settings Load()
        {
            try
            {
                if (!File.Exists(F)) return new Settings { V = 3 };
                var s = Json.Read<Settings>(File.ReadAllText(F, Encoding.UTF8));
                if (s == null || s.V < 2) return new Settings { V = 3 };
                s.EnsureDefaults();
                if (s.V < 3)
                {
                    s.MinimizeToTray = true;
                    s.AutoRestoreOnGameExit = true;
                    s.V = 3;
                }
                return s;
            }
            catch { return new Settings { V = 3 }; }
        }

        public void Save()
        {
            V = 3;
            EnsureDefaults();
            try { Json.WriteFileAtomic(F, Json.Write(this)); } catch { }
        }
    }

    public class GithubReleaseInfo
    {
        public string TagName { get; set; }
        public string HtmlUrl { get; set; }
        public string Name { get; set; }
        public bool IsNewer { get; set; }
    }

    // ---- Elemento mostrato nelle liste ----
    public class Item : INotifyPropertyChanged
    {
        static readonly Brush RowAddedBrush = Freeze(new SolidColorBrush(Color.FromArgb(45, 255, 61, 110)));
        static readonly Brush RowTransparentBrush = Freeze(new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)));
        static readonly Brush LevelConsigliatoBrush = Freeze(new SolidColorBrush(Color.FromRgb(61, 220, 151)));
        static readonly Brush LevelValutareBrush = Freeze(new SolidColorBrush(Color.FromRgb(255, 176, 32)));
        static readonly Brush LevelCriticoBrush = Freeze(new SolidColorBrush(Color.FromRgb(255, 77, 94)));
        static readonly Brush LevelCustomBrush = Freeze(new SolidColorBrush(Color.FromRgb(55, 214, 232)));
        static readonly Brush LevelAltroBrush = Freeze(new SolidColorBrush(Color.FromRgb(140, 140, 160)));

        static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        public event PropertyChangedEventHandler PropertyChanged;
        void Raise(params string[] names)
        {
            var h = PropertyChanged;
            if (h == null) return;
            foreach (var n in names) h(this, new PropertyChangedEventArgs(n));
        }

        public string Name { get; set; } = "";
        public string Display { get; set; } = "";
        public string Level { get; set; } = "altro";
        public string Group { get; set; } = "";
        public string Description { get; set; } = "";
        public string Publisher { get; set; } = "";
        public bool Locked { get; set; }
        public bool IsService { get; set; }
        public long Mem { get; set; }
        public double CpuPercent { get; set; }
        public int InstanceCount { get; set; } = 1;
        public string Detail { get; set; } = "";

        bool _sel;
        public bool IsSelected
        {
            get { return _sel; }
            set { if (_sel == value) return; _sel = value; Raise("IsSelected"); }
        }

        bool _added;
        public bool IsAdded
        {
            get { return _added; }
            set
            {
                if (_added == value) return;
                _added = value;
                Raise("IsAdded", "ActionText", "RowBrush", "AddedMark");
            }
        }

        public double Dim { get { return Locked ? 0.35 : 1.0; } }
        public Visibility CanAdd { get { return Locked ? Visibility.Collapsed : Visibility.Visible; } }
        public string ActionText { get { return IsAdded ? "Rimuovi" : "Aggiungi"; } }
        public string AddedMark { get { return IsAdded ? "✓ in lista" : ""; } }
        public string CpuText { get { return IsService || Locked || CpuPercent < 0.05 ? "" : CpuPercent.ToString("0.0") + "%"; } }
        public int Order
        {
            get
            {
                switch (Level)
                {
                    case "consigliato": return 0;
                    case "da valutare": return 1;
                    case "critico": return 2;
                    case "custom": return 3;
                    default: return 4;
                }
            }
        }

        public Brush RowBrush { get { return IsAdded ? RowAddedBrush : RowTransparentBrush; } }
        public Brush LevelBrush
        {
            get
            {
                switch (Level)
                {
                    case "consigliato": return LevelConsigliatoBrush;
                    case "da valutare": return LevelValutareBrush;
                    case "critico": return LevelCriticoBrush;
                    case "custom": return LevelCustomBrush;
                    default: return LevelAltroBrush;
                }
            }
        }

        public string TooltipText
        {
            get
            {
                var sb = new StringBuilder();
                sb.Append(Display);
                if (!string.IsNullOrWhiteSpace(Name) && !Name.Equals(Display, StringComparison.OrdinalIgnoreCase))
                    sb.Append(" (").Append(Name).Append(')');
                if (!string.IsNullOrWhiteSpace(Group))
                    sb.Append("\nCategoria: ").Append(Group);
                if (!string.IsNullOrWhiteSpace(Description))
                    sb.Append("\nNote: ").Append(Description);
                if (!string.IsNullOrWhiteSpace(Publisher))
                    sb.Append("\nProduttore: ").Append(Publisher);
                if (!IsService && Mem > 0)
                    sb.Append("\nMemoria privata: ").Append(Mem / 1048576).Append(" MB");
                if (!IsService && CpuPercent >= 0.05)
                    sb.Append(" · CPU: ").Append(CpuPercent.ToString("0.0")).Append('%');
                if (Locked)
                    sb.Append("\nStato: elemento protetto o non arrestabile");
                return sb.ToString();
            }
        }
    }

    public static class Json
    {
        public static string Write(object o)
        {
            using (var ms = new MemoryStream())
            {
                new DataContractJsonSerializer(o.GetType()).WriteObject(ms, o);
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static T Read<T>(string text)
        {
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(text)))
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(ms);
        }

        public static void WriteFileAtomic(string path, string content)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, Encoding.UTF8);
            if (File.Exists(path))
            {
                try { File.Replace(tmp, path, null); return; }
                catch { File.Delete(path); }
            }
            File.Move(tmp, path);
        }
    }
}
