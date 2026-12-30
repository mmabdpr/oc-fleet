using System.Globalization;
using System.Text;

namespace OcFleet.VmRunner.ReapProbe;

internal enum OwnershipState
{
    Own,
    Path,
    Foreign,
    None,
    Gone,
    Error,
}

internal interface IProbePathResolver
{
    string? Resolve(string absolutePath);
}

internal sealed class SystemPathResolver(Func<string, string?>? resolveLink = null) : IProbePathResolver
{
    private readonly Func<string, string?> _resolveLink = resolveLink ?? ResolveLinkTarget;

    public string? Resolve(string absolutePath) => ResolvePath(absolutePath, 0);

    private string? ResolvePath(string path, int depth)
    {
        if (depth > 40)
        {
            return null;
        }

        string normalized = Path.GetFullPath(path);
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "/";
        for (int index = 0; index < segments.Length; index++)
        {
            current = Path.Combine(current, segments[index]);
            string? target;
            try
            {
                target = _resolveLink(current);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                target = null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            if (target is not null)
            {
                string remaining = index + 1 < segments.Length
                    ? string.Join('/', segments[(index + 1)..])
                    : string.Empty;
                string combined = remaining.Length == 0 ? target : Path.Combine(target, remaining);
                return ResolvePath(combined, depth + 1);
            }
        }

        return current;
    }

    private static string? ResolveLinkTarget(string path) =>
        File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName;
}

internal static class ProcessOwnershipProbe
{
    internal const string MarkerPrefix = "OC_FLEET_UI_ISOLATION_RUN=";
    private const string PrivateTmp = "/private/tmp";
    private const string Tmp = "/tmp";

    internal static int Run(
        TextReader input,
        TextWriter output,
        string? marker,
        string? temp,
        string? guest,
        IProcessMetadataAdapter metadata,
        IProbePathResolver? pathResolver = null)
    {
        if (string.IsNullOrEmpty(marker) || string.IsNullOrEmpty(temp) || string.IsNullOrEmpty(guest))
        {
            return 2;
        }

        IProbePathResolver resolver = pathResolver ?? new SystemPathResolver();
        try
        {
            return RunLines(input, output, marker, temp, guest, metadata, resolver);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidOperationException)
        {
            return 2;
        }
    }

    private static int RunLines(
        TextReader input,
        TextWriter output,
        string marker,
        string temp,
        string guest,
        IProcessMetadataAdapter metadata,
        IProbePathResolver resolver)
    {
        var results = new List<string>();
        while (true)
        {
            string? line = input.ReadLine();
            if (line is null)
            {
                break;
            }

            string trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (!TryParsePid(trimmed, out int pid))
            {
                return 2;
            }

            OwnershipState state = Classify(pid, marker, temp, guest, metadata, resolver);
            if (state == OwnershipState.Error)
            {
                return 2;
            }

            results.Add(pid.ToString(CultureInfo.InvariantCulture) + " " + StateName(state));
        }

        WriteResults(output, results);
        return 0;
    }

    private static bool TryParsePid(string trimmed, out int pid) =>
        int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0;

    private static void WriteResults(TextWriter output, List<string> results)
    {
        output.Write(results.Count == 0 ? string.Empty : string.Join('\n', results) + "\n");
    }

    internal static OwnershipState Classify(
        int pid,
        string marker,
        string temp,
        string guest,
        IProcessMetadataAdapter metadata,
        IProbePathResolver pathResolver)
    {
        ProcessMetadataRead environment = metadata.ReadEnvironment(pid);
        if (environment.State == ProcessMetadataState.Gone)
        {
            return OwnershipState.Gone;
        }

        if (environment.State == ProcessMetadataState.Error)
        {
            return OwnershipState.Error;
        }

        if (!TrySplitNul(environment.Data!, out List<string> environmentEntries))
        {
            return OwnershipState.Error;
        }

        OwnershipState environmentState = ClassifyEnvironment(environmentEntries, marker);
        if (environmentState != OwnershipState.None)
        {
            return environmentState;
        }

        ProcessMetadataRead arguments = metadata.ReadArguments(pid);
        if (arguments.State == ProcessMetadataState.Gone)
        {
            return OwnershipState.Gone;
        }

        if (arguments.State == ProcessMetadataState.Error)
        {
            return OwnershipState.Error;
        }

        if (!TrySplitNul(arguments.Data!, out List<string> argumentEntries))
        {
            return OwnershipState.Error;
        }

        return MatchesArguments(argumentEntries, temp, guest, pathResolver) ? OwnershipState.Path : OwnershipState.None;
    }

    internal static OwnershipState ClassifyEnvironment(IReadOnlyList<string> entries, string marker)
    {
        int count = 0;
        bool exact = false;
        foreach (string entry in entries)
        {
            if (!entry.StartsWith(MarkerPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            count++;
            if (entry == marker)
            {
                exact = true;
            }
        }

        if (count > 1)
        {
            return OwnershipState.Foreign;
        }

        if (count == 1)
        {
            return exact ? OwnershipState.Own : OwnershipState.Foreign;
        }

        return OwnershipState.None;
    }

    internal static bool TrySplitNul(byte[] data, out List<string> entries)
    {
        entries = [];
        if (data.Length == 0)
        {
            return true;
        }

        if (data[^1] != 0)
        {
            return false;
        }

        int start = 0;
        for (int index = 0; index < data.Length; index++)
        {
            if (data[index] != 0)
            {
                continue;
            }

            if (index > start)
            {
                entries.Add(Encoding.UTF8.GetString(data, start, index - start));
            }

            start = index + 1;
        }

        return true;
    }

    internal static bool MatchesArguments(
        IReadOnlyList<string> arguments,
        string temp,
        string guest,
        IProbePathResolver pathResolver)
    {
        string? tempResolved = ResolveComparablePath(temp, pathResolver);
        string? guestResolved = ResolveComparablePath(guest, pathResolver);
        if (tempResolved is null && guestResolved is null)
        {
            return false;
        }

        bool optionsAllowed = true;
        foreach (string argument in arguments)
        {
            if (optionsAllowed && argument == "--")
            {
                optionsAllowed = false;
                continue;
            }

            if (optionsAllowed
                && TryExtractOptionValue(argument, out string optionValue)
                && MatchesResolvedPath(optionValue, tempResolved, guestResolved, pathResolver))
            {
                return true;
            }

            if (MatchesResolvedPath(argument, tempResolved, guestResolved, pathResolver))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool TryExtractOptionValue(string argument, out string value)
    {
        value = string.Empty;
        if (!argument.StartsWith("--", StringComparison.Ordinal))
        {
            return false;
        }

        int equals = argument.IndexOf('=', 2);
        if (equals <= 2)
        {
            return false;
        }

        if (!char.IsAsciiLetterOrDigit(argument[2]))
        {
            return false;
        }

        for (int index = 3; index < equals; index++)
        {
            char current = argument[index];
            if (!char.IsAsciiLetterOrDigit(current) && current != '-' && current != '_')
            {
                return false;
            }
        }

        value = argument[(equals + 1)..];
        return true;
    }

    internal static bool TryValidateAbsolutePath(string path, out string normalized)
    {
        normalized = string.Empty;
        if (path.Length == 0 || path[0] != '/')
        {
            return false;
        }

        if (path.Any(char.IsControl))
        {
            return false;
        }

        string trimmed = path.Length > 1 ? path.TrimEnd('/') : path;
        if (trimmed.Length == 0)
        {
            return false;
        }

        if (Array.Exists(trimmed[1..].Split('/'), segment => segment.Length == 0 || segment is "." or ".."))
        {
            return false;
        }

        normalized = trimmed;
        return true;
    }

    internal static string StateName(OwnershipState state) =>
        state switch
        {
            OwnershipState.Own => "own",
            OwnershipState.Path => "path",
            OwnershipState.Foreign => "foreign",
            OwnershipState.None => "none",
            OwnershipState.Gone => "gone",
            _ => "error",
        };

    private static string? ResolveComparablePath(string path, IProbePathResolver pathResolver)
    {
        if (!TryValidateAbsolutePath(path, out string normalized))
        {
            return null;
        }

        string? resolved = pathResolver.Resolve(normalized);
        if (resolved is null)
        {
            return null;
        }

        return ApplyTmpAlias(resolved);
    }

    private static string ApplyTmpAlias(string path)
    {
        if (path == PrivateTmp)
        {
            return Tmp;
        }

        if (path.StartsWith(PrivateTmp + "/", StringComparison.Ordinal))
        {
            return Tmp + path[PrivateTmp.Length..];
        }

        return path;
    }

    private static bool MatchesResolvedPath(
        string candidate,
        string? tempResolved,
        string? guestResolved,
        IProbePathResolver pathResolver)
    {
        string? resolved = ResolveComparablePath(candidate, pathResolver);
        if (resolved is null)
        {
            return false;
        }

        if (tempResolved is not null && IsSameOrDescendant(resolved, tempResolved))
        {
            return true;
        }

        if (guestResolved is not null && IsSameOrDescendant(resolved, guestResolved))
        {
            return true;
        }

        return false;
    }

    private static bool IsSameOrDescendant(string candidate, string root)
    {
        if (candidate == root)
        {
            return true;
        }

        return candidate.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal);
    }
}
