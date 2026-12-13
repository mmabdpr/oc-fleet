namespace OcFleet.Tests.Contracts;

/// <summary>
/// Temporary root shared by one contract test instance. xUnit creates a new
/// instance per test, so roots never collide and cleanup is per test.
/// </summary>
public sealed class ContractFixture : IDisposable
{
    public ContractFixture()
    {
        Root = Path.Combine(Path.GetTempPath(), "fleet-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup.
        }
    }
}
