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

    // The tiler's refusal of a point cloud without a coordinate system ("COPC file has no WKT SRS: <path>", the text its
    // cloud reader documents). The plain tile export of libddb keeps the code set of its 1.x exports: it reports the
    // refusal as its generic failure, with no reason; the visualization export reports it as an invalid argument, a code
    // it shares with every refused argument. Neither tells the case apart, so the text does
    private const string NoCoordinateSystem = "COPC file has no WKT SRS";

    /// <summary>
    /// The detail of the answer to a tile of a point cloud that has no coordinate system: 404 with noRetry, as for any
    /// output an entry cannot produce (a thumbnail of a type that has none, the artifact of a failed build).
    /// </summary>
    public const string NoCoordinateSystemMessage =
        "The point cloud has no coordinate system, so it cannot be placed on the map";

    /// <summary>Runs <paramref name="render"/>, the native render of one tile.</summary>
    /// <exception cref="TileOutsideDataException">The tile lies outside the data of the file (404, logged at Debug).</exception>
    /// <exception cref="NotFoundException">The file is a point cloud that has no coordinate system, so it has no tiles
    /// (404, noRetry, <see cref="NoCoordinateSystemMessage"/>).</exception>
    public static byte[] Render(Func<byte[]> render)
    {
        try
        {
            return render();
        }
        // libddb's generic failure, which the index adapter wraps with the context of the call
        catch (InvalidOperationException ex) when (ex.InnerException is DdbException native &&
                                                   Answer(native, ex) is { } answer)
        {
            throw answer;
        }
        // A typed failure, which the index adapter passes through
        catch (DdbException ex) when (Answer(ex, ex) is { } answer)
        {
            throw answer;
        }
    }

    // The answer to the request that `native`, the message libddb set, is (`failure` is what the render threw), or null
    // when it is a failure of the render
    private static NotFoundException? Answer(DdbException native, Exception failure)
    {
        if (native.Message.Contains(OutOfBounds, StringComparison.OrdinalIgnoreCase))
            return new TileOutsideDataException(failure);
        if (native.Message.StartsWith(NoCoordinateSystem, StringComparison.Ordinal))
            return new NotFoundException(NoCoordinateSystemMessage, failure) { NoRetry = true };
        return null;
    }
}
