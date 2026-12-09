using System.Globalization;
using System.Text.RegularExpressions;

namespace Codale.Agents.Workforce;

/// <summary>
/// Work set for later: a brief for a specialist, or a reminder for the manager (<see cref="AgentId"/> is the manager's id).
/// With <see cref="Every"/> it comes back on that interval; otherwise it runs once and is forgotten.
/// </summary>
public sealed record WorkforceScheduledTask(string Id, string AgentId, string Task, DateTimeOffset Due, TimeSpan? Every, DateTimeOffset CreatedAt);

/// <summary>Where a project's scheduled tasks are kept, so they outlive the tab and Codale itself.</summary>
public interface IWorkforceSchedule
{
    IReadOnlyList<WorkforceScheduledTask> LoadSchedule(string projectPath);

    /// <summary>Adds the task, or replaces the one with its id.</summary>
    void SaveScheduled(string projectPath, WorkforceScheduledTask task);

    void DeleteScheduled(string projectPath, string id);
}

/// <summary>A schedule that lasts as long as the process: for tests and for when no store is given.</summary>
public sealed class InMemoryWorkforceSchedule : IWorkforceSchedule
{
    private readonly Dictionary<string, WorkforceScheduledTask> _tasks = [];

    public IReadOnlyList<WorkforceScheduledTask> LoadSchedule(string projectPath)
    {
        lock (_tasks) return [.. _tasks.Values];
    }

    public void SaveScheduled(string projectPath, WorkforceScheduledTask task)
    {
        lock (_tasks) _tasks[task.Id] = task;
    }

    public void DeleteScheduled(string projectPath, string id)
    {
        lock (_tasks) _tasks.Remove(id);
    }
}

/// <summary>Reads the times and intervals the manager writes in a <c>&lt;schedule&gt;</c> block.</summary>
public static partial class WorkforceTime
{
    /// <summary>The shortest interval a repeating task may have: anything faster would only burn tokens.</summary>
    public static readonly TimeSpan MinimumEvery = TimeSpan.FromMinutes(5);

    [GeneratedRegex(@"^\s*(?:(\d+)\s*(?:w|weeks?))?\s*(?:(\d+)\s*(?:d|days?))?\s*(?:(\d+)\s*(?:h|hrs?|hours?))?\s*(?:(\d+)\s*(?:m|mins?|minutes?))?\s*(?:(\d+)\s*(?:s|secs?|seconds?))?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DurationPattern();

    [GeneratedRegex(@"^\s*(\d{1,2}):(\d{2})\s*$")]
    private static partial Regex ClockPattern();

    private static readonly string[] Formats =
    [
        "yyyy-MM-dd HH:mm", "yyyy-MM-dd H:mm", "yyyy-MM-ddTHH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd",
    ];

    /// <summary>"30m", "2h", "1d 4h", "1w", "90s", "daily", "hourly", "weekly". Null when it cannot be read or is not positive.</summary>
    public static TimeSpan? ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        switch (text.Trim().ToLowerInvariant())
        {
            case "hourly": return TimeSpan.FromHours(1);
            case "daily": return TimeSpan.FromDays(1);
            case "weekly": return TimeSpan.FromDays(7);
        }

        var match = DurationPattern().Match(text);
        if (!match.Success) return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var plain) && plain > TimeSpan.Zero ? plain : null;
        long Part(int group) => match.Groups[group].Success ? long.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
        var span = TimeSpan.FromDays(Part(1) * 7 + Part(2)) + TimeSpan.FromHours(Part(3)) + TimeSpan.FromMinutes(Part(4)) + TimeSpan.FromSeconds(Part(5));
        return span > TimeSpan.Zero ? span : null;
    }

    /// <summary>
    /// A local time: "2026-12-10 09:00" or an ISO time with an offset. A bare "09:00" means the next time the clock shows it.
    /// </summary>
    public static DateTimeOffset? ParseAt(string? text, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        var local = TimeZoneInfo.ConvertTime(now, zone);
        if (ClockPattern().Match(text) is { Success: true } clock)
        {
            var hour = int.Parse(clock.Groups[1].Value, CultureInfo.InvariantCulture);
            var minute = int.Parse(clock.Groups[2].Value, CultureInfo.InvariantCulture);
            if (hour > 23 || minute > 59) return null;
            var today = Local(local.Date.AddHours(hour).AddMinutes(minute), zone);
            return today > now ? today : Local(local.Date.AddDays(1).AddHours(hour).AddMinutes(minute), zone);
        }

        if (DateTime.TryParseExact(text, Formats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var exact))
            return Local(exact, zone);
        // An explicit offset or Z wins; anything else is read as local time.
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var withOffset) &&
            (text.EndsWith('Z') || text.Contains('+') || text.LastIndexOf('-') > 9))
            return withOffset;
        return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var loose) ? Local(loose, zone) : null;
    }

    private static DateTimeOffset Local(DateTime time, TimeZoneInfo zone)
    {
        time = DateTime.SpecifyKind(time, DateTimeKind.Unspecified);
        // A time skipped by a clock change is moved past the gap.
        if (zone.IsInvalidTime(time)) time = time.AddHours(1);
        return new DateTimeOffset(time, zone.GetUtcOffset(time));
    }

    /// <summary>"in 3 h", "in 2 d" or "in 25 min": short and rounded, for the manager and the tab.</summary>
    public static string Until(DateTimeOffset due, DateTimeOffset now)
    {
        var left = due - now;
        if (left <= TimeSpan.Zero) return "due now";
        return left.TotalMinutes < 1 ? "in under a minute"
            : left.TotalHours < 1 ? $"in {Math.Ceiling(left.TotalMinutes):0} min"
            : left.TotalDays < 2 ? $"in {left.TotalHours:0.#} h"
            : $"in {left.TotalDays:0.#} d";
    }

    public static string Describe(TimeSpan every) =>
        every.TotalDays >= 1 && every.TotalDays % 1 == 0 ? (every.TotalDays == 1 ? "every day" : every.TotalDays == 7 ? "every week" : $"every {every.TotalDays:0} days")
        : every.TotalHours >= 1 && every.TotalHours % 1 == 0 ? (every.TotalHours == 1 ? "every hour" : $"every {every.TotalHours:0} hours")
        : $"every {every.TotalMinutes:0} minutes";

    public static string Format(DateTimeOffset time, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(time, zone).ToString("yyyy-MM-dd HH:mm (ddd)", CultureInfo.InvariantCulture);
}
