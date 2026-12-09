using Codale.Git;

using CommunityToolkit.Mvvm.ComponentModel;

namespace Codale.App.ViewModels;

/// <summary>
/// One repository of the workspace, as the Source Control switcher lists it: its folder, the short
/// name of the root it belongs to, and the branch and change count from the latest poll.
/// </summary>
public sealed partial class GitRepositoryItem(string directory, string label, bool isPrimary) : ObservableObject
{
    /// <summary>The folder the repository is read from (a workspace root, or a folder inside one).</summary>
    public string Directory { get; } = directory;

    /// <summary>True for the project's own folder: sessions and history live there.</summary>
    public bool IsPrimary { get; } = isPrimary;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tooltip))]
    public partial string Label { get; set; } = label;

    /// <summary>Absolute repository root; null while the folder is no repository.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Detail))]
    [NotifyPropertyChangedFor(nameof(Tooltip))]
    public partial string? Root { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Detail))]
    [NotifyPropertyChangedFor(nameof(Tooltip))]
    public partial string Branch { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Detail))]
    [NotifyPropertyChangedFor(nameof(HasChanges))]
    [NotifyPropertyChangedFor(nameof(ChangeText))]
    public partial int ChangeCount { get; set; }

    /// <summary>True for the repository the panel shows.</summary>
    [ObservableProperty]
    public partial bool IsActive { get; set; }

    public bool HasChanges => ChangeCount > 0;

    public string ChangeText => ChangeCount.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"main · 3 changes", or "no repository".</summary>
    public string Detail => Root is null
        ? "no repository"
        : ChangeCount == 0 ? Branch : $"{Branch} · {ChangeCount} change{(ChangeCount == 1 ? "" : "s")}";

    public string Tooltip => Root is null ? $"{Label}\n{Directory}\nNot a git repository" : $"{Label} ({Branch})\n{Root}";

    /// <summary>Takes the label and root of a freshly discovered copy of this repository; returns itself.</summary>
    internal GitRepositoryItem Update(GitRepositoryItem fresh)
    {
        Label = fresh.Label;
        Root = fresh.Root;
        return this;
    }

    /// <summary>Takes the branch and change count of the latest poll.</summary>
    internal void Apply(GitSnapshot snapshot)
    {
        if (!snapshot.IsRepository)
        {
            Root = null;
            Branch = "";
            ChangeCount = 0;
            return;
        }

        Root = snapshot.RepositoryRoot ?? Root;
        Branch = snapshot.Branch.Display;
        ChangeCount = snapshot.Changes.Count;
    }
}
