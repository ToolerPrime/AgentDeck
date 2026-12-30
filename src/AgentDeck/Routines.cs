using System.Globalization;

namespace AgentDeck;

internal sealed record Routine(string Id, string AgentId, string Title, string Prompt, int EveryMinutes, bool WeekdaysOnly, bool On, DateTimeOffset? LastRun = null,
    string? ProjectId = null, string? TimeZone = null, string? Time = null, DayOfWeek[]? Days = null, DateTimeOffset? NextRun = null, string? LastStatus = null, string? LastResult = null, bool RunOnce = false,
    string? HookKey = null, // shortcut: webhook key is plain text in the local routines file; move it to DPAPI like the vault if routines ever leave this PC.
    string? ChatId = null, // the routine's own chat, made the first time it runs
    DateTimeOffset? Once = null, // a follow-up: it runs one time, in the chat it was asked in
    string? Asked = null) // what the person said when an agent set up this follow-up. Its run goes by that where only their words count, never by what the agent wrote
{
    public string Schedule => Once is { } once ? $"Once, {once.ToLocalTime():g}" : Time is { } time ? $"{(Days is { Length: > 0 } days ? string.Join(", ", days) : WeekdaysOnly ? "Weekdays" : "Daily")} at {time} · {TimeZone}"
        : $"Every {EveryMinutes} minutes" + (WeekdaysOnly ? " on weekdays" : "");
    public bool Due(DateTimeOffset now) => (On || RunOnce) && (NextRun ?? Next(LastRun ?? now.AddMinutes(-Math.Max(1, EveryMinutes)))) <= now;
    public DateTimeOffset Next(DateTimeOffset after)
    {
        if (Once is { } once) return once;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(TimeZone ?? TimeZoneInfo.Local.Id);
        if (Time is { } time)
        {
            if (!TimeOnly.TryParseExact(time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var clock)) throw new InvalidOperationException("Use HH:mm for a routine's local time.");
            var start = TimeZoneInfo.ConvertTime(after, zone).Date;
            for (var day = 0; day < 9; day++)
            {
                var local = DateTime.SpecifyKind(start.AddDays(day).Add(clock.ToTimeSpan()), DateTimeKind.Unspecified);
                if (!Accepts(local.DayOfWeek)) continue;
                var candidate = At(local, zone);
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
    // A skipped daylight-saving time runs at the first valid minute; an ambiguous time runs once.
    private static DateTimeOffset At(DateTime local, TimeZoneInfo zone)
    {
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        return new(local, zone.GetUtcOffset(local));
    }
    /// <summary>The moment a one-time task runs, from a local date and time that is still to come.</summary>
    public static DateTimeOffset OnceAt(string at, string? timeZone)
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(timeZone ?? TimeZoneInfo.Local.Id, out var zone)) throw new InvalidOperationException("Choose a valid time zone before scheduling.");
        if (!DateTime.TryParseExact(at.Trim(), ["yyyy-MM-dd HH:mm", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            throw new InvalidOperationException("Use yyyy-MM-dd HH:mm for a task that runs one time.");
        return At(local, zone) is var once && once > DateTimeOffset.Now ? once
            : throw new InvalidOperationException($"That time has already passed. It is {TimeZoneInfo.ConvertTime(DateTimeOffset.Now, zone):yyyy-MM-dd HH:mm} there now.");
    }
    private bool Accepts(DayOfWeek day) => (Days is not { Length: > 0 } days || days.Contains(day)) && (!WeekdaysOnly || day is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
}
