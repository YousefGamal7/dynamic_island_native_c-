using System.IO;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DynamicIslandNative.Config;
using DynamicIslandNative.Models;
using Timer = System.Threading.Timer;

namespace DynamicIslandNative.Services;

/// <summary>
/// Lightweight loopback HTTP + WebSocket IPC server on 127.0.0.1:3030
/// plus %TEMP%\dynamic_island_ipc.json file watcher fallback.
/// Supports /notify, /event, /agent/approval, /approval, /agent/start, /agent/complete, /status.
/// </summary>
public sealed class IpcNotificationServer : IDisposable
{
    private readonly int _port;
    private readonly AgentService _agentService;
    private readonly CancellationTokenSource _cts = new();
    private HttpListener? _listener;
    private Timer? _fileWatcher;
    private DateTime _lastModified = DateTime.MinValue;
    private readonly string _tempFilePath;
    private readonly string _tempRespPath;

    public event Action<IslandNotificationEvent>? NotificationReceived;

    public IpcNotificationServer(AgentService agentService, int port = IslandConstants.IpcPort)
    {
        _agentService = agentService;
        _port = port;
        _agentService.DispatchEvent += evt => NotificationReceived?.Invoke(evt);

        var tempDir = Path.GetTempPath();
        _tempFilePath = Path.Combine(tempDir, "dynamic_island_ipc.json");
        _tempRespPath = Path.Combine(tempDir, "dynamic_island_agent_response.json");
    }

    public void Dispatch(IslandNotificationEvent evt) => NotificationReceived?.Invoke(evt);

    public void Start()
    {
        try
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            _listener.Start();
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }
        catch { }

        try
        {
            if (!File.Exists(_tempFilePath)) File.WriteAllText(_tempFilePath, "{}");
            _lastModified = File.GetLastWriteTimeUtc(_tempFilePath);
            _fileWatcher = new Timer(_ => _ = CheckTempFileAsync(), null, 2500, 2500);
        }
        catch { }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null && _listener.IsListening)
        {
            try
            {
                var ctx = await _listener.GetContextAsync();
                _ = Task.Run(() => HandleContextAsync(ctx), ct);
            }
            catch { break; }
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers.Add("Access-Control-Allow-Origin", "*");
        res.Headers.Add("Access-Control-Allow-Methods", "GET, POST, OPTIONS");
        res.Headers.Add("Access-Control-Allow-Headers", "Content-Type");

        if (req.HttpMethod == "OPTIONS")
        {
            res.StatusCode = 200;
            res.Close();
            return;
        }

        if (req.IsWebSocketRequest)
        {
            await HandleWebSocketAsync(ctx);
            return;
        }

        var path = req.Url?.AbsolutePath ?? "/";

        try
        {
            if (req.HttpMethod == "GET" && path == "/status")
            {
                await WriteJsonAsync(res, 200, new
                {
                    service = "Dynamic Island Native WPF Hook",
                    port = _port,
                    status = "active",
                    tempFile = _tempFilePath
                });
                return;
            }

            if (req.HttpMethod == "POST")
            {
                using var reader = new StreamReader(req.InputStream, req.ContentEncoding);
                var body = await reader.ReadToEndAsync();
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;

                if (path is "/agent/approval" or "/approval")
                {
                    var agent = GetStr(root, "agent", "source", "Agent");
                    var prompt = GetStr(root, "prompt", "message", "Approve action?");
                    var id = GetStr(root, "id", "approvalId", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
                    int timeout = root.TryGetProperty("timeout", out var tEl) && tEl.TryGetInt32(out var tv) ? tv : 60;

                    var outcome = await _agentService.RequestApprovalAsync(id, agent, prompt, timeout);
                    bool approved = outcome == ApprovalOutcome.Approved;
                    string decision = outcome switch
                    {
                        ApprovalOutcome.Approved => "approve",
                        ApprovalOutcome.TimedOut => "timeout",
                        _ => "reject"
                    };
                    await WriteJsonAsync(res, 200, new { status = "ok", decision, approved, id });
                    return;
                }

                if (path == "/agent/start")
                {
                    var agent = GetStr(root, "agent", "source", "Agent");
                    var prompt = GetStr(root, "prompt", "message", "Working on task…");
                    _agentService.StartTask(agent, prompt);
                    await WriteJsonAsync(res, 200, new { status = "received", agent });
                    return;
                }

                if (path == "/agent/complete")
                {
                    var agent = GetStr(root, "agent", "source", "Agent");
                    var title = GetStr(root, "title", "task", $"{agent} · Task Finished");
                    var message = GetStr(root, "message", "prompt", "Completed successfully");
                    var statusRaw = GetStr(root, "status", "type", "success").ToLowerInvariant();
                    bool ok = statusRaw is not ("error" or "failed" or "fatal");
                    _agentService.CompleteTask(agent, title, message, ok);
                    await WriteJsonAsync(res, 200, new { status = "received", agent });
                    return;
                }

                if (path is "/notify" or "/event" or "/")
                {
                    var evt = IslandNotificationEvent.FromJson(root);
                    NotificationReceived?.Invoke(evt);
                    await WriteJsonAsync(res, 200, new { status = "received", id = evt.Id, title = evt.Title });
                    return;
                }
            }

            await WriteJsonAsync(res, 404, new { error = "Not Found" });
        }
        catch (Exception ex)
        {
            await WriteJsonAsync(res, 400, new { error = ex.Message });
        }
    }

    private async Task HandleWebSocketAsync(HttpListenerContext ctx)
    {
        try
        {
            var wsCtx = await ctx.AcceptWebSocketAsync(null);
            using var ws = wsCtx.WebSocket;
            var buffer = new byte[8192];
            while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(buffer, _cts.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
                var msg = Encoding.UTF8.GetString(buffer, 0, result.Count);
                using var doc = JsonDocument.Parse(msg);
                var evt = IslandNotificationEvent.FromJson(doc.RootElement);
                NotificationReceived?.Invoke(evt);
                var ack = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { status = "ok", eventId = evt.Id }));
                await ws.SendAsync(ack, WebSocketMessageType.Text, true, _cts.Token);
            }
        }
        catch { }
    }

    private async Task CheckTempFileAsync()
    {
        try
        {
            if (!File.Exists(_tempFilePath)) return;
            var mod = File.GetLastWriteTimeUtc(_tempFilePath);
            if (mod <= _lastModified) return;
            _lastModified = mod;
            var content = await File.ReadAllTextAsync(_tempFilePath);
            if (string.IsNullOrWhiteSpace(content) || content.Trim() == "{}") return;

            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            var evt = IslandNotificationEvent.FromJson(root);
            if (evt.IsApprovalRequired)
            {
                var outcome = await _agentService.RequestApprovalAsync(evt.Id, evt.Source, evt.Message);
                bool ok = outcome == ApprovalOutcome.Approved;
                await File.WriteAllTextAsync(_tempRespPath, JsonSerializer.Serialize(new { status = "ok", id = evt.Id, approved = ok }));
            }
            else
            {
                NotificationReceived?.Invoke(evt);
            }
        }
        catch { }
    }

    public void TriggerMockEvent(string title = "Antigravity Build Complete", string message = "Native WPF overlay active (~30 MB RAM)", IslandEventType type = IslandEventType.Success)
    {
        NotificationReceived?.Invoke(new IslandNotificationEvent
        {
            Title = title,
            Message = message,
            Type = type,
            Source = "Antigravity"
        });
    }

    private static string GetStr(JsonElement root, string k1, string k2, string fallback)
    {
        if (root.TryGetProperty(k1, out var e1) && e1.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e1.GetString()))
            return e1.GetString()!;
        if (root.TryGetProperty(k2, out var e2) && e2.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e2.GetString()))
            return e2.GetString()!;
        return fallback;
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int code, object payload)
    {
        res.StatusCode = code;
        res.ContentType = "application/json";
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _fileWatcher?.Dispose();
        try { _listener?.Stop(); _listener?.Close(); } catch { }
    }
}
