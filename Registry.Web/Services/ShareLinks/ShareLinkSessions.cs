using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Registry.Web.Utilities.Auth;

namespace Registry.Web.Services.ShareLinks;

/// <summary>
/// Scoped <see cref="IShareLinkSessions"/>. The session is a cookie on the path of the dataset whose value is a Data
/// Protection payload: the link, the version of its password and the end of the session. It does not hold the end date
/// of the link, which an editor can move: everything about the link is read from its record on each request.
/// </summary>
public sealed class ShareLinkSessions : IShareLinkSessions
{
    /// <summary>Name of the cookie.</summary>
    public const string CookieName = "ddb-link";

    /// <summary>How long a session lasts from the moment the link is opened.</summary>
    public static readonly TimeSpan Duration = TimeSpan.FromHours(24);

    private const string ProtectorPurpose = "Registry.ShareLinks.Session";

    // What a cookie says: not yet checked against the link
    private sealed record Payload(Guid LinkId, int PasswordVersion, DateTimeOffset EndsAt);

    private readonly IHttpContextAccessor _http;
    private readonly RegistryContext _context;
    private readonly ShareLinkCache _cache;
    private readonly IDataProtector _protector;
    private readonly IUserAuthSnapshotProvider _snapshots;
    private readonly TimeProvider _time;

    // The cookie of the request, read once: a listing asks about many datasets
    private readonly Lazy<Payload?> _payload;

    public ShareLinkSessions(IHttpContextAccessor http, RegistryContext context, ShareLinkCache cache,
        IDataProtectionProvider protection, IUserAuthSnapshotProvider snapshots, TimeProvider time)
    {
        _http = http;
        _context = context;
        _cache = cache;
        _protector = protection.CreateProtector(ProtectorPurpose);
        _snapshots = snapshots;
        _time = time;
        _payload = new Lazy<Payload?>(ReadCookie);
    }

    public async Task<ShareLinkSnapshot?> FindAsync(Dataset dataset)
    {
        ArgumentNullException.ThrowIfNull(dataset);

        var payload = _payload.Value;
        var now = _time.GetUtcNow();
        if (payload == null || payload.EndsAt <= now)
            return null;

        var link = await _cache.GetOrLoadAsync(ShareLinkCache.KeyOf(payload.LinkId), () => LoadAsync(payload.LinkId));

        // The dataset is the one of the link row, never the one the path of the cookie names
        if (link == null || link.DatasetId != dataset.Id || link.PasswordVersion != payload.PasswordVersion ||
            ShareLinkState.IsEnded(link.ExpiresAtUtc, now))
            return null;

        var ownerId = dataset.Organization.OwnerId;
        return ownerId != null && (await _snapshots.GetAsync(ownerId)).IsActive ? link : null;
    }

    public void Start(DatasetShareLink link)
    {
        ArgumentNullException.ThrowIfNull(link);

        var context = _http.HttpContext ??
                      throw new InvalidOperationException("A link session needs a request");
        var endsAt = _time.GetUtcNow() + Duration;

        var value = _protector.Protect(string.Join('|', link.Id.ToString("N"),
            link.PasswordVersion.ToString(CultureInfo.InvariantCulture),
            endsAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)));

        // The path keeps the sessions of different datasets apart; a second link of one dataset replaces the first
        var path = context.Request.PathBase.Add(
            $"/{RoutesHelper.OrganizationsRadix}/{link.Dataset.Organization.Slug}/{RoutesHelper.DatasetRadix}/{link.Dataset.Slug}");

        var options = AuthCookieOptions.For(context.Request, path.Value!);
        options.Expires = endsAt;
        context.Response.Cookies.Append(CookieName, value, options);
    }

    private Task<ShareLinkSnapshot?> LoadAsync(Guid linkId) =>
        _context.DatasetShareLinks
            .AsNoTracking()
            .Where(l => l.Id == linkId)
            .Select(l => new ShareLinkSnapshot(l.Id, l.DatasetId, l.PasswordVersion, l.ExpiresAtUtc, l.HideDownloads))
            .FirstOrDefaultAsync();

    // Any cookie this server did not write (another key, another purpose, another shape) is no session
    private Payload? ReadCookie()
    {
        var cookie = _http.HttpContext?.Request.Cookies[CookieName];
        if (string.IsNullOrEmpty(cookie))
            return null;

        string value;
        try
        {
            value = _protector.Unprotect(cookie);
        }
        catch (CryptographicException)
        {
            return null;
        }

        var parts = value.Split('|');
        return parts.Length == 3 &&
               Guid.TryParseExact(parts[0], "N", out var linkId) &&
               int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var version) &&
               long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var endsAt)
            ? new Payload(linkId, version, DateTimeOffset.FromUnixTimeMilliseconds(endsAt))
            : null;
    }
}
