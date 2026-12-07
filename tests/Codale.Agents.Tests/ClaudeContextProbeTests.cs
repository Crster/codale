using Codale.Agents.Claude;

namespace Codale.Agents.Tests;

public sealed class ClaudeContextProbeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codale-claude-probe-" + Guid.NewGuid().ToString("N"));

    public ClaudeContextProbeTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Reads_only_the_requested_terminals_report()
    {
        var path = Path.Combine(_root, "current.json");
        File.WriteAllText(Path.Combine(_root, "other.json"), """{"tokens":150102,"window":200000}""");
        Assert.Null(ClaudeContextProbe.Read(path));

        File.WriteAllText(path, """{"tokens":150102,"window":1000000}""");
        Assert.Equal(new ClaudeContextReading(150102, 1000000), ClaudeContextProbe.Read(path));

        File.WriteAllText(path, """{"tokens":0,"window":200000}""");
        Assert.Equal(new ClaudeContextReading(0, 200000), ClaudeContextProbe.Read(path));
    }

    [Fact]
    public void Reads_the_rate_limits_the_status_line_passed_on()
    {
        var path = Path.Combine(_root, "current.json");
        File.WriteAllText(path, """
            {"tokens":93341,"window":1000000,"limits":{
              "five_hour":{"used_percentage":28,"resets_at":1765100000},
              "seven_day":{"used_percentage":34.5,"resets_at":1765500000}}}
            """);

        var limits = ClaudeContextProbe.Read(path)?.Limits;

        Assert.NotNull(limits);
        Assert.Equal(0.28, limits.Value.FiveHourUtilization!.Value, 3);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1765100000), limits.Value.FiveHourResetsAt);
        Assert.Equal(0.345, limits.Value.SevenDayUtilization!.Value, 3);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1765500000), limits.Value.SevenDayResetsAt);
    }

    [Fact]
    public void Status_line_command_writes_the_current_context_and_limits()
    {
        var path = Path.Combine(_root, "report.json");
        var command = ClaudeContextProbe.StatusLineCommand(path);
        var space = command.IndexOf(' ');
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(command[..space], command[(space + 1)..])
        {
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        process.StandardInput.Write("""
            {"context_window":{"total_input_tokens":900000,"total_output_tokens":50000,"context_window_size":1000000,
              "current_usage":{"input_tokens":10,"cache_creation_input_tokens":1000,"cache_read_input_tokens":90000,"output_tokens":2331}},
             "rate_limits":{"five_hour":{"used_percentage":28,"resets_at":1765100000}}}
            """);
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(30_000));

        var reading = ClaudeContextProbe.Read(path);

        Assert.Equal(93341, reading?.Tokens);
        Assert.Equal(1000000, reading?.ContextWindow);
        Assert.Equal(0.28, reading?.Limits?.FiveHourUtilization ?? 0, 3);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"tokens\":100}")]
    public void Incomplete_readings_do_not_supply_a_limit(string json)
    {
        var path = Path.Combine(_root, "current.json");
        File.WriteAllText(path, json);
        Assert.Null(ClaudeContextProbe.Read(path));
    }
}
