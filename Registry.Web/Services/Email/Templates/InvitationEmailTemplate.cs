using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Teams;

namespace Registry.Web.Services.Email.Templates;

/// <summary>
/// What an invitation e-mail shows. Besides the names of the brand and of the organizations it holds no text that a
/// customer typed: the e-mail goes to people who did not ask for it.
/// </summary>
/// <param name="InvitedBy">User name of who invites.</param>
/// <param name="BrandName">Name of the brand of the customer, or null: the e-mail shows that of the instance.</param>
/// <param name="Organizations">The organizations of the link and the level in each.</param>
/// <param name="Link">The address of the invitation page.</param>
/// <param name="ExpiresAtUtc">When the link stops.</param>
public sealed record InvitationEmailModel(string InvitedBy, string? BrandName,
    IReadOnlyList<InvitedOrganizationDto> Organizations, Uri Link, DateTime ExpiresAtUtc)
{
    /// <summary>The end of the link as the e-mail writes it.</summary>
    public string EndsOn => ExpiresAtUtc.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);

    /// <summary>The words before the list of organizations.</summary>
    public string Invites => Organizations.Count == 1
        ? "invites you to this organization:"
        : "invites you to these organizations:";
}

/// <summary>The e-mail with the link of an invitation.</summary>
public sealed class InvitationEmailTemplate : EmailTemplate<InvitationEmailModel, InvitationEmail>
{
    /// <summary>The template (it has no state).</summary>
    public static readonly InvitationEmailTemplate Instance = new();

    /// <summary>The label of the button.</summary>
    public const string Accept = "Accept the invitation";

    /// <summary>The sentence for a person who did not expect the e-mail.</summary>
    public const string NotExpected = "You did not expect this? Ignore this e-mail, and nothing happens.";

    private InvitationEmailTemplate()
    {
    }

    /// <inheritdoc />
    public override string Subject(InvitationEmailModel model, EmailBranding branding)
    {
        var customer = model.BrandName ??
                       InvitationRules.CustomerName(model.Organizations.Select(o => o.Name).ToList());

        // A name is one line of the subject whatever it holds
        return string.Concat($"{customer} invites you".Select(c => char.IsControl(c) ? ' ' : c));
    }

    /// <inheritdoc />
    public override string Text(InvitationEmailModel model, EmailBranding branding)
    {
        var text = new StringBuilder(model.InvitedBy);
        if (model.BrandName != null)
            text.Append(" of ").Append(model.BrandName);
        text.Append(' ').Append(model.Invites).Append("\n\n");

        foreach (var organization in model.Organizations)
            text.Append("- ").Append(organization.Name).Append(": ")
                .Append(InvitationRules.LevelWords(organization.Permissions)).Append('\n');

        text.Append('\n').Append(Accept).Append(": ").Append(EmailLinks.Address(model.Link)).Append('\n');
        text.Append("\nThe link works until ").Append(model.EndsOn).Append(".\n\n").Append(NotExpected);
        return text.ToString();
    }
}
