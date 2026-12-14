using System;
using System.IO;
using System.Windows;
namespace HypeBoost
{
    public partial class App : Application
    {
        public App()
        {
            // Se qualcosa va storto mostra l'errore e lo salva, invece di chiudersi in silenzio
            DispatcherUnhandledException += (s, e) =>
            {
                try { Directory.CreateDirectory(Engine.AppDir); File.AppendAllText(Path.Combine(Engine.AppDir, "crash.log"), DateTime.Now + "\n" + e.Exception + "\n\n"); } catch { }
                MessageBox.Show(e.Exception.Message, "HypeBoost: errore", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
        }
    }
}
