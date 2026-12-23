using System;
using System.Collections.Generic;
using System.Linq;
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
    readonly Dictionary<FrameworkElement, (Action Update, bool Visuals)> musicViews = new();
    MusicTrack[] systemTracks = Array.Empty<MusicTrack>();
    AuraMusic? auraTrack;
    string? systemCurrent;
    long nextSystemMusic, lastAuraSeen;
    bool samplingMusic, sendingMusic;

    void WatchMusic(FrameworkElement element, Action update, bool visuals = false)
    {
        void VisibilityChanged()
        {
            if (element.IsLoaded && element.IsVisible) musicViews[element] = (update, visuals);
            else musicViews.Remove(element);
            RefreshMusicSampling();
        }
        element.Loaded += (_, _) => VisibilityChanged();
        element.Unloaded += (_, _) => VisibilityChanged();
        element.IsVisibleChanged += (_, _) => VisibilityChanged();
    }

    void RefreshMusicSampling()
    {
        if (exiting || preview || fullscreen || musicViews.Count == 0) { musicTimer.Stop(); return; }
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
        if (exiting || fullscreen || samplingMusic || musicViews.Count == 0) return;
        samplingMusic = true;
        try
        {
            bool visuals = musicViews.Values.Any(view => view.Visuals);
            long now = Environment.TickCount64;
            var aura = await Task.Run(() => auraMusic.Read(visuals));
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
            systemTracks = await Task.Run(systemMusic.Read);
            systemCurrent = systemMusic.CurrentId;
            UpdateMusicViews();
        }
        finally { samplingSystemMusic = false; }
    }

    void UpdateMusicViews()
    {
        if (exiting || fullscreen) return;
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
        var effects = new MusicSpectrum { IsHitTestVisible = false };
        root.Children.Add(effects);
        var body = new DockPanel { LastChildFill = false };
        root.Children.Add(body);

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

        var lines = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        trackRow.Children.Add(lines);
        var title = Label("", artworkLayout ? 16 : 14, Text, true);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        lines.Children.Add(title);
        var artist = Label("", 11, Muted);
        artist.TextTrimming = TextTrimming.CharacterEllipsis;
        artist.Margin = new Thickness(0, 3, 0, 0);
        lines.Children.Add(artist);

        var controls = new DockPanel { Margin = new Thickness(0, 5, 0, 0), LastChildFill = false };
        DockPanel.SetDock(controls, Dock.Bottom);
        body.Children.Add(controls);
        var transport = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        DockPanel.SetDock(transport, Dock.Top);
        controls.Children.Add(transport);
        MusicTrack? selected = null;
        bool seeking = false;

        async Task Invoke(MusicCommand command, double position = 0)
        {
            if (preview || sendingMusic || selected is not { } target) return;
            sendingMusic = true;
            try
            {
                bool accepted = target.Id == AuraMusicBridge.SourceId && auraTrack is { } aura
                    ? await Task.Run(() => auraMusic.Send(aura.Session, command, position))
                    : await Task.Run(() => systemMusic.Send(target.Id, command, position));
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
        var sourceMenu = new ContextMenu { PlacementTarget = title, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        title.ToolTip = "Нажмите, чтобы выбрать источник музыки";
        title.Cursor = Cursors.Hand;
        title.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            sourceMenu.Items.Clear();
            void Source(string id, string name)
            {
                var item = new MenuItem { Header = name, IsCheckable = true, IsChecked = widget.Source == id };
                item.Click += (_, _) => { widget.Source = id; Save(); Refresh(); };
                sourceMenu.Items.Add(item);
            }
            Source("", "Автоматически");
            foreach (var track in MusicSources()) Source(track.Id, track.Source);
            sourceMenu.IsOpen = true;
        };

        void Refresh()
        {
            selected = ReferenceEquals(widget, settings.IslandPlayer) ? IslandTrack() : SelectedMusic(widget, selected);
            var identity = selected is { } current ? (current.Id, current.Title, current.Artist) : ("", "", widget.Source);
            if (identity != shownTrack)
            {
                shownTrack = identity;
                title.Text = selected?.Title ?? "Музыка не играет";
                title.ToolTip = selected is null ? "Выбрать источник музыки" : selected.Title + " · выбрать источник";
                artist.Text = selected is { } item
                    ? (string.IsNullOrWhiteSpace(item.Artist) ? item.Source : item.Artist + " · " + item.Source)
                    : string.IsNullOrEmpty(widget.Source) ? "Откройте плеер" : "Источник недоступен";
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
        WatchMusic(root, Refresh, widget.MusicSpectrum);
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
