using System.Security.Cryptography;
using System.Text;
using BoardPrototype.Fixture;

namespace BoardPrototype.Tests;

internal sealed class TestBoardRoot : IDisposable
{
    public TestBoardRoot()
    {
        Root = Path.Combine(
            Path.GetTempPath(),
            "board-prototype-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public void SeedWithFixture()
    {
        var exitCode = Program.Main(["--root", Root]);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"fixture seeding failed with exit code {exitCode}");
        }
    }

    public string DirectorySnapshot() => BoardFileSnapshot.Capture(Root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temporary directory is harmless.
        }
        catch (UnauthorizedAccessException)
        {
            // A leftover temporary directory is harmless.
        }
    }
}

internal static class BoardFileSnapshot
{
    public static string Capture(string root)
    {
        var builder = new StringBuilder();
        foreach (var path in Directory
                     .EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .Where(path => !path.EndsWith("-shm", StringComparison.Ordinal))
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            builder.Append(relative).Append(':').Append(hash).Append('\n');
        }

        return builder.ToString();
    }
}
