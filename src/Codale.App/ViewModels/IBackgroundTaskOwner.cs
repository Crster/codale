namespace Codale.App.ViewModels;

/// <summary>
/// Whoever lists the hidden terminals an agent opened through Codale's task tools (run_in_terminal, run_command):
/// a chat, or a Multi Agent specialist. It starts the terminal and tracks it as a background task the user can stop.
/// </summary>
public interface IBackgroundTaskOwner
{
    /// <summary>Starts a hidden terminal an agent opened and lists it as a running task.</summary>
    void StartBackgroundTerminal(TerminalViewModel terminal);
}
