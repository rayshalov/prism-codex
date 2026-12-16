using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Prism;

// v1 matches PrismCore.Transfer: authenticated version + salt, nonce, ciphertext, tag.
internal static class Transfer
{
    internal const int MaxBytes = 8 * 1024 * 1024;
    private static ReadOnlySpan<byte> Magic => "PRISM\u0001"u8;
    internal static ReadOnlySpan<byte> SyncMagic => "PRSY01"u8;
    private const int Header = 6 + 16, Start = Header + 12, Tag = 16;
    private const string Invalid = "Неверный пароль или повреждённый файл Prism.";
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private sealed record Tokens(string id_token, string access_token, string refresh_token, string? account_id);
    private sealed record Entry(Tokens tokens, string? last_refresh, string? auth_mode);

    private static byte[] Key(string password, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> magic)
    {
        var phrase = password.Normalize(NormalizationForm.FormC);
        var sync = magic.SequenceEqual(SyncMagic);
        if (string.IsNullOrWhiteSpace(phrase) || (!sync && phrase.EnumerateRunes().Count() < 12) ||
            Encoding.UTF8.GetByteCount(phrase) > 1024)
            throw new PrismException(sync ? "Введите непустой пароль синхронизации до 1024 байт." :
                "Нужен пароль от 12 символов, до 1024 байт.");
        return Rfc2898DeriveBytes.Pbkdf2(phrase, salt, 600_000, HashAlgorithmName.SHA256, 32);
    }

    internal static byte[] Seal(Session[] sessions, string password)
    {
        if (sessions.Length is < 1 or > 256) throw new PrismException("Можно перенести от 1 до 256 аккаунтов.");
        var plain = JsonSerializer.SerializeToUtf8Bytes(sessions.Select(s => JsonSerializer.Deserialize<Entry>(s.Data)));
        return Encrypt(plain, password, Magic, MaxBytes);
    }

    internal static byte[] Encrypt(byte[] plain, string password, ReadOnlySpan<byte> magic, int limit)
    {
        try
        {
            if (plain.Length + Start + Tag > limit) throw new PrismException("Превышен размер файла.");
            var header = RandomHeader(magic);
            var key = Key(password, header.AsSpan(magic.Length), magic);
            try { return Encrypt(plain, header, key); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static byte[] RandomHeader(ReadOnlySpan<byte> magic)
    {
        var header = new byte[Header];
        magic.CopyTo(header);
        RandomNumberGenerator.Fill(header.AsSpan(magic.Length));
        return header;
    }

    private static byte[] Encrypt(byte[] plain, byte[] header, byte[] key)
    {
        var file = new byte[Start + plain.Length + Tag];
        header.CopyTo(file, 0);
        RandomNumberGenerator.Fill(file.AsSpan(Header, 12));
        using var aes = new AesGcm(key, Tag);
        aes.Encrypt(file.AsSpan(Header, 12), plain, file.AsSpan(Start, plain.Length),
            file.AsSpan(file.Length - Tag), header);
        return file;
    }

    // One PBKDF2 per salt per pass, a fresh GCM nonce per chat write.
    internal sealed class ChatKeys(string password) : IDisposable
    {
        private static ReadOnlySpan<byte> ChatMagic => "PRCH02"u8;
        private readonly Dictionary<string, byte[]> keys = [];
        private byte[]? current;

        private byte[] Resolve(ReadOnlySpan<byte> header)
        {
            var id = Convert.ToHexString(header);
            if (keys.TryGetValue(id, out var cached)) return cached;
            if (keys.Count >= 32) throw new PrismException(Invalid);
            var key = Key(password, header[ChatMagic.Length..], SyncMagic);
            keys.Add(id, key);
            current = header.ToArray();
            return key;
        }

        internal byte[] Decrypt(byte[] file)
        {
            if (file.Length <= Start + Tag || !file.AsSpan().StartsWith(ChatMagic)) throw new PrismException(Invalid);
            return Transfer.Decrypt(file, Resolve(file.AsSpan(0, Header)));
        }

        internal byte[] Encrypt(byte[] plain)
        {
            var header = current ?? RandomHeader(ChatMagic);
            return Transfer.Encrypt(plain, header, Resolve(header));
        }

        public void Dispose()
        {
            foreach (var key in keys.Values) CryptographicOperations.ZeroMemory(key);
            keys.Clear();
        }
    }

    internal static Session[] Open(byte[] file, string password)
    {
        var plain = Decrypt(file, password, Magic, MaxBytes);
        try
        {
            var entries = JsonSerializer.Deserialize<Entry[]>(plain);
            if (entries is not { Length: > 0 and <= 256 }) throw new PrismException(Invalid);
            var sessions = entries.Select(e => Session.Parse(JsonSerializer.SerializeToUtf8Bytes(e, Options))).ToArray();
            if (sessions.DistinctBy(s => s.Profile.Id).Count() != sessions.Length) throw new PrismException(Invalid);
            return sessions;
        }
        catch (Exception ex) when (ex is JsonException or PrismException) { throw new PrismException(Invalid); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static byte[] Decrypt(byte[] file, string password, ReadOnlySpan<byte> magic, int limit)
    {
        if (file.Length <= Start + Tag || file.Length > limit || !file.AsSpan().StartsWith(magic))
            throw new PrismException(Invalid);
        var key = Key(password, file.AsSpan(magic.Length, 16), magic);
        try { return Decrypt(file, key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] Decrypt(byte[] file, byte[] key)
    {
        var plain = new byte[file.Length - Start - Tag];
        try
        {
            using var aes = new AesGcm(key, Tag);
            aes.Decrypt(file.AsSpan(Header, 12), file.AsSpan(Start, plain.Length),
                file.AsSpan(file.Length - Tag), plain, file.AsSpan(0, Header));
            return plain;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw new PrismException(Invalid);
        }
    }
}
