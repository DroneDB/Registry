using System;

namespace Registry.Web.Services.HeavyTasks.NodeOdx;

/// <summary>
/// The most images one task may have on a node. The cap is the node's own (the <c>maxImages</c> of its <c>/info</c>) or, when
/// it says none, the one the operator configured for it (<see cref="NodeOdxEndpoint.MaxImages"/>); no cap means no check. A
/// submit knows only the configured cap (it never dials a node), the run asks the node before it uploads anything, and both
/// refuse with the same sentence, so a task over the cap never reaches the node.
/// </summary>
public static class NodeImageLimit
{
    /// <summary>The cap that holds: the node's own when it says one, else the configured one; null when there is none.</summary>
    public static int? Of(NodeOdxInfo? info, NodeOdxEndpoint node) => info?.MaxImages ?? node.MaxImages;

    /// <summary>Refuses a task of <paramref name="count"/> images when it is over <paramref name="max"/> (no cap: no check).</summary>
    /// <exception cref="ArgumentException">The task has more images than the node takes; the message is one a user reads.</exception>
    public static void EnsureWithin(int count, int? max)
    {
        if (max is { } cap && count > cap)
            throw new ArgumentException(NodeSentences.TooManyImages(count, cap));
    }
}
