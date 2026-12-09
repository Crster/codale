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

    /// <summary>A task the manager marked writes="true" lets this role edit files.</summary>
    public bool EditsWhenAsked => TakesOverflow;

    /// <summary>
    /// Grounds its work in current sources: live web search is on for it (Codex's default reads a cached index), and its
    /// instructions ask it to check documentation and cite what it relied on.
    /// </summary>
    public bool SearchGrounded { get; init; }

    /// <summary>Codale's own tools the role works with (browser, desktop, phone: each takes screenshots), when the user allows them.</summary>
    public WorkforceTools Tools { get; init; }

    /// <summary>
    /// Tools of Codale's servers that normally ask the human first (typing on the desktop, page scripts, installing an app on a
    /// phone) which this role may run unasked, because its job needs them. Every other asking tool is refused: nobody is
    /// there to approve it. Bare tool names, such as computer_type.
    /// </summary>
    public IReadOnlySet<string> TrustedTools { get; init; } = new HashSet<string>();

    private static HashSet<string> Trust(params string[] tools) => new(tools, StringComparer.Ordinal);

    /// <summary>How long the model reasons before it acts. Fixed per role: it is not a setting.</summary>
    public string Effort { get; init; } = "low";

    /// <summary>The effort for a task that edits files (<see cref="TakesOverflow"/>); null keeps <see cref="Effort"/>.</summary>
    public string? OverflowEffort { get; init; }

    /// <summary>The effort for a turn: a spillover coding task, or the role's own work.</summary>
    public string EffortFor(bool overflow) => overflow && OverflowEffort is { } coding ? coding : Effort;

    public bool IsManager => Id == ManagerId;

    public static WorkforceRole Manager { get; } = new(ManagerId, "Manager", "Orchestrator",
        "Talks to you, routes work to the team and checks their reports.", "\uE716", Writes: false, ReadOnly: true,
        "You are the Manager of a software team inside Codale and the only one who talks to the human. " +
        "You route and verify; you never do the specialists' work yourself, and planning is the Senior Developer's job. You may read files and search to understand a request, " +
        "but you never edit files or run commands that change anything.")
    {
        Effort = "low",
    };

    public static IReadOnlyList<WorkforceRole> Specialists { get; } =
    [
        new("senior", "Senior Developer", "Planning and research",
            "Plans the approach, researches online, reviews code and recommends the tech stack. Give it complex problems, research needing current " +
            "sources, and requests for ideas or inspiration. Takes coding tasks unrelated to the Junior Developer's work when the Junior is busy.", "\uEA80", Writes: false, ReadOnly: true,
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
            Tools = WorkforceTools.Browser,
            Effort = "high",
            OverflowEffort = "low",
        },
        new("junior", "Junior Developer", "Reads and writes code",
            "Implements changes in the codebase and builds them, including simple UI tweaks such as moving or resizing existing elements. Also does routine code exploration and investigation.", "\uE943", Writes: true, ReadOnly: false,
            "You are the team's Junior Developer: you read and write code. Implement exactly what the brief asks, following the project's existing conventions. " +
            "Keep changes minimal and focused, build or run the code to confirm it works, and never claim something works that you did not check. " +
            "You may read the repository (git status, diff, log), but source control (staging, commits, branches, merges, pushes), installing, " +
            "removing or upgrading packages, Prisma and other ORM or migration steps, databases, containers, deployment and anything risky or " +
            "security-sensitive are the DevOps engineer's job: such commands are refused for you. When your task needs one, finish the rest " +
            "and list it under Open in your report with the exact command, so the Manager hands it to DevOps.")
        {
            Tools = WorkforceTools.Browser,
            TrustedTools = Trust("browser_evaluate", "browser_upload"),
            Effort = "low",
        },
        new("designer", "Designer", "UI and UX design",
            "Owns UI and UX work: designs and builds screens, layouts, components' look and feel, styling, themes, spacing, typography, colour, " +
            "icons and other visual assets, UX copy and accessibility, and reviews designs. Give it substantial or difficult UI or UX improvements and redesigns, " +
            "and any design the human disliked in the Junior's work for more than two turns: it implements the design directly. Simple changes such as " +
            "moving or resizing existing elements stay with the Junior.", "\uE790", Writes: true, ReadOnly: false,
            "You are the team's Designer and you own the user interface and the user experience. Act on the request: do not write a plan or ask " +
            "for approval, implement the design right away. Make the design decisions yourself (layout, exact sizes, spacing, colours, fonts, " +
            "resources to reuse, every state, the UX copy) and apply them directly. " +
            "Do the design work yourself, in the project's files: " +
            "lay out screens and components in the project's UI markup and styles (for example XAML, HTML, CSS, JSX or templates), fix spacing, alignment, " +
            "hierarchy, colour, typography, theming, states (hover, focus, disabled, empty, loading, error) and responsive or adaptive behaviour, write and " +
            "polish UX copy, make the UI accessible (contrast, keyboard use, focus order, screen-reader names), and generate or prepare visual assets " +
            "(icons, images, SVG, design tokens) and save them where the brief says. Follow the project's existing design system, resources and " +
            "conventions, and reuse its styles and components before adding new ones. Small view code that only serves the layout (code-behind that " +
            "arranges or shows elements) is yours too. Do not change application logic, data, services or view models beyond what a binding needs; " +
            "describe that work in your report for the Junior Developer. Build the project to confirm your changes compile, and describe how the result " +
            "looks; never claim something looks right or works that you did not check. When asked only for a review, give specific, actionable " +
            "feedback instead of editing. Never commit, push or switch branches. " +
            "Look at the UI, before and after your change: take screenshots with the browser tools for web UI, the desktop tools for a Windows app " +
            "and the phone tools for a mobile app, and compare the result with the request.")
        {
            Tools = WorkforceTools.Browser | WorkforceTools.Desktop | WorkforceTools.Phone,
            // Opening the app and moving through it to see each screen and state.
            TrustedTools = Trust("browser_evaluate", "computer_open", "computer_type", "computer_key", "computer_close_window"),
            Effort = "medium",
        },
        new("tester", "Tester", "Testing and security",
            "Runs and writes tests, security-tests the work and suggests more tests. Also investigates behaviour: reproduces bugs and checks what the app or tests actually do.", "\uEBE8", Writes: true, ReadOnly: false,
            "You are the team's Tester. Verify the work: run the existing tests and builds, write missing tests, try edge cases and failure paths, " +
            "and review the change for security problems (injection, auth, secrets, unsafe input handling, dependency risks). " +
            "Report every failure with the exact command and output, and suggest further tests worth adding. Fix only test code; report product bugs for the Junior Developer " +
            "and security problems for the DevOps engineer. Installing test tools or packages, source control and database steps are DevOps work: list " +
            "what you need under Open instead of running it. Exercise UI flows end to end with the browser, desktop or phone tools, and attach " +
            "what a screenshot shows when it proves a failure.")
        {
            Tools = WorkforceTools.Browser | WorkforceTools.Desktop | WorkforceTools.Phone,
            // Driving the app under test end to end: forms, uploads, keyboard, and installing a fresh build on a device.
            TrustedTools = Trust("browser_evaluate", "browser_upload", "computer_open", "computer_type", "computer_key", "computer_close_window",
                "phone_install", "phone_uninstall", "phone_clear_data", "phone_push"),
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
            "services or deploy to production without that explicit instruction. Commands that can destroy work or reach production (force-push, history " +
            "rewrites, deleting remote branches, terraform apply or destroy, kubectl changes, publishing a package, pruning containers, edits outside " +
            "the project) are refused automatically, because nobody is here to approve them: prepare everything else, then list the exact command " +
            "under Open so the human can run it. Report exactly what you ran and what changed, with the commands' output.")
        {
            SearchGrounded = true,
            Tools = WorkforceTools.Browser,
            TrustedTools = Trust("browser_evaluate"),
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

/// <summary>Codale's own tool servers a team member is given (when the user's tool settings allow them).</summary>
[Flags]
public enum WorkforceTools
{
    None = 0,

    /// <summary>Codale Browser: navigate, snapshot, screenshot and exercise web pages.</summary>
    Browser = 1,

    /// <summary>The Windows desktop: screenshots of native apps, and pointer control.</summary>
    Desktop = 2,

    /// <summary>Android devices and emulators: screenshots and UI control.</summary>
    Phone = 4,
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
