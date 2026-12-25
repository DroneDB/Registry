using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using System.Threading;
using Hangfire.Common;
using NUnit.Framework;
using Registry.Web.Models.Email;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks.Adapters;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary>The labelled parameters of each job type, with their links.</summary>
[TestFixture]
public class JobArgumentRendererTests
{
    /// <summary>A job type the console does not know.</summary>
    public static void Unknown(string orgSlug, int count, List<string> names, CancellationToken cancellationToken)
    {
    }

    private static readonly Guid Dataset = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly JobOrigin Task = new("org", "ds", "u1");

    private const string DatasetLink = "Dataset=ds -> dataset org/ds";
    private const string UserLink = "User=u1 -> user u1";

    private static IEnumerable<TestCaseData> Jobs()
    {
        TestCaseData Row(string name, Job? job, JobOrigin origin, params string[] expected) =>
            new TestCaseData(job, origin, expected).SetArgDisplayNames(name);

        static Job Of<T>(Expression<Action<T>> call) => Job.FromExpression(call);

        yield return Row("build", Of<DdbJobs>(j => j.Build("org", Dataset, "a.tif", true, null)), Task,
            "Organization=org", DatasetLink, "Path=a.tif -> entry org/ds/a.tif", "Force=true", UserLink);
        yield return Row("build with no task", Of<DdbJobs>(j => j.Build("org", Dataset, null, false, null)), new(),
            "Organization=org", $"Dataset reference={Dataset}", "Path=", "Force=false");

        var request = new HeavyToolRequest("raster-export", "1", "org", "ds", "a.tif",
            JsonSerializer.SerializeToElement(new { format = "png", maxSize = 100 }));
        yield return Row("heavy task", Of<HeavyTaskJobWrapper>(j =>
                j.Run("raster-export", "1", JsonSerializer.Serialize(request), null!, CancellationToken.None)), Task,
            "Tool=raster-export", "Tool version=1", "Organization=org", DatasetLink,
            "Path=a.tif -> entry org/ds/a.tif", "Format=png", "Max size=100", UserLink);

        yield return Row("dataset cleanup",
            Of<DatasetCleanupService>(s => s.CleanupDeletedAsync("org", Dataset, null)), new(),
            "Organization=org", $"Dataset reference={Dataset}");

        var message = new EmailMessage([new EmailAddress("jane@example.com", "Jane")], "Hello", "Text body",
            "<p>Body</p>");
        yield return Row("e-mail", Of<SendEmailJob>(j => j.SendAsync(message, CancellationToken.None)), new(),
            "To=Jane <jane@example.com>", "Subject=Hello", "Text=Text body", "HTML=<p>Body</p>");

        yield return Row("recurring job",
            Of<JobIndexSyncService>(s => s.SyncJobIndexStates(null, CancellationToken.None)),
            new(RecurringJobId: "sync-jobindex-states"),
            "Recurring job=sync-jobindex-states -> recurring sync-jobindex-states");

        yield return Row("unknown", Job.FromExpression(() => Unknown("org", 3, new List<string> { "a" }, CancellationToken.None)),
            new(), "Organization=org", "Count=3", """Names=["a"]""");
        yield return Row("job that can not be loaded", null, new(), "Arguments=[\"x\"]");
    }

    [TestCaseSource(nameof(Jobs))]
    public void TheParameters_AreLabelledAndLinked(Job? job, JobOrigin origin, string[] expected)
    {
        var parameters = JobArgumentRenderer.Render(job, origin, job == null ? "[\"x\"]" : null);

        parameters.Select(Text).ShouldBe(expected);
    }

    private static string Text(JobParameter parameter) => $"{parameter.Label}={parameter.Value}" + parameter.Link switch
    {
        null => string.Empty,
        { Kind: JobLinkKind.Dataset } link => $" -> dataset {link.OrgSlug}/{link.DsSlug}",
        { Kind: JobLinkKind.Entry } link => $" -> entry {link.OrgSlug}/{link.DsSlug}/{link.Path}",
        { Kind: JobLinkKind.User } link => $" -> user {link.UserId}",
        var link => $" -> recurring {link.RecurringJobId}"
    };
}
