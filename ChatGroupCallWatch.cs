using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace Orbit;

// Only the visible conversation watches its call. A signal schedules an
// early refresh, but never directly adds the sender to the roster.
sealed class ChatGroupCallWatch : IDisposable
{
    readonly LocalMessenger service;
    readonly Dispatcher dispatcher;
    internal event Action? Updated;
    readonly DispatcherTimer timer;
    Guid? room;
    string[] online = [];
    CancellationTokenSource? checking;
    bool pending, disposed;
    internal LocalMessenger.CallRoster? Roster { get; private set; }

    internal ChatGroupCallWatch(LocalMessenger service, Dispatcher dispatcher)
    {
        this.service = service;
        this.dispatcher = dispatcher;
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher);
        timer.Tick += Refresh;
        service.GroupCallChanged += Signal;
    }

    internal void Watch(ChatGroup? group)
    {
        if (disposed) return;
        if (!service.Listening || group?.State != ChatGroupState.Joined) group = null;
        bool changed = group?.Id != room;
        if (changed)
        {
            timer.Stop();
            checking?.Cancel();
            checking = null;
            pending = false;
            Roster = null;
            room = group?.Id;
        }
        if (group is null) return;
        var peers = group.Members.Where(service.Online).ToArray();
        if (!changed && online.SequenceEqual(peers)) return;
        online = peers;
        Schedule(180);
    }

    internal void RefreshSoon()
    {
        if (!disposed && room!=null) Schedule(180);
    }

    void Signal(Guid id)
    {
        if (dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!disposed && room == id) Schedule(180);
        });
    }

    void Schedule(int delay)
    {
        if (checking != null) { pending = true; return; }
        if (timer.IsEnabled && timer.Interval.TotalMilliseconds <= delay) return;
        timer.Stop();
        timer.Interval = TimeSpan.FromMilliseconds(delay);
        timer.Start();
    }

    async void Refresh(object? sender, EventArgs e)
    {
        timer.Stop();
        if (disposed || room is not Guid id) return;
        using var request = new CancellationTokenSource();
        checking = request;
        try
        {
            var next = await Task.Run(() => service.GroupCallMembers(id, request.Token), request.Token);
            if (request.IsCancellationRequested || (Roster?.Session == next?.Session &&
                (next is null || Roster!.Members.SequenceEqual(next.Members)))) return;
            Roster = next;
            Updated?.Invoke();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (checking == request)
            {
                checking = null;
                Schedule(pending ? 180 : Roster != null ? 6000 : 24000);
                pending = false;
            }
        }
    }

    public void Dispose()
    {
        Watch(null);
        disposed = true;
        service.GroupCallChanged -= Signal;
        timer.Tick -= Refresh;
    }
}
