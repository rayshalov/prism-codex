using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Layout;
using SkiaSharp;

namespace Prism;

internal sealed class Horizon : Grid
{
    private static readonly Lazy<Bitmap> Screen = new(() =>
    {
        const int side = 192;
        var pixels = new byte[side * side * 4];
        uint seed = 107;
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                seed = unchecked(1664525 * seed + 1013904223);
                int noise = (int)(seed >> 24);
                int dx = (x + (y / 6 % 2) * 3) % 6 - 3, dy = y % 6 - 3;
                bool dot = dx * dx + dy * dy <= 2;
                int i = (y * side + x) * 4;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = (byte)(!dot && noise > 127 ? 255 : 0);
                pixels[i + 3] = (byte)(dot ? 82 : Math.Abs(noise - 128) / 8);
            }
        var bitmap = new WriteableBitmap(new PixelSize(side, side), new Vector(192, 192), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using var buffer = bitmap.Lock();
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, buffer.Address, pixels.Length);
        return bitmap;
    });

    private static LinearGradientBrush Mask(double middle, double bottom) => new()
    {
        StartPoint = RelativePoint.TopLeft,
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new(Colors.White,0), new(Color.FromArgb((byte)(255*middle),255,255,255),.5),
                          new(Color.FromArgb((byte)(255*bottom),255,255,255),1) }
    };

    // Rasterize the four blurred ellipses once. Scaling the texture avoids a
    // full-window blur on each frame during the palette crossfade.
    private sealed class Mist(bool dark) : Control
    {
        private static readonly Lazy<Bitmap> Night = new(() => Create(true));
        private static readonly Lazy<Bitmap> Day = new(() => Create(false));

        private static Bitmap Create(bool dark)
        {
            const int width = 867;
            using var raster = new SKBitmap(width, 400, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var canvas = new SKCanvas(raster);
            canvas.Clear(SKColors.Transparent);
            void Cloud(SKColor color, double opacity, float w, float height, float x, float y, float angle, float blur)
            {
                using var mask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, blur);
                using var paint = new SKPaint
                {
                    Color = color.WithAlpha((byte)(opacity * 255)),
                    MaskFilter = mask,
                    IsAntialias = true
                };
                canvas.Save();
                canvas.Translate(x * width, y);
                canvas.RotateDegrees(angle);
                canvas.DrawOval(0, 0, width * w / 2, height / 2, paint);
                canvas.Restore();
            }
            var ground = dark ? new SKColor(13, 13, 12) : new SKColor(240, 237, 230);
            Cloud(ground, 1, 1.1f, 224, 0, 190, 19, 28);
            Cloud(ground, 1, 1.1f, 224, 1, 190, -19, 28);
            Cloud(dark ? new SKColor(138, 128, 110) : new SKColor(158, 150, 135), .45, .85f, 40, .57f, 168, 0, 22);
            Cloud(SKColors.White, dark ? .4 : .85, .55f, 8, .56f, 168, 0, 8);
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, raster.GetPixels(),
                new PixelSize(width, 400), new Vector(96, 96), raster.RowBytes);
        }

        public override void Render(DrawingContext dc) =>
            dc.DrawImage((dark ? Night : Day).Value, new Rect(Bounds.Size));
    }

    internal Horizon(bool dark)
    {
        ClipToBounds = true;
        var ground = Brush.Parse(dark ? "#0D0D0C" : "#F0EDE6");
        Children.Add(new Border { Background = ground, Opacity = .94 });
        Children.Add(new Border
        {
            Height = 212,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Brush.Parse(dark ? "#525959" : "#B8BFBD"),
            OpacityMask = Mask(.85, 0)
        });
        Children.Add(new Mist(dark) { Height = 400, VerticalAlignment = VerticalAlignment.Top });
        Children.Add(new Border
        {
            Background = new ImageBrush(Screen.Value)
            {
                TileMode = TileMode.Tile,
                Stretch = Stretch.Fill,
                DestinationRect = new RelativeRect(0, 0, 96, 96, RelativeUnit.Absolute)
            },
            Opacity = dark ? 1 : .34,
            OpacityMask = Mask(dark ? .73 : .32, dark ? .14 : .06)
        });
    }
}
