using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace Prism;

internal sealed record LoginBrowser(string Key, string Label, string? Executable)
{
    internal static readonly LoginBrowser SystemDefault = new("default", "Браузер по умолчанию", null);

    internal static List<LoginBrowser> Installed()
    {
        var choices = new List<LoginBrowser> { SystemDefault };
        if (!OperatingSystem.IsWindows()) return choices;
        foreach (var (key, label, file) in new[]
        {
            ("chrome", "Google Chrome", "chrome.exe"),
            ("firefox", "Mozilla Firefox", "firefox.exe"),
            ("edge", "Microsoft Edge", "msedge.exe")
        })
        {
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                try
                {
                    using var entry = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + file);
                    var path = (entry?.GetValue(null) as string)?.Trim().Trim('"');
                    if (path == null || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
                        !file.Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) continue;
                    choices.Add(new(key, label, path));
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        return choices;
    }

    // Codex.Login has already checked the scheme, origin and port.
    internal ProcessStartInfo StartInfo(Uri uri)
    {
        if (Executable == null) return new(uri.AbsoluteUri) { UseShellExecute = true };
        return new(Executable) { UseShellExecute = false, ArgumentList = { uri.AbsoluteUri } };
    }

    internal void Open(Uri uri)
    {
        try { Process.Start(StartInfo(uri))?.Dispose(); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            throw new PrismException("Не удалось открыть браузер. Выберите другой через «⋯» или «Добавить».");
        }
    }
}

// Only account hashes and browser keys are persisted. Never launch a path from preferences.
internal sealed class BrowserPreferences(string directory)
{
    private readonly string path = Path.Combine(directory, "login-browsers.json");

    private static Dictionary<string, string> Read(byte[]? data)
    {
        if (data == null) return [];
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(data) ?? []; }
        catch (JsonException) { return []; }
    }

    internal LoginBrowser? Choice(string? account, IEnumerable<LoginBrowser> installed)
    {
        if (account == null) return null;
        try
        {
            var key = Read(Files.Read(path)).GetValueOrDefault(account);
            return installed.FirstOrDefault(b => b.Key == key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PrismException) { return null; }
    }

    internal bool Save(string account, LoginBrowser? browser)
    {
        try
        {
            Files.DirectoryFor(directory);
            var original = Files.Read(path);
            var values = Read(original);
            if (browser == null)
            {
                if (!values.Remove(account)) return true;
            }
            else values[account] = browser.Key;
            Files.Replace(path, original, values.Count == 0 ? null : JsonSerializer.SerializeToUtf8Bytes(values));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PrismException) { return false; }
    }
}
