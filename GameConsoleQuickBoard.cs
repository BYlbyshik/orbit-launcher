using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    bool QuickWidgetsActive => QuickOpen && settings.GameQuickWidgets && !quickEditing;

    void ToggleQuickWidgets(object sender, RoutedEventArgs e)
    {
        if (!QuickOpen || quickEditing) return;
        settings.GameQuickWidgets = !settings.GameQuickWidgets;
        if (!settings.GameQuickWidgets && QuickShelf.IsKeyboardFocusWithin) FocusQuickResult();
        SyncQuickWidgets();
        FitQuick();
        save();
        if (QuickWidgetsActive && ConsoleMotion && IsConsoleForeground) transitions.Fade(QuickShelf, .5, 160);
    }

    void PaintQuickWidgets()
    {
        bool on = settings.GameQuickWidgets;
        QuickHighlight(QuickWidgets, on);
        string label = on ? "Скрыть виджеты и музыку" : "Показать виджеты и музыку";
        QuickWidgets.ToolTip = label + " · Ctrl+I / Menu";
        AutomationProperties.SetName(QuickWidgets, label);
        QuickWidgets.IsEnabled = !quickEditing;
    }

    // Reuse the same player, charts and clock. No second decoder, timer or history.
    void SyncQuickWidgets()
    {
        bool active = QuickWidgetsActive;
        PaintQuickWidgets();
        if (active == (MusicBar.Parent == QuickShelf)) return;
        var source = active ? (Panel)ConsoleShell : QuickShelf;
        var target = active ? (Panel)QuickShelf : ConsoleShell;
        source.Children.Remove(MusicBar);
        source.Children.Remove(ConsoleFooter);
        target.Children.Add(MusicBar);
        target.Children.Add(ConsoleFooter);
        ConsoleStatus.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        QuickShelf.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        PresetButton.IsEnabled = !active || quickQuery is null;
        PreviousButton.ToolTip = active ? "Предыдущий трек" : "Предыдущий трек · LB";
        NextButton.ToolTip = active ? "Следующий трек" : "Следующий трек · RB";
        QueueButton.ToolTip = active ? "Очередь AURA" : "Очередь AURA · Y";
        ApplyPreset();
        FitMeterStrip();
        FitCompactPanels(ActualHeight);
    }

    void ShowQuickChat(object sender, RoutedEventArgs e)
    {
        if (!OrbitComponents.Transport || !QuickOpen) return;
        LeaveQuickFor(QuickDestination.Chat);
        ToggleChatPanel();
    }

    enum QuickDestination { Chat, Meters, Queue, Appearance }
    (QuickDestination Page, string Text, string? Key)? quickReturn;

    void LeaveQuickFor(QuickDestination page)
    {
        if (!QuickOpen) return;
        var entry = quickQuery == null ? lensEntry : null;
        quickReturn = (page, QuickSearch.Text, entry?.Key);
        CloseQuick(false);
        if (page == QuickDestination.Meters && entry != null && entries.Contains(entry))
            SelectQuickInLibrary(entry);
    }

    bool ReturnToQuick(QuickDestination page, bool userBack)
    {
        if (quickReturn is not { } target || target.Page != page) return false;
        quickReturn = null;
        if (!userBack || closed || launching || resumingGame || QuickOpen) return false;
        QuickSearch.Text = target.Text;
        OpenQuick(target.Key);
        return true;
    }

    void SelectQuickInLibrary(GameConsoleEntry entry)
    {
        LibrarySearch.Clear();
        searchDelay.Stop();
        ShowCategory(entry.Kind, entry.Key);
    }

    // The D-pad can enter the strip at the bottom of a page and leave it with Up.
    // Never let Down on a volume slider or media control silently change pages.
    bool MoveQuickShelf(int direction)
    {
        if (!QuickWidgetsActive) return false;
        if (QuickShelf.IsKeyboardFocusWithin)
        {
            if (direction == 1)
            {
                if (ConsoleFooter.IsKeyboardFocusWithin && (MusicPlayButton.Focus() || QueueButton.Focus())) return true;
                FocusQuickResult();
            }
            if (direction == 2 && MusicBar.IsKeyboardFocusWithin && !MeterPageButton.Focus()) PresetButton.Focus();
            if (direction is 4 or 8) return false;
            return true;
        }
        if (direction != 2 || !QuickGrid.IsKeyboardFocusWithin ||
            quickIndex + QuickGrid.Columns < Math.Min(quickMatches.Length, (quickPage + 1) * quickCapacity))
            return false;
        if (!MusicPlayButton.Focus() && !QueueButton.Focus() && !MeterPageButton.Focus()) PresetButton.Focus();
        return true;
    }
}
