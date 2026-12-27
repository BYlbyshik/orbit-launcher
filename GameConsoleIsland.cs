using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    const int IslandHotkey = 34;
    GameIsland? gameIsland;
    RunningWindow? islandGame;
    string? islandShortcut;
    string baseExitHint = "";
    internal bool IslandVisible => gameIsland is not null;

    internal void UpdateIslandTarget(RunningWindow? target)
    {
        if (islandGame?.Handle == target?.Handle) return;
        islandGame = target;
        gameIsland?.CheckAnchor(IslandForeground());
        ConfigureIslandHotkey();
    }

    internal nint CurrentForeground()
    {
        if (closed) return 0;
        var foreground = Native.GetForegroundWindow();
        return foreground;
    }

    internal nint IslandForeground()
    {
        var foreground = CurrentForeground();
        if (foreground == 0) return 0;
        if (IsConsoleForeground && source?.Handle == foreground) return foreground;
        return islandGame?.Handle == foreground ? foreground : 0;
    }

    void ConfigureIslandHotkey()
    {
        if (closed || source is not { IsDisposed: false } live) return;
        if ((!IsConsoleForeground && islandGame is null) ||
            (appearanceOpen ? SavedConsoleAppearance() : appearance).IslandEdge == GameIslandEdge.Off)
        {
            if (islandShortcut is not null) Native.UnregisterHotKey(live.Handle, IslandHotkey);
            islandShortcut = null;
        }
        else if (islandShortcut is null)
        {
            foreach (var (modifiers, label) in new[] { (0x4003u, "Ctrl+Alt+F8"), (0x4007u, "Ctrl+Alt+Shift+F8") })
            {
                if (!Native.RegisterHotKey(live.Handle, IslandHotkey, modifiers, (uint)KeyInterop.VirtualKeyFromKey(Key.F8))) continue;
                islandShortcut = label;
                break;
            }
        }
        if (IsConsoleForeground)
        {
            ExitHint.Text = (islandShortcut is null ? "" : $"Остров  {islandShortcut}   ·   ") + baseExitHint;
            if (appearanceOpen) PaintIslandOptions();
        }
    }

    void PaintIslandOptions()
    {
        PaintSelection(IslandEdges, appearance.IslandEdge.ToString());
        PaintSelection(IslandDurations, appearance.IslandSeconds.ToString(CultureInfo.InvariantCulture));
        bool enabled = appearance.IslandEdge != GameIslandEdge.Off;
        IslandDiagram.VerticalAlignment = appearance.IslandEdge == GameIslandEdge.Bottom ?
            VerticalAlignment.Bottom : VerticalAlignment.Top;
        IslandDiagram.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        IslandDurations.IsEnabled = IslandTry.IsEnabled = enabled;
        IslandHint.Text = !enabled ? "После сохранения сочетание отключится." :
            islandShortcut is not null ? $"Открыть и скрыть  ·  {islandShortcut}" :
            settings.GameConsoleAppearance?.IslandEdge == GameIslandEdge.Off ? "Сочетание появится после сохранения." :
            "Оба сочетания заняты.";
    }

    void SelectIslandOption(object sender, RoutedEventArgs e)
    {
        if (!appearanceOpen || sender is not Button { Tag: string value }) return;
        gameIsland?.Close();
        if (int.TryParse(value, out int duration)) appearance = appearance with { IslandSeconds = duration };
        else if (Enum.TryParse<GameIslandEdge>(value, out var edge)) appearance = appearance with { IslandEdge = edge };
        PaintIslandOptions();
    }

    void PreviewIsland(object sender, RoutedEventArgs e) => ToggleIsland();

    void ToggleIsland()
    {
        if (gameIsland is not null) { gameIsland.Close(); return; }
        if (closed || appearance.IslandEdge == GameIslandEdge.Off) return;
        nint target = IslandForeground();
        if (target == 0) return;
        if (islandGame is { } tracked && target == tracked.Handle && !RunningApps.IsSameGameWindow(tracked)) return;
        string title = islandGame?.Handle == target ? trackedEntry?.Name ?? "Orbit" : "Orbit";
        var panel = new GameIsland(this, target, title, appearance, islandShortcut, ConsoleMotion);
        gameIsland = panel;
        panel.Closed += (_, _) =>
        {
            if (gameIsland != panel) return;
            gameIsland = null;
            UpdateConsolePlayerActivity();
        };
        // Refresh speaker state even if the full conversations panel has stayed closed.
        IslandOpening?.Invoke();
        PaintIsland();
        panel.Present();
    }

    internal event Action? IslandOpening;

    void PaintIsland()
    {
        if (gameIsland is not { } island) return;
        island.UpdateState(consoleCall, chatUnread, musicTimer.IsEnabled ? consoleTrack : null);
        UpdateConsolePlayerActivity();
    }

    internal void IslandPlayerChanged()
    {
        UpdateConsolePlayerActivity();
        if (gameIsland?.WantsMusic == true) ReadPlayer();
    }

    internal void IslandMusic(AuraMusic displayed, MusicCommand command)
    {
        if (gameIsland?.WantsMusic != true || consoleTrack is not { } latest ||
            displayed.Session != latest.Session || displayed.TrackKey != latest.TrackKey) return;
        SendPlayerCommand(command);
    }

    internal async Task IslandCall(CallButtonState displayed, GameConsoleCallAction action)
    {
        if (closed || consoleCall?.Buttons != displayed || CallActionRequested is not { } control) return;
        if (action == GameConsoleCallAction.Open && IsConsoleForeground) MinimizeConsole();
        await control(displayed, action);
    }

    internal void RevealIslandChats()
    {
        if (!OrbitComponents.Transport) return;
        if (closed) return;
        gameIsland?.Close();
        CloseWindows(false);
        CloseQuick(false);
        ClosePhone();
        Present();
        if (appearanceOpen || runEditorOpen || meterEditorOpen)
        {
            // Keep unsaved settings intact when an editor is on screen.
            MinimizeConsole();
            chat(consoleCall?.Conversation);
            return;
        }
        if (!chatPanelOpen) ToggleChatPanel();
    }
}
