using System;
using Microsoft.Extensions.Logging;

namespace Registry.Web.Exceptions;

/// <summary>
/// A tile outside the data of its file (HTTP 404, "Tile out of bounds"): an ordinary answer, as a map asks for every tile
/// of its view and many of them lie beyond the edges of a raster or a point cloud. Logged at Debug, never as a failure of
/// the render.
/// </summary>
public sealed class TileOutsideDataException : NotFoundException
{
    /// <summary>The detail of the answer.</summary>
    public const string OutOfBoundsMessage = "Tile out of bounds";

    /// <summary>Creates the answer to the render that refused the tile.</summary>
    /// <param name="inner">The refusal of the renderer.</param>
    public TileOutsideDataException(Exception inner) : base(OutOfBoundsMessage, inner)
    {
    }

    /// <inheritdoc />
    public override LogLevel Level => LogLevel.Debug;
}
