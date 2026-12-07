using System.Text;
using System.Text.Json;

using Codale.Core.Agents;

namespace Codale.Agents.Claude;

public readonly record struct ClaudeContextReading(int Tokens, int ContextWindow, RateLimitSnapshot? Limits = null);

/// <summary>
/// Exchanges the active terminal's context counters - and, from Claude Code 2.1.80, the account's rate
/// limits, which arrive with every API response - through a per-launch status-line file.
/// </summary>
public static class ClaudeContextProbe
{
    public static string StatusLineCommand(string path)
    {
        var destination = Convert.ToBase64String(Encoding.UTF8.GetBytes(path));
        var script = $$"""
            $ProgressPreference = 'SilentlyContinue'
            $path = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{destination}}'))
            $status = [Console]::In.ReadToEnd() | ConvertFrom-Json
            $context = $status.context_window
            # What the next request sends: the last call's prompt (cache included) and its reply. The
            # totals add up every call of the session, so they overstate it once there are several.
            $current = $context.current_usage
            $tokens = if ($current) {
                [int]$current.input_tokens + [int]$current.cache_creation_input_tokens +
                [int]$current.cache_read_input_tokens + [int]$current.output_tokens
            } else { [int]$context.total_input_tokens + [int]$context.total_output_tokens }
            $reading = @{
                tokens = $tokens
                window = [int]$context.context_window_size
            }
            if ($status.rate_limits) { $reading.limits = $status.rate_limits }
            [IO.File]::WriteAllText($path, ($reading | ConvertTo-Json -Compress -Depth 5))
            """;
        return "powershell.exe -NoLogo -NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    }

    public static ClaudeContextReading? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(stream);
            var data = doc.RootElement;
            return data.Int("tokens") is >= 0 and int tokens && data.Int("window") is >= 0 and int window
                ? new ClaudeContextReading(tokens, window,
                    data.TryGetProperty("limits", out var limits) ? ClaudeUsageClient.Parse(limits) : null)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
