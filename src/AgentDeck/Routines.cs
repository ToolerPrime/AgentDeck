using System.Globalization;

namespace AgentDeck;

internal sealed record Routine(string Id, string AgentId, string Title, string Prompt, int EveryMinutes, bool WeekdaysOnly, bool On, DateTimeOffset? LastRun = null,
    string? ProjectId = null, string? TimeZone = null, string? Time = null, DayOfWeek[]? Days = null, DateTimeOffset? NextRun = null, string? LastStatus = null, string? LastResult = null, bool RunOnce = false,
    string? HookKey = null, // shortcut: webhook key is plain text in the local routines file; move it to DPAPI like the vault if routines ever leave this PC.
    string? ChatId = null) // the routine's own chat, made the first time it runs
{
    public string Schedule => Time is { } time ? $"{(Days is { Length: > 0 } days ? string.Join(", ", days) : WeekdaysOnly ? "Weekdays" : "Daily")} at {time} · {TimeZone}"
        : $"Every {EveryMinutes} minutes" + (WeekdaysOnly ? " on weekdays" : "");
    public bool Due(DateTimeOffset now) => (On || RunOnce) && (NextRun ?? Next(LastRun ?? now.AddMinutes(-Math.Max(1, EveryMinutes)))) <= now;
    public DateTimeOffset Next(DateTimeOffset after)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(TimeZone ?? TimeZoneInfo.Local.Id);
        if (Time is { } time)
        {
            if (!TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock)) throw new InvalidOperationException("Use HH:mm for a routine's local time.");
            var start = TimeZoneInfo.ConvertTime(after, zone).Date;
            for (var day = 0; day < 9; day++)
            {
                var local = DateTime.SpecifyKind(start.AddDays(day).Add(clock.ToTimeSpan()), DateTimeKind.Unspecified);
                if (!Accepts(local.DayOfWeek)) continue;
                // A skipped daylight-saving time runs at the first valid minute; an ambiguous time runs once.
                while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
                var candidate = new DateTimeOffset(local, zone.GetUtcOffset(local));
                if (candidate > after) return candidate;
            }
            throw new InvalidOperationException("No valid day is selected for this routine.");
        }
        if (EveryMinutes is < 1 or > 525600) throw new InvalidOperationException("Choose an interval from one minute to one year.");
        var next = after.AddMinutes(EveryMinutes);
        for (var minute = 0; !Accepts(TimeZoneInfo.ConvertTime(next, zone).DayOfWeek); minute++)
        {
            if (minute > 10080) throw new InvalidOperationException("The selected days and weekdays-only setting do not overlap.");
            next = next.AddMinutes(1);
        }
        return next;
    }
    private bool Accepts(DayOfWeek day) => (Days is not { Length: > 0 } days || days.Contains(day)) && (!WeekdaysOnly || day is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
}
