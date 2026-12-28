using CandidateSearch.Api.Auth;
using CandidateSearch.Api.Dtos;
using CandidateSearch.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CandidateSearch.Api.Controllers;

[ApiController]
[Route("api/candidates")]
[Authorize]
public sealed class CandidatesController : ControllerBase
{
    private readonly CandidateSearchService _search;
    private readonly CurrentUser _currentUser;

    public CandidatesController(CandidateSearchService search, CurrentUser currentUser)
    {
        _search = search;
        _currentUser = currentUser;
    }

    /// <summary>
    /// Searches candidates in the caller's tenant. The caller's own row is never returned.
    /// All filters, the total count, sorting and paging are evaluated by PostgreSQL.
    /// </summary>
    /// <remarks>
    /// Dates use yyyy-MM-dd and are inclusive UTC days. Education can be repeated
    /// (education=B.Tech&amp;education=MBA). Sort by: createdAt (default), lastLoginAt, age.
    /// Sort direction: desc (default) or asc. Page size: 10 (default), 20 or 50.
    /// </remarks>
    [HttpGet("search")]
    [ProducesResponseType(typeof(CandidateSearchResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Search([FromQuery] CandidateSearchRequest request, CancellationToken ct)
    {
        var callerId = _currentUser.CandidateId;
        if (callerId is null) return Unauthorized(new ErrorResponse("Unauthorized."));

        var outcome = await _search.SearchAsync(request, callerId.Value, ct);
        return StatusCode(outcome.StatusCode, outcome.Body);
    }
}
