using Microsoft.Extensions.Logging;
using Registry.Web.Identity.Models;

namespace Registry.Web.Services.JobsConsole;

/// <summary>The one line the console logs for each job an administrator acted on: who, what, on which job and how it went.</summary>
internal static class JobAudit
{
    public const string Done = "done";
    public const string Refused = "refused";

    private const string Line =
        "Job action by administrator {AdminId} ({AdminName}): {Action} of job {JobId}: {Result}";

    public static void Write(ILogger logger, User? admin, string action, string jobId, string? refusal)
    {
        if (refusal == null)
            logger.LogInformation(Line, admin?.Id, admin?.UserName, action, jobId, Done);
        else
            logger.LogInformation(Line + " {Reason}", admin?.Id, admin?.UserName, action, jobId, Refused, refusal);
    }
}
