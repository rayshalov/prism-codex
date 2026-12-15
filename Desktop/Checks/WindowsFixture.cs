#if WINDOWS
using System.Diagnostics;
using Prism;
using System.Windows.Forms;

internal static class WindowsFixture
{
    // A real native test window; never launch a user's Codex or access their account.
    internal static void Show()
    {
        var thread = new System.Threading.Thread(() =>
        {
            using var form = new Form { Text = "Prism desktop fixture", KeyPreview = true };
            form.KeyDown += (_, e) =>
            {
                if (e.Control && e.KeyCode == Keys.Q) form.Close();
            };
            using var lifetime = new System.Windows.Forms.Timer { Interval = 60000 };
            lifetime.Tick += (_, _) => form.Close();
            lifetime.Start();
            Application.Run(form);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    internal static async Task CheckSwitch()
    {
        var dir = Directory.CreateTempSubdirectory("prism-gui-fixture-").FullName;
        var app = new DesktopApp(Path.Combine(dir,"Codex.exe"),false);
        var client = new WindowsClient([app]);
        // Never act on a workstation with other Codex processes.
        if (client.Inspect() != new WindowsState(null,false)) throw new Exception("Expected clean runner");
        try
        {
            foreach(var file in Directory.EnumerateFiles(AppContext.BaseDirectory))
                File.Copy(file,Path.Combine(dir,Path.GetFileName(file)));
            File.Copy(Environment.ProcessPath!,app.Executable);
            File.WriteAllText(Path.Combine(dir,".fixture"),"");
            if (!await client.Open(app)) throw new Exception("Test window did not appear");
            var changed = false;
            var result = await WindowsSwitch.Run(client, guard =>
            {
                guard();
                changed = true;
                return Task.CompletedTask;
            }, Console.WriteLine);
            if (!changed || client.Inspect().Running != app || !result.Contains("Codex открыт"))
                throw new Exception("Test desktop not restored");
            Console.WriteLine("PASS Windows window exited, changed only when idle and reopened");
            _ = WindowsClient.Discover().ToList();
        }
        finally
        {
            foreach(var process in Process.GetProcessesByName("Codex"))
                using(process)
                {
                    if(process.MainModule?.FileName!=app.Executable) continue;
                    process.CloseMainWindow();
                    if(!process.WaitForExit(5000)) throw new Exception("Test window is still running");
                }
            Directory.Delete(dir,true);
        }
    }
}
#endif
