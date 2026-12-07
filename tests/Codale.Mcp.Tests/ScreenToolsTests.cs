using System.Drawing;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;

using Codale.Core.Tasks;
using Codale.Mcp.Phone;

// The phone server and ScreenImage use System.Drawing, which only runs on Windows (as Codale does).
[assembly: SupportedOSPlatform("windows")]

namespace Codale.Mcp.Tests;

public sealed class ScreenToolsTests
{
    [Theory]
    [InlineData(1920, 1080, 1.5)]
    [InlineData(1080, 2400, 1.875)]
    [InlineData(1280, 720, 1)]
    [InlineData(800, 600, 1)]
    [InlineData(3840, 2160, 3)]
    public void ScaleFor_fits_the_longest_side_into_1280(int w, int h, double expected)
    {
        var scale = ScreenImage.ScaleFor(w, h);
        Assert.Equal(expected, scale, 3);
        var (sw, sh) = ScreenImage.Scaled(w, h, scale);
        Assert.True(Math.Max(sw, sh) <= ScreenImage.MaxEdge);
    }

    [Fact]
    public void Image_and_screen_pixels_round_trip()
    {
        var scale = ScreenImage.ScaleFor(2560, 1440);
        for (var x = 0; x < 1280; x += 37)
        {
            var screen = ScreenImage.ToScreen(x, scale, origin: -1920);
            Assert.Equal(x, ScreenImage.ToImage(screen, scale, origin: -1920));
        }
    }

    [Fact]
    public void Encode_shrinks_to_a_valid_jpeg_within_the_limit()
    {
        using var bmp = new Bitmap(2560, 1600);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.CornflowerBlue);

        var image = ScreenImage.Encode(bmp, ScreenImage.ScaleFor(bmp.Width, bmp.Height));

        Assert.Equal(ScreenImage.JpegMime, image.MimeType);
        Assert.True(ScreenImage.IsValid(image.Bytes));
        Assert.Equal((1280, 800), (image.Width, image.Height));
        Assert.Equal(2.0, image.Scale, 3);
        Assert.True(ScreenImage.TryGetSize(image.Bytes, out var w, out var h));
        Assert.Equal((1280, 800), (w, h));
    }

    [Fact]
    public void Crop_keeps_full_detail_inside_the_picture()
    {
        using var bmp = new Bitmap(1000, 800);
        var image = ScreenImage.Crop(bmp, new Rectangle(900, 700, 300, 300));

        // Clipped to the picture's edge, not shrunk.
        Assert.Equal((100, 100), (image.Width, image.Height));
        Assert.Throws<McpToolException>(() => ScreenImage.Crop(bmp, new Rectangle(2000, 2000, 50, 50)));
    }

    [Fact]
    public void IsValid_rejects_empty_and_truncated_pictures()
    {
        Assert.False(ScreenImage.IsValid([]));
        Assert.False(ScreenImage.IsValid([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10]));
        Assert.False(ScreenImage.IsValid("not an image"u8));
    }

    [Fact]
    public void AdbErrors_turns_a_miui_injection_refusal_into_the_fix()
    {
        const string miui = """
            java.lang.SecurityException: Injecting to another application requires INJECT_EVENTS permission
                at android.os.Parcel.createExceptionOrNull(Parcel.java:2425)
            """;

        var fix = AdbErrors.Input(miui);

        Assert.NotNull(fix);
        Assert.Contains("USB debugging (Security settings)", fix);
        Assert.Null(AdbErrors.Input(""));
    }

    [Theory]
    [InlineData("Performing Streamed Install\nadb: failed to install app.apk: Failure [INSTALL_FAILED_USER_RESTRICTED: Install canceled by user]", "Install via USB")]
    [InlineData("Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE: Package com.x signatures do not match previously installed version; ignoring!]", "phone_uninstall")]
    [InlineData("Failure [INSTALL_FAILED_VERSION_DOWNGRADE]", "versionCode")]
    [InlineData("Failure [INSTALL_FAILED_INSUFFICIENT_STORAGE]", "storage")]
    [InlineData("Failure [INSTALL_FAILED_NO_MATCHING_ABIS: Failed to extract native libraries, res=-113]", "arm64-v8a")]
    public void AdbErrors_names_the_fix_for_each_install_failure(string output, string expected)
    {
        var fix = AdbErrors.Install(1, output);

        Assert.NotNull(fix);
        Assert.Contains(expected, fix);
    }

    [Fact]
    public void AdbErrors_lets_a_successful_install_through()
    {
        Assert.Null(AdbErrors.Install(0, "Performing Streamed Install\nSuccess\n"));

        // adb exiting 0 with a failure in its text is still a failure.
        Assert.NotNull(AdbErrors.Install(0, "Failure [INSTALL_FAILED_USER_RESTRICTED: Install canceled by user]"));
    }

    [Theory]
    [InlineData("Physical size: 1080x2400\n", 1080, 2400)]
    [InlineData("Physical size: 1440x3200\nOverride size: 1080x2400\n", 1080, 2400)]
    public void ParseWmSize_prefers_the_override(string output, int w, int h)
    {
        Assert.Equal((w, h), Adb.ParseWmSize(output));
    }

    [Fact]
    public void Phone_taps_map_screenshot_pixels_to_device_pixels()
    {
        // A 1080x2400 phone: screenshots are 576x1280, so (288, 640) is the middle of the screen.
        var scale = ScreenImage.ScaleFor(1080, 2400);

        Assert.Equal((576, 1280), ScreenImage.Scaled(1080, 2400, scale));
        Assert.Equal(540, ScreenImage.ToScreen(288, scale));
        Assert.Equal(1200, ScreenImage.ToScreen(640, scale));
    }

    private const string Screen = """
        <?xml version='1.0' encoding='UTF-8' standalone='yes' ?>
        <hierarchy rotation="0">
          <node class="android.widget.FrameLayout" text="" resource-id="" content-desc="" clickable="false" bounds="[0,0][1080,2400]">
            <node class="android.widget.TextView" text="Sign in to continue" resource-id="" content-desc="" clickable="false" bounds="[0,100][1080,200]" />
            <node class="android.widget.Button" text="Sign in" resource-id="com.x:id/login" content-desc="" clickable="true" bounds="[100,1200][500,1400]" />
            <node class="android.widget.ImageButton" text="" resource-id="com.x:id/menu" content-desc="More options" clickable="true" bounds="[980,0][1080,100]" />
          </node>
        </hierarchy>
        """;

    [Fact]
    public void UiTree_centers_are_in_screenshot_pixels()
    {
        var lines = UiTree.Parse(Screen, ScreenImage.ScaleFor(1080, 2400)).Split('\n');

        // Device center (300, 1300) / 1.875.
        Assert.Contains(lines, l => l.Contains("\"Sign in\"") && l.Contains("center=(160,693)"));
    }

    [Fact]
    public void UiTree_finds_by_text_description_or_id_preferring_exact_matches()
    {
        var nodes = UiTree.Nodes(Screen);

        Assert.Equal("com.x:id/login", UiTree.Find(nodes, "Sign in")!.Id);
        Assert.Equal("com.x:id/login", UiTree.Find(nodes, "login")!.Id);
        Assert.Equal("com.x:id/menu", UiTree.Find(nodes, "more options")!.Id);
        Assert.Equal("Sign in to continue", UiTree.Find(nodes, "continue")!.Text);
        Assert.Null(UiTree.Find(nodes, "Register"));
        Assert.Equal((1080, 2400), UiTree.Extent(Screen));
    }

    [Fact]
    public async Task Task_pipe_answers_computer_requests_with_the_turn()
    {
        var server = new TaskPipeServer(new NoTasks())
        {
            ComputerRequested = action => Task.FromResult(new JsonObject { ["turn"] = 3, ["busy"] = action != "stop", ["minimized"] = action == "begin" }),
        };

        var begin = await server.HandleAsync(new JsonObject { ["op"] = "computer", ["action"] = "begin", ["token"] = server.Token }.ToJsonString());
        var bad = await server.HandleAsync(new JsonObject { ["op"] = "computer", ["action"] = "explode", ["token"] = server.Token }.ToJsonString());
        var unauthorized = await server.HandleAsync(new JsonObject { ["op"] = "computer", ["action"] = "stop", ["token"] = "nope" }.ToJsonString());

        Assert.True(begin["ok"]!.GetValue<bool>());
        Assert.Equal(3, begin["turn"]!.GetValue<int>());
        Assert.True(begin["minimized"]!.GetValue<bool>());
        Assert.False(bad["ok"]!.GetValue<bool>());
        Assert.False(unauthorized["ok"]!.GetValue<bool>());
    }

    private sealed class NoTasks : ITaskService
    {
        public Task<TaskSnapshot> RunInTerminalAsync(string command, string? name, int waitSeconds, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<TaskSnapshot>> ListTerminalsAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<TaskSnapshot> ReadTerminalAsync(string id, long? since, int? tailChars, CancellationToken ct) => throw new NotSupportedException();

        public Task<TaskSnapshot> StopTerminalAsync(string id, CancellationToken ct) => throw new NotSupportedException();
    }
}
