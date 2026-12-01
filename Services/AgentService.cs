using DynamicIslandNative.Models;

namespace DynamicIslandNative.Services;

public sealed class AgentService
{
    private TaskCompletionSource<bool>? _pendingTcs;
    private CancellationTokenSource? _timeoutCts;

    public string AgentName { get; private set; } = "Antigravity";
    public string StatusText { get; private set; } = "Ready for CLI tasks…";
    public bool IsWaitingPermission { get; private set; }
    public bool IsRunning { get; private set; }

    public event Action<IslandNotificationEvent>? DispatchEvent;
    public event Action? StateChanged;

    public void StartTask(string agent, string prompt)
    {
        AgentName = string.IsNullOrWhiteSpace(agent) ? "Agent" : agent;
        StatusText = prompt;
        IsRunning = true;
        IsWaitingPermission = false;
        StateChanged?.Invoke();
    }

    public Task<bool> RequestApprovalAsync(string id, string agent, string prompt, int timeoutSeconds = 60)
    {
        _timeoutCts?.Cancel();
        _pendingTcs?.TrySetResult(false);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingTcs = tcs;
        AgentName = string.IsNullOrWhiteSpace(agent) ? "Agent" : agent;
        StatusText = prompt;
        IsRunning = true;
        IsWaitingPermission = true;
        StateChanged?.Invoke();

        DispatchEvent?.Invoke(new IslandNotificationEvent
        {
            Id = id,
            Title = $"{AgentName} Approval",
            Message = prompt,
            Type = IslandEventType.AgentApproval,
            Source = AgentName,
            IconName = "sparkles",
            IsApprovalRequired = true,
            ApprovalId = id,
            OnApprove = ApproveEdit,
            OnReject = RejectEdit
        });

        _timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        _timeoutCts.Token.Register(() =>
        {
            if (_pendingTcs == tcs && !tcs.Task.IsCompleted)
                Resolve(false, "Timed out waiting for approval");
        });

        return tcs.Task;
    }

    public void ApproveEdit() => Resolve(true, "Approved by user. Executing…");
    public void RejectEdit() => Resolve(false, "Rejected by user. Cancelled.");

    private void Resolve(bool approved, string reason)
    {
        _timeoutCts?.Cancel();
        _pendingTcs?.TrySetResult(approved);
        _pendingTcs = null;
        IsWaitingPermission = false;
        StatusText = reason;
        StateChanged?.Invoke();
    }

    public void CompleteTask(string agent, string title, string message, bool isSuccess = true)
    {
        _timeoutCts?.Cancel();
        AgentName = string.IsNullOrWhiteSpace(agent) ? AgentName : agent;
        StatusText = message;
        IsRunning = false;
        IsWaitingPermission = false;
        _pendingTcs = null;
        StateChanged?.Invoke();

        DispatchEvent?.Invoke(new IslandNotificationEvent
        {
            Id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(),
            Title = string.IsNullOrWhiteSpace(title) ? $"{AgentName} · Task Finished" : title,
            Message = message,
            Type = isSuccess ? IslandEventType.Success : IslandEventType.Error,
            Source = AgentName,
            IconName = isSuccess ? "check" : "error"
        });
    }
}
