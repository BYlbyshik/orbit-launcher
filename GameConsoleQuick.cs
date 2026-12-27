using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

// Only resolve saved keys against the current, already filtered library. Removed
// or hidden items cannot be started from a stale favorite or an old search.
static class GameQuickLibrary
{
    internal static GameConsoleEntry[] Find(GameConsoleEntry[] library, string[] pins, int tab,
        string text, string? current, CancellationToken token)
    {
        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in pins)
            if (!string.IsNullOrEmpty(key)) order.TryAdd(key, order.Count);
        var terms = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var matches = new List<(GameConsoleEntry Entry, int Rank)>();
        foreach (var entry in library)
        {
            token.ThrowIfCancellationRequested();
            bool pinned = order.TryGetValue(entry.Key, out int index);
            if (tab == 1 && !pinned || tab >= 2 && (int)entry.Kind + 2 != tab) continue;
            bool match = true;
            foreach (string term in terms)
                if (!entry.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase) &&
                    !entry.Detail.Contains(term, StringComparison.CurrentCultureIgnoreCase))
                { match = false; break; }
            if (match) matches.Add((entry, entry.Key == current ? -1 : pinned ? index : int.MaxValue));
        }
        // Stable ordering preserves Steam's last-played order within the remaining titles.
        return matches.OrderBy(row => row.Rank).Select(row => row.Entry).ToArray();
    }
}

sealed partial class GameConsoleWindow
{
    static readonly string[] quickLabels = { "Все", "Избранное", "Steam", "Программы", "ImLauncher" };
    readonly List<Button> quickCards = new();
    GameConsoleEntry[] quickMatches = Array.Empty<GameConsoleEntry>();
    int quickTab, quickPage, quickIndex, quickCapacity = 1;
    CancellationTokenSource? quickQuery;
    CancellationTokenSource? quickArt;
    bool quickEditing, quickFocusPending, quickPadHints;
    bool QuickOpen => QuickLayer.Visibility == Visibility.Visible;
    GameConsoleEntry? lensEntry;

    void ConfigureQuick()
    {
        pendingQuickHover.Tick += (_, _) =>
        {
            pendingQuickHover.Stop();
            if (IsConsoleForeground && QuickOpen && !quickEditing) SelectQuickCard(hoverIndex);
        };
        settings.GameQuickPins = (settings.GameQuickPins ?? new()).Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.Ordinal).ToList();
        for (int i = 0; i < quickLabels.Length; i++)
        {
            int tab = i;
            var button = QuickControl(quickLabels[i], () => SelectQuickTab(tab));
            button.Margin = new Thickness(0, 0, 6, 0);
            button.Padding = new Thickness(15, 7, 15, 7);
            QuickTabs.Children.Add(button);
        }
        QuickSearch.IsKeyboardFocusedChanged += (_, _) => QuickSearchBox.SetResourceReference(
            Border.BorderBrushProperty, QuickSearch.IsKeyboardFocused ? "ConsoleFocus" : "ConsoleEdge");
        AuraVolume.IsKeyboardFocusWithinChanged += (_, _) =>
        {
            if (QuickOpen && quickPadHints) PaintQuickHints();
        };
        PreviewMouseDown += (_, _) => QuickInputChanged(false);
        PaintQuickHome();
    }

    Button QuickControl(string label, Action action)
    {
        var button = new Button { Style = (Style)FindResource("ConsoleButton"), Content = label };
        button.Click += (_, _) => action();
        return button;
    }

    static void QuickHighlight(Button button, bool active)
    {
        button.SetResourceReference(BackgroundProperty, active ? "ConsoleAccent" : "ConsoleControl");
        button.SetResourceReference(ForegroundProperty, active ? "ConsoleInk" : "ConsoleText");
    }

    void ToggleQuickHome(object sender, RoutedEventArgs e)
    {
        settings.GameQuickHome = !settings.GameQuickHome;
        PaintQuickHome();
        save();
    }

    void PaintQuickHome()
    {
        bool home = settings.GameQuickHome;
        QuickHighlight(QuickHome, home);
        QuickHomeText.Text = home ? "Стартовый экран" : "При входе";
        string text = home ? "Вернуть витрину при входе" : "Открывать быстрый запуск при входе в игровой режим";
        AutomationProperties.SetName(QuickHome, text);
        QuickHome.ToolTip = text;
    }

    void ToggleHeroPin(object sender, RoutedEventArgs e)
    {
        if (appearanceOpen || meterEditorOpen || runEditorOpen) return;
        if (Library.SelectedItem is GameConsoleEntry entry) PinQuick(entry);
    }

    void PaintHeroPin()
    {
        var entry = Library.SelectedItem as GameConsoleEntry;
        HeroPin.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
        if (entry is not null) PaintQuickStar(HeroPin, entry);
    }

    void PaintQuickStar(Button button, GameConsoleEntry entry)
    {
        bool pinned = settings.GameQuickPins.Contains(entry.Key);
        button.Content = pinned ? "\uE735" : "\uE734";
        button.SetResourceReference(ForegroundProperty, pinned ? "ConsoleAccentText" : "ConsoleText");
        string action = pinned ? "Убрать из избранного" : "В избранное";
        button.ToolTip = action + " · Быстрый запуск";
        AutomationProperties.SetName(button, action + " · " + entry.Name);
    }

    void PinQuick(GameConsoleEntry entry)
    {
        if (!entries.Contains(entry)) return;
        var pins = settings.GameQuickPins;
        if (!pins.Remove(entry.Key)) pins.Insert(0, entry.Key);
        save();
        PaintHeroPin();
        if (QuickOpen) UpdateQuick(true, entry.Key);
    }

    void ToggleQuick(object sender, RoutedEventArgs e)
    {
        if (QuickOpen) { CloseQuick(); return; }
        OpenQuick(null);
    }

    void OpenQuick(string? keep)
    {
        if (closed || launching || resumingGame) return;
        ClosePhone();
        CloseQueue(returnFocus: false);
        CloseChatPanel(returnFocus: false);
        CloseRunEditor(returnFocus: false);
        CloseMeterEditor(focus: false);
        CloseAppearance(commit: false, returnFocus: false);
        QuickLayer.Visibility = Visibility.Visible;
        ConsoleShell.Visibility = Visibility.Collapsed;
        SyncQuickWidgets();
        UpdateChatPanelActivity();
        FitCompactPanels(ActualHeight);
        FitQuick();
        if (IsConsoleForeground) QuickSearch.Focus();
        UpdateQuick(true, keep);
        if (ConsoleMotion && IsConsoleForeground) transitions.Fade(QuickLayer, .5, 150);
    }

    void CloseQuick(bool focus = true)
    {
        if (!QuickOpen) return;
        QuickLayer.Visibility = Visibility.Collapsed;
        quickQuery?.Cancel();
        quickQuery = null;
        quickFocusPending = false;
        quickEditing = false;
        QuickKeyboard.Visibility = Visibility.Collapsed;
        QuickHighlight(QuickType, false);
        QuickSearch.Clear();
        ReleaseQuickArt();
        QuickGrid.Children.Clear();
        quickCards.Clear();
        lensEntry = null;
        if (appearance.Backdrop == GameConsoleBackdrop.Game) UpdateScene();
        quickMatches = Array.Empty<GameConsoleEntry>();
        ConsoleShell.Visibility = Visibility.Visible;
        SyncQuickWidgets();
        UpdateChatPanelActivity();
        FitCompactPanels(ActualHeight);
        if (focus) FocusLibrary();
    }

    void SelectQuickTab(int index)
    {
        quickTab = (index + quickLabels.Length) % quickLabels.Length;
        UpdateQuick(!quickEditing);
    }

    void QuickSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!QuickOpen) return;
        UpdateQuick(false, typing: true);
    }

    void ClearQuickSearch(object sender, RoutedEventArgs e)
    {
        QuickSearch.Clear();
        if (quickEditing) FocusQuickKey(); else QuickSearch.Focus();
    }

    async void UpdateQuick(bool focus, string? keep = null, bool typing = false)
    {
        if (closed || !QuickOpen) return;
        if (libraryPaused) { quickPending = true; return; }
        quickQuery?.Cancel();
        using var request = new CancellationTokenSource();
        quickQuery = request;
        quickFocusPending = focus && !quickEditing;
        pendingQuickHover.Stop();
        QuickGrid.IsHitTestVisible = false;
        QuickAction.IsEnabled = false;
        if (QuickWidgetsActive) PresetButton.IsEnabled = false;
        for (int i = 0; i < QuickTabs.Children.Count; i++)
            QuickHighlight((Button)QuickTabs.Children[i], i == quickTab);
        string text = QuickSearch.Text.Trim();
        QuickPlaceholder.Visibility = QuickSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        QuickClear.Visibility = QuickSearch.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        try
        {
            var token = request.Token;
            if (typing) await Task.Delay(80, token);
            var all = entries;
            var pins = settings.GameQuickPins.ToArray();
            string? current = trackedEntry?.Key;
            int tab = quickTab;
            var results = await Task.Run(() => GameQuickLibrary.Find(all, pins, tab, text, current, token), token);
            if (closed || !QuickOpen || token.IsCancellationRequested || quickQuery != request) return;
            int previous = keep is null ? 0 : Array.FindIndex(results, row => row.Key == keep);
            quickIndex = previous < 0 ? Math.Min(quickIndex, Math.Max(0, results.Length - 1)) : previous;
            quickMatches = results;
            quickQuery = null;
            QuickGrid.IsHitTestVisible = true;
            if (QuickWidgetsActive) PresetButton.IsEnabled = true;
            DrawQuickPage(quickFocusPending);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (quickQuery == request) quickQuery = null;
        }
    }

    void FitQuick()
    {
        QuickLayer.Margin = ConsoleShell.Margin;
        QuickLayer.MaxWidth = appearance.FullWidth || appearance.Layout == GameConsoleLayout.Television
            ? double.PositiveInfinity : 2160;
        if (!QuickOpen) return;
        double w = ActualWidth - QuickLayer.Margin.Left - QuickLayer.Margin.Right;
        double h = ActualHeight - QuickLayer.Margin.Top - QuickLayer.Margin.Bottom;
        QuickTitle.Visibility = w >= 990 + 310 * Math.Max(0, consoleTextScale - 1) ? Visibility.Visible : Visibility.Collapsed;
        QuickThemeButton.Visibility = w >= 560 ? Visibility.Visible : Visibility.Collapsed;
        QuickHomeText.Visibility = w >= 1240 ? Visibility.Visible : Visibility.Collapsed;
        QuickWidgetsText.Visibility = w >= 860 ? Visibility.Visible : Visibility.Collapsed;
        QuickKeyboard.Height = Math.Clamp(h * .42, 145, 332);
        QuickLensText.MaxWidth = Math.Clamp(w * .43, 165, 395);
        QuickLens.Visibility = !quickEditing && h >= (QuickWidgetsActive ? 570 : 497) && quickMatches.Length != 0 ? Visibility.Visible : Visibility.Collapsed;
        QuickHeader.Margin = QuickFilters.Margin = new Thickness(4, 0, 4, h < 570 ? 7 : 14);
        PaintQuickHints();
    }

    void QuickInputChanged(bool pad)
    {
        if (quickPadHints == pad) return;
        quickPadHints = pad;
        LibraryTriggerHint.Visibility = pad ? Visibility.Visible : Visibility.Collapsed;
        if (QuickOpen) PaintQuickHints();
    }

    void SelectQuickCard(int index)
    {
        if (quickQuery != null || index < 0 || index >= quickMatches.Length) return;
        quickIndex = index;
        var entry = quickMatches[index];
        bool resume = trackedEntry?.Key == entry.Key;
        bool changed = lensEntry?.Key != entry.Key;
        lensEntry = entry;
        if (changed && QuickWidgetsActive) ApplyPreset();
        if (appearance.Backdrop == GameConsoleBackdrop.Game) UpdateScene();
        QuickActionTitle.Text = entry.Name;
        QuickActionDetail.Text = resume ? "Окно уже открыто" : entry.Detail;
        QuickActionIcon.Text = resume ? "\uE768" : entry.Kind switch
        {
            GameConsoleKind.Steam => "\uE7FC", GameConsoleKind.Packs => "\uE7B8", _ => "\uECAA"
        };
        bool opening = LaunchPending(entry);
        QuickAction.Content = opening ? "Запуск…" : resume ? "Продолжить" : entry.Target?.Button ??
            (entry.Kind == GameConsoleKind.Steam ? "Играть" : "Открыть");
        QuickAction.IsEnabled = !opening && !launching && !resumingGame;
        if (changed && QuickLens.IsVisible && ConsoleMotion && IsConsoleForeground)
            transitions.Fade(QuickLensText, .48, 142);
    }

    void QuickActionClick(object sender, RoutedEventArgs e)
    {
        if (lensEntry is { } current && current == quickMatches.ElementAtOrDefault(quickIndex))
            OpenQuickEntry(current);
    }

    readonly DispatcherTimer pendingQuickHover = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(115) };
    int hoverIndex;

    void SetQuickHover(int index)
    {
        if (quickEditing || quickQuery is not null || !QuickOpen || index == quickIndex || !IsConsoleForeground) return;
        if (pendingQuickHover.IsEnabled && hoverIndex == index) return;
        pendingQuickHover.Stop();
        hoverIndex = index;
        pendingQuickHover.Start();
    }

    bool QuickVolumeFocused => QuickWidgetsActive && AuraVolume.IsVisible && AuraVolume.IsKeyboardFocusWithin;

    void PaintQuickHints()
    {
        if (quickPadHints && QuickVolumeFocused)
        {
            QuickHints.Text = "← / →   Громкость AURA      A   Вкл./выкл. звук      ↑   К карточкам      ↓   Показатели      B   Назад";
            return;
        }
        QuickHints.Text = quickPadHints
            ? quickEditing
                ? "A   Ввести      X   Стереть      LB / RB   Язык      Menu   Пробел      Y / B   Готово"
                : "A   Открыть      X   Избранное      Y   Клавиатура      LB / RB   Разделы      LT / RT   Страницы      Menu   Виджеты      B   Назад"
            : quickEditing
                ? "Стрелки   Выбор клавиши      Enter   Ввести      Esc   Скрыть клавиатуру"
                : "Ctrl+F   Поиск      Insert   Избранное      PgUp / PgDn   Страницы      Ctrl+I   Виджеты      Esc   Назад";
    }

    void ResizeQuickStage(object sender, SizeChangedEventArgs e)
    {
        if (QuickOpen) DrawQuickPage(QuickGrid.IsKeyboardFocusWithin || quickFocusPending);
    }

    void ReleaseQuickArt()
    {
        pendingQuickHover.Stop();
        quickCovers.Clear();
        outstandingQuickIcons = 0;
        quickArt?.Cancel();
        quickArt?.Dispose();
        quickArt = null;
    }

    void DrawQuickPage(bool focus)
    {
        if (closed || !QuickOpen || QuickStage.ActualWidth <= 0 || QuickStage.ActualHeight <= 0) return;
        if (libraryPaused) { quickPending = true; return; }
        if (quickQuery != null) { quickFocusPending |= focus; return; }
        double w = QuickStage.ActualWidth, h = QuickStage.ActualHeight;
        double scale = Math.Clamp(consoleTextScale, .88, 1.48);
        bool compact = !appearance.FullWidth && appearance.Layout != GameConsoleLayout.Television && w >= 1040;
        int maxColumns = compact ? 7 : w > 2160 && appearance.FullWidth ? 10 : 6;
        int cols = Math.Clamp((int)Math.Round(w / ((compact ? 246 : 315) * scale)), 2, maxColumns);
        int rows = Math.Clamp((int)Math.Round(h / Math.Max(compact ? 134 : 154, w / cols * .67)), 1, compact ? 5 : 4);
        double cellHeight = Math.Min(h / rows, w / cols * .8);
        quickCapacity = cols * rows;
        quickPage = quickIndex / quickCapacity;
        int pages = Math.Max(1, (quickMatches.Length + quickCapacity - 1) / quickCapacity);
        QuickCount.Text = $"{quickPage + 1}  /  {pages}";
        QuickPrev.IsEnabled = quickPage > 0;
        QuickNext.IsEnabled = quickPage + 1 < pages;
        QuickEmpty.Text = loading && entries.Length == 0 ? "Читаем локальные библиотеки…" :
            QuickSearch.Text.Trim().Length != 0 ? "Совпадений нет. Попробуй другое название." :
            quickTab == 1 ? "Отметь звёздочкой игру, сборку или программу.\nЗдесь появится твоё избранное." :
            "В этом разделе пока пусто.";
        QuickEmpty.Visibility = quickMatches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ReleaseQuickArt();
        quickArt = new CancellationTokenSource();
        QuickGrid.Children.Clear();
        quickCards.Clear();
        QuickGrid.Rows = rows;
        QuickGrid.Columns = cols;
        QuickGrid.Height = cellHeight * rows;
        int start = quickPage * quickCapacity;
        for (int i = start; i < Math.Min(start + quickCapacity, quickMatches.Length); i++)
            AddQuickCard(quickMatches[i], i, cellHeight, w / cols);
        if (quickMatches.Length == 0)
        {
            lensEntry = null;
            if (QuickWidgetsActive) ApplyPreset();
        }
        else SelectQuickCard(quickIndex);
        FitQuick();
        if (focus && !quickEditing) FocusQuickResult();
        if (quickQuery is null) quickFocusPending = false;
    }

    void FocusQuickResult()
    {
        if (!IsConsoleForeground) return;
        if (quickQuery is not null) { quickFocusPending = true; return; }
        int index = quickIndex % quickCapacity;
        if (quickCards.Count == 0) { QuickSearch.Focus(); return; }
        if (index >= quickCards.Count) return;
        Button target = quickCards[index];
        if (!target.Focus()) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (IsConsoleForeground && QuickOpen && !quickEditing && quickCards.Contains(target) && target.IsVisible)
                target.Focus();
        });
    }

    void MoveQuickPage(int change)
    {
        if (quickQuery is not null || quickMatches.Length == 0) return;
        int page = quickPage + change;
        if (page < 0 || page * quickCapacity >= quickMatches.Length) return;
        quickIndex = page * quickCapacity;
        DrawQuickPage(!quickEditing);
    }

    void PageQuickWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || quickEditing || QuickShelf.IsMouseOver) return;
        QuickInputChanged(false);
        MoveQuickPage(e.Delta < 0 ? 1 : -1);
        e.Handled = true;
    }

    void PreviousQuickPage(object sender, RoutedEventArgs e) => MoveQuickPage(-1);
    void NextQuickPage(object sender, RoutedEventArgs e) => MoveQuickPage(1);

    void OpenQuickEntry(GameConsoleEntry entry)
    {
        if (closed || libraryPaused || !QuickOpen || launching || LaunchPending(entry) || resumingGame || quickQuery is not null ||
            !entries.Contains(entry) || !quickMatches.Contains(entry)) return;
        CloseQuick(false);
        SelectQuickInLibrary(entry);
        LaunchSelected();
    }
}
