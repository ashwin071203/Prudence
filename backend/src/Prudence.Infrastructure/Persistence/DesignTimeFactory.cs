using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Prudence.Infrastructure.Security;

namespace Prudence.Infrastructure.Persistence;

/// <summary>Used only by `dotnet ef` tooling to build migrations.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<PrudenceDbContext>
{
    public PrudenceDbContext CreateDbContext(string[] args)
    {
        var cs = Environment.GetEnvironmentVariable("PRUDENCE_DESIGN_CONNECTION")
                 ?? "Host=localhost;Port=5433;Database=prudence;Username=prudence;Password=design-time-only";
        var options = new DbContextOptionsBuilder<PrudenceDbContext>().UseNpgsql(cs).UseSnakeCaseNamingConvention().Options;
        return new PrudenceDbContext(options, new SystemActor(null));
    }
}
