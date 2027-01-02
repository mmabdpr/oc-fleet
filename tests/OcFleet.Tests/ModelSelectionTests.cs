using System.Text;
using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Model and effort selection: pure validator/resolver (state-based unit),
/// command and query through owned ports (collaboration), and the atomic
/// config writer over a temporary directory (collaboration).
/// </summary>
public sealed class ModelSelectionTests : IDisposable
{
    private static readonly string[] Levels = ["low", "medium", "high"];
    private static readonly string[] Catalog = ["prov/model-a", "prov/model-b"];

    private readonly string _root = Directory.CreateTempSubdirectory("model-selection-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static ModelSelectionRequest Request(
        Dictionary<string, string>? models = null,
        Dictionary<string, string>? efforts = null) =>
        new(models ?? [], efforts ?? []);

    private static FleetConfig Config() => new()
    {
        AgentModels = new AgentModels { Fleet = "prov/model-a", FleetLoop = "prov/model-a#low", Worker = "prov/model-b" },
        ReviewModels = new ReviewModels { Primary = "prov/model-a" },
        EffortPins = new EffortPins { ReviewPrimary = "low" },
    };

    // -- validator (state-based unit) --

    [Fact]
    public void ValidateAcceptsKnownModelWithVariantAndKnownEffort()
    {
        // Arrange
        ModelSelectionRequest request = Request(new() { ["worker"] = "prov/model-a#high", ["primary"] = "prov/model-b" }, new() { ["architect"] = "high" });

        // Act
        IReadOnlyList<ModelSelectionProblem> problems = ModelSelectionValidator.Validate(request, Catalog, Levels);

        // Assert
        Assert.Empty(problems);
    }

    [Theory]
    [InlineData("")]
    [InlineData("prov/model a")]
    [InlineData("prov/model-a#")]
    [InlineData("model-a")]
    [InlineData("/model-a")]
    [InlineData("prov/")]
    public void ValidateRejectsMalformedReferenceNamingTheRole(string reference)
    {
        // Arrange
        ModelSelectionRequest request = Request(new() { ["fleet"] = reference });

        // Act
        IReadOnlyList<ModelSelectionProblem> problems = ModelSelectionValidator.Validate(request, Catalog, Levels);

        // Assert
        Assert.Equal("fleet", Assert.Single(problems).Role);
    }

    [Fact]
    public void ValidateRejectsModelOutsideTheCatalog()
    {
        // Arrange
        ModelSelectionRequest request = Request(new() { ["scout"] = "prov/model-z" });

        // Act
        IReadOnlyList<ModelSelectionProblem> problems = ModelSelectionValidator.Validate(request, Catalog, Levels);

        // Assert
        ModelSelectionProblem problem = Assert.Single(problems);
        Assert.Equal(("scout", "model prov/model-z is not in the model catalog"), (problem.Role, problem.Reason));
    }

    [Fact]
    public void ValidateRejectsEveryModelWhenTheCatalogIsEmpty()
    {
        // Arrange
        ModelSelectionRequest request = Request(new() { ["scout"] = "prov/model-a" });

        // Act
        IReadOnlyList<ModelSelectionProblem> problems = ModelSelectionValidator.Validate(request, [], Levels);

        // Assert
        Assert.Contains("catalog is empty", Assert.Single(problems).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateRejectsUnknownRole()
    {
        // Arrange
        ModelSelectionRequest request = Request(new() { ["host-default"] = "prov/model-a" });

        // Act
        IReadOnlyList<ModelSelectionProblem> problems = ModelSelectionValidator.Validate(request, Catalog, Levels);

        // Assert
        Assert.Equal(("host-default", "is not a selectable role"), (Assert.Single(problems).Role, Assert.Single(problems).Reason));
    }

    [Fact]
    public void ValidateRejectsUnknownEffortLevel()
    {
        // Arrange
        ModelSelectionRequest request = Request(efforts: new() { ["primary"] = "extreme" });

        // Act
        IReadOnlyList<ModelSelectionProblem> problems = ModelSelectionValidator.Validate(request, Catalog, Levels);

        // Assert
        ModelSelectionProblem problem = Assert.Single(problems);
        Assert.Equal(("primary", "effort extreme is not one of low, medium, high"), (problem.Role, problem.Reason));
    }

    [Fact]
    public void ValidateRejectsEffortForARoleWithoutEffortPins()
    {
        // Arrange
        ModelSelectionRequest request = Request(efforts: new() { ["worker"] = "low" });

        // Act
        IReadOnlyList<ModelSelectionProblem> problems = ModelSelectionValidator.Validate(request, Catalog, Levels);

        // Assert
        Assert.Equal(("worker", "does not support an effort selection"), (Assert.Single(problems).Role, Assert.Single(problems).Reason));
    }

    [Fact]
    public void ValidateRejectsAnEmptyRequest()
    {
        // Arrange
        ModelSelectionRequest request = Request();

        // Act
        IReadOnlyList<ModelSelectionProblem> problems = ModelSelectionValidator.Validate(request, Catalog, Levels);

        // Assert
        Assert.Equal("request", Assert.Single(problems).Role);
    }

    // -- selections and resolver (state-based unit) --

    [Fact]
    public void EditReadsOnlySetValuesFromTheConfig()
    {
        // Arrange
        FleetConfig config = Config();

        // Act
        var edit = ModelSelectionEdit.From(config);

        // Assert
        Assert.Equal(["fleet", "fleet-loop", "worker"], edit.AgentModels.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("prov/model-a", edit.ModelOf("primary"));
        Assert.Equal("low", edit.EffortOf("primary"));
        Assert.Null(edit.EffortOf("worker"));
    }

    [Fact]
    public void EditApplyChangesOnlyTheRequestedRoles()
    {
        // Arrange
        var edit = ModelSelectionEdit.From(Config());
        ModelSelectionRequest request = Request(new() { ["worker"] = "prov/model-a", ["fallback"] = "prov/model-b" }, new() { ["architect"] = "high", ["primary"] = "medium" });

        // Act
        ModelSelectionEdit applied = edit.Apply(request);

        // Assert
        Assert.Equal(
            (string?[])["prov/model-a", "prov/model-b", "prov/model-a#low", "high", "medium"],
            (string?[])[applied.ModelOf("worker"), applied.ModelOf("fallback"), applied.ModelOf("fleet-loop"), applied.EffortOf("architect"), applied.EffortOf("primary")]);
        Assert.Equal("prov/model-b", edit.ModelOf("worker"));
    }

    [Fact]
    public void EditToAgentModelsCarriesEveryAgentRole()
    {
        // Arrange
        var edit = ModelSelectionEdit.From(Config());

        // Act
        var models = edit.ToAgentModels();

        // Assert
        Assert.Equal("prov/model-a|prov/model-a#low|prov/model-b|", $"{models.Fleet}|{models.FleetLoop}|{models.Worker}|{models.Scout}");
    }

    [Fact]
    public void ResolveReportsTenRolesWithConfigAsTheSource()
    {
        // Arrange
        var edit = ModelSelectionEdit.From(Config());

        // Act
        ModelSelectionsView view = ModelSelectionResolver.Resolve(edit, Levels, null, null);

        // Assert
        Assert.Equal(10, view.Roles.Count);
        Assert.Equal(("repo_config", "unset"), (view.Roles.Single(r => r.Role == "worker").Source, view.Roles.Single(r => r.Role == "scout").Source));
        Assert.Equal(("prov/model-a", "low"), (view.Roles.Single(r => r.Role == "primary").Model, view.Roles.Single(r => r.Role == "primary").Effort));
        Assert.Empty(view.Conflicts);
        Assert.False(view.NeedsRecovery);
    }

    [Fact]
    public void ResolveFlagsAGlobalPinButKeepsTheConfigModel()
    {
        // Arrange
        var edit = ModelSelectionEdit.From(Config());
        var scan = new OpenCodeOverrideScan([new AgentModelPin("worker", "prov/model-z", "/cfg/opencode.json")], []);
        OverrideReport report = OpenCodeOverrideDetector.Detect(edit.ToAgentModels(), scan);

        // Act
        ModelSelectionsView view = ModelSelectionResolver.Resolve(edit, Levels, report, null);

        // Assert
        RoleSelectionView worker = view.Roles.Single(r => r.Role == "worker");
        Assert.Equal("prov/model-b", worker.Model);
        Assert.Equal("/cfg/opencode.json", Assert.Single(worker.Conflicts).SourcePath);
        Assert.Single(view.Conflicts);
    }

    [Fact]
    public void ResolveNeedsRecoveryWhenTheLiveLoopModelDiffers()
    {
        // Arrange
        var edit = ModelSelectionEdit.From(Config());

        // Act
        ModelSelectionsView view = ModelSelectionResolver.Resolve(edit, Levels, null, "prov/model-b");

        // Assert
        Assert.True(view.NeedsRecovery);
        Assert.Contains("fleet_model_recover", view.RecoveryHint, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveNeedsNoRecoveryWhenTheLiveLoopModelMatches()
    {
        // Arrange
        var edit = ModelSelectionEdit.From(Config());

        // Act
        ModelSelectionsView view = ModelSelectionResolver.Resolve(edit, Levels, null, "prov/model-a#low");

        // Assert
        Assert.Equal((false, null), (view.NeedsRecovery, view.RecoveryHint));
    }

    [Fact]
    public void ResolveNeedsRecoveryWhenALoopRunsWithoutAConfiguredLoopModel()
    {
        // Arrange
        var edit = ModelSelectionEdit.From(new FleetConfig());

        // Act
        ModelSelectionsView view = ModelSelectionResolver.Resolve(edit, Levels, null, "prov/model-a");

        // Assert
        Assert.Contains("fleet-loop is unset", view.RecoveryHint, StringComparison.Ordinal);
    }

    // -- command and query through owned ports (collaboration) --

    private sealed class StubConfigs(FleetConfig config) : IEngineConfigPort
    {
        public FleetConfig Load(string root) => config;

        public ConfigSnapshot Snapshot(string root) => new(1, config, null);

        public IDisposable Pin(string root) => throw new NotSupportedException();
    }

    private sealed class RecordingWriter : IEngineConfigWritePort
    {
        public List<ModelSelectionEdit> Calls { get; } = [];

        public void Replace(string root, ModelSelectionEdit edit) => Calls.Add(edit);
    }

    private sealed class StubCatalog(IReadOnlyCollection<string>? models, Exception? error = null) : IModelCatalogPort
    {
        public int Reads { get; private set; }

        public IReadOnlyCollection<string> Models(string root)
        {
            Reads++;
            return error is null ? models! : throw error;
        }
    }

    private sealed class StubOverrides(OpenCodeOverrideScan scan) : IOpenCodeOverrideReader
    {
        public OpenCodeOverrideScan Read(string projectRoot) => scan;
    }

    private static (SetModelSelectionsHandler Handler, RecordingWriter Writer, StubCatalog Catalog) Handler(
        IReadOnlyCollection<string>? catalog = null,
        Exception? catalogError = null)
    {
        var configs = new StubConfigs(Config());
        var writer = new RecordingWriter();
        var stub = new StubCatalog(catalog ?? Catalog, catalogError);
        return (new SetModelSelectionsHandler(configs, stub, writer, new ModelSelectionQuery(configs, null)), writer, stub);
    }

    [Fact]
    public void HandleRejectsUnknownModelBeforeAnyWrite()
    {
        // Arrange
        (SetModelSelectionsHandler? handler, RecordingWriter? writer, StubCatalog _) = Handler();
        ModelSelectionRequest request = Request(new() { ["worker"] = "prov/model-z" });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => handler.Handle("/root", request, null));

        // Assert
        Assert.Equal("invalid_model_selection", error.Code);
        Assert.Contains("worker", error.Message, StringComparison.Ordinal);
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public void HandleRejectsUnknownEffortBeforeAnyWrite()
    {
        // Arrange
        (SetModelSelectionsHandler? handler, RecordingWriter? writer, StubCatalog _) = Handler();
        ModelSelectionRequest request = Request(efforts: new() { ["architect"] = "extreme" });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => handler.Handle("/root", request, null));

        // Assert
        Assert.Equal("invalid_model_selection", error.Code);
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public void HandleFailsClosedWhenTheCatalogIsUnavailable()
    {
        // Arrange
        (SetModelSelectionsHandler? handler, RecordingWriter? writer, StubCatalog _) = Handler(catalogError: new FleetException("down", "model_catalog_unavailable"));
        ModelSelectionRequest request = Request(new() { ["worker"] = "prov/model-a" });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => handler.Handle("/root", request, null));

        // Assert
        Assert.Equal("model_catalog_unavailable", error.Code);
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public void HandleFailsClosedWhenTheCatalogIsEmpty()
    {
        // Arrange
        (SetModelSelectionsHandler? handler, RecordingWriter? writer, StubCatalog _) = Handler(catalog: []);
        ModelSelectionRequest request = Request(new() { ["worker"] = "prov/model-a" });

        // Act
        FleetException error = Assert.Throws<FleetException>(() => handler.Handle("/root", request, null));

        // Assert
        Assert.Contains("catalog is empty", error.Message, StringComparison.Ordinal);
        Assert.Empty(writer.Calls);
    }

    [Fact]
    public void HandleWritesOnceAndReturnsTheNewSelections()
    {
        // Arrange
        (SetModelSelectionsHandler? handler, RecordingWriter? writer, StubCatalog _) = Handler();
        ModelSelectionRequest request = Request(new() { ["worker"] = "prov/model-a" }, new() { ["primary"] = "high" });

        // Act
        ModelSelectionsView view = handler.Handle("/root", request, null);

        // Assert
        ModelSelectionEdit written = Assert.Single(writer.Calls);
        Assert.Equal(("prov/model-a", "high"), (written.ModelOf("worker"), written.EffortOf("primary")));
        Assert.Equal("prov/model-a", view.Roles.Single(r => r.Role == "worker").Model);
    }

    [Fact]
    public void HandleEffortOnlyRequestNeverReadsTheCatalog()
    {
        // Arrange
        (SetModelSelectionsHandler? handler, RecordingWriter? writer, StubCatalog? catalog) = Handler();
        ModelSelectionRequest request = Request(efforts: new() { ["fallback"] = "low" });

        // Act
        _ = handler.Handle("/root", request, null);

        // Assert
        Assert.Equal((0, 1), (catalog.Reads, writer.Calls.Count));
    }

    [Fact]
    public void QueryReportsConflictsAndRecoveryWithoutHoldingAWritePort()
    {
        // Arrange
        var scan = new OpenCodeOverrideScan([new AgentModelPin("fleet", "prov/model-z", "/cfg/opencode.json")], []);
        var query = new ModelSelectionQuery(new StubConfigs(Config()), new StubOverrides(scan));

        // Act
        ModelSelectionsView view = query.Read("/root", "prov/model-b");

        // Assert
        Assert.Equal((1, true), (view.Conflicts.Count, view.NeedsRecovery));
    }

    [Fact]
    public void QueryGuardrailHoldsNoWritePort()
    {
        // Arrange
        Type type = typeof(ModelSelectionQuery);

        // Act
        IEnumerable<Type> held = type.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType)
            .Concat(type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Select(f => f.FieldType))
            .Where(t => t == typeof(IEngineConfigWritePort));

        // Assert
        Assert.Empty(held);
    }

    // -- operation parameter parsing (collaboration) --

    private static JsonElement Json(string text) => JsonElement.Parse(text).Clone();

    private ModelSelectionOperation Operation(bool writable, RecordingWriter? writer = null)
    {
        var configs = new StubConfigs(Config());
        var query = new ModelSelectionQuery(configs, null);
        return new ModelSelectionOperation(
            _root,
            query,
            writable ? new SetModelSelectionsHandler(configs, new StubCatalog(Catalog), writer ?? new RecordingWriter(), query) : null);
    }

    [Fact]
    public void OperationQueryReadsTheLoopModelParameter()
    {
        // Arrange
        ModelSelectionOperation operation = Operation(writable: false);

        // Act
        ModelSelectionsView view = operation.Query(Json("""{"loop_model":"prov/model-b"}"""));

        // Assert
        Assert.True(view.NeedsRecovery);
    }

    [Fact]
    public void OperationQueryWithoutParametersReportsNoRecovery()
    {
        // Arrange
        ModelSelectionOperation operation = Operation(writable: false);

        // Act
        ModelSelectionsView view = operation.Query(default);

        // Assert
        Assert.False(view.NeedsRecovery);
    }

    [Fact]
    public void OperationSetParsesModelsAndEfforts()
    {
        // Arrange
        var writer = new RecordingWriter();
        ModelSelectionOperation operation = Operation(writable: true, writer);

        // Act
        _ = operation.Set(Json("""{"models":{"scout":"prov/model-a"},"efforts":{"architect":"high"}}"""));

        // Assert
        Assert.Equal(("prov/model-a", "high"), (writer.Calls.Single().ModelOf("scout"), writer.Calls.Single().EffortOf("architect")));
    }

    [Fact]
    public void OperationSetWithoutWiringReportsUnavailable()
    {
        // Arrange
        ModelSelectionOperation operation = Operation(writable: false);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => operation.Set(Json("""{"models":{"scout":"prov/model-a"}}""")));

        // Assert
        Assert.Equal("model_selection_unavailable", error.Code);
    }

    [Theory]
    [InlineData("""{"models":["prov/model-a"]}""")]
    [InlineData("""{"models":{"scout":7}}""")]
    public void OperationSetRejectsMalformedParameters(string parameters)
    {
        // Arrange
        ModelSelectionOperation operation = Operation(writable: true);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => operation.Set(Json(parameters)));

        // Assert
        Assert.Equal("invalid_params", error.Code);
    }

    [Fact]
    public void OperationSetWithNoParametersIsRejectedAsEmpty()
    {
        // Arrange
        ModelSelectionOperation operation = Operation(writable: true);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => operation.Set(default));

        // Assert
        Assert.Equal("invalid_model_selection", error.Code);
    }

    // -- model catalog adapter (collaboration) --

    private sealed class StubProcesses(ProcessResult result, Exception? error = null) : IEngineProcessPort
    {
        public List<(string File, string[] Arguments)> Calls { get; } = [];

        public ProcessResult Run(string fileName, string[] arguments, string workingDirectory, int timeoutMilliseconds)
        {
            Calls.Add((fileName, arguments));
            return error is null ? result : throw error;
        }
    }

    [Fact]
    public void CatalogListsTrimmedNonEmptyLinesFromTheModelsCommand()
    {
        // Arrange
        var processes = new StubProcesses(new ProcessResult(0, "prov/model-a\n  prov/model-b \n\n", string.Empty));
        var catalog = new OpenCodeModelCatalog(processes, new StubConfigs(new FleetConfig { OpencodeBin = "oc-bin" }));

        // Act
        IReadOnlyCollection<string> models = catalog.Models("/root");

        // Assert
        Assert.Equal(["prov/model-a", "prov/model-b"], models);
        (string File, string[] Arguments) call = processes.Calls.Single();
        Assert.Equal("oc-bin models", $"{call.File} {string.Join(' ', call.Arguments)}");
    }

    [Theory]
    [InlineData(2, false, "exited 2")]
    [InlineData(0, true, "timed out")]
    public void CatalogFailsClosedWhenTheListingFails(int exit, bool timedOut, string reason)
    {
        // Arrange
        var processes = new StubProcesses(new ProcessResult(exit, string.Empty, string.Empty, timedOut));
        var catalog = new OpenCodeModelCatalog(processes, new StubConfigs(new FleetConfig()));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => catalog.Models("/root"));

        // Assert
        Assert.Equal("model_catalog_unavailable", error.Code);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CatalogFailsClosedWhenTheCommandCannotRun()
    {
        // Arrange
        var processes = new StubProcesses(default, new FleetException("missing binary", "error"));
        var catalog = new OpenCodeModelCatalog(processes, new StubConfigs(new FleetConfig()));

        // Act
        FleetException error = Assert.Throws<FleetException>(() => catalog.Models("/root"));

        // Assert
        Assert.Equal("model_catalog_unavailable", error.Code);
    }

    // -- atomic config writer (collaboration over a temporary directory) --

    private sealed class HookedFileSystem(IFleetFileSystem inner) : IFleetFileSystem
    {
        public Func<string, string>? OnRead { get; init; }

        public Action? OnMove { get; init; }

        public Action? OnDelete { get; init; }

        public bool FileExists(string path) => inner.FileExists(path);

        public bool DirectoryExists(string path) => inner.DirectoryExists(path);

        public string ReadAllText(string path) => OnRead is null ? inner.ReadAllText(path) : OnRead(path);

        public string ReadAllText(string path, Encoding encoding) => inner.ReadAllText(path, encoding);

        public long GetFileLength(string path) => inner.GetFileLength(path);

        public void WriteAllText(string path, string contents) => inner.WriteAllText(path, contents);

        public void WriteAllText(string path, string contents, Encoding encoding) => inner.WriteAllText(path, contents, encoding);

        public void AppendAllText(string path, string contents, Encoding encoding) => inner.AppendAllText(path, contents, encoding);

        public byte[] ReadAllBytes(string path) => inner.ReadAllBytes(path);

        public byte[] ReadAllBytesShared(string path) => inner.ReadAllBytesShared(path);

        public void WriteAllBytes(string path, byte[] content) => inner.WriteAllBytes(path, content);

        public void Move(string source, string destination)
        {
            OnMove?.Invoke();
            inner.Move(source, destination);
        }

        public void MoveWithoutOverwrite(string source, string destination) => inner.MoveWithoutOverwrite(source, destination);

        public void MoveDirectory(string source, string destination) => inner.MoveDirectory(source, destination);

        public void DeleteFile(string path)
        {
            OnDelete?.Invoke();
            inner.DeleteFile(path);
        }

        public void DeleteDirectory(string path, bool recursive) => inner.DeleteDirectory(path, recursive);

        public void CreateDirectory(string path) => inner.CreateDirectory(path);

        public string NewTemporaryPath(string prefix, string extension) => inner.NewTemporaryPath(prefix, extension);

        public IReadOnlyList<string> GetFileSystemEntries(string path) => inner.GetFileSystemEntries(path);

        public void CreatePrivateDirectory(string path) => inner.CreatePrivateDirectory(path);

        public Stream OpenExclusive(string path) => inner.OpenExclusive(path);

        public int ProcessId => inner.ProcessId;

        public string NewLine => inner.NewLine;

        public string HomeDirectory => inner.HomeDirectory;
    }

    private string ConfigPath => Path.Combine(_root, ".fleet", "config.json");

    private string WriteConfig(string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, text);
        return text;
    }

    private static ModelSelectionEdit NewEdit() =>
        ModelSelectionEdit.From(Config()).Apply(Request(new() { ["worker"] = "prov/model-b" }));

    [Fact]
    public void WriterReplacesSectionsAndRoundTripsThroughTheConfigLoader()
    {
        // Arrange
        WriteConfig("""{ "custom_key": 7, "integrate_dir": ".fleet/x", "agent_models": { "worker": "prov/old" } }""");
        var files = new SystemFleetFileSystem();

        // Act
        new AtomicConfigWriter(files).Replace(_root, NewEdit());

        // Assert
        var loaded = FleetConfig.Load(_root, files);
        Assert.Equal(("prov/model-b", "prov/model-a", "low"), (loaded.AgentModels.Worker, loaded.ReviewModels.Primary, loaded.EffortPins.ReviewPrimary));
        var text = File.ReadAllText(ConfigPath);
        Assert.Contains("\"custom_key\": 7", text, StringComparison.Ordinal);
        Assert.Contains("integrate_dir", text, StringComparison.Ordinal);
    }

    [Fact]
    public void WriterCreatesTheConfigWhenTheFleetDirectoryIsAbsent()
    {
        // Arrange
        var files = new SystemFleetFileSystem();

        // Act
        new AtomicConfigWriter(files).Replace(_root, NewEdit());

        // Assert
        Assert.Equal("prov/model-b", FleetConfig.Load(_root, files).AgentModels.Worker);
    }

    [Fact]
    public void WriterReadsCommentedConfigWithTrailingCommas()
    {
        // Arrange
        WriteConfig("{ // note\n \"max_attempts\": 5, }");
        var files = new SystemFleetFileSystem();

        // Act
        new AtomicConfigWriter(files).Replace(_root, NewEdit());

        // Assert
        Assert.Equal(5, FleetConfig.Load(_root, files).MaxAttempts);
    }

    [Fact]
    public void WriterFailedRenameKeepsTheOriginalBytesAndRemovesTheScratchFile()
    {
        // Arrange
        var original = WriteConfig("""{ "max_attempts": 5 }""");
        var files = new HookedFileSystem(new SystemFleetFileSystem()) { OnMove = () => throw new IOException("rename failed") };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => new AtomicConfigWriter(files).Replace(_root, NewEdit()));

        // Assert
        Assert.Equal("config_write_failed", error.Code);
        Assert.Equal(original, File.ReadAllText(ConfigPath));
        Assert.Equal([ConfigPath], Directory.GetFiles(Path.GetDirectoryName(ConfigPath)!));
    }

    [Fact]
    public void WriterFailedRenameStillReportsWhenScratchCleanupAlsoFails()
    {
        // Arrange
        var original = WriteConfig("""{ "max_attempts": 5 }""");
        var files = new HookedFileSystem(new SystemFleetFileSystem())
        {
            OnMove = () => throw new UnauthorizedAccessException("denied"),
            OnDelete = () => throw new IOException("busy"),
        };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => new AtomicConfigWriter(files).Replace(_root, NewEdit()));

        // Assert
        Assert.Equal(("config_write_failed", original), (error.Code, File.ReadAllText(ConfigPath)));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("[]")]
    public void WriterRejectsAnUnparseableConfigWithoutWriting(string text)
    {
        // Arrange
        WriteConfig(text);

        // Act
        FleetException error = Assert.Throws<FleetException>(() => new AtomicConfigWriter(new SystemFleetFileSystem()).Replace(_root, NewEdit()));

        // Assert
        Assert.Equal(("invalid_config", text), (error.Code, File.ReadAllText(ConfigPath)));
    }

    [Fact]
    public void WriterReportsAnUnreadableConfigAsInvalid()
    {
        // Arrange
        var files = new HookedFileSystem(new SystemFleetFileSystem()) { OnRead = _ => throw new IOException("locked") };

        // Act
        FleetException error = Assert.Throws<FleetException>(() => new AtomicConfigWriter(files).Replace(_root, NewEdit()));

        // Assert
        Assert.Equal("invalid_config", error.Code);
    }
}
