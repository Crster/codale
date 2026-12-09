using Codale.Core.Projects;

using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;

namespace Codale.App.Services;

/// <summary>
/// What a composer needs to turn a paste into attachments: a temp folder for pasted text and images,
/// and a clipboard bitmap saved as a real PNG. Shared by the chat's composer and the Multi Agent one.
/// </summary>
internal static class ClipboardAttachments
{
    /// <summary>Longest clipboard text, in characters, that goes straight into a composer; longer text is attached as a file.</summary>
    public const int MaxInlinePasteChars = 255;

    /// <summary>Where pasted text and images are written, created on demand.</summary>
    public static string PasteDirectory() =>
        Directory.CreateDirectory(Path.Combine(CodalePaths.TempDirectory, "paste")).FullName;

    /// <summary>Saves long pasted text to a temp .txt file and returns its path.</summary>
    public static async Task<string> SaveTextAsync(string text)
    {
        var path = Path.Combine(PasteDirectory(), $"pasted-{Guid.NewGuid().ToString("N")[..6]}.txt");
        await File.WriteAllTextAsync(path, text);
        return path;
    }

    /// <summary>
    /// Writes the clipboard bitmap to a temp PNG. Re-encodes through a decoder
    /// rather than copying the raw stream, because whatever the source application
    /// wrote - PNG, BMP, a bare DIB - has to come out a real PNG: the attachment
    /// pipeline reads the media type from the extension. Null when it could not be read.
    /// </summary>
    public static async Task<string?> SaveImageAsync(DataPackageView content)
    {
        try
        {
            // The clipboard is often still locked by the app that just wrote it (a
            // screenshot tool, a browser), so a first read can fail; retry briefly.
            Windows.Storage.Streams.IRandomAccessStreamWithContentType? clipboard = null;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var reference = await content.GetBitmapAsync();
                    clipboard = await reference.OpenReadAsync();
                    break;
                }
                catch (Exception ex) when (attempt < 5 && ex is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException or IOException)
                {
                    await Task.Delay(150 * (attempt + 1));
                }
            }

            using var _ = clipboard;

            var name = $"{Guid.NewGuid().ToString("N")[..6]}.png";
            var tempFolder = await Windows.Storage.StorageFolder.GetFolderFromPathAsync(PasteDirectory());
            var file = await tempFolder.CreateFileAsync(
                name, Windows.Storage.CreationCollisionOption.ReplaceExisting);
            using var target = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);

            var decoder = await BitmapDecoder.CreateAsync(clipboard);
            var pixels = (await decoder.GetPixelDataAsync()).DetachPixelData();

            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, target);
            encoder.SetPixelData(
                decoder.BitmapPixelFormat,
                BitmapAlphaMode.Premultiplied,
                decoder.PixelWidth,
                decoder.PixelHeight,
                decoder.DpiX,
                decoder.DpiY,
                pixels);
            await encoder.FlushAsync();

            return file.Path;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or TaskCanceledException
            or InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
