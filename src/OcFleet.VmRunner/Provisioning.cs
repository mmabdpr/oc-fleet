using System.Globalization;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner;

/// <summary>
/// One read-only provisioning probe that checks whether the running clone satisfies
/// a guest prerequisite. Probes never change the guest.
/// </summary>
internal sealed record ProvisionStep(string Id, string Summary, ExecCommand Probe);

/// <summary>
/// The versioned, ordered catalog of read-only guest prerequisite probes for the selected
/// clone: non-root sudo, git, Node.js with npm and type stripping, the .NET SDK,
/// Chrome with Playwright, and xcodegen. Commands are assembled from constants only.
/// </summary>
internal static class ProvisionCatalog
{
    public const int Version = 7;
    public const string RequiredNodeVersion = "26.4.0";
    public const string RequiredDotnetVersion = "11.0.101";

    private static readonly System.Version RequiredNode = System.Version.Parse(RequiredNodeVersion);

    private static readonly string NodeProbe =
        "p=$(command -v node) && case \"$p\" in /*) ;; *) exit 1;; esac"
        + " && command -v npm >/dev/null && command -v npx >/dev/null"
        + " && npm --version >/dev/null 2>&1 && npm root --global >/dev/null 2>&1"
        + " && node -e 'const [a,b]=process.versions.node.split(\".\").map(Number);process.exit(a>"
        + RequiredNode.Major.ToString(CultureInfo.InvariantCulture)
        + "||(a==="
        + RequiredNode.Major.ToString(CultureInfo.InvariantCulture)
        + "&&b>="
        + RequiredNode.Minor.ToString(CultureInfo.InvariantCulture)
        + ")?0:1)'"
        + " && t=$(mktemp) && mv \"$t\" \"$t.ts\" && echo 'const x: number = 1; process.exit(x - 1)' > \"$t.ts\""
        + " && { node --experimental-strip-types \"$t.ts\" >/dev/null 2>&1; r=$?; rm -f \"$t.ts\"; [ \"$r\" -eq 0 ]; }"
        + " && echo \"node $(node --version) at $p, npm $(npm --version)\"";

    private const string DotnetProbe =
        "p=$(command -v dotnet) && case \"$p\" in /*) ;; *) exit 1;; esac"
        + " && v=$(\"$p\" --list-sdks | awk -v r=" + RequiredDotnetVersion + " '$1 == r { print $1; exit }')"
        + " && [ -n \"$v\" ] && echo \"dotnet sdk $v at $p\"";

    private const string BrowserProbe =
        "b=; for c in \"$OPENCODE_GUI_BROWSER\" \"$CHROME_PATH\""
        + " \"/Applications/Google Chrome Dev.app/Contents/MacOS/Google Chrome Dev\""
        + " \"/Applications/Google Chrome.app/Contents/MacOS/Google Chrome\""
        + " \"/Applications/Chromium.app/Contents/MacOS/Chromium\""
        + " /usr/bin/google-chrome /usr/bin/google-chrome-stable /usr/bin/chromium /usr/bin/chromium-browser; do"
        + " case \"$c\" in /*) ;; *) continue;; esac;"
        + " if [ -f \"$c\" ] && [ -x \"$c\" ]; then b=\"$c\"; break; fi; done;"
        + " [ -n \"$b\" ] || exit 1;"
        + " r=$(npm root --global 2>/dev/null) || exit 1;"
        + " if [ -d \"$r/playwright\" ]; then echo \"chrome $b, playwright $r/playwright\"; else exit 1; fi";

    public static IReadOnlyList<ProvisionStep> Steps { get; } =
    [
        new(
            "non-root-sudo",
            "non-root guest user can run commands as root without a password",
            Probe("test \"$(id -u)\" != 0 && sudo -n true && echo \"non-root $(id -un) with passwordless sudo\"")),
        new(
            "git",
            "git is installed",
            Probe("command -v git >/dev/null && git --version")),
        new(
            "node",
            $"Node.js {RequiredNodeVersion} or newer with TypeScript support, npm, and npx at absolute paths",
            Probe(NodeProbe)),
        new(
            "dotnet",
            $".NET SDK {RequiredDotnetVersion} at an absolute path",
            Probe(DotnetProbe)),
        new(
            "browser",
            "Chrome and Playwright are installed",
            Probe(BrowserProbe)),
        new(
            "xcodegen",
            "xcodegen is installed",
            Probe("command -v xcodegen >/dev/null && xcodegen --version")),
    ];

    /// <summary>
    /// True when the output of <c>node --version</c> (for example <c>v26.15.1</c>) names a release at or
    /// above the required one; anything unparseable does not satisfy it.
    /// </summary>
    public static bool NodeSatisfies(string reportedVersion)
    {
        var text = reportedVersion.Trim().TrimStart('v');
        char[] separators = ['-', '+'];
        var core = text.Split(separators)[0];
        return System.Version.TryParse(core, out System.Version? parsed)
            && parsed >= new System.Version(RequiredNode.Major, RequiredNode.Minor);
    }

    private static ExecCommand Probe(string script) =>
        new(["sh", "-c", script], string.Empty, TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds, ReadOnlyProbe: true);
}

/// <summary>
/// Probes the guest prerequisites against an already gated, running clone. Probes are
/// read-only and never change the guest. Every step is audited and a missing step fails the probe.
/// </summary>
internal sealed partial class GuestProvisioner(
    IVmDriver driver,
    IAuditLog audit,
    string vm,
    string runId,
    TextWriter output,
    TextWriter error)
{
    [GeneratedRegex("^[a-z_][a-z0-9_-]{0,31}$", RegexOptions.CultureInvariant)]
    private static partial Regex UserName();

    public int Run()
    {
        var user = ResolveUser();
        output.WriteLine(
            $"provision: selected clone '{vm}', guest user '{user}', catalog v{ProvisionCatalog.Version.ToString(CultureInfo.InvariantCulture)}");
        var missing = 0;
        foreach (ProvisionStep step in ProvisionCatalog.Steps)
        {
            DateTimeOffset started = DateTimeOffset.UtcNow;
            ProcessResult probe = driver.Execute(step.Probe);
            if (probe.Succeeded)
            {
                Record(step, "satisfied", probe, started, failure: null);
                output.WriteLine($"[ok] {step.Id}: {Detail(probe, step.Summary)}");
                continue;
            }

            missing++;
            var failure = $"probe failed with exit {probe.ExitCode.ToString(CultureInfo.InvariantCulture)}";
            Record(step, "missing", probe, started, failure);
            output.WriteLine($"[missing] {step.Id}: {step.Summary}");
        }

        if (missing == 0)
        {
            output.WriteLine("provision: all steps satisfied");
            return 0;
        }

        error.WriteLine(
            $"oc-fleet-vm: provision found {missing.ToString(CultureInfo.InvariantCulture)} missing step(s); no guest changes were made");
        return 1;
    }

    private string ResolveUser()
    {
        ProcessResult result = driver.Execute(new ExecCommand(
            ["id", "-un"],
            string.Empty,
            TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds,
            ReadOnlyProbe: true));
        var user = result.StdOut.Trim();
        if (!result.Succeeded || !UserName().IsMatch(user) || user == "root")
        {
            throw new DriverUnavailableException("the guest test user must be a non-root account");
        }

        return user;
    }

    private void Record(
        ProvisionStep step,
        string outcome,
        ProcessResult result,
        DateTimeOffset started,
        string? failure)
    {
        DateTimeOffset finished = DateTimeOffset.UtcNow;
        audit.Append(new AuditRecord(
            finished.ToString("O", CultureInfo.InvariantCulture),
            runId,
            vm,
            "provision",
            $"{step.Id}:{outcome}",
            SecretRedactor.Redact(ShellQuote.Join(step.Probe.Arguments)),
            result.ExitCode,
            (long)(finished - started).TotalMilliseconds,
            SecretRedactor.Redact((result.StdOut + result.StdErr).Trim()),
            failure));
    }

    private static string Detail(ProcessResult probe, string fallback)
    {
        var line = probe.StdOut.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        return line ?? fallback;
    }
}
