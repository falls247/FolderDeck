using System.Runtime.InteropServices;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;
using FolderDeck.Core.Paths;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;

namespace FolderDeck.Shell;

/// <summary>
/// Lists ネットワーク and the computers on it for <see cref="FolderListingCache"/>
/// (<see cref="IVirtualFolderSource"/>):
/// <list type="bullet">
/// <item>ネットワーク (<see cref="NetworkPaths.Root"/>): the computers Explorer's Network folder shows
/// (its items whose parsing name is <c>\\NAME</c>; media devices and printers are left out), on an
/// STA worker of its own, together with the computers already known here (the servers of mapped
/// drives and of the network folders in the history). Discovery takes about 30 s on a typical
/// network and finds nothing when ネットワーク探索 is off; when it does not finish in time the known
/// computers are listed alone.</item>
/// <item>A computer (<c>\\server</c>): its disk shares (<c>NetShareEnum</c>, level 1), without the
/// hidden ones (<c>C$</c>, <c>ADMIN$</c>) and without printers and IPC.</item>
/// </list>
/// Every entry is a folder whose path opens as it is: a computer as <c>\\NAME</c>, a share as
/// <c>\\server\share</c> (an ordinary folder from there on).
/// </summary>
public sealed class NetworkBrowser : IVirtualFolderSource, IDisposable
{
    /// <summary>How long discovery may run (measured: about 30 s, whatever the apartment or a message pump).</summary>
    private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(45);

    /// <summary>How long a computer may take to list its shares (a name that does not resolve fails sooner).</summary>
    private static readonly TimeSpan SharesTimeout = TimeSpan.FromSeconds(20);

    private const uint NerrSuccess = 0;
    private const uint ErrorMoreData = 234;
    private const uint ErrorAccessDenied = 5;
    private const uint ErrorBadNetPath = 53;
    private const uint ErrorBadNetName = 67;
    private const uint MaxPreferredLength = uint.MaxValue;

    /// <summary><c>STYPE_DISKTREE</c> is 0; the low bits are the kind, the high bits flags (special, temporary).</summary>
    private const uint ShareTypeMask = 0xFF;

    private readonly StaWorkerPool _worker = new(1, "Network");
    private readonly Func<IEnumerable<string>> _knownPlaces;

    /// <param name="knownPlaces">Paths used here before (the network ones name their computers); read on the thread pool.</param>
    public NetworkBrowser(Func<IEnumerable<string>> knownPlaces)
    {
        _knownPlaces = knownPlaces;
    }

    public async Task<FolderListing> ListAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            if (NetworkPaths.IsRoot(path))
            {
                return await ComputersAsync(path, cancellationToken);
            }

            string server = NetworkPaths.NormalizeServer(path) ?? path;
            var shares = await Task.Run(() => Shares(server), cancellationToken).WaitAsync(SharesTimeout, cancellationToken);
            return shares;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (TimeoutException)
        {
            return FolderListing.Failed(path, ListingStatus.Error, "応答がありません");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Network listing failed: {path}", ex);
            return FolderListing.Failed(path, ListingStatus.Error, ex.Message);
        }
    }

    public void Dispose() => _worker.Dispose();

    private async Task<FolderListing> ComputersAsync(string path, CancellationToken ct)
    {
        List<FsEntry> discovered = [];
        bool timedOut = false;
        try
        {
            discovered = await _worker.RunAsync(() => Computers(ct), ct, DiscoveryTimeout);
        }
        catch (TimeoutException)
        {
            timedOut = true; // the pool abandons the worker; what is known here is listed alone
            AppLog.Info("Network discovery did not finish in time: only the known computers are listed.");
        }

        var seen = new HashSet<string>(discovered.Select(e => e.FullPath), PathTools.Comparer);
        var all = new List<FsEntry>(discovered);
        foreach (string server in KnownServers())
        {
            if (seen.Add(server))
            {
                all.Add(Folder(NetworkPaths.DisplayName(server), server));
            }
        }

        if (all.Count == 0)
        {
            return FolderListing.Failed(path, ListingStatus.Error, timedOut
                ? "ネットワーク上の PC が応答しません"
                : "ネットワーク上の PC が見つかりません（ネットワーク探索がオフの可能性があります）");
        }

        all.Sort(FolderLister.EntryComparer);
        return new FolderListing(path, all);
    }

    /// <summary>The computers of the mapped network drives and of the network paths used before.</summary>
    private List<string> KnownServers()
    {
        var places = new List<string>();
        try
        {
            places.AddRange(DriveCatalog.Enumerate().Select(d => d.RemotePath).OfType<string>());
            places.AddRange(_knownPlaces());
        }
        catch (Exception ex)
        {
            AppLog.Warn("The known network places could not be read.", ex);
        }

        var servers = new List<string>();
        foreach (string place in places)
        {
            if (ServerOf(place) is { } server)
            {
                servers.Add(server);
            }
        }

        return servers;
    }

    /// <summary>
    /// The computer of a network path (a share or a folder in it), or null for a local path and for
    /// a WSL share (<c>\\wsl.localhost</c>, <c>\\wsl$</c>), which is no computer on the network.
    /// </summary>
    private static string? ServerOf(string path)
    {
        string plain = PathTools.WithoutExtendedPrefix(path.Trim());
        if (!plain.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        int end = plain.IndexOf('\\', 2);
        string? server = NetworkPaths.NormalizeServer(end < 0 ? plain : plain[..end]);
        return server is null || server.StartsWith(@"\\wsl", StringComparison.OrdinalIgnoreCase) ? null : server;
    }

    /// <summary>The computers of Explorer's Network folder. Must run on an STA thread.</summary>
    private static unsafe List<FsEntry> Computers(CancellationToken ct)
    {
        var found = new List<FsEntry>();
        var seen = new HashSet<string>(PathTools.Comparer);
        HRESULT hr = PInvoke.SHCreateItemFromParsingName(NetworkPaths.Root, null, out IShellItem network);
        if (hr.Failed)
        {
            Marshal.ThrowExceptionForHR(hr.Value);
        }

        IEnumShellItems? items = null;
        try
        {
            Guid handler = PInvoke.BHID_EnumItems;
            Guid iid = typeof(IEnumShellItems).GUID;
            network.BindToHandler(null, &handler, &iid, out void* unknown);
            if (unknown is null)
            {
                return found;
            }

            try
            {
                items = (IEnumShellItems)Marshal.GetObjectForIUnknown((nint)unknown);
            }
            finally
            {
                Marshal.Release((nint)unknown);
            }

            var batch = new IShellItem[1];
            while (!ct.IsCancellationRequested)
            {
                uint fetched = 0;
                items.Next(1, batch, &fetched);
                if (fetched == 0)
                {
                    break; // S_FALSE: the end
                }

                var item = batch[0];
                try
                {
                    if (ParsingName(item) is { } name && NetworkPaths.NormalizeServer(name) is { } server && seen.Add(server))
                    {
                        found.Add(Folder(NetworkPaths.DisplayName(server), server));
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(item);
                }
            }
        }
        finally
        {
            if (items is not null)
            {
                Marshal.ReleaseComObject(items);
            }

            Marshal.ReleaseComObject(network);
        }

        ct.ThrowIfCancellationRequested();
        found.Sort(FolderLister.EntryComparer);
        return found;
    }

    private static unsafe string? ParsingName(IShellItem item)
    {
        PWSTR name = default;
        try
        {
            item.GetDisplayName(SIGDN.SIGDN_DESKTOPABSOLUTEPARSING, &name);
            return name.Value is null ? null : name.ToString();
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            if (name.Value is not null)
            {
                Marshal.FreeCoTaskMem((nint)name.Value);
            }
        }
    }

    /// <summary>The disk shares of <paramref name="server"/> (<c>\\server</c>). Blocks until the server answers or the system gives up.</summary>
    private static unsafe FolderListing Shares(string server)
    {
        var found = new List<FsEntry>();
        uint resume = 0;
        uint status;
        do
        {
            byte* buffer = null;
            uint read = 0;
            uint total = 0;
            fixed (char* name = server)
            {
                status = PInvoke.NetShareEnum(new PWSTR(name), 1, &buffer, MaxPreferredLength, &read, &total, &resume);
            }

            try
            {
                if (status != NerrSuccess && status != ErrorMoreData)
                {
                    break;
                }

                var shares = (SHARE_INFO_1*)buffer;
                for (uint i = 0; i < read; i++)
                {
                    string netName = shares[i].shi1_netname.ToString();
                    uint type = (uint)shares[i].shi1_type;
                    if ((type & ShareTypeMask) != 0 || netName.Length == 0 || netName.EndsWith('$'))
                    {
                        continue; // printers, devices, IPC, and the hidden shares
                    }

                    found.Add(Folder(netName, server + @"\" + netName));
                }
            }
            finally
            {
                if (buffer is not null)
                {
                    PInvoke.NetApiBufferFree(buffer);
                }
            }
        }
        while (status == ErrorMoreData);

        if (status != NerrSuccess && found.Count == 0)
        {
            return status switch
            {
                ErrorAccessDenied => FolderListing.Failed(server, ListingStatus.AccessDenied),
                ErrorBadNetPath or ErrorBadNetName => FolderListing.Failed(server, ListingStatus.NotFound),
                _ => FolderListing.Failed(server, ListingStatus.Error, new System.ComponentModel.Win32Exception((int)status).Message),
            };
        }

        found.Sort(FolderLister.EntryComparer);
        return new FolderListing(server, found);
    }

    private static FsEntry Folder(string name, string path) =>
        new(name, path, true, false, 0, default, FileAttributes.Directory);
}
