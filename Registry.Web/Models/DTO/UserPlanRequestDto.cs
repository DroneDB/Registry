using System.Text.Json;
using System.Text.Json.Serialization;

namespace Registry.Web.Models.DTO;

/// <summary>The plan of a user, with the names of the answer of the sign-in service.</summary>
public sealed class UserPlanRequestDto
{
    /// <summary>The plan object.</summary>
    public JsonElement Plan { get; set; }

    /// <summary>The storage quota in MB; left out or null, the stored one stays.</summary>
    [JsonPropertyName("maxStorageMB")]
    public JsonElement MaxStorageMb { get; set; }
}
