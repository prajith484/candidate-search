using System.Globalization;
using CandidateSearch.Api.Data;
using CandidateSearch.Api.Dtos;
using CandidateSearch.Api.Models;
using CandidateSearch.Api.Validation;
using Microsoft.EntityFrameworkCore;

namespace CandidateSearch.Api.Services;

public sealed record SearchOutcome(int StatusCode, object Body);

/// <summary>
/// Candidate search. All filtering, counting, sorting and paging run in PostgreSQL; only the requested
/// page's rows are returned to the API process. The caller's own row is excluded in SQL.
/// Tenant isolation comes from the EF Core global query filter plus PostgreSQL RLS, both set up by
/// TenantTransactionMiddleware for the JWT's tenant.
/// </summary>
public sealed class CandidateSearchService
{
    private const int MaxPage = 1_000_000;
    private static readonly string[] AllowedGenders = ["Female", "Male", "Other"];
    private static readonly string[] AllowedEducations = ["B.Tech", "M.Tech", "MBA", "MCA", "PhD"];
    private static readonly int[] AllowedPageSizes = [10, 20, 50];
    private static readonly DateOnly MinDate = new(1900, 1, 1);
    private static readonly DateOnly MaxDate = new(2100, 12, 31);

    private readonly AppDbContext _db;

    public CandidateSearchService(AppDbContext db)
    {
        _db = db;
    }

    public async Task<SearchOutcome> SearchAsync(CandidateSearchRequest request, long callerId, CancellationToken ct)
    {
        var errors = new ValidationErrors();
        var query = Parse(request, errors);
        if (query is null)
        {
            return new SearchOutcome(StatusCodes.Status400BadRequest, new ValidationErrorResponse(errors.ToDictionary()));
        }

        // UTC "today" is used both for the age filter bounds and for the age shown in the results.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var candidates = _db.Candidates.AsNoTracking().Where(c => c.Id != callerId);

        if (query.MinAge is { } minAge)
        {
            // age >= minAge  <=>  born on or before (today - minAge years)
            var latestBirthDate = today.AddYears(-minAge);
            candidates = candidates.Where(c => c.DateOfBirth != null && c.DateOfBirth <= latestBirthDate);
        }

        if (query.MaxAge is { } maxAge)
        {
            // age <= maxAge  <=>  born after (today - (maxAge + 1) years)
            var earliestBirthDateExclusive = today.AddYears(-(maxAge + 1));
            candidates = candidates.Where(c => c.DateOfBirth != null && c.DateOfBirth > earliestBirthDateExclusive);
        }

        if (query.Gender is not null)
        {
            candidates = candidates.Where(c => c.Gender == query.Gender);
        }

        if (query.Location is not null)
        {
            // Case-insensitive "contains". % _ \ in user input are escaped so they match literally.
            var pattern = "%" + EscapeLike(query.Location) + "%";
            candidates = candidates.Where(c => c.Location != null && EF.Functions.ILike(c.Location, pattern, "\\"));
        }

        if (query.Education.Count > 0)
        {
            // Bind a local copy so EF translates it as "education IN (...)" (PostgreSQL = ANY).
            var education = query.Education;
            candidates = candidates.Where(c => c.Education != null && education.Contains(c.Education));
        }

        if (query.CreatedFrom is { } createdFrom)
        {
            var fromUtc = createdFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            candidates = candidates.Where(c => c.CreatedAt >= fromUtc);
        }

        if (query.CreatedTo is { } createdTo)
        {
            // Inclusive end date: everything before 00:00 UTC of the following day.
            var toExclusiveUtc = createdTo.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            candidates = candidates.Where(c => c.CreatedAt < toExclusiveUtc);
        }

        if (query.LastLoginFrom is { } lastLoginFrom)
        {
            var fromUtc = lastLoginFrom.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            candidates = candidates.Where(c => c.LastLoginAt != null && c.LastLoginAt >= fromUtc);
        }

        if (query.LastLoginTo is { } lastLoginTo)
        {
            var toExclusiveUtc = lastLoginTo.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            candidates = candidates.Where(c => c.LastLoginAt != null && c.LastLoginAt < toExclusiveUtc);
        }

        var totalCount = await candidates.CountAsync(ct);

        var ordered = ApplySort(candidates, query.SortBy, query.SortDir);
        var rows = await ordered
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(c => new
            {
                c.Id,
                c.Name,
                c.DateOfBirth,
                c.Gender,
                c.Education,
                c.Location,
                c.CreatedAt,
                c.LastLoginAt,
            })
            .ToListAsync(ct);

        var items = rows
            .Select(c => new CandidateSearchItem(
                c.Id,
                c.Name,
                c.DateOfBirth is { } dateOfBirth ? CalculateAge(dateOfBirth, today) : null,
                c.Gender,
                c.Education,
                c.Location,
                c.CreatedAt,
                c.LastLoginAt))
            .ToList();

        var totalPages = totalCount == 0 ? 0 : (totalCount + query.PageSize - 1) / query.PageSize;

        return new SearchOutcome(
            StatusCodes.Status200OK,
            new CandidateSearchResponse(items, totalCount, query.Page, query.PageSize, totalPages));
    }

    internal static int CalculateAge(DateOnly dateOfBirth, DateOnly today)
    {
        var age = today.Year - dateOfBirth.Year;
        if (dateOfBirth.AddYears(age) > today) age--;
        return age;
    }

    private static IQueryable<Candidate> ApplySort(IQueryable<Candidate> query, string sortBy, string sortDir) =>
        (sortBy, sortDir) switch
        {
            ("createdAt", "desc") => query.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id),
            ("createdAt", "asc") => query.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id),

            // (value IS NULL) evaluates to false for rows with a value and true for NULL rows, so
            // ordering by it first with ASC puts missing values last in both directions.
            ("lastLoginAt", "desc") => query
                .OrderBy(c => c.LastLoginAt == null)
                .ThenByDescending(c => c.LastLoginAt)
                .ThenByDescending(c => c.Id),
            ("lastLoginAt", "asc") => query
                .OrderBy(c => c.LastLoginAt == null)
                .ThenBy(c => c.LastLoginAt)
                .ThenBy(c => c.Id),

            // Age descending = oldest first = earliest date of birth first. PostgreSQL sorts NULLs
            // last for ASC by default, which is also what we want for missing dates of birth.
            ("age", "desc") => query.OrderBy(c => c.DateOfBirth).ThenBy(c => c.Id),
            ("age", "asc") => query
                .OrderBy(c => c.DateOfBirth == null)
                .ThenByDescending(c => c.DateOfBirth)
                .ThenBy(c => c.Id),

            _ => throw new InvalidOperationException($"Unsupported sort: {sortBy} {sortDir}"),
        };

    private static CandidateSearchQuery? Parse(CandidateSearchRequest request, ValidationErrors errors)
    {
        var minAge = ParseOptionalInt(request.MinAge, "minAge", "Minimum age", errors);
        if (minAge is < 0 or > 120)
        {
            errors.Add("minAge", "Minimum age must be between 0 and 120.");
            minAge = null;
        }

        var maxAge = ParseOptionalInt(request.MaxAge, "maxAge", "Maximum age", errors);
        if (maxAge is < 0 or > 120)
        {
            errors.Add("maxAge", "Maximum age must be between 0 and 120.");
            maxAge = null;
        }

        if (minAge is not null && maxAge is not null && minAge > maxAge)
        {
            errors.Add("maxAge", "Maximum age must be greater than or equal to minimum age.");
        }

        string? gender = null;
        if (Clean(request.Gender) is { } rawGender)
        {
            gender = AllowedGenders.FirstOrDefault(g => string.Equals(g, rawGender, StringComparison.OrdinalIgnoreCase));
            if (gender is null) errors.Add("gender", "Gender must be Female, Male or Other.");
        }

        var education = new List<string>();
        foreach (var raw in request.Education ?? [])
        {
            if (Clean(raw) is not { } value) continue;

            var canonical = AllowedEducations.FirstOrDefault(e => string.Equals(e, value, StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
            {
                errors.Add("education", "Education must be one of: B.Tech, M.Tech, MBA, MCA, PhD.");
            }
            else if (!education.Contains(canonical))
            {
                education.Add(canonical);
            }
        }

        string? location = null;
        if (Clean(request.Location) is { } rawLocation)
        {
            if (rawLocation.Length > 200) errors.Add("location", "Location must be 200 characters or fewer.");
            else location = rawLocation;
        }

        var createdFrom = ParseOptionalDate(request.CreatedFrom, "createdFrom", "Created from", errors);
        var createdTo = ParseOptionalDate(request.CreatedTo, "createdTo", "Created to", errors);
        if (createdFrom is not null && createdTo is not null && createdFrom > createdTo)
        {
            errors.Add("createdTo", "Created to must be on or after created from.");
        }

        var lastLoginFrom = ParseOptionalDate(request.LastLoginFrom, "lastLoginFrom", "Last login from", errors);
        var lastLoginTo = ParseOptionalDate(request.LastLoginTo, "lastLoginTo", "Last login to", errors);
        if (lastLoginFrom is not null && lastLoginTo is not null && lastLoginFrom > lastLoginTo)
        {
            errors.Add("lastLoginTo", "Last login to must be on or after last login from.");
        }

        var sortBy = "createdAt";
        if (Clean(request.SortBy) is { } rawSortBy)
        {
            sortBy = rawSortBy.ToLowerInvariant() switch
            {
                "createdat" => "createdAt",
                "lastloginat" => "lastLoginAt",
                "age" => "age",
                _ => "",
            };
            if (sortBy.Length == 0) errors.Add("sortBy", "Sort by must be createdAt, lastLoginAt or age.");
        }

        var sortDir = "desc";
        if (Clean(request.SortDir) is { } rawSortDir)
        {
            sortDir = rawSortDir.ToLowerInvariant() switch
            {
                "asc" => "asc",
                "desc" => "desc",
                _ => "",
            };
            if (sortDir.Length == 0) errors.Add("sortDir", "Sort direction must be asc or desc.");
        }

        var page = ParseOptionalInt(request.Page, "page", "Page", errors) ?? 1;
        if (page is < 1 or > MaxPage)
        {
            errors.Add("page", $"Page must be between 1 and {MaxPage}.");
        }

        var pageSize = ParseOptionalInt(request.PageSize, "pageSize", "Page size", errors) ?? 10;
        if (!AllowedPageSizes.Contains(pageSize))
        {
            errors.Add("pageSize", "Page size must be 10, 20 or 50.");
        }

        if (errors.HasErrors) return null;

        return new CandidateSearchQuery(
            minAge, maxAge, gender, location, education,
            createdFrom, createdTo, lastLoginFrom, lastLoginTo,
            sortBy, sortDir, page, pageSize);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int? ParseOptionalInt(string? raw, string field, string label, ValidationErrors errors)
    {
        if (Clean(raw) is not { } value) return null;

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            errors.Add(field, $"{label} must be a whole number.");
            return null;
        }
        return number;
    }

    private static DateOnly? ParseOptionalDate(string? raw, string field, string label, ValidationErrors errors)
    {
        if (Clean(raw) is not { } value) return null;

        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
            date < MinDate || date > MaxDate)
        {
            errors.Add(field, $"{label} must be a valid date in yyyy-MM-dd format.");
            return null;
        }
        return date;
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private sealed record CandidateSearchQuery(
        int? MinAge,
        int? MaxAge,
        string? Gender,
        string? Location,
        List<string> Education,
        DateOnly? CreatedFrom,
        DateOnly? CreatedTo,
        DateOnly? LastLoginFrom,
        DateOnly? LastLoginTo,
        string SortBy,
        string SortDir,
        int Page,
        int PageSize);
}
