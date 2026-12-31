namespace BoardPrototype.Tests;

/// <summary>
/// Marks a shipped-app VM check that only runs inside the selected VM board
/// suite. xUnit reports it as skipped outside the guest instead of silently
/// passing.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class VmFactAttribute : FactAttribute
{
    private const string SkipMessage = "runs only inside the selected VM board suite";

    public VmFactAttribute()
        : this(IsVmGuest())
    {
    }

    internal VmFactAttribute(bool isVmGuest)
    {
        if (!isVmGuest)
        {
            Skip = SkipMessage;
        }
    }

    internal static bool IsVmGuest() =>
        string.Equals(
            Environment.GetEnvironmentVariable("OC_FLEET_UI_ISOLATION"),
            "vm",
            StringComparison.Ordinal);
}

/// <summary>
/// Marks a real macOS AppKit or shipped macOS VM contract test. It requires
/// both the selected VM marker and a macOS host, so non-macOS guests report
/// these tests as skipped instead of invoking AppKit.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class MacVmFactAttribute : FactAttribute
{
    private const string SkipMessage = "runs only inside the selected macOS VM board suite";

    public MacVmFactAttribute()
        : this(OperatingSystem.IsMacOS(), VmFactAttribute.IsVmGuest())
    {
    }

    internal MacVmFactAttribute(bool isMacOS, bool isVmGuest)
    {
        if (!isMacOS || !isVmGuest)
        {
            Skip = SkipMessage;
        }
    }
}
