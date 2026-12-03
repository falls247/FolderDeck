using FolderDeck.Core.Listing;

namespace FolderDeck.Core.Tests;

public class CloudSyncRulesTests
{
    [Theory]
    [InlineData(1u, CloudSyncState.OnlineOnly)]
    [InlineData(2u, CloudSyncState.Available)]
    [InlineData(3u, CloudSyncState.AlwaysKept)]
    [InlineData(4u, CloudSyncState.Syncing)]
    [InlineData(6u, CloudSyncState.Syncing)]
    [InlineData(10u, CloudSyncState.Syncing)]
    [InlineData(7u, CloudSyncState.Error)]
    [InlineData(8u, CloudSyncState.Warning)]
    [InlineData(0u, CloudSyncState.None)]
    [InlineData(9u, CloudSyncState.Excluded)] // excluded from the sync (Explorer's grey circle with a bar)
    [InlineData(99u, CloudSyncState.None)] // a value Windows may add later: no mark rather than a wrong one
    public void ProviderStateMapsToTheMarkExplorerShows(uint value, CloudSyncState expected) =>
        Assert.Equal(expected, CloudSyncRules.FromProviderState(value));

    [Theory]
    [InlineData(0x401620, CloudSyncState.OnlineOnly)] // OneDrive's online-only file (RECALL_ON_DATA_ACCESS, OFFLINE)
    [InlineData(0x80020, CloudSyncState.AlwaysKept)]  // PINNED
    [InlineData(0x420, CloudSyncState.None)]          // a downloaded placeholder: the attributes cannot tell
    [InlineData(0x410, CloudSyncState.None)]          // a folder: its attributes do not tell what is in it
    public void AttributesAreTheFallbackForFilesOnly(int attributes, CloudSyncState expected) =>
        Assert.Equal(expected, CloudSyncRules.FromAttributes(attributes));

    [Fact]
    public void TheProviderWinsOverTheAttributesAndTheAttributesFillInWhenItCannotBeRead()
    {
        Assert.Equal(CloudSyncState.Syncing, CloudSyncRules.Resolve(6, 0x80020));  // kept but still downloading
        Assert.Equal(CloudSyncState.OnlineOnly, CloudSyncRules.Resolve(null, 0x401620));
        Assert.Equal(CloudSyncState.None, CloudSyncRules.Resolve(0, 0x401620));    // the provider says none
    }

    [Theory]
    [InlineData(0x20, false)]    // an ordinary local file: the provider is not asked
    [InlineData(0x10, false)]    // an ordinary local folder
    [InlineData(0x420, true)]    // a placeholder (reparse point)
    [InlineData(0x80020, true)]  // PINNED
    [InlineData(0x401620, true)]
    public void OnlyItemsThatMayBeUnderASyncRootAreAsked(int attributes, bool expected) =>
        Assert.Equal(expected, CloudSyncRules.MayBeCloudItem(attributes));
}
