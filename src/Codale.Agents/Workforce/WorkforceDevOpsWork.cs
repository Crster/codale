using System.Text.RegularExpressions;

namespace Codale.Agents.Workforce;

/// <summary>
/// Commands only the DevOps engineer runs: source control that changes anything, installing or removing packages,
/// database and ORM steps (Prisma and the like), containers, deployment and other risky operations. Any other agent
/// that tries one is refused and told to name it in its report, so the manager hands it to DevOps. Reading the
/// repository (git status, diff, log, show, blame) and building or testing stay open to everyone.
/// </summary>
public static partial class WorkforceDevOpsWork
{
    /// <summary>What a refused agent is told.</summary>
    public const string Refusal =
        "Not run: source control, package installs, database or ORM steps, containers, deployment and other risky or security-sensitive " +
        "operations are the DevOps engineer's job. Do not try another way. Finish the rest of your task and list this under Open in your " +
        "report (the exact command and why), so the Manager hands it to DevOps.";

    /// <summary>The command, or one part of a chained command, is DevOps work.</summary>
    public static bool IsDevOpsCommand(string? command) => command is { Length: > 0 } && DevOpsCommand().IsMatch(command);

    // A command word at the start of the line or after a chain operator (; & | && || and a PowerShell/cmd call operator).
    private const string Start = @"(?:^|[;&|(]\s*|&&\s*|\|\|\s*)\s*(?:&\s*)?(?:sudo\s+)?";

    [GeneratedRegex(
        Start + "(?:" +
        // Source control that changes the repository, its history or its remotes.
        @"git(?:\s+-C\s+\S+)?\s+(?:add|commit|push|pull|fetch|merge|rebase|reset|revert|cherry-pick|checkout|switch|branch|tag|stash|restore|rm|mv|clean|clone|init|remote|submodule|am|apply|worktree|config|gc|filter-branch|filter-repo|update-ref|lfs)\b" +
        @"|gh\s+(?:pr|release|repo|secret|workflow|run)\b" +
        // Package managers installing, removing or upgrading.
        @"|(?:npm|pnpm|yarn|bun)\s+(?:i|install|ci|add|remove|rm|uninstall|un|update|up|upgrade|link|publish|audit\s+fix|dedupe)\b" +
        @"|(?:npx|pnpx|bunx|pnpm\s+dlx|yarn\s+dlx)\s+(?:-y\s+)?prisma\b" +
        @"|(?:npm|pnpm|yarn|bun)\s+(?:run\s+)?(?:exec\s+)?prisma\b" +
        @"|prisma\s+(?:generate|migrate|db|studio)\b" +
        @"|(?:pip3?|pipx|uv|poetry|pdm|conda|mamba)\s+(?:install|uninstall|add|remove|update|upgrade|sync|lock)\b" +
        @"|python3?\s+-m\s+pip\s+(?:install|uninstall)\b" +
        @"|dotnet\s+(?:add\s+\S*\s*(?:package|reference)|remove\s+\S*\s*package|tool\s+(?:install|uninstall|update)|workload\s+(?:install|uninstall|update)|ef\s+(?:database|migrations))\b" +
        @"|nuget\s+(?:install|update|push)\b" +
        @"|(?:cargo)\s+(?:add|remove|install|uninstall|update|publish)\b" +
        @"|go\s+(?:get|install|mod\s+(?:tidy|download))\b" +
        @"|(?:composer|gem|bundle)\s+(?:install|require|remove|update|add)\b" +
        @"|(?:winget|choco|scoop|brew|apt|apt-get|yum|dnf|pacman|snap)\s+(?:install|uninstall|remove|upgrade|update)\b" +
        @"|(?:Install|Uninstall|Update)-(?:Module|Package|Script)\b" +
        // Databases, containers, infrastructure and deployment.
        @"|(?:docker|podman)(?:\s+compose)?\s+(?:run|build|push|pull|compose|up|down|rm|rmi|stop|kill|exec|system|volume|network)\b" +
        @"|docker-compose\b|kubectl\b|helm\b|terraform\b|pulumi\b|ansible(?:-playbook)?\b" +
        @"|(?:vercel|netlify|fly|flyctl|heroku|firebase|wrangler|railway|az|aws|gcloud)\s" +
        @"|(?:psql|mysql|mongosh|mongo|sqlcmd|sqlite3|redis-cli)\b" +
        @"|(?:knex|sequelize|typeorm|drizzle-kit|alembic|flyway|liquibase)\s" +
        // Services and machine state.
        @"|(?:systemctl|service|sc(?:\.exe)?|Stop-Service|Start-Service|Restart-Service|Set-Service|New-Service)\s" +
        @"|(?:chmod|chown|icacls|takeown|setx|reg|netsh|Set-ExecutionPolicy|New-NetFirewallRule)\s" +
        @")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex DevOpsCommand();
}
