using Registry.Web.Exceptions;

namespace Registry.Web.Utilities.Ogc;

/// <summary>
/// The CRS a client asks the output of a render in (WCS 1.0 RESPONSE_CRS, WCS 2.0 OUTPUTCRS), read by
/// <see cref="OgcCrs.ParseOutput"/>.
/// </summary>
/// <param name="Reference">The reference as the client wrote it.</param>
/// <param name="Parameter">The parameter that carried it.</param>
/// <param name="Code">The authority code libddb renders in (<c>EPSG:n</c>).</param>
public sealed record OgcOutputCrs(string Reference, string Parameter, string Code)
{
    /// <summary>
    /// The OGC exception (400, InvalidParameterValue) of a reference that names no CRS the server renders: one that is not
    /// a CRS of <see cref="OgcCrs"/> nor an EPSG code, or an EPSG code that libddb does not know. It lists the CRSs.
    /// </summary>
    public OgcException Unsupported() => new("InvalidParameterValue",
        $"The CRS '{Reference}' of {Parameter} is not supported; use one of {string.Join(", ", OgcCrs.SupportedNames)} " +
        "or another EPSG code", 400, Parameter);
}
