using System.Collections.Generic;

namespace Registry.Web.Models.DTO;

public class LoginResultDto
{
    public string? UserName { get; set; }
    public bool Success { get; set; }

    /// <summary>The provider found the user by the e-mail address typed as the name: <see cref="UserName"/> is the user's.</summary>
    public bool MatchedByEmail { get; set; }

    public Dictionary<string, object>? Metadata { get; set; }
}