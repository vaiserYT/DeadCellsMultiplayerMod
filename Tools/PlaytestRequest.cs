using System.Text.Json;

namespace DeadCellsMultiplayerMod.Tools;

// Both transports submit one command. The file can outlive its sender during a loading screen.
internal sealed record PlaytestRequest(string? id, string? command, long expiresAtMs, int? pid)
{
    internal static object Dispatch(string json, bool enabled, Func<string, object> execute)
    {
        string? requestId = null;
        object Failure(string error) => new { ok = false, id = requestId, error };
        try
        {
            var req = JsonSerializer.Deserialize<PlaytestRequest>(json);
            requestId = req?.id;
            if (!enabled) return Failure("DCCM_TEST_HARNESS=1 required");
            if (req?.pid != null && req.pid != Environment.ProcessId) return Failure("wrong process");
            var line = req?.command?.Trim();
            if (string.IsNullOrEmpty(line) || line.Length > 512 || line.IndexOfAny(['\r', '\n', '\0']) >= 0)
                return Failure("expected one command");
            if (req!.expiresAtMs != 0 && req.expiresAtMs <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                return Failure("command expired before execution");

            var result = execute(line);
            if (result is string message && (message == "ERR" || message.StartsWith("ERR ", StringComparison.Ordinal)))
                return Failure(message);
            return new { ok = true, id = requestId, data = result };
        }
        catch (Exception ex) { return Failure(ex.Message); }
    }
}

// The game thread and the HTTP timeout compete for a single claim. A timeout can cancel
// queued work, but must never suggest that an already running action is safe to repeat.
internal sealed class GameThreadRequest(Func<object?> action)
{
    private int _claimed;
    private readonly TaskCompletionSource<object?> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<object?> Completion => _completion.Task;

    internal bool TryCancel()
    {
        if (Interlocked.CompareExchange(ref _claimed, 1, 0) != 0) return false;
        return _completion.TrySetCanceled();
    }

    internal void Run()
    {
        if (Interlocked.CompareExchange(ref _claimed, 1, 0) != 0) return;
        try { _completion.SetResult(action()); }
        catch (Exception ex) { _completion.SetException(ex); }
    }
}
