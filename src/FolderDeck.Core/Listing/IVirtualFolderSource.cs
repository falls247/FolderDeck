namespace FolderDeck.Core.Listing;

/// <summary>
/// Lists the places that are not folders of the file system: ネットワーク (the computers on the
/// network) and a computer (<c>\server</c>, its shares; see <see cref="Paths.NetworkPaths"/>).
/// <see cref="FolderListingCache"/> asks it instead of the file system for those paths, so a tab,
/// the counts of a card and the cascade list them as they list a folder. Every entry of the network
/// is a folder (<see cref="Infrastructure.FsEntry.IsDirectory"/>) whose <c>FullPath</c> is where it
/// opens. ごみ箱 (<see cref="Paths.RecycleBinPaths.Root"/>) lists its deleted items: files and folders
/// whose <c>FullPath</c> is their $R item and whose <c>Name</c> is the name they had.
/// </summary>
public interface IVirtualFolderSource
{
    /// <summary>Called on the thread pool. A failure is a failed <see cref="FolderListing"/>, not an exception (but for cancellation).</summary>
    Task<FolderListing> ListAsync(string path, CancellationToken cancellationToken);
}
