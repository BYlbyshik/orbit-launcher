using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    // A session can receive several snapshots (Steam, apps, phone) while the game owns focus.
    // Keep only the newest. The visible controls must remain a consistent, selectable snapshot.
    GameConsoleEntry[]? pendingEntries;
    bool libraryPaused, filterPending, quickPending, heroPending;
    CancellationTokenSource? heroRequest;
    CancellationTokenSource? thumbnailRequest;
    readonly HashSet<Border> pendingThumbnails = new();
    int outstandingQuickIcons;

    static void CancelArt(ref CancellationTokenSource? request)
    {
        request?.Cancel();
        request?.Dispose();
        request = null;
    }

    void PauseLibrary()
    {
        if (closed || libraryPaused) return;
        libraryPaused = true;
        filterPending = searchDelay.IsEnabled;
        searchDelay.Stop();
        if (QuickOpen && (quickQuery != null || outstandingQuickIcons > 0))
        {
            quickPending = true;
            quickQuery?.Cancel();
            quickQuery = null;
            quickArt?.Cancel();
        }
        CancelArt(ref heroRequest);
        CancelArt(ref thumbnailRequest);
        if (sceneRequest != null)
        {
            sceneRequest.Cancel();
            sceneRequest = null;
            sceneChoice = null;
            sceneCover = null;
        }
    }

    void ResumeLibrary()
    {
        if (closed || !libraryPaused) return;
        libraryPaused = false;
        var latest = pendingEntries;
        pendingEntries = null;
        if (latest != null) SetEntries(latest);
        else
        {
            if (filterPending) ShowCategory(category, (Library.SelectedItem as GameConsoleEntry)?.Key);
            else if (heroPending) SetHero();
            if (QuickOpen && quickPending)
                UpdateQuick(true, quickMatches.ElementAtOrDefault(quickIndex)?.Key);
        }
        filterPending = quickPending = false;
        foreach (var border in pendingThumbnails.ToArray())
        {
            ForgetThumbnail(border, null);
            if (border.IsLoaded && border.Background == null) BindThumbnail(border);
        }
        if (!followOrbit && appearance.AccentSource is (GameConsoleAccent.Scene or GameConsoleAccent.Cover)) ApplyTheme();
        else UpdateScene();
    }

    // Recycled containers may be unloaded before an icon arrives.
    void ForgetThumbnail(object sender, RoutedEventArgs? args)
    {
        var border = (Border)sender;
        if (pendingThumbnails.Remove(border)) border.Unloaded -= ForgetThumbnail;
    }
}
