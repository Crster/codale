using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Collections.Specialized;

using Codale.Agents;
using Codale.Agents.Workforce;
using Codale.App.Services;
using Codale.Core.Agents;
using Codale.Core.Text;

using CommunityToolkit.Mvvm.ComponentModel;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

using Windows.UI;

namespace Codale.App.ViewModels;

/// <summary>One team member as its card shows it: what it is doing, what it has said, and what it runs with.</summary>
public sealed partial class WorkforceAgentItem : ObservableObject
{
    /// <summary>
    /// The recent lines kept in memory per agent. Older manager messages can be read back a page at a time.
    /// </summary>
    public const int RecentWindow = 120;

    /// <summary>How many earlier lines one "Show earlier" reads from the database.</summary>
    public const int EarlierPage = 50;

    /// <summary>The most lines held now: the window, plus what was read back while the card was open.</summary>
    private int _cap = RecentWindow;
    private bool _loadingEarlier;
    private int _historyVersion;
    private bool _showActivity;
    private static readonly Brush IdleBorder = new SolidColorBrush(Color.FromArgb(0x38, 0x80, 0x80, 0x80));
    private static readonly Brush IdleDot = new SolidColorBrush(Color.FromArgb(0xFF, 0x94, 0xA3, 0xB8));
    private static readonly Brush DoneDot = new SolidColorBrush(Color.FromArgb(0xFF, 0x34, 0xD3, 0x99));
    private static readonly Brush FailedDot = new SolidColorBrush(Color.FromArgb(0xFF, 0xFB, 0x71, 0x85));

    public WorkforceAgentItem(WorkforceRole role)
    {
        Role = role;
        Conversation.CollectionChanged += OnConversationChanged;
        AccentColor = role.Id switch
        {
            WorkforceRole.ManagerId => Color.FromArgb(255, 0xA7, 0x8B, 0xFA),
            "senior" => Color.FromArgb(255, 0x38, 0xBD, 0xF8),
            "junior" => Color.FromArgb(255, 0x34, 0xD3, 0x99),
            WorkforceRole.Junior2Id => Color.FromArgb(255, 0x2D, 0xD4, 0xBF),
            "designer" => Color.FromArgb(255, 0xF4, 0x72, 0xB6),
            "tester" => Color.FromArgb(255, 0xFB, 0xBF, 0x24),
            _ => Color.FromArgb(255, 0xFB, 0x92, 0x3C),
        };
        Accent = new SolidColorBrush(AccentColor);
        AccentTint = new SolidColorBrush(Color.FromArgb(0x30, AccentColor.R, AccentColor.G, AccentColor.B));
        StatusText = role.IsManager ? "Waiting for you" : "Idle";
    }

    public WorkforceRole Role { get; }
    internal bool IsTranscriptOpen { get; set; }
    public Color AccentColor { get; }
    public Brush Accent { get; }
    public Brush AccentTint { get; }

    /// <summary>
    /// This agent's side of the job: for the manager, what you and it said and each hand-off; for a specialist,
    /// the briefs it got, the steps it took and the reports it gave back.
    /// </summary>
    public ObservableCollection<WorkforceFeedItem> Conversation { get; } = [];

    /// <summary>
    /// The transcript as displayed. The manager can reveal activity alongside the messages in chronological order.
    /// </summary>
    public ObservableCollection<WorkforceFeedItem> Shown { get; } = [];

    private static bool IsActivity(WorkforceFeedItem item) =>
        item.Kind is WorkforceFeedKind.Step or WorkforceFeedKind.Delegation or WorkforceFeedKind.Report;

    private bool IsShown(WorkforceFeedItem item) => _showActivity || !Role.IsManager || !IsActivity(item);

    public void SetShowActivity(bool showActivity)
    {
        if (!Role.IsManager || _showActivity == showActivity) return;
        _showActivity = showActivity;

        // Keep message rows in place while revealing or hiding the activity between them.
        if (showActivity)
        {
            for (var i = 0; i < Conversation.Count; i++)
                if (IsActivity(Conversation[i])) Shown.Insert(i, Conversation[i]);
        }
        else
        {
            for (var i = Shown.Count - 1; i >= 0; i--)
                if (IsActivity(Shown[i])) Shown.RemoveAt(i);
        }

        HasConversation = Shown.Count > 0;
    }

    private int ShownIndex(int conversationIndex)
    {
        var shown = 0;
        for (var i = 0; i < conversationIndex; i++) if (IsShown(Conversation[i])) shown++;
        return shown;
    }

    private void OnConversationChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                var at = ShownIndex(e.NewStartingIndex);
                foreach (WorkforceFeedItem item in e.NewItems!)
                {
                    if (IsShown(item)) Shown.Insert(at++, item);
                }

                break;
            case NotifyCollectionChangedAction.Remove:
                var start = ShownIndex(e.OldStartingIndex);
                foreach (WorkforceFeedItem item in e.OldItems!)
                    if (IsShown(item)) Shown.RemoveAt(start);
                break;
            default:
                Shown.Clear();
                foreach (var item in Conversation)
                {
                    if (IsShown(item)) Shown.Add(item);
                }

                break;
        }

        HasConversation = Shown.Count > 0;
    }

    [ObservableProperty]
    public partial bool HasConversation { get; set; }

    /// <summary>Older lines are in the database but not in memory: the conversation can show them on request.</summary>
    [ObservableProperty]
    public partial bool HasEarlier { get; set; }

    /// <summary>Reads up to <see cref="EarlierPage"/> lines said before the given sequence number, oldest first. Set by the tab.</summary>
    internal Func<long, Task<IReadOnlyList<WorkforceFeedItem>>>? EarlierSource { get; set; }

    /// <summary>The same step twice in a row says nothing new: such an entry is not added (and not saved).</summary>
    public bool IsRepeat(WorkforceFeedItem item) =>
        item.Kind == WorkforceFeedKind.Step && Conversation.LastOrDefault() is { Kind: WorkforceFeedKind.Step } last && last.Text == item.Text;

    public void Say(WorkforceFeedItem item)
    {
        if (IsRepeat(item)) return;
        Conversation.Add(item);
        Trim();
    }

    private void Trim()
    {
        while (Conversation.Count > _cap)
        {
            if (Role.IsManager && Conversation[0].Kind is WorkforceFeedKind.Human or WorkforceFeedKind.Manager)
                HasEarlier = true;
            Conversation.RemoveAt(0);
        }
    }

    /// <summary>Shows a session read back from the database: its newest lines only.</summary>
    internal void Restore(IReadOnlyList<WorkforceFeedItem> items, bool more)
    {
        foreach (var item in items) Conversation.Add(item);
        Trim();
        HasEarlier = more || HasEarlier;
    }

    /// <summary>Reads the page before the oldest line shown from the database and puts it on top.</summary>
    public async Task ShowEarlierAsync()
    {
        if (EarlierSource is null || _loadingEarlier || !HasEarlier) return;
        _loadingEarlier = true;
        try
        {
            var version = _historyVersion;
            var before = Conversation.Count > 0 ? Conversation[0].Seq : long.MaxValue;
            var page = await EarlierSource(before);
            if (version != _historyVersion) return;
            HasEarlier = page.Count >= EarlierPage;
            for (var i = page.Count - 1; i >= 0; i--) Conversation.Insert(0, page[i]);
            _cap += page.Count;
        }
        finally
        {
            _loadingEarlier = false;
        }
    }

    /// <summary>Lets go of what was read back: the card closed, so only the recent window stays in memory.</summary>
    public void TrimToRecent()
    {
        _historyVersion++;
        _cap = RecentWindow;
        Trim();
    }

    public void ClearConversation()
    {
        _historyVersion++;
        Conversation.Clear();
        _cap = RecentWindow;
        HasEarlier = false;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWorking))]
    [NotifyPropertyChangedFor(nameof(StateBrush))]
    [NotifyPropertyChangedFor(nameof(BorderBrush))]
    public partial WorkforceAgentState State { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; }

    /// <summary>The task the agent has, or last had.</summary>
    [ObservableProperty]
    public partial string TaskText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfigTip))]
    public partial string CliId { get; set; } = "claude";

    /// <summary>The account or endpoint profile's name; "" is the CLI's default login.</summary>
    [ObservableProperty]
    public partial string Profile { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfigTip))]
    public partial string ProfileLabel { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfigTip))]
    public partial string? Model { get; set; }


    [ObservableProperty]
    public partial int MemoryCount { get; set; }

    /// <summary>Tokens this agent has used today, over every model call.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfigTip))]
    [NotifyPropertyChangedFor(nameof(UsageText))]
    public partial long Tokens { get; set; }

    /// <summary>Turns this agent has finished today.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsageText))]
    public partial int Turns { get; set; }

    /// <summary>
    /// The plan windows of the account this agent runs on, shared with every agent on the same account; null for an
    /// API endpoint, or before the account's first reading.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasQuota))]
    public partial WorkforceQuota? Quota { get; set; }

    public bool HasQuota => Quota is not null;

    /// <summary>What the agent used today, for the card's header.</summary>
    public string UsageText => $"{MultiAgentViewModel.Compact(Tokens)} tokens · {Turns} {(Turns == 1 ? "turn" : "turns")} today";

    public bool IsWorking => State == WorkforceAgentState.Working;

    public Brush StateBrush => State switch
    {
        WorkforceAgentState.Working => Accent,
        WorkforceAgentState.Done => DoneDot,
        WorkforceAgentState.Failed => FailedDot,
        _ => IdleDot,
    };

    public Brush BorderBrush => IsWorking ? Accent : IdleBorder;

    public string CliName => WorkforceProfile.CliName(CliId);

    /// <summary>The account or endpoint without the CLI name in front ("Claude: me@x.com" reads "me@x.com").</summary>
    public string AccountLabel => ProfileLabel.IndexOf(": ", StringComparison.Ordinal) is >= 0 and var at ? ProfileLabel[(at + 2)..] : ProfileLabel;


    /// <summary>What the agent runs with, for the card's tooltip. It is changed in Settings, under Agents.</summary>
    public string ConfigTip => $"{Role.Summary}\n{CliName} · {Model ?? "Default model"}\n{AccountLabel}\n{MultiAgentViewModel.Compact(Tokens)} tokens today";

    public WorkforceAgentConfig ToConfig() => new(Role.Id, CliId, Profile, Model);
}

/// <summary>One task waiting for its time, as the tab's schedule list shows it.</summary>
public sealed class WorkforceScheduleItem(WorkforceScheduledTask task, string agentName, DateTimeOffset now)
{
    public string Id => task.Id;

    public string Who { get; } = task.AgentId == WorkforceRole.ManagerId ? "Reminder for the manager" : agentName;

    public string When { get; } = task.Due.ToLocalTime().ToString("ddd d MMM, HH:mm") + " · " + WorkforceTime.Until(task.Due, now) +
        (task.Every is { } every ? " · " + WorkforceTime.Describe(every) : "");

    public string Task { get; } = task.Task.ReplaceLineEndings(" ");
}

/// <summary>A change waiting for the human's decision, shown above the composer with Approve and Refuse buttons.</summary>
public sealed class WorkforceApprovalItem(WorkforceClearanceRequest request, string agentName)
{
    public int TaskId => request.TaskId;

    public string Title => $"{agentName} asks for your approval (task {request.TaskId})";

    public string Action => request.Action.ReplaceLineEndings(" ").Trim();

    public string Tip => $"{request.Action.Trim()}\nFiles and resources: " +
        (request.Files.Count > 0 ? string.Join(", ", request.Files) : "none named") + $"\nRisk: {request.Risk}";
}

/// <summary>One line of the manager's checklist, as the tab shows it: what you asked for, where it stands and who is on it.</summary>
public sealed class WorkforceTodoItem(WorkforceTodo todo, Func<string, string> nameOf)
{
    private static readonly Brush PendingBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x94, 0xA3, 0xB8));
    private static readonly Brush DoingBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0x38, 0xBD, 0xF8));
    private static readonly Brush BlockedBrush = new SolidColorBrush(Color.FromArgb(0xFF, 0xFB, 0xBF, 0x24));

    public string Id => todo.Id;

    public string Title => todo.Title;

    public bool IsOpen => todo.IsOpen;

    /// <summary>A dropped item steps back, so the open ones are what the eye lands on.</summary>
    public double Opacity => todo.IsOpen ? 1 : 0.55;

    public Windows.UI.Text.TextDecorations Strike =>
        todo.State == WorkforceTodoState.Dropped ? Windows.UI.Text.TextDecorations.Strikethrough : Windows.UI.Text.TextDecorations.None;

    public string Glyph => ((char)(todo.State switch
    {
        WorkforceTodoState.Dropped => 0xE711,  // cancel
        WorkforceTodoState.Blocked => 0xE769,  // pause
        WorkforceTodoState.Doing => 0xE768,    // play
        _ => 0xEA3A,                           // empty circle
    })).ToString();

    public Brush Tint => todo.State switch
    {
        WorkforceTodoState.Blocked => BlockedBrush,
        WorkforceTodoState.Doing => DoingBrush,
        _ => PendingBrush,
    };

    /// <summary>Who is on it now, or what it waits for.</summary>
    public string Status
    {
        get
        {
            var running = todo.Work.Where(w => w.Running).Select(w => nameOf(w.AgentId)).Distinct().ToArray();
            var queued = todo.Work.Where(w => !w.Running).Select(w => nameOf(w.AgentId)).Distinct().Except(running).ToArray();
            var who = string.Join(" · ", new[]
            {
                running.Length > 0 ? string.Join(", ", running) + " working" : null,
                queued.Length > 0 ? "queued for " + string.Join(", ", queued) : null,
            }.OfType<string>());
            return todo.State switch
            {
                WorkforceTodoState.Dropped => todo.Note.Length > 0 ? "Dropped · " + todo.Note : "Dropped",
                WorkforceTodoState.Blocked => "Blocked" + (todo.Note.Length > 0 ? " · " + todo.Note : "") + (who.Length > 0 ? " · " + who : ""),
                WorkforceTodoState.Doing => who.Length > 0 ? who : "In progress · with the manager",
                _ => who.Length > 0 ? who : "Not started",
            };
        }
    }

    public string Tip => $"{todo.Title}\n{Status}\n({todo.Id})";
}

/// <summary>
/// A message you sent that the manager has not read yet: it waits above the composer, where it can still be edited or
/// removed, and moves into the conversation when the manager takes it.
/// </summary>
/// <summary>A terminal a specialist started, shown in the top bar's task list with the agent it belongs to.</summary>
public sealed class WorkforceBackgroundTask(WorkforceAgentItem agent, RunningTaskItem task)
{
    public WorkforceAgentItem Agent { get; } = agent;

    public RunningTaskItem Task { get; } = task;

    public string AgentName => Agent.Role.Name;

    public Brush Accent => Agent.Accent;
}

public sealed class WorkforceQueuedMessage(long id, string text, IReadOnlyList<ComposerAttachment> attachments)
{
    public long Id { get; } = id;

    public string Text { get; } = text;

    public IReadOnlyList<ComposerAttachment> Attachments { get; } = attachments;

    /// <summary>One line for the strip: the words, or the files when there are none.</summary>
    public string Preview { get; } = text.Length > 0 ? text.ReplaceLineEndings(" ") : string.Join(", ", attachments.Select(a => a.Name));

    public bool HasAttachments => Attachments.Count > 0;

    public string AttachmentLabel => Attachments.Count == 1 ? "1 file" : $"{Attachments.Count} files";

    public string Tip => Text.Length == 0 ? Preview : Attachments.Count == 0 ? Text : Text + "\n\nAttached: " + string.Join(", ", Attachments.Select(a => a.Name));
}

public enum WorkforceFeedKind
{
    Human,
    Manager,
    Delegation,
    Report,
    Notice,

    /// <summary>One thing an agent did while working (a file read, a command run).</summary>
    Step,
}

/// <summary>How much of one account's subscription the team has left: several agents on the same account share one.</summary>
public sealed partial class WorkforceQuota(string key, string label) : ObservableObject
{
    public string Key { get; } = key;
    public string Label { get; } = label;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Summary))]
    [NotifyPropertyChangedFor(nameof(Worst))]
    [NotifyPropertyChangedFor(nameof(Tip))]
    [NotifyPropertyChangedFor(nameof(FiveHour))]
    [NotifyPropertyChangedFor(nameof(HasFiveHour))]
    [NotifyPropertyChangedFor(nameof(LongWindow))]
    [NotifyPropertyChangedFor(nameof(HasLongWindow))]
    [NotifyPropertyChangedFor(nameof(LongCaption))]
    [NotifyPropertyChangedFor(nameof(WorstText))]
    [NotifyPropertyChangedFor(nameof(FiveHourText))]
    [NotifyPropertyChangedFor(nameof(LongText))]
    [NotifyPropertyChangedFor(nameof(LongTitle))]
    [NotifyPropertyChangedFor(nameof(FiveHourReset))]
    [NotifyPropertyChangedFor(nameof(LongReset))]
    public partial RateLimitSnapshot Limits { get; set; }

    /// <summary>The 5-hour window, 0 to 100, for its ring.</summary>
    public double FiveHour => Math.Clamp((Limits.FiveHourUtilization ?? 0) * 100, 0, 100);

    public bool HasFiveHour => Limits.FiveHourUtilization is not null;

    /// <summary>The weekly (or monthly) window, 0 to 100, for its ring.</summary>
    public double LongWindow => Math.Clamp((Limits.SevenDayUtilization ?? 0) * 100, 0, 100);

    public bool HasLongWindow => Limits.SevenDayUtilization is not null;

    public string LongCaption => LongName;

    /// <summary>The CLI the account belongs to, for the board's compact label: "Claude" or "Codex".</summary>
    public string CliName => Key.StartsWith("codex|", StringComparison.Ordinal) ? "Codex" : "Claude";

    /// <summary>The account without its CLI prefix.</summary>
    public string Account => Label.IndexOf(": ", StringComparison.Ordinal) is >= 0 and var at ? Label[(at + 2)..] : Label;

    public string WorstText => $"{Worst:0}";

    public string FiveHourText => $"{FiveHour:0}%";

    public string LongText => $"{LongWindow:0}%";

    public string LongTitle => LongName == "month" ? "Monthly limit" : "Weekly limit";

    public string FiveHourReset => Countdown(Limits.FiveHourResetsAt);

    public string LongReset => Countdown(Limits.SevenDayResetsAt);

    /// <summary>The next time a window starts again, when one is known and still ahead.</summary>
    public DateTimeOffset? NextReset => new[] { Limits.FiveHourResetsAt, Limits.SevenDayResetsAt }
        .Where(at => at > DateTimeOffset.Now).Min();

    /// <summary>Empties a window whose reset time has passed: what it showed belonged to the window before.</summary>
    public void Expire()
    {
        var current = Limits.At(DateTimeOffset.Now);
        if (current != Limits) Limits = current;
    }

    /// <summary>The countdowns are read when the details open, so they are current then.</summary>
    public void RefreshCountdowns()
    {
        Expire();
        OnPropertyChanged(nameof(FiveHourReset));
        OnPropertyChanged(nameof(LongReset));
    }

    private static string Countdown(DateTimeOffset? at)
    {
        var remaining = (at ?? DateTimeOffset.MinValue) - DateTimeOffset.Now;
        if (remaining <= TimeSpan.Zero) return "";
        var text = remaining.TotalDays >= 1 ? $"{(int)remaining.TotalDays} d {remaining.Hours} hr"
            : remaining.TotalHours >= 1 ? $"{(int)remaining.TotalHours} hr {remaining.Minutes} min"
            : $"{Math.Max(1, remaining.Minutes)} min";
        return "Resets in " + text;
    }

    /// <summary>The window closest to running out, 0 to 100.</summary>
    public double Worst => Math.Clamp((Limits.WorstUtilization ?? 0) * 100, 0, 100);

    private string LongName => Limits.LongWindowMins is > 10080 ? "month" : "week";

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (Limits.FiveHourUtilization is { } five) parts.Add($"5h {five * 100:0}%");
            if (Limits.SevenDayUtilization is { } seven) parts.Add($"{LongName} {seven * 100:0}%");
            return parts.Count > 0 ? string.Join(" · ", parts) : Limits.Status is "allowed" or null or "" ? "within limits" : Limits.Status;
        }
    }

    public string Tip
    {
        get
        {
            var lines = new List<string> { Label };
            if (Limits.FiveHourUtilization is { } five)
                lines.Add($"5-hour window: {five * 100:0}% used" + (Limits.FiveHourResetsAt is { } at ? $", resets {at.LocalDateTime:g}" : ""));
            if (Limits.SevenDayUtilization is { } seven)
                lines.Add($"This {LongName}: {seven * 100:0}% used" + (Limits.SevenDayResetsAt is { } at ? $", resets {at.LocalDateTime:g}" : ""));
            if (Limits.IsUsingOverage) lines.Add("Using extra usage beyond the plan.");
            return string.Join("\n", lines);
        }
    }

    /// <summary>A new reading: the CLI sends only the windows that changed, so the others are kept.</summary>
    public void Merge(RateLimitSnapshot next)
    {
        var now = DateTimeOffset.Now;
        var kept = Limits.At(now);
        Limits = (next with
        {
            FiveHourUtilization = next.FiveHourUtilization ?? kept.FiveHourUtilization,
            FiveHourResetsAt = next.FiveHourResetsAt ?? kept.FiveHourResetsAt,
            SevenDayUtilization = next.SevenDayUtilization ?? kept.SevenDayUtilization,
            SevenDayResetsAt = next.SevenDayResetsAt ?? kept.SevenDayResetsAt,
            LongWindowMins = next.LongWindowMins ?? kept.LongWindowMins,
        }).At(now);
    }
}

/// <summary>A task that stopped because an MCP server's sign-in expired, and how the human signs that server in again.</summary>
public sealed record WorkforceSignIn(McpSignInRoute Route, string AgentId, int TaskId);

/// <summary>One entry in an agent's conversation.</summary>
public sealed record WorkforceFeedItem(WorkforceFeedKind Kind, string Title, string Text, Brush Accent, string Glyph)
{
    /// <summary>Hand-offs fold away in the manager's conversation; its own words summarise them.</summary>
    public bool IsFolded { get; init; }

    /// <summary>Whose colour the entry wears: an agent's id, "human" or "notice". Saved with the session in place of the brush.</summary>
    public string AccentId { get; init; } = "";

    /// <summary>Its place in the agent's conversation, as stored in the workspace's database.</summary>
    public long Seq { get; init; }

    /// <summary>The files a human message went out with: shown as pills in its bubble. Empty for everything else and for old rows.</summary>
    public IReadOnlyList<TurnAttachment> Attachments { get; init; } = [];

    /// <summary>An MCP sign-in the human must redo before a blocked task can go on; the bubble offers it as buttons. Not saved.</summary>
    public WorkforceSignIn? SignIn { get; init; }

    public Visibility SignInVisibility => SignIn is null ? Visibility.Collapsed : Visibility.Visible;

    public string SignInButtonText => SignIn?.Route.ButtonText ?? "";

    /// <summary>One plain line for a folded entry's header: the text's opening words without Markdown marks.</summary>
    public string Preview
    {
        get
        {
            var plain = string.Join(' ', Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(3))
                .Replace("**", "").Replace("`", "").Replace("#", "").Trim();
            return plain.Length > 160 ? plain[..160] : plain;
        }
    }
}

internal static class WorkforceProfile
{
    public static string CliName(string cli) => cli switch { "codex" => "Codex", "claude" => "Claude", _ => cli };

    public static ProviderChoice ChoiceFor(WorkforceAgentConfig config,
        IReadOnlyList<ProviderChoice> choices, IReadOnlyDictionary<(string, string), ProviderChoice> aliases)
    {
        var choice = choices.FirstOrDefault(c => c.CliId == config.CliId && string.Equals(c.Name, config.Profile, StringComparison.OrdinalIgnoreCase));
        if (choice is not null) return choice;
        if (aliases.TryGetValue((config.CliId, config.Profile.ToLowerInvariant()), out var alias))
            return alias;
        return new(config.Profile, $"{CliName(config.CliId)}: Unavailable profile ({config.Profile})", "", config.CliId);
    }

    // A blank profile falls back to the sole configured account when no default login is known.
    public static ByokProvider? ProviderFor(AppSettingsStore settings, string cli, string profile)
    {
        if (profile.Length > 0) return settings.FindByok(profile);
        if (settings.AccountLabel(cli) != "Sign-in account") return null;

        var accounts = settings.ByokProviders.Where(p => p.IsAccount && p.Supports(cli)).Take(2).ToArray();
        return accounts is [var account] && account.AccountId.Length > 0 ? account : null;
    }

    public static bool CanUse(WorkforceAgentConfig config, ByokProvider? provider) =>
        config.CliId is "codex" or "claude" && (config.Profile.Length == 0 || provider?.Supports(config.CliId) == true);
}

/// <summary>
/// The Multi Agent tab: a manager who talks to the human and a fixed team of specialists the manager calls on.
/// Shows who is doing what and what each one said. Which CLI, account and model each agent runs with is
/// set in Settings (Agents) and followed here.
/// </summary>
public sealed partial class MultiAgentViewModel : ObservableObject, IAsyncDisposable
{
    private readonly AppSettingsStore _settings;
    private readonly CliEndpointViewModel _profiles;
    private readonly McpServerSettings _mcp;
    private readonly WorkforceStore _store;
    private readonly WorkforceOrchestrator _orchestrator;
    private readonly ConcurrentDictionary<string, (string Cli, string Home)> _agentRoutes = new();
    private readonly DispatcherQueue _dispatcher = DispatcherQueue.GetForCurrentThread();
    private readonly string _projectPath;
    private readonly string _browserSessionPrefix = $"workforce-{Guid.NewGuid():N}";
    private readonly Func<IReadOnlyList<string>> _extraRoots;
    private readonly Func<IBackgroundTaskOwner, Codale.Core.Tasks.ITerminalSource>? _terminals;
    private static readonly Brush HumanBrush = new SolidColorBrush(Color.FromArgb(255, 0x60, 0xA5, 0xFA));
    private static readonly Brush NoticeBrush = new SolidColorBrush(Color.FromArgb(255, 0xFB, 0xBF, 0x24));
    private static readonly string HumanGlyph = ((char)0xE77B).ToString();
    private static readonly string NoticeGlyph = ((char)0xE7BA).ToString();
    private static readonly string SendGlyph = ((char)0xE724).ToString();
    private static readonly string ReportGlyph = ((char)0xE8BD).ToString();
    private bool _disposed;

    /// <summary>Settings changed the team's setup while a job ran: it is taken up when the job ends.</summary>
    private bool _setupChanged;

    public const string HumanId = "human";

    internal string ProjectPath => _projectPath;

    public MultiAgentViewModel(string projectPath, IAgentSessionFactory agentSessions, AppSettingsStore settings,
        CliEndpointViewModel profiles, McpServerSettings mcp, WorkforceStore store, Func<IReadOnlyList<string>> extraRoots,
        Func<IBackgroundTaskOwner, Codale.Core.Tasks.ITerminalSource>? terminals = null)
    {
        _terminals = terminals;
        _projectPath = projectPath;
        _settings = settings;
        _profiles = profiles;
        _mcp = mcp;
        _store = store;
        _extraRoots = extraRoots;
        Attachments.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasAttachments));

        foreach (var role in WorkforceRole.All)
        {
            var agent = new WorkforceAgentItem(role);
            if (role.IsManager) agent.EarlierSource = EarlierLinesAsync;
            Agents.Add(agent);
        }
        LoadSetup();
        _orchestrator = new WorkforceOrchestrator(agentSessions, store, projectPath, extraRoots(), RequestFor, schedule: store, todos: store);
        _orchestrator.Event += OnWorkforceEvent;
        ShowSchedule(_orchestrator.Scheduled);
        ShowTodos(_orchestrator.Todos);
        WorkforceStore.Changed += OnStoreChanged;
        RestoreSession();

        try
        {
            ShowUsage(_store.LoadUsage());
            foreach (var reading in _store.LoadQuotas())
                Quotas.Add(new WorkforceQuota(reading.Key, reading.Label) { Limits = reading.Limits.At(DateTimeOffset.Now) });
            HasQuotas = Quotas.Count > 0;
            LinkQuotas();
            ExpireQuotasLater();
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException)
        {
            // The counters start empty; the next turn writes them.
        }

        _ = RefreshMemoryCountsAsync();
        _ = RefreshQuotasAsync();
    }

    /// <summary>Updates the cards with the team's saved settings.</summary>
    private void LoadSetup()
    {
        IReadOnlyList<WorkforceAgentConfig> saved;
        try { saved = _store.LoadOrInitializeConfig(_settings.DefaultChatCli); }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return;
        }

        var (choices, aliases) = _profiles.BuildChoices(keepDefaultForMultipleAccounts: true);
        foreach (var item in Agents)
        {
            var config = saved.First(c => c.AgentId == item.Role.Id);
            item.CliId = config.CliId;
            item.Profile = config.Profile;
            item.ProfileLabel = WorkforceProfile.ChoiceFor(config, choices, aliases).Label;
            item.Model = config.Model;
        }
    }

    /// <summary>Settings (in any window) changed the team's setup or cleared a memory.</summary>
    private void OnStoreChanged() => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed) return;
        if (IsBusy) _setupChanged = true;
        else TakeUpSetup();
    });

    private void TakeUpSetup()
    {
        _setupChanged = false;
        LoadSetup();
        LinkQuotas();
        _ = RefreshMemoryCountsAsync();
        _ = RefreshQuotasAsync();
    }

    /// <summary>The manager first, then the specialists.</summary>
    public ObservableCollection<WorkforceAgentItem> Agents { get; } = [];

    #region Usage

    /// <summary>Everything read by the models (fresh and cached input) today, across all agents and every open tab.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TokensText))]
    [NotifyPropertyChangedFor(nameof(TokensDetail))]
    public partial long InputTokens { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TokensText))]
    [NotifyPropertyChangedFor(nameof(TokensDetail))]
    public partial long OutputTokens { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkText))]
    public partial int Jobs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WorkText))]
    public partial int Turns { get; set; }

    public string TokensText => Compact(InputTokens + OutputTokens);

    public string TokensDetail => $"{Compact(InputTokens)} in · {Compact(OutputTokens)} out";

    public string WorkText => $"{Jobs} {(Jobs == 1 ? "job" : "jobs")} · {Turns} {(Turns == 1 ? "turn" : "turns")}";

    /// <summary>One entry per account the team runs on; agents sharing an account share its quota.</summary>
    public ObservableCollection<WorkforceQuota> Quotas { get; } = [];

    [ObservableProperty]
    public partial bool HasQuotas { get; set; }

    /// <summary>An agent's token total changed: the share bar redraws.</summary>
    public event EventHandler? UsageChanged;

    public static string Compact(long count) => count switch
    {
        < 1000 => count.ToString(),
        < 1_000_000 => (count / 1000.0).ToString("0.#") + "k",
        _ => (count / 1_000_000.0).ToString("0.##") + "M",
    };

    /// <summary>Shows the day's totals as the store holds them: they outlive the tab and start again each day.</summary>
    private void ShowUsage(WorkforceUsage usage)
    {
        InputTokens = usage.Input;
        OutputTokens = usage.Output;
        Jobs = usage.Jobs;
        Turns = usage.Turns;
        foreach (var agent in Agents)
        {
            var mine = usage.Agents.GetValueOrDefault(agent.Role.Id);
            agent.Tokens = mine?.Tokens ?? 0;
            agent.Turns = mine?.Turns ?? 0;
        }

        UsageChanged?.Invoke(this, EventArgs.Empty);
    }

    private void AddUsage(string? agentId, UsageSnapshot tokens, int turns, int jobs)
    {
        try
        {
            ShowUsage(_store.AddUsage(agentId, tokens.ContextTokens, tokens.OutputTokens, turns, jobs));
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException)
        {
            // The database is busy: this turn is missing from the day's count, the job itself is unaffected.
        }
    }

    private static string QuotaKey(WorkforceAgentItem agent) => agent.CliId + "|" + agent.Profile.ToLowerInvariant();

    private void UpdateQuota(WorkforceAgentItem agent, RateLimitSnapshot limits)
    {
        var key = QuotaKey(agent);
        var quota = Quotas.FirstOrDefault(q => q.Key == key);
        if (quota is null)
        {
            quota = new WorkforceQuota(key, agent.ProfileLabel);
            Quotas.Add(quota);
            HasQuotas = true;
            LinkQuotas();
        }

        quota.Merge(limits);
        ExpireQuotasLater();
    }

    private DispatcherQueueTimer? _quotaTimer;

    /// <summary>
    /// Wakes when the next window resets: its bar empties then, and the accounts are asked again for the new window.
    /// Without this the last reading of a finished window stays up as if the next prompt had used it.
    /// </summary>
    private void ExpireQuotasLater()
    {
        if (_disposed) return;
        var next = Quotas.Select(q => q.NextReset).Where(at => at is not null).Min();
        _quotaTimer?.Stop();
        if (next is not { } at) return;
        if (_quotaTimer is null)
        {
            _quotaTimer = _dispatcher.CreateTimer();
            _quotaTimer.IsRepeating = false;
            _quotaTimer.Tick += (_, _) =>
            {
                if (_disposed) return;
                foreach (var quota in Quotas) quota.Expire();
                ExpireQuotasLater();
                _ = RefreshQuotasAsync();
            };
        }

        // A few seconds past the reset, capped so a long sleep or a clock change is still noticed within the hour.
        var wait = at - DateTimeOffset.Now + TimeSpan.FromSeconds(5);
        _quotaTimer.Interval = wait < TimeSpan.FromHours(1) ? wait : TimeSpan.FromHours(1);
        _quotaTimer.Start();
    }

    /// <summary>Points each agent's card at its account's quota: agents on the same account share one.</summary>
    private void LinkQuotas()
    {
        foreach (var agent in Agents)
        {
            var key = QuotaKey(agent);
            agent.Quota = Quotas.FirstOrDefault(q => q.Key == key);
        }
    }

    private void SaveQuotas()
    {
        try { _store.SaveQuotas(Quotas.Select(q => new WorkforceQuotaReading(q.Key, q.Label, q.Limits))); }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException) { }
    }

    /// <summary>
    /// Asks each account the team runs on for its plan windows, as /usage does: the CLI itself reports them only now
    /// and then. API endpoints have no quota and are skipped; accounts no agent uses any more are dropped.
    /// </summary>
    public async Task RefreshQuotasAsync()
    {
        var wanted = new HashSet<string>();
        foreach (var agent in Agents.ToList())
        {
            var provider = WorkforceProfile.ProviderFor(_settings, agent.CliId, agent.Profile);
            if (!WorkforceProfile.CanUse(agent.ToConfig(), provider) || provider is { IsAccount: false }) continue;
            if (!wanted.Add(QuotaKey(agent))) continue;
            var home = CodaleAccount.ProfileHome(agent.CliId, provider?.AccountId);
            RateLimitSnapshot? limits = null;
            try
            {
                limits = agent.CliId == "codex"
                    ? await Codale.Agents.Codex.CodexUsageClient.FetchAsync(home)
                    : await Codale.Agents.Claude.ClaudeUsageClient.FetchAsync(home);
            }
            catch (Exception)
            {
                // Offline or signed out: the bar keeps the last reading.
            }

            if (_disposed) return;
            if (limits is { } reading) UpdateQuota(agent, reading);
        }

        foreach (var stale in Quotas.Where(q => !wanted.Contains(q.Key)).ToList()) Quotas.Remove(stale);
        HasQuotas = Quotas.Count > 0;
        LinkQuotas();
        SaveQuotas();
    }

    #endregion

    /// <summary>Something failed outside the team's own reporting: it is said in the manager's conversation, never swallowed.</summary>
    public void ReportError(string text) => Say(Manager, WorkforceFeedKind.Notice, "Codale", text, NoticeId, NoticeGlyph);

    private const string NoticeId = "notice";

    private Brush AccentOf(string id) => id == HumanId ? HumanBrush : id == NoticeId ? NoticeBrush : Agents.FirstOrDefault(a => a.Role.Id == id)?.Accent ?? NoticeBrush;

    /// <summary>Shows live activity and queues only the manager's exchange with the human for storage.</summary>
    private void Say(WorkforceAgentItem agent, WorkforceFeedKind kind, string title, string text, string accentId, string glyph, bool folded = false,
        IReadOnlyList<TurnAttachment>? attachments = null, WorkforceSignIn? signIn = null)
    {
        if (!agent.Role.IsManager && !agent.IsTranscriptOpen) return;
        var save = agent.Role.IsManager && kind is WorkforceFeedKind.Human or WorkforceFeedKind.Manager;
        var item = new WorkforceFeedItem(kind, title, text, AccentOf(accentId), glyph)
        {
            IsFolded = folded, AccentId = accentId, Seq = NextSeq(), Attachments = attachments ?? [], SignIn = signIn,
        };
        if (agent.IsRepeat(item)) return;
        agent.Say(item);
        HasFeed = true;
        if (!save) return;
        lock (_unsaved) _unsaved.Add(new(agent.Role.Id, kind.ToString(), title, text, folded, accentId, glyph, item.Attachments.Count > 0 ? item.Attachments : null) { Seq = item.Seq });
        SaveSoon();
    }

    #region Saved Session

    private DispatcherQueueTimer? _saveTimer;
    private DispatcherQueueTimer? _restTimer;

    /// <summary>Lines said but not yet written; only these are written on the next save.</summary>
    private readonly List<Codale.Settings.WorkforceSavedLine> _unsaved = [];

    /// <summary>One save at a time, so lines reach the database in the order they were said.</summary>
    private readonly SemaphoreSlim _saving = new(1, 1);

    /// <summary>The CLI conversations as last written, so they are written again only when one changes.</summary>
    private IReadOnlyList<WorkforceSavedSession> _savedSessions = [];

    private long _lastSeq;

    /// <summary>Orders lines across restarts: time-based, and always above the last one.</summary>
    private long NextSeq() => _lastSeq = Math.Max(_lastSeq + 1, DateTime.UtcNow.Ticks);

    /// <summary>How long the manager's CLI process is kept running with nothing to do before it is let go.</summary>
    private static readonly TimeSpan RestAfter = TimeSpan.FromMinutes(5);

    private WorkforceFeedItem? ToFeed(Codale.Settings.WorkforceSavedLine line) =>
        Enum.TryParse<WorkforceFeedKind>(line.Kind, out var kind)
            ? new(kind, line.Title, line.Text, AccentOf(line.Accent), line.Glyph) { IsFolded = line.Folded, AccentId = line.Accent, Seq = line.Seq, Attachments = line.Attachments ?? [] }
            : null;

    /// <summary>
    /// Brings back the manager's newest messages and its CLI conversation.
    /// </summary>
    private void RestoreSession()
    {
        try
        {
            _store.ImportLegacySession(_projectPath);
            var lines = _store.RecentLines(_projectPath, WorkforceRole.ManagerId, WorkforceAgentItem.RecentWindow);
            if (lines.Count > 0) _lastSeq = Math.Max(_lastSeq, lines[^1].Seq);
            Manager.Restore(lines.Select(ToFeed).OfType<WorkforceFeedItem>().ToArray(),
                more: lines.Count >= WorkforceAgentItem.RecentWindow);
            HasFeed = Manager.HasConversation;

            _savedSessions = _store.LoadCliSessions(_projectPath);
            _orchestrator.RestoreSessions(_savedSessions);
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The tab starts empty; nothing that was saved is lost.
        }
    }

    /// <summary>Reads manager messages said before <paramref name="before"/> once the queue is written.</summary>
    private async Task<IReadOnlyList<WorkforceFeedItem>> EarlierLinesAsync(long before)
    {
        await SaveSessionAsync();
        try
        {
            var lines = await Task.Run(() => _store.LinesBefore(_projectPath, WorkforceRole.ManagerId, before, WorkforceAgentItem.EarlierPage));
            return [.. lines.Select(ToFeed).OfType<WorkforceFeedItem>()];
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Saves a moment after the last message change.</summary>
    private void SaveSoon()
    {
        if (_disposed) return;
        if (_saveTimer is null)
        {
            _saveTimer = _dispatcher.CreateTimer();
            _saveTimer.Interval = TimeSpan.FromSeconds(2);
            _saveTimer.IsRepeating = false;
            _saveTimer.Tick += (_, _) => _ = SaveSessionAsync();
        }

        _saveTimer.Stop();
        _saveTimer.Start();
    }

    /// <summary>
    /// Writes what is new since the last save: the lines said since, and the CLI conversations if one changed.
    /// Lines that could not be written stay queued for the next try.
    /// </summary>
    private async Task SaveSessionAsync()
    {
        await _saving.WaitAsync();
        try
        {
            Codale.Settings.WorkforceSavedLine[] lines;
            lock (_unsaved) lines = [.. _unsaved];
            var sessions = _orchestrator.SavedSessions();
            var sessionsChanged = !sessions.SequenceEqual(_savedSessions);
            if (lines.Length == 0 && !sessionsChanged) return;

            await Task.Run(() =>
            {
                _store.AppendLines(_projectPath, lines);
                if (sessionsChanged) _store.SaveCliSessions(_projectPath, sessions);
            });
            lock (_unsaved) _unsaved.RemoveRange(0, Math.Min(lines.Length, _unsaved.Count));
            _savedSessions = sessions;
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            // The database is busy: the queue is kept and written with the next save.
        }
        finally
        {
            _saving.Release();
        }
    }

    /// <summary>
    /// With nothing to do for a while the manager's CLI process is ended, which frees its memory. Its
    /// conversation is saved, so the next message continues it.
    /// </summary>
    private void RestLater()
    {
        if (_restTimer is null)
        {
            _restTimer = _dispatcher.CreateTimer();
            _restTimer.Interval = RestAfter;
            _restTimer.IsRepeating = false;
            _restTimer.Tick += (_, _) =>
            {
                if (_disposed || IsBusy) return;
                _ = _orchestrator.ReleaseAgentAsync(WorkforceRole.ManagerId);
            };
        }

        _restTimer.Stop();
        _restTimer.Start();
    }

    #endregion

    public WorkforceAgentItem Agent(string id) => Agents.First(a => a.Role.Id == id);

    public WorkforceAgentItem Manager => Agent(WorkforceRole.ManagerId);

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSuggestionHint))]
    public partial string Draft { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ComposerPlaceholder))]
    [NotifyPropertyChangedFor(nameof(ShowSuggestionHint))]
    public partial string? NextPromptSuggestion { get; set; }

    public string ComposerPlaceholder => NextPromptSuggestion ??
        "Tell the manager what you want done, now or later. You can keep writing while the team works.";

    public bool ShowSuggestionHint => NextPromptSuggestion is { Length: > 0 } && Draft.Length == 0;

    /// <summary>Files staged in the composer for the next message to the manager, shown as chips.</summary>
    public ObservableCollection<ComposerAttachment> Attachments { get; } = [];

    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>Why the last attach was refused (too many, wrong type, too large), or "" when there is nothing to say.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAttachmentNotice))]
    public partial string AttachmentNotice { get; set; } = "";

    public bool HasAttachmentNotice => AttachmentNotice.Length > 0;

    /// <summary>At most six files per message, as the chat composer allows.</summary>
    public const int MaxAttachments = 6;

    private const long MaxAttachmentBytes = 20 * 1024 * 1024;

    /// <summary>Stages a picked file for the next message. Returns false (with a notice) when it cannot be used.</summary>
    public bool TryAddAttachment(string path)
    {
        if (Attachments.Count >= MaxAttachments)
        {
            AttachmentNotice = $"Up to {MaxAttachments} attachments per message.";
            return false;
        }

        var kind = TurnAttachment.KindOf(path);
        if (kind is null)
        {
            AttachmentNotice = "Only images (png, jpg, gif, webp), PDFs, and text or code files can be attached.";
            return false;
        }

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            AttachmentNotice = $"{Path.GetFileName(path)} no longer exists.";
            return false;
        }

        if (info.Length > MaxAttachmentBytes)
        {
            AttachmentNotice = $"{Path.GetFileName(path)} is larger than 20 MB.";
            return false;
        }

        if (Attachments.Any(a => string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        AttachmentNotice = "";
        Attachments.Add(new ComposerAttachment { Kind = kind.Value, Name = Path.GetFileName(path), Path = path });
        return true;
    }

    public void RemoveAttachment(ComposerAttachment attachment)
    {
        AttachmentNotice = "";
        Attachments.Remove(attachment);
    }

    /// <summary>Anything has been said since the tab opened or was last started over.</summary>
    [ObservableProperty]
    public partial bool HasFeed { get; set; }

    /// <summary>A message travelled along a wire: from one id to another ("human", "manager" or a specialist's id).</summary>
    public event Action<string, string>? Signal;

    /// <summary>Something changed that the wires or the tab icon show.</summary>
    public event EventHandler? ActivityChanged;

    /// <summary>
    /// The human is wanted, live: the team finished its work, or cannot go on without them (an approval, an answer). Never raised
    /// for a step along the way, so a job that takes many manager replies notifies once. Arguments: a title and a line of detail.
    /// </summary>
    public event Action<string, string>? AttentionRequested;

    /// <summary>What the manager last said, for the notification that the work ended.</summary>
    private string _lastManagerText = "";

    /// <summary>The human was already told the team waits for them; cleared when they answer or the work ends.</summary>
    private bool _toldWaiting;

    private static string NotificationLine(string text)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        return line.Length > 140 ? line[..139] + "…" : line;
    }

    /// <summary>Asks for the human once while the team waits for them.</summary>
    private void TellWaiting(string title, string detail)
    {
        if (_toldWaiting) return;
        _toldWaiting = true;
        AttentionRequested?.Invoke(title, NotificationLine(detail));
    }

    /// <summary>
    /// The configured Codale servers available to every specialist.
    /// Each specialist receives a browser session key scoped to this Multi Agent tab.
    /// </summary>
    private IReadOnlyList<McpServerSpec> ToolServersFor(WorkforceRole role)
    {
        if (role.IsManager) return [];

        return [.. _mcp.Servers().Select(server => server.Name == McpServerSettings.BrowserName
            ? server with
            {
                Env = new Dictionary<string, string>(server.Env ?? new Dictionary<string, string>())
                {
                    ["CODALE_BROWSER_SESSION"] = $"{_browserSessionPrefix}-{role.Id}",
                    ["CODALE_BROWSER_LABEL"] = role.Name,
                },
            }
            : server)];
    }

    /// <summary>
    /// Desktop behavior for Workforce sessions, whose tools run without Codale approval prompts.
    /// </summary>
    private const string TeamDesktopDirective = "On the desktop, bring the window you need to the front and take a screenshot before acting. Use computer_find or computer_click_element for named controls. Leave Codale's own window alone.";

    private AgentSessionRequest RequestFor(WorkforceRole role)
    {
        WorkforceAgentConfig config;
        try
        {
            config = _store.LoadOrInitializeConfig(_settings.DefaultChatCli).First(c => c.AgentId == role.Id);
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            throw new WorkforceSessionBlockedException("Could not load the saved agent settings. Open Settings > Agents and try again.");
        }

        var provider = WorkforceProfile.ProviderFor(_settings, config.CliId, config.Profile);
        if (!WorkforceProfile.CanUse(config, provider))
            throw new WorkforceSessionBlockedException($"{role.Name}'s saved CLI or account is unavailable. Choose its CLI and account in Settings > Agents.");

        var codex = config.CliId == "codex";
        var endpoint = codex ? CliEndpointSettings.CodexEnvironment(provider) : CliEndpointSettings.ClaudeEnvironment(provider);
        var environment = endpoint is null ? new Dictionary<string, string>() : new Dictionary<string, string>(endpoint);
        var accountHome = CodaleAccount.ProfileHome(config.CliId, provider?.AccountId);
        environment[codex ? CodaleAccount.CodexVariable : CodaleAccount.ClaudeVariable] = accountHome;
        _agentRoutes[role.Id] = (config.CliId, accountHome);
        var model = config.Model ?? (provider is { IsAccount: false } ? provider.ModelForTier("pro") : null);
        var roots = _extraRoots();
        var tools = ToolServersFor(role);
        var directive = _mcp.Directive([.. tools.Where(server => server.Name != McpServerSettings.ComputerName)]);
        if (tools.Any(server => server.Name == McpServerSettings.ComputerName))
            directive = (directive + " " + TeamDesktopDirective).TrimStart();
        // Long-running commands run in Codale's terminals, listed in the tab's task tray where the human can stop them;
        // the CLI's own background shells are refused, since they die with the CLI and nobody could see or stop them.
        var taskServers = role.IsManager ? [] : TaskServersFor(role);
        string? shellGuard = null;
        if (taskServers.Count > 0)
        {
            directive = (directive + " " + TeamTasksDirective).TrimStart();
            shellGuard = codex ? null : _mcp.TasksGuardCommand();
        }
        return new AgentSessionRequest
        {
            CliId = config.CliId,
            WorkingDirectory = _projectPath,
            PromptSuggestions = role.IsManager && _settings.SuggestNextPrompt,
            Model = model,
            Environment = environment,
            // Codale's tools the role needs (browser, desktop, phone), then the user's own MCP servers (asset generators,
            // data tools), which are part of each specialist's kit.
            McpServers = role.IsManager ? [] : [.. tools, .. taskServers, .. _mcp.ExtensionServers(out _)],
            SystemPromptAppend = directive,
            BackgroundShellGuardCommand = shellGuard,
            AdditionalDirectories = roots,
            AdditionalDirectoriesSource = _extraRoots,
            CodexFeatures = codex && !role.IsManager ? _mcp.CodexFeatures() : null,
            Chrome = !codex && !role.IsManager ? _mcp.ClaudeChrome() : null,
            DisallowedTools = !codex && !role.IsManager ? _mcp.ClaudeDisallowedTools() : null,
            CodexProvider = codex ? CliEndpointSettings.CodexProvider(provider) : null,
            ContextWindow = codex ? CliEndpointSettings.ContextWindowFor(provider, model) : null,
        };
    }

    /// <summary>
    /// Composer commands the manager takes as delegated requests. The request text is expanded only at dispatch, so the
    /// queue and the feed keep the words as typed.
    /// </summary>
    public static IReadOnlyList<(string Name, string Description, string Request)> ComposerCommands { get; } =
    [
        ("diff", "Show the changes made in the working tree",
            "Ask a Junior Developer to inspect the current working tree with git status and git diff and summarize the changes. This is an inspection task."),
        ("review", "Review the current changes for problems",
            "Ask the Senior Developer to inspect the current working tree directly and report correctness and maintainability findings. This is a review task."),
    ];

    /// <summary>
    /// Expands a leading /diff or /review into its delegated request. Only a complete alias at the very start counts
    /// ("/diffs" does not match); the words after it stay as the instruction.
    /// </summary>
    internal static string ExpandForManager(string text)
    {
        var trimmed = text.TrimStart();
        foreach (var (name, _, request) in ComposerCommands)
        {
            var alias = "/" + name;
            if (!trimmed.StartsWith(alias, StringComparison.OrdinalIgnoreCase)) continue;
            var rest = trimmed[alias.Length..];
            if (rest.Length > 0 && !char.IsWhiteSpace(rest[0])) continue;
            var trailing = rest.Trim();
            return trailing.Length == 0 ? request : request + "\n\nAlso: " + trailing;
        }

        return text;
    }

    private Task<IReadOnlyList<string>>? _composerIndex;
    private string? _composerIndexRoot;
    private DateTimeOffset _composerIndexAt;

    /// <summary>The manager's workspace files, indexed once and refreshed after a minute so new files show up.</summary>
    private Task<IReadOnlyList<string>> ComposerFileIndex()
    {
        var stale = DateTimeOffset.UtcNow - _composerIndexAt > TimeSpan.FromSeconds(60);
        if (_composerIndex is null || stale || !string.Equals(_composerIndexRoot, _projectPath, StringComparison.OrdinalIgnoreCase))
        {
            var root = _projectPath;
            _composerIndexRoot = root;
            _composerIndexAt = DateTimeOffset.UtcNow;
            _composerIndex = Task.Run(() => WorkspaceFileIndex.Enumerate(root));
        }

        return _composerIndex;
    }

    /// <summary>
    /// Suggestion rows for the / or @ token at the caret: /diff and /review, or workspace files under the manager's root,
    /// ranked as the chat composer ranks them. Files insert as relative paths, and a root file gets an explicit "./" so it
    /// cannot be mistaken for an attachment's name.
    /// </summary>
    public async Task<IReadOnlyList<SuggestionItem>> GetComposerSuggestionsAsync(ComposerCompletion.Token token)
    {
        if (token.Trigger == '/')
        {
            // A change waiting for the human comes first: /approve and /refuse for each, with the task id filled in.
            var decisions = Approvals.SelectMany(a => new[]
            {
                new SuggestionItem { Title = $"/approve {a.TaskId}", Detail = "Approve: " + a.Action, Insert = $"/approve {a.TaskId}", IsCommand = true },
                new SuggestionItem { Title = $"/refuse {a.TaskId}", Detail = "Refuse: " + a.Action, Insert = $"/refuse {a.TaskId}", IsCommand = true },
            }).Where(s => s.Title.StartsWith("/" + token.Query, StringComparison.OrdinalIgnoreCase));
            return [.. decisions, .. ComposerCommands
                .Where(c => c.Name.StartsWith(token.Query, StringComparison.OrdinalIgnoreCase))
                .Select(c => new SuggestionItem { Title = "/" + c.Name, Detail = c.Description, Insert = "/" + c.Name, IsCommand = true })];
        }

        if (token.Trigger != '@' || token.Query.Length > 260)
        {
            return [];
        }

        var files = await ComposerFileIndex();
        return [.. WorkspaceFileIndex.Match(files, token.Query).Take(12).Select(file => new SuggestionItem
        {
            Title = file,
            Detail = Path.GetDirectoryName(file)?.Replace('\\', '/') ?? "",
            Insert = file.Contains('/') ? file : "./" + file,
        })];
    }

    /// <summary>
    /// Answers a human decision typed in the composer: "/approve &lt;task id&gt; [note]" or "/refuse &lt;task id&gt; [note]". Only
    /// the composer's Send calls this, so the manager can never issue one. Returns false (and does nothing) when the text is
    /// not such a command, so it goes on to the manager as an ordinary message.
    /// </summary>
    private bool AnswerClearanceCommand(string text)
    {
        var parts = text.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        bool approve = parts[0].Equals("/approve", StringComparison.OrdinalIgnoreCase);
        if (!approve && !parts[0].Equals("/refuse", StringComparison.OrdinalIgnoreCase)) return false;

        var manager = Manager;
        Say(manager, WorkforceFeedKind.Human, "You", text, HumanId, HumanGlyph);
        int taskId;
        string note;
        if (parts.Length >= 2 && int.TryParse(parts[1], out taskId) && taskId > 0)
        {
            note = parts.Length > 2 ? parts[2] : "";
        }
        else if (_orchestrator.PendingHumanClearances() is [var only])
        {
            // One change waits: "/approve" alone, or with a note, answers it.
            taskId = only.TaskId;
            note = text[parts[0].Length..].Trim();
        }
        else
        {
            var pending = _orchestrator.PendingHumanClearances();
            Say(manager, WorkforceFeedKind.Notice, "Codale", pending.Count == 0
                ? "No change is waiting for your decision."
                : "Several changes wait for your decision (tasks " + string.Join(", ", pending.Select(p => p.TaskId)) +
                  "). Use the Approve or Refuse buttons above the message box, or /approve <task id> [note].", NoticeId, NoticeGlyph);
            return true;
        }

        AnswerClearance(taskId, approve, note);
        return true;
    }

    /// <summary>
    /// Sends the draft to the manager. It never waits for the team: while the manager is busy the message waits in
    /// its inbox and is read with whatever else came in.
    /// </summary>
    public void Send()
    {
        var text = Draft.Trim();
        var staged = Attachments.ToList();
        var files = staged.Select(a => a.ToTurnAttachment()).ToList();
        if ((text.Length == 0 && files.Count == 0) || _disposed) return;
        NextPromptSuggestion = null;
        // A decision on a change that needs the human's authority is the human's alone: it is answered here and never queued to the manager.
        _toldWaiting = false;
        if (AnswerClearanceCommand(text))
        {
            Draft = "";
            Attachments.Clear();
            AttachmentNotice = "";
            return;
        }

        Draft = "";
        Attachments.Clear();
        AttachmentNotice = "";
        var manager = Manager;
        // It waits above the composer until the manager reads it, then moves into the conversation (MessagesTaken).
        var queued = new WorkforceQueuedMessage(++_nextMessage, text, staged);
        Queue.Add(queued);
        UpdateQueue();
        _restTimer?.Stop();
        AddUsage(null, default, 0, 1);
        if (!IsBusy)
        {
            LoadSetup();
            // A new job: last job's done and failed marks are cleared.
            foreach (var agent in Agents.Where(a => !a.Role.IsManager && a.State != WorkforceAgentState.Idle))
            {
                agent.State = WorkforceAgentState.Idle;
                agent.StatusText = "Idle";
            }
        }

        // Busy reading or answering: the message waits for it. Idle: it reads it now.
        var waits = manager.IsWorking;
        manager.State = WorkforceAgentState.Working;
        if (!waits) manager.StatusText = "Reading your message";
        IsBusy = true;
        Signal?.Invoke(HumanId, WorkforceRole.ManagerId);
        ActivityChanged?.Invoke(this, EventArgs.Empty);
        // The queue and the feed keep the words as typed; only the manager reads the expanded request.
        _ = _orchestrator.SendAsync(ExpandForManager(text), files, queued.Id);
    }

    private long _nextMessage;

    private bool _signingIn;

    /// <summary>
    /// Signs a server added in Codale's Settings in again, with the same browser sign-in Settings uses, then asks the manager
    /// to retry. What went wrong, if anything, is said in the manager's conversation.
    /// </summary>
    public async Task SignInCodaleServerAsync(WorkforceSignIn signIn)
    {
        if (_signingIn || _disposed) return;
        _signingIn = true;
        string? problem = null;
        try
        {
            Say(Manager, WorkforceFeedKind.Notice, $"Signing in to {signIn.Route.Display}", "Approve access in your browser.", NoticeId, NoticeGlyph);
            if (!await _mcp.ReconnectAsync(signIn.Route.Display, CancellationToken.None))
                problem = $"{signIn.Route.Display} is no longer set up for browser sign-in. Check it in Settings, under Extensions.";
        }
        catch (OperationCanceledException)
        {
            problem = "Sign-in timed out. Try again.";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            problem = $"Could not sign in to {signIn.Route.Display}. Approve access in your browser, or reconnect it in Settings, under Extensions.";
        }
        finally
        {
            _signingIn = false;
        }

        if (_disposed) return;
        if (problem is not null)
        {
            Say(Manager, WorkforceFeedKind.Notice, $"Not signed in to {signIn.Route.Display}", problem, NoticeId, NoticeGlyph);
            return;
        }

        RetryAfterSignIn(signIn);
    }

    /// <summary>The human signed the server in again: the manager is asked to hand out the blocked work again.</summary>
    public void RetryAfterSignIn(WorkforceSignIn signIn)
    {
        if (_disposed) return;
        var agent = Agent(signIn.AgentId);
        Draft = $"I signed in to {signIn.Route.Display} again. Retry task {signIn.TaskId} ({agent.Role.Name}), which was blocked on that sign-in.";
        Send();
    }

    /// <summary>Messages you sent that the manager has not read yet, oldest first.</summary>
    public ObservableCollection<WorkforceQueuedMessage> Queue { get; } = [];

    [ObservableProperty]
    public partial bool HasQueue { get; set; }

    [ObservableProperty]
    public partial string QueueLabel { get; set; } = "";

    private void UpdateQueue()
    {
        HasQueue = Queue.Count > 0;
        QueueLabel = Queue.Count == 1 ? "1 message waiting for the manager" : $"{Queue.Count} messages waiting for the manager";
    }

    /// <summary>The manager read these: they leave the queue and join the conversation, in the order sent.</summary>
    private void TakeFromQueue(IReadOnlyList<long> ids)
    {
        var manager = Manager;
        foreach (var id in ids)
        {
            if (Queue.FirstOrDefault(q => q.Id == id) is not { } message) continue;
            Queue.Remove(message);
            // The files ride with the message so the transcript shows them as pills (the files themselves go to the agents).
            var files = message.Attachments.Select(f => f.ToTurnAttachment()).ToList();
            Say(manager, WorkforceFeedKind.Human, "You", message.Text, HumanId, HumanGlyph, attachments: files);
        }

        UpdateQueue();
    }

    /// <summary>Takes a waiting message back before the manager reads it. False when it already has.</summary>
    public bool RemoveQueued(WorkforceQueuedMessage message)
    {
        if (!_orchestrator.Withdraw(message.Id)) return false;
        Queue.Remove(message);
        UpdateQueue();
        return true;
    }

    /// <summary>
    /// Takes a waiting message back into the composer to change it: its words go before whatever you were writing, and
    /// its files are staged again. False when the manager already read it.
    /// </summary>
    public bool EditQueued(WorkforceQueuedMessage message)
    {
        if (!RemoveQueued(message)) return false;
        RestoreToComposer([message]);
        return true;
    }

    /// <summary>Puts messages back into the composer (a stop dropped them, or you are editing one).</summary>
    private void RestoreToComposer(IReadOnlyList<WorkforceQueuedMessage> messages)
    {
        if (messages.Count == 0) return;
        // The words first: they hold each file's @mention, which the composer turns into a pill once the file is staged.
        var parts = messages.Select(m => m.Text).Where(t => t.Length > 0).ToList();
        if (Draft.Trim().Length > 0) parts.Add(Draft.Trim());
        Draft = string.Join("\n\n", parts);
        foreach (var file in messages.SelectMany(m => m.Attachments))
        {
            if (!Attachments.Any(a => string.Equals(a.Path, file.Path, StringComparison.OrdinalIgnoreCase)) && Attachments.Count < MaxAttachments)
                Attachments.Add(file);
        }
    }

    /// <summary>A stop or a fresh start forgets unread messages: they come back to the composer instead of being lost.</summary>
    private void ReturnQueueToComposer()
    {
        var dropped = Queue.ToList();
        Queue.Clear();
        UpdateQueue();
        RestoreToComposer(dropped);
    }

    /// <summary>The team has nothing left to do: the job's end, however many messages it took.</summary>
    private void OnIdle()
    {
        IsBusy = false;
        foreach (var agent in Agents.Where(a => a.IsWorking))
        {
            agent.State = WorkforceAgentState.Idle;
            agent.StatusText = agent.Role.IsManager ? "Waiting for you" : "Idle";
        }

        if (_setupChanged) TakeUpSetup();
        else
        {
            LoadSetup();
            _ = RefreshQuotasAsync();
        }
        // The CLI conversations now have their ids: save them with what was said.
        SaveSoon();
        RestLater();
        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task StopAsync()
    {
        await _orchestrator.StopAsync();
        NextPromptSuggestion = null;
        ReturnQueueToComposer();
    }

    #region Approvals

    /// <summary>
    /// The changes waiting for the human's decision, read from the orchestrator itself, so a request is never only a chat
    /// bubble that scrolled away: it stays here, with its buttons, until it is answered or its task ends.
    /// </summary>
    public ObservableCollection<WorkforceApprovalItem> Approvals { get; } = [];

    [ObservableProperty]
    public partial bool HasApprovals { get; set; }

    private void SyncApprovals()
    {
        var pending = _orchestrator.PendingHumanClearances();
        if (pending.Select(p => p.TaskId).SequenceEqual(Approvals.Select(a => a.TaskId))) return;
        Approvals.Clear();
        foreach (var request in pending) Approvals.Add(new WorkforceApprovalItem(request, Agent(request.AgentId).Role.Name));
        HasApprovals = Approvals.Count > 0;
    }

    /// <summary>The human's Approve or Refuse button on a waiting change.</summary>
    public void AnswerApproval(int taskId, bool approve)
    {
        if (_disposed) return;
        _toldWaiting = false;
        var note = Draft.Trim();
        Say(Manager, WorkforceFeedKind.Human, "You", (approve ? "Approved" : "Refused") + $" task {taskId}" + (note.Length > 0 ? ": " + note : ""), HumanId, HumanGlyph);
        // A note typed in the composer goes with the decision, as it would after /approve.
        if (AnswerClearance(taskId, approve, note) && note.Length > 0) Draft = "";
    }

    /// <summary>Gives the human's decision to the orchestrator and says what came of it. False when nothing waited under that id.</summary>
    private bool AnswerClearance(int taskId, bool approve, string note)
    {
        var manager = Manager;
        var answered = _orchestrator.ResolveHumanClearance(taskId, approve, note);
        Say(manager, WorkforceFeedKind.Notice, "Codale", answered
            ? (approve ? "Approved" : "Refused") + $" task {taskId}. The manager is told your answer."
            : $"No change is waiting for your decision under task {taskId}. It may have been answered or stopped already.", NoticeId, NoticeGlyph);
        SyncApprovals();
        return answered;
    }

    #endregion

    #region Todos

    /// <summary>The manager's checklist as shown: open items and dropped ones, in the order asked. Done items leave the panel as soon as they are done.</summary>
    public ObservableCollection<WorkforceTodoItem> Todos { get; } = [];

    [ObservableProperty]
    public partial bool HasTodos { get; set; }

    [ObservableProperty]
    public partial string TodoLabel { get; set; } = "";

    private void ShowTodos(IReadOnlyList<WorkforceTodo> todos)
    {
        string NameOf(string id) => Agents.FirstOrDefault(a => a.Role.Id == id)?.Role.Name ?? id;
        Todos.Clear();
        var shown = todos.Where(t => t.IsOpen).Concat(todos.Where(t => t.State == WorkforceTodoState.Dropped).OrderByDescending(t => t.UpdatedAt)).ToArray();
        foreach (var todo in shown)
            Todos.Add(new WorkforceTodoItem(todo, NameOf));
        var open = shown.Count(t => t.IsOpen);
        var dropped = shown.Length - open;
        HasTodos = shown.Length > 0;
        TodoLabel = "Todos · " + (dropped == 0 ? $"{open} open" : $"{open} open, {dropped} dropped");
    }

    /// <summary>Takes a todo off the list. The manager is told with your next message when it was still open.</summary>
    public void RemoveTodo(string id) => _orchestrator.RemoveTodo(id);

    #endregion

    #region Schedule

    /// <summary>Work set for later, soonest first.</summary>
    public ObservableCollection<WorkforceScheduleItem> Scheduled { get; } = [];

    [ObservableProperty]
    public partial bool HasScheduled { get; set; }

    [ObservableProperty]
    public partial string ScheduleLabel { get; set; } = "";

    private void ShowSchedule(IReadOnlyList<WorkforceScheduledTask> tasks)
    {
        var now = DateTimeOffset.Now;
        Scheduled.Clear();
        foreach (var task in tasks.OrderBy(t => t.Due))
            Scheduled.Add(new WorkforceScheduleItem(task, Agents.FirstOrDefault(a => a.Role.Id == task.AgentId)?.Role.Name ?? task.AgentId, now));
        HasScheduled = Scheduled.Count > 0;
        ScheduleLabel = Scheduled.Count == 1 ? "1 scheduled" : $"{Scheduled.Count} scheduled";
    }

    /// <summary>Times shown as "in 3 h" go stale: the tab refreshes them when the list is opened.</summary>
    public void RefreshSchedule() => ShowSchedule(_orchestrator.Scheduled);

    public void CancelScheduled(string id)
    {
        if (_orchestrator.CancelScheduled(id))
            Say(Manager, WorkforceFeedKind.Notice, "Schedule", $"You cancelled scheduled task {id}. The manager is told with your next message.", NoticeId, NoticeGlyph);
    }

    #endregion

    /// <summary>Clears every conversation and starts each agent's session over. Memories and the day's usage stay.</summary>
    public async Task StartOverAsync()
    {
        await _orchestrator.ResetAsync();
        NextPromptSuggestion = null;
        ReturnQueueToComposer();
        _saveTimer?.Stop();
        HasFeed = false;
        await _saving.WaitAsync();
        try
        {
            lock (_unsaved) _unsaved.Clear();
            _savedSessions = [];
            await Task.Run(() => _store.DeleteSession(_projectPath));
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException) { }
        finally
        {
            _saving.Release();
        }
        foreach (var agent in Agents)
        {
            agent.ClearConversation();
            agent.State = WorkforceAgentState.Idle;
            agent.TaskText = "";
            agent.StatusText = agent.Role.IsManager ? "Waiting for you" : "Idle";
        }
        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnWorkforceEvent(WorkforceEvent item) => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed) return;
        try
        {
            Show(item);
            // Read from the orchestrator after every update, so a request shows (and leaves) whatever event brought it.
            SyncApprovals();
        }
        catch (Exception e)
        {
            ReportError("Could not show an update from the team: " + e.Message);
        }
    });

    private void Show(WorkforceEvent item)
    {
        var manager = Manager;
        switch (item)
        {
            case WorkforceAgentChanged changed:
                var agent = Agent(changed.AgentId);
                agent.State = changed.State;
                agent.StatusText = changed.Detail;
                // "Thinking" between every tool call would bury the steps worth reading.
                if (changed.State == WorkforceAgentState.Working && changed.Detail is { Length: > 0 } and not ("Thinking" or "Writing response"))
                    Say(agent, WorkforceFeedKind.Step, DateTime.Now.ToString("HH:mm:ss"), changed.Detail, agent.Role.Id, "");
                if (changed.Task is { } task)
                {
                    agent.TaskText = task.Trim();
                }
                ActivityChanged?.Invoke(this, EventArgs.Empty);
                break;
            case WorkforcePromptSuggestionChanged suggestion when suggestion.MessageId == _nextMessage:
                NextPromptSuggestion = _settings.SuggestNextPrompt ? suggestion.Text : null;
                break;
            case WorkforceManagerSaid said:
                Say(manager, WorkforceFeedKind.Manager, manager.Role.Name, said.Text, manager.Role.Id, manager.Role.Glyph);
                Signal?.Invoke(WorkforceRole.ManagerId, HumanId);
                // Not a notification: the manager speaks at every step. The human is told when the work ends or waits for them.
                _lastManagerText = said.Text;
                break;
            case WorkforceWaitingForHuman waitingForHuman:
                TellWaiting("Your team is waiting for you", waitingForHuman.Text);
                break;
            case WorkforceQuestionAsked question:
                var asker = Agent(question.AgentId);
                Say(manager, WorkforceFeedKind.Report, $"{asker.Role.Name} asks (task {question.TaskId})", question.Question, asker.Role.Id, ReportGlyph, folded: true);
                Signal?.Invoke(question.AgentId, WorkforceRole.ManagerId);
                break;
            case WorkforceDelegated delegated:
                var to = Agent(delegated.AgentId);
                Say(manager, WorkforceFeedKind.Delegation, "To " + to.Role.Name, delegated.Task, to.Role.Id, SendGlyph, folded: true);
                Say(to, WorkforceFeedKind.Delegation, manager.Role.Name, delegated.Task, manager.Role.Id, manager.Role.Glyph);
                Signal?.Invoke(WorkforceRole.ManagerId, delegated.AgentId);
                break;
            case WorkforceReported reported:
                var from = Agent(reported.AgentId);
                Say(manager, WorkforceFeedKind.Report, from.Role.Name + (reported.Failed ? " failed" : " reported back"), reported.Report, from.Role.Id, ReportGlyph, folded: true);
                Say(from, WorkforceFeedKind.Report, from.Role.Name + (reported.Failed ? " (failed)" : ""), reported.Report, from.Role.Id, from.Role.Glyph);
                Signal?.Invoke(reported.AgentId, WorkforceRole.ManagerId);
                break;
            case WorkforceUsed used:
                AddUsage(used.AgentId, used.Tokens, 1, 0);
                break;
            case WorkforceQuotaChanged quota:
                UpdateQuota(Agent(quota.AgentId), quota.Limits);
                break;
            case WorkforceMemorySaved:
                _ = RefreshMemoryCountsAsync();
                break;
            case WorkforceNotice notice:
                ReportError(notice.Text);
                break;
            case WorkforceBusyChanged busy:
                if (busy.Busy)
                {
                    _restTimer?.Stop();
                    IsBusy = true;
                    ActivityChanged?.Invoke(this, EventArgs.Empty);
                }
                // Raised after the send that started the next job is already shown: only a real end settles the tab.
                else if (!_orchestrator.IsBusy)
                {
                    OnIdle();
                    // The one notification for the whole job, however many steps and manager replies it took.
                    var open = Todos.Count(t => t.IsOpen);
                    AttentionRequested?.Invoke(open > 0 ? "Your team stopped with work still open" : "Your team finished",
                        _lastManagerText.Length > 0 ? NotificationLine(_lastManagerText) : "The team has nothing left to do");
                    _toldWaiting = false;
                    _lastManagerText = "";
                }
                break;
            case WorkforceMessagesTaken taken:
                TakeFromQueue(taken.Ids);
                break;
            case WorkforceQueued queued:
                var waiting = Agent(queued.AgentId);
                Say(manager, WorkforceFeedKind.Delegation, $"Queued for {waiting.Role.Name} (task {queued.TaskId})", queued.Task, waiting.Role.Id, SendGlyph, folded: true);
                break;
            case WorkforceScheduleChanged schedule:
                ShowSchedule(schedule.Tasks);
                break;
            case WorkforceTodosChanged list:
                ShowTodos(list.Todos);
                break;
            case WorkforceScheduleFired fired:
                var target = Agent(fired.Task.AgentId);
                Say(manager, WorkforceFeedKind.Notice, $"Scheduled task {fired.Task.Id} is due" + (target.Role.IsManager ? "" : " · " + target.Role.Name),
                    fired.Task.Task, NoticeId, NoticeGlyph, folded: true);
                Signal?.Invoke(target.Role.IsManager ? HumanId : WorkforceRole.ManagerId, target.Role.Id);
                break;
            case WorkforceBlockedTask { McpServer: { } server } signInBlock:
                // An MCP server's sign-in expired. Only the human can sign it in again, so they get the way to do it right here.
                var signInAgent = Agent(signInBlock.AgentId);
                if (!_agentRoutes.TryGetValue(signInBlock.AgentId, out var signInRoute)) break;
                var route = McpSignIn.For(server, signInRoute.Cli, signInRoute.Home);
                Say(manager, WorkforceFeedKind.Notice, $"{signInAgent.Role.Name} needs you to sign in to {route.Display} (task {signInBlock.TaskId})",
                    $"{signInBlock.Reason}\n\n{route.Steps}", NoticeId, NoticeGlyph, signIn: new(route, signInBlock.AgentId, signInBlock.TaskId));
                Signal?.Invoke(signInBlock.AgentId, HumanId);
                TellWaiting($"Sign in to {route.Display}", $"{signInAgent.Role.Name} is waiting for you to sign in to {route.Display}.");
                break;
            case WorkforceBlockedTask blocked:
                // A specialist's task stopped (provider or access problem, or the human must answer). The manager's own block
                // arrives as WorkforceNotice and is shown there, so it is not repeated here.
                var blockedAgent = Agent(blocked.AgentId);
                if (blocked.Kind == "provider")
                {
                    // The agent's CLI or account stopped it: only the human can put that right, so it is a warning.
                    Say(manager, WorkforceFeedKind.Notice, $"{blockedAgent.Role.Name} is blocked on task {blocked.TaskId}", blocked.Reason, NoticeId, NoticeGlyph);
                }
                else
                {
                    // A blocker the specialist wrote goes to the manager, who often clears it alone (another brief, another
                    // specialist) and says so when it does need the human. Shown as the specialist's word to the manager, not as a warning.
                    Say(manager, WorkforceFeedKind.Report, $"{blockedAgent.Role.Name} is blocked (task {blocked.TaskId})", blocked.Reason, blockedAgent.Role.Id, ReportGlyph, folded: true);
                    Signal?.Invoke(blocked.AgentId, WorkforceRole.ManagerId);
                }
                break;
            case WorkforceClearanceRequested clearance when clearance.NeedsHuman:
                // Only a change that needs the human's authority is shown to them; the manager handles the rest.
                var askingAgent = Agent(clearance.AgentId);
                var files = clearance.Files.Count > 0 ? string.Join(", ", clearance.Files) : "no files named";
                Say(manager, WorkforceFeedKind.Notice, $"{askingAgent.Role.Name} asks for your approval (task {clearance.TaskId})",
                    $"{clearance.Action}\nFiles and resources: {files}\nRisk: {clearance.Risk}\n" +
                    $"Use Approve or Refuse above the message box, or type /approve {clearance.TaskId} or /refuse {clearance.TaskId}, optionally followed by a note.", NoticeId, NoticeGlyph);
                Signal?.Invoke(clearance.AgentId, HumanId);
                TellWaiting($"{askingAgent.Role.Name} needs your approval", clearance.Action);
                break;
        }
    }

    #region Background Tasks

    /// <summary>What a specialist reads about long-running commands; short, since it rides in every request.</summary>
    private const string TeamTasksDirective =
        "Background shells are refused here (run_in_background, &, Start-Job, nohup). For a dev server, watcher or any command " +
        "that keeps running, call mcp__codale-terminal__run_in_terminal; read_terminal follows its output and stop_terminal ends it. " +
        "Quick commands run normally. Stop the terminals you started once your task no longer needs them.";

    /// <summary>The terminals the specialists started, each with the agent that started it, newest first.</summary>
    public ObservableCollection<WorkforceBackgroundTask> BackgroundTasks { get; } = [];

    /// <summary>How many are still running: the count on the top bar's badge.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRunningTasks))]
    [NotifyPropertyChangedFor(nameof(RunningTasksLabel))]
    public partial int RunningTaskCount { get; set; }

    public bool HasRunningTasks => RunningTaskCount > 0;

    public bool HasBackgroundTasks => BackgroundTasks.Count > 0;

    public bool HasFinishedTasks => BackgroundTasks.Any(t => !t.Task.IsRunning);

    public string RunningTasksLabel => RunningTaskCount switch
    {
        0 => "No background tasks running",
        1 => "1 background task running",
        _ => $"{RunningTaskCount} background tasks running",
    };

    private readonly Dictionary<string, WorkforceTaskHost> _taskHosts = [];
    private DispatcherQueueTimer? _taskTimer;

    /// <summary>
    /// The specialist's own terminal and command servers, wired to a pipe of its own so each terminal is listed under the
    /// agent that started it. Empty when the tasks server did not ship or the tab has no workspace terminals.
    /// </summary>
    private IReadOnlyList<McpServerSpec> TaskServersFor(WorkforceRole role)
    {
        if (_terminals is null || !_mcp.TasksAvailable || _disposed) return [];
        WorkforceTaskHost host;
        lock (_taskHosts)
        {
            if (!_taskHosts.TryGetValue(role.Id, out host!))
            {
                host = new WorkforceTaskHost(this, role);
                host.Start(_terminals(host));
                _taskHosts[role.Id] = host;
            }
        }
        return [.. _mcp.TaskServerSpecs(host.Pipe, host.Token)
            .Where(server => server.Name is Codale.Mcp.CodaleServers.Terminal or Codale.Mcp.CodaleServers.Command)];
    }

    /// <summary>A terminal a specialist opened: listed (on the UI thread) and started hidden, as a chat's are.</summary>
    private void TrackTerminal(WorkforceRole role, TerminalViewModel terminal)
    {
        var task = new RunningTaskItem
        {
            ToolUseId = "workforce-terminal-" + terminal.Id,
            IsWorkspaceTerminal = true,
            ShellId = terminal.Id,
            Kind = RunningTaskKind.Shell,
            Title = terminal.CommandText ?? "Terminal",
            Description = terminal.CommandName is { } name && name != terminal.CommandText ? name : "",
            Header = RunningTaskItem.CommandHeader(terminal.CommandText ?? ""),
        };

        void OnOutput(object? sender, string output) => task.AppendOutput(output);
        void Detach()
        {
            terminal.OutputReceived -= OnOutput;
            terminal.PropertyChanged -= OnChanged;
        }
        void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(TerminalViewModel.Activity) || terminal.Activity == TerminalActivity.Busy) return;
            task.Status = terminal.Activity == TerminalActivity.Error ? RunningTaskStatus.Failed : RunningTaskStatus.Completed;
            Detach();
        }

        // Closing the terminal ends its whole process tree: what a hung command needs.
        task.Cancel = () =>
        {
            Detach();
            terminal.Close();
            task.Status = RunningTaskStatus.Ended;
        };
        task.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(RunningTaskItem.Status)) CountTasks();
        };
        terminal.OutputReceived += OnOutput;
        terminal.PropertyChanged += OnChanged;

        BackgroundTasks.Insert(0, new WorkforceBackgroundTask(Agent(role.Id), task));
        // Only the latest finished ones are kept, so the list does not grow for the life of the tab.
        foreach (var old in BackgroundTasks.Where(t => !t.Task.IsRunning).Skip(20).ToList()) BackgroundTasks.Remove(old);
        CountTasks();
        terminal.Toggle();
    }

    private void CountTasks()
    {
        RunningTaskCount = BackgroundTasks.Count(t => t.Task.IsRunning);
        OnPropertyChanged(nameof(HasBackgroundTasks));
        OnPropertyChanged(nameof(HasFinishedTasks));
        if (RunningTaskCount > 0)
        {
            if (_taskTimer is null)
            {
                _taskTimer = _dispatcher.CreateTimer();
                _taskTimer.Interval = TimeSpan.FromSeconds(1);
                _taskTimer.Tick += (_, _) =>
                {
                    foreach (var running in BackgroundTasks.Where(t => t.Task.IsRunning)) running.Task.RefreshElapsed();
                };
            }
            if (!_taskTimer.IsRunning) _taskTimer.Start();
        }
        else _taskTimer?.Stop();
    }

    /// <summary>Stops a running task: the human's way out of a hung or forgotten command.</summary>
    public void StopBackgroundTask(WorkforceBackgroundTask task)
    {
        if (task.Task.CanStop) task.Task.Cancel?.Invoke();
    }

    public void StopAllBackgroundTasks()
    {
        foreach (var task in BackgroundTasks.Where(t => t.Task.CanStop).ToList()) task.Task.Cancel?.Invoke();
    }

    public void ClearFinishedTasks()
    {
        foreach (var done in BackgroundTasks.Where(t => !t.Task.IsRunning).ToList()) BackgroundTasks.Remove(done);
        CountTasks();
    }

    /// <summary>One specialist's end of Codale's task tools: its pipe, and the owner of the terminals it opens.</summary>
    private sealed class WorkforceTaskHost(MultiAgentViewModel team, WorkforceRole role) : IBackgroundTaskOwner, IDisposable
    {
        private Codale.Core.Tasks.TaskPipeServer? _pipe;

        public string Pipe => _pipe!.PipeName;

        public string Token => _pipe!.Token;

        public void Start(Codale.Core.Tasks.ITerminalSource terminals)
        {
            _pipe = new Codale.Core.Tasks.TaskPipeServer(new Codale.Core.Tasks.LocalTaskService(terminals));
            _pipe.Start();
        }

        public void StartBackgroundTerminal(TerminalViewModel terminal)
        {
            if (team._disposed)
            {
                terminal.Close();
                return;
            }
            team.TrackTerminal(role, terminal);
        }

        public void Dispose() => _pipe?.Dispose();
    }

    #endregion

    public Task<IReadOnlyList<WorkforceMemoryNote>> LoadAgentMemoryAsync(WorkforceRole role) => Task.Run<IReadOnlyList<WorkforceMemoryNote>>(
        () => [.. _store.List(role.MemoryId), .. _store.List(role.MemoryId, _projectPath)]);

    public async Task ClearAgentMemoryAsync(WorkforceRole role)
    {
        await Task.Run(() => { _store.Clear(role.MemoryId); _store.Clear(role.MemoryId, _projectPath); });
        WorkforceStore.NotifyChanged();
        await RefreshMemoryCountsAsync();
    }

    private async Task RefreshMemoryCountsAsync()
    {
        try
        {
            // Counted by key in both databases: the notes themselves are not read.
            var counts = await Task.Run(() => WorkforceRole.All.ToDictionary(role => role.Id,
                role => _store.Count(role.MemoryId) + _store.Count(role.MemoryId, _projectPath)));
            if (_disposed) return;
            foreach (var agent in Agents) agent.MemoryCount = counts[agent.Role.Id];
        }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException)
        {
            // The counts are a nicety; the next save tries again.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _saveTimer?.Stop();
        _restTimer?.Stop();
        _quotaTimer?.Stop();
        _disposed = true;
        WorkforceStore.Changed -= OnStoreChanged;
        _orchestrator.Event -= OnWorkforceEvent;
        await _orchestrator.DisposeAsync();
        // The team's terminals end with the tab, as a chat's do with the chat.
        StopAllBackgroundTasks();
        _taskTimer?.Stop();
        lock (_taskHosts)
        {
            foreach (var host in _taskHosts.Values) host.Dispose();
            _taskHosts.Clear();
        }
        // The last word: what was said since the last save, and the CLI conversations to continue next time.
        await SaveSessionAsync();
        foreach (var agent in Agents)
        {
            agent.EarlierSource = null;
            agent.ClearConversation();
        }
    }
}
