using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace Prism;

internal sealed class Program : Application
{
    [STAThread]
    public static void Main(string[] args)
    {
        AppBuilder.Configure<Program>().UsePlatformDetect().WithInterFont()
            .StartWithClassicDesktopLifetime(args);
    }

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new StyleInclude(new Uri("avares://Prism/")) { Source = new Uri("avares://Prism/Styles.axaml") });
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = desktop.Args ?? [];
            var preview = args.Contains("--preview");
            if (!preview && File.Exists(Paths.Theme))
            {
                try
                {
                    RequestedThemeVariant = File.ReadAllText(Paths.Theme) switch
                    { "dark" => ThemeVariant.Dark, "light" => ThemeVariant.Light, _ => ThemeVariant.Default };
                }
                catch (IOException) { }
            }
            if (preview) RequestedThemeVariant = args.Contains("--light") ? ThemeVariant.Light : ThemeVariant.Dark;
            desktop.MainWindow = new Dashboard(preview);
        }
        base.OnFrameworkInitializationCompleted();
    }
}

internal static class Paths
{
    internal static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrismCodex");
    internal static readonly string Theme = Path.Combine(Root, "theme");
    internal static readonly string Home = Environment.GetEnvironmentVariable("CODEX_HOME") is string dir &&
        Path.IsPathFullyQualified(dir) ? Path.GetFullPath(dir) :
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
}
