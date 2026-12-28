namespace CandidateSearch.Api.Dtos;

/// <summary>
/// Query-string parameters for GET /api/candidates/search. Everything is bound as text and validated
/// by CandidateSearchService so that errors use the same { "errors": { "field": [...] } } shape as auth.
/// Empty or whitespace values are treated as "not supplied" (HTML forms submit empty fields).
/// </summary>
public sealed class CandidateSearchRequest
{
    public string? MinAge { get; set; }
    public string? MaxAge { get; set; }
    public string? Gender { get; set; }
    public string? Location { get; set; }
    public string[]? Education { get; set; }
    public string? CreatedFrom { get; set; }
    public string? CreatedTo { get; set; }
    public string? LastLoginFrom { get; set; }
    public string? LastLoginTo { get; set; }
    public string? SortBy { get; set; }
    public string? SortDir { get; set; }
    public string? Page { get; set; }
    public string? PageSize { get; set; }
}

public sealed record CandidateSearchItem(
    long Id,
    string? Name,
    int? Age,
    string? Gender,
    string? Education,
    string? Location,
    DateTime CreatedAt,
    DateTime? LastLoginAt);

public sealed record CandidateSearchResponse(
    List<CandidateSearchItem> Items,
    int TotalCount,
    int Page,
    int PageSize,
    int TotalPages);
