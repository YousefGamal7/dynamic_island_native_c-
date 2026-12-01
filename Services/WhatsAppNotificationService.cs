using Microsoft.Win32;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;
using DynamicIslandNative.Models;

namespace DynamicIslandNative.Services;

/// <summary>
/// WhatsApp Notification interceptor via WinRT UserNotificationListener.
/// Uses both NotificationChanged event AND a lightweight 1.5s GetNotificationsAsync poll
/// (required for unpackaged Win32/WPF executables on Windows 11 where push events are gated to MSIX).
/// </summary>
public sealed class WhatsAppNotificationService : IDisposable
{
    private UserNotificationListener? _listener;
    private System.Threading.Timer? _pollTimer;
    private readonly HashSet<uint> _seenIds = [];
    private readonly object _lock = new();
    private bool _isSystemBannerHidden = true;

    public bool IsSystemBannerHidden => _isSystemBannerHidden;
    public event Action<IslandNotificationEvent>? NotificationReceived;
    public event Action? StateChanged;

    public async Task StartAsync()
    {
        try
        {
            _isSystemBannerHidden = !IsWhatsAppSystemBannerVisible();
            if (!_isSystemBannerHidden)
            {
                SetWhatsAppSystemBannerVisible(false);
            }

            _listener = UserNotificationListener.Current;
            if (_listener != null)
            {
                var access = await _listener.RequestAccessAsync();
                if (access == UserNotificationListenerAccessStatus.Allowed)
                {
                    // Seed existing notifications so we don't replay old ones on launch
                    await PollNotificationsAsync(isInitialSeed: true);

                    try { _listener.NotificationChanged += OnNotificationChanged; } catch { }

                    // Unpackaged Win32/WPF apps require periodic GetNotificationsAsync polling
                    _pollTimer = new System.Threading.Timer(_ => _ = PollNotificationsAsync(isInitialSeed: false), null, 1500, 1500);
                }
            }
        }
        catch { }
    }

    private void OnNotificationChanged(UserNotificationListener sender, UserNotificationChangedEventArgs args)
    {
        if (args.ChangeKind == UserNotificationChangedKind.Added)
        {
            _ = PollNotificationsAsync(isInitialSeed: false);
        }
    }

    private async Task PollNotificationsAsync(bool isInitialSeed)
    {
        if (_listener == null) return;
        try
        {
            var notifications = await _listener.GetNotificationsAsync(NotificationKinds.Toast);
            foreach (var notification in notifications)
            {
                bool isNew;
                lock (_lock)
                {
                    isNew = _seenIds.Add(notification.Id);
                }
                if (!isNew || isInitialSeed) continue;

                ProcessNotification(notification);
            }
        }
        catch { }
    }

    private void ProcessNotification(UserNotification notification)
    {
        try
        {
            var appName = notification.AppInfo?.DisplayInfo?.DisplayName ?? string.Empty;
            var appId = notification.AppInfo?.Id ?? string.Empty;

            var binding = notification.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
            if (binding == null) return;

            var texts = binding.GetTextElements()
                .Select(t => t.Text?.Trim() ?? string.Empty)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();

            if (texts.Count == 0) return;

            bool isWhatsApp =
                appName.Contains("whatsapp", StringComparison.OrdinalIgnoreCase) ||
                appId.Contains("whatsapp", StringComparison.OrdinalIgnoreCase) ||
                texts[0].Contains("whatsapp", StringComparison.OrdinalIgnoreCase);

            if (!isWhatsApp) return;

            string title = texts[0];
            string message = texts.Count > 1 ? string.Join(" · ", texts.Skip(1)) : "New WhatsApp message";

            NotificationReceived?.Invoke(new IslandNotificationEvent
            {
                Id = notification.Id.ToString(),
                Title = title,
                Message = message,
                Type = IslandEventType.WhatsApp,
                Source = "WhatsApp",
                IconName = "whatsapp"
            });
        }
        catch { }
    }

    public void TriggerMockWhatsApp(string sender = "Sarah Jenkins", string message = "The native WPF Dynamic Island uses ~10 MB RAM! 🚀")
    {
        NotificationReceived?.Invoke(new IslandNotificationEvent
        {
            Id = $"mock_wa_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            Title = sender,
            Message = message,
            Type = IslandEventType.WhatsApp,
            Source = "WhatsApp",
            IconName = "whatsapp"
        });
    }

    public void ToggleSystemBanner()
    {
        SetWhatsAppSystemBannerVisible(_isSystemBannerHidden);
    }

    public void SetWhatsAppSystemBannerVisible(bool visible)
    {
        try
        {
            using var baseKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings", writable: true);
            if (baseKey != null)
            {
                foreach (var name in baseKey.GetSubKeyNames())
                {
                    if (name.Contains("whatsapp", StringComparison.OrdinalIgnoreCase))
                    {
                        using var appKey = baseKey.OpenSubKey(name, writable: true);
                        appKey?.SetValue("Enabled", 1, RegistryValueKind.DWord);
                        appKey?.SetValue("ShowBanner", visible ? 1 : 0, RegistryValueKind.DWord);
                    }
                }
            }
            _isSystemBannerHidden = !visible;
            StateChanged?.Invoke();
        }
        catch { }
    }

    private static bool IsWhatsAppSystemBannerVisible()
    {
        try
        {
            using var baseKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings");
            if (baseKey != null)
            {
                foreach (var name in baseKey.GetSubKeyNames())
                {
                    if (name.Contains("whatsapp", StringComparison.OrdinalIgnoreCase))
                    {
                        using var appKey = baseKey.OpenSubKey(name);
                        if (appKey?.GetValue("ShowBanner") is int val)
                            return val != 0;
                    }
                }
            }
        }
        catch { }
        return true;
    }

    public void Dispose()
    {
        _pollTimer?.Dispose();
        if (_listener != null)
        {
            try { _listener.NotificationChanged -= OnNotificationChanged; } catch { }
        }
    }
}
