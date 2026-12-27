using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Orbit;

sealed partial class GameConsoleWindow
{
    readonly AuraMusicBridge musicBridge;
    readonly DispatcherTimer musicTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(850) };
    readonly ConsoleSpectrum spectrum = new();
    AuraMusic? consoleTrack;
    bool queueOpen, musicReading, musicSending, openingAura, auraInstalled, playerControlsActive;
    int playerEpoch, playerActivationEpoch;
    long nextAuraProbe, nextGameMusicCommand;

    void ConfigurePlayer()
    {
        ConfigureAudio();
        SpectrumHost.Child = spectrum;
        musicTimer.Tick += (_, _) => ReadPlayer();
    }

    void UpdateConsolePlayerActivity()
    {
        bool controls = IsConsoleForeground && !compactPanel;
        bool active = !closed && (controls || gameIsland?.WantsMusic == true);
        // The island can outlive the queue when another panel covers the library.
        // Change cadence and invalidate pending edits even if the timer stays on.
        if (musicTimer.IsEnabled != active || playerControlsActive != controls)
            SetPlayerActivity(active, controls);
    }

    void PaintMusicBarVisibility()
    {
        var state = !compactPanel && (auraInstalled || consoleTrack is not null) ? Visibility.Visible : Visibility.Collapsed;
        if (MusicBar.Visibility == state) return;
        MusicBar.Visibility = state;
        FitMeterStrip();
    }

    void SetPlayerActivity(bool active, bool controls = false)
    {
        playerEpoch++;
        playerControlsActive = controls;
        if (!controls)
        {
            CancelSeek();
            FollowPlayerVolume(null);
            spectrum.SetFrame(null, Colors.Transparent);
            SpectrumHost.Visibility = Visibility.Collapsed;
        }
        if (!active) { musicTimer.Stop(); return; }
        SetMusicInterval();
        musicTimer.Start();
        ReadPlayer();
    }

    void SetMusicInterval()
    {
        var interval = TimeSpan.FromMilliseconds(!playerControlsActive ? 1200 : queueOpen && consoleTrack?.Track.Playing == true && ConsoleMotion ? 150 : 850);
        if (musicTimer.Interval != interval) musicTimer.Interval = interval;
    }

    async void ReadPlayer()
    {
        if (!musicTimer.IsEnabled || musicReading || closed) return;
        musicReading = true;
        int epoch = playerEpoch;
        bool queue = playerControlsActive && queueOpen;
        bool visual = queue && ConsoleMotion;
        bool probe = !auraInstalled && Environment.TickCount64 >= nextAuraProbe;
        bool installed = auraInstalled;
        if (probe) nextAuraProbe = Environment.TickCount64 + 15000;
        try
        {
            var sample = await Task.Run(() =>
            {
                bool available = installed || probe && AuraAppLauncher.IsInstalled();
                var media = available || musicBridge.HasLocalData ? musicBridge.Read(visual, includeQueue: queue) : null;
                return (available, media);
            });
            auraInstalled = sample.available;
            if (!closed && musicTimer.IsEnabled && epoch == playerEpoch)
            {
                if (playerControlsActive) PaintPlayer(sample.media, sample.available, queue);
                else consoleTrack = sample.media;
                gameIsland?.UpdateState(consoleCall, chatUnread, consoleTrack);
            }
        }
        finally { musicReading = false; }
        if (!closed && musicTimer.IsEnabled && (epoch != playerEpoch || queue != (playerControlsActive && queueOpen))) ReadPlayer();
    }

    void PaintPlayer(AuraMusic? media, bool canOpen, bool queueRequested)
    {
        if (media?.Session != consoleTrack?.Session || media?.TrackKey != consoleTrack?.TrackKey) CancelSeek();
        consoleTrack = media;
        FollowPlayerVolume(media?.Session);
        PaintMusicBarVisibility();
        OpenAuraButton.Visibility = canOpen ? Visibility.Visible : Visibility.Collapsed;
        if (!canOpen && media is null && queueOpen) CloseQueue(returnFocus: false);

        var track = media?.Track;
        MusicTitle.Text = track?.Title ?? "AURA";
        MusicSubtitle.Text = track is null ? "Нет активного трека" : track.Artist.Length == 0 ? "AURA" : track.Artist;
        MusicTitle.ToolTip = track?.Title;
        if (!ReferenceEquals((MusicCover.Background as ImageBrush)?.ImageSource, track?.Art))
            MusicCover.Background = track?.Art is { } cover ? new ImageBrush(cover) { Stretch = Stretch.UniformToFill } : null;
        MusicGlyph.Visibility = track?.Art is null ? Visibility.Visible : Visibility.Collapsed;
        MusicProgress.Visibility = track is { Duration: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (track is { Duration: > 0 } timeline)
        {
            MusicProgress.Maximum = timeline.Duration;
            MusicProgress.Value = timeline.CurrentPosition;
        }
        MusicPlayButton.Content = track?.Playing == true ? "\uE769" : "\uE768";
        string playback = track?.Playing == true ? "Пауза" : "Воспроизвести";
        MusicPlayButton.ToolTip = QuickWidgetsActive ? playback : playback + " · X";
        AutomationProperties.SetName(MusicPlayButton, playback);
        UpdateMusicButtons();
        if (queueOpen) PaintQueue(media, queueRequested);
        SetMusicInterval();
    }

    void UpdateMusicButtons()
    {
        MusicTrack? track = consoleTrack?.Track;
        PreviousButton.IsEnabled = track?.CanPrevious == true;
        NextButton.IsEnabled = track?.CanNext == true;
        MusicPlayButton.IsEnabled = track is not null && (track.Playing ? track.CanPause : track.CanPlay);
        LikeButton.IsEnabled = consoleTrack?.Favorite is not null;
        OpenAuraButton.IsEnabled = !openingAura;
    }

    void PaintQueue(AuraMusic? media, bool requested)
    {
        var track = media?.Track;
        ShowSeek(track);
        QueueCover.Background = MusicCover.Background;
        QueueCover.Visibility = track?.Art is null ? Visibility.Collapsed : Visibility.Visible;
        QueueTransport.Text = track?.Playing == true ? "Сейчас играет" : "На паузе";
        QueueNow.Visibility = track is null ? Visibility.Collapsed : Visibility.Visible;
        QueueTitle.Text = track?.Title ?? "";
        QueueArtist.Text = track?.Artist ?? "";
        LikeButton.Visibility = media?.Favorite is null ? Visibility.Collapsed : Visibility.Visible;
        LikeButton.Content = media?.Favorite == true ? "♥" : "♡";
        string favorite = media?.Favorite == true ? "Убрать из любимого" : "Добавить в любимое";
        LikeButton.ToolTip = favorite;
        AutomationProperties.SetName(LikeButton, favorite);
        var previous = media?.Queue?.Previous ?? Array.Empty<QueueSong>();
        var next = media?.Queue?.Next ?? Array.Empty<QueueSong>();
        EarlierLabel.Visibility = previous.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        NextLabel.Visibility = next.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        SetQueueTracks(PreviousTracks, previous);
        SetQueueTracks(NextTracks, next);
        QueueEmpty.Visibility = previous.Length == 0 && next.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        QueueEmpty.Text = track is null ? "Запусти музыку в AURA, чтобы отобразить очередь." :
            !requested && track.CanNext ? "Читаем очередь…" : "В очереди пока нет других треков.";
        var frame = ConsoleMotion ? media?.Visual : null;
        SpectrumHost.Visibility = frame is null ? Visibility.Collapsed : Visibility.Visible;
        spectrum.SetFrame(frame?.Bands, (TryFindResource("ConsoleAccent") as SolidColorBrush)?.Color ?? Colors.White);

        static void SetQueueTracks(ItemsControl list, QueueSong[] songs)
        {
            if (list.ItemsSource is not QueueSong[] shown || !shown.SequenceEqual(songs)) list.ItemsSource = songs;
        }
    }

    void ShowQueue(object sender, RoutedEventArgs e) => ToggleQueue();

    void ToggleQueue()
    {
        if (meterEditorOpen || appearanceOpen || runEditorOpen) return;
        if (queueOpen) { CloseQueue(); return; }
        LeaveQuickFor(QuickDestination.Queue);
        CloseChatPanel(returnFocus: false);
        queueOpen = true;
        LibraryCard.Visibility = Visibility.Collapsed;
        QueueCard.Visibility = Visibility.Visible;
        QueueButton.Content = "Библиотека";
        FitLayout();
        PaintQueue(consoleTrack, requested: false);
        CloseQueueButton.Focus();
        SetMusicInterval();
        ReadPlayer();
    }

    void HideQueue(object sender, RoutedEventArgs e) => CloseQueue();

    void CloseQueue(bool returnFocus = true)
    {
        if (!queueOpen) return;
        queueOpen = false;
        CancelDrag(AuraSeek);
        if (pendingSeek is not null) CommitSeek();
        QueueCard.Visibility = Visibility.Collapsed;
        LibraryCard.Visibility = Visibility.Visible;
        QueueButton.Content = "Очередь";
        FitLayout();
        spectrum.SetFrame(null, Colors.Transparent);
        SetMusicInterval();
        if (!ReturnToQuick(QuickDestination.Queue, returnFocus) && returnFocus) QueueButton.Focus();
    }

    void BackOrExit()
    {
        if (QuickBackAction()) return;
        if (PhoneOpen) { ClosePhone(); return; }
        if (runEditorOpen) { CloseRunEditor(); return; }
        if (EndControllerColorEdit()) return;
        if (appearanceOpen) { CloseAppearance(commit: false); return; }
        if (BackFromMeterEditor()) return;
        if (chatPanelOpen) { BackFromConversation(); return; }
        if (queueOpen) CloseQueue();
        else Close();
    }

    bool HandlePlayerController(int pressed, AuraMusic? observed)
    {
        if (!MusicBar.IsVisible) return false;
        if ((pressed & 0x8000) != 0) ToggleQueue();
        // X and the shoulder buttons have other meanings in chat. Check them only in the player.
        else if ((pressed & 0x4300) != 0 && !ReferenceEquals(observed, consoleTrack) &&
            ControllerTarget.Player(null, observed) != ControllerTarget.Player(null, consoleTrack)) return true;
        else if ((pressed & 0x4000) != 0 && MusicPlayButton.IsEnabled) ToggleCurrentTrack();
        else if ((pressed & 0x0100) != 0 && PreviousButton.IsEnabled) SendPlayerCommand(MusicCommand.Previous);
        else if ((pressed & 0x0200) != 0 && NextButton.IsEnabled) SendPlayerCommand(MusicCommand.Next);
        else return false;
        return true;
    }

    void PreviousTrack(object sender, RoutedEventArgs e) => SendPlayerCommand(MusicCommand.Previous);
    void NextTrack(object sender, RoutedEventArgs e) => SendPlayerCommand(MusicCommand.Next);
    void ToggleMusic(object sender, RoutedEventArgs e) => ToggleCurrentTrack();
    void ToggleCurrentTrack() => SendPlayerCommand(consoleTrack?.Track.Playing == true ? MusicCommand.Pause : MusicCommand.Play);
    void ToggleFavorite(object sender, RoutedEventArgs e) => SendPlayerCommand(MusicCommand.Favorite);

    async void SendPlayerCommand(MusicCommand command, double position = 0)
    {
        if (closed || !musicTimer.IsEnabled || musicSending ||
            consoleTrack is not { } current || Environment.TickCount64 < nextGameMusicCommand) return;
        musicSending = true;
        nextGameMusicCommand = Environment.TickCount64 + 230;
        UpdateMusicButtons();
        try
        {
            bool accepted = await Task.Run(() => musicBridge.Send(current.Session, command, position, current.TrackKey,
                command == MusicCommand.Favorite && current.Favorite is bool liked ? !liked : null));
            if (!closed && !accepted) StatusLine.Text = CommandFailedMessage;
            else if (!closed && StatusLine.Text == CommandFailedMessage) StatusLine.Text = "";
        }
        finally
        {
            musicSending = false;
            if (!closed)
            {
                UpdateMusicButtons();
                ReadPlayer();
            }
        }
    }

    async void OpenAura(object sender, RoutedEventArgs e) => await OpenPlayerWindow();

    async Task OpenPlayerWindow()
    {
        if (closed || openingAura || !auraInstalled || OpenPlayer is not { } open) return;
        openingAura = true;
        UpdateMusicButtons();
        MinimizeConsole();
        var dispatcher = Dispatcher;
        int epoch = playerActivationEpoch;
        bool Current() => !Volatile.Read(ref closed) && !dispatcher.HasShutdownStarted &&
            !Volatile.Read(ref consoleActive) && epoch == Volatile.Read(ref playerActivationEpoch);
        try
        {
            var result = await open(Current);
            if (Current() && result?.Error("AURA") is { } error) ShowFailure(error);
        }
        finally
        {
            openingAura = false;
            if (!closed) UpdateMusicButtons();
        }
    }
}

sealed class ConsoleSpectrum : FrameworkElement
{
    double[]? frame;
    Color tint;
    SolidColorBrush? columns;

    internal void SetFrame(double[]? next, Color color)
    {
        if (tint == color && (ReferenceEquals(frame, next) || frame is not null && next is not null && frame.SequenceEqual(next))) return;
        frame = next;
        if (tint != color || columns is null)
        {
            tint = color;
            columns = new SolidColorBrush(Color.FromArgb(190, color.R, color.G, color.B));
            columns.Freeze();
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        if (frame is not { Length: 36 } bands || columns is null || ActualWidth <= 24 || ActualHeight <= 14) return;
        const int count = 18;
        double step = (ActualWidth - 20) / count;
        double baseline = ActualHeight - 8;
        for (int i = 0; i < count; i++)
        {
            double level = Math.Max(bands[i * 2], bands[i * 2 + 1]);
            double height = 2 + (double.IsFinite(level) ? Math.Clamp(level, 0, 1) : 0) * (baseline - 5);
            drawing.DrawRoundedRectangle(columns, null, new Rect(10 + i * step + step * .19, baseline - height,
                step * .62, height), 2, 2);
        }
    }
}
