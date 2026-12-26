using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    readonly SystemMusic systemMusic = new();
    readonly AuraMusicBridge auraMusic = new();
    readonly DispatcherTimer musicTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
    readonly Dictionary<FrameworkElement, (Action Update, bool Visuals, bool Queue, bool Details, Func<bool>? WantsAura)> musicViews = new();
    MusicTrack[] systemTracks = Array.Empty<MusicTrack>();
    AuraMusic? auraTrack;
    string? systemCurrent;
    long nextSystemMusic, lastAuraSeen;
    bool samplingMusic, sendingMusic, readingYandex;
    long nextYandexRead;
    YandexMusicDetails? yandexDetails;
    bool auraAutoAttempted, auraStarting, openingYandex;
    MusicLaunchResult? auraLaunchResult;
    long auraStartedAt;

    static bool WantsAura(MenuWidget widget) =>
        widget.Kind == MenuWidgetKind.AuraMusic ||
        string.Equals(widget.Source, AuraMusicBridge.SourceId, StringComparison.OrdinalIgnoreCase) ||
        widget.Source?.Contains("app.aura.music", StringComparison.OrdinalIgnoreCase) == true;

    async void OpenAura(bool explicitRequest)
    {
        if (preview || exiting || auraStarting || !explicitRequest && (DesktopWorkPaused || auraAutoAttempted)) return;
        auraAutoAttempted = true;
        auraStarting = true;
        var groups = runningApps;
        int request = explicitRequest ? Interlocked.Increment(ref appActivation) : 0;
        bool Current() => !Volatile.Read(ref exiting) && (!explicitRequest || request == Volatile.Read(ref appActivation));
        UpdateMusicViews();
        try
        {
            var result = explicitRequest
                ? await Task.Run(() => AuraAppLauncher.Open(Current, groups, () => PrepareNotificationArea(Current)))
                : new MusicOpenResult(await Task.Run(AuraAppLauncher.StartBackground));
            if (!Current()) return;
            auraLaunchResult = result.Result;
            if (auraLaunchResult == MusicLaunchResult.Started) auraStartedAt = Environment.TickCount64;
            if (explicitRequest && result.Error("AURA") is { } error) Report(error);
        }
        finally
        {
            auraStarting = false;
            UpdateMusicViews();
            SampleMusic();
        }
    }

    static bool IsMusicWidget(MenuWidgetKind kind) =>
        kind is MenuWidgetKind.Music or MenuWidgetKind.YandexMusic or MenuWidgetKind.AuraMusic;

    void WatchMusic(FrameworkElement element, Action update, bool visuals = false, bool queue = false, bool details = false,
        Func<bool>? wantsAura = null)
    {
        void VisibilityChanged()
        {
            if (element.IsLoaded && element.IsVisible) musicViews[element] = (update, visuals, queue, details, wantsAura);
            else
            {
                musicViews.Remove(element);
                if (wantsAura?.Invoke() == true && !musicViews.Values.Any(view => view.WantsAura?.Invoke() == true))
                    auraAutoAttempted = false;
            }
            RefreshMusicSampling();
        }
        element.Loaded += (_, _) => VisibilityChanged();
        element.Unloaded += (_, _) => VisibilityChanged();
        element.IsVisibleChanged += (_, _) => VisibilityChanged();
    }

    void RefreshMusicSampling()
    {
        if (exiting || preview || DesktopWorkPaused || musicViews.Count == 0) { musicTimer.Stop(); return; }
        UpdateMusicInterval();
        if (musicTimer.IsEnabled) return;
        musicTimer.Start();
        SampleMusic();
    }

    void UpdateMusicInterval()
    {
        bool animateAura = auraTrack is { Track.Playing: true } && musicViews.Values.Any(view => view.Visuals);
        var interval = TimeSpan.FromMilliseconds(animateAura ? 125 : 450);
        if (musicTimer.Interval != interval) musicTimer.Interval = interval;
    }

    async void SampleMusic()
    {
        if (exiting || DesktopWorkPaused || samplingMusic || musicViews.Count == 0) return;
        samplingMusic = true;
        try
        {
            bool visuals = musicViews.Values.Any(view => view.Visuals);
            long now = Environment.TickCount64;
            bool queue = musicViews.Values.Any(view => view.Queue);
            var aura = await Task.Run(() => auraMusic.Read(visuals, queue));
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (exiting || DesktopWorkPaused || musicViews.Count == 0) return;
            if (!auraAutoAttempted && musicViews.Values.Any(view => view.WantsAura?.Invoke() == true))
            {
                if (aura is null) OpenAura(explicitRequest: false);
                else auraAutoAttempted = true;
            }
            if (aura is not null)
            {
                auraTrack = aura;
                lastAuraSeen = now;
            }
            else if (now - lastAuraSeen > 5000) auraTrack = null;
            else if (auraTrack is { Track.Playing: true } previous)
                auraTrack = previous with { Track = previous.Track with { Playing = false, Position = previous.Track.CurrentPosition }, Visual = null };
            UpdateMusicInterval();
            UpdateMusicViews();
            if (now >= nextSystemMusic && !samplingSystemMusic)
                PollSystemMusic(now);
        }
        finally { samplingMusic = false; }
    }

    bool samplingSystemMusic;

    async void PollSystemMusic(long now)
    {
        samplingSystemMusic = true;
        nextSystemMusic = now + 1400;
        try
        {
            var tracks = await Task.Run(systemMusic.Read);
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (exiting || DesktopWorkPaused) return;
            systemTracks = tracks;
            systemCurrent = systemMusic.CurrentId;
            RememberMusic(systemTracks);
            if (!exiting && !DesktopWorkPaused && !readingYandex && now >= nextYandexRead &&
                musicViews.Values.Any(view => view.Details))
            {
                var yandex = systemTracks.FirstOrDefault(track => YandexMusicControls.IsSource(track.Id) && track.Playing)
                    ?? systemTracks.FirstOrDefault(track => YandexMusicControls.IsSource(track.Id));
                if (yandex is not null) PollYandex(yandex);
                else yandexDetails = null;
            }
            UpdateMusicViews();
        }
        finally { samplingSystemMusic = false; }
    }

    async void PollYandex(MusicTrack track)
    {
        readingYandex = true;
        nextYandexRead = Environment.TickCount64 + 3200;
        bool includeQueue = musicViews.Values.Any(view => view.Queue);
        try
        {
            yandexDetails = await Task.Run(() => YandexMusicControls.Read(track, includeQueue));
            if (yandexDetails is null) nextYandexRead = Environment.TickCount64 + 7500;
            UpdateMusicViews();
        }
        finally { readingYandex = false; }
    }

    void UpdateMusicViews()
    {
        if (exiting || DesktopWorkPaused) return;
        foreach (var view in musicViews.Values.ToArray()) view.Update();
    }

    IEnumerable<MusicTrack> MusicSources()
    {
        if (auraTrack is { } aura) yield return aura.Track;
        foreach (var track in systemTracks)
            if (auraTrack is null || track.Source != "Aura") yield return track;
    }

    MusicTrack? SelectedMusic(MenuWidget widget, MusicTrack? previous = null)
    {
        var tracks = MusicSources().ToArray();
        if (widget.Kind == MenuWidgetKind.YandexMusic || widget.Source == YandexMusicControls.SourceId)
        {
            var yandex = tracks.Where(track => YandexMusicControls.IsSource(track.Id)).ToArray();
            return yandex.FirstOrDefault(track => track.Playing) ?? yandex.FirstOrDefault();
        }
        if (WantsAura(widget))
            return auraTrack?.Track ?? tracks.FirstOrDefault(track => track.Source == "Aura");
        if (!string.IsNullOrEmpty(widget.Source))
            return tracks.FirstOrDefault(track => string.Equals(track.Id, widget.Source, StringComparison.OrdinalIgnoreCase));
        var current = tracks.FirstOrDefault(track => track.Id == systemCurrent);
        return (current is { Playing: true } ? current : null)
            ?? tracks.FirstOrDefault(track => track.Playing)
            ?? tracks.FirstOrDefault(track => track.Id == previous?.Id) ?? current ?? tracks.FirstOrDefault();
    }

    FrameworkElement MusicBody(MenuWidget widget)
    {
        var root = new Grid { ClipToBounds = true };
        var player = new Grid();
        var effects = new MusicSpectrum { IsHitTestVisible = false };
        player.Children.Add(effects);
        var body = new DockPanel { LastChildFill = false };
        player.Children.Add(body);

        bool queueLayout = widget.MusicLayout == MusicLayout.Queue;
        var past = new StackPanel();
        var future = new StackPanel();
        var futurePanel = new StackPanel();
        futurePanel.Children.Add(future);
        var openQueue = Button(Label("Открыть в Яндекс Музыке ↗", 11, Accent), null,
            padding: new Thickness(5, 3, 5, 3));
        openQueue.HorizontalAlignment = HorizontalAlignment.Left;
        openQueue.Visibility = Visibility.Collapsed;
        futurePanel.Children.Add(openQueue);

        if (queueLayout)
        {
            var list = new StackPanel();
            list.Children.Add(past);
            var current = Panel(Chrome(ThemeTone.Selected, "#563F5975"), 11,
                new Thickness(8, 6, 8, 4), Chrome(ThemeTone.Edge, "#494D779D"));
            current.Child = player;
            current.Margin = new Thickness(0, 3, 0, 3);
            list.Children.Add(current);
            list.Children.Add(futurePanel);
            var viewport = new ScrollViewer
            {
                Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            viewport.Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = ScrollbarStyle;
            root.Children.Add(viewport);
        }
        else root.Children.Add(player);

        bool artworkLayout = widget.MusicLayout == MusicLayout.Artwork;
        var cover = new Border
        {
            Width = artworkLayout ? 65 : 43, Height = artworkLayout ? 65 : 43,
            CornerRadius = new CornerRadius(artworkLayout ? 12 : 8), Background = Chrome(ThemeTone.Inset, "#466784AC"),
            Margin = new Thickness(0, 0, 9, 0)
        };
        cover.Child = Glyph("\uE8D6", 20, Accent);
        var trackRow = new DockPanel();
        DockPanel.SetDock(trackRow, Dock.Top);
        body.Children.Add(trackRow);
        trackRow.Children.Add(cover);
        cover.Visibility = widget.MusicArtwork ? Visibility.Visible : Visibility.Collapsed;

        var openAura = Button(Label("Открыть AURA ↗", 11, Accent), () => OpenAura(explicitRequest: true),
            padding: new Thickness(5, 3, 5, 3));
        openAura.HorizontalAlignment = HorizontalAlignment.Left;
        openAura.Visibility = Visibility.Collapsed;
        var revealAura = Button(Glyph("\uE8A7", 12, Accent), () => OpenAura(explicitRequest: true),
            Chrome(ThemeTone.Control, "#50476285"), new Thickness(6, 4, 6, 4));
        Describe(revealAura, "Открыть окно AURA");
        revealAura.VerticalAlignment = VerticalAlignment.Center;
        revealAura.Margin = new Thickness(6, 0, 0, 0);
        revealAura.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(revealAura, Dock.Right);
        trackRow.Children.Add(revealAura);
        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        trackRow.Children.Add(lines);
        var title = Label("", artworkLayout ? 16 : 14, Text, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        lines.Children.Add(title);
        var artist = Label("", 11, Muted);
        artist.TextTrimming = TextTrimming.CharacterEllipsis;
        artist.Margin = new Thickness(0, 3, 0, 0);
        lines.Children.Add(artist);
        lines.Children.Add(openAura);

        var controls = new DockPanel { Margin = new Thickness(0, 5, 0, 0), LastChildFill = false };
        DockPanel.SetDock(controls, Dock.Bottom);
        body.Children.Add(controls);
        var transport = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        DockPanel.SetDock(transport, Dock.Top);
        controls.Children.Add(transport);
        MusicTrack? selected = null;
        bool seeking = false;
        openQueue.Click += async (_, _) =>
        {
            if (preview || exiting || openingYandex) return;
            var target = selected;
            var groups = runningApps;
            string source = widget.Source ?? YandexMusicControls.SourceId;
            int request = Interlocked.Increment(ref appActivation);
            bool Current() => !Volatile.Read(ref exiting) && request == Volatile.Read(ref appActivation);
            openingYandex = true;
            UpdateMusicViews();
            try
            {
                var result = await Task.Run(() => YandexMusicControls.Open(target, source, Current, groups,
                    () => PrepareNotificationArea(Current)));
                if (!Current()) return;
                if (result.Error("Яндекс Музыка") is { } error) { Report(error); return; }
                nextYandexRead = 0;
                nextSystemMusic = 0;
                SampleMusic();
            }
            finally
            {
                openingYandex = false;
                UpdateMusicViews();
            }
        };

        async Task Invoke(MusicCommand command, double position = 0)
        {
            if (preview || sendingMusic || selected is not { } target) return;
            sendingMusic = true;
            try
            {
                bool accepted;
                if (target.Id == AuraMusicBridge.SourceId && auraTrack is { } aura)
                    accepted = await Task.Run(() => auraMusic.Send(aura.Session, command, position, aura.TrackKey,
                        command == MusicCommand.Favorite && aura.Favorite is bool liked ? !liked : null));
                else if (command == MusicCommand.Favorite && YandexMusicControls.IsSource(target.Id))
                {
                    accepted = await Task.Run(() => YandexMusicControls.ToggleFavorite(target));
                    nextYandexRead = 0;
                }
                else accepted = await Task.Run(() => systemMusic.Send(target.Id, command, position));
                if (!accepted && !exiting) Report("Плеер не принял команду.");
                nextSystemMusic = 0;
            }
            finally
            {
                sendingMusic = false;
                SampleMusic();
            }
        }

        Button Control(string icon, string label, Action click, bool main = false)
        {
            var button = Button(Glyph(icon, 14, main ? Dark : Text), click, main ? Accent : Chrome(ThemeTone.Control, "#453D5370"),
                new Thickness(7, 3, 7, 3));
            button.Width = 32;
            button.Height = 25;
            button.Margin = new Thickness(2, 0, 2, 0);
            button.ToolTip = label;
            System.Windows.Automation.AutomationProperties.SetName(button, label);
            transport.Children.Add(button);
            return button;
        }

        var previous = Control("\uE892", "Предыдущий трек", async () => await Invoke(MusicCommand.Previous));
        var play = Control("\uE768", "Воспроизвести", async () =>
            await Invoke(selected is { Playing: true } ? MusicCommand.Pause : MusicCommand.Play), main: true);
        var next = Control("\uE893", "Следующий трек", async () => await Invoke(MusicCommand.Next));
        var heart = Control("\uEB51", "Нравится", async () => await Invoke(MusicCommand.Favorite));
        heart.Visibility = Visibility.Collapsed;
        var timeline = new Slider { Minimum = 0, Maximum = 1, LargeChange = .05, SmallChange = .01,
            IsMoveToPointEnabled = true, Margin = new Thickness(0, 4, 0, 0), Height = 15, Style = MenuTheme.PlaybackSlider };
        System.Windows.Automation.AutomationProperties.SetName(timeline, "Позиция воспроизведения");
        DockPanel.SetDock(timeline, Dock.Top);
        controls.Children.Add(timeline);
        var times = Label("", 10, Muted);
        times.HorizontalAlignment = HorizontalAlignment.Right;
        DockPanel.SetDock(times, Dock.Top);
        if (artworkLayout) controls.Children.Add(times);
        timeline.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) => seeking = true), true);
        timeline.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(async (_, _) =>
        {
            seeking = false;
            if (selected is { CanSeek: true } track) await Invoke(MusicCommand.Seek, timeline.Value * track.Duration);
        }), true);
        timeline.PreviewKeyUp += async (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right or Key.Home or Key.End && selected is { CanSeek: true } track)
                await Invoke(MusicCommand.Seek, timeline.Value * track.Duration);
        };
        timeline.LostMouseCapture += (_, _) => seeking = false;

        (string Id, string Title, string Artist)? shownTrack = null;
        bool? lastPlaying = null;
        ImageSource? currentArt = null;
        bool? shownFavorite = null;
        QueueSong[] shownPast = Array.Empty<QueueSong>(), shownNext = Array.Empty<QueueSong>();
        string? shownQueueMessage = null;
        var sourceMenu = new ContextMenu { PlacementTarget = title, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        if (widget.Kind == MenuWidgetKind.Music)
        {
            title.ToolTip = "Нажмите, чтобы выбрать источник музыки";
            title.Cursor = Cursors.Hand;
        }
        title.MouseLeftButtonUp += (_, e) =>
        {
            if (widget.Kind != MenuWidgetKind.Music) return;
            e.Handled = true;
            sourceMenu.Items.Clear();
            void Source(string id, string name)
            {
                var item = new MenuItem { Header = name, IsCheckable = true, IsChecked = widget.Source == id };
                item.Click += (_, _) => { widget.Source = id; Save(); Refresh(); };
                sourceMenu.Items.Add(item);
            }
            Source("", "Автоматически");
            Source(YandexMusicControls.SourceId, "Яндекс Музыка");
            Source(AuraMusicBridge.SourceId, "Aura");
            foreach (var track in MusicSources())
                if (track.Source != "Aura" && !YandexMusicControls.IsSource(track.Id)) Source(track.Id, track.Source);
            sourceMenu.IsOpen = true;
        };

        void Refresh()
        {
            selected = ReferenceEquals(widget, settings.IslandPlayer) ? IslandTrack() : SelectedMusic(widget, selected);
            var identity = selected is { } current ? (current.Id, current.Title, current.Artist) : ("", "", widget.Source);
            bool wantsAura = WantsAura(widget);
            openAura.Visibility = wantsAura && selected is null ? Visibility.Visible : Visibility.Collapsed;
            openAura.IsEnabled = revealAura.IsEnabled = !auraStarting;
            bool auraSelected = selected is not null && (wantsAura || selected.Id == AuraMusicBridge.SourceId ||
                selected.Id.Contains("app.aura.music", StringComparison.OrdinalIgnoreCase));
            revealAura.Visibility = auraSelected ? Visibility.Visible : Visibility.Collapsed;
            if (identity != shownTrack)
            {
                shownTrack = identity;
                title.Text = selected?.Title ?? "Музыка не играет";
                title.ToolTip = widget.Kind == MenuWidgetKind.Music
                    ? selected is null ? "Выбрать источник музыки" : selected.Title + " · выбрать источник"
                    : selected?.Title;
                artist.Text = selected is { } item
                    ? (string.IsNullOrWhiteSpace(item.Artist) ? item.Source : item.Artist + " · " + item.Source)
                    : widget.Kind == MenuWidgetKind.YandexMusic ? "Включите трек в Яндекс Музыке"
                    : wantsAura ? "Откройте трек в AURA"
                    : string.IsNullOrEmpty(widget.Source) ? "Откройте плеер" : "Источник недоступен";
            }
            if (wantsAura && selected is null)
            {
                string message = auraStarting || (auraStartedAt != 0 && Environment.TickCount64 - auraStartedAt < 6500)
                    ? "Запускаем AURA…"
                    : auraLaunchResult == MusicLaunchResult.Missing ? "Установите AURA"
                    : "Выберите трек в AURA";
                if (artist.Text != message) artist.Text = message;
            }
            if (selected?.Art != currentArt)
            {
                currentArt = selected?.Art;
                cover.Background = currentArt is not null ? new ImageBrush(currentArt) { Stretch = Stretch.UniformToFill }
                    : Chrome(ThemeTone.Inset, "#466784AC");
            }
            cover.Child!.Visibility = selected?.Art is null ? Visibility.Visible : Visibility.Hidden;
            bool playing = selected?.Playing == true;
            if (lastPlaying != playing)
            {
                lastPlaying = playing;
                play.Content = Glyph(playing ? "\uE769" : "\uE768", 14, Dark);
                play.ToolTip = playing ? "Приостановить" : "Воспроизвести";
                System.Windows.Automation.AutomationProperties.SetName(play, (string)play.ToolTip);
            }
            bool yandex = selected is { } target && YandexMusicControls.IsSource(target.Id);
            var yandexState = yandex && yandexDetails?.Matches(selected!) == true ? yandexDetails : null;
            bool aura = selected?.Id == AuraMusicBridge.SourceId;
            bool? favorite = aura ? auraTrack?.Favorite : yandexState?.Favorite;
            heart.Visibility = (aura && favorite.HasValue) || yandexState?.CanFavorite == true
                ? Visibility.Visible : Visibility.Collapsed;
            if (favorite != shownFavorite)
            {
                shownFavorite = favorite;
                heart.Content = Glyph(favorite == true ? "\uEB52" : "\uEB51", 14, favorite == true ? Accent : Text);
                heart.ToolTip = favorite == true ? "Убрать лайк" : "Нравится";
                System.Windows.Automation.AutomationProperties.SetName(heart, (string)heart.ToolTip);
            }
            if (queueLayout)
            {
                var known = KnownQueue(selected);
                var older = known?.Previous ?? PreviousSongs(selected);
                var upcoming = known?.Next ?? Array.Empty<QueueSong>();
                string message = known is not null ? "В очереди пока нет следующих треков"
                    : selected is null ? ""
                    : yandex ? "Откройте очередь в Яндекс Музыке"
                    : aura ? "Очередь доступна в Aura 0.3.8 и новее"
                    : "Плеер не передаёт очередь";
                if (!shownPast.SequenceEqual(older))
                {
                    shownPast = older;
                    RenderQueueRows(past, "Предыдущие", older);
                }
                if (!shownNext.SequenceEqual(upcoming) || shownQueueMessage != message)
                {
                    shownNext = upcoming;
                    shownQueueMessage = message;
                    RenderQueueRows(future, "Следующие", upcoming, message.Length == 0 ? null : message);
                }
                openQueue.Visibility = (yandex || widget.Kind == MenuWidgetKind.YandexMusic) && known is null
                    ? Visibility.Visible : Visibility.Collapsed;
                openQueue.IsEnabled = !openingYandex;
            }
            previous.IsEnabled = selected?.CanPrevious == true;
            play.IsEnabled = playing ? selected?.CanPause == true : selected?.CanPlay == true;
            next.IsEnabled = selected?.CanNext == true;
            timeline.IsEnabled = selected?.CanSeek == true;
            timeline.Visibility = widget.MusicSeek && selected is { Duration: > 0 } ? Visibility.Visible : Visibility.Collapsed;
            if (widget.MusicSeek && !seeking) timeline.Value = selected is { Duration: > 0 } live ? live.CurrentPosition / live.Duration : 0;
            if (artworkLayout)
            {
                static string FormatTime(double seconds) => TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
                times.Text = widget.MusicSeek && selected is { Duration: > 0 } timed
                    ? FormatTime(timed.CurrentPosition) + " / " + FormatTime(timed.Duration) : "";
            }
            effects.Update(widget.MusicSpectrum && selected?.Id == AuraMusicBridge.SourceId ? auraTrack?.Visual : null);
        }

        Refresh();
        WatchMusic(root, Refresh, widget.MusicSpectrum && widget.Kind != MenuWidgetKind.YandexMusic, queueLayout,
            details: true, wantsAura: () => WantsAura(widget));
        return root;
    }
}

sealed class MusicSpectrum : FrameworkElement
{
    static readonly string[] Prism = { "#75EDFF", "#A995FF", "#FF8BD6", "#FFC29C" };
    static readonly Dictionary<string, Brush[]> Palettes = new()
    {
        ["prism"] = ColorsFor(Prism),
        ["sunset"] = ColorsFor(new[] { "#FFD4A0", "#FF879E", "#E78AFF", "#B08BFF" }),
        ["ocean"] = ColorsFor(new[] { "#88F8E1", "#76D9FF", "#A6B0FF", "#D7ADFF" }),
        ["candy"] = ColorsFor(new[] { "#FF9BDF", "#D4B8FF", "#98E4FF", "#FFD0DF" })
    };

    AuraVisual? snapshot;
    readonly double[] bands = new double[36];

    static Brush[] ColorsFor(string[] colors) => colors.Select(color => Visuals.Brush(color)).ToArray();

    internal void Update(AuraVisual? current)
    {
        if (current is null && snapshot is null) return;
        snapshot = current;
        for (int i = 0; i < bands.Length; i++)
            bands[i] = current is null ? 0 : current.Motion ? bands[i] * .30 + current.Bands[i] * .70 : current.Bands[i];
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (snapshot is not { } frame || ActualWidth <= 0 || ActualHeight <= 0) return;
        var colors = Palettes.GetValueOrDefault(frame.Palette) ?? Palettes["prism"];
        double width = ActualWidth, height = ActualHeight;
        double mean = bands.Average();
        dc.PushOpacity(.46);
        if (frame.Style == "ribbon")
        {
            for (int line = 0; line < colors.Length; line++)
            {
                var shape = new StreamGeometry();
                using (var context = shape.Open())
                {
                    for (int i = 0; i < bands.Length; i++)
                    {
                        double y = height * (.72 + line * .045) - bands[i] * frame.Intensity * height * .38;
                        var point = new Point(width * i / (bands.Length - 1), y);
                        if (i == 0) context.BeginFigure(point, false, false);
                        else context.LineTo(point, true, true);
                    }
                }
                dc.DrawGeometry(null, new Pen(colors[line], 1.15), shape);
            }
        }
        else if (frame.Style == "orbit")
        {
            for (int i = 0; i < colors.Length; i++)
                dc.DrawEllipse(null, new Pen(colors[i], 1.3), new Point(width * .70, height * .56),
                    width * (.16 + i * .027 + mean * frame.Intensity * .17), height * (.20 + i * .04 + mean * .23));
        }
        else
        {
            double step = width / bands.Length;
            for (int i = 0; i < bands.Length; i++)
            {
                double bar = Math.Min(1, bands[i] * frame.Intensity) * height * .79 + 1;
                dc.DrawRoundedRectangle(colors[i * colors.Length / bands.Length], null,
                    new Rect(i * step, height - bar, Math.Max(1, step - 2), bar), 2, 2);
            }
        }
        dc.Pop();
    }
}
