using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Services.Adapters;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// The rows of the job hosts in the registry database. It is read and written through a context of its own that logs
/// nothing: who calls says once that the table can not be reached (a database that is down, a processing node that
/// started before the web server migrated), where EF Core would log an error at every attempt.
/// </summary>
public sealed class JobHostHeartbeats(IServiceScopeFactory scopes, TimeProvider time)
{
    /// <summary>How long the row of a host that stopped writing is kept and listed.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromHours(24);

    /// <summary>
    /// The name of this machine as the job servers give it (Hangfire lowercases the name of a server), so a host and its
    /// servers are told as one.
    /// </summary>
    public static string ThisMachine { get; } = Environment.MachineName.ToLowerInvariant();

    /// <summary>
    /// Stores the row of a machine, and removes those of other machines that are older than <see cref="Kept"/>. Two
    /// processes of one machine share the row: the last writer wins.
    /// </summary>
    public Task WriteAsync(JobHostHeartbeat row, CancellationToken ct = default) => UseAsync(async context =>
    {
        var forgotten = Forgotten();
        await context.JobHostHeartbeats.Where(h => h.Machine != row.Machine && h.UpdatedAtUtc < forgotten)
            .ExecuteDeleteAsync(ct);

        var stored = await context.JobHostHeartbeats.AnyAsync(h => h.Machine == row.Machine, ct);
        var entry = context.Entry(row);
        entry.State = stored ? EntityState.Modified : EntityState.Added;
        try
        {
            return await context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || UniqueKeyViolation.Is(ex))
        {
            // Another process of this machine added or removed the row since it was looked for
            entry.State = stored ? EntityState.Added : EntityState.Modified;
            return await context.SaveChangesAsync(ct);
        }
    });

    /// <summary>Removes the row of <paramref name="machine"/>.</summary>
    public Task RemoveAsync(string machine, CancellationToken ct = default) => UseAsync(context =>
        context.JobHostHeartbeats.Where(h => h.Machine == machine).ExecuteDeleteAsync(ct));

    /// <summary>The rows of the hosts heard of within <see cref="Kept"/>, by machine, with UTC times.</summary>
    public Task<List<JobHostHeartbeat>> ListAsync(CancellationToken ct = default) => UseAsync(async context =>
    {
        var forgotten = Forgotten();
        var rows = await context.JobHostHeartbeats.AsNoTracking().Where(h => h.UpdatedAtUtc >= forgotten)
            .OrderBy(h => h.Machine)
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            row.StartedAtUtc = DateTime.SpecifyKind(row.StartedAtUtc, DateTimeKind.Utc);
            row.UpdatedAtUtc = DateTime.SpecifyKind(row.UpdatedAtUtc, DateTimeKind.Utc);
        }

        return rows;
    });

    private DateTime Forgotten() => time.GetUtcNow().UtcDateTime - Kept;

    private Task<T> UseAsync<T>(Func<RegistryContext, Task<T>> work) =>
        scopes.RunAsync<DbContextOptions<RegistryContext>, T>(async options =>
        {
            await using var context = new RegistryContext(new DbContextOptionsBuilder<RegistryContext>(options)
                .UseLoggerFactory(NullLoggerFactory.Instance)
                .Options);
            return await work(context);
        });
}
