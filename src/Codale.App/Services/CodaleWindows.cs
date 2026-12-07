using System.Runtime.InteropServices;

namespace Codale.App.Services;

/// <summary>
/// Codale's own top-level windows, minimized while the agent uses the PC (so its clicks and keys never
/// land in Codale) and brought back afterwards.
/// </summary>
internal static class CodaleWindows
{
    private const int SwMinimize = 6, SwRestore = 9;
    private const uint GwOwner = 4;

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    /// <summary>This process's visible, unowned, titled windows that are not minimized.</summary>
    public static IReadOnlyList<nint> Shown()
    {
        var self = (uint)Environment.ProcessId;
        var found = new List<nint>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == self && IsWindowVisible(hwnd) && !IsIconic(hwnd) && GetWindow(hwnd, GwOwner) == 0 && GetWindowTextLength(hwnd) > 0)
            {
                found.Add(hwnd);
            }

            return true;
        }, 0);
        return found;
    }

    /// <summary>Minimizes every shown Codale window and returns them, to restore later.</summary>
    public static IReadOnlyList<nint> MinimizeAll()
    {
        var shown = Shown();
        foreach (var hwnd in shown) ShowWindow(hwnd, SwMinimize);
        return shown;
    }

    /// <summary>Restores the windows <see cref="MinimizeAll"/> minimized (those still minimized) and brings the first forward.</summary>
    public static void Restore(IReadOnlyList<nint> windows)
    {
        var restored = false;
        foreach (var hwnd in windows)
        {
            if (!IsWindow(hwnd) || !IsIconic(hwnd)) continue;
            ShowWindow(hwnd, SwRestore);
            restored = true;
        }

        if (restored && windows.FirstOrDefault(IsWindow) is var first && first != 0) SetForegroundWindow(first);
    }
}
