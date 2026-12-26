using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    Window? incomingCallNotice;
    LocalCall? dismissedNoticeFor;

    void DismissIncomingCallNotice(LocalCall call)
    {
        if (!ReferenceEquals(localCall, call)) return;
        dismissedNoticeFor = call;
        RefreshIncomingCallNotice();
    }

    void RefreshIncomingCallNotice()
    {
        var call = localCall;
        if (call?.Ringing != true) dismissedNoticeFor = null;
        if (call?.Ringing != true || exiting || preview || ReferenceEquals(dismissedNoticeFor, call) ||
            gameConsole?.IsConsoleForeground == true || !settings.CallNotifications ||
            fullscreen && !settings.CallNotificationsInFullscreen)
        {
            var notice = incomingCallNotice;
            incomingCallNotice = null;
            notice?.Close();
            return;
        }

        if (incomingCallNotice is null) ShowIncomingCallNotice(call);
    }

    void ShowIncomingCallNotice(LocalCall call)
    {
        nint anchor = Native.GetForegroundWindow();
        var notice = new Window
        {
            Title = "Входящий звонок Orbit", Width = 320, SizeToContent = SizeToContent.Height,
            AllowsTransparency = true, Background = Brushes.Transparent, WindowStyle = WindowStyle.None,
            WindowStartupLocation = WindowStartupLocation.Manual, ResizeMode = ResizeMode.NoResize,
            ShowActivated = false, ShowInTaskbar = false, Topmost = true, Opacity = 0, FontFamily = launcher.FontFamily
        };
        var card = Panel(Chrome(ThemeTone.Popup, "#F51B2438"), 20, new Thickness(14),
            Chrome(ThemeTone.Edge, "#526287A5"));
        notice.Content = card;
        var body = new StackPanel();
        card.Child = body;
        var header = new DockPanel();
        body.Children.Add(header);

        var dismiss = Button(Glyph("\uE8BB", 10, Muted), () => DismissIncomingCallNotice(call), Brushes.Transparent);
        dismiss.Padding = new Thickness(5);
        dismiss.Width = dismiss.Height = 27;
        dismiss.VerticalAlignment = VerticalAlignment.Top;
        dismiss.Focusable = false;
        AutomationProperties.SetName(dismiss, "Скрыть уведомление");
        DockPanel.SetDock(dismiss, Dock.Right);
        header.Children.Add(dismiss);
        var icon = Panel(Chrome(ThemeTone.Selected, "#735275A7"), 13);
        icon.Width = icon.Height = 42;
        icon.Margin = new Thickness(0, 0, 10, 0);
        icon.Child = Glyph("\uE717", 19, OrbitPalette.Accent);
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);

        var identity = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var caller = Label(call.DockTitle, 15, Text, true);
        caller.TextTrimming = TextTrimming.CharacterEllipsis;
        identity.Children.Add(caller);
        var caption = Label(call.IncomingCaption, 11, Muted);
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        identity.Children.Add(caption);
        header.Children.Add(identity);

        var actions = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        actions.ColumnDefinitions.Add(new ColumnDefinition());
        actions.ColumnDefinitions.Add(new ColumnDefinition());
        body.Children.Add(actions);
        var answer = Button(Label("Ответить", 12, Dark, true), async () => await call.Answer(), OrbitPalette.Accent);
        answer.MinHeight = 32;
        answer.Margin = new Thickness(0, 0, 4, 0);
        answer.Focusable = false;
        actions.Children.Add(answer);
        var decline = Button(Label("Отклонить", 12, Text), call.Shutdown, Chrome(ThemeTone.Control, "#50476285"));
        decline.MinHeight = 32;
        decline.Margin = new Thickness(4, 0, 0, 0);
        decline.Focusable = false;
        Grid.SetColumn(decline, 1);
        actions.Children.Add(decline);

        var interop = new WindowInteropHelper(notice);
        void Place()
        {
            if (!notice.IsVisible) return;
            int padding = (int)Math.Round(16 * VisualTreeHelper.GetDpi(notice).DpiScaleX);
            Native.PlaceOverlayAtWorkArea(interop.Handle, anchor, padding);
        }

        notice.SourceInitialized += (_, _) =>
        {
            Native.MakeOverlayNoActivate(interop.Handle);
            HwndSource.FromHwnd(interop.Handle)?.AddHook(CallNoticeMessages);
        };
        notice.DpiChanged += (_, _) => notice.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, Place);
        incomingCallNotice = notice;
        notice.Show();
        Place();
        notice.Opacity = 1;
        if (UseMotion)
            notice.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140))
                { FillBehavior = FillBehavior.Stop });
    }

    static nint CallNoticeMessages(nint handle, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int mouseActivate = 0x21;
        const int noActivate = 3;
        if (message != mouseActivate) return 0;
        handled = true;
        return noActivate;
    }
}
