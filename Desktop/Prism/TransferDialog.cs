using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Text;

namespace Prism;

internal sealed partial class Dashboard
{
    private Control TransferButtons()
    {
        var tools = Stack(8, true);
        var history = ActionButton("История  ▾", () => { });
        var menu = new HistoryMenu();
        menu.Add("Синхронизация чатов…", SyncDialog);
        menu.Add("Экспорт чатов и проектов…", () => ChooseTransfer(true, true));
        menu.Add("Импорт чатов и проектов…", () => ChooseTransfer(false, true));
        history.Flyout = menu;
        history.Height = 26;
        history.FontSize = 11;
        history.IsEnabled = !preview && operation == null;
        tools.Children.Add(history);
        foreach (var exporting in new[] { false, true })
        {
            var button = ActionButton(exporting ? "↑  Экспорт" : "↓  Импорт", () => ChooseTransfer(exporting));
            button.Height = 26;
            button.FontSize = 11;
            button.IsEnabled = !preview && operation == null && (!exporting || profiles.Count > 0);
            tools.Children.Add(button);
        }
        if (preview || !OperatingSystem.IsWindows())
        {
            var storage = Text(preview ? "Примеры" : "Secret Service", 11, false, Muted);
            storage.Margin = new Thickness(8, 0, 0, 0);
            tools.Children.Add(storage);
        }
        return tools;
    }

    private async void ChooseTransfer(bool exporting, bool history = false)
    {
        if (preview || operation != null) return;
        timer.Stop();
        try
        {
            var ext = history ? "prismhistory" : "prism";
            var type = new FilePickerFileType(history ? "История Codex" : "Prism") { Patterns = ["*." + ext] };
            IStorageFile? selected;
            if (exporting)
            {
                selected = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = history ? "Экспорт чатов и проектов" : "Экспорт аккаунтов",
                    SuggestedFileName = history ? $"Codex-{DateTime.Now:yyyy-MM-dd-HHmmss}.prismhistory" : "Prism-accounts.prism",
                    DefaultExtension = ext,
                    FileTypeChoices = [type],
                    ShowOverwritePrompt = true
                });
            }
            else
            {
                var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = history ? "Импорт чатов и проектов" : "Импорт аккаунтов",
                    FileTypeFilter = [type],
                    AllowMultiple = false
                });
                selected = files.FirstOrDefault();
            }
            if (selected == null) return;
            using var file = selected;
            var path = file.TryGetLocalPath();
            if (path == null || !string.Equals(Path.GetExtension(path), "." + ext, StringComparison.OrdinalIgnoreCase))
                throw new PrismException($"Выберите локальный файл с расширением .{ext}.");
            var ids = profiles.Select(p => p.Id).ToArray();
            var options = await PasswordDialog(exporting, file.Name, ids.Length, history);
            if (options == null) return;
            var password = options.Password;
            if (history)
            {
                await HistoryTransfer(exporting, path, password, options.Scope);
                return;
            }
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

    private async Task<string?> ChooseFolder(string name, string source)
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = string.IsNullOrEmpty(source) ? "Рабочая папка для чатов без проекта" :
                $"Папка проекта «{name}» · исходная папка {source}",
            AllowMultiple = false
        });
        using var folder = picked.FirstOrDefault();
        return folder?.TryGetLocalPath();
    }

    private async Task HistoryTransfer(bool exporting, string path, string password, HistoryScope scope)
    {
        using var cts = new CancellationTokenSource();
        operation = cts;
        switching = !exporting;
        exportingHistory = exporting;
        message = exporting ? "Читаю историю Codex…" : "Проверяю историю…";
        RenderPage();
        try
        {
            void Progress(int n, int total) => Dispatcher.UIThread.Post(() =>
            {
                if (operation != cts) return;
                message = $"Перенос истории · чат {n} из {total}";
                if (n == 1 || n == total || n % 5 == 0) RenderPage();
            });
            async Task<string?> Folder(string name, string source) =>
                await Dispatcher.UIThread.InvokeAsync(() => ChooseFolder(name, source));
            message = await Task.Run(() => exporting
                ? runtime.ExportHistory(path, password, Progress, cts.Token, scope)
                : runtime.ImportHistory(path, password, Folder, Progress, cts.Token));
        }
        catch (OperationCanceledException) { message = "Перенос отменён."; }
        catch (PrismException ex) { message = ex.Message; }
        catch (Exception) { message = "Не удалось перенести историю. Проверьте доступ к файлу и версию Codex."; }
        finally
        {
            operation = null;
            switching = exportingHistory = false;
            if (IsVisible) RenderPage();
        }
    }

    private async Task<TransferOptions?> PasswordDialog(bool exporting, string filename, int count, bool history = false)
    {
        var dialog = new Window
        {
            Width = history && exporting ? 500 : 455,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            Background = Paper,
            Title = "Prism",
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var body = Stack(13);
        body.Margin = new Thickness(24);
        var title = history ? (exporting ? "Экспорт чатов и проектов" : "Импорт чатов и проектов") :
            (exporting ? "Экспорт аккаунтов" : "Импорт аккаунтов");
        body.Children.Add(Text(title, 21, true));
        body.Children.Add(Text(filename, 12, false, Muted));
        var info = Text(exporting
            ? $"Сохранённых аккаунтов в файле — {count}. Файл и пароль дают доступ к ним. Храните их отдельно."
            : "Открывайте только свой файл Prism. Существующие аккаунты и текущий вход останутся без изменений.", 13, false, Muted);
        if (history) info.Text = exporting
            ? "Текст локальных чатов, включая архив, проекты и пути к папкам. Файлы, вложения и вывод инструментов не копируются."
            : "Открывайте только свою историю. Выберите местные папки для проектов. Существующие чаты останутся без изменений.";
        info.TextWrapping = TextWrapping.Wrap;
        if (!history || !exporting) body.Children.Add(info);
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
        bool scopeValid = true;
        Func<HistoryScope> scope = () => new HistoryScope.All();

        var buttons = Stack(10, true);
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        var cancel = ActionButton("Отмена", () => dialog.Close());
        cancel.IsCancel = true;
        buttons.Children.Add(cancel);
        var confirm = ActionButton(exporting ? "Зашифровать и сохранить" : "Импортировать",
            () => dialog.Close(new TransferOptions(password.Text!, scope())), true);
        confirm.IsDefault = true;
        confirm.IsEnabled = false;
        buttons.Children.Add(confirm);
        void Validate()
        {
            var phrase = (password.Text ?? "").Normalize();
            var match = !exporting || phrase == (repeat.Text ?? "").Normalize();
            hint.Text = !match && !string.IsNullOrEmpty(repeat.Text) ? "Пароли не совпадают" : "Восстановить пароль от файла нельзя.";
            confirm.IsEnabled = scopeValid && match && !string.IsNullOrWhiteSpace(phrase) &&
                phrase.EnumerateRunes().Count() >= 12 && Encoding.UTF8.GetByteCount(phrase) <= 1024;
        }
        password.TextChanged += (_, _) => Validate();
        repeat.TextChanged += (_, _) => Validate();
        if (history && exporting) scope = AddHistoryPicker(dialog, body, ok => { scopeValid = ok; Validate(); });
        body.Children.Add(password);
        if (exporting) { body.Children.Add(repeat); body.Children.Add(hint); }
        body.Children.Add(buttons);
        dialog.Content = body;
        dialog.Opened += (_, _) => password.Focus();
        dialog.Opened += (_, _) => Motion.Entrance(dialog);
        try { return await dialog.ShowDialog<TransferOptions?>(this); }
        finally { password.Text = repeat.Text = ""; }
    }
}
