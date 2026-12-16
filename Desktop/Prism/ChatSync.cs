using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Prism;

internal sealed record SyncReport(int Sent, int Added, int Extended, int Conflicts, int Pending)
{
    internal string Summary => Pending > 0
        ? $"Отправлено — {Sent}. Ожидают импорта — {Pending}. Закройте Codex и повторите синхронизацию."
        : $"Отправлено — {Sent} · новых — {Added} · продолжений — {Extended} · расхождений — {Conflicts}";
}

internal sealed partial class Codex
{
    private sealed record Replica(string Root, string? Path = null, byte[]? Digest = null, int Size = 0)
    {
        internal static Replica Record(string root, string path)
        {
            var bytes = Files.Read(path, 192 * 1024 * 1024) ?? throw new PrismException(SyncError);
            return new(root, path, SHA256.HashData(bytes), bytes.Length);
        }
    }
    private sealed record SyncIndex(string Device, Dictionary<string, Replica> Replicas);
    private const int IndexLimit = 8 * 1024 * 1024;
    private const string SyncError = "Проверьте папку синхронизации, доступ к файлам и пароль.";
    private static string DeviceLabel(string platform, string id) => platform + " " + id[..4].ToUpperInvariant();
    private static bool Covers(Chat a, Chat b) => a.Root == b.Root && a.Messages.Count >= b.Messages.Count &&
        a.Messages.Take(b.Messages.Count).SequenceEqual(b.Messages);

    // Data in this directory is encrypted. Use a normal temporary file because
    // virtual drives do not always support setting a custom Windows ACL.
    private static byte[] ReadSnapshot(string path)
    {
        if (new FileInfo(path).LinkTarget != null) throw new PrismException(SyncError);
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > HistoryLimit) throw new PrismException(SyncError);
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    private static void Publish(string path, byte[]? previous, byte[] bytes)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".prism-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            if (previous != null && !ReadSnapshot(path).SequenceEqual(previous)) throw new PrismException(SyncError);
            File.Move(temp, path, previous != null);
        }
        finally { File.Delete(temp); }
    }

    private static string ChatFile(string device, Chat chat)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(device + "/" + chat.Id.ToLowerInvariant()));
        return "prism-" + Convert.ToHexStringLower(digest) + ".prismchat";
    }

    private static Archive DecodeSnapshot(byte[] plain)
    {
        var a = DecodeArchive(plain);
        if (!Guid.TryParseExact(a.Device, "D", out _) || a.Platform is not ("Mac" or "Windows" or "Linux") ||
            a.Projects.Count != 0 || a.Chats.Any(c => c.Cwd != "" || c.Project != "" ||
                c.Messages.FirstOrDefault()?.Role != "user" || c.Messages.Any(m => m.Text.Length == 0) ||
                !Guid.TryParseExact(c.Root, "D", out var root) || root.ToString() != c.Root))
            throw new PrismException(SyncError);
        return a;
    }

    // Only extend files created here, and only while every byte matches our
    // last write. An edited or native chat gets an independent continuation.
    private byte[]? Unchanged(string id, Replica replica)
    {
        if (replica.Path is not string path || replica.Digest == null || !File.Exists(path)) return null;
        var sessions = Path.GetFullPath(Path.Combine(home, "sessions"));
        if (!Path.GetFullPath(path).StartsWith(sessions + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            !path.EndsWith("-" + id + ".jsonl", StringComparison.Ordinal)) return null;
        for (var dir = Path.GetDirectoryName(path); dir != null && dir != sessions; dir = Path.GetDirectoryName(dir))
            Files.Check(dir);
        Files.Check(sessions);
        var bytes = Files.Read(path, 192 * 1024 * 1024);
        if (bytes == null || replica.Size <= 0 || bytes.Length < replica.Size || bytes[^1] != 10 ||
            !SHA256.HashData(bytes.AsSpan(0, replica.Size)).SequenceEqual(replica.Digest)) return null;
        // A resume can record settings without changing the visible conversation.
        foreach (var range in bytes.AsSpan(replica.Size).Split((byte)10))
        {
            var line = bytes.AsMemory(replica.Size)[range];
            if (line.Length == 0) continue;
            try
            {
                using var item = JsonDocument.Parse(line);
                var row = item.RootElement;
                if (!row.TryGetProperty("type", out var type) || type.GetString() != "event_msg" ||
                    !row.TryGetProperty("payload", out var payload) || !payload.TryGetProperty("type", out var kind) ||
                    kind.GetString() != "thread_settings_applied") return null;
            }
            catch (JsonException) { return null; }
        }
        return bytes;
    }

    internal async Task<SyncReport> SyncChats(string folder, string workspace, string password, Func<bool> canImport, CancellationToken token)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var localHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
        if (!Directory.Exists(folder) || !Directory.Exists(workspace) ||
            (folder + Path.DirectorySeparatorChar).StartsWith(localHome + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new PrismException(SyncError);
        Files.DirectoryFor(home);
        using var lease = File.Open(Path.Combine(home, ".prism-sync.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var state = Path.Combine(home, ".prism-sync.json");
        var disk = Files.Read(state, IndexLimit);
        var index = disk == null ? new SyncIndex(Guid.NewGuid().ToString(), []) :
            JsonSerializer.Deserialize<SyncIndex>(disk, ArchiveJson) ?? throw new PrismException(SyncError);
        if (!Guid.TryParseExact(index.Device, "D", out _)) throw new PrismException(SyncError);
        void Save()
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(index, ArchiveJson);
            Files.Replace(state, disk, bytes, IndexLimit);
            disk = bytes;
        }

        var platform = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "Mac" : "Linux";
        var here = DeviceLabel(platform, index.Device);
        // Read old snapshots as baselines. Authenticate all files before writing.
        using var keys = new Transfer.ChatKeys(password);
        var previous = new Dictionary<string, byte[]>();
        var published = new Dictionary<string, List<Chat>>();
        List<Chat> Family(Chat chat)
        {
            if (!published.TryGetValue(chat.Root!, out var chats)) published[chat.Root!] = chats = [];
            return chats;
        }
        var incoming = new List<(Chat Chat, string Origin)>();
        var paths = Directory.EnumerateFiles(folder, "prism-*")
            .Where(p => Path.GetExtension(p) is ".prismsync" or ".prismchat").Order(StringComparer.Ordinal).ToList();
        var legacyCount = paths.Count(p => Path.GetExtension(p) == ".prismsync");
        var count = paths.Count - legacyCount;
        if (legacyCount > 32 || count > 16384) throw new PrismException(SyncError);
        long total = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            var data = ReadSnapshot(path);
            if ((total += data.Length) > 256 * 1024 * 1024) throw new PrismException(SyncError);
            var legacy = Path.GetExtension(path) == ".prismsync";
            var snapshot = DecodeSnapshot(legacy ? Transfer.Decrypt(data, password, Transfer.SyncMagic, HistoryLimit)
                : keys.Decrypt(data));
            if (!legacy)
            {
                var name = Path.GetFileName(path);
                if (snapshot.Chats.Count != 1 || name != ChatFile(snapshot.Device!, snapshot.Chats[0]))
                    throw new PrismException(SyncError);
                if (snapshot.Device == index.Device) previous[name] = data;
            }
            var origin = DeviceLabel(snapshot.Platform!, snapshot.Device!);
            foreach (var chat in snapshot.Chats)
            {
                Family(chat).Add(chat);
                if (snapshot.Device != index.Device) incoming.Add((chat, origin));
            }
        }

        var local = await CollectHistory(new HistoryScope.All(), (_, _) => { }, token);
        var known = local.Chats.Select(c => c with
        {
            Id = c.Id.ToLowerInvariant(),
            Root = index.Replicas.GetValueOrDefault(c.Id.ToLowerInvariant())?.Root ?? c.Id.ToLowerInvariant(),
            Cwd = "",
            Project = ""
        }).ToList();
        if (disk == null) Save();
        int sent = 0;
        // A replica with a different local ID, title or timestamp is still the
        // same conversation. Only send new heads, longest first.
        foreach (var chat in known.OrderByDescending(c => c.Messages.Count))
        {
            token.ThrowIfCancellationRequested();
            if (chat.Messages.FirstOrDefault()?.Role != "user" || Family(chat).Any(c => Covers(c, chat))) continue;
            var name = ChatFile(index.Device, chat);
            var packet = new Archive(1, [], [chat], index.Device, platform);
            var plain = JsonSerializer.SerializeToUtf8Bytes(packet, ArchiveJson);
            try
            {
                if (plain.Length > 64 * 1024 * 1024) throw new PrismException(SyncError);
                var bytes = keys.Encrypt(plain);
                var old = previous.GetValueOrDefault(name);
                total += bytes.Length - (old?.Length ?? 0);
                if (old == null) count++;
                if (count > 16384 || total > 256 * 1024 * 1024) throw new PrismException(SyncError);
                Publish(Path.Combine(folder, name), old, bytes);
                Family(chat).Add(chat);
                sent++;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }

        var changes = new List<(Chat Chat, string? Project)>();
        var renames = new Dictionary<string, string>();
        var origins = new Dictionary<string, string>();
        int added = 0, extended = 0, conflicts = 0, pending = 0;
        var idle = canImport();
        var lastCheck = System.Diagnostics.Stopwatch.StartNew();
        foreach (var (remote, origin) in incoming.OrderByDescending(row => row.Chat.Messages.Count))
        {
            token.ThrowIfCancellationRequested();
            var family = known.Where(c => c.Root == remote.Root).ToList();
            if (family.Any(c => Covers(c, remote))) continue;
            if (idle && lastCheck.Elapsed.TotalSeconds > 1) { idle = canImport(); lastCheck.Restart(); }
            if (!idle) { pending++; known.Add(remote); continue; }
            var heads = family.Where(branch => !family.Any(c => c.Messages.Count > branch.Messages.Count && Covers(c, branch))).ToList();
            var prefix = heads.Where(c => Covers(remote, c)).MaxBy(c => c.Messages.Count);
            var conflict = family.Count != 0 && prefix == null;
            var baseTitle = remote.Title.Split(" · Prism [", 2)[0];
            var title = family.Count == 0 ? remote.Title : $"{baseTitle} · Prism [{origin}]";
            var parent = local.Chats.FirstOrDefault(c => c.Id == (prefix ?? family.FirstOrDefault())?.Id);
            var id = family.Count == 0 && known.All(c => c.Id != remote.Root) ? remote.Root! : Guid.NewGuid().ToString();
            var chat = remote with { Id = id, Title = title };
            if (prefix != null && !prefix.Archived && !remote.Archived && remote.Messages[prefix.Messages.Count].Role == "user" &&
                index.Replicas.TryGetValue(prefix.Id, out var replica) && Unchanged(prefix.Id, replica) is byte[] expected)
            {
                var tail = prefix with { Updated = remote.Updated, Messages = remote.Messages.Skip(prefix.Messages.Count).ToList() };
                var path = InstallChat(home, tail, workspace, replica.Path, expected);
                index.Replicas[prefix.Id] = Replica.Record(replica.Root, path);
                Save();
                extended++;
                known.Remove(prefix);
                known.Add(prefix with { Messages = remote.Messages, Updated = remote.Updated });
            }
            else
            {
                var cwd = parent != null && Path.IsPathFullyQualified(parent.Cwd) && Directory.Exists(parent.Cwd) ? parent.Cwd : workspace;
                index.Replicas[id] = new(remote.Root!);
                Save();
                var path = InstallChat(home, chat, cwd);
                index.Replicas[id] = Replica.Record(remote.Root!, path);
                Save();
                changes.Add((chat, parent?.Project));
                if (conflict)
                {
                    conflicts++;
                    foreach (var branch in heads.Where(c => !c.Title.Contains(" · Prism [")))
                        renames[branch.Id] = $"{branch.Title} · Prism [{origins.GetValueOrDefault(branch.Id, here)}]";
                }
                else if (prefix != null) extended++;
                else added++;
                origins[id] = origin;
                known.Add(chat);
            }
        }
        if (changes.Count > 0)
        {
            using var rpc = Start(home, null, token);
            rpc.History = true;
            await rpc.Initialize(true);
            foreach (var (chat, project) in changes)
            {
                var result = await rpc.Request("thread/read", new { threadId = chat.Id });
                if (result["thread"]?["id"].Text() != chat.Id) throw new PrismException(ReadError);
                if (!string.IsNullOrEmpty(project))
                    await rpc.Request("thread/metadata/update", new { threadId = chat.Id, projectId = project });
                await rpc.Request("thread/name/set", new { threadId = chat.Id, name = chat.Title });
                if (chat.Archived) await rpc.Request("thread/archive", new { threadId = chat.Id });
            }
            foreach (var (threadId, name) in renames)
                await rpc.Request("thread/name/set", new { threadId, name });
        }
        return new(sent, added, extended, conflicts, pending);
    }
}
