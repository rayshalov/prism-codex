using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Layout;
using Avalonia.Styling;

namespace Prism;

internal sealed class Knot(IBrush ink) : Control
{
    public override void Render(DrawingContext context)
    {
        var strand = StreamGeometry.Parse("M 0 9.238 L -16 0 L -16 -14 A 13 13 0 0 1 7.1 -22.18");
        for (int i = 0; i < 6; i++)
        {
            using var transform = context.PushTransform(Matrix.CreateRotation(Math.PI * i / 3)
                * Matrix.CreateScale(0.55, 0.55) * Matrix.CreateTranslation(16, 16));
            context.DrawGeometry(null, new Pen(ink, 2.4, lineCap: PenLineCap.Round), strand);
        }
    }
}

internal sealed partial class Dashboard
{
    private bool Dark => ActualThemeVariant == ThemeVariant.Dark;
    private static IBrush Paint(string hex) => Brush.Parse(hex);
    private IBrush Ink => Paint(Dark ? "#F0EDE6" : "#0D0D0C");
    private IBrush Paper => Paint(Dark ? "#0D0D0C" : "#F0EDE6");
    private IBrush Muted => Paint(Dark ? "#C1C1BC" : "#50514F");
    private IBrush Tint => Paint(Dark ? "#1BFFFFFF" : "#17000000");

    private static StackPanel Stack(double gap, bool row = false) => new()
    {
        Spacing = gap,
        Orientation = row ? Orientation.Horizontal : Orientation.Vertical,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static Grid Row(string columns, params Control[] children)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(columns) };
        for (var i = 0; i < children.Length; i++)
        {
            Grid.SetColumn(children[i], i);
            grid.Children.Add(children[i]);
        }
        return grid;
    }

    private TextBlock Text(string text, double size = 13, bool bold = false, IBrush? color = null) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        Foreground = color ?? Ink,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private Button ActionButton(string caption, Action action, bool primary = false)
    {
        var button = new Button
        {
            Content = caption,
            Background = primary ? Ink : Paint(Dark ? "#E0292929" : "#E0FAFAFA"),
            Foreground = primary ? Paper : Ink,
            BorderBrush = Tint,
            BorderThickness = new Thickness(1),
            Height = 34,
            Padding = new Thickness(11, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        Motion.Press(button);
        button.Click += (_, _) => action();
        return button;
    }

    private Control Identity(Profile p, bool large)
    {
        var stack = Stack(4);
        if (large) stack.Children.Add(Text("СЕЙЧАС В CODEX", 9, true, Muted));
        var plan = limits.GetValueOrDefault(p.Id)?.Plan ?? p.Plan;
        var name = Text(p.Name, large ? 20 : 14, true);
        ToolTip.SetTip(name, p.Name);
        var badge = new Border
        {
            Background = Tint,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(7, 3),
            Child = Text(plan?.ToUpperInvariant() ?? "", 9, true),
            IsVisible = plan != null,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 100,
            Margin = new Thickness(8, 0, 0, 0)
        };
        var heading = Row("*,Auto", name, badge);
        heading.HorizontalAlignment = HorizontalAlignment.Left;
        stack.Children.Add(heading);
        if (p.Email != null)
        {
            var email = Text(p.Email, large ? 12 : 11, false, Muted);
            ToolTip.SetTip(email, p.Email);
            stack.Children.Add(email);
        }
        return stack;
    }

    private readonly Dictionary<(string, bool, bool), double> meterValues = [];
    private Control Meter(string id, string name, Limit? quota, bool large, bool weekly)
    {
        if (quota?.Reset <= DateTimeOffset.UtcNow) quota = null;
        var color = quota?.Remaining <= 15 ? Paint(Dark ? "#FF8870" : "#9F3821") :
            weekly ? Paint(Dark ? "#B3BAB8" : "#424D4A") : Ink;
        var amount = quota == null ? "—" : quota.Remaining is > 0 and < 1 ? "<1%" : $"{Math.Floor(quota.Remaining)}%";
        if (quota?.CachedAt != null) amount = "≈ " + amount;
        var size = large ? 13 : 11;
        var stack = Stack(large ? 7 : 5);
        var amountLabel = Text(amount, size, true, color);
        var issue = limitIssues.GetValueOrDefault(id);
        if (issue != null) Avalonia.Automation.AutomationProperties.SetHelpText(amountLabel, issue);
        stack.Children.Add(Row("*,Auto", Text(name, size, true, Muted), amountLabel));
        var bar = new Grid { Height = large ? 6 : 4, Background = Tint };
        var fraction = (quota?.Remaining ?? 0) / 100;
        bar.ColumnDefinitions.Add(new ColumnDefinition(fraction, GridUnitType.Star));
        bar.ColumnDefinitions.Add(new ColumnDefinition(1 - fraction, GridUnitType.Star));
        bar.Children.Add(new Border { Background = color, CornerRadius = new CornerRadius(3) });
        var key = (id, large, weekly);
        if (meterValues.TryGetValue(key, out var from) && from != fraction)
        {
            var fill = bar.Children[0];
            fill.RenderTransformOrigin = new RelativePoint(0, .5, RelativeUnit.Relative);
            bar.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
            bar.ColumnDefinitions[1].Width = new GridLength(0);
            fill.RenderTransform = new ScaleTransform(from, 1);
            bar.Loaded += (_, _) => new Motion.Track(bar).Play(1, .28, 1.1, t =>
                fill.RenderTransform = new ScaleTransform(from + (fraction - from) * t, 1), durationOverride: .40);
        }
        meterValues[key] = fraction;
        stack.Children.Add(bar);
        if (quota?.CachedAt is DateTimeOffset time)
        {
            var last = $"Последнее обновление {time.ToLocalTime():dd.MM HH:mm}";
            ToolTip.SetTip(stack, issue == null ? last : $"{issue}\n{last}");
        }
        var reset = quota?.Reset?.ToLocalTime().ToString("dd MMM, HH:mm", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
        stack.Children.Add(Text(quota == null ? "Нет данных" : (large ? "Сброс " : "↻  ") + (reset ?? "—"), large ? 12 : 11, false, Muted));
        return stack;
    }

    private Control Meters(Profile profile, bool large)
    {
        var usage = limits.GetValueOrDefault(profile.Id);
        var bars = Row(large ? "*,32,*" : "*,20,*", Meter(profile.Id, "5 ч", usage?.Hours, large, false),
            new Border(), Meter(profile.Id, "Неделя", usage?.Week, large, true));
        var issue = limitIssues.GetValueOrDefault(profile.Id);
        if (usage?.Stale == true || issue != null)
        {
            bars.Opacity = 0.73;
            ToolTip.SetTip(bars, issue ?? "Показаны последние полученные данные.");
        }
        if (!large) return bars;
        var panel = Stack(5);
        panel.Children.Add(bars);
        var notice = LimitRefresh.Notice(large, usage, issue);
        var note = Text(notice ?? "", 10, false, Muted);
        note.Height = 13;
        if (notice != null) ToolTip.SetTip(note, issue);
        panel.Children.Add(note);
        return panel;
    }
}
