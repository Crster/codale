using System.Text.Json;
using System.Text.RegularExpressions;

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
            var detail = server.OAuthConnection is null ? server.Url ?? server.Command : $"{server.Url} · Browser sign-in";
            AddExtensionRow(ExtensionServersPanel, server.Name, detail, server.Enabled,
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
        var name = new TextBox { Header = "Name", PlaceholderText = "Optional for remote servers", Text = server?.Name ?? "", MaxLength = 48 };
        var method = new ComboBox { Header = "Connection type", HorizontalAlignment = HorizontalAlignment.Stretch };
        method.Items.Add("Browser sign-in (OAuth)");
        method.Items.Add("HTTP with optional headers");
        method.Items.Add("Local command (stdio)");
        var command = new TextBox { Header = "Command", PlaceholderText = "npx", Text = server?.Command ?? "" };
        var args = new TextBox { Header = "Arguments (JSON array)", PlaceholderText = "[\"-y\", \"server-package\"]", Text = server?.Args is { Length: > 0 } values ? JsonSerializer.Serialize(values) : "" };
        var url = new TextBox { Header = "Endpoint URL", PlaceholderText = "https://example.com/mcp", Text = server?.Url ?? "" };
        var environment = new TextBox { Header = "Environment variables (JSON object)", PlaceholderText = "{\"API_KEY\": \"value\"}", Text = FormatMap(server?.Environment), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70 };
        var headers = new TextBox { Header = "HTTP headers (JSON object)", PlaceholderText = "{\"Authorization\": \"Bearer token\"}", Text = FormatMap(server?.Headers), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 70 };
        var enabled = new CheckBox { Content = "Enable for Codale sessions", IsChecked = server?.Enabled ?? true };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        AutomationProperties.SetLiveSetting(status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var options = new StackPanel { Spacing = 12 };
        foreach (var element in new UIElement[] { name, method, command, args, environment, headers, enabled }) options.Children.Add(element);
        var advanced = new Expander
        {
            Header = "Advanced options",
            Content = options,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = server is not null && server.OAuthConnection is null,
        };
        var form = new StackPanel { Spacing = 12, Children = { url, advanced } };
        var content = new StackPanel { Spacing = 12, Children = { form, status } };
        var dialog = AppDialog.Apply(new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = server is null ? "Add MCP server" : "Edit MCP server",
            Content = new ScrollViewer { Content = content, MaxHeight = 500, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        });
        void UpdateMethod()
        {
            var local = method.SelectedIndex == 2;
            command.Visibility = args.Visibility = environment.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
            url.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
            headers.Visibility = method.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            dialog.PrimaryButtonText = method.SelectedIndex == 0
                ? server?.OAuthConnection is null ? "Connect" : "Reconnect"
                : "Save";
        }

        method.SelectionChanged += (_, _) => UpdateMethod();
        method.SelectedIndex = server is null || server.OAuthConnection is not null ? 0 : server.Url is not null ? 1 : 2;
        dialog.Opened += (_, _) => (method.SelectedIndex == 2 ? name : url).Focus(FocusState.Programmatic);
        CancellationTokenSource? signIn = null;
        var saved = false;
        dialog.Closing += (_, closing) =>
        {
            if (signIn is null) return;
            closing.Cancel = true;
            signIn.Cancel();
        };
        dialog.PrimaryButtonClick += async (_, click) =>
        {
            Guid? newLogin = null;
            try
            {
                var oauth = method.SelectedIndex == 0;
                var remote = method.SelectedIndex != 2;
                var endpoint = remote ? url.Text.Trim() : null;
                if (remote && (!Uri.TryCreate(endpoint, UriKind.Absolute, out var remoteUri) ||
                    remoteUri.Scheme is not ("http" or "https") || remoteUri.UserInfo.Length > 0))
                    throw new InvalidDataException("Enter an HTTP or HTTPS MCP endpoint URL.");
                var serverName = name.Text.Trim().ToLowerInvariant();
                if (serverName.Length == 0 && Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
                {
                    var labels = uri.IdnHost.Split('.');
                    var host = labels.Length > 2 && labels[0] is "mcp" or "www" ? labels[1] : labels[0];
                    var suggestion = Regex.Replace(host.ToLowerInvariant(), "[^a-z0-9_-]", "-").Trim('-');
                    serverName = suggestion.Length == 0 ? "remote-server" : suggestion[..Math.Min(44, suggestion.Length)];
                    var names = _extensions.Servers.Where(s => s.Name != server?.Name).Select(s => s.Name).ToHashSet();
                    var baseName = serverName;
                    for (var suffix = 2; names.Contains(serverName); suffix++) serverName = $"{baseName}-{suffix}";
                }

                var arguments = remote || string.IsNullOrWhiteSpace(args.Text) ? [] : JsonSerializer.Deserialize<string[]>(args.Text);
                if (arguments is null || arguments.Any(a => a is null)) throw new JsonException();
                var candidate = new AgentMcpServer(serverName, remote ? "" : command.Text.Trim(), arguments, endpoint, enabled.IsChecked == true)
                {
                    Environment = remote ? null : ParseMap(environment.Text),
                    Headers = method.SelectedIndex == 1 ? ParseMap(headers.Text) : null,
                    OAuthConnection = oauth ? Guid.NewGuid() : null,
                };
                _extensions.ValidateServer(candidate, server?.Name);
                if (oauth)
                {
                    // Keep the dialog open and its Cancel button available during browser sign-in.
                    click.Cancel = true;
                    newLogin = candidate.OAuthConnection;
                    signIn = new CancellationTokenSource();
                    dialog.IsPrimaryButtonEnabled = url.IsEnabled = advanced.IsEnabled = false;
                    dialog.CloseButtonText = "Cancel sign-in";
                    status.Text = "Connecting. Complete sign-in in your browser when prompted.";
                    status.Visibility = Visibility.Visible;
                    await _extensions.ConnectServerAsync(candidate, signIn.Token);
                    signIn.Token.ThrowIfCancellationRequested();
                }

                _extensions.SaveServer(candidate, server?.Name);
                saved = true;
            }
            catch (Exception ex)
            {
                click.Cancel = true;
                status.Text = ex switch
                {
                    OperationCanceledException when signIn?.IsCancellationRequested == true => "Sign-in canceled.",
                    OperationCanceledException => "Sign-in timed out. Try connecting again.",
                    _ when signIn is not null => "Could not connect. Check the endpoint URL and approve access in your browser, then try again.",
                    JsonException => "Enter arguments as a JSON array and variables and headers as JSON objects with string values.",
                    _ => ex.Message,
                };
                status.Visibility = Visibility.Visible;
            }
            finally
            {
                signIn?.Dispose();
                signIn = null;
                dialog.IsPrimaryButtonEnabled = url.IsEnabled = advanced.IsEnabled = true;
                dialog.CloseButtonText = "Cancel";
                if (!saved) _extensions.ClearMcpLogin(newLogin);
            }

            if (saved && newLogin is not null) dialog.Hide();
        };

        await dialog.ShowAsync();
        if (saved) RefreshExtensions();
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
