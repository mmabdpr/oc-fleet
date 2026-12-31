namespace BoardPrototype.Tests;

/// <summary>
/// Marks a real macOS UI contract test that only runs inside the selected VM.
/// xUnit reports it as skipped outside the guest instead of silently passing.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class VmFactAttribute : FactAttribute
{
    public VmFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("OC_FLEET_UI_ISOLATION"), "vm", StringComparison.Ordinal))
        {
            Skip = "runs only inside the selected macOS VM board suite";
        }
    }
}
