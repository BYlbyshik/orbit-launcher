using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace Orbit;

// A WPF animation clock on the overlay can block input in
// MediaContext.CompleteRender after the last visible frame. Run a single
// short-lived timer per window, advancing by elapsed time even under load.
sealed class GameMotion
{
    sealed record Transition(object Target, long Start, int Delay, int Duration, bool Quadratic,
        Action<double> Frame, Action? Completed);

    readonly List<Transition> pending = new();
    readonly DispatcherTimer timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(16) };

    internal GameMotion() => timer.Tick += (_, _) => Tick();
    internal bool Running => timer.IsEnabled;

    // Frame receives the fraction of travel remaining, from 1 down to 0.
    internal void Start(object target, int duration, Action<double> frame, int delay = 0,
        bool quadratic = false, Action? completed = null)
    {
        Finish(target);
        pending.Add(new(target, Stopwatch.GetTimestamp(), delay, duration, quadratic, frame, completed));
        frame(1);
        timer.Start();
    }

    internal void Fade(UIElement element, double from, int duration, Action? completed = null) =>
        Start(element, duration, left => element.Opacity = 1 - (1 - from) * left, completed: completed);

    void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            var item = pending[i];
            double elapsed = Stopwatch.GetElapsedTime(item.Start, now).TotalMilliseconds - item.Delay;
            if (elapsed <= 0) continue;
            if (elapsed >= item.Duration) { FinishAt(i); continue; }
            double left = 1 - elapsed / item.Duration;
            item.Frame(item.Quadratic ? left * left : left * left * left);
        }
    }

    void FinishAt(int index)
    {
        var item = pending[index];
        pending.RemoveAt(index);
        if (pending.Count == 0) timer.Stop();
        item.Frame(0);
        item.Completed?.Invoke();
    }

    internal void Finish(object target)
    {
        for (int i = pending.Count - 1; i >= 0; i--)
            if (ReferenceEquals(pending[i].Target, target)) { FinishAt(i); return; }
    }

    internal void FinishAll()
    {
        while (pending.Count > 0) FinishAt(pending.Count - 1);
    }
}
