using System;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;

namespace Registry.Web.Services.Objects;

/// <summary>
/// The one translation of the native tile render's refusals that are answers to the request, not failures of the render:
/// every tile render (the plain tile of the Registry and of the OGC layers, the visualization tile) runs through it inside
/// its cache flight, so the cache and the API log such an answer as the client error it is. Any other failure passes
/// through unchanged and stays a server fault.
/// </summary>
internal static class TileRenders
{
    // libddb's message of a tile outside the data (raster: "Out of bounds", point cloud: "Out of bounds [...]"); libddb
    // reports it as its generic failure (DDBERR_EXCEPTION, no reason), so its message is all that tells it apart
    private const string OutOfBounds = "Out of bounds";

    /// <summary>Runs <paramref name="render"/>, the native render of one tile.</summary>
    /// <exception cref="TileOutsideDataException">The tile lies outside the data of the file (404, logged at Debug).</exception>
    public static byte[] Render(Func<byte[]> render)
    {
        try
        {
            return render();
        }
        catch (Exception ex) when (NativeMessage(ex)?.Contains(OutOfBounds, StringComparison.OrdinalIgnoreCase) == true)
        {
            throw new TileOutsideDataException(ex);
        }
    }

    // The message libddb set: of its generic failure, which the index adapter wraps with the context of the call, or of
    // a typed one, which it passes through
    private static string? NativeMessage(Exception ex) => ex switch
    {
        InvalidOperationException { InnerException: DdbException inner } => inner.Message,
        DdbException ddb => ddb.Message,
        _ => null
    };
}
