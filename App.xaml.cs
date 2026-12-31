using System.IO;
using System.Windows;

namespace HypeBoost;

public partial class App : Application
{
    public static bool IsStartupLaunch { get; private set; }

    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            try
            {
                Directory.CreateDirectory(Engine.AppDir);
                File.AppendAllText(Path.Combine(Engine.AppDir, "crash.log"),
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n{e.Exception}\n\n");
            }
            catch { }
            MessageBox.Show(e.Exception.Message, "HypeBoost: errore", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        IsStartupLaunch = e.Args.Any(a => a.Equals("--startup", StringComparison.OrdinalIgnoreCase));
        base.OnStartup(e);
    }
}
