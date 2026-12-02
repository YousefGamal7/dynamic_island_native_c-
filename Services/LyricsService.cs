using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DynamicIslandNative.Services;

public sealed record LyricLine(double TimeSeconds, string Text);

public sealed record TrackLyrics(
    string TrackKey,
    bool HasSyncedLyrics,
    IReadOnlyList<LyricLine> Lines,
    string PlainLyrics
);

/// <summary>
/// Free, zero-API-key synced lyrics fetcher powered by LRCLIB (supports English & Arabic songs).
/// Parses [mm:ss.xx] LRC timestamps and caches results in a bounded 20-track memory cache.
/// </summary>
public sealed partial class LyricsService
{
    private static readonly HttpClient Http = CreateClient();
    private readonly Dictionary<string, TrackLyrics> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _cacheOrder = new();
    private const int MaxCacheEntries = 20;

    public TrackLyrics? CurrentLyrics { get; private set; }
    public event Action<TrackLyrics?>? LyricsLoaded;

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("DynamicIslandNative/2.0 (Windows WPF)");
        return c;
    }

    public async Task LoadLyricsForTrackAsync(string title, string artist, string album = "")
    {
        if (string.IsNullOrWhiteSpace(title) || title == "No Media Playing")
        {
            CurrentLyrics = null;
            LyricsLoaded?.Invoke(null);
            return;
        }

        string cleanTitle = CleanQuery(title);
        string cleanArtist = CleanArtist(artist);
        string key = $"{cleanTitle}|{cleanArtist}";

        if (_cache.TryGetValue(key, out var cached))
        {
            CurrentLyrics = cached;
            LyricsLoaded?.Invoke(cached);
            return;
        }

        CurrentLyrics = null;
        LyricsLoaded?.Invoke(null);

        try
        {
            TrackLyrics? result = await TryGetExactAsync(key, cleanTitle, cleanArtist, album);
            result ??= await TrySearchAsync(key, cleanTitle, cleanArtist);
            if (result == null && !string.IsNullOrWhiteSpace(cleanArtist))
                result = await TrySearchAsync(key, cleanTitle, string.Empty);

            if (result != null)
            {
                CacheResult(key, result);
                CurrentLyrics = result;
                LyricsLoaded?.Invoke(result);
            }
        }
        catch { }
    }

    private static async Task<TrackLyrics?> TryGetExactAsync(string key, string title, string artist, string album)
    {
        if (string.IsNullOrWhiteSpace(artist)) return null;
        try
        {
            string url = $"https://lrclib.net/api/get?track_name={Uri.EscapeDataString(title)}&artist_name={Uri.EscapeDataString(artist)}";
            if (!string.IsNullOrWhiteSpace(album))
                url += $"&album_name={Uri.EscapeDataString(CleanQuery(album))}";

            using var resp = await Http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            return ParseLrcLibElement(key, doc.RootElement);
        }
        catch { return null; }
    }

    private static async Task<TrackLyrics?> TrySearchAsync(string key, string title, string artist)
    {
        try
        {
            string q = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} {title}";
            string url = $"https://lrclib.net/api/search?q={Uri.EscapeDataString(q)}";
            using var resp = await Http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                return null;

            // Prefer first result that has syncedLyrics
            JsonElement? fallback = null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                fallback ??= item;
                if (item.TryGetProperty("syncedLyrics", out var sl) && sl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sl.GetString()))
                {
                    return ParseLrcLibElement(key, item);
                }
            }

            return fallback.HasValue ? ParseLrcLibElement(key, fallback.Value) : null;
        }
        catch { return null; }
    }

    private static TrackLyrics? ParseLrcLibElement(string key, JsonElement el)
    {
        string? synced = el.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        string? plain = el.TryGetProperty("plainLyrics", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        if (!string.IsNullOrWhiteSpace(synced))
        {
            var lines = ParseLrc(synced);
            if (lines.Count > 0)
                return new TrackLyrics(key, true, lines, plain ?? string.Empty);
        }

        if (!string.IsNullOrWhiteSpace(plain))
        {
            var plainLines = plain.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select((t, i) => new LyricLine(i * 4.0, t))
                .ToList();
            return new TrackLyrics(key, false, plainLines, plain);
        }

        return null;
    }

    private static List<LyricLine> ParseLrc(string lrc)
    {
        var list = new List<LyricLine>();
        foreach (var rawLine in lrc.Split('\n'))
        {
            var matches = LrcTimestampRegex().Matches(rawLine);
            if (matches.Count == 0) continue;

            string text = LrcTimestampRegex().Replace(rawLine, string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;

            foreach (Match m in matches)
            {
                int mins = int.Parse(m.Groups[1].Value);
                double secs = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                list.Add(new LyricLine(mins * 60.0 + secs, text));
            }
        }
        list.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
        return list;
    }

    public int GetActiveLineIndex(double positionSeconds)
    {
        var lyrics = CurrentLyrics;
        if (lyrics == null || lyrics.Lines.Count == 0 || !lyrics.HasSyncedLyrics)
            return -1;

        int active = -1;
        for (int i = 0; i < lyrics.Lines.Count; i++)
        {
            if (lyrics.Lines[i].TimeSeconds <= positionSeconds + 0.35)
                active = i;
            else
                break;
        }
        return active;
    }

    private void CacheResult(string key, TrackLyrics value)
    {
        if (_cache.ContainsKey(key)) return;
        if (_cacheOrder.Count >= MaxCacheEntries)
        {
            var oldest = _cacheOrder.Dequeue();
            _cache.Remove(oldest);
        }
        _cache[key] = value;
        _cacheOrder.Enqueue(key);
    }

    private static string CleanQuery(string raw)
    {
        var s = CleanBracketsRegex().Replace(raw, string.Empty);
        s = s.Split(" - ")[0].Split('|')[0].Trim();
        return s;
    }

    private static string CleanArtist(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("Unknown Artist", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        // Handle Apple Music's "Artist — Album", en-dash, middot, comma, and ampersand
        var s = raw.Split('—')[0].Split('–')[0].Split('·')[0].Split(',')[0].Split('&')[0];
        int featIdx = s.IndexOf("feat.", StringComparison.OrdinalIgnoreCase);
        if (featIdx >= 0) s = s[..featIdx];
        int ftIdx = s.IndexOf("ft.", StringComparison.OrdinalIgnoreCase);
        if (ftIdx >= 0) s = s[..ftIdx];
        return s.Trim();
    }

    [GeneratedRegex(@"\[(\d{1,2}):(\d{2}(?:\.\d{1,3})?)\]")]
    private static partial Regex LrcTimestampRegex();

    [GeneratedRegex(@"\s*[\(\[].*?[\)\]]\s*")]
    private static partial Regex CleanBracketsRegex();
}
