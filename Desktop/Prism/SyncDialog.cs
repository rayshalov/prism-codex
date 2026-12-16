using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Prism;

internal sealed partial class Dashboard
{
    private sealed record SyncSettings(int Provider, string Folder, string Workspace, bool Automatic, byte[] ProtectedKey, string Last);
    private static readonly string SettingsFile = Path.Combine(Paths.Root, "chat-sync.json");
    private static readonly string DefaultWorkspace = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Prism Chats");
    private readonly SystemProtection syncProtection = new();
    private readonly DispatcherTimer syncTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private DateTime nextSync = DateTime.UtcNow;
    private SyncSettings? sync;
    private string syncStatus = "";

    private void StartSyncTimer()
    {
        try
        {
            if (File.Exists(SettingsFile) && Files.Read(SettingsFile) is byte[] data) sync = JsonSerializer.Deserialize<SyncSettings>(data);
            syncStatus = sync?.Last ?? "";
        }
        catch { syncStatus = "Не удалось прочитать параметры синхронизации."; }
        syncTimer.Tick += (_, _) =>
        {
            if (timer.IsEnabled && operation == null && sync?.Automatic == true && DateTime.UtcNow >= nextSync)
                RunSync(sync, null, true);
        };
        syncTimer.Start();
    }

    private static bool IdleForSync()
    {
        if (OperatingSystem.IsWindows())
        {
            var state = new WindowsClient().Inspect();
            return state.Running == null && !state.Cli;
        }
        foreach (var name in new[] { "codex", "Codex", "ChatGPT", "codex-cli" })
        {
            var instances = Process.GetProcessesByName(name);
            foreach (var proc in instances) proc.Dispose();
            if (instances.Length != 0) return false;
        }
        return true;
    }

    private async void RunSync(SyncSettings draft, string? password, bool automatic = false)
    {
        if (operation != null || preview) return;
        nextSync = DateTime.UtcNow.AddMinutes(5);
        using var cts = new CancellationTokenSource();
        operation = cts;
        switching = true;
        message = "Синхронизация чатов…";
        RenderPage();
        try
        {
            var (report, saved) = await Task.Run(async () =>
            {
                Files.DirectoryFor(Paths.Root);
                var expected = Files.Read(SettingsFile);
                if (draft.Workspace == DefaultWorkspace) Files.DirectoryFor(draft.Workspace);
                var secret = password == null ? syncProtection.Open(draft.ProtectedKey) : Encoding.UTF8.GetBytes(password);
                try
                {
                    var result = await runtime.SyncChats(draft.Folder, draft.Workspace, Encoding.UTF8.GetString(secret), IdleForSync, cts.Token);
                    var settings = draft with
                    {
                        ProtectedKey = password == null ? draft.ProtectedKey : syncProtection.Seal(secret),
                        Last = $"{DateTime.Now:g} · {result.Summary}"
                    };
                    Files.Replace(SettingsFile, expected, JsonSerializer.SerializeToUtf8Bytes(settings));
                    return (result, settings);
                }
                finally { CryptographicOperations.ZeroMemory(secret); }
            });
            sync = saved;
            syncStatus = saved.Last;
            message = automatic && report.Added + report.Extended + report.Conflicts + report.Pending == 0 ? "" : report.Summary;
        }
        catch (PrismException ex) { syncStatus = message = "Синхронизация. " + ex.Message; }
        catch (Exception) { syncStatus = message = "Не удалось синхронизировать чаты. Проверьте доступ к папке и системному хранилищу."; }
        finally
        {
            switching = false;
            operation = null;
            if (IsVisible) RenderPage();
        }
    }

    private async void SyncDialog()
    {
        if (preview || operation != null) return;
        timer.Stop();
        var dialog = new Window
        {
            Title = "Prism",
            Width = 514,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            Background = Paper,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var body = Stack(12);
        body.Margin = new Thickness(22);
        body.Children.Add(Text("Синхронизация чатов", 21, true));
        var provider = new ComboBox
        {
            ItemsSource = new[] { "iCloud Drive", "Google Диск", "Другая папка" },
            SelectedIndex = sync?.Provider ?? 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Foreground = Ink,
            Background = Tint,
            FontSize = 13
        };
        body.Children.Add(provider);
        var shared = sync?.Folder ?? "";
        var workspace = sync?.Workspace ?? DefaultWorkspace;
        TextBlock Info(string value)
        {
            var info = Text(value, 12, false, Muted);
            info.TextWrapping = TextWrapping.Wrap;
            return info;
        }
        TextBox Input(string label) => new()
        {
            PasswordChar = '●',
            Watermark = label,
            MaxLength = 1024,
            IsUndoEnabled = false,
            Background = Tint,
            Foreground = Ink,
            BorderBrush = Tint,
            FontSize = 13
        };
        var password = Input("Общий пароль от 12 символов");
        var repeat = Input("Повторите пароль");
        var automatic = new CheckBox
        {
            Content = Text("Автоматически каждые 5 минут, пока открыт Prism", 13),
            IsChecked = sync?.Automatic ?? false
        };
        var confirm = ActionButton("Синхронизировать", () => dialog.Close(true), true);
        confirm.IsDefault = true;
        var cloudPath = Text("", 11, false, Muted);
        var workPath = Text("", 11, false, Muted);
        void Validate()
        {
            cloudPath.Text = shared == "" ? "Папка не выбрана" : shared;
            workPath.Text = workspace;
            ToolTip.SetTip(cloudPath, shared);
            ToolTip.SetTip(workPath, workspace);
            bool saved = sync != null && sync.Folder == shared;
            password.Watermark = saved ? "Использовать сохранённый пароль" : "Общий пароль от 12 символов";
            var phrase = (password.Text ?? "").Normalize();
            bool reuse = saved && phrase.Length == 0;
            repeat.IsVisible = !reuse;
            confirm.IsEnabled = shared.Length != 0 && (reuse || (!string.IsNullOrWhiteSpace(phrase) &&
                phrase.EnumerateRunes().Count() >= 12 && Encoding.UTF8.GetByteCount(phrase) <= 1024 &&
                phrase == (repeat.Text ?? "").Normalize()));
        }
        void AddFolder(string label, bool cloud)
        {
            var fields = Stack(3);
            fields.Children.Add(Text(label, 13, true));
            fields.Children.Add(cloud ? cloudPath : workPath);
            var pick = ActionButton("Выбрать…", async () =>
            {
                try
                {
                    var hint = cloud ? shared : workspace;
                    if (cloud && hint == "" && provider.SelectedIndex != 2)
                        hint = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            provider.SelectedIndex == 0 ? "iCloudDrive" : "Google Drive");
                    using var start = Directory.Exists(hint) ? await dialog.StorageProvider.TryGetFolderFromPathAsync(hint) : null;
                    var result = await dialog.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    {
                        Title = cloud ? $"Общая папка · {provider.SelectedItem}" : label,
                        SuggestedStartLocation = start,
                        AllowMultiple = false
                    });
                    using var folder = result.FirstOrDefault();
                    if (folder?.TryGetLocalPath() is not string path) return;
                    if (cloud) shared = path; else workspace = path;
                    Validate();
                }
                catch { cloudPath.Text = "Не удалось открыть папку."; }
            });
            body.Children.Add(Row("*,10,Auto", fields, new Border(), pick));
        }
        AddFolder("Общая папка на обоих устройствах", true);
        AddFolder("Рабочая папка новых чатов", false);
        body.Children.Add(Info("В папку попадёт зашифрованный текст чатов всех локальных аккаунтов, включая архив. Разные продолжения сохранятся отдельно. Для приёма закройте Codex."));
        provider.SelectionChanged += (_, _) => { shared = ""; Validate(); };
        password.TextChanged += (_, _) => Validate();
        repeat.TextChanged += (_, _) => Validate();
        body.Children.Add(password);
        body.Children.Add(repeat);
        body.Children.Add(automatic);
        body.Children.Add(Info(syncStatus == "" ? "Задайте один пароль на обоих устройствах. Prism сохранит его в защищённом хранилище системы." : syncStatus));
        var buttons = Stack(8, true);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        if (sync != null)
        {
            buttons.Children.Add(ActionButton("Отключить", () =>
            {
                try
                {
                    Files.Replace(SettingsFile, Files.Read(SettingsFile), null);
                    sync = null;
                    syncStatus = "";
                    message = "Синхронизация отключена. Файлы остались в облачной папке.";
                    dialog.Close(false);
                    RenderPage();
                }
                catch { cloudPath.Text = "Не удалось удалить настройки."; }
            }));
        }
        var cancel = ActionButton("Отмена", () => dialog.Close(false));
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(confirm);
        body.Children.Add(buttons);
        dialog.Content = body;
        dialog.Opened += (_, _) => Motion.Entrance(dialog);
        Validate();
        try
        {
            if (await dialog.ShowDialog<bool>(this))
                RunSync(new(provider.SelectedIndex, shared, workspace, automatic.IsChecked == true,
                    sync?.ProtectedKey ?? [], ""), string.IsNullOrEmpty(password.Text) ? null : password.Text);
        }
        finally
        {
            password.Text = repeat.Text = "";
            if (IsVisible) timer.Start();
        }
    }
}
