using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    sealed record SearchInput(string Term, bool LibraryOnly, bool SteamEnabled,
        IReadOnlyList<Item> Apps, IReadOnlyList<Item> Games, Item[] Saved, string[] Hidden);
    sealed record SearchOutput(Item[] Apps, Item[] Games, Item? First);
    CancellationTokenSource? activeSearch;
    Task? searchJob;
    string? displayedSearch;

    void CancelSearch()
    {
        var cancellation = activeSearch;
        var pending = searchJob;
        activeSearch = null;
        searchJob = null;
        if (cancellation is null) return;
        cancellation.Cancel();
        if (pending is null || pending.IsCompleted) cancellation.Dispose();
        else _ = pending.ContinueWith(_ => cancellation.Dispose(), TaskScheduler.Default);
    }

    void QueueSearch(ScrollViewer target, string term, int generation)
    {
        var input = new SearchInput(term, page == "Steam", settings.Steam, apps, games,
            favorites.Concat(settings.Pins).Concat(settings.Sections.SelectMany(section => section.Items)).ToArray(),
            settings.HiddenItems.Select(item => item.Target).ToArray());
        if (preview)
        {
            ShowSearch(target, input, FindMatches(input, CancellationToken.None), generation);
            return;
        }

        var source = new CancellationTokenSource();
        activeSearch = source;
        var token = source.Token;
        searchJob = FindAndShow();

        async Task FindAndShow()
        {
            try
            {
                var output = await Task.Run(() => FindMatches(input, token), token).ConfigureAwait(false);
                if (token.IsCancellationRequested || target.Dispatcher.HasShutdownStarted) return;
                await target.Dispatcher.InvokeAsync(() => ShowSearch(target, input, output, generation),
                    DispatcherPriority.Background, token);
            }
            catch (OperationCanceledException) { }
        }
    }

    static SearchOutput FindMatches(SearchInput input, CancellationToken token)
    {
        var hidden = new HashSet<string>(input.Hidden, StringComparer.OrdinalIgnoreCase);
        int Rank(Item item) => item.Name.Equals(input.Term, StringComparison.CurrentCultureIgnoreCase) ? 0
            : item.Name.StartsWith(input.Term, StringComparison.CurrentCultureIgnoreCase) ? 1 : 2;
        bool Match(Item item)
        {
            token.ThrowIfCancellationRequested();
            return !hidden.Contains(item.Target) && (item.Name.Contains(input.Term, StringComparison.CurrentCultureIgnoreCase)
                || IsWeb(item) && item.Target.Contains(input.Term, StringComparison.OrdinalIgnoreCase));
        }
        var applications = input.LibraryOnly ? Array.Empty<Item>() : input.Saved.Concat(input.Apps)
            .Where(item => !IsGame(item)).DistinctBy(item => IsWeb(item) ? item.Target : item.Name, StringComparer.CurrentCultureIgnoreCase)
            .Where(Match).OrderBy(Rank).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        IEnumerable<Item> gameSource = input.LibraryOnly ? input.Games : input.SteamEnabled ? input.Games.Concat(input.Saved) : input.Saved;
        var installed = gameSource.Where(IsGame).Where(Match).DistinctBy(item => item.Target, StringComparer.OrdinalIgnoreCase)
            .OrderBy(Rank).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        Item? app = applications.FirstOrDefault();
        Item? game = installed.FirstOrDefault();
        Item? first = app is null || game is not null && Rank(game) < Rank(app) ? game : app;
        return new SearchOutput(applications, installed, first);
    }

    void ShowSearch(ScrollViewer target, SearchInput input, SearchOutput output, int generation)
    {
        if (exiting || generation != resultGeneration || results != target || input.Term != query.Trim()) return;
        if (MenuTheme.IsMenuOpen && !preview) { refreshAfterMenu = true; return; }
        displayedSearch = input.Term;
        firstResult = output.First;
        var list = new StackPanel();
        target.Content = list;
        if (output.Apps.Length > 0)
        {
            var pages = new StackPanel();
            list.Children.Add(pages);
            int next = 0;
            Button? more = null;
            void Append()
            {
                if (generation != resultGeneration || target != results) return;
                int count = Math.Min(50, output.Apps.Length - next);
                AddSection(pages, next == 0 ? "Приложения" : "", output.Apps.AsSpan(next, count).ToArray(), total: output.Apps.Length);
                next += count;
                if (more is not null && next >= output.Apps.Length) more.Visibility = Visibility.Collapsed;
            }
            Append();
            if (next < output.Apps.Length)
            {
                more = Button(Label("Показать ещё", 12, Accent, true), Append, Brush("#303953"));
                more.HorizontalAlignment = HorizontalAlignment.Center;
                list.Children.Add(more);
            }
        }
        AddSection(list, input.LibraryOnly ? "Установленные игры" : "Steam", output.Games, true);
        if (output.First is null)
        {
            bool loading = input.LibraryOnly ? steamLoading : appsLoading;
            list.Children.Add(Empty(loading ? "Обновляем каталог…" : "Ничего не найдено",
                "Попробуйте другое название или проверьте список скрытых приложений."));
        }
        target.ScrollToTop();
    }

    async Task LaunchSearchResult()
    {
        searchTimer.Stop();
        string term = query.Trim();
        if (term.Length == 0 || displayedSearch != term && searchJob is null) RenderResults();
        if (searchJob is { } pending) await pending;
        if (query.Trim() != term || term.Length > 0 && displayedSearch != term || firstResult is null) return;
        Launch(firstResult);
    }
}
