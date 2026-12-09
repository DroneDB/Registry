using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Registry.Web.Exceptions;
using Registry.Web.Filters;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Models;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// Common authorization for the OGC controllers and the MVT endpoint: resolves the dataset of the
/// {orgSlug}/{dsSlug} route values through <see cref="IDatasetAccessResolver"/> with
/// <see cref="PermissionMatrix.DatasetRead"/>, whose scoped grant the managers of the request then reuse. Re-uses the
/// JWT cookie auth pipeline and accepts Basic auth (handled by BasicAuthFilter: each controller declares
/// <see cref="Filters.BasicAuthenticationAttribute"/>, which runs before this filter, so the access check
/// sees the Basic user). A refusal or a client error is written in the OGC exception envelope of the
/// request; the status and message of every exception other than a refused access come from
/// <see cref="ApiExceptionClassifier"/>, like the JSON API.
/// </summary>
public class OgcAuthorizationFilter : IAsyncAuthorizationFilter
{
    private readonly IDatasetAccessResolver _access;
    private readonly ILogger<OgcAuthorizationFilter> _logger;

    public OgcAuthorizationFilter(IDatasetAccessResolver access, ILogger<OgcAuthorizationFilter> logger)
    {
        _access = access;
        _logger = logger;
    }

    /// <summary>
    /// Whether this filter checks the access of <paramref name="endpoint"/> (the OGC services, the vector tiles): every
    /// refusal there is an exception report of its service, also a 401 of the authorization middleware, which runs
    /// before this filter (<c>RegistryAuthorizationResultHandler</c>).
    /// </summary>
    public static bool Guards(Endpoint? endpoint) =>
        endpoint?.Metadata.GetOrderedMetadata<ServiceFilterAttribute>()
            .Any(f => f.ServiceType == typeof(OgcAuthorizationFilter)) == true;

    /// <summary>
    /// The exception report of a refusal of <paramref name="request"/>, in the format of the service and version it
    /// asks for (a 401 on /wfs must not be reported as a WMS 1.3.0 ServiceExceptionReport).
    /// </summary>
    public static string ExceptionReport(HttpRequest request, string code, string message)
    {
        ArgumentNullException.ThrowIfNull(request);
        var service = OgcServiceResolver.DetectService(request.Path.Value);
        var version = OgcServiceResolver.NegotiateVersion(service, request.Query);
        return OgcServiceResolver.FormatException(service, version, code, message);
    }

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var rv = context.RouteData.Values;
        var orgSlug = rv.TryGetValue("orgSlug", out var os) ? os?.ToString() : null;
        var dsSlug = rv.TryGetValue("dsSlug", out var ds) ? ds?.ToString() : null;

        if (string.IsNullOrWhiteSpace(orgSlug) || string.IsNullOrWhiteSpace(dsSlug))
        {
            Fail(context, 400, "MissingParameterValue", "Missing organization or dataset slug");
            return;
        }

        try
        {
            await _access.ResolveAsync(orgSlug, dsSlug, PermissionMatrix.DatasetRead, ct: context.HttpContext.RequestAborted);
        }
        catch (ForbiddenException)
        {
            // A signed-in caller who lacks access gets 403; an anonymous one 401 with the Basic
            // challenge, so the OGC client asks for credentials
            var status = ApiExceptionClassifier.AccessDeniedStatus(
                context.HttpContext.User.Identity?.IsAuthenticated == true);
            if (status == StatusCodes.Status401Unauthorized)
                BasicAuthFilter.SendBasicAuthRequest(context.HttpContext.Response);
            Fail(context, status, OgcExceptionFilter.OgcCodeFor(status),
                status == StatusCodes.Status401Unauthorized
                    ? "Authentication required to access this dataset"
                    : "The current user cannot access this dataset");
        }
        catch (NotFoundException)
        {
            Fail(context, StatusCodes.Status404NotFound, "NotFound",
                $"Dataset '{orgSlug}/{dsSlug}' not found");
        }
        catch (Exception ex)
        {
            // Any other error (an invalid slug, a busy index): the API's status and message, logged once
            var d = ApiExceptionClassifier.Classify(ex, context.HttpContext);
            _logger.Log(d.Level, ex, "OGC authorization failed: {Path}", context.HttpContext.Request.Path);
            if (ApiExceptionClassifier.IsClientGone(d))
            {
                // Nobody reads an exception report any more
                context.Result = new StatusCodeResult(d.StatusCode);
                return;
            }

            if (d.RetryAfterSeconds is { } retryAfter)
                context.HttpContext.Response.Headers.RetryAfter =
                    retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Fail(context, d.StatusCode, OgcExceptionFilter.OgcCodeFor(d.StatusCode), d.Message);
        }
    }

    private static void Fail(AuthorizationFilterContext context, int status, string code, string message)
    {
        context.Result = new ContentResult
        {
            Content = ExceptionReport(context.HttpContext.Request, code, message),
            ContentType = OgcExceptionFormatter.ContentType,
            StatusCode = status
        };
    }
}
