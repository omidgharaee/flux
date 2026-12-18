using L = DownloadManager.Core.Localization.Messages;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace DownloadManager.App;

/// <summary>Owns a hidden Win32 window and notification-area icon on a dedicated message thread.</summary>
public sealed partial class TrayService : IDisposable
{
    private const uint CallbackMessage = 0x8001, WmUpdateLanguage = 0x8002, WmEnsureIcon = 0x8003;
    private const uint WmClose = 0x0010, WmDestroy = 0x0002, WmTimer = 0x0113;
    private const uint WmLeftButtonUp = 0x0202, WmRightButtonUp = 0x0205;
    private static readonly UIntPtr RetryTimerId = (UIntPtr)1;
    private readonly Action _show, _exit;
    private readonly ManualResetEventSlim _ready = new();
    private Thread? _thread;
    private WindowProc? _wndProc;
    private IntPtr _window, _icon;
    private readonly string _className = "FluxTray_" + Guid.NewGuid().ToString("N");
    private uint _taskbarCreated;
    private Exception? _error;
    private volatile bool _added;
    private bool _ownsIcon;
    private bool _timerActive;

    public TrayService(Action show, Action exit, Action<int, int> showDownloads)
    {
        _show = show;
        _exit = exit;
        _showDownloads = showDownloads;
        L.LanguageChanged += UpdateLanguage;
    }
    private void UpdateLanguage() { var hwnd = Volatile.Read(ref _window); if (hwnd != IntPtr.Zero) PostMessage(hwnd, WmUpdateLanguage, IntPtr.Zero, IntPtr.Zero); }
    public bool IsAvailable => _added;

    public bool EnsureAdded()
    {
        if (_added) return true;
        var hwnd = Volatile.Read(ref _window);
        if (hwnd == IntPtr.Zero) return false;
        SendMessageTimeout(hwnd, WmEnsureIcon, IntPtr.Zero, IntPtr.Zero, 0x0002, 500, out _);
        return _added;
    }

    public void Start()
    {
        _thread = new Thread(MessageLoop) { IsBackground = true, Name = "Flux system tray" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        if (!_ready.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException(L.Get("TrayTimeout"));
        if (_error != null) throw new InvalidOperationException(L.Get("TrayInitFailed"), _error);
    }

    private void MessageLoop()
    {
        var instance = GetModuleHandle(null);
        try
        {
            _wndProc = WindowProcedure;
            var wndClass = new WindowClass { lpfnWndProc = _wndProc, hInstance = instance, lpszClassName = _className };
            if (RegisterClass(ref wndClass) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            var hwnd = CreateWindowEx(0, _className, "Flux Tray", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            Volatile.Write(ref _window, hwnd);
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
            var iconPath = Path.Combine(AppContext.BaseDirectory, "appicon.ico");
            _icon = LoadImage(IntPtr.Zero, iconPath, 1, 0, 0, 0x0010 | 0x0040);
            _ownsIcon = _icon != IntPtr.Zero;
            if (_icon == IntPtr.Zero) _icon = LoadIcon(IntPtr.Zero, new IntPtr(32512));
            AddIcon();
            for (var i = 0; i < 4 && !_added; i++)
            {
                Thread.Sleep(150);
                AddIcon();
            }
            if (!_added)
                _timerActive = SetTimer(hwnd, RetryTimerId, 1000, IntPtr.Zero) != UIntPtr.Zero;
            _ready.Set();
            while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref message);
                DispatchMessage(ref message);
            }
        }
        catch (Exception ex) { _error = ex; _ready.Set(); }
        finally
        {
            var hwnd = Volatile.Read(ref _window);
            RemoveDownloadIcon();
            if (_timerActive && hwnd != IntPtr.Zero) { KillTimer(hwnd, RetryTimerId); _timerActive = false; }
            if (_added) { var data = IconData(); ShellNotifyIcon(2, ref data); _added = false; }
            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
            if (_ownsIcon && _icon != IntPtr.Zero) { DestroyIcon(_icon); _icon = IntPtr.Zero; }
            UnregisterClass(_className, instance);
        }
    }

    private void AddIcon()
    {
        var data = IconData();
        _added = ShellNotifyIcon(0, ref data);
    }
    private NotifyIconData IconData()
    {
        var tip = L.Get("AppTitle");
        if (tip.Length > 127) tip = tip[..127];
        return new()
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(), hWnd = Volatile.Read(ref _window), uID = 1,
            uFlags = 0x01 | 0x02 | 0x04, uCallbackMessage = CallbackMessage,
            hIcon = _icon, szTip = tip, szInfo = "", szInfoTitle = ""
        };
    }
    private IntPtr WindowProcedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmDownloads) { UpdateDownloadIcon(); return IntPtr.Zero; }
        if (message == WmUpdateLanguage) { if (_added) { var data = IconData(); ShellNotifyIcon(1, ref data); } return IntPtr.Zero; }
        if (message == WmEnsureIcon || (message == WmTimer && (ulong)wParam == (ulong)RetryTimerId))
        {
            if (!_added) AddIcon();
            if (_added && _timerActive) { KillTimer(hwnd, RetryTimerId); _timerActive = false; }
            return IntPtr.Zero;
        }
        if (message == _taskbarCreated && _taskbarCreated != 0)
        {
            AddIcon();
            _downloadAdded = false;
            UpdateDownloadIcon();
            if (_added && _timerActive) { KillTimer(hwnd, RetryTimerId); _timerActive = false; }
            return IntPtr.Zero;
        }
        if (message == CallbackMessage)
        {
            var mouse = unchecked((uint)lParam.ToInt64());
            if ((uint)wParam == DownloadIconId)
            {
                if (_downloadAdded && mouse is WmLeftButtonUp or WmRightButtonUp && GetCursorPos(out var point))
                    _showDownloads(point.X, point.Y);
                return IntPtr.Zero;
            }
            if (mouse == WmLeftButtonUp) _show();
            else if (mouse == WmRightButtonUp) ShowMenu(hwnd);
            return IntPtr.Zero;
        }
        if (message == WmClose) { DestroyWindow(hwnd); return IntPtr.Zero; }
        if (message == WmDestroy)
        {
            RemoveDownloadIcon();
            if (_timerActive) { KillTimer(hwnd, RetryTimerId); _timerActive = false; }
            if (_added) { var data = IconData(); ShellNotifyIcon(2, ref data); _added = false; }
            Volatile.Write(ref _window, IntPtr.Zero); PostQuitMessage(0); return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }
    private void ShowMenu(IntPtr hwnd)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenu(menu, 0, 1, L.Get("OpenFlux"));
            AppendMenu(menu, 0, 2, L.Get("ExitFlux"));
            GetCursorPos(out var point);
            SetForegroundWindow(hwnd);
            var command = TrackPopupMenu(menu, 0x0100 | 0x0002, point.X, point.Y, 0, hwnd, IntPtr.Zero);
            if (command == 1) _show();
            if (command == 2) _exit();
            PostMessage(hwnd, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally { DestroyMenu(menu); }
    }
    public void Dispose()
    {
        L.LanguageChanged -= UpdateLanguage;
        var hwnd = Volatile.Read(ref _window);
        if (hwnd != IntPtr.Zero) PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(TimeSpan.FromSeconds(5));
        _ready.Dispose();
    }

    private delegate IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint style; public WindowProc lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName; public string lpszClassName;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize; public IntPtr hWnd; public uint uID, uFlags, uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Message { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public Point pt; public uint lPrivate; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClass(ref WindowClass value);
    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string name, IntPtr instance);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(uint ex, string className, string name, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] private static extern int GetMessage(out Message message, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int x, int y, uint flags);
    [DllImport("user32.dll", EntryPoint = "LoadIconW")] private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);
    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)] private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr menu, uint flags, uint item, string text);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")] private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
}
