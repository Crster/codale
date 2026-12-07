using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace Codale.Mcp.Computer;

/// <summary>What Codale said about the chat this server works for.</summary>
internal sealed record AppState(int Turn, bool Busy, bool Minimized);

/// <summary>
/// The line back to the Codale chat that started this server (CODALE_TASKS_PIPE / CODALE_TASKS_TOKEN, the
/// same pipe the workspace servers use). Through it the server asks Codale to step out of the way before
/// it acts (minimize itself; it comes back when the turn ends) and passes on the pill's Stop button.
/// Without the variables (a CLI started outside Codale) every call answers null and the server falls
/// back to refusing input aimed at Codale.
/// </summary>
internal sealed class AppLink(string? pipe, string? token)
{
    public static AppLink FromEnvironment() =>
        new(Environment.GetEnvironmentVariable("CODALE_TASKS_PIPE"), Environment.GetEnvironmentVariable("CODALE_TASKS_TOKEN"));

    public bool Connected => pipe is { Length: > 0 } && token is { Length: > 0 };

    /// <summary>Asks Codale to minimize its windows for this turn (once per turn); the chat's turn number and whether it is running.</summary>
    public AppState? Begin() => Call("begin", TimeSpan.FromSeconds(4));

    /// <summary>The chat's turn number and whether it is running, without changing anything.</summary>
    public AppState? Status() => Call("status", TimeSpan.FromSeconds(2));

    /// <summary>The user pressed Stop on the pill: Codale ends the turn and comes back.</summary>
    public AppState? Stop() => Call("stop", TimeSpan.FromSeconds(4));

    private AppState? Call(string action, TimeSpan timeout)
    {
        if (!Connected) return null;
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            using var client = new NamedPipeClientStream(".", pipe!, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            client.ConnectAsync(cts.Token).GetAwaiter().GetResult();
            using var reader = new StreamReader(client, new UTF8Encoding(false));
            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
            var request = new JsonObject { ["op"] = "computer", ["action"] = action, ["token"] = token };
            writer.WriteLineAsync(request.ToJsonString().AsMemory(), cts.Token).GetAwaiter().GetResult();
            var line = reader.ReadLineAsync(cts.Token).AsTask().GetAwaiter().GetResult();
            if (line is null || JsonNode.Parse(line) is not JsonObject answer || answer["ok"]?.GetValue<bool>() != true) return null;
            return new AppState(answer["turn"]?.GetValue<int>() ?? 0, answer["busy"]?.GetValue<bool>() ?? false, answer["minimized"]?.GetValue<bool>() ?? false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or TimeoutException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
