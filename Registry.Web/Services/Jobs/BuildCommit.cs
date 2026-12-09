using System;
using System.Threading;
using Hangfire.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Registry.Common;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Jobs;

/// <summary>
/// The commit point of the build of an entry, the one of every task that publishes a result
/// (<see cref="HeavyTasks.Ports.IHeavyTool.CommitsItsResult"/>): libddb reports the phase "publishing" when the output is
/// made and is about to move into place, and a cancel at that report stops the build before anything is published. The
/// build marks its commit in its task's write record at that report: a cancel after the mark is refused as the cancel of
/// a finished task is (409), and the task ends Succeeded with its output; a cancel recorded before it refuses the mark,
/// and the build stops there, with nothing published. A build of the whole dataset publishes entry after entry and has
/// no commit point: a cancel stops it between two entries.
/// </summary>
public sealed class BuildCommit
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<BuildCommit> _logger;

    public BuildCommit(IServiceScopeFactory scopes, ILogger<BuildCommit> logger)
    {
        _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// The commit point of the build of <paramref name="path"/> in the job of <paramref name="context"/>, its write record
    /// open: null for a build that has none (outside a job, or of the whole dataset). Dispose it when the build returns.
    /// </summary>
    public Point? Begin(PerformContext? context, string? path)
    {
        var taskId = context?.BackgroundJob?.Id;
        if (string.IsNullOrEmpty(taskId) || string.IsNullOrEmpty(path))
            return null;

        // A build is queued with an open record. One queued before it had a record gets one; a run after the commit of
        // an earlier run (a retry) builds again, and can be cancelled until it publishes. A cancel recorded meanwhile stays
        Run(records => records.ChangeAsync(taskId,
            record => record is null or { State: TaskWriteState.Committed } ? new TaskWriteRecord() : null,
            CancellationToken.None));
        return new Point(this, taskId);
    }

    private T Run<T>(Func<ITaskWriteRecordStore, System.Threading.Tasks.Task<T>> work) =>
        _scopes.RunAsync(work).GetAwaiter().GetResult();

    /// <summary>The commit point of one build (<see cref="Begin"/>).</summary>
    public sealed class Point : IDisposable
    {
        private readonly BuildCommit _owner;
        private readonly string _taskId;
        private bool _committed;

        internal Point(BuildCommit owner, string taskId)
        {
            _owner = owner;
            _taskId = taskId;
        }

        /// <summary>
        /// <paramref name="observer"/>, with the commit of the build at the report of the phase
        /// <see cref="BuildProgress.Publishing"/>, before the observer sees it.
        /// </summary>
        /// <exception cref="TaskWriteRecordClosedException">At the publishing report, when a cancel was recorded first: the
        /// job is deleted (the task ends cancelled) and libddb stops before it publishes.</exception>
        public Action<double, string?> Observe(Action<double, string?> observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            return (fraction, phase) =>
            {
                if (!_committed && phase == BuildProgress.Publishing)
                    Commit();
                observer(fraction, phase);
            };
        }

        private void Commit()
        {
            if (_owner.Run(records => records.MarkCommittedAsync(_taskId, ct: CancellationToken.None)))
            {
                _committed = true;
                return;
            }

            // The cancel came first: its job may not be deleted yet, and a job that ends while it is Processing would end
            // Failed instead of cancelled
            BestEffort.Run(() =>
            {
                using var scope = _owner._scopes.CreateScope();
                TaskCanceller.DeleteIfRunning(scope.ServiceProvider.GetRequiredService<IBackgroundJobsProcessor>(),
                    _taskId, _owner._logger);
            }, ex => _owner._logger.LogWarning(ex, "Cannot delete the job of the cancelled build {TaskId}", _taskId));
            throw TaskWriteRecordClosedException.Cancelled(_taskId);
        }

        /// <summary>
        /// Removes the record of a build that did not commit: a build writes no file of the dataset, so there is nothing to
        /// roll back, and the record only ordered its cancel and its commit.
        /// </summary>
        public void Dispose()
        {
            if (_committed)
                return;

            BestEffort.Run(() => _owner.Run(async records =>
            {
                if (await records.ReadAsync(_taskId, CancellationToken.None) is not { State: TaskWriteState.Committed })
                    await records.ClearAsync(_taskId, CancellationToken.None);
                return true;
            }), ex => _owner._logger.LogWarning(ex, "Cannot close the write record of build {TaskId}", _taskId));
        }
    }
}
