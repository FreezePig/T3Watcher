using System.IO;

namespace T3Watcher;

internal sealed class LocalThemeWatcher(Action changed, string? directory = null) : IDisposable
{
    private readonly string path = directory ?? LocalTheme.StorageDirectory;
    private readonly object gate = new();
    private readonly Timer notification = new(_ => changed(), null, Timeout.Infinite, Timeout.Infinite);
    private FileSystemWatcher? watcher;
    private bool restart;
    private bool disposed;

    public void EnsureWatching()
    {
        lock (gate)
        {
            if (disposed) return;
            bool directoryExists = Directory.Exists(path);
            if (watcher is not null && !restart && directoryExists) return;

            watcher?.Dispose();
            watcher = null;
            restart = false;
            if (!directoryExists) return;

            FileSystemWatcher? candidate = null;
            try
            {
                candidate = new FileSystemWatcher(path)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                candidate.Changed += FileChanged;
                candidate.Created += FileChanged;
                candidate.Deleted += FileChanged;
                candidate.Renamed += FileRenamed;
                candidate.Error += WatchFailed;
                candidate.EnableRaisingEvents = true;
                watcher = candidate;
            }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
            {
                // The fallback read retries monitoring if the directory goes away or is unavailable.
                candidate?.Dispose();
            }
        }
    }

    private void FileChanged(object sender, FileSystemEventArgs args)
    {
        if (IsDatabaseFile(args.Name)) ScheduleRead(sender);
    }

    private void FileRenamed(object sender, RenamedEventArgs args)
    {
        if (IsDatabaseFile(args.Name) || IsDatabaseFile(args.OldName)) ScheduleRead(sender);
    }

    private void WatchFailed(object sender, ErrorEventArgs args) => ScheduleRead(sender, watchFailed: true);

    private void ScheduleRead(object sender, bool watchFailed = false)
    {
        lock (gate)
        {
            if (!ReferenceEquals(sender, watcher)) return;
            restart |= watchFailed;
            // Let the current batch finish and collapse duplicate events for its log and manifest.
            notification.Change(150, Timeout.Infinite);
        }
    }

    private static bool IsDatabaseFile(string? name) => name is not null &&
        (name == "CURRENT" || name.StartsWith("MANIFEST-", StringComparison.Ordinal) ||
         Path.GetExtension(name) is ".log" or ".ldb" or ".sst");

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            watcher?.Dispose();
            watcher = null;
            notification.Dispose();
        }
    }
}
