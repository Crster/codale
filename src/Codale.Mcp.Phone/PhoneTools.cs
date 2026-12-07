using System.Text;
using System.Text.RegularExpressions;

namespace Codale.Mcp.Phone;

internal static partial class PhoneTools
{
    private const int MaxLogChars = 40_000;

    private static readonly (string, string, string) Serial =
        ("serial", "string", "Optional device serial from phone_devices. Omit when exactly one device is connected.");

    private static readonly (string, string, string) X = ("x", "number", "Horizontal position in pixels of the latest phone_screenshot (phone_ui_tree centers use the same space).");
    private static readonly (string, string, string) Y = ("y", "number", "Vertical position in pixels of the latest phone_screenshot (phone_ui_tree centers use the same space).");
    private static readonly (string, string, string) Package = ("package", "string", "Android application id, e.g. com.example.app.");

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$")]
    private static partial Regex PackagePattern();

    [GeneratedRegex(@"^[A-Za-z0-9_]+$")]
    private static partial Regex WordPattern();

    private static string RequirePackage(McpArgs a) =>
        a.RequiredString("package") is var p && PackagePattern().IsMatch(p)
            ? p
            : throw new McpToolException($"'{a.String("package")}' is not an application id (like com.example.app).");

    private static string RequireWord(string value, string what) =>
        WordPattern().IsMatch(value) ? value : throw new McpToolException($"'{value}' is not a valid {what}.");

    private static Task<IReadOnlyList<McpContent>> Done(string text) => McpTool.Text(text);

    private static IEnumerable<(string, string, string)> With(params (string, string, string)[] props) => [Serial, .. props];

    /// <summary>A screenshot-pixel argument as a device pixel.</summary>
    private static int Px(McpArgs a, string name, double scale) => ScreenImage.ToScreen(a.RequiredInt(name), scale);

    /// <summary>A value as one single-quoted word for the device shell.</summary>
    internal static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''") + "'";

    /// <summary>The current screen's <c>uiautomator dump</c>, retried while the UI settles.</summary>
    private static async Task<string> DumpAsync(Adb adb, string serial, CancellationToken ct, int attempts = 3)
    {
        // /dev/tty is unreliable on recent Android; dump to a file and read it back.
        await adb.EnsureAwakeAsync(serial, ct);
        const string dump = "uiautomator dump /sdcard/codale_window.xml >/dev/null 2>&1; cat /sdcard/codale_window.xml";
        var xml = "";
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            xml = (await adb.TryShellAsync(serial, dump, ct)).Output;
            if (xml.Contains("<hierarchy", StringComparison.Ordinal))
            {
                return xml;
            }

            await Task.Delay(700, ct);
        }

        throw new McpToolException("The device returned no UI hierarchy (the screen may be off, locked or animating). Try phone_screenshot instead.");
    }

    /// <summary>
    /// One line on whether the phone takes input from adb, with the fix when it does not. The probe presses
    /// KEYCODE_UNKNOWN, which does nothing but still goes through the injection check Xiaomi and Oppo apply.
    /// </summary>
    private static async Task<string> SetupCheckAsync(Adb adb, string serial, CancellationToken ct)
    {
        var (_, props) = await adb.TryShellAsync(serial, "getprop ro.product.manufacturer; getprop ro.miui.ui.version.name; getprop ro.mi.os.version.name", ct, TimeSpan.FromSeconds(10));
        var values = props.Split('\n', StringSplitOptions.TrimEntries);
        var maker = values.ElementAtOrDefault(0) ?? "";
        var xiaomi = values.Skip(1).Any(v => v.Length > 0) || maker.Equals("Xiaomi", StringComparison.OrdinalIgnoreCase);
        string input;
        try
        {
            await adb.InputAsync(serial, "input keyevent 0", ct);
            input = "input: OK";
        }
        catch (McpToolException ex)
        {
            input = "input: BLOCKED (fix: " + ex.Message + ")";
        }

        var notes = new List<string> { input };
        if (xiaomi) notes.Add("Xiaomi/MIUI: before phone_install, turn on Developer options > \"Install via USB\"");
        if (maker.Equals("samsung", StringComparison.OrdinalIgnoreCase)) notes.Add("Samsung: Auto Blocker must be off for installs");
        return string.Join("; ", notes);
    }

    public static IReadOnlyList<McpTool> Create(Adb adb)
    {
        // Resolves the target device, then runs the handler against it.
        static Func<McpArgs, CancellationToken, Task<IReadOnlyList<McpContent>>> OnDevice(
            Adb adb, Func<string, McpArgs, CancellationToken, Task<IReadOnlyList<McpContent>>> run) =>
            async (a, ct) => await run(await adb.ResolveAsync(a.String("serial"), ct), a, ct);

        static async Task<IReadOnlyList<McpContent>> Text(Task<string> output) => [McpContent.FromText(await output)];

        return
        [
            new("phone_devices",
                "List connected Android devices and emulators (serial, state, model) and the emulator AVDs that can be started. Start here; a device must show state 'device' to be usable ('unauthorized' means accept the USB debugging prompt on the phone).",
                McpTool.Schema(),
                async (_, ct) =>
                {
                    var sb = new StringBuilder();
                    var devices = await adb.DevicesAsync(ct);
                    sb.AppendLine("Devices:");
                    foreach (var (serial, state, detail) in devices)
                    {
                        sb.AppendLine($"  {serial}  {state}  {detail}".TrimEnd());
                        if (state == "device")
                        {
                            try
                            {
                                sb.AppendLine("    setup: " + await SetupCheckAsync(adb, serial, ct));
                            }
                            catch (McpToolException ex)
                            {
                                sb.AppendLine("    setup: could not check (" + ex.Message + ")");
                            }
                        }
                        else if (state == "unauthorized")
                        {
                            sb.AppendLine("    setup: unlock the phone and accept the \"Allow USB debugging\" prompt.");
                        }
                    }

                    if (devices.Count == 0)
                    {
                        sb.AppendLine("  (none)");
                    }

                    try
                    {
                        var avds = (await adb.RunEmulatorAsync(["-list-avds"], ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        sb.AppendLine("Emulator AVDs: " + (avds.Length == 0 ? "(none)" : string.Join(", ", avds)));
                    }
                    catch (McpToolException)
                    {
                        sb.AppendLine("Emulator AVDs: (emulator tool not found)");
                    }

                    return [McpContent.FromText(sb.ToString().TrimEnd())];
                }),

            new("phone_connect",
                "Connect a real phone over Wi-Fi (Wireless debugging). First time: action 'pair' with the pairing address and 6-digit code shown under Developer options > Wireless debugging > Pair device with pairing code. Then action 'connect' with the IP:port shown on the Wireless debugging screen (a different port than pairing). 'disconnect' drops it. After connecting it appears in phone_devices.",
                McpTool.Schema(
                    [
                        ("action", "string", "pair, connect or disconnect."),
                        ("address", "string", "IP:port, e.g. 192.168.1.20:37215. For pair, the pairing address; for connect, the connection address."),
                        ("code", "string", "The 6-digit pairing code (pair only)."),
                    ],
                    "action", "address"),
                async (a, ct) =>
                {
                    var action = a.RequiredKeyword("action");
                    var address = a.RequiredString("address").Trim();
                    if (!Regex.IsMatch(address, @"^[A-Za-z0-9.\-]+:\d{1,5}$"))
                    {
                        throw new McpToolException($"'{address}' is not an address like 192.168.1.20:37215.");
                    }

                    string output;
                    switch (action)
                    {
                        case "pair":
                            var code = a.RequiredString("code").Trim();
                            if (!Regex.IsMatch(code, @"^\d{6}$"))
                            {
                                throw new McpToolException("The pairing code is the 6 digits shown on the phone.");
                            }

                            output = await adb.RunAsync(["pair", address, code], ct);
                            break;
                        case "connect":
                            output = await adb.RunAsync(["connect", address], ct);
                            break;
                        case "disconnect":
                            output = await adb.RunAsync(["disconnect", address], ct);
                            break;
                        default:
                            throw new McpToolException("action must be pair, connect or disconnect.");
                    }

                    // adb exits 0 even when the phone refuses, so the outcome is in the text.
                    var text = output.Trim();
                    return action != "disconnect" && !text.Contains("Successfully", StringComparison.OrdinalIgnoreCase) && !text.Contains("connected to", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("cannot connect", StringComparison.OrdinalIgnoreCase) || text.Contains("failed", StringComparison.OrdinalIgnoreCase)
                        ? throw new McpToolException(text.Length > 0 ? text : "adb gave no answer; check the address and that Wireless debugging is on.")
                        : [McpContent.FromText(text.Length > 0 ? text : "Done.")]; }),

            new("phone_screenshot",
                "Capture the Android screen (JPEG, longest side at most 1280 px). This is how you see the app. ALWAYS take one (or phone_ui_tree) before phone_tap / phone_swipe: " +
                "coordinates are pixels in this screenshot, the same space as phone_ui_tree centers. For small text or icons use phone_zoom on an area instead of guessing.",
                McpTool.Schema(With()),
                OnDevice(adb, async (s, _, ct) =>
                {
                    var png = await adb.ScreencapAsync(s, ct);
                    var image = ScreenImage.Shrink(png, await adb.ScaleAsync(s, ct));
                    return [McpContent.FromText(ScreenImage.Describe("the phone screen", image)), image.ToContent()];
                })),

            new("phone_zoom",
                "A close-up picture of one area of the phone screen at full detail, to read small text or tell icons apart. The box is in pixels of the latest phone_screenshot; " +
                "tap coordinates still refer to the full screenshot, not to this close-up.",
                McpTool.Schema(With(("x", "number", "Left edge of the area, in screenshot pixels."), ("y", "number", "Top edge, in screenshot pixels."),
                    ("width", "number", "Width of the area, in screenshot pixels."), ("height", "number", "Height of the area, in screenshot pixels.")), "x", "y", "width", "height"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var scale = await adb.ScaleAsync(s, ct);
                    var png = await adb.ScreencapAsync(s, ct);
                    using var ms = new MemoryStream(png);
                    using var bmp = new System.Drawing.Bitmap(ms);
                    var region = new System.Drawing.Rectangle(Px(a, "x", scale), Px(a, "y", scale), Px(a, "width", scale), Px(a, "height", scale));
                    var image = ScreenImage.Crop(bmp, region);
                    return [McpContent.FromText($"Close-up of {a.RequiredInt("x")},{a.RequiredInt("y")} {a.RequiredInt("width")}x{a.RequiredInt("height")} (screenshot pixels), shown at {image.Width}x{image.Height}px. Tap positions still use the full screenshot's coordinates."), image.ToContent()];
                })),

            new("phone_ui_tree",
                "Read the current screen as text: one line per element with its text, content description, resource id and tap center (x,y) in screenshot pixels. " +
                "Cheaper and more precise than a screenshot for finding what to tap; pair with phone_tap using the center, or use phone_tap_text directly.",
                McpTool.Schema(With()),
                OnDevice(adb, async (s, _, ct) => [McpContent.FromText(UiTree.Parse(await DumpAsync(adb, s, ct), await adb.ScaleAsync(s, ct)))])),

            new("phone_tap", "Tap the screen at a position in pixels of the latest phone_screenshot (or a phone_ui_tree center).",
                McpTool.Schema(With(X, Y), "x", "y"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var scale = await adb.ScaleAsync(s, ct);
                    int x = Px(a, "x", scale), y = Px(a, "y", scale);
                    await adb.InputAsync(s, $"input tap {x} {y}", ct);
                    return await Done($"Tapped at {a.RequiredInt("x")},{a.RequiredInt("y")} (device {x},{y}).");
                })),

            new("phone_tap_text",
                "Tap an element found by its visible text, content description or resource id (from the current UI tree), without measuring coordinates. " +
                "Exact matches win over partial ones; index picks among several equal matches.",
                McpTool.Schema(With(("text", "string", "Visible text, content description or resource id (e.g. Sign in, or com.example:id/login)."),
                    ("index", "number", "Which match to tap when several are equally good, 0-based (default 0)."),
                    ("long", "boolean", "Long-press instead of tapping.")), "text"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var query = a.RequiredString("text");
                    var nodes = UiTree.Nodes(await DumpAsync(adb, s, ct));
                    var node = UiTree.Find(nodes, query, a.Int("index") ?? 0)
                        ?? throw new McpToolException($"Nothing on the screen matches \"{query}\". Read phone_ui_tree to see what is there, or scroll with phone_scroll.");
                    await adb.InputAsync(s, a.Bool("long") == true
                        ? $"input swipe {node.CenterX} {node.CenterY} {node.CenterX} {node.CenterY} 800"
                        : $"input tap {node.CenterX} {node.CenterY}", ct);
                    var scale = await adb.ScaleAsync(s, ct);
                    return await Done($"{(a.Bool("long") == true ? "Long-pressed" : "Tapped")} {node.Class} {node.Label} at {ScreenImage.ToImage(node.CenterX, scale)},{ScreenImage.ToImage(node.CenterY, scale)}.");
                })),

            new("phone_double_tap",
                "Double-tap at a position in screenshot pixels: zooms in maps, photos and web pages that support it, or selects a word. " +
                "A real two-finger pinch is not possible over plain adb; this is the zoom gesture available.",
                McpTool.Schema(With(X, Y), "x", "y"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var scale = await adb.ScaleAsync(s, ct);
                    int x = Px(a, "x", scale), y = Px(a, "y", scale);

                    // Each 'input' starts a VM; started side by side, the two taps land inside the double-tap window.
                    await adb.InputAsync(s, $"input tap {x} {y} & sleep 0.12; input tap {x} {y}; wait", ct);
                    return await Done($"Double-tapped at {a.RequiredInt("x")},{a.RequiredInt("y")}.");
                })),

            new("phone_long_press", "Press and hold at a position in screenshot pixels (context menus, drag handles).",
                McpTool.Schema(With(X, Y, ("duration_ms", "number", "Hold time in milliseconds (default 800).")), "x", "y"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var scale = await adb.ScaleAsync(s, ct);
                    int x = Px(a, "x", scale), y = Px(a, "y", scale);
                    await adb.InputAsync(s, $"input swipe {x} {y} {x} {y} {Math.Clamp(a.Int("duration_ms") ?? 800, 100, 10_000)}", ct);
                    return await Done("Long-pressed.");
                })),

            new("phone_swipe", "Swipe from one position to another in screenshot pixels: pull to refresh, page between screens, drag. To scroll a list, phone_scroll is simpler. To scroll down, swipe upward.",
                McpTool.Schema(With(("x1", "number", "Start X."), ("y1", "number", "Start Y."), ("x2", "number", "End X."), ("y2", "number", "End Y."),
                    ("duration_ms", "number", "Swipe time in milliseconds (default 300).")), "x1", "y1", "x2", "y2"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var scale = await adb.ScaleAsync(s, ct);
                    await adb.InputAsync(s, $"input swipe {Px(a, "x1", scale)} {Px(a, "y1", scale)} {Px(a, "x2", scale)} {Px(a, "y2", scale)} {Math.Clamp(a.Int("duration_ms") ?? 300, 50, 10_000)}", ct);
                    return await Done($"Swiped from {a.RequiredInt("x1")},{a.RequiredInt("y1")} to {a.RequiredInt("x2")},{a.RequiredInt("y2")}.");
                })),

            new("phone_scroll",
                "Scroll the screen in a direction, optionally until some text appears (it stops early when the text shows up or the list stops moving). " +
                "direction is where the content moves into view: down shows what is below.",
                McpTool.Schema(With(("direction", "string", "down (default), up, left or right."),
                    ("until_text", "string", "Keep scrolling until this text, description or id is on the screen."),
                    ("max_swipes", "number", "Most swipes to try (default 1, or 8 with until_text; max 20."))),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var direction = (a.String("direction") ?? "down").Trim().ToLowerInvariant();
                    if (direction is not ("down" or "up" or "left" or "right"))
                    {
                        throw new McpToolException("direction must be down, up, left or right.");
                    }

                    var until = a.String("until_text") is { Length: > 0 } u ? u : null;
                    var max = Math.Clamp(a.Int("max_swipes") ?? (until is null ? 1 : 8), 1, 20);
                    var xml = await DumpAsync(adb, s, ct);
                    for (var swipe = 0; ; swipe++)
                    {
                        if (until is not null && UiTree.Find(UiTree.Nodes(xml), until) is { } found)
                        {
                            var scale = await adb.ScaleAsync(s, ct);
                            return await Done($"Found {found.Label} after {swipe} swipe(s), at {ScreenImage.ToImage(found.CenterX, scale)},{ScreenImage.ToImage(found.CenterY, scale)}.");
                        }

                        if (swipe >= max)
                        {
                            return await Done(until is null ? $"Scrolled {direction} {swipe} time(s)." : $"\"{until}\" did not appear after {swipe} swipe(s).");
                        }

                        var (w, h) = UiTree.Extent(xml);
                        if (w <= 0 || h <= 0) (w, h) = await adb.ScreenSizeAsync(s, ct);
                        var (x1, y1, x2, y2) = direction switch
                        {
                            "down" => (w / 2, h * 7 / 10, w / 2, h * 3 / 10),
                            "up" => (w / 2, h * 3 / 10, w / 2, h * 7 / 10),
                            "right" => (w * 8 / 10, h / 2, w * 2 / 10, h / 2),
                            _ => (w * 2 / 10, h / 2, w * 8 / 10, h / 2),
                        };
                        await adb.InputAsync(s, $"input swipe {x1} {y1} {x2} {y2} 350", ct);
                        await Task.Delay(450, ct);
                        var next = await DumpAsync(adb, s, ct);
                        if (next == xml)
                        {
                            return await Done(until is null
                                ? $"Scrolled {direction}; the screen did not change, so the end of the list is reached."
                                : $"Reached the end of the list after {swipe + 1} swipe(s) without finding \"{until}\".");
                        }

                        xml = next;
                    }
                })),

            new("phone_wait_for",
                "Wait until some text (or description / id) is on the screen, or an app is in the foreground, after an action that loads. Use it instead of repeated screenshots.",
                McpTool.Schema(With(("text", "string", "Text, description or resource id to wait for."), ("package", "string", "Application id that should be in the foreground."),
                    ("timeout_seconds", "number", "How long to wait (default 15, max 60)."))),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var text = a.String("text") is { Length: > 0 } t ? t : null;
                    var package = a.String("package") is { Length: > 0 } ? RequirePackage(a) : null;
                    if (text is null && package is null)
                    {
                        throw new McpToolException("Give text or package to wait for.");
                    }

                    var deadline = DateTime.UtcNow.AddSeconds(Math.Clamp(a.Int("timeout_seconds") ?? 15, 1, 60));
                    while (true)
                    {
                        var packageOk = package is null || (await adb.TryShellAsync(s, "dumpsys window | grep -E 'mCurrentFocus|mFocusedApp'", ct)).Output.Contains(package + "/", StringComparison.Ordinal);
                        var textOk = text is null || (packageOk && UiTree.Find(UiTree.Nodes(await DumpAsync(adb, s, ct, attempts: 1)), text) is not null);
                        if (packageOk && textOk)
                        {
                            return await Done(text is null ? $"{package} is in the foreground." : $"\"{text}\" is on the screen.");
                        }

                        if (DateTime.UtcNow >= deadline)
                        {
                            throw new McpToolException($"Timed out waiting for {(text is null ? package : $"\"{text}\"")}. Take a phone_screenshot to see what the phone shows.");
                        }

                        await Task.Delay(700, ct);
                    }
                })),

            new("phone_open_url",
                "Open a web address or an app deep link on the phone (an android.intent.action.VIEW intent), e.g. https://example.com or myapp://orders/42.",
                McpTool.Schema(With(("url", "string", "The URL or deep link."), ("package", "string", "Optional application id that should handle it.")), "url"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var url = a.RequiredString("url").Trim();
                    if (url.Any(char.IsControl) || !Regex.IsMatch(url, @"^[A-Za-z][A-Za-z0-9+.\-]*:"))
                    {
                        throw new McpToolException($"'{url}' is not a URL or deep link (scheme:...).");
                    }

                    var target = a.String("package") is { Length: > 0 } ? " " + RequirePackage(a) : "";
                    await adb.EnsureAwakeAsync(s, ct);
                    var (code, output, error) = await adb.RawAsync(Adb.ForDevice(s, "shell", $"am start -W -a android.intent.action.VIEW -d {ShellQuote(url)}{target}"), ct);
                    var all = (output + "\n" + error).Trim();
                    return code != 0 || all.Contains("Error", StringComparison.Ordinal)
                        ? throw new McpToolException("The phone could not open it: " + all)
                        : await Done($"Opened {url}.");
                })),

            new("phone_rotate", "Rotate the screen: portrait, landscape, or auto (follow the sensor again).",
                McpTool.Schema(With(("mode", "string", "portrait, landscape, reverse-portrait, reverse-landscape or auto.")), "mode"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var command = a.RequiredKeyword("mode") switch
                    {
                        "auto" => "settings put system accelerometer_rotation 1",
                        "portrait" => "settings put system accelerometer_rotation 0; settings put system user_rotation 0",
                        "landscape" => "settings put system accelerometer_rotation 0; settings put system user_rotation 1",
                        "reverse-portrait" => "settings put system accelerometer_rotation 0; settings put system user_rotation 2",
                        "reverse-landscape" => "settings put system accelerometer_rotation 0; settings put system user_rotation 3",
                        _ => throw new McpToolException("mode must be portrait, landscape, reverse-portrait, reverse-landscape or auto."),
                    };
                    await adb.ShellAsync(s, command, ct);
                    await Task.Delay(600, ct);
                    return await Done("Rotation set. Take a new phone_screenshot: positions change with the rotation.");
                })),

            new("phone_type",
                "Type text into the focused field (tap the field first). Single line; use phone_key ENTER to submit. Plain ASCII is typed as keys. " +
                "Other characters (accents, emoji, non-Latin scripts) are pasted through the clipboard, which many phones (Android 10+) do not allow over adb; you then get an error saying so.",
                McpTool.Schema(With(("text", "string", "The text to type.")), "text"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var text = a.RequiredString("text");
                    if (text.All(c => c is >= ' ' and <= '~' or '\r' or '\n'))
                    {
                        await adb.InputAsync(s, "input text " + InputText.Escape(text), ct);
                        return await Done("Typed.");
                    }

                    if (text.Contains('\n'))
                    {
                        throw new McpToolException("phone_type cannot send a newline; type the text, then call phone_key with ENTER.");
                    }

                    // No helper app: only a phone whose clipboard service takes text from the shell can paste it.
                    var (code, output, error) = await adb.RawAsync(Adb.ForDevice(s, "shell", "cmd clipboard set-primary-clip-text " + ShellQuote(text)), ct);
                    var said = (output + " " + error).Trim();
                    if (code != 0 || said.Contains("Unknown", StringComparison.OrdinalIgnoreCase) || said.Contains("No shell command", StringComparison.OrdinalIgnoreCase)
                        || said.Contains("Exception", StringComparison.Ordinal) || said.Contains("rror", StringComparison.Ordinal))
                    {
                        throw new McpToolException(
                            "This phone doesn't allow setting the clipboard over adb, so text with non-ASCII characters can't be typed without a helper keyboard app. " +
                            "Type an ASCII version instead, or ask the user to type it on the phone.");
                    }

                    await adb.InputAsync(s, "input keyevent KEYCODE_PASTE", ct);
                    return await Done("Pasted the text through the clipboard. Check it with phone_ui_tree: some apps ignore paste.");
                })),

            new("phone_key", "Press a hardware or navigation key: HOME, BACK, ENTER, APP_SWITCH, TAB, DEL, VOLUME_UP, POWER, DPAD_DOWN, or a numeric keycode. Name without the KEYCODE_ prefix.",
                McpTool.Schema(With(("key", "string", "Key name, e.g. BACK, or a numeric keycode.")), "key"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var key = RequireWord(a.RequiredString("key").Trim().ToUpperInvariant(), "key name");
                    await adb.InputAsync(s, "input keyevent " + (int.TryParse(key, out _) || key.StartsWith("KEYCODE_") ? key : "KEYCODE_" + key), ct);
                    return await Done($"Pressed {key}.");
                })),

            new("phone_launch_app", "Launch an installed app by application id (its launcher activity, or a specific activity).",
                McpTool.Schema(With(Package, ("activity", "string", "Optional activity, e.g. .MainActivity, to start instead of the launcher activity.")), "package"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var pkg = RequirePackage(a);
                    await adb.EnsureAwakeAsync(s, ct);
                    var activity = a.String("activity");
                    return activity is { Length: > 0 }
                        ? !Regex.IsMatch(activity, @"^[A-Za-z0-9_.$]+$")
                            ? throw new McpToolException($"'{activity}' is not an activity name.")
                            : await Text(adb.ShellAsync(s, $"am start -n {pkg}/{activity}", ct))
                        : await Text(adb.ShellAsync(s, $"monkey -p {pkg} -c android.intent.category.LAUNCHER 1", ct)); })),

            new("phone_stop_app", "Force-stop an app (cold start on the next launch).",
                McpTool.Schema(With(Package), "package"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    await adb.ShellAsync(s, "am force-stop " + RequirePackage(a), ct);
                    return await Done("Stopped.");
                })),

            new("phone_current_app", "Report which app and activity is in the foreground.",
                McpTool.Schema(With()),
                OnDevice(adb, async (s, _, ct) =>
                {
                    foreach (var command in new[]
                    {
                        "dumpsys window | grep -E 'mCurrentFocus|mFocusedApp'",
                        "dumpsys activity activities | grep -E 'topResumedActivity|ResumedActivity'",
                    })
                    {
                        var (_, output) = await adb.TryShellAsync(s, command, ct);
                        if (output.Contains("null", StringComparison.Ordinal) && !output.Contains('/'))
                        {
                            continue;
                        }

                        if (output.Trim().Length > 0)
                        {
                            return [McpContent.FromText(output.TrimEnd())];
                        }
                    }

                    return [McpContent.FromText("No foreground app found (the screen may be off or locked).")];
                })),

            new("phone_logcat",
                "Read recent device logs (logcat), newest last. Filter by app (its process), tag and minimum priority to find a crash or your own log lines. Check it after launching a freshly installed build.",
                McpTool.Schema(With(
                    ("package", "string", "Only lines from this app's running process."),
                    ("tag", "string", "Only this log tag."),
                    ("priority", "string", "Minimum priority: V, D, I, W (default), E or F."),
                    ("lines", "number", "How many recent lines to read (default 200)."),
                    ("clear", "boolean", "Clear the log buffer after reading."))),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var priority = (a.String("priority") ?? "W").Trim().ToUpperInvariant();
                    if (priority.Length != 1 || "VDIWEF".IndexOf(priority[0]) < 0)
                    {
                        throw new McpToolException("priority must be one of V, D, I, W, E, F.");
                    }

                    var command = new StringBuilder($"logcat -d -t {Math.Clamp(a.Int("lines") ?? 200, 1, 5000)}");
                    if (a.String("package") is { Length: > 0 })
                    {
                        _ = RequirePackage(a);
                        var pid = (await adb.TryShellAsync(s, $"pidof {a.String("package")}", ct)).Output.Trim().Split(' ')[0];
                        if (pid.Length == 0)
                        {
                            return await Done($"{a.String("package")} is not running, so it has no log lines. Launch it first (phone_launch_app).");
                        }

                        command.Append(" --pid=").Append(RequireWord(pid, "process id"));
                    }

                    command.Append(a.String("tag") is { Length: > 0 } tag ? $" {RequireWord(tag, "tag")}:{priority} *:S" : $" *:{priority}");
                    var log = await adb.ShellAsync(s, command.ToString(), ct);
                    if (a.Bool("clear") == true)
                    {
                        await adb.ShellAsync(s, "logcat -c", ct);
                    }

                    if (log.Length > MaxLogChars)
                    {
                        log = "...(older lines cut)\n" + log[^MaxLogChars..];
                    }

                    return await Done(log.Length == 0 ? "(no matching log lines)" : log.TrimEnd());
                })),

            new("phone_port_forward",
                "Connect ports between the phone and this computer. direction 'reverse' lets the phone reach a dev server on this machine at localhost:PORT (Metro 8081, Flutter, Vite); 'forward' exposes a phone port here. Also 'list' and 'remove'.",
                McpTool.Schema(With(
                    ("direction", "string", "reverse (phone -> computer), forward (computer -> phone), or list."),
                    ("local_port", "number", "Port on the receiving side of the connection."),
                    ("remote_port", "number", "Port on the other side (default: same as local_port)."),
                    ("remove", "boolean", "Remove this mapping instead of adding it.")), "direction"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var direction = a.RequiredKeyword("direction");
                    if (direction is not ("reverse" or "forward" or "list"))
                    {
                        throw new McpToolException("direction must be reverse, forward or list.");
                    }

                    if (direction == "list")
                    {
                        var reverse = await adb.RunAsync(Adb.ForDevice(s, "reverse", "--list"), ct);
                        var forward = await adb.RunAsync(Adb.ForDevice(s, "forward", "--list"), ct);
                        return [McpContent.FromText($"reverse:\n{reverse.Trim()}\nforward:\n{forward.Trim()}")];
                    }

                    var local = a.RequiredInt("local_port");
                    var remote = a.Int("remote_port") ?? local;
                    if (a.Bool("remove") == true)
                    {
                        await adb.RunAsync(Adb.ForDevice(s, direction, "--remove", $"tcp:{local}"), ct);
                        return await Done("Removed.");
                    }

                    // adb reverse DEVICE_PORT HOST_PORT; adb forward HOST_PORT DEVICE_PORT.
                    await adb.RunAsync(Adb.ForDevice(s, direction, $"tcp:{local}", $"tcp:{remote}"), ct);
                    return await Done(direction == "reverse"
                        ? $"The phone's localhost:{local} now reaches this computer's port {remote}."
                        : $"This computer's localhost:{local} now reaches the phone's port {remote}.");
                })),

            new("phone_install", "Install (or reinstall, keeping data) an .apk from the project folder on the device. Build it first, e.g. with gradlew assembleDebug; for a gradle project 'gradlew installDebug' builds and installs in one step through the shell.",
                McpTool.Schema(With(("apk", "string", "Path to the .apk inside the project directory.")), "apk"),
                OnDevice(adb, async (s, a, ct) =>
                {
                    var apk = Adb.ConfineToProject(a.RequiredString("apk"));
                    if (!File.Exists(apk))
                    {
                        throw new McpToolException($"No such file: {apk}");
                    }

                    // adb reports a refused install in its text (and sometimes exits 0), so the text decides.
                    var (code, output, error) = await adb.RawAsync(Adb.ForDevice(s, "install", "-r", "-t", apk), ct, TimeSpan.FromMinutes(5));
                    return AdbErrors.Install(code, output + "\n" + error) is { } fix
                        ? throw new McpToolException(fix)
                        : [McpContent.FromText($"Installed {Path.GetFileName(apk)}.")]; })),

            new("phone_uninstall", "Uninstall an app (and its data) from the device.",
                McpTool.Schema(With(Package), "package"),
                OnDevice(adb, (s, a, ct) => Text(adb.RunAsync(Adb.ForDevice(s, "uninstall", RequirePackage(a)), ct)))),

            new("phone_clear_data", "Clear an app's stored data and cache (like a fresh install without reinstalling).",
                McpTool.Schema(With(Package), "package"),
                OnDevice(adb, (s, a, ct) => Text(adb.ShellAsync(s, "pm clear " + RequirePackage(a), ct)))),

            new("phone_push", "Copy a file from the project folder to the device.",
                McpTool.Schema(With(("local", "string", "Source path inside the project directory."), ("remote", "string", "Destination path on the device, e.g. /sdcard/Download/")), "local", "remote"),
                OnDevice(adb, (s, a, ct) =>
                    Text(adb.RunAsync(Adb.ForDevice(s, "push", Adb.ConfineToProject(a.RequiredString("local")), a.RequiredString("remote")), ct, TimeSpan.FromMinutes(5))))),

            new("phone_pull", "Copy a file from the device into the project folder (e.g. a screenshot or database to inspect).",
                McpTool.Schema(With(("remote", "string", "Source path on the device."), ("local", "string", "Destination path inside the project directory.")), "remote", "local"),
                OnDevice(adb, (s, a, ct) =>
                    Text(adb.RunAsync(Adb.ForDevice(s, "pull", a.RequiredString("remote"), Adb.ConfineToProject(a.RequiredString("local"))), ct, TimeSpan.FromMinutes(5))))),

            new("phone_shell", "Run any command in the device shell (adb shell). For things the other tools do not cover: settings, pm, am, dumpsys, getprop.",
                McpTool.Schema(With(("command", "string", "The shell command to run on the device.")), "command"),
                OnDevice(adb, (s, a, ct) => Text(adb.ShellAsync(s, a.RequiredString("command"), ct)))),

            new("phone_emulator_start", "Start an Android emulator AVD (names from phone_devices) and wait until it has booted. Takes up to two minutes.",
                McpTool.Schema([("avd", "string", "AVD name.")], "avd"),
                async (a, ct) =>
                {
                    // AVD names may contain dots and dashes (Medium_Phone_API_37.0); they are passed as one argument, never through a shell.
                    var avd = a.RequiredString("avd").Trim();
                    if (!Regex.IsMatch(avd, @"^[A-Za-z0-9_.\-]+$"))
                    {
                        throw new McpToolException($"'{avd}' is not a valid AVD name.");
                    }
                    static IEnumerable<string> EmulatorSerials(IEnumerable<(string Serial, string State, string Detail)> devices) =>
                        devices.Where(d => d.Serial.StartsWith("emulator-", StringComparison.Ordinal)).Select(d => d.Serial);

                    var before = EmulatorSerials(await adb.DevicesAsync(ct)).ToHashSet();

                    // Already running this AVD: just wait for it.
                    string? serial = null;
                    foreach (var running in before)
                    {
                        if (await adb.AvdNameAsync(running, ct) == avd)
                        {
                            serial = running;
                            break;
                        }
                    }

                    var launch = serial is null ? Adb.StartEmulator(avd) : null;

                    var deadline = DateTime.UtcNow.AddMinutes(3);
                    while (DateTime.UtcNow < deadline)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (launch?.FailureMessage() is { } failure)
                        {
                            throw new McpToolException(failure);
                        }

                        try
                        {
                            var devices = await adb.DevicesAsync(ct);
                            serial ??= EmulatorSerials(devices).FirstOrDefault(x => !before.Contains(x));
                            if (serial is not null
                                && devices.Any(d => d.Serial == serial && d.State == "device")
                                && (await adb.TryShellAsync(serial, "getprop sys.boot_completed", ct, TimeSpan.FromSeconds(10))).Output.Trim() == "1")
                            {
                                return [McpContent.FromText($"Emulator booted: {serial}")];
                            }
                        }
                        catch (McpToolException)
                        {
                            // adb or the device is not ready yet; keep polling.
                        }

                        await Task.Delay(2000, ct);
                    }

                    throw new McpToolException("The emulator did not finish booting in three minutes; check phone_devices later." +
                        (launch?.Output is { Length: > 0 } tail ? "\nEmulator output:\n" + tail : ""));
                }),
        ];
    }
}