using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Registry.Common;

namespace Registry.Web.Utilities.Auth;

/// <summary>Where the plan of an account stands.</summary>
public enum PlanState
{
    /// <summary>The sign-in service said nothing: the account works, without a team and without branding.</summary>
    Unknown,

    /// <summary>The account has a plan.</summary>
    Active,

    /// <summary>The account has no plan.</summary>
    None
}

/// <summary>
/// The plan of an account as the Registry reads it: the object <c>plan</c> that the sign-in service sends, stored in the
/// metadata of the user. This is the one reader of that object. A missing boolean of it is false, a missing number is 0
/// and a number that is <c>null</c> is no limit.
/// </summary>
/// <param name="State">Whether the account has a plan.</param>
/// <param name="Trial">The plan is a trial.</param>
/// <param name="Name">The name of the plan, to show to people; empty when the account has none.</param>
/// <param name="MaxEditors">Editors the account may have, itself included; null for no limit.</param>
/// <param name="MaxViewers">Viewers the account may have; null for no limit.</param>
/// <param name="Branding">The plan includes a brand on shared pages.</param>
/// <param name="Subdomain">The plan includes a custom subdomain.</param>
/// <param name="PoweredBy">Shared pages say which software runs them.</param>
public sealed record AccountPlan(PlanState State, bool Trial, string Name, int? MaxEditors, int? MaxViewers,
    bool Branding, bool Subdomain, bool PoweredBy)
{
    /// <summary>The metadata key the plan is stored under, the name the sign-in service uses.</summary>
    public const string MetadataKey = "plan";

    /// <summary>Every feature and no limit: each account of a server whose sign-in service sends no plans.</summary>
    public static readonly AccountPlan Unlimited = new(PlanState.Active, false, "", null, null, true, true, false);

    /// <summary>The plan of an account that the sign-in service has not described.</summary>
    public static readonly AccountPlan Unknown = new(PlanState.Unknown, false, "", 1, 0, false, false, true);

    /// <summary>No plan.</summary>
    public static readonly AccountPlan None = new(PlanState.None, false, "", 0, 0, false, false, true);

    /// <summary>The plan lets the owner work with other people: more than one editor, or any viewer.</summary>
    public bool HasTeam => State == PlanState.Active && (MaxEditors is null or > 1 || MaxViewers is null or > 0);

    /// <summary>
    /// The plan in force for a user with <paramref name="metadata"/>: what is stored when the sign-in service sends
    /// plans (<paramref name="sentByProvider"/>), else <see cref="Unlimited"/>.
    /// </summary>
    public static AccountPlan InForce(Dictionary<string, object>? metadata, bool sentByProvider) =>
        sentByProvider ? Stored(metadata) : Unlimited;

    /// <summary>
    /// The plan written in <paramref name="metadata"/>; <see cref="Unknown"/> when it has none, or one that cannot be read.
    /// </summary>
    public static AccountPlan Stored(Dictionary<string, object>? metadata) =>
        metadata != null && metadata.TryGetValue(MetadataKey, out var value) && TryRead(value, out var plan)
            ? plan
            : Unknown;

    /// <summary>
    /// Reads the value of <see cref="MetadataKey"/>: false when it is not an object, or a field of it has a value of
    /// another kind (text for a boolean, a negative number).
    /// </summary>
    /// <param name="value">The value, plain or a <see cref="JsonElement"/>.</param>
    /// <param name="plan">The plan read.</param>
    public static bool TryRead(object? value, [NotNullWhen(true)] out AccountPlan? plan)
    {
        plan = null;
        if ((value is JsonElement element ? PlainValue.From(element) : value) is not IDictionary<string, object?> fields)
            return false;

        if (!TryFlag(fields, "active", out var active) || !TryFlag(fields, "trial", out var trial) ||
            !TryLimit(fields, "maxEditors", out var maxEditors) || !TryLimit(fields, "maxViewers", out var maxViewers) ||
            !TryFlag(fields, "branding", out var branding) || !TryFlag(fields, "subdomain", out var subdomain) ||
            !TryFlag(fields, "poweredBy", out var poweredBy) ||
            fields.TryGetValue("name", out var name) && name is not (null or string))
            return false;

        plan = active
            ? new AccountPlan(PlanState.Active, trial, name as string ?? "", maxEditors, maxViewers, branding, subdomain,
                poweredBy)
            : None;
        return true;
    }

    private static bool TryFlag(IDictionary<string, object?> fields, string key, out bool flag)
    {
        flag = false;
        if (!fields.TryGetValue(key, out var value))
            return true;
        if (value is not bool set)
            return false;
        flag = set;
        return true;
    }

    private static bool TryLimit(IDictionary<string, object?> fields, string key, out int? limit)
    {
        limit = 0;
        if (!fields.TryGetValue(key, out var value))
            return true;
        switch (value)
        {
            case null:
                limit = null;
                return true;
            case long number and >= 0 and <= int.MaxValue:
                limit = (int)number;
                return true;
            case int number and >= 0:
                limit = number;
                return true;
            default:
                return false;
        }
    }
}
