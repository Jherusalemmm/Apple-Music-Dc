using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AppleMusicDC.Models;

namespace AppleMusicDC.Services;

public sealed class TrayIconManager : IDisposable
{
    private const uint WmApp = 0x8000;
    private const uint WmCallback = WmApp + 1;
    private const uint WmStateUpdated = WmApp + 2;
    private const uint WmEnsureTray = WmApp + 3;
    private const uint WmClose = 0x0010;
    private const uint WmEndSession = 0x0016;
    private const uint WmTimer = 0x0113;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;

    private const uint TimerRetryId = 1;
    private const uint TimerRetryMs = 2000;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfGrayed = 0x00000001;
    private const uint MfChecked = 0x00000008;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;

    private const uint CmdStatus = 1;
    private const uint CmdToggle = 2;
    private const uint CmdStartup = 3;
    private const uint CmdExit = 4;

    private const string WindowClassName = "AppleMusicDC_TrayWnd";

    private static TrayIconManager? _instance;

    private readonly object _stateLock = new();
    private readonly IntPtr _hwnd;
    private readonly ushort _classAtom;
    private readonly uint _taskbarCreatedMsg;
    private readonly IntPtr _hIcon;
    private readonly bool _ownsIcon;

    private string _tooltip = "AppleMusicDC";
    private string _statusLine = "Discord: Bağlanıyor...";
    private bool _enabled;
    private bool _startWithWindows;
    private int _addRetryCount;
    private bool _retryTimerActive;
    private bool _iconAdded;
    private bool _disposed;

    private readonly Func<bool>? _queryStartupEnabled;

    public event Action? ToggleEnabledRequested;
    public event Action? ToggleStartupRequested;
    public event Action? ExitRequested;

    public unsafe TrayIconManager(bool initialEnabled, bool initialStartWithWindows, Func<bool>? queryStartupEnabled = null)
    {
        _enabled = initialEnabled;
        _startWithWindows = initialStartWithWindows;
        _queryStartupEnabled = queryStartupEnabled;
        _instance = this;

        var hInstance = GetModuleHandleW(null);
        fixed (char* classNamePtr = WindowClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr>)&WndProcStatic,
                hInstance = hInstance,
                lpszClassName = (IntPtr)classNamePtr
            };

            _classAtom = RegisterClassExW(ref wc);
        }

        _hwnd = CreateWindowExW(
            0,
            WindowClassName,
            "AppleMusicDC_Tray",
            0,
            0, 0, 0, 0,
            IntPtr.Zero,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);

        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
        (_hIcon, _ownsIcon) = LoadAppIcon();

        if (!AddTrayIcon())
        {
            ScheduleAddRetry();
        }
    }

    public void UpdateStatus(CoordinatorState state, bool enabled, bool startWithWindows)
    {
        if (_disposed) return;

        var tip = FormatTooltip(state.CurrentTrack);
        var statusText = FormatStatusLine(state);

        bool shouldPost;
        lock (_stateLock)
        {
            _enabled = enabled;
            _startWithWindows = startWithWindows;
            _statusLine = statusText;
            bool tipChanged = !string.Equals(_tooltip, tip, StringComparison.Ordinal);
            _tooltip = tip;
            shouldPost = tipChanged || !_iconAdded;
        }

        if (shouldPost && _hwnd != IntPtr.Zero)
        {
            _ = PostMessageW(_hwnd, WmStateUpdated, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public void PostEnsureTrayIcon()
    {
        if (!_disposed && _hwnd != IntPtr.Zero)
        {
            _ = PostMessageW(_hwnd, WmEnsureTray, IntPtr.Zero, IntPtr.Zero);
        }
    }

    internal static string FormatTooltip(TrackInfo? track)
    {
        if (track is not { HasTrack: true, IsPlaying: true })
            return "AppleMusicDC";

        var tip = string.IsNullOrWhiteSpace(track.Artist)
            ? $"AppleMusicDC: {track.Title}"
            : $"AppleMusicDC: {track.Title} - {track.Artist}";

        return TruncateWithEllipsis(tip, 127);
    }

    internal static string FormatStatusLine(CoordinatorState state)
    {
        var text = state.CurrentTrack is { HasTrack: true, IsPlaying: true } t
            ? (string.IsNullOrWhiteSpace(t.Artist) ? $"Çalıyor: {t.Title}" : $"Çalıyor: {t.Title} - {t.Artist}")
            : $"Discord: {state.DiscordStatus}";

        return TruncateWithEllipsis(text, 64);
    }

    private static string TruncateWithEllipsis(string text, int maxLen)
    {
        if (text.Length <= maxLen)
            return text;

        int cut = maxLen - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut] + "…";
    }

    public static void RunMessageLoop()
    {
        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            _ = TranslateMessage(ref msg);
            _ = DispatchMessageW(ref msg);
        }
    }

    public void RequestQuit()
    {
        if (_hwnd != IntPtr.Zero)
        {
            _ = PostMessageW(_hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr WndProcStatic(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        var instance = _instance;
        if (instance is not null && instance.HandleMessage(hwnd, msg, wParam, lParam, out var result))
            return result;

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private bool HandleMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, out IntPtr result)
    {
        result = IntPtr.Zero;

        if (_disposed)
            return false;

        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            _iconAdded = false;
            if (!AddTrayIcon())
                ScheduleAddRetry();
            return true;
        }

        if (msg == WmEnsureTray)
        {
            if (!_disposed && !_iconAdded && !AddTrayIcon())
                ScheduleAddRetry();
            return true;
        }

        if (msg == WmStateUpdated)
        {
            ApplyTooltipOnUiThread();
            return true;
        }

        if (msg == WmTimer && (uint)wParam == TimerRetryId)
        {
            if (_disposed || AddTrayIcon() || ++_addRetryCount >= 60)
            {
                StopAddRetry();
            }
            return true;
        }

        if (msg == WmCallback)
        {
            var mouseMsg = unchecked((int)(long)lParam & 0xFFFF);
            if (mouseMsg is WmRButtonUp or WmLButtonUp)
            {
                ShowContextMenu(hwnd);
                return true;
            }
        }

        if (msg == WmClose)
        {
            PostQuitMessage(0);
            return true;
        }

        if (msg == WmEndSession && wParam != IntPtr.Zero)
        {
            PostQuitMessage(0);
            return true;
        }

        return false;
    }

    private bool AddTrayIcon()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return false;

        var data = CreateNotifyData(NifMessage | NifIcon | NifTip);
        if (Shell_NotifyIconW(NimAdd, ref data))
        {
            _iconAdded = true;
            StopAddRetry();
            return true;
        }

        return false;
    }

    private void ApplyTooltipOnUiThread()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;

        if (!_iconAdded)
        {
            if (!AddTrayIcon())
                ScheduleAddRetry();
            return;
        }

        var data = CreateNotifyData(NifTip);
        if (!Shell_NotifyIconW(NimModify, ref data))
        {
            _iconAdded = false;
            if (!AddTrayIcon())
                ScheduleAddRetry();
        }
    }

    private void ScheduleAddRetry()
    {
        if (_disposed || _retryTimerActive || _hwnd == IntPtr.Zero)
            return;

        _addRetryCount = 0;
        _retryTimerActive = SetTimer(_hwnd, (UIntPtr)TimerRetryId, TimerRetryMs, IntPtr.Zero) != UIntPtr.Zero;
    }

    private void StopAddRetry()
    {
        if (!_retryTimerActive || _hwnd == IntPtr.Zero)
            return;

        _ = KillTimer(_hwnd, (UIntPtr)TimerRetryId);
        _retryTimerActive = false;
    }

    private NOTIFYICONDATA CreateNotifyData(uint flags)
    {
        string tip;
        lock (_stateLock)
        {
            tip = _tooltip;
        }

        return new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = flags,
            uCallbackMessage = WmCallback,
            hIcon = _hIcon,
            szTip = tip
        };
    }

    private void ShowContextMenu(IntPtr hwnd)
    {
        if (_disposed)
            return;

        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        bool? liveStartup = null;
        try { liveStartup = _queryStartupEnabled?.Invoke(); } catch { }

        string statusLine;
        bool enabled;
        bool startWithWindows;
        lock (_stateLock)
        {
            if (liveStartup.HasValue)
                _startWithWindows = liveStartup.Value;
            statusLine = _statusLine;
            enabled = _enabled;
            startWithWindows = _startWithWindows;
        }

        try
        {
            _ = AppendMenuW(menu, MfString | MfGrayed, CmdStatus, statusLine);
            _ = AppendMenuW(menu, MfSeparator, 0, null);
            _ = AppendMenuW(menu, MfString | (enabled ? MfChecked : 0), CmdToggle, "Discord'da göster");
            _ = AppendMenuW(menu, MfString | (startWithWindows ? MfChecked : 0), CmdStartup, "Windows açılışında başlat");
            _ = AppendMenuW(menu, MfSeparator, 0, null);
            _ = AppendMenuW(menu, MfString, CmdExit, "Çıkış");

            _ = GetCursorPos(out var pt);
            _ = SetForegroundWindow(hwnd);

            var cmd = TrackPopupMenuEx(
                menu,
                TpmRightButton | TpmReturnCmd,
                pt.X,
                pt.Y,
                hwnd,
                IntPtr.Zero);

            _ = PostMessageW(hwnd, 0, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CmdToggle:
                    ToggleEnabledRequested?.Invoke();
                    break;
                case CmdStartup:
                    ToggleStartupRequested?.Invoke();
                    break;
                case CmdExit:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            _ = DestroyMenu(menu);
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

        if (_hwnd != IntPtr.Zero)
        {
            var data = CreateNotifyData(0);
            _ = Shell_NotifyIconW(NimDelete, ref data);
            _iconAdded = false;
            _ = DestroyWindow(_hwnd);
        }

        if (_classAtom != 0)
        {
            _ = UnregisterClassW(WindowClassName, GetModuleHandleW(null));
        }

        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            _ = DestroyIcon(_hIcon);
        }

        if (ReferenceEquals(_instance, this))
        {
            _instance = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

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
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    private static extern bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);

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
