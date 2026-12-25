using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using Registry.Ports.DroneDB;
using Registry.Web.Models.Email;
using Registry.Web.Services.HeavyTasks.Models;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

public enum JobLinkKind
{
    Dataset,
    Entry,
    User,
    Recurring
}

/// <summary>What a parameter of a job points to in the Hub.</summary>
public sealed record JobLink(JobLinkKind Kind, string? OrgSlug = null, string? DsSlug = null, string? Path = null,
    string? UserId = null, string? RecurringJobId = null);

/// <summary>One parameter of a job, with its value in full.</summary>
public sealed record JobParameter(string Label, string? Value, JobLink? Link = null);

/// <summary>
/// The arguments of a job as labelled fields. The dataset, heavy-tool and e-mail jobs have their own fields; any other
/// job lists its stored arguments under the names of its parameters. Only administrators see them: nothing is hidden.
/// </summary>
public static class JobArgumentRenderer
{
    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Type[] Infrastructure =
        [typeof(CancellationToken), typeof(PerformContext), typeof(IJobCancellationToken)];

    /// <param name="job">The job, or null when it can not be loaded.</param>
    /// <param name="origin">What the job parameters say of the job: the jobs that name a dataset by its internal
    /// reference get its slug from it.</param>
    /// <param name="rawArguments">The stored arguments of a job that can not be loaded.</param>
    public static IReadOnlyList<JobParameter> Render(Job? job, JobOrigin origin, string? rawArguments = null)
    {
        var fields = new List<JobParameter>();
        if (origin.RecurringJobId is { } recurring)
            fields.Add(new JobParameter("Recurring job", recurring,
                new JobLink(JobLinkKind.Recurring, RecurringJobId: recurring)));

        if (job == null)
        {
            if (rawArguments != null)
                fields.Add(new JobParameter("Arguments", rawArguments));
        }
        else if (IndexedJobTypes.IsHeavyTask(job) && Request(job) is { } request)
            AddHeavyTask(fields, request);
        else if (job.Args is [EmailMessage message, ..])
            AddEmail(fields, message);
        else
            AddArguments(fields, job, origin);

        if (origin.UserId is { } userId && fields.All(f => f.Link?.Kind != JobLinkKind.User))
            fields.Add(User(userId));

        return fields;
    }

    private static HeavyToolRequest? Request(Job job)
    {
        if (job.Args.Count < 3 || job.Args[2] is not string json)
            return null;

        try
        {
            return JsonSerializer.Deserialize<HeavyToolRequest>(json);
        }
        catch (JsonException)
        {
            // Listed as the raw arguments of the job
            return null;
        }
    }

    private static void AddHeavyTask(List<JobParameter> fields, HeavyToolRequest request)
    {
        fields.Add(new JobParameter("Tool", request.ToolId));
        fields.Add(new JobParameter("Tool version", request.Version));
        fields.Add(new JobParameter("Organization", request.OrgSlug));
        fields.Add(Dataset(request.OrgSlug, request.DsSlug));
        if (request.Path != null)
            fields.Add(Entry("Path", request.Path, request.OrgSlug, request.DsSlug));

        if (request.Params.ValueKind == JsonValueKind.Object)
            fields.AddRange(request.Params.EnumerateObject()
                .Select(p => new JobParameter(Label(p.Name), Text(p.Value))));
        else if (request.Params.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            fields.Add(new JobParameter("Parameters", Text(request.Params)));
    }

    private static void AddEmail(List<JobParameter> fields, EmailMessage message)
    {
        void Addresses(string label, IReadOnlyList<EmailAddress> addresses)
        {
            if (addresses.Count > 0)
                fields.Add(new JobParameter(label, string.Join(", ", addresses.Select(Address))));
        }

        Addresses("To", message.To);
        Addresses("Cc", message.Cc);
        Addresses("Bcc", message.Bcc);
        if (message.ReplyTo is { } replyTo)
            fields.Add(new JobParameter("Reply to", Address(replyTo)));
        fields.Add(new JobParameter("Subject", message.Subject));
        fields.Add(new JobParameter("Text", message.TextBody));
        if (message.HtmlBody != null)
            fields.Add(new JobParameter("HTML", message.HtmlBody));
    }

    private static void AddArguments(List<JobParameter> fields, Job job, JobOrigin origin)
    {
        var arguments = job.Method.GetParameters()
            .Zip(job.Args, (parameter, value) => (Type: parameter.ParameterType, Name: parameter.Name ?? string.Empty,
                Value: value))
            .Where(a => !Infrastructure.Contains(a.Type))
            .ToList();

        // The dataset the arguments, or else the job parameters, name
        string? Argument(string name) => arguments.FirstOrDefault(a => a.Name == name).Value as string;
        var orgSlug = Argument("orgSlug") ?? origin.OrgSlug;
        var dsSlug = Argument("dsSlug") ?? origin.DsSlug;
        var known = orgSlug != null && dsSlug != null;

        foreach (var (_, name, value) in arguments)
        {
            fields.Add(name switch
            {
                "orgSlug" => new JobParameter("Organization", Text(value)),
                "dsSlug" when known => Dataset(orgSlug!, dsSlug!),
                "internalRef" when known => Dataset(orgSlug!, dsSlug!),
                "internalRef" => new JobParameter("Dataset reference", Text(value)),
                "path" or "inputPath" or "outputPath" when known && value is string path =>
                    Entry(Label(name), path, orgSlug!, dsSlug!),
                "userId" when value is string userId => User(userId),
                // The jobs of earlier releases name their dataset by its folder
                _ when value is IDDB ddb => new JobParameter("Dataset folder", ddb.DatasetFolderPath),
                _ => new JobParameter(Label(name), Text(value))
            });
        }
    }

    private static JobParameter Dataset(string orgSlug, string dsSlug) =>
        new("Dataset", dsSlug, new JobLink(JobLinkKind.Dataset, orgSlug, dsSlug));

    private static JobParameter Entry(string label, string path, string orgSlug, string dsSlug) =>
        new(label, path, new JobLink(JobLinkKind.Entry, orgSlug, dsSlug, path));

    private static JobParameter User(string userId) =>
        new("User", userId, new JobLink(JobLinkKind.User, UserId: userId));

    private static string Address(EmailAddress address) =>
        address.DisplayName is { Length: > 0 } name ? $"{name} <{address.Address}>" : address.Address;

    // "nearDist" and "NearDist" -> "Near dist"
    private static string Label(string name) => name.Length == 0
        ? name
        : char.ToUpperInvariant(name[0]) + string.Concat(name.Skip(1)
            .Select(c => char.IsUpper(c) ? " " + char.ToLowerInvariant(c) : c.ToString()));

    private static string? Text(object? value) => value switch
    {
        null => null,
        string text => text,
        bool flag => flag ? "true" : "false",
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        JsonElement element => element.GetRawText(),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        // Not the serializer of Hangfire, whose global settings add the type names to what an administrator reads
        _ => JsonSerializer.Serialize(value, value.GetType(), Readable)
    };
}
