using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Prism;

internal sealed partial class Codex
{
    internal async Task<string> ImportHistory(string path, string password, Func<string, string, Task<string?>> choose,
        Action<int, int> progress, CancellationToken token)
    {
        var archive = ReadHistory(path, password);
        using var rpc = Start(home, null, token);
        rpc.History = true;
        await rpc.Initialize(true);
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var archived in new[] { false, true })
            await foreach (var row in Pages(rpc, "thread/list", ThreadFilter(archived, false), token))
                existing.Add(row["id"].Text() ?? throw new PrismException(ReadError));
        var projectIds = new Dictionary<string, string>();
        var local = new Dictionary<string, string[]>();
        await foreach (var row in Pages(rpc, "project/list", new() { ["limit"] = 50 }, token))
        {
            var id = row["id"].Text() ?? throw new PrismException(ReadError);
            projectIds[id] = id;
            local[id] = Roots(row);
            if (row["metadata"]?["prismSource"].Text() is string origin) projectIds[origin] = id;
        }
        // Never treat a path in an archive as a local destination.
        var folders = new Dictionary<string, string>();
        foreach (var project in archive.Projects)
        {
            for (int i = 0; i < project.Roots.Length; i++)
            {
                var root = project.Roots[i];
                if (folders.ContainsKey(root)) continue;
                if (projectIds.TryGetValue(project.Id, out var localId) && local[localId].Length > i &&
                    Directory.Exists(local[localId][i])) folders[root] = local[localId][i];
                else folders[root] = await choose(project.Name, root) ?? throw new OperationCanceledException();
            }
        }
        var fresh = archive.Chats.Where(c => !existing.Contains(c.Id) && c.Messages.Any(m => m.Role == "user" && m.Text.Length > 0)).ToList();
        string? fallback = null;
        var destinations = new Dictionary<string, (string Cwd, string? Project)>();
        foreach (var chat in fresh)
        {
            var match = archive.Projects.FirstOrDefault(p => p.Id == chat.Project);
            var original = (match?.Roots ?? folders.Keys.ToArray()).OrderByDescending(s => s.Length).FirstOrDefault(root =>
                chat.Cwd == root || chat.Cwd.Replace('\\', '/').StartsWith(root.Replace('\\', '/') + "/", StringComparison.Ordinal));
            var source = original ?? match?.Roots.FirstOrDefault();
            var target = source != null ? LocalFolder(folders[source], source == original ? chat.Cwd[source.Length..] : "")
                : fallback ??= await choose("Чаты без рабочей папки", "") ?? throw new OperationCanceledException();
            destinations[chat.Id] = (target, match?.Id ?? archive.Projects.FirstOrDefault(p => p.Roots.Contains(original))?.Id);
        }
        var created = 0;
        token.ThrowIfCancellationRequested();
        try
        {
            foreach (var project in archive.Projects.Where(p => !projectIds.ContainsKey(p.Id)))
            {
                var response = await rpc.Request("project/create", new
                {
                    name = project.Name,
                    idempotencyKey = "prism-" + project.Id,
                    roots = project.Roots.Select(r => new { path = folders[r] }).ToArray(),
                    metadata = new { prismSource = project.Id }
                });
                projectIds[project.Id] = response["project"]?["id"].Text() ?? throw new PrismException(ReadError);
                created++;
            }
            int n = 0;
            foreach (var chat in fresh)
            {
                progress(++n, fresh.Count);
                var (cwd, project) = destinations[chat.Id];
                var threadId = chat.Id.ToLowerInvariant();
                InstallChat(home, chat, cwd);
                var read = await rpc.Request("thread/read", new { threadId });
                if (read["thread"]?["id"].Text() != threadId) throw new PrismException(ReadError);
                if (project != null) await rpc.Request("thread/metadata/update", new { threadId, projectId = projectIds[project] });
                if (!string.IsNullOrWhiteSpace(chat.Title)) await rpc.Request("thread/name/set", new { threadId, name = chat.Title.Trim() });
                if (chat.Archived) await rpc.Request("thread/archive", new { threadId });
            }
            return $"Добавлено чатов — {fresh.Count}, проектов — {created}. Пропущено — {archive.Chats.Count - fresh.Count}. Перезапустите Codex.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw new PrismException("Импорт прерван. Часть истории могла сохраниться. Проверьте список в Codex."); }
    }

    private static string LocalFolder(string root, string relative)
    {
        var path = root;
        foreach (var part in relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or ".." || part.Contains(':') || part.EndsWith(' ') || part.EndsWith('.') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) != -1) return root;
            path = Path.Combine(path, part);
            if (!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return root;
        }
        return path;
    }

    // Create a new text-only rollout. Indexing and changes to project membership go through Codex.
    private static string InstallChat(string home, Chat chat, string cwd, string? extendPath = null, byte[]? previous = null)
    {
        var id = chat.Id.ToLowerInvariant();
        var date = chat.Updated == 0 ? DateTimeOffset.UtcNow : DateTimeOffset.FromUnixTimeSeconds(chat.Updated);
        var timestamp = date.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var dir = home;
        foreach (var component in new[] { "sessions", timestamp[..4], timestamp[5..7], timestamp[8..10] })
        {
            dir = Path.Combine(dir, component);
            Files.DirectoryFor(dir);
        }
        var path = extendPath ?? Path.Combine(dir, $"rollout-{timestamp[..19].Replace(':', '-')}-{id}.jsonl");
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".prism-{Guid.NewGuid():N}");
        try
        {
            using (var file = Files.CreatePrivate(temp))
            {
                void Line(string type, object payload)
                {
                    JsonSerializer.Serialize(file, new { timestamp, type, payload }, ArchiveJson);
                    file.WriteByte(10);
                }
                if (previous != null) file.Write(previous);
                else Line("session_meta", new
                {
                    id,
                    cwd,
                    timestamp,
                    originator = "prism_switch",
                    source = "vscode",
                    cli_version = "0.0.0",
                    model_provider = "openai",
                    history_mode = "legacy"
                });
                string? turnId = null;
                void Finish() { if (turnId != null) Line("event_msg", new { type = "task_complete", turn_id = turnId }); }
                foreach (var msg in chat.Messages)
                {
                    var user = msg.Role == "user";
                    if (user)
                    {
                        Finish();
                        turnId = Guid.NewGuid().ToString();
                        Line("event_msg", new { type = "task_started", turn_id = turnId, collaboration_mode_kind = "default" });
                    }
                    if (turnId == null) continue;
                    Line("response_item", new
                    {
                        type = "message",
                        role = msg.Role,
                        content = new[] { new { type = user ? "input_text" : "output_text", text = msg.Text } }
                    });
                    if (user) Line("event_msg", new
                    {
                        type = "user_message",
                        message = msg.Text,
                        images = Array.Empty<string>(),
                        local_images = Array.Empty<string>(),
                        text_elements = Array.Empty<string>()
                    });
                    else Line("event_msg", new { type = "agent_message", message = msg.Text, phase = "final_answer" });
                }
                Finish();
                file.Flush(true);
            }
            if (previous != null && Files.Read(path, 192 * 1024 * 1024)?.SequenceEqual(previous) != true)
                throw new PrismException("Чат изменился во время синхронизации. Повторите попытку.");
            File.Move(temp, path, previous != null);
            return path;
        }
        finally { File.Delete(temp); }
    }
}
