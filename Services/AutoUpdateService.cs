using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace DynamicIslandNative.Services;

public sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string DownloadUrl,
    string ReleaseNotes);

/// <summary>
/// Zero-dependency in-app auto-updater using GitHub Releases + silent Inno Setup installer.
/// </summary>
public sealed class AutoUpdateService
{
    private const string RepoApiLatest = "https://api.github.com/repos/YousefGamal7/dynamic_island_native_c-/releases/latest";
    private const string RepoApiAll = "https://api.github.com/repos/YousefGamal7/dynamic_island_native_c-/releases";

    private static readonly HttpClient Http = CreateClient();

    public string CurrentVersion { get; }
    public UpdateCheckResult? LatestResult { get; private set; }
    public bool IsBusy { get; private set; }
    public string StatusMessage { get; private set; }

    public event Action? StateChanged;
    public event Action<UpdateCheckResult>? UpdateAvailable;

    public AutoUpdateService()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        CurrentVersion = ver != null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "1.1.10";
        StatusMessage = $"v{CurrentVersion} · Up to date";
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("DynamicNotch-Updater/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public async Task<UpdateCheckResult?> CheckForUpdatesAsync(bool notifyIfAvailable = true)
    {
        if (IsBusy) return LatestResult;
        IsBusy = true;
        StatusMessage = "Checking for updates…";
        StateChanged?.Invoke();

        try
        {
            JsonElement? releaseEl = await FetchLatestReleaseAsync();
            if (releaseEl == null)
            {
                StatusMessage = $"v{CurrentVersion} · Could not reach GitHub";
                return null;
            }

            var rel = releaseEl.Value;
            string tag = rel.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? "") : "";
            string notes = rel.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? "") : "";
            string downloadUrl = string.Empty;

            if (rel.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    var url = asset.TryGetProperty("browser_download_url", out var uEl) ? (uEl.GetString() ?? "") : "";
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(url))
                    {
                        downloadUrl = url;
                        break;
                    }
                }
            }

            string cleanLatest = NormalizeVersionString(tag);
            bool hasNewer = !string.IsNullOrWhiteSpace(downloadUrl) &&
                            CompareVersions(cleanLatest, CurrentVersion) > 0;

            var result = new UpdateCheckResult(hasNewer, CurrentVersion, cleanLatest, downloadUrl, notes);
            LatestResult = result;
            StatusMessage = hasNewer
                ? $"Update available: v{cleanLatest}"
                : $"v{CurrentVersion} · Up to date";

            if (hasNewer && notifyIfAvailable)
            {
                UpdateAvailable?.Invoke(result);
            }
            return result;
        }
        catch
        {
            StatusMessage = $"v{CurrentVersion} · Check failed (offline)";
            return null;
        }
        finally
        {
            IsBusy = false;
            StateChanged?.Invoke();
        }
    }

    public async Task<bool> DownloadAndInstallAsync()
    {
        var target = LatestResult;
        if (target == null || !target.UpdateAvailable || string.IsNullOrWhiteSpace(target.DownloadUrl) || IsBusy)
            return false;

        IsBusy = true;
        StatusMessage = $"Downloading v{target.LatestVersion}…";
        StateChanged?.Invoke();

        try
        {
            string tempExe = Path.Combine(Path.GetTempPath(), $"DynamicNotch-Setup-{target.LatestVersion}.exe");
            using var resp = await Http.GetAsync(target.DownloadUrl, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();

            await using (var fs = new FileStream(tempExe, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await resp.Content.CopyToAsync(fs);
            }

            StatusMessage = "Installing update…";
            StateChanged?.Invoke();

            // Launch Inno Setup in silent mode (closes current app, upgrades, and relaunches automatically)
            Process.Start(new ProcessStartInfo
            {
                FileName = tempExe,
                Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
                UseShellExecute = true
            });

            return true;
        }
        catch
        {
            StatusMessage = "Download failed · Try again";
            IsBusy = false;
            StateChanged?.Invoke();
            return false;
        }
    }

    private static async Task<JsonElement?> FetchLatestReleaseAsync()
    {
        try
        {
            using var resp = await Http.GetAsync(RepoApiLatest);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                return doc.RootElement.Clone();
            }
        }
        catch { }

        // Fallback to /releases (supports pre-releases if no stable release exists yet)
        try
        {
            using var resp = await Http.GetAsync(RepoApiAll);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    bool isDraft = item.TryGetProperty("draft", out var dEl) && dEl.GetBoolean();
                    if (!isDraft) return item.Clone();
                }
            }
        }
        catch { }
        return null;
    }

    private static string NormalizeVersionString(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "0.0.0";
        var s = raw.Trim().TrimStart('v', 'V');
        int dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];
        return s;
    }

    private static int CompareVersions(string a, string b)
    {
        if (Version.TryParse(PadVersion(a), out var va) && Version.TryParse(PadVersion(b), out var vb))
            return va.CompareTo(vb);
        return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static string PadVersion(string v)
    {
        var parts = v.Split('.');
        return parts.Length switch
        {
            1 => $"{parts[0]}.0.0",
            2 => $"{parts[0]}.{parts[1]}.0",
            _ => $"{parts[0]}.{parts[1]}.{parts[2]}"
        };
    }
}
