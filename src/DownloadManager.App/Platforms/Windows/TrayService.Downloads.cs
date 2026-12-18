using System.Runtime.InteropServices;

namespace DownloadManager.App;

public sealed partial class TrayService
{
    private const uint DownloadIconId = 2, WmDownloads = 0x8004;
    private readonly Action<int, int> _showDownloads;
    private sealed record IconState(int Percent, string Tip);
    private volatile IconState? _requested;
    private IconState? _displayed;
    private volatile bool _downloadAdded;
    private IntPtr _downloadIcon;

    // Shell icon handles are created and released only on the tray message thread.
    public void SetDownloadProgress(int percent, string? tooltip)
    {
        var next = tooltip == null ? null : new IconState(percent, tooltip);
        if (next == _requested && _downloadAdded == (next != null)) return;
        var hwnd = Volatile.Read(ref _window);
        if (hwnd == IntPtr.Zero) return;
        _requested = next;
        PostMessage(hwnd, WmDownloads, IntPtr.Zero, IntPtr.Zero);
    }

    private void UpdateDownloadIcon()
    {
        var state = _requested;
        if (state == null) { RemoveDownloadIcon(); return; }
        var data = IconData();
        data.uID = DownloadIconId;
        data.szTip = state.Tip.Length > 127 ? state.Tip[..127] : state.Tip;
        if (_downloadIcon == IntPtr.Zero || _displayed?.Percent != state.Percent)
        {
            var icon = DrawDownloadIcon(state.Percent);
            if (_downloadIcon != IntPtr.Zero) DestroyIcon(_downloadIcon);
            _downloadIcon = icon;
        }
        if (_downloadIcon != IntPtr.Zero) data.hIcon = _downloadIcon;
        _downloadAdded = (_downloadAdded && ShellNotifyIcon(1, ref data)) || ShellNotifyIcon(0, ref data);
        _displayed = state;
    }

    private void RemoveDownloadIcon()
    {
        if (_downloadAdded)
        {
            var data = IconData();
            data.uID = DownloadIconId;
            ShellNotifyIcon(2, ref data);
            _downloadAdded = false;
        }
        if (_downloadIcon != IntPtr.Zero) DestroyIcon(_downloadIcon);
        _downloadIcon = IntPtr.Zero;
        _displayed = null;
    }

    // A 32-bit Windows icon resource: DIB header, bottom-up BGRA pixels and AND mask.
    // Keep the arrow legible at 16px; the outer mint arc tracks overall progress.
    private static IntPtr DrawDownloadIcon(int percent)
    {
        const int size = 32;
        var dib = new byte[40 + size * size * 4 + size * 4];
        dib[0] = 40;
        dib[4] = size;
        dib[8] = size * 2;
        dib[12] = 1;
        dib[14] = 32;
        var pixels = MemoryMarshal.Cast<byte, uint>(dib.AsSpan(40));
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var dx = x - 15.5;
            var dy = y - 15.5;
            var radius = dx * dx + dy * dy;
            if (radius > 256) continue;
            var arrow = Math.Abs(dx) <= 2 && y is >= 8 and <= 21 ||
                Math.Abs(dx) <= 8 && Math.Abs(y + Math.Abs(dx) - 22) <= 2.5;
            var turn = (Math.Atan2(dx, -dy) / Math.Tau + 1) % 1;
            pixels[(size - 1 - y) * size + x] = arrow ? 0xFFF0FFFBu
                : radius < 144 ? 0xFF103C36u
                : percent < 0 || turn * 100 < percent ? 0xFF66E4C3u : 0xFF53837Cu;
        }
        return CreateIconFromResourceEx(dib, (uint)dib.Length, true, 0x30000, size, size, 0);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconFromResourceEx(byte[] data, uint length, bool icon,
        uint version, int width, int height, uint flags);
}
