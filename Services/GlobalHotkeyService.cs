using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace HypeBoost;

/// <summary>
/// Global Win32 Hotkey manager:
/// - Ctrl + Alt + B: Toggle Boost / Ripristina
/// - Ctrl + Alt + R: Pulizia Standby List RAM
/// - Ctrl + Alt + H: Toggle Gaming Micro-HUD Overlay
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const int WmHotKey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkB = 0x42;
    private const uint VkH = 0x48;
    private const uint VkR = 0x52;

    public const int HotkeyIdToggleBoost = 0x8101;
    public const int HotkeyIdPurgeRam = 0x8102;
    public const int HotkeyIdToggleHud = 0x8103;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private bool _regBoost;
    private bool _regPurge;
    private bool _regHud;

    public event EventHandler? ToggleBoostPressed;
    public event EventHandler? PurgeRamPressed;
    public event EventHandler? ToggleHudPressed;
    public bool AreHotkeysActive => _regBoost || _regPurge || _regHud;

    public void Attach(Window window, bool enableHotkeys)
    {
        Detach();
        if (!enableHotkeys) return;

        _hwnd = new WindowInteropHelper(window).Handle;
        if (_hwnd == IntPtr.Zero) return;

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        _regBoost = RegisterHotKey(_hwnd, HotkeyIdToggleBoost, ModControl | ModAlt | ModNoRepeat, VkB);
        _regPurge = RegisterHotKey(_hwnd, HotkeyIdPurgeRam, ModControl | ModAlt | ModNoRepeat, VkR);
        _regHud = RegisterHotKey(_hwnd, HotkeyIdToggleHud, ModControl | ModAlt | ModNoRepeat, VkH);
    }

    public void Detach()
    {
        if (_hwnd != IntPtr.Zero)
        {
            if (_regBoost) { try { UnregisterHotKey(_hwnd, HotkeyIdToggleBoost); } catch { } _regBoost = false; }
            if (_regPurge) { try { UnregisterHotKey(_hwnd, HotkeyIdPurgeRam); } catch { } _regPurge = false; }
            if (_regHud) { try { UnregisterHotKey(_hwnd, HotkeyIdToggleHud); } catch { } _regHud = false; }
        }
        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
        _hwnd = IntPtr.Zero;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotKey)
        {
            int id = unchecked((int)wParam.ToInt64());
            if (id == HotkeyIdToggleBoost)
            {
                ToggleBoostPressed?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
            else if (id == HotkeyIdPurgeRam)
            {
                PurgeRamPressed?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
            else if (id == HotkeyIdToggleHud)
            {
                ToggleHudPressed?.Invoke(this, EventArgs.Empty);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    public void Dispose() => Detach();
}
