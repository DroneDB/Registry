using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Registry.Web.Models.DTO;

public class StampDto
{
    [JsonPropertyName("checksum")]
    public string? Checksum { get; set; }

    [JsonPropertyName("entries")]
    public List<Dictionary<string,string>>? Entries { get; set; }

    [JsonPropertyName("meta")]
    public List<string>? Meta { get; set; }

    /// <summary>
    /// Which dataset the stamp is of (see <c>DatasetId</c>): the same after a rename or a move, another after the dataset
    /// is deleted and created again. Set in the answer of a stamp request; absent in the stamp a client pushes (it is
    /// ignored there) and in the answers of an older Registry.
    /// </summary>
    [JsonPropertyName("datasetId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DatasetId { get; set; }
}