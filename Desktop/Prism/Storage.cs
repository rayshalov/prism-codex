using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text.Json;

namespace Prism;

internal interface IProtection
{
    byte[] Seal(byte[] data);
    byte[] Open(byte[] data);
}

internal sealed class SystemProtection : IProtection
{
    // The Linux envelope stores a random key identifier, nonce, tag and ciphertext.
    // The key itself lives only in the desktop's Secret Service.
    private byte[]? key;
    private byte[]? keyId;

    public byte[] Seal(byte[] data)
    {
        if (OperatingSystem.IsWindows())
            return ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
        if (key == null)
        {
            var id = RandomNumberGenerator.GetBytes(16);
            var secret = RandomNumberGenerator.GetBytes(32);
            SecretTool(id, secret);
            keyId = id;
            key = secret;
        }
        byte[] output = new byte[44 + data.Length];
        keyId!.CopyTo(output, 0);
        RandomNumberGenerator.Fill(output.AsSpan(16, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(output.AsSpan(16, 12), data, output.AsSpan(44), output.AsSpan(28, 16));
        return output;
    }

    public byte[] Open(byte[] data)
    {
        if (OperatingSystem.IsWindows())
            return ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
        if (data.Length < 44) throw new CryptographicException();
        var id = data[..16];
        if (key == null || !id.AsSpan().SequenceEqual(keyId))
        {
            key = Convert.FromBase64String(SecretTool(id));
            keyId = id;
        }
        using var aes = new AesGcm(key, 16);
        var plain = new byte[data.Length - 44];
        aes.Decrypt(data.AsSpan(16, 12), data.AsSpan(44), data.AsSpan(28, 16), plain);
        return plain;
    }

    private static string SecretTool(byte[] id, byte[]? secret = null)
    {
        const string message = "Установите libsecret-tools и разблокируйте системную связку ключей Linux.";
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/secret-tool")) throw new PrismException(message);
        var info = new ProcessStartInfo("/usr/bin/secret-tool")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        info.ArgumentList.Add(secret == null ? "lookup" : "store");
        if (secret != null) info.ArgumentList.Add("--label=Prism Codex");
        info.ArgumentList.Add("prism-codex");
        info.ArgumentList.Add(Convert.ToHexString(id));
        using var proc = Process.Start(info) ?? throw new PrismException(message);
        var output = proc.StandardOutput.ReadToEndAsync();
        if (secret != null) proc.StandardInput.Write(Convert.ToBase64String(secret));
        proc.StandardInput.Close();
        if (!proc.WaitForExit(60000)) { proc.Kill(); throw new PrismException(message); }
        var result = output.GetAwaiter().GetResult().Trim();
        if (proc.ExitCode != 0 || (secret == null && result.Length == 0)) throw new PrismException(message);
        return result;
    }
}

internal static class Files
{
    internal const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    internal static void DirectoryFor(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, Private | UnixFileMode.UserExecute);
        Check(path);
    }

    internal static void Check(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new PrismException("Prism не работает с символическими ссылками в хранилище.");
    }

    internal static byte[]? Read(string path, int max = 262144)
    {
        try
        {
            Check(path);
            using var stream = File.OpenRead(path);
            if (stream.Length > max) throw new PrismException("Слишком большой файл профиля.");
            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
    }

    internal static FileStream CreatePrivate(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = Private
            });
        using var owner = WindowsIdentity.GetCurrent();
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(owner.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
            4096, FileOptions.None, acl);
    }

    internal static void Replace(string path, byte[]? expected, byte[]? data, int max = 262144)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".prism-{Guid.NewGuid():N}");
        try
        {
            if (data != null)
            {
                if (data.Length > max) throw new PrismException("Превышен размер хранилища.");
                using var stream = CreatePrivate(temp);
                stream.Write(data);
                stream.Flush(true);
            }
            var disk = Read(path, max);
            if (disk == null ? expected != null : expected == null || !disk.SequenceEqual(expected))
                throw new PrismException("Вход изменился во время операции. Обновите список.");
            if (data == null) File.Delete(path);
            else File.Move(temp, path, expected != null);
        }
        finally { File.Delete(temp); }
    }
}

internal sealed class Store(string home, string root, IProtection protection)
{
    private const int MaxVault = 16 * 1024 * 1024;
    private readonly string auth = Path.Combine(home, "auth.json");
    private readonly string vault = Path.Combine(root, "profiles.bin");
    private readonly object usageVaultGate = new();

    private FileStream Lock()
    {
        Files.DirectoryFor(root);
        Files.DirectoryFor(home);
        try { return File.Open(Path.Combine(root, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new PrismException("Хранилище занято другим экземпляром Prism."); }
    }

    private List<Session> Load(byte[]? bytes)
    {
        if (bytes == null) return [];
        var plain = protection.Open(bytes);
        try
        {
            var data = JsonSerializer.Deserialize<List<byte[]>>(plain) ?? throw new CryptographicException();
            return data.Select(Session.Parse).ToList();
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void Save(byte[]? original, List<Session> sessions)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(sessions.Select(s => s.Data));
        try { Files.Replace(vault, original, protection.Seal(plain), MaxVault); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void Register(Session session, bool fromCurrent = false)
    {
        var original = Files.Read(vault, MaxVault);
        var list = Load(original);
        if (fromCurrent && list.Any(saved => saved.IsNewerThan(session))) return;
        list.RemoveAll(s => s.Profile.Id == session.Profile.Id);
        list.Insert(0, session);
        Save(original, list);
    }

    internal async Task<Usage> WithSavedProfile(Session expected, Func<string, Task<Usage>> read)
    {
        var id = expected.Profile.Id;
        Files.DirectoryFor(root);
        using var guard = File.Open(Path.Combine(root, "usage-" + id + ".lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        void ValidateOrSave(Session? updated)
        {
            // Separate profiles use parallel RPCs but share one vault file.
            lock (usageVaultGate) ValidateOrSaveLocked(updated);
        }
        void ValidateOrSaveLocked(Session? updated)
        {
            using var lease = Lock();
            var data = Files.Read(vault, MaxVault);
            var profiles = Load(data);
            int index = profiles.FindIndex(item => item.Profile.Id == id);
            if (index < 0 || !profiles[index].Data.SequenceEqual(expected.Data) ||
                CurrentSession()?.Profile.Id == id)
                throw new PrismException("Вход изменился. Обновите список аккаунтов.");
            if (updated == null) return;
            if (updated.Profile.Id != id) throw new PrismException("Codex вернул другой аккаунт.");
            if (updated.Data.SequenceEqual(expected.Data)) return;
            profiles[index] = updated;
            Save(data, profiles);
        }

        ValidateOrSave(null);
        using var workspace = new TemporaryWorkspace(deferCleanup: true);
        var path = Path.Combine(workspace.Path, "auth.json");
        using (var stream = Files.CreatePrivate(path)) stream.Write(expected.Data);
        try
        {
            return await read(workspace.Path);
        }
        finally
        {
            try
            {
                if (Files.Read(path) is byte[] bytes) ValidateOrSave(Session.Parse(bytes));
            }
            finally { File.Delete(path); }
        }
    }

    internal DateTime AuthModified
    {
        get
        {
            try { return File.GetLastWriteTimeUtc(auth); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DateTime.MinValue; }
        }
    }

    internal (Session? Active, List<Session> Profiles, bool Unsupported) Snapshot() => ReadSnapshot(false);

    internal (Session? Active, List<Session> Profiles, bool Unsupported) RefreshSnapshot() => ReadSnapshot(true);

    private (Session? Active, List<Session> Profiles, bool Unsupported) ReadSnapshot(bool rememberKnown)
    {
        using var lease = Lock();
        var original = Files.Read(vault, MaxVault);
        var list = Load(original);
        var current = Files.Read(auth);
        if (current == null) return (null, list, false);
        Session active;
        try { active = Session.Parse(current); }
        catch (PrismException) { return (null, list, true); }
        // A browser login in Desktop can replace auth.json without Prism.Switch ever running.
        // Only update accounts the user already chose to save.
        var index = list.FindIndex(item => item.Profile.Id == active.Profile.Id);
        if (rememberKnown && index >= 0 && !list[index].Data.SequenceEqual(current) &&
            !list[index].IsNewerThan(active))
        {
            if (Files.Read(auth) is not byte[] check || !check.SequenceEqual(current))
                throw new PrismException("Вход в Codex изменился во время чтения. Обновите список.", temporary: true);
            list[index] = active;
            Save(original, list);
        }
        return (active, list, false);
    }

    internal void ExportProfiles(string[] ids, string path, string password)
    {
        if (!string.Equals(Path.GetExtension(path), ".prism", StringComparison.OrdinalIgnoreCase))
            throw new PrismException("Выберите файл с расширением .prism.");
        using var lease = Lock();
        var saved = Load(Files.Read(vault, MaxVault)).ToDictionary(s => s.Profile.Id);
        if (ids.Distinct().Count() != ids.Length || ids.Any(id => !saved.ContainsKey(id)))
            throw new PrismException("Список аккаунтов изменился. Обновите окно.");
        var current = CurrentSession();
        var sessions = ids.Select(id => current?.Profile.Id == id && !saved[id].IsNewerThan(current)
            ? current : saved[id]).ToArray();
        var encrypted = Transfer.Seal(sessions, password);
        Files.Replace(path, Files.Read(path, Transfer.MaxBytes), encrypted, Transfer.MaxBytes);
    }

    private Session? CurrentSession()
    {
        try { return Files.Read(auth) is byte[] data ? Session.Parse(data) : null; }
        catch (PrismException) { return null; }
    }

    internal (int Added, int Skipped) ImportProfiles(string path, string password)
    {
        var file = Files.Read(path, Transfer.MaxBytes) ?? throw new PrismException("Файл Prism не найден.");
        var incoming = Transfer.Open(file, password);
        using var lease = Lock();
        var original = Files.Read(vault, MaxVault);
        var saved = Load(original);
        var ids = saved.Select(s => s.Profile.Id).ToHashSet();
        var current = CurrentSession();
        var fresh = incoming.Where(s => !ids.Contains(s.Profile.Id))
            .Select(s => s.Profile.Id == current?.Profile.Id ? current : s).ToList();
        if (fresh.Count != 0) Save(original, [.. fresh, .. saved]);
        return (fresh.Count, incoming.Length - fresh.Count);
    }

    internal void Import(Session? session = null)
    {
        using var lease = Lock();
        Register(session ?? Session.Parse(Files.Read(auth) ?? throw new PrismException("Вход в Codex не найден.")),
            fromCurrent: session == null);
    }

    internal void Remove(string id)
    {
        using var lease = Lock();
        if (Files.Read(auth) is byte[] data && Session.Parse(data).Profile.Id == id)
            throw new PrismException("Нельзя удалить активный аккаунт.");
        var original = Files.Read(vault, MaxVault);
        var list = Load(original);
        if (list.RemoveAll(s => s.Profile.Id == id) != 1) throw new PrismException("Профиль не найден.");
        Save(original, list);
    }

    internal async Task Switch(string id, Func<Profile, Task> verify, Action? ensureIdle = null)
    {
        using var lease = Lock();
        var target = Load(Files.Read(vault, MaxVault)).SingleOrDefault(s => s.Profile.Id == id)
            ?? throw new PrismException("Профиль не найден.");
        var previous = Files.Read(auth);
        if (previous != null)
        {
            var current = Session.Parse(previous);
            if (current.Profile.Id == id) return;
            Register(current, fromCurrent: true);
        }
        ensureIdle?.Invoke();
        Files.Replace(auth, previous, target.Data);
        try
        {
            await verify(target.Profile);
            if (Files.Read(auth) is not byte[] after || Session.Parse(after).Profile.Id != id)
                throw new PrismException("Codex не подтвердил аккаунт.");
        }
        catch
        {
            try { Files.Replace(auth, target.Data, previous); }
            catch { throw new PrismException("Вход изменён извне. Проверьте текущий аккаунт в Codex."); }
            throw;
        }
    }
}
