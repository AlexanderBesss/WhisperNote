using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace WhisperNote.Services;

public sealed class TrayIconService : IDisposable
{
    // Shell tooltips are truncated past 63 characters.
    const int MaxTooltipLength = 63;
    const string ActiveIconResourceName = "WhisperNote.TrayIcon.ico";
    const string IdleIconResourceName = "WhisperNote.TrayIconIdle.ico";

    const int WH_MOUSE_LL = 14;
    const int WM_LBUTTONDOWN = 0x0201;
    const int WM_MBUTTONDOWN = 0x0207;
    const int WM_RBUTTONDOWN = 0x0204;
    const int WM_XBUTTONDOWN = 0x020B;

    delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT
    {
        public int x;
        public int y;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    const int BlinkStepMs = 50;
    const int BlinkHalfCycleSteps = 14;
    const double BlinkMinOpacity = 0.2;

    readonly WinForms.NotifyIcon _notifyIcon;
    readonly Icon _activeIcon;
    readonly Icon _idleIcon;
    readonly List<Icon> _blinkFrames = new();
    readonly WinForms.Timer _blinkTimer;
    readonly HookProc _mouseHookCallback;
    IntPtr _mouseHook;
    Rect? _menuBounds;
    DateTime? _outsideClickClosedAt;
    bool _blinking;
    int _blinkFrame;
    ContextMenu? _menu;
    MenuItem? _menuOpenItem;
    MenuItem? _menuExitItem;

    public event EventHandler? RestoreRequested;
    public event EventHandler? ExitRequested;

    public TrayIconService(string tooltip)
    {
        _activeIcon = LoadIcon(ActiveIconResourceName);
        _idleIcon = LoadIcon(IdleIconResourceName);
        _mouseHookCallback = MouseHookCallback;

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _idleIcon,
            Text = Trim(tooltip),
            Visible = true
        };
        _notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
                RestoreRequested?.Invoke(this, EventArgs.Empty);
            else if (e.Button == WinForms.MouseButtons.Right)
            {
                // A right press on the icon first closes an open menu through the
                // outside-click hook; that press's release must not reopen it.
                if (_outsideClickClosedAt is { } closedAt
                    && (DateTime.UtcNow - closedAt).TotalSeconds < 1.0)
                {
                    _outsideClickClosedAt = null;
                    return;
                }
                _outsideClickClosedAt = null;
                ShowMenu();
            }
        };

        _blinkTimer = new WinForms.Timer { Interval = BlinkStepMs };
        _blinkTimer.Tick += (_, _) =>
        {
            _blinkFrame = (_blinkFrame + 1) % _blinkFrames.Count;
            _notifyIcon.Icon = _blinkFrames[_blinkFrame];
        };
    }

    void ShowMenu()
    {
        if (_menu != null && _menu.IsOpen)
        {
            CloseMenu();
            return;
        }
        _menu ??= BuildMenu();
        _menu.IsOpen = true;
        InstallMouseHook();
        Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Render, CaptureMenuBounds);
    }

    void CloseMenu()
    {
        if (_menu?.IsOpen == true)
            _menu.IsOpen = false;
        UninstallMouseHook();
    }

    void CaptureMenuBounds()
    {
        _menuBounds = null;
        if (_menu?.IsOpen != true
            || _menuOpenItem is not UIElement open || _menuExitItem is not UIElement exit
            || open.RenderSize.IsEmpty || exit.RenderSize.IsEmpty)
            return;

        var dpi = VisualTreeHelper.GetDpi(open);
        var openTop = open.PointToScreen(new System.Windows.Point(0, 0));
        var exitTop = exit.PointToScreen(new System.Windows.Point(0, 0));
        var left = Math.Min(openTop.X, exitTop.X);
        var top = Math.Min(openTop.Y, exitTop.Y);
        var right = Math.Max(openTop.X + open.RenderSize.Width, exitTop.X + exit.RenderSize.Width);
        var bottom = Math.Max(openTop.Y + open.RenderSize.Height, exitTop.Y + exit.RenderSize.Height);
        // The menu Border's padding around the items.
        var pad = 4 * Math.Max(dpi.DpiScaleX, dpi.DpiScaleY);
        _menuBounds = new Rect(
            left * dpi.DpiScaleX - pad,
            top * dpi.DpiScaleY - pad,
            (right - left) * dpi.DpiScaleX + pad * 2,
            (bottom - top) * dpi.DpiScaleY + pad * 2);
    }

    void InstallMouseHook()
    {
        if (_mouseHook != IntPtr.Zero)
            return;
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseHookCallback, IntPtr.Zero, 0);
        if (_mouseHook == IntPtr.Zero)
            Logger.Error($"Tray menu mouse hook install failed: {Marshal.GetLastWin32Error()}");
    }

    void UninstallMouseHook()
    {
        _menuBounds = null;
        if (_mouseHook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
    }

    IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        var hook = _mouseHook;
        if (nCode >= 0 && _menu?.IsOpen == true && _menuBounds is Rect bounds)
        {
            var message = (int)wParam;
            if (message is WM_LBUTTONDOWN or WM_MBUTTONDOWN or WM_RBUTTONDOWN or WM_XBUTTONDOWN)
            {
                var hookStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
                if (!bounds.Contains(new System.Windows.Point(hookStruct.x, hookStruct.y)))
                {
                    _outsideClickClosedAt = DateTime.UtcNow;
                    CloseMenu();
                }
            }
        }
        return CallNextHookEx(hook, nCode, wParam, lParam);
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    ContextMenu BuildMenu()
    {
        var resources = Application.Current.Resources;

        var menu = new ContextMenu
        {
            Style = resources["TrayContextMenu"] as Style,
            Placement = PlacementMode.MousePoint
        };
        menu.Closed += (_, _) => UninstallMouseHook();

        var itemStyle = resources["TrayMenuItem"] as Style;
        var openItem = new MenuItem { Header = "Open WhisperNote", Style = itemStyle };
        openItem.Click += (_, _) =>
        {
            CloseMenu();
            RestoreRequested?.Invoke(this, EventArgs.Empty);
        };
        var exitItem = new MenuItem { Header = "Exit", Style = itemStyle };
        exitItem.Click += (_, _) =>
        {
            CloseMenu();
            ExitRequested?.Invoke(this, EventArgs.Empty);
        };

        menu.Items.Add(openItem);
        menu.Items.Add(new Separator { Style = resources["TrayMenuSeparator"] as Style });
        menu.Items.Add(exitItem);
        _menuOpenItem = openItem;
        _menuExitItem = exitItem;
        return menu;
    }

    public string Tooltip
    {
        set => _notifyIcon.Text = Trim(value);
    }

    internal Icon ActiveIcon => _activeIcon;
    internal Icon IdleIcon => _idleIcon;

    public void SetState(bool recording, bool processing)
    {
        if (recording)
        {
            if (!_blinking)
                StartBlinking();
            return;
        }

        StopBlinking();
        _notifyIcon.Icon = processing ? _activeIcon : _idleIcon;
    }

    void StartBlinking()
    {
        if (_blinkFrames.Count == 0)
            BuildBlinkFrames();
        if (_blinkFrames.Count == 0)
        {
            _notifyIcon.Icon = _idleIcon;
            return;
        }

        _blinking = true;
        _blinkFrame = 0;
        _notifyIcon.Icon = _blinkFrames[0];
        _blinkTimer.Start();
    }

    void StopBlinking()
    {
        _blinkTimer.Stop();
        _blinking = false;
    }

    void BuildBlinkFrames()
    {
        try
        {
            using var source = _idleIcon.ToBitmap();
            for (var step = 0; step <= BlinkHalfCycleSteps; step++)
                AddFrame(source, 1.0 - (1.0 - BlinkMinOpacity) * step / BlinkHalfCycleSteps);
            for (var step = BlinkHalfCycleSteps - 1; step >= 1; step--)
                AddFrame(source, 1.0 - (1.0 - BlinkMinOpacity) * step / BlinkHalfCycleSteps);
        }
        catch (Exception ex)
        {
            Logger.Error($"Tray blink frames failed: {ex.Message}");
            DisposeBlinkFrames();
        }

        void AddFrame(Bitmap source, double opacity)
        {
            var frame = new Bitmap(source.Width, source.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            for (var y = 0; y < source.Height; y++)
            {
                for (var x = 0; x < source.Width; x++)
                {
                    var p = source.GetPixel(x, y);
                    if (IsRingRed(p) && p.A > 0)
                        p = System.Drawing.Color.FromArgb((int)Math.Round(p.A * opacity), p.R, p.G, p.B);
                    frame.SetPixel(x, y, p);
                }
            }

            var handle = frame.GetHicon();
            try
            {
                using var icon = Icon.FromHandle(handle);
                // Icon.FromHandle borrows the GDI handle; clone the icon before DestroyIcon frees it.
                _blinkFrames.Add((Icon)icon.Clone());
            }
            finally
            {
                DestroyIcon(handle);
                frame.Dispose();
            }
        }

        static bool IsRingRed(System.Drawing.Color p) => p.R > 150 && p.R - p.G > 60 && p.R - p.B > 60;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool DestroyIcon(IntPtr handle);

    public static ImageSource? LoadWindowImage()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ActiveIconResourceName);
            if (stream == null)
                return null;

            var decoder = new IconBitmapDecoder(
                stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return decoder.Frames.Count > 0 ? decoder.Frames[0] : null;
        }
        catch (Exception ex)
        {
            Logger.Error($"Window icon load failed: {ex.Message}");
            return null;
        }
    }

    public static void ApplyWindowIcon(System.Windows.Window window)
    {
        var image = LoadWindowImage();
        if (image != null)
            window.Icon = image;
    }

    static string Trim(string text) =>
        string.IsNullOrWhiteSpace(text)
            ? "WhisperNote"
            : text.Length <= MaxTooltipLength ? text : text[..MaxTooltipLength];

    static Icon LoadIcon(string resourceName)
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName);
            if (stream != null)
                return new Icon(stream);
        }
        catch (Exception ex)
        {
            Logger.Error($"Tray icon {resourceName} load failed: {ex.Message}");
        }

        return SystemIcons.Application;
    }

    public void Dispose()
    {
        StopBlinking();
        _blinkTimer.Dispose();
        UninstallMouseHook();
        if (_menu != null)
            _menu.IsOpen = false;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _activeIcon.Dispose();
        _idleIcon.Dispose();
        DisposeBlinkFrames();
    }

    void DisposeBlinkFrames()
    {
        foreach (var frame in _blinkFrames)
            frame.Dispose();
        _blinkFrames.Clear();
    }
}
