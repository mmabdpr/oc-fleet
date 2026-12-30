using System.Text;

namespace OcFleet.VmRunner.Tests;

/// <summary>Real Git repositories built without ambient configuration.</summary>
internal sealed class GitCheckout : IDisposable
{
    private readonly TestWorkspace _workspace = new();

    public GitCheckout()
    {
        Root = _workspace.PathFor("source");
        Directory.CreateDirectory(Root);
        Git(Root, "init", "--quiet", "--initial-branch=main");
        Write("tracked.txt", "one\n");
        Commit("first");
        Write("tracked.txt", "two\n");
        Commit("second");
    }

    public string Root { get; }

    public string Head => Git(Root, "rev-parse", "HEAD");

    public string Tree => Git(Root, "rev-parse", "HEAD^{tree}");

    public string PathFor(string relative) => _workspace.PathFor(relative);

    public void Write(string name, string content) => File.WriteAllText(Path.Combine(Root, name), content);

    public void Commit(string message)
    {
        Git(Root, "add", "--all");
        Git(Root, "-c", "user.name=fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", message);
    }

    public static string Git(string directory, params string[] arguments)
    {
        ProcessResult result = new SystemProcessPort().Run(new ProcessRequest("git", arguments, directory, ScrubGitEnvironment: true));
        return result.Succeeded ? result.StdOut.TrimEnd() : throw new InvalidOperationException(result.StdErr);
    }

    public static ProcessResult Bash(string script, params string[] operands) =>
        new SystemProcessPort().Run(new ProcessRequest("bash", ["-c", script, "oc-fleet-git", .. operands], Path.GetTempPath()));

    public void Dispose() => _workspace.Dispose();
}

public sealed class GitStagingTests
{
    private static GitCandidateSource Source() => new(new SystemProcessPort());

    private static string[] GuestOperands(GitCheckout checkout, GitCandidate candidate)
    {
        var repo = checkout.PathFor("guest/repo");
        Directory.CreateDirectory(repo + "-bundle");
        var bundle = Path.Combine(repo + "-bundle", GitCandidate.BundleName);
        File.Copy(Path.Combine(candidate.Directory, GitCandidate.BundleName), bundle);
        return [bundle, repo, candidate.Commit, candidate.Tree];
    }

    // Test kind: true external-boundary integration test (real Git and bash).
    [Fact]
    public void TheExportedBundleStagesTheSameCommitAndTreeInTheGuest()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var checkout = new GitCheckout();
        using GitCandidate candidate = Source().Export(checkout.Root, checkout.Head);
        var operands = GuestOperands(checkout, candidate);
        var driver = new FakeVmDriver
        {
            ExecuteHandler = command => GitCheckout.Bash(command.Arguments[2], [.. command.Arguments.Skip(4)]),
        };

        // Act
        GitGuestStaging.Stage(driver, candidate, operands[1]);

        // Assert
        Assert.Equal(
            (checkout.Head, checkout.Tree, "two\n", "first", false),
            (GitCheckout.Git(operands[1], "rev-parse", "HEAD"),
                GitCheckout.Git(operands[1], "rev-parse", "HEAD^{tree}"),
                File.ReadAllText(Path.Combine(operands[1], "tracked.txt")),
                GitCheckout.Git(operands[1], "log", "-1", "--format=%s", "HEAD~1"),
                File.Exists(operands[0])));
    }

    // Test kind: true external-boundary integration test of the guest verification script.
    [Theory]
    [InlineData("wrong-commit", "HEAD differs")]
    [InlineData("wrong-tree", "tree differs")]
    [InlineData("dirty", "not clean")]
    public void TheGuestVerificationRejectsADifferentCheckout(string defect, string problem)
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var checkout = new GitCheckout();
        using GitCandidate candidate = Source().Export(checkout.Root, checkout.Head);
        var operands = GuestOperands(checkout, candidate);
        _ = GitCheckout.Bash(GitGuestStaging.CheckoutScript, operands);
        if (defect == "dirty")
        {
            File.WriteAllText(Path.Combine(operands[1], "tracked.txt"), "changed\n");
        }

        operands[2] = defect == "wrong-commit" ? new string('0', 40) : operands[2];
        operands[3] = defect == "wrong-tree" ? new string('0', 40) : operands[3];

        // Act
        ProcessResult result = GitCheckout.Bash(GitGuestStaging.VerifyScript, operands);

        // Assert
        Assert.Equal((1, true), (result.ExitCode, result.StdErr.Contains(problem, StringComparison.Ordinal)));
    }

    // Test kind: true external-boundary integration test of the guest checkout script.
    [Fact]
    public void TheGuestCheckoutRefusesAnExistingRepository()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var checkout = new GitCheckout();
        using GitCandidate candidate = Source().Export(checkout.Root, checkout.Head);
        var operands = GuestOperands(checkout, candidate);
        Directory.CreateDirectory(operands[1]);

        // Act
        ProcessResult result = GitCheckout.Bash(GitGuestStaging.CheckoutScript, operands);

        // Assert
        Assert.Equal((1, true), (result.ExitCode, result.StdErr.Contains("already exists", StringComparison.Ordinal)));
    }

    private static (string Workspace, string Commit) Arrange(GitCheckout checkout, string defect)
    {
        var head = checkout.Head;
        switch (defect)
        {
            case "staged":
                checkout.Write("tracked.txt", "staged\n");
                GitCheckout.Git(checkout.Root, "add", "tracked.txt");
                break;
            case "untracked":
                checkout.Write("extra.txt", "extra\n");
                break;
            case "missing":
                return (checkout.Root, new string('0', 40));
            case "abbreviated":
                return (checkout.Root, head[..12]);
            case "not-head":
                return (checkout.Root, GitCheckout.Git(checkout.Root, "rev-parse", "HEAD~1"));
            case "shallow":
                var shallow = checkout.PathFor("shallow");
                GitCheckout.Git(checkout.Root, "clone", "--quiet", "--depth", "1", new Uri(checkout.Root).AbsoluteUri, shallow);
                return (shallow, head);
            case "submodule":
                GitCheckout.Git(checkout.Root, "update-index", "--add", "--cacheinfo", $"160000,{head},module");
                Directory.CreateDirectory(Path.Combine(checkout.Root, "module"));
                GitCheckout.Git(checkout.Root, "-c", "user.name=fixture", "-c", "user.email=fixture@example.invalid", "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "module");
                return (checkout.Root, checkout.Head);
            case "subdirectory":
                var nested = Path.Combine(checkout.Root, "nested");
                Directory.CreateDirectory(nested);
                return (nested, head);
            default:
                var plain = checkout.PathFor("plain");
                Directory.CreateDirectory(plain);
                return (plain, head);
        }

        return (checkout.Root, head);
    }

    // Test kind: true external-boundary integration test (real Git).
    [Theory]
    [InlineData("staged", "vm_git_dirty")]
    [InlineData("untracked", "vm_git_dirty")]
    [InlineData("missing", "vm_git_commit")]
    [InlineData("abbreviated", "vm_git_commit")]
    [InlineData("not-head", "vm_git_commit")]
    [InlineData("shallow", "vm_git_unsupported")]
    [InlineData("submodule", "vm_git_unsupported")]
    [InlineData("subdirectory", "vm_git_unsupported")]
    [InlineData("plain", "vm_git_unsupported")]
    public void ExportRejectsACheckoutThatCannotBePinned(string defect, string code)
    {
        // Arrange
        using var checkout = new GitCheckout();
        (string workspace, string commit) = Arrange(checkout, defect);

        // Act
        Exception? rejection = Record.Exception(() => Source().Export(workspace, commit).Dispose());

        // Assert
        Assert.Equal(code, Assert.IsType<GitStagingException>(rejection).Code);
    }

    // Test kind: contract test of the codes for failed or inconsistent Git commands.
    [Theory]
    [InlineData("status", 1, "", "vm_git_dirty")]
    [InlineData("--is-shallow-repository", 1, "", "vm_git_unsupported")]
    [InlineData("ls-tree", 1, "", "vm_git_unsupported")]
    [InlineData("create", 1, "", "vm_git_bundle")]
    [InlineData("list-heads", 1, "", "vm_git_bundle")]
    [InlineData("list-heads", 0, "cccc HEAD", "vm_git_bundle")]
    public void ExportFailsClosedAndLeavesNoDirectoryBehind(string command, int exit, string reply, string code)
    {
        // Arrange
        var commit = new string('a', 40);
        var process = new FakeProcessPort();
        process.RunHandler = request =>
        {
            if (request.Arguments.Contains(command))
            {
                return new ProcessResult(exit, Encoding.UTF8.GetBytes(reply), []);
            }

            var text = request.Arguments switch
            {
                _ when request.Arguments.Contains("--show-prefix") || request.Arguments.Contains("status") || request.Arguments.Contains("ls-tree") => string.Empty,
                _ when request.Arguments.Contains("--is-shallow-repository") => "false",
                _ => commit,
            };
            return new ProcessResult(0, Encoding.UTF8.GetBytes(text), []);
        };

        // Act
        Exception? rejection = Record.Exception(() => new GitCandidateSource(process).Export(Path.GetTempPath(), commit));

        // Assert
        var bundle = process.Requests.Find(request => request.Arguments.Contains("create"))?.Arguments[^2];
        Assert.Equal(
            (code, false, true),
            (Assert.IsType<GitStagingException>(rejection).Code,
                bundle is not null && Directory.Exists(Path.GetDirectoryName(bundle)),
                process.Requests.TrueForAll(request => request.ScrubGitEnvironment)));
    }

    // Test kind: collaboration test between the runner and its optional candidate source port.
    [Fact]
    public void ARunnerWithoutACandidateSourceRefusesAPinnedRunBeforeBoot()
    {
        // Arrange
        using var workspace = new TestWorkspace();
        var driver = new FakeVmDriver();
        var service = new VmRunnerService(
            new PolicyGuard(new FakePolicyStore(PolicyResult.Success(new VmPolicy("tart", "selected-vm", "ui-test-base", ["selected-vm", "a", "b"])))),
            (_, _, _, _) => driver,
            _ => new FakeAuditLog(),
            new FakeRunLock(),
            new FakeRunIdSource(),
            new FakeWaiter(),
            TextWriter.Null,
            TextWriter.Null);
        var request = new VmRunRequest(
            workspace.Root, workspace.Root, "e2e", workspace.PathFor("artifacts"), "/tmp/guest", false, false, string.Empty, false, new string('a', 40));

        // Act
        Exception? rejection = Record.Exception(() => service.Run(request));

        // Assert
        Assert.Equal(("vm_git_commit", 0), (Assert.IsType<GitStagingException>(rejection).Code, driver.Operations.Count));
    }
}

/// <summary>These tests change process-wide environment variables, so they run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
[Collection(Name)]
public sealed class AmbientGitEnvironmentTests
{
    private const string Name = "ambient git environment";

    private sealed class AmbientVariables : IDisposable
    {
        public static readonly string[] Names = ["GIT_CONFIG_GLOBAL", "GIT_CONFIG_NOSYSTEM", "GIT_DIR", "GIT_INDEX_FILE", "GIT_NO_REPLACE_OBJECTS", "GIT_OBJECT_DIRECTORY", "GIT_TERMINAL_PROMPT", "GIT_WORK_TREE"];
        private readonly Dictionary<string, string?> _previous = new(StringComparer.Ordinal);

        public AmbientVariables(string value, params string[] names)
        {
            foreach (var name in names.Length > 0 ? names : Names)
            {
                _previous[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        public void Dispose()
        {
            foreach (KeyValuePair<string, string?> pair in _previous)
            {
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            }
        }
    }

    // Test kind: true external-boundary integration test (real Git processes).
    [Fact]
    public void AmbientGitVariablesCannotRedirectTheExport()
    {
        // Arrange
        using var checkout = new GitCheckout();
        var head = checkout.Head;
        using var ambient = new AmbientVariables(checkout.PathFor("elsewhere"));

        // Act
        using GitCandidate candidate = new GitCandidateSource(new SystemProcessPort()).Export(checkout.Root, head);

        // Assert
        Assert.Equal(head, candidate.Commit);
    }

    // Test kind: true external-boundary integration test (real Git reading a default global ignore file).
    [Fact]
    public void AGlobalIgnoreFileCannotHideAnUntrackedFileFromTheExport()
    {
        // Arrange
        using var checkout = new GitCheckout();
        var head = checkout.Head;
        using var ambient = new AmbientVariables(GlobalIgnore(checkout, "extra.txt"), "XDG_CONFIG_HOME");
        checkout.Write("extra.txt", "extra\n");

        // Act
        Exception? rejection = Record.Exception(() => new GitCandidateSource(new SystemProcessPort()).Export(checkout.Root, head).Dispose());

        // Assert
        Assert.Equal("vm_git_dirty", Assert.IsType<GitStagingException>(rejection).Code);
    }

    // Test kind: true external-boundary integration test of the guest verification script.
    [Fact]
    public void AGlobalIgnoreFileCannotHideAnUntrackedFileFromTheGuestVerification()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var checkout = new GitCheckout();
        using GitCandidate candidate = new GitCandidateSource(new SystemProcessPort()).Export(checkout.Root, checkout.Head);
        var repo = checkout.PathFor("guest");
        string[] operands = [Path.Combine(candidate.Directory, GitCandidate.BundleName), repo, candidate.Commit, candidate.Tree];
        _ = GitCheckout.Bash(GitGuestStaging.CheckoutScript, operands);
        using var ambient = new AmbientVariables(GlobalIgnore(checkout, "extra.txt"), "XDG_CONFIG_HOME");
        File.WriteAllText(Path.Combine(repo, "extra.txt"), "extra\n");

        // Act
        ProcessResult result = GitCheckout.Bash(GitGuestStaging.VerifyScript, operands);

        // Assert
        Assert.Equal((1, true), (result.ExitCode, result.StdErr.Contains("not clean", StringComparison.Ordinal)));
    }

    private static string GlobalIgnore(GitCheckout checkout, string pattern)
    {
        var home = checkout.PathFor("config-home");
        Directory.CreateDirectory(Path.Combine(home, "git"));
        File.WriteAllText(Path.Combine(home, "git", "ignore"), pattern + "\n");
        return home;
    }

    // Test kind: true external-boundary integration test of the process adapter.
    [Theory]
    [InlineData(true, "GIT_CONFIG_GLOBAL=/dev/null,GIT_CONFIG_NOSYSTEM=1,GIT_NO_REPLACE_OBJECTS=1,GIT_TERMINAL_PROMPT=0")]
    [InlineData(false, "GIT_CONFIG_GLOBAL=ambient,GIT_CONFIG_NOSYSTEM=ambient,GIT_DIR=ambient,GIT_INDEX_FILE=ambient,GIT_NO_REPLACE_OBJECTS=ambient,GIT_OBJECT_DIRECTORY=ambient,GIT_TERMINAL_PROMPT=ambient,GIT_WORK_TREE=ambient")]
    public void TheProcessAdapterReplacesGitVariablesOnlyWhenAsked(bool scrub, string expected)
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var ambient = new AmbientVariables("ambient");
        var request = new ProcessRequest("env", [], Path.GetTempPath(), ScrubGitEnvironment: scrub);

        // Act
        ProcessResult result = new SystemProcessPort().Run(request);

        // Assert
        var seen = result.StdOut.Split('\n')
            .Where(line => Array.Exists(AmbientVariables.Names, name => line.StartsWith(name + "=", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal);
        Assert.Equal(expected, string.Join(',', seen));
    }
}
