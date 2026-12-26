namespace Registry.Web.Models.DTO;

/// <summary>
/// Request body for the video rescan. Selects the scope like the cleanup and rescan endpoints, and both
/// members are optional (the body itself may be left out):
/// - both null -> every dataset in every organization
/// - only OrganizationSlug set -> every dataset in that organization
/// - both set -> that dataset
/// </summary>
public class RescanVideosRequestDto
{
    /// <summary>Organization slug, or null for all organizations.</summary>
    public string? OrganizationSlug { get; set; }

    /// <summary>Dataset slug, or null for all datasets of the scope. Requires OrganizationSlug.</summary>
    public string? DatasetSlug { get; set; }
}
