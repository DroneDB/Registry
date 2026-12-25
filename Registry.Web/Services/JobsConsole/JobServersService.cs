using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Registry.Web.Data.Models;
using Registry.Web.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Ports;
using Registry.Web.Utilities;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// What the live picture does not hold about the hosts: the budget of this one, what each job host reports and the
/// processing nodes.
/// </summary>
public sealed class JobServersService(HostResourceBudget budget, NodeOdxNodeRegistry nodes, JobNodeProbes probes,
    IJobIndexQuery query, JobHostHeartbeats heartbeats, IOptions<JobsConsoleSettings> settings, TimeProvider time)
{
    public async Task<JobServersDto> GetAsync(CancellationToken ct = default)
    {
        var use = await query.CountNodeTasksAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var hosts = (await heartbeats.ListAsync(ct)).Select(row => Host(row, now)).ToList();

        // Only a host that runs jobs has a budget
        return new JobServersDto(JobHostHeartbeats.ThisMachine, ProcessingBudgetDto.Of(budget.Processing), hosts,
            await NodesAsync(use, ct));
    }

    private JobHostDto Host(JobHostHeartbeat row, DateTime now) => new(row.Machine, row.Role, row.Version,
        row.StartedAtUtc, row.UpdatedAtUtc, JobHealthRules.IsLost(row.UpdatedAtUtc, now, settings.Value.Health),
        row.BudgetJson == null ? null : JsonSerializer.Deserialize<ProcessingBudgetDto>(row.BudgetJson),
        row.CpuPercent, row.MemoryUsedBytes, row.MemoryTotalBytes, row.Load1, row.Cores,
        JsonSerializer.Deserialize<List<JobHostDiskDto>>(row.DisksJson) ?? []);

    // The configured nodes with their status, then any other node that runs tasks now (an organization's node), without
    // a status: its token is not the operator's to use
    private async Task<IReadOnlyList<JobNodeDto>> NodesAsync(IReadOnlyCollection<NodeTasks> use, CancellationToken ct)
    {
        var configured = nodes.All.DistinctBy(node => node.Id, StringComparer.OrdinalIgnoreCase).ToList();
        bool IsConfigured(NodeTasks tasks) => tasks.Source != NodeSources.Org &&
                                              configured.Any(node => Same(node.Id, tasks.NodeId));

        var listed = await Task.WhenAll(configured.Select(async node =>
        {
            var tasks = use.Where(t => IsConfigured(t) && Same(node.Id, t.NodeId)).ToList();
            // A node that needs the token of a user can not be asked
            var status = node.RequiresUserToken ? null : await probes.StatusAsync(node.Id, ct);

            return new JobNodeDto(node.Id, node.Title ?? node.Id,
                node.RequiresUserToken ? NodeSources.Shared : NodeSources.Config, status?.Reachable, status?.Version,
                status is { Reachable: true } ? status.TaskQueueCount : null,
                status is { Reachable: true } ? status.MaxParallelTasks : null, status?.ErrorMessage,
                Count(tasks, waiting: true), Count(tasks, waiting: false));
        }));

        var others = use.Where(t => !IsConfigured(t))
            .GroupBy(t => (t.NodeId, Source: t.Source ?? NodeSources.Config))
            .Select(g => new JobNodeDto(g.Key.NodeId, g.Select(t => t.Label).FirstOrDefault(l => l != null) ?? g.Key.NodeId,
                g.Key.Source, null, null, null, null, null, Count(g, waiting: true), Count(g, waiting: false)))
            .OrderBy(node => node.Title, StringComparer.Ordinal);

        return [.. listed, .. others];
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static int Count(IEnumerable<NodeTasks> tasks, bool waiting) =>
        tasks.Where(t => t.Waiting == waiting).Sum(t => t.Count);
}
