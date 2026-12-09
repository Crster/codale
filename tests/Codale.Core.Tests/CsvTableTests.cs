using Codale.Core.Text;

namespace Codale.Core.Tests;

public sealed class CsvTableTests
{
    [Fact]
    public void Plain_rows_split_on_commas_and_a_trailing_line_break_adds_no_row()
    {
        var rows = CsvTable.Parse("a,b,c\r\n1,2,3\n");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["a", "b", "c"], rows[0]);
        Assert.Equal(["1", "2", "3"], rows[1]);
    }

    [Fact]
    public void Quoted_cells_keep_delimiters_doubled_quotes_and_line_breaks()
    {
        var rows = CsvTable.Parse("name,note\n\"Smith, J\",\"said \"\"hi\"\"\nthen left\"\n");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["Smith, J", "said \"hi\"\nthen left"], rows[1]);
    }

    [Fact]
    public void Empty_cells_and_a_last_line_without_a_break_are_kept()
    {
        var rows = CsvTable.Parse("a,,c\n,");
        Assert.Equal(["a", "", "c"], rows[0]);
        Assert.Equal(["", ""], rows[1]);
    }

    [Fact]
    public void Malformed_quotes_do_not_throw()
    {
        var rows = CsvTable.Parse("ab\"c,\"open");
        Assert.Equal(["ab\"c", "open"], rows[0]);
    }

    [Fact]
    public void Bom_is_dropped_and_empty_text_has_no_rows()
    {
        Assert.Equal(["id"], CsvTable.Parse("﻿id")[0]);
        Assert.Empty(CsvTable.Parse(""));
    }

    [Theory]
    [InlineData("data.csv", "a,b", ',')]
    [InlineData("data.csv", "a;b;c,d", ';')]
    [InlineData("data.tsv", "a,b", '\t')]
    public void Delimiter_follows_the_extension_and_first_line(string path, string text, char expected) =>
        Assert.Equal(expected, CsvTable.DelimiterFor(path, text));
}
