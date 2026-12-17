using System.Text.Json.Serialization;

namespace Registry.Web.Models.DTO;

public class PushInitResultDto
{
    public string[]? NeededFiles { get; set; }
    public string[]? NeededMeta { get; set; }
    public bool PullRequired { get; set; }

    public string? Token { get; set; }

    /// <summary>
    /// Which dataset the push goes to (see <c>DatasetId</c>), so the client records it with the stamp it syncs to.
    /// Absent when a pull is required: the push is not accepted then.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DatasetId { get; set; }
}