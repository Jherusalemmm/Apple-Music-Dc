using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AppleMusicDC.Models;
using AppleMusicDC.Services;

namespace AppleMusicDC;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush GreenDot = CreateBrush(35, 165, 90);
    private static readonly SolidColorBrush YellowDot = CreateBrush(240, 178, 50);
    private static readonly SolidColorBrush PlayingBg = CreateBrush(35, 165, 90, 51);
    private static readonly SolidColorBrush WaitingBg = CreateBrush(250, 36, 60, 51);
    private static readonly SolidColorBrush WaitingFg = CreateBrush(250, 36, 60);

    private readonly AppSettings _settings;
    private readonly SettingsService _settingsService;
    private readonly PresenceCoordinator _coordinator;
    private readonly Action<AppSettings> _onSaved;
    private readonly DispatcherTimer _progressTimer;

    private TrackInfo? _currentTrack;
    private string? _loadedArtworkUrl;
    private bool _isLoadingUi;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public MainWindow(
        AppSettings settings,
        SettingsService settingsService,
        PresenceCoordinator coordinator,
        Action<AppSettings> onSaved)
    {
        InitializeComponent();

        _settings = settings;
        _settingsService = settingsService;
        _coordinator = coordinator;
        _onSaved = onSaved;

        LoadSettingsIntoUi();

        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _progressTimer.Tick += (_, _) => RefreshLiveProgress();

        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                RefreshLiveProgress();
                _progressTimer.Start();
            }
            else
            {
                _progressTimer.Stop();
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyDarkTitleBar();
    }

    protected override void OnClosed(EventArgs e)
    {
        _progressTimer.Stop();
        base.OnClosed(e);
    }

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int darkMode = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref darkMode, sizeof(int)) != 0)
                _ = DwmSetWindowAttribute(hwnd, 19, ref darkMode, sizeof(int));

            int captionColor = 0x00191514;
            _ = DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int));
        }
        catch { }
    }

    private void LoadSettingsIntoUi()
    {
        _isLoadingUi = true;
        EnabledCheck.IsChecked = _settings.Enabled;
        StartWithWindowsCheck.IsChecked = _settings.StartWithWindows;
        StartMinimizedCheck.IsChecked = _settings.StartMinimized;
        _isLoadingUi = false;
    }

    public void SyncEnabledCheckbox(bool enabled)
    {
        _isLoadingUi = true;
        EnabledCheck.IsChecked = enabled;
        _isLoadingUi = false;
    }

    public void SyncStartupStateFromSystem()
    {
        bool actualStartup = _settingsService.IsStartupEnabled();
        _settings.StartWithWindows = actualStartup;
        _isLoadingUi = true;
        StartWithWindowsCheck.IsChecked = actualStartup;
        _isLoadingUi = false;
    }

    public void UpdateState(CoordinatorState state)
    {
        _currentTrack = state.CurrentTrack;

        DiscordStatusText.Text = state.DiscordStatus;
        StatusDot.Fill = state.IsDiscordConnected ? GreenDot : YellowDot;

        if (_currentTrack is { HasTrack: true, IsPlaying: true } t)
        {
            TrackTitleText.Text = t.Title;
            TrackArtistText.Text = string.IsNullOrWhiteSpace(t.Artist) ? "Bilinmeyen Sanatçı" : t.Artist;
            TrackAlbumText.Text = t.Album;

            PlaybackBadgeText.Text = "ÇALIYOR";
            PlaybackBadge.Background = PlayingBg;
            PlaybackBadgeText.Foreground = GreenDot;

            UpdateArtwork(t.ArtworkUrl);
            RefreshLiveProgress();
        }
        else
        {
            TrackTitleText.Text = "Şarkı çalmıyor";
            TrackArtistText.Text = "Apple Music'te bir şarkı başlat";
            TrackAlbumText.Text = "";

            PlaybackBadgeText.Text = "BEKLENİYOR";
            PlaybackBadge.Background = WaitingBg;
            PlaybackBadgeText.Foreground = WaitingFg;

            UpdateArtwork(null);
            TrackProgressBar.Value = 0;
            PositionText.Text = "0:00";
            DurationText.Text = "0:00";
        }
    }

    private void UpdateArtwork(string? url)
    {
        if (string.Equals(_loadedArtworkUrl, url, StringComparison.Ordinal))
            return;

        _loadedArtworkUrl = url;

        if (string.IsNullOrWhiteSpace(url))
        {
            AlbumArtImage.Source = null;
            ArtworkPlaceholder.Visibility = Visibility.Visible;
            return;
        }

        var requestedUrl = url;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(requestedUrl, UriKind.Absolute);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.DownloadFailed += (_, _) =>
            {
                if (!string.Equals(_loadedArtworkUrl, requestedUrl, StringComparison.Ordinal))
                    return;

                AlbumArtImage.Source = null;
                ArtworkPlaceholder.Visibility = Visibility.Visible;
            };
            AlbumArtImage.Source = bmp;
            ArtworkPlaceholder.Visibility = Visibility.Collapsed;
        }
        catch
        {
            AlbumArtImage.Source = null;
            ArtworkPlaceholder.Visibility = Visibility.Visible;
        }
    }

    private void RefreshLiveProgress()
    {
        if (_currentTrack is not { HasTrack: true, IsPlaying: true } t || t.Duration <= TimeSpan.Zero)
        {
            TrackProgressBar.Value = 0;
            PositionText.Text = "0:00";
            DurationText.Text = "0:00";
            return;
        }

        var pos = t.EstimatedPosition;
        TrackProgressBar.Value = Math.Clamp(pos.TotalSeconds / t.Duration.TotalSeconds * 100.0, 0, 100);
        PositionText.Text = FormatTime(pos);
        DurationText.Text = FormatTime(t.Duration);
    }

    private static string FormatTime(TimeSpan ts) =>
        ts.TotalHours >= 1
            ? ts.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : ts.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    private static SolidColorBrush CreateBrush(byte r, byte g, byte b, byte a = 255)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private void SettingCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;

        bool startupChanged = ReferenceEquals(sender, StartWithWindowsCheck);
        _settings.Enabled = EnabledCheck.IsChecked == true;
        _settings.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        _settings.StartMinimized = StartMinimizedCheck.IsChecked == true;

        bool applied = _settingsService.Save(_settings, applyStartup: startupChanged);
        if (startupChanged && !applied)
            SyncStartupStateFromSystem();

        _onSaved(_settings);
        _coordinator.UpdateSettings(_settings);
    }
}
