using System.Text.Json.Serialization;

namespace Registry.Web.Models.DTO;

public class UserDto
{
    public string? UserName { get; set; }
    public string? Email { get; set; }
        
    public string[]? Roles { get; set; }
    public string[]? Organizations { get; set; }

    /// <summary>What the plan gives the signed-in user: only in the answer about oneself (<c>GET /users/me</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CurrentAccountDto? Account { get; set; }
}

/// <summary>What the Hub needs to know about the plan of the signed-in user.</summary>
/// <param name="Service">The account works: it is not without a plan, or it is an administrator.</param>
/// <param name="Team">The user may work with other people in their organizations.</param>
/// <param name="Branding">The plan includes a brand on shared pages.</param>
/// <param name="Guest">A user without a plan, who only works in the organizations of others.</param>
/// <param name="OwnsOrganizations">The user owns at least one organization.</param>
public sealed record CurrentAccountDto(bool Service, bool Team, bool Branding, bool Guest, bool OwnsOrganizations);
