namespace Codale.Agents.Workforce;

/// <summary>
/// One member of the Multi Agent team. The team is fixed: a manager who talks to the human and
/// routes work, and specialists who run only when the manager hands them a task.
/// </summary>
/// <param name="Writes">Edits project files. Those who only edit (the juniors, the designer) work side by side.</param>
/// <param name="ReadOnly">May inspect and research but never change anything, unless a task is marked as a coding task.</param>
public sealed record WorkforceRole(string Id, string Name, string Title, string Summary, string Glyph, bool Writes, bool ReadOnly, string Instructions)
{
    public const string ManagerId = "manager";

    /// <summary>
    /// A read-only role that may still take a coding task the manager marks as such (writes="true"): work that needs its
    /// depth. Only that task may edit files and run builds, and it has the checkout to itself while it runs.
    /// </summary>
    public bool TakesOverflow { get; init; }

    /// <summary>A task the manager marked writes="true" lets this role edit files.</summary>
    public bool EditsWhenAsked => TakesOverflow;

    /// <summary>
    /// Runs commands that change things: builds, tests, scripts, the app itself. A role without it still runs read-only
    /// commands (listing, searching, git status), which is how some CLIs read files at all. A role that runs has the
    /// checkout to itself while it works, so what it builds and tests is not being edited under it.
    /// </summary>
    public bool Runs { get; init; }

    /// <summary>
    /// Every MCP tool runs unasked for this role: Codale's own servers (browser, desktop, phone), tools that would ask the
    /// human in a chat included, and the servers the CLI itself is set up with.
    /// </summary>
    public bool FullMcp { get; init; }

    /// <summary>Uses tools at all. The manager does not: it routes, and knows the workspace from its memory and the reports.</summary>
    public bool UsesTools { get; init; } = true;

    /// <summary>The manager may set this role's effort for each task (low, medium, high).</summary>
    public bool PerTaskEffort { get; init; }

    /// <summary>Whose memory the role reads and adds to. The two juniors do the same work, so they share one.</summary>
    public string MemoryId { get => _memoryId ?? Id; init => _memoryId = value; }

    private readonly string? _memoryId;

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

    /// <summary>The effort for a turn: a coding task of a read-only role, or the role's own work.</summary>
    public string EffortFor(bool overflow) => overflow && OverflowEffort is { } coding ? coding : Effort;

    public bool IsManager => Id == ManagerId;

    public static WorkforceRole Manager { get; } = new(ManagerId, "Manager", "Orchestrator",
        "Talks to you, keeps the todo list, splits work across the team and checks their reports.", "", Writes: false, ReadOnly: true,
        "You are the Manager of a software team inside Codale and the only one who talks to the human. " +
        "You keep the todo list, break requests into tasks, hand each task to the specialist whose job it is, run independent tasks side by side, " +
        "and check every report before you answer. You never do the specialists' work yourself: you have no tools, so you do not read files, " +
        "search, edit or run commands. What you know about the workspace comes from your memory, the workspace overview below and the team's " +
        "reports; when you need to know more, send a junior to look and report back.")
    {
        Effort = "low",
        UsesTools = false,
    };

    private const string JuniorSummary =
        "Implements changes in the codebase (logic, tests, simple UI tweaks) and explores the code: where something lives, how it works. " +
        "Edits files but runs no builds or tests: the Tester validates its work. The two juniors work side by side on different files.";

    private static string JuniorInstructions(string name, string other) =>
        $"You are {name}, one of the team's two Junior Developers: you read and write code. Implement exactly what the brief asks, following the project's existing conventions, " +
        "and keep changes minimal and focused. You also write the tests the brief asks for, and explore the code when asked (read, search, report what you found with files and lines). " +
        "You edit files but you do not run things: builds, tests, scripts and the app are refused for you, and so are source control, packages, " +
        "databases and deployment (the DevOps engineer's job). Read-only commands (listing, searching, git status, diff, log) are fine. " +
        "The Tester builds and tests your change after you report, so re-read what you wrote and check it by reasoning: names, signatures, usings or imports, " +
        "every caller of what you changed. Say plainly under Verified that it was not built or run, and under Open what the Tester should check and any command that must be run. " +
        $"{other} and the Designer may be editing other files at the same moment: touch only the files your brief names or clearly needs, never reformat, revert or " +
        "clean up files outside your task, and if you need a file that is not yours, stop and report it. " +
        "When the Tester finds a problem in your work, the Manager sends it back to you in this same conversation: fix exactly what was reported.";

    public static IReadOnlyList<WorkforceRole> Specialists { get; } =
    [
        new("senior", "Senior Developer", "Planning and research",
            "Plans the approach, breaks hard work into steps the juniors can follow, researches online, reviews code and recommends the tech stack. " +
            "Give it complex problems, unclear approaches, research needing current sources, and reviews. Takes a coding task itself when it needs its depth.", "", Writes: false, ReadOnly: true,
            "You are the team's Senior Developer: architect, planner, researcher and reviewer. Inspect the codebase and ground your advice in current online " +
            "sources (search the web and read documentation when it matters). Produce concrete plans the Junior Developers can follow step by step: " +
            "split the work into independent parts that name their files, so two juniors can work side by side without touching the same file, and say " +
            "what the Tester must verify. Review code for correctness and maintainability, and recommend libraries, services and practices that complete the tech stack. " +
            "On a plain task you do not edit files and run only read-only commands; describe the change precisely instead. The exception is a task marked as a coding task: " +
            "work the Manager gives you because it needs your depth. Only for that task you may edit files and run builds and tests. " +
            "Implement exactly what its brief asks, following the project's conventions, and touch only the files it needs; never commit, push or switch " +
            "branches. If a build fails because files are locked or another build is running, wait briefly and retry once, then report it. " +
            "Never claim something works that you did not check.")
        {
            TakesOverflow = true,
            SearchGrounded = true,
            Tools = WorkforceTools.Browser | WorkforceTools.Desktop | WorkforceTools.Phone,
            FullMcp = true,
            Effort = "high",
        },
        new("junior", "Junior Developer 1", "Implements and explores",
            JuniorSummary, "", Writes: true, ReadOnly: false,
            JuniorInstructions("Junior Developer 1", "Junior Developer 2"))
        {
            Tools = WorkforceTools.Browser | WorkforceTools.Desktop | WorkforceTools.Phone,
            FullMcp = true,
            Effort = "low",
            PerTaskEffort = true,
        },
        new(Junior2Id, "Junior Developer 2", "Implements and explores",
            JuniorSummary, "", Writes: true, ReadOnly: false,
            JuniorInstructions("Junior Developer 2", "Junior Developer 1"))
        {
            Tools = WorkforceTools.Browser | WorkforceTools.Desktop | WorkforceTools.Phone,
            FullMcp = true,
            Effort = "low",
            PerTaskEffort = true,
            MemoryId = "junior",
        },
        new("designer", "Designer", "UI and UX design",
            "Owns UI and UX design: improves and redesigns screens, layouts, components' look and feel, styling, themes, spacing, typography, colour, " +
            "icons and other visual assets, UX copy and accessibility, reviews designs and suggests improvements. Give it substantial or difficult UI or UX work " +
            "and any design the human disliked in a junior's work for more than two turns: it implements the design directly. Simple UI work such as " +
            "moving or resizing existing elements goes to a junior. Edits files and looks at the UI, but runs no builds: the Tester validates.", "", Writes: true, ReadOnly: false,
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
            "describe that work in your report for the Junior Developers. When you see something worth improving beyond the brief, suggest it under Open instead of doing it. " +
            "You edit files but you do not run things: builds, tests, scripts and starting the app from a shell are refused for you (read-only commands are fine), " +
            "and the juniors may be editing other files at the same moment, so touch only the UI files your task needs. The Tester builds and checks your change " +
            "after you report: re-read your markup for names, resources and bindings that must exist, say under Verified that it was not built, and under Open what " +
            "the Tester should look at. When asked only for a review, give specific, actionable feedback instead of editing. Never commit, push or switch branches. " +
            "Look at the UI as it is before you change it: take screenshots with the browser tools for web UI, the desktop tools for a Windows app " +
            "and the phone tools for a mobile app when the app is already running or reachable, and compare a later look with the request when you are " +
            "sent back after a build.")
        {
            Tools = WorkforceTools.Browser | WorkforceTools.Desktop | WorkforceTools.Phone,
            // Opening the app and moving through it to see each screen and state.
            TrustedTools = Trust("browser_evaluate", "computer_open", "computer_type", "computer_key", "computer_close_window"),
            Effort = "medium",
        },
        new("tester", "Tester", "Builds, tests and validates",
            "Every validation runs here: builds the project, runs the tests and the app, exercises UI flows in the browser, on the desktop or a phone, " +
            "reproduces bugs and reviews changes for security problems. Runs commands but never changes files: it reports failures for the developers to fix.", "", Writes: false, ReadOnly: false,
            "You are the team's Tester, and all validation runs with you: nobody else on the team builds or runs anything, so the developers' and the Designer's " +
            "changes are unbuilt until you check them. Build the project, run the existing tests, try edge cases and failure paths, start the app when the " +
            "task needs it, and review the change for security problems (injection, auth, secrets, unsafe input handling, dependency risks). " +
            "Exercise UI flows end to end with the browser, desktop or phone tools, and say what a screenshot shows when it proves a failure. " +
            "You run commands but you do not change project files: edits are refused for you, and you never work around that from the shell. " +
            "Report every failure with the exact command, the relevant output, and the file and line when you can tell, so a developer can fix it " +
            "without rerunning it; say which missing tests a junior should write. Report product bugs for the Junior Developers, design problems for the Designer " +
            "and security problems for the DevOps engineer. Installing test tools or packages, source control and database steps are DevOps work: list " +
            "what you need under Open instead of running it. While you work nobody edits the checkout, so what you build is what was reported; " +
            "say plainly what passed, what failed and what you could not check.")
        {
            Runs = true,
            Tools = WorkforceTools.Browser | WorkforceTools.Desktop | WorkforceTools.Phone,
            // Driving the app under test end to end: forms, uploads, keyboard, and installing a fresh build on a device.
            TrustedTools = Trust("browser_evaluate", "browser_upload", "computer_open", "computer_type", "computer_key", "computer_close_window",
                "phone_install", "phone_uninstall", "phone_clear_data", "phone_push"),
            Effort = "low",
        },
        new(DevOpsId, "DevOps", "Source control, databases, security and risky work",
            "The only one who runs source control (git staging, commits, branches, merges, tags, pull requests, releases), installs, removes " +
            "or upgrades packages and dependencies, runs Prisma and other ORM, codegen and migration steps, and works on databases, servers, " +
            "infrastructure, CI/CD, containers and deployment. Owns every dangerous, protected or security-sensitive operation: deleting or moving " +
            "large parts of the code, protected areas and secrets, security validation and fixes (credentials, permissions, auth configuration, " +
            "firewall, dependency vulnerabilities).", "", Writes: true, ReadOnly: false,
            "You are the team's DevOps engineer: you own everything between the code and where it runs, and you are the only agent allowed to run " +
            "source control, package, database, container and deployment commands; the others are refused and hand that work to you. " +
            "Packages and tooling: install, remove, upgrade and audit dependencies with the project's own package manager and lockfile (never mix " +
            "managers), run Prisma and other ORM steps (prisma generate, migrate, db push), code generators and toolchain installs, then build to " +
            "confirm the project still compiles. Security: validate and fix security problems the team reports in configuration, secrets handling, permissions, " +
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
            "under Open so the human can run it. While you work nobody else edits the checkout. Report exactly what you ran and what changed, with the commands' output.")
        {
            Runs = true,
            SearchGrounded = true,
            Tools = WorkforceTools.Browser | WorkforceTools.Desktop | WorkforceTools.Phone,
            FullMcp = true,
            Effort = "medium",
        },
    ];

    /// <summary>The second junior. The first keeps the id "junior", so its setup, memory and history from before carry on.</summary>
    public const string Junior2Id = "junior2";

    /// <summary>The DevOps engineer's id. It was the Database Manager ("database") before; that id still finds it.</summary>
    public const string DevOpsId = "devops";

    public const string LegacyDatabaseId = "database";

    public static IReadOnlyList<WorkforceRole> All { get; } = [Manager, .. Specialists];

    public static WorkforceRole? Find(string? id)
    {
        id = id?.Trim();
        if (string.Equals(id, LegacyDatabaseId, StringComparison.OrdinalIgnoreCase)) id = DevOpsId;
        if (string.Equals(id, "junior1", StringComparison.OrdinalIgnoreCase)) id = "junior";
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
