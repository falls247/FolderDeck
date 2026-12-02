using FolderDeck.Core.Infrastructure;

namespace FolderDeck.Core.Tests;

public class InputProbeRulesTests
{
    [Fact]
    public void AMenuLeftOpenBehindAnotherProgram_IsClosedOnce_AndNotWhileThisAppIsInFront()
    {
        Assert.Equal(InputProbeAction.CloseMenu, InputProbeRules.ForOwnThread(inMenu: true, hasCapture: true, heldMs: 8_000, elsewhereMs: 5_000, reported: false, closeSent: false));
        Assert.Equal(InputProbeAction.None, InputProbeRules.ForOwnThread(inMenu: true, hasCapture: true, heldMs: 8_000, elsewhereMs: 4_999, reported: false, closeSent: false));
        Assert.Equal(InputProbeAction.None, InputProbeRules.ForOwnThread(inMenu: true, hasCapture: true, heldMs: 30_000, elsewhereMs: 0, reported: false, closeSent: false));

        // Sent already and still open (its thread does not answer): reported, not sent again.
        Assert.Equal(InputProbeAction.Report, InputProbeRules.ForOwnThread(inMenu: true, hasCapture: true, heldMs: 12_000, elsewhereMs: 9_000, reported: false, closeSent: true));
        Assert.Equal(InputProbeAction.None, InputProbeRules.ForOwnThread(inMenu: true, hasCapture: true, heldMs: 20_000, elsewhereMs: 17_000, reported: true, closeSent: true));
    }

    [Fact]
    public void ACaptureAlone_IsOnlyReported_NeverTakenAway()
    {
        // A drag to another program: that program may come to the front while the capture is held.
        Assert.Equal(InputProbeAction.None, InputProbeRules.ForOwnThread(inMenu: false, hasCapture: true, heldMs: 9_000, elsewhereMs: 9_000, reported: false, closeSent: false));
        Assert.Equal(InputProbeAction.Report, InputProbeRules.ForOwnThread(inMenu: false, hasCapture: true, heldMs: 10_000, elsewhereMs: 6_000, reported: false, closeSent: false));
        Assert.Equal(InputProbeAction.None, InputProbeRules.ForOwnThread(inMenu: false, hasCapture: true, heldMs: 59_000, elsewhereMs: 0, reported: false, closeSent: false));
        Assert.Equal(InputProbeAction.Report, InputProbeRules.ForOwnThread(inMenu: false, hasCapture: true, heldMs: 60_000, elsewhereMs: 0, reported: false, closeSent: false));
        Assert.Equal(InputProbeAction.None, InputProbeRules.ForOwnThread(inMenu: false, hasCapture: false, heldMs: 60_000, elsewhereMs: 60_000, reported: false, closeSent: false));
    }
}
