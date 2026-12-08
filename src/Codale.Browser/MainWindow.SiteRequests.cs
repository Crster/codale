using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace Codale.Browser;

public sealed partial class MainWindow
{
    private void OnNewWindow(BrowserTab opener, CoreWebView2NewWindowRequestedEventArgs request)
    {
        request.Handled = true;
        if (opener.IsClosed || !request.IsUserInitiated ||
            (OriginOf(request.Uri) is null && request.Uri is not ("about:blank" or ""))) return;

        var deferral = request.GetDeferral();
        if (!DispatcherQueue.TryEnqueue(() => RunSafe(async () =>
        {
            var attached = false;
            try
            {
                if (opener.IsClosed) return;

                // WebView2 supplies the navigation and the opener relationship, including for an initially blank popup.
                await CreateTabAsync(opener.Project, null, null, activate: true, privateProfileName: opener.PrivateProfileName,
                    attachPopup: core =>
                    {
                        if (opener.IsClosed) throw new OperationCanceledException("The opener was closed.");
                        request.NewWindow = core;
                        attached = true;
                        deferral.Complete();
                    });
            }
            finally
            {
                if (!attached) deferral.Complete();
            }
        }))) deferral.Complete();
    }

    private void OnPermissionRequested(BrowserTab tab, CoreWebView2PermissionRequestedEventArgs request)
    {
        var permission = request.PermissionKind switch
        {
            CoreWebView2PermissionKind.Camera => "use your camera",
            CoreWebView2PermissionKind.Microphone => "use your microphone",
            CoreWebView2PermissionKind.Geolocation => "access your location",
            CoreWebView2PermissionKind.Notifications => "show notifications",
            CoreWebView2PermissionKind.ClipboardRead => "read your clipboard",
            CoreWebView2PermissionKind.OtherSensors => "access your device sensors",
            CoreWebView2PermissionKind.MultipleAutomaticDownloads => "download multiple files automatically",
            CoreWebView2PermissionKind.FileReadWrite => "read and write the files or folders you selected",
            CoreWebView2PermissionKind.LocalFonts => "access your installed fonts",
            _ => null,
        };
        if (permission is null) return;

        request.SavesInProfile = false;
        request.State = CoreWebView2PermissionState.Deny;
        if (tab.IsClosed || OriginOf(request.Uri) is not { } origin) return;

        var navigation = tab.NavigationVersion;
        bool IsCurrent() => !tab.IsClosed && tab.NavigationVersion == navigation;

        var deferral = request.GetDeferral();
        if (!DispatcherQueue.TryEnqueue(() => RunSafe(async () =>
        {
            try
            {
                if (Root.XamlRoot is not { } root || !IsCurrent()) return;

                var dialog = new ContentDialog
                {
                    Title = "Website permission",
                    Content = new TextBlock { Text = $"{origin} wants to {permission}.", TextWrapping = TextWrapping.Wrap },
                    PrimaryButtonText = "Allow",
                    CloseButtonText = "Block",
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await Prompts.ShowAsync(dialog, root, IsCurrent) == ContentDialogResult.Primary && IsCurrent())
                    request.State = CoreWebView2PermissionState.Allow;
            }
            finally
            {
                deferral.Complete();
            }
        }))) deferral.Complete();
    }
}
