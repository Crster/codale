using System.ComponentModel;

using Codale.Agents;

using CommunityToolkit.Mvvm.ComponentModel;

namespace Codale.App.ViewModels;

/// <summary>One account or compatible endpoint in the combined agent profile picker.</summary>
public sealed record ProviderChoice(string Name, string Label, string Detail, string CliId = "claude", string? AccountId = null)
{
    public bool IsAccount => AccountId is not null;
    public bool HasDetail => Detail.Length > 0;
    public string SignInLabel => $"Sign in to {Label}";
    public bool RequiresSignIn { get; init; }
}

/// <summary>
/// Chooses the CLI and its account or endpoint for the active chat. Profiles are
/// configured per CLI in Settings; the most recent choice is also the new-chat default.
/// </summary>
public sealed partial class CliEndpointViewModel : ObservableObject, IDisposable
{
    /// <summary>Set while the list rebuilds, so re-selecting the current row is not a write.</summary>
    private bool _loading;
    private readonly AppSettingsStore _settings;
    private HashSet<(string Cli, string Account)> _signedOut = [];
    private int _accountCheck;

    public CliEndpointViewModel(AppSettingsStore settings)
    {
        _settings = settings;
        Reload();
        _settings.Changed += OnSettingsChanged;
    }

    public RangeObservableCollection<ProviderChoice> Choices { get; } = [];

    public async Task RefreshSignInStatusAsync()
    {
        var check = ++_accountCheck;
        _signedOut.Clear();
        Reload();

        var accounts = Choices.Where(choice => choice.AccountId is not null)
            .Select(choice => (Cli: choice.CliId, Account: choice.AccountId!)).Distinct().ToArray();
        var results = await Task.WhenAll(accounts.Select(async account =>
        {
            try
            {
                return !await CodaleAccountCli.IsSignedInAsync(account.Cli, accountId: account.Account);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }));

        if (check != _accountCheck) return;
        _signedOut = accounts.Where((_, index) => results[index]).ToHashSet();
        Reload();
    }

    private bool RequiresSignIn(string cli, string account) =>
        _signedOut.Contains((cli, account)) || ChatViewModel.IsAccountRejected(cli, account);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AvatarInitials))]
    [NotifyPropertyChangedFor(nameof(AccountStatusBrush))]
    public partial ProviderChoice? Selected { get; set; }

    /// <summary>The chat in front, whose provider the picker shows and changes; null before one is attached.</summary>
    private ChatViewModel? _chat;

    /// <summary>Follows the chat in front: the picker shows its provider and switches only that chat.</summary>
    public void Attach(ChatViewModel chat)
    {
        if (ReferenceEquals(_chat, chat))
        {
            return;
        }

        _chat?.PropertyChanged -= OnChatPropertyChanged;

        _chat = chat;
        chat.PropertyChanged += OnChatPropertyChanged;
        Reload();
        OnPropertyChanged(nameof(CanSwitch));
    }

    private void OnChatPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ChatViewModel.IsBusy) or nameof(ChatViewModel.IsConnecting) or nameof(ChatViewModel.IsSwitchingProfile))
        {
            OnPropertyChanged(nameof(CanSwitch));
            OnPropertyChanged(nameof(RouteText));
        }
        else if (e.PropertyName is nameof(ChatViewModel.EndpointName) or nameof(ChatViewModel.CliId) && !_loading)
        {
            Reload();
        }
    }

    private ByokProvider? ActiveProvider => _settings.FindByok(_chat?.EndpointName);

    /// <summary>False while the chat in front runs a turn (a switch restarts its CLI and would cut the turn off), and for a terminal CLI's session, which has no provider of its own to switch.</summary>
    public bool CanSwitch { get => !field && _chat is not { IsBusy: true } and not { IsTerminalSession: true } and not { IsConnecting: true } and not { IsSwitchingProfile: true }; private set; }

    /// <summary>True when a BYOK provider (not Default) is in use.</summary>
    public bool IsActive => ActiveProvider is { IsAccount: false };

    /// <summary>The chat's provider name, or "" for Default.</summary>
    public string ActiveName => Selected?.Label ?? "Choose profile";

    /// <summary>The account name or email initials; CLI profiles do not expose a profile photo.</summary>
    public Microsoft.UI.Xaml.Media.Brush AccountStatusBrush =>
        ProfileBrush(Selected?.CliId ?? _chat?.CliId, IsActive);

    internal static Microsoft.UI.Xaml.Media.Brush ProfileBrush(string? cliId, bool isByok) =>
        new Microsoft.UI.Xaml.Media.SolidColorBrush(isByok
            ? Windows.UI.Color.FromArgb(255, 34, 197, 139)
            : cliId == "codex"
                ? Windows.UI.Color.FromArgb(255, 59, 130, 246)
                : Windows.UI.Color.FromArgb(255, 217, 119, 87));

    public string AvatarInitials
    {
        get
        {
            var label = Selected?.Label ?? "";
            var separator = label.IndexOf(':');
            var identity = (separator >= 0 ? label[(separator + 1)..] : label).Trim();
            if (identity.Length == 0 || identity == "Default account")
                identity = Selected?.CliId ?? "Agent";
            var at = identity.IndexOf('@');
            if (at >= 0) identity = identity[..at];
            var words = identity.Split([' ', '.', '_', '-', '+'], StringSplitOptions.RemoveEmptyEntries)
                .Select(word => new string([.. word.Where(char.IsLetterOrDigit)]))
                .Where(word => word.Length > 0).ToArray();
            return words.Length == 0
                ? "A"
                : (words.Length > 1 ? $"{words[0][0]}{words[^1][0]}" : words[0][..Math.Min(2, words[0].Length)])
                .ToUpperInvariant();
        }
    }

    /// <summary>Where Claude goes with the current choice, in words.</summary>
    public string RouteText => !CanSwitch
        ? "A turn is running. Switch the provider when it finishes."
        : ActiveProvider is not { IsAccount: false } provider
            ? $"This chat uses Codale's {_chat?.ProviderName} account."
            : provider.FlashModel.Length == 0 && provider.ProModel.Length == 0
                ? $"This chat uses {provider.Name.Trim()}. Choose a model for it in Settings."
                : $"This chat uses {provider.Name.Trim()}.";

    /// <summary>The agent profile rows shown in the chat's dropdown, plus aliases from folded profile names to their row.</summary>
    public (List<ProviderChoice> Rows, Dictionary<(string Cli, string Name), ProviderChoice> Aliases) BuildChoices(bool keepDefaultForMultipleAccounts = false)
    {
        var wanted = new List<ProviderChoice>();
        var aliases = new Dictionary<(string Cli, string Name), ProviderChoice>();
        foreach (var cli in new[] { "claude", "codex" })
        {
            var label = cli == "codex" ? "Codex" : "Claude";
            var profiles = _settings.ByokProviders.Where(p => p.Supports(cli)).ToList();
            var accounts = profiles.Where(p => p.IsAccount).ToList();
            var defaultAccount = accounts.FirstOrDefault(p => p.AccountId.Length == 0);
            var defaultEmail = _settings.AccountLabel(cli) is { } saved && saved != "Sign-in account"
                ? saved
                : defaultAccount?.Email;

            ProviderChoice? defaultRow = null;
            if (defaultEmail is not null || defaultAccount is not null || accounts.Count == 0
                || (keepDefaultForMultipleAccounts && accounts.Count > 1))
            {
                defaultRow = new("", label + ": " + (defaultEmail ?? "Default account"), "", cli, "")
                {
                    RequiresSignIn = RequiresSignIn(cli, ""),
                };
                wanted.Add(defaultRow);
            }

            foreach (var provider in profiles)
            {
                var name = provider.Name.Trim();
                if (provider.IsAccount && defaultRow is { Name: "" } && provider.AccountId.Length == 0)
                {
                    aliases[(cli, provider.Key.ToLowerInvariant())] = defaultRow;
                    continue;
                }

                var detail = provider.IsAccount ? "" : cli == "codex" ? provider.BaseUrl : provider.AnthropicBaseUrl;
                var row = new ProviderChoice(provider.Key, label + ": " + (provider.IsAccount ? provider.Email ?? name : name),
                    detail, cli, provider.IsAccount ? provider.AccountId : null)
                {
                    RequiresSignIn = provider.IsAccount && RequiresSignIn(cli, provider.AccountId),
                };
                wanted.Add(row);
                if (provider.IsAccount && defaultRow is null)
                {
                    // With no separate default login row, the blank selection shows as the first account.
                    defaultRow = row;
                    aliases[(cli, "")] = row;
                }
            }
        }
        return (wanted, aliases);
    }

    /// <summary>Re-reads the provider list and the current choice; the flyout calls this when it opens.</summary>
    public void Reload()
    {
        _loading = true;

        // Rebuild the rows only when the providers changed: replacing them under the open
        // flyout's ListView drops its selection and focus (typing in Settings fires this per keystroke).
        // One row per real login: the CLI's default login ("") and an account profile for that same
        // CLI home (AccountId "") share a row; the aliases
        // map the folded profile names back to it for the selection.
        var (wanted, aliases) = BuildChoices();

        if (!wanted.SequenceEqual(Choices))
        {
            Choices.ReplaceAll(wanted);
        }

        var chatCli = _chat?.CliId ?? "claude";
        var chatName = _chat?.EndpointName ?? "";
        var match = Choices.FirstOrDefault(c => c.CliId == chatCli && string.Equals(c.Name, chatName, StringComparison.OrdinalIgnoreCase));
        if (match is null && aliases.TryGetValue((chatCli, chatName.ToLowerInvariant()), out var alias))
        {
            match = Choices.FirstOrDefault(c => c == alias);
        }

        Selected = match ?? Choices.FirstOrDefault(c => c.CliId == chatCli) ?? Choices[0];
        _loading = false;

        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(ActiveName));
        OnPropertyChanged(nameof(RouteText));
    }

    partial void OnSelectedChanged(ProviderChoice? value)
    {
        if (_loading || value is null)
        {
            return;
        }

        if (!CanSwitch)
        {
            Reload();
            return;
        }

        // Our own write raises Changed; rebuilding the list from inside the ListView's selection change is what to avoid.
        // Switch only this chat; other open conversations retain their profiles.
        _loading = true;
        try
        {
            if (_chat is { } chat)
            {
                _ = SwitchAsync(chat, value);
            }
        }
        finally
        {
            _loading = false;
        }

        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(ActiveName));
        OnPropertyChanged(nameof(RouteText));
    }

    private async Task SwitchAsync(ChatViewModel chat, ProviderChoice choice)
    {
        CanSwitch = true;
        OnPropertyChanged(nameof(CanSwitch));
        try
        {
            await chat.SetProfileAsync(choice.CliId, choice.Name);
            if (chat.CliId == choice.CliId && chat.EndpointName == choice.Name)
                _settings.RememberProfile(choice.CliId, choice.Name);
        }
        finally
        {
            CanSwitch = false;
            Reload();
            OnPropertyChanged(nameof(CanSwitch));
        }
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (!_loading)
        {
            Reload();
        }
    }

    public void Dispose()
    {
        _accountCheck++;
        _settings.Changed -= OnSettingsChanged;
        _chat?.PropertyChanged -= OnChatPropertyChanged;
    }
}
