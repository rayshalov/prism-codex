using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Prism;

[SupportedOSPlatform("windows")]
internal sealed class WindowsClient : IWindowsClient
{
    private readonly DesktopApp[] apps;
    private readonly int session;
    private static readonly string[] Names = ["Codex", "ChatGPT", "codex-cli", "codexcli"];

    public DesktopApp? Installed => apps.FirstOrDefault();

    internal WindowsClient(DesktopApp[]? installations = null)
    {
        using var self = Process.GetCurrentProcess();
        session = self.SessionId;
        apps = installations ?? Discover().ToArray();
    }

    internal static IEnumerable<DesktopApp> Discover()
    {
        var roots = RuntimeLocator.WindowsFolders(WindowsPackages.Locations(),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        foreach (var (folder, store) in roots)
        {
            // ChatGPT.exe is also the name of a separate product. Only target a Codex installation.
            if (!store && !HasCodexResources(folder)) continue;
            // Windows can allow package activation but deny direct file inspection.
            var found = false;
            foreach (var name in new[] { "Codex.exe", "ChatGPT.exe" })
            {
                var gui = Path.Combine(folder, name);
                if (!File.Exists(gui)) continue;
                found = true;
                yield return new(gui, store);
            }
            if (store && !found) yield return new(Path.Combine(folder, "ChatGPT.exe"), true);
        }
    }

    private static bool HasCodexResources(string folder)
    {
        var resources = Path.Combine(folder, "resources");
        return File.Exists(Path.Combine(resources, "app.asar")) &&
            new[] { "", "codex-cli", "bin" }.Any(sub => File.Exists(Path.Combine(resources, sub, "codex.exe")));
    }

    private DesktopApp? Identify(Process process)
    {
        var exe = process.MainModule?.FileName;
        if (exe == null) return null;
        var match = apps.FirstOrDefault(a => a.Store
            ? string.Equals(Path.GetDirectoryName(a.Executable), Path.GetDirectoryName(exe), StringComparison.OrdinalIgnoreCase)
            : string.Equals(a.Executable, exe, StringComparison.OrdinalIgnoreCase));
        if (match != null) return match;
        // A running unpackaged installation may be outside Program Files.
        return Path.GetDirectoryName(exe) is string folder && HasCodexResources(folder) ? new(exe, false) : null;
    }

    private void Visit(Action<Process, DesktopApp?> visit)
    {
        foreach (var name in Names)
        {
            var processes = Process.GetProcessesByName(name);
            try
            {
                foreach (var process in processes)
                {
                    try
                    {
                        if (process.SessionId != session || process.HasExited) continue;
                        var app = name is "Codex" or "ChatGPT" ? Identify(process) : null;
                        if (app != null || name != "ChatGPT") visit(process, app);
                    }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    catch (Win32Exception)
                    {
                        // An elevated process cannot be safely identified or closed.
                        throw new PrismException("Не удалось проверить процессы Codex. Запустите Prism и Codex с одинаковыми правами.");
                    }
                }
            }
            finally { foreach (var p in processes) p.Dispose(); }
        }
    }

    public WindowsState Inspect()
    {
        DesktopApp? running = null;
        bool cli = false;
        Visit((_, app) =>
        {
            if (app != null && running != null && app != running)
                throw new PrismException("Открыто несколько версий Codex. Оставьте одну и повторите переключение.");
            running ??= app;
            cli |= app == null;
        });
        return new(running, cli);
    }

    private (int Pid, nint Window)? FindWindow(DesktopApp app)
    {
        (int, nint)? result = null;
        Visit((p, target) =>
        {
            if (target == app && result == null && p.MainWindowHandle != 0)
                result = (p.Id, p.MainWindowHandle);
        });
        return result;
    }

    public async Task Quit(DesktopApp app)
    {
        var window = FindWindow(app);
        if (window == null && Inspect().Running == app)
        {
            // Re-activating a single-instance Electron app brings it back from the tray.
            Launch(app);
            for (int i = 0; i < 30 && window == null; i++)
            {
                await Task.Delay(150);
                window = FindWindow(app);
            }
        }
        if (window == null)
        {
            if (Inspect().Running == null) return;
            throw new PrismException("Не удалось открыть окно Codex из трея. Вход не изменён.");
        }
        var (pid, handle) = window.Value;
        if (IsIconic(handle)) ShowWindowAsync(handle, 9); // SW_RESTORE
        SetForegroundWindow(handle);
        for (int i = 0; i < 12; i++)
        {
            await Task.Delay(50);
            if (!OwnedBy(handle, pid)) return;
            if (GetForegroundWindow() != handle || !IsWindowEnabled(handle) || ModifiersDown()) continue;
            // Codex supports Ctrl+Q for a full exit. Closing the window alone may leave the tray running.
            Input[] keys = [Key(0x11), Key(0x51), Key(0x51, true), Key(0x11, true)];
            if (GetForegroundWindow() == handle && OwnedBy(handle, pid) &&
                SendInput((uint)keys.Length, keys, Marshal.SizeOf<Input>()) != 0) return;
            break;
        }
        // No foreground permission: request a normal close only on the identified window.
        if (OwnedBy(handle, pid) && IsWindowEnabled(handle)) PostMessageW(handle, 0x0010, 0, 0);
    }

    private static bool OwnedBy(nint window, int pid) =>
        GetWindowThreadProcessId(window, out var owner) != 0 && owner == pid;
    private static bool ModifiersDown() =>
        new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C, 0x51 }.Any(key => GetAsyncKeyState(key) < 0);

    private static void Launch(DesktopApp app)
    {
        ProcessStartInfo info;
        if (app.Store)
        {
            info = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
            info.ArgumentList.Add(@"shell:AppsFolder\" + WindowsPackages.Family + "!App");
        }
        else
        {
            info = new(app.Executable) { WorkingDirectory = Path.GetDirectoryName(app.Executable)! };
            info.Environment["CODEX_HOME"] = Paths.Home;
        }
        info.UseShellExecute = false;
        using var process = Process.Start(info);
    }

    public async Task<bool> Open(DesktopApp app)
    {
        if (Inspect().Running == null) Launch(app);
        for (int i = 0; i < 50; i++)
        {
            await Task.Delay(200);
            if (FindWindow(app) != null) return true;
        }
        return false;
    }

    // The INPUT union must also fit a MOUSEINPUT, even for keyboard events.
    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputData Data; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public ushort Vk;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(24)] public nuint Padding;
    }
    private static Input Key(ushort code, bool up = false) =>
        new() { Type = 1, Data = new() { Vk = code, Flags = up ? 2u : 0u } };

    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint window, uint message, nuint wparam, nint lparam);
}
