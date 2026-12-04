using System.Text.Json;
using Contracts;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace ChatCore;

public sealed class QuestionGate
{
    private readonly object _sync = new();
    private readonly Dictionary<string, (UserQuestion Question, TaskCompletionSource<ElicitationResult> Completion)> _pending = [];
    public event Action? Changed;
    public UserQuestion[] Pending { get { lock (_sync) return _pending.Values.Select(item => item.Question).ToArray(); } }

    public async Task<ElicitationResult> RequestAsync(ElicitationContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Mode is { } mode && mode != ElicitationRequestedMode.Form)
            throw new NotSupportedException("URL-based questions are not supported. No URL was opened.");
        var schema = context.RequestedSchema ?? throw new NotSupportedException("The question has no form schema.");
        if (schema.Type != "object" || schema.Properties is null || schema.Properties.Count > 32)
            throw new NotSupportedException("Questions require an object with at most 32 fields.");
        var required = new HashSet<string>(schema.Required ?? [], StringComparer.Ordinal);
        if (required.Except(schema.Properties.Keys).Any())
            throw new NotSupportedException("The question requires an undefined field.");
        var fields = schema.Properties.Select(item => ParseField(item.Key, JsonSerializer.SerializeToElement(item.Value), required.Contains(item.Key))).ToArray();
        var question = new UserQuestion(Guid.NewGuid().ToString("N"), context.Message, context.ElicitationSource, fields);
        if (JsonSerializer.Serialize(question).Length > 100_000)
            throw new NotSupportedException("The question form is too large.");
        var completion = new TaskCompletionSource<ElicitationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sync) _pending.Add(question.Id, (question, completion));
        using var registration = cancellationToken.Register(() => Resolve(question.Id, "cancel", null, interactive: false));
        Changed?.Invoke();
        try { return await completion.Task.ConfigureAwait(false); }
        finally
        {
            lock (_sync) _pending.Remove(question.Id);
            Changed?.Invoke();
        }
    }

    public bool Resolve(string id, string action, Dictionary<string, JsonElement>? values, bool interactive = true)
    {
        lock (_sync)
        {
            if (!_pending.TryGetValue(id, out var item)) return false;
            var resultAction = action switch
            {
                "accept" => UIElicitationResponseAction.Accept,
                "decline" => UIElicitationResponseAction.Decline,
                "cancel" => UIElicitationResponseAction.Cancel,
                _ => throw new ArgumentException("Invalid question response action.")
            };
            Dictionary<string, object>? content = null;
            if (action == "accept")
            {
                values ??= [];
                if (values.Keys.Except(item.Question.Fields.Select(field => field.Name)).Any())
                    throw new ArgumentException("The answer contains an unknown field.");
                if (JsonSerializer.Serialize(values).Length > 100_000)
                    throw new ArgumentException("The answer is too large.");
                foreach (var field in item.Question.Fields)
                {
                    if (values.TryGetValue(field.Name, out var value)) ValidateValue(field, value);
                    else if (field.Required) throw new ArgumentException($"An answer is required for '{field.Title}'.");
                }
                content = values.ToDictionary(pair => pair.Key, pair => (object)pair.Value.Clone());
            }
            _pending.Remove(id);
            return item.Completion.TrySetResult(new()
            {
                Action = resultAction,
                Content = content,
                DecisionContext = interactive ? new()
                {
                    Outcome = PermissionDecisionOutcome.PromptedUser,
                    Source = PermissionDecisionSource.HumanResponse,
                    ResponseCapability = PermissionResponseCapability.Interactive,
                    Surface = PermissionDecisionSurface.Sdk
                } : null
            });
        }
    }

    private static QuestionField ParseField(string name, JsonElement schema, bool required)
    {
        if (schema.ValueKind != JsonValueKind.Object || string.IsNullOrEmpty(name))
            throw new NotSupportedException("Question fields must have names and object schemas.");
        string? Text(string key) => schema.TryGetProperty(key, out var value) ? value.GetString() : null;
        var type = Text("type") ?? (schema.TryGetProperty("oneOf", out _) ? "string" : null);
        string[] constraints = type switch
        {
            "string" => ["enum", "enumNames", "oneOf", "minLength", "maxLength"],
            "number" or "integer" => ["minimum", "maximum"],
            "boolean" => [],
            "array" => ["items", "minItems", "maxItems", "uniqueItems"],
            _ => throw new NotSupportedException($"Unsupported question field type: {type ?? "(missing)"}.")
        };
        foreach (var property in schema.EnumerateObject())
            if (property.Name is not ("type" or "title" or "description" or "default") && !constraints.Contains(property.Name))
                throw new NotSupportedException($"Unsupported question constraint: {property.Name}.");
        QuestionChoice[]? choices = null;
        if (type == "string" && (schema.TryGetProperty("enum", out _) || schema.TryGetProperty("oneOf", out _)))
            choices = ParseChoices(schema, "oneOf");
        if (type == "array")
        {
            if (!schema.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Object)
                throw new NotSupportedException("Multi-select questions require string choices.");
            foreach (var property in items.EnumerateObject())
                if (property.Name is not ("type" or "enum" or "enumNames" or "anyOf"))
                    throw new NotSupportedException($"Unsupported multi-select constraint: {property.Name}.");
            if (items.TryGetProperty("type", out var itemType) && itemType.GetString() != "string")
                throw new NotSupportedException("Multi-select questions require string choices.");
            if (schema.TryGetProperty("uniqueItems", out var unique) && unique.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new NotSupportedException("Invalid uniqueItems constraint.");
            choices = ParseChoices(items, "anyOf");
        }
        int? Count(string key)
        {
            if (!schema.TryGetProperty(key, out var value)) return null;
            if (!value.TryGetInt32(out var count) || count < 0)
                throw new NotSupportedException($"Invalid question constraint: {key}.");
            return count;
        }
        double? Number(string key)
        {
            if (!schema.TryGetProperty(key, out var value)) return null;
            if (!value.TryGetDouble(out var number) || !double.IsFinite(number))
                throw new NotSupportedException($"Invalid question constraint: {key}.");
            return number;
        }
        var field = new QuestionField(name, Text("title") ?? name, type, required, Text("description"), choices,
            schema.TryGetProperty("default", out var initial) ? initial.Clone() : null,
            Number("minimum"), Number("maximum"), Count("minLength"), Count("maxLength"), Count("minItems"), Count("maxItems"));
        if (field.Minimum > field.Maximum || field.MinLength > field.MaxLength || field.MinItems > field.MaxItems)
            throw new NotSupportedException("Question constraints have an invalid range.");
        if (field.Default is { } defaultValue) ValidateValue(field, defaultValue);
        return field;
    }

    private static QuestionChoice[] ParseChoices(JsonElement schema, string variant)
    {
        if (schema.TryGetProperty("enumNames", out _) && !schema.TryGetProperty("enum", out _))
            throw new NotSupportedException("Choice labels require enumerated choices.");
        QuestionChoice[] choices;
        if (schema.TryGetProperty("enum", out var values))
        {
            if (schema.TryGetProperty(variant, out _))
                throw new NotSupportedException("Combining enum and choice alternatives is not supported.");
            var labels = schema.TryGetProperty("enumNames", out var names) ? names.EnumerateArray().Select(value => value.GetString()).ToArray() : null;
            choices = values.EnumerateArray().Select((value, index) =>
            {
                var text = value.GetString() ?? throw new NotSupportedException("Choices must be strings.");
                return new QuestionChoice(text, labels is not null && index < labels.Length ? labels[index] ?? text : text);
            }).ToArray();
            if (labels is not null && labels.Length != choices.Length)
                throw new NotSupportedException("Choice labels do not match the choices.");
        }
        else if (schema.TryGetProperty(variant, out var alternatives))
        {
            choices = alternatives.EnumerateArray().Select(option =>
            {
                foreach (var property in option.EnumerateObject())
                    if (property.Name is not ("const" or "title" or "type"))
                        throw new NotSupportedException($"Unsupported choice constraint: {property.Name}.");
                if (option.TryGetProperty("type", out var type) && type.GetString() != "string")
                    throw new NotSupportedException("Choices must be strings.");
                var value = option.GetProperty("const").GetString() ?? throw new NotSupportedException("Choices must be strings.");
                return new QuestionChoice(value, option.TryGetProperty("title", out var title) ? title.GetString() ?? value : value);
            }).ToArray();
        }
        else throw new NotSupportedException("Multi-select questions require enumerated choices.");
        if (choices.Length == 0 || choices.Select(choice => choice.Value).Distinct(StringComparer.Ordinal).Count() != choices.Length)
            throw new NotSupportedException("Question choices must be nonempty and distinct.");
        return choices;
    }

    private static void ValidateValue(QuestionField field, JsonElement value)
    {
        bool valid;
        switch (field.Type)
        {
            case "string":
                var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : null;
                var length = text?.EnumerateRunes().Count();
                valid = text is not null && text.Length <= 32000 &&
                    !(length < field.MinLength) && !(length > field.MaxLength) &&
                    (field.Choices is null || field.Choices.Any(choice => choice.Value == text));
                break;
            case "number":
            case "integer":
                valid = value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) &&
                    !(number < field.Minimum) && !(number > field.Maximum) && (field.Type != "integer" || Math.Truncate(number) == number);
                break;
            case "boolean":
                valid = value.ValueKind is JsonValueKind.True or JsonValueKind.False;
                break;
            case "array":
                var selected = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : null;
                valid = selected is not null && !(selected.Length < field.MinItems) && !(selected.Length > field.MaxItems) &&
                    selected.All(item => item.ValueKind == JsonValueKind.String && field.Choices!.Any(choice => choice.Value == item.GetString())) &&
                    selected.Select(item => item.GetString()).Distinct(StringComparer.Ordinal).Count() == selected.Length;
                break;
            default:
                valid = false;
                break;
        }
        if (!valid) throw new ArgumentException($"Invalid answer for '{field.Title}'.");
    }
}
