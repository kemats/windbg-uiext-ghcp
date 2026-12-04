using System.Text.Json;
using Contracts;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace ChatCore;

public sealed partial class ChatRuntime
{
    private sealed record DebuggerReview(TargetInfo Target, string Command, ApprovalMode Mode);
    private readonly Dictionary<string, DebuggerReview> _debuggerReviews = new(StringComparer.Ordinal);

    private static PermissionMode SdkMode(ApprovalMode mode) => mode switch
    {
        ApprovalMode.AskEveryTime => PermissionMode.Manual,
        ApprovalMode.Assisted => PermissionMode.Assisted,
        ApprovalMode.ApproveAll => PermissionMode.AllowAll,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    private static ApprovalMode HostMode(PermissionMode mode) =>
        mode == PermissionMode.Manual ? ApprovalMode.AskEveryTime :
        mode == PermissionMode.Assisted ? ApprovalMode.Assisted :
        mode == PermissionMode.AllowAll ? ApprovalMode.ApproveAll :
        throw new InvalidOperationException("The SDK returned an unsupported permission mode.");

    public async Task SetModeAsync(ApprovalMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        await _lifecycle.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var session = _session;
            if (session is null)
            {
                if (mode == ApprovalMode.Assisted) throw new InvalidOperationException("Connect to Copilot before enabling Assisted permissions.");
                lock (_sync) _mode = mode;
                OnApprovalsChanged();
                return;
            }
            if (mode == ApprovalMode.Assisted)
                await UpdateAssistedContextAsync(session, CancellationToken.None);
            var result = await session.Rpc.Permissions.SetModeAsync(SdkMode(mode));
            lock (_sync) _mode = HostMode(result.Mode);
            OnApprovalsChanged();
            if (!result.Success || result.Mode != SdkMode(mode))
                throw new InvalidOperationException("The SDK did not enable the requested permission mode: " + (result.Reason ?? "unavailable for this session") + ".");
        }
        finally { _lifecycle.Release(); }
    }

    private async Task<TargetInfo> UpdateAssistedContextAsync(CopilotSession session, CancellationToken token)
    {
        var target = await (_debugger ?? throw new InvalidOperationException("Debugger state is unavailable.")).GetTargetAsync(token);
        token.ThrowIfCancellationRequested();
        var result = await session.Rpc.Permissions.ConfigureAsync(assistedApprovalContext: new()
        {
            Source = "windbg.target",
            Value = JsonSerializer.SerializeToElement(new
            {
                debuggingMode = target.Mode.ToString(), targetKind = target.Kind,
                executionState = target.State, stoppedTargetAvailable = target.Available
            })
        }, cancellationToken: token);
        if (!result.Success) throw new InvalidOperationException("The SDK could not update the debugger risk context.");
        lock (_sync) _target = target;
        return target;
    }

    private static string? DebuggerCommand(object? arguments)
    {
        var json = JsonSerializer.SerializeToElement(arguments);
        return json.ValueKind == JsonValueKind.Object && json.TryGetProperty("command", out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static bool RequiresHumanApproval(PermissionRequest request, PermissionInvocation invocation)
    {
        if (request.ManagedApprovalRequired != true) return false;
        if (invocation.AssistedApprovalAssessment is not AssistedApprovalAssessmentCompleted
            { Recommendation: var verdict } || verdict != AssistedApprovalCompletedRecommendation.Approve) return true;
        return (request, invocation.PromptRequest) switch
        {
            (PermissionRequestShell, PermissionPromptRequestCommands { ManagedApprovalRequired: false }) => false,
            (PermissionRequestRead, PermissionPromptRequestRead { ManagedApprovalRequired: false }) => false,
            (PermissionRequestWrite, PermissionPromptRequestWrite { ManagedApprovalRequired: false }) => false,
            (PermissionRequestUrl, PermissionPromptRequestUrl { ManagedApprovalRequired: false }) => false,
            (PermissionRequestWorkflow, PermissionPromptRequestWorkflow { ManagedApprovalRequired: false }) => false,
            _ => true
        };
    }

    private static bool RequestsSandboxBypass(PermissionRequest request) => request switch
    {
        PermissionRequestShell shell => shell.RequestSandboxBypass == true || shell.RequestSandboxPermissive == true,
        PermissionRequestRead read => read.RequestSandboxBypass == true,
        PermissionRequestWrite write => write.RequestSandboxBypass == true,
        PermissionRequestUrl url => url.RequestSandboxBypass == true,
        _ => false
    };

    private bool CanUseAssistedApproval(PermissionRequest request, PermissionInvocation invocation)
    {
        if (_mode != ApprovalMode.Assisted || RequiresHumanApproval(request, invocation) || RequestsSandboxBypass(request) ||
            invocation.AssistedApprovalAssessment is not AssistedApprovalAssessmentCompleted { Recommendation: var verdict } ||
            verdict != AssistedApprovalCompletedRecommendation.Approve) return false;
        if (request is not PermissionRequestCustomTool { ToolName: "debugger_command" } tool) return true;
        return tool.ToolCallId is { } id && _debuggerReviews.TryGetValue(id, out var review) &&
            review.Target.Available && review.Target.Mode != DebuggingMode.Unknown &&
            review.Command == DebuggerCommand(tool.Args);
    }

    private static PermissionDecisionContext HumanPermissionContext() => new()
    {
        Outcome = PermissionDecisionOutcome.PromptedUser,
        Source = PermissionDecisionSource.HumanResponse,
        ResponseCapability = PermissionResponseCapability.Interactive,
        Surface = PermissionDecisionSurface.Sdk
    };

    private static ApprovalField[] AssistedFields(PermissionInvocation invocation) => invocation.AssistedApprovalAssessment switch
    {
        AssistedApprovalAssessmentCompleted review => [
            new("Assisted review", review.Recommendation == AssistedApprovalCompletedRecommendation.Approve
                ? "The model recommended approval; host or policy confirmation is still required." : "Your approval is required."),
            new("Review explanation", review.Rationale ?? "No explanation was provided.")],
        AssistedApprovalAssessmentFailed failure => [new("Assisted review", "Review unavailable: " + failure.Reason + ". " + failure.Message)],
        AssistedApprovalAssessmentExcluded excluded => [new("Assisted review", "Automatic approval excluded: " + excluded.Reason)],
        _ => [new("Assisted review", "No usable safety review is available. Your approval is required.")]
    };
}
