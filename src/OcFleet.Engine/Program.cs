using System.Collections.Frozen;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using OcFleet.Core;
using OcFleet.Core.Engine;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using TaskStatus = OcFleet.Core.TaskStatus;

[assembly: InternalsVisibleTo("OcFleet.Tests")]

namespace OcFleet.Engine;

internal static class Program
{
    internal static int Main(string[] args)
    {
        using EngineHost host = Composition.CreateHost();
        return host.RunAsync(args).GetAwaiter().GetResult();
    }
}

/// <summary>
/// Reads JSON requests from the process input, routes each request to the
/// engine that owns its root, and writes JSON responses to the output.
/// </summary>
internal sealed partial class EngineHost : IDisposable
{
    private readonly IEngineConsole console;
    private readonly IEngineEnvironment environment;
    private readonly IEnginePaths paths;
    private readonly IEngineFactory engines;
    private readonly IEngineLogging logging;
    private readonly IRootGate gate;
    private readonly IDisposable? ownedGate;

    internal EngineHost(
        IEngineConsole console,
        IEngineEnvironment environment,
        IEnginePaths paths,
        IEngineFactory engines,
        IEngineLogging logging,
        IRootGate gate,
        IDisposable? ownedGate = null)
    {
        this.console = console;
        this.environment = environment;
        this.paths = paths;
        this.engines = engines;
        this.logging = logging;
        this.gate = gate;
        this.ownedGate = ownedGate;
    }

    [GeneratedRegex(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CorrelationIdPattern();

    internal IEngineFactory Factory => engines;

    internal static StringComparer RootComparer(IEngineEnvironment environment) =>
        environment.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public void Dispose() => ownedGate?.Dispose();

    internal async Task<int> RunAsync(string[] args)
    {
        string? root;
        bool help;
        ParseArguments(args, out root, out help);
        if (help)
        {
            console.WriteErrorLine("oc-fleet-engine [--root PATH]");
            return 0;
        }

        var started = Stopwatch.GetTimestamp();
        await logging.StartAsync(FleetEngine.EngineProtocol).ConfigureAwait(false);
        if (logging.FallbackReason is { } fallbackReason)
        {
            console.WriteErrorLine(
                $"oc-fleet-engine: structured logging disabled ({fallbackReason})");
        }

        if (logging.StartupProbeFailure is { } probeFailure)
        {
            console.WriteErrorLine($"oc-fleet-engine: logging not writing ({probeFailure})");
        }

        var inFlight = new List<Task>();
        HostState? state = null;
        try
        {
            var defaultRoot = paths.Resolve(root ?? environment.CurrentDirectory);
            state = new HostState(
                defaultRoot,
                new ResponseWriter(console.OpenOutput()),
                [with(
                    EngineHost.RootComparer(environment))]);
            string? line;
            while ((line = await Task.Run(console.ReadLine).ConfigureAwait(false)) is not null)
            {
                var receivedAt = Stopwatch.GetTimestamp();
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonDocument request;
                try
                {
                    request = Parse(line);
                }
                catch (FleetException exception)
                {
                    OperationContext rejected = logging.Log.NewOperation();
                    logging.Log.RequestRejected(
                        rejected,
                        null,
                        EngineLog.RejectionReason(exception.Code));
                    throw;
                }

                if (IsConcurrent(request.RootElement))
                {
                    inFlight.RemoveAll(static task => task.IsCompleted);
                    inFlight.Add(Task.Run(() => ServeAsync(state, request, receivedAt)));
                }
                else
                {
                    // A client that did not opt in expects responses in request
                    // order, so everything before it finishes first and it runs
                    // alone.
                    await Task.WhenAll(inFlight).ConfigureAwait(false);
                    inFlight.Clear();
                    await ServeAsync(state, request, receivedAt).ConfigureAwait(false);
                }
            }

            return 0;
        }
        finally
        {
            try
            {
                await Task.WhenAll(inFlight).ConfigureAwait(false);
                await logging.StopAsync(
                        FleetEngine.EngineProtocol,
                        Stopwatch.GetElapsedTime(started))
                    .ConfigureAwait(false);
            }
            finally
            {
                state?.Dispose();
            }
        }
    }

    private static void ParseArguments(string[] args, out string? root, out bool help)
    {
        root = null;
        help = false;
        var index = 0;
        while (index < args.Length)
        {
            var argument = args[index];
            if (argument == "--root" && index + 1 < args.Length)
            {
                root = args[index + 1];
                index += 2;
                continue;
            }

            if (argument.StartsWith("--root=", StringComparison.Ordinal))
            {
                root = argument["--root=".Length..];
            }
            else if (argument is "--help" or "-h")
            {
                help = true;
                return;
            }

            index++;
        }
    }

    /// <summary>
    /// A request opts in to concurrent service with <c>"concurrent": true</c>.
    /// Without it the host keeps the original one-at-a-time, in-order behavior.
    /// </summary>
    private static bool IsConcurrent(JsonElement request) =>
        request.TryGetProperty("concurrent", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;

    private async Task ServeAsync(HostState state, JsonDocument request, long receivedAt)
    {
        using (request)
        {
            var id = ReadId(request.RootElement);
            try
            {
                await HandleAsync(state, request.RootElement, id, receivedAt).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await state.Output.WriteAsync(
                    new { id, error = new { message = exception.Message, code = "engine_error" } })
                    .ConfigureAwait(false);
            }

            lock (state.LogGate)
            {
                logging.ReportDrops();
            }
        }
    }

    private async Task HandleAsync(HostState state, JsonElement request, string? id, long receivedAt)
    {
        if (IsLogIngestRequest(request))
        {
            await HandleLogIngestAsync(state, id, request).ConfigureAwait(false);
            return;
        }

        RequestLifecycle lifecycle = state.Lifecycles.Begin(receivedAt);
        OperationContext? operation = null;
        string? method = null;
        string? logMethod = null;
        EngineDispatchKind? kind = null;
        var dispatchStarted = Stopwatch.GetTimestamp();
        try
        {
            var correlationId = ReadCorrelationId(request);
            method = RequiredString(request, "method");
            JsonElement parameters = request.TryGetProperty("params", out JsonElement value) ? value : default;
            EngineDispatchClass dispatchClass = EngineMethods.ClassifyRequest(method, parameters);
            kind = dispatchClass.Kind;
            logMethod = dispatchClass.Method;
            var requestRoot = ResolveRequestRoot(paths, request, parameters, state.DefaultRoot);
            JsonElement loggingParameters = EngineMethods.LoggingParameters(method, parameters);
            OperationContext op = logging.Log.NewOperation(
                correlationId,
                requestRoot,
                EngineMethods.TaskIdentifier(logMethod, loggingParameters),
                EngineMethods.SessionIdentifier(method, parameters, loggingParameters));
            operation = op;
            lifecycle.Received(logging.Log, op, logMethod);
            var toolMethod = method;
            var wrapped = logMethod;
            DispatchOutcome Run(IEngine engine)
            {
                lifecycle.Started(logging.Log, op, wrapped, Stopwatch.GetTimestamp());
                var result = engine.Dispatch(toolMethod, parameters);
                return new DispatchOutcome(result, engine.ObservePeakHours(), engine.ObserveLoopStall());
            }

            DispatchOutcome outcome;
            if (kind == EngineDispatchKind.Query)
            {
                outcome = await gate.RunQueryAsync(
                    requestRoot,
                    wrapped,
                    () => EngineFor(state, requestRoot).PrepareBoard(),
                    () => Run(engines.CreateQuery(requestRoot))).ConfigureAwait(false);
            }
            else if (ExclusiveMethods.Contains(wrapped))
            {
                outcome = await gate.RunExclusiveAsync(
                    requestRoot,
                    wrapped,
                    () => Run(EngineFor(state, requestRoot))).ConfigureAwait(false);
            }
            else
            {
                outcome = await gate.RunCommandAsync(
                    requestRoot,
                    wrapped,
                    () => Run(EngineFor(state, requestRoot))).ConfigureAwait(false);
            }

            bool logPeak;
            lock (state.Peaks)
            {
                logPeak = outcome.Peak is { } peak
                    && PeakTransitions.Record(state.Peaks, requestRoot, peak);
            }

            if (logPeak)
            {
                logging.Log.PeakHourDecision(op, outcome.Peak!.Active, outcome.Peak.Window);
            }

            if (outcome.Stall is { } stall)
            {
                logging.Log.LoopStall(op, stall);
            }

            RecordDispatch(
                logging,
                lifecycle,
                op,
                kind.Value,
                logMethod,
                LogOutcome.Ok,
                null,
                dispatchStarted);
            await state.Output.WriteAsync(new { id, result = outcome.Result }).ConfigureAwait(false);
        }
        catch (FleetException exception)
        {
            operation ??= logging.Log.NewOperation();
            RecordFailure(
                logging,
                lifecycle,
                operation,
                method,
                logMethod,
                ResolveKind(kind),
                exception.Code,
                dispatchStarted);
            await state.Output.WriteAsync(new { id, error = ErrorPayload(exception) }).ConfigureAwait(false);
        }
        catch (JsonException exception)
        {
            operation ??= logging.Log.NewOperation();
            RecordFailure(
                logging,
                lifecycle,
                operation,
                method,
                logMethod,
                ResolveKind(kind),
                "invalid_request",
                dispatchStarted);
            await state.Output.WriteAsync(
                new
                {
                    id,
                    error = new
                    {
                        message = $"invalid request: {exception.Message}",
                        code = "invalid_request",
                    },
                })
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            operation ??= logging.Log.NewOperation();
            RecordFailure(
                logging,
                lifecycle,
                operation,
                method,
                logMethod,
                ResolveKind(kind),
                "internal_error",
                dispatchStarted);
            await state.Output.WriteAsync(
                new { id, error = new { message = exception.Message, code = "engine_error" } })
                .ConfigureAwait(false);
        }
    }

    private static readonly FrozenSet<string> ExclusiveMethods =
        new[] { "restore", "import" }.ToFrozenSet(StringComparer.Ordinal);

    private sealed record DispatchOutcome(
        object Result,
        PeakHourObservation? Peak,
        LoopStallLogEntry? Stall);

    private sealed class HostState : IDisposable
    {
        internal HostState(
            string defaultRoot,
            ResponseWriter output,
            Dictionary<string, IEngine> commandEngines)
        {
            DefaultRoot = defaultRoot;
            Output = output;
            CommandEngines = commandEngines;
        }

        internal string DefaultRoot { get; }

        internal ResponseWriter Output { get; }

        internal Dictionary<string, IEngine> CommandEngines { get; }

        internal Dictionary<string, PeakHourObservation> Peaks { get; } = [with(StringComparer.Ordinal)];

        internal RequestLifecycleTracker Lifecycles { get; } = new();

        internal object LogGate { get; } = new();

        public void Dispose() => Output.Dispose();
    }

    /// <summary>
    /// Records one failed request. Only request-shape failures are rejections;
    /// a domain or internal failure is reported once as a dispatch error so the
    /// rejection warning keeps its narrow meaning.
    /// </summary>
    private static void RecordFailure(
        IEngineLogging logging,
        RequestLifecycle lifecycle,
        OperationContext operation,
        string? method,
        string? logMethod,
        EngineDispatchKind kind,
        string errorCode,
        long dispatchStarted)
    {
        if (method is null)
        {
            logging.Log.RequestRejected(
                operation,
                null,
                EngineLog.RejectionReason(errorCode));
            lifecycle.Finished(
                logging.Log,
                operation,
                null,
                LogOutcome.Error,
                errorCode,
                Stopwatch.GetTimestamp());
            return;
        }

        var logLabel = logMethod ?? method;
        RecordDispatch(
            logging,
            lifecycle,
            operation,
            kind,
            logLabel,
            LogOutcome.Error,
            errorCode,
            dispatchStarted);
        if (EngineLog.IsRejectionReason(errorCode))
        {
            logging.Log.RequestRejected(operation, logLabel, errorCode);
        }
    }

    private static void RecordDispatch(
        IEngineLogging logging,
        RequestLifecycle lifecycle,
        OperationContext operation,
        EngineDispatchKind kind,
        string method,
        LogOutcome outcome,
        string? errorCode,
        long dispatchStarted)
    {
        logging.Log.Dispatch(
            operation,
            kind,
            method,
            outcome,
            (long)Stopwatch.GetElapsedTime(dispatchStarted).TotalMicroseconds,
            errorCode);
        if (kind == EngineDispatchKind.Command)
        {
            logging.Log.UserAction(operation, method, outcome);
        }

        lifecycle.Finished(
            logging.Log,
            operation,
            method,
            outcome,
            errorCode,
            Stopwatch.GetTimestamp());
    }

    private static bool IsLogIngestRequest(JsonElement request) =>
        request.TryGetProperty("method", out JsonElement method)
        && method.ValueKind == JsonValueKind.String
        && string.Equals(method.GetString(), "log_ingest", StringComparison.Ordinal);

    private async Task HandleLogIngestAsync(HostState state, string? id, JsonElement request)
    {
        try
        {
            JsonElement parameters = request.TryGetProperty("params", out JsonElement value) ? value : default;
            var requestRoot = ResolveRequestRoot(paths, request, parameters, state.DefaultRoot);
            EngineLogIngressResult acknowledgment;
            lock (state.LogGate)
            {
                acknowledgment = logging.Ingest(parameters, requestRoot);
            }

            await state.Output.WriteAsync(new { id, result = acknowledgment }).ConfigureAwait(false);
        }
        catch (FleetException exception)
        {
            await state.Output.WriteAsync(new { id, error = ErrorPayload(exception) }).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            await state.Output.WriteAsync(
                new { id, error = new { message = exception.Message, code = "engine_error" } })
                .ConfigureAwait(false);
        }
    }

    // The primary code stays first in codes, matching the CLI JSON error shape.
    private static object ErrorPayload(FleetException exception) =>
        new { message = exception.Message, code = exception.Code, codes = exception.AlsoCodes.Prepend(exception.Code) };

    private static string ResolveRequestRoot(
        IEnginePaths paths,
        JsonElement request,
        JsonElement parameters,
        string defaultRoot)
    {
        var requested = ReadRoot(parameters) ?? ReadRoot(request);
        return requested is null ? defaultRoot : paths.Resolve(requested);
    }

    private static string? ReadRoot(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty("root", out JsonElement root)
            || root.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = root.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private IEngine EngineFor(HostState state, string root)
    {
        lock (state.CommandEngines)
        {
            if (!state.CommandEngines.TryGetValue(root, out IEngine? engine))
            {
                engine = engines.Create(root);
                state.CommandEngines[root] = engine;
            }

            return engine;
        }
    }

    private static JsonDocument Parse(string line)
    {
        try
        {
            return JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            throw new FleetException("request must be a JSON object", "invalid_request");
        }
    }

    private static string? ReadCorrelationId(JsonElement request)
    {
        if (!request.TryGetProperty("correlation_id", out JsonElement correlation)
            || correlation.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (correlation.ValueKind != JsonValueKind.String)
        {
            throw InvalidCorrelationId();
        }

        var value = correlation.GetString()!;
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!CorrelationIdPattern().IsMatch(value) || value.All(character => character == '0'))
        {
            throw InvalidCorrelationId();
        }

        return value;
    }

    private static EngineDispatchKind ResolveKind(EngineDispatchKind? kind) =>
        kind ?? EngineDispatchKind.Command;

    private static FleetException InvalidCorrelationId() =>
        new("correlation_id must be 32 lowercase hexadecimal characters", "invalid_request");

    private static string? ReadId(JsonElement request) =>
        request.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;

    private static string RequiredString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement property)
            || property.ValueKind != JsonValueKind.String)
        {
            throw new FleetException($"missing {name}", "invalid_request");
        }

        return property.GetString()!;
    }
}

/// <summary>
/// The one place that writes responses. Writes from concurrent requests and log
/// ingest are serialized so every response is a whole line on the output.
/// </summary>
internal sealed class ResponseWriter(Stream output) : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(FleetJson.Options)
    {
        WriteIndented = false,
    };

    private readonly SemaphoreSlim gate = new(1, 1);

    public void Dispose() => gate.Dispose();

    internal async Task WriteAsync(object payload)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await JsonSerializer.SerializeAsync(output, payload, JsonOptions).ConfigureAwait(false);
            output.WriteByte((byte)'\n');
            await output.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }
}

/// <summary>The derived peak-hour pause state at one instant.</summary>
internal sealed record PeakHourObservation(bool Active, string? Window);

/// <summary>Tracks the last observed peak-hour state per root so only changes are logged.</summary>
internal static class PeakTransitions
{
    /// <summary>
    /// Records the observation and reports whether it is worth logging: a change
    /// from the previous observation, or a first observation that is already
    /// paused. A schedule that never pauses logs nothing.
    /// </summary>
    public static bool Record(
        Dictionary<string, PeakHourObservation> states,
        string root,
        PeakHourObservation observed)
    {
        var known = states.TryGetValue(root, out PeakHourObservation? last);
        states[root] = observed;
        return known ? last != observed : observed.Active;
    }
}

internal interface IEngineFactory
{
    /// <summary>The long-lived engine that serves a root's commands.</summary>
    IEngine Create(string root);

    /// <summary>
    /// A short-lived engine for one read-only request. It shares nothing
    /// mutable with other engines and opens the board without the write lock.
    /// </summary>
    IEngine CreateQuery(string root);
}

internal interface IEngine
{
    object Dispatch(string method, JsonElement parameters);

    /// <summary>
    /// Opens (and, when needed, upgrades) the root's board once, so read-only
    /// engines can open it without write access. A root with no board is left
    /// as it is.
    /// </summary>
    void PrepareBoard();

    /// <summary>
    /// The peak-hour pause state captured by the pause read that served the last
    /// dispatch (the same snapshot that drove admission); null when that dispatch
    /// read no pause state.
    /// </summary>
    PeakHourObservation? ObservePeakHours();

    /// <summary>
    /// The loop stall decision or outcome recorded by the last dispatch, or
    /// null when it recorded none. Reading it clears it.
    /// </summary>
    LoopStallLogEntry? ObserveLoopStall();
}

/// <summary>
/// Builds the engine graph for one root. Root-scoped adapters are created
/// here so the engine only depends on narrow ports.
/// </summary>
internal sealed class FleetEngineFactory : IEngineFactory
{
    private readonly IEnginePaths _paths;
    private readonly IEngineGitPort _git;
    private readonly IEngineProcessPort _processes;
    private readonly IEngineEnvironment _environment;
    private readonly IEngineCapacityPort _capacity;
    private readonly IEngineConfigPort _configs;
    private readonly IClock _clock;
    private readonly IBoardSource _boards;
    private readonly IBoardSource _queryBoards;
    private readonly IBoardStoreFactory _stores;
    private readonly IGit _boardGit;
    private readonly IGitProbe _boardGitProbe;
    private readonly IProcessRunner _processRunner;
    private readonly IFleetFileSystem _fileSystem;
    private readonly Func<string, IEngineBackupPort>? _backupPorts;
    private readonly Func<string, IEngineImportPort>? _importPorts;
    private readonly IEngineLoggingHealth? _loggingHealth;
    private readonly IVmReceiptIngressSource? _receiptIngress;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LoopStallWatchdog> _stalls;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LoopRefreshTracker> _refreshes;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LoopLeaseTracker> _leases;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LoopLifecycle> _lifecycles;

    public FleetEngineFactory(
        IEnginePaths paths,
        IEngineGitPort git,
        IEngineProcessPort processes,
        IEngineEnvironment environment,
        IEngineCapacityPort capacity,
        IEngineConfigPort configs,
        IClock clock,
        IProcessRunner processRunner,
        IDeliveryProcess deliveryProcess,
        IGit boardGit,
        IGitProbe boardGitProbe,
        IFleetFileSystem fileSystem)
        : this(
            paths,
            git,
            processes,
            environment,
            capacity,
            configs,
            clock,
            new SqliteBoardSource(boardGit, processRunner, deliveryProcess, fileSystem, clock, configs.Load),
            new SqliteBoardStoreFactory(),
            new SqliteBoardProbe(fileSystem),
            boardGit,
            boardGitProbe,
            processRunner,
            fileSystem)
    {
    }

    public FleetEngineFactory(
        IEnginePaths paths,
        IEngineGitPort git,
        IEngineProcessPort processes,
        IEngineEnvironment environment,
        IEngineCapacityPort capacity,
        IEngineConfigPort configs,
        IClock clock,
        IBoardSource boards,
        IBoardStoreFactory stores,
        IBoardProbe probe,
        IGit boardGit,
        IGitProbe boardGitProbe,
        IProcessRunner processRunner,
        IFleetFileSystem fileSystem,
        Func<string, IEngineBackupPort>? backupPorts = null,
        Func<string, IEngineImportPort>? importPorts = null,
        IEngineLoggingHealth? loggingHealth = null,
        IVmReceiptIngressSource? receiptIngress = null)
    {
        _loggingHealth = loggingHealth;
        _receiptIngress = receiptIngress;
        _stalls = new(EngineHost.RootComparer(environment));
        _refreshes = new(EngineHost.RootComparer(environment));
        _leases = new(EngineHost.RootComparer(environment));
        _lifecycles = new(EngineHost.RootComparer(environment));
        _paths = paths;
        _git = git;
        _processes = processes;
        _environment = environment;
        _capacity = capacity;
        _configs = configs;
        _clock = clock;
        _boards = boards;
        _queryBoards = boards is SqliteBoardSource sqlite ? sqlite.WithoutSchemaUpgrade() : boards;
        _stores = stores;
        _ = probe;
        _boardGit = boardGit;
        _boardGitProbe = boardGitProbe;
        _processRunner = processRunner;
        _fileSystem = fileSystem;
        _backupPorts = backupPorts;
        _importPorts = importPorts;
    }

    public IEngine Create(string root) => Build(root, _boards);

    public IEngine CreateQuery(string root) => Build(root, _queryBoards);

    private FleetEngine Build(string root, IBoardSource boards)
    {
        var quotaCache = new QuotaPlanFileCache(_fileSystem);
        var quotaConfigs = new EngineQuotaConfigReader(_configs);
        var quotaLog = new EngineQuotaDiagnosticsLog(_fileSystem);
        var quotaPort = new FleetQuotaPort(
            new FleetQuotaProbeCommand(
                _clock,
                quotaConfigs,
                new QuotaProbeProcessSource(_processRunner),
                quotaCache,
                quotaCache,
                quotaLog),
            new FleetQuotaQuery(_clock, quotaConfigs, quotaCache),
            _clock,
            quotaLog);
        var engine = new FleetEngine(
            root,
            new EnginePorts(
                new FleetBoardSource(
                    _paths,
                    boards,
                    _clock,
                    _fileSystem,
                    _boardGit,
                    _processRunner,
                    _receiptIngress),
                _paths,
                _environment,
                _git,
                _processes,
                _capacity,
                _configs,
                _clock,
                new FleetLoopPort(root, _clock, _fileSystem),
                new FleetTickerPort(root, _clock, _fileSystem),
                new FleetSyncPort(root, _clock, _boardGit, _processRunner, _fileSystem),
                new FleetRulesPort(root, _clock, _fileSystem),
                new FleetPostmortemsPort(root, _clock, _fileSystem),
                new FleetGlossaryPort(root, _clock, _fileSystem),
                new FleetRuleReviewsPort(root, _clock, _fileSystem),
                new FleetBoardReviewsPort(root, _clock, _fileSystem, new SqliteBoardTaskProbe(_fileSystem, _clock)),
                new FleetInitializerPort(_stores, _boardGitProbe, _fileSystem, _clock),
                quotaPort,
                _backupPorts is null ? CreateBackupPort(root, _fileSystem) : _backupPorts(root),
                _importPorts is null
                    ? CreateImportPort(root, _fileSystem, _receiptIngress?.PinFor(root))
                    : _importPorts(root),
                new AnyEffortVariantSupport(),
                new EngineEffortDecisionLog(_fileSystem, _clock),
                new OpenCodeOverrideReader(_fileSystem, Environment.GetEnvironmentVariable),
                _loggingHealth,
                new AtomicConfigWriter(_fileSystem),
                new OpenCodeModelCatalog(_processes, _configs),
                new FleetBoardSource(
                    _paths,
                    _queryBoards,
                    _clock,
                    _fileSystem,
                    _boardGit,
                    _processRunner,
                    _receiptIngress),
                new SqliteDependencyQuery(_fileSystem),
                SpawnTargets: new SpawnTarget(_boardGit, _fileSystem)),
            new AttachmentSourceResolver(HostAttachmentFileSystem.CreateDefault()),
            _stalls.GetOrAdd(root, _ => new LoopStallWatchdog(_clock)),
            _refreshes.GetOrAdd(root, _ => new LoopRefreshTracker(_clock)),
            _leases.GetOrAdd(root, _ => new LoopLeaseTracker(_clock, FleetEngine.LoopLeaseTtl)),
            _lifecycles.GetOrAdd(root, key => OpenLifecycle(key)));
        return engine;
    }

    private LoopLifecycle OpenLifecycle(string root)
    {
        var store = new FileLoopLifecycleStore(root, _fileSystem);
        return new LoopLifecycle(store, store);
    }

    internal static IEngineBackupPort CreateBackupPort(string root, IFleetFileSystem? fileSystem = null)
    {
        IFleetFileSystem files = fileSystem ?? new SystemFleetFileSystem();
        return new FleetBackupPort(
            new ExportFleetHandler(
                new FleetBackupSource(),
                new SqliteBoardSnapshotPort(),
                new SqliteBackupAttachmentReader()),
            new ZipBackupArchive(),
            root,
            new FileBackupLock(files),
            new FileBackupRestoreJournalStore(files),
            new VerifyFleetHandler(
                new ZipBackupArchiveReader(files),
                new BackupArchiveValidator()));
    }

    internal static IEngineImportPort CreateImportPort(
        string root,
        IFleetFileSystem fileSystem,
        IVmReceiptPin? receiptPin = null)
    {
        var reader = new ZipBackupArchiveReader(fileSystem);
        var validator = new BackupArchiveValidator();
        var stagedBoards = receiptPin is null
            ? new SqliteBackupStagedBoardValidator(fileSystem)
            : new SqliteBackupStagedBoardValidator(fileSystem, receiptPin);
        var locks = new FileBackupLock(fileSystem);
        var journal = new FileBackupRestoreJournalStore(fileSystem);
        var connectionPool = new SqliteBoardConnectionPool();
        var replaceTarget = new SqliteBoardReplaceTarget(
            fileSystem,
            journal,
            stagedBoards,
            connectionPool,
            new SqliteBackupStagedBoardMigrator());
        return new FleetImportPort(
            new ImportFleetHandler(
                reader,
                validator,
                stagedBoards,
                new SqliteBoardImportTarget(fileSystem, replaceTarget),
                locks),
            root,
            new RestoreFleetHandler(
                reader,
                validator,
                stagedBoards,
                replaceTarget,
                locks));
    }
}

internal sealed record EnginePorts(
    IEngineBoardSource Boards,
    IEnginePaths Paths,
    IEngineEnvironment Environment,
    IEngineGitPort Git,
    IEngineProcessPort Processes,
    IEngineCapacityPort Capacity,
    IEngineConfigPort Configs,
    IClock Clock,
    IEngineLoopPort Loop,
    IEngineTickerPort Ticker,
    IEngineSyncPort Sync,
    IEngineRulesPort Rules,
    IEnginePostmortemsPort Postmortems,
    IEngineGlossaryPort Glossary,
    IEngineRuleReviewsPort RuleReviews,
    IEngineBoardReviewsPort BoardReviews,
    IEngineInitializerPort Initializer,
    IEngineQuotaPort Quota,
    IEngineBackupPort? Backup = null,
    IEngineImportPort? Import = null,
    IEffortVariantSupport? EffortSupport = null,
    IEffortDecisionLog? EffortLog = null,
    IOpenCodeOverrideReader? Overrides = null,
    IEngineLoggingHealth? LoggingHealth = null,
    IEngineConfigWritePort? ConfigWriter = null,
    IModelCatalogPort? ModelCatalog = null,
    IEngineBoardSource? ReceiptBoards = null,
    IDependencyQuery? Dependencies = null,
    ISpawnTargetResolver? SpawnTargets = null);

/// <summary>
/// How a dispatch route relates to the board. Zero is deliberately
/// <see cref="Unclassified"/> so a forgotten route is detectable.
/// </summary>
internal enum BoardLifecycle
{
    Unclassified = 0,

    /// <summary>The lifecycle binds the board (single schema upgrade) before the handler runs.</summary>
    Bound,

    /// <summary>Binds the board only when the request names a task and asks for reviewers (the only path that reads the task).</summary>
    BoundForTask,

    /// <summary>The handler creates or replaces the board file and binds the result itself.</summary>
    Owner,

    /// <summary>Never touches the board; must work without an openable board.</summary>
    Exempt,
}

internal sealed class FleetEngine(
    string root,
    EnginePorts ports,
    AttachmentSourceResolver attachmentSources,
    LoopStallWatchdog? sharedStall = null,
    LoopRefreshTracker? sharedRefresh = null,
    LoopLeaseTracker? sharedLease = null,
    LoopLifecycle? sharedLifecycle = null) : IEngine
{
    internal static readonly TimeSpan LoopLeaseTtl = TimeSpan.FromMinutes(2);
    internal const string EngineVersion = "0.8.1";
    internal const int EngineProtocol = 12;

    private static readonly JsonSerializerOptions EngineJsonOptions = new(FleetJson.Options)
    {
        WriteIndented = false,
    };
    private static readonly JsonSerializerOptions ToolJsonOptions = new(FleetJson.Options)
    {
        WriteIndented = true,
    };
    private readonly string _root = root;
    private IEngineBoard? _board;
    private PeakHourObservation? _peak;

    public PeakHourObservation? ObservePeakHours()
    {
        PeakHourObservation? observed = _peak;
        _peak = null;
        return observed;
    }
    private int _boardRevision;
    private readonly LoopStallWatchdog _stall = sharedStall ?? new(ports.Clock);
    private readonly LoopRefreshTracker _refresh = sharedRefresh ?? new(ports.Clock);
    private readonly LoopLeaseTracker _lease = sharedLease ?? new(ports.Clock, LoopLeaseTtl);
    private readonly AttachmentSourceResolver _attachmentSources = attachmentSources;
    private readonly IEngineBoardSource _receiptBoards = ports.ReceiptBoards ?? ports.Boards;
    private readonly LoopLifecycle _lifecycle = sharedLifecycle ?? OpenMemoryLifecycle();
    private LoopStallLogEntry? _stallEntry;

    public LoopStallLogEntry? ObserveLoopStall()
    {
        LoopStallLogEntry? observed = _stallEntry;
        _stallEntry = null;
        return observed;
    }

    public void PrepareBoard() => OpenBoard();

    public object Dispatch(string method, JsonElement parameters)
    {
        // One request sees one config revision, so a mid-request edit cannot
        // split board, quota, and status reads across two configs.
        using IDisposable pin = ports.Configs.Pin(_root);
        Route route = Routes.TryGetValue(method, out Route found)
            ? found
            : throw new FleetException($"unknown method {method}", "unknown_method");
        RejectFencedCaller(method, parameters);
        RejectCorruptLifecycle(method);
        PrepareRequest(route.Lifecycle, method, parameters);
        return route.Handle(parameters);
    }

    private Dictionary<string, Route>? _routes;

    private ModelSelectionOperation? _modelSelectionOperation;

    private ModelSelectionOperation _modelSelections =>
        _modelSelectionOperation ??= ModelSelectionOperation.Create(_root, ports);

    /// <summary>
    /// The single dispatch table view: every method is registered together
    /// with its board lifecycle, so a route cannot exist unclassified.
    /// </summary>
    internal IReadOnlyDictionary<string, BoardLifecycle> RouteLifecycles =>
        Routes.ToDictionary(static pair => pair.Key, static pair => pair.Value.Lifecycle, StringComparer.Ordinal);

    private Dictionary<string, Route> Routes => _routes ??= BuildRoutes();

    private readonly record struct Route(BoardLifecycle Lifecycle, Func<JsonElement, object> Handle);

    private Dictionary<string, Route> BuildRoutes() => new(StringComparer.Ordinal)
    {
        ["ping"] = new(BoardLifecycle.Exempt, _ => Ping()),
        ["init"] = new(BoardLifecycle.Owner, p => Init(p)),
        ["model_selections"] = new(BoardLifecycle.Exempt, p => _modelSelections.Query(p)),
        ["set_model_selections"] = new(BoardLifecycle.Exempt, p => _modelSelections.Set(p)),
        ["status"] = new(BoardLifecycle.Bound, p => Status(p)),
        ["board_tasks"] = new(BoardLifecycle.Bound, _ => BoardTasks()),
        ["context"] = new(BoardLifecycle.Bound, _ => Context()),
        ["needs_tick"] = new(BoardLifecycle.Bound, p => NeedsTick(p)),
        ["loop_preflight"] = new(BoardLifecycle.Exempt, _ => LoopPreflight()),
        ["loop_restart_plan"] = new(BoardLifecycle.Exempt, p => LoopRestartPlan(p)),
        ["loop_lease_status"] = new(BoardLifecycle.Exempt, _ => LoopLeaseStatus()),
        ["loop_lease_acquire"] = new(BoardLifecycle.Exempt, p => LoopLeaseAcquire(p)),
        ["loop_lease_release"] = new(BoardLifecycle.Exempt, p => LoopLeaseRelease(p)),
        ["loop_create_reserve"] = new(BoardLifecycle.Exempt, p => LoopCreateReserve(p)),
        ["loop_create_resolve"] = new(BoardLifecycle.Exempt, p => LoopCreateResolve(p)),
        ["loop_create_release"] = new(BoardLifecycle.Exempt, p => LoopCreateRelease(p)),
        ["loop_candidate_read"] = new(BoardLifecycle.Exempt, _ => LoopCandidateRead()),
        ["loop_candidate_clear"] = new(BoardLifecycle.Exempt, p => LoopCandidateClear(p)),
        ["loop_fence"] = new(BoardLifecycle.Exempt, p => LoopFence(p)),
        ["loop_place"] = new(BoardLifecycle.Exempt, p => LoopPlace(p)),
        ["loop_quota_stop_record"] = new(BoardLifecycle.Exempt, p => LoopQuotaStopRecord(p)),
        ["loop_quota_stop_ack"] = new(BoardLifecycle.Exempt, p => LoopQuotaStopAck(p)),
        ["loop_stall_observe"] = new(BoardLifecycle.Bound, p => LoopStallObserve(p)),
        ["loop_stall_outcome"] = new(BoardLifecycle.Bound, p => LoopStallOutcome(p)),
        ["loop_refresh_observe"] = new(BoardLifecycle.Bound, p => LoopRefreshObserve(p)),
        ["loop_decision"] = new(BoardLifecycle.Bound, p => LoopDecide(p)),
        ["loop_tick"] = new(BoardLifecycle.Bound, p => LoopTick(p)),
        ["loop_status"] = new(BoardLifecycle.Exempt, p => LoopStatus(p)),
        ["loop_reset"] = new(BoardLifecycle.Exempt, _ => LoopReset()),
        ["loop_pause"] = new(BoardLifecycle.Exempt, p => LoopPause(p)),
        ["loop_resume"] = new(BoardLifecycle.Exempt, _ => LoopResume()),
        ["loop_ticker"] = new(BoardLifecycle.Exempt, p => LoopTicker(p)),
        ["sync_plan"] = new(BoardLifecycle.Bound, p => SyncPlan(p)),
        ["sync_enable"] = new(BoardLifecycle.Exempt, p => SyncEnable(p)),
        ["sync_status"] = new(BoardLifecycle.Exempt, p => SyncStatus(p)),
        ["sync_now"] = new(BoardLifecycle.Bound, p => SyncNow(p)),
        ["sync_disable"] = new(BoardLifecycle.Exempt, p => SyncDisable(p)),
        ["tool"] = new(BoardLifecycle.Exempt, p => Tool(p)),
        ["board"] = new(BoardLifecycle.Bound, p => Board(p)),
        ["list"] = new(BoardLifecycle.Bound, p => List(p)),
        ["show"] = new(BoardLifecycle.Bound, p => Show(p)),
        ["spawn_target"] = new(BoardLifecycle.Bound, p => SpawnTargetQuery(p)),
        ["add"] = new(BoardLifecycle.Bound, p => Add(p)),
        ["refine"] = new(BoardLifecycle.Bound, p => Refine(p)),
        ["dep"] = new(BoardLifecycle.Bound, p => Dependency(p)),
        ["claim_next"] = new(BoardLifecycle.Bound, p => ClaimNext(p)),
        ["claim"] = new(BoardLifecycle.Bound, p => Claim(p)),
        ["attach"] = new(BoardLifecycle.Bound, p => Attach(p)),
        ["attach_file"] = new(BoardLifecycle.Bound, p => AttachFile(p)),
        ["attachments"] = new(BoardLifecycle.Bound, p => Attachments(p)),
        ["open_attachment"] = new(BoardLifecycle.Bound, p => OpenAttachment(p)),
        ["remove_attachment"] = new(BoardLifecycle.Bound, p => RemoveAttachment(p)),
        ["heartbeat"] = new(BoardLifecycle.Bound, p => Heartbeat(p)),
        ["red"] = new(BoardLifecycle.Bound, p => RecordTdd(p, TddKind.Red)),
        ["green"] = new(BoardLifecycle.Bound, p => RecordTdd(p, TddKind.Green)),
        ["tdd_skip"] = new(BoardLifecycle.Bound, p => RecordTdd(p, TddKind.Skip)),
        ["tdd_map"] = new(BoardLifecycle.Bound, p => RecordTdd(p, TddKind.Map)),
        ["tdd_revert"] = new(BoardLifecycle.Bound, p => RecordTdd(p, TddKind.Revert)),
        ["quota_wait"] = new(BoardLifecycle.Bound, p => QuotaWait(p)),
        ["checkpoint"] = new(BoardLifecycle.Bound, p => Checkpoint(p)),
        ["handoff"] = new(BoardLifecycle.Bound, p => Handoff(p)),
        ["submit"] = new(BoardLifecycle.Bound, p => Submit(p)),
        ["review"] = new(BoardLifecycle.Bound, p => Review(p)),
        ["verify"] = new(BoardLifecycle.Bound, p => Verify(p)),
        ["finish"] = new(BoardLifecycle.Bound, p => Finish(p)),
        ["deliver"] = new(BoardLifecycle.Bound, p => Deliver(p)),
        ["delivery"] = new(BoardLifecycle.Bound, p => Delivery(p)),
        ["delivery_status"] = new(BoardLifecycle.Bound, p => DeliveryStatus(p)),
        ["delivery_list"] = new(BoardLifecycle.Bound, _ => DeliveryList()),
        ["delivery_review"] = new(BoardLifecycle.Bound, p => DeliveryReview(p)),
        ["merge_pr"] = new(BoardLifecycle.Bound, p => MergeDelivery(p)),
        ["integrate"] = new(BoardLifecycle.Bound, p => Integrate(p)),
        ["gc"] = new(BoardLifecycle.Bound, p => GarbageCollect(p)),
        ["block"] = new(BoardLifecycle.Bound, p => Block(p)),
        ["cancel"] = new(BoardLifecycle.Bound, p => Cancel(p)),
        ["unblock"] = new(BoardLifecycle.Bound, p => Unblock(p)),
        ["retry"] = new(BoardLifecycle.Bound, p => Retry(p)),
        ["recover"] = new(BoardLifecycle.Bound, p => Recover(p)),
        ["assume"] = new(BoardLifecycle.Bound, p => Assume(p)),
        ["rules"] = new(BoardLifecycle.Exempt, p => Rules(p)),
        ["rule_show"] = new(BoardLifecycle.Exempt, p => RuleShow(p)),
        ["rule_add"] = new(BoardLifecycle.Exempt, p => RuleAdd(p)),
        ["rule_update"] = new(BoardLifecycle.Exempt, p => RuleUpdate(p)),
        ["rule_archive"] = new(BoardLifecycle.Exempt, p => RuleArchive(p)),
        ["postmortems"] = new(BoardLifecycle.Exempt, p => Postmortems(p)),
        ["postmortem_show"] = new(BoardLifecycle.Exempt, p => PostmortemShow(p)),
        ["postmortem_add"] = new(BoardLifecycle.Exempt, p => PostmortemAdd(p)),
        ["postmortem_update"] = new(BoardLifecycle.Exempt, p => PostmortemEdit(p)),
        ["postmortem_close"] = new(BoardLifecycle.Exempt, p => PostmortemClose(p)),
        ["glossary"] = new(BoardLifecycle.Exempt, p => Glossary(p)),
        ["glossary_brief"] = new(BoardLifecycle.Exempt, p => GlossaryBrief(p)),
        ["glossary_show"] = new(BoardLifecycle.Exempt, p => GlossaryShow(p)),
        ["term_add"] = new(BoardLifecycle.Exempt, p => TermAdd(p)),
        ["term_update"] = new(BoardLifecycle.Exempt, p => TermUpdate(p)),
        ["term_archive"] = new(BoardLifecycle.Exempt, p => TermArchive(p)),
        ["rules_review"] = new(BoardLifecycle.Bound, _ => RuleReview()),
        ["rules_review_status"] = new(BoardLifecycle.Exempt, _ => RuleReviewStatus()),
        ["rules_review_complete"] = new(BoardLifecycle.Exempt, p => RuleReviewComplete(p)),
        ["board_review"] = new(BoardLifecycle.Bound, _ => BoardReview()),
        ["board_review_status"] = new(BoardLifecycle.Bound, _ => BoardReviewStatus()),
        ["board_review_complete"] = new(BoardLifecycle.Exempt, p => BoardReviewComplete(p)),
        ["archive"] = new(BoardLifecycle.Bound, p => Archive(p)),
        ["restore"] = new(BoardLifecycle.Bound, p => Restore(p)),
        ["export"] = new(BoardLifecycle.Exempt, p => Export(p)),
        ["import"] = new(BoardLifecycle.Owner, p => Import(p)),
        ["stats"] = new(BoardLifecycle.Bound, _ => Board().Stats()),
        ["quota"] = new(BoardLifecycle.BoundForTask, p => Quota(p)),
        ["doctor"] = new(BoardLifecycle.Exempt, _ => Doctor()),
    };

    private object Ping() => new
    {
        ok = true,
        root = _root,
        initialized = ports.Paths.HasBoard(_root),
        version = EngineVersion,
        protocol = EngineProtocol,
        capabilities = new[] { "log_ingest", "task_tags", "concurrent_requests" },
    };

    private InitResult Init(JsonElement parameters)
    {
        InitResult result = ports.Initializer.Initialize(
            _root,
            Param(parameters, "base_branch"),
            ParamInt(parameters, "wip"),
            ParamBool(parameters, "force") ?? false);
        _board = null;
        OpenBoard();
        return result;
    }

    private object Status(JsonElement parameters)
    {
        LoopPauseState pause = ReadPauseState();
        FleetConfig config = ports.Configs.Load(_root);
        BoardStatus status = EffectiveStatus(pause);
        if (Has(parameters, "owner_liveness"))
        {
            status = OwnerLivenessReport.Annotate(
                status,
                SessionLivenessMap.Parse(parameters.GetProperty("owner_liveness")));
        }

        return status with
        {
            LoopStall = _stall.Snapshot(config.LoopStallMinutes),
            LoopRefresh = _refresh.Snapshot(config.LoopRefreshMaxDeferralMinutes),
            Quota = StatusQuota(),
            Effort = new EffortSettings
            {
                Levels = config.EffortLevels,
                Pins = config.EffortPins.ToDictionary(),
            },
            EngineVersion = EngineVersion,
            EngineProtocol = EngineProtocol,
        };
    }

    private QuotaPlan StatusQuota()
    {
        try
        {
            return ports.Quota.Cached(_root);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return new QuotaPlan
            {
                GeneratedAt = FleetTime.Format(ports.Clock.UtcNow),
                Degraded = true,
                Reason = "quota probe failed",
                ProbeOk = false,
                ProbeError = exception.Message,
                Cached = false,
            };
        }
    }

    private bool Paused()
    {
        return ReadPauseState().Paused;
    }

    private LoopPauseState ReadPauseState()
    {
        LoopPauseState pause = ports.Loop.PauseState();
        var peakPause = string.Equals(pause.Source, FleetLoop.PeakHourSource, StringComparison.Ordinal);

        // A manual marker or a config failure leaves the schedule unevaluated
        // recording that as "inactive" would log a false resume transition.
        _peak = peakPause || pause.ScheduleEvaluated
            ? new PeakHourObservation(peakPause, pause.Window)
            : null;
        if (pause.Paused || !ports.Paths.FileExists(ports.Paths.PausePath(_root)))
        {
            return pause;
        }

        // Some loop adapters surface the marker only through the path port.
        // Fold it into the same state so admission and status cannot disagree.
        return pause with { Paused = true };
    }

    private static string? PauseReasonValue(LoopPauseState pause)
    {
        return pause.Paused && !string.IsNullOrWhiteSpace(pause.Reason) ? pause.Reason : null;
    }

    private BoardStatus EffectiveStatus()
    {
        return EffectiveStatus(ReadPauseState());
    }

    private BoardStatus EffectiveStatus(LoopPauseState pause)
    {
        BoardStatus status = Board().StatusSummary();
        if (!pause.Paused)
        {
            return status;
        }

        var reason = PauseReasonValue(pause);
        return status with
        {
            Paused = true,
            PausedReason = reason,
            NeedsTick = false,
            RequiredClaims = 0,
            Reasons = reason is null ? ["paused"] : ["paused", $"pause reason: {reason}"],
        };
    }

    private object BoardTasks()
    {
        return Board().BoardTasks();
    }

    private object Context()
    {
        var initialized = ports.Paths.HasBoard(_root);
        BoardStatus? status = initialized ? EffectiveStatus() : null;
        var branch = SafeGit(["branch", "--show-current"]);
        var head = SafeGit(["rev-parse", "--short", "HEAD"]);
        var porcelain = SafeGit(["status", "--short", "--branch"]);
        var log = SafeGit(["log", "--oneline", "-15"]);
        var lastCommit = SafeGit(["log", "-1", "--pretty=format:%h%x09%an%x09%ar%x09%s"]);
        var diffStat = SafeGit(["diff", "--stat"]);
        PathListing files = SafePaths();
        IReadOnlyList<ProjectRule> ruleList = ContextRules(initialized);
        var rules = ruleList.Select(rule => new
        {
            id = rule.Id,
            title = rule.Title,
            kind = rule.Kind,
            severity = rule.Severity,
            enforcement = rule.Enforcement,
            check = rule.Check,
            scope = rule.Scope,
            prevention_task = rule.PreventionTask,
        }).ToArray();

        IReadOnlyList<Postmortem> postmortemList = ContextPostmortems(initialized);
        var postmortems = postmortemList.Select(item => new
        {
            id = item.Id,
            title = item.Title,
            severity = item.Severity,
            status = item.Status,
            root_cause = item.RootCause,
            prevention = item.Prevention,
            source_task = item.SourceTask,
            rule_ids = item.RuleIds,
            gate_task_ids = item.GateTaskIds,
            created_at = item.CreatedAt,
        }).ToArray();
        RuleReviewStatus? ruleReview = ContextRuleReview(initialized);
        BoardReviewStatus? boardReview = ContextBoardReview(initialized);
        var text = ContextText(
            initialized,
            status,
            branch,
            head,
            lastCommit,
            porcelain,
            diffStat,
            log,
            files.Count);

        return new
        {
            root = _root,
            initialized,
            board = status,
            rules,
            rule_count = rules.Length,
            postmortems,
            postmortem_count = postmortems.Length,
            rule_review = ruleReview,
            board_review = boardReview,
            git = new
            {
                branch = string.IsNullOrWhiteSpace(branch) ? null : branch.Trim(),
                head = string.IsNullOrWhiteSpace(head) ? null : head.Trim(),
                status = string.IsNullOrWhiteSpace(porcelain) ? null : porcelain.Trim(),
                last_commit = string.IsNullOrWhiteSpace(lastCommit) ? null : lastCommit.Trim(),
                diff_stat = string.IsNullOrWhiteSpace(diffStat) ? null : Truncate(diffStat, 4_000),
                recent_commits = string.IsNullOrWhiteSpace(log)
                    ? []
                    : log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            },
            repo = new
            {
                tracked_files = files.Count,
                sample_files = files.Sample,
            },
            text,
        };
    }

    private IReadOnlyList<ProjectRule> ContextRules(bool initialized) =>
        initialized ? ports.Rules.List(false, null) : [];

    private IReadOnlyList<Postmortem> ContextPostmortems(bool initialized) =>
        initialized ? ports.Postmortems.List(includeClosed: false) : [];

    private RuleReviewStatus? ContextRuleReview(bool initialized) =>
        initialized ? ports.RuleReviews.Status() : null;

    private BoardReviewStatus? ContextBoardReview(bool initialized) =>
        initialized ? ReviewStatus() : null;

    private string ContextText(
        bool initialized,
        BoardStatus? status,
        string branch,
        string head,
        string lastCommit,
        string porcelain,
        string diffStat,
        string log,
        int trackedFiles)
    {
        var countsLine = CountsLine(status);
        var boardLine = BoardLine(initialized, countsLine);
        var recent = RecentCommits(log);
        var lines = new List<string>
        {
            $"Root: {_root}",
            $"Board: {boardLine}",
            $"Branch: {DisplayOr(branch, "unknown")} @ {DisplayOr(head, "unknown")}",
            $"Last commit: {DisplayOr(lastCommit, "none")}",
            $"Working tree:\n{DisplayOr(porcelain, "clean")}",
            $"Diff stat:\n{DisplayOrTruncated(diffStat, "none", 4_000)}",
            $"Recent commits:\n{recent}",
            $"Tracked files: {trackedFiles}",
        };
        if (!string.IsNullOrWhiteSpace(status?.Capacity?.Reason))
        {
            lines.Add($"Capacity: {status.Capacity.Reason}");
        }

        return string.Join("\n\n", lines);
    }

    private static string CountsLine(BoardStatus? status)
    {
        StatusCounts? counts = status?.Counts;
        return counts is null
            ? string.Empty
            : string.Join(
                " · ",
                new (string Name, int Value)[]
                {
                    ("backlog", counts.Backlog),
                    ("ready", counts.Ready),
                    ("doing", counts.Doing),
                    ("review", counts.Review),
                    ("done", counts.Done),
                    ("blocked", counts.Blocked),
                    ("cancelled", counts.Cancelled),
                }
                    .Where(static item => item.Value > 0)
                    .Select(static item => $"{item.Name} {item.Value}"));
    }

    private static string BoardLine(bool initialized, string countsLine)
    {
        if (!initialized)
        {
            return "not initialized (no fleet record)";
        }

        return countsLine.Length > 0 ? countsLine : "empty board";
    }

    private static string RecentCommits(string log) =>
        string.IsNullOrWhiteSpace(log)
            ? "none"
            : string.Join(
                "\n",
                log.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static string DisplayOr(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string DisplayOrTruncated(string value, string fallback, int max) =>
        string.IsNullOrWhiteSpace(value) ? fallback : Truncate(value, max);

    private string SafeGit(string[] args)
    {
        try
        {
            return ports.Git.Out(_root, args);
        }
        catch (Exception exception) when (exception is FleetException or InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private PathListing SafePaths()
    {
        try
        {
            return ports.Git.ListPaths(_root, 200);
        }
        catch (Exception exception) when (exception is FleetException or InvalidOperationException)
        {
            return new PathListing(0, []);
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : $"{value[..max]}\n…";

    private object NeedsTick(JsonElement parameters)
    {
        var force = ParamBool(parameters, "force") ?? false;
        BoardStatus status = ports.Loop.Status(force, LoopBoardReads());
        return new
        {
            needs_tick = status.NeedsTick,
            reasons = status.Reasons,
            paused = status.Paused,
            paused_reason = status.Paused ? status.PausedReason : null,
            claimable_ready = status.ClaimableReady,
            required_claims = status.RequiredClaims,
            status,
        };
    }

    private OcFleet.Core.LoopDecision LoopDecide(JsonElement parameters)
    {
        LoopPauseState pause = ReadPauseState();
        return ports.Loop.Decide(ParseObservation(parameters), pause, LoopBoardReads());
    }

    private OcFleet.Core.LoopStatusInfo LoopTick(JsonElement parameters)
    {
        var error = Param(parameters, "error");
        LoopObservation observation = ParseObservation(parameters);
        return ports.Loop.RecordTick(
            ParamBool(parameters, "success") ?? false,
            ParamBool(parameters, "waiting_for_user") ?? observation.PendingForms > 0,
            ParamBool(parameters, "context_error") ?? LooksLikeContextError(error),
            error,
            LoopBoardReads());
    }

    // The loop reads the board the lifecycle already bound, resolved only when an
    // evaluation needs it, so board-free tick reports work on an uninitialized root.
    // It has no board source of its own, so it can never open the writable store.
    private EngineLoopBoardReads LoopBoardReads() => new(Board);

    private OcFleet.Core.LoopStatusInfo LoopStatus(JsonElement parameters)
    {
        LoopPauseState pause = ReadPauseState();
        return ports.Loop.StatusInfo(ParseObservation(parameters), pause);
    }

    private OcFleet.Core.LoopStatusInfo LoopReset() => ports.Loop.Reset();

    private object LoopPreflight()
    {
        LoopPauseState pause = ReadPauseState();
        return new
        {
            initialized = ports.Paths.HasBoard(_root),
            paused = pause.Paused,
            paused_reason = pause.Paused ? pause.Reason : null,
            config_diagnostic = pause.ConfigDiagnostic,
        };
    }

    /// <summary>
    /// Command: record one plugin poll of the loop session. The board facts come
    /// from the engine's own status, so the plugin only reports what the host
    /// knows (session, busy, forms, last tool activity).
    /// </summary>
    private object LoopStallObserve(JsonElement parameters)
    {
        BoardStatus status = EffectiveStatus();
        var activity = ParamLong(parameters, "last_activity_ms");
        var observation = new LoopStallObservation(
            status.NeedsTick,
            status.InFlight.Count,
            status.Paused,
            Param(parameters, "session"),
            ParamBool(parameters, "busy"),
            ParamInt(parameters, "pending_forms") ?? 0,
            activity is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null,
            ports.Loop.StatusInfo(new LoopObservation()).ClaimViolation is not null);
        var threshold = ports.Configs.Load(_root).LoopStallMinutes;
        LoopStallDecision decision = _stall.Observe(observation, threshold);
        if (decision.Restart)
        {
            _stallEntry = StallEntry("restart", decision.Snapshot, null);
        }

        return new
        {
            restart = decision.Restart,
            nudge = decision.Nudge,
            session = decision.Session,
            state = decision.Snapshot.State,
            threshold_minutes = decision.Snapshot.ThresholdMinutes,
            silent_seconds = decision.Snapshot.ElapsedSeconds,
        };
    }

    private object LoopStallOutcome(JsonElement parameters)
    {
        var session = Required(parameters, "session");
        var outcome = Required(parameters, "outcome");
        var threshold = ports.Configs.Load(_root).LoopStallMinutes;
        _stall.RecordOutcome(session, outcome);
        _stallEntry = StallEntry("outcome", _stall.Snapshot(threshold), outcome);
        return new { recorded = true };
    }

    /// <summary>
    /// Command: judge whether a stale loop context may be replaced now. Board
    /// facts come from the engine's own status; the plugin reports only what the
    /// host knows (session, context age and size, tool call in flight). A fact
    /// the plugin omits is unknown and defers. Architects run as in-progress
    /// tasks, so they are already counted with the workers unless the plugin
    /// reports them separately. The only side effect is a restart request, which
    /// the plugin carries out through the existing restart path.
    /// </summary>
    private object LoopRefreshObserve(JsonElement parameters)
    {
        BoardStatus status = EffectiveStatus();
        FleetConfig config = ports.Configs.Load(_root);
        var session = Param(parameters, "session");
        var age = ParamLong(parameters, "context_age_ms");
        var facts = new LoopContextFacts(
            age is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
            ParamLong(parameters, "context_tokens"),
            _refresh.BlockDisagreement(session, status.Blocked.Select(static task => task.Id)),
            status.InFlight.Count,
            status.ReviewsPending.Count,
            ParamInt(parameters, "architects_in_flight") ?? 0,
            status.DeliveryPending.Count,
            status.DoneUnintegrated.Count,
            ParamBool(parameters, "tool_in_flight"));
        LoopRefreshDecision decision = LoopContextRefreshPolicy.Decide(
            facts,
            new LoopRefreshThresholds(TimeSpan.FromMinutes(config.LoopRefreshAgeMinutes), config.LoopRefreshMaxTokens));
        _refresh.Record(decision);
        // A Refresh decision needs the block comparison, which exists only for a named session.
        var refresh = decision.Action == LoopRefreshAction.Refresh;
        return new
        {
            restart = refresh,
            session = refresh ? session!.Trim() : null,
            action = decision.Action.ToString().ToLowerInvariant(),
            reason = decision.Reason,
        };
    }

    private static LoopStallLogEntry StallEntry(string action, LoopStallSnapshot snapshot, string? outcome) =>
        new(action, snapshot.State, snapshot.ThresholdMinutes, snapshot.ElapsedSeconds, outcome);

    private object LoopRestartPlan(JsonElement parameters)
    {
        LoopRestartPlan plan = LoopRestartArbiter.Decide(
            Param(parameters, "current"),
            Param(parameters, "expected"),
            ReadPauseState().Paused);
        return new { action = plan.Action, session = plan.Session, paused = plan.Paused };
    }

    private object LoopLeaseStatus()
    {
        LoopLease? lease = _lease.Status();
        return new { held = lease is not null, owner = lease?.Owner, expires_at = lease?.ExpiresAt };
    }

    private object LoopLeaseAcquire(JsonElement parameters) =>
        LeaseReply(_lease.Acquire(Required(parameters, "owner")));

    private object LoopLeaseRelease(JsonElement parameters) =>
        LeaseReply(_lease.Release(Required(parameters, "owner")));

    /// <summary>
    /// Fences a host session create: persists the reserved identifier before the
    /// plugin calls the host. Another unresolved create refuses it and writes
    /// nothing, so a lease takeover can never start a second create.
    /// </summary>
    private object LoopCreateReserve(JsonElement parameters)
    {
        var id = Required(parameters, "id");
        var owner = Required(parameters, "owner");
        var generation = RequiredGeneration(parameters);
        LoopLease? lease = _lease.Status();
        if (lease is null
            || !string.Equals(lease.Owner, owner, StringComparison.Ordinal)
            || _lifecycle.Generation != generation)
        {
            return new { action = "stale", generation = _lifecycle.Generation, pending = _lifecycle.PendingCreate };
        }
        var reserved = _lifecycle.Reserve(generation, id);
        return reserved is { } after
            ? new { action = "reserved", generation = after, pending = _lifecycle.PendingCreate }
            : new { action = "pending", generation = _lifecycle.Generation, pending = _lifecycle.PendingCreate };
    }

    private object LoopCreateResolve(JsonElement parameters)
    {
        var stored = _lifecycle.Resolve(
            RequiredGeneration(parameters), Required(parameters, "id"), Required(parameters, "session"));
        return new { action = stored ? "resolved" : "stale", generation = _lifecycle.Generation, pending = _lifecycle.PendingCreate };
    }

    private object LoopCreateRelease(JsonElement parameters)
    {
        var stored = _lifecycle.Release(RequiredGeneration(parameters), Required(parameters, "id"));
        return new { action = stored ? "released" : "stale", generation = _lifecycle.Generation, pending = _lifecycle.PendingCreate };
    }

    /// <summary>Query: projects the stored candidate, placement and generation without writing.</summary>
    private object LoopCandidateRead()
    {
        var generation = _lifecycle.Generation;
        return new
        {
            candidate = _lifecycle.Candidate,
            placement = _lifecycle.Placement,
            generation,
            quota_stop = _lifecycle.PendingQuotaStop,
            pending_create = _lifecycle.PendingCreate,
            fenced = _lifecycle.Fenced,
            diagnostic = _lifecycle.Diagnostic,
        };
    }

    /// <summary>
    /// Command: journals the intent to retire a stale session before the plugin
    /// touches the host. Replies recorded, stale (generation differs) or pending
    /// (an intent is already journaled); only recorded writes.
    /// </summary>
    private object LoopQuotaStopRecord(JsonElement parameters)
    {
        var expected = RequiredGeneration(parameters);
        var stored = _lifecycle.RecordQuotaStop(expected, Required(parameters, "id"), Required(parameters, "session"));
        string action;
        if (stored is not null)
        {
            action = "recorded";
        }
        else if (_lifecycle.Generation != expected)
        {
            action = "stale";
        }
        else
        {
            action = "pending";
        }

        return new { action, generation = _lifecycle.Generation, quota_stop = _lifecycle.PendingQuotaStop };
    }

    /// <summary>
    /// Command: acknowledges the intent <c>id</c>. Idempotent: replies acked,
    /// stale (generation differs) or none (no such intent is pending, so a lost
    /// acknowledgement that is replayed is harmless); only acked writes.
    /// </summary>
    private object LoopQuotaStopAck(JsonElement parameters)
    {
        var expected = RequiredGeneration(parameters);
        var acknowledged = _lifecycle.AckQuotaStop(expected, Required(parameters, "id"));
        string action;
        if (acknowledged)
        {
            action = "acked";
        }
        else if (_lifecycle.Generation != expected)
        {
            action = "stale";
        }
        else
        {
            action = "none";
        }

        return new { action, generation = _lifecycle.Generation, quota_stop = _lifecycle.PendingQuotaStop };
    }

    /// <summary>
    /// Command: clears the candidate only at the expected generation. Replies
    /// cleared, stale (generation differs) or none (nothing stored); only
    /// cleared writes.
    /// </summary>
    private object LoopCandidateClear(JsonElement parameters)
    {
        var expected = RequiredGeneration(parameters);
        var cleared = _lifecycle.ClearCandidate(expected);
        string action;
        if (cleared)
        {
            action = "cleared";
        }
        else if (_lifecycle.Generation != expected)
        {
            action = "stale";
        }
        else
        {
            action = "none";
        }

        return new { action, generation = _lifecycle.Generation, candidate = _lifecycle.Candidate };
    }

    /// <summary>Methods a retired loop session may never call.</summary>
    private static readonly HashSet<string> FencedGuarded =
    [
with(StringComparer.Ordinal),         "claim", "claim_next", "tool",
    ];

    /// <summary>
    /// Methods that write the loop lifecycle or claim from it; refused while the
    /// stored lifecycle is corrupt so a silent empty read cannot overwrite it.
    /// </summary>
    private static readonly HashSet<string> CorruptGuarded =
    [
        with(StringComparer.Ordinal),
        "claim", "claim_next",
        "loop_create_reserve", "loop_create_resolve", "loop_create_release",
        "loop_candidate_clear", "loop_fence", "loop_place",
        "loop_quota_stop_record", "loop_quota_stop_ack",
    ];

    /// <summary>
    /// Refuses a claim, tool call, or tick report from a retired loop session
    /// before any counter, board, or loop state is touched.
    /// </summary>
    private void RejectFencedCaller(string method, JsonElement parameters)
    {
        if (FencedGuarded.Contains(method) && _lifecycle.IsFenced(Param(parameters, "session")))
        {
            throw new FleetException(
                "this loop session was retired by a restart; it may not claim tasks or report ticks",
                "loop_fenced");
        }
    }

    /// <summary>
    /// Refuses a lifecycle write or task claim while the stored lifecycle is
    /// corrupt, before the request prepares the board or touches state.
    /// </summary>
    private void RejectCorruptLifecycle(string method)
    {
        if (CorruptGuarded.Contains(method) && _lifecycle.Diagnostic is { } diagnostic)
        {
            throw new FleetException(diagnostic, "loop_lifecycle_corrupt");
        }
    }

    /// <summary>
    /// Command: retires a loop session. It is recorded durably, dropped as the
    /// placement or candidate, and every task it still owns is requeued even
    /// when the host reports it alive. Idempotent.
    /// </summary>
    private object LoopFence(JsonElement parameters)
    {
        var fenced = _lifecycle.Fence(Required(parameters, "session"));
        IReadOnlyList<RecoveredTask> requeued = RequeueFencedOwners();
        return new
        {
            action = fenced ? "fenced" : "already_fenced",
            generation = _lifecycle.Generation,
            requeued = requeued.Select(static released => released.Id).ToArray(),
        };
    }

    /// <summary>Command: records the replacement as the loop placement; a fenced session is refused.</summary>
    private object LoopPlace(JsonElement parameters)
    {
        var placed = _lifecycle.Place(Required(parameters, "session"));
        return new { action = placed ? "placed" : "refused", generation = _lifecycle.Generation, placement = _lifecycle.Placement };
    }

    /// <summary>Releases every in-progress task owned by a fenced session, whatever the host reports.</summary>
    private IReadOnlyList<RecoveredTask> RequeueFencedOwners()
    {
        IReadOnlyList<string> fenced = _lifecycle.Fenced;
        if (fenced.Count == 0 || !ports.Paths.HasBoard(_root))
        {
            return [];
        }

        // Releasing owned tasks is the one board write a fence performs, so it
        // binds the board itself; a fence before any session was retired never does.
        OpenBoard();
        var owned = Board().ListTasks(TaskStatus.Doing, false, null, false, null)
            .Where(task => task.OwnerSession is { } owner && fenced.Contains(owner))
            .ToDictionary(
                task => task.Id,
                task => SessionLiveness.Missing with { Claim = new ObservedClaim(task.OwnerSession, task.LeaseUntil, task.Attempts) },
                StringComparer.Ordinal);
        return owned.Count == 0
            ? []
            : Board().RecoverDeadOwners(new SessionLivenessMap(owned), "fleet-loop-fence");
    }

    private static long RequiredGeneration(JsonElement parameters) =>
        long.TryParse(Required(parameters, "generation"), System.Globalization.CultureInfo.InvariantCulture, out var generation)
            ? generation
            : throw new FleetException("invalid generation", "invalid_params");

    private static LoopLifecycle OpenMemoryLifecycle()
    {
        var store = new MemoryLoopLifecycleStore();
        return new LoopLifecycle(store, store);
    }

    private static object LeaseReply(LoopLeaseDecision decision) => new
    {
        action = decision.Action,
        owner = decision.Lease?.Owner,
        expires_at = decision.Lease?.ExpiresAt,
        took_over = decision.TookOver,
    };

    private object LoopPause(JsonElement parameters)
    {
        var reason = Param(parameters, "reason");
        _ = ports.Loop.Pause(reason);
        LoopPauseState pause = ReadPauseState();
        return new { paused = true, paused_reason = pause.Reason };
    }

    private object LoopResume()
    {
        _ = ports.Loop.Resume();
        LoopPauseState pause = ReadPauseState();
        return new
        {
            paused = pause.Paused,
            paused_reason = PauseReasonValue(pause),
            paused_source = pause.Paused ? pause.Source : null,
        };
    }

    private bool LoopTicker(JsonElement parameters)
    {
        var action = Required(parameters, "action");
        if (action == "claim" && (Paused() || !ports.Paths.HasBoard(_root)))
        {
            return false;
        }

        var owner = Required(parameters, "owner");
        return action switch
        {
            "claim" => ports.Ticker.Claim(owner, ParamInt(parameters, "pid") ?? ports.Environment.ProcessId),
            "release" => ports.Ticker.Release(owner),
            _ => throw new FleetException("ticker action must be claim or release", "invalid_params"),
        };
    }

    private SyncPlan SyncPlan(JsonElement parameters)
    {
        FleetSyncConfig config;
        bool explicitConfig;
        config = ParseSyncConfig(parameters, out explicitConfig);
        return ports.Sync.Plan(explicitConfig ? config : null, BoundBoards());
    }

    private SyncStatus SyncEnable(JsonElement parameters)
    {
        FleetSyncConfig config = ParseSyncConfig(parameters, out _);
        var confirmed = ParamBool(parameters, "confirmed") ?? false;
        return ports.Sync.Enable(config, confirmed);
    }

    private SyncStatus SyncStatus(JsonElement parameters)
    {
        _ = parameters;
        return ports.Sync.Status();
    }

    private SyncRunResult SyncNow(JsonElement parameters) =>
        ports.Sync.Now(ParamBool(parameters, "dry_run") ?? false, BoundBoards());

    // Sync reads and writes local tasks through the board the lifecycle already
    // bound; it resolves it only when a run touches a task, so a disabled sync
    // needs no board and nothing here can open the writable store.
    private DeferredBoardSource BoundBoards() => new(() => Board().Source);

    private SyncStatus SyncDisable(JsonElement parameters)
    {
        _ = parameters;
        return ports.Sync.Disable();
    }

    /// <summary>
    /// The sync tools send a flat snake_case payload. A nested `config` object is
    /// also accepted for callers that already build one; flat keys win.
    /// </summary>
    private static FleetSyncConfig ParseSyncConfig(JsonElement parameters, out bool explicitConfig)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            explicitConfig = false;
            return new FleetSyncConfig();
        }

        SyncConfigInput flat;
        FleetSyncConfig config = ReadSyncConfigInput(parameters, out flat, out explicitConfig);
        (config, explicitConfig) = ApplySyncIdentity(config, explicitConfig, flat);
        (config, explicitConfig) = ApplySyncBoard(config, explicitConfig, flat.Board);
        (config, explicitConfig) = ApplySyncMapping(config, explicitConfig, flat.Mapping);
        (config, explicitConfig) = ApplySyncFlags(config, explicitConfig, flat);
        return config;
    }

    private static FleetSyncConfig ReadSyncConfigInput(
        JsonElement parameters,
        out SyncConfigInput flat,
        out bool explicitConfig)
    {
        var hasNested = parameters.TryGetProperty("config", out JsonElement nested)
                        && nested.ValueKind == JsonValueKind.Object;
        FleetSyncConfig config;
        try
        {
            config = hasNested
                ? nested.Deserialize<FleetSyncConfig>(FleetJson.ConfigOptions)!
                : new FleetSyncConfig();
            config = config with { Mapping = NormalizeSyncMapping(config.Mapping) };
            flat = parameters.Deserialize<SyncConfigInput>(FleetJson.ConfigOptions)!;
        }
        catch (JsonException)
        {
            throw new FleetException("invalid sync configuration", "invalid_params");
        }

        explicitConfig = hasNested;
        return config;
    }

    private static (FleetSyncConfig Config, bool Explicit) ApplySyncIdentity(
        FleetSyncConfig config,
        bool explicitConfig,
        SyncConfigInput flat)
    {
        if (flat.Provider is { } provider)
        {
            config = config with { Provider = NormalizeSyncProvider(provider) };
            explicitConfig = true;
        }

        if (flat.Mode is { } mode)
        {
            config = config with { Mode = NormalizeSyncMode(mode) };
            explicitConfig = true;
        }

        return (config, explicitConfig);
    }

    private static (FleetSyncConfig Config, bool Explicit) ApplySyncBoard(
        FleetSyncConfig config,
        bool explicitConfig,
        SyncBoardRef? board)
    {
        if (board is null)
        {
            return (config, explicitConfig);
        }

        SyncBoardRef current = config.Board ?? new SyncBoardRef();
        config = config with
        {
            Board = new SyncBoardRef
            {
                Owner = board.Owner ?? current.Owner,
                Repo = board.Repo ?? current.Repo,
                Number = board.Number ?? current.Number,
                Name = board.Name ?? current.Name,
                Url = board.Url ?? current.Url,
            },
        };
        return (config, true);
    }

    private static (FleetSyncConfig Config, bool Explicit) ApplySyncMapping(
        FleetSyncConfig config,
        bool explicitConfig,
        Dictionary<string, string>? mapping)
    {
        if (mapping is not { Count: > 0 })
        {
            return (config, explicitConfig);
        }

        var merged = new Dictionary<string, string>(config.Mapping, StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in mapping)
        {
            if (!string.IsNullOrWhiteSpace(pair.Key))
            {
                merged[pair.Key.Trim().ToLowerInvariant()] = pair.Value;
            }
        }

        return (config with { Mapping = merged }, true);
    }

    private static (FleetSyncConfig Config, bool Explicit) ApplySyncFlags(
        FleetSyncConfig config,
        bool explicitConfig,
        SyncConfigInput flat)
    {
        if (flat.ImportNew is { } importNew)
        {
            config = config with { ImportNew = importNew };
            explicitConfig = true;
        }

        if (flat.ExportNew is { } exportNew)
        {
            config = config with { ExportNew = exportNew };
            explicitConfig = true;
        }

        if (flat.CloseRemoteOnDone is { } closeRemoteOnDone)
        {
            config = config with { CloseRemoteOnDone = closeRemoteOnDone };
            explicitConfig = true;
        }

        if (flat.ConflictPolicy is { } conflictPolicy)
        {
            config = config with { ConflictPolicy = conflictPolicy };
            explicitConfig = true;
        }

        if (flat.Enabled is { } enabled)
        {
            config = config with { Enabled = enabled };
            explicitConfig = true;
        }

        return (config, explicitConfig);
    }

    private static Dictionary<string, string> NormalizeSyncMapping(Dictionary<string, string>? mapping)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (mapping is null)
        {
            return result;
        }

        foreach (KeyValuePair<string, string> pair in mapping)
        {
            if (!string.IsNullOrWhiteSpace(pair.Key))
            {
                result[pair.Key.Trim().ToLowerInvariant()] = pair.Value?.Trim() ?? string.Empty;
            }
        }

        return result;
    }

    private static string NormalizeSyncProvider(string provider)
    {
        var value = provider.Trim().ToLowerInvariant();
        return value switch
        {
            "" or "github" => "github",
            "gitlab" => "gitlab",
            _ => throw new FleetException(
                $"unsupported kanban provider '{provider}'; expected github or gitlab",
                "sync_unsupported"),
        };
    }

    private static string NormalizeSyncMode(string mode) =>
        mode.Trim().ToLowerInvariant() switch
        {
            "" or "bidirectional" or "plan" => "bidirectional",
            "pull" or "import" => "import",
            "push" or "export" => "export",
            _ => throw new FleetException(
                "sync mode must be plan, pull, push, or bidirectional",
                "invalid_params"),
        };

    private sealed record SyncConfigInput(
        string? Provider,
        string? Mode,
        SyncBoardRef? Board,
        Dictionary<string, string>? Mapping,
        bool? ImportNew,
        bool? ExportNew,
        bool? CloseRemoteOnDone,
        string? ConflictPolicy,
        bool? Enabled);

    private object Tool(JsonElement parameters)
    {
        var name = Required(parameters, "name");
        if (!name.StartsWith("fleet_", StringComparison.Ordinal))
        {
            throw new FleetException("tool name must start with fleet_", "invalid_params");
        }

        var method = name["fleet_".Length..];
        JsonElement input = parameters.TryGetProperty("input", out JsonElement value)
                    && value.ValueKind == JsonValueKind.Object
            ? value
            : default;
        if (method == "attach_file" && ReceiptId(input) is not null)
        {
            var receiptResult = Dispatch(method, input);
            return new { content = SerializeToolResult(method, input, receiptResult) };
        }

        JsonElement merged = MergeToolInput(input, Param(parameters, "session"));
        var result = Dispatch(method, merged);
        if (method == "board" && result is BoardRenderResult board)
        {
            return new { content = board.Text };
        }

        return new { content = SerializeToolResult(method, merged, result) };
    }

    /// <summary>
    /// Serializes a tool result. For fleet_add and fleet_refine, bare-directory
    /// touches add an advisory warnings array to the task JSON; the warning is
    /// response-only and the supplied touches are persisted unchanged.
    /// </summary>
    private static string SerializeToolResult(string method, JsonElement input, object result)
    {
        IReadOnlyList<string> warnings = method is "add" or "refine" && ParamStrings(input, "touches") is { } touches
            ? ArchitectReplyValidator.BareDirectoryTouches(touches)
            : [];
        if (warnings.Count == 0)
        {
            return JsonSerializer.Serialize(result, ToolJsonOptions);
        }

        JsonObject node = JsonSerializer.SerializeToNode(result, ToolJsonOptions)!.AsObject();
        node["warnings"] = new JsonArray(
            [.. warnings.Select(entry => JsonValue.Create(ArchitectReplyValidator.BareDirectoryAdvice(entry)))]);
        return node.ToJsonString(ToolJsonOptions);
    }

    private static JsonElement MergeToolInput(JsonElement input, string? session)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (input.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in input.EnumerateObject())
            {
                values[property.Name] = property.Value.Clone();
            }
        }

        if (!string.IsNullOrWhiteSpace(session)
            && !values.ContainsKey("session"))
        {
            values["session"] = JsonSerializer.SerializeToElement(session);
        }

        return JsonSerializer.SerializeToElement(values, EngineJsonOptions);
    }

    private static LoopObservation ParseObservation(JsonElement parameters)
    {
        JsonElement session = parameters.ValueKind == JsonValueKind.Object
                      && parameters.TryGetProperty("session", out JsonElement value)
                      && value.ValueKind == JsonValueKind.Object
            ? value
            : default;
        return new LoopObservation
        {
            Force = ParamBool(parameters, "force") ?? false,
            ContextTokens = ParamInt(parameters, "context_tokens"),
            CompactionFailed = ParamBool(parameters, "compaction_failed") ?? false,
            SessionExists = ParamBool(session, "exists") ?? true,
            SessionBusyAt = ParamLong(session, "busy"),
            SessionIdleAt = ParamLong(session, "idle"),
            PendingForms = ParamInt(session, "pending_forms") ?? 0,
            FormTitle = Param(session, "form_title"),
            LastMessageType = Param(session, "last_message_type"),
            LastMessageText = Param(session, "last_message_text"),
        };
    }

    private static bool LooksLikeContextError(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return false;
        }

        string[] terms = ["context", "token", "too long", "maximum", "compact", "overflow", "length"];
        return Array.Exists(terms, term => error.Contains(term, StringComparison.OrdinalIgnoreCase));
    }



    private object List(JsonElement parameters)
    {
        TaskStatus? status = Param(parameters, "status") is { } value
            ? FleetValues.ParseStatus(value)
            : null;
        var tag = ParamTag(parameters);
        return Board().ListTasks(
            status,
            ParamBool(parameters, "ready") ?? false,
            ParamInt(parameters, "limit"),
            ParamBool(parameters, "include_archived") ?? false,
            ParamInt(parameters, "offset"),
            tag);
    }

    private FleetTask Show(JsonElement parameters)
    {
        FleetTask task = Board().GetTask(
            Required(parameters, "id"),
            ParamBool(parameters, "reviews") ?? false,
            includeAttachments: true);
        FleetConfig config = ports.Configs.Load(_root);
        return task with
        {
            Effort = EffortPolicy.Decide(
                EffortRoles.Architect,
                EffortSignals.FromTask(task),
                config.EffortLevels,
                config.EffortPins),
        };
    }

    private object SpawnTargetQuery(JsonElement parameters)
    {
        FleetTask task = Board().GetTask(Required(parameters, "id"), includeReviews: false, includeAttachments: false);
        SpawnTargetResult result = ports.SpawnTargets!.Resolve(_root, task, Required(parameters, "role"));
        return new
        {
            task = result.Task,
            role = result.Role,
            directory = result.Directory,
            branch = result.Branch,
        };
    }

    private FleetTask Add(JsonElement parameters)
    {
        IReadOnlyList<string>? touches = ParamStrings(parameters, "touches");
        var tags = ParamTags(parameters);
        return Board().AddTask(new AddTaskRequest
        {
            Title = Required(parameters, "title"),
            Body = Param(parameters, "body") ?? string.Empty,
            Acceptance = Param(parameters, "acceptance") ?? string.Empty,
            Touches = touches is null ? null : FleetValues.NormalizeTouches(touches),
            Tags = tags,
            Size = Param(parameters, "size") is { } size ? FleetValues.ParseSize(size) : TaskSize.S,
            Risk = Param(parameters, "risk") is { } risk ? FleetValues.ParseRisk(risk) : TaskRisk.Standard,
            Priority = ParamInt(parameters, "priority") ?? 50,
            Iteration = ParamInt(parameters, "iteration"),
            ParentId = Param(parameters, "parent_id"),
            DependsOn = ParamStrings(parameters, "depends_on"),
            ReviewCount = ParamInt(parameters, "review_count"),
            VerifyRequired = ParamBool(parameters, "verify_required"),
            Ready = ParamBool(parameters, "ready") ?? false,
            Actor = Param(parameters, "actor") ?? "opencode",
        });
    }

    private FleetTask Refine(JsonElement parameters)
    {
        var changes = new UpdateTaskRequest
        {
            Title = Param(parameters, "title"),
            Acceptance = Param(parameters, "acceptance"),
            Touches = ParamStrings(parameters, "touches") is { } touches
                ? FleetValues.NormalizeTouches(touches)
                : null,
            Tags = ParamTags(parameters),
            Size = Param(parameters, "size") is { } size ? FleetValues.ParseSize(size) : null,
            Risk = Param(parameters, "risk") is { } risk ? FleetValues.ParseRisk(risk) : null,
            Priority = ParamInt(parameters, "priority"),
            Iteration = ParamInt(parameters, "iteration"),
            ReviewCount = ParamInt(parameters, "review_count"),
            VerifyRequired = ParamBool(parameters, "verify_required"),
            Body = Param(parameters, "body"),
            Actor = Param(parameters, "actor") ?? "opencode",
        };
        return Board().Refine(
            Required(parameters, "id"),
            ParamBool(parameters, "ready") ?? true,
            Param(parameters, "actor") ?? "opencode",
            changes);
    }

    private FleetTask Dependency(JsonElement parameters) =>
        Board().AddDependency(
            Required(parameters, "id"),
            Required(parameters, "depends_on"));

    private object ClaimNext(JsonElement parameters)
    {
        ports.Loop.RecordClaimAttempt();
        FleetTask? task = Board().ClaimNext(
            Param(parameters, "owner") ?? "fleet-worker",
            Param(parameters, "session"),
            ParamInt(parameters, "lease_minutes"));
        return new
        {
            task,
            reason = task is null ? "no eligible ready task" : null,
        };
    }

    private FleetTask Claim(JsonElement parameters)
    {
        // Recorded before the claim runs so an attempt that throws still counts.
        ports.Loop.RecordClaimAttempt();
        return Board().ClaimTask(
            Required(parameters, "id"),
            Param(parameters, "owner") ?? "fleet-worker",
            Param(parameters, "session"),
            ParamInt(parameters, "lease_minutes"));
    }

    private FleetTask Attach(JsonElement parameters) =>
        Board().AttachSession(
            Required(parameters, "id"),
            Required(parameters, "session"));

    private object AttachFile(JsonElement parameters)
    {
        if (ParseReceiptRequest(parameters) is { } receipt)
        {
            return AttachReceipt(receipt.Task, receipt.Receipt);
        }

        var taskId = Required(parameters, "id");
        var path = Param(parameters, "path");
        var encoded = Param(parameters, "content");
        if ((path is null) == (encoded is null))
        {
            throw new FleetException("provide exactly one of content, path, or receipt_id", "invalid_params");
        }

        var fileName = Param(parameters, "file_name") ?? Param(parameters, "label");
        byte[] content;
        if (path is not null)
        {
            AttachmentSource source = _attachmentSources.Read(Board().WorktreePath(taskId), path);
            content = source.Content;
            fileName ??= source.FileName;
        }
        else
        {
            try
            {
                content = Convert.FromBase64String(encoded!);
            }
            catch (FormatException)
            {
                throw new FleetException("content must be base64", "invalid_params");
            }
        }

        return Board().AddAttachment(new AddAttachmentRequest
        {
            TaskId = taskId,
            FileName = fileName ?? throw new FleetException("missing file_name", "invalid_params"),
            MediaType = Required(parameters, "media_type"),
            Content = content,
            Actor = "opencode",
        });
    }

    private IReadOnlyList<FleetAttachment> AttachReceipt(string taskId, string receiptId)
    {
        IEngineBoard board = _receiptBoards.Open(_root)
            ?? throw new FleetException($"fleet is not initialized at {_root}", "not_initialized");
        return AttachReceipt(board, taskId, receiptId);
    }

    private sealed record ReceiptAttachmentRequest(string Task, string Receipt);

    private static ReceiptAttachmentRequest? ParseReceiptRequest(JsonElement parameters)
    {
        var receiptId = ReceiptId(parameters);
        if (receiptId is null)
        {
            return null;
        }

        var taskId = VmReceiptIngressSource.ValidateTaskId(
            parameters.GetProperty("id").GetString());
        DirectoryVmReceiptReader.ValidateIdentifier(receiptId);
        return new ReceiptAttachmentRequest(taskId, receiptId);
    }

    internal static IReadOnlyList<FleetAttachment> AttachReceipt(
        IEngineBoard board,
        string taskId,
        string receiptId,
        string actor = "opencode")
    {
        if (board is not IEngineReceiptIngress ingress)
        {
            throw new FleetException("receipt ingress is not configured", "vm_receipt_pin");
        }

        return ingress.AttachReceipt(taskId, receiptId, actor);
    }

    // Receipt-property presence allows exactly id and receipt_id. This inspects the raw
    // JSON properties so duplicates collapsed by MergeToolInput and extra fields are
    // rejected before any receipt file or board write.
    private static string? ReceiptId(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string[] names = [.. parameters.EnumerateObject().Select(property => property.Name)];
        if (!names.Contains("receipt_id", StringComparer.Ordinal))
        {
            return null;
        }

        ValidateReceiptNames(names);
        JsonElement id = parameters.GetProperty("id");
        JsonElement receipt = parameters.GetProperty("receipt_id");
        if (!IsNonEmptyString(id) || !IsNonEmptyString(receipt))
        {
            throw InvalidReceiptParameters("id and receipt_id must be non-empty strings");
        }

        return receipt.GetString();
    }

    private static void ValidateReceiptNames(string[] names)
    {
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
        {
            throw InvalidReceiptParameters("duplicate receipt attachment field");
        }

        if (names.Length != 2 || !names.Contains("id", StringComparer.Ordinal))
        {
            throw InvalidReceiptParameters("receipt attachment accepts exactly id and receipt_id");
        }
    }

    private static bool IsNonEmptyString(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString());

    private static FleetException InvalidReceiptParameters(string message) =>
        new(message, "invalid_params");

    private IReadOnlyList<FleetAttachment> Attachments(JsonElement parameters) =>
        Board().ListAttachments(Required(parameters, "id"));

    private AttachmentContent OpenAttachment(JsonElement parameters)
    {
        var taskId = Required(parameters, "id");
        var attachmentId = Required(parameters, "attachment_id");
        FleetAttachment attachment = Board().GetAttachment(taskId, attachmentId);
        var content = Board().OpenAttachment(taskId, attachmentId);
        return new AttachmentContent(attachment, Convert.ToBase64String(content));
    }

    private AttachmentRemoval RemoveAttachment(JsonElement parameters)
    {
        var taskId = Required(parameters, "id");
        var attachmentId = Required(parameters, "attachment_id");
        Board().RemoveAttachment(taskId, attachmentId, "opencode");
        return new AttachmentRemoval(true, taskId, attachmentId);
    }

    private FleetTask Heartbeat(JsonElement parameters) =>
        Board().Heartbeat(
            Required(parameters, "id"),
            ParamInt(parameters, "minutes"));

    private FleetTask RecordTdd(JsonElement parameters, TddKind kind) =>
        Board().RecordTdd(
            Required(parameters, "id"),
            new TddRecordRequest
            {
                Kind = kind,
                Command = Param(parameters, "command") ?? string.Empty,
                Tests = ParamStrings(parameters, "tests") ?? [],
                Reason = Param(parameters, "reason") ?? string.Empty,
                Actor = Param(parameters, "actor") ?? "worker",
            });

    private FleetTask Checkpoint(JsonElement parameters)
    {
        var id = Required(parameters, "id");
        var note = Required(parameters, "note");
        RejectInvalidArchitectDecision(note);
        return Board().Checkpoint(
            id,
            note,
            Param(parameters, "next") ?? string.Empty,
            Param(parameters, "actor") ?? "worker",
            ParamBool(parameters, "extend_lease") ?? true);
    }

    private static void RejectInvalidArchitectDecision(string note)
    {
        if (!ArchitectReplyValidator.IsDecision(note))
        {
            return;
        }

        IReadOnlyList<string> errors = ArchitectReplyValidator.Validate(note);
        if (errors.Count > 0)
        {
            throw new FleetException(
                "architect decision rejected: " + string.Join("; ", errors));
        }
    }

    private FleetTask Handoff(JsonElement parameters) =>
        Board().Handoff(
            Required(parameters, "id"),
            Required(parameters, "note"),
            Required(parameters, "next"));

    private FleetTask Submit(JsonElement parameters) =>
        Board().Submit(
            Required(parameters, "id"),
            Param(parameters, "summary") ?? string.Empty,
            Param(parameters, "head"),
            Param(parameters, "evidence") ?? string.Empty,
            ParamStrings(parameters, "tests") ?? []);

    private FleetTask Review(JsonElement parameters) =>
        Board().RecordReview(
            Required(parameters, "id"),
            Required(parameters, "family"),
            FleetValues.ParseVerdict(Required(parameters, "verdict")),
            Param(parameters, "model"),
            Param(parameters, "summary") ?? string.Empty,
            Param(parameters, "findings") ?? string.Empty,
            Param(parameters, "session"));

    private FleetTask Verify(JsonElement parameters) =>
        Board().RecordVerification(
            Required(parameters, "id"),
            FleetValues.ParseVerification(Required(parameters, "status")),
            Param(parameters, "evidence") ?? string.Empty,
            Param(parameters, "session"));

    private FleetTask Finish(JsonElement parameters) =>
        Board().Finish(
            Required(parameters, "id"),
            Param(parameters, "summary") ?? string.Empty,
            Param(parameters, "degraded_review"),
            ParamBool(parameters, "force") ?? false);

    private DeliveryRecord Deliver(JsonElement parameters) =>
        Board().Deliver(
            Required(parameters, "id"),
            Param(parameters, "actor") ?? "opencode",
            Param(parameters, "delivery_body"),
            Param(parameters, "base_branch"));

    private DeliveryRecord Delivery(JsonElement parameters) =>
        Board().RefreshDelivery(
            Required(parameters, "id"),
            Param(parameters, "actor") ?? "opencode");

    private DeliveryStatusReadModel DeliveryStatus(JsonElement parameters) =>
        Board().DeliveryStatus(Required(parameters, "id"));

    private DeliveryListReadModel DeliveryList() => Board().DeliveryList();

    private DeliveryRecord DeliveryReview(JsonElement parameters) =>
        Board().RecordDeliveryReview(
            Required(parameters, "id"),
            FleetValues.ParseVerdict(Required(parameters, "verdict")),
            Required(parameters, "reviewer"),
            Param(parameters, "summary") ?? string.Empty,
            Param(parameters, "actor") ?? "opencode");

    private FleetTask MergeDelivery(JsonElement parameters) =>
        Board().MergeDelivery(
            Required(parameters, "id"),
            Param(parameters, "actor") ?? "opencode");

    private IntegrationResult Integrate(JsonElement parameters) =>
        Board().Integrate(
            ParamStrings(parameters, "tasks"),
            ParamBool(parameters, "auto") ?? false,
            Param(parameters, "test"),
            ParamBool(parameters, "promote"),
            ParamBool(parameters, "create_conflict_tasks") ?? true,
            Param(parameters, "actor") ?? "opencode");

    private GcResult GarbageCollect(JsonElement parameters) =>
        Board().GarbageCollect(
            ParamBool(parameters, "force") ?? false,
            ParamBool(parameters, "dry_run") ?? false,
            Param(parameters, "actor") ?? "opencode");

    private FleetTask Block(JsonElement parameters) =>
        Board().BlockTask(
            Required(parameters, "id"),
            Required(parameters, "reason"),
            Param(parameters, "actor") ?? "opencode");

    private FleetTask Cancel(JsonElement parameters) =>
        Board().CancelTask(
            Required(parameters, "id"),
            Required(parameters, "reason"),
            Param(parameters, "actor") ?? "opencode");

    private FleetTask Unblock(JsonElement parameters) =>
        Board().Unblock(Required(parameters, "id"), Param(parameters, "actor") ?? "opencode");

    private FleetTask Retry(JsonElement parameters) =>
        Board().Retry(Required(parameters, "id"), Param(parameters, "actor") ?? "opencode");

    private FleetTask QuotaWait(JsonElement parameters) =>
        Board().WaitForQuota(
            Required(parameters, "id"),
            Required(parameters, "role"),
            Required(parameters, "stage"),
            Param(parameters, "reason") ?? string.Empty,
            Param(parameters, "actor") ?? "opencode");

    private IReadOnlyList<RecoveredTask> Recover(JsonElement parameters)
    {
        var actor = Param(parameters, "actor") ?? "opencode";
        IReadOnlyList<RecoveredTask> recovered = Board().Recover(actor);
        recovered = [.. recovered, .. RequeueFencedOwners()];
        if (Has(parameters, "owner_liveness"))
        {
            var liveness = SessionLivenessMap.Parse(parameters.GetProperty("owner_liveness"));
            recovered = [.. recovered, .. Board().RecoverDeadOwners(liveness, actor)];
        }

        ResumeQuotaWaits(actor);
        return recovered;
    }

    // A later tick probes quota once, then checks for a candidate model per
    // waiting role, so a role that is still out of quota keeps its tasks waiting
    // while another role's tasks resume. The marker clears only for roles with a
    // candidate; the task
    // keeps its lane, so the normal dispatch resumes the same stage. A failed
    // probe leaves the wait in place and never blocks the task.
    private void ResumeQuotaWaits(string actor)
    {
        IReadOnlyList<QuotaWaitingTask> waiting = Board().QuotaWaiting();
        if (waiting.Count == 0)
        {
            return;
        }

        QuotaPlan plan;
        try
        {
            plan = ports.Quota.Probe(_root, false, null);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return;
        }

        foreach (IGrouping<string, QuotaWaitingTask> group in waiting.GroupBy(static task => task.Role, StringComparer.Ordinal))
        {
            if (ports.Quota.PickReviewers(plan, 1).Count == 0)
            {
                continue;
            }

            foreach (QuotaWaitingTask? task in group)
            {
                Board().ResumeFromQuota(task.Id, actor);
            }
        }
    }

    private object Assume(JsonElement parameters)
    {
        if (ParamBool(parameters, "list") ?? false)
        {
            return Board().ListAssumptions();
        }

        return Board().AddAssumption(
            Required(parameters, "text"),
            Param(parameters, "why") ?? string.Empty,
            Param(parameters, "task_id"),
            ParamBool(parameters, "reversible") ?? true,
            Param(parameters, "actor") ?? "opencode");
    }

    private object Rules(JsonElement parameters)
    {
        IReadOnlyList<ProjectRule> list = ports.Rules.List(
            ParamBool(parameters, "include_inactive") ?? false,
            ParamStrings(parameters, "touches"));
        return new
        {
            count = list.Count,
            rules = list,
            markdown = ports.Rules.RenderMarkdown(list),
        };
    }

    private ProjectRule RuleShow(JsonElement parameters) =>
        ports.Rules.Get(Required(parameters, "id"));

    private ProjectRule RuleAdd(JsonElement parameters) =>
        ports.Rules.Add(
            Required(parameters, "title"),
            Required(parameters, "text"),
            Param(parameters, "kind") ?? "requirement",
            Param(parameters, "severity") ?? "must",
            Param(parameters, "enforcement") ?? "review",
            Param(parameters, "check"),
            ParamStrings(parameters, "scope") ?? [],
            Param(parameters, "source") ?? "user",
            Param(parameters, "source_task"),
            Param(parameters, "prevention_task"));

    private ProjectRule RuleUpdate(JsonElement parameters)
    {
        var update = new RuleUpdate
        {
            Title = OptionalParam(parameters, "title"),
            Text = OptionalParam(parameters, "text"),
            Kind = OptionalParam(parameters, "kind"),
            Severity = OptionalParam(parameters, "severity"),
            Enforcement = OptionalParam(parameters, "enforcement"),
            Check = OptionalParamOrEmpty(parameters, "check"),
            Scope = OptionalStringsOrEmpty(parameters, "scope"),
            PreventionTask = OptionalParamOrEmpty(parameters, "prevention_task"),
            Active = ParamBool(parameters, "active"),
        };
        return ports.Rules.Update(Required(parameters, "id"), update);
    }

    private ProjectRule RuleArchive(JsonElement parameters) =>
        ports.Rules.Archive(Required(parameters, "id"));

    private object Postmortems(JsonElement parameters)
    {
        IReadOnlyList<Postmortem> items = ports.Postmortems.List(ParamBool(parameters, "include_closed") ?? true);
        return new
        {
            count = items.Count,
            postmortems = items,
            markdown = ports.Postmortems.RenderMarkdown(items),
        };
    }

    private Postmortem PostmortemShow(JsonElement parameters) =>
        ports.Postmortems.Get(Required(parameters, "id"));

    private Postmortem PostmortemAdd(JsonElement parameters) =>
        ports.Postmortems.Add(new PostmortemInput
        {
            Title = Required(parameters, "title"),
            Summary = Param(parameters, "summary") ?? string.Empty,
            Impact = Param(parameters, "impact") ?? string.Empty,
            RootCause = Required(parameters, "root_cause"),
            Detection = Param(parameters, "detection") ?? string.Empty,
            Resolution = Required(parameters, "resolution"),
            Prevention = Param(parameters, "prevention") ?? string.Empty,
            Severity = Param(parameters, "severity") ?? "major",
            Status = Param(parameters, "status") ?? "open",
            SourceTask = Param(parameters, "source_task"),
            RuleIds = ParamStrings(parameters, "rule_ids") ?? [],
            GateTaskIds = ParamStrings(parameters, "gate_task_ids") ?? [],
        });

    private Postmortem PostmortemEdit(JsonElement parameters)
    {
        var update = new PostmortemUpdate
        {
            Title = OptionalParam(parameters, "title"),
            Summary = OptionalParam(parameters, "summary"),
            Impact = OptionalParam(parameters, "impact"),
            RootCause = OptionalParam(parameters, "root_cause"),
            Detection = OptionalParam(parameters, "detection"),
            Resolution = OptionalParam(parameters, "resolution"),
            Prevention = OptionalParam(parameters, "prevention"),
            Severity = OptionalParam(parameters, "severity"),
            Status = OptionalParam(parameters, "status"),
            SourceTask = OptionalParam(parameters, "source_task"),
            RuleIds = OptionalStrings(parameters, "rule_ids"),
            GateTaskIds = OptionalStrings(parameters, "gate_task_ids"),
        };
        return ports.Postmortems.Update(Required(parameters, "id"), update);
    }

    private Postmortem PostmortemClose(JsonElement parameters) =>
        ports.Postmortems.Update(Required(parameters, "id"), new PostmortemUpdate { Status = "closed" });

    private object Glossary(JsonElement parameters)
    {
        IReadOnlyList<GlossaryTerm> list = ports.Glossary.List(
            ParamBool(parameters, "include_archived") ?? false,
            ParamStrings(parameters, "touches"));
        return new { count = list.Count, terms = list };
    }

    private string GlossaryBrief(JsonElement parameters) =>
        ports.Glossary.Brief(ParamStrings(parameters, "touches"));

    private GlossaryTerm GlossaryShow(JsonElement parameters) =>
        ports.Glossary.Get(Required(parameters, "term"));

    private GlossaryTerm TermAdd(JsonElement parameters) =>
        ports.Glossary.Add(
            Required(parameters, "term"),
            Required(parameters, "definition"),
            ParamStrings(parameters, "aliases") ?? [],
            ParamStrings(parameters, "scope") ?? []);

    private GlossaryTerm TermUpdate(JsonElement parameters) =>
        ports.Glossary.Update(
            Required(parameters, "term"),
            new GlossaryUpdate
            {
                Definition = Has(parameters, "definition") ? Param(parameters, "definition") : null,
                Aliases = Has(parameters, "aliases") ? ParamStrings(parameters, "aliases") ?? [] : null,
                Scope = Has(parameters, "scope") ? ParamStrings(parameters, "scope") ?? [] : null,
                Active = ParamBool(parameters, "active"),
            });

    private GlossaryTerm TermArchive(JsonElement parameters) =>
        ports.Glossary.Archive(Required(parameters, "term"));

    private object RuleReview()
    {
        RuleReviewStatus status = ports.RuleReviews.Status();
        if (!status.Due)
        {
            return new { due = false, status, task_id = (string?)null, created = false };
        }

        if (status.TaskId is { Length: > 0 } existingId)
        {
            try
            {
                FleetTask existing = Board().GetTask(existingId, includeReviews: false, includeAttachments: false);
                if (existing.Status is not (TaskStatus.Done or TaskStatus.Cancelled))
                {
                    return new { due = true, status, task_id = existingId, created = false };
                }
            }
            catch (FleetException)
            {
                // The linked review task is gone; create a fresh one.
            }
        }

        FleetTask task = Board().AddTask(new AddTaskRequest
        {
            Title = "Review project rules and post-mortems",
            Body = "Review every active project rule and open post-mortem. Merge duplicates, archive rules that no longer apply, resolve contradictions, tighten scopes, and update or add enforcement checks. Convert unresolved prevention into linked board tasks. Do not change product code in this task. Call fleet_rules_review_complete when the review is finished.",
            Acceptance = "Every rule and open post-mortem was reviewed; duplicates merged, stale rules archived, contradictions resolved, and remaining prevention work linked to board tasks; fleet_rules_review_complete was called.",
            Touches = [],
            Size = TaskSize.Xs,
            Risk = TaskRisk.Standard,
            Priority = 30,
            Ready = true,
            Actor = "fleet",
        });
        ports.RuleReviews.SetTask(task.Id);
        return new { due = true, status = ports.RuleReviews.Status(), task_id = task.Id, created = true };
    }

    private RuleReviewStatus RuleReviewStatus() =>
        ports.RuleReviews.Status();

    private RuleReviewStatus RuleReviewComplete(JsonElement parameters) =>
        ports.RuleReviews.MarkReviewed(ParamInt(parameters, "interval_days"));

    private object BoardReview()
    {
        BoardReviewStatus status = ReviewStatus();
        if (!status.Due)
        {
            return new { due = false, status, task_id = (string?)null, created = false };
        }

        if (status.TaskId is { Length: > 0 } existingId)
        {
            try
            {
                FleetTask existing = Board().GetTask(existingId, includeReviews: false, includeAttachments: false);
                if (existing.Status is not (TaskStatus.Done or TaskStatus.Cancelled))
                {
                    return new { due = true, status, task_id = existingId, created = false };
                }
            }
            catch (FleetException)
            {
                // The linked review task is gone; create a fresh one.
            }
        }

        FleetTask task = Board().AddTask(new AddTaskRequest
        {
            Title = "Review and prune the fleet board",
            Body = "Run the normal hygiene first: fleet_recover, fleet_integrate with auto, and fleet_gc. Then review every active task: make ready work actually claimable (acceptance, size, risk, touches, dependencies, priority), split oversized work, cancel obsolete tasks with a precise reason, refresh stale blocked reasons, and archive integrated done or cancelled tasks that no longer need board space. Use fleet_archive and fleet_restore. Do not change product code in this task. Call fleet_board_review_complete when the review is finished.",
            Acceptance = "Expired leases recovered, integrated work merged and collected, every active task is in the correct column with valid metadata, obsolete tasks are cancelled, integrated done and cancelled tasks are archived when appropriate, and fleet_board_review_complete was called.",
            Touches = [],
            Size = TaskSize.Xs,
            Risk = TaskRisk.Standard,
            Priority = 40,
            Ready = true,
            Actor = "fleet",
        });
        ports.BoardReviews.SetTask(task.Id, hasTasks: true);
        return new { due = true, status = ReviewStatus(), task_id = task.Id, created = true };
    }

    private BoardReviewStatus BoardReviewStatus() =>
        ReviewStatus();

    // The bound board answers whether tasks exist, so the status query never
    // opens the writable store.
    private BoardReviewStatus ReviewStatus() =>
        ports.BoardReviews.Status(
            ports.Paths.HasBoard(_root)
            && Board().ListTasks(null, false, 1, false, null).Count > 0);

    private BoardReviewStatus BoardReviewComplete(JsonElement parameters) =>
        ports.BoardReviews.MarkReviewed(ParamInt(parameters, "interval_days"));

    private FleetTask Archive(JsonElement parameters) =>
        Board().ArchiveTask(
            Required(parameters, "id"),
            Required(parameters, "reason"),
            Param(parameters, "actor") ?? "fleet");

    private FleetTask Restore(JsonElement parameters) =>
        Board().RestoreTask(
            Required(parameters, "id"),
            Param(parameters, "actor") ?? "fleet");

    private ExportFleetResult Export(JsonElement parameters)
    {
        IEngineBackupPort backup = ports.Backup
                     ?? throw new FleetException("backup export is not configured", "backup_unavailable");
        return backup.Export(
            Required(parameters, "archive"),
            ParamBool(parameters, "include_config") ?? false);
    }

    private object Import(JsonElement parameters)
    {
        if (ParamBool(parameters, "verify_only") ?? false)
        {
            IEngineBackupVerifyPort verify = ports.Backup as IEngineBackupVerifyPort
                         ?? throw new FleetException(
                             "backup verification is not configured",
                             "backup_unavailable");
            return verify.Verify(Required(parameters, "archive"));
        }

        IEngineImportPort import = ports.Import
                     ?? throw new FleetException("backup import is not configured", "backup_unavailable");
        ImportFleetResult imported = import.Import(Required(parameters, "archive"), ReplaceRequested(parameters));
        _board = null;
        OpenBoard();
        return imported;
    }

    // The plugin tool exposes only the canonical replace option; force stays
    // an accepted engine-dispatch alias for existing command-line callers.
    private static bool ReplaceRequested(JsonElement parameters) =>
        (ParamBool(parameters, "replace") ?? false) || (ParamBool(parameters, "force") ?? false);

    private static bool Has(JsonElement parameters, string name) =>
        parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty(name, out _);

    private static string? OptionalParam(JsonElement parameters, string name) =>
        Has(parameters, name) ? Param(parameters, name) : null;

    private static string? OptionalParamOrEmpty(JsonElement parameters, string name) =>
        Has(parameters, name) ? Param(parameters, name) ?? string.Empty : null;

    private static IReadOnlyList<string>? OptionalStrings(JsonElement parameters, string name) =>
        Has(parameters, name) ? ParamStrings(parameters, name) : null;

    private static IReadOnlyList<string>? OptionalStringsOrEmpty(JsonElement parameters, string name) =>
        Has(parameters, name) ? ParamStrings(parameters, name) ?? [] : null;

    private QuotaPlan Quota(JsonElement parameters)
    {
        QuotaPlan plan = ports.Quota.Probe(
            _root,
            ParamBool(parameters, "refresh") ?? false,
            ParamInt(parameters, "max_age"));
        plan = WithOverrideConflicts(plan);
        plan = WithRoleSelections(plan);
        if (ParamInt(parameters, "for_review") is not { } count)
        {
            return plan;
        }

        IReadOnlyList<ReviewerChoice> picked = ports.Quota.PickReviewers(plan, count);
        var taskId = Param(parameters, "task");
        return plan with
        {
            Selected = taskId is null ? picked : ApplyEffort(parameters, taskId, picked),
        };
    }

    // An unreadable config leaves the plan without selections; the probe and
    // override report already surface it.
    private QuotaPlan WithRoleSelections(QuotaPlan plan)
    {
        try
        {
            return plan with { RoleSelections = ports.Quota.SelectRoles(_root, plan, ports.Configs.Load(_root)) };
        }
        catch (FleetException)
        {
            return plan;
        }
    }

    // Effort selection is a pure query over task signals and config; only the
    // variant suffix of each selected model changes, never its family.
    private List<ReviewerChoice> ApplyEffort(
        JsonElement parameters,
        string taskId,
        IReadOnlyList<ReviewerChoice> picked)
    {
        FleetConfig config = ports.Configs.Load(_root);
        var signals = EffortSignals.FromTask(
            Board().GetTask(taskId, false, includeAttachments: false),
            ParamInt(parameters, "diff_lines") ?? 0);
        var architect = string.Equals(Param(parameters, "role"), "architect", StringComparison.Ordinal);
        IEffortVariantSupport support = ports.EffortSupport ?? new AnyEffortVariantSupport();
        var result = new List<ReviewerChoice>();
        foreach (ReviewerChoice choice in picked)
        {
            var role = architect ? EffortRoles.Architect : EffortRoles.ForReviewFamily(choice.Family);
            EffortDecision decision = EffortPolicy.Decide(role, signals, config.EffortLevels, config.EffortPins);
            string model;
            EffortDecision applied;
            (model, applied) = EffortPolicy.ApplyVariant(choice.Model, decision, config.EffortLevels, support);
            ports.EffortLog?.Record(_root, taskId, applied);
            result.Add(choice with { Model = model, Effort = applied });
        }

        return result;
    }

    private QuotaPlan WithOverrideConflicts(QuotaPlan plan)
    {
        OverrideReport? report = OverrideReportOrNull(out _);
        if (report?.Clean != false)
        {
            return plan;
        }

        var errors = report.Conflicts.Select(DescribeConflict).ToList();
        return plan with
        {
            ConfigErrors = plan.ConfigErrors.Concat(errors).ToList(),
            Degraded = true,
        };
    }

    private static string DescribeConflict(ModelOverrideConflict conflict) =>
        conflict.Error is null
            ? $"{conflict.SourcePath} pins {conflict.Role} to {conflict.Model}; fleet config wins"
            : $"{conflict.SourcePath} is unreadable: {conflict.Error}";

    /// <summary>Null when no override reader is wired or the fleet config cannot be trusted.</summary>
    private OverrideReport? OverrideReportOrNull(out string? configError)
    {
        configError = null;
        if (ports.Overrides is null)
        {
            return null;
        }

        try
        {
            return OpenCodeOverrideDetector.Detect(ports.Configs.Load(_root).AgentModels, ports.Overrides.Read(_root));
        }
        catch (FleetException exception)
        {
            configError = exception.Message;
            return null;
        }
    }

    // An unreadable config is already reported by the model-override check, so the
    // stall check is omitted rather than failing the whole diagnosis.
    private int? StallThresholdOrNull()
    {
        try
        {
            return ports.Configs.Load(_root).LoopStallMinutes;
        }
        catch (FleetException)
        {
            return null;
        }
    }

    private static string DescribeStall(LoopStallSnapshot stall) => stall.State switch
    {
        LoopStallStates.Disabled => "loop stall watchdog is disabled (loop_stall_minutes is 0)",
        LoopStallStates.Stalled =>
            $"loop session {stall.Session} silent for {(int)stall.ElapsedSeconds}s with work waiting " +
            $"(threshold {stall.ThresholdMinutes} min); last restart outcome: {stall.LastOutcome ?? "none"}",
        _ => $"loop stall watchdog {stall.State} (threshold {stall.ThresholdMinutes} min)",
    };

    private DoctorResult Doctor()
    {
        var checks = new List<DoctorCheck>
        {
            new()
            {
                Check = "git",
                Ok = ports.Git.IsInsideWorkTree(_root),
                Detail = _root,
            },
            new()
            {
                Check = "board",
                Ok = ports.Paths.HasBoard(_root),
                Path = ports.Paths.BoardPath(_root),
            },
            new()
            {
                Check = "engine",
                Ok = true,
                Detail = "in-process C# engine",
            },
        };
        AddCapacityCheck(checks);
        OverrideReport? overrides = OverrideReportOrNull(out var configError);
        AddAgentOverrideCheck(checks, overrides, configError);
        AddLoggingCheck(checks);
        AddServicesCheck(checks);
        AddStallCheck(checks);
        AddDependenciesCheck(checks);
        return new DoctorResult
        {
            Ok = checks.TrueForAll(static check => check.Ok),
            Checks = checks,
            Roles = overrides?.Roles ?? [],
            Conflicts = overrides?.Conflicts ?? [],
        };
    }

    private void AddCapacityCheck(List<DoctorCheck> checks)
    {
        if (!ports.Paths.HasBoard(_root))
        {
            return;
        }

        FleetConfig config = ports.Configs.Load(_root);
        CapacityPlan capacity = ports.Capacity.Plan(_root, config);
        checks.Add(new DoctorCheck
        {
            Check = "capacity",
            Ok = !capacity.HardBlock,
            Detail = capacity.Reason,
        });
    }

    private void AddAgentOverrideCheck(List<DoctorCheck> checks, OverrideReport? overrides, string? configError)
    {
        if (ports.Overrides is null)
        {
            return;
        }

        string detail;
        if (configError is not null)
        {
            detail = $"invalid fleet config: {configError}";
        }
        else if (overrides!.Clean)
        {
            detail = "fleet config agent_models are the effective models";
        }
        else
        {
            detail = string.Join("; ", overrides.Conflicts.Select(DescribeConflict));
        }

        checks.Add(new DoctorCheck
        {
            Check = "agent_model_overrides",
            Ok = overrides is { Clean: true },
            Detail = detail,
        });
    }

    private void AddLoggingCheck(List<DoctorCheck> checks)
    {
        if (ports.LoggingHealth is not { } loggingHealth)
        {
            return;
        }

        LogWriteProbeResult probe = loggingHealth.Probe();
        checks.Add(new DoctorCheck
        {
            Check = "logging",
            Ok = probe.Ok,
            Detail = probe.Ok ? probe.Detail : $"logging not writing: {probe.Detail}",
        });
    }

    private void AddServicesCheck(List<DoctorCheck> checks)
    {
        List<string> services = OpenCodeServices();
        checks.Add(new DoctorCheck
        {
            Check = "opencode_services",
            Ok = services.Count <= 1,
            Detail = services.Count == 0
                ? "no opencode serve --service process detected"
                : $"{services.Count} service process(es): {string.Join(" | ", services)}",
        });
    }

    private void AddStallCheck(List<DoctorCheck> checks)
    {
        if (StallThresholdOrNull() is not { } threshold)
        {
            return;
        }

        LoopStallSnapshot stall = _stall.Snapshot(threshold);
        checks.Add(new DoctorCheck
        {
            Check = "loop_stall",
            Ok = !stall.Stalled,
            Detail = DescribeStall(stall),
        });
    }

    private void AddDependenciesCheck(List<DoctorCheck> checks)
    {
        if (ports.Dependencies is null)
        {
            return;
        }

        var path = ports.Paths.BoardPath(_root);
        IReadOnlyList<DependencyEdge>? edges;
        try
        {
            edges = ports.Dependencies.Read(_root);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            checks.Add(new DoctorCheck
            {
                Check = "dependencies",
                Ok = false,
                Path = path,
                Detail = $"board dependencies are unreadable: {exception.Message}",
            });
            return;
        }

        if (edges is null)
        {
            return;
        }

        IReadOnlyList<string>? cycle = DependencyGraph.FindCycle(edges);
        checks.Add(new DoctorCheck
        {
            Check = "dependencies",
            Ok = cycle is null,
            Path = path,
            Detail = cycle is null ? "no dependency cycles" : DependencyGraph.Diagnostic(cycle),
        });
    }

    private List<string> OpenCodeServices()
    {
        if (ports.Environment.IsWindows)
        {
            return [];
        }

        try
        {
            ProcessResult result = ports.Processes.Run(
                "/bin/ps",
                ["-axo", "pid=,command="],
                ports.Environment.CurrentDirectory,
                3_000);
            if (result.ExitCode != 0)
            {
                return [];
            }

            return result.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.Trim())
                .Where(static line =>
                    line.Contains("opencode", StringComparison.OrdinalIgnoreCase) &&
                    line.Contains("serve --service", StringComparison.Ordinal))
                .Select(static line => line.Length <= 300 ? line : $"{line[..300]}…")
                .ToList();
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// Validates request input, then binds the board. Input is checked first so
    /// a malformed request never opens (and so never upgrades) the board. The
    /// bind is the writable lifecycle step that applies the additive schema
    /// upgrade; query handlers then read an already-upgraded board and run no
    /// DDL. Only board queries bind here; commands open lazily, and init and
    /// import own the board file, so read-only archive verification and
    /// diagnostics never open the target.
    /// </summary>
    private void PrepareRequest(BoardLifecycle lifecycle, string method, JsonElement parameters)
    {
        // A receipt request opens its own read-only board through the receipt port,
        // after the shape and identifiers have been validated, so a malformed or
        // legacy-board request never opens a schema-upgrading board.
        if (method == "attach_file" && ParseReceiptRequest(parameters) is not null)
        {
            return;
        }

        ValidateRequestInput(method, parameters);
        if (lifecycle is BoardLifecycle.Bound
            || (lifecycle is BoardLifecycle.BoundForTask
                && Param(parameters, "task") is not null
                && ParamInt(parameters, "for_review") is not null))
        {
            OpenBoard();
        }
    }

    private static void ValidateRequestInput(string method, JsonElement parameters)
    {
        switch (method)
        {
            case "list":
                if (ParamTag(parameters) is { } tag)
                {
                    _ = FleetValues.NormalizeTag(tag);
                }

                break;
            case "add" or "refine":
                if (ParamTags(parameters) is { } tags)
                {
                    _ = FleetValues.NormalizeTags(tags);
                }

                break;
        }
    }

    /// <summary>
    /// Binds the board once, applying the schema upgrade when the store opens.
    /// An uninitialized root has no board to open; init binds it afterwards.
    /// </summary>
    internal void OpenBoard()
    {
        if (_board is null && ports.Boards.Open(_root) is { } opened)
        {
            _board = opened;
            _boardRevision = ports.Configs.Snapshot(_root).Revision;
        }
    }

    // Handlers only read the board the lifecycle already bound; none can reach
    // a writable open, so a query never runs schema changes itself.
    private IEngineBoard Board()
    {
        if (_board is null)
        {
            throw new FleetException($"fleet is not initialized at {_root}", "not_initialized");
        }

        // A valid config edit rebinds policy in place; the store is not reopened.
        ConfigSnapshot snapshot = ports.Configs.Snapshot(_root);
        if (snapshot.Revision != _boardRevision)
        {
            _board.BindConfig(snapshot.Config);
            _boardRevision = snapshot.Revision;
        }

        return _board;
    }

    private BoardRenderResult Board(JsonElement parameters)
    {
        var format = Param(parameters, "format") ?? "markdown";
        return new BoardRenderResult(format, Board().Render(format));
    }

    private sealed record BoardRenderResult(string Format, string Text);

    private static string Required(JsonElement parameters, string name) =>
        Param(parameters, name) ?? throw new FleetException($"missing {name}", "invalid_params");

    private static string? Param(JsonElement parameters, string name)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.ToString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => value.GetRawText(),
        };
    }

    private static int? ParamInt(JsonElement parameters, string name)
    {
        var value = Param(parameters, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new FleetException($"{name} must be an integer", "invalid_params");
    }

    private static long? ParamLong(JsonElement parameters, string name)
    {
        var value = Param(parameters, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new FleetException($"{name} must be an integer", "invalid_params");
    }

    private static bool? ParamBool(JsonElement parameters, string name)
    {
        var value = Param(parameters, name);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value switch
        {
            "1" or "true" or "yes" => true,
            "0" or "false" or "no" => false,
            _ => throw new FleetException($"{name} must be a boolean", "invalid_params"),
        };
    }

    /// <summary>
    /// Reads the optional tag filter. Absent means no filter; a present value
    /// must be a JSON string so a number, boolean, or null is never coerced.
    /// </summary>
    private static string? ParamTag(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("tag", out JsonElement value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new FleetException("tag must be a string", "invalid_params");
    }

    /// <summary>
    /// Reads the optional tags array. Absent means omitted; null, a non-array,
    /// or a non-string element is rejected so malformed input never reaches
    /// the board. Blank tags are rejected by the shared normalizer.
    /// </summary>
    private static string[]? ParamTags(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty("tags", out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array
            || value.EnumerateArray().Any(static item => item.ValueKind != JsonValueKind.String))
        {
            throw new FleetException("tags must be an array of strings", "invalid_params");
        }

        return value.EnumerateArray().Select(static item => item.GetString()!).ToArray();
    }

    private static IReadOnlyList<string>? ParamStrings(JsonElement parameters, string name)
    {
        if (parameters.ValueKind != JsonValueKind.Object
            || !parameters.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            return value.EnumerateArray()
                .Where(static item => item.ValueKind == JsonValueKind.String)
                .Select(static item => item.GetString()!)
                .Where(static item => item.Length > 0)
                .ToArray();
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return FleetValues.NormalizeTouches(value.GetString());
        }

        return null;
    }
}

internal sealed record AttachmentContent(FleetAttachment Attachment, string ContentBase64);

internal sealed record AttachmentRemoval(bool Removed, string TaskId, string AttachmentId);

internal interface IEngineConsole
{
    string? ReadLine();

    Stream OpenOutput();

    void WriteErrorLine(string text);
}

internal sealed class SystemEngineConsole : IEngineConsole
{
    public string? ReadLine() => Console.ReadLine();

    public Stream OpenOutput() => Console.OpenStandardOutput();

    public void WriteErrorLine(string text) => Console.Error.WriteLine(text);
}

internal interface IEngineEnvironment
{
    string CurrentDirectory { get; }

    int ProcessId { get; }

    bool IsWindows { get; }
}

internal sealed class SystemEngineEnvironment : IEngineEnvironment
{
    public string CurrentDirectory => Environment.CurrentDirectory;

    public int ProcessId => Environment.ProcessId;

    public bool IsWindows => OperatingSystem.IsWindows();
}

internal interface IEnginePaths
{
    string Resolve(string root);

    bool HasBoard(string root);

    bool FileExists(string path);

    string PausePath(string root);

    string BoardPath(string root);
}

internal sealed class FleetRootPaths(IFleetFileSystem files) : IEnginePaths
{
    public string Resolve(string root) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(FleetRoot.ExpandHome(root)));

    public bool HasBoard(string root) => FleetRoot.HasBoard(root, files);

    public bool FileExists(string path) => File.Exists(path);

    public string PausePath(string root) => FleetRoot.PausePath(root);

    public string BoardPath(string root) => FleetRoot.BoardPath(root);
}

internal interface IEngineGitPort
{
    string Out(string root, string[] arguments);

    PathListing ListPaths(string root, int sampleLimit);

    bool IsInsideWorkTree(string root);
}

internal sealed class FleetGitRunner(IGit git) : IEngineGitPort
{
    public string Out(string root, string[] arguments) => git.Out(root, arguments) ?? string.Empty;

    public PathListing ListPaths(string root, int sampleLimit) => git.ListPaths(root, sampleLimit);

    public bool IsInsideWorkTree(string root) => git.IsInsideWorkTree(root);
}

internal interface IEngineProcessPort
{
    ProcessResult Run(string fileName, string[] arguments, string workingDirectory, int timeoutMilliseconds);
}

internal sealed class SystemEngineProcesses(IProcessRunner processes) : IEngineProcessPort
{
    public ProcessResult Run(
        string fileName,
        string[] arguments,
        string workingDirectory,
        int timeoutMilliseconds) =>
        processes.Run(fileName, arguments, workingDirectory, timeoutMilliseconds);
}

internal interface IEngineCapacityPort
{
    CapacityPlan Plan(string root, FleetConfig config);
}

internal sealed class FleetCapacityProbe(
    IGit git,
    IFleetFileSystem files,
    IClock clock) : IEngineCapacityPort
{
    public CapacityPlan Plan(string root, FleetConfig config) =>
        FleetCapacity.Plan(config, CapacitySnapshot.Detect(root, git, files, clock), []);
}

internal interface IEngineConfigPort
{
    /// <summary>Returns the accepted config for the root (last good on a rejected edit).</summary>
    FleetConfig Load(string root);

    /// <summary>Returns the accepted config with its revision and any rejected-edit reason.</summary>
    ConfigSnapshot Snapshot(string root);

    /// <summary>Holds one snapshot for the root until disposed, so one operation sees one config.</summary>
    IDisposable Pin(string root);
}

internal interface IEngineBoardSource
{
    IEngineBoard? Open(string root);
}

internal sealed class FleetBoardSource : IEngineBoardSource
{
    private readonly IEnginePaths _paths;
    private readonly IBoardSource _boards;
    private readonly IClock _clock;
    private readonly IFleetFileSystem _files;
    private readonly IGit _git;
    private readonly IProcessRunner _processRunner;
    private readonly IVmReceiptIngressSource? _receiptIngress;

    public FleetBoardSource(
        IEnginePaths paths,
        IBoardSource boards,
        IClock clock,
        IFleetFileSystem files,
        IGit git,
        IProcessRunner? processRunner = null,
        IVmReceiptIngressSource? receiptIngress = null)
    {
        _paths = paths;
        _boards = boards;
        _clock = clock;
        _files = files;
        _git = git;
        _processRunner = processRunner ?? new SystemProcessRunner();
        _receiptIngress = receiptIngress;
    }

    public IEngineBoard? Open(string root)
    {
        if (!_paths.HasBoard(root))
        {
            return null;
        }

        FleetBoard board = _boards.Open(root);
        var deliveryQueries = new DeliveryQueryHandler(new FleetDeliveries(root, _clock, _files));
        var queries = new BoardQueryHandler(new FleetBoardReadAdapter(board));
        var aliasGate = new GlossaryAliasGate(
            new FleetBoardGlossaryAliasSource(board, new FleetGlossary(root, _clock, _files)),
            new GitGlossaryDiffSource(_git, root, board.ResolveBaseRef),
            new GlossaryAliasWarningLines(Console.Error.WriteLine));
        var mutationGate = new MutationGate(
            new FleetBoardMutationGateSource(board),
            new GitMutationDiffSource(_git, root, board.ResolveBaseRef),
            new GitMutationTestMap(_git, root),
            new GitWorktreeMutationFixture(_git, _files, root),
            new DotnetMutationTestProcess(_processRunner),
            new MutationGateReportLines(Console.Error.WriteLine),
            _clock);
        var activeEntryGate = new ActiveEntryGate(
            new FleetBoardActiveEntrySource(board, _git, _files),
            new GitActiveEntryDiffSource(_git, root, board.ResolveBaseRef),
            new FleetFileSystemActiveEntryArtifactSource(_files),
            _processRunner);
        var commands = new BoardCommandHandler(
            new ActiveEntryBoardWritePort(
                new GlossaryAliasBoardWritePort(
                    new VisualEvidenceBoardWritePort(
                        new MutationBoardWritePort(
                            new FleetBoardWriteAdapter(board),
                            mutationGate),
                        new VisualEvidenceGate(new FleetBoardVisualEvidenceSource(board))),
                    aliasGate),
                activeEntryGate));
        var taskCommands = new BoardTaskCommandHandler(new FleetBoardTaskCommandAdapter(board));
        var details = new BoardDetailQueryHandler(new FleetBoardDetailReadAdapter(board));
        return new FleetBoardAdapter(
            board,
            queries,
            commands,
            new DeliveryCommandHandler(
                new ActiveEntryDeliveryPort(
                    new GlossaryAliasDeliveryPort(
                        new VisualEvidenceDeliveryPort(
                            board,
                            new VisualEvidenceGate(new FleetBoardVisualEvidenceSource(board))),
                        aliasGate),
                    activeEntryGate)),
            deliveryQueries,
            taskCommands,
            details,
            _receiptIngress);
    }
}

internal interface IEngineReceiptIngress
{
    IReadOnlyList<FleetAttachment> AttachReceipt(string taskId, string receiptId, string actor = "fleet");
}

internal interface IEngineBoard
{
    /// <summary>The already-open board as a source, so collaborators never open the store themselves.</summary>
    IBoardSource Source { get; }

    /// <summary>Rebinds board policy to a newly accepted config without reopening the store.</summary>
    void BindConfig(FleetConfig config);

    FleetTask AddTask(AddTaskRequest request);

    FleetTask Refine(string id, bool ready, string actor, UpdateTaskRequest changes);

    FleetTask AddDependency(string id, string dependsOn);

    IReadOnlyList<FleetTask> ListTasks(
        TaskStatus? status,
        bool ready,
        int? limit,
        bool includeArchived,
        int? offset,
        string? tag = null);

    FleetTask GetTask(string id, bool includeReviews, bool includeAttachments);

    BoardStatus StatusSummary();

    IReadOnlyList<BoardTask> BoardTasks();

    FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes);

    FleetTask ClaimTask(string id, string owner, string? session, int? leaseMinutes);

    FleetTask AttachSession(string id, string session);

    FleetAttachment AddAttachment(AddAttachmentRequest request);

    /// <summary>Absolute worktree directory of a task; the only root attachment paths may resolve under.</summary>
    string WorktreePath(string id);

    IReadOnlyList<FleetAttachment> ListAttachments(string id);

    FleetAttachment GetAttachment(string id, string attachmentId);

    byte[] OpenAttachment(string id, string attachmentId);

    void RemoveAttachment(string id, string attachmentId, string actor);

    FleetTask Heartbeat(string id, int? minutes);

    FleetTask RecordTdd(string id, TddRecordRequest request);

    FleetTask WaitForQuota(string id, string role, string stage, string reason, string actor);

    FleetTask ResumeFromQuota(string id, string actor);

    FleetTask Checkpoint(string id, string note, string next, string actor, bool extendLease);

    FleetTask Handoff(string id, string note, string next);

    FleetTask Submit(string id, string summary, string? head, string evidence, IReadOnlyList<string> tests);

    FleetTask RecordReview(
        string id,
        string family,
        ReviewVerdict verdict,
        string? model,
        string summary,
        string findings,
        string? session);

    FleetTask RecordVerification(string id, VerificationStatus status, string evidence, string? session);

    FleetTask Finish(string id, string summary, string? degradedReview, bool force);

    DeliveryRecord Deliver(string id, string actor, string? body = null, string? baseBranchOverride = null);

    DeliveryRecord RefreshDelivery(string id, string actor);

    DeliveryStatusReadModel DeliveryStatus(string id);

    DeliveryListReadModel DeliveryList();

    DeliveryRecord RecordDeliveryReview(
        string id,
        ReviewVerdict verdict,
        string reviewer,
        string summary,
        string actor);

    FleetTask MergeDelivery(string id, string actor);

    IntegrationResult Integrate(
        IReadOnlyList<string>? tasks,
        bool auto,
        string? test,
        bool? promote,
        bool createConflictTasks,
        string actor);

    GcResult GarbageCollect(bool force, bool dryRun, string actor);

    FleetTask BlockTask(string id, string reason, string actor);

    FleetTask CancelTask(string id, string reason, string actor);

    FleetTask Unblock(string id, string actor);

    FleetTask Retry(string id, string actor);

    IReadOnlyList<RecoveredTask> Recover(string actor);

    IReadOnlyList<RecoveredTask> RecoverDeadOwners(ISessionLiveness liveness, string actor);

    IReadOnlyList<AssumptionRecord> ListAssumptions();

    IReadOnlyList<QuotaWaitingTask> QuotaWaiting();

    AssumptionRecord AddAssumption(string text, string why, string? taskId, bool reversible, string actor);

    FleetTask ArchiveTask(string id, string reason, string actor);

    FleetTask RestoreTask(string id, string actor);

    StatsResult Stats();

    string Render(string format);
}

/// <summary>
/// Write port for the task lifecycle, integration, attachment, and assumption
/// commands that the core board write port does not expose. Every member
/// mutates board state; the command handler depends on this port alone.
/// </summary>
internal interface IBoardTaskCommandPort
{
    FleetTask AddDependency(string id, string dependsOn);

    FleetTask AttachSession(string id, string session);

    FleetAttachment AddAttachment(AddAttachmentRequest request);

    void RemoveAttachment(string id, string attachmentId, string actor);

    FleetTask Heartbeat(string id, int? minutes);

    FleetTask RecordTdd(string id, TddRecordRequest request);

    FleetTask WaitForQuota(string id, string role, string stage, string reason, string actor);

    FleetTask ResumeFromQuota(string id, string actor);

    FleetTask Checkpoint(string id, string note, string next, string actor, bool extendLease);

    FleetTask Handoff(string id, string note, string next);

    FleetTask RecordReview(
        string id,
        string family,
        ReviewVerdict verdict,
        string? model,
        string summary,
        string findings,
        string? session);

    FleetTask RecordVerification(string id, VerificationStatus status, string evidence, string? session);

    IntegrationResult Integrate(
        IReadOnlyList<string>? tasks,
        bool auto,
        string? test,
        bool? promote,
        bool createConflictTasks,
        string actor);

    GcResult GarbageCollect(bool force, bool dryRun, string actor);

    FleetTask CancelTask(string id, string reason, string actor);

    FleetTask Unblock(string id, string actor);

    FleetTask Retry(string id, string actor);

    IReadOnlyList<RecoveredTask> Recover(string actor);

    IReadOnlyList<RecoveredTask> RecoverDeadOwners(ISessionLiveness liveness, string actor);

    AssumptionRecord AddAssumption(
        string text,
        string why,
        string? taskId,
        bool reversible,
        string actor);

    FleetTask RestoreTask(string id, string actor);
}

/// <summary>
/// Command handler for task lifecycle, integration, attachment, and assumption
/// writes. It depends only on <see cref="IBoardTaskCommandPort"/>, so callers
/// cannot use it to read or mutate a read model.
/// </summary>
internal sealed class BoardTaskCommandHandler(IBoardTaskCommandPort write)
{
    public FleetTask AddDependency(string id, string dependsOn) => write.AddDependency(id, dependsOn);

    public FleetTask AttachSession(string id, string session) => write.AttachSession(id, session);

    public FleetAttachment AddAttachment(AddAttachmentRequest request) => write.AddAttachment(request);

    public IReadOnlyList<FleetAttachment> AddReceiptAttachments(
        string taskId,
        IVmReceiptFiles files,
        string actor = "fleet") =>
        write is IReceiptAttachmentWritePort port
            ? port.AddReceiptAttachments(taskId, files, actor)
            : throw new FleetException("receipt ingress is not configured", "vm_receipt_pin");

    public void RemoveAttachment(string id, string attachmentId, string actor) =>
        write.RemoveAttachment(id, attachmentId, actor);

    public FleetTask Heartbeat(string id, int? minutes) => write.Heartbeat(id, minutes);

    public FleetTask RecordTdd(string id, TddRecordRequest request) => write.RecordTdd(id, request);

    public FleetTask WaitForQuota(string id, string role, string stage, string reason, string actor) =>
        write.WaitForQuota(id, role, stage, reason, actor);

    public FleetTask ResumeFromQuota(string id, string actor) => write.ResumeFromQuota(id, actor);

    public FleetTask Checkpoint(string id, string note, string next, string actor, bool extendLease) =>
        write.Checkpoint(id, note, next, actor, extendLease);

    public FleetTask Handoff(string id, string note, string next) => write.Handoff(id, note, next);

    public FleetTask RecordReview(
        string id,
        string family,
        ReviewVerdict verdict,
        string? model,
        string summary,
        string findings,
        string? session) =>
        write.RecordReview(id, family, verdict, model, summary, findings, session);

    public FleetTask RecordVerification(string id, VerificationStatus status, string evidence, string? session) =>
        write.RecordVerification(id, status, evidence, session);

    public IntegrationResult Integrate(
        IReadOnlyList<string>? tasks,
        bool auto,
        string? test,
        bool? promote,
        bool createConflictTasks,
        string actor) =>
        write.Integrate(tasks, auto, test, promote, createConflictTasks, actor);

    public GcResult GarbageCollect(bool force, bool dryRun, string actor) =>
        write.GarbageCollect(force, dryRun, actor);

    public FleetTask CancelTask(string id, string reason, string actor) =>
        write.CancelTask(id, reason, actor);

    public FleetTask Unblock(string id, string actor) => write.Unblock(id, actor);

    public FleetTask Retry(string id, string actor) => write.Retry(id, actor);

    public IReadOnlyList<RecoveredTask> Recover(string actor) => write.Recover(actor);

    public IReadOnlyList<RecoveredTask> RecoverDeadOwners(ISessionLiveness liveness, string actor) =>
        write.RecoverDeadOwners(liveness, actor);

    public AssumptionRecord AddAssumption(
        string text,
        string why,
        string? taskId,
        bool reversible,
        string actor) =>
        write.AddAssumption(text, why, taskId, reversible, actor);

    public FleetTask RestoreTask(string id, string actor) => write.RestoreTask(id, actor);
}

/// <summary>
/// Adapter that implements the task command port over the existing board write
/// methods. The board still owns the persistence details; this adapter exposes
/// only the write half to command handlers.
/// </summary>
internal sealed class FleetBoardTaskCommandAdapter(FleetBoard board) : IBoardTaskCommandPort, IReceiptAttachmentWritePort
{
    public FleetTask AddDependency(string id, string dependsOn) => board.AddDependency(id, dependsOn);

    public FleetTask AttachSession(string id, string session) => board.AttachSession(id, session);

    public FleetAttachment AddAttachment(AddAttachmentRequest request) => board.AddAttachment(request);

    public IReadOnlyList<FleetAttachment> AddReceiptAttachments(
        string taskId,
        IVmReceiptFiles files,
        string actor = "fleet") =>
        board.AddReceiptAttachments(taskId, files, actor);

    public void RemoveAttachment(string id, string attachmentId, string actor) =>
        board.RemoveAttachment(id, attachmentId, actor);

    public FleetTask Heartbeat(string id, int? minutes) => board.Heartbeat(id, minutes);

    public FleetTask RecordTdd(string id, TddRecordRequest request) => board.RecordTdd(id, request);

    public FleetTask WaitForQuota(string id, string role, string stage, string reason, string actor) =>
        board.WaitForQuota(id, role, stage, reason, actor);

    public FleetTask ResumeFromQuota(string id, string actor) => board.ResumeFromQuota(id, actor);

    public FleetTask Checkpoint(string id, string note, string next, string actor, bool extendLease) =>
        board.Checkpoint(id, note, next, actor, extendLease);

    public FleetTask Handoff(string id, string note, string next) => board.Handoff(id, note, next);

    public FleetTask RecordReview(
        string id,
        string family,
        ReviewVerdict verdict,
        string? model,
        string summary,
        string findings,
        string? session) =>
        board.RecordReview(id, family, verdict, model, summary, findings, session);

    public FleetTask RecordVerification(string id, VerificationStatus status, string evidence, string? session) =>
        board.RecordVerification(id, status, evidence, session);

    public IntegrationResult Integrate(
        IReadOnlyList<string>? tasks,
        bool auto,
        string? test,
        bool? promote,
        bool createConflictTasks,
        string actor) =>
        board.Integrate(tasks, auto, test, promote, createConflictTasks, actor);

    public GcResult GarbageCollect(bool force, bool dryRun, string actor) =>
        board.GarbageCollect(force, dryRun, actor);

    public FleetTask CancelTask(string id, string reason, string actor) =>
        board.CancelTask(id, reason, actor);

    public FleetTask Unblock(string id, string actor) => board.Unblock(id, actor);

    public FleetTask Retry(string id, string actor) => board.Retry(id, actor);

    public IReadOnlyList<RecoveredTask> Recover(string actor) => board.Recover(actor);

    public IReadOnlyList<RecoveredTask> RecoverDeadOwners(ISessionLiveness liveness, string actor) =>
        board.RecoverDeadOwners(liveness, actor);

    public AssumptionRecord AddAssumption(
        string text,
        string why,
        string? taskId,
        bool reversible,
        string actor) =>
        board.AddAssumption(text, why, taskId, reversible, actor);

    public FleetTask RestoreTask(string id, string actor) => board.RestoreTask(id, actor);
}

/// <summary>
/// The only port a detail query handler may depend on. Every member reads board
/// state and none of them mutate it.
/// </summary>
internal interface IBoardDetailReadPort
{
    StatsResult ReadStats();

    IReadOnlyList<AssumptionRecord> ReadAssumptions();

    IReadOnlyList<QuotaWaitingTask> ReadQuotaWaiting();

    IReadOnlyList<FleetAttachment> ReadAttachments(string id);

    FleetAttachment ReadAttachment(string id, string attachmentId);

    byte[] ReadAttachmentContent(string id, string attachmentId);
}

/// <summary>
/// Query handler for board statistics, active assumptions, and attachments. It
/// depends only on <see cref="IBoardDetailReadPort"/>, so it cannot mutate the
/// board.
/// </summary>
internal sealed class BoardDetailQueryHandler(IBoardDetailReadPort read)
{
    public StatsResult Stats() => read.ReadStats();

    public IReadOnlyList<AssumptionRecord> Assumptions() => read.ReadAssumptions();

    public IReadOnlyList<QuotaWaitingTask> QuotaWaiting() => read.ReadQuotaWaiting();

    public IReadOnlyList<FleetAttachment> Attachments(string id) => read.ReadAttachments(id);

    public FleetAttachment Attachment(string id, string attachmentId) => read.ReadAttachment(id, attachmentId);

    public byte[] AttachmentContent(string id, string attachmentId) =>
        read.ReadAttachmentContent(id, attachmentId);
}

/// <summary>
/// Adapter that implements the detail read port over the existing board read
/// methods, exposing only the read half to query handlers.
/// </summary>
internal sealed class FleetBoardDetailReadAdapter(FleetBoard board) : IBoardDetailReadPort
{
    public StatsResult ReadStats() => board.Stats();

    public IReadOnlyList<AssumptionRecord> ReadAssumptions() => board.ListAssumptions();

    public IReadOnlyList<QuotaWaitingTask> ReadQuotaWaiting() => board.QuotaWaiting();

    public IReadOnlyList<FleetAttachment> ReadAttachments(string id) => board.ListAttachments(id);

    public FleetAttachment ReadAttachment(string id, string attachmentId) => board.GetAttachment(id, attachmentId);

    public byte[] ReadAttachmentContent(string id, string attachmentId) =>
        board.OpenAttachment(id, attachmentId);
}

/// <summary>
/// Dispatch facade over the engine board. Every member maps to exactly one
/// handler: reads go through query handlers and writes go through command
/// handlers, so a read command never reaches a write store.
/// </summary>
internal sealed class FleetBoardAdapter(
    FleetBoard board,
    BoardQueryHandler queries,
    BoardCommandHandler commands,
    DeliveryCommandHandler deliveryCommands,
    DeliveryQueryHandler deliveryQueries,
    BoardTaskCommandHandler taskCommands,
    BoardDetailQueryHandler details,
    IVmReceiptIngressSource? receiptIngress = null) : IEngineBoard, IEngineReceiptIngress
{
    private readonly IVmReceiptIngressSource _receiptIngress =
        receiptIngress ?? new VmReceiptIngressSource(null, null);

    public IBoardSource Source { get; } = new BoundBoardSource(board);

    public void BindConfig(FleetConfig config) => board.BindConfig(config);

    public FleetTask AddTask(AddTaskRequest request) => commands.Add(request);

    public FleetTask Refine(string id, bool ready, string actor, UpdateTaskRequest changes) =>
        commands.Refine(id, ready, changes, actor);

    public FleetTask AddDependency(string id, string dependsOn) => taskCommands.AddDependency(id, dependsOn);

    public IReadOnlyList<FleetTask> ListTasks(
        TaskStatus? status,
        bool ready,
        int? limit,
        bool includeArchived,
        int? offset,
        string? tag = null) =>
        queries.List(status, ready, limit, includeArchived, offset, tag).Tasks;

    public FleetTask GetTask(string id, bool includeReviews, bool includeAttachments) =>
        queries.Show(id, includeReviews, includeAttachments).Task;

    public BoardStatus StatusSummary() => queries.Status().Status;

    public IReadOnlyList<BoardTask> BoardTasks() => queries.BoardCards().Tasks;

    public FleetTask? ClaimNext(string owner, string? session, int? leaseMinutes) =>
        commands.ClaimNext(owner, session, leaseMinutes);

    public FleetTask ClaimTask(string id, string owner, string? session, int? leaseMinutes) =>
        commands.Claim(id, owner, session, leaseMinutes);

    public FleetTask AttachSession(string id, string session) => taskCommands.AttachSession(id, session);

    public FleetAttachment AddAttachment(AddAttachmentRequest request) => taskCommands.AddAttachment(request);

    public IReadOnlyList<FleetAttachment> AttachReceipt(string taskId, string receiptId, string actor = "fleet")
    {
        IVmReceiptFiles files = _receiptIngress.OpenForTask(taskId, board.Root, board.WorktreePath, receiptId);
        return taskCommands.AddReceiptAttachments(taskId, files, actor);
    }

    public string WorktreePath(string id) => board.WorktreePath(id);

    public IReadOnlyList<FleetAttachment> ListAttachments(string id) => details.Attachments(id);

    public FleetAttachment GetAttachment(string id, string attachmentId) =>
        details.Attachment(id, attachmentId);

    public byte[] OpenAttachment(string id, string attachmentId) =>
        details.AttachmentContent(id, attachmentId);

    public void RemoveAttachment(string id, string attachmentId, string actor) =>
        taskCommands.RemoveAttachment(id, attachmentId, actor);

    public FleetTask Heartbeat(string id, int? minutes) => taskCommands.Heartbeat(id, minutes);

    public FleetTask RecordTdd(string id, TddRecordRequest request) => taskCommands.RecordTdd(id, request);

    public FleetTask WaitForQuota(string id, string role, string stage, string reason, string actor) =>
        taskCommands.WaitForQuota(id, role, stage, reason, actor);

    public FleetTask ResumeFromQuota(string id, string actor) => taskCommands.ResumeFromQuota(id, actor);

    public IReadOnlyList<QuotaWaitingTask> QuotaWaiting() => details.QuotaWaiting();

    public FleetTask Checkpoint(string id, string note, string next, string actor, bool extendLease) =>
        taskCommands.Checkpoint(id, note, next, actor, extendLease);

    public FleetTask Handoff(string id, string note, string next) => taskCommands.Handoff(id, note, next);

    public FleetTask Submit(string id, string summary, string? head, string evidence, IReadOnlyList<string> tests) =>
        commands.Submit(id, summary, head, evidence, tests);

    public FleetTask RecordReview(
        string id,
        string family,
        ReviewVerdict verdict,
        string? model,
        string summary,
        string findings,
        string? session) =>
        taskCommands.RecordReview(id, family, verdict, model, summary, findings, session);

    public FleetTask RecordVerification(
        string id,
        VerificationStatus status,
        string evidence,
        string? session) =>
        taskCommands.RecordVerification(id, status, evidence, session);

    public FleetTask Finish(string id, string summary, string? degradedReview, bool force) =>
        commands.Finish(id, summary, degradedReview, force);

    public DeliveryRecord Deliver(string id, string actor, string? body = null, string? baseBranchOverride = null) =>
        deliveryCommands.Deliver(id, actor, body, baseBranchOverride);

    public DeliveryRecord RefreshDelivery(string id, string actor) => deliveryCommands.RefreshDelivery(id, actor);

    public DeliveryStatusReadModel DeliveryStatus(string id) => deliveryQueries.Status(id);

    public DeliveryListReadModel DeliveryList() => deliveryQueries.List();

    public DeliveryRecord RecordDeliveryReview(
        string id,
        ReviewVerdict verdict,
        string reviewer,
        string summary,
        string actor) =>
        deliveryCommands.RecordDeliveryReview(id, verdict, reviewer, summary, actor);

    public FleetTask MergeDelivery(string id, string actor) => deliveryCommands.MergeDelivery(id, actor);

    public IntegrationResult Integrate(
        IReadOnlyList<string>? tasks,
        bool auto,
        string? test,
        bool? promote,
        bool createConflictTasks,
        string actor) =>
        taskCommands.Integrate(tasks, auto, test, promote, createConflictTasks, actor);

    public GcResult GarbageCollect(bool force, bool dryRun, string actor) =>
        taskCommands.GarbageCollect(force, dryRun, actor);

    public FleetTask BlockTask(string id, string reason, string actor) =>
        commands.Block(id, reason, actor);

    public FleetTask CancelTask(string id, string reason, string actor) =>
        taskCommands.CancelTask(id, reason, actor);

    public FleetTask Unblock(string id, string actor) => taskCommands.Unblock(id, actor);

    public FleetTask Retry(string id, string actor) => taskCommands.Retry(id, actor);

    public IReadOnlyList<RecoveredTask> Recover(string actor) => taskCommands.Recover(actor);

    public IReadOnlyList<RecoveredTask> RecoverDeadOwners(ISessionLiveness liveness, string actor) =>
        taskCommands.RecoverDeadOwners(liveness, actor);

    public IReadOnlyList<AssumptionRecord> ListAssumptions() => details.Assumptions();

    public AssumptionRecord AddAssumption(
        string text,
        string why,
        string? taskId,
        bool reversible,
        string actor) =>
        taskCommands.AddAssumption(text, why, taskId, reversible, actor);

    public FleetTask ArchiveTask(string id, string reason, string actor) =>
        commands.Archive(id, reason, actor);

    public FleetTask RestoreTask(string id, string actor) => taskCommands.RestoreTask(id, actor);

    public StatsResult Stats() => details.Stats();

    public string Render(string format) =>
        FleetBoardRenderer.Render(queries.Status(), board.Root, queries.BoardCards(), format);
}

internal interface IEngineRulesPort
{
    IReadOnlyList<ProjectRule> List(bool includeInactive, IReadOnlyList<string>? touches);

    string RenderMarkdown(IReadOnlyList<ProjectRule> rules);

    ProjectRule Get(string id);

    ProjectRule Add(
        string title,
        string text,
        string kind,
        string severity,
        string enforcement,
        string? check,
        IReadOnlyList<string> scope,
        string source,
        string? sourceTask,
        string? preventionTask);

    ProjectRule Update(string id, RuleUpdate update);

    ProjectRule Archive(string id);
}

internal sealed class FleetRulesPort(
    string root,
    IClock clock,
    IFleetFileSystem files) : IEngineRulesPort
{
    public IReadOnlyList<ProjectRule> List(bool includeInactive, IReadOnlyList<string>? touches) =>
        new FleetRules(root, clock, files).List(includeInactive, touches);

    public string RenderMarkdown(IReadOnlyList<ProjectRule> rules) =>
        new FleetRules(root, clock, files).RenderMarkdown(rules);

    public ProjectRule Get(string id) => new FleetRules(root, clock, files).Get(id);

    public ProjectRule Add(
        string title,
        string text,
        string kind,
        string severity,
        string enforcement,
        string? check,
        IReadOnlyList<string> scope,
        string source,
        string? sourceTask,
        string? preventionTask) =>
        new FleetRules(root, clock, files).Add(
            title,
            text,
            kind,
            severity,
            enforcement,
            check,
            scope,
            source,
            sourceTask,
            preventionTask);

    public ProjectRule Update(string id, RuleUpdate update) =>
        new FleetRules(root, clock, files).Update(id, update);

    public ProjectRule Archive(string id) => new FleetRules(root, clock, files).Archive(id);
}

internal interface IEngineGlossaryPort
{
    IReadOnlyList<GlossaryTerm> List(bool includeArchived, IReadOnlyList<string>? touches);

    string Brief(IReadOnlyList<string>? touches);

    GlossaryTerm Get(string term);

    GlossaryTerm Add(string term, string definition, IReadOnlyList<string> aliases, IReadOnlyList<string> scope);

    GlossaryTerm Update(string term, GlossaryUpdate update);

    GlossaryTerm Archive(string term);
}

internal sealed class FleetGlossaryPort(
    string root,
    IClock clock,
    IFleetFileSystem files) : IEngineGlossaryPort
{
    public IReadOnlyList<GlossaryTerm> List(bool includeArchived, IReadOnlyList<string>? touches) =>
        new FleetGlossary(root, clock, files).List(includeArchived, touches);

    public string Brief(IReadOnlyList<string>? touches) => new FleetGlossary(root, clock, files).Brief(touches);

    public GlossaryTerm Get(string term) => new FleetGlossary(root, clock, files).Get(term);

    public GlossaryTerm Add(string term, string definition, IReadOnlyList<string> aliases, IReadOnlyList<string> scope) =>
        new FleetGlossary(root, clock, files).Add(term, definition, aliases, scope);

    public GlossaryTerm Update(string term, GlossaryUpdate update) =>
        new FleetGlossary(root, clock, files).Update(term, update);

    public GlossaryTerm Archive(string term) => new FleetGlossary(root, clock, files).Archive(term);
}

internal interface IEnginePostmortemsPort
{
    IReadOnlyList<Postmortem> List(bool includeClosed);

    string RenderMarkdown(IReadOnlyList<Postmortem> items);

    Postmortem Get(string id);

    Postmortem Add(PostmortemInput input);

    Postmortem Update(string id, PostmortemUpdate update);
}

internal sealed class FleetPostmortemsPort(
    string root,
    IClock clock,
    IFleetFileSystem files) : IEnginePostmortemsPort
{
    public IReadOnlyList<Postmortem> List(bool includeClosed) =>
        new FleetPostmortems(root, clock, files).List(includeClosed);

    public string RenderMarkdown(IReadOnlyList<Postmortem> items) =>
        new FleetPostmortems(root, clock, files).RenderMarkdown(items);

    public Postmortem Get(string id) => new FleetPostmortems(root, clock, files).Get(id);

    public Postmortem Add(PostmortemInput input) =>
        new FleetPostmortems(root, clock, files).Add(input);

    public Postmortem Update(string id, PostmortemUpdate update) =>
        new FleetPostmortems(root, clock, files).Update(id, update);
}

internal interface IEngineRuleReviewsPort
{
    RuleReviewStatus Status();

    RuleReviewStatus SetTask(string taskId);

    RuleReviewStatus MarkReviewed(int? intervalDays);
}

internal sealed class FleetRuleReviewsPort(
    string root,
    IClock clock,
    IFleetFileSystem files) : IEngineRuleReviewsPort
{
    public RuleReviewStatus Status() => new FleetRuleReviews(root, clock, files).Status();

    public RuleReviewStatus SetTask(string taskId) =>
        new FleetRuleReviews(root, clock, files).SetTask(taskId);

    public RuleReviewStatus MarkReviewed(int? intervalDays) =>
        new FleetRuleReviews(root, clock, files).MarkReviewed(intervalDays);
}

internal interface IEngineBoardReviewsPort
{
    BoardReviewStatus Status(bool hasTasks);

    BoardReviewStatus SetTask(string taskId, bool hasTasks);

    BoardReviewStatus MarkReviewed(int? intervalDays);
}

internal sealed class FleetBoardReviewsPort : IEngineBoardReviewsPort
{
    private readonly FleetBoardReviews _reviews;
    private readonly string _root;
    private readonly IBoardTaskProbe _tasks;

    // The reviews collaborator has no board source: task presence arrives from
    // the lifecycle-bound board or from a read-only probe, so it can never
    // reopen the writable store.
    public FleetBoardReviewsPort(string root, IClock clock, IFleetFileSystem files, IBoardTaskProbe tasks)
    {
        _root = root;
        _tasks = tasks;
        _reviews = new FleetBoardReviews(root, clock, files);
    }

    public BoardReviewStatus Status(bool hasTasks) => _reviews.Status(hasTasks);

    public BoardReviewStatus SetTask(string taskId, bool hasTasks) => _reviews.SetTask(taskId, hasTasks);

    public BoardReviewStatus MarkReviewed(int? intervalDays) =>
        _reviews.MarkReviewed(intervalDays, _tasks.HasTasks(_root));
}

internal interface IEngineLoopPort
{
    bool Paused();

    LoopPauseState PauseState() => Paused()
        ? new LoopPauseState { Paused = true }
        : new LoopPauseState();

    BoardStatus Status(bool force, ILoopBoardReads board);

    LoopDecision Decide(LoopObservation observation, LoopPauseState pause, ILoopBoardReads board);

    LoopStatusInfo RecordTick(
        bool success,
        bool waitingForUser,
        bool contextError,
        string? error,
        ILoopBoardReads board);

    LoopStatusInfo StatusInfo(LoopObservation observation);

    LoopStatusInfo StatusInfo(LoopObservation observation, LoopPauseState pause) => StatusInfo(observation);

    void RecordClaimAttempt();

    LoopStatusInfo Reset();

    bool Pause();

    bool Pause(string? reason) => Pause();

    bool Resume();
}

internal sealed class FleetLoopPort(string root, IClock clock, IFleetFileSystem files) : IEngineLoopPort
{
    private FleetLoop Loop => new(root, clock, files);

    public bool Paused() => Loop.Paused();

    public LoopPauseState PauseState() => Loop.PauseState();

    public BoardStatus Status(bool force, ILoopBoardReads board) => Loop.Status(force, board);

    public LoopDecision Decide(LoopObservation observation, LoopPauseState pause, ILoopBoardReads board) =>
        Loop.Decide(observation, pause, board);

    public LoopStatusInfo RecordTick(
        bool success,
        bool waitingForUser,
        bool contextError,
        string? error,
        ILoopBoardReads board) =>
        Loop.RecordTick(success, waitingForUser, contextError, error, board);

    public LoopStatusInfo StatusInfo(LoopObservation observation) => Loop.StatusInfo(observation);

    public LoopStatusInfo StatusInfo(LoopObservation observation, LoopPauseState pause) =>
        Loop.StatusInfo(observation, pause);

    public void RecordClaimAttempt() => Loop.RecordClaimAttempt();

    public LoopStatusInfo Reset() => Loop.Reset();

    public bool Pause() => Loop.Pause();

    public bool Pause(string? reason) => Loop.Pause(reason);

    public bool Resume() => Loop.Resume();
}

/// <summary>Adapts the bound engine board to the reads a loop evaluation needs.</summary>
internal sealed class EngineLoopBoardReads(Func<IEngineBoard> board) : ILoopBoardReads
{
    public BoardStatus StatusSummary() => board().StatusSummary();

    public bool HasTasks() => board().ListTasks(null, false, 1, false, null).Count > 0;
}

internal interface IEngineTickerPort
{
    bool Claim(string owner, int pid);

    bool Release(string owner);
}

internal sealed class FleetTickerPort(
    string root,
    IClock clock,
    IFleetFileSystem files) : IEngineTickerPort
{
    public bool Claim(string owner, int pid) => new FleetTicker(root, clock, files).Claim(owner, pid);

    public bool Release(string owner) => new FleetTicker(root, clock, files).Release(owner);
}

internal interface IEngineSyncPort
{
    SyncPlan Plan(FleetSyncConfig? config, IBoardSource boards);

    SyncStatus Enable(FleetSyncConfig config, bool confirmed);

    SyncStatus Status();

    SyncRunResult Now(bool dryRun, IBoardSource boards);

    SyncStatus Disable();
}

internal sealed class FleetSyncPort : IEngineSyncPort
{
    private readonly string _root;
    private readonly IClock _clock;
    private readonly IGit _git;
    private readonly IProcessRunner _processes;
    private readonly IFleetFileSystem _files;

    // Enable, status and disable never read tasks, so they get a source that
    // throws; plan and now receive the lifecycle-bound board per call.
    private static readonly UnboundBoardSource NoBoards = new();

    public FleetSyncPort(
        string root,
        IClock clock,
        IGit git,
        IProcessRunner processes,
        IFleetFileSystem files)
    {
        _root = root;
        _clock = clock;
        _git = git;
        _processes = processes;
        _files = files;
    }

    public SyncPlan Plan(FleetSyncConfig? config, IBoardSource boards) =>
        new FleetSyncService(_root, _clock, _git, _processes, _files, null, boards).Plan(config);

    public SyncStatus Enable(FleetSyncConfig config, bool confirmed) =>
        new FleetSyncService(_root, _clock, _git, _processes, _files, null, NoBoards)
            .Enable(config, confirmed);

    public SyncStatus Status() =>
        new FleetSyncService(_root, _clock, _git, _processes, _files, null, NoBoards).Status();

    public SyncRunResult Now(bool dryRun, IBoardSource boards) =>
        new FleetSyncService(_root, _clock, _git, _processes, _files, null, boards).Now(dryRun);

    public SyncStatus Disable() =>
        new FleetSyncService(_root, _clock, _git, _processes, _files, null, NoBoards).Disable();
}

internal interface IEngineInitializerPort
{
    InitResult Initialize(string root, string? baseBranch, int? wipDoing, bool force);
}

internal sealed class FleetInitializerPort : IEngineInitializerPort
{
    private readonly IBoardStoreFactory _stores;
    private readonly IGitProbe _git;
    private readonly IFleetFileSystem _files;
    private readonly IClock _clock;

    public FleetInitializerPort(IGitProbe git, IFleetFileSystem files, IClock clock)
        : this(new SqliteBoardStoreFactory(), git, files, clock)
    {
    }

    public FleetInitializerPort(
        IBoardStoreFactory stores,
        IGitProbe git,
        IFleetFileSystem files,
        IClock clock)
    {
        _stores = stores;
        _git = git;
        _files = files;
        _clock = clock;
    }

    public InitResult Initialize(string root, string? baseBranch, int? wipDoing, bool force) =>
        FleetInitializer.Initialize(root, _clock, _git, _files, baseBranch, wipDoing, force, _stores);
}

internal interface IEngineQuotaPort
{
    QuotaPlan Probe(string root, bool refresh, int? maxAgeSeconds);

    QuotaPlan Cached(string root);

    IReadOnlyList<ReviewerChoice> PickReviewers(QuotaPlan plan, int count);

    /// <summary>Chooses the launch model per role from a plan and logs each choice; never writes the cache.</summary>
    IReadOnlyList<RoleSelection> SelectRoles(string root, QuotaPlan plan, FleetConfig config);
}

internal sealed class FleetQuotaPort : IEngineQuotaPort
{
    private readonly FleetQuotaProbeCommand _probe;
    private readonly FleetQuotaQuery _query;
    private readonly IClock _clock;
    private readonly IQuotaDiagnosticsLog _log;

    public FleetQuotaPort(
        FleetQuotaProbeCommand probe,
        FleetQuotaQuery query,
        IClock? clock = null,
        IQuotaDiagnosticsLog? log = null)
    {
        _probe = probe;
        _query = query;
        _clock = clock ?? new SystemClock();
        _log = log ?? new NullQuotaDiagnosticsLog();
    }

    public FleetQuotaPort(IProcessRunner processes, IClock clock, IFleetFileSystem files)
    {
        var cache = new QuotaPlanFileCache(files);
        var configs = new FleetQuotaConfigReader(files);
        _probe = new FleetQuotaProbeCommand(
            clock,
            configs,
            new QuotaProbeProcessSource(processes),
            cache,
            cache,
            new NullQuotaDiagnosticsLog());
        _query = new FleetQuotaQuery(clock, configs, cache);
        _clock = clock;
        _log = new NullQuotaDiagnosticsLog();
    }

    public QuotaPlan Probe(string root, bool refresh, int? maxAgeSeconds) =>
        _probe.Execute(root, refresh, maxAgeSeconds);

    public QuotaPlan Cached(string root) => _query.Execute(root);

    public IReadOnlyList<ReviewerChoice> PickReviewers(QuotaPlan plan, int count) =>
        FleetQuota.PickReviewers(plan, count);

    public IReadOnlyList<RoleSelection> SelectRoles(string root, QuotaPlan plan, FleetConfig config)
    {
        IReadOnlyList<RoleSelection> selections = ModelSelector.SelectAll(plan, config, _clock.UtcNow);
        _log.RecordSelections(root, new QuotaSelectionDiagnostics(plan, selections));
        return selections;
    }
}

internal interface IEngineBackupPort
{
    ExportFleetResult Export(string archive, bool includeConfig);
}

internal interface IEngineBackupVerifyPort
{
    VerifyFleetResult Verify(string archive);
}

internal sealed class FleetBackupPort(
    ExportFleetHandler handler,
    IBackupArchiveWriter writer,
    string root,
    IBackupLock? locks = null,
    IBackupRestoreJournalStore? journal = null,
    VerifyFleetHandler? verify = null) : IEngineBackupPort, IEngineBackupVerifyPort
{
    public ExportFleetResult Export(string archive, bool includeConfig) =>
        locks is null
            ? FleetBackupExport.Execute(
                archive,
                new ExportFleetQuery { Root = root, IncludeConfig = includeConfig },
                handler,
                writer)
            : FleetBackupExport.Execute(
                archive,
                new ExportFleetQuery { Root = root, IncludeConfig = includeConfig },
                handler,
                writer,
                locks,
                journal);

    public VerifyFleetResult Verify(string archive) =>
        verify is null
            ? throw new FleetException("backup verification is not configured", "backup_unavailable")
            : FleetBackupVerify.Execute(archive, verify);
}

internal interface IEngineImportPort
{
    ImportFleetResult Import(string archive, bool replace = false);
}

internal sealed class FleetImportPort(
    ImportFleetHandler handler,
    string root,
    RestoreFleetHandler? restore = null) : IEngineImportPort
{
    public ImportFleetResult Import(string archive, bool replaceMode = false)
    {
        if (!replaceMode)
        {
            return FleetBackupImport.Execute(
                archive,
                new ImportFleetQuery { Root = root },
                handler);
        }

        if (restore is null)
        {
            throw new FleetException("backup restore is not configured", "backup_unavailable");
        }

        return FleetBackupRestore.Execute(
            archive,
            new RestoreFleetQuery { Root = root, Replace = true },
            restore);
    }

    ImportFleetResult IEngineImportPort.Import(string archive, bool replace) => Import(archive, replace);
}

/// <summary>A board source that always yields the board the engine already opened.</summary>
internal sealed class BoundBoardSource(FleetBoard board) : IBoardSource
{
    public FleetBoard Open(string root) => board;
}

/// <summary>A board source for collaborators that must never open the board themselves.</summary>
internal sealed class UnboundBoardSource : IBoardSource
{
    public FleetBoard Open(string root) =>
        throw new FleetException("this collaborator has no board source; use the bound board", "board_not_bound");
}

/// <summary>Resolves the bound board source on first use instead of at construction.</summary>
internal sealed class DeferredBoardSource(Func<IBoardSource> resolve) : IBoardSource
{
    public FleetBoard Open(string root) => resolve().Open(root);
}
