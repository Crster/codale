namespace Codale.Mcp.Phone;

/// <summary>
/// Turns what adb and the device print into a plain error with the fix, instead of a silent
/// "Tapped." that did nothing. Xiaomi (MIUI / HyperOS) and Oppo (ColorOS) refuse injected input
/// unless a developer setting is on, and adb often still exits 0, so every <c>input</c> and
/// <c>install</c> call's output is checked here.
/// </summary>
internal static class AdbErrors
{
    public const string XiaomiInputFix =
        "Turn on Developer options > \"USB debugging (Security settings)\" on the phone, then unplug and reconnect it " +
        "(Xiaomi asks for a SIM card and a signed-in Mi account to allow this setting).";

    public const string OppoInputFix =
        "On Oppo, Realme or OnePlus (ColorOS) turn on Developer options > \"Disable permission monitoring\" instead.";

    public const string XiaomiInstallFix =
        "Turn on Developer options > \"Install via USB\" on the phone, then run phone_install again and accept the prompt on the phone.";

    public const string SamsungHint =
        "On Samsung, also turn off Settings > Security and privacy > Auto Blocker, which blocks USB commands and installs.";

    /// <summary>The fix for a refused input injection (tap, swipe, key, text), or null when the output shows no refusal.</summary>
    public static string? Input(string output)
    {
        if (output.Contains("INJECT_EVENTS", StringComparison.Ordinal) ||
            (output.Contains("SecurityException", StringComparison.Ordinal) && output.Contains("nject", StringComparison.Ordinal)))
        {
            return "The phone refused the input (it blocks taps and swipes sent over USB). " + XiaomiInputFix + " " + OppoInputFix;
        }

        if (output.Contains("SecurityException", StringComparison.Ordinal))
        {
            return "The phone refused the input: " + FirstLine(output, "SecurityException") + " " + XiaomiInputFix + " " + OppoInputFix;
        }

        return null;
    }

    /// <summary>
    /// The fix for a failed <c>adb install</c>, or null when it succeeded. Failure codes come from
    /// PackageManager (<c>Failure [INSTALL_FAILED_...]</c>) on stdout or stderr.
    /// </summary>
    public static string? Install(int exitCode, string output)
    {
        if (exitCode == 0 && output.Contains("Success", StringComparison.Ordinal) && !output.Contains("Failure", StringComparison.Ordinal))
        {
            return null;
        }

        static string Fix(string code) => code switch
        {
            "INSTALL_FAILED_USER_RESTRICTED" => "The phone blocked the install. " + XiaomiInstallFix,
            "INSTALL_FAILED_ABORTED" => "The install was cancelled on the phone (the confirmation prompt was declined or timed out). Run phone_install again and accept the prompt on the phone; on Xiaomi also check Developer options > \"Install via USB\".",
            "INSTALL_FAILED_UPDATE_INCOMPATIBLE" => "A copy of this app signed with a different key is already installed. Uninstall it first (phone_uninstall), which also deletes its data, then install again.",
            "INSTALL_FAILED_VERSION_DOWNGRADE" => "The installed app has a higher versionCode than this APK. Raise versionCode in the build, or uninstall the installed app first (phone_uninstall).",
            "INSTALL_FAILED_INSUFFICIENT_STORAGE" => "The phone does not have enough free storage. Free some space on the phone and try again.",
            "INSTALL_FAILED_NO_MATCHING_ABIS" => "The APK has no native code for this phone's CPU (for example an x86-only build on an ARM phone). Build for the phone's ABI (arm64-v8a for most phones) or a universal APK.",
            "INSTALL_FAILED_OLDER_SDK" => "The phone's Android version is older than the app's minSdk. Lower minSdk or use a newer device or emulator.",
            "INSTALL_PARSE_FAILED_NO_CERTIFICATES" => "The APK is not signed. Build a debug APK (signed with the debug key) or sign the release APK.",
            "INSTALL_FAILED_VERIFICATION_FAILURE" => "Package verification rejected the APK. Turn off Developer options > \"Verify apps over USB\". " + SamsungHint,
            "INSTALL_FAILED_ALREADY_EXISTS" => "The app is already installed and could not be replaced; uninstall it first (phone_uninstall).",
            "INSTALL_FAILED_INVALID_APK" => "The file is not a valid APK. Rebuild it.",
            _ => "",
        };

        var code = FailureCode(output);
        var fix = code is null ? "" : Fix(code);
        var detail = FirstLine(output, "Failure") is { Length: > 0 } line ? line : output.Trim();
        return fix.Length > 0
            ? $"{fix}\n(adb: {detail})"
            : $"The install failed: {(detail.Length > 0 ? detail : $"adb exited with {exitCode}")}. {SamsungHint}";
    }

    /// <summary>The INSTALL_... code inside adb's output, or null.</summary>
    public static string? FailureCode(string output)
    {
        foreach (var marker in new[] { "INSTALL_FAILED_", "INSTALL_PARSE_FAILED_" })
        {
            var at = output.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) continue;
            var end = at;
            while (end < output.Length && (char.IsAsciiLetterUpper(output[end]) || output[end] == '_' || char.IsAsciiDigit(output[end]))) end++;
            return output[at..end];
        }

        return null;
    }

    private static string FirstLine(string output, string containing) =>
        output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Contains(containing, StringComparison.Ordinal)) ?? "";
}
