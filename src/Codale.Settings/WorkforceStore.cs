using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Codale.Agents.Workforce;
using Codale.Workspace;

namespace Codale.Settings;

/// <summary>
/// The Multi Agent team's global state, kept in Codale's application database (outside every
/// workspace): each agent's own memory, and which CLI, account, model and effort each one runs with.
/// The team is one workforce shared by all projects, so what an agent learns in one follows it to the next.
/// </summary>
public sealed partial class WorkforceStore(ApplicationDatabase database) : IWorkforceMemory
{
    private const int MaxText = 2000;
    private const int MaxNotesPerAgent = 200;
    private const string ConfigKey = "workforce.agents";

    [GeneratedRegex(@"[\p{L}\p{N}_]{3,}")]
    private static partial Regex Word();

    private static HashSet<string> Words(string text) => [.. Word().Matches(text.ToLowerInvariant()).Select(m => m.Value)];

    private static string Key(string agentId, string id) => agentId + "/" + id;

    private static string IdOf(string title)
    {
        var id = new StringBuilder();
        foreach (var c in title.Trim().ToLowerInvariant()) id.Append(char.IsLetterOrDigit(c) ? c : '-');
        var slug = string.Join('-', id.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "note" : slug.Length > 80 ? slug[..80] : slug;
    }

    public IReadOnlyList<WorkforceMemoryNote> List(string agentId) => database.UseRecords(db =>
        db.Record<WorkforceMemoryNote>().Find().Select(row => row.Value).Where(note => note.AgentId == agentId)
            .OrderByDescending(note => note.SavedAt).ToArray());

    public IReadOnlyList<WorkforceMemoryNote> Recall(string agentId, string query, int limit)
    {
        var notes = List(agentId);
        if (notes.Count <= limit) return notes;
        var terms = Words(query);
        // Notes that share words with the task come first (a title match counts double); the newest fill what is left.
        var related = notes.Select(note => (note, score: Words(note.Title).Count(terms.Contains) * 2 + Words(note.Text).Count(terms.Contains)))
            .Where(match => match.score > 0).OrderByDescending(match => match.score).Select(match => match.note).Take(limit).ToList();
        return [.. related, .. notes.Where(note => !related.Contains(note)).Take(Math.Max(0, Math.Min(2, limit - related.Count)))];
    }

    public WorkforceMemoryNote? Save(string agentId, string title, string text, string project)
    {
        title = title.Trim();
        text = text.Trim();
        if (title.Length == 0 || text.Length == 0 || MemoryCapture.ContainsSecret(text) || MemoryCapture.ContainsSecret(title)) return null;
        if (text.Length > MaxText) text = text[..MaxText];
        var note = new WorkforceMemoryNote(IdOf(title), agentId, title, text, project, DateTimeOffset.Now);
        return database.UseRecords(db =>
        {
            var records = db.Record<WorkforceMemoryNote>();
            records.Key(Key(agentId, note.Id)).Value(note);
            var mine = records.Find().Select(row => row.Value).Where(n => n.AgentId == agentId).OrderByDescending(n => n.SavedAt).ToArray();
            foreach (var old in mine.Skip(MaxNotesPerAgent)) records.Key(Key(agentId, old.Id)).TryDelete(out _);
            return note;
        });
    }

    public void Clear(string agentId) => database.UseRecords(db =>
    {
        var records = db.Record<WorkforceMemoryNote>();
        foreach (var note in records.Find().Select(row => row.Value).Where(n => n.AgentId == agentId).ToArray())
            records.Key(Key(agentId, note.Id)).TryDelete(out _);
        return true;
    });

    public IReadOnlyList<WorkforceAgentConfig> LoadConfig()
    {
        try
        {
            return database.GetSetting(ConfigKey) is { Length: > 0 } json ? JsonSerializer.Deserialize<WorkforceAgentConfig[]>(json) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void SaveConfig(IEnumerable<WorkforceAgentConfig> config)
    {
        database.SetSetting(ConfigKey, JsonSerializer.Serialize(config.ToArray()));
        Changed?.Invoke();
    }

    /// <summary>
    /// The team's setup or an agent's memory changed, from any window: Settings edits them, open Multi Agent tabs follow.
    /// Raised on the thread that made the change.
    /// </summary>
    public static event Action? Changed;

    /// <summary>Tells open tabs that memory was edited outside a job (cleared in Settings).</summary>
    public static void NotifyChanged() => Changed?.Invoke();

    private const string UsageKey = "workforce.usage";
    private const string QuotaKey = "workforce.quota";
    private static readonly Lock UsageLock = new();

    private static string Today => DateTime.Now.ToString("yyyy-MM-dd");

    /// <summary>What the team has used today. Yesterday's totals are not carried over: the count starts again each day.</summary>
    public WorkforceUsage LoadUsage()
    {
        try
        {
            var saved = database.GetSetting(UsageKey) is { Length: > 0 } json ? JsonSerializer.Deserialize<WorkforceUsage>(json) : null;
            return saved is { Agents: not null } && saved.Day == Today ? saved : WorkforceUsage.Empty(Today);
        }
        catch (JsonException)
        {
            return WorkforceUsage.Empty(Today);
        }
    }

    /// <summary>
    /// Adds to today's totals and returns them. Read and written in one step, so two open tabs (or windows) add to
    /// the same count instead of overwriting each other.
    /// </summary>
    public WorkforceUsage AddUsage(string? agentId, long input, long output, int turns, int jobs)
    {
        lock (UsageLock)
        {
            var usage = LoadUsage();
            var agents = new Dictionary<string, WorkforceAgentUsage>(usage.Agents);
            if (agentId is not null)
            {
                var before = agents.GetValueOrDefault(agentId) ?? new WorkforceAgentUsage(0, 0);
                agents[agentId] = new(before.Tokens + input + output, before.Turns + turns);
            }

            usage = new(usage.Day, usage.Input + input, usage.Output + output, usage.Jobs + jobs, usage.Turns + turns, agents);
            database.SetSetting(UsageKey, JsonSerializer.Serialize(usage));
            return usage;
        }
    }

    private const int MaxSavedLines = 150;
    private const int MaxSavedText = 12000;

    private static string SessionKey(string project) => "workforce.session:" +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(project.Trim().TrimEnd('\\', '/').ToLowerInvariant())))[..32];

    /// <summary>The team's last session in a project: what each agent said and the CLI conversation each one continues.</summary>
    public WorkforceSession? LoadSession(string project)
    {
        try
        {
            var saved = database.GetSetting(SessionKey(project)) is { Length: > 0 } json ? JsonSerializer.Deserialize<WorkforceSession>(json) : null;
            return saved is { Lines: not null, Sessions: not null } ? saved : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Saves the session, the newest lines of each agent only and long texts cut, so the saved copy stays small.</summary>
    public void SaveSession(string project, WorkforceSession session)
    {
        var lines = session.Lines.GroupBy(line => line.AgentId).SelectMany(group => group.TakeLast(MaxSavedLines))
            .Select(line => line.Text.Length > MaxSavedText ? line with { Text = line.Text[..MaxSavedText] + "\n\n(cut)" } : line).ToArray();
        database.SetSetting(SessionKey(project), JsonSerializer.Serialize(session with { Lines = lines }));
    }

    public void DeleteSession(string project) => database.SetSetting(SessionKey(project), "");

    /// <summary>Each account's last quota reading, shown at once when the tab opens and then refreshed.</summary>
    public IReadOnlyList<WorkforceQuotaReading> LoadQuotas()
    {
        try
        {
            return database.GetSetting(QuotaKey) is { Length: > 0 } json ? JsonSerializer.Deserialize<WorkforceQuotaReading[]>(json) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void SaveQuotas(IEnumerable<WorkforceQuotaReading> quotas) =>
        database.SetSetting(QuotaKey, JsonSerializer.Serialize(quotas.ToArray()));
}

/// <summary>One saved entry of an agent's conversation. <paramref name="Kind"/> and <paramref name="Accent"/> are the app's own names.</summary>
public sealed record WorkforceSavedLine(string AgentId, string Kind, string Title, string Text, bool Folded, string Accent, string Glyph);

/// <summary>The team's session in one project, as saved.</summary>
public sealed record WorkforceSession(DateTimeOffset SavedAt, IReadOnlyList<WorkforceSavedLine> Lines, IReadOnlyList<WorkforceSavedSession> Sessions);

/// <summary>One agent's share of a day's usage.</summary>
public sealed record WorkforceAgentUsage(long Tokens, int Turns);

/// <summary>What the whole team used on one day (<paramref name="Day"/> is the local date, yyyy-MM-dd).</summary>
public sealed record WorkforceUsage(string Day, long Input, long Output, int Jobs, int Turns, Dictionary<string, WorkforceAgentUsage> Agents)
{
    public static WorkforceUsage Empty(string day) => new(day, 0, 0, 0, 0, []);
}

/// <summary>An account's plan windows as last read; <paramref name="Key"/> is "cli|profile".</summary>
public sealed record WorkforceQuotaReading(string Key, string Label, Codale.Core.Agents.RateLimitSnapshot Limits);
