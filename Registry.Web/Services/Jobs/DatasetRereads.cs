using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Registry.Common;
using Registry.Ports.DroneDB;
using Registry.Web.Services.Datasets;

namespace Registry.Web.Services.Jobs;

/// <summary>
/// What the manual jobs that read files of the datasets again share (the check of the image metadata, the rescan of
/// the videos).
/// </summary>
public static class DatasetRereads
{
    /// <summary>The <c>warningCode</c> libddb gave the entry, or null for none.</summary>
    public static string? WarningCodeOf(Entry entry) => StringProperty(entry, "warningCode");

    /// <summary>The string property <paramref name="name"/> of the entry, or null when it has none.</summary>
    public static string? StringProperty(Entry entry, string name) =>
        entry.Properties is { } properties && properties.TryGetValue(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Why a job cannot work on the dataset now, or null when it is not busy.</summary>
    public static async Task<string?> BusyReasonAsync(this IDatasetActivity activity, SweptDataset dataset,
        CancellationToken ct) =>
        await activity.GetAsync(dataset.OrgSlug, dataset.DsSlug, ct) is { } busy
            ? $"the dataset is {busy.Kind} (task {busy.TaskId})"
            : null;

    /// <summary>
    /// One native call for <paramref name="paths"/>, answers by path. When the call throws, it is made again for each
    /// path on its own, so that the one that makes it throw is the only failure (its reason is in <paramref name="errors"/>).
    /// A stop of <paramref name="ct"/> cancels the run before anything of the call is counted: with a call that does not
    /// stop at an error, a stop returns fewer answers, not an error. A caller that has to act on what a call wrote,
    /// whatever stops the run, passes no token and checks its own afterwards.
    /// </summary>
    public static IReadOnlyDictionary<string, T> Answers<T>(IReadOnlyList<string> paths,
        Func<IReadOnlyList<string>, IReadOnlyDictionary<string, T>> call, Dictionary<string, string> errors,
        JobConsole console, CancellationToken ct)
    {
        var answers = BestEffort.Get<IReadOnlyDictionary<string, T>?>(() =>
        {
            var all = call(paths);
            ct.ThrowIfCancellationRequested();
            return all;
        }, ex =>
        {
            console.Warning(ex, "A batch of {Count} file(s) failed, trying them one by one: {Error}", paths.Count,
                ex.Message);
            return null;
        }, ct);
        if (answers != null)
            return answers;

        var single = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            BestEffort.Run(() =>
            {
                foreach (var (key, value) in call([path]))
                    single[key] = value;
                ct.ThrowIfCancellationRequested();
            }, ex => errors[path] = ex.Message, ct);
        }

        return single;
    }

    /// <summary>
    /// Ends the work on one dataset. After a stop, a failure of this end goes to <paramref name="onFailure"/> only, so
    /// that the stop is what reaches the caller.
    /// </summary>
    public static Task FinishAsync(Func<Task> finish, Action<Exception> onFailure, CancellationToken ct) =>
        ct.IsCancellationRequested ? BestEffort.RunAsync(finish, onFailure, CancellationToken.None) : finish();
}
