// BuddyWindow.cs - the window he lives in, hovering on the taskbar or wherever he was dropped, never taking focus.
//
// 1. SetOpen(on, focus)              the one place the chat opens or closes. He turns round so his back X closes it
// 2. Park(dropped, slide)            home: where he was dropped off the bar, or onto the bar nearest where he was dropped
// 3. MoveTo(p, slide)                jumps or slides him there
// 4. Put(p)                          puts him there now, and the chat with him too when it follows him
// 5. OnPress / OnDrag / OnRelease    a click opens or closes the chat, a drag carries him
// 6. Look()                          he follows the cursor, or his own pointer while it shows, and dozes when still
// 7. StepAside(on), Away(on)         hides while something is fullscreen, or while closed, and comes back
// 8. BuildMenu(tray)                 right click: open the chat, apps, settings, put him back, close, or on his face in
//                                    the notification area while closed: bring him back, quit
//                                    if it was open
// 10. Arrive()                       the moment sign in is done, he pops up out of the taskbar with a burst, as he dives
//                                    into the screen on the web page (website/src/pages/Connect.jsx)
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using Onsay.Character;
using static Onsay.Desktop.ChatWindow;
using static Onsay.Desktop.Native;

namespace Onsay.Desktop;

sealed class BuddyWindow : Window
{
    ////////// SIZES //////////

    // In DIPs. Box is his window, the room around Body is for hops and leans. EndMargin keeps him off the very ends of
    // the bar, Gap is between his body and the bar.
    const double Box = 96;
    const double Body = 64;
    const double EndMargin = 12;
    const double Gap = 3;
    const int StopHotKey = 1;   // Alt+Shift+O's hotkey id
    static readonly TimeSpan Drowsy = TimeSpan.FromMinutes(3);

    ////////// STATE //////////

    readonly OnsayView him = new() { Width = Body, Height = Body };
    readonly Border lift = new();                           // holds him, so he can rise without his own breathing transform
    readonly Canvas burst = new() { IsHitTestVisible = false };   // the dots and ring as he arrives
    readonly Settings settings = Settings.Load();
    readonly ChatWindow chat;
    readonly Stopwatch clock = Stopwatch.StartNew();
    IntPtr hwnd;
    bool open;       // the chat is open
    bool asleep;     // dozing, the cursor having been still
    bool aside;      // hidden while something is fullscreen
    bool away;       // closed: hidden until Onsay is opened again, while Onsay keeps running

    // Being held or dragged.
    bool pressed;
    bool dragging;
    POINT grab;
    RECT grabRect;
    POINT lastCursor;
    double lastMoveAt;
    Vector velocity;

    // Sliding home.
    Spring? slideX;
    Spring? slideY;
    double slideLast;

    // His own pointer on the screen, while he uses the mouse or keyboard.
    HandWindow? hand;

    // Watching the cursor.
    POINT seen;
    DateTime movedAt = DateTime.Now;

    public BuddyWindow()
    {
        Title = "Onsay";
        OnsayView.Paint(settings.Look ?? new());
        Bare(this);
        ShowActivated = false;
        Width = Height = Box;
        lift.Child = him;
        Content = new Grid { Children = { burst, lift } };
        Account.Changed += () =>
        {
            if (Account.Identity is not null) Dispatcher.BeginInvoke(Arrive);
        };
        chat = new ChatWindow(settings, Toggle, this);

        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, GWL_EXSTYLE, GetWindowLong(hwnd, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
            HwndSource.FromHwnd(hwnd).AddHook(WndProc);
            // The hook swallows the key on its own thread. The hotkey is there in case it cannot hook.
            StopKey.Start(() =>
            {
                chat.Stop();
                AbilityHost.Stop();
            });
            RegisterHotKey(hwnd, StopHotKey, MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, 'O');
        };
        Loaded += (_, _) =>
        {
            ShowSystemCursor();   // in case the app last ended while his pointer had Windows' own hidden
            if (chat.Regular) Hide();   // a plain window does not need him on screen
            Park(dropped: false);
            Bus.Watch(OnActed);
            Every(TimeSpan.FromMilliseconds(33), () =>
            {
                Look();
            });
            Every(TimeSpan.FromSeconds(1.5), () => StepAside(SomethingFullscreen()));
            him.React("greet");
            // The first time, he is set up, and then the chat opens. A regular window opens straight away
            // since there is no him to click.
            if (settings.SetUp != true) Later(() => SetupWindow.Open(settings, chat, () => Toggle(true)));
            else if (chat.Regular) Later(() => Toggle(true));
            Bus.Watch(TaskList.Hear);
            Link.Start();
            AbilityHost.Apply(settings);
        };
        DpiChanged += (_, _) =>
        {
            if (!dragging) Later(() => Park(dropped: false));
        };
        Closed += (_, _) =>
        {
            Tray(hwnd, false, "");
            Link.Stop();
            Application.Current.Shutdown();
        };

        MouseLeftButtonDown += OnPress;
        MouseMove += OnDrag;
        MouseLeftButtonUp += (_, _) => OnRelease(clicked: true);
        LostMouseCapture += (_, _) => OnRelease(clicked: false);
        ContextMenu = BuildMenu();
    }

    double Scale => VisualTreeHelper.GetDpi(this).DpiScaleX;
    int Px(double dips) => (int)Math.Round(dips * Scale);
    int Pad => Px((Box - Body) / 2);   // his window's room around his body, in pixels

    RECT Rect()
    {
        GetWindowRect(hwnd, out var r);
        return r;
    }

    // His window and his body in it, in pixels, for the chat to sit by and carry him with its top bar.
    internal RECT Frame() => Rect();
    internal RECT BodyRect() => Rect().Inset(Pad);

    void Later(Action a) => Dispatcher.BeginInvoke(a, DispatcherPriority.Background);

    void Every(TimeSpan gap, Action tick)
    {
        var t = new DispatcherTimer(DispatcherPriority.Background) { Interval = gap };
        t.Tick += (_, _) => tick();
        t.Start();
    }

    IntPtr WndProc(IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return (IntPtr)MA_NOACTIVATE;
        }
        if (msg == WM_HOTKEY && (int)wParam == StopHotKey) chat.Stop();
        if (msg == TrayClicked && (int)lParam == WM_LBUTTONUP) Away(false);
        if (msg == TrayClicked && (int)lParam == WM_RBUTTONUP)
        {
            var menu = BuildMenu(tray: true);
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            menu.IsOpen = true;
        }
        if (msg == TrayCreated && away) Tray(hwnd, true, "Onsay is running. Click to bring him back.");
        // The taskbar moved or resized, or a monitor came or went. Let Windows finish first.
        // The chat docking or coming off changes the work area too, so he walks off its strip or back home.
        bool workMoved = msg == WM_DISPLAYCHANGE || (msg == WM_SETTINGCHANGE && (int)wParam == SPI_SETWORKAREA);
        if (workMoved) Later(() =>
        {
            if (!dragging && !chat.Carrying) Park(dropped: false, slide: true);
        });
        return IntPtr.Zero;
    }

    ////////// 1. THE CHAT //////////

    // 1. focus false opens it without taking the keyboard, as when he comes back from using the computer.
    void SetOpen(bool on, bool focus = true)
    {
        open = on;
        if (!chat.Regular)
        {
            him.Turn(on);
            him.Express(on ? "neutral" : "happy");
        }
        if (on) FollowChat(focus);
        else chat.Dismiss();
    }

    // He stays above the chat, so even where it overlaps him he can always be grabbed.
    void FollowChat(bool focus)
    {
        var r = Rect();
        chat.Open(r.Inset(Pad), MonitorAt(r.Center, MONITOR_DEFAULTTONEAREST), focus);
        if (!chat.Regular) Raise(hwnd);
    }

    ////////// 2-4. WHERE HE SITS //////////

    // 2. Dropped on or near the bar he docks there, anywhere else he stays, kept on that screen. Never on the docked chat:
    //    where it would cover him he goes just outside it, with a little room.
    internal void Park(bool dropped, bool slide = false)
    {
        if (hwnd == IntPtr.Zero) return;
        var r = Rect();
        var body = r.Inset(Pad);
        if (dropped)
        {
            var here = MonitorAt(r.Center, MONITOR_DEFAULTTONEAREST);
            settings.MonitorX = here.rcMonitor.Center.X;
            settings.MonitorY = here.rcMonitor.Center.Y;
            if (Dock.OnBar(here, body, Px(24)))
            {
                settings.Along = Dock.AlongOf(here, new POINT(r.Left, r.Top), r.Width, r.Height, Px(EndMargin));
                settings.FreeX = null;
                settings.FreeY = null;
            }
            else
            {
                settings.FreeX = r.Left;
                settings.FreeY = r.Top;
            }
            settings.Save();
            slide = true;
        }
        POINT p;
        if (settings.FreeX is int x && settings.FreeY is int y)
        {
            var work = MonitorAt(new POINT(x + r.Width / 2, y + r.Height / 2), MONITOR_DEFAULTTONEAREST).rcWork;
            int inset = Pad;   // his padding may hang off the edge, his body may not
            int keptX = Compat.Clamp(x, work.Left - inset, work.Right - r.Width + inset);
            int keptY = Compat.Clamp(y, work.Top - inset, work.Bottom - r.Height + inset);
            p = new POINT(keptX, keptY);
        }
        else
        {
            var monitor = MonitorAt(new POINT(settings.MonitorX ?? 0, settings.MonitorY ?? 0), MONITOR_DEFAULTTOPRIMARY);
            p = Dock.Place(monitor, settings.Along, r.Width, r.Height, Px(EndMargin), Px((Box - Body) / 2 - Gap));
        }
        if (Reserved is { } card)
        {
            var at = new RECT { Left = p.X, Top = p.Y, Right = p.X + r.Width, Bottom = p.Y + r.Height }.Inset(Pad);
            var shift = Dock.Clear(MonitorAt(at.Center, MONITOR_DEFAULTTONEAREST).rcWork, at, card, Px(12));
            p = new POINT(p.X + shift.X, p.Y + shift.Y);
        }
        MoveTo(p, slide);
    }

    // 3. A slide on a spring, so being put back reads as him walking there.
    internal void MoveTo(POINT p, bool slide)
    {
        StopSlide();
        if (!slide || !SystemParameters.ClientAreaAnimation)
        {
            Put(p);
            return;
        }
        var r = Rect();
        slideX = new Spring(r.Left, (170, 24)) { Target = p.X };
        slideY = new Spring(r.Top, (170, 24)) { Target = p.Y };
        slideLast = 0;
        CompositionTarget.Rendering += Slide;
    }

    void Slide(object? sender, EventArgs e)
    {
        double now = clock.Elapsed.TotalSeconds;
        double dt = slideLast > 0 ? now - slideLast : 0.016;
        slideLast = now;
        bool movingX = slideX!.Step(dt);
        bool movingY = slideY!.Step(dt);
        bool far = Math.Abs(slideX.V - slideX.Target) > 0.5 || Math.Abs(slideY.V - slideY.Target) > 0.5;
        if ((movingX || movingY) && far)
        {
            Put(new POINT((int)Math.Round(slideX.V), (int)Math.Round(slideY.V)));
            return;
        }
        StopSlide();
        Put(new POINT((int)slideX.Target, (int)slideY.Target));
    }

    void StopSlide()
    {
        CompositionTarget.Rendering -= Slide;
    }

    // 4. He and the chat move in one go, so the chat never draws a frame behind him. Docked, the chat stays where it is.
    internal void Put(POINT p)
    {
        if (!open || !chat.FollowsHim)
        {
            Native.Place(hwnd, p);
            return;
        }
        var r = Rect();
        var body = new RECT { Left = p.X, Top = p.Y, Right = p.X + r.Width, Bottom = p.Y + r.Height }.Inset(Pad);
        PlaceTogether((hwnd, p), chat.Spot(body, MonitorAt(body.Center, MONITOR_DEFAULTTONEAREST)));
    }

    ////////// 5. CLICKS AND DRAGS //////////

    void OnPress(object sender, MouseButtonEventArgs e)
    {
        StopSlide();
        pressed = true;
        dragging = false;
        GetCursorPos(out grab);
        grabRect = Rect();
        lastCursor = grab;
        lastMoveAt = clock.Elapsed.TotalSeconds;
        velocity = default;
        CaptureMouse();
    }

    void OnDrag(object sender, MouseEventArgs e)
    {
        if (!pressed) return;
        GetCursorPos(out var c);
        if (!dragging && Math.Abs(c.X - grab.X) + Math.Abs(c.Y - grab.Y) < Px(5)) return;   // wobble on a click is still a click
        if (!dragging)
        {
            dragging = true;
            him.React("grabbed");
        }
        // Held where he was grabbed, in proportion, since crossing to a monitor of other scaling resizes his window.
        var r = Rect();
        double across = (double)r.Width / Math.Max(1, grabRect.Width);
        double down = (double)r.Height / Math.Max(1, grabRect.Height);
        int x = c.X - (int)Math.Round((grab.X - grabRect.Left) * across);
        int y = c.Y - (int)Math.Round((grab.Y - grabRect.Top) * down);
        Put(new POINT(x, y));

        // Smoothed, so one jerky event is not a lurch.
        double now = clock.Elapsed.TotalSeconds;
        var moved = new Vector(c.X - lastCursor.X, c.Y - lastCursor.Y);
        velocity = velocity * 0.6 + moved / Math.Max(0.004, now - lastMoveAt) / Scale * 0.4;
        lastCursor = c;
        lastMoveAt = now;
        him.Carry(velocity);
    }

    // clicked: the button came up on him. Losing the mouse to a menu, Alt+Tab or a prompt only ends a drag, never a click.
    void OnRelease(bool clicked)
    {
        if (!pressed) return;
        pressed = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (!dragging)
        {
            // A normal window is a window you focus, not a card he closes. His click brings it forward.
            if (clicked)
            {
                if (chat.Regular && open) chat.FocusWindow();
                else Toggle(!open || chat.Minimized);
            }
            return;
        }
        dragging = false;
        him.Carry(null);
        him.React("dropped");
        Park(dropped: true);
        if (open) Raise(hwnd);
    }

    // Onsay acting on this computer: an event to its mouse or keyboard place (from Onsay, never the person). His pointer
    // follows it, gliding and clicking, while the person's real mouse is left alone. The mouse ability does the real
    // clicking; this is only the picture of it, so it reads the same rich moves the ability does.
    Task OnActed(Heard heard)
    {
        // Only what Onsay is about to do, never a record of what the person did: his pointer should not follow their hand.
        if (heard.Seen) return Task.CompletedTask;
        var isMouse = heard.Place == "mouse";
        var isKeyboard = heard.Place == "keyboard";
        if (!isMouse && !isKeyboard) return Task.CompletedTask;
        JsonObject? action = null;
        try { action = heard.Fields; }
        catch (Exception) { }
        Dispatcher.BeginInvoke(async () =>
        {
            hand ??= new HandWindow();
            if (isKeyboard) { hand.Type(); return; }
            if (action is not null) await ShowMouse(action);
        });
        return Task.CompletedTask;
    }

    // Mirrors the mouse ability's control schema (desktop/abilities/mouse/Mouse.cs) as a glide and a click.
    async Task ShowMouse(JsonObject action)
    {
        if (hand is null) return;
        var move = action["move"] as JsonObject;
        var drag = action["drag"] as JsonObject;
        var ms = (int?)(action["ms"] ?? move?["ms"] ?? drag?["ms"]) ?? 0;
        var curve = $"{action["curve"] ?? move?["curve"] ?? drag?["curve"] ?? ""}";
        var explicitBend = (double?)(action["bend"] ?? move?["bend"] ?? drag?["bend"]);

        if (action["path"] is JsonArray path)
        {
            foreach (var step in path)
                if (PointOf($"{step}") is { } point) await hand.GlideTo(point.X, point.Y, ms > 0 ? ms : 260, Bend(curve, explicitBend, 60));
            return;
        }
        if (drag is not null)
        {
            if (PointOf($"{drag["from"]}") is { } from) await hand.GlideTo(from.X, from.Y, 180, 0);
            if (PointOf($"{drag["to"]}") is { } target) await hand.GlideTo(target.X, target.Y, GlideMs(ms, target), Bend(curve, explicitBend, 50));
            hand.Press(1);
            return;
        }
        var destination = PointOf($"{move?["to"] ?? action["to"] ?? action["at"]}");
        if (By($"{move?["by"]}") is { } delta) destination = new POINT(hand.At.X + delta.X, hand.At.Y + delta.Y);
        if (destination is { } where) await hand.GlideTo(where.X, where.Y, GlideMs(ms, where), Bend(curve, explicitBend, 0));
        if (action["click"] is not null || action["double"] is not null) hand.Press(action["double"] is not null ? 2 : 1);
    }

    static POINT? PointOf(string text)
    {
        if (text.Split(',') is [var sx, var sy] && int.TryParse(sx.Trim(), out var x) && int.TryParse(sy.Trim(), out var y)) return new POINT(x, y);
        return null;
    }

    static POINT? By(string text) => PointOf(text);

    // No duration given: one that looks natural for the distance, 150 to 900 ms.
    int GlideMs(int ms, POINT to)
    {
        if (ms > 0) return Math.Min(ms, 2500);
        var distance = hand is null ? 0 : Math.Sqrt(Math.Pow(to.X - hand.At.X, 2) + Math.Pow(to.Y - hand.At.Y, 2));
        return (int)Math.Min(900, Math.Max(150, distance * 1.1));
    }

    // "straight" is a straight line; "human", "arc" or nothing curved, bowed more over a longer move.
    static double Bend(string curve, double? explicitBend, double pathDefault)
    {
        if (explicitBend is { } given) return given;
        if (curve.Equals("straight", StringComparison.OrdinalIgnoreCase)) return 0;
        return pathDefault > 0 ? pathDefault : 40;
    }

    ////////// 6-7. WATCHING //////////

    // 6. Read from the system, so it works across the whole screen. While his own pointer shows, he watches that
    //    instead, so he looks at what he is doing.
    void Look()
    {
        if (aside || away || pressed) return;
        if (hand is { Awake: true } showing)
        {
            var mine = Rect();
            him.Watch(new Point((showing.At.X - (mine.Left + mine.Width / 2.0)) / Scale, (showing.At.Y - (mine.Top + mine.Height / 2.0)) / Scale));
            movedAt = DateTime.Now;
            asleep = false;
            return;
        }
        GetCursorPos(out var c);
        if (c.X == seen.X && c.Y == seen.Y)
        {
            if (!asleep && !open && DateTime.Now - movedAt > Drowsy)
            {
                asleep = true;
                him.React("idle");
            }
            return;
        }
        seen = c;
        movedAt = DateTime.Now;
        if (asleep)
        {
            asleep = false;
            him.React("wake");
        }
        var r = Rect();
        double fromCentreX = c.X - (r.Left + r.Width / 2.0);
        double fromCentreY = c.Y - (r.Top + r.Height / 2.0);
        him.Watch(new Point(fromCentreX / Scale, fromCentreY / Scale));
    }

    // 7.
    void StepAside(bool on)
    {
        if (on == aside || pressed) return;
        aside = on;
        if (!away) Hidden(on);
    }

    // 7. Closed, he goes to the notification area until clicked there, or Onsay is opened again (Program.cs), and
    //    Onsay keeps running, so your devices and apps can still use this computer. Quit stops it all.
    internal void Away(bool on)
    {
        if (on == away) return;
        away = on;
        Tray(hwnd, on, "Onsay is running. Click to bring him back.");
        if (!aside) Hidden(on);
        if (!on) Park(dropped: false);
    }

    void Hidden(bool on)
    {
        him.Paused = on;
        if (on)
        {
            SetOpen(false);
            Hide();
        }
        else Show();
    }

    // 7. The regular window is a plain desktop window: he stays out of the way while it is open, and comes back
    //    when the chat sits beside him again. The chat itself stays open across the switch.
    internal void Alongside(bool visible)
    {
        if (visible) { if (!away && !aside) Show(); }
        else { if (IsVisible) Hide(); }
    }

    ////////// 8. MENU //////////

    ContextMenu BuildMenu(bool tray = false)
    {
        static MenuItem Item(string header, Action click)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => click();
            return item;
        }
        if (tray)
        {
            return new ContextMenu
            {
                Style = (Style)Menus["Menu"],
                FontFamily = Ui,
                Resources = Menus,
                Items = { Item("Bring him back", () => Away(false)), new Separator(), Item("Quit Onsay", Close) },
            };
        }
        return new ContextMenu
        {
            Style = (Style)Menus["Menu"],
            FontFamily = Ui,
            Resources = Menus,
            Items =
            {
                Item("Open chat", () => Toggle(true)),
                Item("Settings", () => SettingsWindow.Open(settings, chat, "Settings")),
                new Separator(),
                Item("Put him back", () =>
                {
                    settings.Along = 1;
                    settings.MonitorX = null;
                    settings.MonitorY = null;
                    settings.FreeX = null;
                    settings.FreeY = null;
                    settings.Save();
                    Park(dropped: false, slide: true);
                }),
                new Separator(),
                Item("Close Onsay", () => Away(true)),
            },
        };
    }

    // The person opening or closing the chat.
    void Toggle(bool on) => SetOpen(on);

    ////////// 10. ARRIVING //////////

    // 10. A beat under the bar, then up past his place and down with a bounce, and a burst where he came through.
    void Arrive()
    {
        if (away || aside || chat.Regular || hwnd == IntPtr.Zero) return;
        var rise = new TranslateTransform(0, Box);
        lift.RenderTransform = rise;
        var up = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(950) };
        up.KeyFrames.Add(new DiscreteDoubleKeyFrame(Box, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        up.KeyFrames.Add(new DiscreteDoubleKeyFrame(Box, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(250))));
        up.KeyFrames.Add(new EasingDoubleKeyFrame(-16, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(520)), new CubicEase { EasingMode = EasingMode.EaseOut }));
        up.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(950)), new BounceEase { Bounces = 2, Bounciness = 3, EasingMode = EasingMode.EaseOut }));
        up.Completed += (_, _) =>
        {
            lift.RenderTransform = Transform.Identity;
            him.React("celebrate");
        };
        rise.BeginAnimation(TranslateTransform.YProperty, up);
        var wait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(270) };
        wait.Tick += (_, _) =>
        {
            wait.Stop();
            Burst();
        };
        wait.Start();
    }

    // 10. Dots flying out from where he came up, and a ring opening there, all gone in half a second.
    void Burst()
    {
        double x = Box / 2;
        double y = Box / 2 + Body / 2 - 6;
        var fade = TimeSpan.FromMilliseconds(520);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var ring = new Ellipse { Width = 12, Height = 12, Stroke = Accent, StrokeThickness = 2, RenderTransformOrigin = new Point(0.5, 0.5) };
        var grow = new ScaleTransform(1, 1);
        ring.RenderTransform = grow;
        Canvas.SetLeft(ring, x - 6);
        Canvas.SetTop(ring, y - 6);
        burst.Children.Add(ring);
        grow.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 7, fade) { EasingFunction = ease });
        grow.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 2.4, fade) { EasingFunction = ease });
        ring.BeginAnimation(OpacityProperty, new DoubleAnimation(0.9, 0, fade));
        for (int i = 0; i < 10; i++)
        {
            double angle = Math.PI + Math.PI * i / 9;   // a fan upward from the bar
            var dot = new Ellipse { Width = 6, Height = 6, Fill = i % 2 == 0 ? Accent : Brushes.White };
            burst.Children.Add(dot);
            dot.BeginAnimation(Canvas.LeftProperty, new DoubleAnimation(x - 3, x - 3 + Math.Cos(angle) * 40, fade) { EasingFunction = ease });
            dot.BeginAnimation(Canvas.TopProperty, new DoubleAnimation(y - 3, y - 3 + Math.Sin(angle) * 30, fade) { EasingFunction = ease });
            dot.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, fade));
        }
        var clear = new DispatcherTimer { Interval = fade + TimeSpan.FromMilliseconds(60) };
        clear.Tick += (_, _) =>
        {
            clear.Stop();
            burst.Children.Clear();
        };
        clear.Start();
    }
}
