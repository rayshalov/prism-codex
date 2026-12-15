using System.Runtime.InteropServices;
using System.Text;

namespace Prism;

internal sealed record CodexBinary(string Path, bool Desktop);

internal static class RuntimeLocator
{
    internal static IEnumerable<CodexBinary> Find()
    {
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        IEnumerable<string> desktop;
        if (OperatingSystem.IsWindows())
        {
            desktop = WindowsDesktop(WindowsPackages.Locations(),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        }
        else if (OperatingSystem.IsMacOS())
        {
            desktop = new[] { "/Applications", Path.Combine(user, "Applications") }
                .SelectMany(root => new[] { "ChatGPT.app", "Codex.app" }
                    .SelectMany(app => Resources(Path.Combine(root, app, "Contents", "Resources"), false, mac: true)));
        }
        else
        {
            desktop = LinuxDesktop(["/opt", "/usr/lib", "/usr/local/lib", Path.Combine(user, ".local", "opt"),
                Path.Combine(user, ".local", "share")]);
        }
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).AsEnumerable();
        // Graphical launches can inherit a shorter PATH than a terminal.
        paths = OperatingSystem.IsWindows()
            ? paths.Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"))
            : paths.Concat([Path.Combine(user, ".local", "bin"), "/usr/local/bin", "/usr/bin"]);
        return Candidates(desktop, paths, OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("PRISM_CODEX_BIN"));
    }

    internal static IEnumerable<CodexBinary> Candidates(IEnumerable<string> desktop, IEnumerable<string> paths,
        bool windows, string? custom = null)
    {
        var seen = new HashSet<string>(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var file in desktop)
            if (Path.IsPathFullyQualified(file) && seen.Add(file) && File.Exists(file)) yield return new(file, true);

        if (!string.IsNullOrEmpty(custom))
        {
            if (!Path.IsPathFullyQualified(custom) || !File.Exists(custom))
                throw new PrismException("Проверьте полный путь PRISM_CODEX_BIN.");
            if (seen.Add(custom)) yield return new(custom, false);
            yield break;
        }

        foreach (var item in paths)
        {
            var dir = item.Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            // Codex.exe in the Electron application directory is the GUI, not the server.
            if (File.Exists(Path.Combine(dir, "resources", "app.asar"))) continue;
            var path = Path.Combine(dir, windows ? "codex.exe" : "codex");
            if (seen.Add(path) && File.Exists(path)) yield return new(path, false);
            if (!windows) continue;
            // npm creates a .cmd shim. Start its native binary without invoking a shell.
            var package = Path.Combine(dir, "node_modules", "@openai", "codex");
            var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
            var target = (arch == "arm64" ? "aarch64" : "x86_64") + "-pc-windows-msvc";
            foreach (var candidate in new[] { package, Path.Combine(package, "node_modules", "@openai", "codex-win32-" + arch),
                         Path.Combine(dir, "node_modules", "@openai", "codex-win32-" + arch) })
            {
                foreach (var subdirectory in new[] { "bin", "codex" })
                {
                    var native = Path.Combine(candidate, "vendor", target, subdirectory, "codex.exe");
                    if (seen.Add(native) && File.Exists(native)) yield return new(native, false);
                }
            }
        }
    }

    private static IEnumerable<string> Resources(string resources, bool windows, bool mac = false)
    {
        var name = windows ? "codex.exe" : "codex";
        if (mac) yield return Path.Combine(resources, "codex-cli", "CodexCLI.app", "Contents", "MacOS", name);
        yield return Path.Combine(resources, name);
        yield return Path.Combine(resources, "codex-cli", name);
        yield return Path.Combine(resources, "bin", name);
    }

    internal static IEnumerable<string> LinuxDesktop(IEnumerable<string> roots) =>
        roots.SelectMany(root => new[] { "codex", "Codex", "codex-desktop", "Codex Desktop", "chatgpt", "ChatGPT" }
            .SelectMany(app => Resources(Path.Combine(root, app, "resources"), false)));

    internal static IEnumerable<(string Root, bool Store)> WindowsFolders(IEnumerable<string> packages, string local, string programFiles)
    {
        foreach (var package in packages) yield return (Path.Combine(package, "app"), true);
        foreach (var root in new[] { programFiles, Path.Combine(local, "Programs") })
            foreach (var app in new[] { "Codex", "ChatGPT", Path.Combine("OpenAI", "Codex"), Path.Combine("OpenAI", "ChatGPT") })
                if (Path.IsPathFullyQualified(root)) yield return (Path.Combine(root, app), false);
    }

    internal static IEnumerable<string> WindowsDesktop(IEnumerable<string> packages, string local, string programFiles)
    {
        bool installed = false;
        foreach (var (root, store) in WindowsFolders(packages, local, programFiles))
        {
            installed |= store;
            foreach (var path in Resources(Path.Combine(root, "resources"), true)) yield return path;
        }
        // Some Store versions relocate the executable to a per-build directory.
        // Ignore leftover copies after uninstalling the desktop package.
        if (installed)
        {
            var bin = Path.Combine(local, "OpenAI", "Codex", "bin");
            foreach (var path in Relocated(bin)) yield return path;
        }
    }

    private static string[] Relocated(string bin)
    {
        try
        {
            return new DirectoryInfo(bin).GetDirectories()
                .Where(d => d.Name.All(char.IsAsciiHexDigit) && !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .Select(d => Path.Combine(d.FullName, "codex.exe")).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}

// Ask Windows for the current user's registered installation, including non-default drives.
internal static class WindowsPackages
{
    internal const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
    private const int InsufficientBuffer = 122;
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count,
        [Out] IntPtr[]? names, ref uint length, IntPtr buffer);

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetPackagePathByFullName(string name, ref uint length, StringBuilder? path);

    internal static IEnumerable<string> Locations()
    {
        uint count = 0, length = 0;
        if (GetPackagesByPackageFamily(Family, ref count, null, ref length, IntPtr.Zero) != InsufficientBuffer)
            yield break;
        var names = new IntPtr[count];
        var buffer = Marshal.AllocHGlobal(checked((int)length * sizeof(char)));
        try
        {
            if (GetPackagesByPackageFamily(Family, ref count, names, ref length, buffer) != 0) yield break;
            foreach (var pointer in names)
            {
                if (Marshal.PtrToStringUni(pointer) is not string name) continue;
                uint size = 0;
                if (GetPackagePathByFullName(name, ref size, null) != InsufficientBuffer) continue;
                var path = new StringBuilder(checked((int)size));
                if (GetPackagePathByFullName(name, ref size, path) == 0) yield return path.ToString();
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
