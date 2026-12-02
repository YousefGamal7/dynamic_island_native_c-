using System.IO;
using System.Runtime.InteropServices;

namespace DynamicIslandNative.Services;

public enum ApprovalSoundPack
{
    Windows11,
    BubblePop,
    TactileClick,
    Kalimba,
    Glassy,
    SciFi,
    Muted
}

/// <summary>
/// Zero-dependency native winmm.dll sound pack engine for Antigravity approval notifications.
/// Supports Native Windows 11 system WAVs + 5 synthesized UI sound packs + Muted.
/// </summary>
public static class NotchSoundService
{
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;
    private const uint SND_FILENAME = 0x00020000;

    public static ApprovalSoundPack ActivePack { get; set; } = ApprovalSoundPack.Windows11;

    private static readonly Dictionary<string, (byte[] Data, GCHandle Pin)> Cache = new();

    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySound(IntPtr pszSound, IntPtr hmod, uint fdwSound);

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PlaySound(string pszSound, IntPtr hmod, uint fdwSound);

    public static void PlayApprovalPrompt() => Play(ActivePack, "prompt");
    public static void PlayApprove() => Play(ActivePack, "approve");
    public static void PlayReject() => Play(ActivePack, "reject");

    public static void Play(ApprovalSoundPack pack, string kind)
    {
        if (pack == ApprovalSoundPack.Muted) return;

        try
        {
            if (pack == ApprovalSoundPack.Windows11)
            {
                string mediaDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media");
                string fileName = kind switch
                {
                    "approve" => "Windows Notify Calendar.wav",
                    "reject" => "Windows Background.wav",
                    _ => "Windows Notify System Generic.wav"
                };
                string fullPath = Path.Combine(mediaDir, fileName);
                if (!File.Exists(fullPath))
                    fullPath = Path.Combine(mediaDir, "chimes.wav");
                if (File.Exists(fullPath))
                {
                    PlaySound(fullPath, IntPtr.Zero, SND_FILENAME | SND_ASYNC | SND_NODEFAULT);
                    return;
                }
            }

            string key = $"{pack}:{kind}";
            if (!Cache.TryGetValue(key, out var entry))
            {
                byte[] wav = BuildWav(pack, kind);
                var pin = GCHandle.Alloc(wav, GCHandleType.Pinned);
                entry = (wav, pin);
                Cache[key] = entry;
            }
            PlaySound(entry.Pin.AddrOfPinnedObject(), IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
        }
        catch { }
    }

    private static byte[] BuildWav(ApprovalSoundPack pack, string kind) => pack switch
    {
        ApprovalSoundPack.BubblePop => kind switch
        {
            "approve" => SynthesizeSweepPop(420, 960, 0.065, 0.34),
            "reject" => SynthesizeSweepPop(560, 260, 0.075, 0.30),
            _ => SynthesizeSweepPop(380, 780, 0.070, 0.30)
        },
        ApprovalSoundPack.TactileClick => kind switch
        {
            "approve" => SynthesizeTactile(doubleTick: true, pitch: 1450, vol: 0.32),
            "reject" => SynthesizeTactile(doubleTick: false, pitch: 680, vol: 0.30),
            _ => SynthesizeTactile(doubleTick: false, pitch: 1100, vol: 0.28)
        },
        ApprovalSoundPack.Kalimba => kind switch
        {
            "approve" => SynthesizeChordPop([(349.23, 0.0, 0.14, 0.28), (523.25, 0.055, 0.19, 0.30)], decay: 7.5),
            "reject" => SynthesizeChordPop([(329.63, 0.0, 0.11, 0.26), (246.94, 0.060, 0.16, 0.25)], decay: 8.0),
            _ => SynthesizeChordPop([(293.66, 0.0, 0.14, 0.26), (440.00, 0.055, 0.18, 0.26)], decay: 7.5)
        },
        ApprovalSoundPack.SciFi => kind switch
        {
            "approve" => SynthesizeSciFi(740, 1480, 0.16, 0.28),
            "reject" => SynthesizeSciFi(480, 240, 0.16, 0.26),
            _ => SynthesizeSciFi(620, 1240, 0.18, 0.26)
        },
        _ => kind switch // Glassy (and fallback)
        {
            "approve" => SynthesizeChordPop([(587.33, 0.0, 0.10, 0.26), (880.00, 0.050, 0.16, 0.28)], decay: 6.5),
            "reject" => SynthesizeChordPop([(392.00, 0.0, 0.09, 0.24), (293.66, 0.055, 0.14, 0.22)], decay: 6.5),
            _ => SynthesizeChordPop([(523.25, 0.0, 0.16, 0.24), (659.25, 0.045, 0.18, 0.22), (783.99, 0.090, 0.22, 0.20)], decay: 6.5)
        }
    };

    private static byte[] SynthesizeSweepPop(double startFreq, double endFreq, double durSec, double vol)
    {
        const int sr = 44100;
        int len = (int)(sr * durSec);
        var mix = new double[len];
        double phase = 0;
        int attack = Math.Max(1, (int)(sr * 0.004));

        for (int i = 0; i < len; i++)
        {
            double frac = (double)i / len;
            double freq = startFreq + (endFreq - startFreq) * (1.0 - Math.Pow(1.0 - frac, 2.0));
            phase += 2.0 * Math.PI * freq / sr;
            double env = i < attack ? (double)i / attack : Math.Exp(-7.5 * (double)(i - attack) / Math.Max(1, len - attack));
            mix[i] = Math.Sin(phase) * env * vol;
        }
        return EncodeWav(mix, sr);
    }

    private static byte[] SynthesizeTactile(bool doubleTick, double pitch, double vol)
    {
        const int sr = 44100;
        int len = (int)(sr * (doubleTick ? 0.095 : 0.045));
        var mix = new double[len];

        void AddTick(int offset, double f, double v)
        {
            int tickLen = (int)(sr * 0.018);
            for (int i = 0; i < tickLen && (offset + i) < len; i++)
            {
                double t = (double)i / sr;
                double env = Math.Exp(-24.0 * (double)i / tickLen);
                double wave = Math.Sin(2.0 * Math.PI * f * t) * 0.7 + Math.Sin(2.0 * Math.PI * f * 2.4 * t) * 0.3;
                mix[offset + i] += wave * env * v;
            }
        }

        AddTick(0, pitch * 0.85, vol);
        if (doubleTick) AddTick((int)(sr * 0.045), pitch * 1.15, vol * 1.05);
        return EncodeWav(mix, sr);
    }

    private static byte[] SynthesizeSciFi(double f1, double f2, double durSec, double vol)
    {
        const int sr = 44100;
        int len = (int)(sr * durSec);
        var mix = new double[len];
        int attack = Math.Max(1, (int)(sr * 0.008));

        for (int i = 0; i < len; i++)
        {
            double t = (double)i / sr;
            double frac = (double)i / len;
            double env = i < attack ? (double)i / attack : Math.Exp(-4.8 * (double)(i - attack) / Math.Max(1, len - attack));
            double shimmer = 1.0 + 0.15 * Math.Sin(2.0 * Math.PI * 28.0 * t);
            double wave = (Math.Sin(2.0 * Math.PI * f1 * t) * (1.0 - frac * 0.5)
                         + Math.Sin(2.0 * Math.PI * f2 * t) * (0.35 + frac * 0.45)) * shimmer;
            mix[i] = wave * env * vol * 0.75;
        }
        return EncodeWav(mix, sr);
    }

    private static byte[] SynthesizeChordPop((double Freq, double DelaySec, double DurSec, double Vol)[] notes, double decay)
    {
        const int sr = 44100;
        double totalSec = 0;
        foreach (var n in notes) totalSec = Math.Max(totalSec, n.DelaySec + n.DurSec);

        int totalSamples = (int)(sr * (totalSec + 0.02));
        var mix = new double[totalSamples];

        foreach (var (freq, delaySec, durSec, vol) in notes)
        {
            int start = (int)(sr * delaySec);
            int len = (int)(sr * durSec);
            int attack = Math.Max(1, (int)(sr * 0.006));

            for (int i = 0; i < len && (start + i) < totalSamples; i++)
            {
                double t = (double)i / sr;
                double env = i < attack
                    ? (double)i / attack
                    : Math.Exp(-decay * (double)(i - attack) / Math.Max(1, len - attack));
                double overtoneEnv = Math.Exp(-14.0 * (double)i / Math.Max(1, len));
                double wave = Math.Sin(2.0 * Math.PI * freq * t) * 0.82
                            + Math.Sin(2.0 * Math.PI * freq * 2.0 * t) * 0.14 * overtoneEnv
                            + Math.Sin(2.0 * Math.PI * freq * 3.0 * t) * 0.04 * overtoneEnv;
                mix[start + i] += wave * env * vol;
            }
        }
        return EncodeWav(mix, sr);
    }

    private static byte[] EncodeWav(double[] mix, int sampleRate)
    {
        int dataBytes = mix.Length * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        for (int i = 0; i < mix.Length; i++)
        {
            double s = Math.Tanh(mix[i]);
            bw.Write((short)Math.Clamp(s * short.MaxValue, short.MinValue, short.MaxValue));
        }
        return ms.ToArray();
    }
}
