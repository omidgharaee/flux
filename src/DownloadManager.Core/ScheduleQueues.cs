using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.Core;

public sealed partial class DownloadEngine
{
    private List<DownloadSchedule> _schedules = [];
    private bool _schedulesDirty;
    private readonly SemaphoreSlim _scheduleChanges = new(1, 1);
    public IReadOnlyList<DownloadSchedule> Schedules { get { lock (_gate) return _schedules.ToArray(); } }
    public event Action<Guid>? ShutdownRequested;

    private DownloadSchedule FindSchedule(Guid id) => _schedules.FirstOrDefault(q => q.Id == id)
        ?? throw new InvalidOperationException(L.Get("ChooseQueue"));

    private DateTimeOffset ScheduleDue(Guid id)
    {
        var queue = FindSchedule(id);
        if (!queue.Enabled) throw new InvalidOperationException(L.Get("QueueStopped"));
        return queue.RequireNext();
    }

    public bool CanShutdown(Guid id)
    {
        lock (_gate)
            return !_shutdown.IsCancellationRequested &&
                _schedules.Any(q => q.Id == id && q.Enabled && q.Shutdown) &&
                _jobs.Any(j => j.ScheduleId == id && j.Status == DownloadStatus.Completed) &&
                !_jobs.Any(j => j.ScheduleId == id && j.Status != DownloadStatus.Completed ||
                    j.Status is DownloadStatus.Downloading or DownloadStatus.Connecting or DownloadStatus.Pausing
                        or DownloadStatus.Retrying or DownloadStatus.Queued ||
                    j.Status == DownloadStatus.Scheduled && j.ScheduledAt <= DateTimeOffset.UtcNow);
    }

    public Task SaveScheduleAsync(DownloadSchedule queue) => ChangeQueueAsync(queue.Id, Change.Save, queue);
    public Task StartScheduleAsync(Guid id) => ChangeQueueAsync(id, Change.Start);
    public Task StopScheduleAsync(Guid id) => ChangeQueueAsync(id, Change.Stop);
    public Task DeleteScheduleAsync(Guid id) => ChangeQueueAsync(id, Change.Delete);

    private enum Change { Save, Start, Stop, Delete }

    private async Task ChangeQueueAsync(Guid id, Change change, DownloadSchedule? draft = null)
    {
        await InitializeAsync();
        await _scheduleChanges.WaitAsync();
        try
        {
            List<Task> transfers = [];
            lock (_gate)
            {
                var queue = draft ?? FindSchedule(id);
                DateTimeOffset? due = null;
                if (change == Change.Save)
                {
                    queue = queue with { Name = queue.Name.Trim() };
                    if (queue.Name.Length is 0 or > 64 || id == Guid.Empty ||
                        _schedules.Any(q => q.Id != id && q.Name.Equals(queue.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new ArgumentException(L.Get("QueueNameError"));
                    if (queue.Date == null && queue.Days is < 1 or > 127)
                        throw new ArgumentException(L.Get("PickDays"));
                    due = queue.RequireNext();
                }
                if (change == Change.Start) due = DateTimeOffset.UtcNow;
                if (change is Change.Stop or Change.Start)
                    queue = queue with { Enabled = change == Change.Start };
                _schedules.RemoveAll(q => q.Id == id);
                if (change != Change.Delete) _schedules.Add(queue);
                _schedulesDirty = true;
                Interlocked.Increment(ref _stateVersion);
                foreach (var job in _jobs.Where(j => j.ScheduleId == id))
                {
                    if (change == Change.Delete)
                    {
                        job.ScheduleId = null;
                        job.IsScheduled = false;
                        MarkJobDirty(job.Id);
                    }
                    if (job.Status == DownloadStatus.Completed) continue;
                    if (_running.TryGetValue(job.Id, out var running))
                    {
                        if (!queue.Enabled || change == Change.Delete)
                        {
                            job.Status = DownloadStatus.Pausing;
                            running.Cancellation.Cancel();
                            transfers.Add(running.Task);
                        }
                        continue;
                    }
                    if (change == Change.Save && job.Status == DownloadStatus.Failed) continue;
                    if (change == Change.Save && job.Status == DownloadStatus.Queued && queue.Enabled) continue;
                    job.ScheduleToken = null; // Invalidate old Hangfire callbacks. The engine loop dispatches queue changes.
                    job.ScheduledAt = due?.ToUniversalTime();
                    job.Status = queue.Enabled && change != Change.Delete ? DownloadStatus.Scheduled : DownloadStatus.Paused;
                    job.Error = null;
                    MarkJobDirty(job.Id);
                }
            }
            await Task.WhenAll(transfers);
            if (!await SaveAsync()) throw new IOException(L.Get("CheckpointFailed"));
        }
        finally { _scheduleChanges.Release(); }
    }
}
