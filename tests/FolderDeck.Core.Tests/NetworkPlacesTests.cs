using FolderDeck.Core.Drives;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Paths;

namespace FolderDeck.Core.Tests;

public class CloudFolderRulesTests
{
    [Fact]
    public void Order_BySortOrderThenName_EntriesWithoutOneLast()
    {
        var ordered = CloudFolderRules.Order(
        [
            new("{c}", "Google Drive", @"G:\My Drive", null),
            new("{b}", "OneDrive - Personal", @"C:\Users\u\OneDrive", 66),
            new("{d}", "Box", @"C:\Users\u\Box", null),
            new("{a}", "Dropbox", @"C:\Users\u\Dropbox", 66),
        ]);

        Assert.Equal(["Dropbox", "OneDrive - Personal", "Box", "Google Drive"], ordered.Select(e => e.Name));
    }

    [Fact]
    public void Order_DropsRelativeAndDuplicateFolders_AndNamesTheNameless()
    {
        var ordered = CloudFolderRules.Order(
        [
            new("{a}", "Dropbox", @"C:\Users\u\Dropbox\", 1),
            new("{b}", "Dropbox (2)", @"c:\users\u\dropbox", 2),
            new("{c}", "Odd", @"relative\folder", 3),
            new("{d}", "  ", @"D:\Cloud", 4),
        ]);

        Assert.Equal([@"C:\Users\u\Dropbox", @"D:\Cloud"], ordered.Select(e => e.Path));
        Assert.Equal(["Dropbox", "Cloud"], ordered.Select(e => e.Name));
    }
}

public class NetworkPathsTests
{
    [Theory]
    [InlineData(@"\\nas", true)]
    [InlineData(@"\\nas\", true)]
    [InlineData(@"\\?\UNC\nas", true)]
    [InlineData(@"\\nas\share", false)]
    [InlineData(@"\\?\C:", false)]
    [InlineData(@"\\.\pipe", false)]
    [InlineData(@"C:\nas", false)]
    [InlineData(@"\\", false)]
    [InlineData(NetworkPaths.Root, false)]
    public void IsServer_OnlyForAComputerName(string path, bool expected)
    {
        Assert.Equal(expected, NetworkPaths.IsServer(path));
        Assert.Equal(expected || path == NetworkPaths.Root, NetworkPaths.IsVirtual(path));
    }

    [Theory]
    [InlineData(@"\\nas\share", @"\\nas")]
    [InlineData(@"\\?\UNC\nas\share\", @"\\nas")]
    [InlineData(@"\\nas", NetworkPaths.Root)]
    [InlineData(@"\\nas\share\sub", null)]
    [InlineData(@"C:\", null)]
    [InlineData(NetworkPaths.Root, null)]
    public void ParentOf_StepsFromShareToComputerToNetwork(string path, string? expected)
    {
        Assert.Equal(expected, NetworkPaths.ParentOf(path));
    }

    [Fact]
    public void DisplayName_NamesTheNetworkAndTheComputer()
    {
        Assert.Equal("ネットワーク", NetworkPaths.DisplayName(NetworkPaths.Root));
        Assert.Equal("nas", NetworkPaths.DisplayName(@"\\nas\"));
        Assert.Equal("docs", NetworkPaths.DisplayName(@"\\nas\share\docs"));
    }
}

public class VirtualFolderListingTests
{
    [Fact]
    public async Task NetworkPlaces_AreListedByTheSource_FoldersByTheFileSystem()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\r\a.txt");
        var source = new FakeSource();
        var cache = new FolderListingCache(fs, () => ListingFilter.None) { VirtualFolders = source };

        var servers = await cache.GetAsync(NetworkPaths.Root, CancellationToken.None);
        var shares = await cache.GetAsync(@"\\nas", CancellationToken.None);
        var folder = await cache.GetAsync(@"C:\r", CancellationToken.None);

        Assert.Equal([NetworkPaths.Root, @"\\nas"], source.Asked);
        Assert.Equal(@"\\nas", Assert.Single(servers.Entries).FullPath);
        Assert.True(shares.IsOk);
        Assert.Equal(1, fs.EnumerateCalls);
        Assert.Equal("a.txt", Assert.Single(folder.Entries).Name);
    }

    private sealed class FakeSource : IVirtualFolderSource
    {
        public List<string> Asked { get; } = [];

        public Task<FolderListing> ListAsync(string path, CancellationToken cancellationToken)
        {
            Asked.Add(path);
            string child = NetworkPaths.IsRoot(path) ? @"\\nas" : path + @"\share";
            return Task.FromResult(new FolderListing(path, [new FsEntry("x", child, true, false, 0, default, FileAttributes.Directory)]));
        }
    }
}
