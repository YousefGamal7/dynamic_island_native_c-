using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using DynamicIslandNative.Config;
using DynamicIslandNative.Models;
using DynamicIslandNative.Native;
using DynamicIslandNative.Services;
using Application = System.Windows.Application;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using FlowDirection = System.Windows.FlowDirection;
using MediaState = DynamicIslandNative.Models.MediaState;
using Size = System.Windows.Size;

namespace DynamicIslandNative.UI;

public partial class MainWindow : Window
{
    private readonly SmtcMediaService _mediaService;
    private readonly SystemAudioService _audioService;
    private readonly SystemWifiService _wifiService;
    private readonly SystemTelemetryService _telemetryService;
    private readonly TimerStopwatchService _timerService;
    private readonly AgentService _agentService;
    private readonly IpcNotificationServer _ipcServer;
    private readonly WhatsAppNotificationService _whatsAppService;
    private readonly LyricsService _lyricsService;
    private readonly AutoUpdateService _updateService;
    private readonly IslamicContentService _islamicService;

    private string _activeZekrCategory = "All";
    private IReadOnlyList<ZekrItem> _filteredAzkar = Array.Empty<ZekrItem>();
    private int _activeZekrIndex;
    private int _currentZekrCount;
    private bool _pausedMediaForIslamicAlert;
    private System.Windows.Media.MediaPlayer? _adhanPlayer;

    private IntPtr _hwnd;
    private IslandState _currentState = IslandState.Compact;
    private IslandState _stateBeforeAlert = IslandState.Compact;
    private IslandNotificationEvent? _activeAlert;
    private bool _isVolumeHudActive;
    private bool _isMoveMode;
    private bool _updatingSliders;
    private bool _isDraggingMasterVol;
    private double _wavePhase;
    private double _uiScale = 1.0;

    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _waveTimer;
    private readonly DispatcherTimer _hitTestTimer;
    private readonly DispatcherTimer _memoryTrimTimer;
    private readonly DispatcherTimer _lyricsSyncTimer;
    private DispatcherTimer? _alertDismissTimer;
    private DispatcherTimer? _volumeHudTimer;
    private DispatcherTimer? _mediaInfoHideTimer;
    private DispatcherTimer? _gameBannerTimer;
    private bool _showingGameNameBanner;
    private string _lastDetectedGameName = string.Empty;
    private bool _isMediaPillHovered;
    private bool _showingMiniInfo = true;
    private bool _lastSkipWasPrevious;
    private string _lastDisplayedTrackKey = string.Empty;
    private int _lastLyricLineIndex = -1;
    private double _basePosSeconds;
    private DateTime _basePosTimestamp = DateTime.UtcNow;

    private const int HOTKEY_EXIT_ID = 9001;

    public MainWindow(
        SmtcMediaService mediaService,
        SystemAudioService audioService,
        SystemWifiService wifiService,
        SystemTelemetryService telemetryService,
        TimerStopwatchService timerService,
        AgentService agentService,
        IpcNotificationServer ipcServer,
        WhatsAppNotificationService whatsAppService,
        LyricsService lyricsService,
        AutoUpdateService updateService,
        IslamicContentService islamicService)
    {
        _mediaService = mediaService;
        _audioService = audioService;
        _wifiService = wifiService;
        _telemetryService = telemetryService;
        _timerService = timerService;
        _agentService = agentService;
        _ipcServer = ipcServer;
        _whatsAppService = whatsAppService;
        _lyricsService = lyricsService;
        _updateService = updateService;
        _islamicService = islamicService;

        _updatingSliders = true;
        InitializeComponent();
        _updatingSliders = false;

        Loaded += OnLoaded;
        Closing += OnClosing;
        Deactivated += OnWindowDeactivated;

        // Wire event-driven services (use BeginInvoke so COM/WinRT threads never deadlock the UI thread)
        _mediaService.StateChanged += m => Dispatcher.BeginInvoke(() => OnMediaChanged(m));
        _audioService.StateChanged += () => Dispatcher.BeginInvoke(RefreshAudioUi);
        _audioService.DevicesChanged += () => Dispatcher.BeginInvoke(RebuildSoundDeckLists);
        _audioService.HardwareVolumeChanged += (vol, muted) => Dispatcher.BeginInvoke(() => ShowVolumeHud(vol, muted));
        _wifiService.StateChanged += () => Dispatcher.BeginInvoke(RefreshWifiUi);
        _telemetryService.StateChanged += () => Dispatcher.BeginInvoke(RefreshTelemetryUi);
        _timerService.StateChanged += () => Dispatcher.BeginInvoke(RefreshTimerUi);
        _agentService.StateChanged += () => Dispatcher.BeginInvoke(RefreshAgentUi);
        _ipcServer.NotificationReceived += evt => Dispatcher.BeginInvoke(() => OnNotificationReceived(evt));
        _whatsAppService.StateChanged += () => Dispatcher.BeginInvoke(RefreshWhatsAppSettingsUi);
        _lyricsService.LyricsLoaded += lyrics => Dispatcher.BeginInvoke(() => OnLyricsLoaded(lyrics));
        _updateService.StateChanged += () => Dispatcher.BeginInvoke(RefreshUpdateUi);
        _updateService.UpdateAvailable += info => Dispatcher.BeginInvoke(() => OnUpdateAvailable(info));
        _islamicService.AyahUpdated += _ => Dispatcher.BeginInvoke(RefreshAzkarUi);
        _islamicService.AzkarUpdated += () => Dispatcher.BeginInvoke(() => LoadAzkarCategory(_activeZekrCategory));
        _islamicService.PrayerTimesUpdated += () => Dispatcher.BeginInvoke(RefreshAzkarUi);
        _islamicService.SettingsChanged += () => Dispatcher.BeginInvoke(RefreshAzkarSettingsUi);
        ThemePackageService.Instance.ThemeChanged += () => Dispatcher.BeginInvoke(ApplyActiveTheme);
        PerformanceController.Instance.ModeChanged += () => Dispatcher.BeginInvoke(ApplyPerformanceMode);

        // Lightweight synced lyrics ticker (ONLY runs while playing & synced lyrics exist)
        _lyricsSyncTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _lyricsSyncTimer.Tick += (_, _) => UpdateActiveLyricLine();

        // 500ms clock & real-time media elapsed timestamp updater
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _clockTimer.Tick += (_, _) =>
        {
            UpdateCompactPillText();
            UpdateElapsedTimeLabels();
            if (_telemetryService.IsGameModeActive && _hwnd != IntPtr.Zero)
            {
                // Keep transparent Game Overlay pinned above borderless fullscreen games
                Win32Interop.BringToTop(_hwnd);
            }
        };
        _clockTimer.Start();

        // Waveform animation timer (ONLY runs when MediaCompact is visible and playing -> 0% CPU when idle!)
        _waveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(110) };
        _waveTimer.Tick += (_, _) => AnimateWaveBars();

        // Adaptive DPI-aware cursor hit-test for zero-trap click-through
        _hitTestTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(PerformanceController.Instance.CursorIdleIntervalMs) };
        _hitTestTimer.Tick += (_, _) => UpdateClickThrough();

        // Periodic working set trim when collapsed to keep RAM ultra-low (~10-15 MB)
        _memoryTrimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        _memoryTrimTimer.Tick += (_, _) =>
        {
            if (_currentState is IslandState.Compact or IslandState.MediaCompact)
                Win32Interop.TrimWorkingSet();
        };
        _memoryTrimTimer.Start();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        Win32Interop.ConfigureOverlayWindow(_hwnd);
        ApplyResponsiveScale();
        ResetToTopCenter();

        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        Win32Interop.RegisterHotKey(_hwnd, HOTKEY_EXIT_ID, Win32Interop.MOD_CONTROL | Win32Interop.MOD_SHIFT, Win32Interop.VK_Q);
        HwndSource.FromHwnd(_hwnd)?.AddHook(WndProc);

        ApplyActiveTheme();
        ApplyPerformanceMode();
        RefreshAudioUi();
        RefreshWifiUi();
        RefreshTelemetryUi();
        RefreshTimerUi();
        RefreshAgentUi();
        RefreshWhatsAppSettingsUi();
        // Sync Antigravity Agent Bridge switch
        RefreshAntigravityHookUi();
        RefreshSoundPackUi();
        RefreshUpdateUi();
        LoadAzkarCategory("All");
        RefreshAzkarUi();
        RefreshAzkarSettingsUi();
        EnableLiveFpsRow.Visibility = _telemetryService.IsEtwFpsActive ? Visibility.Collapsed : Visibility.Visible;

        UpdateCompactPillText();

        TransitionToState(DetermineCollapsedState(), animate: false);
        _hitTestTimer.Start();
        Win32Interop.TrimWorkingSet();
        // Trigger fast startup update check (2s after opening app) so active users see Update Available immediately
        var startupUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        startupUpdateTimer.Tick += (_, _) =>
        {
            startupUpdateTimer.Stop();
            _ = _updateService.CheckForUpdatesAsync(notifyIfAvailable: true);
        };
        startupUpdateTimer.Start();

        // Trim once more after initial WPF JIT + startup services settle (~4s)
        var initTrim = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        initTrim.Tick += (_, _) => { initTrim.Stop(); Win32Interop.TrimWorkingSet(); };
        initTrim.Start();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Interop.WM_HOTKEY && wParam.ToInt32() == HOTKEY_EXIT_ID)
        {
            handled = true;
            Application.Current.Shutdown();
        }
        return IntPtr.Zero;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_currentState == IslandState.Expanded && !_isMoveMode && !_isDialogOpen)
        {
            CollapseDeck();
        }
    }

    private bool _isDialogOpen;

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _clockTimer.Stop();
        _waveTimer.Stop();
        _hitTestTimer.Stop();
        _memoryTrimTimer.Stop();
        _lyricsSyncTimer.Stop();
        Win32Interop.SetGlobalOutsideClickHook(false, IntPtr.Zero, null);
        if (_hwnd != IntPtr.Zero) Win32Interop.UnregisterHotKey(_hwnd, HOTKEY_EXIT_ID);
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ApplyResponsiveScale();
            ResetToTopCenter();
        });
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyResponsiveScale();
        ResetToTopCenter();
    }

    private void ApplyResponsiveScale()
    {
        double workW = SystemParameters.WorkArea.Width;
        double workH = SystemParameters.WorkArea.Height;

        // Keep native 1:1 pixel rendering (no fractional ScaleTransform blur!)
        // and adapt Expanded dimensions cleanly to fit 1080p, laptops, and 1440p/4K.
        _uiScale = 1.0;

        double targetExpW = workW <= 1366 ? 580 : (workW <= 1920 ? 616 : IslandConstants.ExpandedSize.Width);
        double targetExpH = workH <= 768 ? 296 : (workH <= 1080 ? 312 : IslandConstants.ExpandedSize.Height);

        _responsiveExpandedWidth = Math.Min(targetExpW, workW * 0.90);
        _responsiveExpandedHeight = Math.Min(targetExpH, workH * 0.72);

        Width = Math.Ceiling(_responsiveExpandedWidth + 60);
        Height = Math.Ceiling(_responsiveExpandedHeight + 56);
    }

    private double _responsiveExpandedWidth = IslandConstants.ExpandedSize.Width;
    private double _responsiveExpandedHeight = IslandConstants.ExpandedSize.Height;

    public void ResetToTopCenter()
    {
        var work = SystemParameters.WorkArea;
        Left = work.Left + (work.Width - Width) / 2.0;
        Top = work.Top;
        _isMoveMode = false;
        MoveModeBtn.BorderBrush = new SolidColorBrush(Color.FromRgb(0x26, 0x2B, 0x33));
        Win32Interop.BringToTop(_hwnd);
    }

    public void ToggleExpandOrCollapse()
    {
        if (_currentState == IslandState.Expanded) CollapseDeck();
        else ExpandDeck();
    }

    private IslandState DetermineCollapsedState()
    {
        if (_telemetryService.IsGameModeActive || _timerService.IsTimerRunning || _timerService.IsStopwatchRunning)
            return IslandState.Compact;
        return _mediaService.IsMediaActive ? IslandState.MediaCompact : IslandState.Compact;
    }

    private void TransitionToState(IslandState nextState, bool animate = true)
    {
        _currentState = nextState;

        bool showVolume = _isVolumeHudActive && nextState != IslandState.Expanded && nextState != IslandState.Alert;

        CompactView.Visibility = (!showVolume && nextState == IslandState.Compact) ? Visibility.Visible : Visibility.Collapsed;
        MediaCompactView.Visibility = (!showVolume && nextState == IslandState.MediaCompact) ? Visibility.Visible : Visibility.Collapsed;
        VolumeHudView.Visibility = showVolume ? Visibility.Visible : Visibility.Collapsed;
        AlertView.Visibility = nextState == IslandState.Alert ? Visibility.Visible : Visibility.Collapsed;
        ExpandedView.Visibility = nextState == IslandState.Expanded ? Visibility.Visible : Visibility.Collapsed;

        if (MediaCompactView.Visibility == Visibility.Visible)
        {
            if (_mediaService.State.IsPlaying && PerformanceController.Instance.Mode != PerformanceMode.Potato)
            {
                SetWaveBarsPlaying();
                if (!_waveTimer.IsEnabled) _waveTimer.Start();
            }
            else
            {
                if (_waveTimer.IsEnabled) _waveTimer.Stop();
                if (!_mediaService.State.IsPlaying)
                    SetWaveBarsPausedDots();
                else
                    SetWaveBarsPlaying();
            }
        }
        else
        {
            if (_waveTimer.IsEnabled) _waveTimer.Stop();
        }

        var theme = ThemePackageService.Instance.ActiveTheme.IslandConfig;
        Size target = showVolume
            ? new Size(IslandConstants.VolumeHudSize.Width, theme.IdleHeight)
            : nextState switch
            {
                IslandState.Compact => _telemetryService.IsGameModeActive
                    ? IslandConstants.CompactGameSize
                    : new Size(IslandConstants.CompactSize.Width, Math.Min(36, theme.IdleHeight)),
                IslandState.MediaCompact => new Size(IslandConstants.MediaCompactSize.Width, Math.Max(46, theme.IdleHeight)),
                IslandState.Alert => GetAlertTargetSize(),
                IslandState.Expanded => new Size(_responsiveExpandedWidth, Math.Min(theme.ExpandedHeight, _responsiveExpandedHeight)),
                _ => IslandConstants.CompactSize
            };

        UpdateVinylSpinAnimation(_mediaService.State.IsPlaying && (nextState == IslandState.MediaCompact || nextState == IslandState.Expanded));
        UpdateIdleBarBreathing(nextState == IslandState.Compact && IdleStripPanel.Visibility == Visibility.Visible && !showVolume);

        double targetRadius = nextState == IslandState.Expanded ? 24 : target.Height / 2.0;
        bool isNotch = _telemetryService.Telemetry.UseMacNotchMode;
        var targetCorner = isNotch
            ? new CornerRadius(0, 0, targetRadius, targetRadius)
            : new CornerRadius(targetRadius);

        if (!animate)
        {
            IslandCapsule.Width = target.Width;
            IslandCapsule.Height = target.Height;
            IslandCapsule.CornerRadius = targetCorner;
        }
        else
        {
            var dur = TimeSpan.FromMilliseconds(PerformanceController.Instance.AnimationDurationMs);
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            IslandCapsule.BeginAnimation(WidthProperty, new DoubleAnimation(target.Width, dur) { EasingFunction = ease });
            IslandCapsule.BeginAnimation(HeightProperty, new DoubleAnimation(target.Height, dur) { EasingFunction = ease });
            IslandCapsule.CornerRadius = targetCorner;
        }

        if (nextState == IslandState.Expanded)
        {
            Win32Interop.SetClickThrough(_hwnd, false);
            Win32Interop.SetGlobalOutsideClickHook(true, _hwnd, () => Dispatcher.BeginInvoke(CollapseDeck));
        }
        else if (nextState == IslandState.Alert)
        {
            Win32Interop.SetClickThrough(_hwnd, false);
            if (_hwnd != IntPtr.Zero) Win32Interop.BringToTop(_hwnd);
            Win32Interop.SetGlobalOutsideClickHook(false, IntPtr.Zero, null);
        }
        else
        {
            Win32Interop.SetGlobalOutsideClickHook(false, IntPtr.Zero, null);
        }

        ApplyGameOverlayTransparency();
    }

    private void ApplyGameOverlayTransparency()
    {
        bool transparentGameMode = _telemetryService.IsGameModeActive && _currentState == IslandState.Compact && !_isVolumeHudActive;
        double targetOpacity = transparentGameMode ? 0.56 : 1.0;
        double targetShadow = transparentGameMode ? 0.18 : 1.0;

        var dur = TimeSpan.FromMilliseconds(220);
        IslandCapsule.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, dur));
        IslandShadowLayer.BeginAnimation(OpacityProperty, new DoubleAnimation(targetShadow, dur));

        if (transparentGameMode && _hwnd != IntPtr.Zero)
        {
            Win32Interop.BringToTop(_hwnd);
        }
    }

    private void TriggerGameNameBanner(string gameName)
    {
        _gameBannerTimer?.Stop();
        _showingGameNameBanner = true;
        CompactGameNameText.Text = string.IsNullOrWhiteSpace(gameName) ? "Game Mode Active" : gameName;
        CompactGameNameText.Visibility = Visibility.Visible;
        CompactGameStatsPanel.Visibility = Visibility.Collapsed;

        _gameBannerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _gameBannerTimer.Tick += (_, _) =>
        {
            _gameBannerTimer?.Stop();
            _showingGameNameBanner = false;
            CompactGameNameText.Visibility = Visibility.Collapsed;
            CompactGameStatsPanel.Visibility = Visibility.Visible;
        };
        _gameBannerTimer.Start();
    }

    private void ExpandDeck()
    {
        _alertDismissTimer?.Stop();
        _isVolumeHudActive = false;
        ShowDeckTab(0);
        TransitionToState(IslandState.Expanded);
        Activate();
    }

    private void CollapseDeck()
    {
        _audioService.StopMicMonitoring();
        TransitionToState(DetermineCollapsedState());
        Win32Interop.TrimWorkingSet();
    }

    private void UpdateClickThrough()
    {
        if (_hwnd == IntPtr.Zero) return;
        if (_currentState == IslandState.Expanded || _currentState == IslandState.Alert || _isMoveMode)
        {
            Win32Interop.SetClickThrough(_hwnd, false);
            return;
        }

        if (!Win32Interop.GetCursorPos(out var pt)) return;
        if (!Win32Interop.GetWindowRect(_hwnd, out var winRect)) return;

        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX;
        double scaleY = dpi.DpiScaleY;

        double capsuleW = (IslandCapsule.ActualWidth > 0 ? IslandCapsule.ActualWidth : IslandCapsule.Width) * _uiScale;
        double capsuleH = (IslandCapsule.ActualHeight > 0 ? IslandCapsule.ActualHeight : IslandCapsule.Height) * _uiScale;
        double leftLogical = (Width - capsuleW) / 2.0;
        double topLogical = _telemetryService.Telemetry.UseMacNotchMode ? 0.0 : IslandConstants.TopOffset;

        double hitL = winRect.Left + (leftLogical - 6) * scaleX;
        double hitT = winRect.Top + (topLogical - 6) * scaleY;
        double hitR = winRect.Left + (leftLogical + capsuleW + 6) * scaleX;
        double hitB = winRect.Top + (topLogical + capsuleH + 6) * scaleY;

        bool inside = pt.X >= hitL && pt.X <= hitR && pt.Y >= hitT && pt.Y <= hitB;
        Win32Interop.SetClickThrough(_hwnd, !inside);

        bool nearTop = pt.Y <= winRect.Top + 160 * scaleY;
        int nextMs = nearTop
            ? PerformanceController.Instance.CursorActiveIntervalMs
            : PerformanceController.Instance.CursorIdleIntervalMs;
        if ((int)_hitTestTimer.Interval.TotalMilliseconds != nextMs)
            _hitTestTimer.Interval = TimeSpan.FromMilliseconds(nextMs);
    }

    private void SetWaveBarsPausedDots()
    {
        WaveBar1.Height = 3;
        WaveBar2.Height = 3;
        WaveBar3.Height = 3;
        WaveBar4.Height = 3;
        WaveBar1.Opacity = 0.55;
        WaveBar2.Opacity = 0.55;
        WaveBar3.Opacity = 0.55;
        WaveBar4.Opacity = 0.55;
    }

    private void SetWaveBarsPlaying()
    {
        WaveBar1.Opacity = 1.0;
        WaveBar2.Opacity = 1.0;
        WaveBar3.Opacity = 1.0;
        WaveBar4.Opacity = 1.0;
        if (PerformanceController.Instance.Mode == PerformanceMode.Potato)
        {
            WaveBar1.Height = 9;
            WaveBar2.Height = 14;
            WaveBar3.Height = 11;
            WaveBar4.Height = 7;
        }
    }

    private void AnimateWaveBars()
    {
        _wavePhase += 0.35;
        WaveBar1.Height = 5 + 11 * Math.Abs(Math.Sin(_wavePhase));
        WaveBar2.Height = 5 + 11 * Math.Abs(Math.Sin(_wavePhase + 0.9));
        WaveBar3.Height = 5 + 11 * Math.Abs(Math.Sin(_wavePhase + 1.8));
        WaveBar4.Height = 5 + 11 * Math.Abs(Math.Sin(_wavePhase + 2.7));
    }

    private bool _isVinylSpinning;

    private void UpdateVinylSpinAnimation(bool shouldSpin)
    {
        bool allowAnim = shouldSpin && !_telemetryService.Telemetry.UsePosterOnlyArt && PerformanceController.Instance.Mode != PerformanceMode.Potato;
        if (allowAnim == _isVinylSpinning) return;
        _isVinylSpinning = allowAnim;

        if (allowAnim)
        {
            int vinylFps = PerformanceController.Instance.Mode == PerformanceMode.HighEnd ? 30 : 20;
            var animMini = new DoubleAnimation(MiniVinylRotate.Angle, MiniVinylRotate.Angle + 360, TimeSpan.FromSeconds(7))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            Timeline.SetDesiredFrameRate(animMini, vinylFps);

            var animDeck = new DoubleAnimation(DeckVinylRotate.Angle, DeckVinylRotate.Angle + 360, TimeSpan.FromSeconds(7))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            Timeline.SetDesiredFrameRate(animDeck, vinylFps);

            MiniVinylRotate.BeginAnimation(RotateTransform.AngleProperty, animMini);
            DeckVinylRotate.BeginAnimation(RotateTransform.AngleProperty, animDeck);
        }
        else
        {
            double miniAngle = MiniVinylRotate.Angle % 360;
            double deckAngle = DeckVinylRotate.Angle % 360;
            MiniVinylRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            DeckVinylRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            MiniVinylRotate.Angle = miniAngle;
            DeckVinylRotate.Angle = deckAngle;
        }
    }

    private static string FormatTrackTime(double seconds)
    {
        int s = Math.Max(0, (int)Math.Floor(seconds));
        return $"{s / 60}:{s % 60:D2}";
    }

    private void UpdateElapsedTimeLabels()
    {
        if (!_mediaService.IsMediaActive) return;
        double pos = _mediaService.State.IsPlaying
            ? _basePosSeconds + Math.Max(0, (DateTime.UtcNow - _basePosTimestamp).TotalSeconds)
            : _basePosSeconds;
        if (_mediaService.State.DurationSeconds > 0)
            pos = Math.Min(pos, _mediaService.State.DurationSeconds);
        string formatted = FormatTrackTime(pos);
        MiniElapsedText.Text = formatted;
        DeckElapsedText.Text = formatted;

        if (!_isSeekingMedia && DateTime.UtcNow >= _seekGuardUntil)
        {
            UpdateMediaSeekVisual(pos, _mediaDurationSec);
        }
    }

    // --- UI Refresh Handlers ---

    private bool _isIdleBreathing;

    private void UpdateIdleBarBreathing(bool shouldBreathe)
    {
        bool allow = shouldBreathe && PerformanceController.Instance.Mode != PerformanceMode.Potato;
        if (allow == _isIdleBreathing) return;
        _isIdleBreathing = allow;

        if (allow)
        {
            var dur = TimeSpan.FromMilliseconds(2000);
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };

            var opacityAnim = new DoubleAnimation(0.20, 0.88, dur)
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = ease
            };
            // 12 FPS is indistinguishable on a slow 2s sine pulse and cuts idle GPU usage by ~80%!
            Timeline.SetDesiredFrameRate(opacityAnim, 12);

            IdleBarScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            IdleBarScale.ScaleX = 1.0;
            IdleCenterBar.BeginAnimation(OpacityProperty, opacityAnim);
        }
        else
        {
            IdleCenterBar.BeginAnimation(OpacityProperty, null);
            IdleBarScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            IdleCenterBar.Opacity = 0.45;
            IdleBarScale.ScaleX = 1.0;
        }
    }

    private void UpdateCompactPillText()
    {
        var t = _telemetryService.Telemetry;

        if (_telemetryService.IsGameModeActive)
        {
            // Substate 4: Transparent Game Mode Overlay (3s Game Name Banner -> FPS + GPU/CPU)
            IdleStripPanel.Visibility = Visibility.Collapsed;
            CompactLeftBadge.Visibility = Visibility.Collapsed;
            CompactGameStrip.Visibility = Visibility.Visible;
            CompactGameNameText.Visibility = _showingGameNameBanner ? Visibility.Visible : Visibility.Collapsed;
            CompactGameStatsPanel.Visibility = _showingGameNameBanner ? Visibility.Collapsed : Visibility.Visible;
            if (t.HasRealFps)
            {
                CompactGameFps.Text = t.Fps.ToString();
                CompactGameUnit.Text = " FPS";
            }
            else
            {
                CompactGameFps.Text = $"{t.GpuTemp}°C";
                CompactGameUnit.Text = "";
            }
            CompactGameDetail.Text = $"GPU {t.GpuUtil}% · CPU {t.CpuUsage}%";
        }
        else if (_timerService.IsTimerRunning || _timerService.IsStopwatchRunning)
        {
            // Substate 2: Timer / Stopwatch Running (Amber bar + Left badge)
            var amber = Color.FromRgb(0xFF, 0x9F, 0x0A);
            CompactGameStrip.Visibility = Visibility.Collapsed;
            IdleStripPanel.Visibility = Visibility.Collapsed;
            CompactLeftBadge.Visibility = Visibility.Visible;
            CompactBadgeCircle.Background = new SolidColorBrush(Color.FromArgb(51, amber.R, amber.G, amber.B));
            CompactBadgeIcon.Data = (Geometry)FindResource("IconTimer");
            CompactBadgeIcon.Fill = new SolidColorBrush(amber);
            CompactBadgeText.Text = _timerService.IsTimerRunning ? _timerService.Timer.TimeStr : _timerService.Stopwatch.MainStr;
            CompactBadgeText.Foreground = new SolidColorBrush(amber);
        }
        else if (t.MicActive || t.CamActive)
        {
            // Substate 3: Privacy Indicator Active (Mic/Cam)
            var sensorColor = t.CamActive ? Color.FromRgb(0x4A, 0xDE, 0x80) : Color.FromRgb(0xFF, 0x9F, 0x0A);
            CompactGameStrip.Visibility = Visibility.Collapsed;
            IdleStripPanel.Visibility = Visibility.Collapsed;
            CompactLeftBadge.Visibility = Visibility.Visible;
            CompactBadgeCircle.Background = new SolidColorBrush(Color.FromArgb(51, sensorColor.R, sensorColor.G, sensorColor.B));
            CompactBadgeIcon.Data = (Geometry)FindResource(t.CamActive ? "IconCamera" : "IconVolumeHigh");
            CompactBadgeIcon.Fill = new SolidColorBrush(sensorColor);
            CompactBadgeText.Text = t.CamActive ? "CAM" : "MIC";
            CompactBadgeText.Foreground = new SolidColorBrush(sensorColor);
        }
        else
        {
            // Substate 0: Pure Idle Mode — Centered Breathing Minimal Bar
            CompactGameStrip.Visibility = Visibility.Collapsed;
            CompactLeftBadge.Visibility = Visibility.Collapsed;
            IdleStripPanel.Visibility = Visibility.Visible;
            IdleCenterBar.Width = 64;
        }

        UpdateIdleBarBreathing(_currentState == IslandState.Compact && IdleStripPanel.Visibility == Visibility.Visible && !_isVolumeHudActive);
    }

    private void RollMiniPillTo(bool showInfo, bool showLyric, bool showIdleBar, bool animate = true, bool forceRollLyric = false)
    {
        bool useAnim = animate && PerformanceController.Instance.Mode != PerformanceMode.Potato;
        var dur = TimeSpan.FromMilliseconds(260);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        void ApplyRoll(TranslateTransform tr, UIElement el, bool visible, double targetOpacity = 1.0, bool forceRoll = false)
        {
            if (!useAnim)
            {
                el.BeginAnimation(OpacityProperty, null);
                tr.BeginAnimation(TranslateTransform.YProperty, null);
                el.Opacity = visible ? targetOpacity : 0.0;
                tr.Y = visible ? 0 : 44;
                return;
            }

            if (visible)
            {
                // If already visible at Y == 0 (e.g. hover/mouse-leave on song title), don't roll it in again!
                if (!forceRoll && Math.Abs(tr.Y) < 1.0 && el.Opacity > 0.5)
                    return;

                el.BeginAnimation(OpacityProperty, null);
                el.Opacity = targetOpacity;
                double fromY = (forceRoll || tr.Y <= 0) ? 38 : tr.Y;
                tr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(fromY, 0, dur) { EasingFunction = ease });
            }
            else if (Math.Abs(tr.Y) < 20 && el.Opacity > 0.05)
            {
                // Roll cleanly up and out of the 32px clip (to -44 so zero stray pixels ever peek at the bottom!)
                var outAnim = new DoubleAnimation(tr.Y, -44, dur) { EasingFunction = ease };
                outAnim.Completed += (_, _) =>
                {
                    if (tr.Y <= -40) el.Opacity = 0.0;
                };
                tr.BeginAnimation(TranslateTransform.YProperty, outAnim);
            }
            else
            {
                el.BeginAnimation(OpacityProperty, null);
                tr.BeginAnimation(TranslateTransform.YProperty, null);
                el.Opacity = 0.0;
                tr.Y = 44;
            }
        }

        ApplyRoll(MiniInfoTranslate, MediaInfoPanel, showInfo, 1.0);
        ApplyRoll(MiniLyricTranslate, MediaLyricText, showLyric, 1.0, forceRollLyric);
        ApplyRoll(MiniIdleBarTranslate, MediaIdleBar, showIdleBar, 0.85);
    }

    private void ShowMediaPillInfoTemporarily()
    {
        _mediaInfoHideTimer?.Stop();
        _showingMiniInfo = true;
        RollMiniPillTo(showInfo: true, showLyric: false, showIdleBar: false, animate: true);

        if (_isMediaPillHovered) return;

        _mediaInfoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _mediaInfoHideTimer.Tick += (_, _) =>
        {
            _mediaInfoHideTimer?.Stop();
            if (!_isMediaPillHovered)
            {
                _showingMiniInfo = false;
                bool hasLyricLine = _telemetryService.Telemetry.ShowMiniPillLyrics &&
                                    _lyricsService.CurrentLyrics?.HasSyncedLyrics == true &&
                                    !string.IsNullOrWhiteSpace(MediaLyricText.Text);
                RollMiniPillTo(showInfo: false, showLyric: hasLyricLine, showIdleBar: !hasLyricLine, animate: true);
            }
        };
        _mediaInfoHideTimer.Start();
    }

    private void MediaCompactView_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isMediaPillHovered = true;
        _showingMiniInfo = true;
        _mediaInfoHideTimer?.Stop();
        RollMiniPillTo(showInfo: true, showLyric: false, showIdleBar: false, animate: true);
    }

    private void MediaCompactView_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isMediaPillHovered = false;
        ShowMediaPillInfoTemporarily();
    }

    /// <summary>
    /// 3D album art flip + crisp vertical roll-up animation whenever a track is skipped or changed.
    /// </summary>
    private void PlayTrackRollAnimation(bool reverse)
    {
        if (PerformanceController.Instance.Mode == PerformanceMode.Potato) return;

        double startY = reverse ? -22.0 : 22.0;
        var rollDur = TimeSpan.FromMilliseconds(280);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        // Roll Track Title & Artist (Compact Pill + Expanded Deck — crisp roll, no fade!)
        MediaInfoPanel.Opacity = 1.0;
        DeckTrackInfoPanel.Opacity = 1.0;
        MiniInfoTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startY, 0, rollDur) { EasingFunction = ease });
        DeckInfoTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startY, 0, rollDur) { EasingFunction = ease });

        // 3D Flip Album Art (ScaleX: 1.0 -> 0.04 -> 1.0)
        var flip = new DoubleAnimationUsingKeyFrames();
        flip.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        flip.KeyFrames.Add(new EasingDoubleKeyFrame(0.04, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150))) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } });
        flip.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320))) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });

        MiniArtScale.BeginAnimation(ScaleTransform.ScaleXProperty, flip);
        DeckArtScale.BeginAnimation(ScaleTransform.ScaleXProperty, flip);
    }

    private void OnLyricsLoaded(TrackLyrics? lyrics)
    {
        _lastLyricLineIndex = -1;
        MediaLyricText.Text = string.Empty;
        LyricsDeckTitle.Text = _mediaService.IsMediaActive ? $"Lyrics · {_mediaService.State.Title}" : "Synced Lyrics";

        RebuildLyricsDeck(lyrics);

        if (lyrics != null && lyrics.HasSyncedLyrics && _mediaService.State.IsPlaying)
        {
            if (!_lyricsSyncTimer.IsEnabled) _lyricsSyncTimer.Start();
            UpdateActiveLyricLine();
        }
        else
        {
            _lyricsSyncTimer.Stop();
        }
    }

    private void RebuildLyricsDeck(TrackLyrics? lyrics)
    {
        LyricsLinesPanel.Children.Clear();
        if (lyrics == null || lyrics.Lines.Count == 0)
        {
            LyricsEmptyState.Visibility = Visibility.Visible;
            LyricsScrollViewer.Visibility = Visibility.Collapsed;
            LyricsEmptyText.Text = _mediaService.IsMediaActive ? "No lyrics for this track" : "Play any song to load live synced lyrics…";
            RetryLyricsBtn.Visibility = _mediaService.IsMediaActive ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        LyricsEmptyState.Visibility = Visibility.Collapsed;
        LyricsScrollViewer.Visibility = Visibility.Visible;

        for (int i = 0; i < lyrics.Lines.Count; i++)
        {
            var line = lyrics.Lines[i];
            var group = new TransformGroup();
            group.Children.Add(new ScaleTransform(0.95, 0.95));
            group.Children.Add(new TranslateTransform(0, 0));

            var tb = new TextBlock
            {
                Text = line.Text,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                TextWrapping = TextWrapping.Wrap,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                RenderTransformOrigin = new System.Windows.Point(0.5, 0.5),
                RenderTransform = group,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(4, 2, 4, 2),
                Background = System.Windows.Media.Brushes.Transparent,
                Opacity = 0.55
            };

            if (lyrics.HasSyncedLyrics)
            {
                double jumpSec = line.TimeSeconds;
                tb.Cursor = System.Windows.Input.Cursors.Hand;
                tb.ToolTip = $"Jump to {FormatTrackTime(jumpSec)}";
                tb.MouseEnter += (_, _) =>
                {
                    tb.BeginAnimation(OpacityProperty, null);
                    tb.Opacity = 1.0;
                };
                tb.MouseLeave += (_, _) =>
                {
                    int idx = LyricsLinesPanel.Children.IndexOf(tb);
                    if (idx != _lastLyricLineIndex)
                        tb.Opacity = idx < _lastLyricLineIndex ? 0.32 : 0.60;
                };
                tb.MouseLeftButtonUp += async (_, e) =>
                {
                    e.Handled = true;
                    await SeekToSecondsAsync(jumpSec);
                };
            }

            LyricsLinesPanel.Children.Add(tb);
        }
    }

    private DispatcherTimer? _lyricScrollAnimTimer;
    private double _lyricScrollStart;
    private double _lyricScrollTarget;
    private DateTime _lyricScrollStartTime;

    private void SmoothScrollLyricsTo(double targetOffset)
    {
        _lyricScrollAnimTimer?.Stop();
        double maxOffset = LyricsScrollViewer.ScrollableHeight;
        _lyricScrollStart = LyricsScrollViewer.VerticalOffset;
        _lyricScrollTarget = Math.Clamp(targetOffset, 0, Math.Max(0, maxOffset));
        _lyricScrollStartTime = DateTime.UtcNow;

        if (PerformanceController.Instance.Mode == PerformanceMode.Potato || Math.Abs(_lyricScrollTarget - _lyricScrollStart) < 1.0)
        {
            LyricsScrollViewer.ScrollToVerticalOffset(_lyricScrollTarget);
            return;
        }

        _lyricScrollAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _lyricScrollAnimTimer.Tick += (_, _) =>
        {
            double t = Math.Clamp((DateTime.UtcNow - _lyricScrollStartTime).TotalMilliseconds / 360.0, 0.0, 1.0);
            // Smooth CubicEaseOut
            double eased = 1.0 - Math.Pow(1.0 - t, 3.0);
            LyricsScrollViewer.ScrollToVerticalOffset(_lyricScrollStart + (_lyricScrollTarget - _lyricScrollStart) * eased);
            if (t >= 1.0) _lyricScrollAnimTimer?.Stop();
        };
        _lyricScrollAnimTimer.Start();
    }

    private void UpdateActiveLyricLine()
    {
        var lyrics = _lyricsService.CurrentLyrics;
        if (lyrics == null || !lyrics.HasSyncedLyrics || !_mediaService.State.IsPlaying) return;

        double elapsed = (DateTime.UtcNow - _basePosTimestamp).TotalSeconds;
        double estimatedPos = _basePosSeconds + Math.Max(0, elapsed);
        int idx = _lyricsService.GetActiveLineIndex(estimatedPos);

        if (idx < 0 || idx == _lastLyricLineIndex || idx >= lyrics.Lines.Count) return;
        _lastLyricLineIndex = idx;

        string lineText = lyrics.Lines[idx].Text;
        MediaLyricText.Text = lineText;

        // Crisp roll-up animation for the new lyric line in Media Compact Pill (if enabled, no fade!)
        if (_telemetryService.Telemetry.ShowMiniPillLyrics && !_showingMiniInfo && !_isMediaPillHovered && MediaCompactView.Visibility == Visibility.Visible)
        {
            RollMiniPillTo(showInfo: false, showLyric: true, showIdleBar: false, animate: true, forceRollLyric: true);
        }

        // Animated highlight + smooth centered scroll in Lyrics Deck
        var accent = new SolidColorBrush(_mediaService.State.PosterColor);
        var muted = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
        var animDur = TimeSpan.FromMilliseconds(280);
        var animEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        for (int i = 0; i < LyricsLinesPanel.Children.Count; i++)
        {
            if (LyricsLinesPanel.Children[i] is TextBlock tb)
            {
                bool active = i == idx;
                tb.Foreground = active ? accent : muted;
                tb.FontWeight = active ? FontWeights.Bold : FontWeights.Medium;
                double targetOpacity = active ? 1.0 : (i < idx ? 0.32 : 0.60);
                tb.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, animDur));

                if (tb.RenderTransform is TransformGroup tg && tg.Children.Count >= 2 &&
                    tg.Children[0] is ScaleTransform sc && tg.Children[1] is TranslateTransform tr)
                {
                    double targetScale = active ? 1.08 : 0.94;
                    sc.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(targetScale, animDur) { EasingFunction = animEase });
                    sc.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(targetScale, animDur) { EasingFunction = animEase });
                    if (active)
                    {
                        tr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, animDur) { EasingFunction = animEase });
                    }
                }

                if (active && TabLyricsDeck.Visibility == Visibility.Visible)
                {
                    try
                    {
                        var pos = tb.TranslatePoint(new System.Windows.Point(0, 0), LyricsLinesPanel);
                        double centeredOffset = pos.Y - (LyricsScrollViewer.ViewportHeight / 2.0) + (tb.ActualHeight / 2.0);
                        SmoothScrollLyricsTo(centeredOffset);
                    }
                    catch { }
                }
            }
        }
    }

    private void OnMediaChanged(MediaState media)
    {
        MiniTrackTitle.Text = media.Title;
        MiniTrackArtist.Text = media.Artist;
        MiniAlbumArt.Source = media.ThumbnailImage;
        MiniPosterArt.Source = media.ThumbnailImage;

        DeckTrackTitle.Text = media.Title;
        DeckTrackArtist.Text = media.Artist;
        DeckAlbumArt.Source = media.ThumbnailImage;
        DeckPosterArt.Source = media.ThumbnailImage;
        LyricsAlbumArt.Source = media.ThumbnailImage;
        LyricsPosterArt.Source = media.ThumbnailImage;
        PlayPauseIconPath.Data = (Geometry)FindResource(media.IsPlaying ? "IconPause" : "IconPlay");
        MockMediaBtn.Content = _mediaService.IsMockMode ? "Real" : "Mock";

        _mediaDurationSec = Math.Max(1, media.DurationSeconds);
        if (!_isSeekingMedia && DateTime.UtcNow >= _seekGuardUntil)
        {
            _basePosSeconds = media.PositionSeconds;
            _basePosTimestamp = DateTime.UtcNow;
            UpdateMediaSeekVisual(media.PositionSeconds, _mediaDurationSec);
        }
        DeckTotalText.Text = FormatTrackTime(media.DurationSeconds);
        UpdateElapsedTimeLabels();

        UpdateVinylSpinAnimation(media.IsPlaying && (_currentState == IslandState.MediaCompact || _currentState == IslandState.Expanded));

        // Detect track skip/change -> play 3D flip + roll animation & fetch synced lyrics!
        string trackKey = $"{media.Title}|{media.Artist}";
        if (trackKey != _lastDisplayedTrackKey && media.IsMediaActive)
        {
            _lastDisplayedTrackKey = trackKey;
            ShowMediaPillInfoTemporarily();
            PlayTrackRollAnimation(_lastSkipWasPrevious);
            _lastSkipWasPrevious = false;
            _ = _lyricsService.LoadLyricsForTrackAsync(media.Title, media.Artist, media.Album);
        }

        if (!media.IsPlaying)
        {
            if (_waveTimer.IsEnabled) _waveTimer.Stop();
            _lyricsSyncTimer.Stop();
            SetWaveBarsPausedDots();
        }
        else
        {
            if (_lyricsService.CurrentLyrics?.HasSyncedLyrics == true && !_lyricsSyncTimer.IsEnabled)
                _lyricsSyncTimer.Start();
            if (MediaCompactView.Visibility == Visibility.Visible)
            {
                SetWaveBarsPlaying();
                if (PerformanceController.Instance.Mode != PerformanceMode.Potato && !_waveTimer.IsEnabled)
                    _waveTimer.Start();
            }
        }

        ApplyActiveTheme();

        if (_currentState is IslandState.Compact or IslandState.MediaCompact)
        {
            TransitionToState(DetermineCollapsedState());
        }
    }

    private void ShowVolumeHud(double vol, bool muted)
    {
        if (_currentState is IslandState.Expanded or IslandState.Alert) return;

        int pct = muted ? 0 : (int)Math.Round(vol * 100);
        VolumeHudIcon.Data = (Geometry)FindResource(muted || pct == 0 ? "IconVolumeMute" : "IconVolumeHigh");
        VolumeHudIcon.Fill = muted || pct == 0
            ? new SolidColorBrush(Color.FromRgb(0xF4, 0x3F, 0x5E))
            : (System.Windows.Media.Brush)Application.Current.Resources["ThemeAccentBrush"];
        VolumeHudText.Text = muted ? LocalizationService.Get("muted", _telemetryService.IsArabic) : $"{pct}%";
        VolumeHudFill.Width = Math.Clamp(muted ? 0 : vol, 0, 1) * 176.0;

        _isVolumeHudActive = true;
        TransitionToState(_currentState);

        _volumeHudTimer?.Stop();
        _volumeHudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(IslandConstants.VolumeHudDismissMs) };
        _volumeHudTimer.Tick += (_, _) =>
        {
            _volumeHudTimer?.Stop();
            _isVolumeHudActive = false;
            TransitionToState(DetermineCollapsedState());
        };
        _volumeHudTimer.Start();
    }

    private void OnNotificationReceived(IslandNotificationEvent evt)
    {
        bool incomingIsApproval = evt.IsApprovalRequired || evt.Type == IslandEventType.AgentApproval;
        // Never let a background toast overwrite an active approval prompt waiting for user Accept/Reject
        if (!incomingIsApproval && _currentState == IslandState.Alert && _activeAlert?.IsApprovalRequired == true)
            return;
        // Silence periodic Islamic reminders during Game Mode (always allow Adhan)
        if (evt.Type == IslandEventType.Islamic && evt.Source != "ADHAN" && _telemetryService.IsGameModeActive)
            return;

        _alertDismissTimer?.Stop();
        if (_currentState != IslandState.Alert) _stateBeforeAlert = _currentState;
        _activeAlert = evt;

        Color accent = string.Equals(evt.Source, "UPDATE", StringComparison.OrdinalIgnoreCase)
            ? Color.FromRgb(0x10, 0xB9, 0x81)
            : evt.Type switch
            {
                IslandEventType.WhatsApp => Color.FromRgb(0x25, 0xD3, 0x66),
                IslandEventType.Islamic => Color.FromRgb(0x10, 0xB9, 0x81),
                IslandEventType.Success => Color.FromRgb(0x10, 0xB9, 0x81),
                IslandEventType.Warning => Color.FromRgb(0xF5, 0x9E, 0x0B),
                IslandEventType.Error => Color.FromRgb(0xEF, 0x44, 0x44),
                IslandEventType.AgentApproval => Color.FromRgb(0x5E, 0xEA, 0xD4),
                _ => Color.FromRgb(0x8B, 0x5C, 0xF6)
            };

        string iconKey = !string.IsNullOrWhiteSpace(evt.IconName) && TryFindResource(evt.IconName) is Geometry
            ? evt.IconName
            : evt.Type switch
            {
                IslandEventType.WhatsApp => "IconWhatsApp",
                IslandEventType.Islamic => "IconCrescent",
                IslandEventType.Success => "IconCheck",
                IslandEventType.Warning => "IconAlert",
                IslandEventType.Error => "IconClose",
                _ => "IconSparkles"
            };

        var brush = new SolidColorBrush(accent);
        AlertIconPath.Data = (Geometry)FindResource(iconKey);
        AlertIconPath.Fill = brush;
        AlertIconBg.BorderBrush = brush;
        AlertIconBg.Background = new SolidColorBrush(Color.FromArgb(40, accent.R, accent.G, accent.B));
        AlertSourceText.Text = evt.Source.ToUpperInvariant();
        AlertSourceText.Foreground = brush;
        AlertBadge.Background = new SolidColorBrush(Color.FromArgb(50, accent.R, accent.G, accent.B));
        bool rtl = evt.Type == IslandEventType.Islamic || ContainsArabic(evt.Message) || ContainsArabic(evt.Title);
        AlertTitleText.FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        AlertMessageText.FlowDirection = rtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        AlertTitleText.Text = evt.Title;
        AlertMessageText.Text = evt.Message;
        AlertMessageScroll.ScrollToTop();

        if (evt.Type == IslandEventType.Islamic && _mediaService.State.IsPlaying && !_pausedMediaForIslamicAlert)
        {
            _pausedMediaForIslamicAlert = true;
            _ = _mediaService.TogglePlayPauseAsync();
        }

        if (evt.Source == "ADHAN")
            _ = StartAdhanAudioAsync(evt.Id == "adhan_fajr");

        bool isApproval = evt.IsApprovalRequired || evt.Type == IslandEventType.AgentApproval;
        AlertApproveBtn.Visibility = isApproval ? Visibility.Visible : Visibility.Collapsed;
        AlertRejectBtn.Visibility = isApproval ? Visibility.Visible : Visibility.Collapsed;

        TransitionToState(IslandState.Alert);

        if (isApproval && !_telemetryService.IsGameModeActive)
            NotchSoundService.PlayApprovalPrompt();

        if (!isApproval)
        {
            int dismissMs = evt.Source == "ADHAN"
                ? 180000
                : evt.Type == IslandEventType.Islamic ? 20000 : IslandConstants.AlertAutoDismissMs;
            _alertDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(dismissMs) };
            _alertDismissTimer.Tick += (_, _) => DismissAlert();
            _alertDismissTimer.Start();
        }
    }

    private Size GetAlertTargetSize()
    {
        if (_activeAlert?.Type != IslandEventType.Islamic)
            return IslandConstants.AlertSize;

        int len = _activeAlert.Message?.Length ?? 0;
        int estLines = Math.Max(1, (int)Math.Ceiling(len / 46.0));
        double height = Math.Clamp(60 + estLines * 22, 84, 178);
        return new Size(460, height);
    }

    private async Task StartAdhanAudioAsync(bool isFajr)
    {
        StopAdhanAudio();
        string? path = await _islamicService.GetOrDownloadAdhanAudioPathAsync(isFajr);
        if (string.IsNullOrWhiteSpace(path) || _activeAlert?.Source != "ADHAN") return;

        await Dispatcher.InvokeAsync(() =>
        {
            try
            {
                _adhanPlayer = new System.Windows.Media.MediaPlayer();
                _adhanPlayer.MediaEnded += (_, _) => Dispatcher.BeginInvoke(DismissAlert);
                _adhanPlayer.Open(new Uri(path, UriKind.Absolute));
                _adhanPlayer.Volume = 0.25;
                _adhanPlayer.Play();
            }
            catch { StopAdhanAudio(); }
        });
    }

    private void StopAdhanAudio()
    {
        try
        {
            if (_adhanPlayer != null)
            {
                _adhanPlayer.Stop();
                _adhanPlayer.Close();
                _adhanPlayer = null;
            }
        }
        catch { }
    }

    private void DismissAlert()
    {
        _alertDismissTimer?.Stop();
        _activeAlert = null;
        StopAdhanAudio();
        if (_pausedMediaForIslamicAlert)
        {
            _pausedMediaForIslamicAlert = false;
            if (!_mediaService.State.IsPlaying)
                _ = _mediaService.TogglePlayPauseAsync();
        }
        TransitionToState(_stateBeforeAlert == IslandState.Expanded ? IslandState.Expanded : DetermineCollapsedState());
    }

    private bool? _lastLocalizedArabic;

    private void ApplyFullLocalization(bool ar)
    {
        if (_lastLocalizedArabic == ar) return;
        _lastLocalizedArabic = ar;

        // Translate every labeled button & header across the whole HUD (Arabic RTL <-> English LTR)
        AgentApproveBtn.Content = LocalizationService.Get("approve", ar);
        AgentRejectBtn.Content = LocalizationService.Get("reject", ar);
        AlertApproveBtn.Content = LocalizationService.Get("accept", ar);
        AlertRejectBtn.Content = LocalizationService.Get("reject", ar);
        PerfPotatoBtn.Content = LocalizationService.Get("perfPotato", ar);
        PerfMidBtn.Content = LocalizationService.Get("perfMid", ar);
        PerfHighBtn.Content = LocalizationService.Get("perfHighEnd", ar);
        ArtStyleVinylBtn.Content = LocalizationService.Get("vinylDisc", ar);
        ArtStylePosterBtn.Content = LocalizationService.Get("posterOnly", ar);
        ShapeIslandBtn.Content = LocalizationService.Get("islandShape", ar);
        ShapeNotchBtn.Content = LocalizationService.Get("notchShape", ar);
        PickBgPhotoBtn.Content = LocalizationService.Get("choose", ar);
        ClearBgPhotoBtn.Content = LocalizationService.Get("clear", ar);
        RetryLyricsBtn.Content = LocalizationService.Get("searchAgain", ar);
        EnableLiveFpsBtn.Content = LocalizationService.Get("enableLiveFps", ar);
        SubtabTimerBtn.Content = LocalizationService.Get("timer", ar);
        SubtabSwBtn.Content = LocalizationService.Get("stopwatch", ar);
        StripAzkarLabel.Text = ar ? "الأذكار" : "Azkar";
        AzkarDeckTitle.Text = ar ? "الأذكار والقرآن" : "Azkar & Quran";
        NextAyahBtnLabel.Text = ar ? "آية جديدة" : "New Ayah";
        AzkarTestNowBtn.Content = ar ? "تجربة" : "Test Pill";
        AdhanTestNowBtn.Content = ar ? "تجربة الأذان" : "Test Adhan";
        FajrTestNowBtn.Content = ar ? "أذان الفجر" : "Test Fajr";
        RefreshAzkarUi();
        RefreshAzkarSettingsUi();

        // Translate Settings sidebar navigation labels
        SetNavBtnLabel(NavPerfBtn, LocalizationService.Get("navPerf", ar));
        SetNavBtnLabel(NavThemeBtn, LocalizationService.Get("navTheme", ar));
        SetNavBtnLabel(NavPillBtn, LocalizationService.Get("navPill", ar));
        SetNavBtnLabel(NavNotifBtn, LocalizationService.Get("navNotif", ar));
        SetNavBtnLabel(NavLangBtn, LocalizationService.Get("navLang", ar));

        // Walk visual tree to translate static labels inside Settings & Decks cleanly
        TranslateVisualTreeTexts(RootContent, ar);
    }

    private static void SetNavBtnLabel(Button btn, string text)
    {
        if (btn.Content is StackPanel sp && sp.Children.Count > 1 && sp.Children[1] is TextBlock tb)
            tb.Text = text;
    }

    private static readonly (string En, string Ar)[] StaticTranslations =
    [
        ("Dynamic Notch", "الشريط الذكي"),
        ("System Settings", "إعدادات النظام"),
        ("Sound & App Mixer", "الصوت ومازج التطبيقات"),
        ("MASTER VOLUME", "مستوى الصوت العام"),
        ("OUTPUT DEVICES", "أجهزة الإخراج"),
        ("APP VOLUME MIXER", "مازج صوت التطبيقات"),
        ("Wi-Fi Networks", "شبكات الواي فاي"),
        ("Timer & Stopwatch", "المؤقت وساعة الإيقاف"),
        ("Synced Lyrics", "كلمات متزامنة"),
        ("Lyrics", "الكلمات"),
        ("Mini Pill", "الشريط المصغّر"),
        ("Performance Profile", "نمط الأداء"),
        ("Game Mode", "وضع الألعاب"),
        ("Start with Windows", "التشغيل مع ويندوز"),
        ("Software Update", "تحديث البرنامج"),
        ("Themes", "السمات"),
        ("Media Artwork Style", "شكل غلاف الأغنية"),
        ("Background Photo", "صورة الخلفية"),
        ("Preview Player", "مشغّل تجريبي"),
        ("Notch Style", "شكل الشريط"),
        ("Lyrics in minimized pill", "الكلمات في الشريط المصغّر"),
        ("Collapsed Pill Modes", "أوضاع الشريط المصغّر"),
        ("WhatsApp toast banner", "إشعارات واتساب في ويندوز"),
        ("Antigravity Agent Bridge", "جسر وكيل Antigravity"),
        ("Approval Sound Pack", "أصوات الموافقة والرفض"),
        ("Interface Language & Direction", "لغة الواجهة والاتجاه"),
        ("Exit app", "إغلاق التطبيق"),
        ("Bluetooth", "البلوتوث"),
        ("Capture", "لقطة"),
        ("WhatsApp", "واتساب"),
        ("Import .ditheme", "استيراد .ditheme"),
    ];

    private static void TranslateVisualTreeTexts(DependencyObject parent, bool toArabic)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
            {
                foreach (var (en, ar) in StaticTranslations)
                {
                    if (toArabic && tb.Text == en) { tb.Text = ar; break; }
                    if (!toArabic && tb.Text == ar) { tb.Text = en; break; }
                }
            }
            else if (child is Button btn && btn.Content is string s && !string.IsNullOrWhiteSpace(s))
            {
                foreach (var (en, ar) in StaticTranslations)
                {
                    if (toArabic && s == en) { btn.Content = ar; break; }
                    if (!toArabic && s == ar) { btn.Content = en; break; }
                }
            }
            TranslateVisualTreeTexts(child, toArabic);
        }
    }

    private void RefreshAudioUi()
    {
        double effective = _audioService.IsMuted ? 0.0 : _audioService.Volume;
        int pct = (int)Math.Round(effective * 100);

        StripVolumeLabel.Text = _telemetryService.IsArabic ? LocalizationService.Get("volume", true) : "Vol";
        StripVolumePct.Text = _audioService.IsMuted ? LocalizationService.Get("muted", _telemetryService.IsArabic) : $"{pct}%";
        StripVolumeIcon.Data = (Geometry)FindResource(_audioService.IsMuted || pct == 0 ? "IconVolumeMute" : "IconVolumeHigh");
        StripVolumeIcon.Fill = new SolidColorBrush(_audioService.IsMuted ? Color.FromRgb(0xF4, 0x3F, 0x58) : Color.FromRgb(0x10, 0xB9, 0x81));
        double stripW = StripVolumeBorder.ActualWidth > 0 ? StripVolumeBorder.ActualWidth : 98;
        StripVolumeFill.Width = stripW * effective;

        SoundMasterPercent.Text = _audioService.IsMuted ? "0%" : $"{pct}%";
        SoundMuteIconPath.Data = (Geometry)FindResource(_audioService.IsMuted || pct == 0 ? "IconVolumeMute" : "IconVolumeHigh");
        SoundMuteIconPath.Fill = new SolidColorBrush(_audioService.IsMuted ? Color.FromRgb(0xE5, 0x4D, 0x58) : Color.FromRgb(0xF1, 0xF5, 0xF9));
        UpdateMasterVolTrackVisual();
    }

    private void UpdateMasterVolTrackVisual()
    {
        double effective = _audioService.IsMuted ? 0.0 : _audioService.Volume;
        double trackW = MasterVolTrack.ActualWidth > 0 ? MasterVolTrack.ActualWidth : 560;
        MasterVolFill.Width = Math.Clamp(trackW * effective, 0, trackW);
    }

    private void SetMasterVolumeFromMouse(System.Windows.Input.MouseEventArgs e)
    {
        double trackW = MasterVolTrack.ActualWidth;
        if (trackW <= 0) return;
        double x = Math.Clamp(e.GetPosition(MasterVolTrack).X, 0, trackW);
        _audioService.SetVolume(x / trackW);
    }

    private void MasterVolTrack_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingMasterVol = true;
        MasterVolTrack.CaptureMouse();
        SetMasterVolumeFromMouse(e);
    }

    private void MasterVolTrack_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isDraggingMasterVol) SetMasterVolumeFromMouse(e);
    }

    private void MasterVolTrack_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingMasterVol)
        {
            _isDraggingMasterVol = false;
            MasterVolTrack.ReleaseMouseCapture();
        }
    }

    private void MasterVolTrack_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateMasterVolTrackVisual();

    private void StripVolumeBorder_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        double delta = e.Delta > 0 ? 0.04 : -0.04;
        _audioService.SetVolume(_audioService.Volume + delta);
        e.Handled = true;
    }

    private void RebuildSoundDeckLists()
    {
        OutputDevicesPanel.Children.Clear();
        foreach (var dev in _audioService.OutputDevices)
        {
            var btn = new Button
            {
                Content = (dev.IsDefault ? "● " : "○ ") + dev.Name,
                Style = (Style)FindResource(dev.IsDefault ? "AccentButton" : "PillButton"),
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                Margin = new Thickness(0, 2, 0, 2),
                Height = 28
            };
            btn.Click += (_, _) => _audioService.SetDefaultDevice(dev.Id);
            OutputDevicesPanel.Children.Add(btn);
        }

        AppSessionsPanel.Children.Clear();
        foreach (var app in _audioService.AppSessions)
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 4) };
            var lbl = new TextBlock
            {
                Text = $"{app.Name} ({(int)(app.Volume * 100)}%)",
                Foreground = Brushes.White,
                FontSize = 10.5,
                Width = 115,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var slider = new Slider
            {
                Style = (Style)FindResource("ModernSlider"),
                Minimum = 0,
                Maximum = 100,
                Value = app.Volume * 100,
                VerticalAlignment = VerticalAlignment.Center
            };
            int pid = app.ProcessId;
            slider.ValueChanged += (_, args) => _audioService.SetAppVolume(pid, args.NewValue / 100.0);
            DockPanel.SetDock(lbl, Dock.Left);
            row.Children.Add(lbl);
            row.Children.Add(slider);
            AppSessionsPanel.Children.Add(row);
        }
    }

    private void RefreshWifiUi()
    {
        if (!_wifiService.HasWifiAdapter)
        {
            StripWifiText.Text = _telemetryService.IsArabic ? "لا يوجد Wi-Fi" : "No Wi-Fi";
            StripWifiIcon.Fill = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            StripWifiBtn.IsEnabled = false;
            StripWifiBtn.Opacity = 0.45;
            if (TabWifiDeck.Visibility == Visibility.Visible)
                ShowDeckTab(0);
            return;
        }

        StripWifiBtn.IsEnabled = true;
        StripWifiBtn.Opacity = 1.0;
        StripWifiIcon.Fill = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
        StripWifiText.Text = _wifiService.IsConnected ? _wifiService.Ssid : "Wi-Fi Off";

        if (TabWifiDeck.Visibility == Visibility.Visible)
        {
            WifiNetworksPanel.Children.Clear();
            foreach (var net in _wifiService.AvailableNetworks)
            {
                var btn = new Button
                {
                    Content = $"{(net.IsConnected ? "● " : "")}{net.Ssid}  ·  {net.SignalQuality}%",
                    Style = (Style)FindResource(net.IsConnected ? "AccentButton" : "PillButton"),
                    HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                    Margin = new Thickness(0, 2, 0, 2),
                    Height = 30
                };
                string ssid = net.Ssid;
                btn.Click += async (_, _) => await _wifiService.ConnectAsync(ssid);
                WifiNetworksPanel.Children.Add(btn);
            }
        }
    }

    private bool _lastGameModeActive;

    private void RefreshTelemetryUi()
    {
        var t = _telemetryService.Telemetry;
        bool ar = t.IsArabic;
        bool gameModeChanged = _telemetryService.IsGameModeActive != _lastGameModeActive;
        _lastGameModeActive = _telemetryService.IsGameModeActive;

        RootContent.FlowDirection = ar ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        GameModeSettingsSwitch.IsChecked = _telemetryService.IsGameModeActive;
        GameModeStatusText.Text = _telemetryService.IsGameModeActive
            ? $"Active{(string.IsNullOrWhiteSpace(t.ActiveGameName) ? "" : $" · {t.ActiveGameName}")} · Transparent overlay"
            : "Auto-detect games · Transparent top-most overlay";

        // Trigger 3-second Game Name Banner whenever a new game is detected
        if (_telemetryService.IsGameModeActive)
        {
            string detected = string.IsNullOrWhiteSpace(t.ActiveGameName) ? "Game Mode" : t.ActiveGameName;
            if (gameModeChanged || !string.Equals(detected, _lastDetectedGameName, StringComparison.OrdinalIgnoreCase))
            {
                _lastDetectedGameName = detected;
                TriggerGameNameBanner(detected);
            }
        }
        else if (gameModeChanged)
        {
            _lastDetectedGameName = string.Empty;
            _showingGameNameBanner = false;
            _gameBannerTimer?.Stop();
            if (_deferredUpdateNotice != null)
            {
                var pending = _deferredUpdateNotice;
                _deferredUpdateNotice = null;
                OnUpdateAvailable(pending);
            }
        }
        NowPlayingHeader.Text = LocalizationService.Get("nowPlaying", ar);
        PerfHeaderText.Text = LocalizationService.Get("performance", ar);
        LanguageToggleBtn.Content = LocalizationService.Get("langCode", ar);
        ApplyFullLocalization(ar);

        if (t.HasRealFps)
        {
            TelemetryFpsText.Text = t.Fps.ToString();
            TelemetryRingUnit.Text = "FPS";
        }
        else
        {
            TelemetryFpsText.Text = $"{t.GpuTemp}°";
            TelemetryRingUnit.Text = "GPU";
        }
        TelemetryDetailText.Text = $"GPU {t.GpuUtil}% ({t.GpuTemp}°C) · CPU {t.CpuUsage}% ({t.CpuTemp}°C)";
        EnableLiveFpsRow.Visibility = _telemetryService.IsEtwFpsActive ? Visibility.Collapsed : Visibility.Visible;

        // Sync Minimized Pill Lyrics toggle switches
        bool showMini = t.ShowMiniPillLyrics;
        MiniLyricsStatusText.Text = showMini ? "Visible in minimized mode" : "Hidden (Minimal bar only)";
        MiniLyricsSettingsSwitch.IsChecked = showMini;
        MiniLyricsDeckSwitch.IsChecked = showMini;
        if (!showMini && !_showingMiniInfo)
        {
            RollMiniPillTo(showInfo: false, showLyric: false, showIdleBar: true, animate: true);
        }

        // Sync Media Artwork Style (Vinyl Disc vs Poster Only), Notch Shape Mode, and Background Photo
        ApplyArtworkStyle(t.UsePosterOnlyArt);
        ApplyNotchShapeMode(t.UseMacNotchMode);
        ApplyBackgroundPhoto(t.BackgroundPhotoPath);

        // Sync Windows Auto-Start switch
        bool autoStart = _telemetryService.IsAutoStartEnabled;
        AutoStartSettingsSwitch.IsChecked = autoStart;
        AutoStartStatusText.Text = autoStart
            ? "Enabled · Launches automatically at Windows sign-in"
            : "Disabled · Launch manually";

        UpdateCompactPillText();

        if (gameModeChanged && _currentState is IslandState.Compact or IslandState.MediaCompact)
        {
            TransitionToState(DetermineCollapsedState());
        }
        else if (gameModeChanged)
        {
            ApplyGameOverlayTransparency();
        }
    }

    private void RefreshTimerUi()
    {
        var tm = _timerService.Timer;
        var sw = _timerService.Stopwatch;
        StripTimerLabel.Text = LocalizationService.Get("timer", _telemetryService.IsArabic);
        StripTimerVal.Text = tm.TimeStr;
        TimerBigText.Text = tm.TimeStr;
        TimerEndsText.Text = tm.EndsAt;
        TimerStartBtn.Content = tm.IsRunning ? "Pause" : "Start";

        SwMainText.Text = sw.MainStr;
        SwSubText.Text = sw.SubStr;
        SwLapText.Text = sw.CurrentLapStr;
        SwStartBtn.Content = sw.IsRunning ? "Stop" : "Start";
        SwLapBtn.Content = sw.IsRunning ? "Lap" : "Reset";

        SwLapsPanel.Children.Clear();
        foreach (var lap in sw.Laps)
        {
            var color = lap.IsFastest ? Color.FromRgb(0x4A, 0xDE, 0x80)
                : lap.IsSlowest ? Color.FromRgb(0xEF, 0x44, 0x44)
                : Color.FromRgb(0xE8, 0xEA, 0xED);
            SwLapsPanel.Children.Add(new TextBlock
            {
                Text = $"Lap {lap.LapNum}   {lap.LapTimeStr}",
                Foreground = new SolidColorBrush(color),
                FontSize = 11.5,
                Margin = new Thickness(4, 2, 4, 2)
            });
        }
        UpdateCompactPillText();
    }

    private void RefreshAgentUi()
    {
        AgentHeaderText.Text = $"{LocalizationService.Get("aiAgent", _telemetryService.IsArabic)} · {_agentService.AgentName}";
        AgentStatusText.Text = _agentService.StatusText;
        AgentStatusText.FlowDirection = ContainsArabic(_agentService.StatusText) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        AgentApproveBtn.IsEnabled = _agentService.IsWaitingPermission;
        AgentRejectBtn.IsEnabled = _agentService.IsWaitingPermission;
    }

    private void RefreshWhatsAppSettingsUi()
    {
        bool hidden = _whatsAppService.IsSystemBannerHidden;
        WhatsAppToastStatusText.Text = hidden ? "Hidden (Dynamic Island Exclusive)" : "Visible in Windows Action Center";
        ToggleWhatsAppBannerBtn.Content = hidden ? "Unhide" : "Hide";
    }

    private static Color BlendColor(Color baseCol, Color tint, double amount)
    {
        double inv = 1.0 - amount;
        return Color.FromRgb(
            (byte)Math.Clamp(baseCol.R * inv + tint.R * amount, 0, 255),
            (byte)Math.Clamp(baseCol.G * inv + tint.G * amount, 0, 255),
            (byte)Math.Clamp(baseCol.B * inv + tint.B * amount, 0, 255));
    }

    private string _lastThemeSignature = string.Empty;
    private string _lastThemeGridKey = string.Empty;

    private static SolidColorBrush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void ApplyActiveTheme()
    {
        var theme = ThemePackageService.Instance.ActiveTheme;
        bool useAdaptive = theme.AdaptiveColors.Enabled && _mediaService.IsMediaActive;
        var primary = _mediaService.State.PosterColor;
        var secondary = _mediaService.State.SecondaryPosterColor;
        string sig = $"{theme.BasePath}|{theme.ThemeName}|{useAdaptive}|{primary}|{secondary}|{ThemePackageService.Instance.InstalledThemes.Count}|{_telemetryService.Telemetry.BackgroundPhotoPath}";
        if (sig == _lastThemeSignature) return;
        _lastThemeSignature = sig;

        var baseBg = DynamicIslandThemeModel.ParseHex(theme.IslandConfig.BackgroundHex, Color.FromRgb(0x09, 0x09, 0x0B));
        var staticAccent = DynamicIslandThemeModel.ParseHex(theme.IslandConfig.AccentHex, Color.FromRgb(0x5E, 0xEA, 0xD4));
        byte alpha = (byte)Math.Clamp((int)(theme.IslandConfig.Opacity * 255), 190, 255);
        ActiveThemeText.Text = $"Active: {theme.ThemeName}";

        Color rawAccent = useAdaptive ? primary : staticAccent;
        // Soften only adaptive album colors; keep explicit .ditheme accent & background colors 100% faithful!
        Color activeAccent = useAdaptive ? BlendColor(rawAccent, Color.FromRgb(0x94, 0xA3, 0xB8), 0.18) : staticAccent;

        // Detect Light / White themes and auto-adapt ALL fonts, icons, cards, and borders for crisp contrast!
        bool hasBgPhoto = !string.IsNullOrWhiteSpace(_telemetryService.Telemetry.BackgroundPhotoPath) ||
                          (!string.IsNullOrWhiteSpace(theme.IslandConfig.BackgroundImage) && !string.IsNullOrWhiteSpace(theme.BasePath));
        double bgLum = (0.299 * baseBg.R + 0.587 * baseBg.G + 0.114 * baseBg.B) / 255.0;
        bool isLightTheme = !hasBgPhoto && bgLum > 0.58;

        Color customText = DynamicIslandThemeModel.ParseHex(theme.IslandConfig.TextHex, isLightTheme ? Color.FromRgb(0x0F, 0x17, 0x2A) : Color.FromRgb(0xF1, 0xF5, 0xF9));
        double txtLum = (0.299 * customText.R + 0.587 * customText.G + 0.114 * customText.B) / 255.0;
        // Ensure text always has strong contrast against the background (prevents white text on white theme!)
        Color primaryText = Math.Abs(txtLum - bgLum) >= 0.35
            ? customText
            : (isLightTheme ? Color.FromRgb(0x0F, 0x17, 0x2A) : Color.FromRgb(0xF1, 0xF5, 0xF9));

        Color mutedText = isLightTheme ? Color.FromRgb(0x47, 0x55, 0x69) : Color.FromRgb(0x94, 0xA3, 0xB8);
        Color iconColor = isLightTheme ? Color.FromRgb(0x1E, 0x29, 0x3B) : Color.FromRgb(0xCB, 0xD5, 0xE1);
        Color cardColor = isLightTheme
            ? Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xCC,
                (byte)Math.Clamp(baseBg.R + 6, 0, 255),
                (byte)Math.Clamp(baseBg.G + 7, 0, 255),
                (byte)Math.Clamp(baseBg.B + 9, 0, 255));
        Color cardBorder = isLightTheme ? Color.FromArgb(0x24, 0x0F, 0x17, 0x2A) : Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF);
        Color subSurface = isLightTheme ? Color.FromArgb(0x14, 0x0F, 0x17, 0x2A) : Color.FromRgb(0x0C, 0x0E, 0x11);
        Color dividerCol = isLightTheme ? Color.FromArgb(0x22, 0x0F, 0x17, 0x2A) : Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF);
        Color surfaceTint = isLightTheme
            ? BlendColor(baseBg, Color.FromRgb(0x0F, 0x17, 0x2A), 0.06)
            : BlendColor(baseBg, Color.FromRgb(0xFF, 0xFF, 0xFF), 0.05);
        Color borderTint = isLightTheme
            ? BlendColor(baseBg, Color.FromRgb(0x0F, 0x17, 0x2A), 0.18)
            : BlendColor(baseBg, activeAccent, 0.24);

        // Compute readable foreground on accent buttons & switches
        double lum = (0.299 * activeAccent.R + 0.587 * activeAccent.G + 0.114 * activeAccent.B) / 255.0;
        Color accentText = lum > 0.58 ? Color.FromRgb(0x0C, 0x0E, 0x11) : Color.FromRgb(0xFF, 0xFF, 0xFF);

        // Update global DynamicResources with frozen brushes for zero WPF render-thread overhead
        var res = Application.Current.Resources;
        var accentBrush = FrozenBrush(activeAccent);
        res["ThemeAccentBrush"] = accentBrush;
        res["ThemeAccentTextBrush"] = FrozenBrush(accentText);
        res["ThemeAccentSoftBrush"] = FrozenBrush(Color.FromArgb(30, activeAccent.R, activeAccent.G, activeAccent.B));
        res["ThemeAccentBorderBrush"] = FrozenBrush(Color.FromArgb(90, activeAccent.R, activeAccent.G, activeAccent.B));
        res["ThemeSurfaceBrush"] = FrozenBrush(surfaceTint);
        res["ThemeBorderBrush"] = FrozenBrush(borderTint);
        res["ThemeCardBrush"] = FrozenBrush(cardColor);
        res["ThemeCardBorderBrush"] = FrozenBrush(cardBorder);
        res["ThemeTextPrimaryBrush"] = FrozenBrush(primaryText);
        res["ThemeTextMutedBrush"] = FrozenBrush(mutedText);
        res["ThemeIconBrush"] = FrozenBrush(iconColor);
        res["ThemeSubSurfaceBrush"] = FrozenBrush(subSurface);
        res["ThemeDividerBrush"] = FrozenBrush(dividerCol);

        IdleCenterBar.Background = FrozenBrush(isLightTheme
            ? Color.FromArgb(0x99, 0x0F, 0x17, 0x2A)
            : Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF));

        if (useAdaptive)
        {
            double intensity = Math.Clamp(theme.AdaptiveColors.Intensity, 0.2, 1.0);
            var tone1 = BlendColor(baseBg, activeAccent, 0.16 * intensity);
            var tone2 = BlendColor(baseBg, secondary, 0.10 * intensity);

            var grad = new LinearGradientBrush(
                Color.FromArgb(alpha, tone1.R, tone1.G, tone1.B),
                Color.FromArgb(alpha, tone2.R, tone2.G, tone2.B),
                new System.Windows.Point(0, 0),
                new System.Windows.Point(1, 1));
            grad.Freeze();
            IslandCapsule.Background = grad;
            IslandCapsule.BorderBrush = FrozenBrush(Color.FromArgb(85, activeAccent.R, activeAccent.G, activeAccent.B));
        }
        else
        {
            IslandCapsule.Background = FrozenBrush(Color.FromArgb(alpha, baseBg.R, baseBg.G, baseBg.B));
            IslandCapsule.BorderBrush = FrozenBrush(Color.FromArgb(110, staticAccent.R, staticAccent.G, staticAccent.B));
        }

        // If the active .ditheme bundles a background image and user hasn't picked a manual override, apply it!
        if (string.IsNullOrWhiteSpace(_telemetryService.Telemetry.BackgroundPhotoPath))
        {
            string? themeBg = !string.IsNullOrWhiteSpace(theme.IslandConfig.BackgroundImage) && !string.IsNullOrWhiteSpace(theme.BasePath)
                ? System.IO.Path.Combine(theme.BasePath, theme.IslandConfig.BackgroundImage)
                : null;
            ApplyBackgroundPhoto(themeBg);
        }

        WaveBar1.Background = accentBrush;
        WaveBar2.Background = accentBrush;
        WaveBar3.Background = accentBrush;
        WaveBar4.Background = accentBrush;
        MediaIdleBar.Background = accentBrush;
        TimerBigText.Foreground = accentBrush;
        SwSubText.Foreground = accentBrush;

        string gridKey = $"{theme.BasePath}|{ThemePackageService.Instance.InstalledThemes.Count}";
        if (gridKey != _lastThemeGridKey)
        {
            _lastThemeGridKey = gridKey;
            RebuildThemesWidgetGrid();
        }
    }

    private void RebuildThemesWidgetGrid()
    {
        ThemesWidgetGrid.Children.Clear();
        var active = ThemePackageService.Instance.ActiveTheme;

        foreach (var item in ThemePackageService.Instance.InstalledThemes)
        {
            var theme = item;
            bool isSelected = string.Equals(theme.BasePath, active.BasePath, StringComparison.OrdinalIgnoreCase);
            var bgCol = DynamicIslandThemeModel.ParseHex(theme.IslandConfig.BackgroundHex, Color.FromRgb(0x12, 0x15, 0x1A));
            var accCol = DynamicIslandThemeModel.ParseHex(theme.IslandConfig.AccentHex, Color.FromRgb(0xF4, 0x3F, 0x5E));

            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x0E, 0x11, 0x16)),
                BorderBrush = isSelected
                    ? new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81))
                    : new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 7, 8, 7),
                Margin = new Thickness(3),
                Cursor = System.Windows.Input.Cursors.Hand
            };

            var stack = new StackPanel();

            // Mini Island Pill Preview inside each Theme Widget
            var miniPill = new Border
            {
                Height = 20,
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(bgCol),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, accCol.R, accCol.G, accCol.B)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 0, 6, 0),
                Margin = new Thickness(0, 0, 0, 6)
            };
            var pillRow = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = new SolidColorBrush(accCol),
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(dot, Dock.Left);
            var bar = new Border
            {
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                Background = new SolidColorBrush(Color.FromArgb(0x99, accCol.R, accCol.G, accCol.B)),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            pillRow.Children.Add(dot);
            pillRow.Children.Add(bar);
            miniPill.Child = pillRow;

            var nameRow = new DockPanel();
            var nameTxt = new TextBlock
            {
                Text = theme.ThemeName,
                Foreground = new SolidColorBrush(isSelected ? Color.FromRgb(0xF1, 0xF5, 0xF9) : Color.FromRgb(0xCB, 0xD5, 0xE1)),
                FontSize = 10,
                FontWeight = isSelected ? FontWeights.Bold : FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (isSelected)
            {
                var activeDot = new System.Windows.Shapes.Ellipse
                {
                    Width = 5.5,
                    Height = 5.5,
                    Fill = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81)),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(4, 0, 0, 0)
                };
                DockPanel.SetDock(activeDot, Dock.Right);
                nameRow.Children.Add(activeDot);
            }
            nameRow.Children.Add(nameTxt);

            stack.Children.Add(miniPill);
            stack.Children.Add(nameRow);
            card.Child = stack;

            card.MouseLeftButtonUp += (_, _) => ThemePackageService.Instance.SetActiveTheme(theme);
            ThemesWidgetGrid.Children.Add(card);
        }
    }

    private void ApplyArtworkStyle(bool posterOnly)
    {
        MiniVinylContainer.Visibility = posterOnly ? Visibility.Collapsed : Visibility.Visible;
        MiniPosterContainer.Visibility = posterOnly ? Visibility.Visible : Visibility.Collapsed;
        DeckVinylContainer.Visibility = posterOnly ? Visibility.Collapsed : Visibility.Visible;
        DeckPosterContainer.Visibility = posterOnly ? Visibility.Visible : Visibility.Collapsed;
        LyricsVinylContainer.Visibility = posterOnly ? Visibility.Collapsed : Visibility.Visible;
        LyricsPosterContainer.Visibility = posterOnly ? Visibility.Visible : Visibility.Collapsed;

        ArtStyleVinylBtn.Style = (Style)FindResource(posterOnly ? "PillButton" : "AccentButton");
        ArtStylePosterBtn.Style = (Style)FindResource(posterOnly ? "AccentButton" : "PillButton");
        ArtStyleDescText.Text = posterOnly
            ? "Clean rounded album cover poster only"
            : "Spinning vinyl disc with photo center";

        UpdateVinylSpinAnimation(!posterOnly && _mediaService.State.IsPlaying && (_currentState == IslandState.MediaCompact || _currentState == IslandState.Expanded));
    }

    private void ApplyPerformanceMode()
    {
        var mode = PerformanceController.Instance.Mode;
        CapsuleShadow.Opacity = PerformanceController.Instance.EnableShadows ? 0.6 : 0.0;

        PerfPotatoBtn.Style = (Style)FindResource(mode == PerformanceMode.Potato ? "AccentButton" : "PillButton");
        PerfMidBtn.Style = (Style)FindResource(mode == PerformanceMode.Mid ? "AccentButton" : "PillButton");
        PerfHighBtn.Style = (Style)FindResource(mode == PerformanceMode.HighEnd ? "AccentButton" : "PillButton");

        PerfModeDescText.Text = mode switch
        {
            PerformanceMode.Potato => "Active: Potato · Ultra-Light (0% GPU effects, 10Hz poll)",
            PerformanceMode.HighEnd => "Active: High-End · 120Hz+ fluid animations & shadows",
            _ => "Active: Balanced · Smooth 60Hz animations & low CPU"
        };
        UpdateVinylSpinAnimation(_mediaService.State.IsPlaying && (_currentState == IslandState.MediaCompact || _currentState == IslandState.Expanded));
    }

    private void ShowDeckTab(int index)
    {
        TabBentoHome.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        TabSoundDeck.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        TabWifiDeck.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        TabTimerDeck.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        TabSettingsDeck.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        TabLyricsDeck.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;
        TabAzkarDeck.Visibility = index == 6 ? Visibility.Visible : Visibility.Collapsed;

        if (index == 1)
        {
            _audioService.StartMicMonitoring();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, RefreshAudioUi);
        }
        else
        {
            _audioService.StopMicMonitoring();
        }

        if (index == 2) _wifiService.ScanNetworks();
    }

    // --- Click Handlers ---

    private void IslandCapsule_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_isMoveMode)
        {
            DragMove();
            return;
        }
        // Keep active approval prompts visible instead of accidentally expanding over them
        if (_currentState == IslandState.Alert && _activeAlert?.IsApprovalRequired == true)
            return;
        if (_currentState != IslandState.Expanded)
        {
            ExpandDeck();
        }
    }

    private void GameModeBtn_Click(object sender, RoutedEventArgs e) => _telemetryService.ToggleGameMode();

    private void EnableLiveFpsBtn_Click(object sender, RoutedEventArgs e)
    {
        _isDialogOpen = true;
        try
        {
            if (SystemTelemetryService.TryEnableEtwFpsForCurrentUser())
            {
                EnableLiveFpsText.Text = "Enabled! Sign out & back in once to activate Live FPS.";
                EnableLiveFpsText.Foreground = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
                EnableLiveFpsBtn.IsEnabled = false;
                EnableLiveFpsBtn.Content = "Enabled";
            }
            else
            {
                EnableLiveFpsText.Text = "Permission cancelled — showing real GPU temp instead.";
            }
        }
        finally { _isDialogOpen = false; }
    }

    private void CyclePerfModeBtn_Click(object sender, RoutedEventArgs e)
    {
        var next = PerformanceController.Instance.Mode switch
        {
            PerformanceMode.Potato => PerformanceMode.Mid,
            PerformanceMode.Mid => PerformanceMode.HighEnd,
            _ => PerformanceMode.Potato
        };
        PerformanceController.Instance.SetMode(next);
    }

    private void MoveModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _isMoveMode = !_isMoveMode;
        MoveModeBtn.BorderBrush = new SolidColorBrush(_isMoveMode ? Color.FromRgb(0xF5, 0x9E, 0x0B) : Color.FromRgb(0x26, 0x2B, 0x33));
    }

    private void OpenSettingsBtn_Click(object sender, RoutedEventArgs e) => ShowDeckTab(4);

    private void SettingsNavBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button clicked || !int.TryParse(clicked.Tag?.ToString(), out int idx)) return;

        var navBtns = new[] { NavPerfBtn, NavThemeBtn, NavPillBtn, NavNotifBtn, NavLangBtn };
        var navDots = new[] { NavPerfDot, NavThemeDot, NavPillDot, NavNotifDot, NavLangDot };
        var sections = new[] { SettingsSecPerf, SettingsSecTheme, SettingsSecPill, SettingsSecNotif, SettingsSecLang };

        var activeBg = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        var activeDot = new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81));
        var activeFg = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));
        var mutedFg = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));

        for (int i = 0; i < navBtns.Length; i++)
        {
            bool active = i == idx;
            navBtns[i].Background = active ? activeBg : Brushes.Transparent;
            navDots[i].Fill = active ? activeDot : Brushes.Transparent;
            sections[i].Visibility = active ? Visibility.Visible : Visibility.Collapsed;

            if (navBtns[i].Content is StackPanel sp && sp.Children.Count > 1 && sp.Children[1] is TextBlock tb)
            {
                tb.Foreground = active ? activeFg : mutedFg;
                tb.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
            }
        }
    }
    private void CollapseBtn_Click(object sender, RoutedEventArgs e) => CollapseDeck();
    private void BackToHomeBtn_Click(object sender, RoutedEventArgs e) => ShowDeckTab(0);
    private void OpenSoundTabBtn_Click(object sender, RoutedEventArgs e) => ShowDeckTab(1);
    private void OpenWifiTabBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_wifiService.HasWifiAdapter) return;
        ShowDeckTab(2);
    }
    private void OpenTimerTabBtn_Click(object sender, RoutedEventArgs e) => ShowDeckTab(3);
    private void OpenLyricsTabBtn_Click(object sender, RoutedEventArgs e) => ShowDeckTab(5);
    private void OpenBluetoothBtn_Click(object sender, RoutedEventArgs e) => _telemetryService.OpenBluetooth();
    private void ScreenshotBtn_Click(object sender, RoutedEventArgs e) => _telemetryService.TakeScreenshot();
    private void TestWhatsAppBtn_Click(object sender, RoutedEventArgs e) => _whatsAppService.TriggerMockWhatsApp();
    private void ToggleMockMediaBtn_Click(object sender, RoutedEventArgs e) => _mediaService.ToggleMockMode();

    private async void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => await _mediaService.TogglePlayPauseAsync();
    private async void NextTrackBtn_Click(object sender, RoutedEventArgs e)
    {
        _lastSkipWasPrevious = false;
        await _mediaService.NextAsync();
    }
    private async void PrevTrackBtn_Click(object sender, RoutedEventArgs e)
    {
        _lastSkipWasPrevious = true;
        await _mediaService.PreviousAsync();
    }
    private bool _isSeekingMedia;
    private double _mediaDurationSec = 180;
    private double _seekDownTarget;
    private DateTime _seekGuardUntil = DateTime.MinValue;

    private void UpdateMediaSeekVisual(double positionSec, double durationSec)
    {
        double dur = Math.Max(1, durationSec);
        double ratio = Math.Clamp(positionSec / dur, 0.0, 1.0);
        double trackW = MediaSeekTrack.ActualWidth > 0 ? MediaSeekTrack.ActualWidth : 240;
        double fillW = trackW * ratio;
        MediaSeekFill.Width = fillW;
        MediaSeekThumbTranslate.X = Math.Clamp(fillW - 5.5, 0, Math.Max(0, trackW - 11));
    }

    private double ComputeSeekSecondsFromMouse(System.Windows.Input.MouseEventArgs e)
    {
        double trackW = MediaSeekTrack.ActualWidth;
        if (trackW <= 0 || _mediaDurationSec <= 0) return _basePosSeconds;
        double ratio = Math.Clamp(e.GetPosition(MediaSeekTrack).X / trackW, 0.0, 1.0);
        return ratio * _mediaDurationSec;
    }

    private async Task SeekToSecondsAsync(double targetSeconds)
    {
        double clamped = Math.Clamp(targetSeconds, 0, Math.Max(1, _mediaDurationSec));

        _seekGuardUntil = DateTime.UtcNow.AddMilliseconds(900);
        _basePosSeconds = clamped;
        _basePosTimestamp = DateTime.UtcNow;
        _lastLyricLineIndex = -1;

        UpdateMediaSeekVisual(clamped, _mediaDurationSec);
        string formatted = FormatTrackTime(clamped);
        MiniElapsedText.Text = formatted;
        DeckElapsedText.Text = formatted;

        await _mediaService.SeekAsync(clamped);
        UpdateActiveLyricLine();
    }

    private async void MediaSeekTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isSeekingMedia = true;
        MediaSeekTrack.CaptureMouse();
        e.Handled = true;

        double target = ComputeSeekSecondsFromMouse(e);
        _seekDownTarget = target;
        await SeekToSecondsAsync(target);
    }

    private void MediaSeekTrack_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isSeekingMedia || e.LeftButton != MouseButtonState.Pressed) return;
        double target = ComputeSeekSecondsFromMouse(e);
        UpdateMediaSeekVisual(target, _mediaDurationSec);
        string formatted = FormatTrackTime(target);
        MiniElapsedText.Text = formatted;
        DeckElapsedText.Text = formatted;
    }

    private async void MediaSeekTrack_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isSeekingMedia) return;
        _isSeekingMedia = false;
        MediaSeekTrack.ReleaseMouseCapture();
        e.Handled = true;

        double target = ComputeSeekSecondsFromMouse(e);
        if (Math.Abs(target - _seekDownTarget) >= 0.5)
            await SeekToSecondsAsync(target);
    }

    private void MediaSeekTrack_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isSeekingMedia = false;
    }

    private void MediaSeekTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateMediaSeekVisual(_basePosSeconds, _mediaDurationSec);
    }

    private void SoundMuteBtn_Click(object sender, RoutedEventArgs e) => _audioService.ToggleMute();

    private void WifiScanBtn_Click(object sender, RoutedEventArgs e) => _wifiService.ScanNetworks();
    private void WifiSettingsBtn_Click(object sender, RoutedEventArgs e) => _wifiService.OpenSettings();

    private void SubtabTimerBtn_Click(object sender, RoutedEventArgs e)
    {
        TimerSubView.Visibility = Visibility.Visible;
        StopwatchSubView.Visibility = Visibility.Collapsed;
        SubtabTimerBtn.Style = (Style)FindResource("AccentButton");
        SubtabSwBtn.Style = (Style)FindResource("PillButton");
    }

    private void SubtabSwBtn_Click(object sender, RoutedEventArgs e)
    {
        TimerSubView.Visibility = Visibility.Collapsed;
        StopwatchSubView.Visibility = Visibility.Visible;
        SubtabSwBtn.Style = (Style)FindResource("AccentButton");
        SubtabTimerBtn.Style = (Style)FindResource("PillButton");
    }

    private void TimerPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        if (tag.StartsWith("+") && tag.EndsWith("s") && int.TryParse(tag[1..^1], out int delta))
            _timerService.TimerAddSeconds(delta);
        else if (tag.EndsWith("s") && int.TryParse(tag[..^1], out int secs))
            _timerService.TimerSetSeconds(secs);
        else if (int.TryParse(tag, out int mins))
            _timerService.TimerSetPreset(mins);
    }

    private void TimerSetCustomBtn_Click(object sender, RoutedEventArgs e)
    {
        string raw = (TimerCustomInput.Text ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(raw)) return;

        int seconds = 0;
        if (raw.EndsWith("s") && int.TryParse(raw[..^1].Trim(), out int sVal))
            seconds = sVal;
        else if (raw.EndsWith("m") && int.TryParse(raw[..^1].Trim(), out int mVal))
            seconds = mVal * 60;
        else if (raw.EndsWith("h") && int.TryParse(raw[..^1].Trim(), out int hVal))
            seconds = hVal * 3600;
        else if (raw.Contains(':'))
        {
            var parts = raw.Split(':');
            if (parts.Length == 2 && int.TryParse(parts[0], out int p0) && int.TryParse(parts[1], out int p1))
                seconds = p0 * 60 + p1;
            else if (parts.Length == 3 && int.TryParse(parts[0], out int h) && int.TryParse(parts[1], out int m) && int.TryParse(parts[2], out int s))
                seconds = h * 3600 + m * 60 + s;
        }
        else if (int.TryParse(raw, out int plainMins))
            seconds = plainMins * 60;

        if (seconds > 0)
            _timerService.TimerSetSeconds(seconds);
    }
    private void TimerStartBtn_Click(object sender, RoutedEventArgs e) => _timerService.TimerPlayPause();
    private void TimerResetBtn_Click(object sender, RoutedEventArgs e) => _timerService.TimerReset();
    private void SwStartBtn_Click(object sender, RoutedEventArgs e) => _timerService.StopwatchStartStop();
    private void SwLapBtn_Click(object sender, RoutedEventArgs e) => _timerService.StopwatchLapOrReset();

    private void AgentApproveBtn_Click(object sender, RoutedEventArgs e)
    {
        NotchSoundService.PlayApprove();
        _agentService.ApproveEdit();
    }
    private void AgentRejectBtn_Click(object sender, RoutedEventArgs e)
    {
        NotchSoundService.PlayReject();
        _agentService.RejectEdit();
    }
    private void AlertApproveBtn_Click(object sender, RoutedEventArgs e)
    {
        NotchSoundService.PlayApprove();
        _activeAlert?.OnApprove?.Invoke();
        DismissAlert();
    }
    private void AlertRejectBtn_Click(object sender, RoutedEventArgs e)
    {
        NotchSoundService.PlayReject();
        _activeAlert?.OnReject?.Invoke();
        DismissAlert();
    }
    private void AlertDismissBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeAlert?.IsApprovalRequired == true)
        {
            NotchSoundService.PlayReject();
            _activeAlert.OnReject?.Invoke();
        }
        DismissAlert();
    }

    private void CycleThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        var themes = ThemePackageService.Instance.InstalledThemes;
        if (themes.Count == 0) return;
        int idx = themes.FindIndex(t => t.BasePath == ThemePackageService.Instance.ActiveTheme.BasePath);
        ThemePackageService.Instance.SetActiveTheme(themes[(idx + 1) % themes.Count]);
    }

    private void ImportThemeBtn_Click(object sender, RoutedEventArgs e)
    {
        _isDialogOpen = true;
        try { ThemePackageService.Instance.PickAndImportTheme(); }
        finally { _isDialogOpen = false; }
    }
    private void ArtStyleVinylBtn_Click(object sender, RoutedEventArgs e) => _telemetryService.SetPosterOnlyArt(false);
    private void ArtStylePosterBtn_Click(object sender, RoutedEventArgs e) => _telemetryService.SetPosterOnlyArt(true);
    private void ShapeIslandBtn_Click(object sender, RoutedEventArgs e) => _telemetryService.SetMacNotchMode(false);
    private void ShapeNotchBtn_Click(object sender, RoutedEventArgs e) => _telemetryService.SetMacNotchMode(true);

    private void PickBgPhotoBtn_Click(object sender, RoutedEventArgs e)
    {
        _isDialogOpen = true;
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Choose Background Photo for Dynamic Notch",
                Filter = "Image Files (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                _telemetryService.SetBackgroundPhoto(dlg.FileName);
            }
        }
        finally { _isDialogOpen = false; }
    }

    private void ClearBgPhotoBtn_Click(object sender, RoutedEventArgs e) => _telemetryService.SetBackgroundPhoto(string.Empty);

    private bool? _lastAppliedNotchMode;
    private string? _lastAppliedBgPhoto;

    private void ApplyNotchShapeMode(bool useNotch)
    {
        if (_lastAppliedNotchMode == useNotch) return;
        _lastAppliedNotchMode = useNotch;

        CapsuleHostGrid.Margin = new Thickness(0, useNotch ? 0 : IslandConstants.TopOffset, 0, 0);
        IslandCapsule.BorderThickness = useNotch ? new Thickness(1, 0, 1, 1) : new Thickness(1);

        double radius = _currentState == IslandState.Expanded
            ? 24
            : (IslandCapsule.Height > 0 ? IslandCapsule.Height / 2.0 : 17);
        IslandCapsule.CornerRadius = useNotch
            ? new CornerRadius(0, 0, radius, radius)
            : new CornerRadius(radius);

        ShapeIslandBtn.Style = (Style)FindResource(useNotch ? "PillButton" : "AccentButton");
        ShapeNotchBtn.Style = (Style)FindResource(useNotch ? "AccentButton" : "PillButton");
        NotchStyleDescText.Text = useNotch
            ? "MacBook Notch · Flush to top screen edge"
            : "Dynamic Island · Floating pill below top edge";

        if (useNotch && !_isMoveMode)
            Top = 0;
    }

    private void ApplyBackgroundPhoto(string? path)
    {
        string normalized = path ?? string.Empty;
        if (string.Equals(_lastAppliedBgPhoto, normalized, StringComparison.OrdinalIgnoreCase)) return;
        _lastAppliedBgPhoto = normalized;

        if (!string.IsNullOrWhiteSpace(normalized) && System.IO.File.Exists(normalized))
        {
            try
            {
                byte[] imgBytes = System.IO.File.ReadAllBytes(normalized);
                System.Windows.Media.Imaging.BitmapImage? bmp = null;

                try
                {
                    var b = new System.Windows.Media.Imaging.BitmapImage();
                    b.BeginInit();
                    b.StreamSource = new System.IO.MemoryStream(imgBytes);
                    b.DecodePixelWidth = 680;
                    b.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    b.EndInit();
                    b.Freeze();
                    bmp = b;
                }
                catch
                {
                    // Fallback via GDI+ Bitmap -> PNG stream (handles tricky JPEG/BMP/EXIF encodings)
                    using var rawMs = new System.IO.MemoryStream(imgBytes);
                    using var gdi = new System.Drawing.Bitmap(rawMs);
                    using var pngMs = new System.IO.MemoryStream();
                    gdi.Save(pngMs, System.Drawing.Imaging.ImageFormat.Png);
                    pngMs.Position = 0;
                    var b = new System.Windows.Media.Imaging.BitmapImage();
                    b.BeginInit();
                    b.StreamSource = pngMs;
                    b.DecodePixelWidth = 680;
                    b.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    b.EndInit();
                    b.Freeze();
                    bmp = b;
                }

                if (bmp != null)
                {
                    var brush = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
                    brush.Freeze();
                    CapsulePhotoLayer.Background = brush;
                    CapsulePhotoLayer.Visibility = Visibility.Visible;
                    BgPhotoStatusText.Text = System.IO.Path.GetFileName(normalized);
                    ClearBgPhotoBtn.Visibility = Visibility.Visible;
                    return;
                }
            }
            catch { }
        }

        CapsulePhotoLayer.Background = null;
        CapsulePhotoLayer.Visibility = Visibility.Collapsed;
        BgPhotoStatusText.Text = "None · Using theme gradient";
        ClearBgPhotoBtn.Visibility = Visibility.Collapsed;
        ApplyActiveTheme();
    }
    private void PerfModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && Enum.TryParse<PerformanceMode>(btn.Tag?.ToString(), out var mode))
            PerformanceController.Instance.SetMode(mode);
    }
    private void ToggleWhatsAppBannerBtn_Click(object sender, RoutedEventArgs e) => _whatsAppService.ToggleSystemBanner();
    private void ToggleMiniLyricsBtn_Click(object sender, RoutedEventArgs e) => _telemetryService.ToggleMiniPillLyrics();
    private void ToggleAutoStartBtn_Click(object sender, RoutedEventArgs e) => _telemetryService.ToggleAutoStart();
    private void RefreshAntigravityHookUi()
    {
        bool linked = AntigravityHookInstaller.IsLinked;
        AntigravityHookSwitch.IsChecked = linked;
        AntigravityHookStatusText.Text = linked
            ? "Connected · Live status & Approve/Reject in Notch"
            : "Disabled · Turn on to link with Antigravity";

        bool turbo = AntigravityHookInstaller.IsTurboAutoApprove;
        AntigravityTurboSwitch.IsChecked = turbo;
        AntigravityTurboStatusText.Text = turbo
            ? "Active · Auto-approves commands without asking"
            : "Skip Approve/Reject prompts when Turbo is on";
    }
    private void ToggleAntigravityHookBtn_Click(object sender, RoutedEventArgs e)
    {
        AntigravityHookInstaller.SetLinked(AntigravityHookSwitch.IsChecked == true);
        RefreshAntigravityHookUi();
    }
    private void ToggleAntigravityTurboBtn_Click(object sender, RoutedEventArgs e)
    {
        AntigravityHookInstaller.SetTurboAutoApprove(AntigravityTurboSwitch.IsChecked == true);
        RefreshAntigravityHookUi();
    }

    private void RefreshSoundPackUi()
    {
        string active = NotchSoundService.ActivePack.ToString();
        var accentStyle = (Style)FindResource("AccentButton");
        var pillStyle = (Style)FindResource("PillButton");
        foreach (var child in SoundPackPanel.Children)
        {
            if (child is Button btn && btn.Tag is string tag)
                btn.Style = string.Equals(tag, active, StringComparison.OrdinalIgnoreCase) ? accentStyle : pillStyle;
        }
    }

    private void SoundPackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && Enum.TryParse<ApprovalSoundPack>(tag, true, out var pack))
        {
            _telemetryService.SetApprovalSoundPack(pack);
            RefreshSoundPackUi();
            NotchSoundService.Play(pack, "approve");
        }
    }

    private void PreviewApproveSoundBtn_Click(object sender, RoutedEventArgs e) => NotchSoundService.PlayApprove();
    private void PreviewRejectSoundBtn_Click(object sender, RoutedEventArgs e) => NotchSoundService.PlayReject();

    private void RefreshUpdateUi()
    {
        UpdateStatusText.Text = _updateService.StatusMessage;
        bool hasUpdate = _updateService.LatestResult?.UpdateAvailable == true;
        SettingsUpdateDot.Visibility = hasUpdate ? Visibility.Visible : Visibility.Collapsed;
        UpdateActionBtn.IsEnabled = !_updateService.IsBusy;
        UpdateActionBtn.Content = _updateService.IsBusy
            ? "Working…"
            : (hasUpdate ? $"Install v{_updateService.LatestResult!.LatestVersion}" : "Check");
        UpdateActionBtn.Style = (Style)FindResource(hasUpdate ? "AccentButton" : "PillButton");
        UpdateStatusText.Foreground = new SolidColorBrush(hasUpdate
            ? Color.FromRgb(0x10, 0xB9, 0x81)
            : Color.FromRgb(0x94, 0xA3, 0xB8));
    }

    private string _lastNotifiedUpdateVersion = string.Empty;
    private UpdateCheckResult? _deferredUpdateNotice;

    private void OnUpdateAvailable(UpdateCheckResult info)
    {
        RefreshUpdateUi();
        if (string.Equals(info.LatestVersion, _lastNotifiedUpdateVersion, StringComparison.OrdinalIgnoreCase))
            return;

        // If user is currently in Game Mode, defer the update popup until they exit Game Mode or open the notch
        if (_telemetryService.IsGameModeActive)
        {
            _deferredUpdateNotice = info;
            return;
        }

        _deferredUpdateNotice = null;
        _lastNotifiedUpdateVersion = info.LatestVersion;

        string summary = "Click Accept to download & install automatically.";
        if (!string.IsNullOrWhiteSpace(info.ReleaseNotes))
        {
            var firstLine = info.ReleaseNotes
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim().TrimStart('#', '-', '*', ' ');
            if (!string.IsNullOrWhiteSpace(firstLine))
            {
                summary = firstLine.Length > 74 ? firstLine[..73].TrimEnd() + "…" : firstLine;
            }
        }

        OnNotificationReceived(new IslandNotificationEvent
        {
            Id = $"update_{info.LatestVersion}",
            Source = "UPDATE",
            Title = $"Dynamic Notch v{info.LatestVersion} Available",
            Message = summary,
            Type = IslandEventType.AgentApproval,
            IconName = "IconDownload",
            IsApprovalRequired = true,
            OnApprove = () => _ = StartUpdateInstallAsync(),
            OnReject = () => { }
        });
    }

    private async Task StartUpdateInstallAsync()
    {
        bool launched = await _updateService.DownloadAndInstallAsync();
        if (launched)
        {
            Dispatcher.Invoke(() => Application.Current.Shutdown());
        }
    }

    private async void UpdateActionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_updateService.LatestResult?.UpdateAvailable == true)
        {
            await StartUpdateInstallAsync();
        }
        else
        {
            await _updateService.CheckForUpdatesAsync(notifyIfAvailable: false);
        }
    }
    private async void RetryLyricsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_mediaService.IsMediaActive) return;
        RetryLyricsBtn.Content = "Searching…";
        await _lyricsService.LoadLyricsForTrackAsync(_mediaService.State.Title, _mediaService.State.Artist, _mediaService.State.Album);
        RetryLyricsBtn.Content = "Search again";
    }
    private void LanguageToggleBtn_Click(object sender, RoutedEventArgs e) => _telemetryService.ToggleLanguage();
    private void ExitAppBtn_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    // --- Azkar & Quran Deck + Settings ---

    private void OpenAzkarTabBtn_Click(object sender, RoutedEventArgs e)
    {
        RefreshAzkarUi();
        ShowDeckTab(6);
    }

    private async void NextAyahBtn_Click(object sender, RoutedEventArgs e)
    {
        NextAyahBtn.IsEnabled = false;
        NextAyahBtnLabel.Text = "...";
        await _islamicService.FetchRandomAyahAsync();
        NextAyahBtnLabel.Text = _telemetryService.IsArabic ? "آية جديدة" : "New Ayah";
        NextAyahBtn.IsEnabled = true;
    }

    private void ZekrCategoryBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string cat)
            LoadAzkarCategory(cat);
    }

    private void LoadAzkarCategory(string category)
    {
        _activeZekrCategory = category;
        _filteredAzkar = _islamicService.GetAzkar(category);
        if (_filteredAzkar.Count == 0)
            _filteredAzkar = _islamicService.GetAzkar("All");

        _activeZekrIndex = 0;
        _currentZekrCount = 0;

        var accent = (Style)FindResource("AccentButton");
        var pill = (Style)FindResource("PillButton");
        ZekrCatAllBtn.Style = category == "All" ? accent : pill;
        ZekrCatMorningBtn.Style = category == "الصباح" ? accent : pill;
        ZekrCatEveningBtn.Style = category == "المساء" ? accent : pill;
        ZekrCatTasbeehBtn.Style = category == "تسابيح" ? accent : pill;

        RefreshAzkarUi();
    }

    private void PrevZekrBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_filteredAzkar.Count == 0) return;
        _activeZekrIndex = (_activeZekrIndex - 1 + _filteredAzkar.Count) % _filteredAzkar.Count;
        _currentZekrCount = 0;
        RefreshAzkarUi();
    }

    private void NextZekrBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_filteredAzkar.Count == 0) return;
        _activeZekrIndex = (_activeZekrIndex + 1) % _filteredAzkar.Count;
        _currentZekrCount = 0;
        RefreshAzkarUi();
    }

    private void ZekrCountBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_filteredAzkar.Count == 0) return;
        var item = _filteredAzkar[_activeZekrIndex];
        _currentZekrCount++;
        _islamicService.IncrementTasbeeh();

        if (_currentZekrCount >= item.Count)
        {
            _activeZekrIndex = (_activeZekrIndex + 1) % _filteredAzkar.Count;
            _currentZekrCount = 0;
        }
        RefreshAzkarUi();
    }

    private void RefreshAzkarUi()
    {
        var ayah = _islamicService.CurrentAyah;
        QuranSurahLabel.Text = $"{ayah.SurahArabic} · آية {ayah.NumberInSurah}";
        QuranAyahText.Text = ayah.ArabicText;

        bool ar = _telemetryService.IsArabic;
        TasbeehTotalText.Text = ar
            ? $"{_islamicService.Settings.TasbeehTotal} تسبيحة"
            : $"{_islamicService.Settings.TasbeehTotal} Tasbeeh";

        if (_filteredAzkar.Count > 0)
        {
            var z = _filteredAzkar[_activeZekrIndex];
            ZekrTextBlock.Text = z.Text;
            ZekrDescText.Text = string.IsNullOrWhiteSpace(z.Description) ? z.Category : $"{z.Description} ({z.Category})";
            ZekrIndexText.Text = $"{_activeZekrIndex + 1} / {_filteredAzkar.Count}";
            ZekrCountBtn.Content = $"{_currentZekrCount} / {z.Count}";
        }

        RefreshPrayerTimesUi(ar);
    }

    private void RefreshPrayerTimesUi(bool ar)
    {
        PrayerFajrName.Text = ar ? "الفجر" : "Fajr";
        PrayerDhuhrName.Text = ar ? "الظهر" : "Dhuhr";
        PrayerAsrName.Text = ar ? "العصر" : "Asr";
        PrayerMaghribName.Text = ar ? "المغرب" : "Maghrib";
        PrayerIshaName.Text = ar ? "العشاء" : "Isha";

        var pt = _islamicService.CurrentPrayerTimes;
        if (pt == null) return;

        PrayerFajrTime.Text = IslamicContentService.Format12Hour(pt.Fajr, ar);
        PrayerDhuhrTime.Text = IslamicContentService.Format12Hour(pt.Dhuhr, ar);
        PrayerAsrTime.Text = IslamicContentService.Format12Hour(pt.Asr, ar);
        PrayerMaghribTime.Text = IslamicContentService.Format12Hour(pt.Maghrib, ar);
        PrayerIshaTime.Text = IslamicContentService.Format12Hour(pt.Isha, ar);

        string next = _islamicService.GetNextPrayerKey();
        var activeBg = new SolidColorBrush(Color.FromArgb(31, 0x10, 0xB9, 0x81));
        var activeBorder = new SolidColorBrush(Color.FromArgb(110, 0x10, 0xB9, 0x81));
        var normalBg = (System.Windows.Media.Brush)FindResource("ThemeCardBrush");
        var normalBorder = (System.Windows.Media.Brush)FindResource("ThemeCardBorderBrush");
        var primaryBrush = (System.Windows.Media.Brush)FindResource("ThemeTextPrimaryBrush");

        void StyleCell(Border b, TextBlock t, bool isNext)
        {
            b.Background = isNext ? activeBg : normalBg;
            b.BorderBrush = isNext ? activeBorder : normalBorder;
            t.Foreground = isNext ? new SolidColorBrush(Color.FromRgb(0x10, 0xB9, 0x81)) : primaryBrush;
        }

        StyleCell(PrayerFajrBorder, PrayerFajrTime, next == "Fajr");
        StyleCell(PrayerDhuhrBorder, PrayerDhuhrTime, next == "Dhuhr");
        StyleCell(PrayerAsrBorder, PrayerAsrTime, next == "Asr");
        StyleCell(PrayerMaghribBorder, PrayerMaghribTime, next == "Maghrib");
        StyleCell(PrayerIshaBorder, PrayerIshaTime, next == "Isha");
    }

    private void ToggleAzkarReminderBtn_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = AzkarReminderSwitch.IsChecked == true;
        _islamicService.SetAutoPillEnabled(enabled);
    }

    private void AzkarIntervalBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int mins))
            _islamicService.SetIntervalMinutes(mins);
    }

    private async void AzkarTestNowBtn_Click(object sender, RoutedEventArgs e)
    {
        await _islamicService.TriggerReminderNowAsync();
    }

    private void AdhanTestNowBtn_Click(object sender, RoutedEventArgs e)
    {
        _islamicService.TriggerAdhanAlert("Asr", DateTime.Now.ToString("HH:mm"));
    }

    private void FajrTestNowBtn_Click(object sender, RoutedEventArgs e)
    {
        _islamicService.TriggerAdhanAlert("Fajr", DateTime.Now.ToString("HH:mm"));
    }

    private static bool ContainsArabic(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (char c in text)
        {
            if (c >= '\u0600' && c <= '\u06FF') return true;
        }
        return false;
    }

    private void ToggleIslamicModeBtn_Click(object sender, RoutedEventArgs e)
    {
        bool enabled = IslamicModeSwitch.IsChecked == true;
        _islamicService.SetIslamicModeEnabled(enabled);
        if (!enabled && TabAzkarDeck.Visibility == Visibility.Visible)
            ShowDeckTab(0);
    }

    private void RefreshAzkarSettingsUi()
    {
        var s = _islamicService.Settings;
        IslamicModeSwitch.IsChecked = s.IslamicModeEnabled;
        IslamicSubSettingsPanel.Visibility = s.IslamicModeEnabled ? Visibility.Visible : Visibility.Collapsed;
        StripAzkarBtn.Visibility = s.IslamicModeEnabled ? Visibility.Visible : Visibility.Collapsed;
        QuickActionsGrid.Columns = s.IslamicModeEnabled ? 7 : 6;

        bool ar = _telemetryService.IsArabic;
        IslamicModeTitleText.Text = ar ? "الوضع الإسلامي (Islamic Mode)" : "Islamic Mode";
        IslamicModeStatusText.Text = s.IslamicModeEnabled
            ? (ar ? "مُفعّل · الأذكار، القرآن، مواقيت الصلاة والأذان" : "Enabled · Azkar, Quran, Prayer Times & Adhan")
            : (ar ? "مُعطّل" : "Disabled");
        IslamicModeStatusText.Foreground = new SolidColorBrush(s.IslamicModeEnabled
            ? Color.FromRgb(0x10, 0xB9, 0x81)
            : Color.FromRgb(0x94, 0xA3, 0xB8));

        AzkarReminderSwitch.IsChecked = s.AutoPillEnabled;
        AzkarReminderStatusText.Text = s.AutoPillEnabled
            ? (ar ? $"كل {s.IntervalMinutes} دقيقة في النوتش" : $"Every {s.IntervalMinutes}m in Notch · Silenced in Game Mode")
            : (ar ? "متوقف" : "Paused");
        AzkarReminderStatusText.Foreground = new SolidColorBrush(s.AutoPillEnabled
            ? Color.FromRgb(0x10, 0xB9, 0x81)
            : Color.FromRgb(0x94, 0xA3, 0xB8));

        var accent = (Style)FindResource("AccentButton");
        var pill = (Style)FindResource("PillButton");
        AzkarInt5Btn.Style = s.IntervalMinutes == 5 ? accent : pill;
        AzkarInt15Btn.Style = s.IntervalMinutes == 15 ? accent : pill;
        AzkarInt30Btn.Style = s.IntervalMinutes == 30 ? accent : pill;
        AzkarInt60Btn.Style = s.IntervalMinutes == 60 ? accent : pill;
    }
}
