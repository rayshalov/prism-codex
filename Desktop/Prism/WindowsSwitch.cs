using System.Diagnostics;

namespace Prism;

internal sealed record DesktopApp(string Executable, bool Store);
internal sealed record WindowsState(DesktopApp? Running, bool Cli);

internal interface IWindowsClient
{
    DesktopApp? Installed { get; }
    WindowsState Inspect();
    Task Quit(DesktopApp app);
    Task<bool> Open(DesktopApp app);
}

internal static class WindowsSwitch
{
    private const string Busy = "Codex ещё работает. Завершите задачи или подтвердите выход в Codex. Вход не изменён.";
    private const string CliBusy = "Завершите отдельные сеансы Codex CLI и интеграции редактора. Вход не изменён.";

    private static void EnsureIdle(WindowsState state)
    {
        if (state.Running != null) throw new PrismException(Busy);
        if (state.Cli) throw new PrismException(CliBusy);
    }

    // The store calls the guard again under its lock immediately before replacing auth.json.
    internal static async Task<string> Run(IWindowsClient client, Func<Action, Task> change, Action<string> status,
        int exitTimeoutMs = 25000, int cliTimeoutMs = 2400)
    {
        var before = client.Inspect();
        var app = before.Running ?? client.Installed;
        if (before.Running == null) EnsureIdle(before);
        try
        {
            if (before.Running != null)
            {
                status("Закрываю Codex…");
                await client.Quit(before.Running);
                var elapsed = Stopwatch.StartNew();
                while (client.Inspect().Running != null)
                {
                    if (elapsed.ElapsedMilliseconds >= exitTimeoutMs) throw new PrismException(Busy);
                    await Task.Delay(150);
                }
                // Give the desktop's own app-server time to exit. Never close terminal or editor processes.
                elapsed.Restart();
                while (client.Inspect().Cli && elapsed.ElapsedMilliseconds < cliTimeoutMs) await Task.Delay(150);
            }
            EnsureIdle(client.Inspect());
            status("Переключаю аккаунт…");
            await change(() => EnsureIdle(client.Inspect()));
        }
        catch
        {
            if (before.Running != null)
            {
                try { if (client.Inspect().Running == null) await client.Open(before.Running); }
                catch { /* Do not obscure a failed verification or rollback. */ }
            }
            throw;
        }

        if (app == null) return "Вход переключён. Можно пользоваться Codex CLI.";
        status("Открываю Codex…");
        try
        {
            if (await client.Open(app)) return "Вход переключён. Codex открыт.";
        }
        catch { /* The new login has already been verified. */ }
        return "Вход переключён. Откройте Codex вручную.";
    }
}
