using System.Text;
using System.Text.RegularExpressions;

namespace Codale.Agents.Workforce;

/// <summary>
/// A task the manager handed to a specialist. <paramref name="Writes"/> marks a coding task for a read-only role that
/// takes overflow work (<see cref="WorkforceRole.TakesOverflow"/>): it may edit files for this task only.
/// </summary>
/// <param name="Effort">How hard a junior thinks on this task (low, medium, high), or null for its default.</param>
/// <param name="Early">Its report comes back as soon as it is done, instead of together with the other tasks of the reply.</param>
public sealed record WorkforceDelegation(string AgentId, string Task, bool Writes = false, string? Effort = null, bool Early = false)
{
    /// <summary>The todo this task works on (the manager's own id for it), or null.</summary>
    public string? Todo { get; init; }
}

/// <summary>The manager asks to stop a task by its number; <paramref name="AgentId"/> is the role it believes owns it (null when it did not say).</summary>
public sealed record WorkforceStop(int TaskId, string? AgentId);

/// <summary>The manager asks to add a message to the task running under this number.</summary>
public sealed record WorkforceSteer(int TaskId, string? AgentId, string Text);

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
}

/// <summary>A specialist's finished task, as the manager reads it. <paramref name="ScheduleId"/> is set when the schedule started it.</summary>
public sealed record WorkforceTaskReport(int TaskId, WorkforceRole Role, WorkforceTurn Turn, string? ScheduleId = null);

/// <summary>A task handed out and not yet reported: waiting for its agent, or being worked on. <paramref name="Writes"/>: an overflow coding task.</summary>
public sealed record WorkforceTaskStatus(int TaskId, string AgentId, string Task, bool Running, bool Writes = false)
{
    /// <summary>The todo the task works on, or null.</summary>
    public string? Todo { get; init; }
}

/// <summary>
/// The plain-text protocol between the host and the team: the manager delegates with
/// <c>&lt;delegate to="id"&gt;</c> blocks, and any agent keeps a lesson with a
/// <c>&lt;memory title="..." scope="project|global"&gt;</c> block.
/// Text works the same in every CLI, so no agent needs a special tool.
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
                IsYes(m.Attributes.GetValueOrDefault("early"))) { Todo = TodoId(m.Attributes.GetValueOrDefault("todo")) }).ToArray();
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
        return new(Visible(reply), delegations, memories) { Schedules = schedules, Unschedules = unschedules, Stops = stops, Steers = steers, Todos = todos };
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
    public static string Visible(string reply) =>
        StopBlock().Replace(TodoBlock().Replace(SteerBlock().Replace(UnscheduleBlock().Replace(ScheduleBlock().Replace(MemoryBlock().Replace(DelegateBlock().Replace(reply, ""), ""), ""), ""), ""), ""), "").Trim();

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
        text.Append("\n\nYour team (each one starts only when you call them):\n");
        foreach (var role in WorkforceRole.Specialists)
            text.Append("- ").Append(role.Id).Append(": ").Append(role.Name).Append(". ").Append(role.Summary).Append('\n');
        text.Append(
            """

            How to delegate: write one block per task anywhere in your reply.
            <delegate to="junior" todo="login-redirect">A complete, self-contained brief.</delegate>
            For junior and junior2, an optional effort="low|medium|high" sets how hard it thinks on that task: low (the default) for simple, well-specified edits; medium for ordinary changes that need some reasoning; high for tricky logic or debugging. Leave it out when unsure.

            Who does what, and who can do what:
            - senior plans, researches and reviews (reads only, searches the web). junior and junior2 implement and explore (edit files, run nothing). designer does real UI and UX design (edits files, looks at the UI, runs nothing). tester validates everything (builds, runs tests and the app; never edits). devops does source control, packages, databases, deployment and every dangerous, protected or security-sensitive operation (edits and runs). You have no tools: you only route.
            - Give each task to the role whose job it is; do not ask a role for something it is refused. A junior or the designer cannot build or run a test, the tester cannot fix a file, and nobody but devops touches git, packages or databases.

            Working in parallel, which is how the team is fast:
            - Break each request down into the smallest tasks that can be done independently, and hand out everything that can start now in one reply. Do not hand out one task, wait, then hand out the next when they do not depend on each other.
            - junior, junior2 and designer only edit files, so they work side by side at the same moment. Give them tasks that touch different files, and name in each brief the files it owns and the files someone else is working on, which it must not touch. When two tasks need the same file, give both to the same agent or run them one after the other.
            - tester, devops and the senior on a coding task run commands, so each has the checkout to itself: it starts when nobody is editing, and editors wait while it runs. The senior on plain planning, research or review only reads, so it runs beside anyone. An agent given a task while busy does it next; a second task for the same kind of work goes to the junior who is free ([Team status] shows who is).
            - Delegated tasks start as soon as they can and run in the background, so you are free for the human's next message. Check [Team status] before you delegate, so the same work is never given out twice.
            - A specialist sees only your brief and its own memory, never this conversation. Put everything it needs in the brief: the goal, relevant files, constraints, decisions already made, and what "done" looks like. Do not put in one task what needs another task's result.
            - The reports for the tasks of one reply come back together, once all of them are done: a wave. When a task is long, or the next step waits on it alone, write early="true" on it and its report comes back as soon as it ends: <delegate to="junior" early="true">...</delegate>. Each report comes back once. If a task needs another task's result, delegate it after that report arrives.

            Validation, the loop that finishes work:
            - Nothing a junior or the designer reports has been built or run. After a wave of edits is reported, send the tester one task that covers the whole wave: build, run the tests, and check each change against what was asked (say what to look at). One tester task for several changes is faster than one each.
            - When the tester reports a failure, send it back to the agent that made that change, with the tester's exact output; that agent still remembers its work while the todo is open, so say only what failed. Then have the tester check again. Repeat until it passes.
            - A todo is done when the tester passed it, or when it needs no validation (an answer, an exploration, a plan, a devops step whose report shows the result). Never tell the human something works that the tester did not confirm; say when it was not validated.

            The todo list: the human sees it next to this chat, and it is how they know what is being worked on. Keep it true.
            - Every separate thing the human asks for becomes a todo in the same reply that reads it, one per issue, even when you cannot start it yet: <todo id="login-redirect">Fix the redirect after login</todo>. You choose the id (short: letters, digits, dashes); the text is a title the human will recognise. A question you answer in that same reply needs none.
            - Link every task to its todo with todo="id" on the delegate block. The todo then shows as in progress, with who is on it.
            - Change one with <todo id="login-redirect" status="done"/>. The statuses: pending (not started), doing, blocked (write what you need and from whom inside the block: <todo id="x" status="blocked">Needs the API key from the human</todo>), done (validated or answered), dropped (the human cancelled it).
            - [Team status] lists the open todos every turn. Before you end a reply, go through them: each one has a task running or queued, or you delegate its next step now, or you mark it blocked and tell the human what you need. Never leave one sitting silently, and never drop one because newer messages came in.
            - Close a todo as soon as it is validated: that frees the agents who worked on it, and each starts fresh on its next task. Do not close one whose fix is still being tested, or its agent forgets the work it may have to correct.

            Other rules:
            - Every task in [Team status] and in the reports has a number ("task 7"). To stop one, write <stop task="7" to="junior"/>, naming the number and the agent that owns it exactly as [Team status] showed them. A queued task is removed without starting; a running one is stopped and its agent is freed, and the others keep working. To add an instruction to a task that is running now, write <steer task="7" to="junior">The extra instruction.</steer>. A stop or steer is checked against the status you were shown: a number that is not there, belongs to someone else, or has already ended is refused and you are told. You get one outcome for each, so do not send it again; if a steer comes back as "may or may not have arrived", never repeat it: read the report, or stop the task and delegate it again with the new brief. A task that has not started cannot be steered: stop it and delegate it again. Use these only when the human changes or cancels work, or a task is clearly going wrong; never to poll.
            - Read reports critically: check each one against the request, send follow-up tasks when something is missing, wrong or untested, and only then answer the human.
            - Use the smallest team that does the job well. Answer simple questions yourself when you know the answer. For real work, a good default is: senior plans when the approach is unclear, the juniors implement in parallel, the tester validates, devops commits when the human asked for a commit.
            - Bring in the senior for hard thinking: an unclear approach, complex problem solving (a stubborn bug, a tricky design or architecture question, a trade-off), research that needs current sources (a library, API, version or practice the team is unsure of), and inspiration when the human wants ideas or the team is stuck. Ask it for a plan already split into independent parts with their files, so you can hand the parts to both juniors at once. Do not involve the senior for routine, well-specified work.
            - Only the senior plans. Never ask a junior, the designer, the tester or devops for a plan, proposal or options: their briefs say what to do, and they do it. Do not write implementation plans yourself either.
            - Exploration does not need the senior, and you cannot look yourself. Send a junior to read the code and report back: where something lives, how a feature works, what calls what. Send the tester when the question is about behaviour: reproducing a bug, running the tests or the app to see what actually happens, what a failing build says. Ask for findings in the report (files, lines, what was observed), and pass the useful parts on in the next brief.
            - Source control, packages and risky work go to devops, never anyone else: git staging, commits, branches, merges, pushes, tags and pull requests; installing, removing or upgrading packages; Prisma and other ORM, codegen and migration steps; databases, containers, servers, CI/CD and deployment; deleting or moving large parts of the code; and every dangerous, protected or security-sensitive operation or fix (secrets, credentials, permissions, auth configuration, vulnerable dependencies). The other agents are refused these commands and list them under Open in their reports: hand each one to devops. Typical order: devops installs or generates what the code needs, the juniors (or designer) implement, tester validates, devops commits when the human asked for a commit.
            - UI and UX work is split by kind. Simple UI work on what already exists goes to a junior: moving or resizing elements, nudging spacing or alignment, wiring a control, small tweaks. Design goes to the designer: new screens or layouts, rethinking how something looks, is laid out or reads (styling, themes, colour, typography, icons, visual polish, UX copy, accessibility), design reviews and improvement suggestions. Also give the design to the designer when the human has disliked a junior's design for more than two turns in a row. The designer implements directly; do not ask it for a plan first. When a feature needs both new behaviour and new UI, split it: a junior builds the logic while the designer builds the UI, at the same time, each brief naming the files the other owns.
            - Coding by the senior: when a coding task is too hard for a junior at high effort, give it to the senior as a coding task:
              <delegate to="senior" writes="true">A complete, self-contained brief: the change and the exact files to touch.</delegate>
              Only that task lets the senior edit files and run builds, and it has the checkout to itself while it runs. Have the tester validate the senior's code like anyone's.
            - Everything you write outside the blocks goes to the human. A reply with no delegate block is your answer: what was done, what was validated, what is still open, or a question when a request is ambiguous or an agent is blocked. Ask in plain text; you have no question tool.
            - Write to the human in plain, short language. Never show them the delegate, todo or schedule syntax.

            Learning for the team: every role has its own private memory (the two juniors share one); a specialist sees only its own notes plus your brief. So you are the one who carries knowledge between them, and your own memory is your knowledge of the workspace.
            - Watch the specialists' reports and the human's feedback for durable knowledge: what the human likes or dislikes (a design, wording, layout, behaviour), corrections they repeat, decisions that hold from now on, and lessons about this project (where things live, conventions, the build and test commands, pitfalls). Keep it with a <memory> block at the end of your reply, one lesson per note, written to stand alone, naming who it matters to and what the human reacted to. Use scope="project" for this workspace and scope="global" for the human's preferences that hold everywhere.
            - Do not save transient progress (what is done, running or queued, a task's result, one-off fixes) or anything that will be stale next week. Never save secrets, passwords, keys, tokens or personal data, and never put them in a brief.
            - Pass it on: when a lesson is relevant to a task, put it in that specialist's brief as a short "Known preferences" line. Each agent saves its own notes from what you tell it, so also phrase it as something worth keeping when it is durable. A specialist recalls its notes by the words of its brief, so name the feature, file or topic plainly.
            - Save a changed preference under the same title to replace the old note.

            Several things at once: the human may write again while the team is still working. One message to you can hold new messages from the human, reports from your team and scheduled reminders that are due, followed by [Team status]: the time now, the open todos, what is running, what is queued, and what is scheduled.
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
        text.Append(MemoryInstructions);
        return text.ToString();
    }

    /// <summary>Heads a coding task for a read-only role: it may edit files for this task only.</summary>
    public const string OverflowHeader =
        "[Coding task from the Manager: work that needs your depth. For this task only you may edit files " +
        "and run builds and tests. Touch only the files this task needs, and never commit, push or switch branches.]";

    /// <summary>For roles that ground their work in current sources (<see cref="WorkforceRole.SearchGrounded"/>).</summary>
    private const string GroundingInstructions =
        """
        Search grounding: your training data may be out of date. Before you recommend or rely on a library, API, version, CLI flag, cloud service,
        configuration option or practice, check it against current sources with web search and by reading the official documentation, release notes
        or changelog. Prefer official and primary sources, note the version you checked, and say when sources disagree or you could not confirm
        something. End your report with a "Sources:" list of the links you relied on. Never send secrets, connection strings, private code or
        customer data in a search query or to a web page.

        """;

    /// <summary>Planning is the senior's alone: every other specialist acts on its brief.</summary>
    public const string PlannerId = "senior";

    private const string ActDontPlan =
        """
        Act, do not plan: carry out the task right away. Never answer with a plan, a proposal or a request for approval instead of doing the work;
        planning belongs to the Senior Developer alone. If the task truly cannot be done without an approach nobody has decided, say so under Open.

        """;

    public static string SpecialistInstructions(WorkforceRole role, string project) =>
        role.Instructions + "\n\nProject: " + project + "\n\n" + (role.SearchGrounded ? GroundingInstructions : "") +
        (role.Id == PlannerId ? "" : ActDontPlan) +
        """
        You work in a team run by a Manager. You receive one task at a time from the Manager and report back to the Manager, never to the human.
        Stay inside your role; if the task needs another specialist, say so in your report instead of doing their job.
        You cannot ask questions mid-task. If something essential is missing, make the safest reasonable assumption and state it, or stop and report what you need.
        Do not launch sub-agents.
        Your conversation lasts as long as the work it belongs to: when the Manager sends you back to the same work (a fix after testing, a follow-up), you still have what you did before, so build on it. Once that work is closed you start fresh, with only the brief and your memory.

        End every task with a report for the Manager:
        - Result: what you did or found, in a few lines.
        - Files: every file you created or changed.
        - Verified: what you ran or checked, and the outcome. Say plainly what you did not verify.
        - Open: problems, risks, or follow-up work for the team.

        """ + MemoryInstructions;

    private const string MemoryInstructions =
        """
        Your memory: you keep two sets of notes, and the ones that relate to a task are shown at its start.
        - Project knowledge (scope="project", the default): facts about this workspace, such as its conventions, layout, build and test commands, pitfalls and the decisions taken here.
        - Global knowledge (scope="global"): what holds in every project, such as the human's preferences, general techniques, and tool or CLI pitfalls.
        When you learn something durable that will make you better next time, add at the end of your reply:
        <memory title="Short title" scope="project">The lesson, written to stand alone.</memory>
        A note with the same title and scope replaces the old one, so correct an outdated note by saving it again under its title.
        Save lessons only, never task progress, and never secrets, passwords or keys.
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

        Section("[Your memory of this project]", notes.Where(n => n.Scope == WorkforceMemoryScope.Project), showProject: false);
        Section("[Your global memory: lessons from every project. Use what applies.]", notes.Where(n => n.Scope == WorkforceMemoryScope.Global), showProject: true);
        return text.ToString();
    }

    /// <summary>
    /// One message to the manager holding everything that waited for it: the human's messages, the team's reports,
    /// due reminders and notes from Codale, then the team's status (the time now, the tasks out, the schedule).
    /// </summary>
    public static string ManagerMessage(IReadOnlyList<string> human, IReadOnlyList<WorkforceTaskReport> reports, IReadOnlyList<WorkforceScheduledTask> reminders,
        IReadOnlyList<string> notes, IReadOnlyList<WorkforceTaskStatus> status, IReadOnlyList<WorkforceScheduledTask> scheduled, DateTimeOffset now, TimeZoneInfo zone,
        IReadOnlyList<WorkforceTodo>? todos = null)
    {
        var text = new StringBuilder();
        foreach (var message in human) text.Append("[Message from the human]\n").Append(message.Trim()).Append("\n\n");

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
                    ? ": " + string.Join(", ", work.Select(t => $"task {t.TaskId} {t.AgentId} {(t.Running ? "running" : "queued")}"))
                    : todo.State == WorkforceTodoState.Blocked ? ": waiting" : ": NOBODY IS WORKING ON IT").Append('\n');
            }
        }

        if (status.Count == 0) text.Append("No task is running or queued.\n");
        foreach (var task in status)
            text.Append("- task ").Append(task.TaskId).Append(", ").Append(task.AgentId).Append(task.Writes ? " (coding)" : "").Append(", ").Append(task.Running ? "running" : "queued")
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

        if (reports.Count > 0)
            text.Append("\nReview the reports against the human's request. Delegate follow-up work if needed (validation by the tester for anything edited), update the todos, and otherwise answer the human.");
        return text.ToString().TrimEnd();
    }

    private static string Brief(string task)
    {
        var line = task.ReplaceLineEndings(" ").Trim();
        return line.Length > 140 ? line[..140] + "…" : line;
    }
}
