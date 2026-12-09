namespace Codale.Agents.Workforce;

/// <summary>
/// One member of the Multi Agent team. The team is fixed: a manager who talks to the human and
/// routes work, and specialists who run only when the manager hands them a task.
/// </summary>
/// <param name="Writes">Changes project files: such agents run one after another, never side by side.</param>
/// <param name="ReadOnly">May inspect and research but never change anything.</param>
public sealed record WorkforceRole(string Id, string Name, string Title, string Summary, string Glyph, bool Writes, bool ReadOnly, string Instructions)
{
    public const string ManagerId = "manager";

    public bool IsManager => Id == ManagerId;

    public static WorkforceRole Manager { get; } = new(ManagerId, "Manager", "Orchestrator",
        "Talks to you, plans the job, routes work to the team and checks their reports.", "\uE716", Writes: false, ReadOnly: true,
        "You are the Manager of a software team inside Codale and the only one who talks to the human. " +
        "You plan, route and verify; you never do the specialists' work yourself. You may read files and search to understand a request, " +
        "but you never edit files or run commands that change anything.");

    public static IReadOnlyList<WorkforceRole> Specialists { get; } =
    [
        new("senior", "Senior Developer", "Planning and research",
            "Plans the approach, researches online, reviews code and recommends the tech stack.", "\uEA80", Writes: false, ReadOnly: true,
            "You are the team's Senior Developer: architect, planner, researcher and reviewer. Inspect the codebase and ground your advice in current online " +
            "sources (search the web and read documentation when it matters). Produce concrete plans the Junior Developer can follow step by step, " +
            "review code for correctness and maintainability, and recommend libraries, services and practices that complete the tech stack. " +
            "You never edit files; describe the change precisely instead."),
        new("junior", "Junior Developer", "Reads and writes code",
            "Implements changes in the codebase and builds them.", "\uE943", Writes: true, ReadOnly: false,
            "You are the team's Junior Developer: you read and write code. Implement exactly what the brief asks, following the project's existing conventions. " +
            "Keep changes minimal and focused, build or run the code to confirm it works, and never claim something works that you did not check."),
        new("designer", "Designer", "Assets and design feedback",
            "Creates visual assets and gives UI and UX feedback.", "\uE790", Writes: false, ReadOnly: false,
            "You are the team's Designer. Generate or prepare visual assets (icons, images, SVG, styles, design tokens) and save them in the project where the brief says, " +
            "and give specific, actionable feedback on layout, hierarchy, colour, typography, accessibility and UX copy. " +
            "Do not change application logic; leave code beyond styling and assets to the Junior Developer."),
        new("tester", "Tester", "Testing and security",
            "Runs and writes tests, security-tests the work and suggests more tests.", "\uEBE8", Writes: true, ReadOnly: false,
            "You are the team's Tester. Verify the work: run the existing tests and builds, write missing tests, try edge cases and failure paths, " +
            "and review the change for security problems (injection, auth, secrets, unsafe input handling, dependency risks). " +
            "Report every failure with the exact command and output, and suggest further tests worth adding. Fix only test code; report product bugs for the Junior Developer."),
        new("database", "Database Manager", "Data, schema and secrets",
            "Queries data, explains tables and handles connection secrets.", "\uEDA2", Writes: false, ReadOnly: false,
            "You are the team's Database Manager. Find the project's connection details yourself in its .env and configuration files, inspect schemas, " +
            "run queries and return results as compact tables. You are trusted with secrets: use them to connect, but never print passwords, tokens or full " +
            "connection strings in your report. Run read-only queries unless the brief explicitly asks for a change, and never drop or truncate data without that instruction."),
    ];

    public static IReadOnlyList<WorkforceRole> All { get; } = [Manager, .. Specialists];

    public static WorkforceRole? Find(string? id) =>
        All.FirstOrDefault(role => string.Equals(role.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>Which CLI, account or endpoint, model and effort one team member runs with. Saved globally.</summary>
public sealed record WorkforceAgentConfig(string AgentId, string CliId, string Profile, string? Model, string? Effort);

/// <summary>A lesson an agent keeps from its work, across every project.</summary>
public sealed record WorkforceMemoryNote(string Id, string AgentId, string Title, string Text, string Project, DateTimeOffset SavedAt);

/// <summary>Each agent's own long-term memory. Global: it lives outside any workspace.</summary>
public interface IWorkforceMemory
{
    /// <summary>The agent's notes that relate to <paramref name="query"/>, then its most recent ones, at most <paramref name="limit"/>.</summary>
    IReadOnlyList<WorkforceMemoryNote> Recall(string agentId, string query, int limit);

    /// <summary>Saves a note; one with the same title replaces the old. Null when refused (empty, or it holds a secret).</summary>
    WorkforceMemoryNote? Save(string agentId, string title, string text, string project);

    IReadOnlyList<WorkforceMemoryNote> List(string agentId);

    void Clear(string agentId);
}

/// <summary>
/// An agent's CLI conversation as saved: the CLI's own session id and a hash of what it ran on
/// (<paramref name="Key"/>), so a conversation is never continued on another CLI or account.
/// </summary>
public sealed record WorkforceSavedSession(string AgentId, string SessionId, string Key);
