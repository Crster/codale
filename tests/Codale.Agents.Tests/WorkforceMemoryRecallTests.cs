using Codale.Agents.Workforce;

namespace Codale.Agents.Tests;

public sealed class WorkforceMemoryRecallTests
{
    private static WorkforceMemoryNote Note(string title, string text, WorkforceMemoryScope scope = WorkforceMemoryScope.Project) =>
        new(title, "junior", title, text, "shop", DateTimeOffset.Now) { Scope = scope };

    [Fact]
    public void Only_notes_that_match_the_task_are_kept_most_relevant_first()
    {
        var notes = new[]
        {
            Note("Lunch", "Lunch is at noon."),
            Note("Checkout layout", "The checkout page keeps the pay button on the right."),
            Note("Checkout", "Checkout tests use the sandbox gateway.", WorkforceMemoryScope.Global),
        };

        var kept = WorkforceProtocol.RelevantNotes(notes, "Move the checkout button", 3, 3000);

        Assert.Equal(["Checkout layout", "Checkout"], kept.Select(n => n.Title));
    }

    [Fact]
    public void At_most_three_notes_and_whole_entries_within_the_character_budget()
    {
        var notes = Enumerable.Range(1, 6).Select(i => Note("Checkout " + i, "checkout " + new string('x', 20))).ToArray();
        Assert.Equal(3, WorkforceProtocol.RelevantNotes(notes, "checkout", 3, 3000).Count);

        var big = new[]
        {
            Note("Checkout big", "checkout " + new string('y', 2900)),
            Note("Checkout small", "checkout short"),
        };
        var kept = WorkforceProtocol.RelevantNotes(big, "checkout", 3, 600);
        Assert.Equal(["Checkout small"], kept.Select(n => n.Title));
    }

    [Fact]
    public void Nothing_matching_gives_no_notes()
    {
        Assert.Empty(WorkforceProtocol.RelevantNotes([Note("Lunch", "noon")], "checkout button", 3, 3000));
    }
}
