using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
namespace Codale.Mcp.Computer;

/// <summary>
/// Screen capture and synthetic input over the whole virtual desktop. Coordinates the model sees are
/// pixels of the last screenshot, which is shrunk to <see cref="ScreenImage.MaxEdge"/>; <see cref="_scale"/>
/// and the origin map them back to real pixels. Before acting it asks Codale to step out of the way
/// (<see cref="AppLink"/>), shows the activity pill, and refuses input Windows would silently drop
/// (elevated windows) or that would land on Codale itself.
/// </summary>
internal sealed class Desktop
{
    /// <summary>Pause between drag phases so the target app sees press, move and release as separate events.</summary>
    private const int DragStepDelayMs = 80;
    private const ushort VkReturn = 0x0D, VkControl = 0x11;

    /// <summary>How long Stop on the pill blocks input when Codale cannot say the turn is over.</summary>
    private static readonly TimeSpan StopHold = TimeSpan.FromSeconds(60);

    private static readonly Dictionary<string, ushort> NamedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["enter"] = 0x0D,
        ["return"] = 0x0D,
        ["tab"] = 0x09,
        ["escape"] = 0x1B,
        ["esc"] = 0x1B,
        ["backspace"] = 0x08,
        ["delete"] = 0x2E,
        ["del"] = 0x2E,
        ["space"] = 0x20,
        ["up"] = 0x26,
        ["down"] = 0x28,
        ["left"] = 0x25,
        ["right"] = 0x27,
        ["home"] = 0x24,
        ["end"] = 0x23,
        ["pageup"] = 0x21,
        ["pagedown"] = 0x22,
        ["insert"] = 0x2D,
        ["ctrl"] = 0x11,
        ["control"] = 0x11,
        ["shift"] = 0x10,
        ["alt"] = 0x12,
        ["win"] = 0x5B,
        ["meta"] = 0x5B,
    };

    private static readonly HashSet<ushort> ExtendedKeys = [0x26, 0x28, 0x25, 0x27, 0x24, 0x23, 0x21, 0x22, 0x2D, 0x2E, 0x5B];

    private readonly AppLink _app;
    private readonly ActivityPill? _pill;
    private readonly bool _selfElevated = Native.IsElevated((uint)Environment.ProcessId) == true;

    private double _scale = 1;
    private int _originX, _originY;
    private int _lastWidth;
    private DateTime? _stoppedAt;
    private int _stoppedTurn = -1;

    public Desktop(AppLink app, bool showPill = true)
    {
        _app = app;
        _pill = showPill ? new ActivityPill(app.Status, OnStopPressed) : null;
    }

    public (int X, int Y, int W, int H) VirtualScreen() => (
        Native.GetSystemMetrics(Native.SmXVirtualScreen), Native.GetSystemMetrics(Native.SmYVirtualScreen),
        Native.GetSystemMetrics(Native.SmCxVirtualScreen), Native.GetSystemMetrics(Native.SmCyVirtualScreen));

    // ---- Taking turns with the user ---------------------------------------------------------

    private void OnStopPressed()
    {
        _stoppedAt = DateTime.UtcNow;
        _stoppedTurn = _app.Stop()?.Turn ?? _app.Status()?.Turn ?? -1;
        _pill?.Hide();
    }

    /// <summary>
    /// Runs before every action on the screen: refuses after the user pressed Stop (until the next turn),
    /// asks Codale to minimize itself for this turn, and shows what is about to happen on the pill.
    /// </summary>
    public void Begin(string activity)
    {
        if (_stoppedAt is { } at)
        {
            var state = _app.Status();
            var sameTurn = state is null || state.Turn == _stoppedTurn;
            if (sameTurn && (state?.Busy == true || DateTime.UtcNow - at < StopHold))
            {
                throw new McpToolException("The user pressed Stop on the \"Codale is using your PC\" pill. Stop using the computer and ask the user how to continue.");
            }

            _stoppedAt = null;
        }

        if (_app.Begin() is { Minimized: true })
        {
            Thread.Sleep(350); // let the minimize animation finish before looking or clicking
        }

        _pill?.Show(activity);
    }

    private static bool IsCodaleWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        return ProcessNameOf(pid) is { } name &&
            (name.Equals("Codale.App", StringComparison.OrdinalIgnoreCase) || name.Equals("Codale", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Refuses input Windows would drop without a word (an elevated target) or that would land on Codale.</summary>
    private void CheckTarget(nint hwnd, string what)
    {
        if (hwnd == 0) return;
        if (IsCodaleWindow(hwnd))
        {
            throw new McpToolException(
                $"Input refused: {what} is Codale's own window (the user brought it back). Bring the target app forward with computer_focus_window, or ask the user to minimize Codale.");
        }

        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (!_selfElevated && Native.IsElevated(pid) == true)
        {
            var title = Native.WindowTitle(hwnd);
            throw new McpToolException(
                $"The window{(title.Length > 0 ? $" \"{title}\"" : "")} runs as administrator; Codale can't control it unless Codale is started as administrator. Ask the user to do this step.");
        }
    }

    private void CheckPoint(int sx, int sy)
    {
        _pill?.Avoid(sx, sy);
        CheckTarget(Native.TopWindowAt(sx, sy), "the window at that spot");
    }

    private void CheckKeyboardTarget() => CheckTarget(Native.GetForegroundWindow(), "the focused window");

    // ---- Looking ----------------------------------------------------------------------------

    /// <summary>Captures the whole desktop, or one window matched by title substring, shrunk to fit and JPEG-encoded.</summary>
    public (EncodedImage Image, string Description) Screenshot(string? windowTitle)
    {
        Begin("Taking a screenshot");
        int x, y, w, h;
        string what;
        if (windowTitle is { Length: > 0 })
        {
            var hwnd = FindWindow(windowTitle) ?? throw new McpToolException($"No visible window titled like '{windowTitle}'.");
            if (Native.IsIconic(hwnd)) throw new McpToolException("That window is minimized; bring it forward with computer_focus_window first.");
            Native.GetWindowRect(hwnd, out var r);
            (x, y, w, h) = (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            what = $"window \"{Native.WindowTitle(hwnd)}\"";
        }
        else
        {
            (x, y, w, h) = VirtualScreen();
            what = "the desktop";
        }

        if (w <= 0 || h <= 0) throw new McpToolException("Nothing to capture (window minimized?).");

        var image = CaptureEncoded(x, y, w, h, ScreenImage.ScaleFor(w, h));
        _scale = image.Scale;
        _originX = x;
        _originY = y;
        _lastWidth = image.Width;
        return (image, ScreenImage.Describe(what, image));
    }

    /// <summary>A close-up of a box given in pixels of the last screenshot, at full detail (up to <see cref="ScreenImage.MaxZoomEdge"/>).</summary>
    public (EncodedImage Image, string Description) Zoom(int x, int y, int width, int height)
    {
        if (_lastWidth == 0) throw new McpToolException("Take a computer_screenshot first; the zoom box is measured on it.");
        if (width < 2 || height < 2) throw new McpToolException("width and height must be at least 2 pixels.");
        Begin($"Zooming into {x},{y}");
        var (sx, sy) = ToScreen(x, y);
        var sw = (int)Math.Round(width * _scale);
        var sh = (int)Math.Round(height * _scale);
        var image = CaptureEncoded(sx, sy, sw, sh, ScreenImage.ScaleFor(sw, sh, ScreenImage.MaxZoomEdge));
        return (image, $"Close-up of {x},{y} {width}x{height} (screenshot pixels), shown at {image.Width}x{image.Height}px. Click positions still use the full computer_screenshot's coordinates.");
    }

    private EncodedImage CaptureEncoded(int x, int y, int w, int h, double scale)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var image = (_pill is null ? Capture(x, y, w, h, scale) : _pill.WithoutPill(() => Capture(x, y, w, h, scale)));
                if (ScreenImage.IsValid(image.Bytes)) return image;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ExternalException or ArgumentException)
            {
                if (attempt >= 1)
                {
                    throw new McpToolException($"Windows did not allow a screen capture ({ex.Message}). The screen may be locked, or a UAC prompt is showing on the secure desktop.");
                }
            }

            if (attempt >= 1) throw new McpToolException("The screenshot came out broken twice. Try again in a moment.");
            Thread.Sleep(300);
        }
    }

    private static EncodedImage Capture(int x, int y, int w, int h, double scale)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(x, y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
        }

        return ScreenImage.Encode(bmp, scale);
    }

    private (int X, int Y) ToScreen(int x, int y) =>
        (ScreenImage.ToScreen(x, _scale, _originX), ScreenImage.ToScreen(y, _scale, _originY));

    /// <summary>A screen point as pixels of the last screenshot.</summary>
    public (int X, int Y) ToImage(int sx, int sy) =>
        (ScreenImage.ToImage(sx, _scale, _originX), ScreenImage.ToImage(sy, _scale, _originY));

    /// <summary>The process name for an id, or null when the process is gone or unreadable.</summary>
    private static string? ProcessNameOf(uint pid)
    {
        try
        {
            // GetProcessById holds an OS handle; without using, one leaks per call.
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    // ---- Input ------------------------------------------------------------------------------

    private static void Send(params Native.Input[] inputs)
    {
        if (Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.Input>()) != inputs.Length)
        {
            throw new McpToolException($"Input was blocked (error {Marshal.GetLastWin32Error()}). A window running as administrator, or a UAC prompt, may be in front.");
        }
    }

    private static Native.Input Mouse(uint flags, int dx = 0, int dy = 0, uint data = 0) => new()
    {
        Type = Native.InputMouse,
        U = new Native.InputUnion { Mouse = new Native.MouseInput { Dx = dx, Dy = dy, Flags = flags, MouseData = data } },
    };

    private static Native.Input Key(ushort vk, ushort scan, uint flags) => new()
    {
        Type = Native.InputKeyboard,
        U = new Native.InputUnion { Key = new Native.KeyInput { Vk = vk, Scan = scan, Flags = flags } },
    };

    /// <summary>Moves to a point given in screenshot pixels, after checking what is there; returns the screen point.</summary>
    private (int X, int Y) MovePointer(int x, int y)
    {
        var (sx, sy) = ToScreen(x, y);
        var (vx, vy, vw, vh) = VirtualScreen();
        if (sx < vx || sy < vy || sx >= vx + vw || sy >= vy + vh)
        {
            throw new McpToolException($"({x},{y}) is outside the screen. Take a screenshot first and use its coordinates.");
        }

        CheckPoint(sx, sy);
        MoveScreen(sx, sy);
        return (sx, sy);
    }

    private void MoveScreen(int sx, int sy)
    {
        var (vx, vy, vw, vh) = VirtualScreen();

        // Absolute mouse coordinates are normalized to 0..65535 across the virtual desktop.
        var nx = (int)Math.Round((sx - vx) * 65535.0 / Math.Max(1, vw - 1));
        var ny = (int)Math.Round((sy - vy) * 65535.0 / Math.Max(1, vh - 1));
        Send(Mouse(Native.MouseMove | Native.MouseAbsolute | Native.MouseVirtualDesk, nx, ny));
    }

    public void MoveTo(int x, int y)
    {
        Begin($"Moving the pointer to {x},{y}");
        MovePointer(x, y);
    }

    public void Click(int x, int y, string button, int count)
    {
        var (down, up) = button switch
        {
            "left" => (Native.LeftDown, Native.LeftUp),
            "right" => (Native.RightDown, Native.RightUp),
            "middle" => (Native.MiddleDown, Native.MiddleUp),
            _ => throw new McpToolException("button must be left, right or middle."),
        };

        Begin($"{(count > 1 ? "Double-clicking" : button == "right" ? "Right-clicking" : "Clicking")} at {x},{y}");
        MovePointer(x, y);
        for (var i = 0; i < count; i++)
        {
            Send(Mouse(down), Mouse(up));
        }
    }

    /// <summary>Clicks a screen point directly (from UI Automation bounds), with the same safety checks.</summary>
    public void ClickScreen(int sx, int sy)
    {
        CheckPoint(sx, sy);
        MoveScreen(sx, sy);
        Send(Mouse(Native.LeftDown), Mouse(Native.LeftUp));
    }

    public void Drag(int x1, int y1, int x2, int y2)
    {
        Begin($"Dragging from {x1},{y1} to {x2},{y2}");
        var end = ToScreen(x2, y2);
        CheckPoint(end.X, end.Y);
        MovePointer(x1, y1);
        Send(Mouse(Native.LeftDown));
        try
        {
            Thread.Sleep(DragStepDelayMs);
            var mid = ToScreen((x1 + x2) / 2, (y1 + y2) / 2);
            MoveScreen(mid.X, mid.Y);
            Thread.Sleep(DragStepDelayMs);
            MoveScreen(end.X, end.Y);
            Thread.Sleep(DragStepDelayMs);
        }
        finally
        {
            Send(Mouse(Native.LeftUp));
        }
    }

    public void Scroll(int x, int y, int clicksDown, int clicksRight)
    {
        Begin($"Scrolling at {x},{y}");
        MovePointer(x, y);
        if (clicksDown != 0) Send(Mouse(Native.MouseWheel, data: unchecked((uint)(-clicksDown * 120))));
        if (clicksRight != 0) Send(Mouse(Native.MouseHWheel, data: unchecked((uint)(clicksRight * 120))));
    }

    /// <summary>Zooms the content under a point (Ctrl + mouse wheel): positive steps zoom in, negative out.</summary>
    public void ZoomContent(int x, int y, int steps)
    {
        if (steps == 0) throw new McpToolException("steps must not be 0: positive zooms in, negative zooms out.");
        Begin($"Zooming {(steps > 0 ? "in" : "out")} at {x},{y}");
        MovePointer(x, y);
        Send(Key(VkControl, 0, 0));
        try
        {
            for (var i = 0; i < Math.Abs(steps); i++)
            {
                Send(Mouse(Native.MouseWheel, data: unchecked((uint)(Math.Sign(steps) * 120))));
                Thread.Sleep(40);
            }
        }
        finally
        {
            Send(Key(VkControl, 0, Native.KeyUp));
        }
    }

    public void TypeText(string text)
    {
        Begin("Typing " + (text.Length > 30 ? text[..30] + "…" : text).ReplaceLineEndings(" "));
        CheckKeyboardTarget();

        // One SendInput call for the whole text: a syscall per character was slow, and other
        // input could slip in between the characters.
        var inputs = new List<Native.Input>(text.Length * 2);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                continue; // the '\n' that follows presses Enter once
            }

            if (ch is '\n' or '\r')
            {
                inputs.Add(Key(VkReturn, 0, 0));
                inputs.Add(Key(VkReturn, 0, Native.KeyUp));
                continue;
            }

            inputs.Add(Key(0, ch, Native.KeyUnicode));
            inputs.Add(Key(0, ch, Native.KeyUnicode | Native.KeyUp));
        }

        if (inputs.Count > 0)
        {
            Send([.. inputs]);
        }
    }

    /// <summary>Presses a chord such as "ctrl+shift+s", "alt+f4" or "enter".</summary>
    public void PressChord(string chord)
    {
        var codes = new List<ushort>();
        foreach (var part in chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (NamedKeys.TryGetValue(part, out var vk)) codes.Add(vk);
            else if (part.Length >= 2 && part[0] is 'f' or 'F' && int.TryParse(part[1..], out var n) && n is >= 1 and <= 24) codes.Add((ushort)(0x6F + n));
            else if (part.Length == 1 && Native.VkKeyScan(part[0]) is var scan && scan != -1) codes.Add((ushort)(scan & 0xFF));
            else throw new McpToolException($"Unknown key '{part}'.");
        }

        if (codes.Count == 0) throw new McpToolException("No key given.");

        Begin("Pressing " + chord);
        CheckKeyboardTarget();
        static uint Flags(ushort vk, bool up) => (ExtendedKeys.Contains(vk) ? Native.KeyExtended : 0) | (up ? Native.KeyUp : 0);
        var seq = codes.Select(c => Key(c, 0, Flags(c, false)))
            .Concat(Enumerable.Reverse(codes).Select(c => Key(c, 0, Flags(c, true))))
            .ToArray();
        Send(seq);
    }

    // ---- Windows ----------------------------------------------------------------------------

    public IReadOnlyList<(nint Hwnd, string Title, string Process)> Windows()
    {
        var found = new List<(nint, string, string)>();
        var nameCache = new Dictionary<uint, string>();
        Native.EnumWindows((hwnd, _) =>
        {
            if (Native.IsWindowVisible(hwnd) && Native.WindowTitle(hwnd) is { Length: > 0 } title)
            {
                Native.GetWindowThreadProcessId(hwnd, out var pid);
                if (pid == (uint)Environment.ProcessId) return true; // the pill
                if (!nameCache.TryGetValue(pid, out var name))
                {
                    name = ProcessNameOf(pid) ?? "?";
                    nameCache[pid] = name;
                }

                found.Add((hwnd, title, name));
            }

            return true;
        }, 0);
        return found;
    }

    public nint? FindWindow(string titlePart) =>
        Windows().FirstOrDefault(w => w.Title.Contains(titlePart, StringComparison.OrdinalIgnoreCase)) is { Hwnd: not 0 } w
            ? w.Hwnd
            : null;

    private nint RequireWindow(string titlePart) =>
        FindWindow(titlePart) ?? throw new McpToolException($"No visible window titled like '{titlePart}'. See computer_list_windows.");

    public string Focus(string titlePart)
    {
        var hwnd = RequireWindow(titlePart);
        Begin($"Bringing \"{Native.WindowTitle(hwnd)}\" forward");
        if (Native.IsIconic(hwnd)) Native.ShowWindow(hwnd, Native.SwRestore);
        Native.SetForegroundWindow(hwnd);
        return $"Focused \"{Native.WindowTitle(hwnd)}\".";
    }

    /// <summary>Moves, resizes, minimizes, maximizes or restores a window. Positions and sizes are screenshot pixels.</summary>
    public string Window(string titlePart, string action, int? x, int? y, int? width, int? height)
    {
        var hwnd = RequireWindow(titlePart);
        var title = Native.WindowTitle(hwnd);
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (!_selfElevated && Native.IsElevated(pid) == true)
        {
            throw new McpToolException($"\"{title}\" runs as administrator; Codale can't control it unless Codale is started as administrator.");
        }

        Begin($"{char.ToUpperInvariant(action[0])}{action[1..]} \"{title}\"");
        switch (action)
        {
            case "minimize":
                Native.ShowWindow(hwnd, Native.SwMinimize);
                return $"Minimized \"{title}\".";
            case "maximize":
                Native.ShowWindow(hwnd, Native.SwMaximize);
                return $"Maximized \"{title}\".";
            case "restore":
                Native.ShowWindow(hwnd, Native.SwRestore);
                return $"Restored \"{title}\".";
            case "move" or "resize":
                if (Native.IsIconic(hwnd) || Native.IsZoomed(hwnd)) Native.ShowWindow(hwnd, Native.SwRestore);
                var flags = Native.SwpNoZOrder | Native.SwpNoActivate;
                int sx = 0, sy = 0, sw = 0, sh = 0;
                if (x is { } px && y is { } py) (sx, sy) = ToScreen(px, py);
                else flags |= Native.SwpNoMove;
                if (width is { } w && height is { } h) (sw, sh) = ((int)Math.Round(w * _scale), (int)Math.Round(h * _scale));
                else flags |= Native.SwpNoSize;
                if ((flags & Native.SwpNoMove) != 0 && (flags & Native.SwpNoSize) != 0)
                {
                    throw new McpToolException("Give x and y to move, and/or width and height to resize (screenshot pixels).");
                }

                Native.SetWindowPos(hwnd, 0, sx, sy, sw, sh, flags);
                return $"{(action == "move" ? "Moved" : "Resized")} \"{title}\". Take a new screenshot.";
            default:
                throw new McpToolException("action must be move, resize, minimize, maximize or restore.");
        }
    }

    /// <summary>Asks a window to close, as its close button would (it may still ask to save).</summary>
    public string Close(string titlePart)
    {
        var hwnd = RequireWindow(titlePart);
        var title = Native.WindowTitle(hwnd);
        if (IsCodaleWindow(hwnd)) throw new McpToolException("Codale's own windows can't be closed from here.");
        Begin($"Closing \"{title}\"");
        Native.PostMessage(hwnd, Native.WmClose, 0, 0);
        Thread.Sleep(500);
        return Native.IsWindow(hwnd) && Native.IsWindowVisible(hwnd)
            ? $"Asked \"{title}\" to close; it is still open (it may be asking to save). Take a screenshot."
            : $"Closed \"{title}\".";
    }

    /// <summary>Starts an app, file or URL with its default handler and waits briefly for a new window.</summary>
    public string Open(string target, string? arguments)
    {
        Begin("Opening " + target);
        var before = Windows().Select(w => w.Hwnd).ToHashSet();
        try
        {
            using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true, Arguments = arguments ?? "" });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            throw new McpToolException($"Could not open '{target}': {ex.Message}");
        }

        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(400);
            if (Windows().FirstOrDefault(w => !before.Contains(w.Hwnd)) is { Hwnd: not 0 } opened)
            {
                Thread.Sleep(300);
                return $"Opened {target}: window \"{Native.WindowTitle(opened.Hwnd)}\" ({opened.Process}). Take a screenshot to see it.";
            }
        }

        return $"Started {target}, but no new window appeared within 15 s (it may reuse an existing window or still be loading). Check computer_list_windows.";
    }

    // ---- UI Automation ----------------------------------------------------------------------

    public string FindElements(string titlePart, string? name, string? type)
    {
        var hwnd = RequireWindow(titlePart);
        var elements = UiAutomation.Find(hwnd, name, type);
        var header = _lastWidth == 0 ? "(Take a computer_screenshot to make these positions match a picture.)\n" : "";
        return header + UiAutomation.Describe(elements, (sx, sy) => ToImage(sx, sy));
    }

    public string ClickElement(string titlePart, string name, string? type, int index)
    {
        var hwnd = RequireWindow(titlePart);
        var matches = UiAutomation.Find(hwnd, name, type)
            .OrderByDescending(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || e.AutomationId.Equals(name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count == 0)
        {
            throw new McpToolException($"No control named like \"{name}\" in that window. List them with computer_find.");
        }

        var element = matches.ElementAtOrDefault(Math.Max(0, index)) ?? throw new McpToolException($"Only {matches.Count} match(es); index {index} is out of range.");
        if (!element.Enabled) throw new McpToolException($"{element.Type} \"{element.Name}\" is disabled.");

        Begin($"Pressing {element.Type} \"{element.Name}\"");
        CheckTarget(hwnd, "that window");
        try
        {
            if (UiAutomation.Press(element.Native) is { } how)
            {
                return $"{element.Type} \"{element.Name}\" {how}.";
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Windows.Automation.ElementNotAvailableException or System.Windows.Automation.ElementNotEnabledException)
        {
            // Fall back to a real click below.
        }

        var b = element.Bounds;
        ClickScreen((int)(b.Left + b.Width / 2), (int)(b.Top + b.Height / 2));
        return $"Clicked {element.Type} \"{element.Name}\".";
    }

    // ---- Clipboard --------------------------------------------------------------------------

    public string Clipboard(string action, string? text)
    {
        string? result = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                switch (action)
                {
                    case "get":
                        result = System.Windows.Forms.Clipboard.ContainsText() ? System.Windows.Forms.Clipboard.GetText() : "";
                        break;
                    case "set":
                        if (string.IsNullOrEmpty(text)) System.Windows.Forms.Clipboard.Clear();
                        else System.Windows.Forms.Clipboard.SetText(text);
                        result = "set";
                        break;
                    default:
                        throw new McpToolException("action must be get or set.");
                }
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(5))) throw new McpToolException("The clipboard is busy (another app holds it). Try again.");
        if (error is McpToolException tool) throw tool;
        if (error is not null) throw new McpToolException("Could not use the clipboard: " + error.Message);
        return action == "get"
            ? result is { Length: > 0 } t ? (t.Length > 20000 ? t[..20000] + "\n...(truncated)" : t) : "(the clipboard holds no text)"
            : "Clipboard set.";
    }
}
