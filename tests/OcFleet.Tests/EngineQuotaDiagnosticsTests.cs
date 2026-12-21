using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Tests for the engine's structured quota diagnostics adapter. The adapter
/// writes bounded JSONL through the owned filesystem port and must never make
/// probe or board work fail, even when logging is unavailable.
/// </summary>
public sealed class EngineQuotaDiagnosticsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fleet-quota-log-{Guid.NewGuid():N}");

    public EngineQuotaDiagnosticsTests() => Directory.CreateDirectory(_root);

    // Test kind: collaboration test between the engine quota diagnostics
    // adapter and the owned filesystem port, with redaction assertions.
    [Fact]
    public void RecordWritesSanitizedStructuredJsonLineThroughOwnedFileSystem()
    {
        // Arrange
        var files = new RecordingFileSystem();
        var path = LogPath();
        var plan = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            ProbeOk = false,
            ProbeError = "probe token=secret123",
            Degraded = true,
            Cached = false,
            ConfigErrors = ["quota_status_keys.primary token=secret123"],
            Smart =
            [
                new ReviewerChoice
                {
                    Family = "primary",
                    Model = "primary-model",
                    Status = "unknown",
                    Rank = 1,
                    Error = "claude_timeout",
                    Warnings = ["warning token=secret123", "plain warning"],
                },
                new ReviewerChoice
                {
                    Family = "secondary",
                    Model = "secondary-model",
                    Status = "ok",
                    Rank = 0,
                    Error = null,
                    Warnings = [],
                },
            ],
        };
        var log = new EngineQuotaDiagnosticsLog(files);

        // Act
        log.Record(_root, new QuotaProbeDiagnostics(plan, 2));
        log.Flush();

        // Assert
        Assert.Contains($"create-directory:{Path.GetDirectoryName(path)!}", files.Calls);
        Assert.Contains($"append:{path}", files.Calls);
        var line = Assert.Single(File.ReadAllLines(path));
        Assert.DoesNotContain("secret123", line, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(line);
        var entry = document.RootElement;
        Assert.Equal("2026-12-08T00:00:00Z", entry.GetProperty("ts").GetString());
        Assert.Equal("quota_probe", entry.GetProperty("event").GetString());
        Assert.Equal(_root, entry.GetProperty("root").GetString());
        Assert.False(entry.GetProperty("probe_ok").GetBoolean());
        Assert.True(entry.GetProperty("degraded").GetBoolean());
        Assert.Equal("probe token=[redacted]", entry.GetProperty("probe_error").GetString());
        Assert.False(entry.GetProperty("cached").GetBoolean());
        Assert.Equal(2, entry.GetProperty("attempts").GetInt32());
        Assert.Contains(
            entry.GetProperty("config_errors").EnumerateArray().Select(item => item.GetString()),
            item => item is not null
                && item.Contains("[redacted]", StringComparison.Ordinal)
                && item.Contains("quota_status_keys.primary", StringComparison.Ordinal));
        var models = entry.GetProperty("models").EnumerateArray().ToArray();
        Assert.Equal(2, models.Length);
        Assert.Equal("primary", models[0].GetProperty("family").GetString());
        Assert.Equal("unknown", models[0].GetProperty("status").GetString());
        Assert.Equal(1, models[0].GetProperty("rank").GetInt32());
        Assert.Equal("claude_timeout", models[0].GetProperty("error").GetString());
        var warnings = models[0].GetProperty("warnings").EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains(warnings, item => item == "warning token=[redacted]");
        Assert.Contains(warnings, item => item == "plain warning");
        Assert.Equal("secondary", models[1].GetProperty("family").GetString());
        Assert.Equal(JsonValueKind.Null, models[1].GetProperty("error").ValueKind);
    }

    // Test kind: contract test for the diagnostics adapter's append path.
    [Fact]
    public void RecordAppendsToAnExistingSmallLogWithoutRotating()
    {
        // Arrange
        var files = new RecordingFileSystem();
        var path = LogPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "existing\n");
        var log = new EngineQuotaDiagnosticsLog(files);
        var plan = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            ProbeOk = true,
        };

        // Act
        log.Record(_root, new QuotaProbeDiagnostics(plan, 1));
        log.Flush();

        // Assert
        var lines = File.ReadAllLines(path);
        Assert.Equal(2, lines.Length);
        Assert.Equal("existing", lines[0]);
        Assert.Contains($"length:{path}", files.Calls);
        Assert.Contains($"append:{path}", files.Calls);
        Assert.False(File.Exists(path + ".1"));
        Assert.Contains("\"probe_error\":null", lines[1], StringComparison.Ordinal);
    }

    // Test kind: contract test for the diagnostics adapter's bounded rotation.
    [Fact]
    public void RecordRotatesAnOversizedLogBeforeAppending()
    {
        // Arrange
        var files = new RecordingFileSystem();
        var path = LogPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new string('x', 5 * 1024 * 1024));
        var log = new EngineQuotaDiagnosticsLog(files);
        var plan = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            ProbeOk = true,
        };

        // Act
        log.Record(_root, new QuotaProbeDiagnostics(plan, 1));
        log.Flush();

        // Assert
        Assert.True(File.Exists(path + ".1"));
        Assert.Equal(5 * 1024 * 1024, new FileInfo(path + ".1").Length);
        var line = Assert.Single(File.ReadAllLines(path));
        Assert.Contains("\"event\":\"quota_probe\"", line, StringComparison.Ordinal);
        Assert.Contains($"delete:{path}.1", files.Calls);
        Assert.Contains($"move:{path}->{path}.1", files.Calls);
        Assert.Contains($"append:{path}", files.Calls);
    }

    // Test kind: contract test proving diagnostics failures cannot fail the
    // probe; the real filesystem rejects a directory under a file blocker.
    [Fact]
    public void RecordSwallowsFilesystemFailures()
    {
        // Arrange
        File.WriteAllText(Path.Combine(_root, FleetRoot.FleetDir), "blocker");
        var log = new EngineQuotaDiagnosticsLog(TestFiles.FileSystem);
        var plan = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            ProbeOk = true,
        };

        // Act
        var exception = Record.Exception(
            (Action)(() =>
            {
                log.Record(_root, new QuotaProbeDiagnostics(plan, 1));
                log.Flush();
            }));

        // Assert
        Assert.Null(exception);
    }

    // Test kind: collaboration test proving diagnostic enqueue is nonblocking,
    // FIFO, and bounded when the owned filesystem sink stalls.
    [Fact]
    public async Task RecordReturnsWithoutBlockingWhileTheWriterIsStalledAndDropsOverflow()
    {
        // Arrange
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var files = new RecordingFileSystem
        {
            BeforeAppendAllText = _ =>
            {
                entered.Set();
                release.Wait();
            },
        };
        var log = new EngineQuotaDiagnosticsLog(files);
        var plan = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            ProbeOk = true,
        };
        var path = LogPath();
        Task? firstRecord = null;

        try
        {
            // Act
            firstRecord = Task.Run(() => log.Record(_root, new QuotaProbeDiagnostics(plan, 1)));
            var enteredWhileStarting = entered.Wait(TimeSpan.FromSeconds(5));
            var returnedWhileBlocked = true;
            try
            {
                await firstRecord.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                returnedWhileBlocked = false;
            }

            for (var index = 0; index < EngineQuotaDiagnosticsLog.MaxPendingEntries + 1; index++)
            {
                log.Record(_root, new QuotaProbeDiagnostics(plan, index + 2));
            }

            release.Set();
            log.Flush();

            // Assert
            Assert.True(enteredWhileStarting);
            Assert.True(returnedWhileBlocked);
            var lines = File.ReadAllLines(path);
            Assert.Equal(1 + EngineQuotaDiagnosticsLog.MaxPendingEntries, lines.Length);
            Assert.Contains("\"attempts\":1", lines[0], StringComparison.Ordinal);
            Assert.Contains(
                $"\"attempts\":{EngineQuotaDiagnosticsLog.MaxPendingEntries + 1}",
                lines[^1],
                StringComparison.Ordinal);
        }
        finally
        {
            release.Set();
            if (firstRecord is not null)
            {
                await firstRecord;
            }
        }
    }

    // Test kind: collaboration test proving Flush waits for an in-flight
    // background write even when no queued entries remain.
    [Fact]
    public async Task FlushWaitsForTheInFlightBackgroundWrite()
    {
        // Arrange
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var files = new RecordingFileSystem
        {
            BeforeAppendAllText = _ =>
            {
                entered.Set();
                release.Wait();
            },
        };
        var log = new EngineQuotaDiagnosticsLog(files);
        var plan = new QuotaPlan
        {
            GeneratedAt = "2026-12-08T00:00:00Z",
            ProbeOk = true,
        };
        var path = LogPath();
        log.Record(_root, new QuotaProbeDiagnostics(plan, 1));
        if (!entered.Wait(TimeSpan.FromSeconds(5)))
        {
            throw new TimeoutException("background diagnostic write did not start");
        }

        var releaseTask = Task.Run(async () =>
        {
            await Task.Delay(50);
            release.Set();
        });

        try
        {
            // Act
            log.Flush();

            // Assert
            await releaseTask;
            Assert.Single(File.ReadAllLines(path));
        }
        finally
        {
            release.Set();
        }
    }

    // Test kind: state-based unit test of Flush with no queued work.
    [Fact]
    public void FlushWithoutQueuedWorkSucceeds()
    {
        // Arrange
        var log = new EngineQuotaDiagnosticsLog(new RecordingFileSystem());

        // Act
        var exception = Record.Exception(log.Flush);

        // Assert
        Assert.Null(exception);
    }

    // Test kind: state-based unit test of Record swallowing a failure while
    // preparing the diagnostic entry.
    [Fact]
    public void RecordSwallowsPreparationFailures()
    {
        // Arrange
        var files = new RecordingFileSystem();
        var log = new EngineQuotaDiagnosticsLog(files);
        var diagnostics = new QuotaProbeDiagnostics(
            new QuotaPlan { GeneratedAt = "2026-12-08T00:00:00Z" },
            1);

        // Act
        var exception = Record.Exception(() => log.Record(null!, diagnostics));

        // Assert
        Assert.Null(exception);
        Assert.Empty(files.Calls);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string LogPath() => Path.Combine(_root, FleetRoot.FleetDir, "logs", "loading.jsonl");
}
