using OcFleet.Core;

namespace OcFleet.Tests;

public sealed class OpenCodeOverrideTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "oc-overrides-" + Guid.NewGuid().ToString("N"));

    public OpenCodeOverrideTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private OpenCodeOverrideScan Scan(Func<string, string?> env) =>
        new OpenCodeOverrideReader(new SystemFleetFileSystem(), env).Read(Path.Combine(_dir, "project"));

    [Fact]
    public void ReadFindsPinsInGlobalCustomAndProjectConfigs()
    {
        // Arrange
        var global = Write("xdg/opencode/opencode.jsonc", "{ // note\n \"agent\": {\"fleet\": {\"model\": \"g/one\",},} }");
        var custom = Write("custom/opencode.json", "{\"agent\":{\"fleet-worker\":{\"model\":\"c/two\"},\"fleet-loop\":{},\"fleet-scout\":{\"model\":5}}}");
        var project = Write("project/opencode.json", "{\"agent\":{\"fleet-verifier\":{\"model\":\"p/three\"}}}");
        Write("project/opencode.jsonc", "[]");
        Write("custom/opencode.jsonc", "{\"agent\":[]}");
        string? Env(string name) => name switch
        {
            "XDG_CONFIG_HOME" => Path.Combine(_dir, "xdg"),
            "OPENCODE_CONFIG_DIR" => Path.Combine(_dir, "custom"),
            _ => null,
        };

        // Act
        OpenCodeOverrideScan scan = Scan(Env);

        // Assert
        Assert.Equal(
            [new AgentModelPin("fleet", "g/one", global), new AgentModelPin("worker", "c/two", custom), new AgentModelPin("verifier", "p/three", project)],
            scan.Pins);
        Assert.Empty(scan.Unreadable);
    }

    [Fact]
    public void ReadUsesHomeConfigWhenNoEnvironmentAndReportsUnparseableFile()
    {
        // Arrange
        var project = Write("project/opencode.json", "{ nope");

        // Act
        OpenCodeOverrideScan scan = Scan(_ => " ");

        // Assert
        Assert.Contains(scan.Unreadable, file => file.SourcePath == project);
    }

    [Fact]
    public void ReadReportsUnreadableFileWhenReadFails()
    {
        // Arrange
        var directoryAsFile = Path.Combine(_dir, "project", "opencode.json");
        Directory.CreateDirectory(directoryAsFile);
        var reader = new OpenCodeOverrideReader(new ThrowingFiles(), _ => null);

        // Act
        OpenCodeOverrideScan scan = reader.Read(Path.Combine(_dir, "project"));

        // Assert
        Assert.Equal("denied", scan.Unreadable[0].Error);
    }

    [Fact]
    public void ReadReportsFileAsUnreadableWhenAccessIsDenied()
    {
        // Arrange
        var reader = new OpenCodeOverrideReader(
            new ThrowingFiles(new UnauthorizedAccessException("no access")),
            _ => null);

        // Act
        OpenCodeOverrideScan scan = reader.Read(Path.Combine(_dir, "project"));

        // Assert
        Assert.Equal("no access", scan.Unreadable[0].Error);
    }

    [Fact]
    public void DetectIgnoresMatchingPinsAndUnconfiguredRoles()
    {
        // Arrange
        var models = new AgentModels { Fleet = "a/b", FleetLoop = "c/d", Scout = "s/t" };
        var scan = new OpenCodeOverrideScan(
            [new("fleet", "a/b", "/p"), new("fleet-loop", "x/y", "/q"), new("worker", "w/w", "/r"), new("scout", "s/t", "/s")],
            []);

        // Act
        OverrideReport report = OpenCodeOverrideDetector.Detect(models, scan);

        // Assert
        ModelOverrideConflict conflict = Assert.Single(report.Conflicts);
        Assert.Equal(("/q", "fleet-loop", "x/y"), (conflict.SourcePath, conflict.Role, conflict.Model));
        Assert.False(report.Clean);
        Assert.Equal("fleet-worker", report.Roles.Single(role => role.Role == "worker").Agent);
    }

    private sealed class ThrowingFiles(Exception failure) : IFleetFileSystem
    {
        public ThrowingFiles() : this(new IOException("denied"))
        {
        }

        private readonly SystemFleetFileSystem _inner = new();

        public bool FileExists(string path) => path.EndsWith("opencode.json", StringComparison.Ordinal);

        public string ReadAllText(string path) => throw failure;

        public string ReadAllText(string path, System.Text.Encoding encoding) => _inner.ReadAllText(path, encoding);

        public string HomeDirectory => _inner.HomeDirectory;

        public bool DirectoryExists(string path) => _inner.DirectoryExists(path);
        public long GetFileLength(string path) => _inner.GetFileLength(path);
        public void WriteAllText(string path, string contents) => _inner.WriteAllText(path, contents);
        public void WriteAllText(string path, string contents, System.Text.Encoding encoding) => _inner.WriteAllText(path, contents, encoding);
        public void AppendAllText(string path, string contents, System.Text.Encoding encoding) => _inner.AppendAllText(path, contents, encoding);
        public byte[] ReadAllBytes(string path) => _inner.ReadAllBytes(path);
        public byte[] ReadAllBytesShared(string path) => _inner.ReadAllBytesShared(path);
        public void WriteAllBytes(string path, byte[] content) => _inner.WriteAllBytes(path, content);
        public void Move(string source, string destination) => _inner.Move(source, destination);
        public void MoveWithoutOverwrite(string source, string destination) => _inner.MoveWithoutOverwrite(source, destination);
        public void MoveDirectory(string source, string destination) => _inner.MoveDirectory(source, destination);
        public void DeleteFile(string path) => _inner.DeleteFile(path);
        public void DeleteDirectory(string path, bool recursive) => _inner.DeleteDirectory(path, recursive);
        public void CreateDirectory(string path) => _inner.CreateDirectory(path);
        public string NewTemporaryPath(string prefix, string extension) => _inner.NewTemporaryPath(prefix, extension);
        public IReadOnlyList<string> GetFileSystemEntries(string path) => _inner.GetFileSystemEntries(path);
        public void CreatePrivateDirectory(string path) => _inner.CreatePrivateDirectory(path);
        public Stream OpenExclusive(string path) => _inner.OpenExclusive(path);
        public int ProcessId => _inner.ProcessId;
        public string NewLine => _inner.NewLine;
    }
}
