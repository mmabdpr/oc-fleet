using System.Text.Json;
using OcFleet.Core.Logging;
using OcFleet.Diagnostics;
using OcFleet.Diagnostics.LogStorage;
using OcFleet.Engine;

namespace OcFleet.Tests;

/// <summary>
/// True external-boundary tests for the engine logging composition root. They
/// exercise only the real user-local store directory, the OS single-writer
/// lock, and real file-system failures; readback and event semantics stay in
/// the unit, collaboration, and contract suites.
/// </summary>
public sealed class EngineLoggingBoundaryTests
{
    // Test kind: true external-boundary integration test (real directory, real
    // lock file). Opening the engine composition root creates and locks the
    // approved JSONL store layout.
    [Fact]
    public async Task OpenCreatesAndLocksTheJsonlStore()
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory("oc-fleet-engine-logging-").FullName;
        var layout = new LogStoreLayout(root);

        // Act
        EngineLoggingBackend backend = EngineLoggingComposition.Open(layout);

        try
        {
            // Assert
            Assert.Null(backend.FallbackReason);
            Assert.NotNull(backend.Store);
            Assert.True(Directory.Exists(layout.SegmentsDirectory));
            Assert.True(File.Exists(layout.LockPath));
            Assert.True(File.Exists(Path.Combine(layout.Root, LogRefHasher.SaltFileName)));
            Assert.Equal(
                LogRefHasher.SaltLength,
                new FileInfo(Path.Combine(layout.Root, LogRefHasher.SaltFileName)).Length);
            Assert.NotNull(backend.RefHasher.Hash(LogRefKind.Workspace, "raw-workspace"));
        }
        finally
        {
            await backend.Pipeline.DisposeAsync();
            backend.Store?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    // Test kind: true external-boundary integration test (real OS file lock).
    // A second engine host on the same store falls back instead of failing.
    [Fact]
    public async Task OpenFallsBackWhenAnotherWriterHoldsTheStoreLock()
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory("oc-fleet-engine-logging-").FullName;
        var layout = new LogStoreLayout(root);
        EngineLoggingBackend first = EngineLoggingComposition.Open(layout);

        try
        {
            // Act
            EngineLoggingBackend second = EngineLoggingComposition.Open(layout);

            try
            {
                // Assert
                Assert.Equal("store_busy", second.FallbackReason);
                Assert.Null(second.Store);
            }
            finally
            {
                await second.Pipeline.DisposeAsync();
            }
        }
        finally
        {
            await first.Pipeline.DisposeAsync();
            first.Store?.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    // Test kind: true external-boundary integration test (real OS file lock and
    // real no-op fallback). A second engine sharing the store opens a no-op sink
    // and its ingress reports stored:false without crashing or writing a second
    // stream.
    [Fact]
    public async Task SecondEngineIngressReturnsNotStoredWithANoOpSink()
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory("oc-fleet-engine-logging-").FullName;
        var layout = new LogStoreLayout(root);
        EngineLoggingBackend first = EngineLoggingComposition.Open(layout);
        EngineLoggingBackend second = EngineLoggingComposition.Open(layout);
        var ingress = new EngineLogIngress(
            second.Pipeline,
            second.RefHasher,
            second.Catalog,
            second.Sink);
        EngineLogIngressResult result;
        try
        {
            using var document = JsonDocument.Parse(
                "{\"origin\":\"plugin\",\"records\":[{\"event\":\"plugin.rpc.call\","
                + "\"attrs\":{\"method\":\"fleet.status\"}}]}");

            // Act
            result = ingress.Ingest(document.RootElement, "/workspace");
        }
        finally
        {
            await second.Pipeline.DisposeAsync();
            await first.Pipeline.DisposeAsync();
            first.Store?.Dispose();
            Directory.Delete(root, recursive: true);
        }

        // Assert
        Assert.Null(first.FallbackReason);
        Assert.NotNull(first.Store);
        Assert.Equal("store_busy", second.FallbackReason);
        Assert.IsType<NullLogSink>(second.Sink);
        Assert.False(result.Stored);
        Assert.Equal(1, result.Accepted);
        Assert.Equal(0, result.Dropped);
    }

    // Test kind: true external-boundary integration test (real file-system
    // failure). A corrupt salt is not replaced with a fresh key: the
    // composition reports unavailable instead of opening the store.
    [Fact]
    public async Task OpenFallsBackWhenTheSaltIsCorrupt()
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory("oc-fleet-engine-logging-").FullName;
        var layout = new LogStoreLayout(root);
        await File.WriteAllBytesAsync(LogRefHasher.SaltPath(layout), new byte[16]);

        // Act
        EngineLoggingBackend backend = EngineLoggingComposition.Open(layout);

        try
        {
            // Assert
            Assert.Equal("store_unavailable", backend.FallbackReason);
            Assert.Null(backend.Store);
        }
        finally
        {
            await backend.Pipeline.DisposeAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    // Test kind: true external-boundary integration test (real file-system
    // failure). A root path that is a regular file cannot host the store, so
    // the composition root reports the unavailable fallback.
    [Fact]
    public async Task OpenFallsBackWhenTheStoreRootIsAFile()
    {
        // Arrange
        var parent = Directory.CreateTempSubdirectory("oc-fleet-engine-logging-").FullName;
        var root = Path.Combine(parent, "not-a-directory");
        await File.WriteAllTextAsync(root, "occupied");
        var layout = new LogStoreLayout(root);

        // Act
        EngineLoggingBackend backend = EngineLoggingComposition.Open(layout);

        try
        {
            // Assert
            Assert.Equal("store_unavailable", backend.FallbackReason);
            Assert.Null(backend.Store);
        }
        finally
        {
            await backend.Pipeline.DisposeAsync();
            Directory.Delete(parent, recursive: true);
        }
    }
}
