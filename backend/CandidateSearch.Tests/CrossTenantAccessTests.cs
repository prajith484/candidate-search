using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace CandidateSearch.Tests;

/// <summary>
/// Tenant isolation is enforced twice: EF Core global query filters in the API and PostgreSQL
/// row-level security for the non-owner runtime role. These tests exercise both layers, plus
/// attempts to switch tenant by tampering with a JWT.
/// </summary>
[Collection("api")]
public sealed class CrossTenantAccessTests
{
    private readonly ApiTestFixture _fixture;

    public CrossTenantAccessTests(ApiTestFixture fixture)
    {
        _fixture = fixture;
    }

    private static string Email(string prefix) => $"{prefix}-{Guid.NewGuid():N}@test.example";

    private static DateOnly BornYearsAgo(int years) => DateOnly.FromDateTime(DateTime.UtcNow.AddYears(-years));

    private static async Task<long> ScalarLongAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, params (string Name, NpgsqlDbType Type, object Value)[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, type, value) in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value });
        }
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ScalarStringAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? "";
    }

    private static async Task SetTenantAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid tenantId)
    {
        await using var command = new NpgsqlCommand("SELECT set_config('app.tenant_id', @tenant, true)", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Text) { Value = tenantId.ToString() });
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Search_returns_only_the_callers_tenant_and_excludes_the_caller()
    {
        var tenantA = await _fixture.CreateTenantAsync("A");
        var tenantB = await _fixture.CreateTenantAsync("B");

        var alice = await _fixture.CreateCandidateAsync(
            tenantA, Email("alice-a"), name: "Alice A", dateOfBirth: BornYearsAgo(30),
            gender: "Female", education: "B.Tech", location: "Pune, India", lastLoginAt: DateTime.UtcNow.AddHours(-1));
        var carol = await _fixture.CreateCandidateAsync(
            tenantA, Email("carol-a"), name: "Carol A", dateOfBirth: BornYearsAgo(28),
            gender: "Female", education: "MBA", location: "Mumbai, India");
        var bob = await _fixture.CreateCandidateAsync(
            tenantB, Email("bob-b"), name: "Bob B", dateOfBirth: BornYearsAgo(35),
            gender: "Male", education: "PhD", location: "Berlin, Germany", lastLoginAt: DateTime.UtcNow.AddHours(-2));
        var dave = await _fixture.CreateCandidateAsync(
            tenantB, Email("dave-b"), name: "Dave B", dateOfBirth: BornYearsAgo(41),
            gender: "Other", education: "MCA", location: "Austin, USA");

        // Tenant A caller
        var (clientA, _) = await _fixture.LoginAsync(alice);
        using (clientA)
        {
            var resultA = await ApiTestFixture.SearchAsync(clientA, "pageSize=50");

            Assert.Equal(1, resultA.TotalCount);
            var itemA = Assert.Single(resultA.Items);
            Assert.Equal(carol.Id, itemA.Id);
            Assert.Equal("Carol A", itemA.Name);
            // The caller is never returned, and tenant B candidates are invisible.
            Assert.DoesNotContain(resultA.Items, item => item.Id == alice.Id);
            Assert.DoesNotContain(resultA.Items, item => item.Id == bob.Id || item.Id == dave.Id);
        }

        // Tenant B caller
        var (clientB, _) = await _fixture.LoginAsync(bob);
        using (clientB)
        {
            var resultB = await ApiTestFixture.SearchAsync(clientB, "pageSize=50");

            Assert.Equal(1, resultB.TotalCount);
            var itemB = Assert.Single(resultB.Items);
            Assert.Equal(dave.Id, itemB.Id);
            Assert.Equal("Dave B", itemB.Name);
            Assert.DoesNotContain(resultB.Items, item => item.Id == bob.Id);
            Assert.DoesNotContain(resultB.Items, item => item.Id == alice.Id || item.Id == carol.Id);
        }

        // And every id returned to A really belongs to tenant A in the database.
        await using var owner = new NpgsqlConnection(_fixture.OwnerConnectionString);
        await owner.OpenAsync();
        var carolTenant = await ScalarLongAsync(owner, null, "SELECT count(*) FROM candidates WHERE id = @id AND tenant_id = @tenant",
            ("id", NpgsqlDbType.Bigint, carol.Id), ("tenant", NpgsqlDbType.Uuid, tenantA.Id));
        Assert.Equal(1, carolTenant);
    }

    [Fact]
    public async Task Filters_matching_another_tenants_rows_return_nothing_for_this_tenant()
    {
        var tenantA = await _fixture.CreateTenantAsync("A");
        var tenantB = await _fixture.CreateTenantAsync("B");
        var today = DateTime.UtcNow.Date;

        // Tenant A: ages 26 and 29, Female, no PhD, last login 2 and 4 days ago, created 5 and 10 days ago.
        var alice = await _fixture.CreateCandidateAsync(
            tenantA, Email("alice-a"), name: "Alice A", dateOfBirth: BornYearsAgo(26),
            gender: "Female", education: "B.Tech", location: "Pune, India",
            createdAt: today.AddDays(-5), lastLoginAt: today.AddDays(-2));
        await _fixture.CreateCandidateAsync(
            tenantA, Email("carol-a"), name: "Carol A", dateOfBirth: BornYearsAgo(29),
            gender: "Female", education: "M.Tech", location: "Mumbai, India",
            createdAt: today.AddDays(-10), lastLoginAt: today.AddDays(-4));

        // Tenant B: Bruce is the caller and matches none of the filters below.
        var bruce = await _fixture.CreateCandidateAsync(
            tenantB, Email("bruce-b"), name: "Bruce B", dateOfBirth: BornYearsAgo(50),
            gender: "Male", education: "B.Tech", location: "Paris, France",
            createdAt: today.AddDays(-30), lastLoginAt: today.AddDays(-30));
        // Bob matches every probe filter below. Dave matches only gender=Other and PhD? (PhD).
        var bob = await _fixture.CreateCandidateAsync(
            tenantB, Email("bob-b"), name: "Bob B", dateOfBirth: BornYearsAgo(36),
            gender: "Male", education: "PhD", location: "Berlin, Germany",
            createdAt: today, lastLoginAt: today);
        var dave = await _fixture.CreateCandidateAsync(
            tenantB, Email("dave-b"), name: "Dave B", dateOfBirth: BornYearsAgo(44),
            gender: "Other", education: "PhD", location: "Austin, USA",
            createdAt: today.AddDays(-20), lastLoginAt: null);

        var probes = new[]
        {
            "location=Berlin",
            "education=PhD",
            "gender=Other",
            "minAge=35&maxAge=37",
            $"createdFrom={today:yyyy-MM-dd}&createdTo={today:yyyy-MM-dd}",
            $"lastLoginFrom={today:yyyy-MM-dd}&lastLoginTo={today:yyyy-MM-dd}",
        };

        var (clientA, _) = await _fixture.LoginAsync(alice);
        using (clientA)
        {
            foreach (var probe in probes)
            {
                var fromA = await ApiTestFixture.SearchAsync(clientA, probe);
                Assert.True(fromA.TotalCount == 0, $"Tenant A must not see tenant B rows (probe: {probe})");
                Assert.Empty(fromA.Items);
            }

            // Sanity: tenant A's own candidate is still found by a filter that matches it.
            var own = await ApiTestFixture.SearchAsync(clientA, "gender=Female&education=M.Tech");
            Assert.Equal(1, own.TotalCount);
            Assert.Equal("Carol A", Assert.Single(own.Items).Name);
        }

        var (clientB, _) = await _fixture.LoginAsync(bruce);
        using (clientB)
        {
            foreach (var probe in probes)
            {
                var fromB = await ApiTestFixture.SearchAsync(clientB, probe);
                var ids = fromB.Items.Select(item => item.Id).ToArray();
                // Each probe matches at least one of tenant B's own candidates and nothing from tenant A.
                Assert.True(fromB.TotalCount >= 1, $"Tenant B should match its own row (probe: {probe})");
                Assert.NotEmpty(ids);
                Assert.All(ids, id => Assert.Contains(id, new[] { bob.Id, dave.Id }));
                Assert.DoesNotContain(alice.Id, ids);
                Assert.DoesNotContain(bruce.Id, ids);
            }

            var berlin = await ApiTestFixture.SearchAsync(clientB, "location=Berlin");
            Assert.Equal(bob.Id, Assert.Single(berlin.Items).Id);

            var onlyOther = await ApiTestFixture.SearchAsync(clientB, "gender=Other");
            Assert.Equal(dave.Id, Assert.Single(onlyOther.Items).Id);
        }
    }

    [Fact]
    public async Task Row_level_security_enforces_isolation_for_the_non_owner_app_user()
    {
        var tenantA = await _fixture.CreateTenantAsync("A");
        var tenantB = await _fixture.CreateTenantAsync("B");

        var alice = await _fixture.CreateCandidateAsync(tenantA, Email("alice-a"), name: "Alice A", gender: "Female");
        var carol = await _fixture.CreateCandidateAsync(tenantA, Email("carol-a"), name: "Carol A", gender: "Female");
        var bob = await _fixture.CreateCandidateAsync(tenantB, Email("bob-b"), name: "Bob B", gender: "Male");

        await using var connection = new NpgsqlConnection(_fixture.AppConnectionString);
        await connection.OpenAsync();

        // The runtime role is a normal role: not superuser, cannot bypass RLS, and does not own the table.
        Assert.Equal("app_user", await ScalarStringAsync(connection, "SELECT current_user"));
        var flags = await ScalarStringAsync(
            connection,
            "SELECT rolsuper::text || ',' || rolbypassrls::text FROM pg_roles WHERE rolname = current_user");
        Assert.Equal("false,false", flags);
        Assert.Equal(
            "app_owner",
            await ScalarStringAsync(connection, "SELECT tableowner FROM pg_tables WHERE schemaname = 'public' AND tablename = 'candidates'"));

        // Fail closed: with no app.tenant_id set, no candidates are visible at all.
        Assert.Equal(0, await ScalarLongAsync(connection, null, "SELECT count(*) FROM candidates"));

        // With tenant A set, only tenant A's rows are visible.
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await SetTenantAsync(connection, tx, tenantA.Id);
            Assert.Equal(2, await ScalarLongAsync(connection, tx, "SELECT count(*) FROM candidates WHERE tenant_id = @tenant",
                ("tenant", NpgsqlDbType.Uuid, tenantA.Id)));
            Assert.Equal(0, await ScalarLongAsync(connection, tx, "SELECT count(*) FROM candidates WHERE tenant_id = @tenant",
                ("tenant", NpgsqlDbType.Uuid, tenantB.Id)));
            Assert.Equal(0, await ScalarLongAsync(connection, tx, "SELECT count(*) FROM candidates WHERE id = @id",
                ("id", NpgsqlDbType.Bigint, bob.Id)));
            Assert.Equal(1, await ScalarLongAsync(connection, tx, "SELECT count(*) FROM candidates WHERE id = @id",
                ("id", NpgsqlDbType.Bigint, carol.Id)));

            // UPDATE/DELETE on a foreign row silently affects 0 rows because the row is invisible.
            await using (var updateForeign = new NpgsqlCommand("UPDATE candidates SET name = 'hacked' WHERE id = @id", connection, tx))
            {
                updateForeign.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Bigint) { Value = bob.Id });
                Assert.Equal(0, await updateForeign.ExecuteNonQueryAsync());
            }
            await using (var deleteForeign = new NpgsqlCommand("DELETE FROM candidates WHERE id = @id", connection, tx))
            {
                deleteForeign.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Bigint) { Value = bob.Id });
                Assert.Equal(0, await deleteForeign.ExecuteNonQueryAsync());
            }
            await tx.RollbackAsync();
        }

        // The setting was transaction-local, so the next statement is back to seeing nothing.
        Assert.Equal(0, await ScalarLongAsync(connection, null, "SELECT count(*) FROM candidates"));

        // WITH CHECK: tenant A's session cannot INSERT a row for tenant B.
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await SetTenantAsync(connection, tx, tenantA.Id);
            await using var insert = new NpgsqlCommand(
                "INSERT INTO candidates (tenant_id, email, password_hash, created_at) VALUES (@tenant, @email, 'x', now())", connection, tx);
            insert.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Uuid) { Value = tenantB.Id });
            insert.Parameters.Add(new NpgsqlParameter("email", NpgsqlDbType.Text) { Value = $"evil-{Guid.NewGuid():N}@test.example" });
            var error = await Assert.ThrowsAsync<PostgresException>(() => insert.ExecuteNonQueryAsync());
            Assert.Equal("42501", error.SqlState);
            await tx.RollbackAsync();
        }

        // WITH CHECK: tenant A's session cannot move its own row into tenant B.
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await SetTenantAsync(connection, tx, tenantA.Id);
            await using var move = new NpgsqlCommand("UPDATE candidates SET tenant_id = @other WHERE id = @id", connection, tx);
            move.Parameters.Add(new NpgsqlParameter("other", NpgsqlDbType.Uuid) { Value = tenantB.Id });
            move.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Bigint) { Value = carol.Id });
            var error = await Assert.ThrowsAsync<PostgresException>(() => move.ExecuteNonQueryAsync());
            Assert.Equal("42501", error.SqlState);
            await tx.RollbackAsync();
        }

        // Owner view confirms nothing leaked through and no rows were changed.
        await using var owner = new NpgsqlConnection(_fixture.OwnerConnectionString);
        await owner.OpenAsync();
        Assert.Equal("Bob B", await ScalarStringAsync(owner, $"SELECT name FROM candidates WHERE id = {bob.Id}"));
        Assert.Equal(
            0,
            await ScalarLongAsync(owner, null, "SELECT count(*) FROM candidates WHERE tenant_id = @tenant AND email LIKE 'evil-%'",
                ("tenant", NpgsqlDbType.Uuid, tenantB.Id)));
        Assert.Equal(
            1,
            await ScalarLongAsync(owner, null, "SELECT count(*) FROM candidates WHERE id = @id AND tenant_id = @tenant",
                ("id", NpgsqlDbType.Bigint, carol.Id), ("tenant", NpgsqlDbType.Uuid, tenantA.Id)));
        Assert.Equal(string.Empty, await ScalarStringAsync(owner, "SELECT coalesce(current_setting('app.tenant_id', true), '')"));
        Assert.NotNull(alice);
    }

    [Fact]
    public async Task Search_rejects_missing_tokens_and_tokens_with_a_tampered_tenant_claim()
    {
        var tenantA = await _fixture.CreateTenantAsync("A");
        var tenantB = await _fixture.CreateTenantAsync("B");
        var alice = await _fixture.CreateCandidateAsync(tenantA, Email("alice-a"), name: "Alice A");
        await _fixture.CreateCandidateAsync(tenantB, Email("bob-b"), name: "Bob B");

        using var anonymous = _fixture.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/candidates/search")).StatusCode);

        using var garbage = _fixture.CreateClient();
        garbage.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-real-token");
        Assert.Equal(HttpStatusCode.Unauthorized, (await garbage.GetAsync("/api/candidates/search")).StatusCode);

        // Take Alice's valid token and rewrite its tenant id claim to tenant B's id without re-signing it.
        var (clientA, auth) = await _fixture.LoginAsync(alice);
        using (clientA)
        {
            var parts = auth.Token.Split('.');
            Assert.Equal(3, parts.Length);

            var payloadJson = Base64UrlDecode(parts[1]);
            var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(payloadJson)!;
            Assert.Equal(tenantA.Id.ToString(), payload["tid"].GetString());

            payload["tid"] = JsonSerializer.SerializeToElement(tenantB.Id.ToString());
            var tamperedPayload = Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(payload));
            var tamperedToken = $"{parts[0]}.{tamperedPayload}.{parts[2]}";

            using var tampered = _fixture.CreateClient();
            tampered.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tamperedToken);
            var response = await tampered.GetAsync("/api/candidates/search");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Convert.FromBase64String(padded);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
