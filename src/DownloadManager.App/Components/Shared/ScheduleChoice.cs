using DownloadManager.Core;
using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.App.Components.Shared;

public sealed class ScheduleChoice
{
    public bool Enabled { get; set; }
    public bool Named { get; set; }
    public Guid? QueueId { get; set; }
    public DateTime Local { get; set; } = DateTime.Now.AddHours(1);
    public Guid? Assignment => Enabled && Named ? QueueId : null;

    public DateTimeOffset? Resolve(DownloadEngine engine)
    {
        if (!Enabled) return null;
        if (Named)
        {
            var queue = engine.Schedules.FirstOrDefault(q => q.Id == QueueId && q.Enabled)
                ?? throw new ArgumentException(L.Get("ChooseQueue"));
            return queue.RequireNext();
        }
        var date = DateTime.SpecifyKind(Local.Date.AddHours(Local.Hour).AddMinutes(Local.Minute), DateTimeKind.Unspecified);
        if (TimeZoneInfo.Local.IsInvalidTime(date) || TimeZoneInfo.Local.IsAmbiguousTime(date))
            throw new ArgumentException(L.Get("ScheduleDateInvalid"));
        if (date <= DateTime.Now) throw new ArgumentException(L.Get("ScheduleMustBeFuture"));
        return new DateTimeOffset(date);
    }
}
