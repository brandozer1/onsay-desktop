// HandWindow.cs - Onsay's own pointer on the screen: a click-through arrowhead in his blue that glides where he points,
// and a capital I, a text cursor, while he types. It is not the person's real pointer, which never moves, so they stay
// in control. The mouse ability (desktop/abilities/mouse/) does the real clicking; this is the picture of it. Brought back
// from the old app (../onsay-desktop, src/Windows/HandWindow.cs).
//
// 1. Glide(from, to, ms, bend, text)   eases along a bowed curve, drawn each frame by the clock; a newer glide takes over
// 2. GlideTo(x, y, ms, bend)           glide from where it is now to a screen point, in real pixels
// 3. Press(times)                      a squeeze and a ripple where he clicked, once per click
// 4. Type()                            the text cursor ticks, then turns back into the arrow once typing stops
// 5. At, Awake                         where the tip is and whether it shows, for him to watch
//    Rest()                            fades out where it is
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using static Onsay.Desktop.ChatWindow;
using static Onsay.Desktop.Native;

namespace Onsay.Desktop;

sealed class HandWindow : Window
{
    // Where the arrow's tip sits inside the window, in DIPs.
    const double SpotX = 20;
    const double SpotY = 40;
    static readonly TimeSpan Idle = TimeSpan.FromSeconds(4);   // still this long, it fades out where it is

    // Drawn around the tip at 0,0, the I around its middle. Round joins on a thick stroke keep them soft and cartoonish.
    readonly Path arrow = Draw("M0,0 L0,21 L6,16 L15.5,15.5 Z");
    readonly Path beam = Draw("M-8,-15 L8,-15 L8,-9 L3.6,-9 L3.6,9 L8,9 L8,15 L-8,15 L-8,9 L-3.6,9 L-3.6,-9 L-8,-9 Z");
    readonly ScaleTransform pulse = new();
    readonly Ellipse ripple = new() { Width = 28, Height = 28, StrokeThickness = 2.5, Stroke = Accent, Opacity = 0 };
    readonly DispatcherTimer idle;
    readonly DispatcherTimer typed;
    readonly IntPtr hwnd;
    readonly System.Diagnostics.Stopwatch clock = new();
    (POINT from, POINT to, double ms, double cx, double cy)? trip;   // the glide under way, drawn each frame
    TaskCompletionSource<bool>? arrived;

    public HandWindow()
    {
        Bare(this);
        Width = 200;
        Height = 80;
        Opacity = 0;

        var hand = new Canvas
        {
            Children = { arrow, beam },
            RenderTransform = pulse,
            Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1.5, Opacity = 0.3 },
        };
        Shape(text: false);
        Canvas.SetLeft(hand, SpotX);
        Canvas.SetTop(hand, SpotY);
        Canvas.SetLeft(ripple, SpotX - 14);
        Canvas.SetTop(ripple, SpotY - 14);
        Content = new Canvas { Children = { ripple, hand } };

        hwnd = ClickThrough(this);
        idle = new DispatcherTimer { Interval = Idle };
        idle.Tick += (_, _) => { idle.Stop(); Sleep(600); };
        typed = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        typed.Tick += (_, _) => { typed.Stop(); Shape(text: false); };
        Show();
    }

    // 5.
    public POINT At { get; private set; }
    public bool Awake { get; private set; }

    // The tip goes at p, in real pixels.
    void Put(POINT p)
    {
        At = p;
        double k = VisualTreeHelper.GetDpi(this).DpiScaleX;
        Place(hwnd, new POINT(p.X - (int)Math.Round(SpotX * k), p.Y - (int)Math.Round(SpotY * k)));
    }

    void Fade(double to, int ms) => BeginAnimation(OpacityProperty, new DoubleAnimation(to, new Duration(TimeSpan.FromMilliseconds(ms))));

    static Path Draw(string data) => new() { Data = Geometry.Parse(data), Fill = Card, Stroke = Accent, StrokeThickness = 3, StrokeLineJoin = PenLineJoin.Round };

    void Shape(bool text)
    {
        arrow.Visibility = text ? Visibility.Collapsed : Visibility.Visible;
        beam.Visibility = text ? Visibility.Visible : Visibility.Collapsed;
    }

    // Seen again: it fades in where it is, never jumping in from somewhere else.
    void Wake()
    {
        idle.Stop();
        idle.Start();
        if (Awake) return;
        Awake = true;
        Fade(1, 150);
    }

    void Sleep(int ms)
    {
        Awake = false;
        Fade(0, ms);
    }

    // 2. From where the tip is now (or the screen's middle the first time) to a screen point.
    public Task GlideTo(int x, int y, int ms, double bend)
    {
        var from = Awake || At.X != 0 || At.Y != 0 ? At : new POINT((int)SystemParameters.PrimaryScreenWidth / 2, (int)SystemParameters.PrimaryScreenHeight / 2);
        return Glide(from, new POINT(x, y), ms, bend, text: false);
    }

    /* 1. Eased along a quadratic curve bowed by bend pixels. Placed by the clock each frame, so a late frame never makes
          it stutter. A newer glide takes over midway. */
    public Task Glide(POINT from, POINT to, int ms, double bend, bool text)
    {
        arrived?.TrySetResult(true);
        typed.Stop();
        Shape(text);
        double dx = to.X - from.X;
        double dy = to.Y - from.Y;
        double span = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
        double controlX = from.X + dx / 2 - dy / span * bend;
        double controlY = from.Y + dy / 2 + dx / span * bend;
        trip = (from, to, Math.Max(1, ms), controlX, controlY);
        arrived = new TaskCompletionSource<bool>();
        Put(from);
        Wake();
        clock.Restart();
        CompositionTarget.Rendering -= Frame;
        CompositionTarget.Rendering += Frame;
        return arrived.Task;
    }

    void Frame(object? sender, EventArgs e)
    {
        if (trip is not { } g)
        {
            CompositionTarget.Rendering -= Frame;
            return;
        }
        double k = Math.Min(1, clock.Elapsed.TotalMilliseconds / g.ms);
        double t = (1 - Math.Cos(Math.PI * k)) / 2;
        double u = 1 - t;
        double x = u * u * g.from.X + 2 * u * t * g.cx + t * t * g.to.X;
        double y = u * u * g.from.Y + 2 * u * t * g.cy + t * t * g.to.Y;
        Put(new POINT((int)Math.Round(x), (int)Math.Round(y)));
        if (k < 1) return;
        trip = null;
        CompositionTarget.Rendering -= Frame;
        Wake();
        arrived?.TrySetResult(true);
    }

    // 3.
    public async void Press(int times)
    {
        Wake();
        for (int i = 0; i < Math.Max(1, times); i++)
        {
            var quick = new Duration(TimeSpan.FromMilliseconds(110));
            ScaleBoth(pulse, new DoubleAnimation(0.8, quick) { AutoReverse = true });
            var grow = new ScaleTransform(0.4, 0.4, 14, 14);
            ripple.RenderTransform = grow;
            ScaleBoth(grow, new DoubleAnimation(0.4, 1.4, new Duration(TimeSpan.FromMilliseconds(380))));
            ripple.BeginAnimation(OpacityProperty, new DoubleAnimation(0.9, 0, new Duration(TimeSpan.FromMilliseconds(380))));
            if (i + 1 < times) await Task.Delay(160);
        }
    }

    static void ScaleBoth(ScaleTransform scale, DoubleAnimation animation)
    {
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation.Clone());
    }

    // Rest: the run of actions stopped, so it fades out where it is.
    public void Rest()
    {
        trip = null;
        arrived?.TrySetResult(true);
        idle.Stop();
        Sleep(300);
    }

    // 4. A tick for each moment of typing, a quick nod of the I, the way a caret blinks while keys go in.
    public void Type()
    {
        Wake();
        Shape(text: true);
        typed.Stop();
        typed.Start();
        pulse.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.8, new Duration(TimeSpan.FromMilliseconds(90))) { AutoReverse = true });
    }
}
