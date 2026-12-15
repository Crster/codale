using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Codale.Agents.Workforce;
using Codale.Db;
using Codale.Workspace;

namespace Codale.Settings;

/// <summary>
/// The Multi Agent team's state, kept in databases and read on demand so nothing grows in the app's memory:
/// <list type="bullet">
/// <item>Codale's application database (outside every workspace): each agent's global memory, which follows it
/// into every project, and which CLI, account, model and effort each one runs with.</item>
/// <item>Each workspace's own database: each agent's knowledge of that project, and the team's session there
/// (the manager's messages with the human, stored one record per line, and its CLI conversation).</item>
/// </list>
/// </summary>
public sealed partial class WorkforceStore : IWorkforceMemory, IWorkforceSchedule, IWorkforceTodos
{
    private const int MaxText = 2000;
    private const int MaxNotesPerAgent = 200;
    private const string ConfigKey = "workforce.agents";

    private readonly ApplicationDatabase _database;
    private readonly Func<string, string> _workspaceFor;
    private readonly ConcurrentDictionary<string, string> _workspaces = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="workspaceFor">Where a project's workspace database lives; by default Codale's workspace folder for it.</param>
    public WorkforceStore(ApplicationDatabase database, Func<string, string>? workspaceFor = null)
    {
        _database = database;
        _workspaceFor = workspaceFor ?? WorkspaceDb.DirectoryFor;
    }

    [GeneratedRegex(@"[\p{L}\p{N}_]{3,}")]
    private static partial Regex Word();

    private static HashSet<string> Words(string text) => [.. Word().Matches(text.ToLowerInvariant()).Select(m => m.Value)];

    private static string Prefix(string agentId) => agentId + "/";

    private static string Key(string agentId, string id) => Prefix(agentId) + id;

    /// <summary>Past every key under <paramref name="prefix"/>: the keys after it are ids and padded numbers.</summary>
    private static string End(string prefix) => prefix + "￿";

    private static string IdOf(string title)
    {
        var id = new StringBuilder();
        foreach (var c in title.Trim().ToLowerInvariant()) id.Append(char.IsLetterOrDigit(c) ? c : '-');
        var slug = string.Join('-', id.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "note" : slug.Length > 80 ? slug[..80] : slug;
    }

    private static string NormalPath(string project) => project.Trim().TrimEnd('\\', '/');

    private static string ProjectName(string projectPath) =>
        Path.GetFileName(NormalPath(projectPath)) is { Length: > 0 } name ? name : projectPath;

    private string WorkspaceOf(string projectPath) => _workspaces.GetOrAdd(NormalPath(projectPath), _workspaceFor);

    private T UseWorkspace<T>(string projectPath, Func<CodaleDatabase, T> work) => WorkspaceDb.Use(WorkspaceOf(projectPath), work);

    /// <summary>The database a scope's notes live in: the application's for global notes, the workspace's for a project's.</summary>
    private T UseNotes<T>(string? projectPath, Func<CodaleDatabase, T> work) =>
        projectPath is null ? _database.UseRecords(work) : UseWorkspace(projectPath, work);

    #region Memory

    public IReadOnlyList<WorkforceMemoryNote> List(string agentId, string? projectPath = null) => UseNotes(projectPath, db =>
        db.Record<WorkforceMemoryNote>().FindPrefix(Prefix(agentId)).Select(row => row.Value)
            .Select(note => note with { Scope = projectPath is null ? WorkforceMemoryScope.Global : WorkforceMemoryScope.Project })
            .OrderByDescending(note => note.SavedAt).ToArray());

    public int Count(string agentId, string? projectPath = null) =>
        UseNotes(projectPath, db => db.Record<WorkforceMemoryNote>().Keys(Prefix(agentId)).Count);

    public IReadOnlyList<WorkforceMemoryNote> Recall(string agentId, string projectPath, string query, int limit)
    {
        if (limit <= 0) return [];
        // Read now and let go after: the notes are never cached, so memory use stays flat however many there are.
        IReadOnlyList<WorkforceMemoryNote> notes = [.. List(agentId, projectPath), .. List(agentId)];
        if (notes.Count <= limit) return notes;
        var terms = Words(query);
        // Notes that share words with the task come first (a title match counts double; a tie goes to the project's own);
        // the newest fill what is left.
        var related = notes.Select(note => (note, score: Words(note.Title).Count(terms.Contains) * 2 + Words(note.Text).Count(terms.Contains)))
            .Where(match => match.score > 0).OrderByDescending(match => match.score).Select(match => match.note).Take(limit).ToList();
        return [.. related, .. notes.Where(note => !related.Contains(note)).Take(Math.Max(0, Math.Min(2, limit - related.Count)))];
    }

    public WorkforceMemoryNote? Save(string agentId, string title, string text, string projectPath, WorkforceMemoryScope scope)
    {
        title = title.Trim();
        text = text.Trim();
        if (title.Length == 0 || text.Length == 0 || MemoryCapture.ContainsSecret(text) || MemoryCapture.ContainsSecret(title)) return null;
        if (text.Length > MaxText) text = text[..MaxText];
        var note = new WorkforceMemoryNote(IdOf(title), agentId, title, text, ProjectName(projectPath), DateTimeOffset.Now) { Scope = scope };
        return UseNotes(scope == WorkforceMemoryScope.Project ? projectPath : null, db =>
        {
            var records = db.Record<WorkforceMemoryNote>();
            records.Key(Key(agentId, note.Id)).Value(note);
            // Counted by key; the notes themselves are read only when there are too many and the oldest must go.
            if (records.Keys(Prefix(agentId)).Count > MaxNotesPerAgent)
            {
                var stale = records.FindPrefix(Prefix(agentId)).OrderByDescending(row => row.Value.SavedAt).Skip(MaxNotesPerAgent).Select(row => row.Key).ToArray();
                db.WriteBatch(batch => { foreach (var key in stale) batch.Delete<WorkforceMemoryNote>(key); });
            }
            return note;
        });
    }

    public void Clear(string agentId, string? projectPath = null) => UseNotes(projectPath, db =>
    {
        var keys = db.Record<WorkforceMemoryNote>().Keys(Prefix(agentId));
        db.WriteBatch(batch => { foreach (var key in keys) batch.Delete<WorkforceMemoryNote>(key); });
        return true;
    });

    #endregion

    #region Setup

    public IReadOnlyList<WorkforceAgentConfig> LoadConfig() => ParseConfig(_database.GetSetting(ConfigKey));

    private static WorkforceAgentConfig[] ParseConfig(string? json)
    {
        if (json is null) return [];
        var config = JsonSerializer.Deserialize<WorkforceAgentConfig[]>(json);
        if (config is null || config.Any(c => c is null || c.AgentId is null || c.CliId is null || c.Profile is null))
            throw new JsonException("The saved Multi Agent settings are invalid.");

        // The Database Manager became DevOps: its saved CLI, account and model carry over.
        var hasDevOps = config.Any(c => c.AgentId == WorkforceRole.DevOpsId);
        return [.. config.Select(c => c.AgentId == WorkforceRole.LegacyDatabaseId && !hasDevOps
            ? c with { AgentId = WorkforceRole.DevOpsId } : c)];
    }

    /// <summary>Uses the chat CLI to initialize new roles once. Existing roles keep their saved setup.</summary>
    public IReadOnlyList<WorkforceAgentConfig> LoadOrInitializeConfig(string defaultCli)
    {
        var saved = LoadConfig();
        if (WorkforceRole.All.All(role => saved.Any(c => c.AgentId == role.Id))) return saved;

        _database.UpdateSetting(ConfigKey, json =>
        {
            var current = ParseConfig(json);
            var cli = defaultCli == "codex" ? "codex" : "claude";
            saved = [.. current, .. WorkforceRole.All.Where(role => !current.Any(c => c.AgentId == role.Id))
                .Select(role => new WorkforceAgentConfig(role.Id, cli, "", null))];
            return JsonSerializer.Serialize(saved);
        });
        return saved;
    }

    /// <summary>Updates one role if its settings still match the ones shown in the editor.</summary>
    public void UpdateAgentConfig(WorkforceAgentConfig previous, WorkforceAgentConfig config)
    {
        _database.UpdateSetting(ConfigKey, json =>
        {
            var current = ParseConfig(json);
            var index = Array.FindIndex(current, c => c.AgentId == config.AgentId);
            if (index < 0 || current[index] != previous)
                throw new InvalidOperationException("This agent's settings changed in another window.");

            current[index] = config;
            return JsonSerializer.Serialize(current);
        });
        Changed?.Invoke();
    }

    public void SaveConfig(IEnumerable<WorkforceAgentConfig> config)
    {
        _database.SetSetting(ConfigKey, JsonSerializer.Serialize(config.ToArray()));
        Changed?.Invoke();
    }

    /// <summary>
    /// The team's setup or an agent's memory changed, from any window: Settings edits them, open Multi Agent tabs follow.
    /// Raised on the thread that made the change.
    /// </summary>
    public static event Action? Changed;

    /// <summary>Tells open tabs that memory was edited outside a job (cleared in Settings).</summary>
    public static void NotifyChanged() => Changed?.Invoke();

    #endregion

    #region Usage

    private const string UsageKey = "workforce.usage";
    private const string QuotaKey = "workforce.quota";
    private static readonly Lock UsageLock = new();

    private static string Today => DateTime.Now.ToString("yyyy-MM-dd");

    /// <summary>What the team has used today. Yesterday's totals are not carried over: the count starts again each day.</summary>
    public WorkforceUsage LoadUsage()
    {
        try
        {
            var saved = _database.GetSetting(UsageKey) is { Length: > 0 } json ? JsonSerializer.Deserialize<WorkforceUsage>(json) : null;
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
            _database.SetSetting(UsageKey, JsonSerializer.Serialize(usage));
            return usage;
        }
    }

    /// <summary>Each account's last quota reading, shown at once when the tab opens and then refreshed.</summary>
    public IReadOnlyList<WorkforceQuotaReading> LoadQuotas()
    {
        try
        {
            return _database.GetSetting(QuotaKey) is { Length: > 0 } json ? JsonSerializer.Deserialize<WorkforceQuotaReading[]>(json) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void SaveQuotas(IEnumerable<WorkforceQuotaReading> quotas) =>
        _database.SetSetting(QuotaKey, JsonSerializer.Serialize(quotas.ToArray()));

    #endregion

    #region Schedule

    /// <summary>The project's scheduled tasks, kept in its workspace database so they outlive the tab and Codale.</summary>
    public IReadOnlyList<WorkforceScheduledTask> LoadSchedule(string projectPath) =>
        UseWorkspace(projectPath, db => db.Record<WorkforceScheduledTask>().Find().Select(row => row.Value).ToArray());

    public void SaveScheduled(string projectPath, WorkforceScheduledTask task) =>
        UseWorkspace(projectPath, db =>
        {
            db.Record<WorkforceScheduledTask>().Key(task.Id).Value(task);
            return true;
        });

    public void DeleteScheduled(string projectPath, string id) =>
        UseWorkspace(projectPath, db =>
        {
            db.WriteBatch(batch => batch.Delete<WorkforceScheduledTask>(id));
            return true;
        });

    #endregion

    #region Session

    /// <summary>Manager messages kept per project; the oldest go once there are this many and a margin more.</summary>
    public const int MaxStoredLines = 2000;
    private const int PruneMargin = 200;
    private const int MaxSavedText = 12000;
    private const string ManagerMessagesOnlyKey = "workforce.manager-messages-only";

    private static string LineKey(string agentId, long seq) => Prefix(agentId) + seq.ToString("D20", CultureInfo.InvariantCulture);

    private static bool IsManagerMessage(WorkforceSavedLine line) =>
        line.AgentId == WorkforceRole.ManagerId && line.Kind is "Human" or "Manager";

    private static WorkforceSavedLine Cut(WorkforceSavedLine line) =>
        line.Text.Length > MaxSavedText ? line with { Text = line.Text[..MaxSavedText] + "\n\n(cut)" } : line;

    /// <summary>
    /// Appends the manager's exchange with the human in one transaction.
    /// </summary>
    public void AppendLines(string projectPath, IReadOnlyCollection<WorkforceSavedLine> lines)
    {
        if (lines.Count == 0) return;
        var messages = lines.Where(IsManagerMessage).ToArray();
        if (messages.Length == 0) return;
        UseWorkspace(projectPath, db =>
        {
            RemoveLegacyActivity(db);
            db.WriteBatch(batch =>
            {
                foreach (var line in messages) batch.Put(LineKey(line.AgentId, line.Seq), Cut(line));
            });

            var records = db.Record<WorkforceSavedLine>();
            var keys = records.Keys(Prefix(WorkforceRole.ManagerId));
            if (keys.Count <= MaxStoredLines + PruneMargin) return true;
            var stale = keys.Order(StringComparer.Ordinal).Take(keys.Count - MaxStoredLines).ToArray();
            db.WriteBatch(batch => { foreach (var key in stale) batch.Delete<WorkforceSavedLine>(key); });
            return true;
        });
    }

    private static void RemoveLegacyActivity(CodaleDatabase db)
    {
        if (db.Record<bool>().Key(ManagerMessagesOnlyKey).Get()) return;
        var managerPrefix = Prefix(WorkforceRole.ManagerId);
        var records = db.Record<WorkforceSavedLine>();
        var specialistKeys = records.Keys().Where(key => !key.StartsWith(managerPrefix, StringComparison.Ordinal));
        var managerActivityKeys = records.FindPrefix(managerPrefix, line => !IsManagerMessage(line)).Select(row => row.Key);
        db.WriteBatch(batch =>
        {
            foreach (var key in specialistKeys.Concat(managerActivityKeys)) batch.Delete<WorkforceSavedLine>(key);
            batch.Put(ManagerMessagesOnlyKey, true);
        });
    }

    /// <summary>The manager's newest messages in the project, oldest first.</summary>
    public IReadOnlyList<WorkforceSavedLine> RecentLines(string projectPath, string agentId, int limit) =>
        LinesBefore(projectPath, agentId, long.MaxValue, limit);

    /// <summary>Up to <paramref name="limit"/> manager messages before <paramref name="beforeSeq"/>, oldest first.</summary>
    public IReadOnlyList<WorkforceSavedLine> LinesBefore(string projectPath, string agentId, long beforeSeq, int limit)
    {
        if (agentId != WorkforceRole.ManagerId || limit <= 0) return [];
        return UseWorkspace(projectPath, db =>
        {
            RemoveLegacyActivity(db);
            var records = db.Record<WorkforceSavedLine>();
            var until = beforeSeq == long.MaxValue ? End(Prefix(agentId)) : LineKey(agentId, beforeSeq);
            // Only the keys are listed; just the page asked for is read.
            var keys = records.Keys(Prefix(agentId)).Where(key => string.CompareOrdinal(key, until) < 0).Order(StringComparer.Ordinal).ToArray();
            if (keys.Length == 0) return (IReadOnlyList<WorkforceSavedLine>)[];
            var from = keys[Math.Max(0, keys.Length - limit)];
            return [.. records.FindRange(from, until, limit).Select(row => row.Value)];
        });
    }

    /// <summary>
    /// The CLI conversation the team continues in this project: only the manager's. Specialists start fresh every job,
    /// so a conversation saved for one by an earlier version is never handed back.
    /// </summary>
    public IReadOnlyList<WorkforceSavedSession> LoadCliSessions(string projectPath) =>
        UseWorkspace(projectPath, db => db.Record<WorkforceSavedSession>().Find().Select(row => row.Value)
            .Where(s => s.AgentId == WorkforceRole.ManagerId).ToArray());

    /// <summary>Saves the manager's conversation and drops any specialist's that an earlier version kept.</summary>
    public void SaveCliSessions(string projectPath, IReadOnlyCollection<WorkforceSavedSession> sessions)
    {
        var manager = sessions.Where(s => s.AgentId == WorkforceRole.ManagerId).ToArray();
        UseWorkspace(projectPath, db =>
        {
            var records = db.Record<WorkforceSavedSession>();
            var stale = records.Keys().Where(key => key != WorkforceRole.ManagerId).ToArray();
            if (manager.Length == 0 && stale.Length == 0) return true;
            db.WriteBatch(batch => { foreach (var key in stale) batch.Delete<WorkforceSavedSession>(key); });
            if (manager.Length > 0) records.PutMany(manager.Select(s => KeyValuePair.Create(s.AgentId, s)));
            return true;
        });
    }

    #region Todos

    /// <summary>The manager's checklist for the project, oldest first: kept in its workspace database so it outlives the tab and Codale.</summary>
    public IReadOnlyList<WorkforceTodo> LoadTodos(string projectPath) =>
        UseWorkspace(projectPath, db => db.Record<WorkforceTodo>().Find().Select(row => row.Value).OrderBy(todo => todo.CreatedAt).ToArray());

    public void SaveTodos(string projectPath, IReadOnlyList<WorkforceTodo> todos) =>
        UseWorkspace(projectPath, db =>
        {
            var records = db.Record<WorkforceTodo>();
            var stale = records.Keys().Except(todos.Select(todo => todo.Id)).ToArray();
            if (stale.Length > 0) db.WriteBatch(batch => { foreach (var key in stale) batch.Delete<WorkforceTodo>(key); });
            if (todos.Count > 0) records.PutMany(todos.Select(todo => KeyValuePair.Create(todo.Id, todo)));
            return true;
        });

    #endregion

    /// <summary>Forgets the team's session in the project: every line and every CLI conversation. Memory is kept.</summary>
    public void DeleteSession(string projectPath)
    {
        UseWorkspace(projectPath, db =>
        {
            var lines = db.Record<WorkforceSavedLine>().Keys();
            var sessions = db.Record<WorkforceSavedSession>().Keys();
            db.WriteBatch(batch =>
            {
                foreach (var key in lines) batch.Delete<WorkforceSavedLine>(key);
                foreach (var key in sessions) batch.Delete<WorkforceSavedSession>(key);
            });
            return true;
        });
        ForgetLegacySession(projectPath);
    }

    private static string LegacySessionKey(string project) => "workforce.session:" +
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(NormalPath(project).ToLowerInvariant())))[..32];

    private void ForgetLegacySession(string projectPath)
    {
        if (_database.GetSetting(LegacySessionKey(projectPath)) is { Length: > 0 }) _database.SetSetting(LegacySessionKey(projectPath), "");
    }

    /// <summary>
    /// Sessions used to be one JSON value per project in the application database, rewritten whole on every save.
    /// Moves such a session into the workspace's database, once, and empties the old value. True when one was moved.
    /// </summary>
    public bool ImportLegacySession(string projectPath)
    {
        WorkforceLegacySession? saved;
        try
        {
            saved = _database.GetSetting(LegacySessionKey(projectPath)) is { Length: > 0 } json ? JsonSerializer.Deserialize<WorkforceLegacySession>(json) : null;
        }
        catch (JsonException)
        {
            saved = null;
        }

        if (saved is not { Lines: not null })
        {
            ForgetLegacySession(projectPath);
            return false;
        }

        // Numbered in the order they were said, ending at the moment the session was saved.
        var start = saved.SavedAt.UtcTicks - saved.Lines.Count;
        AppendLines(projectPath, [.. saved.Lines.Select((line, index) => line with { Seq = start + index })]);
        if (saved.Sessions is { Count: > 0 } sessions) SaveCliSessions(projectPath, sessions);
        ForgetLegacySession(projectPath);
        return true;
    }

    #endregion
}

/// <summary>
/// One saved entry of an agent's conversation. <paramref name="Kind"/> and <paramref name="Accent"/> are the app's own names;
/// <see cref="Seq"/> orders the entries and is unique per agent in a project. <paramref name="Attachments"/> are the files
/// a human message went out with; rows saved before they were kept have none (null), and their paths are never guessed.
/// </summary>
public sealed record WorkforceSavedLine(string AgentId, string Kind, string Title, string Text, bool Folded, string Accent, string Glyph,
    IReadOnlyList<Codale.Core.Agents.TurnAttachment>? Attachments = null)
{
    public long Seq { get; init; }
}

/// <summary>A project's session as it used to be saved: one value holding everything. Read once, to move it.</summary>
internal sealed record WorkforceLegacySession(DateTimeOffset SavedAt, IReadOnlyList<WorkforceSavedLine> Lines, IReadOnlyList<WorkforceSavedSession> Sessions);

/// <summary>One agent's share of a day's usage.</summary>
public sealed record WorkforceAgentUsage(long Tokens, int Turns);

/// <summary>What the whole team used on one day (<paramref name="Day"/> is the local date, yyyy-MM-dd).</summary>
public sealed record WorkforceUsage(string Day, long Input, long Output, int Jobs, int Turns, Dictionary<string, WorkforceAgentUsage> Agents)
{
    public static WorkforceUsage Empty(string day) => new(day, 0, 0, 0, 0, []);
}

/// <summary>An account's plan windows as last read; <paramref name="Key"/> is "cli|profile".</summary>
public sealed record WorkforceQuotaReading(string Key, string Label, Codale.Core.Agents.RateLimitSnapshot Limits);
