namespace Registry.Ports;

/// <summary>
/// Wire contract of the remote ThumbnailGenerator host (<c>POST /generate-thumbnail</c>), shared by the
/// client adapter (<c>RemoteThumbnailGenerator</c>) and the host's request handler.
/// </summary>
public static class ThumbnailHostContract
{
    /// <summary>Request header carrying the shared token; the host rejects requests without it.</summary>
    public const string TokenHeaderName = "X-Thumbnail-Token";

    /// <summary>
    /// The host's answer to a request the file of which is the error (its reader refused its content,
    /// <see cref="DroneDB.DdbInvalidContentException"/>): 422, with the message as a plain text body. The client
    /// adapter raises the same exception again, so the caller answers it as it answers a local render.
    /// </summary>
    public const int RefusedFileStatus = 422;
}
