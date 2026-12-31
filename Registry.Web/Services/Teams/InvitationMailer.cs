using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Models.Email;
using Registry.Web.Services.Email;
using Registry.Web.Services.Email.Templates;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Teams;

/// <summary>One e-mail of invitations: the one link of one address for one or more organizations.</summary>
/// <param name="Email">The invited address.</param>
/// <param name="Token">The token of the link.</param>
/// <param name="InvitedBy">User name of who invites.</param>
/// <param name="Organizations">The organizations of the link and the level in each.</param>
/// <param name="ExpiresAtUtc">When the link stops.</param>
/// <param name="EmailId">The id of the e-mail in the log of the account; null where no e-mail goes out.</param>
public sealed record InvitationLetter(string Email, string Token, string InvitedBy,
    IReadOnlyList<InvitedOrganizationDto> Organizations, DateTime ExpiresAtUtc, string? EmailId);

/// <summary>
/// The links of invitations and their e-mails. An e-mail is sent at once and never through the job queue, which would
/// store the token with the arguments of the job.
/// </summary>
public sealed class InvitationMailer
{
    private readonly IEmailService _email;
    private readonly IEmailComposer _composer;
    private readonly IUrlBuilder _urls;
    private readonly HttpHostOptions _http;
    private readonly ILogger<InvitationMailer> _logger;

    public InvitationMailer(IEmailService email, IEmailComposer composer, IUrlBuilder urls,
        IOptions<HttpHostOptions> http, ILogger<InvitationMailer> logger)
    {
        _email = email;
        _composer = composer;
        _urls = urls;
        _http = http.Value;
        _logger = logger;
    }

    /// <summary>Whether links go by e-mail; else who makes one gets it, to pass it on.</summary>
    public bool SendsEmail => _email.IsEnabled;

    /// <summary>The link to show to who made it, on a server that sends no e-mail.</summary>
    public string AcceptUrl(string token) => Page(_urls.GetLocalHost(), token);

    /// <summary>
    /// Sends the letters one by one. After a failure to reach the mail server the others are not tried: each would
    /// wait for the same timeout. A letter that the server refuses, now or for good, does not stop the others.
    /// </summary>
    /// <param name="letters">The e-mails.</param>
    /// <param name="brand">
    /// The brand of the customer, with the address of its site as <see cref="EmailBranding.BaseUrl"/> when it has one;
    /// null for the brand and the address of the instance.
    /// </param>
    /// <returns>For each letter, whether it was sent.</returns>
    public async Task<bool[]> SendAsync(IReadOnlyList<InvitationLetter> letters, EmailBranding? brand = null)
    {
        var sent = new bool[letters.Count];
        if (!SendsEmail)
            return sent;

        // Only a configured address goes into an e-mail: the Host header of a request can be forged, and a link to
        // another host would hand the token of the invited person to whoever runs it
        var origin = brand?.BaseUrl ?? EmailLinks.WebUrl(_http.ExternalUrlOverride);
        if (origin == null)
        {
            _logger.LogWarning("Invitation e-mails are not sent: AppSettings:ExternalUrlOverride, the public address " +
                               "their links need, is not set");
            return sent;
        }

        for (var i = 0; i < letters.Count; i++)
        {
            var letter = letters[i];
            var link = new Uri(Page(origin.AbsoluteUri.TrimEnd('/'), letter.Token));
            var message = await _composer.ComposeAsync(InvitationEmailTemplate.Instance,
                new InvitationEmailModel(letter.InvitedBy, brand?.AppName, letter.Organizations, link,
                    letter.ExpiresAtUtc),
                [new EmailAddress(letter.Email)], brand);

            try
            {
                sent[i] = await _email.SendNowAsync(message, CancellationToken.None);
            }
            catch (EmailDeliveryException ex) when (ex.RefusedThisEmail)
            {
                _logger.LogError(ex, "An invitation e-mail was not sent: the mail server refused it");
            }
            catch (EmailDeliveryException ex)
            {
                _logger.LogError(ex, "{Count} invitation e-mail(s) not sent: the mail server cannot take them now",
                    letters.Count - i);
                break;
            }
        }

        return sent;
    }

    private static string Page(string origin, string token) => $"{origin}/invite/{token}";
}
