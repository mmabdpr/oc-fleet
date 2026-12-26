using System.Text.Json;
using System.Text.Json.Nodes;
using OcFleet.Core;

namespace OcFleet.Engine;

/// <summary>
/// Narrow write port that replaces the model and effort sections of the fleet
/// config. The accepted-config port stays read-only.
/// </summary>
internal interface IEngineConfigWritePort
{
    /// <summary>Replaces <c>agent_models</c>, <c>review_models</c>, and <c>effort_pins</c> atomically.</summary>
    void Replace(string root, ModelSelectionEdit edit);
}

/// <summary>Narrow read port over the models the host can run.</summary>
internal interface IModelCatalogPort
{
    /// <summary>Lists known <c>provider/model</c> ids; throws when the catalog is unavailable.</summary>
    IReadOnlyCollection<string> Models(string root);
}

/// <summary>
/// Query: the effective model and effort per role from the accepted config,
/// with global-override conflicts and loop recovery state. It holds no write
/// port and never touches the loop session.
/// </summary>
internal sealed class ModelSelectionQuery(IEngineConfigPort configs, IOpenCodeOverrideReader? overrides)
{
    public ModelSelectionsView Read(string root, string? loopModel)
    {
        FleetConfig config = configs.Load(root);
        return Project(root, config, ModelSelectionEdit.From(config), loopModel);
    }

    public ModelSelectionsView Project(string root, FleetConfig config, ModelSelectionEdit selections, string? loopModel)
    {
        OverrideReport? report = overrides is null
            ? null
            : OpenCodeOverrideDetector.Detect(selections.ToAgentModels(), overrides.Read(root));
        return ModelSelectionResolver.Resolve(selections, config.EffortLevels, report, loopModel);
    }
}

/// <summary>
/// Command: validates a request completely, then performs one config replace
/// and returns the resulting read model. It never recovers or restarts the loop.
/// </summary>
internal sealed class SetModelSelectionsHandler(
    IEngineConfigPort configs,
    IModelCatalogPort catalog,
    IEngineConfigWritePort writer,
    ModelSelectionQuery query)
{
    public ModelSelectionsView Handle(string root, ModelSelectionRequest request, string? loopModel)
    {
        FleetConfig config = configs.Load(root);
        IReadOnlyCollection<string> known = request.Models.Count == 0 ? [] : catalog.Models(root);
        IReadOnlyList<ModelSelectionProblem> problems = ModelSelectionValidator.Validate(request, known, config.EffortLevels);
        if (problems.Count > 0)
        {
            throw new FleetException(
                "invalid model selection: " + string.Join("; ", problems.Select(static p => $"{p.Role} {p.Reason}")),
                "invalid_model_selection");
        }

        ModelSelectionEdit edit = ModelSelectionEdit.From(config).Apply(request);
        writer.Replace(root, edit);
        return query.Project(root, config, edit, loopModel);
    }
}

/// <summary>Parses wire parameters for the two model selection routes.</summary>
internal sealed class ModelSelectionOperation(string root, ModelSelectionQuery query, SetModelSelectionsHandler? handler)
{
    public static ModelSelectionOperation Create(string root, EnginePorts ports)
    {
        var query = new ModelSelectionQuery(ports.Configs, ports.Overrides);
        return new ModelSelectionOperation(
            root,
            query,
            ports.ConfigWriter is { } writer && ports.ModelCatalog is { } catalog
                ? new SetModelSelectionsHandler(ports.Configs, catalog, writer, query)
                : null);
    }

    public ModelSelectionsView Query(JsonElement parameters) => query.Read(root, LoopModel(parameters));

    public ModelSelectionsView Set(JsonElement parameters)
    {
        var request = new ModelSelectionRequest(Strings(parameters, "models"), Strings(parameters, "efforts"));
        return (handler ?? throw new FleetException("model selection is not available", "model_selection_unavailable"))
            .Handle(root, request, LoopModel(parameters));
    }

    private static string? LoopModel(JsonElement parameters) =>
        parameters.ValueKind == JsonValueKind.Object
        && parameters.TryGetProperty("loop_model", out JsonElement value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static Dictionary<string, string> Strings(JsonElement parameters, string name)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty(name, out JsonElement section))
        {
            return result;
        }

        if (section.ValueKind != JsonValueKind.Object)
        {
            throw new FleetException($"{name} must be an object of role to value", "invalid_params");
        }

        foreach (JsonProperty property in section.EnumerateObject())
        {
            result[property.Name] = property.Value.ValueKind == JsonValueKind.String
                ? property.Value.GetString()!
                : throw new FleetException($"{name}.{property.Name} must be a string", "invalid_params");
        }

        return result;
    }
}

/// <summary>
/// Writes the selection sections into <c>.fleet/config.json</c> with a
/// temp-then-rename replace. Every other key is preserved as written; a failed
/// write leaves the previous file untouched.
/// </summary>
internal sealed class AtomicConfigWriter(IFleetFileSystem files) : IEngineConfigWritePort
{
    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    public void Replace(string root, ModelSelectionEdit edit)
    {
        var path = Path.Combine(root, FleetRoot.FleetDir, FleetRoot.ConfigName);
        JsonObject document = Read(path);
        document["agent_models"] = Section(edit.AgentModels);
        document["review_models"] = Section(edit.ReviewModels);
        document["effort_pins"] = Section(edit.EffortPins);
        var temporary = $"{path}.{files.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            files.CreateDirectory(Path.GetDirectoryName(path)!);
            files.WriteAllText(temporary, document.ToJsonString(WriteOptions) + files.NewLine);
            files.Move(temporary, path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Discard(temporary);
            throw new FleetException($"cannot write fleet config {path}: {exception.Message}", "config_write_failed");
        }
    }

    private JsonObject Read(string path)
    {
        string text;
        try
        {
            text = files.ReadAllText(path);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FleetException($"cannot read fleet config {path}: {exception.Message}", "invalid_config");
        }

        try
        {
            return JsonNode.Parse(text, null, ReadOptions) as JsonObject
                   ?? throw new FleetException($"fleet config {path} must be a JSON object", "invalid_config");
        }
        catch (JsonException exception)
        {
            throw new FleetException($"cannot read fleet config {path}: {exception.Message}", "invalid_config");
        }
    }

    private static JsonObject Section(IReadOnlyDictionary<string, string> values)
    {
        var section = new JsonObject();
        foreach (KeyValuePair<string, string> pair in values.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            section[pair.Key] = pair.Value;
        }

        return section;
    }

    private void Discard(string temporary)
    {
        try
        {
            files.DeleteFile(temporary);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The original config is intact; a leftover scratch file is harmless.
        }
    }
}

/// <summary>Lists runnable models through the host's own <c>models</c> listing.</summary>
internal sealed class OpenCodeModelCatalog(IEngineProcessPort processes, IEngineConfigPort configs) : IModelCatalogPort
{
    private const int TimeoutMilliseconds = 30_000;

    public IReadOnlyCollection<string> Models(string root)
    {
        ProcessResult result;
        try
        {
            result = processes.Run(configs.Load(root).OpencodeBin, ["models"], root, TimeoutMilliseconds);
        }
        catch (FleetException exception)
        {
            throw Unavailable(exception.Message);
        }

        if (result.TimedOut)
        {
            throw Unavailable("the model listing timed out");
        }

        return result.ExitCode == 0
            ? result.StdOut
                .Split('\n')
                .Select(static line => line.Trim())
                .Where(static line => line.Length > 0)
                .ToList()
            : throw Unavailable($"the model listing exited {result.ExitCode}");
    }

    private static FleetException Unavailable(string reason) =>
        new($"model catalog unavailable: {reason}", "model_catalog_unavailable");
}
