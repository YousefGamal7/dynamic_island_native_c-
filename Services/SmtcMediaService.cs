using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using Windows.Media.Control;
using Windows.Storage.Streams;
using DynamicIslandNative.Models;
using DynamicIslandNative.Native;

namespace DynamicIslandNative.Services;

/// <summary>
/// Event-driven Windows System Media Transport Controls (SMTC) service.
/// Zero polling when idle — reacts immediately to CurrentSessionChanged,
/// MediaPropertiesChanged, and PlaybackInfoChanged.
/// </summary>
public sealed class SmtcMediaService : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;
    private System.Threading.Timer? _fallbackTimer;
    private MediaState _state = MediaState.Idle;
    private bool _mockMode;
    private bool _isWindowTitleFallback;
    private int _mockIndex;
    private string _lastTrackKey = string.Empty;

    private static readonly MediaState[] MockPlaylist =
    [
        new() { Title = "Starboy (feat. Daft Punk)", Artist = "The Weeknd", Album = "Starboy", IsPlaying = true, HasActiveSession = true, SourceApp = "Spotify", PosterColor = Color.FromRgb(0xEF, 0x44, 0x44) },
        new() { Title = "Midnight City", Artist = "M83", Album = "Hurry Up, We're Dreaming", IsPlaying = true, HasActiveSession = true, SourceApp = "Anghami", PosterColor = Color.FromRgb(0x3B, 0x82, 0xF6) },
        new() { Title = "Get Lucky", Artist = "Daft Punk ft. Pharrell", Album = "Random Access Memories", IsPlaying = true, HasActiveSession = true, SourceApp = "YouTube Music", PosterColor = Color.FromRgb(0xF5, 0x9E, 0x0B) }
    ];

    public MediaState State => _state;
    public bool IsMockMode => _mockMode;
    public bool IsMediaActive => _state.IsMediaActive;

    public event Action<MediaState>? StateChanged;

    public async Task StartAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_manager != null)
            {
                _manager.CurrentSessionChanged += OnSessionsUpdated;
                _manager.SessionsChanged += OnSessionsUpdated;
                AttachSession(PickBestSession());
                await RefreshFromSessionAsync();

                // Lightweight 2s safety check so Electron/UWP players like Anghami are never missed
                _fallbackTimer = new System.Threading.Timer(_ =>
                {
                    if (_mockMode || _manager == null) return;
                    var best = PickBestSession();
                    if (best != _currentSession) AttachSession(best);
                    _ = RefreshFromSessionAsync();
                }, null, 2000, 2000);
            }
        }
        catch { }
    }

    private void OnSessionsUpdated(GlobalSystemMediaTransportControlsSessionManager sender, object args)
    {
        AttachSession(PickBestSession());
        _ = RefreshFromSessionAsync();
    }

    /// <summary>
    /// Scans ALL active Windows SMTC sessions and prioritizes whichever session is actively Playing
    /// (prevents a paused browser tab from hiding Anghami or Spotify).
    /// </summary>
    private GlobalSystemMediaTransportControlsSession? PickBestSession()
    {
        if (_manager == null) return null;
        try
        {
            var sessions = _manager.GetSessions();
            GlobalSystemMediaTransportControlsSession? playingSession = null;
            GlobalSystemMediaTransportControlsSession? fallbackSession = null;

            foreach (var s in sessions)
            {
                try
                {
                    var pb = s.GetPlaybackInfo();
                    if (pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    {
                        playingSession = s;
                        // Prefer dedicated music apps (Anghami/Spotify) if multiple are playing
                        var appId = s.SourceAppUserModelId ?? string.Empty;
                        if (appId.Contains("anghami", StringComparison.OrdinalIgnoreCase) ||
                            appId.Contains("spotify", StringComparison.OrdinalIgnoreCase))
                        {
                            return s;
                        }
                    }
                    fallbackSession ??= s;
                }
                catch { }
            }

            if (playingSession != null) return playingSession;
            return _manager.GetCurrentSession() ?? fallbackSession;
        }
        catch
        {
            return _manager.GetCurrentSession();
        }
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (_currentSession != null)
        {
            try
            {
                _currentSession.MediaPropertiesChanged -= OnSessionChanged;
                _currentSession.PlaybackInfoChanged -= OnSessionChanged;
                _currentSession.TimelinePropertiesChanged -= OnTimelineChanged;
            }
            catch { }
        }

        _currentSession = session;
        if (_currentSession != null)
        {
            _currentSession.MediaPropertiesChanged += OnSessionChanged;
            _currentSession.PlaybackInfoChanged += OnSessionChanged;
            _currentSession.TimelinePropertiesChanged += OnTimelineChanged;
        }
    }

    private void OnSessionChanged(GlobalSystemMediaTransportControlsSession sender, object args)
    {
        if (!_mockMode) _ = RefreshFromSessionAsync();
    }

    private static double GetLivePositionSeconds(
        GlobalSystemMediaTransportControlsSessionTimelineProperties? tl, bool isPlaying)
    {
        if (tl == null) return 0;
        double pos = tl.Position.TotalSeconds;
        if (isPlaying && tl.LastUpdatedTime > DateTimeOffset.MinValue)
        {
            double elapsed = (DateTimeOffset.UtcNow - tl.LastUpdatedTime).TotalSeconds;
            if (elapsed > 0 && elapsed < 36000)
                pos += elapsed;
        }
        double dur = tl.EndTime.TotalSeconds;
        if (dur > 0) pos = Math.Clamp(pos, 0, dur);
        return Math.Max(0, pos);
    }

    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        if (_mockMode || _currentSession == null) return;
        try
        {
            var tl = _currentSession.GetTimelineProperties();
            if (tl != null)
            {
                var pb = _currentSession.GetPlaybackInfo();
                bool isPlaying = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                var pos = GetLivePositionSeconds(tl, isPlaying);
                var dur = tl.EndTime.TotalSeconds > 0 ? tl.EndTime.TotalSeconds : _state.DurationSeconds;
                if (Math.Abs(_state.PositionSeconds - pos) >= 0.8)
                {
                    _state = _state with { PositionSeconds = pos, DurationSeconds = dur };
                    StateChanged?.Invoke(_state);
                }
            }
        }
        catch { }
    }

    public async Task RefreshFromSessionAsync()
    {
        if (_mockMode) return;

        // Check if SMTC has an actively playing session; if not, check Anghami Desktop window title fallback
        bool smtcPlaying = false;
        try
        {
            if (_currentSession != null)
            {
                var pb = _currentSession.GetPlaybackInfo();
                smtcPlaying = pb?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            }
        }
        catch { }

        if (!smtcPlaying && TryApplyAnghamiDesktopFallback())
        {
            return;
        }

        _isWindowTitleFallback = false;

        if (_currentSession == null)
        {
            if (_state.HasActiveSession)
            {
                _state = MediaState.Idle;
                _lastTrackKey = string.Empty;
                StateChanged?.Invoke(_state);
            }
            return;
        }

        try
        {
            var playback = _currentSession.GetPlaybackInfo();
            bool isPlaying = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var props = await _currentSession.TryGetMediaPropertiesAsync();
            var title = props?.Title?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(title)) title = props?.Subtitle?.Trim() ?? string.Empty;
            var artist = props?.Artist?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(artist)) artist = props?.AlbumArtist?.Trim() ?? string.Empty;
            var album = props?.AlbumTitle?.Trim() ?? string.Empty;
            var source = _currentSession.SourceAppUserModelId ?? string.Empty;

            // Apple Music on Windows 11 formats Artist as "Artist — Album" (em-dash / en-dash)
            if (artist.Contains('—') || artist.Contains('–'))
            {
                var parts = artist.Split(['—', '–'], 2, StringSplitOptions.TrimEntries);
                artist = parts[0];
                if (string.IsNullOrEmpty(album) && parts.Length > 1)
                    album = parts[1];
            }

            if (string.IsNullOrEmpty(title))
            {
                if (_state.HasActiveSession)
                {
                    _state = MediaState.Idle;
                    StateChanged?.Invoke(_state);
                }
                return;
            }

            string trackKey = $"{title}|{artist}|{album}";
            bool trackChanged = trackKey != _lastTrackKey;
            if (trackChanged)
            {
                _lastTrackChangeUtc = DateTime.UtcNow;
                _localPosBaseSec = 0;
                _localPosTimestampUtc = DateTime.UtcNow;
                _localKnownDurationSec = 0;
            }

            var tl = _currentSession.GetTimelineProperties();
            bool hasSmtcTimeline = tl != null && tl.EndTime.TotalSeconds > 1.0;
            bool isAppleMusic = MediaPlayerUiaBridge.IsAppleMusicSource(source);

            double dur;
            double pos;
            if (hasSmtcTimeline)
            {
                dur = tl!.EndTime.TotalSeconds;
                pos = GetLivePositionSeconds(tl, isPlaying);
                _localPosBaseSec = pos;
                _localPosTimestampUtc = DateTime.UtcNow;
            }
            else
            {
                // Non-blocking UIA timeline refresh for Apple Music for Windows (never blocks SMTC!)
                if (isAppleMusic) TriggerBackgroundUiaTimelinePoll(isAppleMusic: true, isAnghami: false);

                dur = _localKnownDurationSec > 1.0 ? _localKnownDurationSec : 180.0;
                if (_wasPlayingLocal && !isPlaying)
                {
                    _localPosBaseSec = Math.Min(dur, _localPosBaseSec + Math.Max(0, (DateTime.UtcNow - _localPosTimestampUtc).TotalSeconds));
                    _localPosTimestampUtc = DateTime.UtcNow;
                }
                else if (!_wasPlayingLocal && isPlaying)
                {
                    _localPosTimestampUtc = DateTime.UtcNow;
                }
                pos = isPlaying
                    ? Math.Min(dur, _localPosBaseSec + Math.Max(0, (DateTime.UtcNow - _localPosTimestampUtc).TotalSeconds))
                    : _localPosBaseSec;
            }
            _wasPlayingLocal = isPlaying;

            byte[]? thumbBytes = trackChanged ? null : _state.ThumbnailBytes;
            BitmapImage? thumbImg = trackChanged ? null : _state.ThumbnailImage;
            Color posterColor = trackChanged ? Color.FromRgb(0xA8, 0x55, 0xF7) : _state.PosterColor;
            Color secondaryColor = trackChanged ? Color.FromRgb(0x3B, 0x07, 0x64) : _state.SecondaryPosterColor;

            // Apple Music & UWP apps often deliver the real thumbnail 300-1500ms AFTER the title changes,
            // so re-check props.Thumbnail on track change, when missing, or during the first 4 seconds.
            bool shouldCheckThumb = trackChanged || thumbImg == null || (DateTime.UtcNow - _lastTrackChangeUtc).TotalSeconds < 4.5;
            if (trackChanged) _lastTrackKey = trackKey;

            if (shouldCheckThumb && props?.Thumbnail != null)
            {
                var freshBytes = await ReadThumbnailBytesAsync(props.Thumbnail);
                if (freshBytes != null && freshBytes.Length > 0 && !AreThumbnailBytesSame(freshBytes, thumbBytes))
                {
                    var decoded = CreateFrozenBitmap(freshBytes);
                    if (decoded != null)
                    {
                        thumbBytes = freshBytes;
                        thumbImg = decoded;
                        (posterColor, secondaryColor) = ExtractDualToneColors(freshBytes);
                    }
                }
            }

            _state = new MediaState
            {
                Title = title,
                Artist = string.IsNullOrEmpty(artist) ? "Unknown Artist" : artist,
                Album = album,
                IsPlaying = isPlaying,
                HasActiveSession = true,
                ThumbnailBytes = thumbBytes,
                ThumbnailImage = thumbImg,
                PositionSeconds = pos,
                DurationSeconds = dur,
                SourceApp = source,
                PosterColor = posterColor,
                SecondaryPosterColor = secondaryColor
            };

            StateChanged?.Invoke(_state);

            if ((thumbImg == null || !hasSmtcTimeline) && _lastOnlineArtAttemptKey != trackKey)
            {
                _lastOnlineArtAttemptKey = trackKey;
                _ = FetchOnlineArtworkFallbackAsync(title, artist);
            }
        }
        catch { }
    }

    private readonly MediaPlayerUiaBridge _uiaBridge = new();
    private int _uiaPolling;
    private string _lastOnlineArtAttemptKey = string.Empty;
    private DateTime _lastTrackChangeUtc = DateTime.MinValue;

    private void TriggerBackgroundUiaTimelinePoll(bool isAppleMusic, bool isAnghami)
    {
        if (Interlocked.CompareExchange(ref _uiaPolling, 1, 0) != 0) return;
        string expectedTitle = _state.Title;
        _ = Task.Run(() =>
        {
            try
            {
                var (ok, pos, dur) = _uiaBridge.TryReadTimeline(isAppleMusic, isAnghami);
                if (ok && dur > 5.0 && _state.HasActiveSession && _state.Title == expectedTitle)
                {
                    bool changed = Math.Abs(_state.DurationSeconds - dur) >= 1.0 ||
                                   Math.Abs(_state.PositionSeconds - pos) >= 1.8;
                    if (changed)
                    {
                        _localKnownDurationSec = dur;
                        _localPosBaseSec = pos;
                        _localPosTimestampUtc = DateTime.UtcNow;
                        _state = _state with { PositionSeconds = pos, DurationSeconds = dur };
                        StateChanged?.Invoke(_state);
                    }
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref _uiaPolling, 0); }
        });
    }
    private double _localPosBaseSec;
    private DateTime _localPosTimestampUtc = DateTime.UtcNow;
    private double _localKnownDurationSec;
    private bool _wasPlayingLocal;

    private static bool AreThumbnailBytesSame(byte[] a, byte[]? b)
    {
        if (b == null || a.Length != b.Length) return false;
        int len = a.Length;
        // Fast check: compare first 32 bytes, middle 16 bytes, and last 32 bytes
        int head = Math.Min(32, len);
        for (int i = 0; i < head; i++) if (a[i] != b[i]) return false;
        int mid = len / 2;
        for (int i = 0; i < 16 && (mid + i) < len; i++) if (a[mid + i] != b[mid + i]) return false;
        for (int i = Math.Max(0, len - 32); i < len; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static async Task<byte[]?> ReadThumbnailBytesAsync(IRandomAccessStreamReference thumbRef)
    {
        try
        {
            using var stream = await thumbRef.OpenReadAsync();
            if (stream == null || stream.Size == 0 || stream.Size > 12 * 1024 * 1024) return null;
            using var netStream = stream.AsStreamForRead();
            using var ms = new MemoryStream((int)Math.Min(stream.Size, 2 * 1024 * 1024));
            await netStream.CopyToAsync(ms);
            return ms.Length > 0 ? ms.ToArray() : null;
        }
        catch { return null; }
    }

    private async Task FetchOnlineArtworkFallbackAsync(string title, string artist)
    {
        try
        {
            // Clean Apple Music's "Artist — Album" format and parenthetical suffixes
            var cleanArtist = artist.Split('—')[0].Split('–')[0].Trim();
            var cleanTitle = title.Split('(')[0].Split('[')[0].Trim();
            var query = Uri.EscapeDataString($"{cleanArtist} {cleanTitle}".Trim());

            string? coverUrl = null;
            // 1. Try iTunes Search API first (exact Apple Music catalog match!)
            try
            {
                var itunesJson = await Http.GetStringAsync($"https://itunes.apple.com/search?term={query}&media=music&limit=1");
                using var idoc = JsonDocument.Parse(itunesJson);
                if (idoc.RootElement.TryGetProperty("results", out var results) && results.GetArrayLength() > 0)
                {
                    var r0 = results[0];
                    if (r0.TryGetProperty("trackTimeMillis", out var tm) && tm.TryGetDouble(out double ms) && ms > 10000)
                    {
                        _localKnownDurationSec = ms / 1000.0;
                        if (_state.Title == title && (Math.Abs(_state.DurationSeconds - 180.0) < 0.5 || Math.Abs(_state.DurationSeconds - 200.0) < 0.5))
                        {
                            _state = _state with { DurationSeconds = _localKnownDurationSec };
                            StateChanged?.Invoke(_state);
                        }
                    }
                    var art = r0.TryGetProperty("artworkUrl100", out var a100) ? a100.GetString() : null;
                    if (!string.IsNullOrEmpty(art))
                        coverUrl = art.Replace("100x100bb", "300x300bb");
                }
            }
            catch { }

            // 2. Fallback to Deezer API
            if (string.IsNullOrEmpty(coverUrl))
            {
                var jsonStr = await Http.GetStringAsync($"https://api.deezer.com/search?q={query}&limit=1");
                using var doc = JsonDocument.Parse(jsonStr);
                if (doc.RootElement.TryGetProperty("data", out var data) && data.GetArrayLength() > 0)
                {
                    var album = data[0].GetProperty("album");
                    coverUrl = album.TryGetProperty("cover_medium", out var cm) ? cm.GetString() : null;
                }
            }

            if (!string.IsNullOrEmpty(coverUrl) && _state.Title == title && _state.ThumbnailImage == null)
            {
                var bytes = await Http.GetByteArrayAsync(coverUrl);
                var bmp = CreateFrozenBitmap(bytes);
                if (bmp != null && _state.Title == title)
                {
                    var (primary, secondary) = ExtractDualToneColors(bytes);
                    _state = _state with { ThumbnailBytes = bytes, ThumbnailImage = bmp, PosterColor = primary, SecondaryPosterColor = secondary };
                    StateChanged?.Invoke(_state);
                }
            }
        }
        catch { }
    }

    private static BitmapImage? CreateFrozenBitmap(byte[] bytes)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 128; // Low-RAM decoded bitmap
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            // Fallback via WIC BitmapDecoder (handles WebP / HEIC / Apple Music WinRT streams)
            try
            {
                using var ms = new MemoryStream(bytes);
                var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(
                    ms,
                    System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile,
                    System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count > 0)
                {
                    using var pngMs = new MemoryStream();
                    var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    encoder.Frames.Add(decoder.Frames[0]);
                    encoder.Save(pngMs);
                    pngMs.Position = 0;

                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.DecodePixelWidth = 128;
                    bmp.StreamSource = pngMs;
                    bmp.EndInit();
                    bmp.Freeze();
                    return bmp;
                }
            }
            catch { }
            return null;
        }
    }

    private static (Color Primary, Color Secondary) ExtractDualToneColors(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            using var bmp = new System.Drawing.Bitmap(ms);
            using var small = new System.Drawing.Bitmap(bmp, new System.Drawing.Size(16, 16));
            double bestPrimaryScore = -1;
            double bestSecondaryScore = -1;
            var primary = Color.FromRgb(0xA8, 0x55, 0xF7);
            var secondary = Color.FromRgb(0x3B, 0x07, 0x64);

            for (int y = 0; y < small.Height; y++)
            {
                for (int x = 0; x < small.Width; x++)
                {
                    var px = small.GetPixel(x, y);
                    if (px.A < 128) continue;
                    double r = px.R / 255.0, g = px.G / 255.0, b = px.B / 255.0;
                    double max = Math.Max(r, Math.Max(g, b));
                    double min = Math.Min(r, Math.Min(g, b));
                    double sat = max == 0 ? 0 : (max - min) / max;
                    double lum = (max + min) / 2.0;

                    if (sat > 0.22 && lum > 0.18 && lum < 0.85)
                    {
                        double pScore = sat * 2.2 + (1.0 - Math.Abs(lum - 0.5));
                        if (pScore > bestPrimaryScore)
                        {
                            bestPrimaryScore = pScore;
                            primary = Color.FromRgb(px.R, px.G, px.B);
                        }
                    }

                    // Secondary: deeper/darker rich tone
                    if (sat > 0.15 && lum > 0.08 && lum < 0.45)
                    {
                        double sScore = sat * 1.5 + (0.45 - Math.Abs(lum - 0.25));
                        if (sScore > bestSecondaryScore)
                        {
                            bestSecondaryScore = sScore;
                            secondary = Color.FromRgb(px.R, px.G, px.B);
                        }
                    }
                }
            }

            if (bestSecondaryScore < 0)
            {
                // Derive a deep complementary dark tone from primary
                secondary = Color.FromRgb((byte)(primary.R * 0.45), (byte)(primary.G * 0.35), (byte)(primary.B * 0.55));
            }
            return (primary, secondary);
        }
        catch { return (Color.FromRgb(0xA8, 0x55, 0xF7), Color.FromRgb(0x3B, 0x07, 0x64)); }
    }

    /// <summary>
    /// Anghami Desktop (Electron) does not always register with Windows SMTC,
    /// but puts "▶ Song Title - Artist" in its Win32 window title.
    /// </summary>
    private bool TryApplyAnghamiDesktopFallback()
    {
        try
        {
            foreach (var proc in Process.GetProcessesByName("Anghami"))
            {
                try
                {
                    var winTitle = proc.MainWindowTitle?.Trim();
                    if (string.IsNullOrEmpty(winTitle) || winTitle.Equals("Anghami", StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Anghami Desktop shows "Song Title - Artist" (with or without ▶) while playing, or "⏸ ..." when paused
                    bool isPlaying = !winTitle.StartsWith("⏸");
                    string cleaned = winTitle.TrimStart('▶', '►', '▸', ' ', '⏸', '|');
                    int dashIdx = cleaned.IndexOf(" - ", StringComparison.Ordinal);
                    if (dashIdx <= 0) continue;

                    string title = cleaned[..dashIdx].Trim();
                    string artist = cleaned[(dashIdx + 3)..].Trim();
                    if (string.IsNullOrEmpty(title)) continue;

                    _isWindowTitleFallback = true;
                    string trackKey = $"anghami|{title}|{artist}";
                    bool trackChanged = trackKey != _lastTrackKey;
                    bool statusChanged = _state.IsPlaying != isPlaying || !_state.HasActiveSession;

                    // Refresh Anghami timeline asynchronously in the background (never blocks showing the song!)
                    TriggerBackgroundUiaTimelinePoll(isAppleMusic: false, isAnghami: true);

                    if (trackChanged || statusChanged)
                    {
                        if (trackChanged)
                        {
                            _lastTrackKey = trackKey;
                            _localPosBaseSec = 0;
                            _localPosTimestampUtc = DateTime.UtcNow;
                            _localKnownDurationSec = 0;
                        }
                        else
                        {
                            if (_wasPlayingLocal && !isPlaying)
                            {
                                _localPosBaseSec += Math.Max(0, (DateTime.UtcNow - _localPosTimestampUtc).TotalSeconds);
                                _localPosTimestampUtc = DateTime.UtcNow;
                            }
                            else if (!_wasPlayingLocal && isPlaying)
                            {
                                _localPosTimestampUtc = DateTime.UtcNow;
                            }
                        }
                        _wasPlayingLocal = isPlaying;

                        double dur = _localKnownDurationSec > 1.0 ? _localKnownDurationSec : 200.0;
                        double pos = Math.Clamp(_localPosBaseSec, 0, dur);

                        _state = new MediaState
                        {
                            Title = title,
                            Artist = string.IsNullOrEmpty(artist) ? "Anghami" : artist,
                            Album = string.Empty,
                            IsPlaying = isPlaying,
                            HasActiveSession = true,
                            ThumbnailBytes = trackChanged ? null : _state.ThumbnailBytes,
                            ThumbnailImage = trackChanged ? null : _state.ThumbnailImage,
                            PosterColor = trackChanged ? Color.FromRgb(0xA8, 0x55, 0xF7) : _state.PosterColor,
                            SecondaryPosterColor = trackChanged ? Color.FromRgb(0x3B, 0x07, 0x64) : _state.SecondaryPosterColor,
                            PositionSeconds = pos,
                            DurationSeconds = dur,
                            SourceApp = "Anghami"
                        };
                        StateChanged?.Invoke(_state);

                        if (trackChanged)
                        {
                            _ = FetchOnlineArtworkFallbackAsync(title, artist);
                        }
                    }
                    return true;
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch { }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private static void SendMediaKey(byte vk)
    {
        const uint KEYEVENTF_KEYUP = 0x0002;
        keybd_event(vk, 0, 0, UIntPtr.Zero);
        keybd_event(vk, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    public async Task TogglePlayPauseAsync()
    {
        if (_mockMode)
        {
            _state = _state with { IsPlaying = !_state.IsPlaying };
            StateChanged?.Invoke(_state);
            return;
        }
        if (_isWindowTitleFallback || _currentSession == null)
        {
            SendMediaKey(0xB3); // VK_MEDIA_PLAY_PAUSE
            return;
        }
        try { await _currentSession.TryTogglePlayPauseAsync(); } catch { }
    }

    public async Task NextAsync()
    {
        if (_mockMode)
        {
            _mockIndex = (_mockIndex + 1) % MockPlaylist.Length;
            _state = MockPlaylist[_mockIndex];
            StateChanged?.Invoke(_state);
            return;
        }
        if (_isWindowTitleFallback || _currentSession == null)
        {
            SendMediaKey(0xB0); // VK_MEDIA_NEXT_TRACK
            return;
        }
        try { await _currentSession.TrySkipNextAsync(); } catch { }
    }

    public async Task PreviousAsync()
    {
        if (_mockMode)
        {
            _mockIndex = (_mockIndex - 1 + MockPlaylist.Length) % MockPlaylist.Length;
            _state = MockPlaylist[_mockIndex];
            StateChanged?.Invoke(_state);
            return;
        }
        if (_isWindowTitleFallback || _currentSession == null)
        {
            SendMediaKey(0xB1); // VK_MEDIA_PREV_TRACK
            return;
        }
        try { await _currentSession.TrySkipPreviousAsync(); } catch { }
    }

    public async Task SeekAsync(double positionSeconds)
    {
        double clamped = _state.DurationSeconds > 0
            ? Math.Clamp(positionSeconds, 0, _state.DurationSeconds)
            : Math.Max(0, positionSeconds);

        if (_mockMode)
        {
            _state = _state with { PositionSeconds = clamped };
            StateChanged?.Invoke(_state);
            return;
        }
        _localPosBaseSec = clamped;
        _localPosTimestampUtc = DateTime.UtcNow;
        _state = _state with { PositionSeconds = clamped };

        bool isAppleMusic = MediaPlayerUiaBridge.IsAppleMusicSource(_state.SourceApp);
        bool isAnghami = _isWindowTitleFallback || string.Equals(_state.SourceApp, "Anghami", StringComparison.OrdinalIgnoreCase);

        // Custom UI Automation seeking for Apple Music for Windows & Anghami Desktop
        if (isAppleMusic || isAnghami)
        {
            double dur = _state.DurationSeconds;
            bool uiaSeeked = await Task.Run(() => _uiaBridge.TrySeek(isAppleMusic, isAnghami, clamped, dur));
            if (uiaSeeked) return;
        }

        if (_currentSession != null && !_isWindowTitleFallback)
        {
            try
            {
                long startTicks = 0;
                try
                {
                    var tl = _currentSession.GetTimelineProperties();
                    if (tl != null) startTicks = tl.StartTime.Ticks;
                }
                catch { }

                long targetTicks = startTicks + (long)(clamped * 10_000_000);
                await _currentSession.TryChangePlaybackPositionAsync(targetTicks);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(350);
                    await RefreshFromSessionAsync();
                });
            }
            catch { }
        }
    }

    public void ToggleMockMode()
    {
        _mockMode = !_mockMode;
        if (_mockMode)
        {
            _state = MockPlaylist[_mockIndex];
            StateChanged?.Invoke(_state);
        }
        else
        {
            _state = MediaState.Idle;
            _lastTrackKey = string.Empty;
            _ = RefreshFromSessionAsync();
        }
    }

    public void Dispose()
    {
        _fallbackTimer?.Dispose();
        AttachSession(null);
        if (_manager != null)
        {
            _manager.CurrentSessionChanged -= OnSessionsUpdated;
            _manager.SessionsChanged -= OnSessionsUpdated;
        }
    }
}
