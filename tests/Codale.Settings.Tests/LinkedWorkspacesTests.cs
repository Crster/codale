namespace Codale.Settings.Tests;

public sealed class LinkedWorkspacesTests
{
    [Fact]
    public void Linked_folders_are_saved_per_project_and_point_back_to_it()
    {
        var root = Directory.CreateTempSubdirectory("codale-linked-");
        try
        {
            var server = Directory.CreateDirectory(Path.Combine(root.FullName, "erp-server")).FullName;
            var app = Directory.CreateDirectory(Path.Combine(root.FullName, "erp-app")).FullName;
            var other = Directory.CreateDirectory(Path.Combine(root.FullName, "other")).FullName;

            using var database = new ApplicationDatabase(Path.Combine(root.FullName, "data"));
            var linked = new LinkedWorkspaces(database);
            linked.Save(server, [new LinkedFolder(app, "app")]);

            var loaded = Assert.Single(linked.Load(server));
            Assert.Equal("app", loaded.Label);
            Assert.Empty(linked.Load(app));

            // The linked folder, and anything inside it, belongs to the server's workspace.
            Assert.Equal(server, linked.PrimaryFor(app), ignoreCase: true);
            Assert.Equal(server, linked.PrimaryFor(Path.Combine(app, "src")), ignoreCase: true);
            Assert.Null(linked.PrimaryFor(server));
            Assert.Null(linked.PrimaryFor(other));

            // An empty list forgets the workspace.
            linked.Save(server, []);
            Assert.Empty(linked.Load(server));
            Assert.Null(linked.PrimaryFor(app));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void A_folder_that_is_a_primary_itself_is_never_redirected()
    {
        var root = Directory.CreateTempSubdirectory("codale-linked-primary-");
        try
        {
            var a = Directory.CreateDirectory(Path.Combine(root.FullName, "a")).FullName;
            var b = Directory.CreateDirectory(Path.Combine(root.FullName, "b")).FullName;

            using var database = new ApplicationDatabase(Path.Combine(root.FullName, "data"));
            var linked = new LinkedWorkspaces(database);
            linked.Save(a, [new LinkedFolder(b, "b")]);
            linked.Save(b, [new LinkedFolder(a, "a")]);

            Assert.Null(linked.PrimaryFor(a));
            Assert.Null(linked.PrimaryFor(b));
        }
        finally { root.Delete(recursive: true); }
    }
}
