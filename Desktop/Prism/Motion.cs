using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Prism;

internal static class Motion
{
    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfoW(uint action, uint param, out int enabled, uint flags);
    internal static bool Reduced => OperatingSystem.IsWindows() &&
        SystemParametersInfoW(0x1042, 0, out var enabled, 0) && enabled == 0;

    internal static double Spring(double time, double response, double damping)
    {
        var phase = 2 * Math.PI * time / response;
        var k = Math.Sqrt(1 - damping * damping);
        return 1 - Math.Exp(-damping * phase) * (Math.Cos(k * phase) + damping / k * Math.Sin(k * phase));
    }

    internal static double Focus(double t)
    {
        // SwiftUI timingCurve(0.22, 0.1, 0.26, 1).
        if (t >= 1) return 1;
        double low = 0, high = 1;
        for (int i = 0; i < 12; i++)
        {
            var u = (low + high) / 2;
            if (u * (.66 + u * (-.54 + .88 * u)) < t) low = u;
            else high = u;
        }
        return low * (.3 + low * (2.4 - 1.7 * low));
    }

    internal sealed class Track(Control owner)
    {
        private DispatcherTimer? timer;
        internal void Stop() => timer?.Stop();
        internal double Value { get; private set; }
        private double phase;
        internal void Play(double target, double duration, double radius, Action<double> apply,
                           double response = 0, double damping = 0, double durationOverride = 0)
        {
            timer?.Stop();
            var start = Value;
            var initial = phase;
            var end = Math.Max(Math.Max(durationOverride, duration), response * 1.6);
            var clock = Stopwatch.StartNew();
            var ticker = timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            void Step()
            {
                var t = clock.Elapsed.TotalSeconds;
                var done = t >= end || TopLevel.GetTopLevel(owner) == null;
                var amount = done ? 1 : response > 0 ? Spring(t, response, damping) : 1 - Math.Pow(1 - t / end, 3);
                Value = start + (target - start) * amount;
                phase = done ? target : initial + (target - initial) * Focus(t / duration);
                owner.Effect = phase is > 0 and < 1 ? new BlurEffect { Radius = radius * Math.Sin(Math.PI * phase) } : null;
                apply(Value);
                if (done) ticker.Stop();
            }
            ticker.Tick += (_, _) => Step();
            if (Reduced) { end = 0; Step(); }
            else ticker.Start();
        }
    }

    internal static void Press(Button button, bool theme = false)
    {
        var track = new Track(button);
        button.PropertyChanged += (_, e) =>
        {
            if (e.Property != Button.IsPressedProperty) return;
            track.Play(button.IsPressed ? 1 : 0, theme ? .14 : .18, .8, value =>
            {
                var scale = Reduced ? 1 : 1 - (theme ? .13 : .04) * value;
                button.RenderTransform = new ScaleTransform(scale, scale);
                button.Opacity = Math.Clamp(1 - .3 * value, 0, 1);
            }, theme ? .24 : .27, theme ? .72 : .69);
        };
    }

    internal static void Entrance(Window window)
    {
        if (Reduced) return;

        // Apply to content, since a native window itself cannot be composited.
        if (window.Content is not Control root) return;
        root.Opacity = 0;
        new Track(root).Play(1, .50, 0, value =>
        {
            root.Opacity = value;
            root.Effect = value >= 1 ? null : new BlurEffect { Radius = 5 * (1 - value) };
        });
    }
}
