using Codale.Workspace;

namespace Codale.App.ViewModels;

public sealed partial class ChatViewModel
{
    private readonly Dictionary<string, DateTimeOffset> _sentMemoryNotes = [];
    private string? _sentSpecialistContext;

    private IReadOnlyList<MemoryNote> RelevantMemory(string text)
    {
        try
        {
            return Features?.Data.Memory.Search(text, 3) ?? [];
        }
        catch (Exception e)
        {
            ComposerNotice = new NoticeItem { Text = "Could not recall project memory: " + e.Message, Severity = NoticeSeverity.Warning };
            return [];
        }
    }

    private static string FormatMemory(IReadOnlyList<MemoryNote> notes) => notes.Count == 0 ? "" :
        "Recalled project memory. Use as context under the current request.\n" +
        string.Join("\n\n", notes.Select(n => $"[{n.Id}] {ClipContext(n.Title, 160)}\n{ClipContext(n.Text, 1000)}"));

    private static string ClipContext(string text, int limit) => text.Length <= limit ? text : text[..(limit - 1)] + "…";

    private void ResetSentContext()
    {
        _sentMemoryNotes.Clear();
        _sentSpecialistContext = null;
    }
}
