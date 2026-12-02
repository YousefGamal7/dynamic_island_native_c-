using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace DynamicIslandNative.Native;

/// <summary>
/// Zero-dependency Windows UI Automation (UIA) bridge for Apple Music for Windows & Anghami Desktop.
/// Because neither app exposes full SMTC TimelineProperties or TryChangePlaybackPositionAsync,
/// this bridge reads exact live elapsed/total timestamps and performs true background seeking via RangeValuePattern
/// without stealing focus or moving the user's mouse.
/// </summary>
public sealed partial class MediaPlayerUiaBridge
{
    private IntPtr _cachedHwnd;
    private AutomationElement? _cachedSeekSlider;
    private DateTime _lastSliderLookupUtc = DateTime.MinValue;
    private DateTime _lastTimelinePollUtc = DateTime.MinValue;
    private (bool Ok, double Pos, double Dur) _lastTimeline;

    public static bool IsAppleMusicSource(string? sourceAppId)
    {
        if (string.IsNullOrWhiteSpace(sourceAppId)) return false;
        return sourceAppId.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase)
            || sourceAppId.Contains("AppleInc.AppleMusic", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads exact (PositionSeconds, DurationSeconds) from Apple Music or Anghami's UIA tree.
    /// Rate-limited to once per 900ms on a background thread so UIA never adds CPU load.
    /// </summary>
    public (bool Ok, double PositionSeconds, double DurationSeconds) TryReadTimeline(bool isAppleMusic, bool isAnghami)
    {
        if (!isAppleMusic && !isAnghami) return (false, 0, 0);

        var now = DateTime.UtcNow;
        if ((now - _lastTimelinePollUtc).TotalMilliseconds < 900 && _lastTimeline.Ok)
            return _lastTimeline;
        _lastTimelinePollUtc = now;

        try
        {
            IntPtr hwnd = FindPlayerWindow(isAppleMusic, isAnghami);
            if (hwnd == IntPtr.Zero)
            {
                InvalidateCache();
                return (false, 0, 0);
            }

            if (hwnd != _cachedHwnd)
            {
                _cachedHwnd = hwnd;
                _cachedSeekSlider = null;
                _lastSliderLookupUtc = DateTime.MinValue;
            }

            var win = AutomationElement.FromHandle(hwnd);
            if (win == null) return (false, 0, 0);

            // 1. Try cached/discovered Seek Slider via RangeValuePattern
            var slider = GetOrFindSeekSlider(win);
            if (slider != null && slider.TryGetCurrentPattern(RangeValuePattern.Pattern, out var rvObj) && rvObj is RangeValuePattern rv)
            {
                double min = rv.Current.Minimum;
                double max = rv.Current.Maximum;
                double val = rv.Current.Value;

                // If slider range is in actual seconds (e.g. max > 20 and max < 7200 and not 0..100%)
                if (max > 20 && max < 7200 && Math.Abs(max - 100.0) > 0.01)
                {
                    double pos = Math.Clamp(val - min, 0, max - min);
                    double dur = max - min;
                    _lastTimeline = (true, pos, dur);
                    return _lastTimeline;
                }

                // If slider is 0..100 percentage, combine with scraped LCD/time text blocks for exact duration
                var (hasText, tPos, tDur) = TryReadTimeLabels(win);
                if (hasText && tDur > 10)
                {
                    _lastTimeline = (true, tPos, tDur);
                    return _lastTimeline;
                }
            }

            // 2. Fallback: parse LCD / elapsed & remaining/total time labels directly
            var (ok, posSec, durSec) = TryReadTimeLabels(win);
            if (ok && durSec > 10)
            {
                _lastTimeline = (true, posSec, durSec);
                return _lastTimeline;
            }
        }
        catch
        {
            InvalidateCache();
        }

        return (false, 0, 0);
    }

    /// <summary>
    /// Seeks Apple Music or Anghami directly via UI Automation RangeValuePattern.SetValue (no mouse/focus steal).
    /// </summary>
    public bool TrySeek(bool isAppleMusic, bool isAnghami, double targetSeconds, double durationSeconds)
    {
        if (!isAppleMusic && !isAnghami) return false;
        try
        {
            IntPtr hwnd = FindPlayerWindow(isAppleMusic, isAnghami);
            if (hwnd == IntPtr.Zero) return false;

            var win = AutomationElement.FromHandle(hwnd);
            if (win == null) return false;

            var slider = GetOrFindSeekSlider(win);
            if (slider == null) return false;

            if (slider.TryGetCurrentPattern(RangeValuePattern.Pattern, out var rvObj) && rvObj is RangeValuePattern rv && !rv.Current.IsReadOnly)
            {
                double min = rv.Current.Minimum;
                double max = rv.Current.Maximum;
                double span = max - min;
                if (span <= 0) return false;

                double targetValue;
                if (Math.Abs(max - 100.0) < 0.01 || max <= 1.05)
                {
                    // Percentage or 0..1 normalized slider
                    double ratio = durationSeconds > 0 ? Math.Clamp(targetSeconds / durationSeconds, 0.0, 1.0) : 0.0;
                    targetValue = min + ratio * span;
                }
                else
                {
                    // Direct seconds slider
                    targetValue = Math.Clamp(min + targetSeconds, min, max);
                }

                rv.SetValue(targetValue);
                _lastTimeline = (true, targetSeconds, Math.Max(durationSeconds, span));
                return true;
            }
        }
        catch
        {
            InvalidateCache();
        }
        return false;
    }

    private AutomationElement? GetOrFindSeekSlider(AutomationElement win)
    {
        if (_cachedSeekSlider != null)
        {
            try
            {
                _ = _cachedSeekSlider.Current.ControlType; // quick liveness check
                return _cachedSeekSlider;
            }
            catch
            {
                _cachedSeekSlider = null;
            }
        }

        if ((DateTime.UtcNow - _lastSliderLookupUtc).TotalSeconds < 4.0)
            return null;
        _lastSliderLookupUtc = DateTime.UtcNow;

        var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Slider);
        var sliders = win.FindAll(TreeScope.Descendants, cond);
        if (sliders == null || sliders.Count == 0) return null;

        AutomationElement? best = null;
        int bestScore = int.MinValue;

        for (int i = 0; i < sliders.Count; i++)
        {
            var s = sliders[i];
            try
            {
                string id = s.Current.AutomationId ?? string.Empty;
                string name = s.Current.Name ?? string.Empty;
                string combined = $"{id} {name}".ToLowerInvariant();

                // Skip volume sliders
                if (combined.Contains("volume") || combined.Contains("الصوت") || combined.Contains("mute"))
                    continue;

                int score = 0;
                if (combined.Contains("lcd") || combined.Contains("scrubber") || combined.Contains("progress") ||
                    combined.Contains("seek") || combined.Contains("timeline") || combined.Contains("position"))
                    score += 50;

                if (s.TryGetCurrentPattern(RangeValuePattern.Pattern, out var rvObj) && rvObj is RangeValuePattern rv)
                {
                    if (!rv.Current.IsReadOnly) score += 20;
                    if (rv.Current.Maximum > 30 && Math.Abs(rv.Current.Maximum - 100.0) > 0.01) score += 30;
                }

                // Seek bars are typically much wider than volume sliders
                var rect = s.Current.BoundingRectangle;
                if (!rect.IsEmpty && rect.Width > 160) score += 15;

                if (score > bestScore)
                {
                    bestScore = score;
                    best = s;
                }
            }
            catch { }
        }

        _cachedSeekSlider = best;
        return best;
    }

    private static (bool Ok, double Pos, double Dur) TryReadTimeLabels(AutomationElement win)
    {
        try
        {
            var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text);
            var texts = win.FindAll(TreeScope.Descendants, cond);
            if (texts == null || texts.Count == 0) return (false, 0, 0);

            double? elapsed = null;
            double? remaining = null;
            double? total = null;

            int limit = Math.Min(texts.Count, 120);
            for (int i = 0; i < limit; i++)
            {
                try
                {
                    string val = (texts[i].Current.Name ?? string.Empty).Trim();
                    if (val.Length < 4 || val.Length > 9) continue;

                    var m = TimeLabelRegex().Match(val);
                    if (!m.Success) continue;

                    bool isNeg = m.Groups[1].Value is "-" or "−";
                    int mins = int.Parse(m.Groups[2].Value);
                    int secs = int.Parse(m.Groups[3].Value);
                    if (secs >= 60) continue;
                    double totalSec = mins * 60 + secs;

                    if (isNeg)
                    {
                        remaining ??= totalSec;
                    }
                    else if (elapsed == null)
                    {
                        elapsed = totalSec;
                    }
                    else if (total == null && totalSec >= elapsed.Value)
                    {
                        total = totalSec;
                    }

                    if (elapsed.HasValue && (remaining.HasValue || total.HasValue))
                        break;
                }
                catch { }
            }

            if (elapsed.HasValue && remaining.HasValue)
                return (true, elapsed.Value, elapsed.Value + remaining.Value);

            if (elapsed.HasValue && total.HasValue && total.Value > 0)
                return (true, elapsed.Value, total.Value);
        }
        catch { }

        return (false, 0, 0);
    }

    private static IntPtr FindPlayerWindow(bool isAppleMusic, bool isAnghami)
    {
        string[] procNames = isAppleMusic ? ["AppleMusic"] : ["Anghami"];
        foreach (var name in procNames)
        {
            foreach (var proc in Process.GetProcessesByName(name))
            {
                try
                {
                    if (proc.MainWindowHandle != IntPtr.Zero)
                        return proc.MainWindowHandle;
                }
                finally { proc.Dispose(); }
            }
        }
        return IntPtr.Zero;
    }

    private void InvalidateCache()
    {
        _cachedHwnd = IntPtr.Zero;
        _cachedSeekSlider = null;
        _lastTimeline = (false, 0, 0);
    }

    [GeneratedRegex(@"^([-−])?(\d{1,2}):(\d{2})$")]
    private static partial Regex TimeLabelRegex();
}
