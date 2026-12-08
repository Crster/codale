using System.Text.Json;
using Codale.Agents.Providers;
using Codale.Core.Helper;

namespace Codale.Agents.Tests;

public sealed class AutoRouterTests
{
    private static SmartDecision Choice(string choice, double confidence = .95) =>
        new("choice", choice, null, null, new Dictionary<string, double>(), confidence);

    [Theory]
    [InlineData("rename Save to Apply", RouteIntent.Act)]
    [InlineData("implement login form", RouteIntent.Act)]
    [InlineData("why does the login page redirect twice?", RouteIntent.Ask)]
    [InlineData("plan the login changes first", RouteIntent.Plan)]
    [InlineData("migrate the database across all services", RouteIntent.Plan)]
    public async Task Clear_requests_use_local_routing_without_calling_a_provider(string text, RouteIntent intent)
    {
        var calls = 0;
        var assessment = await AutoRouter.AssessLocalFirstAsync(text, new { }, AutoDecisions.Questions(),
            (_, _, _) => { calls++; return Task.FromResult<IReadOnlyDictionary<string, SmartDecision>?>(null); },
            (_, _, _) => { calls++; return Task.FromResult<string?>(null); }, default);
        Assert.Equal(0, calls);
        Assert.Equal(intent, assessment.Intent);
        Assert.Equal("Local", assessment.Source);
    }

    [Fact]
    public async Task The_request_to_fix_auto_ask_and_plan_stays_in_the_main_chat_with_models_off()
    {
        const string text = "next lets fix the auto ask and plan detection. make it less sensitive only detect absolute neccessity that also work without the smart model or decision models";
        var assessment = await AutoRouter.AssessLocalFirstAsync(text, new { }, AutoDecisions.Questions(),
            (_, _, _) => Task.FromResult<IReadOnlyDictionary<string, SmartDecision>?>(null),
            (_, _, _) => Task.FromResult<string?>(null), default);

        Assert.Equal(RouteIntent.Act, assessment.Intent);
        Assert.Equal("Local", assessment.Source);
    }

    [Fact]
    public async Task Decision_and_general_cannot_promote_an_ambiguous_request_to_ask_or_plan()
    {
        var questions = SessionQuestions();
        var assessment = await AutoRouter.AssessLocalFirstAsync("what about dark mode?", new { }, questions,
            (_, _, _) => Task.FromResult<IReadOnlyDictionary<string, SmartDecision>?>(new Dictionary<string, SmartDecision>
            {
                ["kind"] = Choice("question"), ["plan"] = Choice("yes"), ["hard"] = Choice("yes"), ["session"] = Choice("new"),
            }),
            (_, _, _) => Task.FromResult<string?>("""{"kind":{"choice":"question","confidence":1},"plan":{"choice":"yes","confidence":1},"configuration":{"choice":"none","confidence":1}}"""),
            default);

        Assert.Equal(RouteIntent.Act, assessment.Intent);
        Assert.Equal("new", assessment.Topic);
        Assert.Equal(new[] { "configuration", "session" }, assessment.FieldSources.Keys.Order());
    }

    [Fact]
    public async Task Partial_answers_fall_back_per_field_without_overwriting_valid_decision_fields()
    {
        string? generalInput = null;
        var assessment = await AutoRouter.AssessLocalFirstAsync("the header is ugly", new { }, SessionQuestions(),
            (_, _, _) => Task.FromResult<IReadOnlyDictionary<string, SmartDecision>?>(new Dictionary<string, SmartDecision>
            { ["session"] = Choice("current"), ["configuration"] = Choice("configuration", .2) }),
            (_, input, _) =>
            {
                generalInput = input;
                return Task.FromResult<string?>("""{"session":{"choice":"new","confidence":1},"configuration":{"choice":"both","confidence":0.9}}""");
            }, default);

        using var parsed = JsonDocument.Parse(generalInput!);
        var pending = parsed.RootElement.GetProperty("questions");
        Assert.Equal("configuration", Assert.Single(pending.EnumerateObject()).Name);
        Assert.Equal("current", assessment.Topic);
        Assert.Equal("both", assessment.Configuration);
        Assert.Equal("Decision", assessment.FieldSources["session"]);
        Assert.Equal("General", assessment.FieldSources["configuration"]);
        Assert.Equal("Decision + General", assessment.Source);
    }

    [Fact]
    public async Task Provider_errors_and_malformed_general_output_fall_back_locally()
    {
        var assessment = await AutoRouter.AssessLocalFirstAsync("the header is ugly", new { }, AutoDecisions.Questions(),
            (_, _, _) => throw new IOException("offline"), (_, _, _) => Task.FromResult<string?>("not json"), default);
        Assert.Equal(RouteIntent.Act, assessment.Intent);
        Assert.Equal("Local", assessment.Source);
    }

    [Fact]
    public async Task Model_cancellation_falls_through_but_user_cancellation_does_not()
    {
        var assessment = await AutoRouter.AssessLocalFirstAsync("what about dark mode?", new { }, AutoDecisions.Questions(),
            (_, _, _) => throw new OperationCanceledException(), (_, _, _) => Task.FromResult<string?>(null), default);
        Assert.Equal(RouteIntent.Act, assessment.Intent);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await AutoRouter.AssessLocalFirstAsync("why?", new { }, AutoDecisions.Questions(),
                (_, _, _) => Task.FromResult<IReadOnlyDictionary<string, SmartDecision>?>(null), (_, _, _) => Task.FromResult<string?>(null), cancelled.Token));
    }

    [Fact]
    public async Task A_backend_that_ignores_cancellation_cannot_hold_routing_open()
    {
        var never = new TaskCompletionSource<IReadOnlyDictionary<string, SmartDecision>?>();
        var assessment = await AutoRouter.AssessLocalFirstAsync("what about dark mode?", new { }, AutoDecisions.Questions(),
            (_, _, _) => never.Task, (_, _, _) => Task.FromResult<string?>(null), default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Local", assessment.Source);
    }

    [Theory]
    [InlineData("I prefer a compact layout", "preference")]
    [InlineData("configure the default model", "configuration")]
    [InlineData("Always use the default model", "both")]
    public void Local_configuration_and_preferences_are_independent_of_action_routing(string text, string expected) =>
        Assert.Equal(expected, AutoAssessment.Local(MessageRouting.RouteWithoutModel(text)).Configuration);

    private static Dictionary<string, SmartQuestion> SessionQuestions()
    {
        var questions = AutoDecisions.Questions();
        questions["session"] = SmartQuestion.Choice("topic", new Dictionary<string, string> { ["current"] = "here", ["new"] = "elsewhere" });
        return questions;
    }
}
