using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace HypeBoost.Views;

/// <summary>
/// Always-on-top, click-through HypeBoost gaming micro-HUD overlay (zero DLL injection).
/// </summary>
public partial class GamingOverlayWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExTopMost = 0x00000008;

    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint GwHwndPrev = 3;

    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new(StringComparer.OrdinalIgnoreCase);

    private HudOverlaySettings _settings = new();
    private readonly DispatcherTimer _topmostWatchdog;
    private IntPtr _lastForegroundHwnd = IntPtr.Zero;
    private double _lastW;
    private double _lastH;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [DllImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr hWnd);

    private static SolidColorBrush GetBrush(string? hex, Color fallback)
    {
        string key = string.IsNullOrWhiteSpace(hex) ? $"#{fallback.R:X2}{fallback.G:X2}{fallback.B:X2}" : hex;
        if (BrushCache.TryGetValue(key, out var cached)) return cached;
        try
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(key));
            b.Freeze();
            if (BrushCache.Count < 32) BrushCache[key] = b;
            return b;
        }
        catch
        {
            var b = new SolidColorBrush(fallback);
            b.Freeze();
            return b;
        }
    }

    public GamingOverlayWindow()
    {
        InitializeComponent();
        Owner = null;
        SourceInitialized += (_, _) => { ApplyClickThroughAndTopmost(); RepositionOverlay(); };
        Loaded += (_, _) => { ApplyClickThroughAndTopmost(); RepositionOverlay(); };
        SizeChanged += (_, _) =>
        {
            if (Math.Abs(ActualWidth - _lastW) >= 8.0 || Math.Abs(ActualHeight - _lastH) >= 6.0)
            {
                _lastW = ActualWidth;
                _lastH = ActualHeight;
                RepositionOverlay();
            }
        };
        Deactivated += (_, _) => EnforceTopMost(true);

        _topmostWatchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _topmostWatchdog.Tick += (_, _) => EnforceTopMost(false);
        _topmostWatchdog.Start();
        Closed += (_, _) => _topmostWatchdog.Stop();
    }

    private void ApplyClickThroughAndTopmost()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int ex = GetWindowLong(hwnd, GwlExStyle);
            SetWindowLong(hwnd, GwlExStyle, ex | WsExTransparent | WsExToolWindow | WsExNoActivate | WsExTopMost);
            EnforceTopMost(true);
        }
        catch { }
    }

    private static bool IsBuriedUnderVisibleWindow(IntPtr hwnd)
    {
        IntPtr prev = GetWindow(hwnd, GwHwndPrev);
        int hops = 0;
        while (prev != IntPtr.Zero && hops++ < 16)
        {
            if (IsWindowVisible(prev)) return true;
            prev = GetWindow(prev, GwHwndPrev);
        }
        return false;
    }

    public void EnforceTopMost(bool force = false)
    {
        try
        {
            if (!IsVisible) return;
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            IntPtr fg = GetForegroundWindow();
            bool fgChanged = fg != IntPtr.Zero && fg != _lastForegroundHwnd;
            if (fg != IntPtr.Zero) _lastForegroundHwnd = fg;

            bool missingFlag = (GetWindowLong(hwnd, GwlExStyle) & WsExTopMost) == 0;
            bool buried = !force && !fgChanged && !missingFlag && IsBuriedUnderVisibleWindow(hwnd);
            if (!force && !fgChanged && !missingFlag && !buried) return;
            SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
        catch { }
    }

    public void ApplySettings(HudOverlaySettings settings)
    {
        _settings = settings ?? new HudOverlaySettings();
        byte alpha = (byte)Math.Clamp((int)Math.Round(_settings.OpacityPercent * 2.55), 100, 245);
        var bg = new SolidColorBrush(Color.FromArgb(alpha, 0x14, 0x11, 0x1F));
        bg.Freeze();
        RootHudBorder.Background = bg;

        MetricsHost.Orientation = _settings.IsVerticalLayout ? Orientation.Vertical : Orientation.Horizontal;
        Thickness m = _settings.IsVerticalLayout ? new Thickness(0, 0, 0, 4) : new Thickness(0, 0, 10, 0);
        foreach (var child in MetricsHost.Children.OfType<FrameworkElement>())
            child.Margin = m;

        double fs = Math.Clamp(_settings.FontSize, 10, 16);
        TxtBrand.FontSize = fs + 0.5;
        TxtStatus.FontSize = Math.Max(9.5, fs - 0.5);
        TxtFps.FontSize = fs;
        TxtLow1.FontSize = fs;
        TxtFt.FontSize = fs;
        TxtStutter.FontSize = fs;
        TxtRam.FontSize = fs;
        TxtTimer.FontSize = fs;
        TxtBottleneck.FontSize = fs;
        TxtRyzenTuner.FontSize = fs;

        TxtStatus.Visibility = _settings.ShowStatus ? Visibility.Visible : Visibility.Collapsed;
        PillFps.Visibility = _settings.ShowFps ? Visibility.Visible : Visibility.Collapsed;
        PillLow1.Visibility = _settings.ShowOnePercentLow ? Visibility.Visible : Visibility.Collapsed;
        PillFt.Visibility = _settings.ShowFrametime ? Visibility.Visible : Visibility.Collapsed;
        PillStutter.Visibility = _settings.ShowStutter ? Visibility.Visible : Visibility.Collapsed;
        PillRam.Visibility = _settings.ShowRam ? Visibility.Visible : Visibility.Collapsed;
        PillTimer.Visibility = _settings.ShowTimer ? Visibility.Visible : Visibility.Collapsed;
        PillBottleneck.Visibility = _settings.ShowBottleneck ? Visibility.Visible : Visibility.Collapsed;
        if (!_settings.ShowRyzenTuner) PillRyzenTuner.Visibility = Visibility.Collapsed;

        UpdateLayout();
        RepositionOverlay();
        EnforceTopMost(true);
    }

    public void UpdateTelemetry(HudTelemetrySnapshot snap)
    {
        TxtStatus.Text = snap.StatusText;
        TxtStatus.Foreground = GetBrush(snap.StatusColorHex, Color.FromRgb(0x37, 0xD6, 0xE8));
        TxtFps.Text = snap.FpsText;
        TxtFps.Foreground = GetBrush(snap.FpsColorHex, Color.FromRgb(0x37, 0xD6, 0xE8));
        TxtLow1.Text = snap.OnePctLowText;
        TxtFt.Text = snap.FrametimeText;
        TxtStutter.Text = snap.StutterText;
        TxtStutter.Foreground = GetBrush(snap.StutterColorHex, Color.FromRgb(0x3D, 0xDC, 0x97));
        TxtRam.Text = snap.RamText;
        TxtTimer.Text = snap.TimerText;
        TxtBottleneck.Text = snap.BottleneckText;
        TxtBottleneck.Foreground = GetBrush(snap.BottleneckColorHex, Color.FromRgb(0x94, 0xA0, 0xB8));
        bool showRt = _settings.ShowRyzenTuner && !string.IsNullOrWhiteSpace(snap.RyzenTunerText);
        PillRyzenTuner.Visibility = showRt ? Visibility.Visible : Visibility.Collapsed;
        if (showRt)
        {
            TxtRyzenTuner.Text = snap.RyzenTunerText;
            TxtRyzenTuner.Foreground = GetBrush(snap.RyzenTunerColorHex, Color.FromRgb(0xE8, 0x76, 0x35));
        }
    }

    private void RepositionOverlay()
    {
        try
        {
            Rect area = SystemParameters.WorkArea;
            double w = ActualWidth > 20 ? ActualWidth : 420;
            double h = ActualHeight > 16 ? ActualHeight : 34;
            const double pad = 16;

            switch (_settings.Position)
            {
                case HudPosition.TopCenter:
                    Left = area.Left + Math.Max(pad, (area.Width - w) / 2.0);
                    Top = area.Top + pad;
                    break;
                case HudPosition.TopRight:
                    Left = Math.Max(area.Left + pad, area.Right - w - pad);
                    Top = area.Top + pad;
                    break;
                case HudPosition.BottomLeft:
                    Left = area.Left + pad;
                    Top = Math.Max(area.Top + pad, area.Bottom - h - pad);
                    break;
                case HudPosition.BottomRight:
                    Left = Math.Max(area.Left + pad, area.Right - w - pad);
                    Top = Math.Max(area.Top + pad, area.Bottom - h - pad);
                    break;
                default:
                    Left = area.Left + pad;
                    Top = area.Top + pad;
                    break;
            }
        }
        catch { }
    }
}
