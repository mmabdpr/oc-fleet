using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace OcFleet.Core;

/// <summary>Design-time factory used only to generate the compiled EF Core model.</summary>
public sealed class FleetDbContextDesignFactory : IDesignTimeDbContextFactory<FleetDbContext>
{
    public FleetDbContext CreateDbContext(string[] args)
    {
        DbContextOptions<FleetDbContext> options = new DbContextOptionsBuilder<FleetDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        return new FleetDbContext(options);
    }
}
