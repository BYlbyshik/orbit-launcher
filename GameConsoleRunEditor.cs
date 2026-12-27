using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    internal event Action<GameConsoleEntry>? LaunchStarting;
    internal event Action<GameConsoleEntry, GameLaunchProfile>? LaunchProfileChanged;
    internal event Func<Func<bool>?, Task<MobileLaunchOutcome>>? ResumeGameRequested;
    GameConsoleEntry? trackedEntry, editingEntry, monitoringEntry;
    GameLaunchProfile runDraft = new(false, false, false);
    string? resumeShortcut;
    bool runEditorOpen => editingEntry is not null;
    bool chartsPausedForRun, waitingForLaunch, resumingGame;

    internal void MinimizeForGame() => MinimizeConsole();

    (string Key, string Message)? launchIssue;

    internal void ReportLaunchIssue(GameConsoleEntry entry, string message)
    {
        if (closed) return;
        // A delayed failure must never reactivate Orbit over another app.
        launchIssue = (entry.Key, message);
        ShowFailure(message, restoreWindow: false);
        UpdateLaunchButtons();
    }

    string? openingGame;
    bool LaunchPending(GameConsoleEntry? entry) =>
        waitingForLaunch || openingGame != null && openingGame == entry?.Key;

    internal void SetGameRun(GameConsoleEntry? playable, bool waiting, bool chartsPaused, GameConsoleEntry? monitoring = null,
        string? openingKey = null)
    {
        if (closed) return;
        monitoringEntry = monitoring ?? playable;
        SetMeterRun(monitoringEntry);
        if (chartsPausedForRun != chartsPaused)
        {
            chartsPausedForRun = chartsPaused;
            UpdateMeterActivity();
        }
        if (ReferenceEquals(trackedEntry, playable) && waiting == waitingForLaunch && openingGame == openingKey) return;
        openingGame = openingKey;
        trackedEntry = playable;
        if (playable is not null && launchIssue?.Key == playable.Key) launchIssue = null;
        waitingForLaunch = waiting;
        UpdateLaunchButtons();
        if (QuickOpen) UpdateQuick(QuickGrid.IsKeyboardFocusWithin, quickMatches.ElementAtOrDefault(quickIndex)?.Key);
    }

    void UpdateLaunchButtons()
    {
        var selected = Library.SelectedItem as GameConsoleEntry;
        bool same = trackedEntry is not null && trackedEntry.Key == selected?.Key;
        var pending = launchRequest ?? (openingGame != null ? monitoringEntry : null);
        bool opening = pending is not null && selected?.Key == pending.Key && !same;
        string? failure = !opening && !same && launchIssue is { } issue && issue.Key == selected?.Key
            ? issue.Message : null;
        HeroKind.Text = failure != null ? "ОШИБКА ЗАПУСКА" : selected?.Kind switch
        {
            GameConsoleKind.Steam => "STEAM",
            GameConsoleKind.Packs => "IMLAUNCHER",
            GameConsoleKind.Apps => "ПРИЛОЖЕНИЕ",
            _ => ""
        };
        HeroDetail.Text = failure ?? (opening
            ? launching ? "Открываем…" : selected?.Kind == GameConsoleKind.Apps ? "Ждём окно приложения…" : "Ждём окно игры…"
            : selected?.Detail ?? "");
        HeroDetail.ToolTip = failure;
        PlayButton.Content = opening ? "Запуск…" : same ? "Продолжить" : failure != null ? "Повторить" : selected?.Target?.Button ??
            (selected?.Kind == GameConsoleKind.Steam ? "Играть" : "Открыть");
        PlayButton.IsEnabled = !runEditorOpen && !meterEditorOpen && !resumingGame && !launching && !LaunchPending(selected);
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
        PlayButton.ToolTip = same ? ResumeGameButton.ToolTip : failure;
        RunLaunchStatus.MaxWidth = Math.Clamp(ActualWidth * .28, 140, 450);
        RunLaunchStatus.Text = pending != null ? $"Запуск · {pending.Name}" :
            waitingForLaunch ? "Запуск…" : trackedEntry is null ? "" : $"Открыто · {trackedEntry.Name}";
        RunLaunchStatus.ToolTip = pending?.Name ?? trackedEntry?.Name;
    }

    void ResumeGame(object sender, RoutedEventArgs e) => RequestGameResume();

    async void RequestGameResume() => await ResumeEntryAsync(null);

    async Task<MobileLaunchOutcome> ResumeEntryAsync(Func<bool>? allowed)
    {
        if (closed || allowed?.Invoke() == false) return MobileLaunchOutcome.Forbidden;
        if (resumingGame) return MobileLaunchOutcome.Busy;
        if (trackedEntry is null || ResumeGameRequested is not { } resume) return MobileLaunchOutcome.Unavailable;
        resumingGame = true;
        ResumeGameButton.IsEnabled = false;
        PlayButton.IsEnabled = false;
        try { return await resume(allowed); }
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
        ControllerOption.IsEnabled = entry.Kind != GameConsoleKind.Steam || !string.IsNullOrEmpty(entry.App?.SteamInstallDirectory);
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
        if (ConsoleMotion) transitions.Fade(RunProfileCard, .75, 150);
        RunScroll.ScrollToHome();
        QuietOption.Focus();
    }

    void FitRunProfile(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Height < 510;
        RunProfileCard.Padding = compact ? new(14, 12, 14, 14) : new(18);
        RunHeading.Margin = new(0, 0, 0, compact ? 9 : 16);
        RunProfileHint.Margin = compact ? new(4, 1, 4, 0) : new(5, 8, 5, 4);
        foreach (var button in new[] { QuietOption, ChartsOption, ReturnOption, ControllerOption })
        {
            button.Padding = compact ? new(12, 6, 12, 6) : new(14, 12, 14, 12);
            button.Margin = new(0, 0, 0, compact ? 6 : 8);
        }
    }

    // Keep focus inside the profile even when the last option needs scrolling.
    void HandleRunPad(int pressed, ushort buttons)
    {
        var focused = Keyboard.FocusedElement as Button;
        if (focused is null || !RunProfileCard.IsKeyboardFocusWithin)
        {
            if (pressed != 0) QuietOption.Focus();
            return;
        }
        if ((pressed & 0x1000) != 0 && focused.IsEnabled)
        {
            focused.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return;
        }
        int direction = buttons & 15;
        if (direction == 0 || !DirectionReady(pressed)) return;
        var target = NextRunButton(focused, direction);
        target.Focus();
        target.BringIntoView();
    }

    Button NextRunButton(Button focused, int direction)
    {
        bool footer = focused == RunSaveButton || focused == RunCancelButton;
        if (footer)
            return direction switch
            {
                1 => ControllerOption.IsEnabled ? ControllerOption : ReturnOption,
                4 => RunCancelButton,
                8 => RunSaveButton,
                _ => focused
            };
        if (direction == 1)
            return focused == ControllerOption ? ReturnOption : focused == ReturnOption ? ChartsOption : QuietOption;
        if (direction == 2)
            return focused == QuietOption ? ChartsOption : focused == ChartsOption ? ReturnOption :
                focused == ReturnOption && ControllerOption.IsEnabled ? ControllerOption : RunSaveButton;
        return focused;
    }

    void PaintRunOptions()
    {
        Paint(QuietOption, runDraft.QuietDesktop, "Тихий фон Orbit");
        Paint(ChartsOption, runDraft.PauseCharts, "Пауза графиков");
        Paint(ReturnOption, runDraft.ReturnToConsole, "Возврат в Orbit");
        Paint(ControllerOption, runDraft.ControllerShortcut, "Меню с геймпада, удерживать View и Menu одну секунду");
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
        if (sender == ControllerOption && ControllerOption.IsEnabled)
            runDraft = runDraft with { ControllerShortcut = !runDraft.ControllerShortcut };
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
        transitions.Finish(RunProfileCard);
        RunProfileCard.Visibility = Visibility.Collapsed;
        LibraryCard.Visibility = Visibility.Visible;
        ThemeButton.IsEnabled = QueueButton.IsEnabled = ChatButton.IsEnabled = PresetButton.IsEnabled = true;
        FitLayout();
        if (returnFocus && !RunProfileButton.Focus()) FocusLibrary();
    }
}
