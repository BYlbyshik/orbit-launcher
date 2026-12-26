using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    internal event Action<GameConsoleEntry>? LaunchStarting;
    internal event Action<GameConsoleEntry, GameLaunchProfile>? LaunchProfileChanged;
    internal event Func<Task>? ResumeGameRequested;
    GameConsoleEntry? trackedEntry, editingEntry;
    GameLaunchProfile runDraft = new(false, false, false);
    string? resumeShortcut;
    bool runEditorOpen => editingEntry is not null;
    bool chartsPausedForRun, waitingForLaunch, resumingGame;

    internal void MinimizeForGame() => MinimizeConsole();

    internal void SetGameRun(GameConsoleEntry? playable, bool waiting, bool chartsPaused)
    {
        if (closed) return;
        if (chartsPausedForRun != chartsPaused)
        {
            chartsPausedForRun = chartsPaused;
            UpdateMeterActivity();
        }
        if (ReferenceEquals(trackedEntry, playable) && waiting == waitingForLaunch) return;
        trackedEntry = playable;
        waitingForLaunch = waiting;
        UpdateLaunchButtons();
        if (QuickOpen) UpdateQuick(QuickGrid.IsKeyboardFocusWithin, quickMatches.ElementAtOrDefault(quickIndex)?.Key);
    }

    void UpdateLaunchButtons()
    {
        var selected = Library.SelectedItem as GameConsoleEntry;
        bool same = trackedEntry is not null && trackedEntry.Key == selected?.Key;
        PlayButton.Content = same ? "Продолжить" : selected?.Target?.Button ??
            (selected?.Kind == GameConsoleKind.Steam ? "Играть" : "Открыть");
        PlayButton.IsEnabled = !runEditorOpen && !meterEditorOpen && !resumingGame && !waitingForLaunch;
        HeroPin.IsEnabled = !runEditorOpen && !meterEditorOpen && !appearanceOpen;
        RunProfileButton.Visibility = selected is null || selected.Target?.Action == "host"
            ? Visibility.Collapsed : Visibility.Visible;
        ResumeGameButton.Visibility = trackedEntry is not null && (!same || HeroCard.Visibility != Visibility.Visible || runEditorOpen ||
            appearanceOpen || meterEditorOpen) ? Visibility.Visible : Visibility.Collapsed;
        var shortcut = resumeShortcut is null ? "Menu" : resumeShortcut + " / Menu";
        if (trackedEntry is not null)
        {
            ResumeGameButton.Content = trackedEntry.Kind == GameConsoleKind.Apps ? "К окну" : "К игре";
            ResumeGameButton.ToolTip = $"Вернуться в «{trackedEntry.Name}» · {shortcut}";
            AutomationProperties.SetName(ResumeGameButton, $"Вернуться в «{trackedEntry.Name}»");
        }
        PlayButton.ToolTip = same ? ResumeGameButton.ToolTip : null;
        RunLaunchStatus.MaxWidth = Math.Clamp(ActualWidth * .28, 140, 450);
        RunLaunchStatus.Text = waitingForLaunch ? "Запуск…" : trackedEntry is null ? "" : $"Открыто · {trackedEntry.Name}";
        RunLaunchStatus.ToolTip = trackedEntry?.Name;
    }

    void ResumeGame(object sender, RoutedEventArgs e) => RequestGameResume();

    async void RequestGameResume()
    {
        if (closed || resumingGame || trackedEntry is null || ResumeGameRequested is not { } resume) return;
        resumingGame = true;
        ResumeGameButton.IsEnabled = false;
        PlayButton.IsEnabled = false;
        try { await resume(); }
        finally
        {
            resumingGame = false;
            if (!closed)
            {
                ResumeGameButton.IsEnabled = true;
                UpdateLaunchButtons();
            }
        }
    }

    void OpenRunEditor(object sender, RoutedEventArgs e)
    {
        if (runEditorOpen) { CloseRunEditor(); return; }
        if (appearanceOpen || meterEditorOpen || Library.SelectedItem is not GameConsoleEntry entry ||
            entry.Target?.Action == "host") return;
        CloseQueue(returnFocus: false);
        CloseChatPanel(returnFocus: false);
        editingEntry = entry;
        runDraft = GameLaunchProfile.For(settings, entry);
        RunEntryTitle.ToolTip = RunEntryTitle.Text = entry.Name;
        RunProfileHint.Text = entry.Kind switch
        {
            GameConsoleKind.Steam when string.IsNullOrEmpty(entry.App?.SteamInstallDirectory) =>
                "Путь к игре неизвестен. Для этого запуска доступен только обычный полноэкранный режим.",
            GameConsoleKind.Steam => "Orbit узнаёт игру по папке установки Steam.",
            GameConsoleKind.Packs => "Orbit ждёт игровое окно Java, запущенное из ImLauncher.",
            _ => "Профиль действует, когда Orbit распознаёт окно программы."
        };
        PaintRunOptions();
        LibraryCard.Visibility = Visibility.Collapsed;
        RunProfileCard.Visibility = Visibility.Visible;
        ThemeButton.IsEnabled = QueueButton.IsEnabled = ChatButton.IsEnabled = PresetButton.IsEnabled = false;
        FitLayout();
        if (ConsoleMotion) RunProfileCard.BeginAnimation(OpacityProperty, Fade(.75, 1, 150));
        QuietOption.Focus();
    }

    void PaintRunOptions()
    {
        Paint(QuietOption, runDraft.QuietDesktop, "Тихий фон Orbit");
        Paint(ChartsOption, runDraft.PauseCharts, "Пауза графиков");
        Paint(ReturnOption, runDraft.ReturnToConsole, "Возврат в Orbit");
        static void Paint(Button option, bool enabled, string label)
        {
            option.Tag = enabled ? "On" : "Off";
            AutomationProperties.SetName(option, label + (enabled ? ", включено" : ", выключено"));
        }
    }

    void ToggleRunOption(object sender, RoutedEventArgs e)
    {
        if (!runEditorOpen) return;
        if (sender == QuietOption) runDraft = runDraft with { QuietDesktop = !runDraft.QuietDesktop };
        if (sender == ChartsOption) runDraft = runDraft with { PauseCharts = !runDraft.PauseCharts };
        if (sender == ReturnOption) runDraft = runDraft with { ReturnToConsole = !runDraft.ReturnToConsole };
        PaintRunOptions();
    }

    void SaveRunEditor(object sender, RoutedEventArgs e)
    {
        if (editingEntry is not { } entry) return;
        settings.GameLaunchProfiles ??= new(StringComparer.Ordinal);
        settings.GameLaunchProfiles[entry.Key] = runDraft;
        save();
        LaunchProfileChanged?.Invoke(entry, runDraft);
        CloseRunEditor();
    }

    void CancelRunEditor(object sender, RoutedEventArgs e) => CloseRunEditor();

    void CloseRunEditor(bool returnFocus = true)
    {
        if (!runEditorOpen) return;
        editingEntry = null;
        RunProfileCard.BeginAnimation(OpacityProperty, null);
        RunProfileCard.Visibility = Visibility.Collapsed;
        LibraryCard.Visibility = Visibility.Visible;
        ThemeButton.IsEnabled = QueueButton.IsEnabled = ChatButton.IsEnabled = PresetButton.IsEnabled = true;
        FitLayout();
        if (returnFocus && !RunProfileButton.Focus()) FocusLibrary();
    }
}
