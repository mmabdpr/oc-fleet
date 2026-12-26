using OcFleet.Core.Logging;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>
/// True external-boundary tests for the salt file in the real log store
/// directory: owner-only creation, non-writer reads, missing files, and
/// permission failures.
/// </summary>
public sealed class LogRefHasherBoundaryTests
{
    // Test kind: true external-boundary integration test (real directory, real
    // file mode). The writer creates a 32-byte owner-only salt under its store
    // root and can hash immediately.
    [Fact]
    public void OpenWriterCreatesAnOwnerOnlySaltFileUnderTheStoreRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var parent = Directory.CreateTempSubdirectory("oc-fleet-reference-hasher-").FullName;
        var layout = new LogStoreLayout(Path.Combine(parent, "store"));
        try
        {
            // Act
            var hasher = LogRefHasher.OpenWriter(layout);

            // Assert
            var path = LogRefHasher.SaltPath(layout);
            Assert.True(File.Exists(path));
            Assert.Equal(LogRefHasher.SaltLength, new FileInfo(path).Length);
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(path));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(layout.Root));
            Assert.NotNull(hasher.Hash(LogRefKind.Workspace, "raw-workspace"));
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    // Test kind: true external-boundary integration test. Reopening as writer
    // keeps the existing salt bytes, tightens loose permissions, and preserves
    // reference digests.
    [Fact]
    public void OpenWriterReusesExistingSaltAndTightensPermissions()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);
        var salt = Enumerable.Range(0, LogRefHasher.SaltLength).Select(value => (byte)value).ToArray();
        var path = LogRefHasher.SaltPath(layout);
        File.WriteAllBytes(path, salt);
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        try
        {
            // Act
            var hasher = LogRefHasher.OpenWriter(layout);

            // Assert
            Assert.Equal(salt, File.ReadAllBytes(path));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(path));
            Assert.Equal(
                "029053f0b099941c07302b9d11149844",
                hasher.Hash(LogRefKind.Workspace, "raw-identifier-1"));
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. A non-writer can
    // read an existing salt without creating or changing anything.
    [Fact]
    public void OpenExistingReadsTheWriterSaltWithoutMutatingTheFile()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);
        var writer = LogRefHasher.OpenWriter(layout);
        var expected = writer.Hash(LogRefKind.Task, "raw-task");
        var path = LogRefHasher.SaltPath(layout);
        var before = File.ReadAllBytes(path);
        DateTime writeTime = File.GetLastWriteTimeUtc(path);
        try
        {
            // Act
            var digest = LogRefHasher.OpenExisting(layout).Hash(LogRefKind.Task, "raw-task");

            // Assert
            Assert.Equal(expected, digest);
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal(writeTime, File.GetLastWriteTimeUtc(path));
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test. Missing salt yields
    // null even when the store directory exists, and no salt file is created.
    [Fact]
    public void OpenExistingReturnsNullWithoutCreatingAMissingSaltFile()
    {
        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);
        try
        {
            // Act
            var digest = LogRefHasher.OpenExisting(layout).Hash(LogRefKind.Task, "raw-task");

            // Assert
            Assert.Null(digest);
            Assert.False(File.Exists(LogRefHasher.SaltPath(layout)));
            Assert.Empty(Directory.GetFileSystemEntries(root));
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: true external-boundary integration test (real file permission
    // failure). Non-missing read failures propagate instead of degrading to a
    // missing salt.
    [Fact]
    public void OpenExistingPropagatesAnUnreadableSaltFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        var root = LogStorageFixtures.NewRoot();
        var layout = new LogStoreLayout(root);
        var path = LogRefHasher.SaltPath(layout);
        _ = LogRefHasher.OpenWriter(layout);
        File.SetUnixFileMode(path, UnixFileMode.None);
        try
        {
            // Act
            Exception exception = Record.Exception(() => LogRefHasher.OpenExisting(layout));

            // Assert
            Assert.NotNull(exception);
            Assert.True(
                exception is UnauthorizedAccessException or IOException,
                $"unexpected exception type: {exception.GetType().Name}");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            LogStorageFixtures.DeleteQuietly(root);
        }
    }
}
