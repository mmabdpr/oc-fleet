using System.Globalization;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner;

/// <summary>
/// One idempotent provisioning step: a read-only probe that decides whether the
/// guest already satisfies the step, and a root action that makes it so.
/// </summary>
internal sealed record ProvisionStep(
    string Id,
    string Summary,
    ExecCommand Probe,
    Func<string, ExecCommand> Action);

/// <summary>
/// The versioned, ordered catalog of guest prerequisites for the selected VM
/// test runner: non-root privileged execution, git, Node.js with npm, and a
/// Chromium-family browser. Commands are assembled from constants only.
/// </summary>
internal static class ProvisionCatalog
{
    public const int Version = 3;

    private const string AptPrefix = "export DEBIAN_FRONTEND=noninteractive; apt-get update && apt-get install -y --no-install-recommends ";

    private const string NodeProbe =
        "p=$(command -v node) && case \"$p\" in /*) ;; *) exit 1;; esac"
        + " && command -v npm >/dev/null && command -v npx >/dev/null"
        + " && node -e 'const [a,b]=process.versions.node.split(\".\").map(Number);process.exit(a>22||(a===22&&b>=6)?0:1)'"
        + " && t=$(mktemp) && mv \"$t\" \"$t.ts\" && echo 'const x: number = 1; process.exit(x - 1)' > \"$t.ts\""
        + " && { node --experimental-strip-types \"$t.ts\" >/dev/null 2>&1; r=$?; rm -f \"$t.ts\"; [ \"$r\" -eq 0 ]; }"
        + " && echo \"node $(node --version) at $p, npm $(npm --version)\"";

    // The isolation agent is a TypeScript file run with type stripping. Distribution builds of Node.js
    // can report a new enough version yet lack TypeScript support (ERR_NO_TYPESCRIPT), so the node
    // step installs the checksum-verified official build into /usr/local, which precedes /usr/bin.
    private const string NodeAction =
        "export DEBIAN_FRONTEND=noninteractive; v=22.22.1; set -e;"
        + " if command -v apt-get >/dev/null 2>&1; then apt-get update && apt-get install -y --no-install-recommends curl ca-certificates xz-utils; fi;"
        + " case \"$(uname -m)\" in aarch64|arm64) a=arm64;; x86_64|amd64) a=x64;; *) echo \"oc-fleet-provision: unsupported architecture\" >&2; exit 1;; esac;"
        + " d=$(mktemp -d); f=node-v$v-linux-$a.tar.xz; u=https://nodejs.org/dist/v$v;"
        + " curl -fsSL \"$u/$f\" -o \"$d/$f\" && curl -fsSL \"$u/SHASUMS256.txt\" -o \"$d/SHASUMS256.txt\""
        + " && (cd \"$d\" && grep \" $f\\$\" SHASUMS256.txt > SUMS && sha256sum -c SUMS)"
        + " && tar -xJf \"$d/$f\" -C /usr/local --strip-components=1 --no-same-owner;"
        + " r=$?; rm -rf \"$d\"; exit $r";

    // Mirrors the GUI harness browser discovery: explicit overrides first, then
    // the fixed Linux install paths, each accepted only when an absolute path to a regular executable file
    // (the harness predicate). Relative overrides are rejected on both sides because the probe and the
    // harness run from different working directories.
    private const string BrowserProbe =
        "for c in \"$OPENCODE_GUI_BROWSER\" \"$CHROME_PATH\""
        + " /usr/bin/google-chrome /usr/bin/google-chrome-stable /usr/bin/chromium /usr/bin/chromium-browser; do"
        + " case \"$c\" in /*) ;; *) continue;; esac;"
        + " if [ -f \"$c\" ] && [ -x \"$c\" ]; then echo \"$c\"; exit 0; fi; done; exit 1";

    // Installs the privilege tooling first when a minimal guest lacks it, or
    // fails with a specific diagnostic when no package manager is available.
    private const string PrivilegeAction =
        "if ! command -v visudo >/dev/null 2>&1; then"
        + " if command -v apt-get >/dev/null 2>&1; then"
        + " export DEBIAN_FRONTEND=noninteractive; apt-get update && apt-get install -y --no-install-recommends sudo || exit 1;"
        + " else echo 'oc-fleet-provision: visudo is missing and apt-get is unavailable; install the sudo package manually' >&2; exit 1; fi; fi;"
        + " f=/etc/sudoers.d/oc-fleet-test; t=$f.tmp"
        + " && printf '%s ALL=(ALL) NOPASSWD:ALL\\n' \"$1\" > \"$t\""
        + " && chmod 0440 \"$t\" && visudo -cf \"$t\" && mv \"$t\" \"$f\"";

    public static IReadOnlyList<ProvisionStep> Steps { get; } =
    [
        new(
            "privileged-user",
            "non-root guest user can run commands as root without a password",
            new ExecCommand(["id", "-u"], string.Empty, AsRoot: true, TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds, ReadOnlyProbe: true),
            user => Script(PrivilegeAction, user)),
        new(
            "git",
            "git is installed",
            Probe("command -v git >/dev/null && git --version"),
            _ => Script(AptPrefix + "git ca-certificates")),
        new(
            "node",
            "Node.js 22.6 or newer with TypeScript support, npm, and npx at absolute paths",
            Probe(NodeProbe),
            _ => Script(NodeAction)),
        new(
            "browser",
            "a Chromium or Chrome executable is installed",
            Probe(BrowserProbe),
            _ => Script("export DEBIAN_FRONTEND=noninteractive; apt-get update && (apt-get install -y chromium || apt-get install -y chromium-browser)")),
    ];

    private static ExecCommand Probe(string script) =>
        new(["sh", "-c", script], string.Empty, TimeoutMilliseconds: ProcessTimeouts.ProbeMilliseconds, ReadOnlyProbe: true);

    private static ExecCommand Script(string script, params string[] arguments) =>
        new(["sh", "-c", script, "oc-fleet-provision", .. arguments], string.Empty);
}

/// <summary>
/// Plans or applies the provisioning catalog against an already gated driver.
/// Probes run as the guest test user; actions run as root through the driver's
/// root port. Every step is audited and a failed step stops the run.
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

    public int Run(bool apply)
    {
        var user = ResolveUser();
        output.WriteLine(
            $"provision {(apply ? "apply" : "plan")}: selected VM '{vm}', guest user '{user}', catalog v{ProvisionCatalog.Version.ToString(CultureInfo.InvariantCulture)}");
        var pending = 0;
        foreach (var step in ProvisionCatalog.Steps)
        {
            var started = DateTimeOffset.UtcNow;
            var probe = driver.Execute(step.Probe);
            if (probe.Succeeded)
            {
                Record(step, "satisfied", step.Probe, probe, started, failure: null);
                output.WriteLine($"[ok] {step.Id}: {Detail(probe, step.Summary)}");
                continue;
            }

            var action = step.Action(user);
            if (!apply)
            {
                pending++;
                Record(step, "planned", action, probe, started, failure: null);
                output.WriteLine($"[plan] {step.Id}: missing ({step.Summary}); would run as root: {ShellQuote.Join(action.Arguments)}");
                continue;
            }

            var result = driver.ExecuteAsRoot(action);
            if (!result.Succeeded)
            {
                return Fail(step, action, result, started, $"action failed with exit {result.ExitCode}");
            }

            var reprobe = driver.Execute(step.Probe);
            if (!reprobe.Succeeded)
            {
                return Fail(step, step.Probe, reprobe, started, "re-probe still fails after the action");
            }

            Record(step, "installed", action, result, started, failure: null);
            output.WriteLine($"[done] {step.Id}: {Detail(reprobe, step.Summary)}");
        }

        output.WriteLine(apply
            ? "provision apply: all steps satisfied"
            : $"provision plan: {pending.ToString(CultureInfo.InvariantCulture)} step(s) would run; re-run with --apply to change the guest");
        return 0;
    }

    private string ResolveUser()
    {
        var result = driver.Execute(new ExecCommand(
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

    private int Fail(ProvisionStep step, ExecCommand command, ProcessResult result, DateTimeOffset started, string failure)
    {
        Record(step, "failed", command, result, started, failure);
        error.WriteLine($"oc-fleet-vm: provision step '{step.Id}' failed: {failure}");
        return 1;
    }

    private void Record(
        ProvisionStep step,
        string outcome,
        ExecCommand command,
        ProcessResult result,
        DateTimeOffset started,
        string? failure)
    {
        var finished = DateTimeOffset.UtcNow;
        audit.Append(new AuditRecord(
            finished.ToString("O", CultureInfo.InvariantCulture),
            runId,
            vm,
            "provision",
            $"{step.Id}:{outcome}",
            SecretRedactor.Redact(ShellQuote.Join(command.Arguments)),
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
