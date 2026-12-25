using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Registry.Web.Data;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>What the live picture does not hold about the queues: the use of the task limits and the figures per queue.</summary>
public sealed class JobQueuesService(IJobIndexQuery query, JobMetricsService metrics, TaskUserNames userNames,
    RegistryContext context, IOptions<ProcessingPlatformSettings> settings)
{
    private const string UserScope = "user";
    private const string OrganizationScope = "organization";
    private const string ServerScope = "server";

    public async Task<JobQueuesDto> GetAsync(CancellationToken ct = default)
    {
        var use = await query.CountSlotUseAsync(ct);
        var queues = await metrics.QueuesAsync(ct);
        return new JobQueuesDto(await SlotsAsync(use, ct), queues);
    }

    /// <summary>
    /// The users and the organizations that use at least half of their limit, and always the server. Each limit is
    /// counted as it is enforced (<see cref="HeavyTasks.Adapters.HeavyTaskQuota"/>,
    /// <see cref="HeavyTasks.Adapters.UserTaskSlots"/>).
    /// </summary>
    private async Task<List<JobSlotDto>> SlotsAsync(IReadOnlyCollection<SlotUse> use, CancellationToken ct)
    {
        var limits = settings.Value;
        var perUser = Math.Max(1, limits.MaxConcurrentTasksPerUser);

        // A task that waits for a slot of its user does not hold one
        var users = Fullest(use.GroupBy(u => u.UserId, StringComparer.Ordinal)
            .Select(g => (Id: g.Key, Used: g.Where(u => !u.Waiting).Sum(u => u.Count), Waiting: Waiting(g))), perUser);
        var organizations = Fullest(use.GroupBy(u => u.OrgSlug, StringComparer.Ordinal)
            .Select(g => (Id: g.Key, Used: g.Sum(u => u.Count), Waiting: Waiting(g))), limits.MaxConcurrentTasksPerOrg);

        var names = await userNames.ResolveAsync(users.Select(u => u.Id), ct);
        var slugs = organizations.Select(o => o.Id).ToList();
        var organizationNames = slugs.Count == 0
            ? []
            : await context.Organizations.AsNoTracking()
                .Where(o => slugs.Contains(o.Slug))
                .ToDictionaryAsync(o => o.Slug, o => o.Name, ct);

        return
        [
            .. users.Select(u => new JobSlotDto(UserScope, u.Id, names.GetValueOrDefault(u.Id), u.Used, perUser,
                u.Waiting)),
            .. organizations.Select(o => new JobSlotDto(OrganizationScope, o.Id,
                organizationNames.GetValueOrDefault(o.Id), o.Used, limits.MaxConcurrentTasksPerOrg, o.Waiting)),
            new JobSlotDto(ServerScope, null, null, use.Sum(u => u.Count), limits.MaxConcurrentTasksGlobal, Waiting(use))
        ];
    }

    private static int Waiting(IEnumerable<SlotUse> use) => use.Where(u => u.Waiting).Sum(u => u.Count);

    private static List<(string Id, int Used, int Waiting)> Fullest(
        IEnumerable<(string Id, int Used, int Waiting)> slots, int limit) =>
        slots.Where(s => s.Used * 2L >= limit)
            .OrderByDescending(s => s.Used).ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToList();
}
