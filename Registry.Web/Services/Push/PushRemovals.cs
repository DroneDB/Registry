using System;
using System.Threading.Tasks;
using Registry.Ports.DroneDB;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Push;

/// <summary>
/// The rule of a push that removes entries: a push is an upload, and one whose delta carries removals also deletes the
/// entries of the dataset the client no longer has, so it takes the right to delete them as a delete request does.
/// A push without removals stays an upload.
/// </summary>
internal static class PushRemovals
{
    /// <summary>
    /// Checks that the current user may delete the entries <paramref name="delta"/> removes from
    /// <paramref name="dataset"/> (nothing is checked when it removes none).
    /// </summary>
    /// <exception cref="Exceptions.ForbiddenException">The delta removes entries and the user may not delete them.</exception>
    public static async Task EnsureMayRemoveAsync(IDatasetAccessResolver access, Dataset dataset, Delta delta)
    {
        ArgumentNullException.ThrowIfNull(delta);

        if (delta.Removes.Length > 0)
            await access.EnsureAccessAsync(dataset, PermissionMatrix.EntryDelete);
    }
}
