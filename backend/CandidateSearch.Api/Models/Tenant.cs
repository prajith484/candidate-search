namespace CandidateSearch.Api.Models;

public class Tenant
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string InviteCode { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}
