using Codale.Mcp;
using Codale.Mcp.Computer;

var desktop = new Desktop(AppLink.FromEnvironment());

// Input is one physical keyboard and pointer: calls queue one at a time instead of interleaving.
var server = new McpServer("computer-use", "1.0.0", ComputerTools.Create(desktop))
{
    MaxConcurrentCalls = 1,
    Instructions = McpInstructions.Enabled ? McpInstructions.Computer : null,
};
await server.RunStdioAsync();
