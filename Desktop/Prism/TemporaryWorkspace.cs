namespace Prism;

// Own only the per-operation directory. Never traverse junctions or symlinks.
internal sealed class TemporaryWorkspace : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("Prism-");
    internal string Path => root.FullName;

    public void Dispose()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (OperatingSystem.IsWindows()) ClearReadOnly(root);
                root.Delete(recursive: true);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 3)
                    throw new PrismException("Windows не удалось очистить временную папку Prism. Закройте программы, использующие её, и повторите попытку.");
                Thread.Sleep(60 << attempt);
            }
        }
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
