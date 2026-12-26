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
/// test runner: non-root privileged execution, git, Node.js with npm, the .NET SDK, and a
/// Chromium-family browser. Commands are assembled from constants only.
/// </summary>
internal static class ProvisionCatalog
{
    public const int Version = 5;

    // The single Node.js requirement (the engines range of the TUI toolkit): the provisioning probe, the
    // install pin, and the pre-launch preflight all derive from these constants.
    public const string RequiredNodeVersion = "26.4.0";
    public const string InstalledNodeVersion = "26.15.1";

    private const string AptPrefix = "export DEBIAN_FRONTEND=noninteractive; apt-get update && apt-get install -y --no-install-recommends ";

    private static readonly System.Version RequiredNode = System.Version.Parse(RequiredNodeVersion);

    // npm health is probed by starting npm (--version) and loading a command (root --global); neither validates
    // the global dependency tree, so an extraneous or invalid global package does not force re-provisioning.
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

    // The isolation agent is a TypeScript file run with type stripping. Distribution builds of Node.js
    // can report a new enough version yet lack TypeScript support (ERR_NO_TYPESCRIPT), so the node
    // step installs the checksum-verified official build into /usr/local, which precedes /usr/bin.
    private const string NodeAction =
        "export DEBIAN_FRONTEND=noninteractive; v=" + InstalledNodeVersion + "; set -e;"
        + " if command -v apt-get >/dev/null 2>&1; then apt-get update && apt-get install -y --no-install-recommends curl ca-certificates xz-utils; fi;"
        + " case \"$(uname -m)\" in aarch64|arm64) a=arm64;; x86_64|amd64) a=x64;; *) echo \"oc-fleet-provision: unsupported architecture\" >&2; exit 1;; esac;"
        + " d=$(mktemp -d); f=node-v$v-linux-$a.tar.xz; u=https://nodejs.org/dist/v$v;"
        + " curl -fsSL \"$u/$f\" -o \"$d/$f\" && curl -fsSL \"$u/SHASUMS256.txt\" -o \"$d/SHASUMS256.txt\""
        + " && (cd \"$d\" && grep \" $f\\$\" SHASUMS256.txt > SUMS && sha256sum -c SUMS)"
        // The bundled npm tree is replaced, not overlaid: extracting a new npm over an older one mixes module
        // versions (for example minipass) and every npm command then fails to load.
        + " && rm -rf /usr/local/lib/node_modules/npm /usr/local/lib/node_modules/corepack /usr/local/include/node"
        + " && tar -xJf \"$d/$f\" -C /usr/local --strip-components=1 --no-same-owner;"
        + " r=$?; rm -rf \"$d\"; exit $r";

    // The isolation proof builds the checkout under test with the SDK pinned by global.json (11.0.100, roll
    // forward to the latest feature band), so any stable 11.0.1xx or newer SDK satisfies the probe.
    private const string DotnetProbe =
        "p=$(command -v dotnet) && case \"$p\" in /*) ;; *) exit 1;; esac"
        + " && v=$(\"$p\" --list-sdks | awk '{ split($1, n, \".\");"
        + " if ($1 !~ /-/ && (n[1] > 11 || (n[1] == 11 && (n[2] > 0 || n[3] >= 100)))) { print $1; exit } }')"
        + " && [ -n \"$v\" ] && echo \"dotnet sdk $v at $p\"";

    // Official SDK archive pinned by version and per-architecture SHA-512, taken from the published release
    // metadata (https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json). The archive is
    // verified before extraction, extracted into a staging directory next to the final location, and moved into
    // place only when complete, so a partial install is never probed. To bump: update the version and both hashes.
    private const string DotnetAction =
        "export DEBIAN_FRONTEND=noninteractive; v=11.0.101; set -e;"
        + " case \"$(uname -m)\" in"
        + " aarch64|arm64) a=arm64; s=cb8d2352cd729ecfdbf77df0f4fcd35304913bf4a6ad446c07a83b88190a51ec95a643372deca51e5d5ae24a7e539f347daefb7f8b3a20daf7c84d7d6847de7e;;"
        + " x86_64|amd64) a=x64; s=295c0ef8402bc44557afca3ec502aae5cff0fd3b0311e3aa617b15b04d5346bec039012c109fc27f116ab4db2b96f3af0846d72b38dfc5fd7d1aa2c0fc2d6c06;;"
        + " *) echo \"oc-fleet-provision: unsupported architecture\" >&2; exit 1;; esac;"
        + " if command -v apt-get >/dev/null 2>&1; then apt-get update && apt-get install -y --no-install-recommends curl ca-certificates tar libicu-dev libssl-dev; fi;"
        + " d=$(mktemp -d); st=; trap 'rm -rf \"$d\" \"$st\"' EXIT;"
        + " f=dotnet-sdk-$v-linux-$a.tar.gz; u=https://builds.dotnet.microsoft.com/dotnet/Sdk/$v/$f;"
        + " curl -fsSL \"$u\" -o \"$d/$f\";"
        + " printf '%s  %s\\n' \"$s\" \"$f\" > \"$d/SUM\"; (cd \"$d\" && sha512sum -c SUM);"
        + " mkdir -p /opt/oc-fleet; chmod 755 /opt/oc-fleet; st=$(mktemp -d /opt/oc-fleet/.dotnet-stage.XXXXXX);"
        + " tar -xzf \"$d/$f\" -C \"$st\" --no-same-owner; chmod 755 \"$st\"; chmod -R go+rX \"$st\";"
        + " rm -rf /opt/oc-fleet/dotnet; mv \"$st\" /opt/oc-fleet/dotnet; st=;"
        + " ln -sfn /opt/oc-fleet/dotnet/dotnet /usr/local/bin/dotnet";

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
            $"Node.js {RequiredNodeVersion} or newer with TypeScript support, npm, and npx at absolute paths",
            Probe(NodeProbe),
            _ => Script(NodeAction)),
        new(
            "dotnet",
            ".NET SDK 11.0.1xx or newer at an absolute path",
            Probe(DotnetProbe),
            _ => Script(DotnetAction)),
        new(
            "browser",
            "a Chromium or Chrome executable is installed",
            Probe(BrowserProbe),
            _ => Script("export DEBIAN_FRONTEND=noninteractive; apt-get update && (apt-get install -y chromium || apt-get install -y chromium-browser)")),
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
        foreach (ProvisionStep step in ProvisionCatalog.Steps)
        {
            DateTimeOffset started = DateTimeOffset.UtcNow;
            ProcessResult probe = driver.Execute(step.Probe);
            if (probe.Succeeded)
            {
                Record(step, "satisfied", step.Probe, probe, started, failure: null);
                output.WriteLine($"[ok] {step.Id}: {Detail(probe, step.Summary)}");
                continue;
            }

            ExecCommand action = step.Action(user);
            if (!apply)
            {
                pending++;
                Record(step, "planned", action, probe, started, failure: null);
                output.WriteLine($"[plan] {step.Id}: missing ({step.Summary}); would run as root: {ShellQuote.Join(action.Arguments)}");
                continue;
            }

            ProcessResult result = driver.ExecuteAsRoot(action);
            if (!result.Succeeded)
            {
                return Fail(step, action, result, started, $"action failed with exit {result.ExitCode}");
            }

            ProcessResult reprobe = driver.Execute(step.Probe);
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
        DateTimeOffset finished = DateTimeOffset.UtcNow;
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
