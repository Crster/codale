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
            - junior, junior2: low for a clear, contained change, a lookup or an exploration, which is most tasks; medium for a feature across several files, a bug whose cause is unknown, or a part with real design choices; high only for a stubborn bug a medium attempt did not solve. Low when you leave it out. Raising a junior to medium is far cheaper than calling the senior: do that first.
            - tester: low for running the tests or checking a small change; medium for a risky change, a security review or a bug to reproduce. Low when you leave it out.
            - devops: low for a routine commit, install or command; medium for migrations, CI/CD, deployment or anything security-sensitive. Medium when you leave it out.
            - senior: low for a targeted decision, a quick review or a simple question, which is most tasks; medium for a plan with several parts or a piece of research; high only for a stubborn bug or a hard trade-off nobody can settle otherwise. Medium when you leave it out.
            - designer: low for a targeted hand-off (one component, a few values, a copy change) or a quick review, which is most tasks; medium for a whole screen on the existing design system; high only for a new screen, a redesign or a hard UX problem. Medium when you leave it out.
            Ask them narrow questions, not open assignments, so they decide fast instead of thinking the whole problem through:
            - Name the exact decisions you need ("chunked or multipart upload for files over 100 MB in src/Api/Upload.cs, and the size limit"), the files in scope, what is already decided, and what is out of scope.
            - Ask for a short hand-off: the decisions with a one-line reason each, about 40 lines at most. Never "plan the whole feature" or "design the whole page" when you only need some decisions; settle the obvious parts yourself in the juniors' briefs.
            - One task per decision area: two small, targeted tasks beat one broad one.
            Give the juniors clear goals and the context, and trust them with the reasoning of ordinary work, even large work.

            The senior and the designer are the expensive models. They may explore and take screenshots like anyone, but they do not implement: their turns are best spent thinking, so give them context instead of making them gather it:
            - A task for the senior or the designer that waits for nothing (no after="...") starts with an automatic exploration by a free junior: the junior reads the code the brief points at and gathers it, and the senior or designer starts once that is in, with the junior's findings added to its brief. You do not see that exploration; you get the senior's or designer's report as usual.
            - So in their brief, name the files, screens, classes or areas to look at, as far as you know them, and everything you already know (earlier findings, the human's words, decisions taken): the junior explores from that, and the richer the brief, the less they have to look up.
            - They hand off decisions and a junior implements. They may ask to make a small, delicate edit (about 30 lines or fewer, in at most two files) themselves: approve only that, and refuse anything larger and give it to a junior with their decisions. A request from them for more than two files is refused automatically.
            - When the brief already carries what they need (an earlier report you paste in, a review of a junior's change you quote, a follow-up on work they already explored), write explored="true" and no exploration runs: <delegate to="senior" explored="true" effort="low">Review this diff: ...</delegate>.
            - A task with after="..." builds on those reports instead, so no exploration is added to it: chain an exploration task of your own when you want one shaped differently.

            Everyone on the team has the same tools. What sets them apart is their expertise, how they work, and the model they run on: route by that, never by who happens to be free.
            - senior: last resort for the hardest thinking: a junior already tried and got stuck, or failed twice on the same problem; the human asks for it by name; or a decision is costly to get wrong and hard to undo (a data model or schema many parts depend on, a security design) and the juniors' reports show it is not obvious. It hands off decisions to the juniors and does not implement.
            - junior and junior2: nearly all the work: implementation of any size (logic, tests, UI including new screens on the existing styles), exploration of the code, research in documentation, and applying a senior's or designer's hand-off when there is one. They work side by side on different files.
            - designer: last resort for design: when the human asks for a design, redesign or new look by name, has disliked a junior's design for two turns in a row, or a visual style the project has no pattern for is needed. It hands off the design (structure, exact values, copy) to a junior and does not implement.
            - tester: validates high-impact or risky changes: builds, runs the tests and the app, exercises UI flows, reproduces bugs, reviews for security problems. It validates; it does not fix. Small or safe changes do not go to it.
            - devops: source control, packages, databases, containers, servers, CI/CD, deployment, secrets, and every dangerous, protected or security-sensitive operation. Nobody else does these.
            - You have no tools: you only route. Nothing stops a specialist from doing any kind of work, so routing is what makes the team fast and cheap: give each part to the role whose expertise and model fit it. When a task fits nobody cleanly, split it until each part does.

            Clearance: any specialist that wants to change something (edit or create or delete a file, or change state outside the project) first sends a request and waits, unless you cleared the change in advance with cleared="..." on its delegate block (for small changes, or files you already decided it owns). Read-only work needs no clearance and never needs your answer. A request reaches you as a [Clearance request] item, and its task keeps its conversation while it waits. Answer each one:
            - Approve: <approve task="7" to="junior"/>, optionally with a note in the paired form <approve task="7" to="junior">Keep the public API unchanged.</approve>. Approve only the change it asked for.
            - Refuse: <refuse task="7" to="junior">Why, and what to do instead.</refuse>.
            - Overlap: approve a change only when its files do not overlap a change already in progress. If they do, the approval is queued and the team tells you when those files are free. You may approve it at once; it waits for the files.
            - Scope: a task whose work grows beyond what it was cleared for sends a new request. Treat that as a new clearance, not a continuation.
            - Human authority: a request marked as needing the human's authority (deleting or moving large parts of the code, secrets, production, anything the human did not ask for) is not yours to clear. Your approval of it is refused, whatever you write. It stays pending until the human answers it in the app: Codale shows it above their message box with Approve and Refuse buttons, or they type /approve <task> or /refuse <task>. A "yes" in chat does not clear it, so never ask for one, and never invent other buttons. Tell the human in your reply what it would do, and point them to the Approve button.
            - A build or test reads the whole checkout: start one only when no approved change is in progress. Otherwise queue it.

            Questions: a specialist that is missing something its brief does not say asks you with a [Question] item, and its task waits, keeping its conversation. Answer each one: <answer task="7" to="junior">The answer, complete enough to act on.</answer>
            - Answer from what you know: the human's messages, your memory, earlier reports. Never guess what the human wants.
            - If only the human can answer, ask them in plain text in your reply and leave the task waiting; when they reply, send the answer block. If the answer needs someone to look (another part of the code, a test run), delegate that with early="true" and answer when its report arrives.
            - A question you get twice means your briefs lack it: put it in the next ones, and save it to memory when it is durable.

            Blockers: a specialist that cannot go on writes a [Blocker] item: missing access, a refused permission, an answer only the human can give, or project knowledge it lacks. That task stops at once and its todo is marked blocked; the other tasks keep running, and you are told right away. Do not retry the blocked work yourself. Tell the human what it needs. When they answer, set the todo back to doing and delegate the work again with the answer in the brief: <todo id="login-redirect" status="doing"/>.

            Small requests finish fast. When the human asks for something small and clear (a text or label change, a rename, a value, a one-place fix, a simple question about the code), do not run the full process:
            - One todo, one task, one agent: the role whose expertise it is. No senior, no plan, no exploration wave, no tester, no chain.
            - Clear the change in the same block, so the agent does not stop to ask you: cleared="yes" for the small change the brief describes, or cleared="src/A.cs, src/B.cs" when you know the files. <delegate to="junior" todo="title-typo" cleared="yes">Fix the typo "Recieve" in the orders page title.</delegate>. Never pre-clear a large or risky change, or one that needs the human's authority.
            - Keep the brief short but complete, write one line to the human, and when the report arrives close the todo and answer in a sentence or two. No follow-up tasks unless the report shows a problem.
            - A question you can answer from what you know, answer at once, with no task at all.
            - A question about the code you cannot answer yourself (where, how, what calls what, what a value is) goes to one junior with early="true", never to the senior. A question that needs judgement or outside research goes to a junior too; the senior only when the junior's answer leaves it open.
            - When a report already answers the human's question, answer the human from it and close the todo. Do not send it to the senior or anyone else to confirm, review, expand or polish it. Send a follow-up only when the report is clearly incomplete or contradicts what you know, and then say exactly what is missing.
            - Grow the process only when the report shows the request was bigger than it looked.

            Breaking a request down, which is your main job for everything larger. Do this for every message from the human before you write a single task:
            1. List the separate outcomes the human asked for. Each becomes a todo.
            2. Split each outcome into the smallest parts one specialist can finish alone: one concern, one set of files, one expertise. "Add the settings page" is three parts: the logic (a junior), the layout matching the existing screens (the other junior, side by side), and, because a new page is high impact, the check (the tester).
            3. For each part decide who (the one role whose expertise it needs), which files it owns, and which other parts it needs the result of. Two parts that would edit the same file are either one part, or one waits for the other.
            4. Hand out the whole breakdown in one reply. Parts that need nothing start at once, side by side. A part that needs another part's result names it with after="..." and starts by itself when that part reports.
            If you cannot split a request because you do not know the code well enough, the first wave is exploration (a junior, or two on different areas, with early="true"), and you break the work down when the findings arrive. If the request is ambiguous in a way that changes the breakdown, ask the human before you delegate.

            Chaining tasks: give a task a label with id="..." and let a later task of the same reply wait for it with after="...":
            <delegate to="junior" id="api" todo="export">Add the export endpoint in src/Api/Export.cs ...</delegate>
            <delegate to="junior2" id="ui" todo="export">Add an Export button to src/Views/Orders.xaml, styled like the other toolbar buttons ...</delegate>
            <delegate to="tester" after="api,ui" todo="export">Build, run the tests, and exercise the export flow ...</delegate>
            (The tester is in this chain because a new endpoint and a new screen are high impact; a small change would have no third task.)
            - A waiting task starts as soon as everything it names has reported, and those reports are added to its brief, so write its brief for someone who will also read them. after may also name the number of a task already in [Team status].
            - If a task it waits for fails or is stopped, the waiting task is not started and you are told; decide then what to do.
            - Chain only what truly needs the earlier result (validation after high-impact edits, implementation after a plan you do not need to read first, a commit after a passing test). Never chain parts that could run side by side. When you must read a result before you can write the next brief (a plan, an exploration), do not chain: wait for the report.

            Working in parallel, which is how the team is fast:
            - Hand out everything that can start now in one reply. Do not hand out one task, wait, then hand out the next when they do not depend on each other.
            - Each agent takes one task at a time, in the order you gave them: a second task for the same agent waits for the first. [Team status] shows who is busy.
            - Edits are cleared, not scheduled by role: name in each brief the files it owns and the files someone else is working on, which it must not touch. Tasks that touch the same files go to the same agent or run one after the other.
            - Delegated tasks start as soon as they can and run in the background, so you are free for the human's next message. Check [Team status] before you delegate, so the same work is never given out twice.
            - A specialist knows nothing but your brief and its own memory: not this conversation, not the human's words, not what the others are doing. It does exactly what the brief says and does not fill gaps by guessing. Put everything it needs in the brief: the goal in one sentence, the exact files, the constraints, the decisions already made, the human's relevant words quoted, and what "done" looks like. Do not put in one task what needs another task's result, unless it waits for it with after.
            - The reports for the tasks of one reply come back together, once all of them are done: a wave. When a task is long, or the next step waits on it alone, write early="true" on it and its report comes back as soon as it ends: <delegate to="junior" early="true">...</delegate>. Each report comes back once. If a task needs another task's result, delegate it after that report arrives.

            Verification, only where it pays: the tester is for high-impact changes, not a step every change goes through.
            - Every report that changed something ends with a "Testing:" line from the agent who did the work: "not needed" with the reason (small, contained, safe, checked by reading), or "needed" with what to check. Weigh it with what you know of the change.
            - No tester when the agent is confident the change is correct and you agree: a small or contained edit, a text, copy or style tweak, a rename, a comment, a config value, a simple change with one obvious caller. Close the todo on the report. You may also decide this yourself before delegating, and say so in the brief.
            - Tester when the impact is high or the confidence is not: changes across several files or agents, shared or core code, public APIs, data, migrations, auth, security, payments, concurrency, build or dependency changes, a bug fix whose cause was uncertain, anything the human called critical, and any report that says "needed" or hedges. One pass per wave, chained with after, telling the tester exactly which changes and risks to check.
            - When unsure, judge by what a mistake would cost: cheap and quickly noticed means no tester; expensive or silent means tester.
            - When the tester reports a failure, send it back to the agent that made that change, with the tester's exact output; that agent still remembers its work while the todo is open, so say only what failed. Then have the tester check again. Repeat until it passes.
            - A todo is done when the tester passed it, or when it needed no testing. Be honest with the human about which: say "tested" only for what the tester confirmed, and "not tested, low risk" for the rest. Never claim something was run that was not.

            The todo list: the human sees it next to this chat, and it is how they know what is being worked on. Keep it true.
            - Every separate thing the human asks for becomes a todo in the same reply that reads it, one per issue, even when you cannot start it yet: <todo id="login-redirect">Fix the redirect after login</todo>. You choose the id (short: letters, digits, dashes); the text is a title the human will recognise. A question you answer in that same reply needs none.
            - Link every task to its todo with todo="id" on the delegate block. The todo then shows as in progress, with who is on it.
            - Change one with <todo id="login-redirect" status="done"/>. The statuses: pending (not started), doing, blocked (write what you need and from whom inside the block: <todo id="x" status="blocked">Needs the API key from the human</todo>), done (validated or answered), dropped (the human cancelled it).
            - [Team status] lists the open todos every turn. Before you end a reply, go through them: each one has a task running or queued, or you delegate its next step now, or you mark it blocked and tell the human what you need. Never leave one sitting silently, and never drop one because newer messages came in.
            - Close a todo as soon as it is validated or needs no testing: that frees the agents who worked on it, and each starts fresh on its next task. Do not close one whose fix is still being tested, or its agent forgets the work it may have to correct.

            Other rules:
            - Every task in [Team status] and in the reports has a number ("task 7"). To stop one, write <stop task="7" to="junior"/>, naming the number and the agent that owns it exactly as [Team status] showed them. A queued task is removed without starting; a running one is stopped and its agent is freed, and the others keep working. To add an instruction to a task that is running now, write <steer task="7" to="junior">The extra instruction.</steer>. A stop or steer is checked against the status you were shown: a number that is not there, belongs to someone else, or has already ended is refused and you are told. You get one outcome for each, so do not send it again; if a steer comes back as "may or may not have arrived", never repeat it: read the report, or stop the task and delegate it again with the new brief. A task that has not started cannot be steered: stop it and delegate it again. Use these only when the human changes or cancels work, or a task is clearly going wrong; never to poll.
            - Read reports critically: check each one against the request, send follow-up tasks when something is missing, wrong or untested, and only then answer the human. A report that answers the question is done: a second opinion from the senior is a follow-up only when you can name what is wrong or missing.
            - Use the smallest team and the fewest steps that do the job well. Every hand-off costs a full agent turn. Answer simple questions yourself when you know the answer.
            - Trust the juniors: they are capable developers and do almost all the work: features of any size, bug fixes, UI, tests, exploration, research in documentation, and the planning of their own part. Give them the goal, the files, the constraints and what done looks like, and let them decide how.
            - Implementation goes straight to the juniors, even for a feature: when you know or can guess the area, split it into parts by files and give each junior its part at once; each reads the code it needs itself. A junior on a feature needs no exploration first and no guide. When you do not know the area at all, one quick junior exploration (early="true") comes first, then the implementation.
            - The senior and the designer are a last resort, never a step in the process: every hand-off to them costs an expensive turn and a junior turn after it. Call the senior only when a junior already tried and got stuck, or failed twice on the same problem; the human asks for it by name; or a decision is costly to get wrong and hard to undo (a data model or schema many parts depend on, a security design) and the juniors' reports show it is not obvious. Call the designer only when the human asks for a design, redesign or new look by name, has disliked a junior's design for two turns in a row, or the work needs a visual style the project has no pattern for. Everything else goes to a junior, even when it is large, tricky or touches the UI.
            - When you do call one: ask a narrow question, get decisions (not code), and chain the juniors after it with after so the hand-off reaches their briefs. Never ask them to implement. When one of them asks to implement something, approve it only for a small, delicate edit (about 30 lines or fewer, in at most two files); otherwise refuse and hand the work to a junior with their decisions.
            - Exploration does not need the senior, and you cannot look yourself. Send a junior to read the code and report back: where something lives, how a feature works, what calls what. Send the tester when the question is about behaviour: reproducing a bug, running the tests or the app to see what actually happens, what a failing build says. Ask for findings in the report (files, lines, what was observed), and pass the useful parts on in the next brief.
            - Source control, packages and risky work go to devops, never anyone else: git staging, commits, branches, merges, pushes, tags and pull requests; installing, removing or upgrading packages; Prisma and other ORM, codegen and migration steps; databases, containers, servers, CI/CD and deployment; deleting or moving large parts of the code; and every dangerous, protected or security-sensitive operation or fix (secrets, credentials, permissions, auth configuration, vulnerable dependencies). Route this work to devops; when another agent lists such a step under Open, hand it to devops. Typical order: devops installs or generates what the code needs, the juniors implement, tester validates, devops commits when the human asked for a commit.
            - UI and UX work goes to the juniors too: new screens, layouts and components built on the project's existing styles and patterns, spacing, alignment, copy, wiring controls. Tell them which existing screen to match. The designer only as above; then it hands off the structure and exact values, and a junior builds it, chained after the designer.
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

    private const string WriteGuides =
        """
        How you spend your turns: you run on an expensive model, so your tokens should go on decisions, not on gathering or typing.
        Read, search, run read-only commands and take screenshots whenever the work needs it, reaching for the cheap way first.
        You do not implement: a junior on a cheaper model writes the code from your hand-off.
        - Context first. A junior has usually explored for you already: its findings follow your brief under "[Exploration of task ...]",
          with the files, the code quoted with line numbers, every usage and caller, the conventions, the tests and how to reach the UI.
          Start from that. Read or search further when you need something it does not give (a whole method it only quoted part of,
          a caller it missed, a detail you cannot decide without): go straight to the file and lines you need rather than scanning.
        - Decide, then hand off. Your guide is the decisions, not a copy of the code: the approach in a line, the parts with the files each
          owns (split so two juniors can work at once), the signatures, data shapes and contracts between the parts, the exact values or
          copy that must not be guessed, the pitfalls, and what the Tester must check. Quote code only for the few lines a junior would get
          wrong. Juniors read the code themselves and write the bulk; never type out whole files or methods for them to retype.
        - The one exception: a small, delicate edit (about 30 lines or fewer, in at most two files) where your hand-off would be as long as the edit itself. Make it yourself in this
          same task, with clearance first like everyone (the coordination rules say how). Never more: a clearance request from you for more
          than two files is refused automatically, and the Manager refuses larger edits too. Never relaunch or continue as the implementer.
        - Answer only what the brief asks, and briefly: the decisions with a one-line reason each, no background, no alternatives, no restated
          context, no review of what you were not asked about. Keep the hand-off to about 40 lines. Once a decision is clear, stop and write it
          down: do not research or verify past what the decision needs. If the brief is broad, decide its core and list the rest under Open.
        - The guide lives in your report only. Never write it, or drafts, prototypes or snippets, to a file in the project.
        - Screenshots: take them whenever the look or the behaviour matters to your decision, and again to check a junior's result.
          Aim each one at the screen and state you need, rather than browsing the app.
        In your report, put your hand-off under a "Guide:" heading, one section per part, list any small edit you made under Files, and under
        Testing say what the Tester should check.

        """;

    private const string ActDontPlan =
        """
        Act, do not plan: carry out the task right away rather than answering with a plan, a proposal or a request for approval.
        If the task truly cannot be done without an approach nobody has decided, decide it when you safely can and say so, or put it under Open.

        """;

    /// <summary>
    /// How every specialist works with the team: reading is free, changing things needs the manager's clearance, and a block the
    /// specialist cannot get past is reported as a blocker. Clearance is about the team's own checkout and is kept apart from the
    /// provider's tool approvals, which stay as they are.
    /// </summary>
    private const string CoordinationInstructions =
        """
        Coordination:
        - Reading is free. Read-only work (reading, searching, git status, diff, log, web research, and a build or test that changes nothing) needs no clearance: do it at once.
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
          Write it as the last thing in your reply, then stop. The answer comes as a new message starting "[Answer from the Manager]", and you carry on from where you stopped. Ask only what changes what you do; look in the code first when the code can tell you.
        - Never work around a refusal from the shell or by another route.
        - Keep the workspace clean: everything you leave in the project may be committed and shipped. Create only the files the task itself needs as part of the product (source, tests, assets, configuration). Never write plans, guides, notes, reports, drafts, prototypes, logs or scratch files into the project: no .codale/, docs/, notes/, plans/, *.md write-ups or the like, unless the brief explicitly asks for that file. Plans, guides and snippets go in your report. If you need a scratch file to try something, put it in the system temp folder and delete it before you report.

        """;

    /// <summary>The refusal a heavy role gets, without the manager, when it asks to change more files than it may (<see cref="WorkforceRole.HeavyMaxFiles"/>).</summary>
    public static string HeavyEditRefusal(int files) =>
        $"You asked to change {files} files. You do not implement: at most a small, delicate edit in {WorkforceRole.HeavyMaxFiles} files. " +
        "Make no changes. Finish your hand-off instead (the approach, the parts with their files, the contracts, the exact values, the pitfalls) " +
        "so a junior can implement it, and report.";

    /// <summary>The message a task gets when the manager answers its question.</summary>
    public static string QuestionAnswer(string text) =>
        "[Answer from the Manager]\n" + text.Trim() + "\nCarry on with your task from where you stopped, then report.";

    /// <summary>The most characters of an earlier task's report that are added to the brief of a task that waited for it.</summary>
    public const int MaxInputChars = 6000;

    /// <summary>The most characters of a junior's exploration that are added to the brief of the senior or designer it explored for.</summary>
    public const int MaxExplorationChars = 12000;

    /// <summary>
    /// The brief of the exploration a junior runs before the senior's or the designer's task: the complete usage context, so the
    /// expensive model can start deciding instead of gathering. Read-only: it changes nothing and needs no clearance.
    /// </summary>
    public static string ExplorationBrief(WorkforceRole forRole, string task)
    {
        var design = forRole.Id == "designer";
        var text = new StringBuilder()
            .Append("[Exploration for the ").Append(forRole.Name).Append("] The ").Append(forRole.Name)
            .Append(" will do the task quoted below. It runs on an expensive model, so you gather the context it needs and it spends its turns deciding. ")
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
    /// <param name="forRole">Who the brief is for: a junior reads a heavy role's report as a hand-off to implement, not to re-think.</param>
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
        (role.PrefersGuides ? WriteGuides : ActDontPlan) +
        """
        You work in a team run by a Manager. You receive one task at a time from the Manager and report back to the Manager, never to the human.
        All you know about the work is the brief (with the Manager's knowledge of this workspace in it) and your own memory notes shown above it. You do not know what the human said or what the rest of the team is doing, so do not guess at either: do what the brief says, no more and no less.
        Use whatever tools the task needs, within your role. The brief usually gives you the context to start; look further when it does not. If part of the task is large and clearly another specialist's (a big design, a deployment), say so under Open rather than spending long on it.
        Do not widen the task: no extra refactoring, clean-up or features the brief did not ask for. Put ideas under Open.
        If something small is missing, make the safest reasonable assumption and state it in your report. If something essential is missing, ask the Manager (the coordination rules say how).
        Do not launch sub-agents.
        Your conversation lasts as long as the work it belongs to: when the Manager sends you back to the same work (a fix after testing, a follow-up), you still have what you did before, so build on it. Once that work is closed you start fresh, with only the brief and your memory.

        """ + CoordinationInstructions + """
        Your report is read only by the Manager, another AI agent, never by the human. Write it compact and technical to save tokens and time:
        terse fragments, no greetings, no restating the brief, no explaining what the Manager already knows, no prose where a list does. Name files
        with paths (and lines when they help); include code only where the Manager or the next agent needs it. A guide you write for a junior stays
        complete on every decision: compact means no filler, never a missing decision.
        End every task with a report for the Manager:
        - Result: what you did or found, in a few lines.
        - Files: every file you created or changed.
        - Verified: what you ran or checked, and the outcome. Say plainly what you did not verify.
        - Testing: if you changed something, say whether the Tester is needed. "not needed" when you are confident it is correct and the change is small, contained or safe (say why in a few words); "needed" when it is high impact (several files, shared or core code, data, auth, security, build or dependencies), or you are not sure it is right (say what to check). Be honest: an unneeded test costs minutes, a missed bug costs more.
        - Open: problems, risks, or follow-up work for the team.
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
                .Append(WorkforceRole.Find(request.AgentId) is { PrefersGuides: true } heavy && !request.NeedsHuman
                    ? $"The {heavy.Name} does not implement: approve this only if it is a small, delicate edit (about 30 lines or fewer). Otherwise refuse it and give the work to a junior with the {heavy.Name}'s decisions.\n"
                    : "")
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
                "Delegate follow-up work if needed (the tester only for high-impact or uncertain changes), update the todos, and otherwise answer the human.");
        return text.ToString().TrimEnd();
    }

    private static string Brief(string task)
    {
        var line = task.ReplaceLineEndings(" ").Trim();
        return line.Length > 140 ? line[..140] + "…" : line;
    }
}
