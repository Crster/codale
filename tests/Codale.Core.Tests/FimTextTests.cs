using Codale.Core.Text;

namespace Codale.Core.Tests;

public sealed class FimTextTests
{
    [Theory]
    [InlineData("foo(bar);", ");", "foo(bar")]
    [InlineData("items.Count)", ")", "items.Count")]
    [InlineData("a + b", "b);", "a + b")]
    [InlineData("return value;\nnext line", "", "return value;")]
    [InlineData("\nnext line", "", "next line")]
    [InlineData("   ", "", "")]
    [InlineData("x => x.Name", "", "x => x.Name")]
    [InlineData("u => u.Id == id, ct);", ", ct);\n}", "u => u.Id == id")]
    public void The_proposal_is_one_line_without_what_follows_the_caret(string raw, string suffix, string expected) =>
        Assert.Equal(expected, FimText.FirstLine(raw, suffix));

    [Fact]
    public void Leading_whitespace_is_dropped_when_the_caret_already_follows_whitespace()
    {
        Assert.Equal("var item = items[i];", FimText.FirstLine("    var item = items[i];", "\n}", "{\n    "));
        Assert.Equal("a + b", FimText.FirstLine(" a + b", ";", "int x = "));
        Assert.Equal(" + b", FimText.FirstLine(" + b", ";", "int x = a"));
    }

    [Fact]
    public void Only_the_rest_of_the_caret_line_counts_as_a_repeat()
    {
        Assert.Equal("Save()", FimText.FirstLine("Save()", "\n}"));
        Assert.Equal("Save(", FimText.FirstLine("Save()", ")\n}"));
    }

    [Theory]
    // Code after the caret on its line: only that line is finished, without what already follows it.
    [InlineData("deck);", "        var score = PlayRound(", ");\n", "deck")]
    [InlineData("deck);\n        return score;", "        var score = PlayRound(", ");\n", "deck")]
    [InlineData("\n        deck", "        var score = PlayRound(", ");\n", "")]
    [InlineData("                deck", "        var score = PlayRound(", ");\n", "deck")]
    public void Code_after_the_caret_limits_the_proposal_to_its_line(string raw, string prefix, string suffix, string expected) =>
        Assert.Equal(expected, FimText.Tidy(raw, prefix, suffix));

    [Theory]
    // The end of a line of code: no restatement of the caret's line, no indent leaked after a bracket, no repeat of what follows.
    [InlineData("best)\n{", "        if (score > ", "\n        {", "best)")]
    [InlineData("j = random.Next(i + 1);", "        var j = ", "\n", "random.Next(i + 1);")]
    [InlineData("                cards[j], cards[i]);", "        (cards[i], cards[j]) = (", "\n", "cards[j], cards[i]);")]
    [InlineData("Count<CURSOR>", "        var n = items.", "\n", "Count")]
    [InlineData(" + 1;", "        var n = x", "\n", " + 1;")]
    public void Line_ends_are_finished_without_repeats(string raw, string prefix, string suffix, string expected) =>
        Assert.Equal(expected, FimText.Tidy(raw, prefix, suffix));

    [Fact]
    public void The_end_of_a_header_line_gets_the_whole_block()
    {
        const string raw = "\n        {\n            best = score;\n            winner = player;\n        }";
        Assert.Equal(raw, FimText.Tidy(raw, "    {\n        if (score > best)", "\n        return winner;\n    }"));
    }

    [Fact]
    public void A_block_on_an_empty_line_stops_where_the_following_code_begins()
    {
        const string suffix = "\n        var score = 0;\n        return score;\n    }";
        var raw = "var deck = NewDeck(random);\n        Shuffle(deck);\n        var score = 0;\n        return score;\n    }";
        Assert.Equal("var deck = NewDeck(random);\n        Shuffle(deck);", FimText.Tidy(raw, "{\n        ", suffix));
    }

    [Fact]
    public void An_empty_line_gets_the_whole_block_with_the_caret_indent_once()
    {
        var raw = "\n        if (done)\n        {\n            break;\n        }";
        Assert.Equal("if (done)\n        {\n            break;\n        }", FimText.Tidy(raw, "    {\n        ", "\n    }"));
        var longBlock = string.Join("\n", Enumerable.Range(0, 40).Select(i => $"        Step{i}();"));
        Assert.Equal(40, FimText.Tidy(longBlock, "    {\n        ", "\n    }").Split('\n').Length);
    }

    [Fact]
    public void A_block_never_closes_a_scope_the_code_after_the_caret_already_closes()
    {
        // The method's own "}" follows the caret: the model's copy of it, and the class it went on to write, are cut.
        const string raw = "Save(order);\n        Log(order);\n    }\n\n    public void Next() { }";
        Assert.Equal("Save(order);\n        Log(order);", FimText.Tidy(raw, "class A\n{\n    void Run()\n    {\n        ", "\n    }\n}"));
        // A brace in a string or comment does not count.
        Assert.Equal("Log(\"}\"); // }", FimText.Tidy("Log(\"}\"); // }", "void Run()\n{\n    ", "\n}"));
    }

    [Fact]
    public void A_block_may_close_the_scope_it_opens_when_the_code_after_has_no_closer()
    {
        // A new method at the end of the class: the class's "}" follows, the method's does not.
        const string raw = "\n        return a + b;\n    }";
        Assert.Equal(raw, FimText.Tidy(raw, "class Calc\n{\n    public int Add(int a, int b) {", "\n}"));
    }

    [Fact]
    public void The_cursor_document_is_raw_code_with_a_marker()
    {
        var document = FimText.CursorDocument("src\\Game.cs", "if (key is '", "' or 'l')");
        Assert.Contains("File: src/Game.cs", document);
        Assert.Contains("if (key is '<CURSOR>' or 'l')", document);
        Assert.DoesNotContain("\\u0027", document);
    }

    [Theory]
    [InlineData("It looks like you're writing a loop", true)]
    [InlineData("// No code output needed; replace the placeholder with a statement.", true)]
    [InlineData("```csharp", true)]
    [InlineData("total += items[i];", false)]
    [InlineData("Console.WriteLine(\"Hello, World!\");", false)]
    public void Chat_replies_are_not_completions(string text, bool prose) => Assert.Equal(prose, FimText.LooksLikeProse(text));

    [Fact]
    public void Clipping_keeps_whole_lines_on_the_far_side()
    {
        const string text = "one\ntwo\nthree\nfour";
        Assert.Equal("three\nfour", FimText.Clip(text, 11, fromEnd: true));
        Assert.Equal("one\ntwo", FimText.Clip(text, 9, fromEnd: false));
        Assert.Equal(text, FimText.Clip(text, 100, fromEnd: true));
    }
}