using System;
using System.Linq;
using System.Threading.Tasks;
using Registry.Web.Models.Email;
using Registry.Web.Services.BuildNotifications;
using Registry.Web.Services.Email.Templates;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Email;

/// <summary><see cref="IBuildNotificationComposer"/> with the current text of <see cref="BuildNotificationEmailTemplate"/>.</summary>
public sealed class BuildNotificationComposer : IBuildNotificationComposer
{
    private readonly IEmailComposer _composer;
    private readonly EditableEmailTemplates _templates;
    private readonly IBrandEmails _brands;

    public BuildNotificationComposer(IEmailComposer composer, EditableEmailTemplates templates, IBrandEmails brands)
    {
        _composer = composer ?? throw new ArgumentNullException(nameof(composer));
        _templates = templates ?? throw new ArgumentNullException(nameof(templates));
        _brands = brands ?? throw new ArgumentNullException(nameof(brands));
    }

    /// <inheritdoc />
    public async Task<EmailMessage> ComposeAsync(EmailAddress recipient, BuildNotificationModel model)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentNullException.ThrowIfNull(model);

        var template = BuildNotificationEmailTemplate.Instance;
        var text = _templates.Current(template).Parsed;

        var branding = await _brands.OfOrganizationsAsync([.. model.Ordered.Select(b => b.OrgSlug)]);

        return await _composer.ComposeAsync(template, new BuildNotificationEmailModel(model, text), [recipient], branding);
    }
}
