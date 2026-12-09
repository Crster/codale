using Codale.Agents.Workforce;
using Codale.App.Services;
using Codale.App.ViewModels;
using Codale.Core.Agents;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Codale.App.Controls;

/// <summary>
/// Settings, Agents: the Multi Agent team's setup. One card per agent with the CLI and account it runs
/// on, its model and effort, and the memory it has built up. Changes are saved at once to the application
/// database (the team is global, not per project) and open Multi Agent tabs follow them.
/// </summary>
public sealed partial class SettingsPanel
{
    /// <summary>One row of a picker; a null <paramref name="Id"/> is the CLI's own default.</summary>
    private sealed record AgentOption(string? Id, string Name);

    private static readonly AgentOption CliDefault = new(null, "CLI default");

    private WorkforceStore _workforce = null!;
    private CliEndpointViewModel? _agentProfiles;
    private CliEndpointSettings? _agentEndpoints;

    /// <summary>Every agent's setup as shown, the manager first. Saved whole on each change.</summary>
    private List<WorkforceAgentConfig> _agentConfigs = [];

    /// <summary>Set while the pickers are filled, so setting their selection is not taken for a choice.</summary>
    private bool _fillingAgents;

    /// <summary>Counts rebuilds, so a model list that arrives for an older build of the page is dropped.</summary>
    private int _agentsBuild;

    private Style AgentStyle(string key) => (Style)SettingsRootGrid.Resources[key];

    private void RefreshAgents()
    {
        _agentProfiles ??= new CliEndpointViewModel(_settings);
        _agentEndpoints ??= new CliEndpointSettings(_settings);
        var build = ++_agentsBuild;

        IReadOnlyList<WorkforceAgentConfig> saved;
        try { saved = _workforce.LoadConfig(); }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException) { saved = []; }

        var (choices, aliases) = _agentProfiles.BuildChoices();
        _agentConfigs = [];
        AgentsPanel.Children.Clear();
        _fillingAgents = true;
        try
        {
            foreach (var role in WorkforceRole.All)
            {
                var config = WorkforceResolvedConfig.For(role, saved, _settings.DefaultChatCli, choices, aliases);
                _agentConfigs.Add(new(role.Id, config.CliId, config.Profile, config.Model, config.Effort));
                AgentsPanel.Children.Add(AgentCard(role, choices, build));
            }
        }
        finally
        {
            _fillingAgents = false;
        }
    }

    private WorkforceAgentConfig AgentConfig(string id) => _agentConfigs.First(c => c.AgentId == id);

    private void SaveAgent(WorkforceAgentConfig config)
    {
        _agentConfigs[_agentConfigs.FindIndex(c => c.AgentId == config.AgentId)] = config;
        try { _workforce.SaveConfig(_agentConfigs); }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException) { }
    }

    private Border AgentCard(WorkforceRole role, IReadOnlyList<ProviderChoice> choices, int build)
    {
        var config = AgentConfig(role.Id);
        var rows = new StackPanel();

        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        title.Children.Add(new TextBlock { Text = $"{role.Name} · {role.Title}", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        title.Children.Add(new TextBlock { Text = role.Summary, Style = AgentStyle("RowDesc") });
        var header = new Grid { Style = AgentStyle("SettingRow"), ColumnSpacing = 14 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.Children.Add(new FontIcon { Glyph = role.Glyph, FontSize = 18, VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });
        Grid.SetColumn(title, 1);
        header.Children.Add(title);
        rows.Children.Add(header);

        // Accounts that still need a sign-in cannot run an agent, so they are not offered (the one in use stays listed).
        var profiles = choices.Where(choice => !choice.RequiresSignIn ||
            choice.CliId == config.CliId && string.Equals(choice.Name, config.Profile, StringComparison.OrdinalIgnoreCase)).ToList();
        var profileBox = new ComboBox { Width = 280, ItemsSource = profiles, DisplayMemberPath = nameof(ProviderChoice.Label) };
        profileBox.SelectedItem = profiles.FirstOrDefault(choice => choice.CliId == config.CliId && string.Equals(choice.Name, config.Profile, StringComparison.OrdinalIgnoreCase));
        var modelBox = new ComboBox { Width = 280, DisplayMemberPath = nameof(AgentOption.Name), PlaceholderText = "Loading models…" };
        var effortBox = new ComboBox { Width = 160, DisplayMemberPath = nameof(AgentOption.Name) };

        void FillEfforts()
        {
            var current = AgentConfig(role.Id);
            var efforts = new List<AgentOption> { CliDefault };
            efforts.AddRange(WorkforceResolvedConfig.Efforts(current.CliId).Select(level => new AgentOption(level, char.ToUpperInvariant(level[0]) + level[1..])));
            effortBox.ItemsSource = efforts;
            effortBox.SelectedItem = efforts.FirstOrDefault(option => option.Id == current.Effort) ?? CliDefault;
        }

        void FillModels(IReadOnlyList<AgentModelInfo> models)
        {
            var current = AgentConfig(role.Id);
            var options = new List<AgentOption> { CliDefault };
            options.AddRange(models.Select(info => new AgentOption(info.Id, info.DisplayName is { Length: > 0 } name ? name : info.Id)));
            // A saved model the account no longer lists is kept as chosen.
            if (current.Model is { } model && options.All(option => option.Id != model)) options.Add(new(model, model));
            var filling = _fillingAgents;
            _fillingAgents = true;
            modelBox.ItemsSource = options;
            modelBox.SelectedItem = options.First(option => option.Id == current.Model);
            _fillingAgents = filling;
        }

        async Task LoadModelsAsync()
        {
            var current = AgentConfig(role.Id);
            IReadOnlyList<AgentModelInfo> models = [];
            try
            {
                var provider = _settings.FindByok(current.Profile);
                models = provider is { IsAccount: false }
                    ? _agentEndpoints!.Models(current.Profile)
                    : ChatViewModel.KnownCatalogue(current.CliId, provider?.AccountId)
                        ?? await ChatViewModel.FetchCatalogueAsync(_agentSessions, current.CliId, provider?.AccountId);
            }
            catch (Exception)
            {
                // A CLI that would not start or an account that is signed out: only the default is offered.
            }

            // The page was rebuilt, or the agent moved to another account, while the list loaded.
            if (build != _agentsBuild || AgentConfig(role.Id) is var now && (now.CliId != current.CliId || now.Profile != current.Profile)) return;
            FillModels(models);
        }

        FillEfforts();
        FillModels([]);
        _ = LoadModelsAsync();

        profileBox.SelectionChanged += (_, _) =>
        {
            if (_fillingAgents || profileBox.SelectedItem is not ProviderChoice choice) return;
            var current = AgentConfig(role.Id);
            if (current.CliId == choice.CliId && string.Equals(current.Profile, choice.Name, StringComparison.OrdinalIgnoreCase)) return;
            // Another CLI or account has its own models and efforts.
            var effort = current.Effort is { } level && WorkforceResolvedConfig.Efforts(choice.CliId).Contains(level) ? level : null;
            SaveAgent(new(role.Id, choice.CliId, choice.Name, null, effort));
            _fillingAgents = true;
            FillEfforts();
            _fillingAgents = false;
            FillModels([]);
            _ = LoadModelsAsync();
        };
        modelBox.SelectionChanged += (_, _) =>
        {
            if (_fillingAgents || modelBox.SelectedItem is not AgentOption option) return;
            SaveAgent(AgentConfig(role.Id) with { Model = option.Id });
        };
        effortBox.SelectionChanged += (_, _) =>
        {
            if (_fillingAgents || effortBox.SelectedItem is not AgentOption option) return;
            SaveAgent(AgentConfig(role.Id) with { Effort = option.Id });
        };

        rows.Children.Add(new Rectangle { Style = AgentStyle("Divider") });
        rows.Children.Add(AgentRow("CLI and account", "Which CLI runs this agent, and on which account or endpoint.", profileBox));
        rows.Children.Add(new Rectangle { Style = AgentStyle("Divider") });
        rows.Children.Add(AgentRow("Model", role.IsManager
            ? "The manager plans and checks the work: a stronger model helps here."
            : "The model this agent thinks with.", modelBox));
        rows.Children.Add(new Rectangle { Style = AgentStyle("Divider") });
        rows.Children.Add(AgentRow("Effort", "How long the model reasons before it acts.", effortBox));
        rows.Children.Add(new Rectangle { Style = AgentStyle("Divider") });

        var memoryText = new TextBlock { Style = AgentStyle("RowDesc"), Text = "Global lessons the agent saved while working; it recalls them on later jobs in any project. What it learns about one project is kept in that workspace." };
        var view = new Button { Content = "View" };
        var clear = new Button { Content = "Clear" };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(view);
        buttons.Children.Add(clear);
        var memoryTitle = new TextBlock { Style = AgentStyle("RowTitle"), Text = "Memory" };
        rows.Children.Add(AgentRow(memoryTitle, memoryText, buttons));

        async Task CountAsync()
        {
            var count = 0;
            try { count = await Task.Run(() => _workforce.Count(role.Id)); }
            catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException) { }
            memoryTitle.Text = count == 0 ? "Memory" : $"Memory · {count} {(count == 1 ? "lesson" : "lessons")}";
            view.IsEnabled = clear.IsEnabled = count > 0;
        }

        view.Click += async (_, _) => await ShowAgentMemoryAsync(role);
        clear.Click += async (_, _) =>
        {
            var dialog = AppDialog.Apply(new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = $"Clear the {role.Name}'s memory?",
                Content = "This agent's global lessons are deleted. What it knows about each project stays with that project. This cannot be undone.",
                PrimaryButtonText = "Clear",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            }, DialogTone.Danger, AppDialog.Glyphs.Clear);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            try { await Task.Run(() => _workforce.Clear(role.Id)); }
            catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException) { }
            WorkforceStore.NotifyChanged();
            await CountAsync();
        };
        _ = CountAsync();

        return new Border { Style = AgentStyle("Card"), Child = rows };
    }

    private Grid AgentRow(string title, string description, FrameworkElement control) =>
        AgentRow(new TextBlock { Style = AgentStyle("RowTitle"), Text = title }, new TextBlock { Style = AgentStyle("RowDesc"), Text = description }, control);

    private Grid AgentRow(TextBlock title, TextBlock description, FrameworkElement control)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
        text.Children.Add(title);
        text.Children.Add(description);
        var row = new Grid { Style = AgentStyle("SettingRow") };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(text);
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        return row;
    }

    private async Task ShowAgentMemoryAsync(WorkforceRole role)
    {
        IReadOnlyList<WorkforceMemoryNote> notes = [];
        try { notes = await Task.Run(() => _workforce.List(role.Id)); }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException) { }

        var secondary = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        var list = new StackPanel { Spacing = 14 };
        foreach (var note in notes)
        {
            var entry = new StackPanel { Spacing = 2 };
            entry.Children.Add(new TextBlock { Text = note.Title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            entry.Children.Add(new TextBlock { Text = note.Text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
            entry.Children.Add(new TextBlock { Text = $"{note.Project} · {note.SavedAt.LocalDateTime:d}", FontSize = 11.5, Foreground = secondary });
            list.Children.Add(entry);
        }

        await new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"What the {role.Name} has learned",
            Content = new ScrollViewer { Content = list, MaxHeight = 460, Width = 480, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = "Close",
        }.ShowAsync();
    }
}
