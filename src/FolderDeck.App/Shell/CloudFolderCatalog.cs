using System.Runtime.InteropServices;
using FolderDeck.Core.Drives;
using FolderDeck.Core.Infrastructure;
using Microsoft.Win32;

namespace FolderDeck.Shell;

/// <summary>
/// The cloud folders Explorer pins to its navigation pane (Dropbox, OneDrive, Google Drive…), read
/// from the registry only: <c>HKCU\…\Explorer\Desktop\NameSpace\{CLSID}</c> whose class
/// (<c>HKCU\Software\Classes\CLSID\{CLSID}</c>) has <c>System.IsPinnedToNameSpaceTree</c> = 1. The
/// folder is the class's <c>Instance\InitPropertyBag</c> <c>TargetFolderPath</c>, or the path of its
/// <c>TargetKnownFolder</c> (OneDrive). Nothing here touches the folders themselves.
/// </summary>
public static class CloudFolderCatalog
{
    private const string NameSpaceKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace";
    private const string ClassesKey = @"Software\Classes\CLSID\";

    /// <summary><c>KF_FLAG_DONT_VERIFY</c>: the path as registered, without checking that the folder exists.</summary>
    private const uint KnownFolderDontVerify = 0x00004000;

    /// <summary>The pinned cloud folders, in Explorer's order (<see cref="CloudFolderRules.Order"/>). Empty when none, or on any error.</summary>
    public static IReadOnlyList<CloudFolderEntry> Enumerate()
    {
        var found = new List<CloudFolderEntry>();
        try
        {
            using var nameSpace = Registry.CurrentUser.OpenSubKey(NameSpaceKey);
            if (nameSpace is null)
            {
                return [];
            }

            foreach (string clsid in nameSpace.GetSubKeyNames())
            {
                if (Read(clsid) is { } entry)
                {
                    found.Add(entry);
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            AppLog.Warn("The pinned cloud folders could not be read.", ex);
        }

        return CloudFolderRules.Order(found);
    }

    private static CloudFolderEntry? Read(string clsid)
    {
        using var cls = Registry.CurrentUser.OpenSubKey(ClassesKey + clsid);
        if (cls is null || !IsPinned(cls.GetValue("System.IsPinnedToNameSpaceTree")))
        {
            return null;
        }

        string name = cls.GetValue(null) as string ?? "";
        int? sortOrder = cls.GetValue("SortOrderIndex") is int order ? order : null;

        using var bag = cls.OpenSubKey(@"Instance\InitPropertyBag");
        string? path = bag?.GetValue("TargetFolderPath", null, RegistryValueOptions.None) as string;
        if (string.IsNullOrWhiteSpace(path) && bag?.GetValue("TargetKnownFolder") is string known && Guid.TryParse(known, out var id))
        {
            path = KnownFolderPath(id);
        }

        return string.IsNullOrWhiteSpace(path) ? null : new CloudFolderEntry(clsid, name, path, sortOrder);
    }

    /// <summary>DWORD 1 (or a string "1", as some installers write it).</summary>
    private static bool IsPinned(object? value) => value switch
    {
        int i => i != 0,
        string s => s.Trim() == "1",
        _ => false,
    };

    private static string? KnownFolderPath(Guid id)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            int hr = SHGetKnownFolderPath(ref id, KnownFolderDontVerify, IntPtr.Zero, out buffer);
            return hr == 0 ? Marshal.PtrToStringUni(buffer) : null;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(buffer);
            }
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);
}
