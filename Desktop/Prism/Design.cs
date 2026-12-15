using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Layout;
using Avalonia.Styling;

namespace Prism;

internal sealed class Horizon(bool dark) : Control
{
    public override void Render(DrawingContext dc)
    {
        var sky = new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft,
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = {
                new(Color.Parse(dark ? "#555D5C" : "#B8C0BE"), 0),
                new(Color.Parse(dark ? "#282826" : "#DEDCD6"), 0.63),
                new(Color.Parse(dark ? "#0D0D0C" : "#F0EDE6"), 1)
            }
        };
        dc.FillRectangle(sky, new Rect(0, 0, Bounds.Width, 235));
        var glow = new RadialGradientBrush
        {
            GradientStops = {
                new(Color.Parse(dark ? "#557A7161" : "#8AFFFFFF"),0),
                new(Colors.Transparent,1)
            }
        };
        dc.FillRectangle(glow, new Rect(Bounds.Width * 0.1, 130, Bounds.Width * 0.85, 72));
        var tile = new DrawingGroup();
        using (var ctx = tile.Open())
        {
            var dot = new SolidColorBrush(Colors.Black, dark ? 0.28 : 0.095);
            ctx.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, 6, 6));
            ctx.DrawEllipse(dot, null, new Point(1, 1), 0.85, 0.85);
            ctx.DrawEllipse(dot, null, new Point(4, 4), 0.85, 0.85);
        }
        var brush = new DrawingBrush
        {
            Drawing = tile,
            TileMode = TileMode.Tile,
            DestinationRect = new RelativeRect(0, 0, 6, 6, RelativeUnit.Absolute)
        };
        using (dc.PushOpacityMask(new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft,
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new(Colors.White, 0), new(Colors.Transparent, 1) }
        }, new Rect(0, 0, Bounds.Width, 324)))
            dc.FillRectangle(brush, new Rect(0, 0, Bounds.Width, 324));
    }
}

internal sealed class Knot(IBrush ink) : Control
{
    public override void Render(DrawingContext context)
    {
        var strand = StreamGeometry.Parse("M 0 9.238 L -16 0 L -16 -14 A 13 13 0 0 1 7.1 -22.18");
        for (int i = 0; i < 6; i++)
        {
            using var transform = context.PushTransform(Matrix.CreateRotation(Math.PI * i / 3)
                * Matrix.CreateScale(0.55, 0.55) * Matrix.CreateTranslation(17, 17));
            context.DrawGeometry(null, new Pen(ink, 2.4, lineCap: PenLineCap.Round), strand);
        }
    }
}

internal sealed partial class Dashboard
{
    private bool Dark => ActualThemeVariant == ThemeVariant.Dark;
    private static IBrush Paint(string hex) => Brush.Parse(hex);
    private IBrush Ink => Paint(Dark ? "#F0EDE6" : "#171716");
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
            Background = primary ? Ink : Paint(Dark ? "#DA292929" : "#DDFDFDFD"),
            Foreground = primary ? Paper : Ink,
            BorderBrush = Tint,
            BorderThickness = new Thickness(1),
            Height = 34,
            Padding = new Thickness(11, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        button.Click += (_, _) => action();
        return button;
    }

    private Control Wordmark()
    {
        var mark = Stack(0, true);
        foreach (var ch in "PRISM")
        {
            var letter = Text(ch.ToString(), 61, true);
            letter.FontWeight = FontWeight.Black;
            letter.FontStyle = ch == 'I' ? FontStyle.Italic : FontStyle.Normal;
            letter.Classes.Add("letter");
            mark.Children.Add(letter);
        }
        return mark;
    }

    private Control Identity(Profile p, bool large)
    {
        var stack = Stack(3);
        if (large) stack.Children.Add(Text("С Е Й Ч А С   В   C O D E X", 10, true, Muted));
        var plan = limits.GetValueOrDefault(p.Id)?.Plan ?? p.Plan;
        var name = Text(p.Name, large ? 21 : 14, true);
        ToolTip.SetTip(name, p.Name);
        var badge = new Border
        {
            Background = Tint,
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 2),
            Child = Text(plan?.ToUpperInvariant() ?? "", 10, true),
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
            var email = Text(p.Email, 12, false, Muted);
            ToolTip.SetTip(email, p.Email);
            stack.Children.Add(email);
        }
        return stack;
    }

    private Control Meter(string name, Limit? quota, bool large, bool weekly)
    {
        var color = quota?.Remaining <= 15 ? Paint(Dark ? "#FF8870" : "#9F3821") :
            weekly ? Paint(Dark ? "#BEC8C5" : "#45504E") : Ink;
        var amount = quota == null ? "—" : quota.Remaining is > 0 and < 1 ? "<1%" : $"{Math.Floor(quota.Remaining)}%";
        var size = large ? 13 : 11;
        var stack = Stack(large ? 6 : 4);
        stack.Children.Add(Row("*,Auto", Text(name, size, true, Muted), Text(amount, size, true, color)));
        var bar = new Grid { Height = large ? 6 : 4, Background = Tint };
        var fraction = (quota?.Remaining ?? 0) / 100;
        bar.ColumnDefinitions.Add(new ColumnDefinition(fraction, GridUnitType.Star));
        bar.ColumnDefinitions.Add(new ColumnDefinition(1 - fraction, GridUnitType.Star));
        bar.Children.Add(new Border { Background = color, CornerRadius = new CornerRadius(3) });
        stack.Children.Add(bar);
        var reset = quota?.Reset?.ToLocalTime().ToString("dd MMM, HH:mm", System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));
        stack.Children.Add(Text(quota == null ? "Нет данных" : (large ? "Сброс " : "↻  ") + (reset ?? "—"), large ? 12 : 11, false, Muted));
        return stack;
    }

    private Control Meters(Profile profile, bool large)
    {
        var usage = limits.GetValueOrDefault(profile.Id);
        var bars = Row(large ? "*,34,*" : "*,20,*", Meter("5 ч", usage?.Hours, large, false),
            new Border(), Meter("Неделя", usage?.Week, large, true));
        if (usage?.Stale == true)
        {
            bars.Opacity = 0.65;
            ToolTip.SetTip(bars, "Не удалось обновить лимиты. Проверьте вход в этот аккаунт.");
        }
        return bars;
    }
}
