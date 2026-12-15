using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;

namespace Prism;

internal sealed partial class Dashboard
{
    private Border? selector;
    private Action? updateSelector;
    private Border ThemePicker()
    {
        if (selector != null) return selector;
        var items = Stack(2, true);
        var indicator = new Border
        {
            Width = 31,
            Height = 29,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1),
            BorderBrush = Paint("#40FFFFFF"),
            BoxShadow = BoxShadows.Parse("0 1 3 #1A000000")
        };
        selector = new Border
        {
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(3),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 12, 193, 0),
            Child = new Grid { Children = { indicator, items } }
        };
        ThemeVariant[] themes = [ThemeVariant.Default, ThemeVariant.Light, ThemeVariant.Dark];
        string[] labels = ["Системная", "Светлая", "Тёмная"];
        string[] paths = [
            "M8 1 A7 7 0 1 0 8 15 A7 7 0 1 0 8 1 M8 1 V15 A7 7 0 0 0 8 1",
            "M8 4 A4 4 0 1 0 8 12 A4 4 0 1 0 8 4 M8 0 V2 M8 14 V16 M0 8 H2 M14 8 H16 M2.3 2.3 L3.8 3.8 M12.2 12.2 L13.7 13.7 M2.3 13.7 L3.8 12.2 M12.2 3.8 L13.7 2.3",
            "M9 1 A7 7 0 1 0 14.5 11 A6.6 6.6 0 0 1 9 1"
        ];
        int Index() => Math.Max(0, Array.IndexOf(themes, Application.Current!.RequestedThemeVariant));
        var selected = Index();
        var offset = new TranslateTransform(33 * selected, 0);
        indicator.RenderTransform = offset;
        var slide = new Motion.Track(indicator);
        bool flip = false;
        updateSelector = () =>
        {
            selector.Background = Tint;
            indicator.Background = Paint(Dark ? "#CC292929" : "#DBFFFFFF");
            int next = Index();
            if (next == selected) return;
            var from = offset.X;
            selected = next;
            var start = slide.Value;
            flip = !flip;
            double target = flip ? 1 : 0;
            if (start == target) { slide.Stop(); offset.X = next * 33; }
            else slide.Play(target, .24, 1.6, v => offset.X = from + (next * 33 - from) * (v - start) / (target - start), .37, .82);
        };
        foreach (var i in Enumerable.Range(0, 3))
        {
            var icon = new Avalonia.Controls.Shapes.Path
            {
                Width = 16,
                Height = 16,
                Data = StreamGeometry.Parse(paths[i]),
                StrokeThickness = 1.35,
                StrokeLineCap = PenLineCap.Round
            };
            var button = new Button
            {
                Content = icon,
                Height = 29,
                Width = 31,
                Background = Brushes.Transparent,
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(16)
            };
            Motion.Press(button, true);
            var hover = new Motion.Track(icon);
            void Update(double value)
            {
                var ink = i == selected || value > .5 ? Ink : Muted;
                icon.Stroke = ink;
                if (i != 1) icon.Fill = ink;
                double scale = Motion.Reduced ? 1 : i == selected ? 1.09 : 1 + .05 * value;
                icon.RenderTransform = new ScaleTransform(scale, scale);
            }
            updateSelector += () => Update(hover.Value);
            button.PointerEntered += (_, _) => hover.Play(1, .14, .7, Update);
            button.PointerExited += (_, _) => hover.Play(0, .14, .7, Update);
            button.Click += (_, _) => SelectTheme(themes[i]);
            ToolTip.SetTip(button, labels[i]);
            Avalonia.Automation.AutomationProperties.SetName(button, labels[i]);
            items.Children.Add(button);
        }
        updateSelector();
        return selector;
    }
}
