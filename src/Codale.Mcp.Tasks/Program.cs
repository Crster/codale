using Codale.Core.Tasks;
using Codale.Core.Projects;
using Codale.Mcp;
using Codale.Mcp.Tasks;
using Codale.Settings;

if (args is ["--remote-mcp", var connection] && Guid.TryParseExact(connection, "N", out var id))
    return await RemoteMcpProxy.RunAsync(id);

// One exe, two roles: each of Codale's workspace MCP servers (--server NAME, see CodaleServers),
// and the CLI's PreToolUse hook (run as a command).
var pipe = Environment.GetEnvironmentVariable("CODALE_TASKS_PIPE");
var token = Environment.GetEnvironmentVariable("CODALE_TASKS_TOKEN");
var client = string.IsNullOrEmpty(pipe) || string.IsNullOrEmpty(token) ? null : new TaskPipeClient(pipe, token);

if (args.Contains("--pretooluse-hook"))
{
    var payload = await Console.In.ReadToEndAsync();
    try
    {
        if (BackgroundShellGuard.Evaluate(payload) is { } reply)
        {
            Console.Out.Write(reply);
        }
    }
    catch (Exception)
    {
        // A guard that fails must never block the user's tool call: say nothing and let it through.
    }

    return 0;
}

var index = Array.IndexOf(args, "--server");
var name = index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
if (name == CodaleServers.Skills)
{
    using var database = new ApplicationDatabase(CodalePaths.DataRoot);
    await new McpServer(name, "1.0.0", SkillTools.Create(new AgentExtensionSettings(database)))
    {
        Instructions = "Codale has user-registered skills. Search codale-skills for relevant skills when starting a task or when the user names one, then open and follow matching skills.",
    }.RunStdioAsync();
    return 0;
}

if (client is null)
{
    Console.Error.WriteLine("codale: CODALE_TASKS_PIPE / CODALE_TASKS_TOKEN are not set; Codale starts this server.");
    return 1;
}

if (name is null || !CodaleServers.All.Contains(name))
{
    Console.Error.WriteLine($"codale: pass --server with one of {string.Join(", ", CodaleServers.All)}.");
    return 1;
}

var projectDir = Environment.GetEnvironmentVariable("CODALE_PROJECT_DIR");

// The folders linked beside the project live in the global settings; read on each call, so a folder
// linked while the session runs is found too.
using var settings = new ApplicationDatabase(CodalePaths.DataRoot);
var linked = new LinkedWorkspaces(settings);

var server = new McpServer(name, "1.0.0", TaskTools.Create(
    client,
    projectDir,
    Environment.GetEnvironmentVariable("CODALE_RUN_DIR"),
    name,
    linkedFolders: string.IsNullOrWhiteSpace(projectDir)
        ? null
        : () => [.. linked.Load(projectDir).Where(folder => Directory.Exists(folder.Path)).Select(folder => (folder.Path, folder.Label))]))
{
    Instructions = McpInstructions.Enabled ? CodaleServers.Instructions(name) : null,
};
await server.RunStdioAsync();
return 0;
