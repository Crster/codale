using Codale.Core.Helper;

namespace Codale.Core.Tests;

public sealed class MessageRoutingTests
{
    [Theory]
    [InlineData("what does SendCoreAsync do")]
    [InlineData("how do I run the tests?")]
    [InlineData("how do I add and remove items?")]
    [InlineData("why does the terminal flicker?")]
    [InlineData("why did you change that?")]
    [InlineData("yes, why is it broken?")]
    [InlineData("can you explain the todo flow?")]
    [InlineData("is the login page accessible?")]
    [InlineData("does Codale support login?")]
    [InlineData("I want to know whether login is supported")]
    [InlineData("show me how the router works")]
    [InlineData("review the parser")]
    [InlineData("compare migration approaches")]
    [InlineData("investigate the crash, no edits yet")]
    [InlineData("explain how to add caching, do not change anything")]
    [InlineData("explain why rewrite is failing across all services")]
    [InlineData("how would we migrate the whole project?")]
    [InlineData("can you explain the build error?\n```text\nFix the config\n```")]
    public void Clear_information_requests_use_ask(string text) =>
        Assert.Equal(RouteIntent.Ask, MessageRouting.RouteWithoutModel(text).Intent);

    [Theory]
    [InlineData("why?")]
    [InlineData("what about dark mode?")]
    [InlineData("how about the mobile layout?")]
    [InlineData("why not add caching?")]
    [InlineData("could you take care of this?")]
    [InlineData("could you do a quick cleanup?")]
    [InlineData("can you check the failing test?")]
    [InlineData("can you please fix the login redirect?")]
    [InlineData("can we implement login page")]
    [InlineData("this wide spacing is annoying. can we redesign it?")]
    [InlineData("the login page needs work?")]
    [InlineData("yes go ahead")]
    [InlineData("why is the panel slow? speed it up")]
    [InlineData("why is the panel slow? I want it fixed")]
    [InlineData("would it be possible to add a panel?")]
    [InlineData("why is login broken, fix it")]
    [InlineData("why does the terminal flicker, and can you fix the rendering?")]
    [InlineData("why is the panel slow and fix it?")]
    [InlineData("explain this\nthen implement it")]
    [InlineData("review this function for bugs\n- fix the result handling")]
    [InlineData("I want the center panel to fill the window")]
    [InlineData("Handoff: the settings page is half done.\nNext steps:\n- wire the Save button\n- add validation\nAny questions?")]
    public void Ambiguous_questions_and_requests_for_work_stay_in_the_main_chat(string text) =>
        Assert.Equal(RouteIntent.Act, MessageRouting.RouteWithoutModel(text).Intent);

    [Fact]
    public void Local_routing_preserves_the_original_message()
    {
        const string message = "  fix the router \r\n[Image #1]";
        var result = MessageRouting.RouteWithoutModel(message);
        Assert.Equal(message, result.Text);
        Assert.Equal(RouteIntent.Act, result.Intent);
        Assert.False(result.NewTopic);
    }
}
