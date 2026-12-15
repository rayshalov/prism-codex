using Prism;

internal sealed class SwitchChecks : IWindowsClient
{
    private static readonly DesktopApp Gui = new("Codex.exe", true);
    public DesktopApp? Installed { get; set; } = Gui;
    private WindowsState state = new(Gui, true);
    private WindowsState closed = new(null, false);
    private readonly List<string> events = [];
    private bool launch = true;
    public WindowsState Inspect() => state;
    public Task Quit(DesktopApp target)
    {
        if (target != Gui) throw new Exception("wrong app");
        events.Add("quit");
        state = closed;
        return Task.CompletedTask;
    }
    public Task<bool> Open(DesktopApp target)
    {
        if (target != Gui) throw new Exception("wrong restart target");
        events.Add("open");
        return Task.FromResult(launch);
    }
    private Task<string> Start(bool fail = false, bool reopen = false) => WindowsSwitch.Run(this, guard =>
    {
        if (reopen) state = new(Gui, false);
        guard();
        events.Add("change");
        return fail ? throw new PrismException("test rollback") : Task.CompletedTask;
    }, _ => { }, 0, 0);

    internal static async Task Run(Action<bool, string> check, Func<Func<Task>, string, Task> reject)
    {
        var c = new SwitchChecks();
        await c.Start();
        check(c.events.SequenceEqual(["quit", "change", "open"]), "close desktop before switch and reopen after verification");
        c = new() { closed = new(Gui, true) };
        await reject(() => c.Start(), "quit timeout");
        check(c.events.SequenceEqual(["quit"]), "never switch or force quit when exit refused");
        c = new() { closed = new(null, true) };
        await reject(() => c.Start(), "CLI remains after desktop exits");
        check(c.events.SequenceEqual(["quit", "open"]), "restore desktop if CLI blocks switch");
        c = new() { state = new(null, true) };
        await reject(() => c.Start(), "independent CLI blocks switch");
        check(c.events.Count == 0, "standalone CLI never closed");
        c = new();
        await reject(() => c.Start(fail: true), "verification failed");
        check(c.events.SequenceEqual(["quit", "change", "open"]), "reopen after rollback");
        c = new();
        await reject(() => c.Start(reopen: true), "desktop reopened during switch");
        check(c.events.SequenceEqual(["quit"]), "no duplicate launch or write");
        c = new() { state = new(null, false) };
        await c.Start();
        check(c.events.SequenceEqual(["change", "open"]), "launch installed desktop after switch from closed state");
        c = new() { state = new(null, false), Installed = null };
        await c.Start();
        check(c.events.SequenceEqual(["change"]), "CLI-only machine never opens terminal");
        c = new() { launch = false };
        check((await c.Start()).Contains("вручную") && c.events.Count == 3, "launch failure preserves verified switch");
    }
}
