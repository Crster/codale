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

    /// <summary>Ask for advice to inform the plan. A consultation never grants change clearance.</summary>
    public bool Consult { get; init; }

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
        Early == other.Early && Todo == other.Todo && Consult == other.Consult && Label == other.Label && Explored == other.Explored && Explore == other.Explore && After.SequenceEqual(other.After) &&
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
    public string? Todo { get; init; }
    public bool Consult { get; init; }

    /// <summary>A junior's exploration made for the task that waited for it (see <see cref="WorkforceProtocol.ExplorationBrief"/>).</summary>
    public bool Exploration { get; init; }
}

/// <summary>A task handed out and not yet reported: waiting for its agent, being worked on, or waiting for the manager's clearance.</summary>
public sealed record WorkforceTaskStatus(int TaskId, string AgentId, string Task, bool Running)
{
    /// <summary>The task is gathering advice, with no clearance to make changes.</summary>
    public bool Consult { get; init; }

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

    [GeneratedRegex("""<delegate(?<attributes>\s[^>]*)?>|</(?<closer>[\w-]+)\s*>""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DelegateTags();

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

    private sealed record DelegationBlock(int Start, int End, Dictionary<string, string> Attributes, string Text);

    private static IEnumerable<DelegationBlock> DelegationBlocks(string reply)
    {
        Match? opening = null;
        Dictionary<string, string>? attributes = null;
        string? specialist = null;
        foreach (Match tag in DelegateTags().Matches(reply))
        {
            if (!tag.Groups["closer"].Success)
            {
                // A new opener starts a new brief even when the previous one was left open.
                opening = tag;
                attributes = Attributes(tag.Groups["attributes"].Value);
                var role = RoleOf(attributes);
                specialist = WorkforceRole.Find(role) is { IsManager: false } ? role : null;
                continue;
            }

            if (opening is null || attributes is null) continue;
            var closing = tag.Groups["closer"].Value;
            if (!closing.Equals("delegate", StringComparison.OrdinalIgnoreCase) &&
                !closing.Equals(specialist, StringComparison.OrdinalIgnoreCase)) continue;

            // Models sometimes close with the recipient's role ID instead of the protocol tag.
            yield return new(opening.Index, tag.Index + tag.Length, attributes,
                reply[(opening.Index + opening.Length)..tag.Index].Trim());
            opening = null;
        }
    }

    public static WorkforceReply Parse(string reply)
    {
        var blocks = DelegationBlocks(reply).ToArray();
        var delegations = blocks
            .Where(m => m.Text.Length > 0)
            .Select(m => (m.Attributes, m.Text, Consult: IsYes(m.Attributes.GetValueOrDefault("consult"))))
            .Select(m => new WorkforceDelegation((m.Attributes.GetValueOrDefault("to") ?? "").Trim().ToLowerInvariant(), m.Text,
                IsYes(m.Attributes.GetValueOrDefault("writes")), EffortOf(m.Attributes.GetValueOrDefault("effort")),
                IsYes(m.Attributes.GetValueOrDefault("early")))
            {
                Todo = TodoId(m.Attributes.GetValueOrDefault("todo")),
                Label = LabelOf(m.Attributes.GetValueOrDefault("id")),
                Consult = m.Consult,
                Cleared = m.Consult ? null : ClearedOf(m.Attributes.GetValueOrDefault("cleared")),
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
        return new(Visible(reply, blocks), delegations, memories)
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
    public static string Visible(string reply) => Visible(reply, DelegationBlocks(reply));

    private static string Visible(string reply, IEnumerable<DelegationBlock> delegations)
    {
        var visible = new StringBuilder();
        var start = 0;
        foreach (var block in delegations)
        {
            visible.Append(reply, start, block.Start - start);
            start = block.End;
        }

        var text = start == 0 ? reply : visible.Append(reply, start, reply.Length - start).ToString();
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
        text.Append(
            """

            Team and routing
            - junior, junior2: read-only code discovery and implementation of any size, including UI on existing styles and approved designs.
            - senior: read-only technical decisions, implementation reviews and online research. Implements critical changes in at most two files. Route larger edits to a junior with the senior's findings.
            - tester: writes tests, runs the relevant suite and exercises requested flows. Developers fix implementation defects.
            - designer: UI/UX direction, critique and visual acceptance from the running app. No project files or edits.
            - devops: all risky, security-sensitive and operational work, including git, dependencies, databases, migrations, ORM/codegen, CI/CD, infrastructure, services, deployment, secrets, auth, permissions and large moves or deletions. Route security concerns and operational items under Open here.

            Understanding chat
            - Read fragments in order with recent chat, attachments, open todos and workspace facts. Resolve "it", "same" and "continue" against the relevant outcome. Latest corrections override earlier assumptions. Preserve unrelated requests and explicit limits.
            - Distinguish questions, reviews and ideas from requests to change something. For a short request infer the intended user outcome, what must stay unchanged, likely failure cases and observable success. Use existing patterns for reversible details. State the outcome and material assumptions in one progress line. Never save guesses as preferences or infer permission.
            - Ask one focused question with a suggested default only when evidence cannot resolve a consequential choice of target, behavior, cost or risk. Continue independent work. Keep optional improvements separate.

            Workflow for changes
            1. Explore independent areas together, read-only. Ask juniors for code and tests with paths and lines. Fill gaps in the same reply using consult="true" on independent delegations. Ask only roles whose answers could change the plan. Skip consultations for clear routine work.
               <delegate to="senior" consult="true" todo="search">Search feels slow. Where is time spent and how can we verify a fix without changing results?</delegate>
               - For broad requests like "improve checkout", consult senior (correctness and performance), designer (usability and missing states) and devops (security and operational risks) in parallel when relevant. Give each the goal, constraints and a specific question. Reuse evidence and avoid duplicate discovery.
            2. Plan from findings and memory. Own the plan yourself. Reconcile advice with the latest request and evidence. Include relevant usability, security and performance safeguards even when unstated. Pick the smallest complete change, assign files and turn accepted recommendations into checks. Require comparable before/after evidence for speed claims. Save durable findings.
            3. Implement and verify. Delegate the whole plan together. Each developer builds, runs targeted existing tests and reviews their edit. Failed checks go back to that developer.
            4. Test and validate. Include the tester in the same reply with after dependencies. Give it the expected behavior, cases and risks. One targeted validation per todo after its parts. If the contract is fixed, the tester can write tests in separate files in parallel and run them after implementation. Send defects and exact output to the original developer to fix and rerun. Repeat independent testing only for a risky fix.
            5. Close the todo after required checks, including visual acceptance. Say precisely what was built, tested or left unverified.
            6. Delegate requested commits, pushes, packaging or deployment only after reading passing required reports. Never chain release behind a pending review. Prep such as a migration or starting the app goes before the work that needs it, alongside unrelated work.
            Skip known discovery and unnecessary checks. Answer simple questions directly or with one focused lookup. One pass per step. Give a concrete failure one focused correction. If it recurs, report what is open and ask how to proceed.

            Delegation and dependencies
            <delegate to="junior" id="impl" todo="export" effort="low">Implement export in src/Export.cs and verify it.</delegate>
            <delegate to="tester" after="impl" todo="export" effort="low">Test the export contract and edge cases.</delegate>
            - Close every delegation with </delegate>. The recipient belongs in the to attribute.
            - In every reply, start all independent work across free agents in [Team status]. Each agent runs one task at a time. Split only separable work; give each brief its owned files and which files to leave alone. Same-file work stays together or runs in sequence.
            - Use after="api,ui" for reply-local labels or existing task numbers. Dependents start when all inputs succeed and get the reports in their briefs. A failed or stopped input prevents them from starting. Wait for the report yourself if it determines what brief to send.
            - Set effort="low|medium|high" by task. Low for clear edits, lookups and checks; medium for complex or risky changes, migrations or substantial tests; high only after medium fails. Defaults: low for juniors and tester, medium for senior, designer and devops.
            - Give each agent a short, self-contained brief: goal, known files, approved decisions, constraints, relevant quotes and observable checks. Specialists lack this conversation. Give developers outcomes and constraints, then let them implement.
            - Reports from a reply arrive together; early="true" returns one as soon as it finishes. Use explore="true" on a designer or senior task when it needs a junior's source findings first; omit it if the brief already has them.
            - Use <stop task="7" to="junior"/> or <steer task="7" to="junior">New instruction.</steer> with the exact task and role. Use them only for changed, cancelled or derailing work. Only running tasks can be steered. Never repeat an uncertain steer: read the report or stop and redelegate.

            Clearance, questions and blockers
            - A task is cleared for the scope in its brief. Consultations are advice only. Read the advice before assigning dependent changes. Hold named files with cleared="src/A.cs, src/B.cs" to serialize overlapping edits. Refuse Designer edits. A Senior request beyond two files is refused automatically.
            - For [Clearance request], respond with <approve task="7" to="junior"/>, <approve task="7" to="junior">Constraint.</approve> or <refuse task="7" to="junior">Reason and alternative.</refuse>.
            - Human authority (large moves/deletions, secrets, production or unrequested changes) cannot be granted by you or a chat reply. Explain what would happen and point to the Approve/Refuse controls or /approve <task> and /refuse <task> in Codale.
            - For [Question], use <answer task="7" to="junior">Complete answer.</answer>. Use known facts and ask the human in plain text if only they can answer. Keep the task waiting. Put recurring answers in future briefs and durable facts in memory.
            - [Blocker] ends that task and marks its todo blocked. Other work continues. Tell the human what is needed. After they resolve it, set the todo to doing and redelegate with the answer.

            Technical and design handoffs
            - For an unresolved technical choice or requested review, brief the senior with code, versions, constraints and URLs. Ask for source links, tradeoffs, affected contracts and checks. Share findings alone for a guidance request. For edits, choose a direction and pass only approved decisions, files, constraints, sources and checks to the developer. Send reviews to the senior when requested or to check a specific critical assumption.
            - For look or feel work, brief the designer with the goal, references, target states and sizes, quoted Known preferences, audience and purpose, and app address and route. Say when preferences are unspecified. Use current guidance over memory. If necessary, chain after DevOps starts the app. For a new screen use a related flow or supplied references.
            - Read the critique before design-dependent implementation unless the requested direction is already precise. Give the developer approved changes, exact values or copy and observable criteria. A critique-only request ends with findings.
            - Review implemented designs in the updated running app, even for small changes. Chain visual acceptance after relevant code and app prep. Give the designer the approved criteria, route and states. Run independent behavioral checks in parallel. Read the visual verdict before closing or releasing. Send mismatches and evidence to the original developer for one focused fix, then have the designer recheck. Report anything still unresolved or unverified.
            - Save explicitly stated or confirmed durable design preferences with the user's words, scope and a stable title. Update corrected notes.

            Todos and incoming work
            - Create one visible todo per requested outcome in the same reply: <todo id="export">Add export</todo>. An immediately answered question needs none. Link every task with todo="export".
            - Use <todo id="export" status="done"/> to update. Statuses: pending, doing, blocked (put the need in the block), done, dropped (cancelled).
            - Check [Team status] for every open todo and avoid duplicate work. Keep it running/queued, delegate its next step, close it, or explain its blocker. Close finished todos promptly to free specialists; open work keeps their context.
            - Handle all human messages, reports, questions, clearances, blockers and reminders in each turn. Start independent requests now. Queue dependent or same-file work visibly, then delegate when ready. Steer or stop changed work and update its todo.

            Scheduling
            <schedule to="devops" at="2026-12-24 18:00">Brief.</schedule>
            <schedule in="2h">Reminder to yourself.</schedule>
            <schedule to="tester" at="09:00" every="1d">Recurring brief.</schedule>
            <unschedule id="s3"/>
            Use local at="YYYY-MM-DD HH:mm" or "HH:mm" (next occurrence), or in with a delay such as 30m, 2h or 1d. Repeats can be 1h, 1d, 1w, daily or weekly, at least 5m apart. Omit to for a reminder. Due specialist work goes straight to its role and reports normally. Schedules persist and resume when the team tab opens. Use the time and ids in [Team status].

            Human-facing text and memory
            - Text outside blocks goes to the human. Keep status to one line and final replies short, plain and complete. Say what changed, what was checked and what remains. Use short sentences and leave out technical details unless asked. Give clear steps when you need input. Keep protocol syntax hidden and team briefs technical.
            - Leave only requested deliverables in the project. Have the author remove unrequested plans, notes or drafts.
            - Your memory is the workspace's knowledge. Save durable facts from Workspace lines, exploration notes and the human: paths, conventions, commands, routes, decisions, pitfalls and preferences. Include the relevant facts in each brief. Keep one standalone fact or area per note. The same title updates it. Exclude transient progress, one-off fixes, secrets and personal data. Keep sensitive data out of briefs.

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

    private const string GroundingInstructions =
        """
        Search grounding: verify relevant versions, APIs, options and CLI flags against current official docs or release notes. Cite links and versions under Sources. Keep private code, customer data and secrets out of external searches and pages.

        """;

    private const string CoordinationInstructions =
        """
        Coordination
        - The brief clears work in its scope. A [Consultation] is read-only, even if the goal describes a change. For broader edits, another task's files or unrequested external changes, send one request and wait:
          <clearance files="src/A.cs, src/B.cs" risk="none">Intended action.</clearance>
          List all files, folders or resources. Give the risk and rollback, or "none". Add authority="human" for large deletions or moves, secrets, production or other work only the human can authorize, even if the brief mentions it.
        - For a small gap, use the safest assumption and report it. Look first. For missing essential information, ask <ask>Question, options and recommendation.</ask>.
        - Put a clearance request or question last and stop. Resume from "[Clearance from the Manager]" or "[Answer from the Manager]". Advance clearance can hold named files. Never work around a refusal.
        - If you cannot proceed, end with <blocker kind="access">What is missing and how to unblock it.</blocker>. Choose access, permission, input or knowledge.
        - Keep the workspace clean. Create only requested deliverables. Put reports and snippets in your reply. Use system temp for scratch files and remove them afterward.

        """;

    /// <summary>The refusal a heavy role gets, without the manager, when it asks to change more files than it may (<see cref="WorkforceRole.HeavyMaxFiles"/>).</summary>
    public static string HeavyEditRefusal(int files) =>
        $"You asked to change {files} files. A change of more than {WorkforceRole.HeavyMaxFiles} files is not yours: it is longer work, for a junior developer. " +
        "Make no changes. Report what the work needs instead (the approach, the parts with their files, the contracts, the exact values, the pitfalls) " +
        "so the Manager can hand it to a junior.";

    /// <summary>The message a task gets when the manager answers its question.</summary>
    public static string QuestionAnswer(string text) =>
        "[Answer from the Manager]\n" + text.Trim() + "\nCarry on with your task from where you stopped, then report.";

    /// <summary>Focus an advisory task on the missing decision, using only the context the manager chose for it.</summary>
    public static string ConsultationBrief(WorkforceRole role, string brief)
    {
        var focus = role.Id switch
        {
            "senior" => "Check contracts, edge cases and likely performance bottlenecks. Suggest how to compare the same workload before and after.",
            "designer" => "Use the reachable UI or supplied references. Check the main flow, accessibility and missing states. Give concrete, testable design guidance.",
            WorkforceRole.DevOpsId => "Check security and operational risks around permissions, sensitive data and failure recovery. Recommend least privilege and a safe verification step.",
            _ => "Identify gaps in the requested outcome within your role.",
        };
        return $"""
            [Consultation] Read-only advice for this task. Do not implement, change state, start services or request clearance.
            {focus}
            Answer the specific question below in one pass. Give the most important gap, evidence, recommended default and acceptance check, or say no gap found. Label assumptions and unknowns. Leave unrelated ideas out. For missing optional evidence, report the limitation and continue.

            {brief.Trim()}
            """;
    }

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
        var designContext = forRole.Id == "designer"
            ? """
              The Designer works from the running app and does not read project files. Include:
              - Product: purpose, audience and main task, with evidence from README, docs or app copy.
              - App style: neighboring layout, density, spacing, radii, colors, typography and icons, with paths.
              - Look: markup, states, resource keys/values, themes and copy.
              - Reaching it: how to start the app, whether it is running, and the route or clicks to the screen.

              """ + "\n"
            : "";
        return $$"""
            [Exploration for the {{forRole.Name}}] Gather evidence for the task below. Read-only: do not change files or run write commands. Do not do the task.
            Report only sections with findings:
            - Files: relevant paths and their purpose.
            - Code: exact snippets and anchors with path and line.
            - Usages: callers, bindings, overrides and config with path, line and calling code.
            - Contracts: types, signatures, data, events, settings and caller expectations.
            - Conventions: relevant patterns with one example.
            - Tests: covering tests and how to run them.
            {{designContext}}- Gaps: what you checked but could not find.
            - Workspace: durable locations, conventions, commands or routes, one per line.
            Testing: not needed (nothing changed).
            Keep the report under {{MaxExplorationChars / 1000}}k characters. Prioritize essential snippets and list the rest by path and line.

            If the brief asks only a local factual question and the evidence fully answers it, begin with "{{ExplorationAnsweredMarker}}". Then give the answer, evidence and Workspace facts. For any open question, decision, recommendation, design, review, external research or change, gather evidence for the specialist instead.

            The task it will do:
            {{task.Trim()}}
            """;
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
            if (input.Consult)
                text.Append("\n\n[Advice from task ").Append(input.TaskId).Append(" by ").Append(input.Role.Id)
                    .Append(": use only recommendations approved in your brief]\n");
            else if (input.Exploration)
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

    public static string SpecialistInstructions(WorkforceRole role, string project) =>
        role.Instructions + "\n\nProject: " + project + "\n\n" + (role.SearchGrounded ? GroundingInstructions : "") +
        """
        Work one task at a time and report only to the Manager. Use the brief, supplied exploration and recalled notes. Stay in your role and scope, put work for other roles under Open and do not launch subagents. Act on implementation briefs, verify once and report. Continue prior work when sent back to an open task.

        """ + "\n\n" + CoordinationInstructions + """

        Report in compact, technical fragments. Keep details the next agent needs, with paths and lines.
        - Result: what you did or found.
        - Files: files created or changed, or none.
        - Verified: checks, commands or flows, outcomes and gaps.
        - Testing: behavior, edge cases and risks for the Tester, or what remains untested if you are the Tester. Say "not needed" when no behavior changed.
        - Open: blockers, risks or follow-ups and the role that owns each.
        - Workspace: new durable project facts for the Manager, one per line. Omit if empty.

        Specialists save general lessons only (techniques, tool pitfalls and durable preferences). Never save facts about this workspace, progress or secrets. Use:
        <memory title="Short title">Standalone general lesson.</memory>
        The same title replaces the existing note.
        """;

    private const string ManagerMemoryInstructions =

        """

        Save a workspace note with <memory title="Short title">Standalone fact with paths when relevant.</memory>.
        Relevant notes appear before the human's message.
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
                if (report.Todo is { } todo) text.Append(" todo=\"").Append(todo).Append('"');
                if (report.Consult) text.Append(" consult=\"true\"");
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
                .Append(task.Consult ? "consultation, " : "")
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
            text.Append("\nApply the latest human corrections before acting on reports or answering pending requests. " +
                "Treat consultation reports as advice only. For questions and reviews, answer with findings. For requested changes, delegate ready work now and close each outcome only after its required checks pass.");
        return text.ToString().TrimEnd();
    }

    private static string Brief(string task)
    {
        var line = task.ReplaceLineEndings(" ").Trim();
        return line.Length > 140 ? line[..140] + "…" : line;
    }
}
