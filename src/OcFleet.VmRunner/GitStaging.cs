using System.Text.RegularExpressions;

namespace OcFleet.VmRunner;

internal sealed class GitStagingException(string code, string problem)
    : VmRunnerException(code, $"{code}: {problem}");

/// <summary>
/// One exported commit. <see cref="Directory"/> is a private host directory that holds only the
/// Git bundle; disposing the candidate removes it.
/// </summary>
internal sealed record GitCandidate(string Commit, string Tree, string Directory) : IDisposable
{
    public const string BundleName = "candidate.bundle";

    public void Dispose() => System.IO.Directory.Delete(Directory, recursive: true);
}

/// <summary>
/// Exports the pinned commit of a clean checkout as a Git bundle. Every Git process runs without
/// inherited <c>GIT_*</c> variables, system or global configuration, hooks, or a file system monitor.
/// </summary>
internal sealed partial class GitCandidateSource(IProcessPort process) : IGitCandidateSource
{
    private const int ReportedPaths = 10;

    [GeneratedRegex("^([0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.CultureInvariant)]
    private static partial Regex FullObjectName();

    public GitCandidate Export(string workspace, string commit)
    {
        RequireExportable(workspace, commit);
        var tree = Git(workspace, "vm_git_commit", "cannot read the tree of the commit", "rev-parse", "--verify", commit + "^{tree}");
        var candidate = new GitCandidate(commit, tree, System.IO.Directory.CreateTempSubdirectory("oc-fleet-git-").FullName);
        try
        {
            Bundle(workspace, candidate);
            return candidate;
        }
        catch
        {
            candidate.Dispose();
            throw;
        }
    }

    private void RequireExportable(string workspace, string commit)
    {
        if (!FullObjectName().IsMatch(commit))
        {
            throw new GitStagingException("vm_git_commit", "--commit needs a full lowercase hexadecimal commit name");
        }

        if (Git(workspace, "vm_git_unsupported", "the workspace is not a Git checkout", "rev-parse", "--show-prefix").Length > 0)
        {
            throw new GitStagingException("vm_git_unsupported", "the workspace must be the top directory of its checkout");
        }

        RequireCommit(workspace, commit + "^{commit}", commit, "the commit is not a commit in the workspace");
        RequireCommit(workspace, "HEAD", commit, "the workspace HEAD is not the requested commit");
        RequireClean(workspace);
        if (Git(workspace, "vm_git_unsupported", "cannot inspect the repository", "rev-parse", "--is-shallow-repository") != "false")
        {
            throw new GitStagingException("vm_git_unsupported", "a shallow repository cannot be staged");
        }

        var entries = Git(workspace, "vm_git_unsupported", "cannot list the commit", "ls-tree", "-r", "--full-tree", commit);
        if (Array.Exists(entries.Split('\n'), entry => entry.StartsWith("160000 ", StringComparison.Ordinal)))
        {
            throw new GitStagingException("vm_git_unsupported", "a commit with submodules cannot be staged");
        }
    }

    private void RequireCommit(string workspace, string revision, string commit, string problem)
    {
        if (Git(workspace, "vm_git_commit", problem, "rev-parse", "--verify", revision) != commit)
        {
            throw new GitStagingException("vm_git_commit", problem);
        }
    }

    private void RequireClean(string workspace)
    {
        var status = Git(
            workspace,
            "vm_git_dirty",
            "cannot read the workspace status",
            "status",
            "--porcelain",
            "--untracked-files=all",
            "--ignore-submodules=none");
        if (status.Length > 0)
        {
            var paths = status.Split('\n');
            throw new GitStagingException(
                "vm_git_dirty",
                $"the workspace has {paths.Length} uncommitted path(s): {string.Join("; ", paths.Take(ReportedPaths))}");
        }
    }

    private void Bundle(string workspace, GitCandidate candidate)
    {
        var bundle = Path.Combine(candidate.Directory, GitCandidate.BundleName);
        _ = Git(workspace, "vm_git_bundle", "cannot create the bundle", "bundle", "create", bundle, "HEAD");
        var heads = Git(workspace, "vm_git_bundle", "cannot read the bundle", "bundle", "list-heads", bundle);
        if (heads != $"{candidate.Commit} HEAD")
        {
            throw new GitStagingException("vm_git_bundle", "the bundle does not hold exactly the requested commit");
        }
    }

    private string Git(string workspace, string code, string problem, params string[] arguments)
    {
        ProcessResult result = process.Run(new ProcessRequest(
            "git",
            ["-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false", "-c", "core.excludesFile=/dev/null", .. arguments],
            workspace,
            ScrubGitEnvironment: true));
        return result.Succeeded
            ? result.StdOut.TrimEnd()
            : throw new GitStagingException(code, $"{problem} (git exit {result.ExitCode})");
    }
}

/// <summary>
/// Rebuilds the exported commit in the guest and verifies it. No repository code runs before the
/// verification succeeds.
/// </summary>
internal static class GitGuestStaging
{
    private const string Preamble =
        "set -euo pipefail\n"
        + "for name in $(compgen -e); do case \"$name\" in GIT_*) unset \"$name\";; esac; done\n"
        + "export GIT_CONFIG_NOSYSTEM=1 GIT_CONFIG_GLOBAL=/dev/null GIT_NO_REPLACE_OBJECTS=1 GIT_TERMINAL_PROMPT=0\n"
        + "git() { command git -c core.hooksPath=/dev/null -c core.fsmonitor=false -c core.excludesFile=/dev/null \"$@\"; }\n"
        + "bundle=\"$1\"; repo=\"$2\"; commit=\"$3\"; tree=\"$4\"\n";

    public const string CheckoutScript =
        Preamble
        + "if [ -e \"$repo\" ]; then echo 'the guest repository already exists' >&2; exit 1; fi\n"
        + "git clone --quiet --no-checkout --template= \"$bundle\" \"$repo\"\n"
        + "git -C \"$repo\" checkout --quiet --detach \"$commit\"\n";

    public const string VerifyScript =
        Preamble
        + "git -C \"$repo\" fsck --full --no-progress >&2\n"
        + "head=\"$(git -C \"$repo\" rev-parse --verify HEAD)\"\n"
        + "if [ \"$head\" != \"$commit\" ]; then echo 'the guest HEAD differs' >&2; exit 1; fi\n"
        + "actual=\"$(git -C \"$repo\" rev-parse --verify 'HEAD^{tree}')\"\n"
        + "if [ \"$actual\" != \"$tree\" ]; then echo 'the guest tree differs' >&2; exit 1; fi\n"
        + "status=\"$(git -C \"$repo\" status --porcelain --untracked-files=all --ignore-submodules=none)\"\n"
        + "if [ -n \"$status\" ]; then echo \"the guest checkout is not clean: $status\" >&2; exit 1; fi\n"
        + "rm -f \"$bundle\"\n";

    public static void Stage(IVmDriver driver, GitCandidate candidate, string repo)
    {
        var bundleDirectory = repo + "-bundle";
        driver.CopyIn(candidate.Directory, bundleDirectory, []);
        string[] operands = [$"{bundleDirectory}/{GitCandidate.BundleName}", repo, candidate.Commit, candidate.Tree];
        Run(driver, CheckoutScript, operands, "vm_git_checkout", "cannot check out the commit in the guest");
        Run(driver, VerifyScript, operands, "vm_git_mismatch", "the guest checkout does not match the commit");
    }

    private static void Run(IVmDriver driver, string script, string[] operands, string code, string problem)
    {
        ProcessResult result = driver.Execute(new ExecCommand(["bash", "-c", script, "oc-fleet-git", .. operands], "/"));
        if (!result.Succeeded)
        {
            throw new GitStagingException(code, $"{problem} (exit {result.ExitCode}): {SecretRedactor.Redact(result.StdErr.Trim())}");
        }
    }
}
