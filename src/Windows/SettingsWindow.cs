// SettingsWindow.cs - his settings, from his right click menu or the chat's: a list of pages down the left, the page on
// the right. One window at a time, above his chat, and every change takes effect as it is made.
//
// 1. Open(settings, chat, page)   shows it, or brings the one already open to the front, on the page named
// 2. Account                      signed in as whom and this computer's name, or signing in, and signing out
// 3. Allowed                      the places Onsay may act on, each with a way to take it back
// 4. WhatItSees                   what this computer wrote down lately and whether it reached Onsay, kept up to date
// 5. Look, ThisComputer           his look, starting with Windows, and quitting
// 6. Pieces                       Section, a heading; Item, a row; Boxed, an input in its border
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Onsay.Hosting;
using static Onsay.Desktop.ChatWindow;

namespace Onsay.Desktop;

sealed class SettingsWindow : Window
{
    static SettingsWindow? open;
    readonly Settings settings;
    readonly ChatWindow chat;
    readonly StackPanel nav = new() { Margin = new Thickness(10, 14, 10, 10) };
    readonly ScrollViewer page = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Padding = new Thickness(28, 22, 28, 28),
    };
    readonly List<(string Name, Func<UIElement> Build, Border Row)> pages = new();

    // 1.
    public static void Open(Settings settings, ChatWindow chat, string page = "Account")
    {
        if (open is null)
        {
            open = new SettingsWindow(settings, chat);
            open.Closed += (_, _) => open = null;
            open.Show();
        }
        if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
        open.Go(pageNames.Contains(page) ? page : "Account");
        open.Activate();
    }

    static readonly string[] pageNames = { "Account", "Onsay can use", "What it sees", "Look", "This computer" };

    SettingsWindow(Settings settings, ChatWindow chat)
    {
        this.settings = settings;
        this.chat = chat;
        Title = "Onsay";
        Width = 720;
        Height = 600;
        MinWidth = 560;
        MinHeight = 420;
        Topmost = true;   // above his chat, which is always on top
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = Ui;
        Background = Card;
        Resources.MergedDictionaries.Add(Thin);

        Add("Account", AccountPage);
        Add("Onsay can use", AllowedPage);
        Add("What it sees", WhatItSeesPage);
        Add("Look", LookPage);
        Add("This computer", ThisComputerPage);
        var side = new Border
        {
            Background = Page_,
            BorderBrush = Rule,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Width = 150,
            Child = nav,
        };
        Content = new DockPanel { Children = { side, page } };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) Close();
        };
        Account.Changed += RebuildCurrentPage;
        AbilityHost.Changed += RefillSoon;
        Closed += (_, _) =>
        {
            Account.Changed -= RebuildCurrentPage;
            AbilityHost.Changed -= RefillSoon;
        };
    }

    void RebuildCurrentPage() => Dispatcher.BeginInvoke(() =>
    {
        if (pages.FirstOrDefault(entry => entry.Row.Tag is true) is { Name: { } current }) Go(current);
    });

    void Add(string name, Func<UIElement> build)
    {
        var row = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(8),
            Cursor = Cursors.Hand,
            Margin = new Thickness(0, 0, 0, 2),
            Child = new TextBlock { Text = name, FontSize = 13.5, Foreground = Ink },
        };
        row.MouseLeftButtonUp += (_, _) => Go(name);
        row.MouseEnter += (_, _) =>
        {
            if (row.Tag is null) row.Background = Rule;
        };
        row.MouseLeave += (_, _) =>
        {
            if (row.Tag is null) row.Background = Brushes.Transparent;
        };
        pages.Add((name, build, row));
        nav.Children.Add(row);
    }

    // Built afresh each time it's picked, so it always shows what is true now.
    void Go(string name)
    {
        foreach (var (pageName, build, row) in pages)
        {
            bool isCurrent = pageName == name;
            row.Tag = isCurrent ? true : null;
            row.Background = isCurrent ? BlueSoft : Brushes.Transparent;
            ((TextBlock)row.Child).FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal;
            if (isCurrent) page.Content = build();
        }
        page.ScrollToTop();
    }

    // A page: its title and one line on what it is for.
    static StackPanel Page(string title, string about)
    {
        var line = Paragraph(about);
        line.Margin = new Thickness(0, 0, 0, 10);
        return new StackPanel
        {
            MaxWidth = 600,
            HorizontalAlignment = HorizontalAlignment.Left,
            Children =
            {
                new TextBlock { Text = title, FontFamily = Display, FontSize = 24, FontWeight = FontWeights.Bold, Foreground = Ink, Margin = new Thickness(0, 0, 0, 4) },
                line,
            },
        };
    }

    ////////// 2. ACCOUNT //////////

    // 2.
    UIElement AccountPage()
    {
        var p = Page("Account", "Who this computer belongs to on Onsay.");
        if (Account.Identity is not { } known)
        {
            p.Children.Add(Paragraph("Not signed in. Sign in, or create an account, so he can answer you here and your other devices can reach this computer."));
            p.Children.Add(new Border { Height = 12 });
            p.Children.Add(chat.SignInBox(() => Go("Account")));
            return p;
        }
        var connection = Link.Connected ? "Connected to Onsay now." : "Not connected right now. He keeps trying by himself.";
        p.Children.Add(Item($"Signed in as {known.Handle}", $"This computer is {known.Device}. {connection}", Button("Sign out", Kind.Quiet, () =>
        {
            chat.SignOut();
            Go("Account");
        })));
        p.Children.Add(Item("Use an instance key instead", "Replace this computer's key with one made on onsay.dev.", Button("Sign out to change", Kind.Quiet, () =>
        {
            chat.SignOut();
            Go("Account");
        })));
        return p;
    }

    ////////// 3. WHAT ONSAY CAN USE //////////

    /* 3. One switch, not a list. Everything Onsay watches here is built in and always on, and it may use all of this
          computer or none of it: a question on this screen would stop the person using this computer from their phone,
          which is the point of it. Alt+Shift+O stops whatever is running without turning anything off (Bus/Bus.cs). */
    UIElement AllowedPage()
    {
        var p = Page("Onsay can use", "Whether Onsay may use this computer, and what it can reach while it may.");
        p.Children.Add(Item("Let Onsay use this computer", "Everything on it: what you type, your mouse, your clipboard, the shell, and anything Onsay writes for itself. Off, nothing on this computer answers Onsay, and it says so instead.", Toggle(settings.MayUse, isOn =>
        {
            settings.MayUse = isOn;
            settings.Save();
        })));
        p.Children.Add(Item("Stop whatever it is doing", "Alt+Shift+O, any time. It starts again the next time you send Onsay something, with nothing turned off.", null));
        p.Children.Add(Section("What it can reach"));
        foreach (var ability in AbilityHost.Installed()) p.Children.Add(Item(ability.Title, ability.Description, null));
        return p;
    }

    ////////// 4. WHAT IT SEES //////////

    static readonly TimeSpan RefillAfter = TimeSpan.FromSeconds(0.5);
    Action? refill;
    int isRefillQueued;

    /* 4. Everything the abilities wrote down lately, newest first, and what became of each one: this is how the person
          tells whether what happens on this computer is reaching Onsay at all. Refilled in place while it is the page
          showing, so reading it doesn't jump back to the top. */
    UIElement WhatItSeesPage()
    {
        var p = Page("What it sees", $"Everything this computer wrote down lately, newest first, and whether Onsay has it. They go up as soon as an ability's batch fills, and every {AbilityHost.SendEvery.TotalSeconds:0} seconds whatever is waiting goes anyway.");
        var live = new StackPanel();
        p.Children.Add(live);
        void Fill()
        {
            live.Children.Clear();
            var waiting = AbilityHost.WaitingCount;
            var sent = AbilityHost.LastSentAt is { } sentAt ? $"Last went up at {sentAt:HH:mm:ss}." : "Nothing has gone up yet.";
            var connection = Link.Connected ? "Connected to Onsay." : "Not connected, so they wait here.";
            var refused = Link.LastRefusal is { } reason ? $" Onsay refused the last send: {reason}" : "";
            live.Children.Add(Item($"{waiting} waiting to go up", $"{sent} {connection}{refused}", Button("Send now", Kind.Quiet, async () => await AbilityHost.SendNow())));
            live.Children.Add(Item("Say what this computer can do", $"Every place here tells Onsay what to send it: the abilities, the chat and the rest. It happens on its own every {AbilityHost.IntroduceEvery.TotalHours:0} hours, and this says it all again now.", Button("Say it again", Kind.Quiet, () => AbilityHost.IntroduceEverything())));
            var task = "Everything this computer writes down is filed under the place it happened at.";
            live.Children.Add(Item("The task you are in", task));
            live.Children.Add(Section("Watching now"));
            foreach (var ability in AbilityHost.Installed())
            {
                var running = AbilityHost.IsRunning(ability.Name) ? "Watching."
                    : ability.RunsAs == RunsAs.Admin && !AbilityHost.IsServiceConnected ? "Waiting for Onsay's service, which it needs to watch at all. Install Onsay again if it never comes."
                    : AbilityHost.IsStopped ? "Stopped. It starts again the next time you send Onsay something."
                    : "Not running. Onsay tries again in a few seconds.";
                live.Children.Add(Item(ability.Title, running));
            }
            var written = AbilityHost.Written();
            live.Children.Add(Section(written.Count == 0 ? "Nothing written down yet" : $"Written down ({written.Count})"));
            for (var index = written.Count - 1; index >= 0; index--)
            {
                var one = written[index];
                var about = $"{one.WrittenAt:HH:mm:ss} · {one.AbilityName} · {StateWords(one.State)}";
                live.Children.Add(Item($"{PlaceName(one.From)} to {PlaceName(one.To)}", one.Data.Length == 0 ? about : about + "\n" + one.Data));
            }
        }
        Fill();
        refill = () =>
        {
            if (page.Content == p) Fill();
        };
        return p;
    }

    // 4. No place at all is this computer itself, the way the log reads it.
    static string PlaceName(string place) => place.Length == 0 ? "this computer" : place;

    // 4.
    static string StateWords(WrittenState state) => state switch
    {
        WrittenState.Waiting => "waiting",
        WrittenState.Sent => "Onsay has it",
        WrittenState.NotTaken => "Onsay didn't take it",
        _ => "not signed in, so it stayed here",
    };

    /* 4. Every keystroke this computer writes down lands here, from whichever thread wrote it, so a refill is queued at
          most once every RefillAfter and the rest cost nothing. */
    void RefillSoon()
    {
        if (System.Threading.Interlocked.Exchange(ref isRefillQueued, 1) == 1) return;
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(RefillAfter);
            isRefillQueued = 0;
            refill?.Invoke();
        });
    }

    ////////// 5. LOOK AND THIS COMPUTER //////////

    // 5. The same picker as setting him up, with him beside it. He on the taskbar changes too.
    UIElement LookPage()
    {
        var p = Page("Look", "His colour, his face and his surface.");
        var preview = new Character.OnsayView { Width = 80, Height = 80, Margin = new Thickness(0, 12, 28, 0), VerticalAlignment = VerticalAlignment.Top };
        p.Children.Add(new DockPanel { Children = { preview, SetupWindow.LookPicker(settings, () => preview.React("yes")) } });
        return p;
    }

    // 5.
    UIElement ThisComputerPage()
    {
        var p = Page("This computer", "Onsay on this computer.");
        p.Children.Add(Item("Start Onsay with Windows", "He appears on your taskbar when you sign in to Windows.", Toggle(Startup.IsOn, Startup.Set)));
        p.Children.Add(Item($"Version {typeof(SettingsWindow).Assembly.GetName().Version?.ToString(3)}", null));
        p.Children.Add(Item("Quit Onsay", "Closing him puts him by the clock and leaves Onsay running, so your other devices can still reach this computer. Quitting stops it until you open Onsay again.", Button("Quit", Kind.Quiet, () => Application.Current.MainWindow?.Close())));
        return p;
    }

    ////////// 6. PIECES //////////

    // 6. A heading over a few rows.
    static TextBlock Section(string text)
    {
        var heading = Label(text);
        heading.FontFamily = Display;
        heading.FontWeight = FontWeights.Bold;
        heading.FontSize = 16;
        heading.Margin = new Thickness(0, 24, 0, 2);
        return heading;
    }

    /* 6. A row: a title, a quieter line under it, cut short past two lines, and a button, a switch or a dot at its
          end. With click, the whole row is a button that lights up under the pointer. */
    static Border Item(string title, string? under, FrameworkElement? end = null, Action? click = null)
    {
        var words = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Text = title, FontSize = 13.5, Foreground = Ink, TextWrapping = TextWrapping.Wrap } },
        };
        if (under is not null)
        {
            words.Children.Add(new TextBlock
            {
                Text = under,
                FontSize = 12,
                Foreground = Ink2,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 34,
                TextTrimming = TextTrimming.WordEllipsis,
                ToolTip = under,
            });
        }
        var row = new DockPanel();
        if (end is not null)
        {
            end.Margin = new Thickness(16, 0, 0, 0);
            row.Children.Add(Right(end));
        }
        row.Children.Add(words);
        var b = new Border
        {
            BorderBrush = Rule,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 10, 8, 10),
            Margin = new Thickness(-8, 0, -8, 0),
            Background = Brushes.Transparent,
            Child = row,
        };
        if (click is null) return b;
        b.Cursor = Cursors.Hand;
        Hover(b, Page_, Brushes.Transparent);
        b.MouseLeftButtonUp += (_, _) => click();
        return b;
    }

    // 6. A text box or password box in its border. Also setting him up's key field.
    internal static Border Boxed(UIElement input) => new()
    {
        BorderBrush = Edge_,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(6, 4, 6, 4),
        Background = Card,
        Child = input,
    };
}
