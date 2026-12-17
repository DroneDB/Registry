using System;
using Registry.Web.Models;
using Registry.Web.Services.Managers;

namespace Registry.Web.Utilities.Auth;

/// <summary>
/// The client-facing message of every refused access check: one per rule, so a client sees the
/// same text for the same refusal whatever the endpoint. The status is 401 for
/// an anonymous caller and 403 for a signed-in one.
/// </summary>
public static class AccessDeniedMessages
{
    /// <summary>Message of the <c>Admin</c> policy and of admin-only business rules.</summary>
    public const string AdminRequired = "Only administrators can perform this operation";

    /// <summary>Message of a 401 of the authorization middleware: no valid credentials (none, or an expired token).</summary>
    public const string NotSignedIn = "Not signed in";

    /// <summary>Message of a 403 of the authorization middleware for a rule that has no message of its own.</summary>
    public const string OperationRefused = "The current user is not allowed to perform this operation";

    /// <summary>Message of the rules that only the administrators of an organization (its owner, a member with the Admin permission, an administrator of the instance) pass.</summary>
    public const string OrganizationAdminRequired = "Only organization administrators can perform this operation";

    /// <summary>Message of the rules that only the members of an organization (and the administrators of the instance) pass.</summary>
    public const string OrganizationMemberRequired = "Only members of the organization can perform this operation";

    /// <summary>
    /// Message of the refusal of a share that would replace the running share of another user on the same dataset: the
    /// replace rolls that share back, which deletes the files it added, and only who may delete files there may do that.
    /// </summary>
    public const string RunningShareOfAnotherUser =
        "Another user's upload to this dataset is still running: replacing it would delete the files it added, which " +
        "needs the right to delete files in this dataset";

    /// <summary>
    /// Message of the refusal of a user whose account is deactivated, on any rule: it says only that the session has
    /// ended, never why, and names no dataset or organization.
    /// </summary>
    public const string SessionEnded = "The session has ended";

    /// <summary>The refusal of <paramref name="access"/> to a dataset.</summary>
    public static string Dataset(AccessType access) => $"The current user is not allowed to {Verb(access)} this dataset";

    /// <summary>The refusal of <paramref name="access"/> to an organization.</summary>
    public static string Organization(AccessType access) =>
        $"The current user is not allowed to {Verb(access)} this organization";

    /// <summary>
    /// The refusal of a row of the permission matrix: the action the user lacks the right for, in plain words
    /// (<see cref="PermissionAction.Refused"/>), so that a refused move says it is a move and not the capability it
    /// needs. An action of the administrators of an organization has the message of the administrator rules.
    /// </summary>
    public static string Of(PermissionAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return action.Capability == Capability.Admin
            ? OrganizationAdminRequired
            : $"The current user is not allowed to {action.Refused}";
    }

    private static string Verb(AccessType access) => access switch
    {
        AccessType.Read => "read",
        AccessType.Write => "write to",
        AccessType.Delete => "delete",
        _ => throw new ArgumentOutOfRangeException(nameof(access), access, null)
    };
}
