using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Forms;
using DynamicIslandNative.Services;
using DynamicIslandNative.UI;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace DynamicIslandNative;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private NotifyIcon? _trayIcon;
    private MainWindow? _mainWindow;

    private SmtcMediaService? _mediaService;
    private SystemAudioService? _audioService;
    private SystemWifiService? _wifiService;
    private SystemTelemetryService? _telemetryService;
    private TimerStopwatchService? _timerService;
    private AgentService? _agentService;
    private IpcNotificationServer? _ipcServer;
    private WhatsAppNotificationService? _whatsAppService;
    private LyricsService? _lyricsService;
    private AutoUpdateService? _updateService;
    private IslamicContentService? _islamicService;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Silent GUI-mode helper for one-time Live FPS permission (zero terminal window!)
        if (e.Args.Any(a => string.Equals(a, "--enable-fps", StringComparison.OrdinalIgnoreCase)))
        {
            int code = SystemTelemetryService.AddCurrentUserToPerfLogUsersNative();
            Shutdown(code);
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) LogCrash(ex);
        };

        try
        {
            _singleInstanceMutex = new Mutex(true, "DynamicIslandNative_SingleInstance_Mutex", out bool isNew);
            if (!isNew)
            {
                Shutdown();
                return;
            }

            ThemePackageService.Instance.Init();
            PerformanceController.Instance.Init();
            AntigravityHookInstaller.EnsureInstalledIfAntigravityPresent();

            _mediaService = new SmtcMediaService();
            _audioService = new SystemAudioService();
            _wifiService = new SystemWifiService();
            _telemetryService = new SystemTelemetryService();
            _timerService = new TimerStopwatchService();
            _agentService = new AgentService();
            _ipcServer = new IpcNotificationServer(_agentService);
            _whatsAppService = new WhatsAppNotificationService();
            _lyricsService = new LyricsService();
            _updateService = new AutoUpdateService();
            _islamicService = new IslamicContentService();

            _whatsAppService.NotificationReceived += evt => _ipcServer.Dispatch(evt);
            _islamicService.ReminderTriggered += evt => _ipcServer.Dispatch(evt);
            _ipcServer.Start();

            _mainWindow = new MainWindow(
                _mediaService,
                _audioService,
                _wifiService,
                _telemetryService,
                _timerService,
                _agentService,
                _ipcServer,
                _whatsAppService,
                _lyricsService,
                _updateService,
                _islamicService);

            _mainWindow.Show();
            SetupTrayIcon();

            await _mediaService.StartAsync();
            await _whatsAppService.StartAsync();
            _ = _islamicService.InitializeAsync();

            // Silent background update check 5s after startup, then every 3 hours
            _ = Task.Run(async () =>
            {
                await Task.Delay(5000);
                while (true)
                {
                    await _updateService.CheckForUpdatesAsync(notifyIfAvailable: true);
                    await Task.Delay(TimeSpan.FromHours(3));
                }
            });
        }
        catch (Exception ex)
        {
            LogCrash(ex);
            MessageBox.Show($"Dynamic Island startup error:\n{ex.Message}", "Dynamic Island", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    private static void LogCrash(Exception ex)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "dynamic_island_native_crash.log");
            File.AppendAllText(path, $"[{DateTime.Now:O}] {ex}\n\n");
        }
        catch { }
    }

    private void SetupTrayIcon()
    {
        Icon appIcon = SystemIcons.Application;
        try
        {
            if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
                appIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath) ?? SystemIcons.Application;
        }
        catch { }

        _trayIcon = new NotifyIcon
        {
            Icon = appIcon,
            Text = "Dynamic Notch (Native WPF)",
            Visible = true
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add("Expand / Collapse", null, (_, _) => Dispatcher.Invoke(() => _mainWindow?.ToggleExpandOrCollapse()));
        menu.Items.Add("Reset to Top Center", null, (_, _) => Dispatcher.Invoke(() => _mainWindow?.ResetToTopCenter()));
        var autoStartItem = new ToolStripMenuItem("Start with Windows")
        {
            CheckOnClick = true,
            Checked = _telemetryService?.IsAutoStartEnabled == true
        };
        autoStartItem.Click += (_, _) => _telemetryService?.SetAutoStart(autoStartItem.Checked);
        menu.Opening += (_, _) => autoStartItem.Checked = _telemetryService?.IsAutoStartEnabled == true;
        menu.Items.Add(autoStartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Test Antigravity Alert", null, (_, _) => _ipcServer?.TriggerMockEvent());
        menu.Items.Add("Test WhatsApp Alert", null, (_, _) => _whatsAppService?.TriggerMockWhatsApp());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit Dynamic Island", null, (_, _) => Shutdown());

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() => _mainWindow?.ToggleExpandOrCollapse());
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        _mainWindow?.Close();
        _mediaService?.Dispose();
        _audioService?.Dispose();
        _wifiService?.Dispose();
        _telemetryService?.Dispose();
        _timerService?.Dispose();
        _ipcServer?.Dispose();
        _whatsAppService?.Dispose();
        _islamicService?.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
