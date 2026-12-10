using Codale.Agents.Workforce;
using Codale.Core.Agents;

namespace Codale.Agents.Tests;

public sealed class WorkforceShellGuardTests
{
    [Fact]
    public void The_background_shell_guard_refusal_does_not_block_a_specialist()
    {
        var denied = new PermissionDenied { ToolName = "Bash", ReasonType = "hook", Reason = BackgroundTaskDetector.BackgroundBlockedMessage };

        Assert.True(WorkforceAgent.IsShellGuardRefusal(denied));
    }

    [Fact]
    public void Other_refusals_still_block()
    {
        Assert.False(WorkforceAgent.IsShellGuardRefusal(new PermissionDenied { ToolName = "Bash", Reason = "Denied by policy" }));
        Assert.False(WorkforceAgent.IsShellGuardRefusal(new PermissionDenied { ToolName = "Write", Reason = BackgroundTaskDetector.BackgroundBlockedMessage }));
    }
}
