using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace CandidateSearch.Api.Data;

/// <summary>
/// Used only by `dotnet ef` commands. Migrations connect as the schema owner
/// (app_owner) so they can create tables, policies and grants. The running API
/// uses ConnectionStrings__Default, which connects as the non-owner app_user role.
/// </summary>
public class AppDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        EnvFile.Load();

        var connectionString =
            Environment.GetEnvironmentVariable("ConnectionStrings__Migrations")
            ?? Environment.GetEnvironmentVariable("ConnectionStrings__Default")
            ?? throw new InvalidOperationException(
                "Set ConnectionStrings__Migrations (schema owner) in the environment or the repo-root .env file.");

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        // Design-time model building does not run queries, so an empty tenant context is fine.
        return new AppDbContext(options, new TenantContext());
    }
}
