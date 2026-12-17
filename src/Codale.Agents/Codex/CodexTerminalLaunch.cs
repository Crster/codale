using System.Text.RegularExpressions;

namespace Codale.Agents.Codex;

/// <summary>Launch options for a Codex session in a terminal.</summary>
public static partial class CodexTerminalLaunch
{
    private static readonly Version NoDaemonMinimumVersion = new(0, 156, 0);

    public static bool NeedsNoDaemon(string arguments)
    {
        var requestsYolo = false;
        foreach (Match match in Argument().Matches(arguments))
        {
            var argument = match.Value.Trim('"', '\'');
            if (argument == "--")
            {
                break;
            }

            if (argument is "--no-daemon" or "--remote" or "--remote-auth-token-env" or "--cloud"
                or "exec" or "e" or "review" or "agents" or "app-server" or "remote-control"
                or "app" or "completion" or "debug" or "sandbox" or "features" or "queue"
                or "archive" or "delete" or "unarchive" or "migrate-rollouts" or "migrate-nfs-db" or "exec-server"
                || argument.StartsWith("--remote=", StringComparison.Ordinal)
                || argument.StartsWith("--remote-auth-token-env=", StringComparison.Ordinal))
            {
                return false;
            }

            requestsYolo |= argument is "--yolo" or "--dangerously-bypass-approvals-and-sandbox";
        }

        return requestsYolo;
    }

    public static string AddNoDaemon(string arguments, Version? installedVersion) =>
        installedVersion >= NoDaemonMinimumVersion ? " --no-daemon" + arguments : arguments;

    // Keep quoted prompts and config values together so their text isn't read as CLI options.
    [GeneratedRegex("""(?:[^\s"']|"[^"]*"|'[^']*')+""")]
    private static partial Regex Argument();
}
