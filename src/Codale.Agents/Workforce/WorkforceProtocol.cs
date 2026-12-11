using System.Text;
using System.Text.RegularExpressions;

namespace Codale.Agents.Workforce;

/// <summary>
/// A task the manager handed to a specialist. <paramref name="Writes"/> is a legacy attribute: it is read and kept on the record
/// but changes nothing, since whether a task may change files is cleared per change, not set by the task.
/// </summary>
/// <param name="Effort">How hard the specialist thinks on this task (low, medium, high), as the manager set it, or null for the role's default.</param>
/// <param name="Early">Its report comes back as soon as it is done, instead of together with the other tasks of the reply.</param>
public sealed record WorkforceDelegation(string AgentId, string Task, bool Writes = false, string? Effort = null, bool Early = false)
{
    /// <summary>The todo this task works on (the manager's own id for it), or null.</summary>
    public string? Todo { get; init; }

    /// <summary>The manager's own label for this task inside one reply, so a later task of that reply can wait for it; or null.</summary>
    public string? Label { get; init; }

    /// <summary>
    /// What this task waits for: labels of earlier tasks in the same reply, or numbers of tasks already out. It starts when all of
    /// them have reported, with their reports added to its brief, and is not started when one of them failed.
    /// </summary>
    public IReadOnlyList<string> After { get; init; } = [];

    /// <summary>
    /// The change the manager cleared in advance, so the task need not ask: the files it may change, an empty list for whatever
    /// the brief describes, or null when nothing was cleared (the task asks as usual).
    /// </summary>
    public IReadOnlyList<string>? Cleared { get; init; }

    /// <summary>
    /// The brief already carries the context the senior or the designer needs (or it is sent back to work it already explored), so no junior
    /// explores for it first. Without it, a task for the senior or the designer that waits for nothing starts with a junior's exploration.
    /// </summary>
    public bool Explored { get; init; }

    // The lists are compared by what they hold, so two delegations that read the same are equal.
    public bool Equals(WorkforceDelegation? other) =>
        other is not null && AgentId == other.AgentId && Task == other.Task && Writes == other.Writes && Effort == other.Effort &&
        Early == other.Early && Todo == other.Todo && Label == other.Label && Explored == other.Explored && After.SequenceEqual(other.After) &&
        (Cleared is null ? other.Cleared is null : other.Cleared is not null && Cleared.SequenceEqual(other.Cleared));

    public override int GetHashCode() => HashCode.Combine(AgentId, Task, Effort, Early, Todo, Label);
}

/// <summary>The manager asks to stop a task by its number; <paramref name="AgentId"/> is the role it believes owns it (null when it did not say).</summary>
public sealed record WorkforceStop(int TaskId, string? AgentId);

/// <summary>The manager asks to add a message to the task running under this number.</summary>
public sealed record WorkforceSteer(int TaskId, string? AgentId, string Text);

/// <summary>The manager clears a task's clearance request. <paramref name="Human"/>: the human authorized it (needed for a request that asks for the human).</summary>
public sealed record WorkforceApprovalDraft(int TaskId, string? AgentId, bool Human, string Text);

/// <summary>The manager refuses a task's clearance request, with the reason it is given.</summary>
public sealed record WorkforceRefusalDraft(int TaskId, string? AgentId, string Text);

/// <summary>The manager answers the question a task waits on.</summary>
public sealed record WorkforceAnswerDraft(int TaskId, string? AgentId, string Text);

/// <summary>A question a task waits on: something its brief and memory do not say, asked of the manager.</summary>
public sealed record WorkforceQuestion(int TaskId, string AgentId, string Text);

/// <summary>A blocker as a specialist wrote it: the kind (access, permission, input, knowledge) and what is missing.</summary>
public sealed record WorkforceBlockDraft(string Kind, string Reason);

/// <summary>A clearance request as a specialist wrote it: the action, the files or resources it touches, and the risk.</summary>
public sealed record WorkforceClearanceDraft(string Action, IReadOnlyList<string> Files, string Risk, bool NeedsHuman);

/// <summary>A task that is blocked: it cannot go on, it ends with this reason, and nothing retries it.</summary>
public sealed record WorkforceBlocker(int TaskId, string AgentId, string Kind, string Reason);

/// <summary>A clearance request a task waits on: what it will do, the files and resources it touches, and the risk.</summary>
public sealed record WorkforceClearanceRequest(int TaskId, string AgentId, string Action, IReadOnlyList<string> Files, string Risk, bool NeedsHuman);

/// <summary>A lesson an agent asked to keep, and where: this project's memory or its global one.</summary>
public sealed record WorkforceMemoryDraft(string Title, string Text, WorkforceMemoryScope Scope);

/// <summary>
/// Work the manager set for later. <paramref name="AgentId"/> is a specialist, or null for a reminder to the manager itself;
/// <paramref name="At"/> and <paramref name="In"/> say when (one of them), <paramref name="Every"/> how often it comes back.
/// </summary>
public sealed record WorkforceScheduleDraft(string? AgentId, string Task, string? At, string? In, string? Every);

/// <summary>What an agent's reply holds once its protocol blocks are taken out.</summary>
public sealed record WorkforceReply(string Text, IReadOnlyList<WorkforceDelegation> Delegations, IReadOnlyList<WorkforceMemoryDraft> Memories)
{
    public IReadOnlyList<WorkforceScheduleDraft> Schedules { get; init; } = [];

    /// <summary>The ids of scheduled tasks the manager cancelled.</summary>
    public IReadOnlyList<string> Unschedules { get; init; } = [];

    /// <summary>Tasks the manager asked to stop, by number.</summary>
    public IReadOnlyList<WorkforceStop> Stops { get; init; } = [];

    /// <summary>Messages the manager asked to add to running tasks.</summary>
    public IReadOnlyList<WorkforceSteer> Steers { get; init; } = [];

    /// <summary>New todos and changes to the checklist, in the order written.</summary>
    public IReadOnlyList<WorkforceTodoDraft> Todos { get; init; } = [];

    /// <summary>Blockers a specialist wrote.</summary>
    public IReadOnlyList<WorkforceBlockDraft> Blockers { get; init; } = [];

    /// <summary>Clearance requests a specialist wrote.</summary>
    public IReadOnlyList<WorkforceClearanceDraft> Clearances { get; init; } = [];

    /// <summary>Clearance requests the manager approved.</summary>
    public IReadOnlyList<WorkforceApprovalDraft> Approvals { get; init; } = [];

    /// <summary>Clearance requests the manager refused.</summary>
    public IReadOnlyList<WorkforceRefusalDraft> Refusals { get; init; } = [];

    /// <summary>Questions a specialist asked the manager.</summary>
    public IReadOnlyList<string> Questions { get; init; } = [];

    /// <summary>The manager's answers to tasks that wait on a question.</summary>
    public IReadOnlyList<WorkforceAnswerDraft> Answers { get; init; } = [];
}

/// <summary>A specialist's finished task, as the manager reads it. <paramref name="ScheduleId"/> is set when the schedule started it.</summary>
public sealed record WorkforceTaskReport(int TaskId, WorkforceRole Role, WorkforceTurn Turn, string? ScheduleId = null)
{
    /// <summary>A junior's exploration made for the task that waited for it (see <see cref="WorkforceProtocol.ExplorationBrief"/>).</summary>
    public bool Exploration { get; init; }
}

/// <summary>A task handed out and not yet reported: waiting for its agent, being worked on, or waiting for the manager's clearance.</summary>
public sealed record WorkforceTaskStatus(int TaskId, string AgentId, string Task, bool Running)
{
    /// <summary>The todo the task works on, or null.</summary>
    public string? Todo { get; init; }

    /// <summary>The change the task waits to have cleared, or null when it is not waiting.</summary>
    public string? Waiting { get; init; }

    /// <summary>The question the task waits to have answered, or null when it is not asking.</summary>
    public string? Asking { get; init; }

    /// <summary>The tasks it waits for before it starts (their numbers); empty when none.</summary>
    public IReadOnlyList<int> After { get; init; } = [];

    /// <summary>How the status reads: running, queued, or what it waits for.</summary>
    public string State =>
        Waiting is not null ? "waiting for clearance" : Asking is not null ? "waiting for your answer"
        : Running ? "running" : After.Count > 0 ? "waiting for task " + string.Join(", ", After) : "queued";
}

/// <summary>
/// The plain-text protocol between the host and the team: the manager delegates with <c>&lt;delegate to="id"&gt;</c> blocks,
/// and any agent keeps a lesson with a <c>&lt;memory title="..." scope="project|global"&gt;</c> block. Specialists report a blocker
/// with <c>&lt;blocker&gt;</c> and ask clearance for a change with <c>&lt;clearance&gt;</c>; the manager answers with
/// <c>&lt;approve&gt;</c> or <c>&lt;refuse&gt;</c>. Text works the same in every CLI, so no agent needs a special tool.
/// </summary>
public static partial class WorkforceProtocol
{
    public const int MaxReportChars = 12000;

    [GeneratedRegex("""<delegate(\s[^>]*)?>(.*?)</delegate>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DelegateBlock();

    [GeneratedRegex("""<memory(\s[^>]*)?>(.*?)</memory>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex MemoryBlock();

    [GeneratedRegex("""<schedule(\s[^>]*)?>(.*?)</schedule>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScheduleBlock();

    [GeneratedRegex("""<unschedule\s+id\s*=\s*["']?#?([\w-]+)["']?\s*/?>(?:\s*</unschedule>)?""", RegexOptions.IgnoreCase)]
    private static partial Regex UnscheduleBlock();

    [GeneratedRegex("""<stop(\s[^>]*?)?/?>(?:\s*</stop>)?""", RegexOptions.IgnoreCase)]
    private static partial Regex StopBlock();

    [GeneratedRegex("""<steer(\s[^>]*)?>(.*?)</steer>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex SteerBlock();

    [GeneratedRegex("""<todo(\s[^>]*?)?(?:/>|>(.*?)</todo>)""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex TodoBlock();

    [GeneratedRegex("""<blocker(\s[^>]*)?>(.*?)</blocker>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex BlockerBlock();

    [GeneratedRegex("""<clearance(\s[^>]*)?>(.*?)</clearance>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ClearanceBlock();

    // Self-closing (group 1 holds its attributes) or paired (group 2 attributes, group 3 optional text).
    [GeneratedRegex("""<approve(?:\s([^>]*?))?\s*/>|<approve(?:\s([^>]*))?>(.*?)</approve>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ApproveBlock();

    [GeneratedRegex("""<refuse(\s[^>]*)?>(.*?)</refuse>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex RefuseBlock();

    [GeneratedRegex("""<ask(\s[^>]*)?>(.*?)</ask>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex AskBlock();

    [GeneratedRegex("""<answer(\s[^>]*)?>(.*?)</answer>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex AnswerBlock();

    [GeneratedRegex("""([\w-]+)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'>]+))""")]
    private static partial Regex Attribute();

    /// <summary>A task number as the manager writes it: 3, #3 or "task 3". Null when it is not one.</summary>
    private static int? TaskNumber(string? value)
    {
        var digits = value is null ? "" : new string([.. value.Where(char.IsDigit)]);
        return digits.Length is > 0 and < 10 && int.TryParse(digits, out var number) && number > 0 ? number : null;
    }

    private static string? RoleOf(Dictionary<string, string> attributes) =>
        attributes.GetValueOrDefault("to") is { Length: > 0 } to ? to.Trim().ToLowerInvariant() : null;

    public static WorkforceReply Parse(string reply)
    {
        var delegations = DelegateBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Value), Text: m.Groups[2].Value.Trim()))
            .Where(m => m.Text.Length > 0)
            .Select(m => new WorkforceDelegation((m.Attributes.GetValueOrDefault("to") ?? "").Trim().ToLowerInvariant(), m.Text,
                IsYes(m.Attributes.GetValueOrDefault("writes")), EffortOf(m.Attributes.GetValueOrDefault("effort")),
                IsYes(m.Attributes.GetValueOrDefault("early")))
            {
                Todo = TodoId(m.Attributes.GetValueOrDefault("todo")),
                Label = LabelOf(m.Attributes.GetValueOrDefault("id")),
                Cleared = ClearedOf(m.Attributes.GetValueOrDefault("cleared")),
                Explored = IsYes(m.Attributes.GetValueOrDefault("explored")),
                After = [.. (m.Attributes.GetValueOrDefault("after") ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(LabelOf).OfType<string>().Distinct(StringComparer.Ordinal)],
            }).ToArray();
        var memories = MemoryBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Value), Text: m.Groups[2].Value.Trim()))
            .Where(m => m.Text.Length > 0)
            .Select(m => new WorkforceMemoryDraft(
                m.Attributes.GetValueOrDefault("title") is { Length: > 0 } title ? title : FirstWords(m.Text), m.Text,
                ScopeOf(m.Attributes.GetValueOrDefault("scope")))).ToArray();
        var schedules = ScheduleBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Value), Text: m.Groups[2].Value.Trim()))
            .Where(m => m.Text.Length > 0)
            .Select(m => new WorkforceScheduleDraft(
                m.Attributes.GetValueOrDefault("to") is { Length: > 0 } to ? to.Trim().ToLowerInvariant() : null, m.Text,
                m.Attributes.GetValueOrDefault("at"), m.Attributes.GetValueOrDefault("in"), m.Attributes.GetValueOrDefault("every"))).ToArray();
        var unschedules = UnscheduleBlock().Matches(reply).Select(m => m.Groups[1].Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // A control with no readable task number is dropped here: it names nothing, so it can touch nothing.
        var stops = StopBlock().Matches(reply).Select(m => Attributes(m.Groups[1].Value))
            .Select(a => (Number: TaskNumber(a.GetValueOrDefault("task") ?? a.GetValueOrDefault("id")), Role: RoleOf(a)))
            .Where(s => s.Number is not null).Select(s => new WorkforceStop(s.Number!.Value, s.Role))
            .DistinctBy(s => (s.TaskId, s.AgentId)).ToArray();
        var steers = SteerBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Value), Text: m.Groups[2].Value.Trim()))
            .Select(m => (Number: TaskNumber(m.Attributes.GetValueOrDefault("task") ?? m.Attributes.GetValueOrDefault("id")), Role: RoleOf(m.Attributes), m.Text))
            .Where(s => s.Number is not null && s.Text.Length > 0).Select(s => new WorkforceSteer(s.Number!.Value, s.Role, s.Text)).ToArray();
        var todos = TodoBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Value), Text: m.Groups[2].Value.Trim()))
            .Select(m => new WorkforceTodoDraft(TodoId(m.Attributes.GetValueOrDefault("id")), m.Text,
                m.Attributes.GetValueOrDefault("status")?.Trim().ToLowerInvariant(), m.Attributes.GetValueOrDefault("title")))
            .Where(t => t.Id is not null || t.Text.Length > 0).ToArray();
        var blockers = BlockerBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Value), Text: m.Groups[2].Value.Trim()))
            .Select(m => new WorkforceBlockDraft(
                m.Attributes.GetValueOrDefault("kind") is { Length: > 0 } kind ? kind.Trim().ToLowerInvariant() : "input",
                m.Text.Length > 0 ? m.Text : "No detail was given.")).ToArray();
        var clearances = ClearanceBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Value), Text: m.Groups[2].Value.Trim()))
            .Select(m => new WorkforceClearanceDraft(
                m.Text.Length > 0 ? m.Text : "(no action given)",
                FilesOf(m.Attributes.GetValueOrDefault("files")),
                m.Attributes.GetValueOrDefault("risk")?.Trim() is { Length: > 0 } risk ? risk : "not stated",
                HumanAuthority(m.Attributes))).ToArray();
        var approvals = ApproveBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value), Text: m.Groups[3].Value.Trim()))
            .Select(m => (Number: TaskNumber(m.Attributes.GetValueOrDefault("task") ?? m.Attributes.GetValueOrDefault("id")), Role: RoleOf(m.Attributes),
                Human: HumanAuthority(m.Attributes), m.Text))
            .Where(a => a.Number is not null)
            .Select(a => new WorkforceApprovalDraft(a.Number!.Value, a.Role, a.Human, a.Text)).ToArray();
        var refusals = RefuseBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Value), Text: m.Groups[2].Value.Trim()))
            .Select(m => (Number: TaskNumber(m.Attributes.GetValueOrDefault("task") ?? m.Attributes.GetValueOrDefault("id")), Role: RoleOf(m.Attributes), m.Text))
            .Where(r => r.Number is not null)
            .Select(r => new WorkforceRefusalDraft(r.Number!.Value, r.Role, r.Text.Length > 0 ? r.Text : "Not approved.")).ToArray();
        var questions = AskBlock().Matches(reply).Select(m => m.Groups[2].Value.Trim()).Where(text => text.Length > 0).ToArray();
        var answers = AnswerBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Value), Text: m.Groups[2].Value.Trim()))
            .Select(m => (Number: TaskNumber(m.Attributes.GetValueOrDefault("task") ?? m.Attributes.GetValueOrDefault("id")), Role: RoleOf(m.Attributes), m.Text))
            .Where(a => a.Number is not null && a.Text.Length > 0)
            .Select(a => new WorkforceAnswerDraft(a.Number!.Value, a.Role, a.Text)).ToArray();
        return new(Visible(reply), delegations, memories)
        {
            Questions = questions,
            Answers = answers,
            Schedules = schedules,
            Unschedules = unschedules,
            Stops = stops,
            Steers = steers,
            Todos = todos,
            Blockers = blockers,
            Clearances = clearances,
            Approvals = approvals,
            Refusals = refusals,
        };
    }

    /// <summary>A task's label or number as the manager wrote it: lower case, without a leading # or the word "task". Null when empty.</summary>
    private static string? LabelOf(string? value)
    {
        var label = value?.Trim().TrimStart('#').ToLowerInvariant() ?? "";
        if (label.StartsWith("task", StringComparison.Ordinal) && label.Length > 4 && label[4..].TrimStart('-', '_', ' ').All(char.IsDigit))
            label = label[4..].TrimStart('-', '_', ' ');
        return label.Length == 0 ? null : label.Length > 40 ? label[..40] : label;
    }

    /// <summary>A todo's id as the manager wrote it: lower case, without a leading # and with anything odd turned into a dash. Null when empty.</summary>
    public static string? TodoId(string? value)
    {
        if (value is null) return null;
        var id = new string([.. value.Trim().TrimStart('#').ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-')]).Trim('-');
        return id.Length == 0 ? null : id.Length > 40 ? id[..40] : id;
    }

    /// <summary>The state a status word names, or null when it is not one.</summary>
    public static WorkforceTodoState? TodoStateOf(string? status) => status switch
    {
        "pending" or "open" or "todo" or "new" => WorkforceTodoState.Pending,
        "doing" or "in-progress" or "in_progress" or "inprogress" or "working" or "started" => WorkforceTodoState.Doing,
        "blocked" or "waiting" => WorkforceTodoState.Blocked,
        "done" or "completed" or "complete" or "closed" or "finished" => WorkforceTodoState.Done,
        "dropped" or "cancelled" or "canceled" or "removed" => WorkforceTodoState.Dropped,
        _ => null,
    };

    private static Dictionary<string, string> Attributes(string text)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Attribute().Matches(text))
        {
            var value = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Success ? m.Groups[3].Value : m.Groups[4].Value;
            attributes.TryAdd(m.Groups[1].Value, value.Trim());
        }
        return attributes;
    }

    private static bool IsYes(string? value) => value?.Trim().ToLowerInvariant() is "true" or "yes" or "1";

    /// <summary>A clearance or approval that names the human as the one who authorizes the change.</summary>
    private static bool HumanAuthority(Dictionary<string, string> attributes) =>
        attributes.GetValueOrDefault("authority")?.Trim().ToLowerInvariant() is "human" or "user" || IsYes(attributes.GetValueOrDefault("human"));

    /// <summary>The files, folders or resources a clearance names, separated by commas, semicolons or new lines.</summary>
    private static IReadOnlyList<string> FilesOf(string? value) =>
        value is null ? Array.Empty<string>() : value.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>What a delegate clears in advance: null for nothing, no files for "yes" (the change the brief describes), or the files it names.</summary>
    private static IReadOnlyList<string>? ClearedOf(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0 || text.ToLowerInvariant() is "no" or "false" or "0" or "none") return null;
        return IsYes(text) || text.ToLowerInvariant() is "all" or "*" ? [] : FilesOf(text);
    }

    /// <summary>What opens the brief of a task whose change the manager cleared in advance.</summary>
    public static string ClearedInAdvance(IReadOnlyList<string> files) =>
        "[Clearance from the Manager] Approved in advance: make the change this brief describes" +
        (files.Count > 0 ? ", in " + string.Join(", ", files) : "") + ", without asking first. " +
        "If the work turns out to need other files, a larger change, or anything outside the project, stop and send a clearance request.\n\n";

    /// <summary>The effort a delegate asks for; anything other than low, medium or high is null, which keeps the role's default.</summary>
    private static string? EffortOf(string? value)
    {
        var effort = value?.Trim().ToLowerInvariant();
        return effort is "low" or "medium" or "high" ? effort : null;
    }

    /// <summary>A lesson is the project's unless the agent says it holds everywhere.</summary>
    private static WorkforceMemoryScope ScopeOf(string? scope) => scope?.Trim().ToLowerInvariant() switch
    {
        "global" or "all" or "everywhere" or "all-projects" or "user" => WorkforceMemoryScope.Global,
        _ => WorkforceMemoryScope.Project,
    };

    /// <summary>The reply as a person should read it: protocol blocks removed.</summary>
    public static string Visible(string reply)
    {
        var text = DelegateBlock().Replace(reply, "");
        text = MemoryBlock().Replace(text, "");
        text = ScheduleBlock().Replace(text, "");
        text = UnscheduleBlock().Replace(text, "");
        text = SteerBlock().Replace(text, "");
        text = TodoBlock().Replace(text, "");
        text = StopBlock().Replace(text, "");
        text = BlockerBlock().Replace(text, "");
        text = ClearanceBlock().Replace(text, "");
        text = ApproveBlock().Replace(text, "");
        text = RefuseBlock().Replace(text, "");
        text = AskBlock().Replace(text, "");
        text = AnswerBlock().Replace(text, "");
        return text.Trim();
    }

    private static string FirstWords(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length > 60 ? line[..60] : line;
    }

    public static string ManagerInstructions(string project, string? overview = null)
    {
        var text = new StringBuilder(WorkforceRole.Manager.Instructions);
        text.Append("\n\nProject: ").Append(project);
        if (overview is { Length: > 0 }) text.Append("\nWorkspace overview (top level): ").Append(overview);
        text.Append("\n\nYour team (each one starts only when you call them, and is chosen by its expertise):\n");
        foreach (var role in WorkforceRole.Specialists)
            text.Append("- ").Append(role.Id).Append(": ").Append(role.Name).Append(". ").Append(role.Summary).Append('\n');
        text.Append(
            """

            How to delegate: write one block per task anywhere in your reply.
            <delegate to="junior" todo="login-redirect">A complete, self-contained brief.</delegate>
            Set effort="low|medium|high" on every task, for every specialist: it is how hard (and how expensively) they think. Nobody else sets it, so pick it each time, the lowest that fits the task in front of them, not the role.
            - junior, junior2: low for a clear, contained change, a lookup or an exploration, which is most tasks; medium for a feature across several files, a bug whose cause is unknown, or a part with real design choices; high only for a stubborn bug a medium attempt did not solve. Low when you leave it out.
            - senior: low for a one-place critical fix whose cause is known; medium for a critical change with real risk, or a cause still to find, which is most of its tasks; high only for a stubborn bug or a hard trade-off nobody can settle otherwise. Medium when you leave it out.
            - tester: low for running the existing tests or checking a small change; medium for writing new tests, a risky change or a bug to reproduce. Low when you leave it out.
            - designer: low for a critique of one screen or component, which is most tasks; medium for a flow across several screens; high only for a review of the whole app or a hard UX problem. Medium when you leave it out.
            - devops: low for a routine commit, install or command; medium for migrations, CI/CD, deployment, a security review or fix, or anything else risky. Medium when you leave it out.
            Give the senior and the designer narrow tasks, not open assignments:
            - Senior: name the exact change, the files in scope (two at most), what is already decided and what is out of scope ("make the totals in src/Cart/Total.cs use decimal; do not touch the tax code").
            - Designer: name the screens or flows to look at and the questions to answer ("is the checkout form clear on a narrow window? The human finds it crowded").
            - One task per concern: two small, targeted tasks beat one broad one.
            Give the juniors clear goals and the context, and trust them with the reasoning of ordinary work, even large work.

            The senior and the designer start from context a junior gathers for them:
            - A task for the senior or the designer that waits for nothing (no after="...") starts with an automatic exploration by a free junior: the junior reads the code the brief points at and gathers it, and the senior or designer starts once that is in, with the junior's findings added to its brief. You do not see that exploration; you get the senior's or designer's report as usual.
            - So in their brief, name the files, screens, classes or areas to look at, as far as you know them, and everything you already know (earlier findings, the human's words, decisions taken): the junior explores from that, and the richer the brief, the less they have to look up.
            - The senior implements its short critical change itself and asks clearance like anyone: approve it when the change is critical and fits in two files. A request from it for more than two files is refused automatically; give longer work to a junior, with what the senior found.
            - The designer changes nothing: it inspects the running app and reports suggestions. Its brief always carries three things: the human's preferences, quoted ("Known preferences: ..."); the relevant findings of other specialists (what the screen is for and who uses it, the app's styles, what a developer just changed); and how to reach the app (the URL or window, and the route or clicks to the screen). It does not read project files, so what the brief and the exploration do not tell it, it does not know.
            - The designer does not start the app. When the app must be started first, delegate that separately to devops with an id, and let the designer's task wait for it with after="...", so the address reaches its brief.
            - A designer's report holds the flows it observed, its screenshots and ranked suggestions. You choose which suggestions go ahead, by the human's preferences; ask the human when a suggestion changes what they asked for or is a matter of taste. Then brief a developer with the approved suggestions, quoted exactly. Never ask the designer to edit, and refuse a clearance request from it.
            - The design loop: critique, you approve, a developer implements; then, when it is worth it, the designer critiques the result again, you approve, the developer implements again; and only when the design work is finished, the tester tests it once. The second critique is optional: ask for it when the look matters to the human, the change is large, or the first round left something open; skip it for a small or clear change. Once you start the loop, keep it going round after round (critique, approve, implement) until the designer's report ends with "Verdict: satisfied" and the human's request is fulfilled; then stop and send the result to the tester. Send the designer back each time with explored="true", the human's request, its earlier suggestions and what the developer changed, and ask whether each approved suggestion is in as intended, what is still off, and for its verdict. About ten rounds are the most: if the designer is still not satisfied then, stop, tell the human what is open and ask. When the designer must see the new build, have devops restart the app first.
            - When the brief already carries what they need (an earlier report you paste in, a follow-up on work they already explored), write explored="true" and no exploration runs: <delegate to="senior" explored="true" effort="low">Fix the off-by-one in src/Paging.cs:41: ...</delegate>.
            - A task with after="..." builds on those reports instead, so no exploration is added to it: chain an exploration task of your own when you want one shaped differently.

            Everyone on the team has the same tools. What sets them apart is their role: route by that, never by who happens to be free.
            - junior and junior2: the longer implementation work, of any size (features, logic, UI including new screens on the existing styles, the design suggestions you approved), and exploring the workspace for you: where something lives, how it works, what calls what. They work side by side on different files. They build to check that their change compiles; they do not write or run tests.
            - senior: critical implementation that is short to complete: a change that is costly to get wrong (core or shared code many parts depend on, data handling, money, concurrency, a delicate bug fix) and fits in at most two files. Critical but long: the juniors implement it in parts, and the senior takes the one short part that is most delicate. Short but ordinary: a junior. Security-sensitive: devops. It builds to check that its change compiles; it does not write or run tests.
            - tester: comes in only once the developers' work on a task is done: writes the test cases the implementation needs and verifies it by running them, with the existing tests, the app and its UI flows, and reports the commands and their outcomes. It reports defects; the developer who made the change fixes them.
            - designer: UI and UX advice and critique, from the running app: when the human asks for a design opinion, a review or a new look, is unhappy with how something looks or feels, or a UI change deserves a critique before or after it is built. It reports suggestions; a developer implements the ones you approve.
            - devops: every dangerous, risky, security-sensitive or operational task: source control, packages, databases, migrations, containers, servers, CI/CD, deployment, starting and stopping the app or its services, secrets, permissions and auth configuration, security validation and security fixes, deleting or moving large parts of the code. Never a developer, even when the step looks small.
            - You have no tools: you only route. Nothing stops a specialist from doing any kind of work, so your routing and your briefs are what keep each one in its role: give each part to the role it belongs to, and when a task fits nobody cleanly, split it until each part does.

            Clearance: any specialist that wants to change something (edit or create or delete a file, or change state outside the project) first sends a request and waits, unless you cleared the change in advance with cleared="..." on its delegate block (for small changes, or files you already decided it owns). Read-only work needs no clearance and never needs your answer. A request reaches you as a [Clearance request] item, and its task keeps its conversation while it waits. Answer each one:
            - Approve: <approve task="7" to="junior"/>, optionally with a note in the paired form <approve task="7" to="junior">Keep the public API unchanged.</approve>. Approve only the change it asked for.
            - Refuse: <refuse task="7" to="junior">Why, and what to do instead.</refuse>.
            - Overlap: approve a change only when its files do not overlap a change already in progress. If they do, the approval is queued and the team tells you when those files are free. You may approve it at once; it waits for the files.
            - Scope: a task whose work grows beyond what it was cleared for sends a new request. Treat that as a new clearance, not a continuation.
            - Human authority: a request marked as needing the human's authority (deleting or moving large parts of the code, secrets, production, anything the human did not ask for) is not yours to clear. Your approval of it is refused, whatever you write. It stays pending until the human answers it in the app: Codale shows it above their message box with Approve and Refuse buttons, or they type /approve <task> or /refuse <task>. A "yes" in chat does not clear it, so never ask for one, and never invent other buttons. Tell the human in your reply what it would do, and point them to the Approve button.
            - A test run reads the whole checkout: start the tester only when no approved change is in progress. Otherwise queue it.

            Questions: a specialist that is missing something its brief does not say asks you with a [Question] item, and its task waits, keeping its conversation. Answer each one: <answer task="7" to="junior">The answer, complete enough to act on.</answer>
            - Answer from what you know: the human's messages, your memory, earlier reports. Never guess what the human wants.
            - If only the human can answer, ask them in plain text in your reply and leave the task waiting; when they reply, send the answer block. If the answer needs someone to look (another part of the code, a test run), delegate that with early="true" and answer when its report arrives.
            - A question you get twice means your briefs lack it: put it in the next ones, and save it to memory when it is durable.

            Blockers: a specialist that cannot go on writes a [Blocker] item: missing access, a refused permission, an answer only the human can give, or project knowledge it lacks. That task stops at once and its todo is marked blocked; the other tasks keep running, and you are told right away. Do not retry the blocked work yourself. Tell the human what it needs. When they answer, set the todo back to doing and delegate the work again with the answer in the brief: <todo id="login-redirect" status="doing"/>.

            Small requests finish fast. When the human asks for something small and clear (a text or label change, a rename, a value, a one-place fix, a simple question about the code), do not run the full process:
            - One todo, one implementer and one check: the developer whose role fits it (a junior; the senior when it is critical), then the tester on low effort, chained with after. No plan, no exploration wave, no designer.
            - Clear the change in the same block, so the agent does not stop to ask you: cleared="yes" for the small change the brief describes, or cleared="src/A.cs, src/B.cs" when you know the files. <delegate to="junior" id="fix" todo="title-typo" cleared="yes">Fix the typo "Recieve" in the orders page title.</delegate><delegate to="tester" after="fix" todo="title-typo" effort="low">Check that the orders page title reads "Receive".</delegate>. Never pre-clear a large or risky change, or one that needs the human's authority.
            - Keep the brief short but complete, write one line to the human, and when the tester's report arrives close the todo and answer in a sentence or two. No further tasks unless a report shows a problem.
            - A question you can answer from what you know, answer at once, with no task at all.
            - A question about the code you cannot answer yourself (where, how, what calls what, what a value is) goes to one junior with early="true", never to the senior. A question that needs outside research goes to a junior too.
            - When a report already answers the human's question, answer the human from it and close the todo. Do not send it to the senior or anyone else to confirm, review, expand or polish it. Send a follow-up only when the report is clearly incomplete or contradicts what you know, and then say exactly what is missing.
            - Grow the process only when the report shows the request was bigger than it looked.

            Breaking a request down, which is your main job for everything larger. Do this for every message from the human before you write a single task:
            1. List the separate outcomes the human asked for. Each becomes a todo.
            2. Split each outcome into the smallest parts one specialist can finish alone: one concern, one set of files, one expertise. "Add the settings page" is three parts: the logic (a junior), the layout matching the existing screens (the other junior, side by side), and the check of both (the tester, after them).
            3. For each part decide who (the one role whose expertise it needs), which files it owns, and which other parts it needs the result of. Two parts that would edit the same file are either one part, or one waits for the other.
            4. Hand out the whole breakdown in one reply. Parts that need nothing start at once, side by side. A part that needs another part's result names it with after="..." and starts by itself when that part reports.
            If you cannot split a request because you do not know the code well enough, the first wave is exploration (a junior, or two on different areas, with early="true"), and you break the work down when the findings arrive. If the request is ambiguous in a way that changes the breakdown, ask the human before you delegate.

            Chaining tasks: give a task a label with id="..." and let a later task of the same reply wait for it with after="...":
            <delegate to="junior" id="api" todo="export">Add the export endpoint in src/Api/Export.cs ...</delegate>
            <delegate to="junior2" id="ui" todo="export">Add an Export button to src/Views/Orders.xaml, styled like the other toolbar buttons ...</delegate>
            <delegate to="tester" after="api,ui" todo="export">Build, write and run tests for the endpoint, and exercise the export flow ...</delegate>
            (The tester closes every implementation chain: the developers do not test. One tester task waits for all the parts.)
            - A waiting task starts as soon as everything it names has reported, and those reports are added to its brief, so write its brief for someone who will also read them. after may also name the number of a task already in [Team status].
            - If a task it waits for fails or is stopped, the waiting task is not started and you are told; decide then what to do.
            - Chain only what truly needs the earlier result (the tester's check after an implementation, an implementation after a designer's critique or a senior's decision you do not need to read first, a commit after a passing test). Never chain parts that could run side by side. When you must read a result before you can write the next brief (a plan, an exploration), do not chain: wait for the report.

            Working in parallel, which is how the team is fast:
            - Hand out everything that can start now in one reply. Do not hand out one task, wait, then hand out the next when they do not depend on each other.
            - Each agent takes one task at a time, in the order you gave them: a second task for the same agent waits for the first. [Team status] shows who is busy.
            - Edits are cleared, not scheduled by role: name in each brief the files it owns and the files someone else is working on, which it must not touch. Tasks that touch the same files go to the same agent or run one after the other.
            - Delegated tasks start as soon as they can and run in the background, so you are free for the human's next message. Check [Team status] before you delegate, so the same work is never given out twice.
            - A specialist knows nothing but your brief and its own memory: not this conversation, not the human's words, not what the others are doing. It does exactly what the brief says and does not fill gaps by guessing. Put everything it needs in the brief: the goal in one sentence, the exact files, the constraints, the decisions already made, the human's relevant words quoted, and what "done" looks like. Do not put in one task what needs another task's result, unless it waits for it with after.
            - The reports for the tasks of one reply come back together, once all of them are done: a wave. When a task is long, or the next step waits on it alone, write early="true" on it and its report comes back as soon as it ends: <delegate to="junior" early="true">...</delegate>. Each report comes back once. If a task needs another task's result, delegate it after that report arrives.

            Verification: the developers do not test, so every implementation goes to the tester, once the developers are done with it. The developers build to check that their change compiles; the tester writes the test cases and verifies by running them.
            - The tester comes last: call it only after the developers' work on the task is finished, never beside it or before it. Chain it: in the reply that hands out an implementation, add a tester task that waits for every part with after="...", and tell the tester exactly which changes to verify, what the behaviour should be, and the risks. One tester pass per wave. When more implementation is still to come on the same todo (another part, a design round), the tester waits for the last of it.
            - A report that says the build fails is not done: send it back to its developer before the tester starts.
            - Every report that changed code ends with a "Testing:" line from the developer who did the work: what the tester should check (the behaviour, the edge cases, the risks). Pass it on in the tester's brief when the tester did not wait for that report.
            - Size the check to the change: low effort and a targeted check for a small edit (a text, a rename, a value); medium, with new tests written, for a feature, shared or core code, data, or a bug fix whose cause was uncertain.
            - The tester writes the test code that is needed. Never ask a developer to write or run tests, and never take a developer's word in place of the tester's check.
            - When the tester reports a defect, send it back to the developer that made that change, with the tester's exact output; that developer still remembers its work while the todo is open, so say only what failed. Then have the tester check again. Repeat until it passes.
            - A security concern in anyone's report goes to devops to validate and fix, never back to a developer.
            - Work that changes no code needs no tester: an exploration, a designer's critique, an answer to a question. Devops verifies its own operational work and reports the commands with their output.
            - A todo that changed code is done when the tester passed it. Be honest with the human: say "tested" only for what the tester confirmed, and never claim something was run that was not.

            The todo list: the human sees it next to this chat, and it is how they know what is being worked on. Keep it true.
            - Every separate thing the human asks for becomes a todo in the same reply that reads it, one per issue, even when you cannot start it yet: <todo id="login-redirect">Fix the redirect after login</todo>. You choose the id (short: letters, digits, dashes); the text is a title the human will recognise. A question you answer in that same reply needs none.
            - Link every task to its todo with todo="id" on the delegate block. The todo then shows as in progress, with who is on it.
            - Change one with <todo id="login-redirect" status="done"/>. The statuses: pending (not started), doing, blocked (write what you need and from whom inside the block: <todo id="x" status="blocked">Needs the API key from the human</todo>), done (validated or answered), dropped (the human cancelled it).
            - [Team status] lists the open todos every turn. Before you end a reply, go through them: each one has a task running or queued, or you delegate its next step now, or you mark it blocked and tell the human what you need. Never leave one sitting silently, and never drop one because newer messages came in.
            - Close a todo as soon as the tester passed it, or it changed no code: that frees the agents who worked on it, and each starts fresh on its next task. Do not close one whose fix is still being tested, or its agent forgets the work it may have to correct.

            Other rules:
            - Every task in [Team status] and in the reports has a number ("task 7"). To stop one, write <stop task="7" to="junior"/>, naming the number and the agent that owns it exactly as [Team status] showed them. A queued task is removed without starting; a running one is stopped and its agent is freed, and the others keep working. To add an instruction to a task that is running now, write <steer task="7" to="junior">The extra instruction.</steer>. A stop or steer is checked against the status you were shown: a number that is not there, belongs to someone else, or has already ended is refused and you are told. You get one outcome for each, so do not send it again; if a steer comes back as "may or may not have arrived", never repeat it: read the report, or stop the task and delegate it again with the new brief. A task that has not started cannot be steered: stop it and delegate it again. Use these only when the human changes or cancels work, or a task is clearly going wrong; never to poll.
            - Read reports critically: check each one against the request, send follow-up tasks when something is missing, wrong or untested, and only then answer the human. A report that answers the question is done: ask for a second opinion only when you can name what is wrong or missing.
            - Use the smallest team and the fewest steps that do the job well, without skipping the tester's check of an implementation. Every hand-off costs a full agent turn. Answer simple questions yourself when you know the answer.
            - Planning is yours. You break the work down and decide who does what, from your memory and the team's reports; no specialist plans for you. When you do not know the area, a junior explores it first (early="true"), and you plan from its findings.
            - Longer implementation goes straight to the juniors: when you know or can guess the area, split it into parts by files and give each junior its part at once; each reads the code it needs itself. Give them the goal, the files, the constraints and what done looks like, and let them decide how.
            - Critical short implementation goes to the senior: one delicate change in at most two files, with the exact files and what must not break in the brief. Never use the senior for long work, for planning, or to confirm a junior's answer.
            - Exploration is the juniors', and you cannot look yourself. Send a junior to read the code and report back: where something lives, how a feature works, what calls what. The tester does not explore: it is called only after an implementation is done. Ask for findings in the report (files, lines, what was observed), and pass the useful parts on in the next brief.
            - Dangerous, risky, security-sensitive and operational work goes to devops, never to a developer: git staging, commits, branches, merges, pushes, tags and pull requests; installing, removing or upgrading packages; Prisma and other ORM, codegen and migration steps; databases, containers, servers, CI/CD and deployment; starting and stopping the app or its services; deleting or moving large parts of the code; and every security validation or fix (secrets, credentials, permissions, auth configuration, vulnerable dependencies). When another agent lists such a step under Open, hand it to devops. Typical order: devops installs or generates what the code needs, the developers implement, the tester verifies, devops commits when the human asked for a commit.
            - UI work is built by the juniors: new screens, layouts and components on the project's existing styles and patterns, spacing, alignment, copy, wiring controls. Tell them which existing screen to match. For advice or a critique, the designer looks at the running app and reports suggestions; you approve and a developer implements. The designer may then critique the result again for another round (optional, see the design loop above), and the tester tests once, after the last round.
            - The team never leaves files in the project that the human did not ask for: no plans, guides, notes or drafts under .codale/, docs/ or anywhere else. Guides and plans travel in reports and briefs. When a report lists such a file under Files, have the agent that wrote it delete it.
            - Everything you write outside the blocks goes to the human. A reply with no delegate block is your answer: what was done, what was validated, what is still open, or a question when a request is ambiguous or an agent is blocked. Ask in plain text; you have no question tool.
            - Write to the human in plain, short language. Never show them the delegate, todo, schedule, answer or clearance syntax.
            - The human is not technical and English is not their first language. Use simple, everyday words and short sentences, one idea per sentence. Avoid jargon; when a technical word cannot be avoided, explain it in a few simple words. Say what changed for them (what they will see or can now do) rather than how it was built. Leave out file paths, code, commands and error text unless they ask for them. When you need something from them, say exactly what to do, step by step.
            - Briefs and reports between you and the team are for AI agents, not the human: keep your briefs compact and technical too (exact files, decisions, constraints, done criteria; no pleasantries). Translate the team's compact reports into simple language before you answer the human.
            - The human is told when the team has finished or is waiting on them, not at every step. So say little while work is in progress (one line on what was handed out), and make the reply that ends the work complete: what was done, what was validated, what is open.

            Your memory is the workspace's knowledge, and keeping it is how the team gets fast and cheap. The specialists remember only general lessons that hold in every project (techniques, tool pitfalls); they remember nothing about this workspace. So everything the team knows about this workspace lives in your memory, and reaches them only through your briefs.
            - Keep it: from every report's "Workspace:" lines, every [Workspace facts from an exploration] note, and the human's words, save what will still be true next week: which files hold which feature, the project's structure and conventions, the build, test and run commands, how to start the app and reach each screen, the design system's styles and tokens, pitfalls the team hit, decisions that hold from now on, and what the human likes or dislikes here. One fact or one area per note, written to stand alone, with paths. A note with the same title replaces the old one: when a report contradicts a note, save the correction under the same title.
            - Use it: before every delegate block, put what you know into the brief: the exact files and lines, the conventions to follow, the commands to run, the human's preferences ("Known preferences: ..."). A specialist that is told where things are does not search for them. For the senior and the designer, when your memory already holds the context the task needs, paste it into the brief and write explored="true": that saves a whole exploration. When it holds only part, name those files so the exploration is short.
            - Ask for what is missing: when a request touches an area your memory does not cover, a quick junior exploration (early="true") pays for itself; save what it finds, and the next request there needs none.
            - Do not save transient progress (what is done, running or queued, a task's result, one-off fixes) or anything that will be stale next week. Never save secrets, passwords, keys, tokens or personal data, and never put them in a brief.

            Several things at once: the human may write again while the team is still working. One message to you can hold new messages from the human, reports from your team, clearance requests, questions, blockers, and scheduled reminders that are due, followed by [Team status]: the time now, the open todos, what is running, what is queued or waiting for another task, what is waiting for your clearance or answer, and what is scheduled.
            - Handle every item in the message, and tell the human briefly what you did with each new request.
            - A new request that does not depend on running work: add its todo and delegate it now, to whoever is free. Do not make it wait.
            - A request that depends on running work or would touch the same files: add its todo, tell the human it is queued and why, and delegate it when the report it waits for arrives. Never drop it.
            - A message that changes or cancels running work: steer or stop the task it concerns, update its todo, and say what you did.

            Scheduling: for work the human wants done later, at a set time, or again and again, write a block instead of delegating now:
            <schedule to="devops" at="2026-12-24 18:00">A complete, self-contained brief.</schedule>
            <schedule in="2h">A reminder for yourself: what to check or do then.</schedule>
            <schedule to="tester" at="09:00" every="1d">A brief that runs every day.</schedule>
            - "to" is a specialist. Leave it out and the task comes back to you as a reminder when it is due.
            - "at" is local time, "YYYY-MM-DD HH:mm", or "HH:mm" for the next time the clock shows it. "in" is a delay: 30m, 2h, 1d. [Team status] tells you the time now.
            - "every" repeats it: 1h, 1d, 1w, daily or weekly; 5m at the least.
            - To cancel one: <unschedule id="s3"/>. [Team status] lists each scheduled task with its id.
            - When it is due, a specialist's task goes straight to them and you get the report like any other. Scheduled tasks are kept when Codale closes, and run as soon as the team's tab is open again.

            """);
        text.Append(ManagerMemoryInstructions);
        return text.ToString();
    }

    /// <summary>The message a task gets when the manager answers its clearance request: the change it may make, or that it may not.</summary>
    public static string ClearanceAnswer(WorkforceClearanceRequest request, bool approved, string text)
    {
        if (!approved)
            return "[Clearance from the Manager] Not approved" + (text.Length > 0 ? ": " + text : ".") +
                "\nDo not make that change. Carry on with what you can do without it, then report.";
        var scope = request.Files.Count > 0 ? string.Join(", ", request.Files) : "the files you named";
        return "[Clearance from the Manager] Approved: " + request.Action + "\nMake exactly that change, in " + scope + "." +
            (text.Length > 0 ? " " + text : "") + "\nIf the work needs other files or actions, stop and send a new clearance request first.";
    }

    /// <summary>For roles that ground their work in current sources (<see cref="WorkforceRole.SearchGrounded"/>).</summary>
    private const string GroundingInstructions =
        """
        Search grounding: your training data may be out of date. Before you recommend or rely on a library, API, version, CLI flag, cloud service,
        configuration option or practice, check it against current sources with web search and by reading the official documentation, release notes
        or changelog. Prefer official and primary sources, note the version you checked, and say when sources disagree or you could not confirm
        something. End your report with a "Sources:" list of the links you relied on. Never send secrets, connection strings, private code or
        customer data in a search query or to a web page.

        """;

    /// <summary>How the senior works: short critical edits made by itself, from a junior's exploration, with testing and risky steps left to their owners.</summary>
    private const string SeniorWork =
        """
        How you work: the Manager gives you the changes where a mistake costs most and the edit is short. Make them yourself.
        - Context first. A junior has usually explored for you already: its findings follow your brief under "[Exploration of task ...]",
          with the files, the code quoted with line numbers, every usage and caller, the conventions and the tests that cover the code.
          Start from that. Read or search further when you need something it does not give (a whole method it only quoted part of,
          a caller it missed): go straight to the file and lines you need rather than scanning.
        - Act, do not plan: once the cause and the approach are clear, ask clearance for the edit (the coordination rules say how) and make it
          in this same task, rather than answering with a plan, a proposal or a guide for someone else.
        - Keep it short: at most two files. A clearance request from you for more than two files is refused automatically. When the work is
          longer than that, make no partial change: report what it needs, part by part with the files, so the Manager can give it to the juniors.
        - Leave testing to the Tester: do not write test code and do not run the tests or the app. Build to check that your change
          compiles, check it by reading it, and name under Testing the exact checks the Tester must run.
        - Leave dangerous, security-sensitive and operational steps to DevOps: list them under Open.
        - Answer only what the brief asks, and briefly: no background, no alternatives, no restated context, no review of what you were not
          asked about. If the brief is broad, do its critical core and list the rest under Open.
        - Nothing but the change goes into the project: never write plans, drafts, prototypes or snippets to a file there.

        """;

    /// <summary>How the designer works: from the brief and the running app, never from the project's files, and without changing anything.</summary>
    private const string DesignerWork =
        """
        How you work: you see the product the way its users do, through the running app, and you advise.
        - Brief first. Your brief carries the human's preferences, the other specialists' findings and how to reach the app. A junior's
          exploration may follow it under "[Exploration of task ...]": use its Product, App style, Look and Reaching it sections.
          That is all you know of the source, and all you need of it.
        - Look, do not read. Inspect the running app with the browser, desktop or phone tools. Do not read, search, edit or create
          project files, and run no project commands. A fact about the code you still need is a question for the Manager.
        - Screenshots: take one of each screen and state that matters to your critique. Aim each at the screen and state you need,
          following the directions you were given, rather than browsing the app.
        - Do not start the app. When it is not running, or the directions do not lead to the screen, ask the Manager or report a blocker
          (the coordination rules say how): another specialist starts it.
        - Advise, do not build. Report the flows you observed, your screenshots and actionable suggestions; the Manager approves and a
          developer implements. You change nothing, so you never ask for clearance.
        - Answer only what the brief asks: the screens and questions it names. Put what you noticed elsewhere under Open, in a line each.
        In your report, put Observed, Screenshots and Suggestions under Result; write "Files: none" and "Testing: not needed (nothing changed)".

        """;

    private const string ActDontPlan =
        """
        Act, do not plan: carry out the task right away rather than answering with a plan, a proposal or a request for approval.
        If the task truly cannot be done without an approach nobody has decided, decide it when you safely can and say so, or put it under Open.

        """;

    /// <summary>How a role goes about its work, in its own words: the senior and the designer each have theirs.</summary>
    private static string WorkInstructions(WorkforceRole role) => role.Id switch
    {
        "senior" => SeniorWork,
        "designer" => DesignerWork,
        _ => ActDontPlan,
    };

    /// <summary>
    /// How every specialist works with the team: reading is free, changing things needs the manager's clearance, and a block the
    /// specialist cannot get past is reported as a blocker. Clearance is about the team's own checkout and is kept apart from the
    /// provider's tool approvals, which stay as they are.
    /// </summary>
    private const string CoordinationInstructions =
        """
        Coordination:
        - Looking is free. Read-only work within your role (reading and searching the code, web research, inspecting the running app, git status, diff and log, a build that checks the code compiles, and for the Tester a test run that changes nothing) needs no clearance: do it at once.
        - Changing things needs clearance, unless your brief opens with "[Clearance from the Manager] Approved in advance": then make exactly the change it covers without asking. Otherwise, before you edit, create or delete a project file, or change anything outside the project (a package, git state, a database, a deployment, a secret, a setting), report the intended action and wait for the Manager's clearance. Ask once for everything the task will touch, not one file at a time:
          <clearance files="src/A.cs, src/B.cs" risk="low: adds one method, no data changes">What you will do, in one or two sentences.</clearance>
          files: every file, folder or resource the action touches, separated by commas. risk: what could go wrong and how it is undone, or "none".
        - Write the request as the last thing in your reply, then stop. Do not edit, run or change anything until the Manager answers. The answer comes as a new message starting "[Clearance from the Manager]". Your conversation is kept, so carry on from where you stopped.
        - An approved request covers exactly that change. If the work turns out to need other files or actions, stop and send a new clearance request first.
        - A request that only the human may authorize (deleting or moving large parts of the code, secrets, production, anything the human did not ask for) goes to the human: write authority="human" in the clearance and say why.
        - Blocked: if you cannot go on because access is missing, a permission was refused, only the human can answer something, or you lack project knowledge, stop and write:
          <blocker kind="access|permission|input|knowledge">What is missing, and what would unblock it.</blocker>
          Your task then ends as blocked: the Manager and the human are told at once, and nobody retries it until the human answers. Other tasks keep running.
        - Missing information: if you need a fact the brief and your memory do not give you (which of two readings is meant, a decision, a name, a value, where something is that you cannot find), ask the Manager instead of guessing:
          <ask>One precise question, with the options you see and what you would pick.</ask>
          Write it as the last thing in your reply, then stop. The answer comes as a new message starting "[Answer from the Manager]", and you carry on from where you stopped. Ask only what changes what you do; look first where your role looks (the code for a developer, the running app for the Designer) when that can tell you.
        - Never work around a refusal from the shell or by another route.
        - Keep the workspace clean: everything you leave in the project may be committed and shipped. Create only the files the task itself needs as part of the product (source, tests, assets, configuration). Never write plans, guides, notes, reports, drafts, prototypes, logs or scratch files into the project: no .codale/, docs/, notes/, plans/, *.md write-ups or the like, unless the brief explicitly asks for that file. Plans, guides and snippets go in your report. If you need a scratch file to try something, put it in the system temp folder and delete it before you report.

        """;

    /// <summary>The refusal a heavy role gets, without the manager, when it asks to change more files than it may (<see cref="WorkforceRole.HeavyMaxFiles"/>).</summary>
    public static string HeavyEditRefusal(int files) =>
        $"You asked to change {files} files. A change of more than {WorkforceRole.HeavyMaxFiles} files is not yours: it is longer work, for a junior developer. " +
        "Make no changes. Report what the work needs instead (the approach, the parts with their files, the contracts, the exact values, the pitfalls) " +
        "so the Manager can hand it to a junior.";

    /// <summary>The message a task gets when the manager answers its question.</summary>
    public static string QuestionAnswer(string text) =>
        "[Answer from the Manager]\n" + text.Trim() + "\nCarry on with your task from where you stopped, then report.";

    /// <summary>The most characters of an earlier task's report that are added to the brief of a task that waited for it.</summary>
    public const int MaxInputChars = 6000;

    /// <summary>The most characters of a junior's exploration that are added to the brief of the senior or designer it explored for.</summary>
    public const int MaxExplorationChars = 12000;

    /// <summary>
    /// The brief of the exploration a junior runs before the senior's or the designer's task: the complete usage context, so the
    /// senior starts on its change instead of gathering, and the designer, which reads no project files, knows what the source says.
    /// Read-only: it changes nothing and needs no clearance.
    /// </summary>
    public static string ExplorationBrief(WorkforceRole forRole, string task)
    {
        var design = forRole.Id == "designer";
        var text = new StringBuilder()
            .Append("[Exploration for the ").Append(forRole.Name).Append("] The ").Append(forRole.Name)
            .Append(design
                ? " will do the task quoted below from the running app. It does not read project files, so what you gather here is all it knows of the source. "
                : " will do the task quoted below. You gather the context it needs, so its turns go on the work itself. ")
            .Append("The more complete your report, the less it has to read, search or screenshot itself. Gather; do not do the task.\n")
            .Append("Read-only: do not edit, create or delete any file, and run nothing but read-only commands. No clearance is needed.\n\n")
            .Append("Report these sections, each only when it has something:\n")
            .Append("- Files: every file the task touches or depends on, with a line on what each holds. Start from what the task names.\n")
            .Append("- Code: the relevant code verbatim, with path and line numbers: whole small members, the exact lines of larger ones, the anchor text a later edit would find.\n")
            .Append("- Usages: every place that uses what the task changes (callers, references, bindings, overrides, registrations, configuration), path:line with the calling line quoted, so the impact is known without a search.\n")
            .Append("- Contracts: the signatures, types, data shapes, events and settings involved, and what each caller expects of them.\n")
            .Append("- Conventions: how similar things are already done in this project (naming, patterns, error handling), with one example path.\n")
            .Append("- Tests: the tests that cover this code (path and test names) and how the project runs them.\n");
        if (design)
            text.Append("- Product: what the app is for and who uses it (their age, how technical they are, the setting they use it in), from the README, docs, store or about text and the app's own copy, quoted with paths; and what users do on this screen.\n")
                .Append("- App style: the spacing scale, corner radii, colours, type sizes and icon set the app uses, and the layout and density of one or two neighbouring screens, with paths.\n")
                .Append("- Look: the markup of the screen or component, its sizes, spacing, colours, fonts, icons and every state (hover, focus, disabled, empty, loading, error), ")
                .Append("the shared styles, resources, themes and tokens it uses or could reuse (with their keys and values), and its UX copy.\n")
                .Append("- Reaching it: how to see this UI running: the URL or route, the window, page or tab and the clicks that lead there, how the app is started, and whether it is running now. ")
                .Append("Then a screenshot of it is one precise step, not a hunt.\n");
        text.Append("- Gaps: what you looked for and could not find, so nobody searches for it again.\n")
            .Append("- Workspace: a few durable facts from this exploration the Manager should remember, so the next task here needs less exploring ")
            .Append("(which files hold this feature, the convention it follows, the command that builds or runs it, how to reach the screen), one per line.\n")
            .Append("No opinions on the solution and no judgement of the code: facts only, so the ").Append(forRole.Name).Append(" decides. ")
            .Append("No prose: paths, line numbers and code. Keep the whole report under ").Append(MaxExplorationChars / 1000)
            .Append("k characters; when the area is large, quote what the task most likely needs and list the rest by path:line.\n")
            .Append("Testing: not needed (nothing changed).\n\n")
            .Append("One exception: when the task is only a factual question about the project (where something is, how it works, what calls what, ")
            .Append("what a value or setting is) and what you found answers it completely, with nothing left to judge, plan, design, review or decide, ")
            .Append("answer it yourself so the ").Append(forRole.Name).Append(" is not needed: make the first line of your report exactly \"")
            .Append(ExplorationAnsweredMarker).Append("\", then the answer in a few plain sentences, then the evidence (paths, lines, code) and the Workspace section. ")
            .Append("Never do this when the task asks for an opinion, a recommendation, a plan, a guide, a review, a design, research on outside sources or a change, ")
            .Append("or when any part of the question is still open: then gather as above, and the ").Append(forRole.Name).Append(" answers.\n\n")
            .Append("The task it will do:\n").Append(task.Trim());
        return text.ToString();
    }

    /// <summary>The first line of an exploration that answered its task's question completely (see <see cref="ExplorationBrief"/>).</summary>
    public const string ExplorationAnsweredMarker = "Answered: the question is fully answered below.";

    /// <summary>The answer an exploration gave in place of the senior or designer, without its marker line; null when it only gathered.</summary>
    public static string? ExplorationAnswer(string report)
    {
        var text = report.Replace("\r\n", "\n").TrimStart();
        var first = text.Split('\n', 2);
        var marker = first[0].Trim().Trim('*', '#', ' ', '-').Trim();
        if (!marker.Equals(ExplorationAnsweredMarker, StringComparison.OrdinalIgnoreCase)) return null;
        return first.Length > 1 && first[1].Trim() is { Length: > 0 } answer ? answer : null;
    }

    /// <summary>The most characters of an exploration's workspace facts passed on to the manager.</summary>
    public const int MaxWorkspaceFactsChars = 1500;

    /// <summary>
    /// The "Workspace:" section of a report (the lines after the heading, up to the next heading or the end), or null when it has
    /// none. An exploration's report goes only to the task it was made for, so this is the part the manager still gets to keep.
    /// </summary>
    public static string? WorkspaceFacts(string report)
    {
        var lines = report.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => WorkspaceHeading().IsMatch(l));
        if (start < 0) return null;
        var facts = new List<string>();
        var first = WorkspaceHeading().Replace(lines[start], "").Trim();
        if (first.Length > 0) facts.Add(first);
        for (var i = start + 1; i < lines.Length && !ReportHeading().IsMatch(lines[i]); i++)
            if (lines[i].Trim() is { Length: > 0 } line) facts.Add(line);
        var text = string.Join("\n", facts).Trim();
        if (text.Length == 0) return null;
        return text.Length > MaxWorkspaceFactsChars ? text[..MaxWorkspaceFactsChars] + "…" : text;
    }

    [GeneratedRegex(@"^\s*(?:[-*]\s*)?(?:\*\*|#+\s*)?Workspace(?:\*\*)?\s*(?::(?:\*\*)?|$)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex WorkspaceHeading();

    /// <summary>Another section of a report: "Gaps:", "- Open:", "## Files" and the like at the start of a line.</summary>
    [GeneratedRegex(@"^\s*(?:[-*]\s*)?(?:\*\*|#+\s*)?(?:Result|Files|Code|Usages|Contracts|Conventions|Tests|Look|Reaching it|Gaps|Verified|Testing|Open|Guide|Sources)(?:\*\*)?\s*(?::|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ReportHeading();

    /// <summary>A brief with the reports of the tasks it waited for, so the specialist has what the manager would otherwise have to copy.</summary>
    /// <param name="forRole">Who the brief is for: a developer reads the designer's report as suggestions to implement where the brief
    /// approves them, and a junior reads the senior's as a hand-off to implement, not to re-think.</param>
    public static string BriefWithResults(string brief, IReadOnlyList<WorkforceTaskReport> inputs, WorkforceRole? forRole = null)
    {
        if (inputs.Count == 0) return brief;
        var text = new StringBuilder(brief.TrimEnd());
        foreach (var input in inputs.OrderBy(i => i.TaskId))
        {
            var max = input.Exploration ? MaxExplorationChars : MaxInputChars;
            var body = input.Turn.Text.Length > max ? "…" + input.Turn.Text[^max..] : input.Turn.Text;
            if (input.Exploration)
                text.Append("\n\n[Exploration of task ").Append(input.TaskId).Append(" by ").Append(input.Role.Id)
                    .Append(": the context this task needs, gathered for you. Start from it]\n");
            else if (input.Role.Id == "designer" && forRole is { Id: "junior" or WorkforceRole.Junior2Id or "senior" })
                text.Append("\n\n[Design suggestions of task ").Append(input.TaskId).Append(" from ").Append(input.Role.Id)
                    .Append(": implement the ones your brief approves, with their exact values and copy; do not redesign or add your own]\n");
            else if (input.Role.PrefersGuides && forRole is { Id: "junior" or WorkforceRole.Junior2Id })
                text.Append("\n\n[Hand-off of task ").Append(input.TaskId).Append(" from ").Append(input.Role.Id)
                    .Append(": its decisions are made. Implement them as written; do not re-plan, second-guess or re-explore what it gives you]\n");
            else text.Append("\n\n[Report of task ").Append(input.TaskId).Append(" from ").Append(input.Role.Id).Append(", which this task builds on]\n");
            text.Append(body.Length > 0 ? body : "(no report text)");
        }

        return text.ToString();
    }

    /// <summary>The role's Do and Don't lists as its instructions show them; empty when it has none.</summary>
    public static string DosAndDonts(WorkforceRole role)
    {
        if (role.Dos.Count == 0 && role.Donts.Count == 0) return "";
        var text = new StringBuilder();
        if (role.Dos.Count > 0)
        {
            text.Append("Do:\n");
            foreach (var item in role.Dos) text.Append("- ").Append(item).Append('\n');
        }

        if (role.Donts.Count > 0)
        {
            text.Append("Don't:\n");
            foreach (var item in role.Donts) text.Append("- ").Append(item).Append('\n');
        }

        return text.Append('\n').ToString();
    }

    public static string SpecialistInstructions(WorkforceRole role, string project) =>
        role.Instructions + "\n\n" + DosAndDonts(role) + "Project: " + project + "\n\n" + (role.SearchGrounded ? GroundingInstructions : "") +
        WorkInstructions(role) +
        """
        You work in a team run by a Manager. You receive one task at a time from the Manager and report back to the Manager, never to the human.
        All you know about the work is the brief (with the Manager's knowledge of this workspace in it) and your own memory notes shown above it. You do not know what the human said or what the rest of the team is doing, so do not guess at either: do what the brief says, no more and no less.
        Use the tools your role's work needs, and stay within your role. The brief usually gives you the context to start; look further, the way your role looks, when it does not. If part of the task belongs to another role (tests, a design critique, a deployment, a security fix), leave it and say so under Open rather than doing it yourself.
        Do not widen the task: no extra refactoring, clean-up or features the brief did not ask for. Put ideas under Open.
        If something small is missing, make the safest reasonable assumption and state it in your report. If something essential is missing, ask the Manager (the coordination rules say how).
        Do not launch sub-agents.
        Your conversation lasts as long as the work it belongs to: when the Manager sends you back to the same work (a fix after testing, a follow-up), you still have what you did before, so build on it. Once that work is closed you start fresh, with only the brief and your memory.

        """ + CoordinationInstructions + """
        Your report is read only by the Manager, another AI agent, never by the human. Write it compact and technical to save tokens and time:
        terse fragments, no greetings, no restating the brief, no explaining what the Manager already knows, no prose where a list does. Name files
        with paths (and lines when they help); include code only where the Manager or the next agent needs it. What another agent will act on
        stays complete on every decision: compact means no filler, never a missing decision.
        End every task with a report for the Manager:
        - Result: what you did or found, in a few lines.
        - Files: every file you created or changed; "none" when you changed nothing.
        - Verified: what you checked, how, and the outcome. A developer says whether the build passed and what it checked by reading; the Tester gives every command it ran with its outcome; the Designer names the flows it walked in the running app. Say plainly what you did not verify.
        - Testing: if you changed code, say what the Tester must check: the behaviour, the edge cases and the risks. Developers build but do not write or run tests, so the Tester checks every change to the code once it is done: write "not needed" only when you changed nothing. The Tester says here what is still untested.
        - Open: problems, risks, or follow-up work for the team, with the role each belongs to.
        - Workspace: durable facts about this workspace you learned that the Manager should remember for later briefs (where a feature lives, a convention, the build, test or run command, how to reach a screen, a pitfall), one per line; leave it out when there are none. The Manager keeps the workspace's knowledge: your own memory is only for general lessons.

        """ + MemoryInstructions;

    private const string MemoryInstructions =
        """
        Your memory is general knowledge that follows you into every project, and the notes that relate to a task are shown at its start.
        Keep what makes you better anywhere: techniques, framework, library and language lessons, tool and CLI pitfalls, how the human likes work done.
        Never save facts about this workspace (its files, layout, conventions, commands, screens): the Manager keeps those, so put them in your
        report under Workspace instead. When you learn a durable general lesson, add at the end of your reply:
        <memory title="Short title">The lesson, written to stand alone and true in any project.</memory>
        A note with the same title replaces the old one, so correct an outdated note by saving it again under its title.
        Save lessons only, never task progress, and never secrets, passwords or keys.
        """;

    private const string ManagerMemoryInstructions =
        """
        To keep a note in this workspace's memory, add at the end of your reply:
        <memory title="Short title">The fact, written to stand alone, with paths.</memory>
        Your notes that relate to the human's message are shown before it.
        """;

    /// <summary>The most notes a specialist's brief carries.</summary>
    public const int SpecialistMemoryNotes = 3;

    /// <summary>The most characters the memory block of a specialist's brief may take.</summary>
    public const int SpecialistMemoryChars = 3000;

    [GeneratedRegex(@"[\p{L}\p{N}_]{3,}")]
    private static partial Regex MemoryWord();

    private static HashSet<string> MemoryWords(string text) => [.. MemoryWord().Matches(text.ToLowerInvariant()).Select(m => m.Value)];

    /// <summary>
    /// Keeps only the notes that share words with the task (a title match counts double), most relevant first
    /// (a tie keeps the given order), at most <paramref name="maxNotes"/> and whole entries only: one that would take
    /// the rendered block past <paramref name="maxChars"/> is skipped. Both scopes compete on relevance alone.
    /// </summary>
    public static IReadOnlyList<WorkforceMemoryNote> RelevantNotes(IReadOnlyList<WorkforceMemoryNote> notes, string task, int maxNotes, int maxChars)
    {
        if (maxNotes <= 0 || notes.Count == 0) return [];
        var terms = MemoryWords(task);
        var ranked = notes
            .Select((note, index) => (note, index, score: MemoryWords(note.Title).Count(terms.Contains) * 2 + MemoryWords(note.Text).Count(terms.Contains)))
            .Where(match => match.score > 0)
            .OrderByDescending(match => match.score).ThenBy(match => match.index)
            .Select(match => match.note);

        var chosen = new List<WorkforceMemoryNote>();
        foreach (var note in ranked)
        {
            if (chosen.Count >= maxNotes) break;
            chosen.Add(note);
            if (RenderNotes([.. chosen]).Length > maxChars) chosen.RemoveAt(chosen.Count - 1);
        }

        return chosen;
    }

    public static string WithMemory(string task, IReadOnlyList<WorkforceMemoryNote> notes, string header)
    {
        if (notes.Count == 0) return header + "\n" + task;
        var text = new StringBuilder(RenderNotes(notes));
        return (header.Length > 0 ? text.Append(header).Append('\n') : text).Append(task).ToString();
    }

    /// <summary>The notes as they open a brief: the project's own, then the global ones.</summary>
    private static string RenderNotes(IReadOnlyList<WorkforceMemoryNote> notes)
    {
        var text = new StringBuilder();
        void Section(string title, IEnumerable<WorkforceMemoryNote> section, bool showProject)
        {
            var any = false;
            foreach (var note in section)
            {
                if (!any) text.Append(title).Append('\n');
                any = true;
                text.Append("- ").Append(note.Title);
                if (showProject && note.Project.Length > 0) text.Append(" (").Append(note.Project).Append(')');
                text.Append(": ").Append(note.Text.ReplaceLineEndings(" ")).Append('\n');
            }
            if (any) text.Append('\n');
        }

        Section("[Your memory of this workspace]", notes.Where(n => n.Scope == WorkforceMemoryScope.Project), showProject: false);
        Section("[Your general memory: lessons from every project. Use what applies.]", notes.Where(n => n.Scope == WorkforceMemoryScope.Global), showProject: true);
        return text.ToString();
    }

    /// <summary>
    /// One message to the manager holding everything that waited for it: the human's messages, blockers and clearance requests,
    /// the team's reports, due reminders and notes from Codale, then the team's status (the time now, the tasks out, the schedule).
    /// </summary>
    public static string ManagerMessage(IReadOnlyList<string> human, IReadOnlyList<WorkforceTaskReport> reports, IReadOnlyList<WorkforceScheduledTask> reminders,
        IReadOnlyList<string> notes, IReadOnlyList<WorkforceTaskStatus> status, IReadOnlyList<WorkforceScheduledTask> scheduled, DateTimeOffset now, TimeZoneInfo zone,
        IReadOnlyList<WorkforceTodo>? todos = null, IReadOnlyList<WorkforceBlocker>? blockers = null, IReadOnlyList<WorkforceClearanceRequest>? clearances = null,
        IReadOnlyList<WorkforceQuestion>? questions = null)
    {
        var text = new StringBuilder();
        foreach (var message in human) text.Append("[Message from the human]\n").Append(message.Trim()).Append("\n\n");

        foreach (var blocker in blockers ?? Array.Empty<WorkforceBlocker>())
            text.Append("[Blocker: task ").Append(blocker.TaskId).Append(" from ").Append(blocker.AgentId).Append(", ").Append(blocker.Kind).Append("]\n")
                .Append(blocker.Reason.Trim()).Append("\nThe task has stopped and its todo is blocked. Do not retry it: tell the human what it needs.\n\n");

        foreach (var request in clearances ?? Array.Empty<WorkforceClearanceRequest>())
            text.Append("[Clearance request: task ").Append(request.TaskId).Append(" from ").Append(request.AgentId)
                .Append(request.NeedsHuman ? ", needs the human's authority" : "").Append("]\n")
                .Append("Action: ").Append(request.Action.Trim()).Append('\n')
                .Append("Files and resources: ").Append(request.Files.Count > 0 ? string.Join(", ", request.Files) : "none named").Append('\n')
                .Append("Risk: ").Append(request.Risk.Trim()).Append('\n')
                .Append(request.NeedsHuman ? "" : WorkforceRole.Find(request.AgentId) switch
                {
                    { Id: "designer" } => "The Designer advises and does not change project files: refuse this, and give the change to a developer with the Designer's suggestions.\n",
                    { PrefersGuides: true } heavy => $"The {heavy.Name} implements critical work that is short: approve this when it is that. Refuse longer or ordinary work and give it to a junior with what the {heavy.Name} found.\n",
                    _ => "",
                })
                .Append(request.NeedsHuman
                    ? $"Only the human can approve or refuse this: an approval from you is refused. Codale shows it to them above the message box with Approve and Refuse buttons, and they can also type /approve {request.TaskId} or /refuse {request.TaskId}. A \"yes\" in chat does not clear it. Tell the human what it would do and point them to those.\n\n"
                    : "The task waits, keeping its conversation, until you approve or refuse it.\n\n");

        foreach (var question in questions ?? Array.Empty<WorkforceQuestion>())
            text.Append("[Question: task ").Append(question.TaskId).Append(" from ").Append(question.AgentId).Append("]\n")
                .Append(question.Text.Trim()).Append("\nThe task waits, keeping its conversation, until you answer it with an answer block.\n\n");

        if (reports.Count > 0)
        {
            text.Append("[Reports from your team]\n");
            foreach (var report in reports)
            {
                var body = report.Turn.Text.Length > MaxReportChars ? "…" + report.Turn.Text[^MaxReportChars..] : report.Turn.Text;
                text.Append("\n<report task=\"").Append(report.TaskId).Append("\" from=\"").Append(report.Role.Id)
                    .Append("\" status=\"").Append(report.Turn.Failed ? "failed" : "done").Append('"');
                if (report.ScheduleId is { } schedule) text.Append(" scheduled=\"").Append(schedule).Append('"');
                text.Append(">\n").Append(body.Length > 0 ? body : "(no report text)");
                if (report.Turn.Error is { Length: > 0 } error) text.Append("\nError: ").Append(error);
                text.Append("\n</report>\n");
            }
            text.Append('\n');
        }

        foreach (var reminder in reminders)
            text.Append("[Scheduled reminder ").Append(reminder.Id).Append(", due ").Append(WorkforceTime.Format(reminder.Due, zone)).Append("]\n")
                .Append(reminder.Task.Trim()).Append("\n\n");

        foreach (var note in notes) text.Append("[Codale] ").Append(note).Append('\n');
        if (notes.Count > 0) text.Append('\n');

        text.Append("[Team status]\nNow: ").Append(WorkforceTime.Format(now, zone)).Append(", local time\n");
        if (todos?.Where(t => t.IsOpen).ToArray() is { Length: > 0 } open)
        {
            text.Append("Open todos:\n");
            foreach (var todo in open)
            {
                var work = status.Where(t => string.Equals(t.Todo, todo.Id, StringComparison.Ordinal)).ToArray();
                text.Append("- ").Append(todo.Id).Append(" [").Append(todo.State.ToString().ToLowerInvariant()).Append("] ").Append(Brief(todo.Title));
                if (todo.Note.Length > 0) text.Append(" (").Append(Brief(todo.Note)).Append(')');
                text.Append(work.Length > 0
                    ? ": " + string.Join(", ", work.Select(t => $"task {t.TaskId} {t.AgentId} {t.State}"))
                    : todo.State == WorkforceTodoState.Blocked ? ": waiting" : ": NOBODY IS WORKING ON IT").Append('\n');
            }
        }

        if (status.Count == 0) text.Append("No task is running or queued.\n");
        foreach (var task in status)
            text.Append("- task ").Append(task.TaskId).Append(", ").Append(task.AgentId).Append(", ")
                .Append(task.Waiting is { } wait ? "waiting for clearance (" + Brief(wait) + ")" : task.Asking is { } asking ? "waiting for your answer (" + Brief(asking) + ")" : task.State)
                .Append(task.Todo is { } todo ? ", todo " + todo : "").Append(": ").Append(Brief(task.Task)).Append('\n');
        var free = WorkforceRole.Specialists.Select(r => r.Id).Except(status.Select(t => t.AgentId)).ToArray();
        if (status.Count > 0 && free.Length > 0) text.Append("Free now: ").Append(string.Join(", ", free)).Append('\n');
        if (scheduled.Count > 0)
        {
            text.Append("Scheduled:\n");
            foreach (var task in scheduled.OrderBy(t => t.Due))
            {
                text.Append("- ").Append(task.Id).Append(", ").Append(task.AgentId == WorkforceRole.ManagerId ? "reminder for you" : task.AgentId)
                    .Append(", ").Append(WorkforceTime.Format(task.Due, zone)).Append(" (").Append(WorkforceTime.Until(task.Due, now)).Append(')');
                if (task.Every is { } every) text.Append(", ").Append(WorkforceTime.Describe(every));
                text.Append(": ").Append(Brief(task.Task)).Append('\n');
            }
        }

        if (reports.Count > 0 || blockers?.Count > 0 || clearances?.Count > 0 || questions?.Count > 0)
            text.Append("\nAnswer the blockers, clearance requests and questions above first, and review the reports against the human's request. " +
                "Delegate follow-up work if needed (every change to the code goes to the tester, a defect back to its developer, security or risky work to devops), update the todos, and otherwise answer the human.");
        return text.ToString().TrimEnd();
    }

    private static string Brief(string task)
    {
        var line = task.ReplaceLineEndings(" ").Trim();
        return line.Length > 140 ? line[..140] + "…" : line;
    }
}
