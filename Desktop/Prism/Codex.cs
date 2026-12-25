using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Prism;

internal sealed partial class Codex(string home, Func<IEnumerable<CodexBinary>>? locate = null)
{
    private volatile string? source;
    internal string? Source => source;

    private Rpc Start(string directory, string? mode, CancellationToken token)
    {
        var found = false;
        foreach (var bin in (locate ?? RuntimeLocator.Find)())
        {
            found = true;
            try
            {
                var rpc = new Rpc(bin.Path, directory, mode, token);
                source = bin.Desktop ? "Codex Desktop" : "Codex CLI";
                return rpc;
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // A Store binary may be present but inaccessible. Only retry process creation.
            }
        }
        source = null;
        throw new PrismException(found
            ? "Не удалось запустить Codex. Проверьте права на запуск Desktop или CLI."
            : "Установите Codex Desktop или добавьте Codex CLI в PATH.");
    }

    private async Task<T> Run<T>(string? mode, Func<Rpc, Task<T>> action, CancellationToken token, bool requireFile = true)
    {
        using var workspace = mode == null ? null : new TemporaryWorkspace(deferCleanup: true);
        var directory = workspace?.Path ?? home;
        using var rpc = Start(directory, mode, token);
        await rpc.Initialize(mode == "ephemeral");
        if (mode == null && requireFile)
        {
            var config = await rpc.Request("config/read", new { includeLayers = false });
            if (config["config"]?["cli_auth_credentials_store"].Text() != "file")
                throw new PrismException("Для переключения нужен файловый режим Codex (file). Настройки не изменены.");
        }
        return await action(rpc);
    }

    internal Task Check() => Run(null, _ => Task.FromResult(true), default);

    // When no file exists, let Codex read its own login. Never export a keyring session.
    internal Task<(Profile? Profile, Usage? Limits, string? Issue)> ReadCurrent(CancellationToken token) =>
        Run<(Profile?, Usage?, string?)>(null, async rpc =>
        {
            var account = (await rpc.Request("account/read", new { refreshToken = false }))["account"];
            if (account?["type"].Text() != "chatgpt") return (null, null, null);
            var email = account["email"].Text();
            var workspace = account["accountId"].Text() ?? account["chatgptAccountId"].Text();
            var profile = new Profile("current", workspace ?? "", email?.Split('@')[0] ?? "Аккаунт Codex",
                email, account["planType"].Text());
            try
            {
                var result = await rpc.Request("account/rateLimits/read", new { });
                if (workspace != null && result["accountId"].Text() is string id && workspace != id)
                    return (profile, null, "Лимиты другого аккаунта.");
                return (profile, Usage.Parse(result), null);
            }
            catch (PrismException error) when (!error.Temporary) { return (profile, null, error.Message); }
        }, token, requireFile: false);

    internal Task Verify(Profile expected) => Run(null, async rpc =>
    {
        var account = (await rpc.Request("account/read", new { refreshToken = false }))["account"];
        var workspace = account?["accountId"].Text() ?? account?["chatgptAccountId"].Text();
        if (account?["type"].Text() != "chatgpt" ||
            (expected.Email != null && !string.Equals(expected.Email, account["email"].Text(), StringComparison.OrdinalIgnoreCase)) ||
            (workspace != null && expected.Workspace != workspace))
            throw new PrismException("Codex не подтвердил выбранный аккаунт.");
        return true;
    }, default);

    internal Task<Session> Login(CancellationToken token, Action<Uri>? open = null) => Run("file", async rpc =>
    {
        var result = await rpc.Request("account/login/start", new { type = "chatgpt" });
        if (!Uri.TryCreate(result["authUrl"].Text(), UriKind.Absolute, out var url)
            || url.Scheme != "https" || url.Port != 443 || url.UserInfo.Length != 0
            || url.Host is not ("auth.openai.com" or "auth0.openai.com" or "chatgpt.com"))
            throw new PrismException("Codex не вернул допустимый адрес входа.");
        if (open != null) open(url);
        else Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        var completed = await rpc.LoginComplete();
        if (completed["success"]?.GetValue<bool>() != true ||
            completed["loginId"].Text() != result["loginId"].Text() ||
            Files.Read(Path.Combine(rpc.Directory, "auth.json")) is not byte[] data)
            throw new PrismException("Вход не завершён.");
        return Session.Parse(data);
    }, token);

    internal Task<Usage> ActiveLimits(Profile expected, CancellationToken token) =>
        Run(null, rpc => ReadProfileLimits(rpc, expected, false), token);

    internal async Task<Usage> SavedLimits(Store store, Session session, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return await Limits(session, token); }
        catch (RenewalRequired) { } // Only attempt renewal after an explicit authorization failure.
        token.ThrowIfCancellationRequested();
        return await store.WithSavedProfile(session, async directory =>
        {
            using var rpc = Start(directory, "file", token);
            await rpc.Initialize(false);
            try { return await ReadProfileLimits(rpc, session.Profile, false); }
            catch (RenewalRequired)
            {
                return await ReadProfileLimits(rpc, session.Profile, true);
            }
        });
    }

    private async Task<Usage> ReadProfileLimits(Rpc rpc, Profile expected, bool renew)
    {
        Session CheckCurrent()
        {
            if (Files.Read(Path.Combine(rpc.Directory, "auth.json")) is not byte[] data)
                throw new PrismException("Аккаунт Codex изменился. Обновите список.");
            var current = Session.Parse(data);
            if (current.Profile.Id != expected.Id || (expected.Email != null &&
                !string.Equals(expected.Email, current.Profile.Email, StringComparison.OrdinalIgnoreCase)))
                throw new PrismException("Аккаунт Codex изменился. Обновите список.");
            return current;
        }

        CheckCurrent();
        JsonNode? account;
        try { account = (await rpc.Request("account/read", new { refreshToken = renew }))["account"]; }
        catch (ServiceUnavailable) when (!renew)
        {
            // Metadata can fail independently. Bind the read-only request to this exact session.
            var usage = await Limits(CheckCurrent(), rpc.Cancellation);
            CheckCurrent();
            return usage;
        }
        var workspace = account?["accountId"].Text() ?? account?["chatgptAccountId"].Text();
        if (account?["type"].Text() != "chatgpt" ||
            (expected.Email != null && !string.Equals(expected.Email, account["email"].Text(), StringComparison.OrdinalIgnoreCase)) ||
            (workspace != null && workspace != expected.Workspace))
            throw new PrismException("Codex не подтвердил текущий аккаунт.");

        var result = await rpc.Request("account/rateLimits/read", new { });
        CheckCurrent();
        if (result["accountId"].Text() is string accountId && accountId != expected.Workspace)
            throw new PrismException("Лимиты другого аккаунта.");
        return Usage.Parse(result);
    }

    internal Task<Usage> Limits(Session session, CancellationToken token) => Run("ephemeral", async rpc =>
    {
        var login = await rpc.Request("account/login/start", new
        {
            type = "chatgptAuthTokens",
            accessToken = session.Access,
            chatgptAccountId = session.Profile.Workspace,
            chatgptPlanType = session.Profile.Plan
        });
        if (login["type"].Text() != "chatgptAuthTokens") throw new PrismException("Ошибка чтения лимитов.");
        var result = await rpc.Request("account/rateLimits/read", new { });
        if (result["accountId"].Text() is string account && account != session.Profile.Workspace)
            throw new PrismException("Лимиты другого аккаунта.");
        return Usage.Parse(result);
    }, token);
}

internal sealed class ServiceUnavailable() : PrismException("Сервис Codex временно недоступен.", temporary: true);

internal sealed class Rpc : IDisposable
{
    private readonly Process process;
    private readonly CancellationToken token;
    internal CancellationToken Cancellation => token;
    internal bool History { get; set; }
    private int sequence;
    private JsonNode? loginComplete;
    internal string Directory { get; }

    internal Rpc(string executable, string directory, string? mode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        this.token = token;
        Directory = directory;
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetPathRoot(directory)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var key in new[] { "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN",
                     "CODEX_AUTH_TOKEN", "OPENAI_BASE_URL", "OPENAI_CHATGPT_TOKEN" })
            info.Environment.Remove(key);
        info.Environment["CODEX_HOME"] = directory;
        if (mode != null)
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add($"cli_auth_credentials_store=\"{mode}\"");
        }
        info.ArgumentList.Add("app-server");
        info.ArgumentList.Add("--listen");
        info.ArgumentList.Add("stdio://");
        process = Process.Start(info) ?? throw new PrismException("Codex не запустился.");
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    internal async Task Initialize(bool experimental)
    {
        await Request("initialize", new
        {
            clientInfo = new { name = "prism_switch", version = "1.11.0" },
            capabilities = new { experimentalApi = experimental }
        });
        await Send(new { method = "initialized" });
    }

    private Task Send(object message) => process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message));

    internal async Task<JsonNode> Request(string method, object parameters)
    {
        var id = ++sequence;
        await Send(new { id, method, @params = parameters });
        return await Receive(id);
    }

    internal Task<JsonNode> LoginComplete() => loginComplete == null ? Receive(null) : Task.FromResult(loginComplete);

    private async Task<JsonNode> Receive(int? id)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(id == null ? 600 : History ? 90 : 20));
        try
        {
            while (await process.StandardOutput.ReadLineAsync(deadline.Token) is string line)
            {
                if (line.Length > (History ? 32 * 1024 * 1024 : 2_000_000)) break;
                if (JsonNode.Parse(line) is not JsonObject node) continue;
                var method = node["method"].Text();
                if (method == "account/chatgptAuthTokens/refresh")
                    throw new RenewalRequired();
                if (method == "account/login/completed")
                {
                    loginComplete = node["params"];
                    if (id == null && loginComplete != null) return loginComplete;
                }
                if (id != null && method == null && node["id"].Number() == id)
                {
                    if (node["result"] is JsonNode result) return result;
                    var message = node["error"]?["message"].Text() ?? "";
                    var details = node["error"]?["data"] as JsonObject;
                    var status = details?["status"].Number() ?? node["error"]?["code"].Number();
                    var http = System.Text.RegularExpressions.Regex.Match(message, @"(?i)\b(?:HTTP(?:/\d\.\d)?|status(?: code)?)[: ]+(\d{3})\b|^(\d{3})\b");
                    if (http.Success) status = int.Parse(http.Value[^3..]);
                    if (status is 429)
                        throw new PrismException("Слишком частые запросы (429). Повторите позже.");
                    if (status is 403)
                        throw new PrismException("Codex ограничил доступ (403).");
                    if (status is 500 or 502 or 503 or 504)
                        throw new ServiceUnavailable();
                    if (LoginRequired.FromMessage(message) is { } problem) throw problem;
                    if (status is 401 || (status is null or < 0 && message.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)))
                        throw new RenewalRequired();
                    throw new PrismException("Codex отклонил запрос. Проверьте версию Codex и вход.");
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new PrismException("Превышено время ожидания Codex.", temporary: true);
        }
        throw new PrismException("Codex завершился без ответа.", temporary: true);
    }

    public void Dispose()
    {
        try
        {
            try { process.StandardInput.Close(); } catch (IOException) { }
            if (!process.WaitForExit(700))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                process.WaitForExit(3000);
            }
        }
        finally { process.Dispose(); }
    }
}
