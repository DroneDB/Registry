using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Identity.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Shares;

/// <summary>The dataset a share goes to, and whether the request created it (a rollback of the batch then deletes it).</summary>
public sealed record ShareTarget(Dataset Dataset, bool Created);

/// <summary>
/// The dataset a share goes to: the tagged one (created when missing; its running batches rolled back), a new one in the
/// tagged organization, or a new one in the user's default organization (created when missing). A dataset the request
/// creates has the visibility of <see cref="ShareInitDto.Visibility"/> (Public when the request has none: <c>ddb share</c>
/// and older clients, D-009) and, when the request has no dataset slug, a slug made from <see cref="ShareInitDto.DatasetName"/>
/// (§7.1: <see cref="SlugSuffix"/>) or a random one when it has no name.
/// </summary>
public sealed class ShareTargets
{
    private readonly IDatasetResolver _datasets;
    private readonly ShareOwnOrganization _ownOrganization;
    private readonly ShareDatasetCreation _creation;
    private readonly ShareBatchRollback _rollback;
    private readonly IDatasetAccessResolver _access;
    private readonly ILogger<ShareTargets> _logger;

    public ShareTargets(IDatasetResolver datasets, ShareOwnOrganization ownOrganization, ShareDatasetCreation creation,
        ShareBatchRollback rollback, IDatasetAccessResolver access, ILogger<ShareTargets> logger)
    {
        _access = access;
        _datasets = datasets;
        _ownOrganization = ownOrganization;
        _creation = creation;
        _rollback = rollback;
        _logger = logger;
    }

    /// <summary>
    /// The dataset the share goes to. <paramref name="beforeWrite"/> gets the id of the owner of the organization it goes
    /// to (null: none) once the user's access to write there is checked and before anything is created or rolled back: a
    /// refusal there (the storage quota, FR-XC-26) changes nothing, and an organization the user may not write to is
    /// refused for its access, whatever the state of its owner (SEC-003).
    /// </summary>
    public async Task<ShareTarget> ResolveAsync(ShareInitDto parameters, User currentUser,
        Func<string?, Task>? beforeWrite = null)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(currentUser);
        beforeWrite ??= _ => Task.CompletedTask;

        Dataset dataset;
        var created = true;
        var visibility = parameters.Visibility ?? Visibility.Public;
        var tag = parameters.Tag.ToTag();

        // If no tag is specified but OrgSlug is, treat it as "create new dataset in that org"
        // This lets callers specify a destination org without requiring a full "org/dataset" tag.
        if (tag == null && !string.IsNullOrWhiteSpace(parameters.OrgSlug))
        {
            if (!parameters.OrgSlug.IsValidSlug())
                throw new BadRequestException($"Organization slug is not valid: '{parameters.OrgSlug}'");

            // Use a synthetic tag with only the org; dataset slug is null so a new one is generated below
            tag = new TagDto(parameters.OrgSlug, null);
        }

        // No organization requested
        if (tag?.OrganizationSlug == null)
        {
            if (tag?.DatasetSlug != null)
                throw new BadRequestException("Cannot specify a dataset without an organization");

            _logger.LogInformation("No organization and dataset specified");

            var orgSlug = await _ownOrganization.SlugForAsync(currentUser, () => beforeWrite(currentUser.Id));

            _logger.LogInformation("Using default user organization '{OrgSlug}'", orgSlug);

            dataset = await _creation.CreateNewAsync(orgSlug, parameters.DatasetName, visibility);

            _logger.LogInformation("Created new dataset '{DsSlug}', creating batch", dataset.Slug);
        }
        else
        {
            // Check if the requested organization exists
            var organization = await _datasets.GetOrganizationAsync(tag.OrganizationSlug, safe: true, withTracking: true);

            if (organization == null)
                throw new BadRequestException($"Cannot find organization '{tag.OrganizationSlug}'");

            _logger.LogInformation("Organization found");

            // If no dataset is specified, we create a new one with a random slug
            if (tag.DatasetSlug == null)
            {
                await EnsureMayCreateInAsync(organization, beforeWrite);
                dataset = await _creation.CreateNewAsync(tag.OrganizationSlug, parameters.DatasetName, visibility);

                _logger.LogInformation("Dataset created");
            }
            else
            {
                var existing = await _datasets.GetDatasetAsync(tag.OrganizationSlug, tag.DatasetSlug, safe: true,
                    withTracking: true);

                // Create dataset if not exists
                if (existing == null)
                {
                    await EnsureMayCreateInAsync(organization, beforeWrite);
                    _logger.LogInformation("Dataset '{DatasetSlug}' not found, creating it", tag.DatasetSlug);

                    dataset = await _creation.CreateAsync(tag.OrganizationSlug, tag.DatasetSlug, parameters.DatasetName,
                        visibility);

                    _logger.LogInformation("Dataset created");
                }
                else
                {
                    // A new batch replaces the running ones (who may upload to the dataset only)
                    await _access.EnsureAccessAsync(existing, PermissionMatrix.EntryUpload);
                    await beforeWrite(existing.Organization.OwnerId);
                    await _rollback.RollbackRunningAsync(existing);
                    dataset = existing;
                    created = false;
                }
            }
        }

        return new ShareTarget(dataset, created);
    }

    // The check of the creation of a dataset in the organization (as DatasetsManager.AddNew makes it), then
    // beforeWrite with its owner
    private async Task EnsureMayCreateInAsync(Organization organization, Func<string?, Task> beforeWrite)
    {
        await _access.ResolveOrganizationAsync(organization.Slug, PermissionMatrix.DatasetCreate);
        await beforeWrite(organization.OwnerId);
    }
}
