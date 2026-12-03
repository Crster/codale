using System.Text.Json;

using Codale.App.Services;
using Codale.Settings;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;

using Windows.Storage.Pickers;

namespace Codale.App.Controls;

public sealed partial class SettingsPanel
{
    private AgentExtensionSettings _extensions = null!;

    private void RefreshExtensions()
    {
        ExtensionServersPanel.Children.Clear();
        foreach (var server in _extensions.Servers)
        {
            AddExtensionRow(ExtensionServersPanel, server.Name, server.Url ?? server.Command, server.Enabled,
                enabled => _extensions.SetServerEnabled(server.Name, enabled),
                () => _extensions.RemoveServer(server.Name),
                () => EditMcpServerAsync(server));
        }

        ExtensionSkillsPanel.Children.Clear();
        foreach (var skill in _extensions.Skills)
        {
            AddExtensionRow(ExtensionSkillsPanel, skill.Name, skill.Path, skill.Enabled,
                enabled => _extensions.SetSkillEnabled(skill.Path, enabled),
                () => _extensions.RemoveSkill(skill.Path));
        }
    }

    private void AddExtensionRow(StackPanel panel, string name, string detail, bool enabled,
        Action<bool> setEnabled, Action remove, Func<Task>? edit = null)
    {
        panel.Children.Add(new Rectangle { Style = (Style)SettingsRootGrid.Resources["Divider"] });
        var row = new Grid { Style = (Style)SettingsRootGrid.Resources["SettingRow"] };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = name, Style = (Style)SettingsRootGrid.Resources["RowTitle"] });
        text.Children.Add(new TextBlock { Text = detail, Style = (Style)SettingsRootGrid.Resources["RowDesc"] });
        row.Children.Add(text);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 8 };
        Grid.SetColumn(actions, 1);
        var toggle = new ToggleSwitch { IsOn = enabled, MinWidth = 0 };
        AutomationProperties.SetName(toggle, $"Enable {name}");
        toggle.Toggled += async (_, _) =>
        {
            if (toggle.IsOn != enabled) await ChangeExtensionAsync(() => setEnabled(toggle.IsOn));
        };
        actions.Children.Add(toggle);
        if (edit is not null)
        {
            var button = new Button { Content = "Edit" };
            AutomationProperties.SetName(button, $"Edit {name}");
            button.Click += async (_, _) => await edit();
            actions.Children.Add(button);
        }

        var removeButton = new Button { Content = "Remove" };
        AutomationProperties.SetName(removeButton, $"Remove {name}");
        removeButton.Click += async (_, _) => await ChangeExtensionAsync(remove);
        actions.Children.Add(removeButton);
        row.Children.Add(actions);
        panel.Children.Add(row);
    }

    private async Task ChangeExtensionAsync(Action change)
    {
        try { change(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            await AppDialog.AlertAsync(XamlRoot, "Could not save the extension", ex.Message);
        }

        RefreshExtensions();
    }

    private async void OnAddSkillClick(object sender, RoutedEventArgs e)
    {
        if (_owner.WindowHandle is not { } handle) return;
        var picker = new FileOpenPicker();
        PickerOwner.Attach(picker, handle);
        picker.FileTypeFilter.Add(".md");
        if (await picker.PickSingleFileAsync() is { } file)
            await ChangeExtensionAsync(() => _extensions.AddSkill(file.Path));
    }

    private async void OnAddMcpServerClick(object sender, RoutedEventArgs e) => await EditMcpServerAsync(null);

    private async Task EditMcpServerAsync(AgentMcpServer? server)
    {
        var name = new TextBox { Header = "Name", PlaceholderText = "my-server", Text = server?.Name ?? "", MaxLength = 48 };
        var transport = new ComboBox { Header = "Transport", HorizontalAlignment = HorizontalAlignment.Stretch };
        transport.Items.Add("Local command (stdio)");
        transport.Items.Add("Streamable HTTP");
        var command = new TextBox { Header = "Command", PlaceholderText = "npx", Text = server?.Command ?? "" };
        var args = new TextBox { Header = "Arguments (JSON array)", PlaceholderText = "[\"-y\", \"server-package\"]", Text = server?.Args is { Length: > 0 } values ? JsonSerializer.Serialize(values) : "" };
        var url = new TextBox { Header = "Endpoint URL", PlaceholderText = "https://example.com/mcp", Text = server?.Url ?? "" };
        var environment = new TextBox { Header = "Environment variables (JSON object)", PlaceholderText = "{\"API_KEY\": \"value\"}", Text = FormatMap(server?.Environment), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70 };
        var headers = new TextBox { Header = "HTTP headers (JSON object)", PlaceholderText = "{\"Authorization\": \"Bearer token\"}", Text = FormatMap(server?.Headers), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70 };
        var enabled = new CheckBox { Content = "Enable for Codale sessions", IsChecked = server?.Enabled ?? false };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        transport.SelectionChanged += (_, _) =>
        {
            var remote = transport.SelectedIndex == 1;
            command.Visibility = args.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
            url.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
            environment.Visibility = remote ? Visibility.Collapsed : Visibility.Visible;
            headers.Visibility = remote ? Visibility.Visible : Visibility.Collapsed;
        };
        transport.SelectedIndex = server?.Url is null ? 0 : 1;

        var form = new StackPanel { Spacing = 12 };
        foreach (var element in new UIElement[] { name, transport, command, args, environment, url, headers, enabled, error }) form.Children.Add(element);
        var dialog = AppDialog.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = server is null ? "Add MCP server" : "Edit MCP server",
            Content = new ScrollViewer { Content = form, MaxHeight = 500, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        });
        dialog.PrimaryButtonClick += (_, click) =>
        {
            try
            {
                var remote = transport.SelectedIndex == 1;
                var arguments = remote || string.IsNullOrWhiteSpace(args.Text) ? [] : JsonSerializer.Deserialize<string[]>(args.Text);
                if (arguments is null || arguments.Any(a => a is null)) throw new JsonException();
                var variables = remote ? server?.Environment : ParseMap(environment.Text);
                var httpHeaders = remote ? ParseMap(headers.Text) : server?.Headers;
                _extensions.SaveServer(new AgentMcpServer(name.Text.Trim(), remote ? "" : command.Text.Trim(), arguments,
                    remote ? url.Text.Trim() : null, enabled.IsChecked == true)
                {
                    Environment = variables,
                    Headers = httpHeaders,
                }, server?.Name);
            }
            catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                error.Text = ex is JsonException ? "Enter arguments as a JSON array and variables and headers as JSON objects with string values." : ex.Message;
                error.Visibility = Visibility.Visible;
                click.Cancel = true;
            }
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary) RefreshExtensions();
    }

    private static string FormatMap(Dictionary<string, string>? map) => map is { Count: > 0 }
        ? JsonSerializer.Serialize(map, new JsonSerializerOptions { WriteIndented = true }) : "";

    private static Dictionary<string, string>? ParseMap(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        using var document = JsonDocument.Parse(text);
        if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String || !result.TryAdd(property.Name, property.Value.GetString()!))
                throw new JsonException();
        }
        return result;
    }
}
