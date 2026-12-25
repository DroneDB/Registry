namespace Registry.Web.Exceptions;

/// <summary>
/// A commit that expects a file with a given content and finds another one, or none (HTTP 409): nothing is written.
/// <see cref="Utilities.ApiErrorResponder"/> writes it as the <c>hashMismatch</c> and <c>currentHash</c> members of the
/// ProblemDetails body.
/// </summary>
public sealed class HashMismatchException : ConflictException
{
    /// <summary>Creates the refusal of the replacement of <paramref name="path"/>.</summary>
    /// <param name="path">Dataset-relative path of the file.</param>
    /// <param name="currentHash">The SHA-256 of the file that is there, or null when there is none.</param>
    public HashMismatchException(string path, string? currentHash)
        : base(currentHash == null
            ? $"'{path}' does not exist any more: nothing was written"
            : $"'{path}' changed since it was read: it was not replaced")
    {
        CurrentHash = currentHash;
        // The same commit can never succeed: the file it expects is gone
        NoRetry = true;
    }

    /// <summary>The SHA-256 (lowercase hex) of the file that is there, or null when there is none.</summary>
    public string? CurrentHash { get; }
}
