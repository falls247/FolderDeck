using System.Text;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Stores;

namespace FolderDeck.Core.Tests;

public class RegisteredGroupingTests
{
    private static readonly RegisteredGroup Work = new("g1", "仕事");
    private static readonly RegisteredGroup Home = new("g2", "家");

    private static string Text(IEnumerable<GroupedRow> rows) =>
        string.Join(" ", rows.Select(r => r.IsHeader ? $"[{r.GroupId}]" : r.ItemId));

    [Fact]
    public void Arrange_ListsUngroupedFirst_ThenEachGroupWithItsMembers_HidingCollapsedOnes()
    {
        GroupedEntry[] entries = [new("a", "g1"), new("b", null), new("c", "g2"), new("d", "g1"), new("e", "gone")];

        Assert.Equal("b e [g1] a d [g2] c", Text(RegisteredGrouping.Arrange(entries, [Work, Home])));
        Assert.Equal("b e [g1] [g2] c", Text(RegisteredGrouping.Arrange(entries, [Work with { Collapsed = true }, Home])));
    }

    [Fact]
    public void Drop_TakesTheGroupOfTheRowAbove()
    {
        GroupedEntry[] entries = [new("a", "g1"), new("b", null), new("c", "g2")];
        var rows = RegisteredGrouping.Arrange(entries, [Work, Home]); // b [g1] a [g2] c

        // Right below the heading of g2: first in g2.
        var intoHome = RegisteredGrouping.Drop(rows, entries, "b", 4)!;
        Assert.Equal("g2", intoHome.GroupId);
        Assert.Equal(["a", "b", "c"], intoHome.Order);

        // Below a of g1: after a, in g1.
        var afterA = RegisteredGrouping.Drop(rows, entries, "c", 3)!;
        Assert.Equal("g1", afterA.GroupId);
        Assert.Equal(["a", "c", "b"], afterA.Order);

        // At the top: first of the entries in no group.
        var top = RegisteredGrouping.Drop(rows, entries, "c", 0)!;
        Assert.Null(top.GroupId);
        Assert.Equal(["a", "c", "b"], top.Order);

        Assert.Null(RegisteredGrouping.Drop(rows, entries, "zz", 0));
    }

    [Fact]
    public void FoldersStore_KeepsGroupsAcrossReload_AndRemovingAGroupKeepsItsFolders()
    {
        using var tmp = new TempDir();
        string file = tmp.Combine("registered_folders.json");
        var store = new RegisteredFoldersStore(file, FakeClock.Fixed());
        store.Load();
        var folder = store.Register(tmp.MakeDir("資料"), RealFileSystem.Instance).Folder!;
        store.Flush();
        Assert.DoesNotContain("\"group", File.ReadAllText(file, Encoding.UTF8)); // no group: the file keeps imgtool's shape

        string group = store.AddGroup("  仕事  ");
        Assert.True(store.SetGroup(folder.Id, group));
        Assert.True(store.SetGroupCollapsed(group, true));
        Assert.False(store.SetGroup(folder.Id, "unknown"));
        store.Flush();

        var reloaded = new RegisteredFoldersStore(file, FakeClock.Fixed());
        reloaded.Load();
        Assert.Equal(new RegisteredGroup(group, "仕事", Collapsed: true), Assert.Single(reloaded.Groups));
        Assert.Equal(group, Assert.Single(reloaded.Folders).GroupId);

        Assert.True(reloaded.RemoveGroup(group));
        Assert.Empty(reloaded.Groups);
        Assert.Null(Assert.Single(reloaded.Folders).GroupId);
    }

    [Fact]
    public void PlaceDropped_PutsNewAndRegisteredOnesWhereTheDropWas_CountingTheRowsItSaw()
    {
        using var tmp = new TempDir();
        var store = new RegisteredFoldersStore(tmp.Combine("registered_folders.json"), FakeClock.Fixed());
        store.Load();
        string Reg(string name) => store.Register(tmp.MakeDir(name), RealFileSystem.Instance).Folder!.Id;
        string x = Reg("x"), y = Reg("y"), z = Reg("z");
        string g = store.AddGroup("仕事");
        store.SetGroup(y, g);
        store.SetGroup(z, g);
        string Rows() => Text(RegisteredGrouping.Arrange(store.GroupedEntries, store.Groups))
            .Replace(x, "x").Replace(y, "y").Replace(z, "z").Replace(g, "g");
        Assert.Equal("x [g] y z", Rows()); // what the drop saw: released between y and z (index 3)

        string n1 = Reg("n1"), n2 = Reg("n2"); // listed now after x, in no group
        Assert.True(store.PlaceDropped([n1, n2, x], new HashSet<string> { n1, n2 }, 3));

        Assert.Equal("[g] y n1 n2 x z", Rows().Replace(n1, "n1").Replace(n2, "n2"));
    }

    [Fact]
    public void MoveGroup_ReordersTheGroups_KeepsTheOrderAcrossReload_AndRefusesNoMoves()
    {
        using var tmp = new TempDir();
        string file = tmp.Combine("registered_panes.json");
        var store = new RegisteredPanesStore(file, FakeClock.Fixed());
        store.Load();
        string a = store.AddGroup("A");
        string b = store.AddGroup("B");
        string c = store.AddGroup("C");

        Assert.True(store.MoveGroup(c, 0)); // to the top
        Assert.Equal([c, a, b], store.Groups.Select(g => g.Id));
        Assert.True(store.MoveGroup(c, 2)); // down one: insert after a (counted with c in place)
        Assert.Equal([a, c, b], store.Groups.Select(g => g.Id));
        Assert.False(store.MoveGroup(c, 1)); // just above itself
        Assert.False(store.MoveGroup(c, 2)); // just below itself
        Assert.False(store.MoveGroup("unknown", 0));
        Assert.True(store.MoveGroup(a, 99)); // clamped: to the end
        store.Flush();

        var reloaded = new RegisteredPanesStore(file, FakeClock.Fixed());
        reloaded.Load();
        Assert.Equal([c, b, a], reloaded.Groups.Select(g => g.Id));
    }

    [Fact]
    public void PanesStore_ForgetsAGroupThatIsNotListed()
    {
        using var tmp = new TempDir();
        string file = tmp.Combine("registered_panes.json");
        string json = """
            {"version":1,"groups":[{"id":"g1","name":"A"},{"id":"g1","name":"dup"},{"id":"g2","name":" "}],
             "panes":[
              {"id":"p1","name":"x","group":"g1","layout":{"split":"columns","first":{"tab":{"kind":"recent"}},"second":{"empty":true}}},
              {"id":"p2","name":"y","group":"g2","layout":{"split":"columns","first":{"tab":{"kind":"recent"}},"second":{"empty":true}}}]}
            """;
        File.WriteAllText(file, json);
        var store = new RegisteredPanesStore(file, FakeClock.Fixed());
        store.Load();

        Assert.Equal("A", Assert.Single(store.Groups).Name);
        Assert.Equal(["g1", null], store.Panes.Select(p => p.GroupId));
    }
}
