using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Registry.Common;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Caching;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Processing;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// The status of the processing nodes for the console: each probe has a short time to answer, and its answer is kept for
/// a while and shared, so several open consoles do not probe a node each time.
/// </summary>
public sealed class JobNodeProbes(IServiceScopeFactory scopes, TimeProvider time)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);

    private readonly ConcurrentDictionary<string, (ProcessingNodeStatusDto Status, DateTimeOffset At)> _known =
        new(StringComparer.Ordinal);
    private readonly SingleFlight<ProcessingNodeStatusDto> _flights = new();

    /// <summary>The status of a node the operator configured with a token of its own.</summary>
    public Task<ProcessingNodeStatusDto> StatusAsync(string nodeId, CancellationToken ct = default) =>
        _known.TryGetValue(nodeId, out var known) && time.GetUtcNow() - known.At < Lifetime
            ? Task.FromResult(known.Status)
            : _flights.RunAsync(nodeId, flight => ProbeAsync(nodeId, flight.Token), ct);

    private async Task<ProcessingNodeStatusDto> ProbeAsync(string nodeId, CancellationToken ct)
    {
        var at = time.GetUtcNow();
        using var deadline = new CancellationTokenSource(Deadline, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        var status = await BestEffort.GetAsync(
            () => scopes.RunAsync<ProcessingNodeCatalog, ProcessingNodeStatusDto>(
                nodes => nodes.GetStatusAsync(nodeId, either.Token)),
            ex => new ProcessingNodeStatusDto(nodeId, false, null, null, null, 0, 0, deadline.IsCancellationRequested
                ? $"No answer in {Deadline.TotalSeconds:0} seconds"
                : ex.Message), ct);

        // The text of a failed request may carry the address of the node
        if (status.ErrorMessage is { } error)
            status = status with { ErrorMessage = JobLogText.UserMessage(error, null) };

        _known[nodeId] = (status, at);
        return status;
    }
}
