using System.Collections.Generic;

namespace Registry.Web.Services.HeavyTasks.Ports;

/// <summary>
/// In-process catalog of available heavy tools (native, registered via DI).
/// Remote tools (exposed by Processing Nodes) are aggregated separately in a
/// later sprint; this registry only holds in-process <see cref="IHeavyTool"/>s.
/// </summary>
public interface IHeavyToolRegistry
{
    /// <summary>All registered native tools.</summary>
    IReadOnlyCollection<IHeavyTool> All { get; }

    /// <summary>
    /// Resolves a tool by id and (optionally) version. When <paramref name="version"/>
    /// is null the highest registered version wins. Returns null when not found.
    /// </summary>
    IHeavyTool? Resolve(string toolId, string? version = null);
}

/// <summary>What the tasks of a tool may do, read from the tool's declarations.</summary>
public static class HeavyToolRegistryExtensions
{
    /// <summary>
    /// Whether a task of <paramref name="toolId"/> that failed after its commit may be retried
    /// (<see cref="IHeavyTool.RunsAgainAfterItsCommit"/>); false for a tool that is not registered (or no registry).
    /// </summary>
    public static bool RunsAgainAfterItsCommit(this IHeavyToolRegistry? tools, string? toolId) =>
        toolId is not null && tools?.Resolve(toolId) is { RunsAgainAfterItsCommit: true };
}
