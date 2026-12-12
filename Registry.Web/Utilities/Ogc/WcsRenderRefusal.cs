using System;
using System.Text.RegularExpressions;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// What a WCS client reads when libddb refuses to render a coverage (an invalid argument): its refusal of a render above
/// the raster budget of one request, in the words of this service with the numbers of libddb; its refusal of the CRS
/// the client asked the output in (an EPSG code PROJ does not know), as the refusal of that parameter that lists the
/// CRSs (<see cref="OgcOutputCrs.Unsupported"/>); and any other refusal without the name of the libddb function that
/// raised it. libddb gives these refusals no reason code, so they are known by the words of their message, here only.
/// </summary>
public static partial class WcsRenderRefusal
{
    /// <summary>The locator of a refusal for the size of a render, when the version of the request names no parameter for it.</summary>
    public const string SizeLocator = "size";

    // libddb (raster_region.cpp, requireWarpBudget): "renderRasterRegion: the region would need 2.75 GiB of raster data
    // (8192 x 8192 pixels, 11 bands of 4 bytes), more than the 2.00 GiB limit: ask a smaller size or fewer bands"
    [GeneratedRegex(@"the region would need (?<need>\d+(\.\d+)?) GiB of raster data \((?<width>\d+) x (?<height>\d+) " +
                    @"pixels, (?<bands>\d+ bands?) of (?<sample>\d+ bytes?)\), more than the (?<limit>\d+(\.\d+)?) GiB limit",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex BudgetRefusal();

    // libddb (raster_region.cpp, through requireSrsUserInput): "Invalid output CRS: EPSG:999999", for an output CRS that
    // PROJ does not know. The box is always in a CRS of OgcCrs, so libddb never refuses its CRS here.
    private const string CrsRefusal = "Invalid output CRS";

    // The name of the libddb function that prefixes its messages ("renderRasterRegion: ...")
    [GeneratedRegex(@"^render[A-Za-z]+:\s*", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionPrefix();

    /// <summary>The OGC exception (400, InvalidParameterValue) a WCS client gets for a refusal of libddb.</summary>
    /// <param name="refusal">The refusal of libddb.</param>
    /// <param name="outputCrs">The CRS the client asked the output in, null when it asked none.</param>
    /// <param name="sizeParameter">The parameter of the request that sets the size, the locator of a refusal for it.</param>
    public static OgcException ToOgcException(DdbInvalidArgumentsException refusal, OgcOutputCrs? outputCrs = null,
        string sizeParameter = SizeLocator)
    {
        ArgumentNullException.ThrowIfNull(refusal);
        var message = refusal.Message;
        var budget = BudgetRefusal().Match(message);
        if (budget.Success)
            return new OgcException("InvalidParameterValue",
                $"The coverage would need {Number(budget, "need")} GiB of raster data ({budget.Groups["width"].Value} x " +
                $"{budget.Groups["height"].Value} pixels, {budget.Groups["bands"].Value} of {budget.Groups["sample"].Value}), " +
                $"above the {Number(budget, "limit")} GiB limit of one request. Ask for a subset or a smaller size " +
                "(SCALESIZE, SCALEFACTOR, WIDTH, HEIGHT).", 400, sizeParameter);

        var text = FunctionPrefix().Replace(message, string.Empty);
        if (outputCrs != null && text.StartsWith(CrsRefusal, StringComparison.Ordinal))
            return outputCrs.Unsupported();
        if (text.Length > 0) text = char.ToUpperInvariant(text[0]) + text[1..];
        return new OgcException("InvalidParameterValue", text, 400);
    }

    // A number as libddb wrote it, without the zero decimals: 2.00 is 2, 2.50 is 2.5
    private static string Number(Match match, string group)
    {
        var text = match.Groups[group].Value;
        return text.Contains('.', StringComparison.Ordinal) ? text.TrimEnd('0').TrimEnd('.') : text;
    }
}
