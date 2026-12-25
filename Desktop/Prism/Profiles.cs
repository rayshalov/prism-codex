using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Prism;

internal sealed class RenewalRequired() : PrismException("Codex запросил обновление доступа к лимитам.");

internal sealed class LoginRequired(string reason) : PrismException(reason + " Войдите заново через Prism.")
{
    internal static LoginRequired? FromMessage(string message)
    {
        bool Has(string text) => message.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (!Has("refresh token") && !Has("refresh_token_")) return null;
        if (Has("revoked") || Has("refresh_token_invalidated")) return new("Codex отозвал сессию.");
        if (Has("already used") || Has("refresh_token_reused")) return new("Этот ключ обновления уже использован.");
        if (Has("expired")) return new("Срок действия сессии истёк.");
        return Has("sign in again") ? new("Codex не может продлить сессию.") : null;
    }
}

internal class PrismException(string message, bool temporary = false) : Exception(message)
{
    internal bool Temporary { get; } = temporary;
}

internal static class Json
{
    internal static string? Text(this JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    internal static double? Number(this JsonNode? node)
        => node is JsonValue v && v.TryGetValue<double>(out var n) && double.IsFinite(n) ? n : null;
}

internal record Profile(string Id, string Workspace, string Name, string? Email, string? Plan);
internal sealed class Session
{
    internal required Profile Profile { get; init; }
    internal required byte[] Data { get; init; }
    internal required string Access { get; init; }
    internal DateTimeOffset? RefreshedAt { get; private init; }

    // The browser login in Prism and the running Codex can renew independently.
    // Compare times only within the same account. File modification times change on switch.
    internal bool IsNewerThan(Session other) =>
        Profile.Id == other.Profile.Id && RefreshedAt is { } time && time > other.RefreshedAt;

    internal static Session Parse(byte[] bytes)
    {
        const string unsupported = "Нужен вход в ChatGPT через Codex. Текущий файл входа сохранён без изменений.";
        try
        {
            if (bytes.Length > 262144) throw new PrismException(unsupported);
            var auth = JsonNode.Parse(bytes) as JsonObject;
            if (auth?["tokens"] is not JsonObject tokens || (auth.ContainsKey("auth_mode") && auth["auth_mode"].Text() != "chatgpt")
                || tokens["access_token"].Text() is not string access || tokens["refresh_token"].Text() is null
                || tokens["id_token"].Text()?.Split('.') is not [_, var payload, _])
                throw new PrismException(unsupported);
            var json = Convert.FromBase64String(payload.Replace('-', '+').Replace('_', '/')
                .PadRight((payload.Length + 3) / 4 * 4, '='));
            var claims = JsonNode.Parse(json) ?? throw new PrismException(unsupported);
            var account = claims["https://api.openai.com/auth"];
            var workspace = account?["chatgpt_account_id"].Text() ?? tokens["account_id"].Text();
            var email = claims["email"].Text();
            var principal = account?["chatgpt_user_id"].Text() ?? claims["sub"].Text() ?? email?.ToLowerInvariant();
            if (principal == null || workspace == null || (tokens["account_id"].Text() is string id && id != workspace))
                throw new PrismException(unsupported);
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(workspace + "\0" + principal)));
            var name = claims["name"].Text() ?? email?.Split('@')[0] ?? "Аккаунт Codex";
            DateTimeOffset? refreshed = null;
            if (auth["last_refresh"] is JsonValue timestamp && timestamp.TryGetValue<DateTimeOffset>(out var date))
                refreshed = date;
            else if (claims["iat"].Number() is double issued && issued is > 0 and <= 253402300799)
                refreshed = DateTimeOffset.FromUnixTimeSeconds((long)issued);
            return new Session
            {
                Profile = new(hash, workspace, name, email, account?["chatgpt_plan_type"].Text()),
                Access = access,
                RefreshedAt = refreshed,
                Data = bytes
            };
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            throw new PrismException(unsupported);
        }
    }
}

internal record Limit(double Remaining, DateTimeOffset? Reset, DateTimeOffset? CachedAt = null);
internal record Usage(Limit? Hours, Limit? Week, string? Plan, bool Stale = false)
{
    internal static Usage Parse(JsonNode result)
    {
        var legacy = result["rateLimits"];
        if (legacy?["limitId"].Text() is not (null or "codex")) legacy = null;
        var bucket = result["rateLimitsByLimitId"]?["codex"] ?? legacy;
        if (bucket == null) throw new PrismException("Codex не вернул лимиты.", temporary: true);
        Limit? hours = null, week = null;
        foreach (var key in new[] { "primary", "secondary" })
        {
            if (bucket[key] is not JsonObject window || window["usedPercent"].Number() is not double used || used < 0) continue;
            var seconds = window["resetsAt"].Number();
            var limit = new Limit(Math.Max(0, 100 - used), seconds is > 0 and < 253402300800
                ? DateTimeOffset.FromUnixTimeSeconds((long)seconds.Value) : null);
            switch (window["windowDurationMins"].Number() ?? window["durationMinutes"].Number())
            {
                case 300: hours ??= limit; break;
                case 10080: week ??= limit; break;
            }
        }
        static string? Plan(JsonNode? item) => item?["planType"].Text()?.Trim().ToLowerInvariant() switch
        { "unknown" => null, var name => name };
        return new(hours, week, Plan(bucket) ?? Plan(legacy));
    }
}
