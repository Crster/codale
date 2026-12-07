namespace Codale.Core.Agents;

/// <summary>
/// The text Codale writes for the CLIs' MCP configuration: the Codex launch overrides, the Copilot config, the
/// per-launch environment wrapper, and the directive that tells the agent how to use the tools it was given.
/// Pure: the caller supplies the servers, the feature choices and the product's server names.
/// </summary>
public static class McpConfigText
{
    public static string CopilotConfig(IReadOnlyList<McpServerSpec> servers)
    {
        var doc = System.Text.Json.Nodes.JsonNode.Parse(McpServerSpec.ToClaudeConfig(servers)!)!.AsObject();
        foreach (var (_, entry) in doc["mcpServers"]!.AsObject())
        {
            if (entry!["url"] is null) entry["type"] = "local";
            entry.AsObject().Remove("alwaysLoad");
            entry["tools"] = new System.Text.Json.Nodes.JsonArray("*");
        }

        return doc.ToJsonString();
    }

    public static string CodexOverrides(bool powershell, IReadOnlyList<McpServerSpec> servers) =>
        string.Join(' ', CodexOverrides(servers).Select(pair => $"-c {Quote(powershell, $"{pair.Key}={pair.Value}")}"));

    public static IReadOnlyList<(string Key, string Value)> CodexOverrides(IReadOnlyList<McpServerSpec> servers)
    {
        static string Literal(string value) => value.Any(c => c == '\'' || char.IsControl(c))
            ? System.Text.Json.JsonSerializer.Serialize(value)
            : $"'{value}'";

        var parts = new List<(string Key, string Value)>();
        foreach (var server in servers)
        {
            var key = $"mcp_servers.{server.Name}";
            if (server.Url is { } url)
            {
                parts.Add(($"{key}.url", Literal(url)));
                if (server.Headers is { Count: > 0 } headers)
                    parts.Add(($"{key}.http_headers", $"{{{string.Join(",", headers.Select(e => $"{Literal(e.Key)}={Literal(e.Value)}"))}}}"));
            }
            else
            {
                parts.Add(($"{key}.command", Literal(server.Command)));
                parts.Add(($"{key}.args", $"[{string.Join(",", server.Args.Select(Literal))}]"));
                if (server.Env is { Count: > 0 } env)
                    parts.Add(($"{key}.env", $"{{{string.Join(",", env.Select(e => $"{e.Key}={Literal(e.Value)}"))}}}"));
            }

            if (server.RequireApproval)
            {
                parts.Add(($"{key}.default_tools_approval_mode", "'prompt'"));
                continue;
            }

            if (server.AutoApprove)
            {
                parts.Add(($"{key}.default_tools_approval_mode", "'approve'"));
            }

            foreach (var tool in server.AskTools.Where(tool => !string.IsNullOrWhiteSpace(tool)).Select(tool => tool.Trim()))
                parts.Add(($"{key}.tools.{tool}.approval_mode", "'prompt'"));
        }

        return parts;
    }

    /// <summary>The Browser Use and Computer Use choices as Codex <c>-c features.*</c> overrides, each with a leading space.</summary>
    public static string CodexFeatureOverrides(bool powershell, IReadOnlyDictionary<string, bool> features) =>
        string.Concat(features.Select(f => $" -c {Quote(powershell, $"features.{f.Key}={(f.Value ? "true" : "false")}")}"));

    public static string Quote(bool powershell, string value) => powershell
        ? $"'{value.Replace("'", "''")}'"
        : $"\"{value}\"";

    public static string WithEnv(bool powershell, string name, string value, string command) => powershell
        ? $"& {{ $env:{name}={Quote(true, value)}; try {{ {command} }} finally {{ Remove-Item Env:{name} -ErrorAction SilentlyContinue }} }}"
        : $"set \"{name}={value}\" && {command} & set \"{name}=\"";

    public static string? Directive(IReadOnlyList<McpServerSpec> servers, string browserName, string computerName, string phoneName)
    {
        var parts = new List<string>();

        if (servers.Any(s => s.Name == browserName))
        {
            parts.Add(
                $"The {McpServerSpec.PrefixOf(browserName)}* tools drive Codale's own Chromium with persistent logins. " +
                "Verify web changes by navigating, snapshotting, exercising the flow and checking console messages. " +
                "Use refs from the latest snapshot and browser_handoff for sign-in, CAPTCHA or 2FA. " +
                "Screenshots are shrunk to 1280 px: use browser_zoom for detail; *_at tools take screenshot pixels.");
        }

        if (servers.Any(s => s.Name == computerName))
        {
            parts.Add(
                $"The {McpServerSpec.PrefixOf(computerName)}* tools control the real Windows desktop. " +
                "Take a screenshot before each click and use its coordinates (pixels of that screenshot); computer_zoom shows detail. " +
                "Prefer computer_find / computer_click_element for named controls. Codale minimizes itself while you act. Risky actions ask the user.");
        }

        if (servers.Any(s => s.Name == phoneName))
        {
            parts.Add(
                $"Use {McpServerSpec.PrefixOf(phoneName)}* for Android devices and emulators. Never run raw adb commands. " +
                "Call phone_devices first and relay any setup fix it reports. Prefer phone_tap_text and phone_scroll; otherwise take a screenshot or read the UI tree before each tap " +
                "(coordinates are screenshot pixels, the same as UI tree centers); phone_zoom shows detail. " +
                "Build with the shell, then verify by installing, launching and checking phone_logcat for crashes.");
        }

        return parts.Count == 0 ? null : string.Join(' ', parts);
    }
}
