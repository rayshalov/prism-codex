namespace Prism;

// Own only the per-operation directory. Never traverse junctions or symlinks.
internal sealed class TemporaryWorkspace(bool deferCleanup = false) : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("Prism-");
    internal string Path => root.FullName;

    public void Dispose()
    {
        if (TryDelete()) return;
        // A plugin download can outlive app-server on Windows. The temporary
        // directory for a read-only query must not determine its result.
        if (deferCleanup)
        {
            Cleanup = RetryAsync();
            return;
        }
        for (int attempt = 0; attempt < 5; attempt++)
        {
            Thread.Sleep(60 << attempt);
            if (TryDelete()) return;
        }
        throw new PrismException("Не удалось очистить временную папку Prism. Закройте программы, использующие её, и повторите попытку.");
    }

    internal Task Cleanup { get; private set; } = Task.CompletedTask;

    private async Task RetryAsync()
    {
        foreach (var delay in new[] { 100, 250, 500, 1000, 2000, 4000, 8000, 15000 })
        {
            await Task.Delay(delay).ConfigureAwait(false);
            if (TryDelete()) return;
        }
        System.Diagnostics.Trace.TraceWarning("Prism temporary workspace still busy after cleanup retries.");
    }

    private bool TryDelete()
    {
        try
        {
            if (OperatingSystem.IsWindows()) ClearReadOnly(root);
            root.Delete(recursive: true);
            return true;
        }
        catch (DirectoryNotFoundException) { return !Directory.Exists(root.FullName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void ClearReadOnly(DirectoryInfo folder)
    {
        folder.Refresh();
        if (!folder.Exists || (folder.Attributes & FileAttributes.ReparsePoint) != 0) return;
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if (entry is DirectoryInfo child) ClearReadOnly(child);
            else if (entry is FileInfo { IsReadOnly: true } file) file.IsReadOnly = false;
        }
    }
}
