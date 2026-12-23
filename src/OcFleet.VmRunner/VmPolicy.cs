using System.Text.Json;

namespace OcFleet.VmRunner;

internal sealed class VmPolicyParser
{
    internal const int AllowlistCount = 3;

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
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return PolicyResult.Denied("VM policy must be a JSON object");
            }

            if (!root.TryGetProperty("driver", out var driver)
                || driver.ValueKind != JsonValueKind.String
                || !string.Equals(driver.GetString(), "parallels", StringComparison.Ordinal))
            {
                return PolicyResult.Denied("VM policy driver must be parallels");
            }

            if (!root.TryGetProperty("selected", out var selectedElement)
                || selectedElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(selectedElement.GetString()))
            {
                return PolicyResult.Denied("VM policy must name exactly one selected VM");
            }

            if (!root.TryGetProperty("selectedId", out var selectedIdElement)
                || selectedIdElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(selectedIdElement.GetString()))
            {
                return PolicyResult.Denied(
                    "VM policy must bind the selected VM UUID in selectedId: add \"selectedId\" set to the selected VM's Parallels UUID (see docs/TESTING.md, Selected VM policy and allowlist)");
            }

            if (!Guid.TryParse(selectedIdElement.GetString(), out var selectedId))
            {
                return PolicyResult.Denied("VM policy selectedId must be a UUID");
            }

            if (!root.TryGetProperty("allowed", out var allowedElement)
                || allowedElement.ValueKind != JsonValueKind.Array
                || allowedElement.GetArrayLength() != AllowlistCount)
            {
                return PolicyResult.Denied(
                    $"VM policy allowlist must contain exactly {AllowlistCount} VM names");
            }

            var allowed = new List<string>(AllowlistCount);
            foreach (var item in allowedElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(item.GetString()))
                {
                    return PolicyResult.Denied("VM policy allowlist entries must be non-empty names");
                }

                var name = item.GetString()!;
                if (allowed.Contains(name, StringComparer.Ordinal))
                {
                    return PolicyResult.Denied($"VM policy allowlist repeats '{name}'");
                }

                allowed.Add(name);
            }

            var selected = selectedElement.GetString()!;
            if (!allowed.Contains(selected, StringComparer.Ordinal))
            {
                return PolicyResult.Denied("the selected VM is not in the three-name allowlist");
            }

            return PolicyResult.Success(new VmPolicy("parallels", selected, selectedId.ToString("D"), allowed));
        }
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
        var result = store.Load(root);
        if (!result.Ok || result.Policy is null)
        {
            throw new PolicyDeniedException(result.Problem ?? "VM policy denied");
        }

        return result.Policy;
    }
}
