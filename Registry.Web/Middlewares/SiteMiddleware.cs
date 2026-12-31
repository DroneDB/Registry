using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Registry.Web.Data;
using Registry.Web.Exceptions;
using Registry.Web.Services.Brands;
using Registry.Web.Services.Ports;

namespace Registry.Web.Middlewares;

/// <summary>
/// Decides what a host under the base domain of the sites gets, before anything else answers it: the site of an owner
/// (<see cref="RequestSite"/>), a redirect to the main address when the owner has a name but no right to it now, or 404
/// for a name nobody has and for a site an administrator stopped. Every other host goes on as it came.
/// </summary>
public sealed class SiteMiddleware : IMiddleware
{
    private readonly SiteAddresses _addresses;
    private readonly SiteDirectory _sites;
    private readonly IUserAuthSnapshotProvider _accounts;
    private readonly RegistryContext _context;

    public SiteMiddleware(SiteAddresses addresses, SiteDirectory sites, IUserAuthSnapshotProvider accounts,
        RegistryContext context)
    {
        _context = context;
        _addresses = addresses;
        _sites = sites;
        _accounts = accounts;
    }

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (_addresses.NameOf(context.Request.Host) is not { } name)
        {
            await next(context);
            return;
        }

        var site = await _sites.FindAsync(name, _context);
        if (site == null)
            _sites.WarnUnknown(context.Request.Host.Host);

        // A stopped site is gone also when its owner has no right to the name
        if (site == null || site.Stopped)
            throw new NotFoundException("There is no site at this address") { NoRetry = true };

        if (!(await _accounts.GetAsync(site.OwnerId)).HasSite)
        {
            // The links of the customer keep working. 307 keeps the method and the body of a write, which a 302 lets a
            // client turn into a read that looks like a success
            var read = HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method);
            context.Response.StatusCode = read
                ? StatusCodes.Status302Found
                : StatusCodes.Status307TemporaryRedirect;
            context.Response.Headers.Location = _addresses.MainOrigin + PathAndQueryOf(context);
            return;
        }

        new RequestSite(site.BrandId, site.OwnerId, _addresses.SiteOrigin(name)!, _addresses.MainOrigin!).Set(context);
        await next(context);
    }

    // As it was requested, still percent-encoded (the path of a file may hold %2F). A host that does not fill the raw
    // target, or a target in absolute form, gives the path encoded again
    private static string PathAndQueryOf(HttpContext context)
    {
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        return raw is ['/', ..]
            ? raw
            : context.Request.PathBase.ToUriComponent() + context.Request.Path.ToUriComponent() +
              context.Request.QueryString.ToUriComponent();
    }
}
