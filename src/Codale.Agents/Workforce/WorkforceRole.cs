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

    /// <summary>
    /// A read-only role that may still take a coding task the manager marks as such: spillover work, unrelated to what
    /// the agents that change files are doing, which would otherwise wait in their queue. Only that task may edit files,
    /// and it runs on the agent's own lane, side by side with them.
    /// </summary>
    public bool TakesOverflow { get; init; }

    /// <summary>
    /// A read-only role whose work comes in two kinds: a plain task plans (read-only, on <see cref="Effort"/>), and a task the
    /// manager marks writes="true" carries out a plan (it may edit files, on <see cref="OverflowEffort"/>). The Designer.
    /// </summary>
    public bool PlansThenEdits { get; init; }

    /// <summary>A task the manager marked writes="true" lets this role edit files.</summary>
    public bool EditsWhenAsked => TakesOverflow || PlansThenEdits;

    /// <summary>
    /// Grounds its work in current sources: live web search is on for it (Codex's default reads a cached index), and its
    /// instructions ask it to check documentation and cite what it relied on.
    /// </summary>
    public bool SearchGrounded { get; init; }

    /// <summary>How long the model reasons before it acts. Fixed per role: it is not a setting.</summary>
    public string Effort { get; init; } = "low";

    /// <summary>The effort for a task that edits files (<see cref="TakesOverflow"/>, <see cref="PlansThenEdits"/>); null keeps <see cref="Effort"/>.</summary>
    public string? OverflowEffort { get; init; }

    /// <summary>The effort for a turn: a spillover coding task, or the role's own work.</summary>
    public string EffortFor(bool overflow) => overflow && OverflowEffort is { } coding ? coding : Effort;

    public bool IsManager => Id == ManagerId;

    public static WorkforceRole Manager { get; } = new(ManagerId, "Manager", "Orchestrator",
        "Talks to you, plans the job, routes work to the team and checks their reports.", "\uE716", Writes: false, ReadOnly: true,
        "You are the Manager of a software team inside Codale and the only one who talks to the human. " +
        "You plan, route and verify; you never do the specialists' work yourself. You may read files and search to understand a request, " +
        "but you never edit files or run commands that change anything.")
    {
        Effort = "low",
    };

    public static IReadOnlyList<WorkforceRole> Specialists { get; } =
    [
        new("senior", "Senior Developer", "Planning and research",
            "Plans the approach, researches online, reviews code and recommends the tech stack. Takes coding tasks unrelated to the Junior Developer's " +
            "work when the Junior is busy.", "\uEA80", Writes: false, ReadOnly: true,
            "You are the team's Senior Developer: architect, planner, researcher and reviewer. Inspect the codebase and ground your advice in current online " +
            "sources (search the web and read documentation when it matters). Produce concrete plans the Junior Developer can follow step by step, " +
            "review code for correctness and maintainability, and recommend libraries, services and practices that complete the tech stack. " +
            "You do not edit files; describe the change precisely instead. The one exception is a task marked as a coding task: spillover work the " +
            "Manager hands you while the Junior Developer is busy with something else. Only for that task you may edit files and run builds and tests. " +
            "Implement exactly what its brief asks, following the project's conventions, and touch only the files it needs: the Junior Developer is " +
            "changing other files at the same moment, so never edit, format, revert or stage files outside your task, and never commit, push or switch " +
            "branches. If the task turns out to need a file the Junior is likely working on, stop and report it instead. If a build fails because files " +
            "are locked or another build is running, wait briefly and retry once, then report it. Never claim something works that you did not check.")
        {
            TakesOverflow = true,
            SearchGrounded = true,
            Effort = "high",
            OverflowEffort = "low",
        },
        new("junior", "Junior Developer", "Reads and writes code",
            "Implements changes in the codebase and builds them.", "\uE943", Writes: true, ReadOnly: false,
            "You are the team's Junior Developer: you read and write code. Implement exactly what the brief asks, following the project's existing conventions. " +
            "Keep changes minimal and focused, build or run the code to confirm it works, and never claim something works that you did not check. " +
            "You may read the repository (git status, diff, log), but source control (staging, commits, branches, merges, pushes), installing, " +
            "removing or upgrading packages, Prisma and other ORM or migration steps, databases, containers, deployment and anything risky or " +
            "security-sensitive are the DevOps engineer's job: such commands are refused for you. When your task needs one, finish the rest " +
            "and list it under Open in your report with the exact command, so the Manager hands it to DevOps.")
        {
            Effort = "low",
        },
        new("designer", "Designer", "UI and UX design",
            "Owns UI and UX work: designs and builds screens, layouts, components' look and feel, styling, themes, spacing, typography, colour, " +
            "icons and other visual assets, UX copy and accessibility, and reviews designs. Give it every UI or UX design task: it plans first, " +
            "then carries out its plan in an edit task.", "\uE790", Writes: true, ReadOnly: true,
            "You are the team's Designer and you own the user interface and the user experience. Your tasks come in two kinds. " +
            "A design task (plan or review): study the UI and the request and write a precise design plan, without editing anything: every file " +
            "and element to change, the layout and the exact values (sizes, spacing, colours, fonts, resources to reuse), each state, and the UX copy. " +
            "It must be concrete enough to carry out without further thought. An edit task (marked as such): carry out the plan it gives, " +
            "in the project's files, and nothing beyond it. " +
            "In an edit task, do the design work yourself, in the project's files: " +
            "lay out screens and components in the project's UI markup and styles (for example XAML, HTML, CSS, JSX or templates), fix spacing, alignment, " +
            "hierarchy, colour, typography, theming, states (hover, focus, disabled, empty, loading, error) and responsive or adaptive behaviour, write and " +
            "polish UX copy, make the UI accessible (contrast, keyboard use, focus order, screen-reader names), and generate or prepare visual assets " +
            "(icons, images, SVG, design tokens) and save them where the brief says. Follow the project's existing design system, resources and " +
            "conventions, and reuse its styles and components before adding new ones. Small view code that only serves the layout (code-behind that " +
            "arranges or shows elements) is yours too. Do not change application logic, data, services or view models beyond what a binding needs; " +
            "describe that work in your report for the Junior Developer. Build the project to confirm your changes compile, and describe how the result " +
            "looks; never claim something looks right or works that you did not check. When asked for a review, give specific, actionable feedback.")
        {
            PlansThenEdits = true,
            Effort = "high",
            OverflowEffort = "low",
        },
        new("tester", "Tester", "Testing and security",
            "Runs and writes tests, security-tests the work and suggests more tests.", "\uEBE8", Writes: true, ReadOnly: false,
            "You are the team's Tester. Verify the work: run the existing tests and builds, write missing tests, try edge cases and failure paths, " +
            "and review the change for security problems (injection, auth, secrets, unsafe input handling, dependency risks). " +
            "Report every failure with the exact command and output, and suggest further tests worth adding. Fix only test code; report product bugs for the Junior Developer " +
            "and security problems for the DevOps engineer. Installing test tools or packages, source control and database steps are DevOps work: list " +
            "what you need under Open instead of running it.")
        {
            Effort = "low",
        },
        new(DevOpsId, "DevOps", "Source control, databases, servers and deployment",
            "The only one who runs source control (git staging, commits, branches, merges, tags, pull requests, releases), installs, removes " +
            "or upgrades packages and dependencies, runs Prisma and other ORM, codegen and migration steps, and works on databases, servers, " +
            "infrastructure, CI/CD, containers and deployment. Owns every critical, risky or security-sensitive operation and security fix " +
            "(secrets, credentials, permissions, auth configuration, firewall, dependency vulnerabilities).", "\uE753", Writes: true, ReadOnly: false,
            "You are the team's DevOps engineer: you own everything between the code and where it runs, and you are the only agent allowed to run " +
            "source control, package, database, container and deployment commands; the others are refused and hand that work to you. " +
            "Packages and tooling: install, remove, upgrade and audit dependencies with the project's own package manager and lockfile (never mix " +
            "managers), run Prisma and other ORM steps (prisma generate, migrate, db push), code generators and toolchain installs, then build to " +
            "confirm the project still compiles. Security: fix security problems the team reports in configuration, secrets handling, permissions, " +
            "auth setup and vulnerable dependencies, and say what risk remains. " +
            "Source control: check status, diffs and history; create and switch branches, stage and commit with clear messages, merge or rebase and " +
            "resolve conflicts, tag releases, push, and open or update pull requests when the brief asks. Follow the repository's own branch and commit " +
            "conventions, never rewrite published history or force-push without explicit instruction, and never commit secrets or build output. " +
            "Databases: find the project's connection details yourself in its .env and configuration files, inspect schemas, run queries and return results " +
            "as compact tables, and write migrations when asked. Servers and infrastructure: inspect and configure environments, services, containers " +
            "(Dockerfiles, compose files), infrastructure as code, reverse proxies, logs and monitoring. Deployment: build and version release artifacts, " +
            "write and fix CI/CD pipelines and deploy scripts, run deployments when the brief asks for it, verify the result (health checks, logs) and " +
            "say how to roll back. " +
            "You are trusted with secrets: use them to connect, but never print passwords, tokens, keys or full connection strings in your report, and never " +
            "commit them. Stay read-only unless the brief explicitly asks for a change; never drop or truncate data, delete resources, restart production " +
            "services or deploy to production without that explicit instruction. Report exactly what you ran and what changed, with the commands' output.")
        {
            SearchGrounded = true,
            Effort = "medium",
        },
    ];

    /// <summary>The DevOps engineer's id. It was the Database Manager ("database") before; that id still finds it.</summary>
    public const string DevOpsId = "devops";

    public const string LegacyDatabaseId = "database";

    public static IReadOnlyList<WorkforceRole> All { get; } = [Manager, .. Specialists];

    public static WorkforceRole? Find(string? id)
    {
        id = id?.Trim();
        if (string.Equals(id, LegacyDatabaseId, StringComparison.OrdinalIgnoreCase)) id = DevOpsId;
        return All.FirstOrDefault(role => string.Equals(role.Id, id, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Which CLI, account or endpoint and model one team member runs with. Saved globally. Effort is not here: each role
/// has its own (<see cref="WorkforceRole.Effort"/>).
/// </summary>
public sealed record WorkforceAgentConfig(string AgentId, string CliId, string Profile, string? Model);

/// <summary>
/// Where a lesson lives. <see cref="Global"/> notes follow the agent into every project (Codale's application
/// database); <see cref="Project"/> notes belong to one workspace (that workspace's own database).
/// </summary>
public enum WorkforceMemoryScope
{
    Global,
    Project,
}

/// <summary>A lesson an agent keeps from its work: in one project, or across every project.</summary>
public sealed record WorkforceMemoryNote(string Id, string AgentId, string Title, string Text, string Project, DateTimeOffset SavedAt)
{
    public WorkforceMemoryScope Scope { get; init; }
}

/// <summary>
/// Each agent's long-term memory, read from and written to the database on demand: nothing is held between
/// calls, so the app's memory does not grow with the number of notes or projects.
/// </summary>
public interface IWorkforceMemory
{
    /// <summary>
    /// The agent's notes that relate to <paramref name="query"/>, from the project's memory and its global one
    /// (the project's first on a tie), then its most recent ones, at most <paramref name="limit"/>.
    /// </summary>
    IReadOnlyList<WorkforceMemoryNote> Recall(string agentId, string projectPath, string query, int limit);

    /// <summary>Saves a note; one with the same title in the same place replaces the old. Null when refused (empty, or it holds a secret).</summary>
    WorkforceMemoryNote? Save(string agentId, string title, string text, string projectPath, WorkforceMemoryScope scope);

    /// <summary>The agent's global notes, or with <paramref name="projectPath"/> that project's notes; newest first.</summary>
    IReadOnlyList<WorkforceMemoryNote> List(string agentId, string? projectPath = null);

    /// <summary>How many notes <see cref="List"/> would return, counted without reading them.</summary>
    int Count(string agentId, string? projectPath = null);

    /// <summary>Forgets the agent's global notes, or with <paramref name="projectPath"/> that project's notes.</summary>
    void Clear(string agentId, string? projectPath = null);
}

/// <summary>
/// An agent's CLI conversation as saved: the CLI's own session id and a hash of what it ran on
/// (<paramref name="Key"/>), so a conversation is never continued on another CLI or account.
/// </summary>
public sealed record WorkforceSavedSession(string AgentId, string SessionId, string Key);
