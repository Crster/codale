using Codale.Core.Agents;
using Codale.Core.Helper;

namespace Codale.Core.Tests;

public sealed class AutoPlanningTests
{
    [Theory]
    [InlineData("plan the migration")]
    [InlineData("can you draft an implementation plan for the signup flow?")]
    [InlineData("why does the build fail? give me a plan first")]
    [InlineData("fix the router but do not edit yet; propose a plan first")]
    [InlineData("do not edit anything yet, propose a design for billing")]
    [InlineData("plan and implement the migration")]
    [InlineData("next let's plan the billing changes")]
    [InlineData("rewrite the entire application")]
    [InlineData("refactor the whole project to use hooks")]
    [InlineData("migrate the database across all services")]
    [InlineData("run a migration across all services")]
    [InlineData("migrate all functionality to the new project")]
    public void Explicit_planning_and_project_wide_structural_changes_use_plan(string text) =>
        Assert.Equal(RouteIntent.Plan, MessageRouting.RouteWithoutModel(text).Intent);

    [Theory]
    [InlineData("implement login form")]
    [InlineData("add user authentication")]
    [InlineData("build a complete authentication system with sessions, roles and tests")]
    [InlineData("add billing with subscriptions")]
    [InlineData("create a signup flow with email verification")]
    [InlineData("implement notifications")]
    [InlineData("build a timetable editor")]
    [InlineData("create a snake game")]
    [InlineData("make it better")]
    [InlineData("clean up the codebase")]
    [InlineData("add a migration script for the login table")]
    [InlineData("fix the migrations across all services")]
    [InlineData("fix the parser that failed to rewrite the whole project")]
    [InlineData("add a button to create a plan")]
    [InlineData("write a plan parser")]
    [InlineData("the plan is ready, implement it")]
    [InlineData("implement the approved plan")]
    [InlineData("implement the plan; do not change the database")]
    [InlineData("ok lets implement this feature")]
    [InlineData("build the project")]
    [InlineData("add a column to the database")]
    [InlineData("add a search box next to the filters")]
    [InlineData("add new toolbar in the milestone row for attaching note @a12cfa.png it will reflect as a comment with #Task as a reference anchor")]
    [InlineData("add a status column, fix the layout, update styles, remove the old icons, and write tests for the table")]
    public void Features_vague_changes_and_implementation_go_aheads_stay_in_the_main_chat(string text) =>
        Assert.Equal(RouteIntent.Act, MessageRouting.RouteWithoutModel(text).Intent);

    [Fact]
    public void Planning_instructions_expose_missing_requirements_and_are_hidden_on_replay()
    {
        var turn = new UserTurn("add sharing") { PlanOnly = true, ContextPrefix = SessionBriefing.ContextBlock("reference") };
        Assert.Contains(UserTurn.PlanInstruction, turn.ProviderText);
        Assert.Contains("Do not invent requirements", turn.ProviderText);
        Assert.Contains("wait for their approval", turn.ProviderText);
        Assert.Equal("add sharing", UserTurn.StripHostInstructions(turn.ProviderText));
        Assert.StartsWith(UserTurn.AskInstruction, new UserTurn("why?") { PlanOnly = true, AskOnly = true }.ProviderText);
    }
}
