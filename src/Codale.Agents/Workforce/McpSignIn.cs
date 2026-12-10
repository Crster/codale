using System.Text.RegularExpressions;

using Codale.Core.Agents;

namespace Codale.Agents.Workforce;

/// <summary>How the human signs an MCP server in again.</summary>
public enum McpSignInKind
{
    /// <summary>A server added in Codale's Settings with browser sign-in: Codale runs the sign-in itself.</summary>
    Codale,

    /// <summary>A claude.ai connector: it is signed in on the claude.ai connectors page.</summary>
    Connectors,

    /// <summary>A server in the CLI's own configuration: the CLI signs it in, in a terminal.</summary>
    Terminal,
}

/// <summary>
/// The way to sign one MCP server in again after its sign-in expired, for the CLI and account the blocked agent runs on.
/// <see cref="Command"/> is a command line for a terminal (Terminal only, and only for a server name safe to put in one).
/// </summary>
public sealed record McpSignInRoute(McpSignInKind Kind, string Server, string Display, string? Url, string? Command, string Steps)
{
    /// <summary>The prefix Codale gives the servers added in its Settings (see AgentMcpServer.ToSpec).</summary>
    public const string CodalePrefix = "codale-custom-";

    public const string ConnectorsUrl = "https://claude.ai/settings/connectors";

    public string ButtonText => Kind switch
    {
        McpSignInKind.Codale => "Sign in",
        McpSignInKind.Connectors => "Open connectors",
        _ => Command is null ? "Open terminal" : "Sign in in terminal",
    };
}

public static partial class McpSignIn
{
    /// <summary>
    /// The route for <paramref name="server"/>, as the CLI named it, for an agent on <paramref name="cliId"/> whose account
    /// folder is <paramref name="accountHome"/> (the CLI's config folder for that account).
    /// </summary>
    public static McpSignInRoute For(string server, string cliId, string accountHome)
    {
        server = server.Trim();
        if (server.StartsWith(McpSignInRoute.CodalePrefix, StringComparison.Ordinal))
        {
            var name = server[McpSignInRoute.CodalePrefix.Length..];
            return new(McpSignInKind.Codale, server, name, null, null,
                $"Codale opens {name}'s sign-in in your browser. Approve access there, then retry the task.");
        }

        // Claude names a claude.ai connector "claude.ai Notion"; its tools carry it as "claude_ai_Notion".
        if (server.StartsWith("claude.ai ", StringComparison.OrdinalIgnoreCase) || server.StartsWith("claude_ai_", StringComparison.OrdinalIgnoreCase))
        {
            var name = server[10..].Replace('_', ' ').Trim();
            return new(McpSignInKind.Connectors, server, name + " (claude.ai connector)", McpSignInRoute.ConnectorsUrl, null,
                $"Open the claude.ai connectors page, connect {name} again with the account this agent uses, then retry the task.");
        }

        var safe = SafeName().IsMatch(server);
        if (cliId == "codex")
        {
            return new(McpSignInKind.Terminal, server, server, null,
                safe ? $"cmd /c \"set {CodaleAccount.CodexVariable}={accountHome}&& codex mcp login {server}\"" : null,
                safe ? $"A terminal runs Codex's sign-in for {server}. Approve access in your browser, then retry the task."
                     : $"In a terminal, run codex mcp login with the server's name ({server}), then retry the task.");
        }

        // Claude signs a server in from its /mcp menu, which needs the interactive CLI.
        return new(McpSignInKind.Terminal, server, server, null,
            $"cmd /c \"set {CodaleAccount.ClaudeVariable}={accountHome}&& {CliLocator.Executable}\"",
            $"A terminal opens Claude on this agent's account. Type /mcp, choose {server}, pick Authenticate and approve access in your browser. " +
            "Then close the terminal and retry the task.");
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,99}$")]
    private static partial Regex SafeName();
}
