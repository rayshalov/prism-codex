using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Automation;

namespace Prism;

internal sealed class PrismMark : Grid
{
    private static readonly int[] Edges = [62, 123, 154, 223, 312];
    internal static int Hit(double x, double width) =>
        x < 0 || width <= 0 ? -1 : Array.FindIndex(Edges, edge => x < edge * width / 312);

    private static readonly Lazy<Geometry[]> Letters = new(() => new[]{
        "M9 79 V10 H33 C60 10 60 44 33 44 H9",
        "M72 79 V10 H96 C123 10 123 44 96 44 H72 H93 L113 75",
        "M145 2 L133 78",
        "M209 25 C209 3 164 3 164 25 C164 43 210 35 210 54 C210 77 162 77 162 53",
        "M235 79 V10 H239 L269 69 L299 10 H303 V79"
    }.Select(StreamGeometry.Parse).ToArray());

    private sealed class Glyph(Geometry path, IPen pen) : Control
    {
        public override void Render(DrawingContext dc)
        {
            using var scale = dc.PushTransform(Matrix.CreateScale(Bounds.Width / 312, Bounds.Height / 80));
            dc.DrawGeometry(null, pen, path);
        }
    }

    internal PrismMark(bool dark)
    {
        Width = 219;
        Height = 56;
        Background = Brushes.Transparent;
        AutomationProperties.SetName(this, "Prism");
        var pen = new Pen(Brush.Parse(dark ? "#E0DED4" : "#0D0D0C"), 16, lineJoin: PenLineJoin.Round);
        var index = -1;
        var tracks = new List<Motion.Track>();
        foreach (var path in Letters.Value)
        {
            var glyph = new Glyph(path, pen) { Opacity = .87, IsHitTestVisible = false };
            Children.Add(glyph);
            tracks.Add(new(glyph));
        }
        void Animate(int i, bool selected)
        {
            if (i < 0) return;
            var glyph = Children[i];
            tracks[i].Play(selected ? 1 : 0, .27, 1.6, value =>
            {
                glyph.Opacity = Math.Clamp(.87 + .13 * value, 0, 1);
                if (!Motion.Reduced)
                    glyph.RenderTransform = new MatrixTransform(Matrix.CreateScale(1, 1 + .08 * value) * Matrix.CreateTranslation(0, -6 * value));
            }, .38, .72);
        }
        void Select(int next)
        {
            if (index == next) return;
            Animate(index, false);
            Animate(next, true);
            index = next;
        }

        PointerMoved += (_, e) => Select(Hit(e.GetPosition(this).X, Bounds.Width));
        PointerExited += (_, _) => Select(-1);
    }
}
