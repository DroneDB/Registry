using System;
using System.Linq;
using System.Linq.Expressions;
using Registry.Web.Data.Models;

namespace Registry.Web.Services.HeavyTasks;

/// <summary>
/// Which jobs are tasks of a user: the jobs the concurrency limits of the processing platform count.
/// Dataset builds have their own queues, and a job of the automatic build service or of no user (a task
/// the system submits) runs on no user's behalf, so neither takes a user's task slot; counting them let
/// pending builds and their retries fill the slots and refuse every download and import.
/// </summary>
public static class UserTasks
{
    /// <summary>Whether <paramref name="userId"/> names a user, not the automatic build service or nobody.</summary>
    public static bool IsUser(string? userId) =>
        !string.IsNullOrEmpty(userId) && userId != MagicStrings.AutoBuildServiceUserId;

    /// <summary>Whether a job of <paramref name="toolId"/> (blank: the build) for <paramref name="userId"/> is a task of a user.</summary>
    public static bool IsUserTask(string? toolId, string? userId) =>
        !string.IsNullOrWhiteSpace(toolId) && toolId != HeavyToolIds.Build && IsUser(userId);

    /// <summary>
    /// The jobs that are tasks of a user, whatever their state: of a tool other than the build and of a user
    /// (<see cref="IsUserTask"/>, written out so that it translates to SQL).
    /// </summary>
    public static readonly Expression<Func<JobIndex, bool>> AreUserTasks = x =>
        x.ToolId != HeavyToolIds.Build
        && !string.IsNullOrEmpty(x.UserId) && x.UserId != MagicStrings.AutoBuildServiceUserId;

    /// <summary>
    /// The jobs that count toward the task limits: <see cref="AreUserTasks"/> that have not ended (active, the
    /// waiting ones included).
    /// </summary>
    public static readonly Expression<Func<JobIndex, bool>> CountTowardLimits = AreUserTasks.And(
        x => TaskStateCatalog.Active.Contains(x.CurrentState));

    // Both predicates on the one parameter of the first, so that the query translator sees a single lambda
    private static Expression<Func<JobIndex, bool>> And(this Expression<Func<JobIndex, bool>> left,
        Expression<Func<JobIndex, bool>> right) =>
        Expression.Lambda<Func<JobIndex, bool>>(
            Expression.AndAlso(left.Body, new ParameterReplacer(right.Parameters[0], left.Parameters[0]).Visit(right.Body)),
            left.Parameters);

    private sealed class ParameterReplacer(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
