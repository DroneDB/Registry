using System;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Registry.Web.Exceptions;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// The query parameters an operation of the OGC API takes (<c>OgcApiController</c>, the ones <see cref="OgcApiDefinition"/>
/// declares for it), as an action filter: a request that names another one is refused with a 400, as OGC API – Features
/// Part 1 requires (OGC 17-069r4, <c>/req/core/query-param-unknown</c>), so that a misspelled <c>limt</c> or a parameter
/// of another API is not served as if it had been read. Names are compared in any case, as the parameters are read.
/// <para>
/// <c>f</c>, the media type a client asks for, is one of them wherever the operation has <see cref="Formats"/>: its
/// value must be one of those (the only representation of an operation is the one it serves), never ignored.
/// </para>
/// </summary>
/// <param name="parameters">The parameters of the operation, <c>f</c> excepted (<see cref="Formats"/>).</param>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OgcApiQueryAttribute(params string[] parameters) : ActionFilterAttribute
{
    /// <summary>The name of the parameter that asks for a representation.</summary>
    public const string FormatParameter = "f";

    /// <summary>The values of <c>f</c> that the operation serves; none when it takes no <c>f</c>.</summary>
    public string[] Formats { get; init; } = ["json"];

    /// <summary>The parameters of the operation, <c>f</c> excepted.</summary>
    public string[] Parameters => parameters;

    public override void OnActionExecuting(ActionExecutingContext context) =>
        Require(context.HttpContext.Request.Query, Parameters, Formats);

    /// <summary>Refuses the query of a request that names a parameter other than <paramref name="known"/> (and
    /// <c>f</c>, when <paramref name="formats"/> has values), or an <c>f</c> that is none of the values.</summary>
    /// <exception cref="OgcException">InvalidParameterValue (400) with the parameter as locator.</exception>
    public static void Require(IQueryCollection query, string[] known, string[] formats)
    {
        foreach (var key in query.Keys)
        {
            var isFormat = formats.Length > 0 && string.Equals(key, FormatParameter, StringComparison.OrdinalIgnoreCase);
            if (isFormat || known.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)))
                continue;
            var takes = formats.Length > 0 ? [.. known, FormatParameter] : known;
            throw new OgcException("InvalidParameterValue", takes.Length == 0
                ? $"Unknown query parameter '{key}': this operation takes none"
                : $"Unknown query parameter '{key}': this operation takes {string.Join(", ", takes)}", 400, key);
        }

        if (formats.Length == 0 || OgcRequestParser.GetValue(query, FormatParameter) is not { } format)
            return;
        if (!formats.Any(f => string.Equals(f, format, StringComparison.OrdinalIgnoreCase)))
            throw new OgcException("InvalidParameterValue",
                $"f '{format}' is not served; use {string.Join(" or ", formats)}", 400, FormatParameter);
    }
}
