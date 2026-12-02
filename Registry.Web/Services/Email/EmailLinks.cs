using System;

namespace Registry.Web.Services.Email;

/// <summary>
/// The one rule for an address an e-mail links to: absolute http or https. Anything else (<c>javascript:</c>,
/// <c>data:</c>, a relative path a mail client cannot resolve) is never written into an <c>href</c> or <c>src</c>.
/// </summary>
public static class EmailLinks
{
    /// <summary><paramref name="value"/> as an address when it is an absolute http or https URL, otherwise null.</summary>
    public static Uri? WebUrl(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && IsWebUrl(uri) ? uri : null;

    /// <summary>Whether <paramref name="uri"/> is an absolute http or https URL.</summary>
    public static bool IsWebUrl(Uri? uri) =>
        uri is { IsAbsoluteUri: true } && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    /// <summary>
    /// <paramref name="uri"/> as an e-mail writes it (an <c>href</c>, a <c>src</c>, an address in the plain text): the
    /// escaped form, null unless it is an absolute http or https URL. <see cref="Uri.ToString"/> unescapes, so a folder
    /// <c>flight 1</c> or <c>già</c> would be written with a space or the letter itself, which ends the address in plain
    /// text and is not a valid <c>href</c>.
    /// </summary>
    public static string? Address(Uri? uri) => IsWebUrl(uri) ? uri!.AbsoluteUri : null;
}
