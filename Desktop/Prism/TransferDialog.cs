using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Text;

namespace Prism;

internal sealed partial class Dashboard
{
    private Control TransferButtons()
    {
        var tools = Stack(8, true);
        foreach (var exporting in new[] { false, true })
        {
            var button = ActionButton(exporting ? "↑  Экспорт" : "↓  Импорт", () => ChooseTransfer(exporting));
            button.Height = 27;
            button.FontSize = 12;
            button.IsEnabled = !preview && operation == null && (!exporting || profiles.Count > 0);
            tools.Children.Add(button);
        }
        var storage = Text(preview ? "Примеры" : OperatingSystem.IsWindows() ? "Windows DPAPI" : "Secret Service", 11, false, Muted);
        storage.Margin = new Thickness(8, 0, 0, 0);
        tools.Children.Add(storage);
        return tools;
    }

    private async void ChooseTransfer(bool exporting)
    {
        if (preview || operation != null) return;
        timer.Stop();
        try
        {
            var type = new FilePickerFileType("Prism") { Patterns = ["*.prism"] };
            IStorageFile? selected;
            if (exporting)
            {
                selected = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Экспорт аккаунтов",
                    SuggestedFileName = "Prism-accounts.prism",
                    DefaultExtension = "prism",
                    FileTypeChoices = [type],
                    ShowOverwritePrompt = true
                });
            }
            else
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = "Импорт аккаунтов",
                    FileTypeFilter = [type],
                    AllowMultiple = false
                });
                selected = files.FirstOrDefault();
            }
            if (selected == null) return;
            using var file = selected;
            var path = file.TryGetLocalPath();
            if (path == null || !string.Equals(Path.GetExtension(path), ".prism", StringComparison.OrdinalIgnoreCase))
                throw new PrismException("Выберите локальный файл с расширением .prism.");
            var ids = profiles.Select(p => p.Id).ToArray();
            var password = await PasswordDialog(exporting, file.Name, ids.Length);
            if (password == null) return;
            string result = "";
            Run(exporting ? "Шифрую аккаунты…" : "Проверяю файл Prism…", token =>
            {
                token.ThrowIfCancellationRequested();
                if (exporting)
                {
                    store.ExportProfiles(ids, path, password);
                    result = $"Файл зашифрован. Сохранено аккаунтов — {ids.Length}.";
                }
                else
                {
                    var (added, skipped) = store.ImportProfiles(path, password);
                    result = $"Добавлено — {added}. Уже в Prism — {skipped}.";
                }
                return Task.CompletedTask;
            }, completion: () => result);
        }
        catch (Exception ex)
        {
            message = ex is PrismException ? ex.Message : "Не удалось выбрать файл Prism.";
            RenderPage();
        }
        finally { if (IsVisible) timer.Start(); }
    }

    private async Task<string?> PasswordDialog(bool exporting, string filename, int count)
    {
        var dialog = new Window
        {
            Width = 455,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            Background = Paper,
            Title = "Prism",
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var body = Stack(13);
        body.Margin = new Thickness(24);
        body.Children.Add(Text(exporting ? "Экспорт аккаунтов" : "Импорт аккаунтов", 21, true));
        body.Children.Add(Text(filename, 12, false, Muted));
        var info = Text(exporting
            ? $"Сохранённых аккаунтов в файле — {count}. Файл и пароль дают доступ к ним. Храните их отдельно."
            : "Открывайте только свой файл Prism. Существующие аккаунты и текущий вход останутся без изменений.", 13, false, Muted);
        info.TextWrapping = TextWrapping.Wrap;
        body.Children.Add(info);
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
        var password = Input(exporting ? "Новый пароль, минимум 12 символов" : "Пароль файла");
        var repeat = Input("Повторите пароль");
        var hint = Text("Восстановить пароль от файла нельзя.", 12, false, Muted);
        body.Children.Add(password);
        if (exporting) { body.Children.Add(repeat); body.Children.Add(hint); }
        var buttons = Stack(10, true);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var cancel = ActionButton("Отмена", () => dialog.Close());
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        var confirm = ActionButton(exporting ? "Зашифровать и сохранить" : "Импортировать",
            () => dialog.Close(password.Text), true);
        confirm.IsDefault = true;
        confirm.IsEnabled = false;
        buttons.Children.Add(confirm);
        void Validate(object? sender, TextChangedEventArgs e)
        {
            var phrase = (password.Text ?? "").Normalize();
            var match = !exporting || phrase == (repeat.Text ?? "").Normalize();
            hint.Text = !match && !string.IsNullOrEmpty(repeat.Text) ? "Пароли не совпадают" : "Восстановить пароль от файла нельзя.";
            confirm.IsEnabled = match && !string.IsNullOrWhiteSpace(phrase) &&
                phrase.EnumerateRunes().Count() >= 12 && Encoding.UTF8.GetByteCount(phrase) <= 1024;
        }
        password.TextChanged += Validate;
        repeat.TextChanged += Validate;
        body.Children.Add(buttons);
        dialog.Content = body;
        dialog.Opened += (_, _) => password.Focus();
        try { return await dialog.ShowDialog<string?>(this); }
        finally { password.Text = repeat.Text = ""; }
    }
}
