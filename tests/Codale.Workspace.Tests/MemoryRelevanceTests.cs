namespace Codale.Workspace.Tests;

/// <summary>
/// A fixture eval for memory recall: realistic notes (this repository's own, plus build, test, database and UI
/// conventions) and prompts as a user or agent writes them. Each positive case must rank its note first; extra loosely
/// related notes are tolerated. Off-topic and workflow-only prompts must recall nothing.
/// </summary>
public sealed class MemoryRelevanceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "codale-memory-eval-" + Guid.NewGuid().ToString("N"));
    private readonly MemoryStore _memory;

    private const string SessionPrompt =
        "Improve the memory search result. test and verify. the goal is it should return correct and meaningful context based on the " +
        "user prompt can really help in retrieving rich context for the agent to use.";

    public MemoryRelevanceTests()
    {
        _memory = new MemoryStore(_directory);
        Save("Memory Search prioritizes saved notes", "Memory Search returns matching saved notes first. Search indexed previous chats only when no saved note matches the query.", "preference");
        Save("Chat summaries are on demand", "Use the chat Summarize action for on-demand summaries. Typing should not launch indexing or summaries. Index only Git-tracked files in Git workspaces and support ordinary file indexing in non-Git workspaces.", "preference");
        Save("Immediate loading on account switches", "Show loading immediately when the user selects a different agent account, with no intentional delay. Applies to the conversation’s account and usage rail.", "account", "usage", "UI");
        Save("Auto mode question routing", "In Auto mode, use Ask for information-seeking questions, including yes-or-no questions as well as what, when, where and how. Treat polite implementation requests such as 'can we add a login page' as work. Treat questions that follow an implementation as follow-up work rather than Ask.", "auto mode", "routing");
        Save("Composer model selector display", "Show the actual model ID and reasoning effort in the composer model selector tooltip only. Keep the tier name on the button.", "preference");
        Save("Build command", "Build with dotnet build Codale.slnx from the repo root. Release builds use -c Release.", "build");
        Save("Test command", "Run dotnet test on a single test project with --filter to keep runs fast; the full suite takes several minutes.", "test");
        Save("Workspace database location", "Workspace data (memory, config, history) lives in the Codale data folder under LOCALAPPDATA, never in the repo. One process opens the database at a time.", "db");
        Save("Compact spacing in panels", "The user prefers compact spacing and small fonts in side panels and toolbars.", "ui", "preference");
        Save("Dev servers run in terminal tabs", "Run dev servers and watchers in a Codale terminal tab via run_in_terminal so the user can watch the output.");
        Save("Retry policy for agent requests", "Retry a failed agent request once after a transient timeout; do not retry rate-limit errors.");
        Save("Theme colors come from resources", "Use the theme brushes from App.axaml resources; never hard-code colors in views.", "ui");
    }

    private void Save(string title, string text, params string[] tags) => _memory.Save(title, text, tags);

    public void Dispose()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
                return;
            }
            catch (IOException) { Thread.Sleep(100); }
        }
    }

    [Theory]
    [InlineData(SessionPrompt, "memory-search-prioritizes-saved-notes")]
    [InlineData("memory search", "memory-search-prioritizes-saved-notes")]
    [InlineData("account switch loading spinner", "immediate-loading-on-account-switches")]
    [InlineData("should typing start indexing?", "chat-summaries-are-on-demand")]
    [InlineData("summaries", "chat-summaries-are-on-demand")]
    [InlineData("builds", "build-command")]
    [InlineData("how do I build the solution in release", "build-command")]
    [InlineData("dotnet test filter", "test-command")]
    [InlineData("retry policy", "retry-policy-for-agent-requests")]
    [InlineData("where is the workspace database stored", "workspace-database-location")]
    [InlineData("can I hard-code a color in this view?", "theme-colors-come-from-resources")]
    [InlineData("route yes-or-no questions in auto mode", "auto-mode-question-routing")]
    [InlineData("show the model id in the selector tooltip", "composer-model-selector-display")]
    [InlineData("start the vite dev server", "dev-servers-run-in-terminal-tabs")]
    [InlineData("tighter panel spacing", "compact-spacing-in-panels")]
    public void The_right_note_ranks_first(string prompt, string expected)
    {
        var found = _memory.Search(prompt, 3);
        Assert.True(found.Count > 0, $"Nothing recalled for \"{prompt}\".");
        Assert.Equal(expected, found[0].Id);
    }

    [Theory]
    [InlineData("translate this paragraph into French")]
    [InlineData("commit all changes")]
    [InlineData("continue")]
    [InlineData("continue in full permission mode")]
    [InlineData("what's the weather like today")]
    [InlineData("please")]
    public void Off_topic_and_workflow_prompts_recall_nothing(string prompt) =>
        Assert.Empty(_memory.Search(prompt, 3));

    [Fact]
    public void A_long_prompt_does_not_recall_notes_sharing_only_common_words()
    {
        // These notes share only "user" and "agent" with the prompt; they were recalled before relevance had a bar.
        var found = _memory.Search(SessionPrompt, 3).Select(n => n.Id).ToArray();
        Assert.DoesNotContain("immediate-loading-on-account-switches", found);
        Assert.DoesNotContain("chat-summaries-are-on-demand", found);
        Assert.DoesNotContain("retry-policy-for-agent-requests", found);
        Assert.DoesNotContain("test-command", found);
    }

    [Fact]
    public void A_partial_word_does_not_match_a_different_word()
    {
        // "context" once matched "control" through a shared four-letter start.
        _memory.Save("Control flow", "Prefer early returns over nested control flow.");
        Assert.Empty(_memory.Search("context", 3));
    }

    [Fact]
    public void A_title_match_outranks_the_same_words_in_a_body()
    {
        _memory.Save("Logging", "Logs go to the session folder; the release build keeps warnings only.");
        var found = _memory.Search("release build", 3);
        Assert.Equal("build-command", found[0].Id);
    }
}
