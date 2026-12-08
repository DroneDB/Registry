using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Web.Data;
using Registry.Web.Models;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;

namespace Registry.Web.Utilities.Auth;

public abstract class AccessControlBase
{
    protected IUserAuthSnapshotProvider Snapshots { get; }
    protected RegistryContext Context { get; }
    protected ILogger Logger { get; }

    protected AccessControlBase(IUserAuthSnapshotProvider snapshots, RegistryContext context, ILogger logger)
    {
        Snapshots = snapshots;
        Context = context;
        Logger = logger;
    }

    /// <summary>The capability an access type asks for: the rules are written once, over capabilities.</summary>
    protected static Capability CapabilityOf(AccessType access) =>
        access.ToCapability() ?? throw new ArgumentOutOfRangeException(nameof(access), access, "Not an access type");

    /// <summary>
    /// Checks if a user is deactivated
    /// </summary>
    public async Task<bool> IsUserDeactivated(string? userId)
    {
        if (userId == null) return false;
        return (await Snapshots.GetAsync(userId)).IsDeactivated;
    }

    /// <summary>
    /// Checks if a user has admin privileges
    /// </summary>
    public async Task<bool> IsUserAdmin(string? userId)
    {
        if (userId == null) return false;
        return (await Snapshots.GetAsync(userId)).IsAdmin;
    }

    /// <summary>
    /// Checks that a resource owner exists and is not deactivated: a Public organization of an owner who is not is
    /// neither readable nor listed by those who are not its members
    /// </summary>
    public async Task<bool> IsOwnerActive(string? ownerId)
    {
        return ownerId != null && (await Snapshots.GetAsync(ownerId)).IsActive;
    }
}
