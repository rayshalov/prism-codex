using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Prism;

internal sealed partial class Dashboard : Window
{
    private readonly Store store = new(Paths.Home, Paths.Root, new SystemProtection());
    private readonly Codex runtime = new(Paths.Home);
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMinutes(5) };
    private readonly bool preview;
    private readonly Dictionary<string, Usage> limits = [];
    private ScrollViewer? scroll;
    private Grid? page;
    private DispatcherTimer? fade;
    private Profile? active;
    private List<Profile> profiles = [];
    private bool unsupported, switching, readOnly;
    private DateTime? lastAuth;
    private bool pendingRefresh;
    private CancellationTokenSource? operation;
    private string message = "";
    private bool login, closeAfterLogin, exportingHistory;

    internal Dashboard(bool preview)
    {
        this.preview = preview;
        Title = preview ? "Prism · Демонстрация" : "Prism";
        Width = 940;
        Height = 640;
        MinWidth = 830;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://Prism/Prism.ico")));
        if (preview)
        {
            profiles = [
                new("am","demo","Алекс Морозов","alex@example.com","pro"),
                new("ra","demo","Рабочий аккаунт","studio@example.com","team"),
                new("lab","demo","Лаборатория","labs@example.com","free")
            ];
            active = profiles[0];
            var now = DateTimeOffset.Now;
            limits["am"] = new(new(78, now.AddHours(2)), new(62, now.AddDays(4)), "pro");
            limits["ra"] = new(new(33, now.AddMinutes(75)), new(84, now.AddHours(26)), "team");
            limits["lab"] = new(new(91, now.AddHours(4)), new(47, now.AddDays(6)), "free");
        }
        ActualThemeVariantChanged += (_, _) => RenderPage(changeTheme: true);
        Opened += (_, _) => { RenderPage(); if (!preview) { Refresh(); timer.Start(); } };
        Activated += (_, _) =>
        {
            if (preview || !timer.IsEnabled || lastAuth == null || store.AuthModified == lastAuth) return;
            if (operation == null) Refresh();
            else pendingRefresh = true;
        };
        timer.Tick += (_, _) => { if (IsActive && operation == null) Refresh(); };
        Closing += (_, e) =>
        {
            if (switching) { e.Cancel = true; return; }
            timer.Stop();
            fade?.Stop();
            operation?.Cancel();
            if (login) { closeAfterLogin = true; e.Cancel = true; }
        };
    }

    private void SelectTheme(ThemeVariant theme)
    {
        var before = ActualThemeVariant;
        Application.Current!.RequestedThemeVariant = theme;
        if (!preview)
        {
            try
            {
                Files.DirectoryFor(Paths.Root);
                var value = theme == ThemeVariant.Dark ? "dark" : theme == ThemeVariant.Light ? "light" : "system";
                Files.Replace(Paths.Theme, Files.Read(Paths.Theme), System.Text.Encoding.UTF8.GetBytes(value));
            }
            catch { message = "Не удалось сохранить тему."; }
        }
        if (before == ActualThemeVariant) RenderPage();
    }

    private Control Header()
    {
        var brand = Stack(9, true);
        brand.Children.Add(new Knot(Ink) { Width = 34, Height = 34 });
        brand.Children.Add(Text("CODEX", 16, true));
        if (preview) brand.Children.Add(Text("Демонстрация", 12, false, Muted));
        var tools = Stack(7, true);
        var selector = Stack(2, true);
        foreach (var (symbol, theme, hint) in new[] {
            ("◐",ThemeVariant.Default,"Системная"), ("☀",ThemeVariant.Light,"Светлая"), ("☾",ThemeVariant.Dark,"Тёмная") })
        {
            var item = ActionButton(symbol, () => SelectTheme(theme));
            item.Width = 32;
            item.Height = 30;
            item.FontSize = 17;
            item.Padding = new Thickness(0);
            item.CornerRadius = new CornerRadius(16);
            item.BorderThickness = new Thickness(0);
            if ((Application.Current!.RequestedThemeVariant ?? ThemeVariant.Default) != theme) item.Background = Brushes.Transparent;
            ToolTip.SetTip(item, hint);
            selector.Children.Add(item);
        }
        tools.Children.Add(new Border { Background = Tint, Child = selector, Padding = new Thickness(3), CornerRadius = new CornerRadius(19) });
        var refresh = ActionButton("↻", Refresh);
        refresh.FontSize = 18;
        refresh.IsEnabled = operation == null;
        ToolTip.SetTip(refresh, "Обновить аккаунты, тарифы и лимиты");
        tools.Children.Add(refresh);
        var add = ActionButton("Добавить   ↗", () => Run("Вход в браузере…", async token =>
        {
            await runtime.Check();
            store.Import(await runtime.Login(token));
        }, isLogin: true), true);
        add.IsEnabled = operation == null;
        tools.Children.Add(add);
        return Row("*,Auto", brand, tools);
    }

    private Control Hero()
    {
        var panel = Stack(14);
        var left = active != null ? Identity(active, true) : Text(unsupported ? "Другой режим входа Codex" : "Вход не обнаружен", 20, true);
        var save = ActionButton("Сохранить вход", () => Run("Сохраняю вход…", async _ =>
        {
            await runtime.Check();
            store.Import();
        }));
        save.IsVisible = !readOnly && active != null && profiles.All(p => p.Id != active.Id);
        save.IsEnabled = operation == null;
        save.Margin = new Thickness(16, 0, 20, 0);
        panel.Children.Add(Row("*,Auto,Auto", left, save, Wordmark()));
        if (active != null) panel.Children.Add(Meters(active, true));
        return panel;
    }

    private Control Slot(Profile p)
    {
        var initials = string.Concat(p.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2)
            .Select(word => System.Globalization.StringInfo.GetNextTextElement(word))).ToUpperInvariant();
        var avatar = new Border
        {
            Background = Paint("#404040"),
            BorderBrush = Paint("#777777"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(20),
            Width = 38,
            Height = 38,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = Text(initials, 12, true, Brushes.White)
        };
        avatar.Child!.HorizontalAlignment = HorizontalAlignment.Center;
        var current = p.Id == active?.Id;
        var actions = Stack(6, true);
        if (current) actions.Children.Add(Text("✓  Активен", 13, true));
        else
        {
            var select = ActionButton("Выбрать", () => Confirm(p, false));
            select.IsEnabled = !readOnly;
            actions.Children.Add(select);
            var remove = ActionButton("⋯", () => Confirm(p, true));
            remove.Padding = new Thickness(5, 0);
            ToolTip.SetTip(remove, "Удалить сохранённый вход");
            actions.Children.Add(remove);
        }
        actions.IsEnabled = operation == null;
        var slot = new Border
        {
            Padding = new Thickness(15, 12),
            CornerRadius = new CornerRadius(5),
            BorderBrush = Tint,
            BorderThickness = new Thickness(1),
            Child = Row("49,*,16,285,22,126", avatar, Identity(p, false), new Border(), Meters(p, false), new Border(), actions)
        };
        slot.Classes.Add("slot");
        var background = new SolidColorBrush(Dark ? Colors.White : Colors.Black, current ? 0.075 : 0.035);
        slot.Background = background;
        slot.PointerEntered += (_, _) => slot.Background = Tint;
        slot.PointerExited += (_, _) => slot.Background = background;
        return slot;
    }

    private void RenderPage(bool changeTheme = false)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("44,177,40,*,32"), Margin = new Thickness(24, 12, 24, 8) };
        void Add(int row, Control child) { Grid.SetRow(child, row); grid.Children.Add(child); }
        Add(0, Header());
        Add(1, Hero());
        Add(2, Row("*,Auto", Text($"Сохранённые аккаунты   {profiles.Count}", 16, true),
            TransferButtons()));
        var list = new StackPanel { Spacing = 9 };
        foreach (var p in profiles) list.Children.Add(Slot(p));
        if (profiles.Count == 0) list.Children.Add(Text(active == null || readOnly ? "Добавьте аккаунт через браузер." :
            "Сохраните текущий вход или добавьте аккаунт через браузер.", 13, false, Muted));
        var offset = scroll?.Offset ?? default;
        scroll = new ScrollViewer { Content = list };
        var current = scroll;
        current.Loaded += (_, _) => current.Offset = offset;
        Add(3, scroll);
        var status = Text(message, 12, false, Muted);
        ToolTip.SetTip(status, message);
        var cancel = ActionButton("Отменить", () => operation?.Cancel());
        cancel.IsVisible = login || exportingHistory;
        cancel.Height = 28;
        var source = Text(runtime.Source ?? "", 11, false, Muted);
        source.IsVisible = !cancel.IsVisible;
        Add(4, Row("*,Auto,Auto", status, cancel, source));
        Background = Paper;
        var previous = page;
        var layer = new Grid { Background = Paper, Children = { new Horizon(Dark) { IsHitTestVisible = false }, grid } };
        fade?.Stop();
        fade = null;
        page = layer;
        Content = layer;
        if (changeTheme && previous != null && IsVisible)
        {
            // Keep the previous page visible while the new palette comes into focus.
            if (previous.Parent is Grid parent) parent.Children.Remove(previous);
            previous.IsHitTestVisible = false;
            var overlay = new Grid { Children = { previous } };
            layer.Children.Add(overlay);
            var clock = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            fade = timer;
            Activated += (_, _) =>
        {
            if (preview || !timer.IsEnabled || lastAuth == null || store.AuthModified == lastAuth) return;
            if (operation == null) Refresh();
            else pendingRefresh = true;
        };
            timer.Tick += (_, _) =>
                {
                    var t = Math.Min(1, clock.Elapsed.TotalMilliseconds / 680);
                    var mix = (1 - Math.Cos(Math.PI * t)) / 2;
                    overlay.Opacity = 1 - mix;
                    layer.Effect = new BlurEffect { Radius = 4.5 * Math.Sin(Math.PI * mix) };
                    if (t < 1) return;
                    timer.Stop();
                    layer.Children.Remove(overlay);
                    layer.Effect = null;
                    fade = null;
                };
            timer.Start();
        }
    }

    private async void Confirm(Profile p, bool remove)
    {
        if (operation != null) return;
        timer.Stop();
        var dialog = new Window
        {
            Width = 460,
            Height = 250,
            CanResize = false,
            Background = Paper,
            Title = "Prism",
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var body = Stack(14);
        body.Margin = new Thickness(24);
        body.Children.Add(Text(remove ? "Удалить сохранённый вход?" : "Переключить аккаунт?", 21, true));
        body.Children.Add(Text(p.Email ?? p.Name, 14, true));
        var info = Text(remove ? "В этот аккаунт можно будет войти заново через браузер." :
            OperatingSystem.IsWindows() ? "Завершите задачи и отдельные сеансы CLI. Prism закроет Codex и откроет его с выбранным аккаунтом." :
            "Завершите задачи и закройте Codex и CLI. После переключения откройте их снова.", 13, false, Muted);
        info.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(info);
        var buttons = Stack(10, true);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.Children.Add(ActionButton("Отмена", () => dialog.Close(false)));
        buttons.Children.Add(ActionButton(remove ? "Удалить" : "Переключить", () => dialog.Close(true), true));
        body.Children.Add(buttons);
        dialog.Content = body;
        var confirmed = await dialog.ShowDialog<bool>(this);
        if (!preview) timer.Start();
        if (!confirmed) return;
        if (preview)
        {
            if (remove) profiles.Remove(p); else active = p;
            RenderPage();
            return;
        }
        var result = "Вход переключён. Можно открыть Codex.";
        Run(remove ? "Удаляю вход…" : "Проверяю аккаунт…", async _ =>
        {
            if (remove) { store.Remove(p.Id); return; }
            await runtime.Check();
            if (OperatingSystem.IsWindows())
            {
                var current = store.Snapshot();
                if (current.Unsupported || !current.Profiles.Any(s => s.Profile.Id == p.Id))
                    throw new PrismException("Проверьте вход и обновите список аккаунтов.");
                if (current.Active?.Profile.Id == p.Id) { result = "Этот аккаунт уже активен."; return; }
                result = await WindowsSwitch.Run(new WindowsClient(),
                    guard => store.Switch(p.Id, runtime.Verify, guard),
                    text => Dispatcher.UIThread.Post(() =>
                    {
                        if (switching) { message = text; RenderPage(); }
                    }));
                return;
            }
            foreach (var name in new[] { "codex", "Codex", "ChatGPT" })
            {
                var tasks = Process.GetProcessesByName(name);
                foreach (var task in tasks) task.Dispose();
                if (tasks.Length != 0) throw new PrismException("Сначала закройте Codex, ChatGPT и CLI.");
            }
            await store.Switch(p.Id, runtime.Verify);
        }, isSwitch: !remove, completion: () => remove ? "" : result);
    }

    private void Refresh() => Run("Проверяю тарифы и лимиты…", _ => Task.CompletedTask);

    private async void Run(string status, Func<CancellationToken, Task> action, bool isLogin = false, bool isSwitch = false, Func<string>? completion = null)
    {
        if (operation != null) return;
        if (preview) { message = "Демонстрация. Рабочие сессии не используются."; RenderPage(); return; }
        using var cts = new CancellationTokenSource();
        operation = cts;
        switching = isSwitch;
        login = isLogin;
        message = status;
        RenderPage();
        try
        {
            await Task.Run(() => action(cts.Token));
            login = switching = false;
            pendingRefresh = false;
            lastAuth = store.AuthModified;
            var state = await Task.Run(store.Snapshot);
            readOnly = false;
            active = state.Active?.Profile;
            unsupported = state.Unsupported;
            profiles = state.Profiles.Select(s => s.Profile).ToList();
            var sessions = state.Profiles.Prepend(state.Active).OfType<Session>().DistinctBy(s => s.Profile.Id).ToArray();
            foreach (var id in limits.Keys.Except(sessions.Select(s => s.Profile.Id)).ToArray()) limits.Remove(id);
            message = "Обновляю лимиты…";
            RenderPage();
            var failures = 0;
            string? warning = null;
            if (active == null && !unsupported)
            {
                try
                {
                    var current = await Task.Run(() => runtime.ReadCurrent(cts.Token));
                    if (current.Profile != null)
                    {
                        readOnly = true;
                        active = current.Profile;
                        if (current.Limits != null) limits[active.Id] = current.Limits;
                        else failures++;
                        RenderPage();
                    }
                }
                catch (PrismException ex) { warning = ex.Message; }
            }
            using var pool = new SemaphoreSlim(3);
            await Task.WhenAll(sessions.Select(async session =>
            {
                await pool.WaitAsync(cts.Token);
                try
                {
                    var id = session.Profile.Id;
                    var last = limits.GetValueOrDefault(id);
                    try
                    {
                        var usage = await Task.Run(() => runtime.Limits(session, cts.Token));
                        limits[id] = usage with { Plan = usage.Plan ?? last?.Plan };
                    }
                    catch (Exception) when (!cts.IsCancellationRequested)
                    {
                        failures++;
                        limits[id] = (last ?? new Usage(null, null, null)) with { Stale = true };
                    }
                }
                finally { pool.Release(); }
            }));
            message = completion?.Invoke() ?? "";
            if (readOnly && completion == null) message = "Вход доступен только для просмотра. Для переключения нужен файловый режим Codex.";
            if (warning != null) message += " " + warning;
            else if (failures > 0) message += runtime.Source == null
                ? " Не удалось запустить Codex Desktop или CLI."
                : " Не все лимиты обновлены. Проверьте вход в Codex.";
        }
        catch (OperationCanceledException) { message = "Операция отменена."; }
        catch (PrismException ex) { message = ex.Message; }
        catch (CryptographicException) { message = "Не удалось открыть хранилище. Проверьте пользователя и связку ключей."; }
        catch (Exception) { message = "Ошибка операции. Проверьте Codex и доступ к локальным файлам."; }
        finally
        {
            login = switching = false;
            operation = null;
            if (closeAfterLogin) Close();
            else if (pendingRefresh && timer.IsEnabled && !cts.IsCancellationRequested)
            {
                pendingRefresh = false;
                Refresh();
            }
            else RenderPage();
        }
    }
}
