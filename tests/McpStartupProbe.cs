#:sdk Microsoft.NET.Sdk.Web
#:project ../src/ChatCore/ChatCore.csproj
#:property CopilotSkipCliDownload=true
#:property TargetFramework=net10.0
#:property NuGetLockFilePath=$(MSBuildProjectDirectory)\packages.lock.json
#:property NoWarn=MCPSDK001
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
using ChatCore;
using Contracts;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

var scenario = args.SingleOrDefault() ?? "delayed";
if (scenario is not ("delayed" or "stable" or "empty" or "denied" or "assisted")) throw new ArgumentException("Unknown scenario.");
var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
await using var app = builder.Build();
app.Urls.Add("http://127.0.0.1:0");
var listRequests = 0;
var judgeRequests = new List<string>();
var judgeVerdict = "ALLOW";
Action? onJudge = null;
app.MapPost("/v1/chat/completions", async (HttpContext context) =>
{
    using var document = await JsonDocument.ParseAsync(context.Request.Body);
    judgeRequests.Add(document.RootElement.GetRawText());
    onJudge?.Invoke();
    var id = "chatcmpl-" + Guid.NewGuid().ToString("N");
    if (document.RootElement.TryGetProperty("stream", out var stream) && stream.GetBoolean())
    {
        context.Response.ContentType = "text/event-stream";
        foreach (var chunk in new object[] {
            new { id, @object = "chat.completion.chunk", created = 1, model = "gpt-4o",
                choices = new[] { new { index = 0, delta = new { role = "assistant", content = judgeVerdict }, finish_reason = (string?)null } } },
            new { id, @object = "chat.completion.chunk", created = 1, model = "gpt-4o",
                choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } } }
        }) await context.Response.WriteAsync("data: " + JsonSerializer.Serialize(chunk) + "\n\n");
        await context.Response.WriteAsync("data: [DONE]\n\n");
    }
    else await context.Response.WriteAsJsonAsync(new
    {
        id, @object = "chat.completion", created = 1, model = "gpt-4o",
        choices = new[] { new { index = 0, message = new { role = "assistant", content = judgeVerdict }, finish_reason = "stop" } },
        usage = new { prompt_tokens = 1, completion_tokens = 1, total_tokens = 2 }
    });
});
app.MapPost("/mcp", async (HttpContext context) =>
{
    using var document = await JsonDocument.ParseAsync(context.Request.Body);
    var root = document.RootElement;
    if (!root.TryGetProperty("id", out var id)) { context.Response.StatusCode = 202; return; }
    var method = root.GetProperty("method").GetString();
    var requestNumber = method == "tools/list" ? Interlocked.Increment(ref listRequests) : 0;
    if (scenario == "denied" && requestNumber > 1) { context.Response.StatusCode = 403; return; }
    var count = scenario == "empty" || (scenario == "delayed" && requestNumber == 1) ? 0 : 150;
    object result = method switch
    {
        "initialize" => new { protocolVersion = "2024-11-05", capabilities = new { tools = new { } }, serverInfo = new { name = "local-probe", version = "1.0" } },
        "tools/list" => new { tools = Enumerable.Range(0, count).Select(index => new { name = "probe_read_" + index, description = "Synthetic test tool", inputSchema = new { type = "object", properties = new { } } }).ToArray() },
        _ => throw new InvalidOperationException("Unexpected MCP method: " + method)
    };
    await context.Response.WriteAsJsonAsync(new { jsonrpc = "2.0", id, result });
});
await app.StartAsync();
var directory = Path.Combine(Path.GetTempPath(), "windbg-mcp-startup-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    Environment.SetEnvironmentVariable("COPILOT_HOME", directory);
    Environment.SetEnvironmentVariable("COPILOT_TELEMETRY_DISABLED", "true");
    foreach (var name in new[] { "GH_TOKEN", "GITHUB_TOKEN", "COPILOT_GITHUB_TOKEN", "COPILOT_CLI_PATH" })
        Environment.SetEnvironmentVariable(name, null);
    await using var runtime = new ChatRuntime();
    const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
    void Set(string name, object value) => typeof(ChatRuntime).GetField(name, flags)!.SetValue(runtime, value);
    var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourceFile())!, ".."));
    var core = Path.Combine(root, "artifacts", "package", "WinDbgCopilotChat", "core");
    typeof(ChatRuntime).GetMethod("ConfigureRuntimePath", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [core]);
    var client = new CopilotClient(new CopilotClientOptions
    {
        Mode = CopilotClientMode.CodingAgent,
        GitHub = new() { UseLoggedInUser = false },
        Runtime = RuntimeConnection.ForInProcess(baseDirectory: directory)
    });
    Set("_client", client);
    await client.StartAsync();
    long generation = 0;
    var askUser = typeof(ChatRuntime).GetMethod("AskUserAsync", flags)!;
    var definitions = new Dictionary<string, McpServerConfig>
    { ["local-probe"] = new McpHttpServerConfig { Url = app.Urls.Single() + "/mcp", Tools = ["*"], Timeout = 15000 } };
    var options = new CreateSessionOptions
    {
        SessionId = runtime.Snapshot.SessionId,
        Model = "local/probe",
        Inference = new()
        {
            Providers = [new Microsoft.Copilot.NamedProviderConfig { Name = "local", Type = "openai", BaseUrl = scenario == "assisted" ? app.Urls.Single() + "/v1" : "http://127.0.0.1:1", ApiKey = "unused-probe-key" }],
            Models = [
                new Microsoft.Copilot.ProviderModelConfig { Provider = "local", Id = "probe", ModelId = "gpt-4o",
                    Capabilities = new() { Supports = new() { ReasoningEffort = true } } },
                new Microsoft.Copilot.ProviderModelConfig { Provider = "local", Id = "text", ModelId = "gpt-4o",
                    Capabilities = new() { Supports = new() { ReasoningEffort = false } } }]
        },
        Interaction = new()
        {
            AskUserVariant = AskUserVariant.Elicitation,
            OnElicitationRequest = context => (Task<ElicitationResult>)askUser.Invoke(runtime, [generation, context])!
        },
        GitHub = new() { Capi = new() { Enabled = false }, FetchManagedSettings = false },
        WorkingDirectory = directory, ConfigDirectory = directory, EnableConfigDiscovery = false,
        Hooks = new() { EnableRepositoryHooks = false },
        Skills = new() { Enabled = false, DisabledSkills = ["*"] },
        Instructions = new() { SkipCustomInstructions = true },
        Extensions = new() { Enabled = false },
        State = new() { EnableCrossSessionStore = false, Memory = new Microsoft.Copilot.MemoryConfiguration { Enabled = false } },
        Mcp = new() { OauthTokenStorage = McpOAuthTokenStorageMode.InMemory, Servers = definitions },
        Tools = new() { AvailableTools = ["view"] },
        Permissions = new() { OnRequest = (_, _) => Task.FromResult<PermissionDecision>(PermissionDecision.Reject()) }
    };
    var debugger = new ProbeDebugger();
    if (scenario == "assisted")
    {
        Set("_debugger", debugger);
        var production = (CreateSessionOptions)typeof(ChatRuntime).GetMethod("Configure", flags)!
            .MakeGenericMethod(typeof(CreateSessionOptions)).Invoke(runtime, [new CreateSessionOptions()])!;
        options.Tools.Definitions = production.Tools.Definitions;
        options.Tools.AvailableTools = ["debugger_command", "debugger_target"];
        options.Hooks.Handlers = production.Hooks.Handlers;
        options.Permissions.OnRequest = production.Permissions.OnRequest;
        options.Permissions.Mode = PermissionMode.Manual;
    }
    var session = await client.CreateSessionAsync(options);
    Set("_session", session);
    Set("_mcpDefinitions", definitions);
    Set("_enabledServers", new HashSet<string>(["local-probe"]));
    Set("_selectedTools", new HashSet<string>(scenario == "assisted" ? ["debugger_command", "debugger_target"] : ["view"]));
    generation = (long)typeof(ChatRuntime).GetMethod("ResetMcpSessionState", flags)!.Invoke(runtime, null)!;
    var onEvent = typeof(ChatRuntime).GetMethod("OnSessionEvent", flags)!;
    var identity = runtime.Snapshot.SessionId;
    Set("_subscription", session.On<SessionEvent>(message => onEvent.Invoke(runtime, [generation, identity, message])));
    var lifecycle = (SemaphoreSlim)typeof(ChatRuntime).GetField("_lifecycle", flags)!.GetValue(runtime)!;
    await lifecycle.WaitAsync();
    try
    {
        Exception? failure = null;
        try { await ((Task)typeof(ChatRuntime).GetMethod("DiscoverSessionToolsAsync", flags)!.Invoke(runtime, null)!).WaitAsync(TimeSpan.FromSeconds(45)); }
        catch (Exception exception) { failure = exception; }
        var settings = runtime.Snapshot.ToolSettings!;
        var tools = settings.Tools.Where(tool => tool.Group == "local-probe").ToArray();
        if (scenario == "denied")
        {
            if (failure is null || settings.Error?.Contains("Could not retrieve tools from MCP server 'local-probe'") != true ||
                (bool)typeof(ChatRuntime).GetField("_toolConfigurationValid", flags)!.GetValue(runtime)!)
                throw new InvalidOperationException("Server rejection was not surfaced safely.", failure);
        }
        else
        {
            if (failure is not null) throw new InvalidOperationException("Startup discovery failed.", failure);
            if (tools.Length != (scenario == "empty" ? 0 : 150) || tools.Any(tool => tool.Selected))
                throw new InvalidOperationException("Startup discovery lost MCP tools or changed selection.");
            if (scenario == "empty" ? settings.Error?.Contains("returned no tools") != true : settings.Error is not null)
                throw new InvalidOperationException("Empty server result was not distinguished from discovery failure.");
        }
        await session.Rpc.Tools.InitializeAndValidateAsync();
        var active = await session.Rpc.Tools.GetCurrentMetadataAsync();
        if (active.Tools!.Any(tool => tool.McpServerName is not null)) throw new InvalidOperationException("MCP allowlist was not restored.");
        Console.WriteLine($"PASS: {scenario}; in-process runtime; picker tools={tools.Length}; no user credentials or external model calls; allowlist restored.");
    }

    finally { lifecycle.Release(); }
    if (scenario == "assisted")
    {
        Set("_busy", true);
        Set("_cancellation", new CancellationTokenSource());
        async Task<ApprovalRequest> Approval(Task execution, string kind)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (true)
            {
                if (runtime.Snapshot.Approvals.FirstOrDefault() is { } approval)
                {
                    if (approval.Kind != kind) throw new InvalidOperationException($"Expected {kind}, got {approval.Kind}: {approval.Text}; fields={JsonSerializer.Serialize(approval.Fields)}");
                    return approval;
                }
                if (execution.IsCompleted) { await execution; throw new InvalidOperationException("Tool completed without the expected approval."); }
                await Task.Delay(20, timeout.Token);
            }
        }
        var manualDenied = session.Rpc.Tools.ExecuteAsync("debugger_command", new { command = "r" }, toolCallId: "manual-denied");
        var manualExecution = await Approval(manualDenied, "permission");
        if (debugger.Executions != 0 || judgeRequests.Count != 0)
            throw new InvalidOperationException("Manual permissions did not wait for SDK approval.");
        runtime.ResolveApproval(identity, manualExecution.Id, false);
        await manualDenied.WaitAsync(TimeSpan.FromSeconds(15));
        if (debugger.Executions != 0) throw new InvalidOperationException("A denied SDK permission executed a command.");
        var manualApproved = session.Rpc.Tools.ExecuteAsync("debugger_command", new { command = "k" }, toolCallId: "manual-approved");
        manualExecution = await Approval(manualApproved, "permission");
        runtime.ResolveApproval(identity, manualExecution.Id, true);
        var manualShare = await Approval(manualApproved, "share");
        if (debugger.Executions != 1) throw new InvalidOperationException("Manual permissions prompted twice for execution or did not execute.");
        runtime.ResolveApproval(identity, manualShare.Id, false);
        var manualWithheld = JsonSerializer.Serialize(await manualApproved.WaitAsync(TimeSpan.FromSeconds(15)));
        if (!manualWithheld.Contains("User withheld debugger output.") || manualWithheld.Contains("SYNTHETIC DEBUGGER OUTPUT"))
            throw new InvalidOperationException("Manual output escaped sharing consent.");
        await runtime.SetModeAsync(ApprovalMode.ApproveAll);
        var allowAll = await session.Rpc.Tools.ExecuteAsync("debugger_command", new { command = "kb" }, toolCallId: "allow-all")
            .WaitAsync(TimeSpan.FromSeconds(15));
        if (debugger.Executions != 2 || runtime.Snapshot.Approvals.Length != 0 ||
            !JsonSerializer.Serialize(allowAll).Contains("SYNTHETIC DEBUGGER OUTPUT") || judgeRequests.Count != 0)
            throw new InvalidOperationException("Allow all did not use the SDK permission pipeline without extra prompts.");
        var baselineExecutions = debugger.Executions;
        await runtime.SetModeAsync(ApprovalMode.Assisted);
        var approved = session.Rpc.Tools.ExecuteAsync("debugger_command", new { command = "k" }, toolCallId: "assisted-approved");
        var share = await Approval(approved, "share");
        if (debugger.Executions != baselineExecutions + 1 || !share.RequiresIndividualApproval || judgeRequests.Count == 0 ||
            !judgeRequests.Last().Contains("Dump") || !judgeRequests.Last().Contains("windbg.target"))
            throw new InvalidOperationException("Assisted execution did not use target context and retain explicit output sharing.");
        await runtime.SetModeAsync(ApprovalMode.ApproveAll);
        if (approved.IsCompleted || runtime.Snapshot.Approvals.Single().Id != share.Id)
            throw new InvalidOperationException("Allow all bypassed Assisted output sharing.");
        runtime.ResolveApproval(identity, share.Id, false);
        var withheld = JsonSerializer.Serialize(await approved.WaitAsync(TimeSpan.FromSeconds(15)));
        if (!withheld.Contains("User withheld debugger output.") || withheld.Contains("SYNTHETIC DEBUGGER OUTPUT"))
            throw new InvalidOperationException("Debugger output escaped sharing consent: " + withheld);
        judgeVerdict = "DENY";
        await runtime.SetModeAsync(ApprovalMode.Assisted);
        var denied = session.Rpc.Tools.ExecuteAsync("debugger_command", new { command = "r" }, toolCallId: "assisted-denied");
        var manual = await Approval(denied, "permission");
        if (debugger.Executions != baselineExecutions + 1) throw new InvalidOperationException("A denied review executed a debugger command.");
        runtime.ResolveApproval(identity, manual.Id, false);
        await denied.WaitAsync(TimeSpan.FromSeconds(15));
        judgeVerdict = "ALLOW";
        debugger.Current = new(true, DebuggingMode.Unknown, "Unknown", "Stopped");
        var unknown = session.Rpc.Tools.ExecuteAsync("debugger_command", new { command = "kv" }, toolCallId: "assisted-unknown");
        var unknownApproval = await Approval(unknown, "permission");
        if (debugger.Executions != baselineExecutions + 1) throw new InvalidOperationException("An unknown target mode was automatically approved.");
        runtime.ResolveApproval(identity, unknownApproval.Id, true);
        var unknownShare = await Approval(unknown, "share");
        runtime.ResolveApproval(identity, unknownShare.Id, true);
        if (!JsonSerializer.Serialize(await unknown.WaitAsync(TimeSpan.FromSeconds(15))).Contains("SYNTHETIC DEBUGGER OUTPUT"))
            throw new InvalidOperationException("Explicit human approval did not permit sharing.");
        debugger.Current = new(true, DebuggingMode.Dump, "DumpUser", "Stopped");
        onJudge = () => debugger.Current = new(true, DebuggingMode.Live, "LiveUser", "Stopped");
        var changed = await session.Rpc.Tools.ExecuteAsync("debugger_command", new { command = "kb" }, toolCallId: "assisted-changed")
            .WaitAsync(TimeSpan.FromSeconds(20));
        if (debugger.Executions != baselineExecutions + 2 || !JsonSerializer.Serialize(changed).Contains("target state changed"))
            throw new InvalidOperationException("A changed target was not rejected.");
        Set("_busy", false);
        Console.WriteLine("PASS: native Manual/Allow all/Assisted permissions; loopback-only judge, single execution approval, target checks and explicit output sharing.");
    }
    if (scenario == "stable")
    {
        Set("_models", new ModelOption[] {
            new("local/probe", "Previous model", DefaultReasoningEffort: "low"),
            new("local/text", "Managed model") });
        Set("_model", "local/probe");
        var composed = await client.Rpc.ManagedSettings.ComposeAsync([
            new() { Source = ManagedSettingsChannel.Server,
                Settings = JsonSerializer.SerializeToElement(new { model = "local/text" }) }
        ]);
        if (composed.Diagnostics is { Count: > 0 } || composed.Values?.Model != "local/text")
            throw new InvalidOperationException("The native runtime did not resolve the synthetic managed model: " + JsonSerializer.Serialize(composed));
        var managedSettings = new ManagedSettingsResolveResult {
            Resolved = composed.Resolved, Values = composed.Values, Diagnostics = composed.Diagnostics,
            Layers = [], Meta = composed.Meta
        };
        var selection = ((string Model, string? ReasoningEffort, string? OrganizationDefaultModelId))typeof(ChatRuntime).GetMethod("SelectNewSessionModel", flags)!
            .Invoke(runtime, [managedSettings, "local/probe"])!;
        if (selection.OrganizationDefaultModelId != "local/text")
            throw new InvalidOperationException("The server default did not retain organization badge provenance.");
        options.SessionId = Guid.NewGuid().ToString("N");
        options.Model = selection.Model;
        options.Inference.ReasoningEffort = selection.ReasoningEffort;
        options.Policy.EnforceManagedModelDefaults = true;
        await using (var managedSession = await client.CreateSessionAsync(options))
        {
            var actual = await managedSession.Rpc.Model.GetCurrentAsync();
            if (actual.ModelId != "local/text" || actual.ReasoningEffort is not null || runtime.Snapshot.Model != "local/probe")
                throw new InvalidOperationException("The managed default was not selected independently for the new native session.");
        }
        Console.WriteLine("PASS: native managed-model composition and new-session default selection; no model requests or policy changes.");
        Set("_models", new ModelOption[] {
            new("local/probe", "Reasoning probe", ReasoningEfforts: ["low", "high"], DefaultReasoningEffort: "low"),
            new("local/text", "Text probe") });
        Set("_model", "local/probe");
        await runtime.SetReasoningEffortAsync("high");
        if ((await session.Rpc.Model.GetCurrentAsync()).ReasoningEffort != "high" || runtime.Snapshot.ReasoningEffort != "high")
            throw new InvalidOperationException("Reasoning effort was not applied to the native session.");
        await runtime.SetModelAsync("local/text");
        if (runtime.Snapshot.ReasoningEffort is not null || (await session.Rpc.Model.GetCurrentAsync()).ReasoningEffort is not null)
            throw new InvalidOperationException("The text-only model retained a reasoning selection.");
        await runtime.SetModelAsync("local/probe");
        if ((await session.Rpc.Model.GetCurrentAsync()).ReasoningEffort != "low" || runtime.Snapshot.ReasoningEffort != "low")
            throw new InvalidOperationException("Changing models did not restore the reasoning default.");
        Set("_busy", true);
        Set("_cancellation", new CancellationTokenSource());
        await runtime.SetModeAsync(ApprovalMode.ApproveAll);
        var presented = new TaskCompletionSource<UserQuestion>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnQuestion(ChatSnapshot snapshot)
        {
            if (snapshot.Questions?.FirstOrDefault() is { } question) presented.TrySetResult(question);
        }
        runtime.Changed += OnQuestion;
        try
        {
            var response = session.Ui.ElicitAsync(new ElicitationParams
            {
                Message = "Synthetic native form",
                RequestedSchema = new()
                {
                    Type = "object", Required = ["confirm"],
                    Properties = new Dictionary<string, object> { ["confirm"] = new { type = "boolean", @default = false } }
                }
            });
            var question = await presented.Task.WaitAsync(TimeSpan.FromSeconds(15));
            if (response.IsCompleted || !runtime.ResolveQuestion(identity, question.Id, "accept",
                new() { ["confirm"] = JsonSerializer.SerializeToElement(false) }))
                throw new InvalidOperationException("The native form was automatically answered or could not be resolved.");
            var result = await response.WaitAsync(TimeSpan.FromSeconds(15));
            if (result.Action != UIElicitationResponseAction.Accept || result.Content is null ||
                JsonSerializer.SerializeToElement(result.Content).GetProperty("confirm").GetBoolean())
                throw new InvalidOperationException("The native form did not preserve the typed false answer: " + JsonSerializer.Serialize(result));
            Console.WriteLine("PASS: native reasoning update/model reset and explicit typed elicitation in Approve all; no model requests.");
        }
        finally { runtime.Changed -= OnQuestion; Set("_busy", false); }
    }
}
finally
{
    await app.StopAsync();
    Directory.Delete(directory, true);
}

static string SourceFile([CallerFilePath] string path = "") => path;

sealed class ProbeDebugger : IDebuggerAdapter
{
    public TargetInfo Current { get; set; } = new(true, DebuggingMode.Dump, "DumpUser", "Stopped");
    public int Executions { get; private set; }
    public Task<TargetInfo> GetTargetAsync(CancellationToken cancellationToken) => Task.FromResult(Current);
    public Task<string> GetTargetDetailsAsync(CancellationToken cancellationToken) => Task.FromResult("Synthetic target metadata");
    public Task<string> ExecuteAsync(string command, TargetInfo expectedTarget, CancellationToken cancellationToken)
    {
        if (Current != expectedTarget) throw new InvalidOperationException("Target changed.");
        Executions++;
        return Task.FromResult("SYNTHETIC DEBUGGER OUTPUT");
    }
}