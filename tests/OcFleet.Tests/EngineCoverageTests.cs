using System.Text;
using System.Text.Json;
using OcFleet.Core;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// Collaboration and contract coverage for the engine. Loop tests wire the real
/// loop, board, and filesystem adapters so the pause state is the same one the
/// plugin and loop prompt observe. Attachment tests round-trip the typed
/// attachment RPCs through the real board API and filesystem store.
/// </summary>
public sealed class EngineCoverageTests
{
    [Fact]
    public void StatusReportsPausedReasonAndSuppressesTicks()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");

        // Act
        var result = Json(harness.Dispatch("status"));

        // Assert
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.False(result.GetProperty("needs_tick").GetBoolean());
        Assert.Equal("paused", result.GetProperty("reasons")[0].GetString());
        Assert.Equal("pause reason: maintenance", result.GetProperty("reasons")[1].GetString());
        Assert.Equal("maintenance", result.GetProperty("paused_reason").GetString());
    }

    [Fact]
    public void NeedsTickReportsPausedReason()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");

        // Act
        var result = Json(harness.Dispatch("needs_tick"));

        // Assert
        Assert.False(result.GetProperty("needs_tick").GetBoolean());
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.Equal("maintenance", result.GetProperty("paused_reason").GetString());
    }

    [Fact]
    public void LoopPreflightReportsPausedReason()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");

        // Act
        var result = Json(harness.Dispatch("loop_preflight"));

        // Assert
        Assert.True(result.GetProperty("initialized").GetBoolean());
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.Equal("maintenance", result.GetProperty("paused_reason").GetString());
    }

    [Fact]
    public void LoopPreflightReportsActiveWithoutAPauseMarker()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        var result = Json(harness.Dispatch("loop_preflight"));

        // Assert
        Assert.True(result.GetProperty("initialized").GetBoolean());
        Assert.False(result.GetProperty("paused").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("paused_reason").ValueKind);
    }

    [Fact]
    public void LoopPauseRecordsAReason()
    {
        // Arrange
        using var harness = new Harness();

        // Act
        var result = Json(harness.Dispatch("loop_pause", """{"reason":"deploy window"}"""));

        // Assert
        Assert.True(result.GetProperty("paused").GetBoolean());
        Assert.Equal("deploy window", result.GetProperty("paused_reason").GetString());
        Assert.Equal("deploy window", harness.Loop.PauseState().Reason);
    }

    [Fact]
    public void LoopResumeClearsThePauseMarker()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");

        // Act
        var result = Json(harness.Dispatch("loop_resume"));

        // Assert
        Assert.False(result.GetProperty("paused").GetBoolean());
        Assert.False(harness.Loop.PauseState().Paused);
    }

    [Fact]
    public void LoopTickerDeniesAClaimWhilePaused()
    {
        // Arrange
        using var harness = new Harness();
        _ = harness.Loop.Pause("maintenance");

        // Act
        var result = Json(harness.Dispatch("loop_ticker", """{"action":"claim","owner":"plugin","pid":7}"""));

        // Assert
        Assert.False(result.GetBoolean());
        Assert.False(File.Exists(FleetRoot.TickerPath(harness.Root)));
    }

    [Fact]
    public void AttachFileStoresAttachmentAndReportsMetadata()
    {
        // Arrange
        using var harness = new Harness();
        var taskId = AddTask(harness);
        var content = Convert.ToBase64String(Encoding.UTF8.GetBytes("hello"));
        var parameters = AttachmentParameters(taskId, content);

        // Act
        var result = Json(harness.Dispatch("attach_file", parameters));

        // Assert
        Assert.StartsWith("A-", result.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal(taskId, result.GetProperty("task_id").GetString());
        Assert.Equal("notes.txt", result.GetProperty("original_file_name").GetString());
        Assert.Equal("text/plain", result.GetProperty("media_type").GetString());
        Assert.Equal(5, result.GetProperty("byte_size").GetInt64());
        Assert.True(File.Exists(Path.Combine(harness.Root, result.GetProperty("storage_path").GetString()!)));
    }

    [Fact]
    public void AttachmentsListsStoredAttachmentMetadata()
    {
        // Arrange
        using var harness = new Harness();
        var taskId = AddTask(harness);
        _ = harness.Dispatch("attach_file", AttachmentParameters(taskId, Content("hello")));

        // Act
        var result = Json(harness.Dispatch("attachments", JsonSerializer.Serialize(new { id = taskId })));

        // Assert
        Assert.Equal(1, result.GetArrayLength());
        Assert.Equal("notes.txt", result[0].GetProperty("original_file_name").GetString());
        Assert.Equal("text/plain", result[0].GetProperty("media_type").GetString());
    }

    [Fact]
    public void OpenAttachmentReturnsStoredBytesAndMetadata()
    {
        // Arrange
        using var harness = new Harness();
        var taskId = AddTask(harness);
        var attached = Json(harness.Dispatch("attach_file", AttachmentParameters(taskId, Content("hello"))));
        var attachmentId = attached.GetProperty("id").GetString()!;

        // Act
        var result = Json(
            harness.Dispatch(
                "open_attachment",
                JsonSerializer.Serialize(new { id = taskId, attachment_id = attachmentId })));

        // Assert
        Assert.Equal(attachmentId, result.GetProperty("attachment").GetProperty("id").GetString());
        Assert.Equal("hello", Encoding.UTF8.GetString(Convert.FromBase64String(
            result.GetProperty("content_base64").GetString()!)));
    }

    [Fact]
    public void RemoveAttachmentDeletesTheStoredBytes()
    {
        // Arrange
        using var harness = new Harness();
        var taskId = AddTask(harness);
        var attached = Json(harness.Dispatch("attach_file", AttachmentParameters(taskId, Content("hello"))));
        var attachmentId = attached.GetProperty("id").GetString()!;
        var storagePath = attached.GetProperty("storage_path").GetString()!;

        // Act
        var result = Json(
            harness.Dispatch(
                "remove_attachment",
                JsonSerializer.Serialize(new { id = taskId, attachment_id = attachmentId })));

        // Assert
        Assert.True(result.GetProperty("removed").GetBoolean());
        Assert.Equal(attachmentId, result.GetProperty("attachment_id").GetString());
        Assert.False(File.Exists(Path.Combine(harness.Root, storagePath)));
    }

    [Fact]
    public void AttachFileRejectsMalformedBase64()
    {
        // Arrange
        using var harness = new Harness();
        var taskId = AddTask(harness);

        // Act
        var exception = Assert.Throws<FleetException>(
            () => harness.Dispatch("attach_file", AttachmentParameters(taskId, "not base64!")));

        // Assert
        Assert.Equal("invalid_params", exception.Code);
        Assert.Equal("content must be base64", exception.Message);
    }

    [Fact]
    public void ShowIncludesAttachmentMetadataAndCount()
    {
        // Arrange
        using var harness = new Harness();
        var taskId = AddTask(harness);
        _ = harness.Dispatch("attach_file", AttachmentParameters(taskId, Content("hello")));

        // Act
        var result = Json(harness.Dispatch("show", JsonSerializer.Serialize(new { id = taskId })));

        // Assert
        Assert.Equal(1, result.GetProperty("attachment_count").GetInt32());
        Assert.Equal(1, result.GetProperty("attachments").GetArrayLength());
        Assert.Equal("notes.txt", result.GetProperty("attachments")[0].GetProperty("display_name").GetString());
    }

    [Fact]
    public void ShowReportsZeroAttachmentsForATaskWithoutAny()
    {
        // Arrange
        using var harness = new Harness();
        var taskId = AddTask(harness);

        // Act
        var result = Json(harness.Dispatch("show", JsonSerializer.Serialize(new { id = taskId })));

        // Assert
        Assert.Equal(0, result.GetProperty("attachment_count").GetInt32());
        Assert.Equal(0, result.GetProperty("attachments").GetArrayLength());
    }

    private static string Content(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

    private static string AttachmentParameters(string taskId, string content) =>
        JsonSerializer.Serialize(new
        {
            id = taskId,
            file_name = "notes.txt",
            media_type = "text/plain",
            content,
        });

    private static string AddTask(Harness harness)
    {
        var task = Json(harness.Dispatch("add", """{"title":"attachment host"}"""));
        return task.GetProperty("id").GetString()!;
    }

    private static JsonElement Json(object value) =>
        JsonElement.Parse(JsonSerializer.Serialize(value, FleetJson.Options));

    private sealed class Harness : IDisposable
    {
        private readonly FleetEngine _engine;

        public Harness()
        {
            Root = Path.Combine(Path.GetTempPath(), "oc-fleet-engine-coverage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GitRunner.Ensure(Root, "init", "-q", "--initial-branch=main");
            GitRunner.Ensure(Root, "config", "user.email", "fleet@example.test");
            GitRunner.Ensure(Root, "config", "user.name", "Fleet Test");
            GitRunner.Ensure(Root, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Root, "README.md"), "base\n");
            GitRunner.Ensure(Root, "add", "README.md");
            GitRunner.Ensure(Root, "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial");
            _ = FleetInitializer.Initialize(Root, new SystemGitProbe());
            Loop = new FleetLoop(Root, new SystemGitProbe());
            var paths = new FleetRootPaths();
            _engine = new FleetEngine(
                Root,
                new EnginePorts(
                    new FleetBoardSource(paths, new SystemGitProbe()),
                    paths,
                    new SystemEngineEnvironment(),
                    new FleetGitRunner(new SystemGitProbe()),
                    new SystemEngineProcesses(),
                    new FleetCapacityProbe(new SystemGitProbe()),
                    new FleetConfigLoader(),
                    new SystemEngineClock(),
                    new FleetLoopPort(Root, new SystemGitProbe()),
                    new FleetTickerPort(Root),
                    new FleetSyncPort(Root, new SystemGitProbe()),
                    new FleetRulesPort(Root),
                    new FleetPostmortemsPort(Root),
                    new FleetRuleReviewsPort(Root),
                    new FleetBoardReviewsPort(Root, new SystemGitProbe()),
                    new FleetInitializerPort(new SystemGitProbe()),
                    new FleetQuotaPort()));
        }

        public string Root { get; }

        public FleetLoop Loop { get; }

        public object Dispatch(string method, string? parameters = null)
        {
            if (parameters is null)
            {
                return _engine.Dispatch(method, default);
            }

            using var document = JsonDocument.Parse(parameters);
            return _engine.Dispatch(method, document.RootElement);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // A leftover temporary repository is harmless.
            }
            catch (UnauthorizedAccessException)
            {
                // A leftover temporary repository is harmless.
            }
        }
    }
}
