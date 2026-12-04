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
if (scenario is not ("delayed" or "stable" or "empty" or "denied")) throw new ArgumentException("Unknown scenario.");
var builder = WebApplication.CreateSlimBuilder();
builder.Logging.ClearProviders();
await using var app = builder.Build();
app.Urls.Add("http://127.0.0.1:0");
var listRequests = 0;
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
    var session = await client.CreateSessionAsync(new CreateSessionOptions
    {
        SessionId = runtime.Snapshot.SessionId,
        Model = "local/probe",
        Inference = new()
        {
            Providers = [new Microsoft.Copilot.NamedProviderConfig { Name = "local", Type = "openai", BaseUrl = "http://127.0.0.1:1", ApiKey = "unused-probe-key" }],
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
    });
    Set("_session", session);
    Set("_mcpDefinitions", definitions);
    Set("_enabledServers", new HashSet<string>(["local-probe"]));
    Set("_selectedTools", new HashSet<string>(["view"]));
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
        Console.WriteLine($"PASS: {scenario}; in-process runtime; picker tools={tools.Length}; no synthetic events, user credentials, model calls or tool execution; allowlist restored.");
    }

    finally { lifecycle.Release(); }
    if (scenario == "stable")
    {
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
        runtime.SetMode(ApprovalMode.ApproveAll);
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