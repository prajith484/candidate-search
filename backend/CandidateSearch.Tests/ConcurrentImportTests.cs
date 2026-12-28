using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using Npgsql;
using NpgsqlTypes;
using Xunit.Abstractions;

namespace CandidateSearch.Tests;

/// <summary>
/// Candidate imports are bulk COPY operations executed as app_user with PostgreSQL RLS active.
/// These tests run several imports at the same time (different tenants, the same tenant, and
/// an attempted cross-tenant import) and run searches while rows are being inserted.
/// </summary>
[Collection("api")]
public sealed class ConcurrentImportTests
{
    private static readonly string[] Genders = ["Female", "Male", "Other"];
    private static readonly string[] Educations = ["B.Tech", "M.Tech", "MBA", "MCA", "PhD"];

    private readonly ApiTestFixture _fixture;
    private readonly ITestOutputHelper _output;

    public ConcurrentImportTests(ApiTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private sealed record ImportRow(
        Guid TenantId,
        string Email,
        string Name,
        DateOnly DateOfBirth,
        string Gender,
        string Education,
        string Location,
        DateTime CreatedAt,
        DateTime? LastLoginAt);

    private sealed record ImportResult(int Requested, int Inserted, long ElapsedMs);

    private static string Email(string prefix) => $"{prefix}-{Guid.NewGuid():N}@import.test";

    [Fact]
    public async Task Concurrent_imports_for_different_tenants_stay_in_their_own_tenant()
    {
        var tenantA = await _fixture.CreateTenantAsync("import-A");
        var tenantB = await _fixture.CreateTenantAsync("import-B");
        var alice = await _fixture.CreateCandidateAsync(tenantA, Email("caller-a"), name: "Caller A");
        var bruce = await _fixture.CreateCandidateAsync(tenantB, Email("caller-b"), name: "Caller B");

        var run = Guid.NewGuid().ToString("N")[..8];
        var prefixA1 = $"a1-{run}";
        var prefixA2 = $"a2-{run}";
        var prefixB1 = $"b1-{run}";
        var prefixB2 = $"b2-{run}";
        var baseTime = DateTime.UtcNow;

        var jobs = new (string Name, Guid TenantId, List<ImportRow> Rows)[]
        {
            ("A-worker-1", tenantA.Id, MakeRows(tenantA.Id, prefixA1, 500, "City A1", baseTime)),
            ("A-worker-2", tenantA.Id, MakeRows(tenantA.Id, prefixA2, 500, "City A2", baseTime)),
            ("B-worker-1", tenantB.Id, MakeRows(tenantB.Id, prefixB1, 500, "City B1", baseTime)),
            ("B-worker-2", tenantB.Id, MakeRows(tenantB.Id, prefixB2, 500, "City B2", baseTime)),
        };

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = jobs.Select(job => Task.Run(async () =>
        {
            await gate.Task;
            _output.WriteLine($"[{DateTime.UtcNow:O}] {job.Name} starting ({job.Rows.Count} rows)");
            var result = await ImportAsync(job.TenantId, job.Rows);
            _output.WriteLine($"[{DateTime.UtcNow:O}] {job.Name} finished inserted={result.Inserted}/{result.Requested} elapsed={result.ElapsedMs} ms");
            return (job.Name, Result: result);
        })).ToArray();

        gate.SetResult(true);
        var results = await Task.WhenAll(tasks);

        foreach (var (name, result) in results)
        {
            Assert.Equal(500, result.Requested);
            Assert.Equal(500, result.Inserted);
        }

        // Every tenant has its caller plus exactly its own 1000 imported rows.
        Assert.Equal(1001, await OwnerCountAsync("SELECT count(*) FROM candidates WHERE tenant_id = @tenant", ("tenant", NpgsqlDbType.Uuid, tenantA.Id)));
        Assert.Equal(1001, await OwnerCountAsync("SELECT count(*) FROM candidates WHERE tenant_id = @tenant", ("tenant", NpgsqlDbType.Uuid, tenantB.Id)));

        // No row landed in the wrong tenant.
        foreach (var (tenant, foreignPattern) in new[]
                 {
                     (tenantA.Id, $"b%-{run}-%"),
                     (tenantB.Id, $"a%-{run}-%"),
                 })
        {
            var crossRows = await OwnerCountAsync(
                "SELECT count(*) FROM candidates WHERE tenant_id = @tenant AND email LIKE @pattern",
                ("tenant", NpgsqlDbType.Uuid, tenant), ("pattern", NpgsqlDbType.Text, foreignPattern));
            Assert.Equal(0, crossRows);
        }

        // Both API tenants see exactly their own 1000 imported candidates (and not the caller).
        var (clientA, _) = await _fixture.LoginAsync(alice);
        using (clientA)
        {
            var searchA = await ApiTestFixture.SearchAsync(clientA, "pageSize=50");
            Assert.Equal(1000, searchA.TotalCount);
            Assert.Equal(50, searchA.Items.Count);
            Assert.DoesNotContain(searchA.Items, item => item.Id == alice.Id);
            Assert.Equal(searchA.Items.Count, await OwnerCountAsync(
                "SELECT count(*) FROM candidates WHERE tenant_id = @tenant AND id = ANY(@ids)",
                ("tenant", NpgsqlDbType.Uuid, tenantA.Id), ("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, searchA.Items.Select(i => i.Id).ToArray())));

            // City B exists only in tenant B, so tenant A's filter must return nothing.
            var cityB = await ApiTestFixture.SearchAsync(clientA, "location=City%20B");
            Assert.Equal(0, cityB.TotalCount);
        }

        var (clientB, _) = await _fixture.LoginAsync(bruce);
        using (clientB)
        {
            var searchB = await ApiTestFixture.SearchAsync(clientB, "pageSize=50");
            Assert.Equal(1000, searchB.TotalCount);
            Assert.Equal(50, searchB.Items.Count);
            Assert.DoesNotContain(searchB.Items, item => item.Id == bruce.Id);
            Assert.Equal(searchB.Items.Count, await OwnerCountAsync(
                "SELECT count(*) FROM candidates WHERE tenant_id = @tenant AND id = ANY(@ids)",
                ("tenant", NpgsqlDbType.Uuid, tenantB.Id), ("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, searchB.Items.Select(i => i.Id).ToArray())));
        }
    }

    [Fact]
    public async Task Concurrent_overlapping_imports_are_idempotent()
    {
        var tenant = await _fixture.CreateTenantAsync("overlap");
        var prefix = $"overlap-{Guid.NewGuid():N}";
        var rows = MakeRows(tenant.Id, prefix, 400, "Overlap City", DateTime.UtcNow);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = Enumerable.Range(1, 2).Select(worker => Task.Run(async () =>
        {
            await gate.Task;
            _output.WriteLine($"[{DateTime.UtcNow:O}] overlap worker {worker} starting ({rows.Count} identical rows)");
            var result = await ImportAsync(tenant.Id, rows);
            _output.WriteLine($"[{DateTime.UtcNow:O}] overlap worker {worker} finished inserted={result.Inserted}/{result.Requested} elapsed={result.ElapsedMs} ms");
            return result;
        })).ToArray();

        gate.SetResult(true);
        var results = await Task.WhenAll(workers);

        // Each worker ran to completion; together they inserted every distinct email exactly once.
        Assert.Equal(rows.Count, results.Sum(result => result.Inserted));
        Assert.All(results, result => Assert.InRange(result.Inserted, 0, rows.Count));
        Assert.Equal(rows.Count, await OwnerCountAsync(
            "SELECT count(*) FROM candidates WHERE tenant_id = @tenant AND email LIKE @pattern",
            ("tenant", NpgsqlDbType.Uuid, tenant.Id), ("pattern", NpgsqlDbType.Text, $"{prefix}-%")));

        // Importing the same batch again inserts nothing.
        var again = await ImportAsync(tenant.Id, rows);
        Assert.Equal(0, again.Inserted);
        _output.WriteLine($"[{DateTime.UtcNow:O}] re-import after overlap inserted={again.Inserted}/{again.Requested}");
    }

    [Fact]
    public async Task Row_level_security_blocks_an_import_from_writing_into_another_tenant()
    {
        var tenantA = await _fixture.CreateTenantAsync("rls-A");
        var tenantB = await _fixture.CreateTenantAsync("rls-B");
        var run = Guid.NewGuid().ToString("N")[..8];
        var baseTime = DateTime.UtcNow;

        var validRowsForB = MakeRows(tenantB.Id, $"good-{run}", 200, "Good City", baseTime);
        // These rows claim to belong to tenant A, but the importing session will be scoped to tenant B.
        var foreignRowsForA = MakeRows(tenantA.Id, $"evil-{run}", 150, "Evil City", baseTime);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var validTask = Task.Run(async () =>
        {
            await gate.Task;
            _output.WriteLine($"[{DateTime.UtcNow:O}] valid import for tenant B starting ({validRowsForB.Count} rows)");
            var result = await ImportAsync(tenantB.Id, validRowsForB);
            _output.WriteLine($"[{DateTime.UtcNow:O}] valid import for tenant B finished inserted={result.Inserted}/{result.Requested} elapsed={result.ElapsedMs} ms");
            return result;
        });
        var maliciousTask = Task.Run(async () =>
        {
            await gate.Task;
            _output.WriteLine($"[{DateTime.UtcNow:O}] malicious import (session scoped to tenant B, rows carry tenant A) starting ({foreignRowsForA.Count} rows)");
            return await ImportAsync(tenantB.Id, foreignRowsForA);
        });

        gate.SetResult(true);
        var valid = await validTask;
        var error = await Assert.ThrowsAsync<PostgresException>(() => maliciousTask);
        _output.WriteLine($"[{DateTime.UtcNow:O}] malicious import rejected by PostgreSQL: SqlState={error.SqlState} Message={error.MessageText}");

        Assert.Equal("42501", error.SqlState);
        Assert.Equal(200, valid.Inserted);

        Assert.Equal(200, await OwnerCountAsync(
            "SELECT count(*) FROM candidates WHERE tenant_id = @tenant AND email LIKE @pattern",
            ("tenant", NpgsqlDbType.Uuid, tenantB.Id), ("pattern", NpgsqlDbType.Text, $"good-{run}-%")));
        Assert.Equal(0, await OwnerCountAsync(
            "SELECT count(*) FROM candidates WHERE email LIKE @pattern",
            ("pattern", NpgsqlDbType.Text, $"evil-{run}-%")));
        Assert.Equal(0, await OwnerCountAsync(
            "SELECT count(*) FROM candidates WHERE tenant_id = @tenant",
            ("tenant", NpgsqlDbType.Uuid, tenantA.Id)));
    }

    [Fact]
    public async Task Searches_remain_consistent_while_imports_are_running()
    {
        var tenantA = await _fixture.CreateTenantAsync("live-A");
        var tenantB = await _fixture.CreateTenantAsync("live-B");
        var alice = await _fixture.CreateCandidateAsync(tenantA, Email("caller-a"), name: "Caller A");
        var foreign = await _fixture.CreateCandidateAsync(tenantB, Email("foreign-b"), name: "Foreign B");

        const int workerCount = 4;
        const int batchesPerWorker = 16;
        const int batchSize = 75;
        const int expectedFinal = workerCount * batchesPerWorker * batchSize; // 4800
        var run = Guid.NewGuid().ToString("N")[..8];
        var prefix = $"load-a-{run}";
        var baseTime = DateTime.UtcNow;

        var (clientA, _) = await _fixture.LoginAsync(alice);

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var workers = Enumerable.Range(0, workerCount).Select(worker => Task.Run(async () =>
        {
            await gate.Task;
            await Task.Delay(50); // let the first search observe the pre-import state
            var sw = Stopwatch.StartNew();
            var inserted = await ImportInBatchesAsync(tenantA.Id, prefix, worker, batchesPerWorker, batchSize, baseTime);
            sw.Stop();
            _output.WriteLine($"[{DateTime.UtcNow:O}] live import worker {worker} inserted={inserted} rows in {sw.ElapsedMilliseconds} ms ({batchesPerWorker} batches x {batchSize})");
            return inserted;
        })).ToArray();

        var allWorkersDone = false;
        _ = Task.WhenAll(workers).ContinueWith(_ => allWorkersDone = true, TaskScheduler.Default);

        var searchTimer = Stopwatch.StartNew();
        var seenIds = new HashSet<long>();
        var observedCounts = new List<int>();
        var searchFailures = 0;

        gate.SetResult(true);
        var searches = 0;
        while (!allWorkersDone || searches < 20)
        {
            var response = await clientA.GetAsync("/api/candidates/search?pageSize=50");
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
            {
                searchFailures++;
                continue;
            }
            var data = (await response.Content.ReadFromJsonAsync<SearchResponse>())!;
            Assert.Equal(Math.Min(50, data.TotalCount), data.Items.Count);
            Assert.DoesNotContain(data.Items, item => item.Id == alice.Id || item.Id == foreign.Id);
            Assert.All(data.Items, item => Assert.StartsWith("Load A ", item.Name));
            foreach (var item in data.Items) seenIds.Add(item.Id);
            observedCounts.Add(data.TotalCount);
            searches++;
            if (searches > 2000) break; // safety valve
        }
        searchTimer.Stop();

        var insertedPerWorker = await Task.WhenAll(workers);
        Assert.Equal(0, searchFailures);
        Assert.Equal(expectedFinal, insertedPerWorker.Sum());
        Assert.True(searches >= 20, $"only {searches} searches ran");

        // The count never went backwards while rows were being committed, and partial states were observed.
        for (var i = 1; i < observedCounts.Count; i++)
        {
            Assert.True(observedCounts[i] >= observedCounts[i - 1], $"totalCount went backwards: {observedCounts[i - 1]} -> {observedCounts[i]}");
        }
        var partialObservations = observedCounts.Count(count => count > 0 && count < expectedFinal);
        Assert.Contains(observedCounts, count => count == 0);
        Assert.True(partialObservations > 0, "expected at least one search to observe a partially imported tenant");

        // Every candidate id ever returned belongs to tenant A (and none to tenant B or the caller).
        var ownedSeen = await OwnerCountAsync(
            "SELECT count(*) FROM candidates WHERE tenant_id = @tenant AND id = ANY(@ids)",
            ("tenant", NpgsqlDbType.Uuid, tenantA.Id), ("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, seenIds.ToArray()));
        Assert.Equal(seenIds.Count, ownedSeen);
        Assert.DoesNotContain(foreign.Id, seenIds);
        Assert.DoesNotContain(alice.Id, seenIds);

        var final = await ApiTestFixture.SearchAsync(clientA, "pageSize=50");
        Assert.Equal(expectedFinal, final.TotalCount);
        Assert.Equal(50, final.Items.Count);

        _output.WriteLine(
            $"[{DateTime.UtcNow:O}] search loop: {searches} searches in {searchTimer.ElapsedMilliseconds} ms while imports ran; " +
            $"totalCount min={observedCounts.Min()} max={observedCounts.Max()} final={expectedFinal}; " +
            $"partial observations={partialObservations}; failures={searchFailures}; distinct ids seen={seenIds.Count}");
    }

    private async Task<int> ImportInBatchesAsync(Guid tenantId, string prefix, int worker, int batches, int batchSize, DateTime baseTime)
    {
        var totalInserted = 0;
        var sequence = 0;
        for (var batch = 0; batch < batches; batch++)
        {
            var rows = new List<ImportRow>(batchSize);
            for (var i = 0; i < batchSize; i++, sequence++)
            {
                rows.Add(new ImportRow(
                    tenantId,
                    $"{prefix}-w{worker}-{sequence:D5}@import.test",
                    $"Load A {worker}-{sequence}",
                    new DateOnly(1985 + sequence % 20, 1 + sequence % 12, 1 + sequence % 28),
                    Genders[sequence % Genders.Length],
                    Educations[sequence % Educations.Length],
                    $"LoadCity {sequence % 10}",
                    baseTime.AddMinutes(-(sequence % 500)),
                    sequence % 5 == 0 ? null : baseTime.AddMinutes(-(sequence % 200))));
            }

            var result = await ImportAsync(tenantId, rows);
            totalInserted += result.Inserted;
            await Task.Delay(8);
        }
        return totalInserted;
    }

    private static List<ImportRow> MakeRows(Guid tenantId, string emailPrefix, int count, string locationBase, DateTime baseTime)
    {
        var rows = new List<ImportRow>(count);
        for (var i = 0; i < count; i++)
        {
            rows.Add(new ImportRow(
                tenantId,
                $"{emailPrefix}-{i:D5}@import.test",
                $"Import {emailPrefix} {i}",
                new DateOnly(1980 + i % 25, 1 + i % 12, 1 + i % 28),
                Genders[i % Genders.Length],
                Educations[i % Educations.Length],
                $"{locationBase} {i % 7}",
                baseTime.AddMinutes(-i),
                i % 4 == 0 ? null : baseTime.AddHours(-(i % 50))));
        }
        return rows;
    }

    /// <summary>
    /// Imports one batch the same way the bulk loader does: connect as app_user, start a transaction,
    /// set the tenant for RLS, COPY rows into an unlogged temp staging table, then INSERT ... ON CONFLICT
    /// DO NOTHING into candidates. Returns how many rows were actually inserted.
    /// </summary>
    private async Task<ImportResult> ImportAsync(Guid tenantId, IReadOnlyList<ImportRow> rows)
    {
        var stopwatch = Stopwatch.StartNew();
        await using var connection = new NpgsqlConnection(_fixture.AppConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();

        await using (var setTenant = new NpgsqlCommand("SELECT set_config('app.tenant_id', @tenant, true)", connection, transaction))
        {
            setTenant.Parameters.Add(new NpgsqlParameter("tenant", NpgsqlDbType.Text) { Value = tenantId.ToString() });
            await setTenant.ExecuteNonQueryAsync();
        }

        await using (var createStaging = new NpgsqlCommand(
            """
            CREATE TEMP TABLE import_batch (
                tenant_id uuid NOT NULL,
                email text NOT NULL,
                password_hash text NOT NULL,
                name text,
                date_of_birth date,
                gender text,
                education text,
                location text,
                created_at timestamptz NOT NULL,
                last_login_at timestamptz
            ) ON COMMIT DROP
            """, connection, transaction))
        {
            await createStaging.ExecuteNonQueryAsync();
        }

        await using (var writer = connection.BeginTextImport(
            "COPY import_batch (tenant_id, email, password_hash, name, date_of_birth, gender, education, location, created_at, last_login_at) FROM STDIN (FORMAT csv)"))
        {
            foreach (var row in rows)
            {
                var line = string.Join(",",
                    Csv(row.TenantId.ToString()),
                    Csv(row.Email),
                    Csv(ApiTestFixture.SharedPasswordHash),
                    Csv(row.Name),
                    Csv(row.DateOfBirth.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    Csv(row.Gender),
                    Csv(row.Education),
                    Csv(row.Location),
                    Csv(row.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
                    Csv(row.LastLoginAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
                await writer.WriteLineAsync(line);
            }
            await writer.FlushAsync();
        }

        int inserted;
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO candidates
                (tenant_id, email, password_hash, name, date_of_birth, gender, education, location, created_at, last_login_at)
            SELECT tenant_id, email, password_hash, name, date_of_birth, gender, education, location, created_at, last_login_at
            FROM import_batch
            ON CONFLICT (email) DO NOTHING
            """, connection, transaction))
        {
            inserted = await insert.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        stopwatch.Stop();
        return new ImportResult(rows.Count, inserted, stopwatch.ElapsedMilliseconds);
    }

    private static string Csv(string? value)
    {
        if (value is null) return "";
        if (value.Length == 0) return "\"\"";
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        return value;
    }

    private async Task<long> OwnerCountAsync(string sql, params (string Name, NpgsqlDbType Type, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(_fixture.OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, type, value) in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value });
        }
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
