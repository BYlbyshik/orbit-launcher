using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Core;
using static Orbit.TransportChecks;

namespace Orbit;

sealed partial class OrbitSession
{
    internal static async Task CheckDirectControls(TransportWindow window, CoreWebView2 browser)
    {
        static async Task Wait(Func<bool> done)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed.TotalSeconds > 7) throw new TimeoutException();
                await Task.Delay(35);
            }
        }
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Step("Bind the real widget, island, launcher entry and assistant to one direct call");
        using var owner = new OrbitSession(Application.Current, preview: false, networkPreview: true);
        owner.settings.CallNotifications = false;
        owner.transportWindow = window;
        window.Changed += owner.DirectLinkChanged;
        var panel = new StackPanel();
        var host = new Window
        {
            Width = 480, Height = 510, WindowStyle = WindowStyle.None, ShowActivated = false,
            ShowInTaskbar = false, IsHitTestVisible = false, Opacity = 0, Content = panel
        };
        try
        {
            owner.DirectLinkChanged();
            var widget = (DockPanel)owner.CallControls();
            var actions = (StackPanel)widget.Children[0];
            var answer = (Button)actions.Children[0];
            var mic = (Button)actions.Children[1];
            var end = (Button)actions.Children[2];
            var island = (DockPanel)owner.IslandChatPage(() => { });
            var strip = (DockPanel)((Border)island.Children[0]).Child;
            var cloud = (StackPanel)strip.Children[0];
            panel.Children.Add(widget);
            panel.Children.Add(island);
            panel.Children.Add(owner.SystemActionsBar());
            Native.MakeOverlayClickThrough(new WindowInteropHelper(host).EnsureHandle());
            host.Show();
            host.UpdateLayout();
            await Wait(() => widget.IsLoaded && strip.IsVisible);
            await browser.ExecuteScriptAsync("window.__testView('fixture-commands');window.__testInvite('f')");
            await Wait(() => owner.DirectState.Ringing && answer.IsVisible);
            var first = owner.MobileCallSnapshot()!;
            var key = owner.DirectState.Key;
            Verify(first is { Direct: true, Phase: "ringing", Id: not null, CanMute: false });
            Verify(owner.chatEntry?.Badge.Text == "●" && cloud.Children[0].IsVisible && !mic.IsVisible);
            Step("Reject delayed pointer release and phone commands after a replacement call");
            widget.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
            await browser.ExecuteScriptAsync("window.__ended('f');window.__testInvite('1')");
            await Wait(() => owner.DirectState.Ringing && owner.DirectState.Key != key);
            Click(end);
            widget.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
            Verify(!owner.TryDirectControl(key, "decline"));
            Verify(owner.ControlDirectFromPhone(new("call-decline", first.Id!.Value, null, false)).State == "changed");
            await Task.Delay(150);
            Verify(owner.DirectState.Ringing && owner.directCallId != first.Id);
            Click((Button)cloud.Children[2]);
            await Wait(() => !owner.DirectState.HasCall && !end.IsVisible);
            Step("Change the microphone on the assistant and widget, reject stale revisions");
            await browser.ExecuteScriptAsync("""
                window.__testInvite('2');
                document.getElementById('orbitCall').dataset.state='connected';
                document.getElementById('callTools').hidden=false;
                {const mic=document.getElementById('callMic');
                mic.disabled=mic.hidden=false;
                mic.setAttribute('aria-pressed','true');
                mic.onclick=()=>mic.setAttribute('aria-pressed',String(mic.getAttribute('aria-pressed')!=='true'));}
                """);
            await Wait(() => owner.DirectState.Phase == "connected" && mic.IsVisible);
            var live = owner.MobileCallSnapshot()!;
            Verify(live is { Direct: true, CanMute: true, Muted: false, AudioRevision: not null });
            Guid id = live.Id!.Value;
            Verify(owner.ControlDirectFromPhone(new("call-mute", id, null, true)).State == "changed");
            Verify(owner.ControlDirectFromPhone(new("call-mute", id, null, true, live.AudioRevision)).State == "accepted");
            await Wait(() => owner.DirectState.Muted);
            Verify(owner.ControlDirectFromPhone(new("call-mute", id, null, false, live.AudioRevision)).State == "changed");
            Verify(Equals(((Button)cloud.Children[1]).ToolTip, "Включить микрофон"));
            Click(mic);
            await Wait(() => !owner.DirectState.Muted);
            Click(end);
            await Wait(() => !owner.DirectState.HasCall && !cloud.Children[2].IsVisible);
            Verify(owner.chatEntry?.Badge.Text == "" && owner.DirectState.Verified);
            Verify(await browser.ExecuteScriptAsync("window.__captured===0 && window.__smokeErrors===0") == "true");
        }
        finally
        {
            window.Changed -= owner.DirectLinkChanged;
            owner.transportWindow = null;
            host.Close();
        }
    }
}
