using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;

namespace CandidateSearch.Tests;

public sealed record TestTenant(Guid Id, string InviteCode, string Name);

public sealed record TestUser(long Id, Guid TenantId, string Email);

public sealed record SearchItem(
    long Id,
    string? Name,
    int? Age,
    string? Gender,
    string? Education,
    string? Location,
    DateTime CreatedAt,
    DateTime? LastLoginAt);

public sealed record SearchResponse(
    List<SearchItem> Items,
    int TotalCount,
    int Page,
    int PageSize,
    int TotalPages);

public sealed record LoginResponse(string Token, int ExpiresIn, string RefreshToken);

[CollectionDefinition("api")]
public sealed class ApiCollection : ICollectionFixture<ApiTestFixture>;

/// <summary>
/// Starts the real API in-process (WebApplicationFactory) against the PostgreSQL database configured
/// in the repo-root .env. Every test creates its own randomly-named tenants, and the fixture removes
/// those tenants (and their candidates and refresh tokens) when it is disposed.
/// </summary>
public sealed class ApiTestFixture : WebApplicationFactory<Program>
{
    public const string SharedPassword = "Str0ng!Passw0rd";

    // bcrypt (work factor 12) hash of SharedPassword. Reused so seeding test rows does not pay for hashing.
    public const string SharedPasswordHash = "$2a$12$BPX5IW4eT7QVmeek0Iw6BulhnQLdC3XqV6MupYNdt3XonMB2ro1gK";

    private readonly List<Guid> _createdTenants = [];
    private readonly object _tenantLock = new();

    static ApiTestFixture()
    {
        // Program.cs applies pending EF migrations as app_owner when this flag is set (idempotent).
        Environment.SetEnvironmentVariable("Database__MigrateOnStartup", "true");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        // Make content root deterministic no matter where `dotnet test` is started from.
        var apiProjectDir = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "CandidateSearch.Api"));
        if (Directory.Exists(apiProjectDir))
        {
            builder.UseContentRoot(apiProjectDir);
        }
    }

    /// <summary>Schema-owner connection (bypasses RLS) used to seed and clean up test data.</summary>
    public string OwnerConnectionString => GetConnectionString("Migrations");

    /// <summary>Runtime connection (app_user) used to test RLS and to run imports the same way the loader does.</summary>
    public string AppConnectionString => GetConnectionString("Default");

    private string GetConnectionString(string name)
    {
        var configuration = Services.GetRequiredService<IConfiguration>();
        return configuration.GetConnectionString(name)
            ?? throw new InvalidOperationException(
                $"ConnectionStrings:{name} is not configured. Copy .env.example to .env, fill it in, and apply migrations.");
    }

    public async Task<TestTenant> CreateTenantAsync(string label)
    {
        var id = Guid.NewGuid();
        var inviteCode = "T-" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var name = $"test-{label}-{id:N}";

        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO tenants (id, name, invite_code) VALUES (@id, @name, @code)", connection);
        command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = id });
        command.Parameters.Add(new NpgsqlParameter("name", NpgsqlDbType.Text) { Value = name });
        command.Parameters.Add(new NpgsqlParameter("code", NpgsqlDbType.Text) { Value = inviteCode });
        await command.ExecuteNonQueryAsync();

        lock (_tenantLock)
        {
            _createdTenants.Add(id);
        }
        return new TestTenant(id, inviteCode, name);
    }

    public async Task<TestUser> CreateCandidateAsync(
        TestTenant tenant,
        string email,
        string? name = null,
        DateOnly? dateOfBirth = null,
        string? gender = null,
        string? education = null,
        string? location = null,
        DateTime? createdAt = null,
        DateTime? lastLoginAt = null)
    {
        var normalizedEmail = email.Trim().ToLowerInvariant();

        await using var connection = new NpgsqlConnection(OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO candidates
                (tenant_id, email, password_hash, name, date_of_birth, gender, education, location, created_at, last_login_at)
            VALUES
                (@tenant, @email, @hash, @name, @dob, @gender, @education, @location, @created, @lastLogin)
            RETURNING id
            """, connection);
        command.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = tenant.Id });
        command.Parameters.Add(new NpgsqlParameter("email", NpgsqlDbType.Text) { Value = normalizedEmail });
        command.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Text) { Value = SharedPasswordHash });
        command.Parameters.Add(new NpgsqlParameter("name", NpgsqlDbType.Text) { Value = (object?)name ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("dob", NpgsqlDbType.Date) { Value = (object?)dateOfBirth ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("gender", NpgsqlDbType.Text) { Value = (object?)gender ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("education", NpgsqlDbType.Text) { Value = (object?)education ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("location", NpgsqlDbType.Text) { Value = (object?)location ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter("created", NpgsqlDbType.TimestampTz) { Value = createdAt ?? DateTime.UtcNow });
        command.Parameters.Add(new NpgsqlParameter("lastLogin", NpgsqlDbType.TimestampTz) { Value = (object?)lastLoginAt ?? DBNull.Value });

        var id = (long)(await command.ExecuteScalarAsync())!;
        return new TestUser(id, tenant.Id, normalizedEmail);
    }

    public async Task<(HttpClient Client, LoginResponse Auth)> LoginAsync(TestUser user)
    {
        var client = CreateClient();
        var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = user.Email,
            password = SharedPassword,
        });
        response.EnsureSuccessStatusCode();

        var auth = await response.Content.ReadFromJsonAsync<LoginResponse>()
            ?? throw new InvalidOperationException("Login returned an empty body.");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        return (client, auth);
    }

    public static async Task<SearchResponse> SearchAsync(HttpClient client, string query = "")
    {
        var response = await client.GetAsync($"/api/candidates/search{(query.Length > 0 ? "?" + query : "")}");
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<SearchResponse>()
            ?? throw new InvalidOperationException("Search returned an empty body.");
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try
            {
                CleanupCreatedTenants();
            }
            catch
            {
                // Best effort during test-host teardown; the host/services may already be shutting down.
            }
        }
        base.Dispose(disposing);
    }

    private void CleanupCreatedTenants()
    {
        Guid[] ids;
        lock (_tenantLock)
        {
            ids = [.. _createdTenants];
        }
        if (ids.Length == 0) return;

        var connectionString = Services.GetRequiredService<IConfiguration>().GetConnectionString("Migrations");
        if (string.IsNullOrWhiteSpace(connectionString)) return;

        using var connection = new NpgsqlConnection(connectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction();
        foreach (var table in new[] { "refresh_tokens", "candidates" })
        {
            using var deleteChildren = new NpgsqlCommand($"DELETE FROM {table} WHERE tenant_id = ANY(@ids)", connection, transaction);
            deleteChildren.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids });
            deleteChildren.ExecuteNonQuery();
        }
        using (var deleteTenants = new NpgsqlCommand("DELETE FROM tenants WHERE id = ANY(@ids)", connection, transaction))
        {
            deleteTenants.Parameters.Add(new NpgsqlParameter("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = ids });
            deleteTenants.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
