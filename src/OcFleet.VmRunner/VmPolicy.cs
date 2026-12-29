using System.Text.Json;
using System.Text.RegularExpressions;

namespace OcFleet.VmRunner;

internal static partial class VmPolicyParser
{
    internal const int AllowlistCount = 3;
    internal const string MacBaseVm = "ui-test-base";
    internal const string UbuntuBaseVm = "ui-test-base-ubuntu-26.04";

    internal static bool IsReservedBase(string name) =>
        string.Equals(name, MacBaseVm, StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, UbuntuBaseVm, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeCloneName();

    public static PolicyResult Parse(string json)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException error)
        {
            return PolicyResult.Denied($"VM policy is not valid JSON: {error.Message}");
        }

        using (document)
        {
            return ParseRoot(document.RootElement);
        }
    }

    private static PolicyResult ParseRoot(JsonElement root)
    {
        var problem = RootProblem(root);
        if (problem is not null)
        {
            return PolicyResult.Denied(problem);
        }

        problem = SelectedProblem(root, out JsonElement selectedElement);
        if (problem is not null)
        {
            return PolicyResult.Denied(problem);
        }

        problem = SelectedIdProblem(root, out string selectedId);
        if (problem is not null)
        {
            return PolicyResult.Denied(problem);
        }

        return ParseAllowlist(root, selectedElement, selectedId);
    }

    private static string? RootProblem(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return "VM policy must be a JSON object";
        }

        if (!root.TryGetProperty("driver", out JsonElement driver)
            || driver.ValueKind != JsonValueKind.String
            || !string.Equals(driver.GetString(), "tart", StringComparison.Ordinal))
        {
            return "VM policy driver must be tart";
        }

        return null;
    }

    private static string? SelectedProblem(JsonElement root, out JsonElement selectedElement)
    {
        selectedElement = default;
        if (!root.TryGetProperty("selected", out selectedElement)
            || selectedElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(selectedElement.GetString()))
        {
            return "VM policy must name exactly one selected clone";
        }

        var selected = selectedElement.GetString()!;
        if (!SafeCloneName().IsMatch(selected))
        {
            return "VM policy selected clone name must be a safe clone name";
        }

        if (IsReservedBase(selected))
        {
            return $"the reserved base VM '{selected}' cannot be selected";
        }

        return null;
    }

    private static string? SelectedIdProblem(JsonElement root, out string selectedId)
    {
        selectedId = string.Empty;
        if (!root.TryGetProperty("selectedId", out JsonElement selectedIdElement)
            || selectedIdElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(selectedIdElement.GetString()))
        {
            return $"VM policy must bind the reserved base VM in selectedId: add \"selectedId\" set to \"{MacBaseVm}\" or \"{UbuntuBaseVm}\"";
        }

        string candidate = selectedIdElement.GetString()!;
        if (!string.Equals(candidate, MacBaseVm, StringComparison.Ordinal)
            && !string.Equals(candidate, UbuntuBaseVm, StringComparison.Ordinal))
        {
            return $"VM policy selectedId must name the reserved base VM: \"{MacBaseVm}\" or \"{UbuntuBaseVm}\"";
        }

        selectedId = candidate;
        return null;
    }

    private static PolicyResult ParseAllowlist(JsonElement root, JsonElement selectedElement, string selectedId)
    {
        if (!root.TryGetProperty("allowed", out JsonElement allowedElement)
            || allowedElement.ValueKind != JsonValueKind.Array
            || allowedElement.GetArrayLength() != AllowlistCount)
        {
            return PolicyResult.Denied(
                $"VM policy allowlist must contain exactly {AllowlistCount} clone names");
        }

        var allowed = new List<string>(AllowlistCount);
        foreach (JsonElement item in allowedElement.EnumerateArray())
        {
            var entryProblem = AllowedEntryProblem(item, allowed, out var name);
            if (entryProblem is not null)
            {
                return PolicyResult.Denied(entryProblem);
            }

            allowed.Add(name);
        }

        var selected = selectedElement.GetString()!;
        if (!allowed.Contains(selected, StringComparer.Ordinal))
        {
            return PolicyResult.Denied("the selected clone is not in the three-name allowlist");
        }

        return PolicyResult.Success(new VmPolicy("tart", selected, selectedId, allowed));
    }

    private static string? AllowedEntryProblem(JsonElement item, List<string> allowed, out string name)
    {
        name = string.Empty;
        if (item.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(item.GetString()))
        {
            return "VM policy allowlist entries must be non-empty clone names";
        }

        name = item.GetString()!;
        if (!SafeCloneName().IsMatch(name))
        {
            return "VM policy allowlist entries must be safe clone names";
        }

        if (IsReservedBase(name))
        {
            return $"the reserved base VM '{name}' cannot appear in the allowlist";
        }

        return allowed.Contains(name, StringComparer.Ordinal)
            ? $"VM policy allowlist repeats '{name}'"
            : null;
    }
}

internal sealed class FileVmPolicyStore : IVmPolicyStore
{
    public PolicyResult Load(string root)
    {
        var path = Path.Combine(root, ".fleet", "vm-targets.json");
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (IOException error)
        {
            return PolicyResult.Denied($"VM policy is missing or unreadable: {error.GetType().Name}");
        }
        catch (UnauthorizedAccessException error)
        {
            return PolicyResult.Denied($"VM policy is unreadable: {error.GetType().Name}");
        }

        return VmPolicyParser.Parse(text);
    }
}

internal sealed class PolicyGuard(IVmPolicyStore store)
{
    public VmPolicy Require(string root)
    {
        PolicyResult result = store.Load(root);
        if (!result.Ok || result.Policy is null)
        {
            throw new PolicyDeniedException(result.Problem ?? "VM policy denied");
        }

        return result.Policy;
    }
}
