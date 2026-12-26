using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    readonly IAppAudioSession auraAudio;
    readonly DispatcherTimer mixerDelay = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(85) };
    readonly DispatcherTimer seekDelay = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(180) };
    string? mixerOwner;
    AppAudioLevel? mixerLevel;
    bool mixerBusy, settingVolume, settingSeek;
    int mixerGeneration;
    int? desiredVolume;
    bool? desiredMute;
    long nextMixerRead, holdSeekUntil;
    (string Session, string Track, double Seconds)? pendingSeek;
    const string SessionChangedMessage = "Аудиосеанс AURA изменился. Повтори действие.";
    const string CommandFailedMessage = "Не удалось передать команду в AURA.";

    void ConfigureAudio()
    {
        mixerDelay.Tick += (_, _) => { mixerDelay.Stop(); ProcessMixer(); };
        seekDelay.Tick += (_, _) => CommitSeek();
        MusicContents.SizeChanged += (_, _) => FitPlayerControls();
        PlayerActions.SizeChanged += (_, _) => FitPlayerControls();
        FitPlayerControls();
    }

    void FitPlayerControls()
    {
        double width = MusicContents.ActualWidth;
        bool compact = width > 0 && width < 670;
        bool wrap = width > 0 && width < PlayerActions.ActualWidth + 295;
        DockPanel.SetDock(AuraMixer, wrap ? Dock.Bottom : Dock.Right);
        AuraMixer.HorizontalAlignment = wrap ? HorizontalAlignment.Center : HorizontalAlignment.Right;
        AuraMixer.Margin = wrap ? new Thickness(0, 4, 0, 0) : new Thickness(0, 0, compact ? 7 : 15, 0);
        AuraVolume.Width = width < 830 ? 85 : 118;
        AuraPercent.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    void FollowPlayerVolume(string? session)
    {
        if (mixerOwner != session)
        {
            Interlocked.Increment(ref mixerGeneration);
            CancelDrag(AuraVolume);
            mixerDelay.Stop();
            mixerOwner = session;
            mixerLevel = null;
            desiredVolume = null;
            desiredMute = null;
            nextMixerRead = 0;
            PaintMixer();
        }
        if (session is not null && !mixerBusy && !mixerDelay.IsEnabled && !AuraVolume.IsMouseCaptureWithin &&
            Environment.TickCount64 >= nextMixerRead) ProcessMixer();
    }

    async void ProcessMixer()
    {
        if (mixerBusy || mixerOwner is null || !musicTimer.IsEnabled || closed) return;
        var target = mixerLevel;
        var percent = desiredVolume;
        var mute = desiredMute;
        bool write = target is not null && (percent.HasValue || mute.HasValue);
        desiredVolume = null;
        desiredMute = null;
        int generation = mixerGeneration;
        mixerBusy = true;
        AppAudioLevel? result;
        try
        {
            result = await Task.Run(() =>
            {
                if (Volatile.Read(ref mixerGeneration) != generation) return null;
                return write ? auraAudio.Change(target!.Key, percent, mute) : auraAudio.Read();
            });
        }
        finally { mixerBusy = false; }
        if (closed || generation != mixerGeneration || !musicTimer.IsEnabled) return;
        nextMixerRead = Environment.TickCount64 + (result is null ? 3400 : 2100);
        if (result is null || target is not null && target.Key != result.Key)
        {
            // Never replay a drag or mute instruction against a replacement process or audio endpoint.
            CancelDrag(AuraVolume);
            desiredVolume = null;
            desiredMute = null;
            mixerDelay.Stop();
            if (write)
            {
                nextMixerRead = 0;
                StatusLine.Text = SessionChangedMessage;
            }
        }
        else if (StatusLine.Text == SessionChangedMessage) StatusLine.Text = "";
        mixerLevel = result is null ? null : result with
        {
            Percent = desiredVolume ?? result.Percent,
            Muted = desiredMute ?? result.Muted
        };
        PaintMixer();
        if (!mixerDelay.IsEnabled && (desiredVolume.HasValue || desiredMute.HasValue)) ProcessMixer();
    }

    void PaintMixer()
    {
        AuraMixer.Visibility = mixerLevel is null ? Visibility.Collapsed : Visibility.Visible;
        AuraMixerHint.Visibility = mixerOwner is not null && mixerLevel is null ? Visibility.Visible : Visibility.Collapsed;
        if (mixerLevel is not { } level) return;
        settingVolume = true;
        try { AuraVolume.Value = level.Percent; }
        finally { settingVolume = false; }
        AuraPercent.Text = level.Percent + "%";
        AuraVolume.Opacity = level.Muted ? .55 : 1;
        AuraMute.Content = level.Muted || level.Percent == 0 ? "\uE74F" :
            level.Percent < 35 ? "\uE993" : level.Percent < 70 ? "\uE994" : "\uE995";
        string title = level.Muted ? "Включить звук AURA" : "Отключить звук AURA";
        AuraMute.ToolTip = title;
        AutomationProperties.SetName(AuraMute, title);
    }

    void ToggleAuraMute(object sender, RoutedEventArgs e)
    {
        if (mixerLevel is not { } level || !musicTimer.IsEnabled) return;
        desiredMute = !level.Muted;
        mixerLevel = level with { Muted = !level.Muted };
        PaintMixer();
        mixerDelay.Stop();
        ProcessMixer();
    }

    void VolumeWheel(object sender, MouseWheelEventArgs e)
    {
        if (mixerLevel is null || e.Delta == 0) return;
        e.Handled = true;
        AuraVolume.Value = Math.Clamp(AuraVolume.Value + Math.Sign(e.Delta) * 2, 0, 100);
    }

    void ChangeAuraVolume(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (settingVolume || mixerLevel is not { } level || !musicTimer.IsEnabled) return;
        int value = (int)Math.Round(e.NewValue);
        if (value == level.Percent) return;
        desiredVolume = value;
        mixerLevel = level with { Percent = value };
        PaintMixer();
        // While dragging, write only the most recent level per interval.
        if (!mixerDelay.IsEnabled) mixerDelay.Start();
    }

    static void CancelDrag(Slider control)
    {
        // The Thumb holds capture. Releasing it prevents movement from seeking the next track.
        if (control.IsMouseCaptureWithin && Mouse.Captured is UIElement thumb) thumb.ReleaseMouseCapture();
    }

    void CancelSeek()
    {
        CancelDrag(AuraSeek);
        seekDelay.Stop();
        pendingSeek = null;
        holdSeekUntil = 0;
    }

    void ShowSeek(MusicTrack? track)
    {
        bool supported = track is { CanSeek: true, Duration: > 0 };
        SeekPanel.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        if (!supported || track is null) { CancelSeek(); return; }
        if (pendingSeek is not null || AuraSeek.IsMouseCaptureWithin || Environment.TickCount64 < holdSeekUntil) return;
        settingSeek = true;
        try
        {
            AuraSeek.Maximum = track.Duration;
            AuraSeek.Value = track.CurrentPosition;
            SeekElapsed.Text = ClockPosition(AuraSeek.Value);
            SeekDuration.Text = ClockPosition(track.Duration);
        }
        finally { settingSeek = false; }
    }

    static string ClockPosition(double seconds)
    {
        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" :
            $"{time.Minutes}:{time.Seconds:00}";
    }

    void ChangeSeek(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (settingSeek || !queueOpen || !musicTimer.IsEnabled || consoleTrack is not { Track.CanSeek: true } current) return;
        double value = Math.Clamp(e.NewValue, 0, current.Track.Duration);
        SeekElapsed.Text = ClockPosition(value);
        pendingSeek = (current.Session, current.TrackKey, value);
        seekDelay.Stop();
        seekDelay.Start();
    }

    void CommitSeek()
    {
        // Closing the queue ends editing. The last committed position may
        // still be waiting for the previous command to leave the bridge.
        if (pendingSeek is not { } request || closed || !musicTimer.IsEnabled ||
            consoleTrack is not { Track.CanSeek: true } player || player.Session != request.Session || player.TrackKey != request.Track)
        {
            CancelSeek();
            return;
        }
        if (AuraSeek.IsMouseCaptureWithin || musicSending || Environment.TickCount64 < nextGameMusicCommand) return;
        CancelSeek();
        holdSeekUntil = Environment.TickCount64 + 750;
        SendPlayerCommand(MusicCommand.Seek, request.Seconds);
    }

    bool AdjustMusicOnController(UIElement focused, int direction)
    {
        if (direction is not (4 or 8) || focused is not Slider slider ||
            slider != AuraVolume && slider != AuraSeek || !slider.IsVisible || !slider.IsEnabled) return false;
        slider.Value = Math.Clamp(slider.Value + (direction == 4 ? -1 : 1) * slider.SmallChange,
            slider.Minimum, slider.Maximum);
        return true;
    }
}
