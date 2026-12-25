using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Prism;

internal sealed partial class Dashboard
{
    private readonly BrowserPreferences browserPreferences = new(Paths.Root);

    private async void BrowserLogin(Profile? expected = null, bool settings = false)
    {
        if (operation != null) return;
        if (!OperatingSystem.IsWindows())
        {
            StartBrowserLogin(expected, LoginBrowser.SystemDefault, false);
            return;
        }
        var choices = LoginBrowser.Installed();
        var saved = preview ? null : browserPreferences.Choice(expected?.Id, choices);
        if (!settings && saved != null)
        {
            StartBrowserLogin(expected, saved, false);
            return;
        }

        timer.Stop();
        var dialog = new Window
        {
            Title = "Браузер для входа", Width = 430, SizeToContent = SizeToContent.Height,
            CanResize = false, Background = Paper, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var body = Stack(13);
        body.Margin = new Thickness(22);
        body.Children.Add(Row("*,Auto", Text("Браузер для входа", 20, true),
            new PrismMark(Dark) { Width = 98, Height = 26 }));
        body.Children.Add(Text(expected?.Name ?? "Добавление аккаунта Codex", 13, true, Muted));
        var options = Stack(3);
        LoginBrowser? selection = settings ? saved : LoginBrowser.SystemDefault;
        void Option(LoginBrowser? browser)
        {
            var radio = new RadioButton
            {
                Content = browser?.Label ?? "Спрашивать каждый раз", Foreground = Ink,
                IsChecked = selection == browser, GroupName = "browser", MinHeight = 34,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            radio.IsCheckedChanged += (_, _) => { if (radio.IsChecked == true) selection = browser; };
            options.Children.Add(radio);
        }
        if (settings) Option(null);
        foreach (var browser in choices) Option(browser);
        body.Children.Add(new Border
        {
            Background = Tint, BorderBrush = Tint, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 6), Child = options
        });
        var remember = new CheckBox { Content = "Запомнить выбор для этого аккаунта", Foreground = Ink };
        if (!settings) body.Children.Add(remember);
        var remove = settings && expected != null && expected.Id != active?.Id;
        var left = ActionButton("Удалить вход…", () => dialog.Close("remove"));
        left.IsVisible = remove;
        left.HorizontalAlignment = HorizontalAlignment.Left;
        var cancel = ActionButton("Отмена", () => dialog.Close());
        cancel.IsCancel = true;
        var confirm = ActionButton(settings ? "Сохранить" : "Продолжить", () => dialog.Close("ok"), true);
        confirm.IsDefault = true;
        body.Children.Add(Row("*,Auto,8,Auto", left, cancel, new Border(), confirm));
        dialog.Content = new Grid { Children = { new Horizon(Dark) { IsHitTestVisible = false }, body } };
        dialog.Opened += (_, _) => Motion.Entrance(dialog);
        string? answer;
        try { answer = await dialog.ShowDialog<string?>(this); }
        finally { if (!preview && IsVisible) timer.Start(); }
        if (answer == "remove" && remove) { Confirm(expected!, true); return; }
        if (answer != "ok") return;
        if (settings && expected != null)
        {
            message = preview ? "Демонстрация. Настройки не изменены." :
                !browserPreferences.Save(expected.Id, selection) ? "Не удалось сохранить выбор браузера." :
                selection == null ? "Prism будет спрашивать браузер при каждом входе." :
                $"Браузер для входа · {selection.Label}";
            RenderPage();
        }
        else if (selection != null) StartBrowserLogin(expected, selection, remember.IsChecked == true);
    }

    private void StartBrowserLogin(Profile? expected, LoginBrowser browser, bool remember)
    {
        var status = "";
        Run("Вход в браузере…", async token =>
        {
            await runtime.Check();
            var result = await runtime.Login(token, browser.Open);
            if (expected != null && result.Profile.Id != expected.Id)
                throw new PrismException("В браузере выбран другой аккаунт. Сохранённый вход не изменён.");
            store.Import(result);
            if (remember && !browserPreferences.Save(result.Profile.Id, browser))
                status = "Вход сохранён. Не удалось запомнить браузер.";
        }, isLogin: true, completion: () => status);
    }
}
