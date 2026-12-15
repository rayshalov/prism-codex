using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Prism;

internal sealed partial class Dashboard
{
    private sealed record TransferOptions(string Password, HistoryScope Scope);

    private Func<HistoryScope> AddHistoryPicker(Window dialog, StackPanel body, Action<bool> allow)
    {
        var mode = new ComboBox
        {
            ItemsSource = new[] { "Все локальные чаты и проекты", "Текущий аккаунт", "Выбрать чаты" },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Foreground = Ink,
            Background = Tint,
            FontSize = 13
        };
        var detail = Text("", 12, false, Muted);
        detail.TextWrapping = TextWrapping.Wrap;
        var selection = Stack(7);
        var search = new TextBox
        {
            Watermark = "Поиск по названию или проекту",
            FontSize = 13,
            Foreground = Ink,
            Background = Tint,
            BorderBrush = Tint
        };
        var count = Text("", 12, false, Muted);
        selection.Children.Add(Row("*,12,Auto", search, new Border(), count));
        var list = Stack(1);
        list.VerticalAlignment = VerticalAlignment.Top;
        selection.Children.Add(new ScrollViewer { Height = 162, Content = list, Background = Tint });
        body.Children.Add(mode);
        body.Children.Add(detail);
        body.Children.Add(selection);
        List<HistoryChoice>? choices = null;
        var ids = new HashSet<string>();
        var loading = false;
        var cancelled = new CancellationTokenSource();
        dialog.Closed += (_, _) => { cancelled.Cancel(); cancelled.Dispose(); };

        void RefreshCount()
        {
            count.Text = $"Выбрано — {ids.Count}";
            allow(mode.SelectedIndex is 0 or 1 || ids.Count > 0);
        }

        void Draw()
        {
            list.Children.Clear();
            if (choices == null)
            {
                list.Children.Add(Text(loading ? "Загружаю список…" : "Не удалось получить чаты. Проверьте версию Codex.", 12, false, Muted));
                return;
            }
            var term = search.Text?.Trim() ?? "";
            foreach (var chat in choices)
            {
                if (!chat.Title.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                    chat.Project?.Contains(term, StringComparison.OrdinalIgnoreCase) != true) continue;
                var title = Text(chat.Title, 13, true);
                ToolTip.SetTip(title, chat.Title);
                var date = chat.Updated is > 0 and < 253402300800 ?
                    DateTimeOffset.FromUnixTimeSeconds(chat.Updated).LocalDateTime.ToString("d") : "";
                var subtitle = (chat.Project ?? "Без проекта") + (chat.Archived ? " · Архив" : "");
                var labels = Stack(2);
                labels.Children.Add(title);
                labels.Children.Add(Row("*,Auto", Text(subtitle, 11, false, Muted), Text(date, 11, false, Muted)));
                var check = new CheckBox
                {
                    IsChecked = ids.Contains(chat.Id),
                    Content = labels,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(6, 5)
                };
                check.IsCheckedChanged += (_, _) =>
                {
                    if (check.IsChecked == true) ids.Add(chat.Id); else ids.Remove(chat.Id);
                    RefreshCount();
                };
                list.Children.Add(check);
            }
            if (list.Children.Count == 0) list.Children.Add(Text("Чаты не найдены", 12, false, Muted));
        }

        async void ChangeMode()
        {
            selection.IsVisible = mode.SelectedIndex == 2;
            detail.IsVisible = !selection.IsVisible;
            detail.Text = mode.SelectedIndex == 0
                ? "Все доступные локальные чаты и проекты на компьютере, включая другие аккаунты и архив."
                : "Чаты, видимые текущему аккаунту Codex, и связанные проекты.";
            RefreshCount();
            if (!selection.IsVisible || choices != null || loading) return;
            loading = true;
            Draw();
            var token = cancelled.Token;
            try { choices = await Task.Run(() => runtime.HistoryChoices(token), token); }
            catch (Exception) { choices = null; }
            finally
            {
                loading = false;
                if (!token.IsCancellationRequested) Draw();
            }
        }

        search.TextChanged += (_, _) => Draw();
        mode.SelectionChanged += (_, _) => ChangeMode();
        ChangeMode();
        return () => mode.SelectedIndex switch
        {
            0 => new HistoryScope.All(),
            1 => new HistoryScope.Current(),
            _ => new HistoryScope.Selected(new HashSet<string>(ids))
        };
    }
}
