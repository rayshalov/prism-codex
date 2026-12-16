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
    internal sealed record SyncSettings(int Provider, string Folder, string Workspace, bool Automatic,
        byte[] ProtectedKey, string Last, int IntervalMinutes = 5)
    {
        internal int Minutes => IntervalMinutes is >= 1 and <= 1440 ? IntervalMinutes : 5;
    }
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
        nextSync = DateTime.UtcNow.AddMinutes(draft.Minutes);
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
            Width = 530,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            Background = Paper,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var body = Stack(12);
        body.Margin = new Thickness(22);
        body.Children.Add(Row("*,Auto", Text("Синхронизация чатов", 21, true),
            new PrismMark(Dark) { Width = 104, Height = 27 }));
        var providers = new[] { "iCloud Drive", "Google Диск", "Другая папка" };
        var provider = sync?.Provider is >= 0 and <= 2 ? sync.Provider : 0;
        var segments = new List<Button>();
        var strip = new Grid { ColumnDefinitions = new("*,*,*") };
        Border Panel(Control content, Thickness padding, bool strong = false) => new()
        {
            Background = strong ? Paint(Dark ? "#BA242423" : "#B5F8F7F2") : Tint,
            BorderBrush = Paint(Dark ? "#30FFFFFF" : "#31000000"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = padding,
            Child = content
        };
        body.Children.Add(Panel(strip, new Thickness(3), true));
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
        var password = Input("Общий пароль");
        var repeat = Input("Повторите пароль");
        var automatic = new ToggleSwitch
        {
            IsChecked = sync?.Automatic ?? false,
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
            Width = 48,
            VerticalAlignment = VerticalAlignment.Center
        };
        Avalonia.Automation.AutomationProperties.SetName(automatic, "Автосинхронизация");
        var interval = new TextBox
        {
            Text = (sync?.Minutes ?? 5).ToString(),
            Width = 58,
            MinWidth = 0,
            FontSize = 13,
            Foreground = Ink,
            Background = Tint,
            BorderBrush = Tint,
            TextAlignment = TextAlignment.Center,
            Padding = new Thickness(4),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        Avalonia.Automation.AutomationProperties.SetName(interval, "Интервал в минутах");
        int? Minutes() => int.TryParse(interval.Text, out int n) && n is >= 1 and <= 1440 ? n : null;
        Button Adjust(int amount)
        {
            var step = ActionButton(amount > 0 ? "+" : "−", () =>
                interval.Text = Math.Clamp((Minutes() ?? sync?.Minutes ?? 5) + amount, 1, 1440).ToString());
            step.Width = step.Height = 30;
            step.Padding = new Thickness(0);
            Avalonia.Automation.AutomationProperties.SetName(step, amount > 0 ? "Увеличить интервал" : "Уменьшить интервал");
            return step;
        }
        var smaller = Adjust(-1);
        var larger = Adjust(1);
        var period = Stack(7, true);
        period.Children.Add(smaller);
        period.Children.Add(interval);
        period.Children.Add(Text("мин", 12));
        period.Children.Add(larger);
        var schedule = Stack(2);
        var scheduleHint = Text("", 11, false, Muted);
        schedule.Children.Add(Text("Автосинхронизация", 13, true));
        schedule.Children.Add(scheduleHint);
        var confirm = ActionButton("Синхронизировать", () => dialog.Close(true), true);
        confirm.IsDefault = true;
        var cloudPath = Text("", 11, false, Muted);
        var workPath = Text("", 11, false, Muted);
        var hint = Info("");
        var repeatColumn = new ColumnDefinition(GridLength.Star);
        var fields = new Grid { ColumnDefinitions = new("*,9") };
        fields.ColumnDefinitions.Add(repeatColumn);
        fields.Children.Add(password);
        Grid.SetColumn(repeat, 2);
        fields.Children.Add(repeat);
        bool scheduleOnly = false;
        void Validate()
        {
            for (int i = 0; i < segments.Count; i++)
            {
                segments[i].Background = provider == i ? Ink : Brushes.Transparent;
                segments[i].Foreground = provider == i ? Paper : Ink;
            }
            cloudPath.Text = shared == "" ? "Не выбрана" : shared;
            workPath.Text = workspace;
            ToolTip.SetTip(cloudPath, shared);
            ToolTip.SetTip(workPath, workspace);
            bool saved = sync != null && sync.Folder == shared;
            password.Watermark = saved ? "Сохранённый пароль" : "Общий пароль";
            var phrase = (password.Text ?? "").Normalize();
            bool reuse = saved && phrase.Length == 0;
            repeat.IsVisible = !reuse;
            repeatColumn.Width = reuse ? new GridLength(0) : GridLength.Star;
            fields.ColumnDefinitions[1].Width = new GridLength(reuse ? 0 : 9);
            bool enabled = automatic.IsChecked == true;
            period.IsEnabled = enabled;
            period.Opacity = enabled ? 1 : .65;
            smaller.IsEnabled = Minutes() != 1;
            larger.IsEnabled = Minutes() != 1440;
            scheduleHint.Text = enabled ? "Пока открыт Prism" : "Сейчас только вручную";
            scheduleOnly = reuse && sync != null && sync.Provider == provider && sync.Workspace == workspace &&
                (enabled != sync.Automatic || (enabled && Minutes() != sync.Minutes));
            confirm.Content = scheduleOnly ? "Сохранить" : "Синхронизировать";
            bool matches = phrase == (repeat.Text ?? "").Normalize();
            bool large = Encoding.UTF8.GetByteCount(phrase) > 1024;
            hint.Text = enabled && Minutes() == null ? "Введите интервал от 1 до 1440 минут." :
                reuse ? "Пароль хранится в защищённом хранилище системы." :
                large ? "Пароль превышает 1024 байта." :
                !matches && !string.IsNullOrEmpty(repeat.Text) ? "Пароли не совпадают." :
                "Укажите один пароль на обоих устройствах. Prism сохранит его в системе.";
            confirm.IsEnabled = shared.Length != 0 && (!enabled || Minutes() != null) &&
                (reuse || (!string.IsNullOrWhiteSpace(phrase) && !large && matches));
        }
        foreach (var name in providers)
        {
            int index = segments.Count;
            var button = ActionButton(name, () =>
            {
                if (provider == index) return;
                provider = index;
                shared = "";
                Validate();
            });
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.Height = 30;
            button.FontSize = 12;
            button.BorderThickness = new Thickness(0);
            Grid.SetColumn(button, index);
            strip.Children.Add(button);
            segments.Add(button);
        }
        var folders = Stack(9);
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
                    if (cloud && hint == "" && provider != 2)
                        hint = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            provider == 0 ? "iCloudDrive" : "Google Drive");
                    using var start = Directory.Exists(hint) ? await dialog.StorageProvider.TryGetFolderFromPathAsync(hint) : null;
                    var result = await dialog.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
                    {
                        Title = cloud ? $"Общая папка · {providers[provider]}" : label,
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
            pick.Height = 29;
            pick.FontSize = 12;
            var symbol = new Avalonia.Controls.Shapes.Path
            {
                Data = StreamGeometry.Parse(cloud
                    ? "M6,18 A4,4 0 0 1 5,10 A7,7 0 0 1 19,11 A3.5,3.5 0 0 1 19,18 Z"
                    : "M2,6 Q2,4 4,4 H9 L12,7 H20 Q22,7 22,9 V18 Q22,20 20,20 H4 Q2,20 2,18 Z M2,10 H22"),
                Stroke = Ink,
                StrokeThickness = 1.65,
                Width = 20,
                Height = 17,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center
            };
            folders.Children.Add(Row("24,10,*,10,Auto", symbol, new Border(), fields, new Border(), pick));
        }
        AddFolder("Общая папка на обоих устройствах", true);
        folders.Children.Add(new Border { Background = Tint, Height = 1 });
        AddFolder("Рабочая папка новых чатов", false);
        body.Children.Add(Panel(folders, new Thickness(12, 10), true));
        password.TextChanged += (_, _) => Validate();
        repeat.TextChanged += (_, _) => Validate();
        interval.TextChanged += (_, _) => Validate();
        automatic.IsCheckedChanged += (_, _) => Validate();
        var credentials = Stack(6);
        credentials.Children.Add(fields);
        credentials.Children.Add(hint);
        body.Children.Add(credentials);
        body.Children.Add(Panel(Row("52,*,Auto", automatic, schedule, period), new Thickness(12, 10)));
        body.Children.Add(Info("Prism шифрует чаты всех аккаунтов, включая архив. Разные продолжения сохраняются отдельно. Для приёма закройте Codex."));
        if (!string.IsNullOrEmpty(syncStatus)) body.Children.Add(Info(syncStatus));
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
        dialog.Content = new Grid { Children = { new Horizon(Dark) { IsHitTestVisible = false }, body } };
        dialog.Opened += (_, _) => Motion.Entrance(dialog);
        Validate();
        try
        {
            if (!await dialog.ShowDialog<bool>(this)) return;
            var draft = new SyncSettings(provider, shared, workspace, automatic.IsChecked == true,
                sync?.ProtectedKey ?? [], sync?.Last ?? "", Minutes() ?? sync?.Minutes ?? 5);
            if (scheduleOnly)
            {
                var old = Files.Read(SettingsFile);
                if (old == null) throw new PrismException("Настройки изменились.");
                var current = JsonSerializer.Deserialize<SyncSettings>(old) ?? throw new PrismException("Нет настроек.");
                var updated = current with { Automatic = draft.Automatic, IntervalMinutes = draft.Minutes };
                Files.Replace(SettingsFile, old, JsonSerializer.SerializeToUtf8Bytes(updated));
                sync = updated;
                nextSync = DateTime.UtcNow.AddMinutes(sync.Minutes);
                message = sync.Automatic ? $"Интервал синхронизации — {sync.Minutes} мин." : "Включена ручная синхронизация.";
                RenderPage();
            }
            else RunSync(draft, string.IsNullOrEmpty(password.Text) ? null : password.Text);
        }
        catch
        {
            message = "Не удалось сохранить настройки синхронизации.";
            RenderPage();
        }
        finally
        {
            password.Text = repeat.Text = "";
            if (IsVisible) timer.Start();
        }
    }
}
