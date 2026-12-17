namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// The parameters of a GetCoverage that set the size of the coverage, the locators of a refusal for it: a width above
/// the side the service renders names <see cref="Width"/>, else a height above it <see cref="Height"/> (the width is
/// checked first, as for any size), and a size whose pixels together are above the budget, which no side makes alone,
/// names <see cref="Pixels"/>. A version whose request has no parameter for each side (WCS 1.1 GridOffsets, the
/// SCALESIZE or SCALEFACTOR of WCS 2.0, the native size of a subset) uses <see cref="Unnamed"/>.
/// </summary>
/// <param name="Width">The parameter that sets the width.</param>
/// <param name="Height">The parameter that sets the height.</param>
/// <param name="Pixels">The parameter named for a size above the pixel budget.</param>
public sealed record WcsSizeParameters(string Width, string Height, string Pixels)
{
    /// <summary>The locators of a request that names no parameter for the size: <see cref="WcsRenderRefusal.SizeLocator"/>.</summary>
    public static readonly WcsSizeParameters Unnamed =
        new(WcsRenderRefusal.SizeLocator, WcsRenderRefusal.SizeLocator, WcsRenderRefusal.SizeLocator);
}
