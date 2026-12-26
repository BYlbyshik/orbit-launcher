using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

sealed partial class OrbitSession
{
    Window? dockPicker;
    WindowDeck? dockDeck;
    Button? pickerAnchor;
    DockEntry? pickerEntry;
    DispatcherTimer? pickerDelay;

    void DelayPicker(int delay, Action run)
    {
        pickerDelay?.Stop();
        var timer = pickerDelay = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(delay) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (timer != pickerDelay) return;
            pickerDelay = null;
            run();
        };
        timer.Start();
    }

    void AttachDockPicker(Button button, DockEntry entry)
    {
        button.MouseEnter += (_, _) =>
        {
            if (pickerAnchor == button) { pickerDelay?.Stop(); return; }
            CloseDockPicker();
            if (exiting || DesktopWorkPaused || preview || launcher.IsVisible || MenuTheme.IsMenuOpen ||
                WindowGroupFor(entry)?.Windows.Any(w => !w.InBackground) != true) return;
            pickerAnchor = button;
            pickerEntry = entry;
            ToolTipService.SetIsEnabled(button, false);
            DelayPicker(385, ShowDockPicker);
        };
        button.MouseLeave += (_, _) => { if (pickerAnchor == button) LeaveDockPicker(); };
        button.PreviewMouseDown += (_, _) => CloseDockPicker();
        button.ContextMenuOpening += (_, _) => CloseDockPicker();
        button.Unloaded += (_, _) => { if (pickerAnchor == button) CloseDockPicker(); };
    }

    void LeaveDockPicker()
    {
        if (dockPicker == null) { CloseDockPicker(); return; }
        DelayPicker(245, () =>
        {
            if (pickerAnchor?.IsMouseOver != true && dockPicker?.IsMouseOver != true) CloseDockPicker();
        });
    }

    void ShowDockPicker()
    {
        if (exiting || DesktopWorkPaused || !settings.DockWindowPreviews || launcher.IsVisible || MenuTheme.IsMenuOpen ||
            DockPointerHeld || Mouse.LeftButton == MouseButtonState.Pressed ||
            pickerAnchor is not { IsMouseOver: true, IsVisible: true } anchor || pickerEntry == null ||
            WindowGroupFor(pickerEntry) is not { } group || group.Windows.All(w => w.InBackground))
        {
            CloseDockPicker();
            return;
        }

        Point at = anchor.PointToScreen(new Point(anchor.ActualWidth / 2, 0));
        var dpi = VisualTreeHelper.GetDpi(anchor);
        var work = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)at.X, (int)at.Y)).WorkingArea;
        int count = Math.Min(4, group.Windows.Count(w => !w.InBackground));
        double width = Math.Min(work.Width / dpi.DpiScaleX - 20, count * 264 + 22);
        double height = Math.Min(248, (at.Y - work.Top - 12) / dpi.DpiScaleY);
        if (width < 200 || height < 130) { CloseDockPicker(); return; }
        var view = dockPicker = new Window
        {
            WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false, Topmost = true,
            ResizeMode = ResizeMode.NoResize, Width = width, Height = height, UseLayoutRounding = true,
            Background = Visuals.Chrome(ThemeTone.Popup, settings.ThemeBackground is { } color && Visuals.ReadThemeColor(color) != null
                ? color : "#151A29"),
            FontFamily = new FontFamily("Segoe UI Variable, Segoe UI")
        };
        var deck = dockDeck = new WindowDeck(view, true, pickerEntry.Item.Name) { Margin = new Thickness(10) };
        deck.Dismissed += CloseDockPicker;
        deck.Picked += PickDockWindow;
        deck.CloseRequested += CloseDockWindow;
        view.Content = deck;
        view.MouseEnter += (_, _) => pickerDelay?.Stop();
        view.MouseLeave += (_, _) => { if (view == dockPicker) LeaveDockPicker(); };
        view.Closed += (_, _) => { if (view == dockPicker) CloseDockPicker(false); };
        var handle = new WindowInteropHelper(view).EnsureHandle();
        Native.PrepareWindowPicker(handle);
        double w = width * dpi.DpiScaleX, h = height * dpi.DpiScaleY;
        double x = Math.Clamp(at.X, work.Left + w / 2 + 5, work.Right - w / 2 - 5);
        Native.PlaceOverlay(handle, new Point(x, at.Y - h / 2 - 3), new Size(w, h));
        deck.SetRows(new[] { group });
        view.Show();
    }

    void RefreshDockPicker()
    {
        if (dockPicker == null) return;
        if (pickerEntry == null || !dock.IsVisible || launcher.IsVisible || MenuTheme.IsMenuOpen || DesktopWorkPaused ||
            WindowGroupFor(pickerEntry) is not { } group || group.Windows.All(w => w.InBackground))
        {
            CloseDockPicker();
            return;
        }
        dockDeck?.SetRows(new[] { group });
    }

    async void PickDockWindow(WindowDeck.Row row)
    {
        CloseDockPicker();
        int request = Interlocked.Increment(ref appActivation);
        bool Current() => !Volatile.Read(ref exiting) && request == Volatile.Read(ref appActivation);
        var result = await Task.Run(() => RunningApps.Restore(row.Window, Current));
        if (!Current()) return;
        if (result != WindowActivation.Foreground) ReportActivation(row.App, result, null);
        RefreshRunningDock();
    }

    async void CloseDockWindow(WindowDeck.Row row)
    {
        bool sent = await Task.Run(() => RunningApps.ClosePreview(row.Window));
        if (exiting) return;
        if (!sent) ReportActivation(row.App, WindowActivation.Unavailable, null);
        RefreshRunningDock();
    }

    void CloseDockPicker() => CloseDockPicker(true);

    void CloseDockPicker(bool close)
    {
        pickerDelay?.Stop();
        pickerDelay = null;
        if (pickerAnchor != null) ToolTipService.SetIsEnabled(pickerAnchor, true);
        pickerEntry = null;
        pickerAnchor = null;
        dockDeck?.Dispose();
        dockDeck = null;
        var view = dockPicker;
        dockPicker = null;
        if (close) view?.Close();
    }
}
