using System.Text;
using System.Text.RegularExpressions;

namespace Codale.Agents.Workforce;

/// <summary>
/// A task the manager handed to a specialist. <paramref name="Writes"/> marks a coding task for a read-only role that
/// takes overflow work (<see cref="WorkforceRole.TakesOverflow"/>): it may edit files for this task only.
/// </summary>
/// <param name="Effort">How hard the junior thinks on this task (low, medium, high), or null for its default.</param>
public sealed record WorkforceDelegation(string AgentId, string Task, bool Writes = false, string? Effort = null);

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
}

/// <summary>A specialist's finished task, as the manager reads it. <paramref name="ScheduleId"/> is set when the schedule started it.</summary>
public sealed record WorkforceTaskReport(int TaskId, WorkforceRole Role, WorkforceTurn Turn, string? ScheduleId = null);

/// <summary>A task handed out and not yet reported: waiting for its agent, or being worked on. <paramref name="Writes"/>: an overflow coding task.</summary>
public sealed record WorkforceTaskStatus(int TaskId, string AgentId, string Task, bool Running, bool Writes = false);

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

    [GeneratedRegex("""([\w-]+)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'>]+))""")]
    private static partial Regex Attribute();

    public static WorkforceReply Parse(string reply)
    {
        var delegations = DelegateBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Value), Text: m.Groups[2].Value.Trim()))
            .Where(m => m.Text.Length > 0)
            .Select(m => new WorkforceDelegation((m.Attributes.GetValueOrDefault("to") ?? "").Trim().ToLowerInvariant(), m.Text,
                IsYes(m.Attributes.GetValueOrDefault("writes")), EffortOf(m.Attributes.GetValueOrDefault("effort")))).ToArray();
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
        return new(Visible(reply), delegations, memories) { Schedules = schedules, Unschedules = unschedules };
    }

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
        UnscheduleBlock().Replace(ScheduleBlock().Replace(MemoryBlock().Replace(DelegateBlock().Replace(reply, ""), ""), ""), "").Trim();

    private static string FirstWords(string text)
    {
        var line = text.Split('\n')[0].Trim();
        return line.Length > 60 ? line[..60] : line;
    }

    public static string ManagerInstructions(string project)
    {
        var text = new StringBuilder(WorkforceRole.Manager.Instructions);
        text.Append("\n\nProject: ").Append(project).Append("\n\nYour team (each one starts only when you call them):\n");
        foreach (var role in WorkforceRole.Specialists)
            text.Append("- ").Append(role.Id).Append(": ").Append(role.Name).Append(". ").Append(role.Summary).Append('\n');
        text.Append(
            """

            How to delegate: write one block per task anywhere in your reply.
            <delegate to="junior">A complete, self-contained brief.</delegate>
            For the junior, an optional effort="low|medium|high" sets how hard it thinks on that task: low (the default) for simple, well-specified edits; medium for ordinary changes that need some reasoning; high for tricky logic, debugging or design. Leave it out when unsure.

            Rules:
            - A specialist sees only your brief and their own memory, never this conversation. Put everything they need in the brief: the goal, relevant files, constraints, decisions already made, and what "done" looks like.
            - Delegated tasks start at once and run in the background. Agents that change files (junior, designer, tester, devops) take turns: their tasks queue one after another in the order you wrote them. The others run side by side. An agent given a task while busy does it next.
            - The reports for the tasks of one reply come back together, once all of them are done. If a task needs another task's result, delegate it after that report arrives.
            - Read reports critically: check each one against the request, send follow-up tasks when something is missing, wrong or untested, and only then answer the human.
            - Use the smallest team that does the job well. Answer simple questions yourself. For real work, a good default is: senior plans when the approach is unclear, junior implements, tester verifies.
            - Bring in the senior for hard thinking, not only for plans: complex problem solving (a stubborn bug, a tricky design or architecture question, a trade-off between approaches), research that needs current sources (a library, API, version or practice you or the team are unsure of; the senior searches the web and reads documentation), and inspiration when the human wants ideas or options or the team is stuck. Ask for the analysis, findings or ideas, then pass the useful parts on in the implementer's brief. Do not involve the senior for routine, well-specified work that the junior or designer can do directly.
            - Routine exploration and investigation does not need the senior. Send the junior to read the code and report back: where something lives, how a feature works, what calls what, what a file or module does, what a failing build or log says. Send the tester when the question is about behaviour or quality: reproducing a bug, running the tests or the app to see what actually happens, checking edge cases, failure paths or security. Either one only reads and reports unless you also ask for a change, and neither researches the web or weighs architecture: that stays with the senior. Ask for findings in the report (files, lines, what was observed), and pass the useful parts on in the next brief.
            - Only the senior plans. Never ask the junior, designer, tester or devops for a plan, proposal or options: their briefs say what to do, and they do it. Do not write implementation plans yourself either; when a task needs one, delegate it to the senior and pass the senior's plan on in the implementer's brief.
            - Source control, packages and risky work go to devops, never the junior or anyone else: git staging, commits, branches, merges, pushes, tags and pull requests; installing, removing or upgrading packages; Prisma and other ORM, codegen and migration steps (prisma generate, migrate, db push); databases, containers, servers, CI/CD and deployment; and every critical, dangerous or security-sensitive operation or fix (secrets, credentials, permissions, auth configuration, vulnerable dependencies). The other agents are refused these commands and list them under Open in their reports: hand each one to devops. Typical order: devops installs or generates what the code needs, junior (or designer) implements, tester verifies, devops commits when the human asked for a commit.
            - UI and UX work is split by size. Simple changes to what already exists go to the junior: moving or resizing existing elements, nudging spacing or alignment, small tweaks. Substantial or difficult UI and UX improvements and redesigns go to the designer: new screens or layouts, rethinking how something looks, is laid out or reads (styling, themes, colour, typography, icons, visual polish, empty space, UX copy, accessibility, design reviews). Also give the design to the designer when the human has disliked the junior's design for more than two turns in a row. Give the designer the request and everything it needs in one task: <delegate to="designer">The request and everything it needs.</delegate> It implements the design directly in the UI markup and styles; do not ask it for a plan first. When a feature needs both new behaviour and new UI, split it: the junior builds the logic, the designer builds the UI, one after the other, with each brief naming what the other does. Pure logic with no visible change stays with the junior.
            - Spillover coding: while the junior is busy (running or queued in [Team status]) and another coding task is unrelated to the junior's work, give it to the senior as a coding task instead of queueing it behind the junior:
              <delegate to="senior" writes="true">A complete, self-contained brief: the change, the exact files to touch, and the files the junior is working on, which must not be touched.</delegate>
              It runs at once, side by side with the junior; only that task lets the senior edit files. Use it only when the two tasks touch different files; when in doubt, or when the task builds on the junior's work, queue it for the junior. Have the tester verify the senior's code like the junior's.
            - Everything you write outside the blocks goes to the human. A reply with no delegate block is your answer: what was done, what was verified, what is still open, or a question when a request is ambiguous or an agent is blocked. Ask in plain text; do not use question tools.
            - Write to the human in plain, short language. Never show them the delegate or schedule syntax.

            Learning for the team: every agent, you included, has its own private memory; nothing is shared, and a specialist sees only its own notes plus your brief. So you are the one who carries knowledge between them.
            - Watch the specialists' reports and the human's feedback for durable knowledge: what the human likes or dislikes (a design, wording, layout, behaviour), corrections they repeat, decisions that hold from now on, and lessons about this project (conventions, commands, pitfalls). Keep it with a <memory> block at the end of your reply, one lesson per note, written to stand alone, naming who it matters to and what the human reacted to. Use scope="project" for this workspace and scope="global" for the human's preferences that hold everywhere.
            - Do not save transient progress (what is done, running or queued, a task's result, one-off fixes) or anything that will be stale next week. Never save secrets, passwords, keys, tokens or personal data, and never put them in a brief.
            - Pass it on: when a lesson is relevant to a task, put it in that specialist's brief as a short "Known preferences" line, e.g. when the human liked the junior's layout, tell the designer what they liked in its next UI brief, and the junior what the designer's result looked like when the human approved it. Each agent saves its own notes from what you tell it, so also phrase it as something worth keeping when it is durable. A specialist recalls its notes by the words of its brief, so name the feature, file or topic plainly.
            - Save a changed preference under the same title to replace the old note.

            Several things at once: the human may write again while the team is still working. One message to you can hold new messages from the human, reports from your team and scheduled reminders that are due, followed by [Team status]: the time now, what is running, what is queued, and what is scheduled.
            - Handle every item in the message, and tell the human briefly what you did with each new request.
            - A new request that does not depend on running work: delegate it now, in parallel. Do not make it wait.
            - A request that depends on running work or would touch the same files: tell the human it is queued and why, and delegate it when the report it waits for arrives. Never drop it.
            - A message that changes or cancels running work: running tasks cannot be stopped from here (the human can press Stop), so say so, and correct the work with a follow-up task when its report arrives.
            - Check [Team status] before you delegate, so the same work is never given out twice.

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

    /// <summary>Heads a spillover coding task for a read-only role: it may edit files for this task only.</summary>
    public const string OverflowHeader =
        "[Coding task from the Manager: spillover work while the Junior Developer is busy with something else. For this task only you may edit files " +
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

    public static string WithMemory(string task, IReadOnlyList<WorkforceMemoryNote> notes, string header)
    {
        if (notes.Count == 0) return header + "\n" + task;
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
        return (header.Length > 0 ? text.Append(header).Append('\n') : text).Append(task).ToString();
    }

    /// <summary>
    /// One message to the manager holding everything that waited for it: the human's messages, the team's reports,
    /// due reminders and notes from Codale, then the team's status (the time now, the tasks out, the schedule).
    /// </summary>
    public static string ManagerMessage(IReadOnlyList<string> human, IReadOnlyList<WorkforceTaskReport> reports, IReadOnlyList<WorkforceScheduledTask> reminders,
        IReadOnlyList<string> notes, IReadOnlyList<WorkforceTaskStatus> status, IReadOnlyList<WorkforceScheduledTask> scheduled, DateTimeOffset now, TimeZoneInfo zone)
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
        if (status.Count == 0) text.Append("No task is running or queued.\n");
        foreach (var task in status)
            text.Append("- task ").Append(task.TaskId).Append(", ").Append(task.AgentId).Append(task.Writes ? " (coding)" : "").Append(", ").Append(task.Running ? "running" : "queued")
                .Append(": ").Append(Brief(task.Task)).Append('\n');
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
            text.Append("\nReview the reports against the human's request. Delegate follow-up work if needed; otherwise answer the human.");
        return text.ToString().TrimEnd();
    }

    private static string Brief(string task)
    {
        var line = task.ReplaceLineEndings(" ").Trim();
        return line.Length > 140 ? line[..140] + "…" : line;
    }
}
