using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Codale.Mcp.Phone;

/// <summary>One element of a <c>uiautomator dump</c>, with its bounds in device pixels.</summary>
internal sealed record UiNode(string Class, string Text, string Desc, string Id, bool Clickable, int Left, int Top, int Right, int Bottom)
{
    public int CenterX => (Left + Right) / 2;

    public int CenterY => (Top + Bottom) / 2;

    /// <summary>True when the text, description or resource id matches the query (exact, then case-insensitive contains).</summary>
    public int Match(string query)
    {
        var id = Id.Contains(":id/", StringComparison.Ordinal) ? Id[(Id.IndexOf(":id/", StringComparison.Ordinal) + 4)..] : Id;
        if (Text == query || Desc == query || Id == query || id == query) return 3;
        if (Text.Equals(query, StringComparison.OrdinalIgnoreCase) || Desc.Equals(query, StringComparison.OrdinalIgnoreCase) || id.Equals(query, StringComparison.OrdinalIgnoreCase)) return 2;
        return Text.Contains(query, StringComparison.OrdinalIgnoreCase) || Desc.Contains(query, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    public string Label => Text.Length > 0 ? $"\"{Text}\"" : Desc.Length > 0 ? $"desc=\"{Desc}\"" : Id.Length > 0 ? $"id={Id}" : Class;
}

internal static partial class UiTree
{
    [GeneratedRegex(@"\[(-?\d+),(-?\d+)\]\[(-?\d+),(-?\d+)\]")]
    private static partial Regex BoundsPattern();

    /// <summary>The elements that have text, a description, an id or can be clicked, in document order.</summary>
    public static IReadOnlyList<UiNode> Nodes(string xml)
    {
        var start = xml.IndexOf("<?xml", StringComparison.Ordinal);
        if (start < 0)
        {
            start = xml.IndexOf("<hierarchy", StringComparison.Ordinal);
        }

        if (start < 0)
        {
            throw new McpToolException("The device returned no UI hierarchy: " + xml.Trim());
        }

        var end = xml.LastIndexOf("</hierarchy>", StringComparison.Ordinal);
        var doc = XDocument.Parse(end > start ? xml[start..(end + "</hierarchy>".Length)] : xml[start..]);
        var nodes = new List<UiNode>();
        foreach (var node in doc.Descendants("node"))
        {
            var text = (string?)node.Attribute("text") ?? "";
            var desc = (string?)node.Attribute("content-desc") ?? "";
            var id = (string?)node.Attribute("resource-id") ?? "";
            var clickable = (string?)node.Attribute("clickable") == "true";
            if (text.Length == 0 && desc.Length == 0 && id.Length == 0 && !clickable)
            {
                continue;
            }

            var match = BoundsPattern().Match((string?)node.Attribute("bounds") ?? "");
            if (!match.Success)
            {
                continue;
            }

            nodes.Add(new UiNode(
                ((string?)node.Attribute("class") ?? "").Split('.').Last(), text, desc, id, clickable,
                int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), int.Parse(match.Groups[3].Value), int.Parse(match.Groups[4].Value)));
        }

        return nodes;
    }

    /// <summary>The screen's extent in the dump's (current-rotation) device pixels: the largest right and bottom edge.</summary>
    public static (int Width, int Height) Extent(string xml)
    {
        int w = 0, h = 0;
        foreach (Match m in BoundsPattern().Matches(xml))
        {
            w = Math.Max(w, int.Parse(m.Groups[3].Value));
            h = Math.Max(h, int.Parse(m.Groups[4].Value));
        }

        return (w, h);
    }

    /// <summary>
    /// A <c>uiautomator dump</c> as one line per element that has text, a description, an id or can be
    /// clicked: <c>[n] Class "text" desc="..." id=... center=(x,y) clickable</c>. Centers are in screenshot
    /// pixels (device pixels divided by <paramref name="scale"/>), the same space phone_tap takes.
    /// </summary>
    public static string Parse(string xml, double scale = 1)
    {
        var sb = new StringBuilder();
        var index = 0;
        foreach (var n in Nodes(xml))
        {
            sb.Append('[').Append(index++).Append("] ").Append(n.Class);
            if (n.Text.Length > 0) sb.Append(" \"").Append(n.Text).Append('"');
            if (n.Desc.Length > 0) sb.Append(" desc=\"").Append(n.Desc).Append('"');
            if (n.Id.Length > 0) sb.Append(" id=").Append(n.Id);
            sb.Append(" center=(").Append(ScreenImage.ToImage(n.CenterX, scale)).Append(',').Append(ScreenImage.ToImage(n.CenterY, scale)).Append(')');
            if (n.Clickable) sb.Append(" clickable");
            sb.Append('\n');
        }

        return sb.Length == 0 ? "(no visible elements)" : sb.ToString().TrimEnd();
    }

    /// <summary>The best element for a query (exact text, desc or id first), preferring clickable ones; the n-th (0-based) among equals.</summary>
    public static UiNode? Find(IReadOnlyList<UiNode> nodes, string query, int index = 0)
    {
        var ranked = nodes.Select(n => (Node: n, Score: n.Match(query)))
            .Where(x => x.Score > 0)
            .GroupBy(x => x.Score)
            .OrderByDescending(g => g.Key)
            .FirstOrDefault();
        return ranked?.Select(x => x.Node).OrderByDescending(n => n.Clickable).Skip(Math.Max(0, index)).FirstOrDefault();
    }
}
