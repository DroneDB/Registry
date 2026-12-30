using System.Collections.Generic;
using System.Threading.Tasks;
using Registry.Web.Models.Email;
using Registry.Web.Services.Email;

namespace Registry.Web.Services.Ports;

/// <summary>Turns a template and its model into a message, inside the shared layout.</summary>
public interface IEmailComposer
{
    /// <summary>The message of <paramref name="emailTemplate"/> for <paramref name="model"/>, to <paramref name="recipients"/>.</summary>
    /// <param name="emailTemplate">The kind of e-mail.</param>
    /// <param name="model">The values it shows.</param>
    /// <param name="recipients">Who gets it.</param>
    /// <param name="branding">
    /// The brand of a customer: name, sender name, logo, accent colour and links; null for that of the instance
    /// (<see cref="IBrandEmails"/> says which one a message wears).
    /// </param>
    Task<EmailMessage> ComposeAsync<TModel>(EmailTemplate<TModel> emailTemplate, TModel model,
        IReadOnlyList<EmailAddress> recipients, EmailBranding? branding = null);
}
