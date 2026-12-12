using System;
using System.Linq;

namespace Registry.Web.Services.Hub;

/// <summary>
/// The addresses of Hub pages that the server hands out (share results, e-mails). One place for the Hub's routes, so a
/// change of a route on the Hub side is one change here.
/// </summary>
public static class HubLinks
{
    /// <summary>
    /// The query that makes the Hub open the Preferences window on its Notifications tab (after the login, when the
    /// visitor is not signed in).
    /// </summary>
    public const string NotificationPreferencesPath = "/r?preferences=notifications";

    /// <summary>The path of the dataset page, relative to the Hub root: <c>/r/{org}/{ds}</c>.</summary>
    public static string DatasetPath(string orgSlug, string dsSlug)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orgSlug);
        ArgumentException.ThrowIfNullOrWhiteSpace(dsSlug);

        // Slugs are URL-safe already; escaping keeps the path one segment each if a legacy slug is not
        return $"/r/{Uri.EscapeDataString(orgSlug)}/{Uri.EscapeDataString(dsSlug)}";
    }

    /// <summary>The dataset page under <paramref name="baseUrl"/>; null without a public URL.</summary>
    public static Uri? Dataset(Uri? baseUrl, string orgSlug, string dsSlug) => Under(baseUrl, DatasetPath(orgSlug, dsSlug));

    /// <summary>
    /// The path of the dataset page showing <paramref name="folder"/> (a dataset-relative path such as
    /// <c>images/2024 flight</c>): <c>/r/{org}/{ds}/files/{segment}/{segment}</c>, one percent-encoded segment each; a
    /// leading, trailing or doubled <c>/</c> makes no segment. The dataset path for the root (null, empty or <c>/</c>).
    /// <paramref name="folder"/> is a path the Registry accepted (<c>DatasetPathPolicy</c>: never a <c>.</c> or <c>..</c>
    /// segment); the segments are not checked again here.
    /// </summary>
    public static string DatasetFolderPath(string orgSlug, string dsSlug, string? folder)
    {
        var dataset = DatasetPath(orgSlug, dsSlug);
        var segments = (folder ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);

        return segments.Length == 0
            ? dataset
            : $"{dataset}/files/{string.Join('/', segments.Select(Uri.EscapeDataString))}";
    }

    /// <summary>The dataset page showing <paramref name="folder"/> under <paramref name="baseUrl"/>; null without a public URL.</summary>
    public static Uri? DatasetFolder(Uri? baseUrl, string orgSlug, string dsSlug, string? folder) =>
        Under(baseUrl, DatasetFolderPath(orgSlug, dsSlug, folder));

    /// <summary>
    /// The folder that contains <paramref name="entryPath"/> (a dataset-relative path of a file or folder): everything
    /// before its last <c>/</c>; empty for an entry at the root.
    /// </summary>
    public static string ParentFolder(string? entryPath)
    {
        var path = (entryPath ?? "").TrimEnd('/');
        var slash = path.LastIndexOf('/');

        return slash < 0 ? "" : path[..slash];
    }

    /// <summary>The page of the datasets of an organization under <paramref name="baseUrl"/> (<c>/r/{org}</c>); null without a public URL.</summary>
    public static Uri? Organization(Uri? baseUrl, string orgSlug)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orgSlug);

        return Under(baseUrl, $"/r/{Uri.EscapeDataString(orgSlug)}");
    }

    /// <summary>The query that makes the dataset page open its Tasks tab.</summary>
    public const string TasksTabQuery = "?tab=tasks";

    /// <summary>The Tasks tab of the dataset page under <paramref name="baseUrl"/>; null without a public URL.</summary>
    public static Uri? DatasetTasks(Uri? baseUrl, string orgSlug, string dsSlug) =>
        Under(baseUrl, DatasetPath(orgSlug, dsSlug) + TasksTabQuery);

    /// <summary>The Notifications tab of the Preferences window under <paramref name="baseUrl"/>; null without a public URL.</summary>
    public static Uri? NotificationPreferences(Uri? baseUrl) => Under(baseUrl, NotificationPreferencesPath);

    /// <summary>
    /// <paramref name="path"/> (a Hub path such as <c>/images/x.png</c>) under <paramref name="baseUrl"/>, which may
    /// itself have a path (a Hub served under <c>https://example.org/hub/</c>); null without a public URL.
    /// </summary>
    public static Uri? Under(Uri? baseUrl, string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (baseUrl == null)
            return null;

        // new Uri(base, "/x") would drop the path of the base: resolve against the base as a folder instead
        var folder = baseUrl.AbsoluteUri.EndsWith('/') ? baseUrl : new Uri(baseUrl.AbsoluteUri + "/");
        return new Uri(folder, path.TrimStart('/'));
    }
}
