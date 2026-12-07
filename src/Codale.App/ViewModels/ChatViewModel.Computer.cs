using System.Text.Json.Nodes;

using Codale.App.Services;
using Codale.Core.Agents;

namespace Codale.App.ViewModels;

/// <summary>
/// The chat's side of Computer Use: Codale minimizes itself before the agent's first action on the PC in a
/// turn (so clicks and keys never land in Codale) and comes back when the turn ends; the Stop button on
/// the server's activity pill ends the turn.
/// </summary>
public sealed partial class ChatViewModel
{
    private int _computerTurn;
    private int _computerMinimizedTurn = -1;
    private IReadOnlyList<nint> _computerMinimized = [];

    /// <summary>Gives the computer server this chat's pipe, so it can ask Codale to step aside and pass on Stop.</summary>
    private IReadOnlyList<McpServerSpec> WithComputerControl(IReadOnlyList<McpServerSpec> servers)
    {
        if (!servers.Any(s => s.Name == McpServerSettings.ComputerName) || EnsureTaskHost() is not { } host)
        {
            return servers;
        }

        return [.. servers.Select(server => server.Name == McpServerSettings.ComputerName
            ? server with
            {
                Env = new Dictionary<string, string>(server.Env ?? new Dictionary<string, string>())
                {
                    ["CODALE_TASKS_PIPE"] = host.Pipe,
                    ["CODALE_TASKS_TOKEN"] = host.Token,
                },
            } : server)];
    }

    /// <summary>A new turn starts a new round of stepping aside; the end of one brings Codale back.</summary>
    private void OnComputerTurn(bool busy)
    {
        if (busy)
        {
            _computerTurn++;
            return;
        }

        RestoreAfterComputerUse();
    }

    private void RestoreAfterComputerUse()
    {
        if (_computerMinimized.Count == 0) return;
        var windows = _computerMinimized;
        _computerMinimized = [];
        CodaleWindows.Restore(windows);
    }

    /// <summary>Handles a request from the computer server, on the UI thread.</summary>
    private Task<JsonObject> HandleComputerRequestAsync(string action)
    {
        var done = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    done.TrySetResult(await ComputerRequestOnUiAsync(action));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    done.TrySetException(ex);
                }
            }))
        {
            done.TrySetResult(new JsonObject { ["turn"] = _computerTurn, ["busy"] = false });
        }

        return done.Task;
    }

    private async Task<JsonObject> ComputerRequestOnUiAsync(string action)
    {
        var minimized = false;
        switch (action)
        {
            case "begin":
                // Once per turn in the panel; a CLI in a terminal has no turns, so there it steps aside whenever Codale is showing.
                if ((_computerMinimizedTurn != _computerTurn || !IsBusy) && CodaleWindows.Shown().Count > 0)
                {
                    var now = CodaleWindows.MinimizeAll();
                    _computerMinimized = [.. _computerMinimized, .. now.Where(h => !_computerMinimized.Contains(h))];
                    minimized = now.Count > 0;
                }

                _computerMinimizedTurn = _computerTurn;
                break;

            case "stop":
                if (IsBusy)
                {
                    await InterruptAsync();
                }

                RestoreAfterComputerUse();
                Add(new NoticeItem { Text = "You stopped Computer Use from the activity pill." });
                break;
        }

        return new JsonObject { ["turn"] = _computerTurn, ["busy"] = IsBusy, ["minimized"] = minimized };
    }
}
