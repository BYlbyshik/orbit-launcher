using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Orbit;

sealed partial class OrbitSession
{
    sealed record ChatPresenceView(Func<LocalMessenger, IEnumerable<string>> Targets, Action Render, bool DuringFullscreen = false);

    readonly HashSet<ChatPresenceView> chatPresenceViews = new();
    DispatcherTimer? chatPresenceTimer;
    CancellationTokenSource? chatPresenceSweep;
    bool chatPresenceProbeQueued;
    int chatPresenceRenderQueued;
    int chatPresenceViewCount;

    bool CanProbeChatPresence => !preview && !exiting && !app.Dispatcher.HasShutdownStarted &&
        chatPresenceViews.Any(view => !DesktopWorkPaused || view.DuringFullscreen);

    void WatchChatPresence(ChatPresenceView view, bool visible)
    {
        if (preview || exiting) return;
        bool changed = visible ? chatPresenceViews.Add(view) : chatPresenceViews.Remove(view);
        if (!changed) return;
        Volatile.Write(ref chatPresenceViewCount, chatPresenceViews.Count);
        if (visible) view.Render();
        UpdateChatPresencePolling();
    }

    void UpdateChatPresencePolling()
    {
        if (!CanProbeChatPresence)
        {
            chatPresenceTimer?.Stop();
            chatPresenceSweep?.Cancel();
            return;
        }

        if (chatPresenceTimer is null)
        {
            chatPresenceTimer = new DispatcherTimer(DispatcherPriority.Background, app.Dispatcher)
                { Interval = TimeSpan.FromSeconds(15) };
            chatPresenceTimer.Tick += (_, _) => QueueChatPresenceProbe();
        }
        chatPresenceTimer.Start();
        QueueChatPresenceProbe();
    }

    void QueueChatPresenceProbe()
    {
        if (!CanProbeChatPresence || chatPresenceProbeQueued) return;
        chatPresenceProbeQueued = true;
        if (chatPresenceSweep is null)
            _ = app.Dispatcher.InvokeAsync(ProbeChatPresence, DispatcherPriority.Background);
    }

    async void ProbeChatPresence()
    {
        chatPresenceProbeQueued = false;
        if (!CanProbeChatPresence) return;
        RenderChatPresence();
        if (localChat is not { Listening: true } service) return;

        var known = service.Profile.Contacts.Select(contact => contact.Id).ToHashSet(StringComparer.Ordinal);
        var peers = chatPresenceViews.Where(view => !DesktopWorkPaused || view.DuringFullscreen)
            .SelectMany(view => view.Targets(service)).Distinct(StringComparer.Ordinal)
            .Where(peer => known.Contains(peer) && service.PresenceNeedsRefresh(peer)).ToArray();
        if (peers.Length == 0) return;

        using var sweep = new CancellationTokenSource();
        chatPresenceSweep = sweep;
        try
        {
            await Parallel.ForEachAsync(peers, new ParallelOptions
            {
                CancellationToken = sweep.Token,
                MaxDegreeOfParallelism = 3
            }, async (peer, token) => { await service.Ping(peer, token); });
        }
        catch (OperationCanceledException) when (sweep.IsCancellationRequested) { }
        finally
        {
            chatPresenceSweep = null;
            if (!exiting) RenderChatPresence();
            if (chatPresenceProbeQueued)
            {
                chatPresenceProbeQueued = false;
                QueueChatPresenceProbe();
            }
        }
    }

    void QueueChatPresenceRender()
    {
        if (exiting || Volatile.Read(ref chatPresenceViewCount) == 0 || app.Dispatcher.HasShutdownStarted ||
            Interlocked.Exchange(ref chatPresenceRenderQueued, 1) != 0) return;
        _ = app.Dispatcher.InvokeAsync(() =>
        {
            Interlocked.Exchange(ref chatPresenceRenderQueued, 0);
            if (!exiting) RenderChatPresence();
        }, DispatcherPriority.Background);
    }

    void RenderChatPresence()
    {
        foreach (var view in chatPresenceViews.ToArray()) view.Render();
    }

    void StopChatPresence()
    {
        chatPresenceTimer?.Stop();
        chatPresenceSweep?.Cancel();
        chatPresenceViews.Clear();
        Volatile.Write(ref chatPresenceViewCount, 0);
    }
}
