using System.IO;
using FolderDeck.Core.Infrastructure;
using FolderDeck.Core.Listing;

namespace FolderDeck.Shell;

/// <summary>
/// The temporary folders zip entries are extracted into for the preview and for opening them
/// (<see cref="ArchiveExtractor"/>, <c>%TEMP%\FolderDeck\zip-&lt;16 hex&gt;\</c>). A folder not used for a
/// day is deleted, at the start and then at most every 10 minutes after an extraction; only folders
/// named by <see cref="ArchiveExtractor.IsTempFolderName"/> are touched, and a file still open in
/// another app is left for the next sweep.
/// </summary>
internal static class ArchiveTempFiles
{
    private static readonly TimeSpan LeftOverAge = TimeSpan.FromDays(1);
    private const long SweepIntervalMs = 10 * 60 * 1000;

    private static long _lastSweep = long.MinValue;

    public static string Root => Path.Combine(Path.GetTempPath(), "FolderDeck");

    /// <summary>Starts a sweep on the thread pool unless one ran in the last 10 minutes. Never throws.</summary>
    public static void SweepSoon()
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastSweep);
        if (last != long.MinValue && now - last < SweepIntervalMs)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastSweep, now, last) == last)
        {
            _ = Task.Run(Sweep);
        }
    }

    private static void Sweep()
    {
        try
        {
            if (!Directory.Exists(Root))
            {
                return;
            }

            DateTime cutoff = DateTime.UtcNow - LeftOverAge;
            foreach (string dir in Directory.EnumerateDirectories(Root))
            {
                if (ArchiveExtractor.IsTempFolderName(Path.GetFileName(dir)) && Directory.GetLastWriteTimeUtc(dir) < cutoff)
                {
                    TryDelete(dir);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Info($"Zip: the temporary folders could not be listed ({ex.Message}).");
        }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal); // extracted files are read-only
            }

            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Info($"Zip: a temporary folder stays for now ({ex.Message}).");
        }
    }
}
