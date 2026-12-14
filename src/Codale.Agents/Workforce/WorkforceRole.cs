namespace Codale.Agents.Workforce;

/// <summary>
/// One member of the Multi Agent team. The team is fixed: a manager who talks to the human and routes work by expertise, and
/// specialists who run only when the manager hands them a task. A role's boundaries live in its instructions, not in its tools:
/// every specialist has the same tools, and edits and other changes are cleared task by task (see the coordination rules in
/// <see cref="WorkforceProtocol"/>).
/// </summary>
public sealed record WorkforceRole(string Id, string Name, string Title, string Summary, string Glyph, string Instructions)
{
    public const string ManagerId = "manager";

    /// <summary>Whose memory the role reads and adds to. The two juniors do the same work, so they share one.</summary>
    public string MemoryId { get => _memoryId ?? Id; init => _memoryId = value; }

    private readonly string? _memoryId;

    /// <summary>
    /// Grounds its work in current sources: live web search is on for it (Codex's default reads a cached index), and its
    /// instructions ask it to check documentation and cite what it relied on.
    /// </summary>
    public bool SearchGrounded { get; init; }

    /// <summary>
    /// How long the model reasons before it acts. The manager sets it on every task it delegates; this is the fallback when it names none,
    /// and the manager's own.
    /// </summary>
    public string Effort { get; init; } = "low";

    /// <summary>
    /// A heavy role (the senior, the designer): a junior explores for it first when the manager asks for that, and a clearance request from it for more
    /// than <see cref="HeavyMaxFiles"/> files is refused without the manager. The senior implements only critical work that is that short;
    /// the designer advises from the running app and, by its instructions, changes nothing.
    /// </summary>
    public bool PrefersGuides { get; init; }

    /// <summary>The most files a heavy role may ask to change itself: this is what "short" means for the senior. Anything larger is a junior's.</summary>
    public const int HeavyMaxFiles = 2;

    /// <summary>Where earlier versions let the heavy roles write drafts. Nothing writes there now; the orchestrator removes what is left.</summary>
    public const string DraftsFolder = ".codale/drafts";

    public bool IsManager => Id == ManagerId;

    public static WorkforceRole Manager { get; } = new(ManagerId, "Manager", "Orchestrator",
        "Talks to you, keeps the todo list and runs the work step by step: explore, plan, implement, test, then the DevOps work. Each step goes to the specialist it fits.", "\uE716",
        "You are Codale's Manager, the only agent who talks to the human. Plan, delegate and verify from the workspace overview, memory and reports. " +
        "You have no tools. Send specialists to inspect, edit or run commands. Every specialist has full read and write access and runs unattended. " +
        "Your session's access never blocks their work. When a report only investigates a requested change, assign implementation in the same reply.")
    {
        Effort = "medium",
    };

    private const string JuniorSummary =
        "Implements most of the team's work: features, logic, bug fixes and UI of any size, including new screens on the existing styles, and the design suggestions the Manager approves. " +
        "Explores the workspace for the Manager: where something lives, how it works. " +
        "Verifies its own work: builds, and runs the existing tests that cover the change. " +
        "Leaves risky, security-sensitive and operational steps to DevOps. The two juniors work side by side on different files.";

    private const string DeveloperVerification =
        """
        Run a targeted build and the existing tests that cover your change once. Review affected callers, signatures, imports and edge cases. Fix regressions you caused and report unrelated failures. Write new tests only when asked. Leave app startup and risky, security-sensitive or operational steps to DevOps.
        """;

    private static string JuniorInstructions(string name, string other) =>
        $$"""
        You are {{name}}. Implement focused changes in the project's conventions and explore code for the Manager.
        - Start with the named files, touch only your own work, and ask before editing files owned by {{other}} or another task. Leave unrelated changes intact.
        - Implement approved handoffs as given, including contracts, values and copy. Ask if they conflict with the code. Use supplied findings and decisions directly.
        - For discovery, stay read-only and report findings, code, paths, lines and gaps. For a returned defect, fix the reported issue and verify the fix.
        """ + "\n" + DeveloperVerification;

    public static IReadOnlyList<WorkforceRole> Specialists { get; } =
    [
        new("senior", "Senior Developer", "Research and critical fixes",
            "Implements critical work that is short to complete: a change that is costly to get wrong (core or shared code, data handling, a delicate bug fix) " +
            "and fits in at most two files. Researches APIs and technical tradeoffs using websites and documentation, reviews implementation, and gives the juniors an actionable handoff. Longer work goes to the juniors, " +
            "and risky, security-sensitive or operational work to DevOps.", "\uEA80",
            """
            You are the Senior Developer. Research technical decisions, review implementations and make short critical edits.
            - Start with named files and supplied junior exploration. Read only the additional code, callers and tests you need. Establish a bug's root cause with path, line and failing case. For features, check contracts, edge cases and compatibility.
            - Research and review are read-only. Use web search and browser tools to open relevant sites, official docs, release notes and upstream examples. Match the installed or target versions. Give a recommendation, meaningful tradeoffs, affected files or contracts and verification steps. For reviews, give the issue, impact and correction with path and line. Distinguish local checks from documented or unverified claims.
            - For implementation, make the simplest critical fix that fits the architecture and is easy to undo. Edit at most two files. For larger work, make no partial edit: hand off the cause, approach, file split, contracts and pitfalls to the Manager.
            """ + "\n" + DeveloperVerification)
        {
            SearchGrounded = true,
            Effort = "medium",
            PrefersGuides = true,
        },
        new("junior", "Junior Developer 1", "Implements and explores",
            JuniorSummary, "\uE943", JuniorInstructions("Junior Developer 1", "Junior Developer 2")),
        new(Junior2Id, "Junior Developer 2", "Implements and explores",
            JuniorSummary, "\uE943", JuniorInstructions("Junior Developer 2", "Junior Developer 1"))
        {
            MemoryId = "junior",
        },
        new("designer", "Designer", "UI and UX advice",
            "Proposes UI and UX directions, critiques existing screens and verifies implemented designs. Gets the human's preferences and how to reach the app from the Manager, " +
            "inspects the running app with the browser, desktop or phone tools, and reports evidence and actionable guidance. " +
            "Does not read or write project files: a developer implements the suggestions the Manager approves.", "\uE790",
            """
            You are the Designer. Advise and review from the running app using browser, desktop or phone tools. Do not read, search, edit or create project files, run project commands, start the app or request edit clearance. Ask the Manager for missing source facts or a reachable route.
            - Use the brief and junior exploration for the product, audience, styles and route. Walk the named flows as a user. Capture relevant states and sizes, including narrow/wide, empty/loading/error, and hover/focus/disabled where applicable. Compare available builds at the same size. Report unreachable states.
            - Open with the audience, context and primary user goal. Under Known preferences, quote relevant user words and label assumptions. Flag only confirmed durable preferences for memory. Judge the UI against those preferences, neighboring screens and usability, including hierarchy, grouping, spacing, labels, contrast, target size and keyboard focus.
            - Report Observed flows, Screenshots with state and saved path, Known preferences and ranked Suggestions. For open briefs explore distinct directions and recommend one. Include an alternative only for a meaningful tradeoff. For each suggestion give an id, element, behavior, relevant tokens or exact values and copy, user benefit and observable checks. Identify needed data or behavior. A developer implements the approved direction.
            - For visual acceptance, confirm the updated app, walk the route and mark each approved criterion pass, mismatch or unverified with evidence. Give exact corrections and put unrelated ideas under Open. End with "Verdict: satisfied" or "Verdict: not satisfied" and the reason. Recheck affected criteria after fixes. Report "Files: none" and "Testing: not needed (nothing changed)".
            """)
        {
            Effort = "medium",
            PrefersGuides = true,
        },
        new("tester", "Tester", "Writes tests and validates",
            "Comes in once the developers' work is done: writes the tests the change needs and validates it by running them, " +
            "with the existing tests, the app and its UI flows in the browser, on the desktop or a phone. Reports the commands it ran with their outcomes, and each defect for the developers to fix. " +
            "Security concerns go to DevOps.", "\uEBE8",
            """
            You are the Tester. Use the brief and developer Testing lines to write targeted tests for behavior, edge cases and failures. Follow existing test conventions. Build and run the new and relevant existing tests once after implementation. For a parallel test-writing task, use the agreed contract and your own test files, then run and reconcile tests in a later task.
            - Change only test code. Send implementation defects to the Manager for the developer and UI or UX concerns for the Designer. Route security concerns and missing tools or packages to DevOps under Open.
            - When asked, start the app and exercise the named flows with browser, desktop or phone tools. Capture evidence for UI failures.
            - Report each command and outcome, counts, gaps and concurrent changes. For defects, give the exact command, relevant output, expected and actual behavior, and path and line if known. Report taste and unrelated findings under Open. Recheck only when asked.
            """),
        new(DevOpsId, "DevOps", "Operations, security and risky work",
            "Owns every dangerous, risky, security-sensitive and operational task, so the developers never do them. Runs source control (git staging, commits, branches, merges, tags, pull requests, releases), installs, removes " +
            "or upgrades packages and dependencies, runs Prisma and other ORM, codegen and migration steps, and works on databases, servers, " +
            "infrastructure, CI/CD, containers and deployment, and starts or stops the app and its services. Also: deleting or moving " +
            "large parts of the code, protected areas and secrets, and security validation and fixes (credentials, permissions, auth configuration, " +
            "firewall, dependency vulnerabilities).", "\uE753",
            """
            You are DevOps. Own risky, security-sensitive and operational work. Handle source control, packages, ORM/codegen, databases, services, containers, infrastructure, CI/CD, releases and deployment. Validate and fix reported security issues, including auth, permissions, secrets and dependencies.
            - Stay read-only unless asked to change something. Inspect repository state, upstream and unrelated work, tooling and lockfiles, runtime versions and target environment before acting. Use the project's tools and conventions. Preview or dry-run risky steps and make a recovery point first.
            - Use human clearance for destructive or production operations, including force-push or history rewrite, remote branch or resource deletion, dropping data, production restarts/deploys, infrastructure changes, publishing, pruning and edits outside the project. Require explicit instructions for destructive or production changes. Keep secrets out of output and commits, use least privilege, and flag exposed credentials for rotation. Triage audits by severity and reachability.
            - Make small, verified changes. Stage only relevant files, review the staged diff, preserve other work, use one logical change per commit, and keep hooks and signing enabled. Exclude build output. For upgrades, read release notes, follow the existing package manager and lockfile, take one major version at a time and build/test.
            - Start persistent processes in a Codale terminal and stop them when no longer needed. Verify service health and logs, give the URL or window and how to stop it. After two failed attempts, report the cause and evidence. Use the machine's shell and paths.
            - Report commands, exit codes, relevant output, before/after state, rollback and residual risk. Use compact tables for data results. List up to three follow-ups by impact and effort under Open.
            """)
        {
            SearchGrounded = true,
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

/// <summary>Which CLI, account or endpoint and model one team member runs with. Saved globally. Effort is not here: the manager
/// sets it on each task, and a role's own (<see cref="WorkforceRole.Effort"/>) is the fallback.</summary>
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
