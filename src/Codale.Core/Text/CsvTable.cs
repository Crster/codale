namespace Codale.Core.Text;

/// <summary>
/// Splits delimited text (RFC 4180 CSV, or TSV) into rows of cells for the table preview.
/// Quoted cells may hold the delimiter, doubled quotes and line breaks. Malformed input
/// never throws: a stray quote mid-cell is kept as text and an unclosed quote runs to the end.
/// </summary>
public static class CsvTable
{
    /// <summary>Parses <paramref name="text"/>; a trailing line break does not add an empty row.</summary>
    public static List<string[]> Parse(string text, char delimiter = ',')
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new System.Text.StringBuilder();
        var quoted = false;
        var cellStart = true;
        var i = 0;

        // A leading BOM is not part of the first header.
        if (text.Length > 0 && text[0] == '﻿')
        {
            i = 1;
        }

        void EndCell()
        {
            row.Add(cell.ToString());
            cell.Clear();
            cellStart = true;
        }

        void EndRow()
        {
            EndCell();
            rows.Add([.. row]);
            row.Clear();
        }

        for (; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    cell.Append(c);
                }

                continue;
            }

            if (c == '"' && cellStart)
            {
                quoted = true;
                cellStart = false;
            }
            else if (c == delimiter)
            {
                EndCell();
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                EndRow();
            }
            else
            {
                cell.Append(c);
                cellStart = false;
            }
        }

        // The last line, unless the text ended on a line break.
        if (cell.Length > 0 || row.Count > 0 || !cellStart || quoted)
        {
            EndRow();
        }

        return rows;
    }

    /// <summary>Tab for .tsv/.tab files, otherwise a comma, or a semicolon when the first line has more of those.</summary>
    public static char DelimiterFor(string path, string text)
    {
        var extension = Path.GetExtension(path);
        if (extension.Equals(".tsv", StringComparison.OrdinalIgnoreCase) || extension.Equals(".tab", StringComparison.OrdinalIgnoreCase))
        {
            return '\t';
        }

        var end = text.IndexOfAny(['\r', '\n']);
        var first = end < 0 ? text : text[..end];
        return first.Count(c => c == ';') > first.Count(c => c == ',') ? ';' : ',';
    }
}
