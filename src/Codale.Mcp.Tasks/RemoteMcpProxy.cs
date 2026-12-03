using System.Text.Json;

using Codale.Core.Projects;
using Codale.Settings;

using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Codale.Mcp.Tasks;

internal static class RemoteMcpProxy
{
    public static async Task<int> RunAsync(Guid connection)
    {
        try
        {
            using var database = new ApplicationDatabase(CodalePaths.DataRoot);
            var server = new AgentExtensionSettings(database).Servers.FirstOrDefault(s => s.Enabled && s.OAuthConnection == connection);
            if (server is null)
            {
                Console.Error.WriteLine("This MCP connection is disabled or has been replaced in Codale Settings.");
                return 1;
            }

            await using var transport = RemoteMcpConnection.CreateTransport(server, database);
            await using var session = await transport.ConnectAsync();
            using var lifetime = new CancellationTokenSource();
            var input = ForwardInputAsync(session, lifetime.Token);
            var output = ForwardOutputAsync(session, lifetime.Token);
            try
            {
                await await Task.WhenAny(input, output);
            }
            finally
            {
                await lifetime.CancelAsync();
            }

            return 0;
        }
        catch (Exception)
        {
            Console.Error.WriteLine("Could not reach the remote MCP server. Check the connection or sign in again in Codale Settings.");
            return 1;
        }
    }

    private static async Task ForwardInputAsync(ITransport session, CancellationToken ct)
    {
        // Keep reading while a tool runs. The peer can send a cancellation or reply to
        // a server-initiated request before the original call completes.
        var pending = new List<Task>();
        using var reader = new StreamReader(Console.OpenStandardInput());
        var nextLine = reader.ReadLineAsync(ct).AsTask();
        while (true)
        {
            await Task.WhenAny(pending.Append(nextLine));
            for (var i = pending.Count - 1; i >= 0; i--)
            {
                if (!pending[i].IsCompleted) continue;
                await pending[i];
                pending.RemoveAt(i);
            }

            if (!nextLine.IsCompleted) continue;
            if (await nextLine is not { } line) return;
            if (JsonSerializer.Deserialize<JsonRpcMessage>(line, McpJsonUtilities.DefaultOptions) is { } message)
                pending.Add(session.SendMessageAsync(message, ct));
            nextLine = reader.ReadLineAsync(ct).AsTask();
        }
    }

    private static async Task ForwardOutputAsync(ITransport session, CancellationToken ct)
    {
        await foreach (var message in session.MessageReader.ReadAllAsync(ct))
        {
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(message, McpJsonUtilities.DefaultOptions));
            await Console.Out.FlushAsync(ct);
        }
    }
}
