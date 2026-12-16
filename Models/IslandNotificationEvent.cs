using System.Text.Json;

namespace DynamicIslandNative.Models;

public enum IslandEventType
{
    Info,
    Success,
    Warning,
    Error,
    AgentTask,
    BuildProgress,
    WhatsApp,
    AgentApproval,
    Islamic
}

public sealed class IslandNotificationEvent
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Title { get; init; } = "Antigravity Notification";
    public string Message { get; init; } = string.Empty;
    public IslandEventType Type { get; init; } = IslandEventType.Info;
    public string Source { get; init; } = "Antigravity";
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public double? Progress { get; init; }
    public string? IconName { get; init; }
    public bool IsApprovalRequired { get; init; }
    public string? ApprovalId { get; init; }
    public Action? OnApprove { get; init; }
    public Action? OnReject { get; init; }

    public static IslandNotificationEvent FromJson(
        JsonElement root,
        Action? onApprove = null,
        Action? onReject = null)
    {
        string GetStr(params string[] keys)
        {
            foreach (var k in keys)
            {
                if (root.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.String)
                    return el.GetString() ?? string.Empty;
            }
            return string.Empty;
        }

        bool GetBool(params string[] keys)
        {
            foreach (var k in keys)
            {
                if (root.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.True)
                    return true;
            }
            return false;
        }

        var rawSource = GetStr("source", "agent").ToLowerInvariant();
        var rawType = GetStr("type").ToLowerInvariant();
        var rawIcon = GetStr("icon").ToLowerInvariant();
        var isApproval = GetBool("isApprovalRequired", "approval") ||
                         rawType is "approval" or "agent_approval" or "permission";

        var isWhatsApp = rawType == "whatsapp" || rawSource.Contains("whatsapp") || rawIcon == "whatsapp";

        var type = isWhatsApp ? IslandEventType.WhatsApp
            : isApproval ? IslandEventType.AgentApproval
            : rawType switch
            {
                "success" or "ok" or "done" => IslandEventType.Success,
                "warning" or "warn" => IslandEventType.Warning,
                "error" or "fatal" or "failed" => IslandEventType.Error,
                "agent" or "task" => IslandEventType.AgentTask,
                "build" or "progress" => IslandEventType.BuildProgress,
                _ => IslandEventType.Info
            };

        var source = GetStr("source", "agent");
        if (string.IsNullOrWhiteSpace(source))
            source = isWhatsApp ? "WhatsApp" : "Antigravity";

        var id = GetStr("id");
        if (string.IsNullOrWhiteSpace(id))
            id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();

        var title = GetStr("title");
        if (string.IsNullOrWhiteSpace(title))
            title = isWhatsApp ? "WhatsApp Message" : isApproval ? $"{source} Approval" : $"{source} Notification";

        double? progress = null;
        if (root.TryGetProperty("progress", out var pEl) && pEl.ValueKind == JsonValueKind.Number)
            progress = pEl.GetDouble();

        return new IslandNotificationEvent
        {
            Id = id,
            Title = title,
            Message = GetStr("message", "prompt"),
            Type = type,
            Source = source,
            Progress = progress,
            IconName = isWhatsApp ? "whatsapp" : (string.IsNullOrWhiteSpace(rawIcon) ? null : rawIcon),
            IsApprovalRequired = isApproval,
            ApprovalId = GetStr("approvalId") is { Length: > 0 } aid ? aid : id,
            OnApprove = onApprove,
            OnReject = onReject
        };
    }
}
