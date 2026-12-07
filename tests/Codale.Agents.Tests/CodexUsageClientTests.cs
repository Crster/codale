using System.Text.Json;

using Codale.Agents.Codex;

namespace Codale.Agents.Tests;

/// <summary>Pins the mapping from the ChatGPT backend's wham/usage reply onto the status snapshot.</summary>
public sealed class CodexUsageClientTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Windows_map_by_length_to_five_hour_and_week()
    {
        var limits = CodexUsageClient.Parse(Parse("""
            {"plan_type":"plus","rate_limit":{
              "primary_window":{"used_percent":31,"limit_window_seconds":18000,"reset_at":1765100000},
              "secondary_window":{"used_percent":64,"limit_window_seconds":604800,"reset_at":1765500000}}}
            """));

        Assert.NotNull(limits);
        Assert.Equal(0.31, limits.Value.FiveHourUtilization!.Value, 3);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1765100000), limits.Value.FiveHourResetsAt);
        Assert.Equal(0.64, limits.Value.SevenDayUtilization!.Value, 3);
        Assert.Equal(10080, limits.Value.LongWindowMins);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"rate_limit":null}""")]
    [InlineData("""{"rate_limit":{"primary_window":null}}""")]
    public void A_reply_without_windows_reads_as_nothing(string json) =>
        Assert.Null(CodexUsageClient.Parse(Parse(json)));
}
