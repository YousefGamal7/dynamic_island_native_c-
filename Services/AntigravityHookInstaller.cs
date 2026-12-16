using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DynamicIslandNative.Services;

/// <summary>
/// Automatically installs/removes the global Antigravity lifecycle hook (~/.gemini/config/hooks.json)
/// for ANY Windows user — zero hardcoded paths, safely merges with existing hooks.
/// </summary>
public static class AntigravityHookInstaller
{
    private const string HookKey = "dynamic-notch-bridge";

    private static string GeminiRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");

    private static string ConfigDir => Path.Combine(GeminiRoot, "config");
    private static string HooksJsonPath => Path.Combine(ConfigDir, "hooks.json");
    private static string ScriptPath => Path.Combine(ConfigDir, "dynamic_notch_hook.ps1");
    private static string TurboFlagPath => Path.Combine(ConfigDir, "dynamic_notch_turbo");

    public static bool IsTurboAutoApprove
    {
        get => File.Exists(TurboFlagPath);
    }

    public static void SetTurboAutoApprove(bool enabled)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            if (enabled) File.WriteAllText(TurboFlagPath, "1");
            else if (File.Exists(TurboFlagPath)) File.Delete(TurboFlagPath);
        }
        catch { }
    }

    public static bool IsLinked
    {
        get
        {
            try
            {
                if (!File.Exists(HooksJsonPath) || !File.Exists(ScriptPath)) return false;
                var root = JsonNode.Parse(File.ReadAllText(HooksJsonPath)) as JsonObject;
                if (root?[HookKey] is not JsonObject entry) return false;
                return entry["enabled"]?.GetValue<bool>() ?? true;
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// On first launch, if the user has Antigravity (~/.gemini) and hasn't explicitly configured the hook yet,
    /// install it automatically so it works out of the box for every user.
    /// </summary>
    public static void EnsureInstalledIfAntigravityPresent()
    {
        try
        {
            if (!Directory.Exists(GeminiRoot)) return;
            if (File.Exists(HooksJsonPath))
            {
                var root = JsonNode.Parse(File.ReadAllText(HooksJsonPath)) as JsonObject;
                if (root != null && root.ContainsKey(HookKey))
                {
                    // Refresh hook script in place when linked so upgrades pick up fixes
                    if (IsLinked) File.WriteAllText(ScriptPath, HookScriptSource);
                    return; // Respect user's existing enabled/disabled choice
                }
            }
            SetLinked(true);
        }
        catch { }
    }

    public static void SetLinked(bool enabled)
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            if (enabled)
            {
                File.WriteAllText(ScriptPath, HookScriptSource);
            }

            JsonObject root;
            if (File.Exists(HooksJsonPath))
            {
                root = JsonNode.Parse(File.ReadAllText(HooksJsonPath)) as JsonObject ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            string cmd = $"powershell -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{ScriptPath}\"";

            if (enabled)
            {
                root[HookKey] = new JsonObject
                {
                    ["enabled"] = true,
                    ["PreInvocation"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "command", ["command"] = cmd, ["timeout"] = 5 }
                    },
                    ["PreToolUse"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["matcher"] = "run_command",
                            ["hooks"] = new JsonArray
                            {
                                new JsonObject { ["type"] = "command", ["command"] = cmd, ["timeout"] = 65 }
                            }
                        }
                    },
                    ["PostToolUse"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["matcher"] = "run_command|write_file|edit_file",
                            ["hooks"] = new JsonArray
                            {
                                new JsonObject { ["type"] = "command", ["command"] = cmd, ["timeout"] = 5 }
                            }
                        }
                    },
                    ["Stop"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "command", ["command"] = cmd, ["timeout"] = 5 }
                    }
                };
            }
            else if (root[HookKey] is JsonObject existing)
            {
                existing["enabled"] = false;
            }

            File.WriteAllText(HooksJsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private const string HookScriptSource = """
$ErrorActionPreference = "SilentlyContinue"
$ProgressPreference = "SilentlyContinue"
[Console]::InputEncoding = [System.Text.Encoding]::UTF8
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$srIn = New-Object System.IO.StreamReader([Console]::OpenStandardInput(), [System.Text.Encoding]::UTF8)
$raw = $srIn.ReadToEnd()
$srIn.Close()
$payload = $null
try {
    if (-not [string]::IsNullOrWhiteSpace($raw)) {
        $payload = $raw | ConvertFrom-Json
    }
} catch {}

$evt = if ($payload -and $payload.hookEventName) { [string]$payload.hookEventName } else { "" }
$baseUrl = "http://127.0.0.1:3030"

function Post-NotchJson([string]$path, [hashtable]$bodyObj, [int]$timeoutMs = 1000) {
    try {
        $json = $bodyObj | ConvertTo-Json -Compress -Depth 4
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
        $req = [System.Net.HttpWebRequest]::Create("$baseUrl$path")
        $req.Method = "POST"
        $req.ContentType = "application/json; charset=utf-8"
        $req.Timeout = $timeoutMs
        $req.ReadWriteTimeout = $timeoutMs
        $req.ContentLength = $bytes.Length
        $stream = $req.GetRequestStream()
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Close()
        $resp = $req.GetResponse()
        $sr = New-Object System.IO.StreamReader($resp.GetResponseStream())
        $respText = $sr.ReadToEnd()
        $sr.Close()
        $resp.Close()
        if (-not [string]::IsNullOrWhiteSpace($respText)) {
            return ($respText | ConvertFrom-Json)
        }
    } catch {}
    return $null
}

function Post-Notch([string]$path, [hashtable]$bodyObj) {
    $null = Post-NotchJson $path $bodyObj 1000
}

function Trim-Text([string]$s, [int]$max = 72) {
    if ([string]::IsNullOrWhiteSpace($s)) { return "" }
    $clean = ($s -replace "\s+", " ").Trim()
    if ($clean.Length -gt $max) { return $clean.Substring(0, $max - 1) + "..." }
    return $clean
}

switch ($evt) {
    "PreToolUse" {
        $toolName = if ($payload.toolCall -and $payload.toolCall.name) { [string]$payload.toolCall.name } else { "tool" }
        $cmdText = ""
        if ($payload.toolCall -and $payload.toolCall.args -and $payload.toolCall.args.CommandLine) {
            $cmdText = Trim-Text ([string]$payload.toolCall.args.CommandLine) 64
        }

        $turboFlag = Join-Path $env:USERPROFILE ".gemini\config\dynamic_notch_turbo"
        $isTurbo = (Test-Path $turboFlag) `
            -or ($payload.turbo -eq $true) `
            -or ($payload.autoRun -eq $true) `
            -or ($payload.permissionMode -in @("turbo", "auto", "bypassPermissions", "dontAsk")) `
            -or ($payload.approvalMode -in @("turbo", "auto", "never"))

        if ($isTurbo) {
            $msg = if ($cmdText) { "Turbo: $cmdText" } else { "Turbo: $toolName" }
            Post-Notch "/agent/start" @{
                agent  = "Antigravity"
                prompt = $msg
            }
            Write-Output '{"decision":"allow","reason":"Antigravity Turbo Mode"}'
            break
        }

        $prompt = if ($cmdText) { "Run: $cmdText" } else { "Approve $toolName?" }
        $result = Post-NotchJson "/agent/approval" @{
            agent   = "Antigravity"
            prompt  = $prompt
            timeout = 55
        } 60000

        if ($null -eq $result -or $result.decision -eq "timeout") {
            Write-Output '{"decision":"ask"}'
        } elseif ($result.approved -eq $true) {
            Write-Output '{"decision":"allow","reason":"Approved from Dynamic Notch"}'
        } else {
            Write-Output '{"decision":"deny","reason":"Rejected from Dynamic Notch"}'
        }
    }
    "PreInvocation" {
        $prompt = Trim-Text ([string]$payload.lastUserInput) 68
        if ([string]::IsNullOrWhiteSpace($prompt)) { $prompt = "Thinking & planning..." }
        Post-Notch "/agent/start" @{
            agent  = "Antigravity"
            prompt = $prompt
        }
        Write-Output '{}'
    }
    "PostToolUse" {
        $toolName = if ($payload.toolCall -and $payload.toolCall.name) { [string]$payload.toolCall.name } else { "tool" }
        $err = if ($payload.error) { [string]$payload.error } else { "" }
        if (-not [string]::IsNullOrWhiteSpace($err)) {
            Post-Notch "/notify" @{
                source  = "Antigravity"
                title   = "Tool error · $toolName"
                message = (Trim-Text $err 76)
                type    = "warning"
            }
        } else {
            $detail = ""
            if ($payload.toolCall -and $payload.toolCall.args) {
                if ($payload.toolCall.args.Path) {
                    $detail = [System.IO.Path]::GetFileName([string]$payload.toolCall.args.Path)
                } elseif ($payload.toolCall.args.CommandLine) {
                    $detail = Trim-Text ([string]$payload.toolCall.args.CommandLine) 42
                }
            }
            $msg = if ($detail) { "$toolName · $detail" } else { "Completed $toolName" }
            Post-Notch "/agent/start" @{
                agent  = "Antigravity"
                prompt = $msg
            }
        }
        Write-Output '{}'
    }
    "Stop" {
        $reason = if ($payload.terminationReason) { [string]$payload.terminationReason } else { "NO_TOOL_CALL" }
        $err = if ($payload.error) { [string]$payload.error } else { "" }
        $isError = ($reason -eq "ERROR") -or (-not [string]::IsNullOrWhiteSpace($err))
        $userTask = Trim-Text ([string]$payload.lastUserInput) 64
        $msg = if ($isError) {
            if ($err) { Trim-Text $err 76 } else { "Stopped with error" }
        } elseif ($userTask) {
            "Finished: $userTask"
        } else {
            "Task completed successfully"
        }
        Post-Notch "/agent/complete" @{
            agent   = "Antigravity"
            title   = if ($isError) { "Antigravity · Error" } else { "Antigravity · Done" }
            message = $msg
            status  = if ($isError) { "error" } else { "success" }
        }
        Write-Output '{"decision":"stop"}'
    }
    default {
        Write-Output '{}'
    }
}
""";
}
