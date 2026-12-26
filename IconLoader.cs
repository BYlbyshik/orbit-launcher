using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

static class IconLoader
{
    sealed record Subscriber(Dispatcher Dispatcher, Action<ImageSource> Apply, CancellationToken Token, Action? Missing);
    sealed record Request(string Key, Item Item, int Size, bool Square)
    {
        internal readonly List<Subscriber> Views = new();
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Complete()
        {
            // The blocking enumerator holds its last request until another icon arrives.
            // Queued dispatcher callbacks have already captured their individual subscriber.
            Views.Clear();
            Done.TrySetResult();
        }
    }

    // Only keep requests for the duration of a read. Catalog owns all cached pixels.
    static readonly BlockingCollection<Request> work = new();
    static readonly Dictionary<string, Request> pending = new(StringComparer.OrdinalIgnoreCase);

    static IconLoader()
    {
        var thread = new Thread(() =>
        {
            foreach (var request in work.GetConsumingEnumerable()) Read(request);
        }) { IsBackground = true, Name = "Orbit icon loader" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public static void Bind(FrameworkElement owner, Item item, Action<ImageSource> apply, int size = 144,
        bool square = false, CancellationToken token = default, Action? missing = null)
    {
        if (token.IsCancellationRequested) return;
        string key = Catalog.IconKey(item, size, square);
        ImageSource? image;
        lock (pending)
        {
            if (!Catalog.Icons.TryGet(key, out image))
            {
                if (!pending.TryGetValue(key, out var request))
                {
                    request = new(key, item, size, square);
                    pending.Add(key, request);
                    work.Add(request);
                }
                request.Views.Add(new(owner.Dispatcher, apply, token, missing));
                return;
            }
        }
        if (token.IsCancellationRequested) return;
        if (image is not null) apply(image);
        else missing?.Invoke();
    }

    static void Read(Request request)
    {
        lock (pending)
        {
            if (request.Views.All(view => view.Token.IsCancellationRequested))
            {
                pending.Remove(request.Key);
                request.Complete();
                return;
            }
        }

        ImageSource? image = null;
        try
        {
            image = Catalog.Icon(request.Item, request.Size, request.Square);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or NotSupportedException or FormatException or
            System.Runtime.InteropServices.COMException) { }
        lock (pending)
        {
            pending.Remove(request.Key);
            // Queue callbacks before marking the request complete for preview renders.
            foreach (var view in request.Views)
            {
                if (view.Token.IsCancellationRequested || view.Dispatcher.HasShutdownStarted ||
                    (image is null && view.Missing is null)) continue;
                view.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                {
                    if (view.Token.IsCancellationRequested) return;
                    if (image is not null) view.Apply(image);
                    else view.Missing?.Invoke();
                });
            }
            request.Complete();
        }
    }

    internal static async Task DrainPreview()
    {
        Task[] running;
        lock (pending) running = pending.Values.Select(entry => entry.Done.Task).ToArray();
        await Task.WhenAll(running);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
}
