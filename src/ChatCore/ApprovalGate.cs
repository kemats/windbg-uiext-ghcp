using Contracts;

namespace ChatCore;

public sealed class ApprovalGate
{
    public sealed record Decision(bool Approved, bool Interactive);
    private readonly object _sync = new();
    private readonly Dictionary<string, (ApprovalRequest Request, TaskCompletionSource<Decision> Completion, bool AllowAutomatic)> _pending = [];
    public event Action? Changed;
    public ApprovalRequest[] Pending { get { lock (_sync) return _pending.Values.Select(item => item.Request).ToArray(); } }

    public async Task<bool> RequestAsync(string kind, string text, CancellationToken cancellationToken, bool allowAutomatic = true,
        ApprovalField[]? fields = null) =>
        (await RequestDecisionAsync(kind, text, cancellationToken, allowAutomatic, fields).ConfigureAwait(false)).Approved;

    public async Task<Decision> RequestDecisionAsync(string kind, string text, CancellationToken cancellationToken, bool allowAutomatic = true,
        ApprovalField[]? fields = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = new ApprovalRequest(Guid.NewGuid().ToString("N"), kind, text, fields, !allowAutomatic);
        var completion = new TaskCompletionSource<Decision>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync) _pending.Add(request.Id, (request, completion, allowAutomatic));
        using var registration = cancellationToken.Register(() => Resolve(request.Id, false, interactive: false));
        Changed?.Invoke();
        try { return await completion.Task.ConfigureAwait(false); }
        finally
        {
            lock (_sync) _pending.Remove(request.Id);
            Changed?.Invoke();
        }
    }

    public bool Resolve(string id, bool approved, bool interactive = true)
    {
        lock (_sync)
        {
            return _pending.Remove(id, out var item) && item.Completion.TrySetResult(new(approved, interactive));
        }
    }

    public void ApproveAutomatic()
    {
        lock (_sync)
        {
            foreach (var id in _pending.Where(item => item.Value.AllowAutomatic).Select(item => item.Key).ToArray())
                if (_pending.Remove(id, out var item)) item.Completion.TrySetResult(new(true, false));
        }
    }

    public void CancelAll()
    {
        lock (_sync)
        {
            foreach (var item in _pending.Values) item.Completion.TrySetResult(new(false, false));
            _pending.Clear();
        }
        Changed?.Invoke();
    }
}