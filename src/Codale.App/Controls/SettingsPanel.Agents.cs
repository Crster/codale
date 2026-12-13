using Codale.Agents.Workforce;
using Codale.App.Services;
using Codale.App.ViewModels;
using Codale.Core.Agents;
using System.Text.Json;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace Codale.App.Controls;

/// <summary>
/// Settings, Agents: the Multi Agent team's setup. One card per agent with the CLI and account it runs
/// on and its model. Effort is not a setting: the manager picks it for each task. Changes are saved at once to the application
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

    /// <summary>The saved settings shown for each role, used to detect edits from another window.</summary>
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
        AgentsPanel.Children.Clear();
        AgentsSettingsError.IsOpen = false;

        IReadOnlyList<WorkforceAgentConfig> saved;
        try { saved = _workforce.LoadOrInitializeConfig(_settings.DefaultChatCli); }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        {
            ShowAgentSettingsError("Could not load the team's saved settings. Reopen Agents to try again.");
            return;
        }

        var (choices, aliases) = _agentProfiles.BuildChoices(includeDefaultAccount: true);
        _agentConfigs = [.. saved];
        _fillingAgents = true;
        try
        {
            foreach (var role in WorkforceRole.All)
            {
                var selected = WorkforceProfile.ChoiceFor(AgentConfig(role.Id), choices, aliases);
                AgentsPanel.Children.Add(AgentCard(role, choices, selected, build));
            }
        }
        finally
        {
            _fillingAgents = false;
        }
    }

    private WorkforceAgentConfig AgentConfig(string id) => _agentConfigs.First(c => c.AgentId == id);

    private bool SaveAgent(WorkforceAgentConfig config)
    {
        var index = _agentConfigs.FindIndex(c => c.AgentId == config.AgentId);
        var previous = _agentConfigs[index];
        if (config == previous) return true;
        try { _workforce.UpdateAgentConfig(previous, config); }
        catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        {
            RefreshAgents();
            ShowAgentSettingsError("Could not save this change. Check the current selection and try again.");
            return false;
        }

        _agentConfigs[index] = config;
        AgentsSettingsError.IsOpen = false;
        return true;
    }

    private void ShowAgentSettingsError(string message)
    {
        AgentsSettingsError.Message = message;
        AgentsSettingsError.IsOpen = true;
    }

    private Border AgentCard(WorkforceRole role, IReadOnlyList<ProviderChoice> choices, ProviderChoice selected, int build)
    {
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
        var profiles = choices.Where(choice => !choice.RequiresSignIn || choice == selected).ToList();
        if (!profiles.Contains(selected)) profiles.Add(selected);
        var profileBox = new ComboBox { Width = 280, ItemsSource = profiles, DisplayMemberPath = nameof(ProviderChoice.Label) };
        profileBox.SelectedItem = selected;
        var modelBox = new ComboBox { Width = 280, DisplayMemberPath = nameof(AgentOption.Name), PlaceholderText = "Loading models…" };
        var modelLoad = 0;

        void FillModels(IReadOnlyList<AgentModelInfo> models)
        {
            var current = AgentConfig(role.Id);
            var options = new List<AgentOption> { CliDefault };
            options.AddRange(models.Select(info => new AgentOption(info.Id, info.Id)));
            // A saved model the account no longer lists is kept as chosen.
            if (current.Model is { } model && options.All(option => option.Id != model)) options.Add(new(model, model));
            var filling = _fillingAgents;
            _fillingAgents = true;
            try
            {
                modelBox.ItemsSource = options;
                modelBox.SelectedItem = options.First(option => option.Id == current.Model);
            }
            finally { _fillingAgents = filling; }
        }

        async Task LoadModelsAsync()
        {
            var load = ++modelLoad;
            var current = AgentConfig(role.Id);
            IReadOnlyList<AgentModelInfo> models = [];
            try
            {
                var provider = _settings.FindByok(current.Profile);
                if (!WorkforceProfile.CanUse(current, provider)) return;
                models = provider is { IsAccount: false }
                    // A custom endpoint: every model it lists, the configured flash and pro first.
                    ? await _agentEndpoints!.AllModelsAsync(current.Profile)
                    : ChatViewModel.KnownCatalogue(current.CliId, provider?.AccountId)
                        ?? await ChatViewModel.FetchCatalogueAsync(_agentSessions, current.CliId, provider?.AccountId);
            }
            catch (Exception)
            {
                // A CLI that would not start or an account that is signed out: only the default is offered.
            }

            if (build != _agentsBuild || load != modelLoad) return;
            FillModels(models);
        }

        FillModels([]);
        _ = LoadModelsAsync();

        profileBox.SelectionChanged += (_, _) =>
        {
            if (_fillingAgents || build != _agentsBuild || profileBox.SelectedItem is not ProviderChoice choice) return;
            var current = AgentConfig(role.Id);
            if (current.CliId == choice.CliId && string.Equals(current.Profile, choice.Name, StringComparison.OrdinalIgnoreCase)) return;
            if (!SaveAgent(current with { CliId = choice.CliId, Profile = choice.Name })) return;
            FillModels([]);
            _ = LoadModelsAsync();
        };
        modelBox.SelectionChanged += (_, _) =>
        {
            if (_fillingAgents || build != _agentsBuild || modelBox.SelectedItem is not AgentOption option) return;
            SaveAgent(AgentConfig(role.Id) with { Model = option.Id });
        };

        rows.Children.Add(new Rectangle { Style = AgentStyle("Divider") });
        rows.Children.Add(AgentRow("CLI and account", "Which CLI runs this agent, and on which account or endpoint.", profileBox));
        rows.Children.Add(new Rectangle { Style = AgentStyle("Divider") });
        rows.Children.Add(AgentRow("Model", role.IsManager
            ? "The manager plans and checks the work: a stronger model helps here."
            : "The model this agent thinks with.", modelBox));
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

}
