namespace FolderDeck.Core.Listing;

/// <summary>
/// The sync state of an item under a cloud files sync root (OneDrive's Files On-Demand…). Windows draws
/// these states itself there and the sync app's overlay handlers answer "none", so the app draws its own
/// mark from <c>System.StorageProviderState</c> and the file attributes (see <see cref="CloudSyncRules"/>).
/// </summary>
public enum CloudSyncState
{
    /// <summary>No mark: not a cloud item, or a state the app does not know.</summary>
    None = 0,

    /// <summary>オンライン時に使用可能 (a placeholder: opening it downloads it).</summary>
    OnlineOnly,

    /// <summary>このデバイスで使用可能 (downloaded, may be freed again).</summary>
    Available,

    /// <summary>このデバイスで常に使用可能 (常にこのデバイス上に保持する).</summary>
    AlwaysKept,

    /// <summary>同期中 / 同期保留中.</summary>
    Syncing,

    /// <summary>警告.</summary>
    Warning,

    /// <summary>エラー.</summary>
    Error,

    /// <summary>同期から除外 (Explorer's grey circle with a bar: a .lnk OneDrive does not sync, desktop.ini…).</summary>
    Excluded,
}

/// <summary>Numbers and bits only: which <see cref="CloudSyncState"/> an item is in.</summary>
public static class CloudSyncRules
{
    private const int Offline = 0x1000;
    private const int ReparsePoint = 0x400;
    private const int Directory = 0x10;
    private const int Pinned = 0x80000;
    private const int Unpinned = 0x100000;
    private const int RecallOnOpen = 0x40000;
    private const int RecallOnDataAccess = 0x400000;

    /// <summary>
    /// Whether the sync provider is worth asking: an item under a cloud files sync root is a reparse point
    /// (a placeholder) or carries one of the cloud attributes; an ordinary local file has none of these.
    /// </summary>
    public static bool MayBeCloudItem(int attributes) =>
        (attributes & (ReparsePoint | Pinned | Unpinned | RecallOnOpen | RecallOnDataAccess | Offline)) != 0;

    /// <summary>
    /// The state the attributes alone tell (files only; a folder's attributes do not tell what is in it),
    /// or <see cref="CloudSyncState.None"/>. The fallback when the provider's state cannot be read: it knows
    /// neither a sync in progress nor an error, nor a downloaded file that is not kept.
    /// </summary>
    public static CloudSyncState FromAttributes(int attributes)
    {
        if ((attributes & Directory) != 0)
        {
            return CloudSyncState.None;
        }

        if ((attributes & Pinned) != 0)
        {
            return CloudSyncState.AlwaysKept;
        }

        return (attributes & (RecallOnDataAccess | RecallOnOpen | Offline)) != 0 ? CloudSyncState.OnlineOnly : CloudSyncState.None;
    }

    /// <summary>
    /// <c>System.StorageProviderState</c> (VT_UI4) → state. The values are those of the property's own
    /// description in Windows (propsys: 0 none, 1 online only, 2 available, 3 always available, 4 / 5 / 10
    /// pending, 6 syncing, 7 error, 8 warning, 9 excluded); anything else gives no mark.
    /// </summary>
    public static CloudSyncState FromProviderState(uint value) => value switch
    {
        1 => CloudSyncState.OnlineOnly,
        2 => CloudSyncState.Available,
        3 => CloudSyncState.AlwaysKept,
        4 or 5 or 6 or 10 => CloudSyncState.Syncing,
        7 => CloudSyncState.Error,
        8 => CloudSyncState.Warning,
        9 => CloudSyncState.Excluded,
        _ => CloudSyncState.None,
    };

    /// <summary>
    /// The state of an item: the provider's when it has one (<paramref name="providerState"/> not null), else
    /// what the attributes tell (<see cref="FromAttributes"/>: the provider could not be read).
    /// </summary>
    public static CloudSyncState Resolve(uint? providerState, int attributes) =>
        providerState is { } state ? FromProviderState(state) : FromAttributes(attributes);
}
