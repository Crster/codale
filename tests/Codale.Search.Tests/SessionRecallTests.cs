using Codale.Db;

namespace Codale.Search.Tests;

public sealed class SessionRecallTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("codale-recall-").FullName;
    private string Root => Directory.CreateDirectory(Path.Combine(_temp, "repo")).FullName;

    public void Dispose()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try { Directory.Delete(_temp, recursive: true); return; }
            catch (IOException) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) { Thread.Sleep(100); }
        }
    }

    private static ProjectKnowledgeIndex.TurnFile[] Files(params string[] paths) => [.. paths.Select(p => new ProjectKnowledgeIndex.TurnFile(p, true))];

    [Fact]
    public void A_strong_turn_is_returned_with_the_terms_it_matched()
    {
        var root = Root;
        using var db = new CodaleDatabase(Path.Combine(_temp, "index"));
        using var index = new ProjectKnowledgeIndex(db);
        index.RecordTurnTopic("chat-a", "turn-1", root, "Make the retry policy back off after a timeout", Files("src/RetryPolicy.cs"));
        index.RecordTurnTopic("chat-b", "turn-1", root, "Update the privacy policy page layout", Files("src/PrivacyPage.cs"));
        index.RecordTurnTopic("chat-c", "turn-1", root, "Rename the toolbar buttons", Files("src/Toolbar.cs"));

        var found = index.RecallSessions(root, "retry policy timeout", 2);

        var turn = Assert.Single(found);
        Assert.Equal("chat-a", turn.Session);
        Assert.Equal(["retry", "policy", "timeout"], turn.Matched);
    }

    [Fact]
    public void A_turn_sharing_one_common_word_is_left_out()
    {
        var root = Root;
        using var db = new CodaleDatabase(Path.Combine(_temp, "index"));
        using var index = new ProjectKnowledgeIndex(db);
        index.RecordTurnTopic("chat-a", "turn-1", root, "Show the memory search results as a list", Files("src/MemoryPanel.cs"));
        index.RecordTurnTopic("chat-b", "turn-1", root, "Search the docs for the release notes", Files("src/ReleaseNotes.cs"));

        var found = index.RecallSessions(root, "memory search ranking", 2);

        Assert.Equal(["chat-a"], found.Select(t => t.Session));
        Assert.Empty(index.RecallSessions(root, "translate this paragraph into French", 2));
    }

    [Fact]
    public void Only_the_best_turn_of_each_session_is_returned()
    {
        var root = Root;
        using var db = new CodaleDatabase(Path.Combine(_temp, "index"));
        using var index = new ProjectKnowledgeIndex(db);
        index.RecordTurnTopic("chat-a", "turn-1", root, "Add a retry policy for agent requests", Files("src/RetryPolicy.cs"));
        index.RecordTurnTopic("chat-a", "turn-2", root, "Tune the retry policy delays", Files("src/RetryPolicy.cs"));
        index.RecordTurnTopic("chat-b", "turn-1", root, "Document the retry policy", Files("src/RetryDocs.cs"));

        var found = index.RecallSessions(root, "retry policy", 2);

        Assert.Equal(2, found.Count);
        Assert.Equal(["chat-a", "chat-b"], found.Select(t => t.Session).Order());
    }
}
