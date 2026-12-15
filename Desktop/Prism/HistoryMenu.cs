using Avalonia.Controls;
using Avalonia.Media;
using System.ComponentModel;

namespace Prism;

internal sealed class HistoryMenu : MenuFlyout
{
    private Control? surface;
    private Motion.Track? animation;
    private bool closing;
    private bool finish;
    private Action? command;

    internal void Add(string title, Action run)
    {
        var item = new MenuItem { Header = title, Height = 34, FontSize = 13 };
        item.Click += (_, _) =>
        {
            if (closing || command != null) return;
            command = run;
            Hide();
        };
        Items.Add(item);
    }

    protected override Control CreatePresenter()
    {
        surface = base.CreatePresenter();
        surface.Width = surface.MinWidth = surface.MaxWidth = 264;
        surface.Opacity = 0;
        return surface;
    }

    private void Frame(double visible)
    {
        if (surface == null) return;
        var hidden = 1 - visible;
        surface.Opacity = visible;
        surface.RenderTransform = new TranslateTransform(0, -6 * hidden);
        surface.Effect = hidden > 0 ? new BlurEffect { Radius = 4 * hidden } : null;
    }

    protected override void OnOpened()
    {
        base.OnOpened();
        if (surface == null) return;
        surface.IsHitTestVisible = true;
        Frame(0);
        animation = new Motion.Track(surface);
        animation.Play(1, .30, 0, Frame);
    }

    protected override void OnClosing(CancelEventArgs args)
    {
        base.OnClosing(args);
        if (args.Cancel || finish || Motion.Reduced || surface == null || animation == null) return;
        args.Cancel = true;
        if (closing) return;
        closing = true;
        surface.IsHitTestVisible = false;
        animation.Play(0, .18, 0, value =>
        {
            Frame(value);
            if (value > 0) return;
            finish = true;
            Hide();
        });
    }

    protected override void OnClosed()
    {
        animation?.Stop();
        animation = null;
        closing = finish = false;
        var run = command;
        command = null;
        base.OnClosed();
        if (run != null) Avalonia.Threading.Dispatcher.UIThread.Post(run);
    }
}
