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
    private readonly Dictionary<string, string> limitIssues = [];
    private readonly HashSet<string> needsLogin = [];
    private readonly LimitCache limitCache = new(Paths.Root);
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
    private bool login, profileOperation, closeAfterOperation, exportingHistory;

    internal Dashboard(bool preview)
    {
        this.preview = preview;
        Title = preview ? "Prism · Демонстрация" : "Prism";
        Width = 915;
        Height = 625;
        CanResize = false;
        CanMaximize = false;
        TransparencyLevelHint = [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur];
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
        Opened += (_, _) => { RenderPage(); if (!preview) { limitCache.Load(); Refresh(); timer.Start(); StartSyncTimer(); } Motion.Entrance(this); };
        Activated += (_, _) =>
        {
            if (preview || !timer.IsEnabled || lastAuth == null || store.AuthModified == lastAuth) return;
            if (operation == null) Refresh();
            else pendingRefresh = true;
        };
        var expiry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        expiry.Tick += (_, _) =>
        {
            if (OperatingSystem.IsWindows() && timer.IsEnabled && operation == null &&
                lastAuth != null && store.AuthModified != lastAuth)
            {
                Refresh();
                return;
            }
            var now = DateTimeOffset.UtcNow;
            bool changed = false;
            foreach (var (id, value) in limits.ToArray())
            {
                var hours = value.Hours?.Reset <= now ? null : value.Hours;
                var week = value.Week?.Reset <= now ? null : value.Week;
                if (hours == value.Hours && week == value.Week) continue;
                limits[id] = value with { Hours = hours, Week = week };
                changed = true;
            }
            if (!changed) return;
            if ((OperatingSystem.IsWindows() || IsActive) && operation == null) Refresh();
            else RenderPage();
        };
        if (!preview) expiry.Start();
        Closed += (_, _) => { expiry.Stop(); syncTimer.Stop(); };
        timer.Tick += (_, _) => { if ((OperatingSystem.IsWindows() || IsActive) && operation == null) Refresh(); };
        Closing += (_, e) =>
        {
            if (switching) { e.Cancel = true; return; }
            timer.Stop();
            fade?.Stop();
            if (profileOperation && operation != null)
            {
                // Allow background profile reads to dispose their private workspaces before shutdown.
                closeAfterOperation = true;
                e.Cancel = true;
                operation.Cancel();
            }
            else operation?.Cancel();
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

    private bool CanSaveCurrent => !readOnly && active != null && profiles.All(p => p.Id != active.Id);

    private Control Header()
    {
        var brand = Stack(10, true);
        brand.Children.Add(new Knot(Dark ? Brushes.White : Ink) { Width = 32, Height = 32 });
        brand.Children.Add(Text("CODEX", 16, true));
        if (preview) brand.Children.Add(Text("Демонстрация", 12, false, Muted));
        var tools = Stack(10, true);
        var refresh = ActionButton("↻", Refresh);
        refresh.Content = new Avalonia.Controls.Shapes.Path { Data = StreamGeometry.Parse("M12 5 A6 6 0 1 0 13 10 M12 1 V5 H8"), Width = 15, Height = 15, Stroke = Ink, StrokeThickness = 1.65, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round };
        refresh.FontSize = 18;
        refresh.Width = refresh.Height = 35;
        refresh.Padding = new Thickness(0);
        refresh.IsEnabled = operation == null;
        ToolTip.SetTip(refresh, "Обновить аккаунты, тарифы и лимиты");
        tools.Children.Add(refresh);
        var save = ActionButton("Сохранить вход", () => Run("Сохраняю вход…", async _ =>
        {
            await runtime.Check();
            store.Import();
        }));
        save.IsVisible = CanSaveCurrent;
        save.IsEnabled = operation == null;
        save.Height = 35;
        save.Width = 142;
        tools.Children.Add(save);
        var add = ActionButton("Добавить", () => BrowserLogin(), true);
        add.Width = 114;
        add.Height = 35;
        add.Padding = new Thickness(9, 0, 4, 0);
        Avalonia.Automation.AutomationProperties.SetName(add, "Добавить");
        var label = Stack(10, true);
        label.Children.Add(Text("Добавить", 13, true, Paper));
        var arrow = new Avalonia.Controls.Shapes.Path { Data = StreamGeometry.Parse("M2 11 L11 2 M3 2 H11 V10"), Width = 13, Height = 13, Stroke = Ink, StrokeThickness = 1.8, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round, VerticalAlignment = VerticalAlignment.Center };
        arrow.HorizontalAlignment = HorizontalAlignment.Center;
        label.Children.Add(new Border
        {
            Background = Paper,
            Width = 25,
            Height = 25,
            CornerRadius = new CornerRadius(3),
            Child = arrow
        });
        add.Content = label;
        add.IsEnabled = operation == null;
        tools.Children.Add(add);
        return Row("*,Auto", brand, tools);
    }

    private Control Hero()
    {
        var panel = Stack(19); panel.Margin = new Thickness(4, 0);
        var left = active != null ? Identity(active, true) : Text(unsupported ? "Другой режим входа Codex" : "Вход не обнаружен", 20, true);
        panel.Children.Add(Row("*,Auto", left, new PrismMark(Dark)));
        if (active != null) panel.Children.Add(Meters(active, true));
        return panel;
    }

    private static IBrush AvatarBrush(string id)
    {
        byte[] shades = [97, 74, 84, 112];
        var shade = shades[System.Text.Encoding.UTF8.GetBytes(id).Aggregate(0, (hash, b) => (hash * 31 + b) % 4)];
        return new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft,
            EndPoint = RelativePoint.BottomRight,
            GradientStops = { new(Color.FromRgb(shade, shade, shade), 0), new(Color.Parse("#292929"), 1) }
        };
    }

    private Border Avatar(Profile p, int size)
    {
        var initials = string.Concat(p.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2)
            .Select(word => System.Globalization.StringInfo.GetNextTextElement(word))).ToUpperInvariant();
        var avatar = new Border
        {
            Background = AvatarBrush(p.Id),
            BorderBrush = Paint(Dark ? "#38FFFFFF" : "#78FFFFFF"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(size / 2.0),
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = Text(initials, size * .31, true, Brushes.White)
        };
        avatar.Child!.HorizontalAlignment = HorizontalAlignment.Center;
        return avatar;
    }

    private Control Slot(Profile p)
    {
        var avatar = Avatar(p, 38);
        var current = p.Id == active?.Id;
        var actions = Stack(6, true);
        if (current) actions.Children.Add(Text("✓  Активен", 12, true));
        else
        {
            var reauth = needsLogin.Contains(p.Id);
            var select = reauth ? ActionButton("Войти", () => BrowserLogin(p))
                                : ActionButton("Выбрать", () => Confirm(p, false));
            if (reauth) ToolTip.SetTip(select, limitIssues.GetValueOrDefault(p.Id));
            select.Width = 91;
            select.Height = 31;
            select.FontSize = 12;
            select.IsEnabled = reauth || !readOnly;
            actions.Children.Add(select);
        }
        if (OperatingSystem.IsWindows() || !current)
        {
            var more = ActionButton("⋯", () =>
            {
                if (OperatingSystem.IsWindows()) BrowserLogin(p, settings: true);
                else Confirm(p, true);
            });
            more.Width = 22; more.Padding = new Thickness(0); more.Background = Brushes.Transparent; more.BorderThickness = new Thickness(0);
            ToolTip.SetTip(more, OperatingSystem.IsWindows() ? current ? "Браузер для входа" :
                "Браузер для входа и удаление аккаунта" : "Удалить сохранённый вход");
            actions.Children.Add(more);
        }
        actions.IsEnabled = operation == null;
        var slot = new Border
        {
            Padding = new Thickness(15, 12),
            CornerRadius = new CornerRadius(5),
            BorderBrush = Tint,
            BorderThickness = new Thickness(1),
            Child = Row("50,*,12,284,12,125", avatar, Identity(p, false), new Border(), Meters(p, false), new Border(), actions)
        };
        slot.Classes.Add("slot");
        var background = new SolidColorBrush(Dark ? Colors.White : Colors.Black, current ? 0.075 : 0.035);
        slot.Background = background;
        var hover = new Motion.Track(slot);
        var normal = background.Opacity;
        void Hover(double v) => background.Opacity = normal + (.10 - normal) * v;
        slot.PointerEntered += (_, _) => hover.Play(1, .20, .65, Hover);
        slot.PointerExited += (_, _) => hover.Play(0, .20, .65, Hover);
        return slot;
    }

    private void RenderPage(bool changeTheme = false)
    {
        var grid = new Grid { RowDefinitions = new RowDefinitions("36,190,43,*,28"), Margin = new Thickness(24, 12, 24, 8) };
        void Add(int row, Control child) { Grid.SetRow(child, row); grid.Children.Add(child); }
        Add(0, Header());
        Add(1, Hero());
        var heading = Stack(8, true);
        heading.Children.Add(Text("Сохранённые аккаунты", 16, true));
        heading.Children.Add(Text(profiles.Count.ToString(), 12, false, Muted));
        heading.Margin = new Thickness(4, 0);
        Add(2, Row("*,Auto", heading,
            TransferButtons()));
        var list = new StackPanel { Spacing = 10 };
        foreach (var p in profiles) list.Children.Add(Slot(p));
        if (profiles.Count == 0) list.Children.Add(Text(active == null || readOnly ? "Добавьте аккаунт через браузер." :
            "Сохраните текущий вход или добавьте аккаунт через браузер.", 13, false, Muted));
        var offset = scroll?.Offset ?? default;
        scroll = new ScrollViewer { Content = list };
        var current = scroll;
        current.Loaded += (_, _) => current.Offset = offset;
        Add(3, scroll);
        var status = Text(message, 12, false, Muted);
        if (message.Length > 0 && message != previousStatus && !Motion.Reduced)
        {
            status.Opacity = 0;
            status.Loaded += (_, _) => new Motion.Track(status).Play(1, .30, 0, v =>
            {
                status.Opacity = v;
                status.Effect = v >= 1 ? null : new BlurEffect { Radius = 4 * (1 - v) };
            });
        }
        previousStatus = message;
        ToolTip.SetTip(status, message);
        var cancel = ActionButton("Отменить", () => operation?.Cancel());
        cancel.IsVisible = login || exportingHistory;
        cancel.Height = 28;
        var source = Text(runtime.Source ?? "", 11, false, Muted);
        source.IsVisible = !cancel.IsVisible;
        Add(4, Row("*,Auto,Auto", status, cancel, source));
        Background = ActualTransparencyLevel == WindowTransparencyLevel.None ? Paper : Brushes.Transparent;
        var layer = new Grid { Children = { new Horizon(Dark) { IsHitTestVisible = false }, grid } };
        if (Content == null) Content = new Grid { Children = { pages, ThemePicker() } };
        ThemePicker().Margin = new Thickness(0, 12, CanSaveCurrent ? 345 : 193, 0);
        updateSelector?.Invoke();
        fade?.Stop();
        double start = 0;
        if (pages.Children.Count == 2)
        {
            // The outgoing palette is still visible if the user reversed the transition.
            start = changeTheme ? 1 - themePhase : themePhase;
            pages.Children.RemoveAt(changeTheme ? 0 : 1);
            page = (Grid)pages.Children[0];
        }
        var previous = page;
        page = layer;
        if (previous == null || (!changeTheme && start == 0) || !IsVisible || Motion.Reduced)
        {
            pages.Children.Clear();
            pages.Children.Add(layer);
            return;
        }
        previous.IsHitTestVisible = false;
        pages.Children.Insert(0, layer);
        var clock = Stopwatch.StartNew();
        var ticker = fade = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        void Frame()
        {
            themePhase = Math.Min(1, start + clock.Elapsed.TotalSeconds / .68);
            double mix = (1 - Math.Cos(Math.PI * themePhase)) / 2;
            previous.Opacity = 1 - mix;
            double pulse = Math.Sin(Math.PI * mix);
            foreach (Grid palette in pages.Children)
            {
                foreach (var child in ((Grid)palette.Children[1]).Children)
                    child.Effect = themePhase >= 1 ? null : new BlurEffect { Radius = (Grid.GetRow(child) == 0 ? 1.2 : 4.5) * pulse };
            }
            if (themePhase < 1) return;
            ticker.Stop();
            pages.Children.Remove(previous);
            fade = null;
        }
        ticker.Tick += (_, _) => Frame();
        ticker.Start();
        Frame();
    }

    private readonly Grid pages = new();
    private double themePhase;
    private string previousStatus = "";

    private async void Confirm(Profile p, bool remove)
    {
        if (operation != null) return;
        timer.Stop();
        var dialog = new Window
        {
            Width = 410,
            Height = 285,
            CanResize = false,
            Background = Paper,
            Title = "Prism",
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var body = Stack(13);
        body.Children.Add(Avatar(p, 46));
        body.Margin = new Thickness(23);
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
        dialog.Opened += (_, _) => Motion.Entrance(dialog);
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
            if (remove)
            {
                store.Remove(p.Id);
                if (OperatingSystem.IsWindows()) browserPreferences.Save(p.Id, null);
                return;
            }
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
        profileOperation = true;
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
            var state = await Task.Run(store.RefreshSnapshot);
            readOnly = false;
            active = state.Active?.Profile;
            unsupported = state.Unsupported;
            profiles = state.Profiles.Select(s => s.Profile).ToList();
            var sessions = state.Profiles.Prepend(state.Active).OfType<Session>().DistinctBy(s => s.Profile.Id).ToArray();
            foreach (var id in limits.Keys.Except(sessions.Select(s => s.Profile.Id)).ToArray()) limits.Remove(id);
            foreach (var id in sessions.Select(s => s.Profile.Id))
                if (!limits.ContainsKey(id)) limits[id] = limitCache.Update(id, null, null, DateTimeOffset.UtcNow);
            limitIssues.Clear();
            needsLogin.Clear();
            message = "Обновляю лимиты…";
            RenderPage();
            string? warning = null;
            if (active == null && !unsupported)
            {
                try
                {
                    var current = await LimitRefresh.Read(() => Task.Run(() => runtime.ReadCurrent(cts.Token)), cts.Token);
                    if (current.Profile != null)
                    {
                        readOnly = true;
                        active = current.Profile;
                        if (current.Limits != null) limits[active.Id] = current.Limits;
                        else limitIssues[active.Id] = current.Issue ?? "Codex не вернул лимиты.";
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
                        var useCurrent = OperatingSystem.IsWindows() && state.Active?.Profile.Id == id;
                        var usage = await LimitRefresh.Read(() => Task.Run(() => useCurrent
                            ? runtime.ActiveLimits(session.Profile, cts.Token)
                            : OperatingSystem.IsWindows()
                                ? runtime.SavedLimits(store, session, cts.Token)
                                : runtime.Limits(session, cts.Token)), cts.Token);
                        limits[id] = limitCache.Update(id, usage, last?.Plan, DateTimeOffset.UtcNow);
                        if (limits[id].Stale)
                        {
                            limitIssues[id] = "Codex вернул неполные данные о лимитах.";
                        }
                    }
                    catch (Exception error) when (!cts.IsCancellationRequested)
                    {
                        if (error is LoginRequired) needsLogin.Add(id);
                        limitIssues[id] = error switch
                        {
                            PrismException known => known.Message,
                            IOException => "Сбой чтения данных Codex.",
                            UnauthorizedAccessException => "Нет доступа к локальным файлам.",
                            System.Text.Json.JsonException => "Некорректный ответ Codex.",
                            _ => "Ошибка обновления лимитов."
                        };
                        limits[id] = limitCache.Update(id, null, last?.Plan, DateTimeOffset.UtcNow);
                    }
                }
                finally { pool.Release(); }
            }));
            limitCache.Save(sessions.Select(s => s.Profile.Id));
            message = completion?.Invoke() ?? "";
            if (readOnly && completion == null) message = "Вход доступен только для просмотра. Для переключения нужен файловый режим Codex.";
            if (warning != null) message += " " + warning;
        }
        catch (OperationCanceledException) { message = "Операция отменена."; }
        catch (PrismException ex) { message = ex.Message; }
        catch (CryptographicException) { message = "Не удалось открыть хранилище. Проверьте пользователя и связку ключей."; }
        catch (Exception) { message = "Ошибка операции. Проверьте Codex и доступ к локальным файлам."; }
        finally
        {
            login = switching = profileOperation = false;
            operation = null;
            if (closeAfterOperation) Close();
            else if (pendingRefresh && timer.IsEnabled && !cts.IsCancellationRequested)
            {
                pendingRefresh = false;
                Refresh();
            }
            else RenderPage();
        }
    }
}
