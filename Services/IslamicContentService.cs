using System.IO;
using System.Net.Http;
using System.Text.Json;
using DynamicIslandNative.Models;

namespace DynamicIslandNative.Services;

/// <summary>
/// Provides free Quranic verses (via AlQuran.Cloud API) and Azkar (via osamayy/azkar-db + built-in offline dataset),
/// with local caching, persistent tasbeeh count, and periodic reminder notifications.
/// </summary>
public sealed class IslamicContentService : IDisposable
{
    private const string QuranRandomUrl = "https://api.alquran.cloud/v1/ayah/random/editions/quran-simple-enhanced,en.sahih";
    private const string QuranFallbackUrl = "https://api.alquran.cloud/v1/ayah/random/quran-simple-enhanced";
    private const string AzkarDbUrl = "https://raw.githubusercontent.com/osamayy/azkar-db/master/azkar.json";
    private const string GeoIpUrl = "http://ip-api.com/json/?fields=city,country,status";
    private const string AdhanAudioUrl = "https://archive.org/download/TheMostSweetestAzanByAlMisharyAlAfasy_www.islamika.org/TheMostSweetestAzanByAlMisharyAlAfasy_www.islamika.org.mp3";
    private const string AdhanAudioFallbackUrl = "https://cdn.aladhan.com/audio/adhans/a1.mp3";
    private const string FajrAdhanAudioUrl = "https://archive.org/download/adhan.notifications/Mishary_Rashid_al_Afasy_Fajr_Adhan.mp3";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIslandNative");

    private static readonly string ConfigPath = Path.Combine(AppDataDir, "islamic_config.json");
    private static readonly string AzkarCachePath = Path.Combine(AppDataDir, "azkar_cache.json");
    private static readonly string PrayerCachePath = Path.Combine(AppDataDir, "prayer_times_cache.json");
    private static readonly string AdhanAudioPath = Path.Combine(AppDataDir, "adhan_mishary.mp3");
    private static readonly string FajrAdhanAudioPath = Path.Combine(AppDataDir, "adhan_fajr_mishary.mp3");

    private readonly Random _rng = new();
    private readonly List<ZekrItem> _azkar = new();
    private System.Threading.Timer? _reminderTimer;
    private System.Threading.Timer? _adhanTimer;
    private string _lastTriggeredAdhanKey = string.Empty;
    private bool _disposed;
    private bool _toggleQuranNext = true;

    public IslamicSettings Settings { get; private set; } = new();
    public QuranAyah CurrentAyah { get; private set; }
    public PrayerTimesInfo? CurrentPrayerTimes { get; private set; }

    public event Action<IslandNotificationEvent>? ReminderTriggered;
    public event Action<QuranAyah>? AyahUpdated;
    public event Action? AzkarUpdated;
    public event Action? PrayerTimesUpdated;
    public event Action? SettingsChanged;

    public IslamicContentService()
    {
        Http.DefaultRequestHeaders.UserAgent.TryParseAdd("DynamicIslandNative/2.2 (Windows WPF)");
        CurrentAyah = BuiltInAyahs[0];
        LoadSettings();
        LoadAzkarFromCacheOrBuiltIn();
        RestartReminderTimer();
        StartAdhanWatcher();
    }

    public IReadOnlyList<ZekrItem> GetAzkar(string? categoryFilter = null)
    {
        if (string.IsNullOrWhiteSpace(categoryFilter) || categoryFilter == "All")
            return _azkar;

        return _azkar
            .Where(z => z.Category.Contains(categoryFilter, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public async Task InitializeAsync()
    {
        await RefreshAzkarCacheIfNeededAsync();
        await Task.WhenAll(
            FetchRandomAyahAsync(),
            FetchPrayerTimesAsync(),
            GetOrDownloadAdhanAudioPathAsync(isFajr: false),
            GetOrDownloadAdhanAudioPathAsync(isFajr: true));
    }

    public async Task<string?> GetOrDownloadAdhanAudioPathAsync(bool isFajr = false)
    {
        string targetPath = isFajr ? FajrAdhanAudioPath : AdhanAudioPath;
        string[] urls = isFajr
            ? new[] { FajrAdhanAudioUrl, AdhanAudioFallbackUrl }
            : new[] { AdhanAudioUrl, AdhanAudioFallbackUrl };

        try
        {
            if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 10_000)
                return targetPath;

            Directory.CreateDirectory(AppDataDir);
            foreach (var url in urls)
            {
                try
                {
                    using var resp = await Http.GetAsync(url);
                    if (!resp.IsSuccessStatusCode) continue;
                    var bytes = await resp.Content.ReadAsByteArrayAsync();
                    if (bytes.Length > 10_000)
                    {
                        await File.WriteAllBytesAsync(targetPath, bytes);
                        return targetPath;
                    }
                }
                catch { }
            }
        }
        catch { }
        return File.Exists(targetPath) ? targetPath : null;
    }

    public async Task FetchPrayerTimesAsync()
    {
        string today = DateTime.Now.ToString("yyyy-MM-dd");
        try
        {
            if (File.Exists(PrayerCachePath))
            {
                var cached = JsonSerializer.Deserialize<PrayerTimesInfo>(File.ReadAllText(PrayerCachePath));
                if (cached != null && cached.DateKey == today)
                {
                    CurrentPrayerTimes = cached;
                    PrayerTimesUpdated?.Invoke();
                    return;
                }
            }
        }
        catch { }

        string city = "Cairo";
        string country = "Egypt";
        try
        {
            using var geoResp = await Http.GetAsync(GeoIpUrl);
            if (geoResp.IsSuccessStatusCode)
            {
                using var geoDoc = JsonDocument.Parse(await geoResp.Content.ReadAsStringAsync());
                if (GetStr(geoDoc.RootElement, "status") == "success")
                {
                    var c = GetStr(geoDoc.RootElement, "city");
                    var co = GetStr(geoDoc.RootElement, "country");
                    if (!string.IsNullOrWhiteSpace(c) && !string.IsNullOrWhiteSpace(co))
                    {
                        city = c;
                        country = co;
                    }
                }
            }
        }
        catch { }

        try
        {
            string url = $"https://api.aladhan.com/v1/timingsByCity?city={Uri.EscapeDataString(city)}&country={Uri.EscapeDataString(country)}&method=5";
            using var resp = await Http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("timings", out var tEl)) return;

            string Clean(string k)
            {
                var raw = GetStr(tEl, k);
                int idx = raw.IndexOf(' ');
                return idx > 0 ? raw[..idx] : raw;
            }

            var info = new PrayerTimesInfo(
                today,
                city,
                Clean("Fajr"),
                Clean("Dhuhr"),
                Clean("Asr"),
                Clean("Maghrib"),
                Clean("Isha"));

            CurrentPrayerTimes = info;
            Directory.CreateDirectory(AppDataDir);
            await File.WriteAllTextAsync(PrayerCachePath, JsonSerializer.Serialize(info));
            PrayerTimesUpdated?.Invoke();
        }
        catch { }
    }

    public static string Format12Hour(string hhmm, bool arabic)
    {
        if (TimeSpan.TryParse(hhmm, out var ts))
        {
            var dt = DateTime.Today.Add(ts);
            if (!arabic) return dt.ToString("h:mm tt");
            string suffix = dt.Hour >= 12 ? "م" : "ص";
            return $"{dt:h:mm} {suffix}";
        }
        return hhmm;
    }

    public string GetNextPrayerKey()
    {
        if (CurrentPrayerTimes == null) return string.Empty;
        var now = DateTime.Now.TimeOfDay;
        var list = new (string Key, string Time)[]
        {
            ("Fajr", CurrentPrayerTimes.Fajr),
            ("Dhuhr", CurrentPrayerTimes.Dhuhr),
            ("Asr", CurrentPrayerTimes.Asr),
            ("Maghrib", CurrentPrayerTimes.Maghrib),
            ("Isha", CurrentPrayerTimes.Isha)
        };
        foreach (var (key, time) in list)
        {
            if (TimeSpan.TryParse(time, out var ts) && ts > now)
                return key;
        }
        return "Fajr";
    }

    public async Task<QuranAyah> FetchRandomAyahAsync()
    {
        try
        {
            using var resp = await Http.GetAsync(QuranRandomUrl);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
                {
                    var items = dataEl.EnumerateArray().ToList();
                    if (items.Count >= 1)
                    {
                        var ar = items[0];
                        var en = items.Count > 1 ? items[1] : ar;
                        var parsed = ParseAyah(ar, en);
                        if (parsed != null)
                        {
                            CurrentAyah = parsed;
                            AyahUpdated?.Invoke(parsed);
                            return parsed;
                        }
                    }
                }
            }

            using var fallbackResp = await Http.GetAsync(QuranFallbackUrl);
            if (fallbackResp.IsSuccessStatusCode)
            {
                var json = await fallbackResp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
                {
                    var parsed = ParseAyah(dataEl, dataEl);
                    if (parsed != null)
                    {
                        CurrentAyah = parsed;
                        AyahUpdated?.Invoke(parsed);
                        return parsed;
                    }
                }
            }
        }
        catch { }

        // Offline fallback: pick a random built-in verse
        var fallback = BuiltInAyahs[_rng.Next(BuiltInAyahs.Count)];
        CurrentAyah = fallback;
        AyahUpdated?.Invoke(fallback);
        return fallback;
    }

    public ZekrItem GetRandomZekr(string? preferredCategory = null)
    {
        var list = GetAzkar(preferredCategory);
        if (list.Count == 0) list = _azkar;
        return list.Count > 0 ? list[_rng.Next(list.Count)] : BuiltInAzkar[0];
    }

    public void IncrementTasbeeh(int amount = 1)
    {
        Settings.TasbeehTotal += amount;
        SaveSettings();
        SettingsChanged?.Invoke();
    }

    public void SetIslamicModeEnabled(bool enabled)
    {
        Settings.IslamicModeEnabled = enabled;
        SaveSettings();
        RestartReminderTimer();
        StartAdhanWatcher();
        SettingsChanged?.Invoke();
    }

    public void SetAutoPillEnabled(bool enabled)
    {
        Settings.AutoPillEnabled = enabled;
        SaveSettings();
        RestartReminderTimer();
        SettingsChanged?.Invoke();
    }

    public void SetIntervalMinutes(int minutes)
    {
        Settings.IntervalMinutes = Math.Clamp(minutes, 5, 180);
        SaveSettings();
        RestartReminderTimer();
        SettingsChanged?.Invoke();
    }

    public void SetContentMode(IslamicContentMode mode)
    {
        Settings.Mode = mode;
        SaveSettings();
        SettingsChanged?.Invoke();
    }

    public async Task TriggerReminderNowAsync()
    {
        if (!Settings.IslamicModeEnabled) return;
        bool showQuran = Settings.Mode switch
        {
            IslamicContentMode.QuranOnly => true,
            IslamicContentMode.AzkarOnly => false,
            _ => _toggleQuranNext
        };
        _toggleQuranNext = !_toggleQuranNext;

        if (showQuran)
        {
            var ayah = await FetchRandomAyahAsync();
            ReminderTriggered?.Invoke(new IslandNotificationEvent
            {
                Title = $"{ayah.SurahArabic} · آية {ayah.NumberInSurah}",
                Message = ayah.ArabicText,
                Type = IslandEventType.Islamic,
                Source = "QURAN",
                IconName = "IconCrescent"
            });
        }
        else
        {
            string? cat = DateTime.Now.Hour < 14 ? "الصباح" : "المساء";
            var zekr = GetRandomZekr(cat);
            ReminderTriggered?.Invoke(new IslandNotificationEvent
            {
                Title = zekr.Category,
                Message = zekr.Text,
                Type = IslandEventType.Islamic,
                Source = "ZEKR",
                IconName = "IconCrescent"
            });
        }
    }

    public void TriggerAdhanAlert(string prayerKey, string time24)
    {
        if (!Settings.IslamicModeEnabled) return;
        string arName = prayerKey switch
        {
            "Fajr" => "الفجر",
            "Dhuhr" => "الظهر",
            "Asr" => "العصر",
            "Maghrib" => "المغرب",
            "Isha" => "العشاء",
            _ => prayerKey
        };
        string time12 = Format12Hour(time24, arabic: true);
        string msg = prayerKey == "Fajr"
            ? $"الصَّلَاةُ خَيْرٌ مِنَ النَّوْمِ · ({time12})"
            : $"حَيَّ عَلَى الصَّلَاةِ · حَيَّ عَلَى الْفَلَاحِ ({time12})";
        ReminderTriggered?.Invoke(new IslandNotificationEvent
        {
            Id = prayerKey == "Fajr" ? "adhan_fajr" : $"adhan_{prayerKey.ToLowerInvariant()}",
            Title = $"حان الآن موعد أذان {arName}",
            Message = msg,
            Type = IslandEventType.Islamic,
            Source = "ADHAN",
            IconName = "IconCrescent"
        });
    }

    private void StartAdhanWatcher()
    {
        _adhanTimer?.Dispose();
        _adhanTimer = null;
        if (!Settings.IslamicModeEnabled || _disposed) return;
        _adhanTimer = new System.Threading.Timer(_ =>
        {
            if (_disposed || !Settings.IslamicModeEnabled || CurrentPrayerTimes == null) return;
            var pt = CurrentPrayerTimes;
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            if (pt.DateKey != today)
            {
                _ = FetchPrayerTimesAsync();
                return;
            }

            var now = DateTime.Now.TimeOfDay;
            var prayers = new (string Key, string Time)[]
            {
                ("Fajr", pt.Fajr),
                ("Dhuhr", pt.Dhuhr),
                ("Asr", pt.Asr),
                ("Maghrib", pt.Maghrib),
                ("Isha", pt.Isha)
            };

            foreach (var (key, timeStr) in prayers)
            {
                if (!TimeSpan.TryParse(timeStr, out var ts)) continue;
                if (now >= ts && now < ts.Add(TimeSpan.FromMinutes(1)))
                {
                    string adhanKey = $"{today}_{key}";
                    if (_lastTriggeredAdhanKey != adhanKey)
                    {
                        _lastTriggeredAdhanKey = adhanKey;
                        TriggerAdhanAlert(key, timeStr);
                    }
                    break;
                }
            }
        }, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));
    }

    private void RestartReminderTimer()
    {
        _reminderTimer?.Dispose();
        _reminderTimer = null;

        if (!Settings.IslamicModeEnabled || !Settings.AutoPillEnabled || _disposed) return;

        var period = TimeSpan.FromMinutes(Math.Max(5, Settings.IntervalMinutes));
        _reminderTimer = new System.Threading.Timer(_ =>
        {
            if (!_disposed && Settings.AutoPillEnabled)
                _ = TriggerReminderNowAsync();
        }, null, period, period);
    }

    private async Task RefreshAzkarCacheIfNeededAsync()
    {
        try
        {
            if (File.Exists(AzkarCachePath))
            {
                var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(AzkarCachePath);
                if (age < TimeSpan.FromDays(14)) return;
            }

            using var resp = await Http.GetAsync(AzkarDbUrl);
            if (!resp.IsSuccessStatusCode) return;

            var json = await resp.Content.ReadAsStringAsync();
            var parsed = ParseAzkarJson(json);
            if (parsed.Count >= 10)
            {
                Directory.CreateDirectory(AppDataDir);
                await File.WriteAllTextAsync(AzkarCachePath, json);
                lock (_azkar)
                {
                    _azkar.Clear();
                    _azkar.AddRange(parsed);
                }
                AzkarUpdated?.Invoke();
            }
        }
        catch { }
    }

    private void LoadAzkarFromCacheOrBuiltIn()
    {
        _azkar.Clear();
        if (File.Exists(AzkarCachePath))
        {
            try
            {
                var parsed = ParseAzkarJson(File.ReadAllText(AzkarCachePath));
                if (parsed.Count > 0)
                {
                    _azkar.AddRange(parsed);
                    return;
                }
            }
            catch { }
        }
        _azkar.AddRange(BuiltInAzkar);
    }

    private static List<ZekrItem> ParseAzkarJson(string json)
    {
        var list = new List<ZekrItem>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            string category = GetStr(el, "category");
            string zekr = GetStr(el, "zekr");
            if (string.IsNullOrWhiteSpace(zekr)) continue;

            string desc = GetStr(el, "description");
            string reference = GetStr(el, "reference");
            int count = 1;
            if (el.TryGetProperty("count", out var cEl))
            {
                if (cEl.ValueKind == JsonValueKind.Number && cEl.TryGetInt32(out int num))
                    count = Math.Max(1, num);
                else if (cEl.ValueKind == JsonValueKind.String && int.TryParse(cEl.GetString(), out int sNum))
                    count = Math.Max(1, sNum);
            }

            list.Add(new ZekrItem(
                string.IsNullOrWhiteSpace(category) ? "أذكار" : category.Trim(),
                zekr.Trim(),
                desc.Trim(),
                count,
                reference.Trim()));
        }
        return list;
    }

    private static QuranAyah? ParseAyah(JsonElement ar, JsonElement en)
    {
        string arText = SanitizeArabicForUiFont(GetStr(ar, "text"));
        if (string.IsNullOrWhiteSpace(arText)) return null;

        string enText = GetStr(en, "text");
        string surahAr = "القرآن الكريم";
        string surahEn = "Quran";
        int surahNum = 1;

        if (ar.TryGetProperty("surah", out var surahEl) && surahEl.ValueKind == JsonValueKind.Object)
        {
            surahAr = SanitizeArabicForUiFont(GetStr(surahEl, "name"));
            surahEn = GetStr(surahEl, "englishName");
            if (surahEl.TryGetProperty("number", out var sn) && sn.TryGetInt32(out int sNum))
                surahNum = sNum;
        }

        int numInSurah = ar.TryGetProperty("numberInSurah", out var nis) && nis.TryGetInt32(out int aNum) ? aNum : 1;

        return new QuranAyah(arText, enText, surahAr, surahEn, numInSurah, surahNum);
    }

    private static string SanitizeArabicForUiFont(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c == '\u0671') { sb.Append('ا'); continue; } // Alef Wasla -> Alef
            if (c == '\u0670') continue; // Superscript Alef
            if (c >= '\u06D6' && c <= '\u06ED') continue; // Uthmani pause/ornamental marks
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static string GetStr(JsonElement el, string prop)
    {
        return el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;
    }

    private void LoadSettings()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var loaded = JsonSerializer.Deserialize<IslamicSettings>(File.ReadAllText(ConfigPath));
                if (loaded != null) Settings = loaded;
            }
        }
        catch { Settings = new IslamicSettings(); }
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(Settings));
        }
        catch { }
    }

    public void Dispose()
    {
        _disposed = true;
        _reminderTimer?.Dispose();
        _adhanTimer?.Dispose();
    }

    private static readonly IReadOnlyList<QuranAyah> BuiltInAyahs = new[]
    {
        new QuranAyah("أَلَا بِذِكْرِ اللَّهِ تَطْمَئِنُّ الْقُلُوبُ", "Unquestionably, by the remembrance of Allah hearts are assured.", "سُورَةُ الرَّعْدِ", "Ar-Ra'd", 28, 13),
        new QuranAyah("فَإِنَّ مَعَ الْعُسْرِ يُسْرًا ۝ إِنَّ مَعَ الْعُسْرِ يُسْرًا", "For indeed, with hardship will be ease.", "سُورَةُ الشَّرْحِ", "Ash-Sharh", 5, 94),
        new QuranAyah("وَقُل رَّبِّ زِدْنِي عِلْمًا", "And say, 'My Lord, increase me in knowledge.'", "سُورَةُ طه", "Taha", 114, 20),
        new QuranAyah("لَا يُكَلِّفُ اللَّهُ نَفْسًا إِلَّا وُسْعَهَا", "Allah does not charge a soul except [with that within] its capacity.", "سُورَةُ البَقَرَةِ", "Al-Baqarah", 286, 2),
        new QuranAyah("وَمَن يَتَوَكَّلْ عَلَى اللَّهِ فَهُوَ حَسْبُهُ", "And whoever relies upon Allah - then He is sufficient for him.", "سُورَةُ الطَّلَاقِ", "At-Talaq", 3, 65),
        new QuranAyah("رَبَّنَا آتِنَا فِي الدُّنْيَا حَسَنَةً وَفِي الْآخِرَةِ حَسَنَةً وَقِنَا عَذَابَ النَّارِ", "Our Lord, give us in this world that which is good and in the Hereafter that which is good and protect us from the punishment of the Fire.", "سُورَةُ البَقَرَةِ", "Al-Baqarah", 201, 2)
    };

    private static readonly IReadOnlyList<ZekrItem> BuiltInAzkar = new[]
    {
        new ZekrItem("أذكار الصباح", "أَصْبَحْنَا وَأَصْبَحَ الْمُلْكُ لِلَّهِ، وَالْحَمْدُ لِلَّهِ، لَا إِلَهَ إِلَّا اللَّهُ وَحْدَهُ لَا شَرِيكَ لَهُ، لَهُ الْمُلْكُ وَلَهُ الْحَمْدُ وَهُوَ عَلَى كُلِّ شَيْءٍ قَدِيرٌ.", "من قالها حين يصبح أُجير من الجن حتى يمسي.", 1, "مسلم"),
        new ZekrItem("أذكار الصباح", "سُبْحَانَ اللَّهِ وَبِحَمْدِهِ، عَدَدَ خَلْقِهِ، وَرِضَا نَفْسِهِ، وَزِنَةَ عَرْشِهِ، وَمِدَادَ كَلِمَاتِهِ.", "تُقال ثلاث مرات صباحاً.", 3, "مسلم"),
        new ZekrItem("أذكار الصباح", "بِسْمِ اللَّهِ الَّذِي لَا يَضُرُّ مَعَ اسْمِهِ شَيْءٌ فِي الْأَرْضِ وَلَا فِي السَّمَاءِ وَهُوَ السَّمِيعُ الْعَلِيمُ.", "من قالها ثلاثاً لم يضره شيء.", 3, "أبو داود والترمذي"),
        new ZekrItem("أذكار المساء", "أَمْسَيْنَا وَأَمْسَى الْمُلْكُ لِلَّهِ، وَالْحَمْدُ لِلَّهِ، لَا إِلَهَ إِلَّا اللَّهُ وَحْدَهُ لَا شَرِيكَ لَهُ، لَهُ الْمُلْكُ وَلَهُ الْحَمْدُ وَهُوَ عَلَى كُلِّ شَيْءٍ قَدِيرٌ.", "من قالها حين يمسي أُجير من الجن حتى يصبح.", 1, "مسلم"),
        new ZekrItem("أذكار المساء", "أَعُوذُ بِكَلِمَاتِ اللَّهِ التَّامَّاتِ مِنْ شَرِّ مَا خَلَقَ.", "حفظ من كل شر في المساء.", 3, "مسلم"),
        new ZekrItem("تسابيح", "سُبْحَانَ اللَّهِ وَبِحَمْدِهِ.", "من قالها في يوم مائة مرة حُطَّت خطاياه وإن كانت مثل زبد البحر.", 33, "البخاري ومسلم"),
        new ZekrItem("تسابيح", "أَسْتَغْفِرُ اللَّهَ الْعَظِيمَ وَأَتُوبُ إِلَيْهِ.", "سيد الاستغفار ومغفرة الذنوب وتفريج الهموم.", 33, "البخاري"),
        new ZekrItem("تسابيح", "لَا حَوْلَ وَلَا قُوَّةَ إِلَّا بِاللَّهِ.", "كنز من كنوز الجنة.", 10, "البخاري ومسلم"),
        new ZekrItem("تسابيح", "اللَّهُمَّ صَلِّ وَسَلِّمْ عَلَى نَبِيِّنَا مُحَمَّدٍ.", "من صلى عليّ صلاة صلى الله عليه بها عشراً.", 10, "مسلم")
    };
}
