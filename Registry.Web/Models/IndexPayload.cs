using System;

namespace Registry.Web.Models;

public record IndexPayload(
    string OrgSlug,
    string DsSlug,
    string? Hash,
    string? UserId,
    string? Queue = null,
    string? Path = null,
    // Processing Platform (Layer 1) additions - safe defaults keep all existing call sites working.
    string ToolId = "build",
    string ToolVersion = "1",
    string? RequestHash = null,
    string? ParentJobId = null,
    string? WorkflowExecutionId = null,
    // Heavy tasks (FR-XC-25, D-013): the files the task writes (a JSON array) and the label of its target files
    string? OutputPathsJson = null,
    string? TargetLabel = null,
    // The write record the task starts with (FR-XC-27): the dataset created for it at submit, so that a rollback finds it
    // from the first moment the task exists, whatever happens to the job
    string? WriteRecordJson = null,
    // The processing node the task runs on (photogrammetry), recorded from the moment the task exists
    TaskNode? Node = null,
    // The build key libddb named for the entry when its build was queued (EntryBuild.BuildKey): the end of the build
    // compares it with the key the entry has then, to tell a key that changed from a build that built nothing
    string? BuildKey = null)
{
    public void EnsureValid()
    {
        if (string.IsNullOrWhiteSpace(OrgSlug)) throw new ArgumentException("OrgSlug is required", nameof(OrgSlug));
        if (string.IsNullOrWhiteSpace(DsSlug))  throw new ArgumentException("DsSlug is required", nameof(DsSlug));
    }
}

/// <summary>
/// The processing node a task runs on, as it was when the task was submitted: kept in the task's record, so the history
/// still tells where a task ran after the node was renamed or deleted, or its organization was.
/// </summary>
/// <param name="Id">The id of the node (the one the stored parameters name).</param>
/// <param name="Source">Where the node comes from: <see cref="NodeSources"/>.</param>
/// <param name="Label">The title of the node, at most <see cref="MaxLabelLength"/> characters.</param>
/// <param name="Host">The host the node lives at (<c>host</c> or <c>host:port</c>), for a node an organization added; null for
/// the others. Shown only to those who may write to the dataset.</param>
public sealed record TaskNode(string Id, string Source, string? Label, string? Host = null)
{
    /// <summary>The longest label the record keeps (the <c>NodeLabel</c> column).</summary>
    public const int MaxLabelLength = 100;

    /// <summary>The label as the record keeps it: trimmed and cut to <see cref="MaxLabelLength"/> characters; null when blank.</summary>
    public static string? FitLabel(string? title)
    {
        var label = title?.Trim();
        if (string.IsNullOrEmpty(label))
            return null;
        return label.Length <= MaxLabelLength ? label : label[..MaxLabelLength];
    }
}

/// <summary>The values of <see cref="TaskNode.Source"/> (the <c>NodeSource</c> column).</summary>
public static class NodeSources
{
    /// <summary>A node the operator configured.</summary>
    public const string Config = "config";

    /// <summary>A node the operator configured for every user to use with a token of their own.</summary>
    public const string Shared = "shared";

    /// <summary>A node of an organization's own.</summary>
    public const string Org = "org";

    /// <summary>The sources of the nodes that users define (a shared-token node, an organization's node), as the record keeps them.</summary>
    public static readonly string[] UserDefined = [Shared, Org];

    /// <summary>Whether <paramref name="source"/> is one of <see cref="UserDefined"/>.</summary>
    public static bool IsUserDefined(string? source) => source is Shared or Org;
}
