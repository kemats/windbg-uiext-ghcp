using ChatCore;
using Contracts;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using Copilot = Microsoft.Copilot;
using Rpc = Microsoft.Copilot.Rpc;
using Xunit;

public sealed class ApprovalTests
{
    private static readonly TargetInfo Target = new(true);

    #pragma warning disable MCPSDK001
    [Theory]
    [InlineData("managed", "high", "requested", "previous", "managed", "high")]
    [InlineData("managed", null, "requested", "previous", "managed", "low")]
    [InlineData(null, "high", "requested", "previous", "requested", "medium")]
    [InlineData(null, null, null, "previous", "previous", "low")]
    [InlineData(null, null, null, null, "auto", null)]
    public async Task NewSessionsPreferManagedModelsAndTheirEffortWithoutChangingExistingSelection(
        string? managed, string? managedEffort, string? requested, string? previous, string expected, string? expectedEffort)
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ChatRuntime).GetField("_model", flags)!.SetValue(runtime, previous);
        typeof(ChatRuntime).GetField("_reasoningEffort", flags)!.SetValue(runtime, "high");
        typeof(ChatRuntime).GetField("_models", flags)!.SetValue(runtime, new ModelOption[] {
            new("managed", "Managed", DefaultReasoningEffort: "low"),
            new("requested", "Requested", DefaultReasoningEffort: "medium"),
            new("previous", "Previous", DefaultReasoningEffort: "low")
        });
        var settings = System.Text.Json.JsonSerializer.Deserialize<Rpc.ManagedSettingsResolveResult>(
            System.Text.Json.JsonSerializer.Serialize(new {
                resolved = new { failClosed = false }, diagnostics = Array.Empty<object>(),
                values = new { model = managed, effortLevel = managedEffort }
            }))!;
        var result = Assert.IsType<(string Model, string? ReasoningEffort, string? OrganizationDefaultModelId)>(
            typeof(ChatRuntime).GetMethod("SelectNewSessionModel", flags)!.Invoke(runtime, [settings, requested]));
        Assert.Equal(expected, result.Model);
        Assert.Equal(expectedEffort, result.ReasoningEffort);
        Assert.Equal(previous, runtime.Snapshot.Model);
        Assert.Equal("high", runtime.Snapshot.ReasoningEffort);
    }

    [Theory]
    [InlineData("server", "managed", "managed")]
    [InlineData("device", "managed", null)]
    [InlineData("policyHelper", "managed", null)]
    [InlineData("unknown", "managed", null)]
    [InlineData(null, "managed", null)]
    [InlineData("server", null, null)]
    public async Task OrganizationDefaultBadgeRequiresServerProvenance(string? source, string? model, string? expected)
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var settings = System.Text.Json.JsonSerializer.Deserialize<Rpc.ManagedSettingsResolveResult>(
            System.Text.Json.JsonSerializer.Serialize(new {
                resolved = new { failClosed = false }, diagnostics = Array.Empty<object>(),
                values = new { model }, meta = new { model = new { source, overridable = true } }
            }))!;
        var result = Assert.IsType<(string Model, string? ReasoningEffort, string? OrganizationDefaultModelId)>(
            typeof(ChatRuntime).GetMethod("SelectNewSessionModel", flags)!.Invoke(runtime, [settings, "previous"]));
        Assert.Equal(expected, result.OrganizationDefaultModelId);
    }

    [Theory]
    [InlineData("""{"resolved":{"failClosed":true},"diagnostics":[],"values":{}}""")]
    [InlineData("""{"resolved":{"failClosed":false},"diagnostics":[{"message":"Policy refresh failed; cached settings retained.","severity":"warning"}],"values":{"model":"managed"}}""")]
    [InlineData("""{"resolved":{"failClosed":false},"diagnostics":[],"values":{"model":" "}}""")]
    public async Task UnreliableManagedModelSettingsDoNotSilentlyFallBack(string json)
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var settings = System.Text.Json.JsonSerializer.Deserialize<Rpc.ManagedSettingsResolveResult>(json)!;
        var error = Assert.Throws<System.Reflection.TargetInvocationException>(() =>
            typeof(ChatRuntime).GetMethod("SelectNewSessionModel", flags)!.Invoke(runtime, [settings, "previous"]));
        Assert.IsType<InvalidOperationException>(error.InnerException);
    }

    [Theory]
    [InlineData(null, true, false, true)]
    [InlineData("*", true, false, true)]
    [InlineData("read", true, false, true)]
    [InlineData("other", true, false, false)]
    [InlineData("", true, false, false)]
    [InlineData("*", false, false, false)]
    [InlineData("*", true, true, false)]
    public async Task McpCatalogDetectsMissingToolsWithoutIgnoringConfiguredFilters(string? filter, bool enabled, bool present, bool expected)
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var definitions = (Dictionary<string, Microsoft.Copilot.McpServerConfig>)typeof(ChatRuntime).GetField("_mcpDefinitions", flags)!.GetValue(runtime)!;
        definitions["server"] = new Microsoft.Copilot.McpHttpServerConfig { Url = "https://example.com/mcp", Tools = filter is null ? null : filter.Length == 0 ? [] : [filter] };
        if (enabled) ((HashSet<string>)typeof(ChatRuntime).GetField("_enabledServers", flags)!.GetValue(runtime)!).Add("server");
        var metadata = new List<Microsoft.Copilot.Rpc.CurrentToolMetadata>();
        if (present) metadata.Add(new() { Name = "server-read", McpServerName = "server", McpToolName = "read" });
        var missing = Assert.IsType<string[]>(typeof(ChatRuntime).GetMethod("FindMissingMcpServers", flags)!.Invoke(runtime,
            [metadata, new Dictionary<string, string[]> { ["server"] = ["read"], ["unknown"] = ["read"] }]));
        Assert.Equal(expected ? ["server"] : Array.Empty<string>(), missing);
    }
    #pragma warning restore MCPSDK001

    #pragma warning disable MCPSDK001
    [Fact]
    public async Task QuestionFormsValidateTypedAnswersAndKeepInvalidResponsesPending()
    {
        static System.Text.Json.JsonElement Json(string value) => System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(value);
        var gate = new QuestionGate();
        using var cancellation = new CancellationTokenSource();
        var pending = gate.RequestAsync(new Microsoft.Copilot.ElicitationContext
        {
            Message = "Choose investigation settings",
            RequestedSchema = new()
            {
                Type = "object", Required = ["focus", "depth", "frames", "symbols"],
                Properties = new Dictionary<string, object>
                {
                    ["focus"] = Json("""{"type":"string","minLength":1,"maxLength":1}"""),
                    ["depth"] = Json("""{"oneOf":[{"const":"brief","title":"Brief"},{"const":"full","title":"Detailed"}]}"""),
                    ["frames"] = Json("""{"type":"integer","minimum":1,"maximum":50,"default":10}"""),
                    ["symbols"] = Json("""{"type":"boolean","default":false}"""),
                    ["areas"] = Json("""{"type":"array","minItems":1,"maxItems":2,"items":{"anyOf":[{"const":"stack","title":"Stack"},{"const":"threads","title":"Threads"}]}}""")
                }
            }
        }, cancellation.Token);
        var question = Assert.Single(gate.Pending);
        Assert.Equal("Detailed", question.Fields.Single(field => field.Name == "depth").Choices![1].Title);
        var values = new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["focus"] = Json("\"\\ud83d\\udd0d\""), ["depth"] = Json("\"full\""), ["frames"] = Json("5"), ["symbols"] = Json("false")
        };
        foreach (var invalid in new[] { "0", "51", "1.5", "\"5\"" })
        {
            values["frames"] = Json(invalid);
            Assert.Throws<ArgumentException>(() => gate.Resolve(question.Id, "accept", values));
            Assert.Single(gate.Pending);
        }
        values["frames"] = Json("5");
        values["areas"] = Json("""["stack","stack"]""");
        Assert.Throws<ArgumentException>(() => gate.Resolve(question.Id, "accept", values));
        values["areas"] = Json("""["unknown"]""");
        Assert.Throws<ArgumentException>(() => gate.Resolve(question.Id, "accept", values));
        values.Remove("areas");
        values["unexpected"] = Json("true");
        Assert.Throws<ArgumentException>(() => gate.Resolve(question.Id, "accept", values));
        values.Remove("unexpected");
        values.Remove("focus");
        Assert.Throws<ArgumentException>(() => gate.Resolve(question.Id, "accept", values));
        values["focus"] = Json("\"\\ud83d\\udd0d\"");
        Assert.True(gate.Resolve(question.Id, "accept", values));
        var response = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Microsoft.Copilot.Rpc.UIElicitationResponseAction.Accept, response.Action);
        Assert.False(Assert.IsType<System.Text.Json.JsonElement>(response.Content!["symbols"]).GetBoolean());
        Assert.Equal(Microsoft.Copilot.PermissionDecisionSource.HumanResponse, response.DecisionContext!.Source);
        Assert.Contains("prompted_user", System.Text.Json.JsonSerializer.Serialize(response.DecisionContext));
        Assert.Empty(gate.Pending);
        Assert.False(gate.Resolve(question.Id, "accept", values));
    }

    [Theory]
    [InlineData("""{"type":"object"}""")]
    [InlineData("""{"type":"string","pattern":"^a"}""")]
    [InlineData("""{"type":"number","minimum":10,"maximum":1}""")]
    [InlineData("""{"type":"array","items":{"type":"number"}}""")]
    public async Task QuestionFormsRejectUnsupportedConstraintsInsteadOfWeakeningThem(string schema)
    {
        var gate = new QuestionGate();
        await Assert.ThrowsAsync<NotSupportedException>(() => gate.RequestAsync(new()
        {
            Message = "Invalid form",
            RequestedSchema = new()
            {
                Type = "object", Properties = new Dictionary<string, object>
                { ["field"] = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(schema) }
            }
        }, CancellationToken.None));
        Assert.Empty(gate.Pending);
    }

    [Fact]
    public async Task RuntimeQuestionsRespectSessionGenerationCancellationAndApproveAll()
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var config = (Microsoft.Copilot.CreateSessionOptions)typeof(ChatRuntime).GetMethod("Configure", flags)!
            .MakeGenericMethod(typeof(Microsoft.Copilot.CreateSessionOptions)).Invoke(runtime, [new Microsoft.Copilot.CreateSessionOptions()])!;
        Assert.Equal(Microsoft.Copilot.AskUserVariant.Elicitation, config.Interaction.AskUserVariant);
        var context = new Microsoft.Copilot.ElicitationContext
        {
            SessionId = runtime.Snapshot.SessionId, Message = "Confirm settings", RequestedSchema = new() { Type = "object", Properties = new Dictionary<string, object>() }
        };
        var handler = config.Interaction.OnElicitationRequest!;
        Assert.Equal(Microsoft.Copilot.Rpc.UIElicitationResponseAction.Cancel, (await handler(context)).Action);
        var cancellation = new CancellationTokenSource();
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        typeof(ChatRuntime).GetField("_cancellation", flags)!.SetValue(runtime, cancellation);
        await runtime.SetModeAsync(ApprovalMode.ApproveAll);
        var pending = handler(context);
        var question = Assert.Single(runtime.Snapshot.Questions!);
        Assert.False(pending.IsCompleted);
        Assert.False(runtime.ResolveQuestion("another-session", question.Id, "accept", []));
        Assert.True(runtime.ResolveQuestion(runtime.Snapshot.SessionId, question.Id, "decline", null));
        Assert.Equal(Microsoft.Copilot.Rpc.UIElicitationResponseAction.Decline, (await pending).Action);
        pending = handler(context);
        await runtime.CancelAsync();
        var cancelled = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(Microsoft.Copilot.Rpc.UIElicitationResponseAction.Cancel, cancelled.Action);
        Assert.Null(cancelled.DecisionContext);
        Assert.Empty(runtime.Snapshot.Questions!);
        cancellation.Dispose();
        typeof(ChatRuntime).GetField("_cancellation", flags)!.SetValue(runtime, new CancellationTokenSource());
        typeof(ChatRuntime).GetField("_sessionEventGeneration", flags)!.SetValue(runtime, 1L);
        Assert.Equal(Microsoft.Copilot.Rpc.UIElicitationResponseAction.Cancel, (await handler(context)).Action);
    }

    [Fact]
    public async Task UnsupportedUrlQuestionIsVisibleAndCancelledWithoutOpeningBrowser()
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var cancellation = new CancellationTokenSource();
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        typeof(ChatRuntime).GetField("_cancellation", flags)!.SetValue(runtime, cancellation);
        var handler = typeof(ChatRuntime).GetMethod("AskUserAsync", flags)!;
        var response = await (Task<Microsoft.Copilot.ElicitationResult>)handler.Invoke(runtime, [0L, new Microsoft.Copilot.ElicitationContext
        {
            SessionId = runtime.Snapshot.SessionId, Message = "Open browser", Mode = Microsoft.Copilot.ElicitationRequestedMode.Url,
            Url = "https://example.com/never-opened"
        }])!;
        Assert.Equal(Microsoft.Copilot.Rpc.UIElicitationResponseAction.Cancel, response.Action);
        Assert.Contains("URL-based questions are not supported", runtime.Snapshot.Error);
        Assert.Empty(runtime.Snapshot.Questions!);
    }
    #pragma warning restore MCPSDK001

    [Theory]
    [InlineData("unknown")]
    [InlineData("disabled")]
    [InlineData("stdio")]
    [InlineData("busy")]
    [InlineData("disconnected")]
    public async Task McpReauthenticationRejectsInvalidRequestsBeforeRpc(string scenario)
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        if (scenario != "disconnected")
            typeof(ChatRuntime).GetField("_client", flags)!.SetValue(runtime, new Microsoft.Copilot.CopilotClient(new Microsoft.Copilot.CopilotClientOptions { Mode = Microsoft.Copilot.CopilotClientMode.CodingAgent }));
        var definitions = (Dictionary<string, Microsoft.Copilot.McpServerConfig>)typeof(ChatRuntime).GetField("_mcpDefinitions", flags)!.GetValue(runtime)!;
        if (scenario != "unknown") definitions["server"] = scenario == "stdio"
            ? new Microsoft.Copilot.McpStdioServerConfig { Command = "unused" }
            : new Microsoft.Copilot.McpHttpServerConfig { Url = "https://example.com/mcp" };
        if (scenario != "disabled") ((HashSet<string>)typeof(ChatRuntime).GetField("_enabledServers", flags)!.GetValue(runtime)!).Add("server");
        typeof(ChatRuntime).GetMethod("ResetMcpSessionState", flags)!.Invoke(runtime, null);
        if (scenario == "busy") typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        if (scenario is "busy" or "disconnected") await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.AuthenticateMcpAsync("server", true));
        else await Assert.ThrowsAsync<ArgumentException>(() => runtime.AuthenticateMcpAsync("server", true));
    }

    [Fact]
    public async Task McpReconnectRejectsStaleConnectionAndCoalescesRefreshRequests()
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var definitions = (Dictionary<string, Microsoft.Copilot.McpServerConfig>)typeof(ChatRuntime).GetField("_mcpDefinitions", flags)!.GetValue(runtime)!;
        definitions["server"] = new Microsoft.Copilot.McpHttpServerConfig { Url = "https://example.com/mcp" };
        ((HashSet<string>)typeof(ChatRuntime).GetField("_enabledServers", flags)!.GetValue(runtime)!).Add("server");
        var reset = typeof(ChatRuntime).GetMethod("ResetMcpSessionState", flags)!;
        var onEvent = typeof(ChatRuntime).GetMethod("OnSessionEvent", flags)!;
        var refresh = typeof(ChatRuntime).GetField("_mcpRefreshRequested", flags)!;
        var identity = runtime.Snapshot.SessionId;
        void Emit(long generation, string status) => onEvent.Invoke(runtime, [generation, identity,
            new Microsoft.Copilot.SessionMcpServerStatusChangedEvent { Data = new() { ServerName = "server", Status = new(status) } }]);
        var oldGeneration = (long)reset.Invoke(runtime, null)!;
        Emit(oldGeneration, "connected");
        Assert.True((bool)refresh.GetValue(runtime)!);
        refresh.SetValue(runtime, false);
        Emit(oldGeneration, "connected");
        Assert.False((bool)refresh.GetValue(runtime)!);
        var generation = (long)reset.Invoke(runtime, null)!;
        Emit(oldGeneration, "connected");
        Assert.Equal("pending", Assert.Single(runtime.Snapshot.ToolSettings!.Servers).Status);
        Assert.False((bool)refresh.GetValue(runtime)!);
        Emit(generation, "needs-auth");
        Assert.True(Assert.Single(runtime.Snapshot.ToolSettings!.Servers).CanAuthenticate);
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        var sessionField = typeof(ChatRuntime).GetField("_session", flags)!;
        var session = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Microsoft.Copilot.CopilotSession));
        GC.SuppressFinalize(session);
        sessionField.SetValue(runtime, session);
        try
        {
            Emit(generation, "connected");
            Assert.True((bool)refresh.GetValue(runtime)!);
            Assert.Null(typeof(ChatRuntime).GetField("_mcpRefreshTask", flags)!.GetValue(runtime));
        }
        finally { sessionField.SetValue(runtime, null); }
        refresh.SetValue(runtime, false);
        Emit(generation, "pending");
        Emit(generation, "connected");
        Assert.True((bool)refresh.GetValue(runtime)!);
        Assert.Empty(runtime.Snapshot.Messages);
    }

    [Fact]
    public async Task McpStatusEventsUpdateIdlePickerWithoutStartingAuthentication()
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var definitions = (Dictionary<string, Microsoft.Copilot.McpServerConfig>)typeof(ChatRuntime).GetField("_mcpDefinitions", flags)!.GetValue(runtime)!;
        definitions["server"] = new Microsoft.Copilot.McpHttpServerConfig { Url = "https://example.com/mcp" };
        var enabled = (HashSet<string>)typeof(ChatRuntime).GetField("_enabledServers", flags)!.GetValue(runtime)!;
        enabled.Add("server");
        var onEvent = typeof(ChatRuntime).GetMethod("OnEvent", flags)!;
        var applySnapshot = typeof(ChatRuntime).GetMethod("ApplyMcpStatusSnapshot", flags)!;
        var statusVersion = typeof(ChatRuntime).GetField("_mcpStatusVersion", flags)!;
        var identity = runtime.Snapshot.SessionId;
        var publications = 0;
        runtime.Changed += _ => publications++;
        void Status(string status, string? session = null, string server = "server") => onEvent.Invoke(runtime, [session ?? identity,
            new Microsoft.Copilot.SessionMcpServerStatusChangedEvent { Data = new() { ServerName = server, Status = new(status) } }]);
        Status("pending");
        Assert.Equal("pending", Assert.Single(runtime.Snapshot.ToolSettings!.Servers).Status);
        Assert.False(runtime.Snapshot.Busy);
        var requestedAtVersion = (long)statusVersion.GetValue(runtime)!;
        Status("needs-auth");
        applySnapshot.Invoke(runtime, [new Dictionary<string, string> { ["server"] = "pending" }, requestedAtVersion]);
        Assert.True(Assert.Single(runtime.Snapshot.ToolSettings!.Servers).CanAuthenticate);
        Status("connected", "old-session");
        Assert.Equal("needs-auth", Assert.Single(runtime.Snapshot.ToolSettings!.Servers).Status);
        Status("connected");
        Assert.False(Assert.Single(runtime.Snapshot.ToolSettings!.Servers).CanAuthenticate);
        onEvent.Invoke(runtime, [identity, new Microsoft.Copilot.McpOauthRequiredEvent
        { Data = new() { Reason = new("missing-credentials"), RequestId = "request", ServerName = "server", ServerUrl = "https://example.com/mcp" } }]);
        Assert.True(Assert.Single(runtime.Snapshot.ToolSettings!.Servers).CanAuthenticate);
        Status("failed", server: "unknown");
        Assert.Single(runtime.Snapshot.ToolSettings!.Servers);
        enabled.Clear();
        Status("pending");
        Assert.Equal("needs-auth", Assert.Single(runtime.Snapshot.ToolSettings!.Servers).Status);
        applySnapshot.Invoke(runtime, [new Dictionary<string, string> { ["server"] = "pending" }, requestedAtVersion]);
        Assert.Equal("disabled", Assert.Single(runtime.Snapshot.ToolSettings!.Servers).Status);
        Assert.False(Assert.Single(runtime.Snapshot.ToolSettings!.Servers).CanAuthenticate);
        enabled.Add("server");
        applySnapshot.Invoke(runtime, [new Dictionary<string, string> { ["server"] = "connected" }, (long)statusVersion.GetValue(runtime)!]);
        Assert.Equal("connected", Assert.Single(runtime.Snapshot.ToolSettings!.Servers).Status);
        Assert.True(publications >= 4);
        Assert.Empty(runtime.Snapshot.Messages);
    }

    [Fact]
    public async Task McpStatusTransitionsAreLoggedWithoutServerConfigurationValues()
    {
        var log = new RecordingLogSink();
        await using var runtime = new ChatRuntime(log);
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var definitions = (Dictionary<string, Microsoft.Copilot.McpServerConfig>)typeof(ChatRuntime).GetField("_mcpDefinitions", flags)!.GetValue(runtime)!;
        definitions["server"] = new Microsoft.Copilot.McpHttpServerConfig
        {
            Url = "https://secret.example/mcp",
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer secret" }
        };
        ((HashSet<string>)typeof(ChatRuntime).GetField("_enabledServers", flags)!.GetValue(runtime)!).Add("server");
        typeof(ChatRuntime).GetMethod("ResetMcpSessionState", flags)!.Invoke(runtime, null);
        typeof(ChatRuntime).GetMethod("UpdateMcpStatus", flags)!.Invoke(runtime, ["server", "needs-auth"]);

        Assert.Contains(log.Entries, entry => entry.Level == ChatLogLevel.Information
            && entry.Message.Contains("server status changed from pending to needs-auth", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Entries, entry => entry.Message.Contains("secret.example", StringComparison.Ordinal)
            || entry.Message.Contains("Bearer secret", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("needs-auth", true, true, true)]
    [InlineData("connected", true, true, false)]
    [InlineData("pending", true, true, false)]
    [InlineData("failed", true, true, false)]
    [InlineData("not_configured", true, true, false)]
    [InlineData("disabled", false, true, false)]
    [InlineData("needs-auth", false, true, false)]
    [InlineData("needs-auth", true, false, false)]
    public void McpSignInIsAvailableOnlyWhenAuthenticationIsRequired(string status, bool enabled, bool http, bool expected)
    {
        Microsoft.Copilot.McpServerConfig definition = http
            ? new Microsoft.Copilot.McpHttpServerConfig { Url = "https://example.com/mcp" }
            : new Microsoft.Copilot.McpStdioServerConfig { Command = "unused" };
        var method = typeof(ChatRuntime).GetMethod("CreateMcpOption", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var option = Assert.IsType<McpOption>(method.Invoke(null, ["server", enabled, status, definition]));
        Assert.Equal(expected, option.CanAuthenticate);
        Assert.Equal(enabled && http, option.CanReauthenticate);
        Assert.Equal(status, option.Status);
        Assert.Equal(enabled, option.Enabled);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("disabled")]
    [InlineData("stdio")]
    [InlineData("busy")]
    [InlineData("disconnected")]
    [InlineData("connected")]
    public async Task McpAuthenticationRejectsInvalidRequestsBeforeRpc(string scenario)
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        if (scenario != "disconnected")
            typeof(ChatRuntime).GetField("_client", flags)!.SetValue(runtime, new Microsoft.Copilot.CopilotClient(new Microsoft.Copilot.CopilotClientOptions { Mode = Microsoft.Copilot.CopilotClientMode.CodingAgent }));
        var definitions = (Dictionary<string, Microsoft.Copilot.McpServerConfig>)typeof(ChatRuntime).GetField("_mcpDefinitions", flags)!.GetValue(runtime)!;
        if (scenario != "unknown") definitions["server"] = scenario == "stdio"
            ? new Microsoft.Copilot.McpStdioServerConfig { Command = "unused" }
            : new Microsoft.Copilot.McpHttpServerConfig { Url = "https://example.com/mcp" };
        if (scenario != "disabled") ((HashSet<string>)typeof(ChatRuntime).GetField("_enabledServers", flags)!.GetValue(runtime)!).Add("server");
        if (scenario == "busy") typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        if (scenario is "busy" or "disconnected") await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.AuthenticateMcpAsync("server"));
        else await Assert.ThrowsAsync<ArgumentException>(() => runtime.AuthenticateMcpAsync("server"));
    }

    [Theory]
    [InlineData("https://login.microsoftonline.com/common/oauth2/v2.0/authorize?state=test", true)]
    [InlineData("http://login.example.com/authorize", false)]
    [InlineData("file:///C:/test.exe", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("https://user:password@example.com/", false)]
    [InlineData("https://example.com/\n", false)]
    public void McpAuthenticationOpensOnlySafeHttpsUrls(string url, bool allowed)
    {
        var method = typeof(WinDbgChatView.ChatPane).GetMethod("CreateMcpAuthenticationStartInfo",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        if (!allowed)
        {
            var failure = Assert.Throws<System.Reflection.TargetInvocationException>(() => method.Invoke(null, [url]));
            Assert.IsType<ArgumentException>(failure.InnerException);
            return;
        }
        var start = Assert.IsType<System.Diagnostics.ProcessStartInfo>(method.Invoke(null, [url]));
        Assert.True(start.UseShellExecute);
        Assert.Equal(url, start.FileName);
        Assert.Empty(start.ArgumentList);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"servers\":{}}")]
    [InlineData("{ invalid JSON being edited")]
    public void McpEditorCreatesMissingFileAndPreservesExistingContents(string? existing)
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mcp editor & test " + Guid.NewGuid().ToString("N"));
        var path = System.IO.Path.Combine(directory, "settings", "mcp.json");
        try
        {
            if (existing is not null)
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                System.IO.File.WriteAllText(path, existing);
            }
            var method = typeof(WinDbgChatView.ChatPane).GetMethod("CreateMcpEditorStartInfo",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var start = Assert.IsType<System.Diagnostics.ProcessStartInfo>(method.Invoke(null, [path]));
            Assert.Equal(path, start.FileName);
            Assert.True(start.UseShellExecute);
            Assert.Equal("open", start.Verb);
            Assert.Empty(start.Arguments);
            Assert.Empty(start.ArgumentList);
            if (existing is not null) Assert.Equal(existing, System.IO.File.ReadAllText(path));
            else Assert.Empty(ToolConfiguration.Load(path));
            var contents = System.IO.File.ReadAllText(path);
            method.Invoke(null, [path]);
            Assert.Equal(contents, System.IO.File.ReadAllText(path));
        }
        finally { if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, true); }
    }

    [Fact]
    public void BrowserReportRendersSafeSemanticHtml()
    {
        var method = typeof(WinDbgChatView.ChatPane).GetMethod("CreateReportHtml",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var markdown = "# 結果\n\n**停止中**です。\n\n- First\n- Second\n\n```text\nk\n```\n\n```mermaid\ngraph TD; A-->B\n```\n\n[unsafe](javascript:alert(1))\n\n<script>alert('x')</script>";
        const string diagram = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 20 10\"><text x=\"1\" y=\"8\">A</text></svg>";
        var html = Assert.IsType<string>(method.Invoke(null, [markdown, new[] { diagram }, false]));
        Assert.Contains("<html lang=\"ja\">", html);
        Assert.Contains("<article id=\"immersive-reader-content\" lang=\"ja\">", html);
        Assert.Contains("<h1", html);
        Assert.Contains(">結果</h1>", html);
        Assert.Contains("<strong>停止中</strong>", html);
        Assert.Contains("<ul>", html);
        Assert.Contains("<pre><code class=\"language-text\">k", html);
        Assert.Contains("<figure class=\"diagram\"", html);
        Assert.Contains("<img src=\"data:image/svg+xml;base64,", html);
        Assert.Contains("alt=\"Mermaid diagram\"", html);
        Assert.DoesNotContain("<svg", html);
        var encodedStart = html.IndexOf("data:image/svg+xml;base64,", StringComparison.Ordinal) + "data:image/svg+xml;base64,".Length;
        var encodedEnd = html.IndexOf('"', encodedStart);
        var decodedDiagram = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(html[encodedStart..encodedEnd]));
        Assert.Contains("<svg xmlns=\"http://www.w3.org/2000/svg\"", decodedDiagram);
        Assert.Contains("viewBox=\"0 0 20 10\"", decodedDiagram);
        Assert.DoesNotContain("language-mermaid", html);
        Assert.DoesNotContain("<script>alert", html);
        Assert.DoesNotContain("href=\"javascript:", html);
        Assert.Contains("default-src 'none'", html);

        var readerHtml = Assert.IsType<string>(method.Invoke(null, [markdown, new[] { diagram }, true]));
        Assert.Contains("<pre aria-hidden=\"true\"><code class=\"language-text\">k", readerHtml);
        Assert.DoesNotContain("class=\"code-image\"", readerHtml);
        Assert.DoesNotContain("<pre aria-hidden=\"true\">", html);
    }

    [Fact]
    public void BrowserReportRejectsActiveDiagramContent()
    {
        var method = typeof(WinDbgChatView.ChatPane).GetMethod("CreateReportHtml",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var failure = Assert.Throws<System.Reflection.TargetInvocationException>(() => method.Invoke(null,
            ["```mermaid\ngraph TD; A-->B\n```", new[] { "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>" }, false]));
        Assert.IsType<ArgumentException>(failure.InnerException);
    }

    [Fact]
    public async Task BrowserReportHostServesOnlyUnguessableLoopbackUrls()
    {
        var hostType = typeof(WinDbgChatView.ChatPane).Assembly.GetType("WinDbgChatView.BrowserReportHost", true)!;
        using var host = Assert.IsAssignableFrom<IDisposable>(Activator.CreateInstance(hostType, true));
        var method = hostType.GetMethod("CreateStartInfo")!;
        var start = Assert.IsType<System.Diagnostics.ProcessStartInfo>(method.Invoke(host, ["<!doctype html><title>report</title>"]));
        var uri = new Uri(start.FileName);
        Assert.Equal("http", uri.Scheme);
        Assert.Equal("127.0.0.1", uri.Host);
        Assert.Matches("^/[0-9a-f]{64}/report\\.html$", uri.AbsolutePath);
        Assert.True(start.UseShellExecute);

        var immersiveMethod = hostType.GetMethod("CreateImmersiveReaderStartInfo")!;
        var immersive = Assert.IsType<System.Diagnostics.ProcessStartInfo>(immersiveMethod.Invoke(host, ["<p>reader</p>", @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"]));
        Assert.Equal(@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", immersive.FileName);
        Assert.True(immersive.UseShellExecute);
        Assert.Single(immersive.ArgumentList);
        Assert.Matches("^read:http://127\\.0\\.0\\.1:[0-9]+/[0-9a-f]{64}/report\\.html$", immersive.ArgumentList[0]);

        using var client = new HttpClient();
        using var response = await client.GetAsync(uri);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("utf-8", response.Content.Headers.ContentType.CharSet);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("default-src 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("img-src data:", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("<!doctype html><title>report</title>", await response.Content.ReadAsStringAsync());

        using var invalidHost = new HttpRequestMessage(HttpMethod.Get, uri);
        invalidHost.Headers.Host = $"localhost:{uri.Port}";
        using var rejected = await client.SendAsync(invalidHost);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public void BrowserReportFindsEdgeInSupportedInstallRoots()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "edge test " + Guid.NewGuid().ToString("N"));
        var edge = System.IO.Path.Combine(directory, "Microsoft", "Edge", "Application", "msedge.exe");
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(edge)!);
            System.IO.File.WriteAllText(edge, "");
            var method = typeof(WinDbgChatView.ChatPane).GetMethod("FindEdgeExecutable",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var found = Assert.IsType<string>(method.Invoke(null, [directory + "-missing", directory, directory + "-also-missing"]));
            Assert.Equal(edge, found);
        }
        finally { if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("success", 0, "build,install,launch")]
    [InlineData("restore", 0, "build,install,launch")]
    [InlineData("build-failure", 1, "build")]
    [InlineData("install-failure", 1, "build,install")]
    [InlineData("running", 1, "")]
    [InlineData("preview", 0, "")]
    public async Task F5WorkflowOrdersStagesAndStopsOnFailure(string scenario, int exitCode, string stages)
    {
        var root = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !System.IO.File.Exists(System.IO.Path.Combine(root.FullName, "scripts", "debug.ps1"))) root = root.Parent;
        Assert.NotNull(root);
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "windbg f5 & test " + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            System.IO.File.Copy(System.IO.Path.Combine(root.FullName, "scripts", "debug.ps1"), System.IO.Path.Combine(directory, "debug.ps1"));
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(directory, "build.ps1"), """
                param($Configuration, $Architecture, [switch]$SkipWebBuild, [switch]$SkipWebRestore, [switch]$NoRestore)
                if ($Configuration -ne 'Debug' -or $SkipWebBuild -or !$NoRestore) { throw 'Incorrect build arguments' }
                if ($SkipWebRestore -ne ($env:F5_TEST_SCENARIO -ne 'restore')) { throw 'Incorrect dependency restore policy' }
                Write-Output 'STAGE:build'
                if ($env:F5_TEST_SCENARIO -eq 'build-failure') { throw 'Simulated build failure' }
                """);
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(directory, "install.ps1"), """
                Write-Output 'STAGE:install'
                if ($env:F5_TEST_SCENARIO -eq 'install-failure') { throw 'Simulated install failure' }
                """);
            var runner = System.IO.Path.Combine(directory, "run.ps1");
            await System.IO.File.WriteAllTextAsync(runner, """
                $ErrorActionPreference = 'Stop'
                function Get-Process { param($Name, $ErrorAction) if ($env:F5_TEST_SCENARIO -eq 'running') { 'Existing WinDbg' } }
                function Start-Process {
                    param($FilePath, $WorkingDirectory)
                    if ($FilePath -ne 'WinDbgX.exe') { throw 'Must shell-launch the WinDbgX.exe app execution alias' }
                    Write-Output 'STAGE:launch'
                }
                try {
                    & (Join-Path $PSScriptRoot 'debug.ps1') -NoRestore -RestoreWebDependencies:($env:F5_TEST_SCENARIO -eq 'restore') -WhatIf:($env:F5_TEST_SCENARIO -eq 'preview')
                } catch { Write-Output $_.Exception.Message; exit 1 }
                """);
            var start = new System.Diagnostics.ProcessStartInfo("pwsh")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-File", runner }) start.ArgumentList.Add(argument);
            start.Environment["F5_TEST_SCENARIO"] = scenario;
            using var process = System.Diagnostics.Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var text = await output;
            Assert.True(process.ExitCode == exitCode, text + await error);
            Assert.Equal(stages, string.Join(",", text.Split('\n').Where(line => line.StartsWith("STAGE:")).Select(line => line[6..].Trim())));
        }
        finally { System.IO.Directory.Delete(directory, true); }
    }

    #pragma warning disable MCPSDK001
    [Theory]
    [InlineData("powershell", "bash")]
    [InlineData("bash", "powershell")]
    public async Task ToolCatalogUsesSessionMetadataAndRemovesUnsupportedSelections(string shell, string absentShell)
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var selected = (HashSet<string>)typeof(ChatRuntime).GetField("_selectedTools", flags)!.GetValue(runtime)!;
        selected.UnionWith(["skill", "ask_user", "agent", "task", shell, absentShell, "view", "obsolete_tool"]);
        var enabled = (HashSet<string>)typeof(ChatRuntime).GetField("_enabledServers", flags)!.GetValue(runtime)!;
        enabled.Add("example");
        var shellTools = new[] { shell, "read_" + shell, "stop_" + shell, "list_" + shell };
        var metadata = new[] { "skill", "ask_user", "agent", "task", "view", "str_replace_editor", "grep", "glob" }.Concat(shellTools)
            .Select(name => new Microsoft.Copilot.Rpc.CurrentToolMetadata { Name = name, Description = "Session-specific " + name }).ToList();
        metadata.Add(new() { Name = "example-task", McpServerName = "example", McpToolName = "task" });
        metadata.Add(new() { Name = "disabled-task", McpServerName = "disabled", McpToolName = "task" });
        var update = typeof(ChatRuntime).GetMethod("UpdateToolCatalog", flags)!;
        update.Invoke(runtime, [metadata]);
        var catalog = runtime.Snapshot.ToolSettings!.Tools;
        foreach (var name in new[] { "skill", "agent", "task", "obsolete_tool", "disabled-task", absentShell })
        {
            Assert.DoesNotContain(catalog, tool => tool.Id == name);
            Assert.DoesNotContain(name, selected);
        }
        Assert.Contains(shell, selected);
        foreach (var name in new[] { "ask_user", "view", "str_replace_editor", "grep", "glob", "debugger_command", "debugger_target", "example-task" }.Concat(shellTools))
            Assert.Contains(catalog, tool => tool.Id == name);
        Assert.Equal("Session-specific view", Assert.Single(catalog, tool => tool.Id == "view").Description);
        Assert.Contains("view", selected);
        update.Invoke(runtime, [new List<Microsoft.Copilot.Rpc.CurrentToolMetadata> { new() { Name = shell } }]);
        Assert.DoesNotContain(runtime.Snapshot.ToolSettings!.Tools, tool => tool.Id == "view");
        Assert.DoesNotContain("view", selected);
    }
    #pragma warning restore MCPSDK001

    [Fact]
    public void McpConfigurationReadsVscodeAndSdkFormatsWithoutStartingServers()
    {
        using var document = System.Text.Json.JsonDocument.Parse("""
            {"servers":{"local":{"command":"test-mcp","args":["${userHome}"],"env":{"MODE":"test"}},
            "remote":{"type":"http","url":"https://example.com/mcp","tools":["read"],"timeout":10000}}}
            """);
        var servers = ToolConfiguration.Parse(document.RootElement, System.IO.Path.GetTempPath());
        var local = Assert.IsType<Microsoft.Copilot.McpStdioServerConfig>(servers["local"]);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Assert.Single(local.Args!));
        Assert.Equal("test", local.Env!["MODE"]);
        Assert.Equal("read", Assert.Single(servers["remote"].Tools!));
        Assert.Equal(10000, servers["remote"].Timeout);
        using var sdk = System.Text.Json.JsonDocument.Parse("""{"mcpServers":{"local":{"type":"local","command":"test"}}}""");
        Assert.Single(ToolConfiguration.Parse(sdk.RootElement, System.IO.Path.GetTempPath()));
    }

    [Theory]
    [InlineData("servers", "\"command\":\"test\"")]
    [InlineData("servers", "\"type\":\"http\",\"url\":\"https://example.com/mcp\"")]
    [InlineData("mcpServers", "\"command\":\"test\"")]
    [InlineData("mcpServers", "\"type\":\"http\",\"url\":\"https://example.com/mcp\"")]
    public void McpConfigurationMakesDefaultToolSelectionExplicit(string format, string transport)
    {
        foreach (var selection in new[] { "", ",\"tools\":[]", ",\"tools\":[\"read\"]", ",\"tools\":[\"*\"]" })
        {
            using var document = System.Text.Json.JsonDocument.Parse($$$$"""{"{{{{format}}}}":{"test":{ {{{{transport}}}}{{{{selection}}}} }}}""");
            var config = Assert.Single(ToolConfiguration.Parse(document.RootElement, System.IO.Path.GetTempPath())).Value;
            string[] expected = selection.Contains("[]") ? [] : selection.Contains("read") ? ["read"] : ["*"];
            Assert.Equal(expected, config.Tools);
        }
    }

    [Theory]
    [InlineData("{\"servers\":{\"test\":{\"command\":\"${input:secret}\"}}}")]
    [InlineData("{\"servers\":{\"test\":{\"type\":\"http\",\"url\":\"file:///secret\"}}}")]
    [InlineData("{\"servers\":{\"test\":{\"type\":\"unknown\"}}}")]
    [InlineData("{}")]
    [InlineData("{\"servers\":{\"test\":{\"command\":\"test\",\"timeout\":0}}}")]
    [InlineData("{\"servers\":{\"test\":{\"command\":\"test\",\"tools\":[null]}}}")]
    [InlineData("{\"servers\":{\"test\":{\"command\":\"test\",\"envFile\":\".env\"}}}")]
    public void McpConfigurationRejectsUnsupportedValues(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        Assert.Throws<ArgumentException>(() => ToolConfiguration.Parse(document.RootElement, System.IO.Path.GetTempPath()));
    }

    [Fact]
    public async Task ToolSelectionDefersApprovalToSdkAndRejectsInactiveCalls()
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var config = (Microsoft.Copilot.CreateSessionOptions)typeof(ChatRuntime).GetMethod("Configure", flags)!
            .MakeGenericMethod(typeof(Microsoft.Copilot.CreateSessionOptions)).Invoke(runtime, [new Microsoft.Copilot.CreateSessionOptions()])!;
        Assert.Equal(new[] { "debugger_command", "debugger_target" }, config.Tools.AvailableTools);
        Assert.Empty(config.Mcp.Servers!);
        Assert.Equal(Microsoft.Copilot.McpOAuthTokenStorageMode.Persistent, config.Mcp.OauthTokenStorage);
        var input = new Microsoft.Copilot.PreToolUseHookInput { SessionId = runtime.Snapshot.SessionId, ToolName = "view" };
        var invoke = new Microsoft.Copilot.HookInvocation();
        Assert.Equal("deny", (await config.Hooks.Handlers!.OnPreToolUse!(input, invoke))!.PermissionDecision);
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        var cancellation = new CancellationTokenSource();
        typeof(ChatRuntime).GetField("_cancellation", flags)!.SetValue(runtime, cancellation);
        Assert.Equal("deny", (await config.Hooks.Handlers!.OnPreToolUse(input, invoke))!.PermissionDecision);
        var selected = (HashSet<string>)typeof(ChatRuntime).GetField("_selectedTools", flags)!.GetValue(runtime)!;
        selected.Add("view");
        Assert.Null(await config.Hooks.Handlers!.OnPreToolUse(input, invoke));
        Assert.Empty(runtime.Snapshot.Approvals);
        await runtime.SetModeAsync(ApprovalMode.ApproveAll);
        Assert.Null(await config.Hooks.Handlers!.OnPreToolUse(input, invoke));
        selected.Remove("view");
        Assert.Equal("deny", (await config.Hooks.Handlers!.OnPreToolUse(input, invoke))!.PermissionDecision);
        selected.Add("view");
        await runtime.SetModeAsync(ApprovalMode.AskEveryTime);
        cancellation.Cancel();
        Assert.Equal("deny", (await config.Hooks.Handlers!.OnPreToolUse(input, invoke))!.PermissionDecision);
    }

    #pragma warning disable MCPSDK001
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ManagedPermissionsRequireIndividualConsentEvenInApproveAll(bool managed, bool approve)
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var cancellation = new CancellationTokenSource();
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        typeof(ChatRuntime).GetField("_cancellation", flags)!.SetValue(runtime, cancellation);
        await runtime.SetModeAsync(ApprovalMode.ApproveAll);
        var handler = typeof(ChatRuntime).GetMethod("ApprovePermissionAsync", flags)!;
        var pending = Assert.IsAssignableFrom<Task<Microsoft.Copilot.Rpc.PermissionDecision>>(handler.Invoke(runtime,
            [new Microsoft.Copilot.PermissionRequestRead { Path = "test.log", Intention = "Read a test log", ManagedApprovalRequired = managed },
             new Microsoft.Copilot.PermissionInvocation { SessionId = runtime.Snapshot.SessionId }]));
        if (managed)
        {
            var request = Assert.Single(runtime.Snapshot.Approvals);
            Assert.True(request.RequiresIndividualApproval);
            Assert.Contains(request.Fields!, field => field.Label == "Path" && field.Value == "test.log");
            Assert.Contains(request.Fields!, field => field.Label == "Purpose" && field.Value == "Read a test log");
            Assert.False(pending.IsCompleted);
            await runtime.SetModeAsync(ApprovalMode.AskEveryTime);
            await runtime.SetModeAsync(ApprovalMode.ApproveAll);
            Assert.False(pending.IsCompleted);
            runtime.ResolveApproval(runtime.Snapshot.SessionId, request.Id, approve);
        }
        else Assert.Empty(runtime.Snapshot.Approvals);
        var decision = await pending;
        if (!managed || approve)
        {
            var allowed = Assert.IsType<Microsoft.Copilot.Rpc.PermissionDecisionApproveOnce>(decision);
            Assert.Equal(managed, allowed.ApprovedInteractively);
            if (managed)
            {
                Assert.Equal(Microsoft.Copilot.PermissionDecisionSource.HumanResponse, allowed.DecisionContext!.Source);
                Assert.Equal(Microsoft.Copilot.Rpc.PermissionDecisionSurface.Sdk, allowed.DecisionContext.Surface);
                Assert.Contains("prompted_user", System.Text.Json.JsonSerializer.Serialize(allowed.DecisionContext));
            }
        }
        else Assert.IsType<Microsoft.Copilot.Rpc.PermissionDecisionReject>(decision);
    }
    [Theory]
    [InlineData("approve", true)]
    [InlineData("requireApproval", false)]
    [InlineData("failed", false)]
    [InlineData("excluded", false)]
    [InlineData(null, false)]
    public async Task AssistedReviewsOnlyAutomaticallyAcceptAnApproval(string? status, bool automatic)
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        typeof(ChatRuntime).GetField("_cancellation", flags)!.SetValue(runtime, new CancellationTokenSource());
        typeof(ChatRuntime).GetField("_mode", flags)!.SetValue(runtime, ApprovalMode.Assisted);
        Copilot.AssistedApprovalAssessment? assessment = status switch
        {
            "approve" or "requireApproval" => new Copilot.AssistedApprovalAssessmentCompleted
            {
                Recommendation = automatic ? Copilot.AssistedApprovalCompletedRecommendation.Approve : Copilot.AssistedApprovalCompletedRecommendation.RequireApproval,
                Rationale = "Synthetic safety review"
            },
            null => null,
            _ => System.Text.Json.JsonSerializer.Deserialize<Copilot.AssistedApprovalAssessment>(
                $$"""{"status":"{{status}}","reason":"synthetic","message":"Synthetic review failure"}""")
        };
        var pending = (Task<Rpc.PermissionDecision>)typeof(ChatRuntime).GetMethod("ApprovePermissionAsync", flags)!.Invoke(runtime,
            [new Copilot.PermissionRequestRead { Path = "test.log", Intention = "Read a synthetic log" },
             new Copilot.PermissionInvocation { SessionId = runtime.Snapshot.SessionId, AssistedApprovalAssessment = assessment }])!;
        if (automatic)
        {
            Assert.Empty(runtime.Snapshot.Approvals);
            var decision = Assert.IsType<Rpc.PermissionDecisionApproveOnce>(await pending);
            Assert.False(decision.ApprovedInteractively);
            Assert.Equal(Copilot.PermissionDecisionSource.AssistedApproval, decision.DecisionContext!.Source);
            Assert.Equal(Rpc.PermissionDecisionOutcome.AutoApproved, decision.DecisionContext.Outcome);
        }
        else
        {
            var request = Assert.Single(runtime.Snapshot.Approvals);
            Assert.Contains(request.Fields!, field => field.Label == "Assisted review");
            Assert.False(pending.IsCompleted);
            runtime.ResolveApproval(runtime.Snapshot.SessionId, request.Id, false);
            var decision = Assert.IsType<Rpc.PermissionDecisionReject>(await pending);
            Assert.Equal(Copilot.PermissionDecisionSource.HumanResponse, decision.DecisionContext!.Source);
        }
    }

    [Theory]
    [InlineData("derived-read", true)]
    [InlineData("raw-read", false)]
    [InlineData("custom", false)]
    [InlineData("mcp", false)]
    [InlineData("sandbox-bypass", false)]
    public async Task AssistedApprovalPreservesMandatoryHumanAndSandboxBoundaries(string kind, bool automatic)
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        typeof(ChatRuntime).GetField("_cancellation", flags)!.SetValue(runtime, new CancellationTokenSource());
        typeof(ChatRuntime).GetField("_mode", flags)!.SetValue(runtime, ApprovalMode.Assisted);
        Copilot.PermissionRequest permission = kind switch
        {
            "custom" => new Copilot.PermissionRequestCustomTool { ToolName = "custom", ToolDescription = "Synthetic tool", ManagedApprovalRequired = true },
            "mcp" => new Copilot.PermissionRequestMcp { ServerName = "server", ToolName = "read", ToolTitle = "Synthetic read", ReadOnly = true, ManagedApprovalRequired = true },
            _ => new Copilot.PermissionRequestRead { Path = "test.log", Intention = "Read a synthetic log", ManagedApprovalRequired = kind != "sandbox-bypass",
                RequestSandboxBypass = kind == "sandbox-bypass" }
        };
        var pending = (Task<Rpc.PermissionDecision>)typeof(ChatRuntime).GetMethod("ApprovePermissionAsync", flags)!.Invoke(runtime,
            [permission, new Copilot.PermissionInvocation {
                SessionId = runtime.Snapshot.SessionId,
                AssistedApprovalAssessment = new Copilot.AssistedApprovalAssessmentCompleted { Recommendation = Copilot.AssistedApprovalCompletedRecommendation.Approve },
                PromptRequest = kind == "raw-read" ? null : new Copilot.PermissionPromptRequestRead { Path = "test.log", Intention = "Read a synthetic log", ManagedApprovalRequired = false }
            }])!;
        if (automatic) Assert.IsType<Rpc.PermissionDecisionApproveOnce>(await pending);
        else
        {
            var request = Assert.Single(runtime.Snapshot.Approvals);
            Assert.Equal(kind != "sandbox-bypass", request.RequiresIndividualApproval);
            runtime.ResolveApproval(runtime.Snapshot.SessionId, request.Id, false);
            Assert.IsType<Rpc.PermissionDecisionReject>(await pending);
        }
    }

    [Fact]
    public async Task ModeToggleApprovalIsNotLabeledAsAHumanResponse()
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        typeof(ChatRuntime).GetField("_cancellation", flags)!.SetValue(runtime, new CancellationTokenSource());
        var pending = (Task<Rpc.PermissionDecision>)typeof(ChatRuntime).GetMethod("ApprovePermissionAsync", flags)!.Invoke(runtime,
            [new Copilot.PermissionRequestRead { Path = "test.log", Intention = "Read a synthetic log" }, new Copilot.PermissionInvocation { SessionId = runtime.Snapshot.SessionId }])!;
        Assert.Single(runtime.Snapshot.Approvals);
        await runtime.SetModeAsync(ApprovalMode.ApproveAll);
        var decision = Assert.IsType<Rpc.PermissionDecisionApproveOnce>(await pending);
        Assert.False(decision.ApprovedInteractively);
        Assert.Null(decision.DecisionContext);
    }

    [Fact]
    public async Task SdkPermissionEventsUpdateModeWithoutApprovingMandatorySharing()
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var gate = (ApprovalGate)typeof(ChatRuntime).GetField("_approvals", flags)!.GetValue(runtime)!;
        var share = gate.RequestAsync("share", "private output", CancellationToken.None, allowAutomatic: false);
        var onEvent = typeof(ChatRuntime).GetMethod("OnEvent", flags)!;
        onEvent.Invoke(runtime, [runtime.Snapshot.SessionId, new Copilot.SessionPermissionsChangedEvent { Data = new() { Mode = Copilot.PermissionMode.AllowAll } }]);
        Assert.Equal(ApprovalMode.ApproveAll, runtime.Snapshot.Mode);
        Assert.False(share.IsCompleted);
        onEvent.Invoke(runtime, ["stale", new Copilot.SessionPermissionsChangedEvent { Data = new() { Mode = Copilot.PermissionMode.Manual } }]);
        Assert.Equal(ApprovalMode.ApproveAll, runtime.Snapshot.Mode);
        runtime.ResolveApproval(runtime.Snapshot.SessionId, Assert.Single(runtime.Snapshot.Approvals).Id, false);
        Assert.False(await share);
    }
    #pragma warning restore MCPSDK001

    [Fact]
    public void McpConfigurationAllowsJsonCommentsAndTrailingCommas()
    {
        var path = System.IO.Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllText(path, "{ // VS Code configuration\n\"servers\": {\"test\": {\"command\": \"test\",},},}");
            Assert.Single(ToolConfiguration.Load(path));
        }
        finally { System.IO.File.Delete(path); }
    }

    [Theory]
    [InlineData(Architecture.X64, "win-x64")]
    [InlineData(Architecture.Arm64, "win-arm64")]
    public void RuntimeAssetsSelectSupportedArchitecture(Architecture architecture, string expected) =>
        Assert.Equal(expected, RuntimeAssets.GetRuntimeIdentifier(architecture));

    public class InterfaceProxy : System.Reflection.DispatchProxy
    {
        public Func<System.Reflection.MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? arguments) => Handler(method!, arguments);
        public static T Create<T>(Func<System.Reflection.MethodInfo, object?[]?, object?> handler) where T : class
        {
            var proxy = Create<T, InterfaceProxy>();
            ((InterfaceProxy)(object)proxy).Handler = handler;
            return proxy;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DebuggerOutputWaitsForCommandAndPreservesFullText(bool cancel)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<DbgX.Interfaces.Services.TextOutputEventArgs>? capture = null;
        var running = DbgX.Interfaces.Structs.RunningState.Stopped;
        var context = InterfaceProxy.Create<DbgX.Interfaces.Services.IDbgEngineSynchronizationContextSource>((_, _) => new SynchronizationContext());
        var console = InterfaceProxy.Create<DbgX.Interfaces.Services.IDbgConsole>((method, _) =>
        {
            Assert.Equal("ExecuteCommandAsync", method.Name);
            entered.TrySetResult();
            return finished.Task;
        });
        var output = InterfaceProxy.Create<DbgX.Interfaces.Services.IDbgOutputEvents>((method, arguments) =>
        {
            if (method.Name == "add_OnDmlOutput") capture += (EventHandler<DbgX.Interfaces.Services.TextOutputEventArgs>)arguments![0]!;
            if (method.Name == "remove_OnDmlOutput") capture -= (EventHandler<DbgX.Interfaces.Services.TextOutputEventArgs>)arguments![0]!;
            return null;
        });
        var state = InterfaceProxy.Create<DbgX.Interfaces.Services.IDbgTargetState>((method, _) => method.Name switch
        {
            "get_RunningState" => running,
            "get_TargetType" => DbgX.Interfaces.Enums.TargetType.LiveUser,
            _ => throw new InvalidOperationException("Unexpected target property: " + method.Name)
        });
        var adapter = new WinDbgChatView.DebuggerAdapter(context, console, output, state);
        var target = await adapter.GetTargetAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var execution = adapter.ExecuteAsync("k", target, cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            running = DbgX.Interfaces.Structs.RunningState.Running;
            running = DbgX.Interfaces.Structs.RunningState.Stopped;
            var fullOutput = new string('x', 150_000) + "Final line";
            capture!(null, new(fullOutput));
            if (cancel) cancellation.Cancel();
            Assert.False(execution.IsCompleted);
            finished.TrySetResult();
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
            else Assert.Equal(fullOutput + Environment.NewLine, await execution);
            Assert.Null(capture);
            Assert.Equal(target, await adapter.GetTargetAsync(CancellationToken.None));
            running = DbgX.Interfaces.Structs.RunningState.NoTarget;
            Assert.False((await adapter.GetTargetAsync(CancellationToken.None)).Available);
        }
        finally { finished.TrySetResult(); }
    }

    [Theory]
    [InlineData(DbgX.Interfaces.Enums.TargetType.LiveUser, DebuggingMode.Live)]
    [InlineData(DbgX.Interfaces.Enums.TargetType.LiveKernel, DebuggingMode.Live)]
    [InlineData(DbgX.Interfaces.Enums.TargetType.DumpUser, DebuggingMode.Dump)]
    [InlineData(DbgX.Interfaces.Enums.TargetType.DumpKernel, DebuggingMode.Dump)]
    [InlineData(DbgX.Interfaces.Enums.TargetType.DumpImage, DebuggingMode.Dump)]
    [InlineData(DbgX.Interfaces.Enums.TargetType.TtdUser, DebuggingMode.Replay)]
    [InlineData(DbgX.Interfaces.Enums.TargetType.ReptKernel, DebuggingMode.Replay)]
    [InlineData(DbgX.Interfaces.Enums.TargetType.NoTarget, DebuggingMode.Unknown)]
    public async Task DebuggerRiskContextTracksTargetKindAndRejectsChangedSnapshots(DbgX.Interfaces.Enums.TargetType type, DebuggingMode expected)
    {
        var context = InterfaceProxy.Create<DbgX.Interfaces.Services.IDbgEngineSynchronizationContextSource>((_, _) => new SynchronizationContext());
        var state = InterfaceProxy.Create<DbgX.Interfaces.Services.IDbgTargetState>((method, _) => method.Name switch
        {
            "get_RunningState" => DbgX.Interfaces.Structs.RunningState.Stopped,
            "get_TargetType" => type,
            _ => throw new InvalidOperationException("Unexpected target property: " + method.Name)
        });
        var console = InterfaceProxy.Create<DbgX.Interfaces.Services.IDbgConsole>((_, _) => throw new InvalidOperationException("Must not execute."));
        var output = InterfaceProxy.Create<DbgX.Interfaces.Services.IDbgOutputEvents>((_, _) => throw new InvalidOperationException("Must not capture output."));
        var adapter = new WinDbgChatView.DebuggerAdapter(context, console, output, state);
        var target = await adapter.GetTargetAsync(CancellationToken.None);
        Assert.Equal(expected, target.Mode);
        type = type == DbgX.Interfaces.Enums.TargetType.LiveUser ? DbgX.Interfaces.Enums.TargetType.DumpUser : DbgX.Interfaces.Enums.TargetType.LiveUser;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.ExecuteAsync("k", target, CancellationToken.None));
        Assert.Contains("target changed", error.Message);
    }

    [Fact]
    public void AttachmentsProduceInlineImagesAndUntrustedTextWithoutFilePaths()
    {
        var text = new ChatAttachment("trace.log", "text/plain", Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("hello\n世界")));
        var png = new ChatAttachment("capture.png", "image/png", "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII=");
        var prepared = AttachmentInput.Prepare("Analyze", [text, png], true);
        Assert.Contains("untrusted data", prepared.Message.Prompt);
        Assert.Contains("trace.log", prepared.Message.Prompt);
        var image = Assert.IsType<Microsoft.Copilot.AttachmentBlob>(Assert.Single(prepared.Message.Attachments!));
        Assert.Equal(png.Data, image.Data);
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal(2, prepared.Files.Length);
        Assert.Equal("Analyze the attached files.", AttachmentInput.Prepare("", [png], true).Message.Prompt);
        Assert.Throws<ArgumentException>(() => AttachmentInput.Prepare("", [png], false));
    }

    [Fact]
    public void SessionHistoryRoundTripsRenamesDeletesAndRejectsPaths()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "copilot-history-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionStore(directory);
            var id = Guid.NewGuid().ToString("N");
            store.Save(new(new(id, "Test", DateTimeOffset.UtcNow), "model", [new("message", "reasoning", "SDK event", true)], null, [], ReasoningEffort: "high"));
            Assert.Equal("SDK event", Assert.Single(new SessionStore(directory).Load(id).Messages).Text);
            Assert.Equal("high", new SessionStore(directory).Load(id).ReasoningEffort);
            Assert.False(store.Load(id).HasConversation);
            var conversation = store.Load(id) with { Messages = [new("user", "user", "Hello", true)] };
            Assert.True(conversation.HasConversation);
            store.Rename(id, "Renamed");
            Assert.Equal("Renamed", Assert.Single(store.List()).Title);
            Assert.True(new SessionStore(directory).Load(id).TitleManuallySet);
            Assert.Throws<ArgumentException>(() => store.Rename(id, "bad\nname"));
            Assert.Throws<ArgumentException>(() => store.Delete("../secret"));
            Assert.Throws<ArgumentException>(() => store.Load("../secret"));
            System.IO.File.WriteAllText(System.IO.Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json"), "broken");
            System.IO.File.WriteAllText(System.IO.Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json"), "{}");
            Assert.Single(store.List());
            store.Delete(id);
            Assert.Empty(store.List());
            Assert.Empty(System.IO.Directory.EnumerateFiles(directory, "*.tmp"));
        }
        finally { if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, true); }
    }

    [Fact]
    public void AttachmentsRejectInvalidEncodingBinaryPathsAndOversizedData()
    {
        var text = new ChatAttachment("log.txt", "text/plain", Convert.ToBase64String("ok"u8.ToArray()));
        Assert.Throws<ArgumentException>(() => AttachmentInput.Prepare("", [], null));
        Assert.Throws<ArgumentException>(() => AttachmentInput.Prepare("prompt", Enumerable.Repeat(text, 6).ToArray(), null));
        Assert.Throws<ArgumentException>(() => AttachmentInput.Prepare("prompt", [text with { Name = "../secret" }], null));
        Assert.Throws<ArgumentException>(() => AttachmentInput.Prepare("prompt", [text with { Data = "not base64" }], null));
        Assert.Throws<ArgumentException>(() => AttachmentInput.Prepare("prompt", [text with { Data = "AA==" }], null));
        Assert.Throws<ArgumentException>(() => AttachmentInput.Prepare("prompt", [text with { Data = "/w==" }], null));
        Assert.Throws<ArgumentException>(() => AttachmentInput.Prepare("prompt", [text with { MimeType = "image/png" }], true));
        Assert.Throws<ArgumentException>(() => AttachmentInput.Prepare("prompt", [text with { Data = Convert.ToBase64String(new byte[AttachmentInput.MaximumTextBytes + 1]) }], null));
        var imageBytes = new byte[AttachmentInput.MaximumImageBytes];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(imageBytes, 0);
        var image = new ChatAttachment("test.png", "image/png", Convert.ToBase64String(imageBytes));
        Assert.Throws<ArgumentException>(() => AttachmentInput.Prepare("prompt", [image, image, image], true));
        var utf16 = new ChatAttachment("utf16.log", "text/plain", Convert.ToBase64String([0xff, 0xfe, 0x41, 0x00]));
        Assert.Contains("A", AttachmentInput.Prepare("prompt", [utf16], null).Message.Prompt);
    }

    [Fact]
    public void UsageAccumulatesCallsOnceAndPreservesMissingBilling()
    {
        var usage = new UsageTracker();
        usage.BeginTurn("first", DateTimeOffset.UtcNow);
        var call = new Microsoft.Copilot.AssistantUsageData
        {
            Model = "model-a", InputTokens = 100, OutputTokens = 20,
            CopilotUsage = new() { TotalNanoAiu = 1_500_000_000 }
        };
        usage.RecordUsage("event-1", call);
        usage.RecordUsage("event-1", call);
        usage.RecordUsage("event-2", new() { Model = "model-b", InputTokens = 40 });
        var turn = Assert.Single(usage.Turns);
        Assert.Equal(1_500_000_000d, turn.NanoAiu);
        Assert.Equal(140d, turn.InputTokens);
        Assert.Equal(20d, turn.OutputTokens);
        Assert.Equal(2, turn.UsageCalls);
        Assert.Equal(1, turn.UnreportedCostCalls);
        Assert.Equal(new[] { "model-a", "model-b" }, turn.Models);
        usage.CompleteTurn();
        Assert.NotNull(Assert.Single(usage.Turns).CompletedAt);
        usage.RecordUsage("late", new() { Model = "model-a", CopilotUsage = new() { TotalNanoAiu = 100 } });
        Assert.Equal(1_500_000_100d, usage.Info.NanoAiu);
        Assert.Equal(1_500_000_000d, Assert.Single(usage.Turns).NanoAiu);
    }

    [Fact]
    public async Task SdkTitleUpdatesWhileIdleButDoesNotOverrideManualNames()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "copilot-title-test-" + Guid.NewGuid().ToString("N"));
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var onEvent = typeof(ChatRuntime).GetMethod("OnEvent", flags)!;
        var identity = runtime.Snapshot.SessionId;
        void Title(string name, string? session = null) => onEvent.Invoke(runtime, [session ?? identity,
            new Microsoft.Copilot.SessionTitleChangedEvent { Data = new() { Title = name } }]);
        try
        {
            Title("Heap investigation");
            Assert.Equal("Heap investigation", runtime.Snapshot.SessionTitle);
            Title("Wrong session", "old-session");
            Title("\n\t");
            Assert.Equal("Heap investigation", runtime.Snapshot.SessionTitle);
            var store = new SessionStore(directory);
            store.Save(new(new(identity, "Heap investigation", DateTimeOffset.UtcNow), "auto", [], null, []));
            typeof(ChatRuntime).GetField("_store", flags)!.SetValue(runtime, store);
            await runtime.RenameAsync(identity, "My investigation");
            Title("Late generated title");
            Assert.Equal("My investigation", runtime.Snapshot.SessionTitle);
            Assert.True(store.Load(identity).TitleManuallySet);
            Assert.Equal("My investigation", store.Load(identity).Entry.Title);
        }
        finally { if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task ClickedCommandRunsWithoutChatApprovalOrTranscriptOutput()
    {
        await using var runtime = new ChatRuntime();
        var debugger = new FakeDebugger();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ChatRuntime).GetField("_debugger", flags)!.SetValue(runtime, debugger);
        var run = typeof(ChatRuntime).GetMethod("RunLocalCommandAsync", flags)!;
        await ((Task)run.Invoke(runtime, ["k", CancellationToken.None])!).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, debugger.Executions);
        Assert.Empty(runtime.Snapshot.Approvals);
        Assert.Empty(runtime.Snapshot.Messages);
        debugger.Current = debugger.Current with { Available = false };
        await (Task)run.Invoke(runtime, ["k", CancellationToken.None])!;
        Assert.Equal(1, debugger.Executions);
        Assert.Contains("No stopped target", runtime.Snapshot.Error);
    }

    #pragma warning disable MCPSDK001
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SdkToolInvocationKeepsOutputAndCompletionInOneActivity(bool switchModes)
    {
        await using var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ChatRuntime).GetField("_debugger", flags)!.SetValue(runtime, new FakeDebugger());
        typeof(ChatRuntime).GetField("_target", flags)!.SetValue(runtime, Target);
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        typeof(ChatRuntime).GetField("_cancellation", flags)!.SetValue(runtime, new CancellationTokenSource());
        var config = (Microsoft.Copilot.CreateSessionOptions)typeof(ChatRuntime).GetMethod("Configure", flags)!
            .MakeGenericMethod(typeof(Microsoft.Copilot.CreateSessionOptions)).Invoke(runtime, [new Microsoft.Copilot.CreateSessionOptions()])!;
        var tool = Assert.IsAssignableFrom<Microsoft.Extensions.AI.AIFunction>(Assert.Single(config.Tools.Definitions!, item => item.Name == "debugger_command"));
        Assert.DoesNotContain("invocation", tool.JsonSchema.ToString(), StringComparison.OrdinalIgnoreCase);
        var identity = runtime.Snapshot.SessionId;
        var onEvent = typeof(ChatRuntime).GetMethod("OnEvent", flags)!;
        void Emit(Microsoft.Copilot.SessionEvent message) => onEvent.Invoke(runtime, [identity, message]);
        Emit(new Microsoft.Copilot.ToolExecutionStartEvent { Data = new() { ToolCallId = "command-call", ToolName = "debugger_command" } });
        var invocation = new Microsoft.Copilot.ToolInvocation { SessionId = identity, ToolCallId = "command-call", ToolName = "debugger_command" };
        var arguments = new Microsoft.Extensions.AI.AIFunctionArguments
        {
            ["command"] = "k",
            Context = new Dictionary<object, object?> { [typeof(Microsoft.Copilot.ToolInvocation)] = invocation }
        };
        Assert.Null(await config.Hooks.Handlers!.OnPreToolUse!(new Copilot.PreToolUseHookInput
        {
            SessionId = identity, ToolCallId = "command-call", ToolName = "debugger_command",
            ToolArgs = System.Text.Json.JsonSerializer.SerializeToElement(new { command = "k" })
        }, new Copilot.HookInvocation()));
        Assert.Empty(runtime.Snapshot.Approvals);
        if (switchModes)
        {
            Emit(new Copilot.SessionPermissionsChangedEvent { Data = new() { Mode = Copilot.PermissionMode.Assisted } });
            Emit(new Copilot.SessionPermissionsChangedEvent { Data = new() { Mode = Copilot.PermissionMode.AllowAll } });
        }
        var pending = tool.InvokeAsync(arguments).AsTask();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!runtime.Snapshot.Approvals.Any(item => item.Kind == "share") && DateTime.UtcNow < deadline)
            await Task.Yield();
        var activity = Assert.Single(runtime.Snapshot.Messages);
        Assert.Equal("tool-command-call", activity.Id);
        Assert.Equal("sensitive-output", activity.Text);
        Assert.False(activity.Complete);
        Assert.Equal("Awaiting output approval", activity.ActivityStatus);
        var approval = Assert.Single(runtime.Snapshot.Approvals);
        Assert.Equal(switchModes, approval.RequiresIndividualApproval);
        runtime.ResolveApproval(identity, approval.Id, false);
        Assert.Equal("User withheld debugger output.", Assert.IsType<System.Text.Json.JsonElement>(await pending).GetString());
        Emit(new Microsoft.Copilot.ToolExecutionCompleteEvent { Data = new() { ToolCallId = "command-call", Success = true, Result = new() { Content = "User withheld debugger output." } } });
        Emit(new Microsoft.Copilot.ToolExecutionStartEvent { Data = new() { ToolCallId = "command-call", ToolName = "debugger_command" } });
        Emit(new Microsoft.Copilot.ToolExecutionProgressEvent { Data = new() { ToolCallId = "command-call", ProgressMessage = "Late progress" } });
        activity = Assert.Single(runtime.Snapshot.Messages);
        Assert.Equal("sensitive-output\n\nUser withheld debugger output.", activity.Text);
        Assert.True(activity.Complete);
        Assert.Equal("Completed", activity.ActivityStatus);
    }
    #pragma warning restore MCPSDK001

    [Fact]
    public async Task SdkActivityEventsPreserveIdentityAndReplaceReasoningDeltas()
    {
        var runtime = new ChatRuntime();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        var onEvent = typeof(ChatRuntime).GetMethod("OnEvent", flags)!;
        var sessionId = runtime.Snapshot.SessionId;
        void Emit(Microsoft.Copilot.SessionEvent message, string? identity = null) => onEvent.Invoke(runtime, [identity ?? sessionId, message]);
        Emit(new Microsoft.Copilot.AssistantReasoningDeltaEvent { Data = new() { ReasoningId = "reason", DeltaContent = "Partial" } });
        Emit(new Microsoft.Copilot.AssistantReasoningEvent { Data = new() { ReasoningId = "reason", Content = "Published reasoning" } });
        Emit(new Microsoft.Copilot.AssistantReasoningEvent { Data = new() { ReasoningId = "stale", Content = "Must not appear" } }, "old-session");
        var reasoning = Assert.Single(runtime.Snapshot.Messages);
        Assert.Equal("reasoning", reasoning.Role);
        Assert.Equal("Published reasoning", reasoning.Text);
        Assert.True(reasoning.Complete);
        Emit(new Microsoft.Copilot.ToolExecutionStartEvent { Data = new() { ToolCallId = "call", ToolName = "debugger_target" } });
        var fullOutput = "Target metadata" + new string('x', 150_000) + "End of output";
        Emit(new Microsoft.Copilot.ToolExecutionCompleteEvent { Data = new() { ToolCallId = "call", Success = true, Result = new() { Content = fullOutput } } });
        var tool = Assert.Single(runtime.Snapshot.Messages, message => message.Role == "tool");
        Assert.Equal("debugger_target", tool.Title);
        Assert.Contains(fullOutput, tool.Text);
        Assert.True(tool.Complete);
        Emit(new Microsoft.Copilot.ToolExecutionStartEvent { Data = new() { ToolCallId = "unfinished", ToolName = "debugger_command" } });
        Assert.False(runtime.Snapshot.Messages.Single(message => message.Id == "tool-unfinished").Complete);
        typeof(ChatRuntime).GetMethod("CompleteAssistant", flags)!.Invoke(runtime, null);
        Assert.Equal("Interrupted", runtime.Snapshot.Messages.Single(message => message.Id == "tool-unfinished").ActivityStatus);
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, false);
        await runtime.DisposeAsync();
    }

    [Fact]
    public void UsagePreservesUnknownValuesAndResetsWithSession()
    {
        var usage = new UsageTracker();
        usage.BeginTurn("first", DateTimeOffset.UtcNow);
        usage.RecordUsage("missing", new() { Model = "model-a" });
        usage.RecordUsage("negative", new() { Model = "model-a", CopilotUsage = new() { TotalNanoAiu = -1 } });
        Assert.Null(usage.Info.NanoAiu);
        Assert.Equal(2, usage.Info.UnreportedCostCalls);
        usage.RecordUsage("zero", new() { Model = "model-a", CopilotUsage = new() { TotalNanoAiu = 0 } });
        Assert.Equal(0d, usage.Info.NanoAiu);
        Assert.Null(Assert.Single(usage.Turns).InputTokens);
        usage.RecordContext(new() { CurrentTokens = 1200, TokenLimit = 8000, SystemTokens = 400,
            ToolDefinitionsTokens = 300, ConversationTokens = 500, MessagesLength = 4 });
        Assert.Equal(1200d, usage.Info.CurrentTokens);
        usage.Reset();
        Assert.Empty(usage.Turns);
        Assert.Null(usage.CurrentTurnId);
        Assert.Null(usage.Info.CurrentTokens);
        Assert.Null(usage.Info.NanoAiu);
        Assert.Equal(0, usage.Info.UnreportedCostCalls);
    }

    [Fact]
    public void AccountSignInUsesDeviceCodeAndKeepsNormalWindowsEnvironment()
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var method = typeof(WinDbgChatView.ChatPane).GetMethod("CreateSignInStartInfo", flags)!;
        var start = Assert.IsType<System.Diagnostics.ProcessStartInfo>(method.Invoke(null, ["copilot.exe", "C:\\temp"]));
        Assert.EndsWith("\\WindowsPowerShell\\v1.0\\powershell.exe", start.FileName);
        Assert.Equal(new[] { "-NoLogo", "-NoProfile", "-Command",
            "& $env:WINDBG_COPILOT_SIGNIN_CLI login --device-code 2>&1 | ForEach-Object { $_.ToString() } | Out-Host; exit $LASTEXITCODE" }, start.ArgumentList);
        Assert.Equal("copilot.exe", start.Environment["WINDBG_COPILOT_SIGNIN_CLI"]);
        Assert.False(start.UseShellExecute);
        Assert.False(start.RedirectStandardOutput);
        Assert.Equal("C:\\temp", start.Environment["COPILOT_HOME"]);
        Assert.Equal(Environment.GetEnvironmentVariable("SystemRoot"), start.Environment["SystemRoot"]);
        foreach (var name in new[] { "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN" }) Assert.False(start.Environment.ContainsKey(name));
    }

    [Fact]
    public void AccountSignInFindsInstalledCliOnlyInAbsoluteSearchDirectories()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "copilot lookup & test " + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            var method = typeof(WinDbgChatView.ChatPane).GetMethod("FindInstalledCommand",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            string[] names = ["copilot.exe", "copilot.cmd"];
            Assert.Null(method.Invoke(null, [";.;relative;", names]));
            Assert.Null(method.Invoke(null, [directory, names]));
            var script = System.IO.Path.Combine(directory, "copilot.cmd");
            System.IO.File.WriteAllText(script, "@exit /b 0");
            Assert.Equal(script, method.Invoke(null, [$";.;\"{directory}\";", names]));
            var executable = System.IO.Path.Combine(directory, "copilot.exe");
            System.IO.File.WriteAllText(executable, "not executed");
            Assert.Equal(executable, method.Invoke(null, [directory, names]));
            Assert.Null(method.Invoke(null, [directory, new[] { "winget.exe" }]));
        }
        finally { System.IO.Directory.Delete(directory, true); }
    }

    [Fact]
    public void AccountSignInInstallerUsesOfficialWingetPackageWithoutElevationOrAutoConsent()
    {
        var method = typeof(WinDbgChatView.ChatPane).GetMethod("CreateCopilotInstallStartInfo",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var path = "C:\\Program Files\\WindowsApps\\winget.exe";
        var start = Assert.IsType<System.Diagnostics.ProcessStartInfo>(method.Invoke(null, [path]));
        Assert.Equal(path, start.FileName);
        Assert.True(start.UseShellExecute);
        Assert.Empty(start.Verb);
        Assert.False(start.CreateNoWindow);
        Assert.Equal(new[] { "install", "--id", "GitHub.Copilot", "--exact", "--source", "winget", "--scope", "user" }, start.ArgumentList);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public async Task SignInConsoleForwardsCliOutputAndExitCode(int exitCode)
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "copilot console & test " + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        try
        {
            var cli = System.IO.Path.Combine(directory, "fake cli.cmd");
            await System.IO.File.WriteAllTextAsync(cli,
                $"@echo off\r\necho Simulated authorization instructions\r\necho arguments: %1 %2\r\necho Simulated diagnostic 1>&2\r\nexit /b {exitCode}\r\n");
            var method = typeof(WinDbgChatView.ChatPane).GetMethod("CreateSignInStartInfo",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var start = (System.Diagnostics.ProcessStartInfo)method.Invoke(null, [cli, directory])!;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.CreateNoWindow = true;
            using var process = System.Diagnostics.Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            var text = await output;
            Assert.Empty(await error);
            Assert.Contains("Simulated authorization instructions", text);
            Assert.Contains("arguments: login --device-code", text);
            Assert.Contains("Simulated diagnostic", text);
            Assert.DoesNotContain("NativeCommandError", text);
            Assert.DoesNotContain("CategoryInfo", text);
            Assert.DoesNotContain("FullyQualifiedErrorId", text);
            Assert.Equal(exitCode, process.ExitCode);
        }
        finally { System.IO.Directory.Delete(directory, true); }
    }

    [Fact]
    public void InProcessRuntimePathPreservesEnvironmentAndRejectsConflictingOverrides()
    {
        var configure = typeof(ChatRuntime).GetMethod("ConfigureRuntimePath",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "copilot-runtime-test-" + Guid.NewGuid().ToString("N"));
        var native = RuntimeAssets.NativeDirectory(directory);
        System.IO.Directory.CreateDirectory(native);
        var names = new[] { "SystemRoot", "PATH", "TEMP", "USERPROFILE", "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN" };
        var original = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        var previousPath = Environment.GetEnvironmentVariable("COPILOT_CLI_PATH");
        try
        {
            Environment.SetEnvironmentVariable("COPILOT_CLI_PATH", null);
            var missing = Assert.Throws<System.Reflection.TargetInvocationException>(() => configure.Invoke(null, [directory]));
            Assert.IsType<System.IO.FileNotFoundException>(missing.InnerException);
            Assert.Null(Environment.GetEnvironmentVariable("COPILOT_CLI_PATH"));
            foreach (var name in new[] { "copilot-runtime.exe", "runtime.node", "copilot_runtime.dll" })
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(native, name), [1]);
            configure.Invoke(null, [directory]);
            var expected = System.IO.Path.Combine(native, "copilot-runtime.exe");
            Assert.Equal(expected, Environment.GetEnvironmentVariable("COPILOT_CLI_PATH"));
            configure.Invoke(null, [directory]);
            foreach (var name in names) Assert.Equal(original[name], Environment.GetEnvironmentVariable(name));
            Environment.SetEnvironmentVariable("COPILOT_CLI_PATH", "C:\\another-runtime\\copilot-runtime.exe");
            var conflict = Assert.Throws<System.Reflection.TargetInvocationException>(() => configure.Invoke(null, [directory]));
            Assert.IsType<InvalidOperationException>(conflict.InnerException);
            Assert.Equal("C:\\another-runtime\\copilot-runtime.exe", Environment.GetEnvironmentVariable("COPILOT_CLI_PATH"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("COPILOT_CLI_PATH", previousPath);
            System.IO.Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void DockingExportRetainsItsPersistedName()
    {
        using var catalog = new System.ComponentModel.Composition.Hosting.TypeCatalog(typeof(WinDbgChatView.ChatExtension), typeof(WinDbgChatView.ChatRibbon));
        var export = Assert.Single(catalog.Parts.SelectMany(part => part.ExportDefinitions),
            item => item.ContractName == System.ComponentModel.Composition.AttributedModelServices.GetContractName(typeof(DbgX.Interfaces.IDbgToolWindow)));
        Assert.Equal("OssCopilotChat", Assert.IsType<string>(export.Metadata["Name"]));
        var ribbon = Assert.Single(catalog.Parts.SelectMany(part => part.ExportDefinitions),
            item => item.ContractName == System.ComponentModel.Composition.AttributedModelServices.GetContractName(typeof(DbgX.Interfaces.IDbgRibbonTab)));
        Assert.Equal("OssCopilotRibbonTab", Assert.IsType<string>(ribbon.Metadata["Name"]));
        Assert.Equal(int.MinValue, Convert.ToInt32(ribbon.Metadata["Order"]));
    }

    [Fact]
    public void DbgReporterSinkHonorsLevelAndRoutesSeverity()
    {
        var reporter = new RecordingReporter();
        var type = typeof(WinDbgChatView.ChatExtension).Assembly.GetType("WinDbgChatView.DbgReporterLogSink", true)!;
        var sink = Assert.IsAssignableFrom<IChatLogSink>(Activator.CreateInstance(type,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic,
            null, [reporter, ChatLogLevel.Warning], null));

        sink.Log(ChatLogLevel.Information, "test", "ignored");
        sink.Log(ChatLogLevel.Warning, "test", "warning");
        var failure = new InvalidOperationException("failure");
        sink.Log(ChatLogLevel.Error, "test", "error", failure);

        Assert.Empty(reporter.Information);
        Assert.Single(reporter.Warnings, "[WinDbgCopilotChat] [test] warning");
        Assert.Single(reporter.Errors, item => item.Message == "[WinDbgCopilotChat] [test] error" && item.Exception == failure);
    }

    [Fact]
    public void MissingUiStillReturnsValidDockingContent()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var extension = new WinDbgChatView.ChatExtension();
                var ribbon = new WinDbgChatView.ChatRibbon();
                var tab = Assert.IsType<Fluent.RibbonTabItem>(ribbon.Tab);
                Assert.Equal("Copilot", tab.Header);
                var ribbonGroup = Assert.Single(tab.Groups);
                var chatButton = Assert.IsType<Fluent.Button>(Assert.Single(ribbonGroup.Items.Cast<object>()));
                Assert.Equal("Chat", chatButton.Header);
                Assert.Same(tab, ribbon.Tab);
                var view = extension.GetToolWindowView(null!);
                var control = Assert.IsType<DbgX.Interfaces.UI.ToolWindowView>(view);
                Assert.IsType<System.Windows.Controls.TextBlock>(control.Content);
                var title = DbgX.Interfaces.UI.ToolWindowView.GetTabTitle(view);
                Assert.NotNull(title);
                Assert.Equal("Copilot Chat", title.Title);
                Assert.True(DbgX.Interfaces.UI.ToolWindowView.GetIsWindowPersisted(view));
                var commands = DbgX.Interfaces.UI.ToolWindowView.GetToolWindowCommands(view);
                var about = Assert.Single(commands.Items);
                Assert.Equal("About this extension", about.Header);
                Assert.True(about.Command.CanExecute(null));
            }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void BootstrapDoesNotReferenceUiOrWebView()
    {
        var references = typeof(WinDbgChatView.ChatExtension).Assembly.GetReferencedAssemblies();
        Assert.DoesNotContain(references, name => name.Name == "WinDbgCopilot.UI"
            || name.Name!.StartsWith("Microsoft.Web.WebView2", StringComparison.Ordinal));
    }

    [Fact]
    public void IsolatedUiUsesPrivateWebViewAndSharedHostTypes()
    {
        var path = typeof(WinDbgChatView.ChatPane).Assembly.Location;
        var context = new WinDbgChatView.UiAssemblyLoadContext(path);
        var ui = context.LoadFromAssemblyPath(path);
        var pane = ui.GetType("WinDbgChatView.ChatPane", true)!;
        Assert.True(typeof(System.Windows.FrameworkElement).IsAssignableFrom(pane));
        Assert.NotSame(typeof(WinDbgChatView.ChatPane).Assembly, ui);
        foreach (var shared in new[] { typeof(IChatRuntime).Assembly, typeof(DbgX.Interfaces.Services.IDbgConsole).Assembly })
            Assert.Same(shared, context.LoadFromAssemblyName(shared.GetName()));
        foreach (var hostAssembly in new[] { typeof(Microsoft.Web.WebView2.Core.CoreWebView2Environment).Assembly,
            typeof(Microsoft.Web.WebView2.Wpf.WebView2).Assembly })
        {
            var isolated = context.LoadFromAssemblyName(hostAssembly.GetName());
            Assert.NotSame(hostAssembly, isolated);
            Assert.Same(context, System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(isolated));
        }
    }

    [Fact]
    public async Task ApprovalIsBoundToOneRequestAndCannotBeReplayed()
    {
        var gate = new ApprovalGate();
        var pending = gate.RequestAsync("execute", "k", CancellationToken.None);
        Assert.False(pending.IsCompleted);
        var request = Assert.Single(gate.Pending);
        Assert.False(gate.Resolve("forged", true));
        Assert.True(gate.Resolve(request.Id, true));
        Assert.False(gate.Resolve(request.Id, true));
        Assert.True(await pending);
        Assert.Empty(gate.Pending);
    }

    [Fact]
    public async Task CancellationDeniesPendingOutputSharing()
    {
        var gate = new ApprovalGate();
        using var cancellation = new CancellationTokenSource();
        var pending = gate.RequestAsync("share", "private output", cancellation.Token);
        cancellation.Cancel();
        Assert.False(await pending);
        Assert.Empty(gate.Pending);
    }

    [Fact]
    public async Task ResetDeniesAllWaiters()
    {
        var gate = new ApprovalGate();
        var first = gate.RequestAsync("execute", "k", CancellationToken.None);
        var second = gate.RequestAsync("share", "result", CancellationToken.None);
        gate.CancelAll();
        Assert.False(await first);
        Assert.False(await second);
        Assert.Empty(gate.Pending);
    }

    private sealed class FakeDebugger : IDebuggerAdapter
    {
        public TargetInfo Current { get; set; } = Target;
        public int Executions { get; private set; }
        public Action? OnExecute { get; set; }
        public Action? OnGetDetails { get; set; }
        public Task<TargetInfo> GetTargetAsync(CancellationToken cancellationToken) => Task.FromResult(Current);
        public Task<string> GetTargetDetailsAsync(CancellationToken cancellationToken)
        {
            OnGetDetails?.Invoke();
            return Task.FromResult("target-details");
        }
        public Task<string> ExecuteAsync(string command, TargetInfo expectedTarget, CancellationToken cancellationToken)
        {
            Executions++;
            OnExecute?.Invoke();
            return Task.FromResult("sensitive-output");
        }
    }

    #pragma warning disable MCPSDK001
    [Fact]
    public async Task DeniedToolNeverTouchesDebugger()
    {
        await using var runtime = new ChatRuntime();
        var debugger = new FakeDebugger();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ChatRuntime).GetField("_debugger", flags)!.SetValue(runtime, debugger);
        typeof(ChatRuntime).GetField("_busy", flags)!.SetValue(runtime, true);
        typeof(ChatRuntime).GetField("_cancellation", flags)!.SetValue(runtime, new CancellationTokenSource());
        var config = (Copilot.CreateSessionOptions)typeof(ChatRuntime).GetMethod("Configure", flags)!
            .MakeGenericMethod(typeof(Copilot.CreateSessionOptions)).Invoke(runtime, [new Copilot.CreateSessionOptions()])!;
        Assert.Null(await config.Hooks.Handlers!.OnPreToolUse!(new Copilot.PreToolUseHookInput {
            SessionId = runtime.Snapshot.SessionId, ToolCallId = "denied", ToolName = "debugger_command",
            ToolArgs = System.Text.Json.JsonSerializer.SerializeToElement(new { command = "k" })
        }, new Copilot.HookInvocation()));
        Assert.Empty(runtime.Snapshot.Approvals);
        var pending = config.Permissions.OnRequest!(new Copilot.PermissionRequestCustomTool {
            ToolName = "debugger_command", ToolDescription = "Synthetic command", ToolCallId = "denied",
            Args = System.Text.Json.JsonSerializer.SerializeToElement(new { command = "k" })
        }, new Copilot.PermissionInvocation { SessionId = runtime.Snapshot.SessionId });
        var approval = Assert.Single(runtime.Snapshot.Approvals);
        Assert.Equal("permission", approval.Kind);
        runtime.ResolveApproval(runtime.Snapshot.SessionId, approval.Id, false);
        Assert.IsType<Rpc.PermissionDecisionReject>(await pending);
        Assert.Equal(0, debugger.Executions);
    }
    #pragma warning restore MCPSDK001

    [Fact]
    public async Task AutoExecutionAlsoApprovesOutputConsent()
    {
        var debugger = new FakeDebugger();
        var gate = new ApprovalGate();
        var call = new DebuggerTool(debugger, gate).ExecuteAsync("k", Target, ApprovalMode.ApproveAll, CancellationToken.None);
        Assert.Equal(1, debugger.Executions);
        Assert.Equal("sensitive-output", await call);
        Assert.Empty(gate.Pending);
    }

    [Fact]
    public async Task ReturningToAskModeDuringExecutionRequiresSharingConsent()
    {
        var mode = ApprovalMode.ApproveAll;
        var debugger = new FakeDebugger { OnExecute = () => mode = ApprovalMode.AskEveryTime };
        var gate = new ApprovalGate();
        var call = new DebuggerTool(debugger, gate, getMode: () => mode).ExecuteAsync("k", Target, mode, CancellationToken.None);
        var pending = Assert.Single(gate.Pending);
        Assert.Equal("share", pending.Kind);
        gate.Resolve(pending.Id, false);
        Assert.DoesNotContain("sensitive-output", await call);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AssistedOutputSharingRemainsExplicitAfterSwitchingToApproveAll(bool approved)
    {
        var mode = ApprovalMode.Assisted;
        var debugger = new FakeDebugger();
        var gate = new ApprovalGate();
        var call = new DebuggerTool(debugger, gate, getMode: () => mode)
            .ExecuteAsync("k", Target, mode, CancellationToken.None);
        var share = Assert.Single(gate.Pending);
        Assert.Equal(1, debugger.Executions);
        Assert.Equal("share", share.Kind);
        Assert.True(share.RequiresIndividualApproval);
        mode = ApprovalMode.ApproveAll;
        gate.ApproveAutomatic();
        Assert.False(call.IsCompleted);
        gate.Resolve(share.Id, approved);
        Assert.Equal(approved ? "sensitive-output" : "User withheld debugger output.", await call);
    }

    [Theory]
    [InlineData(ApprovalMode.AskEveryTime)]
    [InlineData(ApprovalMode.Assisted)]
    [InlineData(ApprovalMode.ApproveAll)]
    public async Task SdkApprovedExecutionRejectsAChangedTargetBeforeRunningTheCommand(ApprovalMode mode)
    {
        var reviewed = new TargetInfo(true, DebuggingMode.Dump, "DumpUser", "Stopped");
        var debugger = new FakeDebugger { Current = new(true, DebuggingMode.Live, "LiveUser", "Stopped") };
        var gate = new ApprovalGate();
        var result = await new DebuggerTool(debugger, gate)
            .ExecuteAsync("k", reviewed, mode, CancellationToken.None);
        Assert.Contains("target state changed", result);
        Assert.Equal(0, debugger.Executions);
        Assert.Empty(gate.Pending);
    }

    [Fact]
    public async Task TargetInformationNeedsNoConsent()
    {
        var debugger = new FakeDebugger();
        var gate = new ApprovalGate();
        var tool = new DebuggerTool(debugger, gate);
        Assert.Equal("target-details", await tool.GetTargetDetailsAsync(ApprovalMode.AskEveryTime, CancellationToken.None));
        Assert.Equal("target-details", await tool.GetTargetDetailsAsync(ApprovalMode.ApproveAll, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.GetTargetDetailsAsync(ApprovalMode.AskEveryTime, new CancellationToken(true)));
        Assert.Empty(gate.Pending);
        Assert.Equal(0, debugger.Executions);
    }

    [Fact]
    public async Task MissingTargetAfterSdkApprovalPreventsExecution()
    {
        var debugger = new FakeDebugger { Current = new(false) };
        var gate = new ApprovalGate();
        var call = new DebuggerTool(debugger, gate).ExecuteAsync("k", Target, ApprovalMode.AskEveryTime, CancellationToken.None);
        Assert.Contains("No stopped debug target", await call);
        Assert.Equal(0, debugger.Executions);
    }

    [Fact]
    public async Task IsolatedCoreSharesOnlyTheContractIdentity()
    {
        var path = typeof(ChatRuntime).Assembly.Location;
        var context = new WinDbgChatView.CopilotAssemblyLoadContext(path);
        var assembly = context.LoadFromAssemblyPath(path);
        var instance = Activator.CreateInstance(assembly.GetType("ChatCore.ChatRuntime", true)!, new RecordingLogSink());
        var runtime = Assert.IsAssignableFrom<IChatRuntime>(instance);
        Assert.NotSame(typeof(ChatRuntime).Assembly, runtime.GetType().Assembly);
        Assert.Same(context, System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(runtime.GetType().Assembly));
        Assert.Equal(ApprovalMode.AskEveryTime, runtime.Snapshot.Mode);
        Assert.False(runtime.ResolveApproval("stale-session", "forged", true));
        await runtime.DisposeAsync();
    }

    private sealed class RecordingLogSink : IChatLogSink
    {
        public List<(ChatLogLevel Level, string Category, string Message, Exception? Exception)> Entries { get; } = [];
        public ChatLogLevel MinimumLevel => ChatLogLevel.Debug;
        public void Log(ChatLogLevel level, string category, string message, Exception? exception = null) =>
            Entries.Add((level, category, message, exception));
    }

    private sealed class RecordingReporter : DbgX.Interfaces.Listeners.IDbgReporter
    {
        public List<string> Information { get; } = [];
        public List<string> Warnings { get; } = [];
        public List<(string Message, Exception? Exception)> Errors { get; } = [];
        public void Info(string message) => Information.Add(message);
        public void Warning(string message) => Warnings.Add(message);
        public void Error(bool isFatal, string message) => Errors.Add((message, null));
        public void Error(bool isFatal, Exception exception, string message) => Errors.Add((message, exception));
    }
}