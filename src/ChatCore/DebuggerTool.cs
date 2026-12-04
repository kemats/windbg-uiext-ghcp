using Contracts;

namespace ChatCore;

public sealed class DebuggerTool(IDebuggerAdapter debugger, ApprovalGate approvals, Action<string>? showOutput = null,
    Func<ApprovalMode>? getMode = null, Action<Exception>? logFailure = null)
{
    public async Task<string> ExecuteAsync(string command, TargetInfo target, ApprovalMode mode, CancellationToken token)
    {
        if (!target.Available) return "No stopped debug target is available.";
        if (string.IsNullOrWhiteSpace(command) || command.Length > 4096 || command.Contains('\0')) return "Invalid debugger command.";
        var currentMode = getMode?.Invoke() ?? mode;
        var requireExplicitSharing = mode == ApprovalMode.Assisted || currentMode == ApprovalMode.Assisted;
        token.ThrowIfCancellationRequested();
        var currentTarget = await debugger.GetTargetAsync(token);
        if (!currentTarget.Available) return "No stopped debug target is available.";
        if (currentTarget != target)
        {
            logFailure?.Invoke(new InvalidOperationException("The debug target state changed after permission review."));
            return "The debug target state changed after permission review. Request the command again.";
        }
        target = currentTarget;
        string output;
        try { output = await debugger.ExecuteAsync(command, target, token); }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            logFailure?.Invoke(exception);
            return "Debugger command failed. Inspect the WinDbg command window locally for details.";
        }
        token.ThrowIfCancellationRequested();
        showOutput?.Invoke(output);
        currentMode = getMode?.Invoke() ?? mode;
        requireExplicitSharing |= currentMode == ApprovalMode.Assisted;
        if ((requireExplicitSharing || currentMode == ApprovalMode.AskEveryTime) &&
            !await approvals.RequestAsync("share", output, token, allowAutomatic: !requireExplicitSharing))
            return "User withheld debugger output.";
        token.ThrowIfCancellationRequested();
        return output;
    }

    public async Task<string> GetTargetDetailsAsync(ApprovalMode mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var details = await debugger.GetTargetDetailsAsync(token);
        showOutput?.Invoke(details);
        token.ThrowIfCancellationRequested();
        return details;
    }
}