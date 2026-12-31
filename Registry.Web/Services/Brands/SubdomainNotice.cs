using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Services.Email.Templates;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Brands;

/// <summary>Tells the administrators of the server about a new custom subdomain, by e-mail.</summary>
public sealed class SubdomainNotice
{
    private readonly IEmailService _email;
    private readonly IAdminRecipients _admins;
    private readonly ILogger<SubdomainNotice> _logger;

    public SubdomainNotice(IEmailService email, IAdminRecipients admins, ILogger<SubdomainNotice> logger)
    {
        _email = email;
        _admins = admins;
        _logger = logger;
    }

    /// <summary>
    /// Queues the e-mail. A failure is logged and not thrown: the name is set, and the owner must not be told otherwise.
    /// </summary>
    public Task TellAsync(SubdomainSetEmailModel model, CancellationToken ct = default) => BestEffort.RunAsync(async () =>
    {
        if (!_email.IsEnabled)
            return;

        var recipients = await _admins.GetAsync(ct);
        if (recipients.Count > 0)
            await _email.QueueAsync(SubdomainSetEmailTemplate.Instance, model, recipients, ct);
    }, e => _logger.LogError(e, "The administrators were not told about the custom subdomain {Host}", model.Host), ct);
}
