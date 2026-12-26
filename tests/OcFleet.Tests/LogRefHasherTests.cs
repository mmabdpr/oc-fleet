using OcFleet.Core.Logging;
using OcFleet.Diagnostics.LogStorage;

namespace OcFleet.Tests;

/// <summary>
/// State-based unit tests for the installation-keyed HMAC reference hasher.
/// Real file-system permissions and missing-file boundaries live in
/// <see cref="LogRefHasherBoundaryTests"/>.
/// </summary>
public sealed class LogRefHasherTests
{
    private const string Raw = "raw-identifier-1";

    // Test kind: state-based unit test. The output is the first 128 bits of
    // HMAC-SHA256 rendered as 32 lowercase hexadecimal characters, separated by
    // the domain prefix for each reference kind.
    [Theory]
    [InlineData(LogRefKind.Workspace, "029053f0b099941c07302b9d11149844")]
    [InlineData(LogRefKind.Task, "0d106b2fa500137ca2d557fb27bdc768")]
    [InlineData(LogRefKind.Session, "829d92231df0127d20e6a3e7e00de7aa")]
    public void HashMatchesTheTruncatedHmacKnownVector(LogRefKind kind, string expected)
    {
        // Arrange
        var root = CreateRootWithSalt(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        try
        {
            var hasher = LogRefHasher.OpenExisting(new LogStoreLayout(root));

            // Act
            var digest = hasher.Hash(kind, Raw);

            // Assert
            Assert.Equal(expected, digest);
            Assert.Equal(32, digest!.Length);
            Assert.Matches("^[0-9a-f]+$", digest);
            Assert.NotEqual(Raw, digest);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. Repeating the same hash with the same
    // salt and identifier is deterministic.
    [Fact]
    public void HashIsDeterministicForTheSameInput()
    {
        // Arrange
        var root = CreateRootWithSalt(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        try
        {
            var hasher = LogRefHasher.OpenExisting(new LogStoreLayout(root));

            // Act
            var first = hasher.Hash(LogRefKind.Task, Raw);
            var second = hasher.Hash(LogRefKind.Task, Raw);

            // Assert
            Assert.NotNull(first);
            Assert.Equal(first, second);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. Different reference kinds, identifiers,
    // and installation salts produce different digests.
    [Fact]
    public void HashSeparatesKindsIdentifiersAndSalts()
    {
        // Arrange
        var firstRoot = CreateRootWithSalt(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        var secondRoot = CreateRootWithSalt(Enumerable.Range(1, 32).Select(value => (byte)value).ToArray());
        try
        {
            var first = LogRefHasher.OpenExisting(new LogStoreLayout(firstRoot));
            var second = LogRefHasher.OpenExisting(new LogStoreLayout(secondRoot));

            // Act
            var digests = new[]
            {
                first.Hash(LogRefKind.Workspace, Raw),
                first.Hash(LogRefKind.Task, Raw),
                first.Hash(LogRefKind.Session, Raw),
                first.Hash(LogRefKind.Task, "other-identifier"),
                second.Hash(LogRefKind.Task, Raw),
            };

            // Assert
            Assert.All(digests, digest => Assert.Matches("^[0-9a-f]{32}$", digest));
            Assert.Equal(digests.Length, digests.Distinct(StringComparer.Ordinal).Count());
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(firstRoot);
            LogStorageFixtures.DeleteQuietly(secondRoot);
        }
    }

    // Test kind: state-based unit test. Missing salts never produce a raw
    // identifier or a fallback digest.
    [Fact]
    public void HashReturnsNullWhenNoSaltExists()
    {
        // Arrange
        var root = Path.Combine(
            Path.GetTempPath(),
            "oc-fleet-reference-hasher",
            Guid.NewGuid().ToString("n"));
        var layout = new LogStoreLayout(root);

        // Act
        var digest = LogRefHasher.OpenExisting(layout).Hash(LogRefKind.Workspace, Raw);

        // Assert
        Assert.Null(digest);
        Assert.False(Directory.Exists(root));
    }

    // Test kind: state-based unit test. Missing and blank identifiers stay
    // absent even when a salt is available.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void HashReturnsNullForAnAbsentOrBlankIdentifier(string? identifier)
    {
        // Arrange
        var root = CreateRootWithSalt(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        try
        {
            var hasher = LogRefHasher.OpenExisting(new LogStoreLayout(root));

            // Act
            var digest = hasher.Hash(LogRefKind.Session, identifier);

            // Assert
            Assert.Null(digest);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. A digest that truncates to all zero
    // bits is omitted instead of emitting a forbidden pseudonym.
    [Fact]
    public void FormatDigestReturnsNullForAnAllZeroDigest()
    {
        // Arrange
        var digest = new byte[LogRefHasher.DigestLength];

        // Act
        var formatted = LogRefHasher.FormatDigest(digest);

        // Assert
        Assert.Null(formatted);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void FormatDigestRendersLowercaseHexadecimal()
    {
        // Arrange
        byte[] digest = [0x01, 0x23, 0x45, 0x67, 0x89, 0xab, 0xcd, 0xef, 0xfe, 0xdc, 0xba, 0x98, 0x76, 0x54, 0x32, 0x10];

        // Act
        var formatted = LogRefHasher.FormatDigest(digest);

        // Assert
        Assert.Equal("0123456789abcdeffedcba9876543210", formatted);
    }

    // Test kind: state-based unit test.
    [Fact]
    public void HashRejectsAnUnknownReferenceKind()
    {
        // Arrange
        var root = CreateRootWithSalt(Enumerable.Range(0, 32).Select(value => (byte)value).ToArray());
        try
        {
            var hasher = LogRefHasher.OpenExisting(new LogStoreLayout(root));

            // Act
            ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(
                () => hasher.Hash((LogRefKind)99, Raw));

            // Assert
            Assert.Equal("kind", exception.ParamName);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. A malformed salt is not silently
    // replaced with a fresh key.
    [Fact]
    public void OpenExistingRejectsASaltWithTheWrongLength()
    {
        // Arrange
        var root = CreateRootWithSalt(new byte[16]);
        try
        {
            var layout = new LogStoreLayout(root);

            // Act
            InvalidDataException exception = Assert.Throws<InvalidDataException>(
                () => LogRefHasher.OpenExisting(layout));

            // Assert
            Assert.Contains("32", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. A layout implementation outside the
    // concrete store layout type is supported without requiring its Windows
    // flag.
    [Fact]
    public void OpenWriterSupportsAStoreLayoutAdapter()
    {
        // Arrange
        var root = Path.Combine(
            Path.GetTempPath(),
            "oc-fleet-reference-hasher",
            Guid.NewGuid().ToString("n"));
        var layout = new DelegatingLayout(root);
        try
        {
            // Act
            var hasher = LogRefHasher.OpenWriter(layout);

            // Assert
            Assert.NotNull(hasher.Hash(LogRefKind.Workspace, Raw));
            Assert.True(File.Exists(Path.Combine(root, LogRefHasher.SaltFileName)));
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    // Test kind: state-based unit test. A layout that reports Windows mode
    // skips POSIX-only mode calls and still creates a readable salt.
    [Fact]
    public void OpenWriterWithAWindowsLayoutSkipsUnixModeHandling()
    {
        // Arrange
        var root = Path.Combine(
            Path.GetTempPath(),
            "oc-fleet-reference-hasher",
            Guid.NewGuid().ToString("n"));
        var layout = new LogStoreLayout(root, windows: true);
        try
        {
            // Act
            var hasher = LogRefHasher.OpenWriter(layout);

            // Assert
            Assert.NotNull(hasher.Hash(LogRefKind.Task, Raw));
            Assert.Equal(
                LogRefHasher.SaltLength,
                new FileInfo(LogRefHasher.SaltPath(layout)).Length);
        }
        finally
        {
            LogStorageFixtures.DeleteQuietly(root);
        }
    }

    [Fact]
    public void SaltPathRejectsANullLayout()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => LogRefHasher.SaltPath(null!));

        // Assert
        Assert.Equal("layout", exception.ParamName);
    }

    [Fact]
    public void OpenWriterRejectsANullLayout()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => LogRefHasher.OpenWriter(null!));

        // Assert
        Assert.Equal("layout", exception.ParamName);
    }

    [Fact]
    public void OpenExistingRejectsANullLayout()
    {
        // Act
        ArgumentNullException exception = Assert.Throws<ArgumentNullException>(() => LogRefHasher.OpenExisting(null!));

        // Assert
        Assert.Equal("layout", exception.ParamName);
    }

    private static string CreateRootWithSalt(byte[] salt)
    {
        var root = LogStorageFixtures.NewRoot();
        File.WriteAllBytes(Path.Combine(root, LogRefHasher.SaltFileName), salt);
        return root;
    }

    private sealed class DelegatingLayout(string root) : ILogStoreLayout
    {
        public string Root { get; } = root;

        public string SegmentsDirectory => Path.Combine(Root, "segments");

        public string PositionsStatePath => Path.Combine(Root, "positions.state");

        public string LockPath => Path.Combine(Root, "collector.lock");

        public string RetiredPath => Path.Combine(Root, "retired");
    }
}
