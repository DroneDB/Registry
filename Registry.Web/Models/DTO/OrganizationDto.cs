using System;
using System.ComponentModel.DataAnnotations;
using Registry.Common;
using Registry.Web.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Utilities;

namespace Registry.Web.Models.DTO;

/// <summary>
/// What the current user may do in an organization: one boolean for each capability of the permission matrix
/// (<see cref="Capability"/>) and whether the user is a member, which the Hub reads with the rows of the matrix to decide
/// every guarded action: a row grants its capability's boolean, and a row that is
/// <see cref="PermissionAction.MembersOnly"/> also needs <see cref="IsMember"/>, as the server decides it.
/// </summary>
public class OrganizationPermissionsDto
{
    /// <summary>The user holds the Read capability (any level).</summary>
    public bool CanRead { get; set; }

    /// <summary>The user holds the Write capability (Read/Write and above).</summary>
    public bool CanWrite { get; set; }

    /// <summary>The user holds the Delete capability (Read/Write/Delete and above).</summary>
    public bool CanDelete { get; set; }

    /// <summary>The user holds the Admin capability (Admin, the owner, a server administrator).</summary>
    public bool CanAdmin { get; set; }

    /// <summary>The user may manage the members: the same level as <see cref="CanAdmin"/>.</summary>
    public bool CanManageMembers { get; set; }

    /// <summary>
    /// The user is a member of the organization (any level), its owner or a server administrator: false for a user who
    /// only reads a public organization, whose <see cref="CanRead"/> is that public read. The actions that are
    /// <see cref="PermissionAction.MembersOnly"/> (the read of the tasks of its datasets) need it.
    /// </summary>
    public bool IsMember { get; set; }

    public static OrganizationPermissionsDto FromPermissions(OrganizationPermissions permissions)
    {
        return new OrganizationPermissionsDto
        {
            CanRead = Capability.Read.IsGrantedBy(permissions),
            CanWrite = Capability.Write.IsGrantedBy(permissions),
            CanDelete = Capability.Delete.IsGrantedBy(permissions),
            CanAdmin = Capability.Admin.IsGrantedBy(permissions),
            CanManageMembers = permissions.CanManageMembers(),
            IsMember = true
        };
    }

    /// <summary>The permissions of a user who is not a member of a public organization: its public read, no member action.</summary>
    public static readonly OrganizationPermissionsDto ReadOnly = new()
    {
        CanRead = true,
        CanWrite = false,
        CanDelete = false,
        CanAdmin = false,
        CanManageMembers = false,
        IsMember = false
    };
}

/// <summary>
/// An organization as the API answers it (output only: what a client may send is
/// <see cref="OrganizationRequestDto"/>).
/// </summary>
public class OrganizationDto
{
    public string? Slug { get; set; }

    public string? Name { get; set; }
    public string? Description { get; set; }
    public DateTime CreationDate { get; set; }
    public string? Owner { get; set; }

    public bool IsPublic { get; set; }

    /// <summary>
    /// Where the logo of the organization is, <c>/orgs/{slug}/logo?v={version}</c> (relative to the server; the version
    /// changes when the logo is replaced). Null when the organization has no logo.
    /// </summary>
    public string? LogoUrl { get; set; }

    /// <summary>The id of the brand of the owner, when others see it; null otherwise. Its logo is <c>/brands/{id}/logo</c>.</summary>
    public Guid? BrandId { get; set; }

    /// <summary>
    /// How many datasets the organization has. Null for callers that are not its owner, an administrator or a
    /// member (and in the public list).
    /// </summary>
    public int? DatasetCount { get; set; }

    /// <summary>
    /// When the newest change reached the index of one of its datasets (its creation date when it has none that can be
    /// read). Null for callers that are not its owner, an administrator or a member (and in the public list).
    /// </summary>
    public DateTime? LastModified { get; set; }

    /// <summary>
    /// The permissions of the current user in this organization.
    /// </summary>
    public OrganizationPermissionsDto? Permissions { get; set; }
}

/// <summary>The answer of a logo upload: where the logo is now (<see cref="OrganizationDto.LogoUrl"/>).</summary>
public class OrganizationLogoDto
{
    public string? LogoUrl { get; set; }
}

/// <summary>
/// What a client sends to create (<c>POST /orgs</c>) or edit (<c>PUT /orgs/{org}</c>) an organization, as a form.
/// The members of the answer that a client does not set (<c>CreationDate</c>, <c>Permissions</c>) are not here, so a
/// request cannot bind them. <see cref="Owner"/> is a user id: only an administrator may name an owner other than
/// the caller (<c>OrganizationsManager</c> refuses anybody else with 403). Members the client sends that are not
/// listed are ignored.
/// </summary>
public class OrganizationRequestDto
{
    // Not [Required]: a name with no Latin letter or digit and no slug is refused for the name (D-035), with its own
    // message, before the missing slug is (the service refuses a create without a valid slug); an edit ignores it
    public string? Slug { get; init; }

    [Required]
    [MaxLength(SlugRules.NameMaxLength, ErrorMessage = SlugRules.NameTooLongMessage)]
    public string Name { get; init; } = null!;

    [MaxLength(SlugRules.DescriptionMaxLength, ErrorMessage = SlugRules.DescriptionTooLongMessage)]
    public string? Description { get; init; }

    public string? Owner { get; init; }

    public bool IsPublic { get; init; }
}
