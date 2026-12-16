namespace DynamicIslandNative.Models;

public enum IslamicContentMode
{
    Both,
    AzkarOnly,
    QuranOnly
}

public sealed record QuranAyah(
    string ArabicText,
    string EnglishText,
    string SurahArabic,
    string SurahEnglish,
    int NumberInSurah,
    int SurahNumber
);

public sealed record ZekrItem(
    string Category,
    string Text,
    string Description,
    int Count,
    string Reference
);

public sealed record PrayerTimesInfo(
    string DateKey,
    string City,
    string Fajr,
    string Dhuhr,
    string Asr,
    string Maghrib,
    string Isha
);

public sealed class IslamicSettings
{
    public bool IslamicModeEnabled { get; set; } = true;
    public bool AutoPillEnabled { get; set; } = true;
    public int IntervalMinutes { get; set; } = 30;
    public IslamicContentMode Mode { get; set; } = IslamicContentMode.Both;
    public int TasbeehTotal { get; set; } = 0;
}
