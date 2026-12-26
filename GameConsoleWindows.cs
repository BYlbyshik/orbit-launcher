using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    WindowDeck? windowDeck;
    DispatcherTimer? windowRefresh;
    CancellationTokenSource? windowActivity;
    bool WindowsOpen => windowDeck is not null;
    bool switchingWindow;

    void ToggleWindows(object sender, RoutedEventArgs e)
    {
        if (WindowsOpen) { CloseWindows(); return; }
        if (closed || launching || waitingForLaunch || resumingGame || PhoneOpen) return;
        CloseQuick(false);
        var deck = new WindowDeck(this, false, "Открытые окна");
        windowDeck = deck;
        deck.Dismissed += () => CloseWindows();
        deck.Picked += SwitchToWindow;
        deck.CloseRequested += RequestWindowClose;
        WindowLayer.Children.Add(deck);
        ConsoleShell.Visibility = Visibility.Collapsed;
        WindowLayer.Visibility = Visibility.Visible;
        UpdateChatPanelActivity();
        FitCompactPanels(ActualHeight);
        SetWindowsActive(IsConsoleForeground);
        if (IsConsoleForeground) deck.FocusCurrent();
    }

    void SetWindowsActive(bool active)
    {
        windowRefresh?.Stop();
        windowRefresh = null;
        windowActivity?.Cancel();
        windowActivity?.Dispose();
        windowActivity = null;
        switchingWindow = false;
        windowDeck?.Suspend(!active);
        if (!active || windowDeck == null) return;
        windowActivity = new();
        windowRefresh = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1.6) };
        windowRefresh.Tick += RefreshWindowList;
        RefreshWindowList(this, EventArgs.Empty);
    }

    // One outstanding read at a time. Never poll for windows while the game is in front.
    async void RefreshWindowList(object? sender, EventArgs e)
    {
        if (windowDeck is not { } deck || windowActivity is null || windowRefresh == null) return;
        windowRefresh.Stop();
        var token = windowActivity.Token;
        var hidden = settings.HiddenItems.ToArray();
        try
        {
            var groups = await Task.Run(() => RunningApps.Snapshot()
                .Where(app => !hidden.Any(item => RunningApps.Matches(item, app))).ToArray(), token);
            if (!token.IsCancellationRequested) deck.SetRows(groups);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            if (!token.IsCancellationRequested) deck.Feedback("Не удалось обновить список окон. Повторяем…");
        }
        finally
        {
            if (!token.IsCancellationRequested) windowRefresh?.Start();
        }
    }

    async void SwitchToWindow(WindowDeck.Row row)
    {
        if (switchingWindow || windowDeck is not { } deck || windowActivity == null) return;
        var token = windowActivity.Token;
        switchingWindow = true;
        var result = await Task.Run(() => RunningApps.Restore(row.Window, () => !token.IsCancellationRequested));
        if (windowDeck != deck) return;
        if (result == WindowActivation.Foreground)
        {
            // Foreground hand-off can trigger Deactivated before the worker returns.
            if (token.IsCancellationRequested && IsConsoleForeground) return;
            CloseWindows(false);
            MinimizeConsole();
            return;
        }
        if (token.IsCancellationRequested) return;
        switchingWindow = false;
        deck.Feedback(result switch
        {
            WindowActivation.Busy => "Окно пока не отвечает. Попробуйте ещё раз.",
            WindowActivation.AttentionRequired => "Windows запросила выбор окна на панели задач.",
            _ => "Окно больше недоступно."
        });
    }

    async void RequestWindowClose(WindowDeck.Row row)
    {
        if (switchingWindow || windowDeck is not { } deck || windowActivity == null) return;
        var token = windowActivity.Token;
        bool sent = await Task.Run(() => !token.IsCancellationRequested && RunningApps.ClosePreview(row.Window));
        if (!token.IsCancellationRequested)
            deck.Feedback(sent ? "Запрос отправлен. Приложение может попросить сохранить изменения." : "Не удалось закрыть окно.");
    }

    void CloseWindows(bool focus = true)
    {
        if (windowDeck == null) return;
        SetWindowsActive(false);
        windowDeck.Dispose();
        windowDeck = null;
        WindowLayer.Children.Clear();
        WindowLayer.Visibility = Visibility.Collapsed;
        if (closed) return;
        ConsoleShell.Visibility = Visibility.Visible;
        UpdateChatPanelActivity();
        FitCompactPanels(ActualHeight);
        if (focus) WindowsButton.Focus();
    }
}
