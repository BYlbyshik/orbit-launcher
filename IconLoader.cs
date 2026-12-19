using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

static class IconLoader
{
    static readonly BlockingCollection<Action> work = new();
    static readonly ConcurrentDictionary<(string Key, int Size, bool Square), Lazy<Task<ImageSource?>>> requests = new();

    static IconLoader()
    {
        var thread = new Thread(() =>
        {
            foreach (var action in work.GetConsumingEnumerable()) action();
        }) { IsBackground = true, Name = "Orbit icon loader" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public static void Bind(FrameworkElement owner, Item item, Action<ImageSource> apply, int size = 144, bool square = false)
    {
        var task = requests.GetOrAdd((square ? item.Target : item.IconPath ?? item.Target, size, square),
            _ => new Lazy<Task<ImageSource?>>(() =>
            {
                var ready = new TaskCompletionSource<ImageSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
                work.Add(() =>
                {
                    try
                    {
                        var source = square ? item with { IconPath = Catalog.SteamGameIcon(item.Target) } : item;
                        ready.SetResult(Catalog.Icon(source, size));
                    }
                    catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or
                        ArgumentException or InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.COMException)
                    {
                        ready.SetResult(null);
                    }
                });
                return ready.Task;
            })).Value;
        if (task.IsCompletedSuccessfully)
        {
            if (task.Result is { } icon) apply(icon);
            return;
        }

        _ = task.ContinueWith(completed =>
        {
            if (completed.Result is not { } icon || owner.Dispatcher.HasShutdownStarted) return;
            owner.Dispatcher.BeginInvoke(() => apply(icon), DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    internal static async Task DrainPreview()
    {
        await Task.WhenAll(requests.Values.Where(entry => entry.IsValueCreated).Select(entry => entry.Value));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
}
