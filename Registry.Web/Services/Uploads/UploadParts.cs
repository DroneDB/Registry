using System;
using Microsoft.AspNetCore.Http;
using Registry.Ports.DroneDB;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.Uploads;

/// <summary>The result of one file of an upload request: the entry it became or the error that stopped it.</summary>
public sealed record UploadPartOutcome(string Path, EntryDto? Entry, Exception? Error)
{
    /// <summary>
    /// The outcome of <paramref name="part"/> once it is indexed: its entry, with the hash and the size of the file that
    /// was uploaded (computed while it was received). The index may answer the entry of a file that another upload put at
    /// the path meanwhile: a client given the hash of that one would replace it later as if it were its own.
    /// </summary>
    public static UploadPartOutcome Indexed(StreamedPart part, Entry entry)
    {
        var dto = entry.ToDto();
        dto.Hash = part.File.Hash.Sha256;
        dto.Size = part.File.Hash.Size;
        return new UploadPartOutcome(part.Path, dto, null);
    }

    public UploadPartResultDto ToDto(bool authenticated)
    {
        if (Error == null)
            return new UploadPartResultDto { Path = Path, Status = StatusCodes.Status201Created, Entry = Entry };

        var d = ApiExceptionClassifier.Classify(Error, authenticated);
        return new UploadPartResultDto
        {
            Path = Path,
            Status = d.StatusCode,
            Error = d.Message,
            ConflictPath = (Error as NameClashException)?.ConflictPath,
            // Only a transient error is worth sending again; a final upload status never is (UploadRetryRule)
            Retryable = !UploadRetryRule.NoRetry(d, Error) && d.StatusCode is StatusCodes.Status503ServiceUnavailable
                or StatusCodes.Status429TooManyRequests
        };
    }
}

/// <summary>A file moved into the dataset and waiting for (or past) its index step.</summary>
public sealed class MovedUploadPart(StreamedPart part, string localPath, bool replacedFile = false)
{
    public StreamedPart Part { get; } = part;
    public string LocalPath { get; } = localPath;

    /// <summary>Whether the move overwrote a file that held the path: the old content is gone, so the file cannot be withdrawn.</summary>
    public bool ReplacedFile { get; } = replacedFile;
    public Entry? Entry { get; set; }
    public Exception? Error { get; set; }
}
