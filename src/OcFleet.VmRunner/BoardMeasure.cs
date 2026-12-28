using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace OcFleet.VmRunner;

internal sealed record FootprintFile(string Name, double SizeMiB);

internal sealed record DirectoryFootprint(double TotalMiB, int FileCount, IReadOnlyList<FootprintFile> LargestFiles);

internal sealed record ScenarioMeasurement(
    double ReadyAtMs,
    int Samples,
    double RssMedianMiB,
    double RssPeakMiB,
    double RssMinMiB,
    double CpuAveragePercent,
    double CpuPsMedianPercent,
    double CpuPsPeakPercent,
    int RefreshMs);

internal sealed record StartupMeasurement(
    int Runs,
    IReadOnlyList<double> SamplesMs,
    double MedianMs,
    double MinMs,
    double MaxMs);

internal sealed record MeasureReport(
    EnvironmentInfo Environment,
    string Configuration,
    FixtureInfo Fixture,
    StartupMeasurement Startup,
    ScenarioMeasurement Idle,
    ScenarioMeasurement ActiveRefresh,
    FootprintInfo Footprint);

internal sealed record EnvironmentInfo(string Platform, string Machine, string Release);

internal sealed record FixtureInfo(int Tasks, int Columns);

internal sealed record FootprintInfo(DirectoryFootprint FrameworkDependent, DirectoryFootprint SelfContained);

internal enum ProcessCpuSource
{
    Ps,
    ProcStat,
}

internal sealed class BoardMeasure(
    string repoRoot,
    BoardCommandRunner commands,
    BoardAppLauncher launcher,
    IHostGuard guard,
    IReadOnlyDictionary<string, string?> environment,
    TextWriter output)
{
    private const int SampleCount = 15;
    private const int ConserveMemorySetting = 2;
    private const string ConserveMemoryEnvironmentVariable = "DOTNET_GCConserveMemory";
    private const string RuntimeConfigFileName = "BoardPrototype.runtimeconfig.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public int Run(string outputPath, int startupRuns)
    {
        GuardResult guardResult = guard.Verify("measure");
        if (guardResult.ExitCode != 0)
        {
            throw new BoardException((guardResult.StandardError ?? "board measurement is not isolated").Trim());
        }

        RejectAmbientConserveMemory(environment);
        var appDirectory = Path.Combine(repoRoot, "apps", "board-prototype");
        var solution = Path.Combine(appDirectory, "BoardPrototype.slnx");
        var appProject = Path.Combine(appDirectory, "BoardPrototype.Avalonia", "BoardPrototype.Avalonia.csproj");
        var fixtureProject = Path.Combine(appDirectory, "BoardPrototype.Fixture", "BoardPrototype.Fixture.csproj");
        var fixtureDll = Path.Combine(
            appDirectory,
            "BoardPrototype.Fixture",
            "bin",
            "Release",
            "net11.0",
            "BoardFixture.dll");
        var rid = HostRid();
        var artifactsRoot = ResolveArtifactsRoot();
        var frameworkDirectory = Path.Combine(artifactsRoot, "publish-framework-dependent");
        var selfContainedDirectory = Path.Combine(artifactsRoot, "publish-self-contained");
        var tempRoot = Path.Combine(Path.GetTempPath(), $"oc-fleet-board-measure-{Guid.NewGuid():N}");
        var root = Path.Combine(tempRoot, "board-root");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ClearDirectory(frameworkDirectory);
            ClearDirectory(selfContainedDirectory);
            Publish(appProject, solution, rid, frameworkDirectory, selfContained: false, repoRoot);
            Publish(appProject, solution, rid, selfContainedDirectory, selfContained: true, repoRoot);
            var app = Path.Combine(frameworkDirectory, "BoardPrototype");
            if (!File.Exists(app))
            {
                throw new BoardException($"framework-dependent native host was not produced at {app}");
            }

            ValidateRuntimeConfig(Path.Combine(frameworkDirectory, RuntimeConfigFileName));
            ValidateRuntimeConfig(Path.Combine(selfContainedDirectory, RuntimeConfigFileName));
            commands.Run(
                ["dotnet", "build", fixtureProject, "-c", "Release", "--nologo"],
                repoRoot,
                label: "build board fixture");
            Directory.CreateDirectory(root);
            commands.Run(["dotnet", fixtureDll, "--root", root], repoRoot, label: "seed fixture board");

            ReadyExpectation expectation = ReadyExpectation.DefaultPayloadForRoot(root);
            StartupMeasurement startup = MeasureStartup(app, root, tempRoot, startupRuns, expectation);
            ScenarioMeasurement idle = MeasureScenario(app, root, tempRoot, 3000, "idle", expectation);
            ScenarioMeasurement active = MeasureScenario(app, root, tempRoot, 1000, "active", expectation);
            DirectoryFootprint frameworkFootprint = SummarizeDirectory(frameworkDirectory);
            DirectoryFootprint selfContainedFootprint = SummarizeDirectory(selfContainedDirectory);
            var report = new MeasureReport(
                new EnvironmentInfo(
                    RuntimeInformation.OSDescription,
                    RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
                    Environment.OSVersion.Version.ToString()),
                "Release, framework-dependent native host",
                new FixtureInfo(10, 8),
                startup,
                idle,
                active,
                new FootprintInfo(frameworkFootprint, selfContainedFootprint));
            var fullOutput = Path.GetFullPath(outputPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
            File.WriteAllText(
                fullOutput,
                JsonSerializer.Serialize(report, SerializerOptions) + "\n");
            output.WriteLine($"board measurements written to {fullOutput}");
            return 0;
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private string ResolveArtifactsRoot()
    {
        if (environment.TryGetValue("BOARD_PROTOTYPE_ARTIFACTS", out var configured)
            && !string.IsNullOrWhiteSpace(configured))
        {
            var trimmed = configured.Trim();
            return Path.GetFullPath(Path.IsPathRooted(trimmed) ? trimmed : Path.Combine(repoRoot, trimmed));
        }

        return Path.GetFullPath(Path.Combine(repoRoot, "apps", "board-prototype", "artifacts"));
    }

    private static void ClearDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private void Publish(
        string appProject,
        string solution,
        string rid,
        string destination,
        bool selfContained,
        string workingDirectory)
    {
        commands.Run(
            ["dotnet", "restore", solution, "--locked-mode", "--nologo"],
            workingDirectory,
            label: "restore board solution");
        commands.Run(
            [
                "dotnet",
                "publish",
                appProject,
                "-c",
                "Release",
                "-r",
                rid,
                "--self-contained",
                selfContained ? "true" : "false",
                "-o",
                destination,
                "--nologo",
                "-p:NuGetLockFilePath=obj/packages.lock.json",
                "-p:ContinuousIntegrationBuild=true",
                "-p:Deterministic=true",
            ],
            workingDirectory,
            label: "publish board app");
    }

    private StartupMeasurement MeasureStartup(
        string app,
        string root,
        string tempRoot,
        int runs,
        ReadyExpectation expectation)
    {
        var samples = new List<double>();
        for (var index = 0; index < runs; index++)
        {
            var readyFile = Path.Combine(tempRoot, $"startup-ready-{index}.json");
            DateTimeOffset startedAt = launcher.Now;
            using IProcessHandle handle = launcher.Start(
                app,
                ["--root", root, "--ready-file", readyFile, "--exit-after-ms", "1000"],
                repoRoot);
            _ = launcher.WaitForReady(handle, readyFile, expectation);
            var elapsed = (launcher.Now - startedAt).TotalMilliseconds;
            BoardAppLauncher.WaitForExit(handle, 20_000, "startup sample");
            samples.Add(Math.Round(elapsed, 1));
        }

        var sorted = samples.Order().ToArray();
        return new StartupMeasurement(
            runs,
            samples,
            Math.Round(Median(sorted), 1),
            Math.Round(sorted[0], 1),
            Math.Round(sorted[^1], 1));
    }

    private ScenarioMeasurement MeasureScenario(
        string app,
        string root,
        string tempRoot,
        int refreshMs,
        string name,
        ReadyExpectation expectation)
    {
        var readyFile = Path.Combine(tempRoot, $"{name}-ready.json");
        DateTimeOffset startedAt = launcher.Now;
        using IProcessHandle handle = launcher.Start(
            app,
            [
                "--root",
                root,
                "--ready-file",
                readyFile,
                "--exit-after-ms",
                "5600",
                "--refresh-ms",
                refreshMs.ToString(CultureInfo.InvariantCulture),
            ],
            repoRoot);
        _ = launcher.WaitForReady(handle, readyFile, expectation);
        var readyAtMs = Math.Round((launcher.Now - startedAt).TotalMilliseconds, 1);
        launcher.Sleep(700);
        ProcessCpuSource cpuSource = SelectCpuSource(TryProbeProcStat(handle.Id));
        var samples = new List<ProcessSample>();
        DateTimeOffset sampleStart = launcher.Now;
        for (var index = 0; index < SampleCount; index++)
        {
            launcher.Sleep(200);
            samples.Add(ReadProcessSample(handle.Id, cpuSource));
        }

        var elapsedSeconds = Math.Max(0.001, (launcher.Now - sampleStart).TotalSeconds);
        BoardAppLauncher.WaitForExit(handle, 20_000, "measurement scenario");
        var rss = samples.Select(sample => sample.RssKb).Order().ToArray();
        var cpuPercent = samples.Select(sample => sample.CpuPercent).Order().ToArray();
        var deltaCpu = samples[^1].CpuSeconds - samples[0].CpuSeconds;
        return new ScenarioMeasurement(
            readyAtMs,
            samples.Count,
            Math.Round(Median(rss) / 1024.0, 1),
            Math.Round(rss[^1] / 1024.0, 1),
            Math.Round(rss[0] / 1024.0, 1),
            Math.Round(deltaCpu / elapsedSeconds * 100.0, 2),
            Math.Round(Median(cpuPercent), 2),
            Math.Round(cpuPercent[^1], 2),
            refreshMs);
    }

    private sealed record ProcessSample(double RssKb, double CpuPercent, double CpuSeconds);

    internal static ProcessCpuSource SelectCpuSource(bool procStatAvailable) =>
        procStatAvailable ? ProcessCpuSource.ProcStat : ProcessCpuSource.Ps;

    private ProcessSample ReadProcessSample(int processId, ProcessCpuSource source)
    {
        double? procCpuSeconds = source == ProcessCpuSource.ProcStat
            ? ReadProcCpuSeconds(processId)
            : null;
        ProcessResult result = commands.Run(
            ["ps", "-o", "rss=,%cpu=,time=", "-p", processId.ToString(CultureInfo.InvariantCulture)],
            repoRoot,
            label: "sample native host");
        return ParseProcessSample(result.StdOut, procCpuSeconds);
    }

    private bool TryProbeProcStat(int processId)
    {
        ProcessResult result;
        try
        {
            result = commands.Run(
                ["cat", $"/proc/{processId.ToString(CultureInfo.InvariantCulture)}/stat"],
                repoRoot,
                label: "probe process stat");
        }
        catch (BoardException)
        {
            return false;
        }

        _ = ParseProcStatCpuSeconds(result.StdOut);
        return true;
    }

    private double ReadProcCpuSeconds(int processId)
    {
        ProcessResult result = commands.Run(
            ["cat", $"/proc/{processId.ToString(CultureInfo.InvariantCulture)}/stat"],
            repoRoot,
            label: "sample process stat");
        return ParseProcStatCpuSeconds(result.StdOut);
    }

    private static ProcessSample ParseProcessSample(string output, double? procCpuSeconds)
    {
        var fields = output.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 3
            || !double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var rss)
            || !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var cpu))
        {
            throw new BoardException($"cannot parse process sample: {output.Trim()}");
        }

        return new ProcessSample(rss, cpu, procCpuSeconds ?? ParseCpuSeconds(fields[2]));
    }

    private static void RejectAmbientConserveMemory(IReadOnlyDictionary<string, string?> environment)
    {
        if (environment.Keys.Any(key =>
                string.Equals(key, ConserveMemoryEnvironmentVariable, StringComparison.OrdinalIgnoreCase)))
        {
            throw new BoardException(
                $"ambient {ConserveMemoryEnvironmentVariable} is not allowed; "
                + "the app ships System.GC.ConserveMemory in its runtime config");
        }
    }

    internal static void ValidateRuntimeConfig(string path)
    {
        string content;
        try
        {
            content = File.ReadAllText(path);
        }
        catch (IOException error)
        {
            throw new BoardException($"published runtime config was not produced at {path}: {error.Message}");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException error)
        {
            throw new BoardException($"published runtime config {path} is not valid JSON: {error.Message}");
        }

        using (document)
        {
            ValidateRuntimeConfigRoot(document.RootElement, path);
        }
    }

    private static void ValidateRuntimeConfigRoot(JsonElement root, string path)
    {
        var valid = TryGetObject(root, "runtimeOptions", out JsonElement runtimeOptions)
            && TryGetObject(runtimeOptions, "configProperties", out JsonElement configProperties)
            && configProperties.TryGetProperty("System.GC.ConserveMemory", out JsonElement conserveMemory)
            && conserveMemory.ValueKind == JsonValueKind.Number
            && conserveMemory.TryGetInt32(out var configured)
            && configured == ConserveMemorySetting;
        if (!valid)
        {
            throw new BoardException(
                $"published runtime config {path} must set "
                + $"runtimeOptions.configProperties.System.GC.ConserveMemory to {ConserveMemorySetting}");
        }
    }

    private static bool TryGetObject(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object
            && parent.TryGetProperty(name, out value)
            && value.ValueKind == JsonValueKind.Object;
    }

    internal static double ParseProcStatCpuSeconds(string stat)
    {
        var closeParen = stat.LastIndexOf(')');
        if (closeParen < 0 || closeParen + 1 >= stat.Length)
        {
            throw new BoardException($"cannot parse process stat '{stat}'");
        }

        var fields = stat[(closeParen + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 13
            || !long.TryParse(fields[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out var userTicks)
            || !long.TryParse(fields[12], NumberStyles.Integer, CultureInfo.InvariantCulture, out var systemTicks))
        {
            throw new BoardException($"cannot parse process stat '{stat}'");
        }

        return (userTicks + systemTicks) / 100.0;
    }

    internal static double ParseCpuSeconds(string value)
    {
        var days = 0;
        var timePart = value;
        var dash = value.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            if (!int.TryParse(value[..dash], NumberStyles.Integer, CultureInfo.InvariantCulture, out days))
            {
                throw new BoardException($"cannot parse CPU time '{value}'");
            }

            timePart = value[(dash + 1)..];
        }

        var parts = timePart.Split(':');
        var seconds = 0.0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                throw new BoardException($"cannot parse CPU time '{value}'");
            }

            seconds = (seconds * 60.0) + parsed;
        }

        return (days * 86_400.0) + seconds;
    }

    private static double Median(double[] sorted)
    {
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1
            ? sorted[middle]
            : (sorted[middle - 1] + sorted[middle]) / 2.0;
    }

    private static DirectoryFootprint SummarizeDirectory(string directory)
    {
        (string Path, long Length)[] files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(path => (Path: path, Length: new FileInfo(path).Length))
            .OrderByDescending(entry => entry.Length)
            .ThenBy(entry => entry.Path, StringComparer.Ordinal)
            .ToArray();
        var totalBytes = files.Sum(entry => entry.Length);
        FootprintFile[] largest = files.Take(8)
            .Select(entry => new FootprintFile(
                Path.GetFileName(entry.Path),
                Math.Round(entry.Length / (1024.0 * 1024.0), 2)))
            .ToArray();
        return new DirectoryFootprint(Math.Round(totalBytes / (1024.0 * 1024.0), 1), files.Length, largest);
    }

    internal static string HostRid() => ResolveHostRid(RuntimeInformation.RuntimeIdentifier);

    internal static string ResolveHostRid(string runtimeIdentifier)
    {
        if (runtimeIdentifier.StartsWith("osx-", StringComparison.Ordinal)
            || runtimeIdentifier.StartsWith("linux-", StringComparison.Ordinal)
            || runtimeIdentifier.StartsWith("win-", StringComparison.Ordinal))
        {
            return runtimeIdentifier;
        }

        throw new BoardException($"unsupported host runtime identifier '{runtimeIdentifier}'");
    }
}
