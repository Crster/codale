using System.Text;
using System.Windows.Automation;

namespace Codale.Mcp.Computer;

/// <summary>
/// Finds and presses a window's buttons, fields and menu items by name through Windows UI Automation,
/// so the model does not have to guess pixels. Positions it reports are screenshot pixels.
/// </summary>
internal static class UiAutomation
{
    private const int MaxListed = 150;

    private static readonly TimeSpan SearchLimit = TimeSpan.FromSeconds(8);

    public sealed record Element(AutomationElement Native, string Type, string Name, string AutomationId, bool Enabled, System.Windows.Rect Bounds);

    /// <summary>The window's visible controls, optionally filtered by name (contains) and control type.</summary>
    public static IReadOnlyList<Element> Find(nint hwnd, string? name, string? type)
    {
        var root = AutomationElement.FromHandle(hwnd);
        var condition = new AndCondition(
            Automation.ControlViewCondition,
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false));

        var found = new List<Element>();
        var task = Task.Run(() =>
        {
            foreach (AutomationElement el in root.FindAll(TreeScope.Descendants, condition))
            {
                try
                {
                    var info = el.Current;
                    var elName = info.Name ?? "";
                    var elType = info.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "";
                    if (name is { Length: > 0 } && !elName.Contains(name, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(info.AutomationId, name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (type is { Length: > 0 } && !elType.Equals(type, StringComparison.OrdinalIgnoreCase)) continue;
                    if (elName.Length == 0 && info.AutomationId.Length == 0 && name is null) continue;
                    var r = info.BoundingRectangle;
                    if (r.IsEmpty || r.Width <= 0 || r.Height <= 0) continue;
                    lock (found) found.Add(new Element(el, elType, elName, info.AutomationId ?? "", info.IsEnabled, r));
                }
                catch (ElementNotAvailableException)
                {
                    // Gone while we looked.
                }
            }
        });

        if (!task.Wait(SearchLimit))
        {
            throw new McpToolException("The window took too long to describe its controls. Use computer_screenshot and click by position instead.");
        }

        lock (found) return [.. found];
    }

    /// <summary>One line per element: <c>[n] Button "Save" id=... at (x,y)</c>, positions in screenshot pixels.</summary>
    public static string Describe(IReadOnlyList<Element> elements, Func<int, int, (int X, int Y)> toImage)
    {
        if (elements.Count == 0) return "(no matching controls)";
        var sb = new StringBuilder();
        for (var i = 0; i < Math.Min(elements.Count, MaxListed); i++)
        {
            var e = elements[i];
            var (x, y) = toImage((int)(e.Bounds.Left + e.Bounds.Width / 2), (int)(e.Bounds.Top + e.Bounds.Height / 2));
            sb.Append('[').Append(i).Append("] ").Append(e.Type);
            if (e.Name.Length > 0) sb.Append(" \"").Append(e.Name.Length > 80 ? e.Name[..80] + "…" : e.Name).Append('"');
            if (e.AutomationId.Length > 0) sb.Append(" id=").Append(e.AutomationId);
            sb.Append(" at (").Append(x).Append(',').Append(y).Append(')');
            if (!e.Enabled) sb.Append(" disabled");
            sb.Append('\n');
        }

        if (elements.Count > MaxListed) sb.Append($"…and {elements.Count - MaxListed} more; filter with name or type.");
        return sb.ToString().TrimEnd();
    }

    /// <summary>Presses the element the accessible way (Invoke, Toggle, Select, Expand); false when it supports none of them.</summary>
    public static string? Press(AutomationElement element)
    {
        if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke))
        {
            ((InvokePattern)invoke).Invoke();
            return "pressed";
        }

        if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
        {
            ((TogglePattern)toggle).Toggle();
            return "toggled";
        }

        if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select))
        {
            ((SelectionItemPattern)select).Select();
            return "selected";
        }

        if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand))
        {
            var pattern = (ExpandCollapsePattern)expand;
            if (pattern.Current.ExpandCollapseState == ExpandCollapseState.Expanded) pattern.Collapse();
            else pattern.Expand();
            return "expanded/collapsed";
        }

        return null;
    }
}
