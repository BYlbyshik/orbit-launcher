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

    internal static bool PressPhoneButton(int pressed, IInputElement? target)
    {
        if ((pressed & 0x1000) == 0 || target is not ButtonBase { IsEnabled: true } button) return false;
        if (button is ToggleButton option) option.IsChecked = option.IsChecked != true;
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        return true;
    }

    void HandlePhoneController(int pressed, ushort buttons)
    {
        if (PhoneLayer.IsKeyboardFocusWithin && PressPhoneButton(pressed, Keyboard.FocusedElement)) return;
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

    internal static bool MatchesPhoneGame(GameConsoleEntry? entry, Item shortcut) =>
        entry is not null && entry.MobileKey == shortcut.Target && entry.Target?.LinkedPackId == shortcut.ImLauncherPackId;

    // Only handle a shortcut already authorized and resolved by the paired-device host.
    // Unknown shortcuts keep their normal activation path. Never match merely by display name.
    internal Task<MobileLaunchOutcome>? TryPhoneLaunch(Item shortcut, bool resumeOnly = false,
        ImLauncherTarget? verifiedTarget = null, Func<bool>? allowed = null)
    {
        if (closed) return null;
        if (allowed?.Invoke() == false) return Task.FromResult(MobileLaunchOutcome.Forbidden);
        GameConsoleEntry? entry;
        bool tracked = MatchesPhoneGame(trackedEntry, shortcut);
        if (MobileImLauncher.Reserved(shortcut))
        {
            if (tracked) entry = trackedEntry;
            else if (verifiedTarget != null && MobileImLauncher.Key(verifiedTarget) == shortcut.Target &&
                verifiedTarget.LinkedPackId == shortcut.ImLauncherPackId)
                entry = MobileImLauncher.Entry(verifiedTarget);
            else return Task.FromResult(MobileLaunchOutcome.Unavailable);
        }
        else entry = entries.FirstOrDefault(row => row.App is { } app &&
            string.Equals(app.Target, shortcut.Target, StringComparison.Ordinal));
        if (entry is null) return null;
        if (launching || LaunchPending(entry) || resumingGame) return Task.FromResult(MobileLaunchOutcome.Busy);
        bool resume = tracked && trackedEntry?.Key == entry.Key;
        if (!resumeOnly || resume) CloseWindows(false);
        if (resume)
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
