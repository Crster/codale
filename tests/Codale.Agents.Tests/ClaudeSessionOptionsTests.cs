using Codale.Agents.Claude;

namespace Codale.Agents.Tests;

/// <summary>
/// Pins the spawn arguments for the host-level standing instructions: the system
/// prompt append that makes every session plan its work as task-tool steps.
/// </summary>
public sealed class ClaudeSessionOptionsTests
{
    [Fact]
    public void Long_standing_instructions_are_passed_by_file()
    {
        const string path = "path with spaces/prompt.txt";
        var instructions = new string('x', 40_000);
        var args = new ClaudeSessionOptions
        {
            WorkingDirectory = ".",
            SystemPromptAppend = instructions,
            WorkforceAccess = WorkforceSessionAccess.Manager,
        }.BuildArguments(path).ToList();

        var flag = args.IndexOf("--append-system-prompt-file");
        Assert.True(flag >= 0, "the prompt file flag is missing");
        Assert.Equal(path, args[flag + 1]);
        Assert.DoesNotContain("--append-system-prompt", args);
        Assert.DoesNotContain(instructions, args);
    }

    [Fact]
    public void No_append_means_no_flag()
    {
        var args = new ClaudeSessionOptions { WorkingDirectory = "." }.BuildArguments();

        Assert.DoesNotContain("--append-system-prompt-file", args);
    }

    [Theory]
    [InlineData(true, "--chrome", "--no-chrome")]
    [InlineData(false, "--no-chrome", "--chrome")]
    public void The_chrome_choice_rides_as_its_flag(bool chrome, string expected, string absent)
    {
        var args = new ClaudeSessionOptions { WorkingDirectory = ".", Chrome = chrome }.BuildArguments();

        Assert.Contains(expected, args);
        Assert.DoesNotContain(absent, args);
    }

    [Fact]
    public void No_chrome_choice_leaves_the_cli_setting_alone()
    {
        var args = new ClaudeSessionOptions { WorkingDirectory = "." }.BuildArguments();

        Assert.DoesNotContain("--chrome", args);
        Assert.DoesNotContain("--no-chrome", args);
    }
}
