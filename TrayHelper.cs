using System;
using System.Drawing;
using System.Windows.Forms;
using WpfApp = System.Windows.Application;

namespace HypeBoost
{
    // Isolato in questo file per evitare collisioni tra System.Windows.Forms e WPF
    public sealed class TrayHelper : IDisposable
    {
        readonly NotifyIcon _icon;
        readonly ToolStripMenuItem _toggleItem;
        bool _disposed;

        public event Action OpenRequested;
        public event Action ToggleBoostRequested;
        public event Action ExitRequested;

        public TrayHelper()
        {
            Icon appIcon = SystemIcons.Application;
            try
            {
                var stream = WpfApp.GetResourceStream(new Uri("pack://application:,,,/icon.ico"));
                if (stream != null)
                {
                    using (stream.Stream)
                        appIcon = new Icon(stream.Stream);
                }
            }
            catch { }

            var menu = new ContextMenuStrip();
            var openItem = new ToolStripMenuItem("Apri HypeBoost");
            openItem.Click += (s, e) => { var h = OpenRequested; if (h != null) h(); };

            _toggleItem = new ToolStripMenuItem("Avvia boost");
            _toggleItem.Click += (s, e) => { var h = ToggleBoostRequested; if (h != null) h(); };

            var exitItem = new ToolStripMenuItem("Esci");
            exitItem.Click += (s, e) => { var h = ExitRequested; if (h != null) h(); };

            menu.Items.Add(openItem);
            menu.Items.Add(_toggleItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exitItem);

            _icon = new NotifyIcon
            {
                Icon = appIcon,
                Text = "HypeBoost",
                ContextMenuStrip = menu,
                Visible = true
            };
            _icon.DoubleClick += (s, e) => { var h = OpenRequested; if (h != null) h(); };
        }

        public void UpdateStatus(bool boosted, bool autoBoost)
        {
            if (_disposed) return;
            _toggleItem.Text = boosted ? "Termina / Ripristina boost" : "Avvia boost";
            string status = boosted ? "Boost attivo" : (autoBoost ? "Auto-Boost in ascolto" : "Pronto");
            string tip = "HypeBoost · " + status;
            _icon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        public void ShowBalloon(string title, string text, ToolTipIcon icon = ToolTipIcon.Info)
        {
            if (_disposed || !_icon.Visible) return;
            try { _icon.ShowBalloonTip(3000, title, text, icon); } catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _icon.Visible = false; _icon.Dispose(); } catch { }
        }
    }
}
