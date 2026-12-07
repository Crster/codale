using System.Runtime.InteropServices;

namespace Codale.App.Services;

internal static class TerminalBell
{
    public static void Play() => MessageBeep(0);

    // Play the configured Windows default beep asynchronously.
    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MessageBeep(uint type);
}
