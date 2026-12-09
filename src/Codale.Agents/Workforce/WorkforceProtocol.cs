using System.Text;
using System.Text.RegularExpressions;

namespace Codale.Agents.Workforce;

/// <summary>A task the manager handed to a specialist.</summary>
public sealed record WorkforceDelegation(string AgentId, string Task);

/// <summary>A lesson an agent asked to keep, and where: this project's memory or its global one.</summary>
public sealed record WorkforceMemoryDraft(string Title, string Text, WorkforceMemoryScope Scope);

/// <summary>What an agent's reply holds once its protocol blocks are taken out.</summary>
public sealed record WorkforceReply(string Text, IReadOnlyList<WorkforceDelegation> Delegations, IReadOnlyList<WorkforceMemoryDraft> Memories);

/// <summary>
/// The plain-text protocol between the host and the team: the manager delegates with
/// <c>&lt;delegate to="id"&gt;</c> blocks, and any agent keeps a lesson with a
/// <c>&lt;memory title="..." scope="project|global"&gt;</c> block.
/// Text works the same in every CLI, so no agent needs a special tool.
/// </summary>
public static partial class WorkforceProtocol
{
    public const int MaxReportChars = 12000;

    [GeneratedRegex("""<delegate\s+to\s*=\s*["']?([\w-]+)["']?\s*>(.*?)</delegate>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex DelegateBlock();

    [GeneratedRegex("""<memory(\s[^>]*)?>(.*?)</memory>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex MemoryBlock();

    [GeneratedRegex("""([\w-]+)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'>]+))""")]
    private static partial Regex Attribute();

    public static WorkforceReply Parse(string reply)
    {
        var delegations = DelegateBlock().Matches(reply)
            .Select(m => new WorkforceDelegation(m.Groups[1].Value.Trim().ToLowerInvariant(), m.Groups[2].Value.Trim()))
            .Where(d => d.Task.Length > 0).ToArray();
        var memories = MemoryBlock().Matches(reply)
            .Select(m => (Attributes: Attributes(m.Groups[1].Value), Text: m.Groups[2].Value.Trim()))
            .Where(m => m.Text.Length > 0)
            .Select(m => new WorkforceMemoryDraft(
                m.Attributes.GetValueOrDefault("title") is { Length: > 0 } title ? title : FirstWords(m.Text), m.Text,
                ScopeOf(m.Attributes.GetValueOrDefault("scope")))).ToArray();
        return new(Visible(reply), delegations, memories);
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

    /// <summary>A lesson is the project's unless the agent says it holds everywhere.</summary>
    private static WorkforceMemoryScope ScopeOf(string? scope) => scope?.Trim().ToLowerInvariant() switch
    {
        "global" or "all" or "everywhere" or "all-projects" or "user" => WorkforceMemoryScope.Global,
        _ => WorkforceMemoryScope.Project,
    };

    /// <summary>The reply as a person should read it: protocol blocks removed.</summary>
    public static string Visible(string reply) =>
        MemoryBlock().Replace(DelegateBlock().Replace(reply, ""), "").Trim();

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

            Rules:
            - A specialist sees only your brief and their own memory, never this conversation. Put everything they need in the brief: the goal, relevant files, constraints, decisions already made, and what "done" looks like.
            - Blocks in one reply start together. Agents that change files (junior, tester) run one after another in the order you wrote them; the others run side by side. If a task needs another task's result, delegate it in a later reply.
            - After you delegate, stop. Codale runs the agents and sends you their reports as the next message. Read them critically: check the report against the request, send follow-up tasks when something is missing, wrong or untested, and only then answer the human.
            - Use the smallest team that does the job well. Answer simple questions yourself. For real work, a good default is: senior plans when the approach is unclear, junior implements, tester verifies.
            - A reply with no delegate block goes to the human and ends your turn. Use it for the final answer (what was done, what was verified, what is still open) or to ask the human a question when the request is ambiguous or an agent is blocked. Ask in plain text; do not use question tools.
            - Write to the human in plain, short language. Never show them the delegate syntax.

            """);
        text.Append(MemoryInstructions);
        return text.ToString();
    }

    public static string SpecialistInstructions(WorkforceRole role, string project) =>
        role.Instructions + "\n\nProject: " + project + "\n\n" +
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
        return text.Append(header).Append('\n').Append(task).ToString();
    }

    public static string ReportsMessage(IReadOnlyList<(WorkforceRole Role, WorkforceTurn Turn)> reports)
    {
        var text = new StringBuilder("[Reports from your team]\n");
        foreach (var (role, turn) in reports)
        {
            var body = turn.Text.Length > MaxReportChars ? "…" + turn.Text[^MaxReportChars..] : turn.Text;
            text.Append("\n<report from=\"").Append(role.Id).Append("\" status=\"").Append(turn.Failed ? "failed" : "done").Append("\">\n")
                .Append(body.Length > 0 ? body : "(no report text)");
            if (turn.Error is { Length: > 0 } error) text.Append("\nError: ").Append(error);
            text.Append("\n</report>\n");
        }
        return text.Append("\nReview these against the human's request. Delegate follow-up work if needed; otherwise answer the human.").ToString();
    }
}
