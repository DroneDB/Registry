using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Registry.Web.Exceptions;

namespace Registry.Web.Services.Teams;

/// <summary>
/// The refusals of invitations that the Hub tells apart by their <c>code</c> (the full-team one is
/// <see cref="SeatLimitException"/>).
/// </summary>
internal static class InvitationRefusals
{
    /// <summary>The link is unknown, cancelled or used: one answer for all three.</summary>
    public static NotFoundException Gone() => new("This invitation is no longer open");

    public static CodedRefusalException AccountExists() =>
        Conflict("accountExists", "This address already has an account: sign in with its password");

    public static CodedRefusalException OtherAddress(string accountName, string? accountAddress) =>
        Conflict("otherAddress", "The account has another address than the invited one",
            new Dictionary<string, object?>
            {
                ["accountName"] = accountName,
                ["accountAddress"] = accountAddress
            });

    public static CodedRefusalException OwnOrganization() =>
        Conflict("ownOrganization", "This account is the owner of an organization of the invitation");

    public static CodedRefusalException ClosesData(IReadOnlyList<string> organizations) =>
        Conflict("closesData", "Public data and share links of your organizations close when you join",
            new Dictionary<string, object?> { ["organizations"] = organizations });

    public static CodedRefusalException SignInNeeded(string accountName) =>
        Conflict("signInNeeded", "Sign in again to accept the invitation",
            new Dictionary<string, object?> { ["accountName"] = accountName });

    public static CodedRefusalException DifferentOwners() =>
        Conflict("differentOwners", "The organizations of one invitation must have the same owner");

    private static CodedRefusalException Conflict(string code, string message,
        IReadOnlyDictionary<string, object?>? members = null) =>
        new(StatusCodes.Status409Conflict, code, message, members);
}
