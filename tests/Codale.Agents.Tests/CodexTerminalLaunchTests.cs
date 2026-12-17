using Codale.Agents.Codex;

namespace Codale.Agents.Tests;

public sealed class CodexTerminalLaunchTests
{
    [Theory]
    [InlineData(" --yolo", true)]
    [InlineData(" resume --last --yolo", true)]
    [InlineData(" --dangerously-bypass-approvals-and-sandbox \"review this\"", true)]
    [InlineData(" --yolo --no-daemon", false)]
    [InlineData(" --yolo --remote=ws://localhost:8123", false)]
    [InlineData(" --yolo --remote ws://localhost:8123", false)]
    [InlineData(" exec --yolo", false)]
    [InlineData(" --yolo app-server", false)]
    [InlineData(" -- \"--yolo\"", false)]
    [InlineData(" \"how do I use --yolo here?\"", false)]
    [InlineData(" --model gpt-6-sol", false)]
    public void Only_local_interactive_yolo_launches_need_the_flag(string arguments, bool expected) =>
        Assert.Equal(expected, CodexTerminalLaunch.NeedsNoDaemon(arguments));

    [Theory]
    [InlineData("0.177.4", " --no-daemon resume --last --yolo")]
    [InlineData("0.156.0", " --no-daemon resume --last --yolo")]
    [InlineData("0.155.1", " resume --last --yolo")]
    [InlineData(null, " resume --last --yolo")]
    public void Preserves_the_resume_arguments_and_checks_flag_support(string? version, string expected)
    {
        Version.TryParse(version, out var installedVersion);
        Assert.Equal(expected, CodexTerminalLaunch.AddNoDaemon(" resume --last --yolo", installedVersion));
    }
}
