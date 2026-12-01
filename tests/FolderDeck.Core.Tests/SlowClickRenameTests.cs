using FolderDeck.Core.Input;

namespace FolderDeck.Core.Tests;

public class SlowClickRenameTests
{
    private const int Dct = 500;
    private const string Key = "C:/f/a.txt";

    private static ItemPress Press(int time, int? previous, bool onName = true, int clickCount = 1) =>
        new(onName, clickCount, time, previous);

    /// <summary>A plain click on <paramref name="key"/> that the rule sees as selected alone before it (when it arms).</summary>
    private static bool Plain(SlowClickRename rule, object scope, ItemPress press, bool soleSelection = true, string key = Key) =>
        rule.Click(scope, key, press, plain: true, doubleClick: false, soleSelection, canRename: true, Dct);

    [Fact]
    public void SlowSecondPlainClickOnName_OfItemTheLastClickSelected_ArmsOnce()
    {
        var rule = new SlowClickRename();
        var scope = new object();
        Assert.False(Plain(rule, scope, Press(1000, null), soleSelection: false)); // the first click selects

        // The path spelled in another case is the same item.
        Assert.True(Plain(rule, scope, Press(1000 + Dct + 1, 1000), key: "c:/F/A.txt"));
        Assert.Equal("c:/F/A.txt", rule.Pending);
        Assert.Equal("c:/F/A.txt", rule.Take());
        Assert.Null(rule.Take()); // once
    }

    [Fact]
    public void IsSlow_Boundaries()
    {
        Assert.True(SlowClickRename.IsSlow(100, null, Dct)); // no press before
        Assert.False(SlowClickRename.IsSlow(1000 + Dct, 1000, Dct)); // exactly the double-click time: a double click
        Assert.True(SlowClickRename.IsSlow(1000 + Dct + 1, 1000, Dct));
        Assert.True(SlowClickRename.IsSlow(int.MinValue + 500, int.MaxValue - 100, Dct)); // the tick count wrapped: 601 ms
        Assert.False(SlowClickRename.IsSlow(int.MinValue + 300, int.MaxValue - 100, Dct)); // wrapped: 401 ms
        Assert.True(SlowClickRename.IsSlow(900, 1000, Dct)); // a clock that went back
    }

    [Fact]
    public void NoArm_WhenAnyConditionFails()
    {
        var scope = new object();
        var slow = Press(5000, 1000);

        SlowClickRename Selected()
        {
            var rule = new SlowClickRename();
            rule.NoteSelected(scope, Key);
            return rule;
        }

        Assert.False(Plain(Selected(), scope, Press(5000, 1000, onName: false))); // the icon, the thumbnail…
        Assert.False(Plain(Selected(), scope, Press(5000, 1000, clickCount: 2))); // WPF counted it quick (a reused row)
        Assert.False(Plain(Selected(), scope, slow, soleSelection: false));
        Assert.False(Plain(Selected(), new object(), slow)); // another pane
        Assert.False(Plain(Selected(), scope, Press(1000 + Dct, 1000))); // too quick
        Assert.False(Selected().Click(scope, Key, slow, plain: true, doubleClick: false, soleSelection: true, canRename: false, Dct));

        // A double click and a Ctrl / Shift click (or ダブルクリックで開く off) forget the item: the next slow
        // click only selects it again.
        foreach (var (plain, doubleClick) in new[] { (true, true), (false, false) })
        {
            var rule = Selected();
            Assert.False(rule.Click(scope, Key, slow, plain, doubleClick, soleSelection: true, canRename: true, Dct));
            Assert.False(Plain(rule, scope, Press(10000, 5000)));
            Assert.True(Plain(rule, scope, Press(15000, 10000)));
        }
    }

    [Fact]
    public void SelectionChanges_Cancel_AndForget()
    {
        var rule = new SlowClickRename();
        var scope = new object();

        // Selected alone by the keys, a marquee, Ctrl + click: the first slow click on its name renames.
        rule.NoteSelected(scope, Key);
        Assert.True(Plain(rule, scope, Press(5000, 1000)));

        rule.Cancel(); // a press, a key, the wheel: the wait ends, the item stays selected
        Assert.Null(rule.Take());
        Assert.True(Plain(rule, scope, Press(10000, 5000)));

        rule.NoteSelected(scope, null); // several selected, or none
        Assert.False(Plain(rule, scope, Press(15000, 10000)));

        rule.Forget(); // another pane, the window deactivated: the next click selects anew
        Assert.False(Plain(rule, scope, Press(20000, 15000)));
        Assert.True(Plain(rule, scope, Press(25000, 20000)));
    }
}
