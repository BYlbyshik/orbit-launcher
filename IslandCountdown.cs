using System;

namespace Orbit;

enum CountdownState { Ready, Running, Paused, Finished }

sealed class IslandCountdown(TimeProvider clock)
{
    TimeSpan remaining;
    long startedAt;

    public CountdownState State { get; private set; }
    public TimeSpan Duration { get; private set; }
    public TimeSpan Remaining => State == CountdownState.Running
        ? TimeSpan.FromTicks(Math.Max(0, (remaining - clock.GetElapsedTime(startedAt)).Ticks))
        : remaining;

    public void Start(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(duration));
        Duration = remaining = duration;
        startedAt = clock.GetTimestamp();
        State = CountdownState.Running;
    }

    public void Pause()
    {
        if (State != CountdownState.Running) return;
        var left = Remaining;
        if (left <= TimeSpan.Zero) return;
        remaining = left;
        State = CountdownState.Paused;
    }

    public void Resume()
    {
        if (State != CountdownState.Paused) return;
        startedAt = clock.GetTimestamp();
        State = CountdownState.Running;
    }

    public void Reset()
    {
        State = CountdownState.Ready;
        Duration = remaining = TimeSpan.Zero;
    }

    public bool Tick()
    {
        if (State != CountdownState.Running || Remaining > TimeSpan.Zero) return false;
        remaining = TimeSpan.Zero;
        State = CountdownState.Finished;
        return true;
    }

    public static string FormatRemaining(TimeSpan remaining)
    {
        int seconds = (int)Math.Ceiling(remaining.TotalSeconds);
        int minutes = seconds / 60;
        return minutes >= 60
            ? $"{minutes / 60}:{minutes % 60:00}:{seconds % 60:00}"
            : $"{minutes:00}:{seconds % 60:00}";
    }
}
