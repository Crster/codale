using Codale.Agents.Codex;

namespace Codale.Agents.Tests;

/// <summary>Pins the spawn arguments that keep the Workforce manager's Codex free of tools.</summary>
public sealed class CodexManagerArgumentsTests
{
    private static List<string> Arguments(WorkforceSessionAccess access) =>
        [.. new CodexSessionOptions { WorkingDirectory = ".", WorkforceAccess = access }.BuildArguments()];

    [Fact]
    public void The_manager_cannot_spawn_subagents_even_when_the_model_selects_them()
    {
        var args = Arguments(WorkforceSessionAccess.Manager);

        // Feature flags alone lose to a model catalog that picks multi-agent v2.
        Assert.Contains("agents.enabled=false", args);
        Assert.Contains("features.multi_agent_v2=false", args);
        Assert.Contains("features.sleep_tool=false", args);
    }

    [Fact]
    public void Specialists_keep_their_subagents()
    {
        Assert.DoesNotContain("agents.enabled=false", Arguments(WorkforceSessionAccess.Specialist));
    }

    [Fact]
    public void The_manager_is_not_told_its_own_sandbox_is_read_only()
    {
        // Codex's sandbox note made the manager report "the workspace is read-only" instead of delegating the change.
        Assert.Contains("include_permissions_instructions=false", Arguments(WorkforceSessionAccess.Manager));
        Assert.DoesNotContain("include_permissions_instructions=false", Arguments(WorkforceSessionAccess.Specialist));
        Assert.Contains("every specialist has full read and write access", Workforce.WorkforceRole.Manager.Instructions);
    }
}
