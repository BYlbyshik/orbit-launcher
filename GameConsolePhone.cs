using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    Func<FrameworkElement>? phoneOptions;
    internal bool PhoneOpen => PhoneLayer.Visibility == Visibility.Visible;

    internal void ConnectPhone(Func<FrameworkElement> build)
    {
        phoneOptions = build;
        PhoneButton.Visibility = Visibility.Visible;
    }

    void TogglePhone(object sender, RoutedEventArgs e)
    {
        if (PhoneOpen) { ClosePhone(); return; }
        if (closed || phoneOptions is null) return;
        CloseQuick(false);
        PhoneBody.Content = phoneOptions();
        PhoneBody.ScrollToHome();
        PhoneLayer.Visibility = Visibility.Visible;
        ConsoleShell.Visibility = Visibility.Collapsed;
        UpdateChatPanelActivity();
        FitCompactPanels(ActualHeight);
        ClosePhoneButton.Focus();
    }

    internal void ClosePhone()
    {
        if (!PhoneOpen) return;
        PhoneLayer.Visibility = Visibility.Collapsed;
        PhoneBody.Content = null;
        ConsoleShell.Visibility = Visibility.Visible;
        UpdateChatPanelActivity();
        FitCompactPanels(ActualHeight);
        PhoneButton.Focus();
    }

    void HandlePhoneController(int pressed, ushort buttons)
    {
        if ((pressed & 0x1000) != 0 && Keyboard.FocusedElement is ButtonBase { IsEnabled: true } button)
        {
            if (button is ToggleButton option) option.IsChecked = option.IsChecked != true;
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            return;
        }
        int direction = buttons & 15;
        if (direction == 0) return;
        if (!DirectionReady(pressed)) return;
        if (Keyboard.FocusedElement is not UIElement focused || !PhoneLayer.IsKeyboardFocusWithin)
        {
            ClosePhoneButton.Focus();
            return;
        }
        FocusNavigationDirection move = direction switch
        {
            1 => FocusNavigationDirection.Up, 2 => FocusNavigationDirection.Down,
            4 => FocusNavigationDirection.Left, _ => FocusNavigationDirection.Right
        };
        if (!focused.MoveFocus(new TraversalRequest(move)))
            focused.MoveFocus(new TraversalRequest(direction is 1 or 4 ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next));
        (Keyboard.FocusedElement as FrameworkElement)?.BringIntoView();
    }

    // Only handle a shortcut already authorized and resolved by the paired-device host.
    // Unknown shortcuts keep their normal activation path. Never match merely by display name.
    internal Task<MobileLaunchOutcome>? TryPhoneLaunch(Item shortcut, bool resumeOnly = false,
        ImLauncherTarget? verifiedTarget = null, Func<bool>? allowed = null)
    {
        if (closed) return null;
        if (allowed?.Invoke() == false) return Task.FromResult(MobileLaunchOutcome.Forbidden);
        GameConsoleEntry? entry;
        if (MobileImLauncher.Reserved(shortcut))
        {
            if (trackedEntry?.MobileKey == shortcut.Target) entry = trackedEntry;
            else if (verifiedTarget != null && MobileImLauncher.Key(verifiedTarget) == shortcut.Target)
                entry = MobileImLauncher.Entry(verifiedTarget);
            else return Task.FromResult(MobileLaunchOutcome.Unavailable);
        }
        else entry = entries.FirstOrDefault(row => row.App is { } app &&
            string.Equals(app.Target, shortcut.Target, StringComparison.Ordinal));
        if (entry is null) return null;
        if (launching || LaunchPending(entry) || resumingGame) return Task.FromResult(MobileLaunchOutcome.Busy);
        if (!resumeOnly || trackedEntry?.Key == entry.Key) CloseWindows(false);
        if (trackedEntry?.Key == entry.Key)
        {
            CloseQuick(false);
            ClosePhone();
            return ResumeEntryAsync(allowed);
        }
        if (resumeOnly) return Task.FromResult(MobileLaunchOutcome.Forbidden);
        CloseQuick(false);
        ClosePhone();
        return StartEntryAsync(entry, allowed);
    }
}
