using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using static Orbit.Visuals;

namespace Orbit;

sealed partial class OrbitSession
{
    internal static readonly (ClockPlacement, string)[] ClockPositions =
    {
        (ClockPlacement.Free, "Свободно"), (ClockPlacement.TopLeft, "Сверху слева"),
        (ClockPlacement.TopRight, "Сверху справа"), (ClockPlacement.BottomLeft, "Снизу слева"),
        (ClockPlacement.BottomRight, "Снизу справа")
    };

    bool EditConnectedWidget(MenuWidget widget)
    {
        bool music = IsMusicWidget(widget.Kind);
        bool showSource = widget.Kind == MenuWidgetKind.Music;
        var (dialog, body) = CreateEditor(music ? "Виджет музыки" : "Виджет Steam");
        var available = new System.Collections.Generic.List<(string, string)>
        {
            ("", "Автоматический источник"),
            (YandexMusicControls.SourceId, "Яндекс Музыка"),
            (AuraMusicBridge.SourceId, "Aura")
        };
        foreach (var source in MusicSources().Where(source => source.Source != "Aura" && !YandexMusicControls.IsSource(source.Id)))
            available.Add((source.Id, source.Source));
        if (MusicSources().FirstOrDefault(source => source.Id == widget.Source) is { } saved &&
            available.All(entry => entry.Item1 != saved.Id))
            available.Add((saved.Id, saved.Source));
        var player = new MonitorPicker<string>(available, widget.Source, retainMissing: true);
        var steamMode = new MonitorPicker<bool>(new[] { (true, "Недавние игры"), (false, "Установленные игры") }, widget.SteamRecentOnly);
        var gameCount = new MonitorPicker<int>(new[] { (3, "До 3 игр"), (5, "До 5 игр"), (8, "До 8 игр") }, widget.SteamWidgetLimit);
        var layout = new MonitorPicker<MusicLayout>(new[] { (MusicLayout.Compact, "Компактный плеер"),
            (MusicLayout.Artwork, "Плеер с крупной обложкой"), (MusicLayout.Queue, "Плеер с очередью") }, widget.MusicLayout);
        var art = Option("Обложка трека", widget.MusicArtwork);
        var spectrum = Option("Визуализация Aura", widget.MusicSpectrum);
        var seek = Option("Полоса воспроизведения", widget.MusicSeek);
        if (music)
        {
            if (showSource) body.Children.Add(player.Control);
            layout.Control.Margin = new Thickness(0, 7, 0, 0);
            body.Children.Add(layout.Control);
            body.Children.Add(art);
            if (widget.Kind != MenuWidgetKind.YandexMusic) body.Children.Add(spectrum);
            body.Children.Add(seek);
        }
        else
        {
            body.Children.Add(steamMode.Control);
            gameCount.Control.Margin = new Thickness(0, 7, 0, 0);
            body.Children.Add(gameCount.Control);
        }
        var accept = Button(Label("Сохранить", 13, Dark, true), () => dialog.DialogResult = true, Accent);
        accept.IsDefault = true;
        accept.HorizontalAlignment = HorizontalAlignment.Right;
        accept.Margin = new Thickness(0, 11, 0, 0);
        body.Children.Add(accept);
        if (!ShowEditor(dialog, music ? showSource ? player.Control : layout.Control : steamMode.Control)) return false;
        if (music)
        {
            if (showSource) widget.Source = player.Value;
            widget.MusicLayout = layout.Value;
            widget.MusicArtwork = art.IsChecked == true;
            widget.MusicSpectrum = spectrum.IsChecked == true;
            widget.MusicSeek = seek.IsChecked == true;
        }
        else
        {
            widget.SteamRecentOnly = steamMode.Value;
            widget.SteamWidgetLimit = gameCount.Value;
        }
        return true;
    }

    static CheckBox Option(string label, bool enabled) => new()
    {
        Content = label, Foreground = Text, FontSize = 13, IsChecked = enabled,
        Margin = new Thickness(0, 7, 0, 0), VerticalContentAlignment = VerticalAlignment.Center
    };

    FrameworkElement ClockOptions()
    {
        var row = new StackPanel();
        var placement = new MonitorPicker<ClockPlacement>(ClockPositions, settings.ClockPlacement);
        var face = new MonitorPicker<DesktopClockFace>(new[] { (DesktopClockFace.Digital, "Цифровые"),
            (DesktopClockFace.Dial, "Циферблат"), (DesktopClockFace.Minimal, "Минимал") }, settings.ClockFace);
        var size = new MonitorPicker<int>(new[] { (85, "85%"), (100, "100%"), (125, "125%"), (155, "155%") }, settings.ClockSize);
        face.Control.Margin = size.Control.Margin = new Thickness(0, 5, 0, 0);
        var seconds = Option("Секунды", settings.ClockShowSeconds);
        var expand = Option("Дата при наведении", settings.ClockExpandDate);

        void Refresh()
        {
            settings.ClockPlacement = placement.Value;
            settings.ClockFace = face.Value;
            settings.ClockSize = size.Value;
            settings.ClockShowSeconds = seconds.IsChecked == true;
            settings.ClockExpandDate = expand.IsChecked == true;
            Save();
            if (!preview) desktop.Refresh();
        }

        placement.Changed += Refresh;
        face.Changed += Refresh;
        size.Changed += Refresh;
        seconds.Checked += (_, _) => Refresh();
        seconds.Unchecked += (_, _) => Refresh();
        expand.Checked += (_, _) => Refresh();
        expand.Unchecked += (_, _) => Refresh();
        row.Children.Add(placement.Control);
        row.Children.Add(face.Control);
        row.Children.Add(size.Control);
        row.Children.Add(seconds);
        row.Children.Add(expand);
        return row;
    }
}
