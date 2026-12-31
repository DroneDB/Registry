using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Registry.Web.Models.DTO;

public class LoginResultDto
{
    public string? UserName { get; set; }
    public bool Success { get; set; }

    /// <summary>The provider found the user by the e-mail address typed as the name: <see cref="UserName"/> is the user's.</summary>
    public bool MatchedByEmail { get; set; }

    public Dictionary<string, object>? Metadata { get; set; }

    /// <summary>
    /// When the provider was asked (<see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>), where it answers from a
    /// state of its own that can change until the answer is stored; else null.
    /// </summary>
    [JsonIgnore]
    public long? AskedAt { get; set; }
}