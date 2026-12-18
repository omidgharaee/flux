using L = DownloadManager.Core.Localization.Messages;

namespace DownloadManager.Core;

// Bit zero represents Sunday. A specific date takes precedence over the weekly mask.
public sealed record DownloadSchedule(Guid Id, string Name, TimeOnly Time, DateOnly? Date,
    int Days, bool Shutdown = false, bool Enabled = true)
{
    public DateTimeOffset? Next(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        // Include the following week if a selected wall time falls in a daylight-saving gap.
        for (var i = 0; i <= 14; i++)
        {
            var day = Date ?? today.AddDays(i);
            if (Date == null && (Days & (1 << (int)day.DayOfWeek)) == 0) continue;
            var local = day.ToDateTime(Time);
            if (!TimeZoneInfo.Local.IsInvalidTime(local))
            {
                var due = new DateTimeOffset(local);
                if (due > now) return due;
            }
            if (Date != null) break;
        }
        return null;
    }

    public DateTimeOffset RequireNext() => Next(DateTimeOffset.Now)
        ?? throw new ArgumentException(L.Get("ScheduleMustBeFuture"));
}
