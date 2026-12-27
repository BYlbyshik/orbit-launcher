using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using static Orbit.Visuals;

namespace Orbit;

// The integrated preview shares the console profile and its exclusive writer lock.
// It never listens for the stable installer's shutdown signal.
static class DesktopPreview
{
    const string Wake = @"Local\OrbitLauncher.DesktopPreview.Show";
    const string Stable = @"Local\OrbitLauncher";

    internal static bool StableRunning()
    {
        try
        {
            if (!Mutex.TryOpenExisting(Stable, out var owner)) return false;
            owner.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException) { return true; }
    }

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length != 0) return;
        using var instance = new Mutex(true, @"Local\OrbitLauncher.GamePreview", out bool first);
        if (!first)
        {
            if (EventWaitHandle.TryOpenExisting(Wake, out var existing))
            {
                using (existing) existing.Set();
            }
            else MessageBox.Show("Профиль занят отдельной игровой версией. Закрой её, чтобы открыть меню Orbit 3.0.",
                "Orbit 3.0", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            using var wake = new EventWaitHandle(false, EventResetMode.AutoReset, Wake);
            Catalog.UseGamePreviewProfile();
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            MenuTheme.Install(app);
            using var orbit = new OrbitSession(app, preview: false, desktopPreview: true);
            app.Startup += (_, _) => orbit.Start(null, null, login: false);
            var wait = ThreadPool.RegisterWaitForSingleObject(wake, (_, _) =>
            {
                if (!app.Dispatcher.HasShutdownStarted) app.Dispatcher.BeginInvoke(orbit.ReopenDesktopPreview);
            }, null, Timeout.Infinite, false);
            try { app.Run(); }
            finally { wait.Unregister(null); }
        }
        finally { instance.ReleaseMutex(); }
    }
}

sealed partial class OrbitSession
{
    readonly bool desktopPreview;
    bool otherDock;
    long nextDockOwnerCheck;
    const int DesktopGames = 34;
    string? desktopGameShortcut;

    void PrepareDesktopPreview()
    {
        otherDock = DesktopPreview.StableRunning();
        // Keep a separate shortcut from the installed copy. Explicit user bindings survive restarts.
        if (settings.UseWindowsKey)
        {
            settings.UseWindowsKey = false;
            if (settings.Modifiers == 3 && settings.Hotkey == "Space") settings.Modifiers = 7;
            if (settings.ChatHotkeyModifiers == 3 && settings.ChatHotkey == "M") settings.ChatHotkeyModifiers = 7;
        }
        settings.CompactTaskbar = false;
    }

    internal void ReopenDesktopPreview()
    {
        if (exiting || !desktopReady || modal) return;
        if (gameConsole is { } console) console.Present();
        else Open();
    }

    // Only check when already maintaining the visible desktop. No polling in games.
    void UpdateDockOwner(long now)
    {
        if (!desktopPreview || now < nextDockOwnerCheck) return;
        nextDockOwnerCheck = now + 3500;
        bool occupied = DesktopPreview.StableRunning();
        if (occupied == otherDock) return;
        otherDock = occupied;
        if (otherDock)
        {
            StopMinimizeEffects();
            SetDockVisible(false, immediate: true);
        }
        else StartMinimizeEffects();
        nextShellLayout = 0;
        UpdateProximityTimer();
        if (launcher.IsVisible && page == "Настройки") BuildLauncher();
    }

    void BindGameShortcut()
    {
        if (dockSource is not { IsDisposed: false } source || desktopGameShortcut is not null) return;
        foreach (var (modifiers, label) in GameConsoleWindow.GameShortcuts)
        {
            if (!Native.RegisterHotKey(source.Handle, DesktopGames, modifiers, (uint)KeyInterop.VirtualKeyFromKey(Key.F9))) continue;
            desktopGameShortcut = label;
            return;
        }
    }

    void SwitchGameMode()
    {
        if (modal || exiting || !desktopReady) return;
        if (gameConsole is not { } console) { OpenGameConsole(); return; }
        HideLauncherImmediately();
        console.SwitchGameFocus();
    }

    Panel DesktopPreviewInfo()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        var build = typeof(OrbitSession).Assembly.GetName().Version!;
        var version = Label($"Orbit {build.ToString(3)}  ·  Preview", 21, Text, true);
        panel.Children.Add(version);
        void LineOfText(string content)
        {
            var line = Label(content, 13, Muted);
            line.TextWrapping = TextWrapping.Wrap;
            line.Margin = new Thickness(0, 10, 0, 0);
            panel.Children.Add(line);
        }
        LineOfText("Меню, игры, чаты и телефон используют один профиль OrbitGamePreview. При выходе из игрового режима подключение остаётся активным.");
        LineOfText(otherDock ? "Запущена установленная версия Orbit. Её док и клавиша Win остаются на месте. Чтобы открыть это меню, запусти файл ещё раз или используй значок Orbit 3.0 в трее."
            : "Меню доступно из дока и значка Orbit 3.0 в трее. Клавиша Win и панель Windows сохраняют обычное поведение.");
        LineOfText("Эта сборка запускается из файла. Автозапуск, установка обновлений и удаление установленной версии здесь отключены.");
        var exit = Button(Label("Завершить Orbit 3.0", 13, Text, true), Exit, Chrome(ThemeTone.Control, "#494F6D"));
        exit.HorizontalAlignment = HorizontalAlignment.Left;
        exit.Margin = new Thickness(0, 16, 0, 0);
        panel.Children.Add(exit);
        return panel;
    }
}
