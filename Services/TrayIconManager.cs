using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using AppleMusicDC.Models;

namespace AppleMusicDC.Services;

public sealed class TrayIconManager : IDisposable
{
    private const int WmCallback = 0x8001;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfChecked = 0x00000008;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;

    private const uint CmdOpen = 1;
    private const uint CmdToggle = 2;
    private const uint CmdExit = 3;

    private readonly HwndSource _hwndSource;
    private readonly uint _taskbarCreatedMsg;
    private readonly IntPtr _hIcon;
    private readonly bool _ownsIcon;

    private DispatcherTimer? _addRetryTimer;
    private int _addRetryCount;
    private string _tooltip = "AppleMusicDC";
    private bool _enabled = true;
    private bool _iconAdded;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? ToggleEnabledRequested;
    public event Action? ExitRequested;

    public TrayIconManager()
    {
        var parameters = new HwndSourceParameters("AppleMusicDC_Tray")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        (_hIcon, _ownsIcon) = LoadAppIcon();
        EnsureTrayIcon();
    }

    public void EnsureTrayIcon()
    {
        if (_disposed || _iconAdded)
            return;

        if (!AddTrayIcon())
            ScheduleAddRetry();
    }

    public void UpdateStatus(CoordinatorState state, bool enabled)
    {
        if (_disposed) return;

        _enabled = enabled;
        var tip = FormatTooltip(state.CurrentTrack);

        if (!_iconAdded)
        {
            _tooltip = tip;
            EnsureTrayIcon();
            return;
        }

        if (string.Equals(_tooltip, tip, StringComparison.Ordinal))
            return;

        _tooltip = tip;
        var data = CreateNotifyData(NifTip);
        if (!Shell_NotifyIconW(NimModify, ref data))
        {
            _iconAdded = false;
            EnsureTrayIcon();
        }
    }

    internal static string FormatTooltip(TrackInfo? track)
    {
        if (track is not { HasTrack: true, IsPlaying: true })
            return "AppleMusicDC";

        var tip = string.IsNullOrWhiteSpace(track.Artist)
            ? $"AppleMusicDC: {track.Title}"
            : $"AppleMusicDC: {track.Title} - {track.Artist}";

        if (tip.Length > 127)
        {
            int cut = 126;
            if (char.IsHighSurrogate(tip[cut - 1]))
                cut--;
            tip = tip[..cut] + "…";
        }

        return tip;
    }

    private bool AddTrayIcon()
    {
        if (_disposed) return false;

        var data = CreateNotifyData(NifMessage | NifIcon | NifTip);
        if (Shell_NotifyIconW(NimAdd, ref data))
        {
            _iconAdded = true;
            StopAddRetry();
            return true;
        }

        return false;
    }

    private void ScheduleAddRetry()
    {
        if (_disposed || _addRetryTimer is not null)
            return;

        _addRetryCount = 0;
        _addRetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _addRetryTimer.Tick += (_, _) =>
        {
            if (_disposed || AddTrayIcon() || ++_addRetryCount >= 60)
                StopAddRetry();
        };
        _addRetryTimer.Start();
    }

    private void StopAddRetry()
    {
        if (_addRetryTimer is null) return;
        _addRetryTimer.Stop();
        _addRetryTimer = null;
    }

    private NOTIFYICONDATA CreateNotifyData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwndSource.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WmCallback,
        hIcon = _hIcon,
        szTip = _tooltip
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed)
            return IntPtr.Zero;

        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            _iconAdded = false;
            EnsureTrayIcon();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WmCallback)
        {
            var mouseMsg = unchecked((int)(long)lParam & 0xFFFF);
            if (mouseMsg == WmLButtonDblClk)
            {
                OpenRequested?.Invoke();
                handled = true;
            }
            else if (mouseMsg == WmRButtonUp)
            {
                ShowContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        if (_disposed)
            return;

        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            AppendMenuW(menu, MfString, CmdOpen, "Pencereyi Aç");
            AppendMenuW(menu, MfString | (_enabled ? MfChecked : 0), CmdToggle, "Discord'da göster");
            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString, CmdExit, "Çıkış");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwndSource.Handle);

            var cmd = TrackPopupMenuEx(
                menu,
                TpmRightButton | TpmReturnCmd,
                pt.X,
                pt.Y,
                _hwndSource.Handle,
                IntPtr.Zero);

            PostMessageW(_hwndSource.Handle, 0, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CmdOpen:
                    OpenRequested?.Invoke();
                    break;
                case CmdToggle:
                    ToggleEnabledRequested?.Invoke();
                    break;
                case CmdExit:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static (IntPtr Handle, bool Owns) LoadAppIcon()
    {
        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            var smallIcons = new IntPtr[1];
            if (ExtractIconExW(exePath, 0, null, smallIcons, 1) > 0 && smallIcons[0] != IntPtr.Zero)
            {
                return (smallIcons[0], true);
            }
        }

        return (LoadIconW(IntPtr.Zero, (IntPtr)32512), false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAddRetry();

        var data = CreateNotifyData(0);
        _ = Shell_NotifyIconW(NimDelete, ref data);
        _iconAdded = false;

        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
        }

        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string? szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string? szInfoTitle;
        public uint dwInfoFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(
        string lpszFile,
        int nIconIndex,
        IntPtr[]? phiconLarge,
        IntPtr[]? phiconSmall,
        uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(
        IntPtr hmenu,
        uint fuFlags,
        int x,
        int y,
        IntPtr hwnd,
        IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);
}
