using Codale.Core.Agents;

namespace Codale.App.ViewModels;

/// <summary>
/// Rebuilding a chat from its history in the workspace database: prompts and answers come back as rows, and
/// each turn's tool activity comes back as the same block a live turn leaves, on demand.
/// </summary>
public sealed partial class ChatViewModel
{
    /// <summary>A call the transcript never shows as a step: task-list bookkeeping and the CLI's own plumbing.</summary>
    private static bool IsQuietCall(string toolName) => ToolKinds.IsTodo(toolName) || ToolKinds.IsPlumbing(toolName);

    /// <summary>A prompt that opened a turn. A steer joined the turn already running, so it never splits one.</summary>
    private static bool IsPrompt(AgentEvent e) => e is UserMessageRecorded { IsSteer: false };

    private static UserMessageItem SteerItem(UserMessageRecorded steer) =>
        new() { Text = steer.Text, Timestamp = steer.Timestamp ?? DateTimeOffset.Now, IsSteer = true };

    private static int LastToolActivity(IReadOnlyList<AgentEvent> events, HashSet<string> visibleToolIds)
    {
        var pending = new HashSet<string>();
        var last = -1;
        for (var i = 0; i < events.Count; i++)
        {
            switch (events[i])
            {
                case ToolCallStarted started when visibleToolIds.Contains(started.ToolUseId):
                    pending.Add(started.ToolUseId);
                    last = i;
                    break;
                case ToolCallCompleted done when pending.Remove(done.ToolUseId):
                    last = i;
                    break;
            }
        }
        return pending.Count > 0 ? events.Count - 1 : last;
    }

    private static ChatItem? ReplayMessage(AgentEvent e)
    {
        var timestamp = e.Timestamp ?? DateTimeOffset.Now;
        switch (e)
        {
            case AssistantMessageCompleted reply when !string.IsNullOrWhiteSpace(reply.Text):
                var item = new AssistantMessageItem
                {
                    Timestamp = timestamp,
                    Model = reply.Model,
                    Effort = reply.Effort,
                };
                item.Complete(reply.Text);
                return item;
            case ConversationCompacted compacted:
                return new CompactItem
                {
                    Timestamp = timestamp,
                    Reason = compacted.Trigger == "auto" ? "Compacted automatically" : null,
                    BeforeTokens = compacted.PreTokens,
                    AfterTokens = compacted.PostTokens,
                };
            default:
                return null;
        }
    }

    /// <summary>
    /// The rows a history replays as. Every prompt and answer is there; a turn that used tools gets one
    /// <see cref="HiddenActivityItem"/> in place of its block, and the narration between its tool calls stays with
    /// that block.
    /// </summary>
    private static IReadOnlyList<ChatItem> ReplayRows(IReadOnlyList<AgentEvent> events)
    {
        var rows = new List<ChatItem>();
        for (var start = 0; start < events.Count;)
        {
            var end = start + 1;
            while (end < events.Count && !IsPrompt(events[end]))
            {
                end++;
            }

            var turn = events.Skip(start).Take(end - start).ToList();
            if (turn[0] is UserMessageRecorded user)
            {
                rows.Add(new UserMessageItem { Text = user.Text, Timestamp = user.Timestamp ?? DateTimeOffset.Now, IsSteer = user.IsSteer });
            }

            var tools = turn.OfType<ToolCallStarted>().Where(t => !IsQuietCall(t.ToolName)).ToList();
            var lastTool = LastToolActivity(turn, tools.Select(t => t.ToolUseId).ToHashSet());
            if (tools.Count > 0)
            {
                // TurnAround starts after the prompt; use the same clock before expanding.
                var first = turn.Where(e => e is not UserMessageRecorded)
                    .Select(e => e.Timestamp).FirstOrDefault(t => t is not null);
                var last = turn.Select(e => e.Timestamp).LastOrDefault(t => t is not null);
                rows.Add(new HiddenActivityItem
                {
                    FirstToolUseId = tools[0].ToolUseId,
                    Calls = tools.Count,
                    Summary = first is { } from && last is { } to && to >= from
                        ? $"Worked for {ToolKinds.FormatElapsed(to - from)}" : "Worked",
                    Timestamp = tools[0].Timestamp ?? DateTimeOffset.Now,
                });
            }

            // Messages after the last tool finishes stay in plain view.
            for (var i = lastTool + 1; i < turn.Count; i++)
            {
                if (i > 0 && turn[i] is UserMessageRecorded { IsSteer: true } steer)
                {
                    rows.Add(SteerItem(steer));
                }
                else if (ReplayMessage(turn[i]) is { } message)
                {
                    rows.Add(message);
                }
            }

            start = end;
        }

        return rows;
    }

    /// <summary>The turn's events around a tool call: from its prompt to the next one.</summary>
    private static IReadOnlyList<AgentEvent> TurnAround(IReadOnlyList<AgentEvent> events, string toolUseId)
    {
        var at = events.ToList().FindIndex(e => e is ToolCallStarted t && t.ToolUseId == toolUseId);
        if (at < 0)
        {
            return [];
        }

        var first = at;
        while (first > 0 && !IsPrompt(events[first - 1]))
        {
            first--;
        }

        var last = at;
        while (last + 1 < events.Count && !IsPrompt(events[last + 1]))
        {
            last++;
        }

        return [.. events.Skip(first).Take(last - first + 1)];
    }

    /// <summary>The activity block of one turn, built from what its history recorded: its steps, outputs, diffs and time.</summary>
    private TurnActivityItem BuildActivity(IReadOnlyList<AgentEvent> turn, TurnOutcome outcome)
    {
        var lastTool = LastToolActivity(turn, turn.OfType<ToolCallStarted>()
            .Where(t => !IsQuietCall(t.ToolName)).Select(t => t.ToolUseId).ToHashSet());
        var first = turn.Select(e => e.Timestamp).FirstOrDefault(t => t is not null);
        var last = turn.Select(e => e.Timestamp).LastOrDefault(t => t is not null);
        var activity = new TurnActivityItem
        {
            HasClock = first is not null && last is not null,
            Elapsed = first is { } from && last is { } to ? to - from : TimeSpan.Zero,
            Timestamp = first ?? DateTimeOffset.Now,
            Loaded = true,
        };

        var calls = new Dictionary<string, ToolCallItem>();
        for (var i = 0; i < turn.Count; i++)
        {
            switch (turn[i])
            {
                case UserMessageRecorded { IsSteer: true } steer when i > 0 && i <= lastTool:
                    activity.Steps.Add(SteerItem(steer));
                    break;

                case ToolCallStarted started when !IsQuietCall(started.ToolName):
                    var call = CreateToolCall(started.ToolUseId, started.ToolName, started.Input, started.Timestamp);
                    calls[started.ToolUseId] = call;
                    break;

                case ToolCallCompleted completed when calls.Remove(completed.ToolUseId, out var done):
                    done.Status = completed.IsError ? ToolCallStatus.Failed : ToolCallStatus.Succeeded;
                    done.Duration = completed.Timestamp - done.Timestamp is { } took && took > TimeSpan.Zero ? took : null;
                    done.Output = done.IsPlan ? null : CapOutput(completed.ResultText);
                    foreach (var change in completed.FileChanges ?? (completed.FileChange is { } single ? [single] : []))
                    {
                        if (ToolDiffs.FromChange(change, done.Diff) is { } diff && done.Diff is null)
                        {
                            done.Diff = diff;
                        }
                    }

                    done.AutoCollapse();
                    done.ReleaseInput();
                    AddStep(activity, done);
                    break;

                case var e when i <= lastTool && ReplayMessage(e) is { } message:
                    activity.Steps.Add(message);
                    break;
            }
        }

        // A call the history never saw finish was cut off with the session.
        foreach (var unfinished in calls.Values.OrderBy(c => c.Timestamp))
        {
            unfinished.Status = ToolCallStatus.Failed;
            unfinished.AutoCollapse();
            unfinished.ReleaseInput();
            AddStep(activity, unfinished);
        }

        activity.Finish(outcome);
        return activity;
    }

    /// <summary>Collapsing replayed activity drops the tool graph and restores its lightweight summary.</summary>
    private bool TryUnloadActivity(TurnActivityItem activity)
    {
        var at = Items.IndexOf(activity);
        if (!activity.Loaded || !activity.IsFinished || _featureLog is null || at < 0)
            return false;

        var tools = activity.AllTools.ToList();
        if (tools.Count == 0) return false;

        var summary = new HiddenActivityItem
        {
            FirstToolUseId = tools[0].ToolUseId,
            Calls = tools.Count,
            Summary = activity.HeaderText,
            Outcome = activity.Outcome,
            Timestamp = activity.Timestamp,
        };

        activity.IsExpanded = false;
        Items.RemoveAt(at);
        Items.Insert(at, summary);
        // Clear even the old container's references while XAML releases the replaced row.
        activity.Steps.Clear();
        activity.Pills = [];
        Reflow();
        return true;
    }

    /// <summary>Reads a turn's tool activity back from the history and expands it on demand.</summary>
    public async void LoadActivity(HiddenActivityItem placeholder)
    {
        var log = _featureLog;
        if (log is null)
        {
            return;
        }

        var at = Items.IndexOf(placeholder);
        if (at < 0)
        {
            return;
        }

        var firstToolUseId = placeholder.FirstToolUseId;
        var turn = await Task.Run(() => TurnAround(log.ReadTail(int.MaxValue, out _), firstToolUseId));

        at = Items.IndexOf(placeholder);
        if (at < 0)
        {
            return;
        }

        if (turn.Count == 0)
        {
            Items.RemoveAt(at);
            Reflow();
            return;
        }

        var activity = BuildActivity(turn, placeholder.Outcome);
        activity.IsExpanded = false;
        // Let the repeater create the expanded row with its own template.
        Items.RemoveAt(at);
        Items.Insert(at, activity);
        Reflow();
        activity.IsExpanded = true;
    }
}
