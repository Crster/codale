namespace Codale.Mcp;

/// <summary>
/// What each of Codale's servers tells the model about itself in the <c>initialize</c> reply's
/// <c>instructions</c>, which MCP clients (Claude Code, Gemini CLI and its forks) add to the system
/// prompt. Only sent when the host asks for it (<see cref="Enabled"/>): an agent CLI in a terminal
/// has no other way to learn them, while the panel's own Claude session gets its fuller directive
/// through the system prompt and would otherwise read them twice.
/// </summary>
public static class McpInstructions
{
    /// <summary>Set by the host on servers it hands to an agent CLI running in a terminal.</summary>
    public const string EnvironmentVariable = "CODALE_INSTRUCTIONS";

    public static bool Enabled => Environment.GetEnvironmentVariable(EnvironmentVariable) == "1";

    public const string Panel =
        "You are running inside Codale, an editor whose session panel mirrors your work through this server. " +
        "MANDATORY: You MUST report your progress with the todos_set tool (e.g. todos_set, mcp_codale-panel_todos_set, or mcp__codale-panel__todos_set). " +
        "Call it immediately as your FIRST action when starting any user request, whenever you begin each step, and when the last step finishes. " +
        "Pass the COMPLETE step list every call (2-6 short imperative steps, at most one in_progress, finished ones completed). Do NOT use any other task/todo tools. " +
        "Use artifact_add for a deliverable that is not project source (a report, document, image or data file).";

    public const string Command =
        "list_commands shows the project's saved run commands (Codale's commands menu); run_command runs one by name in a new terminal tab the user can watch, " +
        "and add_command saves a new one (it only saves). Follow a running command with the codale-terminal read_terminal tool and end it with stop_terminal.";

    public const string Terminal =
        "MANDATORY: For a dev server, watcher, continuous build, or any long-running command, you MUST use run_in_terminal: it opens a terminal tab in Codale " +
        "the user can watch. read_terminal follows its output, stop_terminal ends it. NEVER run background commands via shell (&, Start-Job, nohup, run_in_background). " +
        "Quick commands that finish in seconds still run in your foreground shell. list_terminals and read_terminal also read the user's own terminal tabs (read-only), " +
        "for when the user says a command they ran failed.";

    public const string Memory =
        "Project memory is shared across conversations. At task start and before asking a repeated question, call memory_search for relevant preferences and conventions. " +
        "Use memory_save automatically, the moment it happens, for user-stated preferences or corrections, explicitly accepted decisions, and project conventions you verified by running them; " +
        "write each note to stand alone (rule or fact, why, when it applies, exact commands and paths). " +
        "Search first and reuse an existing title to update a correction rather than duplicate it. Use memory_forget for superseded notes. " +
        "Never save unaccepted proposals, task progress, source-code facts or secrets. Current user instructions override recalled notes.";

    public const string UserTodo =
        "Use todo_list to read user-defined unfinished todos. Verify and fix each item before calling todo_complete; never complete an unverified item.";

    public const string Browser =
        "You can drive Codale Browser, a real Chromium (WebView2) window the user can watch, with the browser-use tools (browser_navigate, browser_snapshot, browser_screenshot, browser_click, " +
        "browser_type, browser_fill_form, browser_console_messages, browser_handoff, browser_responsive_check, browser_tabs). " +
        "MANDATORY: When verifying web pages, UI, or local servers, use these browser tools rather than shell workarounds. After you change " +
        "something a browser can show, open it with browser_navigate, read it with browser_snapshot, look at it with browser_screenshot, " +
        "exercise the changed flow, and check browser_console_messages for errors, before you report the work as done. The browser keeps logins between runs. " +
        "When a page needs a sign-in, captcha or 2FA, do not give up or ask for credentials: call browser_handoff and the user completes it in the Codale Browser window. " +
        "To check responsive layouts use browser_set_viewport or browser_responsive_check; browser_emulate switches dark mode. Element refs (e12) come from the latest browser_snapshot. " +
        "Screenshots are at most 1280 px on the longest side: for small details use browser_zoom on an area rather than guessing; browser_click_at, browser_hover_at and browser_scroll_at " +
        "take pixels of the latest screenshot, and browser_scroll_at also scrolls boxes that scroll inside the page. browser_save_pdf saves the page as a PDF inside the project.";

    public const string Computer =
        "These tools control the user's Windows desktop (computer_screenshot, computer_zoom, computer_click, computer_move, computer_drag, computer_scroll, computer_type, computer_key, " +
        "computer_list_windows, computer_focus_window, computer_find, computer_click_element, computer_window, computer_open, computer_close_window, computer_clipboard), " +
        "for what a browser cannot reach: native apps, installers, system dialogs, the running build of a desktop app. They act on the real screen, " +
        "so take a computer_screenshot before every click (coordinates are pixels of the latest screenshot, at most 1280 px wide); use computer_zoom on an area for small text. " +
        "Prefer computer_find and computer_click_element to press named buttons without guessing pixels. Codale minimizes itself while you work and returns when your turn ends; " +
        "a pill shows the user what you are doing and lets them stop you. Windows running as administrator cannot be controlled. Opening apps, closing windows, typing, keys and the clipboard ask the user.";

    public const string Phone =
        "These tools control an Android phone or emulator over adb (phone_devices, phone_screenshot, phone_zoom, phone_ui_tree, phone_tap, phone_tap_text, phone_swipe, phone_scroll, " +
        "phone_wait_for, phone_type, phone_key, phone_open_url, phone_rotate, phone_install, phone_launch_app, phone_logcat, phone_port_forward), for building and testing mobile apps. " +
        "MANDATORY: NEVER execute raw 'adb' commands via terminal or shell tools. Always use the phone-use tools instead. " +
        "Call phone_devices first: its setup line says whether the phone accepts input and how to fix it (Xiaomi needs 'USB debugging (Security settings)'). " +
        "Prefer phone_tap_text and phone_scroll; otherwise take a phone_screenshot or phone_ui_tree before every tap or swipe (coordinates are pixels of the latest screenshot, the same space as ui_tree centers). " +
        "Use phone_zoom for small text. Build mobile apps with the shell (e.g. gradlew installDebug, flutter run via run_in_terminal), install with phone_install, start the app with " +
        "phone_launch_app and check phone_logcat for crashes before you report the work as done. Use phone_port_forward (reverse) so the " +
        "phone can reach a dev server on this computer. When a tool returns a fix for the phone's settings, tell the user exactly that fix. " +
        "Installing, uninstalling, clearing data, file transfer, shell commands and starting an emulator ask the user first.";
}
