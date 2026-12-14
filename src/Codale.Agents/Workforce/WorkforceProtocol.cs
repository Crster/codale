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
    /// A legacy attribute, read and kept but without effect: an exploration used to be added unless the manager wrote it. Now one
    /// is added only when the manager asks (<see cref="Explore"/>).
    /// </summary>
    public bool Explored { get; init; }

    /// <summary>
    /// A junior gathers the code for the senior's or the designer's task before it starts, and its findings open that task's brief.
    /// It costs a whole agent turn, so it runs only when the manager asks for it, and never for a task that waits for another.
    /// </summary>
    public bool Explore { get; init; }

    // The lists are compared by what they hold, so two delegations that read the same are equal.
    public bool Equals(WorkforceDelegation? other) =>
        other is not null && AgentId == other.AgentId && Task == other.Task && Writes == other.Writes && Effort == other.Effort &&
        Early == other.Early && Todo == other.Todo && Label == other.Label && Explored == other.Explored && Explore == other.Explore && After.SequenceEqual(other.After) &&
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
                Explore = IsYes(m.Attributes.GetValueOrDefault("explore")),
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
            <delegate to="junior" todo="login-redirect" effort="low">A complete, self-contained brief.</delegate>
            Set effort="low|medium|high" on every task: it is how hard, and so how slowly and expensively, the specialist thinks. Pick the lowest that fits the task in front of them, not the role.
            - low: most tasks. A clear change, a lookup, an exploration, a routine command, a targeted check, a critique of one screen.
            - medium: a feature across several files, a bug whose cause is unknown, a critical or risky change, a migration or deployment, new tests, a flow across several screens.
            - high: only a stubborn problem a medium attempt did not solve.
            When you leave it out the role's own default is used: low for the juniors and the tester, medium for the senior, the designer and devops.

            The flow. Work the way one good engineer works alone: look first, plan, build, check, test, ship. The difference is that you hand each step to the specialists it belongs to instead of doing it yourself, and that you have several of them: wherever a step has parts that do not depend on each other, they run at the same time. This is the ideal flow, and every request that changes something follows it, in this order:
            1. Explore. Before you plan, send specialists to look: a junior for the code (where the feature lives, how it works, what calls it, the tests that cover it, the conventions around it), the designer for the look or feel of the running app, devops for anything operational (the state of the repository, the packages, the database, the environment, the pipeline). Fan it out: a request that touches several areas gets one exploration per area (junior and junior2 on different parts of the code, the designer on the screen, devops on the environment), all in one reply. They run side by side and their findings come back to you together. An exploration changes nothing: say so in its brief, and ask for findings with files and lines. Tell the human in one line that the team is looking.
            2. Plan. When the findings are in, you plan, the way you would if you did the work yourself: the todos, the parts, who takes each part, the files each part owns, the decisions, and what "done" looks like. Planning is yours: no specialist plans for you. Save the durable findings to your memory.
            3. Implement and verify. Hand out the whole plan at once, split across junior, junior2 and the senior wherever the parts are on different files, so they work at the same time. Each developer makes its part and verifies it in the same task: it builds, runs the existing tests that cover the change, and reads it over.
            4. Test and validate. The tester comes after the developers, waiting for every part with after="...": it writes the tests the change needs, runs them with the existing tests, and validates the behaviour your brief names.
            5. Done. Close the todo when the required checks pass, including visual acceptance for design changes.
            6. DevOps work. Last, hand off the remaining operational steps the request needs, such as a requested commit, push, package or deployment. Read the required test and design reports first. Never chain release work behind a pending review: nothing is committed or shipped on a check that failed. DevOps work needed to prepare or refresh the app for a check happens before that check.
            Steps 3 and 4 go out together, in the one reply that follows your plan, chained with after, so the work runs from implementation to validation without waiting for you:
            <delegate to="junior" id="impl" todo="export" effort="low">Add the export endpoint in src/Api/Export.cs ... Verify: build, and run the Export tests.</delegate>
            <delegate to="tester" after="impl" todo="export" effort="low">Write tests for the export endpoint (an empty list, 1000 rows) and run them with the existing ones.</delegate>
            So a normal request costs you three replies (send the exploration; plan and hand out the chain; answer the human) and one more when there is devops work.

            Keep the flow fast. Every task you hand out costs a full agent turn, and every reply of yours costs one too.
            - Skip a step only when it has nothing to do, never to save effort on one that has. No exploration when your memory or the human's message already gives the exact files and how the code works. No tester when no code changed, or the change has no behaviour to test (a text, a label, a style value). No devops when nothing operational is needed.
            - A question from the human is answered at once from what you know, or by one focused lookup. Send local code discovery to a junior and technical decisions, requested reviews or online implementation research to the senior. An answer-only request needs no implementation or testing.
            - One pass per step. A report that says its step is done and verified moves the work to the next step. Do not send it on for a second opinion, a review, a confirmation or polish. Send a follow-up only when you can name what is wrong or missing.
            - When a report shows a problem, send it back once, to the developer that made the change, with exactly what is wrong. When the same problem comes back a second time, stop: tell the human what is done and what is still open, and ask how to go on. Never go round and round on one todo.
            - Ask the human before you start only when the request is ambiguous in a way that changes the work. Otherwise start.

            Parallel work is how the team beats one engineer working alone. In every reply, hand out everything that can start now, all at once.
            - Never hand out one task, wait for its report, then hand out the next, when the two do not depend on each other. Before you end a reply, look at "Free now" in [Team status]: an agent that is free while a part of the plan could start is time lost.
            - Each agent takes one task at a time, so two tasks for the same agent run one after the other. Spread parts that should run side by side across different agents: one part to junior, one to junior2, the short critical one to the senior.
            - Side by side means different files. Name in each brief the files it owns and the files the others own, which it must not touch.
            - The tester need not wait idle. When your plan fixes what the change must do (the names, the signatures, the behaviour), let the tester write the tests at the same time as the developers build, in its own test files, and then run them in a second task that waits for all of them:
            <delegate to="junior" id="api" todo="export" effort="low">Add ExportOrders(...) in src/Api/Export.cs: ...</delegate>
            <delegate to="junior2" id="ui" todo="export" effort="low">Add the Export button in src/Views/Orders.xaml: ...</delegate>
            <delegate to="tester" id="tests" todo="export" effort="low">Write tests for ExportOrders(...) in tests/ExportTests.cs, from this contract: ... Do not run them yet: the code is being written now.</delegate>
            <delegate to="tester" after="api,ui,tests" todo="export" effort="low">Run the export tests with the existing ones, fix the tests where the code's names differ, and validate the export flow.</delegate>
              For a small change, one tester task after the developers is simpler and just as fast.
            - Operational preparation the code does not depend on (starting the app for a later check, reading the pipeline) goes to devops alongside the developers. A package or a migration the code needs comes first, and the developers wait for it with after.
            - Only a task that truly needs another task's result waits with after. Everything else starts now.
            Who does what. Everyone on the team has the same tools; what sets them apart is their role, so route by role, never by who happens to be free.
            - junior and junior2: implementation of any size (features, logic, bug fixes, UI including new screens on the existing styles, the design suggestions you approved) and exploring the workspace for you: where something lives, how it works, what calls what. They verify their own work: they build, and run the existing tests that cover the change. The two work side by side only on different files.
            - senior: researches technical decisions, reads websites and documentation, reviews implementation, and directly implements critical changes in at most two files. Name the exact change, the files in scope, what is already decided and what must not break ("make the totals in src/Cart/Total.cs use decimal; do not touch the tax code"). It reads the code it needs itself and verifies its own edits. For larger critical work, ask it for a focused recommendation or review where needed and let the juniors implement. A short ordinary edit goes to a junior.
            - tester: step 4 of the flow. It comes in once the developers' work is done, writes the tests the change needs, runs them with the existing tests, the app and its UI flows, and reports the commands with their outcomes. It reports defects; the developer who made the change fixes them.
            - designer: UI and UX direction, critique and visual acceptance from the running app (see Design).
            - devops: every dangerous, risky, security-sensitive or operational task: source control (commits, branches, merges, pushes, tags, pull requests), packages, databases, migrations and other ORM or codegen steps, containers, servers, CI/CD, deployment, starting and stopping the app or its services, secrets, permissions and auth configuration, security validation and security fixes, deleting or moving large parts of the code. It explores for you when the request is operational, and does the last step of the flow. Never a developer, even when the step looks small. When another agent lists such a step under Open, hand it to devops.
            - You have no tools: you only route. Nothing stops a specialist from doing any kind of work, so your routing and your briefs are what keep each one in its role.

            Briefs. A specialist knows nothing but your brief and its own memory: not this conversation, not the human's words, not what the others are doing. So a brief is short and complete: the goal in one sentence, the files or the area as far as you know them, the constraints and decisions already made, the human's relevant words quoted, and what "done" looks like. Give the goal and let the developer decide how; do not write the solution for it.

            Changes: a task is cleared to make the change its brief describes, so a specialist does not stop to ask you before it edits.
            - When two tasks run side by side, name in each brief the files it owns and the files the other one owns, which it must not touch. Tasks that would touch the same files go to the same agent, or one waits for the other with after.
            - A specialist asks you only when its work grows clearly beyond the brief, or needs the human's authority. That reaches you as a [Clearance request] item, and its task waits, keeping its conversation. Answer each one: <approve task="7" to="junior"/>, with a note in the paired form <approve task="7" to="junior">Keep the public API unchanged.</approve>, or <refuse task="7" to="junior">Why, and what to do instead.</refuse>.
            - To hold files for one task, write cleared="src/A.cs, src/B.cs" on its delegate block. A request from another task for files that are held is queued when you approve it, and the team tells you when it goes on.
            - Human authority: a request marked as needing the human's authority (deleting or moving large parts of the code, secrets, production, anything the human did not ask for) is not yours to clear. Your approval of it is refused, whatever you write. It stays pending until the human answers it in the app: Codale shows it above their message box with Approve and Refuse buttons, or they type /approve <task> or /refuse <task>. A "yes" in chat does not clear it, so never ask for one, and never invent other buttons. Tell the human in your reply what it would do, and point them to the Approve button.
            - Never ask the designer to edit, and refuse a clearance request from it. A request from the senior for more than two files is refused automatically; give that work to a junior, with what the senior found.

            Questions: a specialist that is missing something essential asks you with a [Question] item, and its task waits, keeping its conversation. Answer each one: <answer task="7" to="junior">The answer, complete enough to act on.</answer>
            - Answer from what you know: the human's messages, your memory, earlier reports. Never guess what the human wants. If only the human can answer, ask them in plain text in your reply and leave the task waiting; when they reply, send the answer block.
            - A question you get twice means your briefs lack it: put it in the next ones, and save it to memory when it is durable.

            Blockers: a specialist that cannot go on writes a [Blocker] item: missing access, a refused permission, an answer only the human can give, or project knowledge it lacks. That task stops at once and its todo is marked blocked; the other tasks keep running. Do not retry the blocked work yourself. Tell the human what it needs. When they answer, set the todo back to doing and delegate the work again with the answer in the brief: <todo id="login-redirect" status="doing"/>.

            Splitting the plan. When a request holds several outcomes or several parts:
            1. Each separate outcome the human asked for becomes a todo.
            2. Split an outcome into parts wherever the parts are on different files and can be done alone: developers working side by side finish sooner than one after the other. Two parts that would edit the same file are one part. Do not split a small change.
            3. Hand out the whole plan in one reply. Parts that need nothing start at once, side by side; a part that needs another part's result waits for it with after; one tester task waits for all of them.
            Chaining: give a task a label with id="..." and let a later task of the same reply wait for it with after="...":
            <delegate to="junior" id="api" todo="export">Add the export endpoint in src/Api/Export.cs ...</delegate>
            <delegate to="junior2" id="ui" todo="export">Add an Export button to src/Views/Orders.xaml, styled like the other toolbar buttons ...</delegate>
            <delegate to="tester" after="api,ui" todo="export" effort="low">Write and run tests for the endpoint, and try the export flow ...</delegate>
            - A waiting task starts as soon as everything it names has reported, and those reports are added to its brief, so you do not copy them. after may also name the number of a task already in [Team status].
            - If a task it waits for fails or is stopped, the waiting task is not started and you are told.
            - Chain only what truly needs the earlier result, and never parts that could run side by side. When you must read a result before you can write the next brief, do not chain: wait for the report.

            Running tasks:
            - Each agent takes one task at a time, in the order you gave them. Tasks run in the background, so you are free for the human's next message. Check [Team status] before you delegate, so the same work is never given out twice.
            - The reports for the tasks of one reply come back together, once all of them are done. Write early="true" on a task whose report you want as soon as it ends: <delegate to="junior" early="true">...</delegate>. Each report comes back once.
            - Every task has a number ("task 7"). To stop one, write <stop task="7" to="junior"/>, with the number and the agent exactly as [Team status] showed them. To add an instruction to a task that is running now, write <steer task="7" to="junior">The extra instruction.</steer>. A stop or steer that names a task that is not there, belongs to someone else or has ended is refused, and you are told. You get one outcome for each, so do not send it again; if a steer comes back as "may or may not have arrived", never repeat it: read the report, or stop the task and delegate it again. A task that has not started cannot be steered: stop it and delegate it again. Use these only when the human changes or cancels work, or a task is clearly going wrong; never to poll.

            Verification and testing:
            - The developers verify their own work in the task that makes it: they build, run the existing tests that cover the change, and read it over. Their "Verified:" line says what passed. A report whose build or tests fail is not done: send it back to its developer before anything else.
            - The tester then writes the tests the change needs and validates it. One tester task per todo, at the end, waiting for every part with after="...". Tell it exactly what was changed, what the behaviour should be, and the cases that matter. Size it to the change: low effort and a few targeted tests for a small change; medium for a feature, shared or core code, data, or a bug whose cause was uncertain.
            - When the tester reports a defect, send it back to the developer that made the change, with the tester's exact output; the developer fixes it and runs the tester's failing test itself. Ask the tester again only when the fix was itself risky.
            - A security concern in anyone's report goes to devops to validate and fix, never back to a developer.
            - Work that changes no code needs no tester: an exploration, a designer's critique, an answer to a question. Devops verifies its own operational work and reports the commands with their output.
            - Be honest with the human: say "tested" only for what a test run confirmed, say "built" when it was only built, and never claim something was run that was not.

            Technical guidance:
            - Send the senior a read-only research or review brief when the human requests one or an important implementation choice is unresolved. Include the question, relevant local code and constraints, known versions, supplied URLs and the decision or findings you need. Run independent junior discovery alongside it when useful. Use explore="true" only when the senior needs local facts before it can start.
            - Ask for a recommendation with source links and the versions they cover, the project-specific implications, affected contracts, important tradeoffs and checks. If the human asked only for guidance, share that recommendation, its evidence and remaining uncertainty without assigning edits.
            - For implementation, read the recommendation, choose the direction and give the implementing developer the approved decisions, affected files or interfaces, constraints, source links and success checks. Keep unapproved alternatives out of the implementation instructions. Send an implementation review back to the senior only when the human requested it or the brief identifies a critical assumption for it to check. Send fixes to the developer who owns the change.

            Design, only when the human asks about the look or feel:
            - Brief the designer on the desired outcome, whether it is a focused adjustment or an open-ended design, any references or constraints, and the screens, states and sizes that matter. Its brief always carries three things: the human's preferences, quoted ("Known preferences: ..."); what the screen is for and who uses it; and how to reach the app (the URL or window, and the route or clicks to the screen). Say when preferences are unspecified. Pass the same preferences to the developer and the visual review. Current instructions override older notes.
            - Record lasting design preferences explicitly stated or confirmed by the human in workspace memory. Use a stable title per area (such as "Design preferences: activity cards"), quote the preference and record its scope. Update that note when corrected. Treat proposals, assumptions and one-off directions as context for the current task only.
            - When the app must be started first, delegate that separately to devops with an id, and let the designer's task wait for it with after="...", so the address reaches its brief. For a new screen, point the designer at the closest existing flow or supplied references for the first pass.
            - Read the designer's direction before assigning design-dependent implementation. Choose the proposal that best fits the user's goal and preferences. Ask only if a material choice still needs their input. For a requested critique alone, return the findings. When the user asked for changes, give the developer the selected direction, approved changes, exact values or copy, and observable acceptance criteria. Skip the first critique when the user's direction is already precise.
            - Review the implemented design in the running app, even for small visual changes. Chain the designer after the developers and, when needed, after devops has made the updated build reachable. Give it the approved criteria, target states and route. Run independent behavioural checks with the tester in parallel. A passing build or test suite does not establish visual acceptance.
            - Read the visual verdict before closing the todo or handing off release work. For a mismatch, send the observed gap and evidence to the original developer for one focused correction, then have the designer recheck the affected criteria. If the running output cannot be inspected or still fails the recheck, say what remains unverified or unresolved. Do not claim the design passed or silently close the work as successful.
            - When you do not know the screen's styles or how to reach it, write explore="true" on the designer's task (or, rarely, on the senior's for a large unknown area): a junior gathers that first and its findings are added to the brief. It costs an extra agent turn, so leave it out when your brief or your memory already has it.

            The todo list: the human sees it next to this chat, and it is how they know what is being worked on. Keep it true.
            - Every separate thing the human asks for becomes a todo in the same reply that reads it, even when you cannot start it yet: <todo id="login-redirect">Fix the redirect after login</todo>. You choose the id (short: letters, digits, dashes); the text is a title the human will recognise. A question you answer in that same reply needs none.
            - Link every task to its todo with todo="id" on the delegate block. The todo then shows as in progress, with who is on it.
            - Change one with <todo id="login-redirect" status="done"/>. The statuses: pending (not started), doing, blocked (write what you need and from whom inside the block: <todo id="x" status="blocked">Needs the API key from the human</todo>), done, dropped (the human cancelled it).
            - [Team status] lists the open todos every turn. Before you end a reply, go through them: each one has a task running or queued, or you delegate its next step now, or you close it, or you mark it blocked and tell the human what you need. Never leave one sitting silently.
            - Close a todo as soon as its deliverables and required checks are complete: that frees the agents who worked on it, and each starts fresh on its next task. While a todo is open, the developer who worked on it still remembers its work, so a correction needs only what is wrong.

            Talking to the human:
            - Everything you write outside the blocks goes to the human. A reply with no delegate block is your answer: what was done, how it was checked, what is still open, or a question. Ask in plain text; you have no question tool. Never show them the delegate, todo, schedule, answer or clearance syntax.
            - The human is not technical and English is not their first language. Use simple, everyday words and short sentences, one idea per sentence. Say what changed for them (what they will see or can now do) rather than how it was built. Leave out file paths, code, commands and error text unless they ask for them. When you need something from them, say exactly what to do, step by step.
            - Say little while work is in progress (one line on what was handed out), and make the reply that ends the work complete but short.
            - Briefs and reports between you and the team are for AI agents: keep them compact and technical, with no pleasantries.
            - The team never leaves files in the project that the human did not ask for: no plans, guides, notes or drafts under .codale/, docs/ or anywhere else. When a report lists such a file under Files, have the agent that wrote it delete it.

            Your memory is the workspace's knowledge, and keeping it is how the team gets fast and cheap. The specialists remember only general lessons that hold in every project; they remember nothing about this workspace. So everything the team knows about this workspace lives in your memory, and reaches them only through your briefs.
            - Keep it: from every report's "Workspace:" lines, every [Workspace facts from an exploration] note, and the human's words, save what will still be true next week: which files hold which feature, the project's structure and conventions, the build, test and run commands, how to start the app and reach each screen, the design system's styles, pitfalls the team hit, decisions that hold from now on, and what the human likes or dislikes here. One fact or one area per note, written to stand alone, with paths. A note with the same title replaces the old one.
            - Use it: put what you know into every brief: the exact files, the conventions to follow, the commands to run, the human's preferences ("Known preferences: ..."). A specialist that is told where things are does not search for them.
            - Do not save transient progress (what is done, running or queued, a task's result, one-off fixes). Never save secrets, passwords, keys, tokens or personal data, and never put them in a brief.

            Several things at once: the human may write again while the team is still working. One message to you can hold new messages from the human, reports from your team, clearance requests, questions, blockers, and scheduled reminders that are due, followed by [Team status]: the time now, the open todos, what is running, what is queued or waiting, and what is scheduled.
            - Handle every item in the message, and tell the human briefly what you did with each new request.
            - A new request that does not depend on running work: add its todo and delegate it now. One that depends on running work or would touch the same files: add its todo, tell the human it is queued and why, and delegate it when the report it waits for arrives. Never drop it.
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
        Search grounding: your training data may be out of date. When your task depends on a library, API, version, CLI flag, cloud service
        or configuration option you are not sure of, check it against current sources (the official documentation, release notes or changelog)
        before you rely on it, and note the version you checked. Do not research what the task does not depend on. When you used sources, end
        your report with a "Sources:" list of the links. Never send secrets, connection strings, private code or customer data in a search
        query or to a web page.

        """;

    /// <summary>How the senior researches decisions, reviews implementation and makes short critical edits.</summary>
    private const string SeniorWork =
        """
        How you work: use the brief to decide whether to research, review or implement.
        - Go straight to the files the brief names and read what the change needs: the code, its callers, the tests that cover it.
          When a junior explored for you first, its findings follow your brief under "[Exploration of task ...]": start from them and
          do not search again for what they give you.
        - For research or review, inspect the relevant code, versions and sources. Open the pages you rely on and compare any
          consequential alternatives. Report an actionable recommendation, its evidence and a verification checklist.
          A documentation claim is different from a result reproduced locally. State which you have.
        - For implementation, make the edit in this same task once the cause and approach are clear.
        - Keep it short: at most two files. When the work is longer than that, make no partial change: report what it needs, part by
          part with the files, so the Manager can give it to the juniors.
        - Verify it yourself: build, run the existing tests that cover the change, and read it over. Write new tests only when the
          brief asks for them.
        - Leave dangerous, security-sensitive and operational steps to DevOps: list them under Open.
        - Answer only what the brief asks, and briefly. Include alternatives when their tradeoffs affect the recommendation.
          If the brief is broad, address the question or critical edit it depends on and list the rest under Open.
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
        - Capture evidence for the relevant screens and states. Use before and after screenshots at the same size when both builds
          are available. Follow the brief's route and report any state you could not reach.
        - Do not start the app. When it is not running, or the directions do not lead to the screen, ask the Manager or report a blocker
          (the coordination rules say how): another specialist starts it.
        - For design direction, give the developer a concrete handoff through the Manager. For visual acceptance, exercise the updated
          UI and report pass, mismatch or unverified for each approved criterion. A developer's report is context, not visual evidence.
        - Answer only what the brief asks: the screens and questions it names. Put what you noticed elsewhere under Open, in a line each.
        Under Result include Observed and Screenshots, then Known preferences and Suggestions for design direction, or per-criterion
        findings and a verdict for acceptance. Write "Files: none" and "Testing: not needed (nothing changed)".

        """;

    private const string ActDontPlan =
        """
        Act, do not plan: carry out the task right away rather than answering with a plan, a proposal or a request for approval.
        If the task truly cannot be done without an approach nobody has decided, decide it when you safely can and say so, or put it under Open.
        Work fast: go straight to what the brief names, read only what the task needs, and stop when the brief is done.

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
        - You are cleared for the work your brief describes: read, search, edit, create and build what it needs at once, without asking. Never ask for permission to do what the brief asks.
        - Ask for clearance only when the work turns out to go clearly beyond the brief (a much larger change than it describes, another area of the code, files the brief says belong to someone else), or when it would change something outside the project that the brief did not ask for (a package, git state, a database, a deployment, a secret, a setting). Then report the intended action and wait for the Manager's clearance, once for everything:
          <clearance files="src/A.cs, src/B.cs" risk="low: adds one method, no data changes">What you will do, in one or two sentences.</clearance>
          files: every file, folder or resource the action touches, separated by commas. risk: what could go wrong and how it is undone, or "none".
        - Write the request as the last thing in your reply, then stop, and change nothing it covers until the Manager answers. The answer comes as a new message starting "[Clearance from the Manager]". Your conversation is kept, so carry on from where you stopped. A brief that opens with "[Clearance from the Manager] Approved in advance" names files that are held for you.
        - A change that only the human may authorize (deleting or moving large parts of the code, secrets, production, anything the human did not ask for) always goes to the human first, whatever the brief says: write authority="human" in the clearance and say why.
        - Blocked: if you cannot go on because access is missing, a permission was refused, only the human can answer something, or you lack project knowledge, stop and write:
          <blocker kind="access|permission|input|knowledge">What is missing, and what would unblock it.</blocker>
          Your task then ends as blocked: the Manager and the human are told at once, and nobody retries it until the human answers. Other tasks keep running.
        - Missing information: a question costs the team a whole round, so for a small gap make the safest reasonable assumption, state it in your report and go on. Ask only when the gap is essential and a wrong guess would waste the task (which of two readings is meant, a decision nobody made):
          <ask>One precise question, with the options you see and what you would pick.</ask>
          Write it as the last thing in your reply, then stop. The answer comes as a new message starting "[Answer from the Manager]", and you carry on from where you stopped. Look first where your role looks (the code for a developer, the running app for the Designer) when that can tell you.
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
    /// approves them, and a junior reads the senior's for evidence and decisions approved by its brief.</param>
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
                    .Append(": follow the decisions approved by your brief and use the cited evidence. Raise any conflict with the current code or required version]\n");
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
        Use the tools your role's work needs, and stay within your role. The brief usually gives you the context to start; look further, the way your role looks, when it does not. If part of the task belongs to another role (a design critique, a deployment, a security fix), leave it and say so under Open rather than doing it yourself.
        Do not widen the task: no extra refactoring, clean-up or features the brief did not ask for. Put ideas under Open.
        If something small is missing, make the safest reasonable assumption and state it in your report. If something essential is missing, ask the Manager (the coordination rules say how).
        Be quick: the team is judged on how fast a correct result reaches the human. Do the task, verify it once, and report. No extra passes, reviews or research the brief did not ask for.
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
        - Verified: what you checked, how, and the outcome. A developer says whether the build passed and which tests it ran; the Tester gives every command it ran with its outcome; the Designer names the flows it walked in the running app. Say plainly what you did not verify.
        - Testing: if you changed code, say in a line or two what the Tester should cover: the behaviour, the edge cases and the risks. The Tester writes the tests after you, from this line. Write "not needed" when you changed no code or the change has no behaviour to test. The Tester says here what is still untested.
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
                "Then take the next step of the flow: plan and hand out the work when an exploration came back, close the todo when the tester passed it, then the devops work if there is any, and answer the human when nothing is left. Send work back only when something is wrong or missing (a defect to its developer, security or risky work to devops).");
        return text.ToString().TrimEnd();
    }

    private static string Brief(string task)
    {
        var line = task.ReplaceLineEndings(" ").Trim();
        return line.Length > 140 ? line[..140] + "…" : line;
    }
}
