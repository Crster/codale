using System.Text;

namespace Codale.Mcp.Computer;

internal static class ComputerTools
{
    private static readonly (string, string, string) X = ("x", "number", "Horizontal position in pixels of the most recent computer_screenshot.");
    private static readonly (string, string, string) Y = ("y", "number", "Vertical position in pixels of the most recent computer_screenshot.");
    private static readonly (string, string, string) Window = ("window", "string", "Part of the window title, as computer_list_windows shows it.");

    private static Task<IReadOnlyList<McpContent>> Done(string text) => McpTool.Text(text);

    private static Task<IReadOnlyList<McpContent>> Picture(EncodedImage image, string description) =>
        Task.FromResult<IReadOnlyList<McpContent>>([McpContent.FromText(description), image.ToContent()]);

    public static IReadOnlyList<McpTool> Create(Desktop d) =>
    [
        new("computer_screenshot",
            "Capture the user's real Windows desktop, or one window by title (JPEG, longest side at most 1280 px). This is how you see native apps, dialogs and anything outside the browser. " +
            "ALWAYS take one before any computer_click / computer_move / computer_drag / computer_scroll, and again after the screen changes: those tools' coordinates are pixels of the most recent screenshot. " +
            "For small text use computer_zoom on an area instead of guessing. Codale minimizes itself while you work and comes back when your turn ends.",
            McpTool.Schema([("window", "string", "Optional: part of a window title (see computer_list_windows) to capture only that window.")]),
            (a, _) =>
            {
                var (image, description) = d.Screenshot(a.String("window"));
                return Picture(image, description);
            }),

        new("computer_zoom",
            "A close-up picture of one area of the screen at full detail, to read small text or tell icons apart. The box is in pixels of the most recent computer_screenshot; " +
            "click positions still refer to that full screenshot, not to the close-up.",
            McpTool.Schema([("x", "number", "Left edge of the area, in screenshot pixels."), ("y", "number", "Top edge, in screenshot pixels."),
                ("width", "number", "Width of the area, in screenshot pixels."), ("height", "number", "Height of the area, in screenshot pixels.")], "x", "y", "width", "height"),
            (a, _) =>
            {
                var (image, description) = d.Zoom(a.RequiredInt("x"), a.RequiredInt("y"), a.RequiredInt("width"), a.RequiredInt("height"));
                return Picture(image, description);
            }),

        new("computer_click", "Click the real mouse at a position on the desktop, taken from the most recent computer_screenshot. For elements inside the automation browser use browser_click instead; for a named button in a window, computer_click_element needs no coordinates.",
            McpTool.Schema([X, Y, ("button", "string", "Mouse button: left (default), right or middle."), ("double", "boolean", "Double-click instead of a single click.")], "x", "y"),
            (a, _) =>
            {
                d.Click(a.RequiredInt("x"), a.RequiredInt("y"), (a.String("button") ?? "left").Trim().ToLowerInvariant(), a.Bool("double") == true ? 2 : 1);
                return Done("Clicked.");
            }),

        new("computer_move", "Move the real mouse pointer to a desktop position without clicking, to open hover menus or tooltips before the next screenshot.",
            McpTool.Schema([X, Y], "x", "y"),
            (a, _) =>
            {
                d.MoveTo(a.RequiredInt("x"), a.RequiredInt("y"));
                return Done("Moved.");
            }),

        new("computer_drag", "Press the left mouse button at a start position, move to an end position and release: for moving windows, resizing panes, dragging sliders or files. Positions come from the most recent computer_screenshot.",
            McpTool.Schema([("x1", "number", "Start X in screenshot pixels."), ("y1", "number", "Start Y in screenshot pixels."), ("x2", "number", "End X in screenshot pixels."), ("y2", "number", "End Y in screenshot pixels.")], "x1", "y1", "x2", "y2"),
            (a, _) =>
            {
                d.Drag(a.RequiredInt("x1"), a.RequiredInt("y1"), a.RequiredInt("x2"), a.RequiredInt("y2"));
                return Done("Dragged.");
            }),

        new("computer_scroll", "Turn the mouse wheel with the pointer at a desktop position, so the control under it scrolls. Use it to reach content below the fold in a native app.",
            McpTool.Schema([X, Y, ("down", "number", "Wheel clicks to scroll down; negative scrolls up."), ("right", "number", "Wheel clicks to scroll right; negative scrolls left.")], "x", "y"),
            (a, _) =>
            {
                d.Scroll(a.RequiredInt("x"), a.RequiredInt("y"), a.Int("down") ?? 0, a.Int("right") ?? 0);
                return Done("Scrolled.");
            }),

        new("computer_zoom_content", "Zoom the content of the app under a position in or out (Ctrl + mouse wheel), as in browsers, image viewers, maps and office apps. For a close-up picture without changing the app, use computer_zoom.",
            McpTool.Schema([X, Y, ("steps", "number", "Wheel steps: positive zooms in, negative zooms out (default 1).")], "x", "y"),
            (a, _) =>
            {
                d.ZoomContent(a.RequiredInt("x"), a.RequiredInt("y"), Math.Clamp(a.Int("steps") ?? 1, -20, 20));
                return Done("Zoomed. Take a new screenshot.");
            }),

        new("computer_type", "Type text on the real keyboard into whatever control has focus on the desktop; click the field first. A newline in the text presses Enter. For keys and shortcuts use computer_key.",
            McpTool.Schema([("text", "string", "The text to type, exactly as it should appear.")], "text"),
            (a, _) =>
            {
                d.TypeText(a.RequiredString("text"));
                return Done("Typed.");
            }),

        new("computer_key", "Press one key or keyboard shortcut on the desktop: enter, escape, tab, f5, ctrl+s, ctrl+shift+t, alt+f4, win. Not for entering text; use computer_type for that.",
            McpTool.Schema([("key", "string", "A key name, or a chord joined with +, e.g. ctrl+shift+p.")], "key"),
            (a, _) =>
            {
                d.PressChord(a.RequiredString("key"));
                return Done("Pressed.");
            }),

        new("computer_list_windows", "List the windows open on the desktop, one per line as process: title. Use it to find the exact title for computer_focus_window, computer_find or computer_screenshot's window filter, or to check whether an app you launched has opened.",
            McpTool.Schema(),
            (_, _) =>
            {
                var sb = new StringBuilder();
                foreach (var (_, title, process) in d.Windows()) sb.AppendLine($"{process}: {title}");
                return Done(sb.Length == 0 ? "(none)" : sb.ToString().TrimEnd());
            }),

        new("computer_focus_window", "Bring a window to the front and give it keyboard focus, found by part of its title. Do this before typing into or screenshotting an app that is behind other windows.",
            McpTool.Schema([Window], "window"),
            (a, _) => Done(d.Focus(a.RequiredString("window")))),

        new("computer_find",
            "List a window's buttons, fields, menu items and other controls by name through Windows UI Automation, with their positions in screenshot pixels. " +
            "More reliable than reading pixels; follow with computer_click_element to press one by name.",
            McpTool.Schema([Window, ("name", "string", "Optional: only controls whose name contains this (or whose automation id is this)."),
                ("type", "string", "Optional: only this control type, e.g. Button, Edit, MenuItem, CheckBox, ListItem, TabItem, Hyperlink.")], "window"),
            (a, _) => Done(d.FindElements(a.RequiredString("window"), a.String("name"), a.String("type")))),

        new("computer_click_element",
            "Press a control in a window by its name (as computer_find lists it): buttons are invoked, checkboxes toggled, list and tab items selected, without guessing coordinates. Falls back to a real click at its center.",
            McpTool.Schema([Window, ("name", "string", "The control's name (or part of it), or its automation id."),
                ("type", "string", "Optional control type to narrow the match, e.g. Button."), ("index", "number", "Which match to use when several fit, 0-based (default 0).")], "window", "name"),
            (a, _) => Done(d.ClickElement(a.RequiredString("window"), a.RequiredString("name"), a.String("type"), a.Int("index") ?? 0))),

        new("computer_window",
            "Move, resize, minimize, maximize or restore a window found by part of its title. Positions and sizes are screenshot pixels.",
            McpTool.Schema([Window, ("action", "string", "move, resize, minimize, maximize or restore."),
                ("x", "number", "New left edge (move)."), ("y", "number", "New top edge (move)."), ("width", "number", "New width (resize)."), ("height", "number", "New height (resize).")], "window", "action"),
            (a, _) => Done(d.Window(a.RequiredString("window"), a.RequiredKeyword("action"), a.Int("x"), a.Int("y"), a.Int("width"), a.Int("height")))),

        new("computer_close_window", "Close a window found by part of its title, as its close button would (the app may still ask to save). The user approves each call.",
            McpTool.Schema([Window], "window"),
            (a, _) => Done(d.Close(a.RequiredString("window")))),

        new("computer_open",
            "Open an app, a file or a URL with its default handler (like Start > Run or a double-click), then wait for its window: e.g. notepad, calc, C:\\path\\report.pdf, https://example.com, ms-settings:display. The user approves each call.",
            McpTool.Schema([("target", "string", "An app name or path, a file path, or a URL."), ("arguments", "string", "Optional command-line arguments for an app.")], "target"),
            (a, _) => Done(d.Open(a.RequiredString("target"), a.String("arguments")))),

        new("computer_clipboard", "Read the clipboard's text, or put text on it (then paste with computer_key ctrl+v). The user approves each call.",
            McpTool.Schema([("action", "string", "get or set."), ("text", "string", "The text to put on the clipboard (set).")], "action"),
            (a, _) => Done(d.Clipboard(a.RequiredKeyword("action"), a.String("text")))),
    ];
}
