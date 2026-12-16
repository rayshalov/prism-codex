using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Prism;

internal abstract record HistoryScope
{
    internal sealed record All : HistoryScope;
    internal sealed record Current : HistoryScope;
    internal sealed record Selected(IReadOnlySet<string> Ids) : HistoryScope;
}

internal sealed record HistoryChoice(string Id, string Title, string? Project, bool Archived, long Updated);

internal sealed partial class Codex
{
    private const int HistoryLimit = 65 * 1024 * 1024;
    private static readonly JsonSerializerOptions ArchiveJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private sealed record Project(string Id, string Name, string[] Roots);
    private sealed record Message(string Role, string Text);
    private sealed record Chat(string Id, string Title, string Cwd, string Project, long Updated,
        bool Archived, List<Message> Messages, string? Root = null);
    private sealed record Archive(int Version, List<Project> Projects, List<Chat> Chats, string? Device = null, string? Platform = null);
    private const string ReadError = "Не удалось прочитать всю историю. Обновите Codex и повторите экспорт.";

    private static async IAsyncEnumerable<JsonNode> Pages(Rpc rpc, string method, JsonObject parameters,
        [EnumeratorCancellation] CancellationToken token)
    {
        var cursors = new HashSet<string>();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var page = await rpc.Request(method, parameters);
            if (page["data"] is not JsonArray rows) throw new PrismException(ReadError);
            foreach (var row in rows) yield return row ?? throw new PrismException(ReadError);
            if (page["nextCursor"].Text() is not string cursor) yield break;
            if (!cursors.Add(cursor)) throw new PrismException(ReadError);
            parameters["cursor"] = cursor;
        }
    }

    private static JsonObject ThreadFilter(bool archived, bool scoped) => new()
    {
        ["limit"] = 40,
        ["modelProviders"] = new JsonArray(),
        ["archived"] = archived,
        ["currentAccountOnly"] = scoped
    };

    private static Message? Visible(JsonNode item)
    {
        if (item["type"].Text() == "agentMessage" && item["text"].Text() is string agent)
            return new("assistant", agent);
        if (item["type"].Text() != "userMessage" || item["content"] is not JsonArray content) return null;
        var text = string.Join("\n", content.Select(part => part?["type"].Text() switch
        {
            "text" => part?["text"].Text(),
            "image" or "localImage" or "imageRef" => "[Изображение]",
            _ => null
        }).OfType<string>());
        return text.Length == 0 ? null : new("user", text);
    }

    private static string[] Roots(JsonNode row) => (row["roots"] as JsonArray ?? [])
        .Select(root => root?["path"].Text()).OfType<string>().ToArray();

    private sealed record Catalog(List<Project> Projects, List<Chat> Chats, HashSet<string> Paginated,
        List<HistoryChoice> Choices);

    private static async Task<Catalog> LoadCatalog(Rpc rpc, HistoryScope scope, CancellationToken token)
    {
        const string changed = "Проверьте выбор чатов. Список мог измениться.";
        var selected = (scope as HistoryScope.Selected)?.Ids;
        if (selected is { Count: 0 }) throw new PrismException(changed);
        var projects = new List<Project>();
        var chats = new List<Chat>();
        var paginated = new HashSet<string>();
        var ids = new HashSet<string>();
        await foreach (var row in Pages(rpc, "project/list", new() { ["limit"] = 50 }, token))
            projects.Add(new(row["id"].Text() ?? throw new PrismException(ReadError),
                row["name"].Text() ?? throw new PrismException(ReadError), Roots(row)));
        foreach (var archived in new[] { false, true })
        {
            await foreach (var row in Pages(rpc, "thread/list", ThreadFilter(archived, scope is HistoryScope.Current), token))
            {
                var id = row["id"].Text() ?? throw new PrismException(ReadError);
                if (selected?.Contains(id) == false || !ids.Add(id)) continue;
                if (row["historyMode"].Text() == "paginated") paginated.Add(id);
                var title = row["name"].Text() ?? string.Concat((row["preview"].Text() ?? "Без названия").EnumerateRunes().Take(100));
                chats.Add(new(id, title, row["cwd"].Text() ?? "", row["projectId"].Text() ?? "",
                    row["updatedAt"]?.GetValue<long>() ?? 0, archived, []));
            }
        }
        if (selected != null && !ids.SetEquals(selected)) throw new PrismException(changed);
        var related = new HashSet<string>();
        var choices = new List<HistoryChoice>();
        var roots = projects.SelectMany(p => p.Roots.Select(r => (Root: r.Replace('\\', '/'), Project: p)))
            .Where(x => x.Root.Length != 0).OrderByDescending(x => x.Root.Length).ToArray();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var chat in chats)
        {
            var cwd = chat.Cwd.Replace('\\', '/');
            var project = chat.Project.Length != 0 ? projects.FirstOrDefault(p => p.Id == chat.Project) :
                roots.FirstOrDefault(x => cwd.Equals(x.Root, comparison) || cwd.StartsWith(x.Root + "/", comparison)).Project;
            if (project != null) related.Add(project.Id);
            choices.Add(new(chat.Id, chat.Title, project?.Name, chat.Archived, chat.Updated));
        }
        if (scope is not HistoryScope.All) projects.RemoveAll(p => !related.Contains(p.Id));
        return new(projects, chats, paginated, choices);
    }

    internal async Task<List<HistoryChoice>> HistoryChoices(CancellationToken token)
    {
        using var rpc = Start(home, null, token);
        rpc.History = true;
        await rpc.Initialize(true);
        return (await LoadCatalog(rpc, new HistoryScope.All(), token)).Choices;
    }

    internal async Task<string> ExportHistory(string path, string password, Action<int, int> progress, CancellationToken token, HistoryScope? scope = null)
    {
        if (!path.EndsWith(".prismhistory", StringComparison.OrdinalIgnoreCase)) throw new PrismException("Нужен файл .prismhistory.");
        var previous = Files.Read(path, HistoryLimit);
        var archive = await CollectHistory(scope ?? new HistoryScope.All(), progress, token);
        var projects = archive.Projects;
        var chats = archive.Chats;
        if (chats.Count == 0 && projects.Count == 0) throw new PrismException("Codex не вернул локальных чатов и проектов.");
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Archive(1, projects, chats), ArchiveJson);
        var encrypted = Transfer.Encrypt(plain, password, "PRHST\u0001"u8, 64 * 1024 * 1024 + 50);
        token.ThrowIfCancellationRequested();
        Files.Replace(path, previous, encrypted, HistoryLimit);
        return $"История зашифрована. Чатов — {chats.Count}, проектов — {projects.Count}, без текста — {chats.Count(c => c.Messages.Count == 0)}.";
    }

    private async Task<Archive> CollectHistory(HistoryScope scope, Action<int, int> progress, CancellationToken token)
    {
        using var rpc = Start(home, null, token);
        rpc.History = true;
        await rpc.Initialize(true);
        var (projects, chats, paginated, _) = await LoadCatalog(rpc, scope, token);
        long bytes = 0;
        int n = 0;
        foreach (var chat in chats)
        {
            progress(++n, chats.Count);
            void Append(JsonNode? item)
            {
                if (item == null) throw new PrismException(ReadError);
                if (Visible(item) is not Message msg) return;
                bytes += Encoding.UTF8.GetByteCount(msg.Text);
                if (bytes > 64 * 1024 * 1024) throw new PrismException("Объём текстовой истории превышает 64 МБ.");
                chat.Messages.Add(msg);
            }
            if (paginated.Contains(chat.Id))
            {
                await foreach (var entry in Pages(rpc, "thread/items/list", new()
                {
                    ["threadId"] = chat.Id,
                    ["sortDirection"] = "asc",
                    ["limit"] = 48,
                    ["deferImages"] = true,
                    ["deferOutput"] = new JsonObject { ["commandExecution"] = true, ["mcpToolCall"] = true }
                }, token)) Append(entry["item"]);
            }
            if (chat.Messages.Count == 0)
            {
                await foreach (var turn in Pages(rpc, "thread/turns/list", new()
                {
                    ["threadId"] = chat.Id,
                    ["sortDirection"] = "asc",
                    ["limit"] = 2,
                    ["itemsView"] = "full",
                    ["deferImages"] = true
                }, token))
                    foreach (var item in turn["items"] as JsonArray ?? throw new PrismException(ReadError)) Append(item);
            }
        }
        token.ThrowIfCancellationRequested();
        return new(1, projects, chats);
    }

    private static Archive ReadHistory(string path, string password)
    {
        var data = Files.Read(path, HistoryLimit) ?? throw new PrismException("Файл не найден.");
        return DecodeArchive(Transfer.Decrypt(data, password, "PRHST\u0001"u8, HistoryLimit));
    }

    private static Archive DecodeArchive(byte[] plain)
    {
        const string invalid = "Неверный формат истории Prism.";
        try
        {
            var a = JsonSerializer.Deserialize<Archive>(plain, ArchiveJson);
            if (a is not { Version: 1, Projects: not null, Chats: not null } ||
                a.Projects.Any(p => p == null || string.IsNullOrEmpty(p.Id) || string.IsNullOrEmpty(p.Name)
                    || p.Roots == null || p.Roots.Any(string.IsNullOrEmpty)) ||
                a.Projects.DistinctBy(p => p.Id).Count() != a.Projects.Count ||
                a.Chats.Any(c => c == null || !Guid.TryParseExact(c.Id, "D", out _) || c.Id.Length != 36 ||
                    c.Title == null || c.Cwd == null || c.Project == null || c.Updated is < 0 or > 253402300799 ||
                    c.Messages == null || c.Messages.Any(m => m == null || m.Text == null || m.Role is not ("user" or "assistant"))) ||
                a.Chats.DistinctBy(c => c.Id, StringComparer.OrdinalIgnoreCase).Count() != a.Chats.Count)
                throw new PrismException(invalid);
            return a;
        }
        catch (JsonException) { throw new PrismException(invalid); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
