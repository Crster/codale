namespace Codale.Commands.Tests;

public sealed class ProjectCommandRunTests
{
    private static ProjectCommand Cmd(string name, string command = "run", string? cwd = null) =>
        new() { Name = name, Command = command, WorkingDirectory = cwd, Source = CommandSource.Codale };

    private static readonly IReadOnlyList<ProjectCommand> Commands =
    [
        Cmd("dev server", "npm run dev"),
        Cmd("build", "dotnet build"),
        Cmd("test", "dotnet test"),
    ];

    [Fact]
    public void ALinkedFoldersCommandIsPrefixedAndRunsInThatFolder()
    {
        var root = Directory.CreateTempSubdirectory("codale-linked-commands-");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root.FullName, "server")).FullName;
            var app = Directory.CreateDirectory(Path.Combine(root.FullName, "app")).FullName;

            // A detector stands in for the app's package.json: "dev" runs vite.
            var service = new ProjectCommandService(detectors: [new FolderDetector(app, Cmd("dev", "npm run dev"))]);
            var all = ProjectCommandRun.ForWorkspace(service, [Cmd("dev", "npm run dev")], [(app, "app")]);

            var dev = Assert.Single(all, c => c.Folder is not null);
            Assert.StartsWith("app: ", dev.Name, StringComparison.Ordinal);
            Assert.Equal("app", dev.FolderLabel);
            Assert.DoesNotContain("app: ", dev.ShortName, StringComparison.Ordinal);
            Assert.Equal(app, ProjectCommandRun.WorkingDirectoryFor(dev, project));

            // The project's own commands keep their names and run at the project root.
            var primaryDev = Assert.Single(all, c => c.Name == "dev");
            var primaryDirectory = ProjectCommandRun.WorkingDirectoryFor(primaryDev, project);
            Assert.Equal(project, primaryDirectory);

            // "app: dev" and the project's own commands resolve side by side.
            Assert.Same(dev, ProjectCommandRun.Resolve(all, dev.Name));
            Assert.False(ProjectCommandRun.IsCoveredBy(dev, app, primaryDev.Name, primaryDev.Command, primaryDirectory));
            Assert.True(ProjectCommandRun.IsCoveredBy(dev, app, dev.Name, dev.Command, app));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Finds one command, in one folder only.</summary>
    private sealed class FolderDetector(string folder, ProjectCommand command) : IProjectCommandDetector
    {
        public string Id => "test";
        public IReadOnlyList<ProjectCommand> Discover(string projectRoot) =>
            string.Equals(projectRoot, folder, StringComparison.OrdinalIgnoreCase) ? [command] : [];
    }

    [Fact]
    public void AnAbsoluteWorkingDirectoryRunsThereWhateverTheRoot() =>
        Assert.Equal(@"X:\elsewhere\app", ProjectCommandRun.WorkingDirectoryFor(Cmd("dev", cwd: @"X:\elsewhere\app"), @"X:\project"));

    [Fact]
    public void AnExactNameWinsCaseInsensitively() =>
        Assert.Equal("build", ProjectCommandRun.Resolve(Commands, " BUILD ").Name);

    [Fact]
    public void AUniqueSubstringResolves() =>
        Assert.Equal("dev server", ProjectCommandRun.Resolve(Commands, "dev").Name);

    [Fact]
    public void AnAmbiguousSubstringNamesTheMatches()
    {
        var error = Assert.Throws<InvalidOperationException>(() => ProjectCommandRun.Resolve(Commands, "e"));

        Assert.Contains("matches several commands", error.Message);
        Assert.Contains("\"dev server\"", error.Message);
        Assert.Contains("\"test\"", error.Message);
    }

    [Fact]
    public void AnUnknownNameListsTheAvailableCommands()
    {
        var error = Assert.Throws<InvalidOperationException>(() => ProjectCommandRun.Resolve(Commands, "deploy"));

        Assert.Contains("No command named \"deploy\"", error.Message);
        Assert.Contains("\"dev server\"", error.Message);
    }

    [Fact]
    public void NoSavedCommandsSaysHowToAddOne()
    {
        var error = Assert.Throws<InvalidOperationException>(() => ProjectCommandRun.Resolve([], "anything"));

        Assert.Contains("add_command", error.Message);
    }

    [Fact]
    public void AWorkingDirectoryIsResolvedUnderTheRoot()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "codale-run"));

        Assert.Equal(Path.GetFullPath(Path.Combine(root, "web")), ProjectCommandRun.WorkingDirectoryFor(Cmd("web", cwd: "web"), root));
    }

    [Fact]
    public void NoWorkingDirectoryMeansTheRoot()
    {
        var root = Path.GetFullPath(Path.GetTempPath());

        Assert.Equal(root, ProjectCommandRun.WorkingDirectoryFor(Cmd("build"), root));
    }

    [Fact]
    public void AnInvalidWorkingDirectoryFallsBackToTheRoot()
    {
        var root = Path.GetFullPath(Path.GetTempPath());

        Assert.Equal(root, ProjectCommandRun.WorkingDirectoryFor(Cmd("build", cwd: "bad\0path"), root));
    }

    [Fact]
    public void ALiveRunWithTheSameNameCoversTheCommand() =>
        Assert.True(ProjectCommandRun.IsCoveredBy(Cmd("dev server", "npm run dev"), @"X:\app", "Dev Server", "something else", @"X:\app"));

    [Fact]
    public void ALiveRunWithTheSameCommandLineCoversTheCommand() =>
        Assert.True(ProjectCommandRun.IsCoveredBy(Cmd("dev server", "npm run dev"), @"X:\app", "other", "npm run dev", @"x:\App\"));

    [Fact]
    public void ALiveRunWithTheSameNameInAnotherDirectoryDoesNotCover() =>
        Assert.False(ProjectCommandRun.IsCoveredBy(Cmd("dev server", "npm run dev"), @"X:\app", "Dev Server", "npm run dev", @"X:\server"));

    [Fact]
    public void ALiveRunForAnotherCommandDoesNotCover() =>
        Assert.False(ProjectCommandRun.IsCoveredBy(Cmd("dev server", "npm run dev"), @"X:\app", "build", "dotnet build", @"X:\app"));

    [Fact]
    public void ACommandLineIsComparedExactly() =>
        Assert.False(ProjectCommandRun.IsCoveredBy(Cmd("dev server", "npm run dev"), @"X:\app", null, "NPM RUN DEV", @"X:\app"));
}
