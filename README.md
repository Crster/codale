# Codale

**Your Windows workbench for Claude Code and Codex.**

Bring AI coding agents, your code, and the tools you use to ship into one native desktop workspace. Codale combines structured Claude and Codex conversations with a source editor, terminal, Git, project search, and browser—so you can follow an agent's work and work alongside it.

![Codale project search and source control](docs/search.png)

[Get started](#get-started) · [Features](#features) · [Configuration](#configuration) · [Developer guide](#development)

## Features

### Claude and Codex sessions

Chat with Claude and Codex, follow streamed responses and tool activity, and review approvals and plans. Choose accounts, models, effort, and permission modes; resume conversations and use project memory across sessions. Auto mode can route questions and planning to dedicated sessions.

![Chat and session panel](docs/chat.png)

### Code, search, and Git

Browse and edit project files with syntax highlighting, search indexed source, and preview Markdown and diffs. Review Git status and history, stage changes, manage branches and stashes, and commit from the workspace.

![Git and editor](docs/git-editor.png)

### Terminal and commands

Open multiple Windows terminal tabs with PowerShell or Command Prompt. Run saved or detected project commands in visible tabs. Other coding CLIs can also run in the terminal; their integrations vary.

### Browser and agent tools

Codale Browser provides project-specific profiles, private tabs, and tools for inspecting pages. MCP integrations let agents use the browser, terminals, project commands, workspace memory, progress panel, Windows desktop, and Android devices. Available tools and approvals depend on your settings.

### Optional Smart features

Configure model roles for features such as completion, search refinement, commit messages, and routing. These roles start off; local search and indexing remain available without them. Remote providers may receive source code. See the [Smart configuration guide](src/Codale.Smart/README.md).

## Get started

Requirements:

- Windows 11 with the Windows SDK needed by the app's `net10.0-windows10.0.26100.0` target.
- .NET SDK 10.0.401 or newer, selected by `global.json` with major-version roll-forward. Projects target .NET 10.
- Visual Studio 2026 with Desktop development with C++ and the MSVC v145 toolset for the Explorer shell extension.
- Git for Git features; installed/authenticated agent CLIs for agent sessions. Browser tools use Codale Browser, which needs the WebView2 runtime; phone tools require Android SDK `adb` and a device or emulator.

From the repository root:

```powershell
dotnet build Codale.slnx -c Debug
dotnet run --project src/Codale.App/Codale.App.csproj
dotnet watch --project src/Codale.App/Codale.App.csproj --no-hot-reload
```

The solution maps the app to x64. App builds also build and bundle the MCP servers and native Explorer extension. The WinApp integration registers development package identity when launching. Close Codale if a build reports locked binaries.

## Configuration

Open **Settings** to configure appearance, shortcuts, the editor and terminal, agent accounts, endpoints, and Smart roles. Claude and Codex sessions require their respective installed and authenticated CLIs or compatible configuration.

Preferences are stored under `%LOCALAPPDATA%\Codale\data\records`, subject to Windows package redirection for MSIX installs. The user-data folder button in Settings opens the active location. Secrets use Windows protection and encrypted storage.

For browser profiles, custom commands, MCP servers, storage, and other details, see the [workbench reference](docs/workbench-reference.md). See also the [TextMate catalog guide](docs/textmate-catalog.md).

## Development

### Publish

Publish an unsigned release package from the app directory:

```powershell
cd src/Codale.App
dotnet publish -c Release -p:GenerateAppxPackageOnBuild=true -p:AppxPackageSigningEnabled=false
```

Release publishing uses ReadyToRun and retains reflection metadata with trimming disabled. The unsigned MSIX must be signed with a trusted certificate for installation/distribution. Development launch uses WinApp registration. Explorer's Open in Codale integration is supplied by the packaged C++ COM extension.


### Tests

```powershell
dotnet build Codale.slnx -c Debug
dotnet test Codale.slnx -c Debug --no-build --no-restore
```

Live agent tests are opt-in and can consume tokens:

```powershell
$env:CODALE_LIVE_TESTS = "1"
dotnet test tests/Codale.Agents.Tests --filter "FullyQualifiedName~Live"
```

Routing corpus tests have their own opt-in switch, `CODALE_ROUTING_LIVE_TESTS=1`. Native inference smoke/evaluation commands are documented separately in the native harness notes.

`CODALE_SPECIALIST_LIVE_TESTS=1` enables `SpecialistSessionLiveTests`: real Claude/Codex answer and planner sessions against disposable fixtures. These checks spend tokens and require signed-in CLI accounts.


See the [source layout and ownership reference](docs/workbench-reference.md#source-layout-and-ownership) and [native development harness](src/Codale.Smart/native-runtime.md).
