using System.Linq;
using System.Threading.Tasks;
using Hangfire;
using Hangfire.States;
using Registry.Web.Services.Datasets;
using Registry.Web.Services.Jobs;
using Registry.Web.Services.Managers;
using Registry.Web.Services.PlatformTasks;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.JobsConsole;

/// <summary>
/// One action of an administrator on one job. A job is a task when the task history has its row: a task is changed by the
/// services its dataset page uses, so slots, rollback, ownership of retries and limits apply. Any other job (a system
/// job) exists only in the job storage and is changed there, through the client of the storage, so its state filters run.
/// One instance serves one job (see <see cref="JobActionsService"/>).
/// </summary>
public sealed class JobActionExecutor(IJobIndexQuery query, ITasksManager tasks, AdminTasksManager admin,
    IDatasetActivity activity, IJobsMonitor monitor, IBackgroundJobClient client)
{
    public const string TaskRequeueMessage = "A task can not be requeued: retry it";
    public const string SystemOnlyMessage = "A system job can only be requeued or deleted";
    public const string UnknownJobMessage = "The job does not exist";
    public const string EndedMeanwhileMessage = "The task ended before it could be cancelled";
    public const string NotEndedMessage = "Only an ended task can be removed from the history";
    public const string MovedMessage = "The job changed its state meanwhile";

    public const string OrphanTaskMessage =
        "This job is a task whose history entry is gone: run again from here, it would skip the checks of its submission";

    /// <summary>Does <paramref name="action"/> to the job; why it was not done, or null when it was.</summary>
    /// <exception cref="Exceptions.RegistryException">The task service refused it.</exception>
    public async Task<string?> RunAsync(string action, string jobId) =>
        await query.GetFactsAsync(jobId) is { } task
            ? await OnTaskAsync(action, task)
            : OnSystemJob(action, jobId);

    private async Task<string?> OnTaskAsync(string action, TaskFacts task)
    {
        switch (action)
        {
            case JobActionNames.Cancel:
                return await tasks.CancelAsync(task.OrgSlug, task.DsSlug, task.JobId) ? null : EndedMeanwhileMessage;

            case JobActionNames.Retry:
                // The retry of the dataset is refused while a task imports or rescans it, by a filter of the request:
                // the service it calls does not ask
                if (await activity.GetAsync(task.OrgSlug, task.DsSlug) is { } busy)
                    throw DatasetActivity.Refusal(task.OrgSlug, task.DsSlug, busy);

                return await tasks.RetryAsync(task.OrgSlug, task.DsSlug, task.JobId)
                    ? null
                    : TaskRetry.NotRetriableMessage;

            // The removal of the admin task list, which also works when the dataset is gone
            case JobActionNames.Delete:
                return await admin.DeleteTaskAsync(task.JobId) ? null : NotEndedMessage;

            default:
                return TaskRequeueMessage;
        }
    }

    private string? OnSystemJob(string action, string jobId)
    {
        if (monitor.Job(jobId) is not { } record)
            return UnknownJobMessage;
        if (IndexedJobTypes.Includes(record.Summary.Job))
            return OrphanTaskMessage;
        if (action is not (JobActionNames.Requeue or JobActionNames.Delete))
            return SystemOnlyMessage;

        var state = record.Summary.State;
        if (!SystemJobs.ActionsFor(state).Contains(action))
            return $"A job in state {state} can not be {(action == JobActionNames.Delete ? "deleted" : "requeued")}";

        // Only from the state just read: a job that a worker took meanwhile is left alone
        var changed = action == JobActionNames.Delete
            ? client.Delete(jobId, state)
            : client.Requeue(jobId, state);
        return changed ? null : MovedMessage;
    }
}
